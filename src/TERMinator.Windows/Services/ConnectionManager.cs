using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using TERMinator.Windows.Models;

namespace TERMinator.Windows.Services;

/// <summary>
/// Manages the connection lifecycle and polling loop.
/// Port of the Kotlin ConnectionManager - uses Task.Run polling loop.
/// </summary>
public sealed class ConnectionManager : INotifyPropertyChanged, IDisposable
{
    private CancellationTokenSource? _pollCts;
    private bool _initialized;
    private bool _disposed;
    private volatile bool _transferInProgress;

    // Polling intervals
    private const int ActivePollMs = 16;   // ~60fps when data flowing
    private const int IdlePollMs = 50;     // 20fps when idle

    // Screen buffer (reused to avoid allocation)
    private int[] _screenBuffer = new int[80 * 25];
    private int[] _palette = new int[16];

    // Font bitmap cached before poll loop starts (avoids deadlock)
    private byte[]? _cachedFontBitmap;
    private int _lastFontId = -1;

    // OSC 800 parsing state (for C#-side audio command extraction)
    private readonly byte[] _logBuffer = new byte[8192];
    private readonly StringBuilder _oscAccum = new();
    private bool _inOsc800;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? ScreenUpdated;
    public event Action<int>? ZmodemDetected; // -100 = download, -101 = upload
    public event Action? BellReceived;
    public event Action<string>? AudioCommandReceived;
    public event Action? Disconnected;
    public event Action<byte[]>? FontChanged;

    private ConnectionState _state = ConnectionState.Disconnected;
    public ConnectionState State
    {
        get => _state;
        private set { _state = value; OnPropertyChanged(); }
    }

    private string _statusText = "Disconnected";
    public string StatusText
    {
        get => _statusText;
        private set { _statusText = value; OnPropertyChanged(); }
    }

    public int ScreenWidth => NativeBridge.syncterm_get_screen_width();
    public int ScreenHeight => NativeBridge.syncterm_get_screen_height();
    public int[] ScreenBuffer => _screenBuffer;
    public int[] Palette => _palette;
    public byte[]? CachedFontBitmap => _cachedFontBitmap;

    public bool Initialize()
    {
        if (_initialized) return true;

        // Set files directory to %APPDATA%\TERMinator
        var appData = AppSettings.GetAppDataDir();
        NativeBridge.syncterm_set_files_dir(appData);

        if (NativeBridge.syncterm_init() != 1)
            return false;

        // Fix: native code defaults to 80x24, force 80x25
        NativeBridge.syncterm_set_terminal_size(80, 25);

        // Initialize transfer system
        NativeBridge.syncterm_transfer_init();

        _initialized = true;
        return true;
    }

    public bool Connect(SavedConnection connection, string? password = null)
    {
        if (!_initialized || State == ConnectionState.Connected)
            return false;

        State = ConnectionState.Connecting;
        StatusText = $"Connecting to {connection.Host}:{connection.Port}...";

        // Clear stale screen buffer from previous session
        Array.Clear(_screenBuffer);
        Array.Clear(_palette);

        // Always hide native SyncTERM status line (we render our own)
        NativeBridge.syncterm_set_hide_status_line(1);
        NativeBridge.syncterm_set_screen_mode(connection.ScreenMode);
        if (!string.IsNullOrEmpty(connection.FontName))
        {
            // Map display names to native conio_fontdata names
            var nativeFontName = connection.FontName switch
            {
                "Topaz 1200 Plus" => "Topaz Plus (Amiga)",
                _ => connection.FontName
            };
            NativeBridge.syncterm_set_font(nativeFontName);
        }

        // Set terminal dimensions based on screen mode
        // (syncterm_set_screen_mode only sets bbs_config, doesn't update g_term_width/height)
        var (cols, rows) = GetScreenModeDimensions(connection.ScreenMode);
        NativeBridge.syncterm_set_terminal_size(cols, rows);

        int result = NativeBridge.syncterm_connect(
            connection.Host,
            connection.Port,
            connection.GetNativeProtocol(),
            connection.Username,
            password);

        if (result != 1)
        {
            State = ConnectionState.Disconnected;
            StatusText = "Connection failed";
            return false;
        }

        State = ConnectionState.Connected;
        StatusText = $"Connected to {connection.Host}:{connection.Port}";

        // Ensure screen buffer is sized correctly
        ResizeScreenBuffer();

        // Refresh palette
        NativeBridge.syncterm_get_palette(_palette);

        // Enable raw data capture for session logging
        // (OSC 800 TAP+ commands are handled by the native queue via cterm.c)
        NativeBridge.syncterm_set_logging_enabled(1);

        // Get font bitmap BEFORE starting the poll loop to avoid deadlock.
        // The poll loop acquires g_lock for process_data and then Dispatcher.Invoke
        // waits for the UI thread — if the UI thread also needs g_lock (e.g. for
        // GetFontBitmap), we deadlock.
        _cachedFontBitmap = GetFontBitmap();
        _lastFontId = NativeBridge.syncterm_get_current_font_id();

        // Start polling loop
        StartPolling();
        return true;
    }

