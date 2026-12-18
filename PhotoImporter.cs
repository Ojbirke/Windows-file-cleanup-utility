using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Byteroom;

public enum ImportStatus { WillCopy, Duplicate, CloudOnly, Done, Failed }

/// <summary>Én fil i en importplan.</summary>
public class ImportItem : INotifyPropertyChanged
{
    public required string Source { get; init; }
    public required string Name { get; init; }
    public required string SourceFolder { get; init; }
    public long Size { get; init; }

    /// <summary>Hvor datoen kom fra: EXIF, Video, Filename, FileDate eller Album.</summary>
    public string DateSource { get; set; } = "";
    public DateTime? Taken { get; set; }

    private ImportStatus _status;
    public ImportStatus Status { get => _status; set { _status = value; Raise(nameof(Status)); } }

    private string _target = "";
    /// <summary>Planlagt plassering — eller, for duplikater, filen som allerede finnes i biblioteket.</summary>
    public string Target { get => _target; set { _target = value; Raise(nameof(Target)); } }

    private string _note = "";
    public string Note { get => _note; set { _note = value; Raise(nameof(Note)); } }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>
/// Samler bilder fra kildemapper inn i ett bibliotek, sortert på opptaksdato og uten duplikater.
/// Plan() endrer ingenting; Execute() kopierer (eller flytter) og kontrollerer hver fil.
/// Uavhengig av WPF slik at logikken kan testes separat.
/// </summary>
public static partial class PhotoImporter
{
    public const string AlbumFolderName = "Album";

    // ---------- Opptaksdato ----------

    [GeneratedRegex(@"((?:19|20)\d{2}):(0[1-9]|1[0-2]):([0-3]\d) ([0-2]\d):([0-5]\d):([0-5]\d)")]
    private static partial Regex ExifDateRegex();

    [GeneratedRegex(@"(?<!\d)((?:19|20)\d{2})[-_.]?(0[1-9]|1[0-2])[-_.]?(0[1-9]|[12]\d|3[01])(?!\d)")]
    private static partial Regex NameDateRegex();

    private static readonly HashSet<string> Mp4Like = new(StringComparer.OrdinalIgnoreCase) { ".mov", ".mp4", ".m4v", ".3gp" };
    private static readonly HashSet<string> NoExif = new(StringComparer.OrdinalIgnoreCase) { ".png", ".avi", ".mts", ".m2ts", ".wmv", ".mpg" };

    private static bool Plausible(DateTime d) => d.Year >= 1990 && d <= DateTime.Now.AddDays(1);

    private static DateTime? ParseExif(string s)
        => DateTime.TryParseExact(s, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && Plausible(d) ? d : null;

    /// <summary>Finner når bildet/videoen ble tatt. Returnerer dato og hvor den kom fra.</summary>
    public static (DateTime date, string source) GetTakenDate(string path, DateTime fileModified)
    {
        string ext = Path.GetExtension(path);
        try
        {
            if (Mp4Like.Contains(ext))
            {
                var v = ReadVideoDate(path);
                if (v is not null) return (v.Value, "Video");
            }
            else if (!NoExif.Contains(ext))
            {
                var buf = ReadHead(path, 1 << 20);
                var d = ReadExifStructured(buf) ?? ScanForExifDate(buf);
                if (d is not null) return (d.Value, "EXIF");
            }
        }
        catch { /* uleselig fil — fall tilbake */ }

        var m = NameDateRegex().Match(Path.GetFileName(path));
        if (m.Success)
        {
            try
            {
                var d = new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), 12, 0, 0);
                if (Plausible(d)) return (d, "Filename");
            }
            catch { }
        }
        return (fileModified, "FileDate");
    }

