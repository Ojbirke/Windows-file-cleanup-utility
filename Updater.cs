using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Byteroom;

/// <summary>Siste utgivelse på GitHub, med nedlastingene appen kan bruke.</summary>
public record UpdateAsset(string Url, string? Sha256, long Size);
public record UpdateInfo(Version Latest, string PageUrl, UpdateAsset? Setup, UpdateAsset? Portable);

/// <summary>Appens egne innstillinger (ikke bildemodulens), lagret i %APPDATA%\Byteroom\settings.json.</summary>
public class AppSettings
{
    public bool CheckUpdatesAtStartup { get; set; } = true;
    public DateTime? LastUpdateCheck { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Byteroom", "settings.json");

    private static AppSettings? _current;
    public static AppSettings Current => _current ??= Load();

    private static AppSettings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

/// <summary>
/// Ser etter ny versjon på GitHub Releases og installerer den.
/// Det eneste som sendes ut er en vanlig forespørsel om siste utgivelse — ingen opplysninger
/// om brukeren eller filene. Nedlastinger godtas bare fra prosjektets egne utgivelser, og
/// kontrolleres mot SHA-256-summen GitHub oppgir.
/// </summary>
public static class Updater
{
    private const string Repo = "Ojbirke/Windows-file-cleanup-utility";
    private const string LatestApi = "https://api.github.com/repos/" + Repo + "/releases/latest";
    private const string DownloadPrefix = "https://github.com/" + Repo + "/releases/download/";
    public const string ReleasesPage = "https://github.com/" + Repo + "/releases/latest";

    public static Version CurrentVersion { get; } = Version.Parse(AppLinks.Version);

    private static readonly HttpClient Http = CreateClient();
    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Byteroom/" + AppLinks.Version);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    private static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Byteroom.exe");

    /// <summary>Installert med installasjonsprogrammet (da ligger avinstalleringen ved siden av), ellers portabel.</summary>
    public static bool IsInstalled => File.Exists(Path.Combine(Path.GetDirectoryName(ExePath)!, "unins000.exe"));

    /// <summary>Sjekk ved oppstart høyst én gang i døgnet, og bare hvis brukeren ikke har slått det av.</summary>
    public static bool StartupCheckDue
    {
        get
        {
            var s = AppSettings.Current;
            return s.CheckUpdatesAtStartup && (s.LastUpdateCheck is null || (DateTime.UtcNow - s.LastUpdateCheck.Value).TotalHours >= 24);
        }
    }

    public static bool IsNewer(UpdateInfo info) => info.Latest > CurrentVersion;

    /// <summary>Henter siste utgivelse. Kaster unntak hvis GitHub ikke kan nås.</summary>
    public static async Task<UpdateInfo> CheckAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await Http.GetAsync(LatestApi, timeout.Token);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(timeout.Token));
        var root = doc.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest)) throw new InvalidDataException("Ukjent versjon: " + tag);

        UpdateAsset? setup = null, portable = null;
        if (root.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.GetProperty("name").GetString() ?? "";
                string url = a.GetProperty("browser_download_url").GetString() ?? "";
                if (!url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) continue;   // bare våre egne utgivelser
                string? sha = a.TryGetProperty("digest", out var d) && d.GetString() is { } ds && ds.StartsWith("sha256:") ? ds[7..] : null;
                var asset = new UpdateAsset(url, sha, a.GetProperty("size").GetInt64());
                if (name.StartsWith("Byteroom-Setup-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) setup = asset;
                else if (name.Equals("Byteroom.exe", StringComparison.OrdinalIgnoreCase)) portable = asset;
            }

        var s = AppSettings.Current;
        s.LastUpdateCheck = DateTime.UtcNow;
        s.Save();
        return new UpdateInfo(latest, root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPage : ReleasesPage, setup, portable);
    }

    /// <summary>Nedlastingen som passer denne installasjonen, eller null hvis utgivelsen mangler den.</summary>
    public static UpdateAsset? AssetFor(UpdateInfo info) => IsInstalled ? info.Setup : info.Portable;

    /// <summary>Laster ned til <paramref name="target"/> og kontrollerer størrelse og SHA-256. Sletter fila hvis noe ikke stemmer.</summary>
    public static async Task DownloadAsync(UpdateAsset asset, string target, IProgress<double>? progress, CancellationToken ct)
    {
        if (!asset.Url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) throw new InvalidOperationException("Ukjent nedlastingsadresse.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            using var sha = SHA256.Create();
            long done = 0;
            using (var resp = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true);
                var buf = new byte[1 << 16];
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    sha.TransformBlock(buf, 0, n, null, 0);
                    done += n;
                    if (asset.Size > 0) progress?.Report((double)done / asset.Size);
                }
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (asset.Size > 0 && done != asset.Size) throw new InvalidDataException("Nedlastingen ble ikke fullført.");
            if (asset.Sha256 is not null && !Convert.ToHexString(sha.Hash!).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Kontrollsummen stemmer ikke.");
        }
        catch
        {
            try { File.Delete(target); } catch { }
            throw;
        }
    }

    public static string SetupDownloadPath(UpdateInfo info) =>
        Path.Combine(Path.GetTempPath(), "Byteroom-update", $"Byteroom-Setup-{info.Latest}.exe");

    public static string PortableDownloadPath => ExePath + ".new";

    /// <summary>
    /// Starter installasjonsprogrammet i stille modus (Windows spør om tillatelse). Appen må avsluttes rett etterpå.
    /// Kaster <see cref="System.ComponentModel.Win32Exception"/> hvis brukeren avslår.
    /// </summary>
    public static void RunInstaller(string setupPath)
    {
        string lang = Loc.I.Current == Lang.No ? "norsk" : "english";
        Process.Start(new ProcessStartInfo(setupPath, $"/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LANG={lang}") { UseShellExecute = true });
    }

    /// <summary>Bytter ut den portable exe-fila med den nedlastede og starter den nye. Appen må avsluttes rett etterpå.</summary>
    public static void SwapPortableAndRestart(string newExe)
    {
        string exe = ExePath, old = exe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);                 // en kjørende exe kan ikke overskrives, men den kan gis nytt navn
        try { File.Move(newExe, exe); }
        catch { File.Move(old, exe); throw; }
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
    }

    /// <summary>Rydder bort rester etter en tidligere oppdatering.</summary>
    public static void CleanupAfterUpdate()
    {
        foreach (var p in new[] { ExePath + ".old", ExePath + ".new" })
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "Byteroom-update");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch { }
    }
}
