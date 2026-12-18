using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Byteroom;

public enum CullMark { None, Keep, Reject }

/// <summary>Ett opptak i utvalgsvisningen. RAW + JPEG med samme navn regnes som ett opptak.</summary>
public class CullItem : INotifyPropertyChanged
{
    /// <summary>Relativ sti uten filendelse — brukes til å huske merkingen.</summary>
    public required string Key { get; init; }
    public required string Name { get; init; }
    /// <summary>Alle filene som hører til opptaket (RAW, JPEG, .xmp).</summary>
    public required List<string> Files { get; init; }
    /// <summary>Filen som vises (JPEG hvis den finnes, ellers RAW).</summary>
    public required string DisplayPath { get; init; }
    public bool DisplayIsRaw { get; init; }
    public long Size { get; init; }
    public DateTime Taken { get; set; }

    /// <summary>Serienummer (bilder tatt rett etter hverandre), og plass i serien.</summary>
    public int Series { get; set; }
    public int SeriesIndex { get; set; }
    public int SeriesCount { get; set; }
    public bool AltSeries => Series % 2 == 0;

    private CullMark _mark;
    public CullMark Mark
    {
        get => _mark;
        set { if (_mark != value) { _mark = value; Changed(nameof(Mark)); } }
    }

    private object? _thumb;
    /// <summary>Miniatyrbilde til filmstripen (lastes ved behov).</summary>
    public object? Thumb
    {
        get => _thumb;
        set { if (!ReferenceEquals(_thumb, value)) { _thumb = value; Changed(nameof(Thumb)); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public class CullSet
{
    public List<CullItem> Items { get; } = new();
    /// <summary>Filer som bare ligger i skyen og derfor ikke vises (de ville blitt lastet ned).</summary>
    public int CloudSkipped { get; set; }
}

/// <summary>Et JPEG-bilde som ligger innebygd i en RAW-fil.</summary>
public readonly record struct EmbeddedJpeg(long Offset, int Length, int Width, int Height);

/// <summary>
/// Logikken bak utvalgsvisningen: finner opptak, grupperer serier, husker merkingen og
/// finner forhåndsvisningen som ligger innebygd i RAW-filer. Leser bare — endrer aldri bildefiler.
/// </summary>
public static class PhotoCull
{
    /// <summary>Opptak tatt med høyst så mange sekunders mellomrom regnes som samme serie.</summary>
    public const int SeriesGapSeconds = 2;

    private const int MinImageBytes = 30 * 1024;
    private const int CloudMask = 0x1000 | 0x40000 | 0x400000;

    // ---------- Finn opptak ----------

    public static CullSet Load(string folder, bool recursive, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var set = new CullSet();
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var opt = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        var groups = new Dictionary<string, List<(FileInfo File, PhotoKind Kind)>>(StringComparer.OrdinalIgnoreCase);
        var sidecars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fi in new DirectoryInfo(folder).EnumerateFiles("*", opt))
        {
            ct.ThrowIfCancellationRequested();
            string full = fi.FullName;
            if (full.Contains("\\" + PhotoScanner.QuarantineFolderName + "\\", StringComparison.OrdinalIgnoreCase)
                || full.Contains(".lrdata\\", StringComparison.OrdinalIgnoreCase)) continue;
            if (fi.Extension.Equals(".xmp", StringComparison.OrdinalIgnoreCase)) { sidecars.Add(full); continue; }
            if (!PhotoScanner.TryKind(fi.Extension, out var kind) || kind == PhotoKind.Video) continue;
            if (((int)fi.Attributes & CloudMask) != 0) { set.CloudSkipped++; continue; }
            if (kind == PhotoKind.Image && fi.Length < MinImageBytes) continue;
            string key = Path.Combine(fi.DirectoryName!, Path.GetFileNameWithoutExtension(fi.Name));
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new();
            list.Add((fi, kind));
        }

        int done = 0;
        foreach (var (key, list) in groups)
        {
            ct.ThrowIfCancellationRequested();
            // Vis JPEG/HEIC hvis den finnes — den åpnes raskest og er slik kameraet tolket bildet.
            var show = list.OrderBy(f => f.Kind == PhotoKind.Image ? 0 : 1).ThenBy(f => Rank(f.File.Extension)).First();
            var files = list.Select(f => f.File.FullName).ToList();
            foreach (var f in list)
                foreach (var xmp in new[] { f.File.FullName + ".xmp", key + ".xmp" })
                    if (sidecars.Contains(xmp) && !files.Contains(xmp, StringComparer.OrdinalIgnoreCase)) files.Add(xmp);

            var others = list.Where(f => f.File != show.File).Select(f => f.File.Extension.TrimStart('.').ToUpperInvariant());
            set.Items.Add(new CullItem
            {
                Key = key[folder.Length..].TrimStart('\\').ToLowerInvariant(),
                Name = show.File.Name + string.Concat(others.Select(o => " + " + o)),
                Files = files,
                DisplayPath = show.File.FullName,
                DisplayIsRaw = show.Kind == PhotoKind.Raw,
                Size = list.Sum(f => f.File.Length),
                Taken = PhotoImporter.GetTakenDate(show.File.FullName, show.File.LastWriteTime).date
            });
            if (++done % 20 == 0) progress?.Report((done, groups.Count));
        }

        set.Items.Sort((a, b) =>
        {
            int c = a.Taken.CompareTo(b.Taken);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        AssignSeries(set.Items);
        return set;
    }

    private static int Rank(string ext) => ext.ToLowerInvariant() switch { ".jpg" or ".jpeg" => 0, ".heic" or ".heif" => 1, _ => 2 };

    /// <summary>Nummererer serier: opptak som følger tett på det forrige havner i samme serie.</summary>
    public static void AssignSeries(IReadOnlyList<CullItem> items)
    {
        int series = 0, start = 0;
        for (int i = 0; i <= items.Count; i++)
        {
            bool breakHere = i == items.Count || i == 0
                || Math.Abs((items[i].Taken - items[i - 1].Taken).TotalSeconds) > SeriesGapSeconds;
            if (breakHere && i > 0)
            {
                for (int j = start; j < i; j++)
                {
                    items[j].Series = series;
                    items[j].SeriesIndex = j - start + 1;
                    items[j].SeriesCount = i - start;
                }
                series++;
                start = i;
            }
        }
    }

    // ---------- Husk merkingen ----------

    private sealed class MarkFile
    {
        public string Folder { get; set; } = "";
        public Dictionary<string, string> Marks { get; set; } = new();
    }

    private static string MarkPath(string folder)
    {
        string norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToLowerInvariant();
        string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(norm)))[..16];
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Byteroom", "cull", hash + ".json");
    }

    public static void LoadMarks(string folder, IEnumerable<CullItem> items)
    {
        try
        {
            string p = MarkPath(folder);
            if (!File.Exists(p)) return;
            var mf = JsonSerializer.Deserialize<MarkFile>(File.ReadAllText(p));
            if (mf is null) return;
            foreach (var it in items)
                if (mf.Marks.TryGetValue(it.Key, out var m))
                    it.Mark = m == "K" ? CullMark.Keep : m == "R" ? CullMark.Reject : CullMark.None;
        }
        catch { /* ødelagt fil — start uten merker */ }
    }

    public static void SaveMarks(string folder, IEnumerable<CullItem> items)
    {
        try
        {
            string p = MarkPath(folder);
            var mf = new MarkFile { Folder = folder };
            foreach (var it in items)
                if (it.Mark != CullMark.None) mf.Marks[it.Key] = it.Mark == CullMark.Keep ? "K" : "R";
            if (mf.Marks.Count == 0) { if (File.Exists(p)) File.Delete(p); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, JsonSerializer.Serialize(mf));
        }
        catch { }
    }

    // ---------- Innebygd forhåndsvisning i RAW ----------

    /// <summary>
    /// Finner JPEG-bildene som ligger innebygd i en RAW-fil, og retningen (EXIF Orientation) bildet skal vises i.
    /// Returnerer bare bilder som faktisk kan vises (ikke tapsfri JPEG, som er selve rådataene).
    /// </summary>
    public static List<EmbeddedJpeg> FindEmbeddedJpegs(Stream s, out int orientation)
    {
        orientation = 1;
        var raw = new List<(long Offset, long Length)>();
        var head = new byte[160];
        s.Position = 0;
        int n = s.Read(head, 0, head.Length);

        if (n >= 92 && Encoding.ASCII.GetString(head, 0, 15) == "FUJIFILMCCD-RAW")
        {
            raw.Add((BE32(head, 84), BE32(head, 88)));
        }
        else if (n >= 8 && ((head[0] == 'I' && head[1] == 'I') || (head[0] == 'M' && head[1] == 'M')))
        {
            bool le = head[0] == 'I';
            var seen = new HashSet<long>();
            long ifd = U32(head, 4, le);
            for (int i = 0; i < 5 && ifd != 0; i++)
                ifd = WalkIfd(s, 0, ifd, le, raw, ref orientation, i == 0, seen, 0);
        }

        var found = new List<EmbeddedJpeg>();
        foreach (var (off, len) in raw.Distinct())
        {
            if (off <= 0 || len < 1024 || off + len > s.Length || len > 80L * 1024 * 1024) continue;
            var (w, h) = JpegSize(s, off);
            if (w > 0) found.Add(new EmbeddedJpeg(off, (int)len, w, h));
        }
        if (found.Count > 0) return found;

        // Ukjent oppbygning (CR3, ORF …): let etter JPEG-starter i begynnelsen av fila.
        int scan = (int)Math.Min(s.Length, 8 * 1024 * 1024);
        var buf = new byte[scan];
        s.Position = 0;
        s.ReadExactly(buf, 0, scan);
        for (int i = 0; i + 3 < scan && found.Count < 12; i++)
        {
            if (buf[i] != 0xFF || buf[i + 1] != 0xD8 || buf[i + 2] != 0xFF) continue;
            var (w, h) = JpegSize(s, i);
            if (w >= 160) found.Add(new EmbeddedJpeg(i, (int)Math.Min(s.Length - i, 40L * 1024 * 1024), w, h));
        }
        return found;
    }

    /// <summary>EXIF-retning (1–8) for en JPEG-fil, 1 hvis den ikke er oppgitt.</summary>
    public static int ReadJpegOrientation(Stream s)
    {
        try
        {
            var b = new byte[4];
            s.Position = 0;
            if (s.Read(b, 0, 2) < 2 || b[0] != 0xFF || b[1] != 0xD8) return 1;
            while (s.Read(b, 0, 4) == 4 && b[0] == 0xFF)
            {
                int len = (b[2] << 8) | b[3];
                long next = s.Position + len - 2;
                if (b[1] == 0xE1 && len >= 16)
                {
                    var t = new byte[14];
                    s.ReadExactly(t, 0, 14);
                    if (Encoding.ASCII.GetString(t, 0, 4) == "Exif")
                    {
                        long tiff = s.Position - 8;
                        bool le = t[6] == 'I';
                        int o = 1;
                        var dummy = new List<(long, long)>();
                        WalkIfd(s, tiff, U32(t, 10, le), le, dummy, ref o, true, new HashSet<long>(), 1);
                        return o is >= 1 and <= 8 ? o : 1;
                    }
                }
                if (b[1] == 0xDA || b[1] == 0xD9) break;
                s.Position = next;
            }
        }
        catch { }
        return 1;
    }

    /// <summary>Leser én IFD, samler JPEG-kandidater og følger SubIFD-er. Returnerer forskyvningen til neste IFD.</summary>
    private static long WalkIfd(Stream s, long tiffBase, long ifdOffset, bool le, List<(long, long)> found,
        ref int orientation, bool readOrientation, HashSet<long> seen, int depth)
    {
        if (ifdOffset <= 0 || tiffBase + ifdOffset + 2 > s.Length || !seen.Add(ifdOffset)) return 0;
        var two = new byte[2];
        s.Position = tiffBase + ifdOffset;
        s.ReadExactly(two, 0, 2);
        int count = U16(two, 0, le);
        if (count is 0 or > 500) return 0;
        var e = new byte[count * 12 + 4];
        if (s.Read(e, 0, e.Length) < count * 12) return 0;

        long jpgOff = 0, jpgLen = 0, stripOff = 0, stripLen = 0, compression = 0, subfile = -1;
        var subIfds = new List<long>();
        for (int i = 0; i < count; i++)
        {
            int p = i * 12;
            int tag = U16(e, p, le), type = U16(e, p + 2, le);
            long cnt = U32(e, p + 4, le);
            long val = type == 3 ? U16(e, p + 8, le) : U32(e, p + 8, le);
            switch (tag)
            {
                case 0x00FE: subfile = val; break;
                case 0x0103: compression = val; break;
                case 0x0111: if (cnt == 1) stripOff = val; break;
                case 0x0117: if (cnt == 1) stripLen = val; break;
                case 0x0112: if (readOrientation) orientation = (int)val; break;
                case 0x0201: jpgOff = val; break;
                case 0x0202: jpgLen = val; break;
                case 0x002E: if (type == 7) found.Add((tiffBase + val, cnt)); break;   // Panasonic JpgFromRaw
                case 0x014A:
                    if (cnt == 1) subIfds.Add(val);
                    else if (cnt is > 1 and <= 8 && tiffBase + val + cnt * 4 <= s.Length)
                    {
                        var arr = new byte[cnt * 4];
                        s.Position = tiffBase + val;
                        s.ReadExactly(arr, 0, arr.Length);
                        for (int k = 0; k < cnt; k++) subIfds.Add(U32(arr, k * 4, le));
                    }
                    break;
            }
        }
        if (jpgOff > 0 && jpgLen > 0) found.Add((tiffBase + jpgOff, jpgLen));
        if (compression is 6 or 7 && stripOff > 0 && stripLen > 0 && subfile != 0) found.Add((tiffBase + stripOff, stripLen));

        if (depth == 0)
            foreach (long sub in subIfds)
            {
                int ignore = 1;
                long next = WalkIfd(s, tiffBase, sub, le, found, ref ignore, false, seen, 1);
                for (int i = 0; i < 3 && next != 0; i++) next = WalkIfd(s, tiffBase, next, le, found, ref ignore, false, seen, 1);
            }
        return U32(e, count * 12, le);
    }

    /// <summary>Bredde og høyde fra JPEG-hodet. (0, 0) hvis det ikke er en vanlig JPEG (f.eks. tapsfri rådata).</summary>
    private static (int W, int H) JpegSize(Stream s, long offset)
    {
        try
        {
            var b = new byte[9];
            s.Position = offset;
            if (s.Read(b, 0, 2) < 2 || b[0] != 0xFF || b[1] != 0xD8) return (0, 0);
            for (int guard = 0; guard < 200; guard++)
            {
                if (s.Read(b, 0, 4) < 4 || b[0] != 0xFF) return (0, 0);
                int marker = b[1], len = (b[2] << 8) | b[3];
                if (marker is 0xC0 or 0xC1 or 0xC2)
                {
                    if (s.Read(b, 0, 5) < 5) return (0, 0);
                    return ((b[3] << 8) | b[4], (b[1] << 8) | b[2]);
                }
                if (marker is 0xC3 or 0xDA or 0xD9 || len < 2) return (0, 0);
                s.Position += len - 2;
            }
        }
        catch { }
        return (0, 0);
    }

    private static int U16(byte[] b, int o, bool le) => le ? b[o] | (b[o + 1] << 8) : (b[o] << 8) | b[o + 1];
    private static long U32(byte[] b, int o, bool le) => le
        ? (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24))
        : (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
    private static long BE32(byte[] b, int o) => U32(b, o, false);
}
