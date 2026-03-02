using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TERMinator.Windows.Models;
using TERMinator.Windows.Services;

namespace TERMinator.Windows.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsService _settingsService;

    // Bell Sound
    [ObservableProperty] private bool _playBellSound = true;
    [ObservableProperty] private int _bellSoundIndex = 28;
    [ObservableProperty] private string _bellDescription = string.Empty;
    [ObservableProperty] private int _bellVolume = 5;
    [ObservableProperty] private string _bellVolumeDisplay = "50%";

    // Terminal
    [ObservableProperty] private string _defaultFont = "Codepage 437 English";
    [ObservableProperty] private int _defaultScreenMode;
    [ObservableProperty] private bool _fontSmoothing;

    // File Transfer
    [ObservableProperty] private string _downloadDirectory = string.Empty;
    [ObservableProperty] private bool _autoDetectZmodem = true;

    // TAP (Terminal Audio Protocol)
    [ObservableProperty] private bool _soundtrackEnabled = true;
    [ObservableProperty] private int _soundtrackCacheLimitIndex;
    [ObservableProperty] private string _cacheSizeDisplay = "0 MB";

    // Session Logging
    [ObservableProperty] private bool _enableSessionLogging;
    [ObservableProperty] private string _logDirectory = string.Empty;

    public event Action? SaveRequested;
    public event Action? CancelRequested;

    public string[] BellSounds => BellService.BellNames;
    public string[] BellDescriptionsList => BellService.BellDescriptions;

    public string[] FontOptions { get; } =
    [
        "Codepage 437 English",
        "Topaz 1200 Plus"
    ];

    public string[] ScreenModes { get; } =
    [
        "80x25 (Standard)",
        "80x30",
        "80x40",
        "80x50",
        "132x25",
        "132x30",
        "132x40",
        "132x50"
    ];

    public string[] CacheLimits { get; } = ["100 MB", "250 MB", "500 MB"];
    private static readonly int[] CacheLimitValues = [100, 250, 500];

    public SettingsViewModel(SettingsService settingsService)
    {
        _settingsService = settingsService;
        LoadFromSettings();
    }

    partial void OnBellSoundIndexChanged(int value)
    {
        if (value >= 0 && value < BellService.BellDescriptions.Length)
            BellDescription = BellService.BellDescriptions[value];
    }

    partial void OnBellVolumeChanged(int value)
    {
        BellVolumeDisplay = $"{value * 10}%";
    }

    private void LoadFromSettings()
    {
        var s = _settingsService.Settings;

        // Bell Sound
        PlayBellSound = s.PlayBellSound;
        BellSoundIndex = s.BellSoundIndex;
        OnBellSoundIndexChanged(BellSoundIndex);
        BellVolume = s.BellVolume;
        OnBellVolumeChanged(BellVolume);

        // Terminal
        DefaultFont = s.DefaultFont;
        DefaultScreenMode = s.DefaultScreenMode;
        FontSmoothing = s.FontSmoothing;

        // File Transfer
        DownloadDirectory = s.DownloadDirectory;
        AutoDetectZmodem = s.AutoDetectZmodem;

        // TAP
        SoundtrackEnabled = s.SoundtrackEnabled;
        SoundtrackCacheLimitIndex = Array.IndexOf(CacheLimitValues, s.SoundtrackCacheLimitMb);
        if (SoundtrackCacheLimitIndex < 0) SoundtrackCacheLimitIndex = 0; // default 100 MB
        UpdateCacheSizeDisplay();

        // Session Logging
        EnableSessionLogging = s.EnableSessionLogging;
        LogDirectory = s.LogDirectory;
    }

    [RelayCommand]
    private void Save()
    {
        var s = _settingsService.Settings;

        // Bell Sound
        s.PlayBellSound = PlayBellSound;
        s.BellSoundIndex = BellSoundIndex;
        s.BellVolume = BellVolume;

        // Terminal
        s.DefaultFont = DefaultFont;
        s.DefaultScreenMode = DefaultScreenMode;
        s.FontSmoothing = FontSmoothing;

        // File Transfer
        s.DownloadDirectory = DownloadDirectory;
        s.AutoDetectZmodem = AutoDetectZmodem;

        // TAP
        s.SoundtrackEnabled = SoundtrackEnabled;
        s.SoundtrackCacheLimitMb = SoundtrackCacheLimitIndex >= 0 && SoundtrackCacheLimitIndex < CacheLimitValues.Length
            ? CacheLimitValues[SoundtrackCacheLimitIndex]
            : 100;

        // Session Logging
        s.EnableSessionLogging = EnableSessionLogging;
        s.LogDirectory = LogDirectory;

        _settingsService.Save();
        SaveRequested?.Invoke();
    }

    [RelayCommand]
    private void Cancel()
    {
        LoadFromSettings();
        CancelRequested?.Invoke();
    }

    [RelayCommand]
    private void TestBellSound()
    {
        float volume = Math.Clamp(BellVolume / 10f, 0f, 1f);
        App.BellService.PlayBell(BellSoundIndex, volume);
    }

    [RelayCommand]
    private void BrowseDownloadDir()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select Download Directory",
            InitialDirectory = string.IsNullOrEmpty(DownloadDirectory)
                ? AppSettings.GetDefaultDownloadDir()
                : DownloadDirectory
        };

        if (dialog.ShowDialog() == true)
        {
            DownloadDirectory = dialog.FolderName;
        }
    }

    [RelayCommand]
    private void ClearSoundtrackCache()
    {
        App.AudioService.ClearCache();
        UpdateCacheSizeDisplay();
    }

    public void RefreshCacheSize() => UpdateCacheSizeDisplay();

    private void UpdateCacheSizeDisplay()
    {
        long bytes = App.AudioService.GetCacheSize();
        CacheSizeDisplay = bytes < 1024 * 1024
            ? $"{bytes / 1024.0:F0} KB"
            : $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    [RelayCommand]
    private void BrowseLogDir()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select Log Directory",
            InitialDirectory = string.IsNullOrEmpty(LogDirectory)
                ? Path.Combine(AppSettings.GetAppDataDir(), "logs")
                : LogDirectory
        };

        if (dialog.ShowDialog() == true)
        {
            LogDirectory = dialog.FolderName;
        }
    }
}
