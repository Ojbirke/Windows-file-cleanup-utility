using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;

namespace Byteroom;

public enum PhotoKind { Image, Raw, Video }

/// <summary>Ett bilde eller én video funnet under bildeskanning.</summary>
public class PhotoFile : INotifyPropertyChanged
{
    public required string FullPath { get; init; }
    public required string Directory { get; init; }
    public required string Name { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public PhotoKind Kind { get; init; }

    /// <summary>Ligger bare i skyen (OneDrive o.l.) og kan ikke sammenlignes uten nedlasting.</summary>
    public bool CloudOnly { get; init; }

    /// <summary>Duplikatgruppe (0 = ingen identisk kopi funnet).</summary>
    public int Group { get; set; }

    /// <summary>Annenhver gruppe får bakgrunnsfarge i lista.</summary>
    public bool AltRow => Group % 2 == 0;

    private bool _remove;
    /// <summary>Krysset av for fjerning (flytt til karantene / slett).</summary>
    public bool Remove
    {
        get => _remove;
        set
        {
            if (_remove == value) return;
            _remove = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Remove)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Oppsummering for én mappe.</summary>
public class PhotoFolderStat
{
    public required string Folder { get; init; }
    public int Count { get; set; }
    public long Size { get; set; }
    public int Raw { get; set; }
    public int Video { get; set; }
    public int CloudOnly { get; set; }
    /// <summary>Filer som har en identisk kopi i en ANNEN mappe.</summary>
    public int CopiesElsewhere { get; set; }
    public int CopyPercent => Count == 0 ? 0 : (int)Math.Round(100.0 * CopiesElsewhere / Count);
}

public class PhotoScanResult
{
    public List<PhotoFile> Files { get; } = new();
    public List<PhotoFolderStat> Folders { get; } = new();
    /// <summary>Bare filene som inngår i en duplikatgruppe, sortert på gruppe.</summary>
    public List<PhotoFile> Duplicates { get; } = new();
    public int FoldersScanned { get; set; }
    public int GroupCount { get; set; }
    public int RedundantFiles { get; set; }
    public long RedundantBytes { get; set; }
    public long TotalBytes { get; set; }
    public int CloudOnlyCount { get; set; }
}

public record PhotoProgress(string Phase, int Folders, int Files, long BytesDone, long BytesTotal, string Current);

/// <summary>
/// Finner bilder/videoer og identiske kopier. Leser bare — endrer aldri filer.
/// Uavhengig av WPF slik at logikken kan testes separat.
/// </summary>
public static class PhotoScanner
{
    private const int MinImageBytes = 30 * 1024;      // mindre "bilder" er ikoner/miniatyrer
    private const int PartialBytes = 64 * 1024;

    // Offline | RecallOnOpen | RecallOnDataAccess  → filen ligger bare i skyen
    private const int CloudMask = 0x1000 | 0x40000 | 0x400000;

    private static readonly Dictionary<string, PhotoKind> Kinds = Build();

    /// <summary>Slår opp filtypen (med punktum). False hvis det ikke er et bilde eller en video.</summary>
    public static bool TryKind(string extension, out PhotoKind kind) => Kinds.TryGetValue(extension, out kind);

    private static Dictionary<string, PhotoKind> Build()
    {
        var d = new Dictionary<string, PhotoKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in new[] { "jpg", "jpeg", "heic", "heif", "png", "tif", "tiff" }) d["." + e] = PhotoKind.Image;
        foreach (var e in new[] { "cr2", "cr3", "crw", "nef", "nrw", "arw", "srf", "sr2", "dng", "raf", "orf", "rw2", "pef", "srw", "x3f" }) d["." + e] = PhotoKind.Raw;
        foreach (var e in new[] { "mov", "mp4", "m4v", "avi", "mts", "m2ts", "3gp", "wmv", "mpg" }) d["." + e] = PhotoKind.Video;
        return d;
    }

    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin",
        "System Volume Information", "AppData", "node_modules", "Recovery", "$WinREAgent",
        "PerfLogs", "MSOCache", "iPod Photo Cache", "steamapps", QuarantineFolderName,
    };

    public const string QuarantineFolderName = "Byteroom-karantene";

    public static bool IsPhotoFile(string extension) => Kinds.ContainsKey(extension);

    public static PhotoScanResult Scan(IEnumerable<string> roots, bool findDuplicates,
        IProgress<PhotoProgress>? progress, CancellationToken ct)
    {
        var result = new PhotoScanResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        foreach (var r in roots)
            if (Directory.Exists(r)) stack.Push(r);

        // ---- 1) Finn filene ----
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            if (!seen.Add(Path.TrimEndingDirectorySeparator(dir))) continue;   // overlappende røtter
            result.FoldersScanned++;

            FileSystemInfo[] entries;
            try { entries = new DirectoryInfo(dir).GetFileSystemInfos(); }
            catch { continue; }   // ingen tilgang

            foreach (var e in entries)
            {
                if (e is DirectoryInfo di)
                {
                    string n = di.Name;
                    if (SkipDirs.Contains(n) || n.StartsWith('.') || n.EndsWith(".lrdata", StringComparison.OrdinalIgnoreCase))
                        continue;
                    // Snarveier (junction/symlink) hoppes over for å unngå dobbelttelling. Sky-mapper beholdes.
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        try { if (di.LinkTarget is not null) continue; } catch { continue; }
                    }
                    stack.Push(di.FullName);
                }
                else if (e is FileInfo fi && Kinds.TryGetValue(fi.Extension, out var kind))
                {
                    long len;
                    try { len = fi.Length; } catch { continue; }
                    if (kind == PhotoKind.Image && len < MinImageBytes) continue;
                    result.Files.Add(new PhotoFile
                    {
                        FullPath = fi.FullName,
                        Directory = fi.DirectoryName ?? "",
                        Name = fi.Name,
                        Size = len,
                        Modified = fi.LastWriteTime,
                        Kind = kind,
                        CloudOnly = ((int)fi.Attributes & CloudMask) != 0,
                    });
                }
            }

            if (result.FoldersScanned % 50 == 0)
                progress?.Report(new PhotoProgress("find", result.FoldersScanned, result.Files.Count, 0, 0, dir));
        }

