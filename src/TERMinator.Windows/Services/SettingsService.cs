using System.IO;
using System.Text.Json;
using TERMinator.Windows.Models;

namespace TERMinator.Windows.Services;

/// <summary>
/// Persists application settings to JSON.
/// </summary>
public class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;

    public AppSettings Settings { get; private set; } = new();

    public SettingsService()
    {
        _filePath = Path.Combine(AppSettings.GetAppDataDir(), "settings.json");
        Load();
    }

    public void Load()
    {
        if (!File.Exists(_filePath))
        {
            Settings = new AppSettings
            {
                DownloadDirectory = AppSettings.GetDefaultDownloadDir()
            };
            return;
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            Settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch
        {
            Settings = new AppSettings();
        }

        if (string.IsNullOrEmpty(Settings.DownloadDirectory))
            Settings.DownloadDirectory = AppSettings.GetDefaultDownloadDir();
    }

    public void Save()
    {
        var json = JsonSerializer.Serialize(Settings, JsonOptions);
        var dir = Path.GetDirectoryName(_filePath);
        if (dir != null) Directory.CreateDirectory(dir);
        File.WriteAllText(_filePath, json);
    }
}