    private static byte[] ReadHead(string path, int max)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buf = new byte[(int)Math.Min(max, fs.Length)];
        fs.ReadExactly(buf);
        return buf;
    }

    /// <summary>Leser EXIF DateTimeOriginal fra JPEG og TIFF-baserte RAW-filer (CR2, NEF, ARW, DNG, ORF, RW2 …).</summary>
    internal static DateTime? ReadExifStructured(byte[] b)
    {
        try
        {
            int tiff = -1;
            if (b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8)
            {
                int p = 2;
                while (p + 10 < b.Length && b[p] == 0xFF)
                {
                    int marker = b[p + 1], len = (b[p + 2] << 8) | b[p + 3];
                    if (marker == 0xE1 && b[p + 4] == 'E' && b[p + 5] == 'x' && b[p + 6] == 'i' && b[p + 7] == 'f') { tiff = p + 10; break; }
                    if (marker == 0xDA) break;
                    p += 2 + len;
                }
            }
            else if (b.Length > 8 && ((b[0] == 'I' && b[1] == 'I') || (b[0] == 'M' && b[1] == 'M'))) tiff = 0;
            if (tiff < 0) return null;

            bool le = b[tiff] == 'I';
            int U16(int o) => le ? b[o] | (b[o + 1] << 8) : (b[o] << 8) | b[o + 1];
            long U32(int o) => le ? (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24))
                                  : (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
            string Str(long off) => Encoding.ASCII.GetString(b, checked((int)(tiff + off)), 19);

            DateTime? original = null, modified = null;
            int ifd0 = checked((int)(tiff + U32(tiff + 4)));
            int n = U16(ifd0);
            for (int i = 0; i < n; i++)
            {
                int e = ifd0 + 2 + 12 * i;
                int tag = U16(e);
                if (tag == 0x0132) modified = ParseExif(Str(U32(e + 8)));
                else if (tag == 0x8769)
                {
                    int exif = checked((int)(tiff + U32(e + 8)));
                    int m = U16(exif);
                    for (int j = 0; j < m; j++)
                    {
                        int x = exif + 2 + 12 * j;
                        int t = U16(x);
                        if (t == 0x9003) original = ParseExif(Str(U32(x + 8)));
                        else if (t == 0x9004 && original is null) original = ParseExif(Str(U32(x + 8)));
                    }
                }
            }
            return original ?? modified;
        }
        catch { return null; }   // utenfor bufferen eller ødelagt struktur
    }

    /// <summary>Reserve for formater uten TIFF-hode (RAF, CR3, HEIC): første EXIF-dato i starten av filen.</summary>
    internal static DateTime? ScanForExifDate(byte[] b)
    {
        var m = ExifDateRegex().Match(Encoding.Latin1.GetString(b));
        return m.Success ? ParseExif(m.Value) : null;
    }

    /// <summary>Opptakstid fra MOV/MP4-hodet (mvhd), som ligger først eller sist i filen.</summary>
    internal static DateTime? ReadVideoDate(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        const int chunk = 4 << 20;
        foreach (long start in new[] { 0L, Math.Max(0L, fs.Length - chunk) })
        {
            var b = new byte[(int)Math.Min(chunk, fs.Length - start)];
            fs.Seek(start, SeekOrigin.Begin);
            fs.ReadExactly(b);
            int ix = b.AsSpan().IndexOf("mvhd"u8);
            if (ix < 0 || ix + 20 > b.Length) continue;
            long secs = 0;
            int bytes = b[ix + 4] == 1 ? 8 : 4;
            for (int i = 0; i < bytes; i++) secs = secs * 256 + b[ix + 8 + i];
            if (secs <= 0) continue;
            var d = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs).ToLocalTime();
            if (Plausible(d)) return d;
        }
        return null;
    }

    // ---------- Plan ----------

    private sealed class HashCache
    {
        private readonly Dictionary<string, string> _partial = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _full = new(StringComparer.OrdinalIgnoreCase);

        public bool Same(string a, string b, long size, CancellationToken ct)
            => Partial(a, size) == Partial(b, size) && Full(a, ct) == Full(b, ct);

        private string Partial(string p, long size)
            => _partial.TryGetValue(p, out var h) ? h : _partial[p] = PhotoScanner.PartialHash(p, size);

        public string Full(string p, CancellationToken ct)
            => _full.TryGetValue(p, out var h) ? h : _full[p] = PhotoScanner.FullHash(p, ct);

        public void SetFull(string p, string hash) => _full[p] = hash;
    }

    private static string WithSep(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;

    /// <summary>Kaster ArgumentException med nøkkelen til en forklaring hvis mappevalget er ugyldig.</summary>
    public static void Validate(IReadOnlyList<string> sources, string library)
    {
        if (sources.Count == 0 || sources.Any(s => !Directory.Exists(s))) throw new ArgumentException("Im_ErrSource");
        if (string.IsNullOrWhiteSpace(library) || !Path.IsPathFullyQualified(library)) throw new ArgumentException("Im_ErrLibrary");
        string lib = WithSep(library);
        if (sources.Any(s => WithSep(s).StartsWith(lib, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Im_ErrInside");
    }

    /// <summary>
    /// Lager en plan: hva er nytt, hva finnes fra før, og hvor skal det nye ligge. Endrer ingenting på disk.
    /// </summary>
    public static List<ImportItem> Plan(IReadOnlyList<string> sources, string library, bool asAlbum,
        IProgress<PhotoProgress>? progress, CancellationToken ct)
    {
        Validate(sources, library);
        string lib = WithSep(library);
        var cache = new HashCache();

        // Indeks over biblioteket: størrelse → filer. Innhold sammenlignes bare når størrelsen er lik.
        var index = new Dictionary<long, List<string>>();
        void AddIndex(long size, string path)
        {
            if (!index.TryGetValue(size, out var l)) index[size] = l = new List<string>();
            l.Add(path);
        }
        if (Directory.Exists(library))
            foreach (var f in PhotoScanner.Scan(new[] { library }, false, progress, ct).Files)
                if (!f.CloudOnly) AddIndex(f.Size, f.FullPath);

        var srcFiles = PhotoScanner.Scan(sources, false, progress, ct).Files
            .Where(f => !(f.Directory + Path.DirectorySeparatorChar).StartsWith(lib, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase).ToList();

        var sourceRoots = sources.Select(WithSep).OrderByDescending(s => s.Length).ToList();
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var monthDirs = new Dictionary<(int, int), string>();
        var items = new List<ImportItem>(srcFiles.Count);
        int i = 0;

        foreach (var f in srcFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (++i % 25 == 0)
                progress?.Report(new PhotoProgress("plan", 0, srcFiles.Count, i, srcFiles.Count, f.FullPath));

            var item = new ImportItem { Source = f.FullPath, Name = f.Name, SourceFolder = f.Directory, Size = f.Size };
            items.Add(item);
            try
            {
                if (f.CloudOnly) { item.Status = ImportStatus.CloudOnly; continue; }

                string? existing = null;
                if (index.TryGetValue(f.Size, out var same))
                    existing = same.FirstOrDefault(t => cache.Same(f.FullPath, t, f.Size, ct));
                if (existing is not null)
                {
                    item.Status = ImportStatus.Duplicate;
                    item.Target = existing;
                    continue;
                }

                string dir;
                if (asAlbum)
                {
                    string root = sourceRoots.First(r => (f.Directory + Path.DirectorySeparatorChar).StartsWith(r, StringComparison.OrdinalIgnoreCase));
                    string albumName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
                    if (string.IsNullOrEmpty(albumName)) albumName = root[..1];           // hel disk som kilde
                    string rel = (f.Directory + Path.DirectorySeparatorChar)[root.Length..];
                    dir = Path.Combine(library, AlbumFolderName, albumName, rel);
                    item.DateSource = "Album";
                }
                else
                {
                    var (date, src) = GetTakenDate(f.FullPath, f.Modified);
                    item.Taken = date;
                    item.DateSource = src;
                    dir = MonthFolder(library, date, monthDirs);
                }

                string target = Unique(Path.Combine(Path.TrimEndingDirectorySeparator(dir), f.Name), planned);
                if (!string.Equals(Path.GetFileName(target), f.Name, StringComparison.OrdinalIgnoreCase)) item.Note = "Renamed";
                planned.Add(target);
                item.Target = target;
                item.Status = ImportStatus.WillCopy;
                AddIndex(f.Size, f.FullPath);       // slik at duplikater innad i kilden også oppdages
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { item.Status = ImportStatus.Failed; item.Note = ex.Message; }
        }
        return items;
    }

    /// <summary>
    /// Månedsmappen i biblioteket. Finnes måneden allerede under et annet vanlig navn
    /// (f.eks. «april» eller «04»), brukes den, slik at en måned ikke deles i to mapper.
    /// </summary>
    private static string MonthFolder(string library, DateTime d, Dictionary<(int, int), string> known)
    {
        if (known.TryGetValue((d.Year, d.Month), out var hit)) return hit;
        string year = Path.Combine(library, d.Year.ToString("0000"));
        string standard = Path.Combine(year, d.ToString("yyyy-MM", CultureInfo.InvariantCulture));
        string result = standard;
        if (!Directory.Exists(standard) && Directory.Exists(year))
        {
            var names = new[]
            {
                d.ToString("MM", CultureInfo.InvariantCulture),
                CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(d.Month),
                CultureInfo.GetCultureInfo("nb-NO").DateTimeFormat.GetMonthName(d.Month),
                CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(d.Month),
            };
            foreach (var n in names)
            {
                string alt = Path.Combine(year, n);
                if (n.Length > 0 && Directory.Exists(alt)) { result = alt; break; }
            }
        }
        return known[(d.Year, d.Month)] = result;
    }

    private static string Unique(string target, HashSet<string>? planned)
    {
        if (!File.Exists(target) && planned?.Contains(target) != true) return target;
        string dir = Path.GetDirectoryName(target)!, stem = Path.GetFileNameWithoutExtension(target), ext = Path.GetExtension(target);
        for (int i = 1; ; i++)
        {
            string t = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!File.Exists(t) && planned?.Contains(t) != true) return t;
        }
    }

    // ---------- Gjennomføring ----------

    /// <summary>
    /// Kopierer alle planlagte filer og kontrollerer hver kopi mot originalen.
    /// Med <paramref name="move"/> fjernes kildefilen, men først etter bestått kontroll.
    /// Duplikater og skyfiler røres aldri.
    /// </summary>
    public static void Execute(IReadOnlyList<ImportItem> items, bool move, IProgress<PhotoProgress>? progress, CancellationToken ct)
    {
        var todo = items.Where(i => i.Status == ImportStatus.WillCopy).ToList();
        long total = todo.Sum(i => i.Size), done = 0;
        int n = 0;
        foreach (var item in todo)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new PhotoProgress("copy", 0, todo.Count, done, total, item.Source));
            try
            {
                string target = Unique(item.Target, null);   // noe kan ha kommet til siden planen ble laget
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(item.Source, target, overwrite: false);

                string a = PhotoScanner.FullHash(item.Source, ct), b = PhotoScanner.FullHash(target, ct);
                if (a != b)
                {
                    File.Delete(target);
                    throw new IOException("Verify");
                }
                item.Target = target;
                if (move)
                {
                    var fi = new FileInfo(item.Source);
                    if (fi.IsReadOnly) fi.IsReadOnly = false;
                    fi.Delete();
                }
                item.Status = ImportStatus.Done;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                item.Status = ImportStatus.Failed;
                item.Note = ex.Message;
            }
            done += item.Size;
            n++;
        }
        progress?.Report(new PhotoProgress("copy", 0, todo.Count, total, total, ""));
    }
}
