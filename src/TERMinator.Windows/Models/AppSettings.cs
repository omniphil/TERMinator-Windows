using System.IO;

namespace TERMinator.Windows.Models;

public class AppSettings
{
    public string DefaultFont { get; set; } = "Codepage 437 English";
    public int DefaultScreenMode { get; set; }
    public bool FontSmoothing { get; set; } = true;
    public string DownloadDirectory { get; set; } = string.Empty;
    public bool AutoDetectZmodem { get; set; } = true;
    public bool PlayBellSound { get; set; } = true;
    public int BellSoundIndex { get; set; } = 28; // Sun SPARCstation default (matches Android)
    public int BellVolume { get; set; } = 5; // 0-10 scale (50% default, matches Android)
    public float ModPlayerVolume { get; set; } = 0.8f;
    public bool SoundtrackEnabled { get; set; } = true;
    public int SoundtrackCacheLimitMb { get; set; } = 100;
    public bool EnableSessionLogging { get; set; }
    public string LogDirectory { get; set; } = string.Empty;
    public double WindowWidth { get; set; } = 800;
    public double WindowHeight { get; set; } = 600;
    public bool WindowMaximized { get; set; }
    public int PhonebookViewMode { get; set; } = 1; // 0=List, 1=Medium, 2=Large, 3=Small
    public string? QuickConnect1Id { get; set; }
    public string? QuickConnect2Id { get; set; }

    public static string GetDefaultDownloadDir()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads", "TERMinator");
    }

    public static string GetAppDataDir()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TERMinator");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
