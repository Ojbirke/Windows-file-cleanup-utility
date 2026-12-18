using System.IO;
using System.Text.Json;

namespace Byteroom;

/// <summary>
/// Bildemodulens innstillinger og siste kjente status, lagret i %APPDATA%\Byteroom\photos.json.
/// Alt er lokalt på PC-en.
/// </summary>
public class PhotoSettings
{
    public string Library { get; set; } = "";
    /// <summary>Mapper det skal ses etter nye bilder i (semikolon-separert).</summary>
    public string WatchFolders { get; set; } = "";
    public string BackupTarget { get; set; } = "";

    /// <summary>Mappen som sist ble åpnet i utvalgsvisningen.</summary>
    public string CullFolder { get; set; } = "";
    public bool CullSubfolders { get; set; }

    public DateTime? LastCheck { get; set; }
    public int LibraryCount { get; set; }
    public long LibraryBytes { get; set; }
    public int NewCount { get; set; } = -1;          // -1 = ikke sjekket
    public long NewBytes { get; set; }
    public int BackupMissing { get; set; } = -1;     // -1 = ikke sjekket
    public long BackupMissingBytes { get; set; }

    public DateTime? LastImport { get; set; }
    public DateTime? LastBackup { get; set; }
    public DateTime? LastDupScan { get; set; }
    public int DupRedundantFiles { get; set; }
    public long DupRedundantBytes { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Byteroom", "photos.json");

    private static PhotoSettings? _current;
    public static PhotoSettings Current => _current ??= Load();

    private static PhotoSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<PhotoSettings>(File.ReadAllText(FilePath)) ?? new PhotoSettings();
        }
        catch { /* ødelagt fil — start på nytt */ }
        return new PhotoSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* ikke kritisk */ }
    }
}