        result.TotalBytes = result.Files.Sum(f => f.Size);
        result.CloudOnlyCount = result.Files.Count(f => f.CloudOnly);

        // ---- 2) Finn identiske kopier ----
        if (findDuplicates)
            FindDuplicates(result, progress, ct);

        BuildFolderStats(result);
        return result;
    }

    private static void FindDuplicates(PhotoScanResult result, IProgress<PhotoProgress>? progress, CancellationToken ct)
    {
        // Trinn A: samme størrelse (gratis)
        var bySize = result.Files.Where(f => !f.CloudOnly && f.Size > 0)
            .GroupBy(f => f.Size).Where(g => g.Count() > 1).SelectMany(g => g).ToList();

        // Trinn B: hash av starten + slutten. Skiller raskt RAW-filer som tilfeldigvis er like store.
        var partial = new Dictionary<PhotoFile, string>();
        int i = 0;
        foreach (var f in bySize)
        {
            ct.ThrowIfCancellationRequested();
            if (++i % 200 == 0)
                progress?.Report(new PhotoProgress("compare", result.FoldersScanned, result.Files.Count, i, bySize.Count, f.Directory));
            try { partial[f] = f.Size + ":" + PartialHash(f.FullPath, f.Size); } catch { /* låst eller forsvunnet */ }
        }
        var candidates = partial.GroupBy(kv => kv.Value).Where(g => g.Count() > 1)
            .SelectMany(g => g.Select(kv => kv.Key)).ToList();

        // Trinn C: full hash av de som fortsatt er like — eneste sikre bevis på identisk innhold
        long total = candidates.Sum(f => f.Size), done = 0;
        var full = new Dictionary<PhotoFile, string>();
        foreach (var f in candidates)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new PhotoProgress("verify", result.FoldersScanned, result.Files.Count, done, total, f.FullPath));
            try { full[f] = f.Size + ":" + FullHash(f.FullPath, ct); } catch (OperationCanceledException) { throw; } catch { }
            done += f.Size;
        }

        int group = 0;
        foreach (var g in full.GroupBy(kv => kv.Value).Where(g => g.Count() > 1)
                     .OrderByDescending(g => g.First().Key.Size * (g.Count() - 1)))
        {
            group++;
            foreach (var kv in g.OrderBy(kv => kv.Key.FullPath, StringComparer.OrdinalIgnoreCase))
            {
                kv.Key.Group = group;
                result.Duplicates.Add(kv.Key);
            }
            result.RedundantFiles += g.Count() - 1;
            result.RedundantBytes += g.First().Key.Size * (g.Count() - 1);
        }
        result.GroupCount = group;
    }

    internal static string PartialHash(string path, long size)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        using var md5 = MD5.Create();
        var buf = new byte[PartialBytes];
        int n = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
        md5.TransformBlock(buf, 0, n, null, 0);
        if (size > PartialBytes * 2)
        {
            fs.Seek(-PartialBytes, SeekOrigin.End);
            n = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
            md5.TransformBlock(buf, 0, n, null, 0);
        }
        md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(md5.Hash!);
    }

    internal static string FullHash(string path, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        var buf = new byte[1 << 20];
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            sha.TransformBlock(buf, 0, n, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }

    private static void BuildFolderStats(PhotoScanResult result)
    {
        // Hvor mange ulike mapper inngår i hver duplikatgruppe?
        var foldersPerGroup = result.Duplicates.GroupBy(f => f.Group)
            .ToDictionary(g => g.Key, g => g.Select(f => f.Directory).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var g in result.Files.GroupBy(f => f.Directory, StringComparer.OrdinalIgnoreCase))
        {
            var s = new PhotoFolderStat { Folder = g.Key };
            foreach (var f in g)
            {
                s.Count++;
                s.Size += f.Size;
                if (f.Kind == PhotoKind.Raw) s.Raw++;
                if (f.Kind == PhotoKind.Video) s.Video++;
                if (f.CloudOnly) s.CloudOnly++;
                if (f.Group > 0 && foldersPerGroup[f.Group] > 1) s.CopiesElsewhere++;
            }
            result.Folders.Add(s);
        }
        result.Folders.Sort((a, b) => b.Size.CompareTo(a.Size));
    }

    /// <summary>
    /// Krysser av overflødige kopier: i hver gruppe beholdes nøyaktig én fil.
    /// Filer under <paramref name="preferFolder"/> beholdes helst; ellers den med kortest sti.
    /// </summary>
    public static void AutoSelect(IEnumerable<PhotoFile> duplicates, string? preferFolder)
    {
        string? prefer = string.IsNullOrWhiteSpace(preferFolder)
            ? null : Path.TrimEndingDirectorySeparator(preferFolder.Trim()) + Path.DirectorySeparatorChar;

        foreach (var g in duplicates.GroupBy(f => f.Group))
        {
            var keep = g.OrderByDescending(f => prefer is not null && (f.Directory + Path.DirectorySeparatorChar)
                                .StartsWith(prefer, StringComparison.OrdinalIgnoreCase))
                        .ThenBy(f => f.FullPath.Length)
                        .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                        .First();
            foreach (var f in g) f.Remove = !ReferenceEquals(f, keep);
        }
    }

    /// <summary>Grupper der ALLE kopier er krysset av — da ville bildet gått tapt.</summary>
    public static List<int> GroupsLosingAllCopies(IEnumerable<PhotoFile> duplicates)
        => duplicates.GroupBy(f => f.Group).Where(g => g.All(f => f.Remove)).Select(g => g.Key).ToList();

    /// <summary>
    /// Flytter filer til en karantenemappe på samme disk (øyeblikkelig, og lett å angre).
    /// Opprinnelig mappestruktur bevares under karantenemappen. Returnerer filene som ble flyttet.
    /// </summary>
    public static List<PhotoFile> MoveToQuarantine(IEnumerable<PhotoFile> files, out int failed)
    {
        var moved = new List<PhotoFile>();
        failed = 0;
        foreach (var f in files)
        {
            try
            {
                string root = Path.GetPathRoot(f.FullPath)!;
                string rel = f.FullPath[root.Length..];
                string target = Path.Combine(root, QuarantineFolderName, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                    target = Path.Combine(Path.GetDirectoryName(target)!,
                        Path.GetFileNameWithoutExtension(target) + "_" + Guid.NewGuid().ToString("N")[..6] + Path.GetExtension(target));
                File.Move(f.FullPath, target);
                moved.Add(f);
            }
            catch { failed++; }
        }
        return moved;
    }
}
