using System.IO;

namespace Byteroom;

public record BackupItem(string Source, string Target, long Size);

public class BackupDiff
{
    public List<BackupItem> ToCopy { get; } = new();
    public long Bytes { get; set; }
    public int SourceFiles { get; set; }
    /// <summary>Filer som bare ligger i skyen og derfor ikke kan kopieres uten nedlasting.</summary>
    public int CloudSkipped { get; set; }
}

public record BackupResult(int Copied, int Failed, long Bytes);

/// <summary>
/// Backup av bildebiblioteket til en annen mappe/disk. Kopierer nye og endrede filer.
/// Sletter ALDRI noe i backupen. Uavhengig av WPF slik at logikken kan testes separat.
/// </summary>
public static class PhotoBackup
{
    private const int CloudMask = 0x1000 | 0x40000 | 0x400000;

    private static string WithSep(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;

    /// <summary>Kaster ArgumentException med nøkkelen til en forklaring hvis mappevalget er ugyldig.</summary>
    public static void Validate(string library, string target)
    {
        if (string.IsNullOrWhiteSpace(library) || !Directory.Exists(library)) throw new ArgumentException("Bk_ErrLibrary");
        if (string.IsNullOrWhiteSpace(target) || !Path.IsPathFullyQualified(target)) throw new ArgumentException("Bk_ErrTarget");
        string l = WithSep(library), t = WithSep(target);
        if (l.StartsWith(t, StringComparison.OrdinalIgnoreCase) || t.StartsWith(l, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Bk_ErrInside");
        if (!Directory.Exists(Path.GetPathRoot(t))) throw new ArgumentException("Bk_ErrDrive");
    }

    public static bool SameDrive(string library, string target)
        => string.Equals(Path.GetPathRoot(Path.GetFullPath(library)), Path.GetPathRoot(Path.GetFullPath(target)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Finner filer som mangler i backupen eller er endret siden sist. Endrer ingenting.</summary>
    public static BackupDiff Compare(string library, string target, IProgress<PhotoProgress>? progress, CancellationToken ct)
    {
        Validate(library, target);
        var diff = new BackupDiff();
        string lib = WithSep(library), tgt = WithSep(target);
        var stack = new Stack<string>();
        stack.Push(lib);
        int folders = 0;

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            folders++;
            FileSystemInfo[] entries;
            try { entries = new DirectoryInfo(dir).GetFileSystemInfos(); }
            catch { continue; }

            foreach (var e in entries)
            {
                if (e is DirectoryInfo di)
                {
                    // Forhåndsvisninger fra Lightroom og karantenemappen trenger ikke backup
                    if (di.Name.EndsWith(".lrdata", StringComparison.OrdinalIgnoreCase)
                        || di.Name.Equals(PhotoScanner.QuarantineFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        try { if (di.LinkTarget is not null) continue; } catch { continue; }
                    }
                    stack.Push(di.FullName);
                }
                else if (e is FileInfo fi)
                {
                    if (fi.Name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
                        || fi.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    diff.SourceFiles++;
                    if (((int)fi.Attributes & CloudMask) != 0) { diff.CloudSkipped++; continue; }
                    try
                    {
                        var t = new FileInfo(tgt + fi.FullName[lib.Length..]);
                        if (!t.Exists || t.Length != fi.Length || fi.LastWriteTimeUtc > t.LastWriteTimeUtc.AddSeconds(2))
                        {
                            diff.ToCopy.Add(new BackupItem(fi.FullName, t.FullName, fi.Length));
                            diff.Bytes += fi.Length;
                        }
                    }
                    catch { /* for lang sti e.l. — hopp over */ }
                }
            }
            if (folders % 25 == 0)
                progress?.Report(new PhotoProgress("backupscan", folders, diff.SourceFiles, 0, 0, dir));
        }
        return diff;
    }

    /// <summary>Kopierer filene fra en sammenligning. Eksisterende filer i backupen overskrives bare når kilden er nyere.</summary>
    public static BackupResult Run(BackupDiff diff, IProgress<PhotoProgress>? progress, CancellationToken ct)
    {
        int copied = 0, failed = 0;
        long done = 0, bytes = 0;
        foreach (var item in diff.ToCopy)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new PhotoProgress("backup", 0, diff.ToCopy.Count, done, diff.Bytes, item.Source));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Target)!);
                var t = new FileInfo(item.Target);
                if (t.Exists && t.IsReadOnly) t.IsReadOnly = false;
                File.Copy(item.Source, item.Target, overwrite: true);
                t.Refresh();
                if (t.Length != item.Size) throw new IOException("Size mismatch");
                copied++;
                bytes += item.Size;
            }
            catch (OperationCanceledException) { throw; }
            catch { failed++; }
            done += item.Size;
        }
        progress?.Report(new PhotoProgress("backup", 0, diff.ToCopy.Count, diff.Bytes, diff.Bytes, ""));
        return new BackupResult(copied, failed, bytes);
    }
}