    public void Disconnect()
    {
        StopPolling();
        CleanupNativeState();
        State = ConnectionState.Disconnected;
        StatusText = "Disconnected";
    }

    /// <summary>
    /// Reset all native state so the next connection starts clean.
    /// Safe to call multiple times (guarded by _initialized).
    /// </summary>
    private void CleanupNativeState()
    {
        NativeBridge.syncterm_set_logging_enabled(0);
        _inOsc800 = false;
        _oscAccum.Clear();

        if (!_initialized) return;

        NativeBridge.syncterm_disconnect();
        NativeBridge.syncterm_transfer_cleanup();
        NativeBridge.syncterm_destroy();
        _initialized = false;
        Initialize();

        // Clear the native screen so no stale content remains
        NativeBridge.syncterm_clear_screen();
    }

    public void SendData(byte[] data) =>
        NativeBridge.syncterm_send_data(data, data.Length);

    public void SendKey(int keyCode) =>
        NativeBridge.syncterm_send_key(keyCode);

    public void SendString(string str) =>
        NativeBridge.syncterm_send_string(str);

    public void PushInput(byte[] data) =>
        NativeBridge.syncterm_push_input(data, data.Length);

    public void SetTerminalSize(int width, int height)
    {
        NativeBridge.syncterm_set_terminal_size(width, height);
        ResizeScreenBuffer();
    }

    public void ClearScreen() =>
        NativeBridge.syncterm_clear_screen();

    /// <summary>
    /// Prevents the poll loop from processing connection data while a
    /// native ZMODEM transfer thread is active. Must be cleared in a
    /// finally block when the native call returns.
    /// </summary>
    public void SetTransferInProgress(bool active) => _transferInProgress = active;

    public (long bytesSent, long bytesReceived, long connectTimeMs) GetConnectionStats()
    {
        var stats = new long[4];
        NativeBridge.syncterm_get_connection_stats(stats);
        return (stats[0], stats[1], stats[2]);
    }

    public byte[]? GetFontBitmap()
    {
        var buffer = new byte[256 * 32 + 2]; // max: 256 chars * up to 32 rows + 2 byte header
        int len = NativeBridge.syncterm_get_font_bitmap(buffer, buffer.Length);
        if (len <= 0) return null;
        var result = new byte[len];
        Array.Copy(buffer, result, len);
        return result;
    }

    public static (int cols, int rows) GetScreenModeDimensions(int screenMode) => screenMode switch
    {
        NativeBridge.SCREEN_MODE_80X25 => (80, 25),
        NativeBridge.SCREEN_MODE_80X30 => (80, 30),
        NativeBridge.SCREEN_MODE_80X40 => (80, 40),
        NativeBridge.SCREEN_MODE_80X50 => (80, 50),
        NativeBridge.SCREEN_MODE_132X25 => (132, 25),
        NativeBridge.SCREEN_MODE_132X30 => (132, 30),
        NativeBridge.SCREEN_MODE_132X40 => (132, 40),
        NativeBridge.SCREEN_MODE_132X50 => (132, 50),
        _ => (80, 25)
    };

    private void ResizeScreenBuffer()
    {
        int w = NativeBridge.syncterm_get_screen_width();
        int h = NativeBridge.syncterm_get_screen_height();
        int needed = w * h;
        if (_screenBuffer.Length < needed)
            _screenBuffer = new int[needed];
    }

    private void StartPolling()
    {
        StopPolling();
        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;
        Task.Run(() => PollLoop(token), token);
    }

