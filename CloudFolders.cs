using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace Byteroom;

/// <summary>En lokal mappe som en skytjeneste synkroniserer (OneDrive, Jottacloud, Dropbox …).</summary>
public record CloudFolder(string Provider, string Path)
{
    /// <summary>F.eks. «OneDrive (D:)».</summary>
    public string Label => $"{Provider} ({System.IO.Path.GetPathRoot(Path)?.TrimEnd('\\')})";
}

/// <summary>
/// Finner skytjenestenes synkmapper på PC-en. Leser bare lokale innstillinger —
/// logger ikke inn noe sted og sender ingenting ut.
/// </summary>
public static class CloudFolders
{
    public const string BackupFolderName = "Byteroom-backup";

    public static List<CloudFolder> Detect()
    {
        var found = new List<CloudFolder>();
        void Add(string provider, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
                if (path.Length <= 3) path = System.IO.Path.GetPathRoot(path)!;   // hel stasjon, f.eks. G:\
                if (Directory.Exists(path) && !found.Any(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    found.Add(new CloudFolder(provider, path));
            }
            catch { /* ugyldig sti — hopp over */ }
        }

        // OneDrive: registeret har én oppføring per konto
        try
        {
            using var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            if (accounts is not null)
                foreach (var name in accounts.GetSubKeyNames())
                {
                    using var k = accounts.OpenSubKey(name);
                    Add(name.StartsWith("Business", StringComparison.OrdinalIgnoreCase) ? "OneDrive Business" : "OneDrive",
                        k?.GetValue("UserFolder") as string);
                }
        }
        catch { }
        Add("OneDrive", Environment.GetEnvironmentVariable("OneDriveConsumer"));
        Add("OneDrive Business", Environment.GetEnvironmentVariable("OneDriveCommercial"));

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var drives = new List<DriveInfo>();
        try { drives = DriveInfo.GetDrives().Where(d => d.IsReady).ToList(); } catch { }

        // Jottacloud: synkmappen heter «Jottacloud» og inneholder en skjult tilstandsfil
        foreach (var parent in drives.Where(d => d.DriveType == DriveType.Fixed).Select(d => d.RootDirectory.FullName).Prepend(profile))
        {
            string p = System.IO.Path.Combine(parent, "Jottacloud");
            if (File.Exists(System.IO.Path.Combine(p, ".jottacloudsyncstate"))) Add("Jottacloud", p);
        }

        // Dropbox: info.json peker på mappen(e)
        foreach (var baseDir in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
        {
            try
            {
                string info = System.IO.Path.Combine(Environment.GetFolderPath(baseDir), "Dropbox", "info.json");
                if (!File.Exists(info)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(info));
                foreach (var account in doc.RootElement.EnumerateObject())
                    if (account.Value.TryGetProperty("path", out var path))
                        Add(account.Name == "business" ? "Dropbox Business" : "Dropbox", path.GetString());
            }
            catch { }
        }

        // Google Drive for desktop: egen stasjon med navnet «Google Drive»
        foreach (var d in drives)
        {
            try
            {
                if (!d.VolumeLabel.Equals("Google Drive", StringComparison.OrdinalIgnoreCase)) continue;
                string root = d.RootDirectory.FullName;
                string? mine = new[] { "My Drive", "Min disk", "Min enhet" }.Select(n => System.IO.Path.Combine(root, n)).FirstOrDefault(Directory.Exists);
                Add("Google Drive", mine ?? root);
            }
            catch { }
        }

        // iCloud Drive
        Add("iCloud Drive", System.IO.Path.Combine(profile, "iCloudDrive"));

        return found;
    }

    private static string WithSep(string p) => System.IO.Path.TrimEndingDirectorySeparator(p) + System.IO.Path.DirectorySeparatorChar;

    /// <summary>Skymappen som inneholder stien (eller er stien), om noen. Den mest spesifikke vinner.</summary>
    public static CloudFolder? Containing(string? path, IEnumerable<CloudFolder> clouds)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) return null;
        string p = WithSep(path);
        return clouds.Where(c => p.StartsWith(WithSep(c.Path), StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(c => c.Path.Length).FirstOrDefault();
    }

    /// <summary>Foreslått backupmappe i skymappen: «&lt;sky&gt;\Byteroom-backup\&lt;bibliotekets navn&gt;».</summary>
    public static string SuggestBackupPath(CloudFolder cloud, string library)
    {
        string name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(library));
        if (string.IsNullOrEmpty(name)) name = "Bilder";
        return System.IO.Path.Combine(cloud.Path, BackupFolderName, name);
    }

    /// <summary>Ledig plass på disken der stien ligger, eller -1 hvis den ikke kan leses.</summary>
    public static long FreeSpace(string path)
    {
        try { return new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch { return -1; }
    }
}
