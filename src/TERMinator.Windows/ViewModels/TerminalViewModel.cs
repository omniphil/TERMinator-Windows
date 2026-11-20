using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TERMinator.Windows.Models;
using TERMinator.Windows.Services;

namespace TERMinator.Windows.ViewModels;

public partial class TerminalViewModel : ObservableObject
{
    private readonly ConnectionManager _connectionManager;
    private readonly SessionLogger _sessionLogger;
    private readonly AudioService _audioService;
    private readonly SettingsService _settingsService;
    private readonly CredentialService _credentialService;

    [ObservableProperty] private string _statusText = "Disconnected";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _windowTitle = "TERMinator - BBS Terminal";
    [ObservableProperty] private bool _isLogging;

    private SavedConnection? _currentConnection;

    public ConnectionManager ConnectionManager => _connectionManager;
    public SavedConnection? CurrentConnection => _currentConnection;

    public event Action? DisconnectedEvent;
    private int _redrawQueued; // 1 while a redraw is queued on the dispatcher
    public event Action? ScreenUpdatedEvent;
    public event Action<string>? TapPlusCommandReceived;

    public TerminalViewModel(
        ConnectionManager connectionManager,
        SessionLogger sessionLogger,
        AudioService audioService,
        SettingsService settingsService,
        CredentialService credentialService)
    {
        _connectionManager = connectionManager;
        _sessionLogger = sessionLogger;
        _audioService = audioService;
        _settingsService = settingsService;
        _credentialService = credentialService;

        // Wire up ConnectionManager events
        _connectionManager.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectionManager.StatusText))
                StatusText = _connectionManager.StatusText;
            if (e.PropertyName == nameof(ConnectionManager.State))
            {
                IsConnected = _connectionManager.State == ConnectionState.Connected;
            }
        };

        _connectionManager.Disconnected += () =>
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                IsConnected = false;
                StatusText = "Disconnected";
                StopLogging();
                DisconnectedEvent?.Invoke();
            });
        };

        _connectionManager.ScreenUpdated += () =>
        {
            // Coalesced and non-blocking: at most one redraw is queued and the poll loop never waits on it
            // (a door pacing frames on our replies would otherwise run at the UI's redraw speed). Input
            // priority lets keystrokes through between frames.
            if (Interlocked.Exchange(ref _redrawQueued, 1) != 0)
                return;
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                Interlocked.Exchange(ref _redrawQueued, 0);
                return;
            }
            dispatcher.InvokeAsync(() =>
            {
                // Cleared first, so a change landing during this redraw queues the next one
                Interlocked.Exchange(ref _redrawQueued, 0);
                _connectionManager.FetchScreen();

                // Flush session log if enabled
                if (_sessionLogger.IsEnabled)
                    _sessionLogger.Flush();

                ScreenUpdatedEvent?.Invoke();
            }, System.Windows.Threading.DispatcherPriority.Input);
        };

        _connectionManager.BellReceived += () =>
        {
            // Silent while the boss key screen is up
            if (_settingsService.Settings.PlayBellSound && !App.BossKeyActive)
            {
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    _audioService.PlayBell();
                });
            }
        };

        _connectionManager.AudioCommandReceived += cmd =>
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                _audioService.HandleAudioCommand(cmd);
                TapPlusCommandReceived?.Invoke(cmd);
            });
        };
    }

    public bool ConnectTo(SavedConnection connection, string? password = null)
    {
        // If credentials are saved, try to retrieve them
        if (password == null && connection.SaveCredentials)
        {
            password = _credentialService.GetPassword(connection.Id);
        }

        // Apply download directory setting
        // Modem speed emulation (0 = full speed), set before connecting so the first byte is already metered
        NativeBridge.syncterm_set_emulated_bps(_settingsService.Settings.EmulatedBaud);

        var downloadDir = _settingsService.Settings.DownloadDirectory;
        if (!string.IsNullOrEmpty(downloadDir))
            NativeBridge.syncterm_set_download_dir(downloadDir);

        bool result = _connectionManager.Connect(connection, password);
        if (result)
        {
            _currentConnection = connection;
            connection.LastConnected = DateTime.Now;

            // Start session logging if enabled in settings
            if (_settingsService.Settings.EnableSessionLogging)
                StartLogging(connection);

            // Load font bitmap (cached during Connect to avoid deadlock with poll loop)
            var fontData = _connectionManager.CachedFontBitmap;
            if (fontData != null)
                FontDataLoaded?.Invoke(fontData);
        }
        return result;
    }

    public string? ResolveMediaFile(string displayName) => _audioService.ResolveFile(displayName);
    public double MediaVolume => _audioService.Volume;
    public AudioAnalyzer AudioAnalyzer => _audioService.AudioAnalyzer;
    public void StopAllAudio() => _audioService.StopAll();
    public bool IsTapPlusEnabled => _settingsService.Settings.SoundtrackEnabled;

    /// <summary>
    /// Raised when font bitmap data is loaded from the native library after connection.
    /// </summary>
    public event Action<byte[]>? FontDataLoaded;

    [RelayCommand]
    private void Disconnect()
    {
        StopLogging();
        _audioService.StopAll();
        _connectionManager.Disconnect();
        DisconnectedEvent?.Invoke();
    }

    [RelayCommand]
    private void CopySelection()
    {
        // Copy from screen buffer is handled by the TerminalView;
        // this command exists for menu/toolbar binding.
    }

    [RelayCommand]
    private void Paste()
    {
        if (!IsConnected) return;
        string? text = null;
        try { text = Clipboard.GetText(); } catch { /* clipboard may be locked */ }
        if (!string.IsNullOrEmpty(text))
        {
            _connectionManager.SendString(text);
        }
    }

    [RelayCommand]
    private void ToggleLogging()
    {
        if (_sessionLogger.IsEnabled)
        {
            StopLogging();
        }
        else if (IsConnected)
        {
            var logDir = _settingsService.Settings.LogDirectory;
            if (string.IsNullOrEmpty(logDir))
                logDir = Path.Combine(AppSettings.GetAppDataDir(), "logs");

            var fileName = $"session_{DateTime.Now:yyyyMMdd_HHmmss}.log";
            var filePath = Path.Combine(logDir, fileName);
            _sessionLogger.Start(filePath);
            IsLogging = true;
        }
    }

    private void StartLogging(SavedConnection connection)
    {
        var logDir = _settingsService.Settings.LogDirectory;
        if (string.IsNullOrEmpty(logDir))
            logDir = Path.Combine(AppSettings.GetAppDataDir(), "logs");

        var safeName = string.Join("_", connection.Name.Split(Path.GetInvalidFileNameChars()));
        var fileName = $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.log";
        var filePath = Path.Combine(logDir, fileName);
        _sessionLogger.Start(filePath);
        IsLogging = true;
    }

    private void StopLogging()
    {
        if (_sessionLogger.IsEnabled)
        {
            _sessionLogger.Stop();
            IsLogging = false;
        }
    }
}