    private void StopPolling()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
    }

    private async Task PollLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (NativeBridge.syncterm_is_connected() != 1)
                {
                    CleanupNativeState();
                    State = ConnectionState.Disconnected;
                    StatusText = "Connection lost";
                    Disconnected?.Invoke();
                    break;
                }

                // While a native ZMODEM transfer thread is active, skip all
                // data processing — the transfer owns the connection I/O.
                if (_transferInProgress)
                {
                    await Task.Delay(IdlePollMs, ct);
                    continue;
                }

                // Process all available data in a tight loop before rendering.
                // This prevents the render pipeline from starving data processing
                // (e.g. a countdown timer skipping numbers).
                int lastResult = 0;
                for (int batch = 0; batch < 64; batch++)
                {
                    int result = NativeBridge.syncterm_process_data();

                    if (result == -100)
                        ZmodemDetected?.Invoke(-100);
                    else if (result == -101)
                        ZmodemDetected?.Invoke(-101);

                    // Check for bell each iteration
                    if (NativeBridge.syncterm_check_bell() != 0)
                        BellReceived?.Invoke();

                    // Drain all pending audio commands from the native queue
                    while (NativeBridge.syncterm_check_audio_command() != 0)
                    {
                        var buf = new byte[4096];
                        int len = NativeBridge.syncterm_get_audio_command(buf, buf.Length);
                        if (len > 0)
                        {
                            string cmd = NativeBridge.GetNativeString(buf, len);
                            Debug.WriteLine($"ConnectionManager: NATIVE audio cmd received: {cmd}");
                            AudioCommandReceived?.Invoke(cmd);
                        }
                        else break;
                    }

                    // Consume logged data to prevent buffer overflow.
                    // OSC 800 parsing no longer needed here — native queue handles all TAP+ commands.
                    NativeBridge.syncterm_get_logged_data(_logBuffer, _logBuffer.Length);

                    if (result > 0)
                        lastResult = result;
                    else
                        break; // No more data available
                }

                // After processing all available data, render once
                if (NativeBridge.syncterm_is_screen_dirty() != 0)
                {
                    ResizeScreenBuffer();
                    NativeBridge.syncterm_get_screen_buffer(_screenBuffer, _screenBuffer.Length);
                    NativeBridge.syncterm_get_palette(_palette);
                    ScreenUpdated?.Invoke();
                }

                // Check for BBS-driven font changes
                int currentFontId = NativeBridge.syncterm_get_current_font_id();
                if (currentFontId != _lastFontId)
                {
                    _lastFontId = currentFontId;
                    Debug.WriteLine($"ConnectionManager: font changed to ID {currentFontId}");
                    var newFont = GetFontBitmap();
                    if (newFont != null)
                    {
                        _cachedFontBitmap = newFont;
                        FontChanged?.Invoke(newFont);
                    }
                }

                int delay = lastResult > 0 ? ActivePollMs : IdlePollMs;
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Don't crash the poll loop on transient errors
            }
        }
    }

    /// <summary>
    /// Scan raw terminal data for OSC 800 audio command sequences.
    /// Format: ESC ] 800 ; command ; params ... ST
    /// Where ST = ESC \ (0x1B 0x5C) or BEL (0x07)
    /// </summary>
    private void ScanForOsc800(byte[] data, int length)
    {
        for (int i = 0; i < length; i++)
        {
            byte b = data[i];

            if (_inOsc800)
            {
                // Check for String Terminator: BEL (0x07)
                if (b == 0x07)
                {
                    DispatchOsc800(_oscAccum.ToString());
                    _inOsc800 = false;
                    _oscAccum.Clear();
                }
                // Check for String Terminator: ESC \ (0x1B 0x5C)
                else if (b == 0x1B)
                {
                    // Peek ahead for backslash
                    if (i + 1 < length && data[i + 1] == 0x5C)
                    {
                        DispatchOsc800(_oscAccum.ToString());
                        _inOsc800 = false;
                        _oscAccum.Clear();
                        i++; // Skip the backslash
                    }
                    else
                    {
                        // ESC without \: abort this sequence, could be new escape
                        _inOsc800 = false;
                        _oscAccum.Clear();
                    }
                }
                else if (_oscAccum.Length < 4096)
                {
                    _oscAccum.Append((char)b);
                }
                else
                {
                    // Sequence too long, abort
                    _inOsc800 = false;
                    _oscAccum.Clear();
                }
            }
            else
            {
                // Look for ESC ] 8 0 0 ; sequence start
                if (b == 0x1B && i + 5 < length &&
                    data[i + 1] == ']' &&
                    data[i + 2] == '8' &&
                    data[i + 3] == '0' &&
                    data[i + 4] == '0' &&
                    data[i + 5] == ';')
                {
                    Debug.WriteLine($"ConnectionManager: ScanForOsc800 FOUND ESC]800; at offset {i} in {length}-byte chunk");
                    _inOsc800 = true;
                    _oscAccum.Clear();
                    i += 5; // Skip past "ESC]800;" — loop will advance past ';'
                }
            }
        }
    }

    private void DispatchOsc800(string command)
    {
        if (string.IsNullOrEmpty(command)) return;
        Debug.WriteLine($"ConnectionManager: OSC 800 parsed: {command}");
        AudioCommandReceived?.Invoke(command);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPolling();
        if (_initialized)
        {
            NativeBridge.syncterm_transfer_cleanup();
            NativeBridge.syncterm_destroy();
        }
    }
}

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected
}
