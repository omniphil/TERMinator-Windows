using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using WpfAnimatedGif;
using TERMinator.Windows.Models;
using TERMinator.Windows.Services;
using TERMinator.Windows.ViewModels;

namespace TERMinator.Windows.Views;

public partial class TerminalView : UserControl
{
    private const int MaxImageChannels = 8;

    private readonly TerminalViewModel _viewModel;
    private readonly DispatcherTimer _statusTimer;
    private DateTime _connectTime;
    private int _lastLoggedCursorType = -1;
#if DEBUG
    private int _screenUpdateCount;
    private int _dumpIndex;
#endif

    // Multi-channel image overlays (channels 0-7)
    private class ImageChannel
    {
        public bool Active;
        public bool PositionSet;
        public double Row = 1, Col = 1, CellW = 78, CellH = 23;
        public Grid Container = null!;
        public Image ImageControl = null!;
    }
    private readonly ImageChannel[] _imageChannels = new ImageChannel[MaxImageChannels];

    // TERMinator:Pic slots (Rainwire's pictures, native/pic_bridge.c): eight of their own, separate from TAP+'s
    // channels and not affected by its commands or its hide toggle
    private const int MaxPicSlots = 8;
    private class PicSlot
    {
        public bool Active;
        public int Row1, Col1, Row2, Col2;   // 1-based cells, inclusive
        public int PixelW, PixelH;           // the picture's own size, for the aspect fit
        public Grid Container = null!;
        public Image ImageControl = null!;
    }
    private readonly PicSlot[] _picSlots = new PicSlot[MaxPicSlots];

    // Background underlay state
    private bool _bgActive;
    private double _bgRow = 1, _bgCol = 1, _bgCellW = 80, _bgCellH = 25;

    private bool _videoActive;
    private LibVLC? _libVLC;
    private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
    private bool _logoActive;
    private double _logoRow = 1;
    private double _logoCol = 1;
    private double _logoCellW = 78;
    private double _logoCellH = 3;
    private bool _vizActive;
    private double _vizRow, _vizCol, _vizCellW, _vizCellH;
    private string _vizStyle = "bars";
    private double _videoRow = 1;
    private double _videoCol = 1;
    private double _videoCellW = 78;
    private double _videoCellH = 23;
    private bool _tapPlusHidden;
    private bool _scrollbackOverlayHidden;

    // Modem lights: the byte counters seen at the last tick, and when RD / SD go dark again
    private readonly DispatcherTimer _ledTimer;
    private long _ledLastRx, _ledLastTx, _rxLitUntil, _txLitUntil;

    public event Action<int, int>? TerminalDimensionsChanged;
    public event Action? CancelConnectRequested;

    public Controls.TerminalCanvas TerminalCanvas => Terminal;

    public double StatusBarActualHeight => StatusBar.ActualHeight;

    public TerminalView(TerminalViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        // Create 8 image channels dynamically and insert into OverlayGrid
        // They go after BgContainer (index 0) and Terminal (index 1), before VideoContainer
        for (int i = 0; i < MaxImageChannels; i++)
        {
            var img = new Image { Stretch = Stretch.Fill };
            var container = new Grid
            {
                Background = Brushes.Transparent,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            container.Children.Add(img);
            _imageChannels[i] = new ImageChannel { Container = container, ImageControl = img };
            // Insert after Terminal (index 1), before VideoContainer
            OverlayGrid.Children.Insert(2 + i, container);
        }

        // ...and 8 Pic slots right after them (above the text and TAP+'s images, below video and logo)
        for (int i = 0; i < MaxPicSlots; i++)
        {
            var img = new Image { Stretch = Stretch.Fill };
            var container = new Grid
            {
                Background = Brushes.Transparent,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            container.Children.Add(img);
            _picSlots[i] = new PicSlot { Container = container, ImageControl = img };
            OverlayGrid.Children.Insert(2 + MaxImageChannels + i, container);
        }

        // Forward terminal dimension changes
        Terminal.TerminalDimensionsChanged += (cols, rows) =>
            TerminalDimensionsChanged?.Invoke(cols, rows);

        // Update logging indicator
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TerminalViewModel.IsLogging))
            {
                LoggingIndicator.Text = _viewModel.IsLogging ? "LOGGING" : string.Empty;
            }
        };

        // Cancel connect button
        CancelConnectButton.Click += (_, _) => CancelConnectRequested?.Invoke();

        // Reposition overlays when the terminal resizes
        Terminal.SizeChanged += (_, _) => RepositionOverlays();
        // Pic slots also follow the picture rect itself (a mode or aspect change that doesn't resize the control)
        // (raised from inside OnRender, so the move waits for the render pass to finish)
        Terminal.RenderRectChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(RepositionPics));

        // Hide TAP+ overlays during scrollback (they're part of live display, not history)
        Terminal.ScrollbackChanged += (offset) => SetScrollbackOverlayHidden(offset > 0);

        // Status bar update timer (1 second interval, like Android)
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += (_, _) => UpdateStatusBar();

        // Modem lights flicker far faster than the status line updates
        _ledTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        _ledTimer.Tick += (_, _) => UpdateModemLights();
        ApplyModemLightsSetting();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void FocusTerminal()
    {
        Terminal.Focus();
    }

    private DispatcherTimer? _toastTimer;

    /// <summary>Shows a short notice over the bottom of the terminal for two seconds (12.62).</summary>
    public void ShowToast(string message, double seconds = 2)
    {
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _toastTimer.Tick -= HideToast;
        _toastTimer.Tick += HideToast;
        _toastTimer.Start();
    }

    private void HideToast(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        ToastBorder.Visibility = Visibility.Collapsed;
    }

    // ================================================================
    // CRT / scanline post-process
    // ================================================================

    private Effects.CrtShaderEffect? _crtEffect;
    private CrtSettings? _crtSettings;
    private DispatcherTimer? _crtAnimTimer;
    private bool _crtSizeHooked;
    private readonly Stopwatch _crtClock = new();

    /// <summary>
    /// Applies CRT settings to the live terminal. Safe to call at any time —
    /// while connected the change shows on the very next frame.
    /// Passing settings with <see cref="CrtSettings.Enabled"/> false (or a
    /// machine without ps_3_0) removes the effect entirely, so there is no
    /// cost when it is switched off.
    /// </summary>
    public void ApplyCrtSettings(CrtSettings? settings)
    {
        _crtSettings = settings;

        if (settings == null || !settings.Enabled || !Effects.CrtShaderEffect.IsSupported)
        {
            Terminal.Effect = null;
            _crtEffect = null;
            StopCrtAnimation();
            return;
        }

        if (_crtEffect == null)
        {
            _crtEffect = new Effects.CrtShaderEffect();
            Terminal.Effect = _crtEffect;
            if (!_crtSizeHooked)
            {
                Terminal.SizeChanged += OnCrtHostSizeChanged;
                Terminal.RenderRectChanged += OnCrtPictureRectChanged;
                _crtSizeHooked = true;
            }
        }

        _crtEffect.ApplySettings(settings);

        UpdateCrtGeometry();

        if (Effects.CrtShaderEffect.IsAnimated(settings))
            StartCrtAnimation();
        else
            StopCrtAnimation();
    }

    /// <summary>
    /// Tears the effect off the canvas. Used as the recovery path when
    /// applying CRT settings fails, so the terminal stays usable.
    /// </summary>
    public void DisableCrtEffect()
    {
        try
        {
            Terminal.Effect = null;
            _crtEffect = null;
            StopCrtAnimation();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CRT effect teardown failed: {ex}");
        }
    }

    private void OnCrtHostSizeChanged(object sender, SizeChangedEventArgs e) => UpdateCrtGeometry();
    private void OnCrtPictureRectChanged(object? sender, EventArgs e) => UpdateCrtGeometry();

    /// <summary>
    /// Feeds the shader the surface size in real device pixels. Scanline and
    /// grille pitch are specified in output pixels so they stay crisp however
    /// the window is sized or whatever the monitor DPI is.
    /// </summary>
    private void UpdateCrtGeometry()
    {
        if (_crtEffect == null || _crtSettings == null) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double elW = Terminal.ActualWidth;
        double elH = Terminal.ActualHeight;
        double w = Math.Max(1.0, elW * dpi.DpiScaleX);
        double h = Math.Max(1.0, elH * dpi.DpiScaleY);

        // The tube covers the 4:3 (or forced-aspect) picture only, not the black
        // letterbox bands beside or below it — same as Linux/macOS, which draw the
        // CRT pass into the picture rect. A picture that fills the canvas gives
        // (0,0,1,1), i.e. the old whole-element look.
        var pic = Terminal.GetBbsScreenRect();
        var frac = elW > 0 && elH > 0
            ? new Rect(pic.X / elW, pic.Y / elH, pic.Width / elW, pic.Height / elH)
            : new Rect(0, 0, 1, 1);

        _crtEffect.SetOutputGeometry(w, h, frac, _crtSettings.ScanlinePitch);
    }

    /// <summary>Drives the shader's Time uniform for the animated effects.</summary>
    private void StartCrtAnimation()
    {
        if (_crtAnimTimer != null) return;
        _crtClock.Restart();
        _crtAnimTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _crtAnimTimer.Tick += (_, _) =>
        {
            if (_crtEffect != null)
                _crtEffect.Time = _crtClock.Elapsed.TotalSeconds;
        };
        _crtAnimTimer.Start();
    }

    private void StopCrtAnimation()
    {
        _crtAnimTimer?.Stop();
        _crtAnimTimer = null;
        _crtClock.Stop();
    }

    /// <summary>
    /// Toggle TAP+ overlay visibility without destroying state.
    /// When hidden, overlays are collapsed but state is preserved.
    /// When shown again, active overlays are restored.
    /// </summary>
    public void SetTapPlusHidden(bool hidden)
    {
        _tapPlusHidden = hidden;
        if (hidden)
        {
            BgContainer.Visibility = Visibility.Collapsed;
            for (int i = 0; i < MaxImageChannels; i++)
                _imageChannels[i].Container.Visibility = Visibility.Collapsed;
            LogoContainer.Visibility = Visibility.Collapsed;
            VideoContainer.Visibility = Visibility.Collapsed;
            Visualizer.Hide();
        }
        else if (!_scrollbackOverlayHidden)
        {
            // Only restore if not currently in scrollback
            if (_bgActive) BgContainer.Visibility = Visibility.Visible;
            for (int i = 0; i < MaxImageChannels; i++)
                if (_imageChannels[i].Active)
                    _imageChannels[i].Container.Visibility = Visibility.Visible;
            if (_logoActive) LogoContainer.Visibility = Visibility.Visible;
            if (_videoActive) VideoContainer.Visibility = Visibility.Visible;
            if (_vizActive)
                ShowVisualizer(_vizRow, _vizCol, _vizCellW, _vizCellH, _vizStyle);
        }
    }

    /// <summary>
    /// Hide/show TAP+ overlays during scrollback without affecting the menu toggle state.
    /// </summary>
    private void SetScrollbackOverlayHidden(bool hidden)
    {
        if (_scrollbackOverlayHidden == hidden) return;
        _scrollbackOverlayHidden = hidden;
        // Pic slots go with the live screen too (whatever TAP+'s own toggle says)
        for (int i = 0; i < MaxPicSlots; i++)
            if (_picSlots[i].Active)
                _picSlots[i].Container.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        // Don't touch overlays if user has them hidden via menu
        if (_tapPlusHidden) return;

        if (hidden)
        {
            BgContainer.Visibility = Visibility.Collapsed;
            for (int i = 0; i < MaxImageChannels; i++)
                _imageChannels[i].Container.Visibility = Visibility.Collapsed;
            LogoContainer.Visibility = Visibility.Collapsed;
            VideoContainer.Visibility = Visibility.Collapsed;
            Visualizer.Hide();
        }
        else
        {
            if (_bgActive) BgContainer.Visibility = Visibility.Visible;
            for (int i = 0; i < MaxImageChannels; i++)
                if (_imageChannels[i].Active)
                    _imageChannels[i].Container.Visibility = Visibility.Visible;
            if (_logoActive) LogoContainer.Visibility = Visibility.Visible;
            if (_videoActive) VideoContainer.Visibility = Visibility.Visible;
            if (_vizActive)
                ShowVisualizer(_vizRow, _vizCol, _vizCellW, _vizCellH, _vizStyle);
        }
    }

    public void SetFontData(byte[] fontData)
    {
        Terminal.SetFontData(fontData);
    }

    /// <summary>
    /// Show the connecting overlay with BBS name.
    /// </summary>
    public void ShowConnecting(string bbsName)
    {
        ConnectingText.Text = $"Connecting to {bbsName}...";
        ResetConnectLog();
        ConnectLogLines.Children.Clear();
        ConnectStatusText.Text = string.Empty;
        ConnectingOverlay.Visibility = Visibility.Visible;
    }

    private const int MaxConnectLogLines = 300;
    private static readonly FontFamily ConnectLogFont = new("Consolas");
    private static readonly Brush ConnectLogCommandBrush = FrozenBrush(0xFF, 0xAA, 0x00);
    private static readonly Brush ConnectLogInfoBrush = FrozenBrush(0x55, 0xDD, 0x55);
    private static readonly Brush ConnectLogSuccessBrush = FrozenBrush(0x33, 0xFF, 0x33);
    private static readonly Brush ConnectLogErrorBrush = FrozenBrush(0xFF, 0x55, 0x55);

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // Lines type out one at a time, like terminal output, instead of appearing all at once
    private readonly Queue<(string Text, Brush Brush)> _connectLogQueue = new();
    private DispatcherTimer? _connectLogTimer;
    private TextBlock? _connectLogTypingLine;
    private string _connectLogTypingText = string.Empty;
    private int _connectLogTypingPos;
    private TaskCompletionSource? _connectLogTyped;

    /// <summary>Queues a line for the connecting overlay's log; it types out after any lines ahead of it.</summary>
    public void AppendConnectLog(string text, ConnectionTracer.LineKind kind)
    {
        var brush = kind switch
        {
            ConnectionTracer.LineKind.Command => ConnectLogCommandBrush,
            ConnectionTracer.LineKind.Success => ConnectLogSuccessBrush,
            ConnectionTracer.LineKind.Error => ConnectLogErrorBrush,
            _ => ConnectLogInfoBrush
        };
        _connectLogQueue.Enqueue((kind == ConnectionTracer.LineKind.Command ? "> " + text : text, brush));

        if (_connectLogTimer == null)
        {
            _connectLogTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
            _connectLogTimer.Tick += (_, _) => TypeConnectLog();
            _connectLogTimer.Start();
        }
    }

    /// <summary>
    /// Completes once every queued log line has finished typing, or after <paramref name="maxWait"/>, whichever comes
    /// first. Lets a successful connect finish showing the log (ending on CONNECT) before the overlay closes.
    /// </summary>
    public Task WhenConnectLogTypedAsync(TimeSpan maxWait)
    {
        if (_connectLogTimer == null)
            return Task.CompletedTask;
        _connectLogTyped ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return Task.WhenAny(_connectLogTyped.Task, Task.Delay(maxWait));
    }

    private void TypeConnectLog()
    {
        // A few characters per tick, faster when lines are backing up (SSH can report several at once)
        int budget = 3 + _connectLogQueue.Count * 3;
        while (budget > 0)
        {
            if (_connectLogTypingLine == null)
            {
                if (!_connectLogQueue.TryDequeue(out var next))
                {
                    StopConnectLogTyping();
                    break;
                }
                _connectLogTypingText = next.Text;
                _connectLogTypingPos = 0;
                _connectLogTypingLine = new TextBlock
                {
                    FontFamily = ConnectLogFont,
                    FontSize = 15,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = next.Brush,
                    Margin = new Thickness(0, 0, 0, 2)
                };
                ConnectLogLines.Children.Add(_connectLogTypingLine);
                while (ConnectLogLines.Children.Count > MaxConnectLogLines)
                    ConnectLogLines.Children.RemoveAt(0);
            }

            int take = Math.Min(budget, _connectLogTypingText.Length - _connectLogTypingPos);
            _connectLogTypingPos += take;
            budget -= take;

            bool lineDone = _connectLogTypingPos >= _connectLogTypingText.Length;
            _connectLogTypingLine.Text = _connectLogTypingText[.._connectLogTypingPos] + (lineDone ? string.Empty : "█");
            if (lineDone)
                _connectLogTypingLine = null;
        }
        ConnectLogScroll.ScrollToEnd();
    }

    private void StopConnectLogTyping()
    {
        _connectLogTimer?.Stop();
        _connectLogTimer = null;
        _connectLogTyped?.TrySetResult();
        _connectLogTyped = null;
    }

    /// <summary>Drops any untyped lines and stops the typing (the overlay is being shown fresh or hidden).</summary>
    private void ResetConnectLog()
    {
        _connectLogQueue.Clear();
        _connectLogTypingLine = null;
        StopConnectLogTyping();
    }

    /// <summary>The live status line under the log: current stage and how long it has been there.</summary>
    public void SetConnectStatus(string text) => ConnectStatusText.Text = text;

    /// <summary>
    /// Hide the connecting overlay and start the status bar.
    /// </summary>
    public void ShowConnected(SavedConnection connection)
    {
        ConnectingOverlay.Visibility = Visibility.Collapsed;
        ResetConnectLog();

        // Set status bar fields
        string protocol = connection.Protocol.ToString().ToUpper();
        StatusName.Text = $"{connection.Name} ({protocol})";

        var (cols, rows) = ConnectionManager.GetScreenModeDimensions(connection.ScreenMode);
        StatusMode.Text = $"{cols}x{rows}";

        _connectTime = DateTime.UtcNow;
        StatusTime.Text = "00:00:00";
        StatusBytes.Text = "\u2191 0  \u2193 0";

        _statusTimer.Start();

        _ledLastRx = _ledLastTx = 0;
        _rxLitUntil = _txLitUntil = 0;
        ApplyModemLightsSetting();
        _ledTimer.Start();
    }

    /// <summary>
    /// Hide the connecting overlay (e.g. on cancel or failure).
    /// </summary>
    public void HideConnecting()
    {
        ConnectingOverlay.Visibility = Visibility.Collapsed;
        ResetConnectLog();
        _statusTimer.Stop();
        _ledTimer.Stop();
        ModemPanel.AllOff();
        StatusName.Text = string.Empty;
        StatusTime.Text = string.Empty;
        StatusMode.Text = string.Empty;
        StatusBytes.Text = string.Empty;
    }

    private void UpdateStatusBar()
    {
        if (!_viewModel.IsConnected) return;

        // Connection duration
        var elapsed = DateTime.UtcNow - _connectTime;
        StatusTime.Text = elapsed.ToString(@"hh\:mm\:ss");

        // Bytes sent/received
        var (sent, received, _) = _viewModel.ConnectionManager.GetConnectionStats();
        StatusBytes.Text = $"\u2191 {FormatBytes(sent)}  \u2193 {FormatBytes(received)}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):F1}M";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:F1}K";
        return $"{bytes}B";
    }

    /// <summary>Shows or hides the modem lights per the setting.</summary>
    public void ApplyModemLightsSetting() =>
        ModemPanel.Visibility = App.SettingsService.Settings.ShowModemLights ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// One tick of the modem lights: RD / SD light when their byte counter moved (flickering while data flows, held
    /// briefly after), CD and OH while connected, HS at 9600 bps and up (or full speed), TR and MR while a session is up.
    /// </summary>
    private void UpdateModemLights()
    {
        if (!_viewModel.IsConnected)
        {
            _ledTimer.Stop();
            ModemPanel.AllOff();
            return;
        }
        if (ModemPanel.Visibility != Visibility.Visible)
            return;

        var cm = _viewModel.ConnectionManager;
        var (sent, received, _) = cm.GetConnectionStats();
        long now = Environment.TickCount64;

        bool rxMoved = received != _ledLastRx;
        bool txMoved = sent != _ledLastTx;
        _ledLastRx = received;
        _ledLastTx = sent;
        if (rxMoved)
            _rxLitUntil = now + 90;
        if (txMoved)
            _txLitUntil = now + 90;

        // A real RD light flickers with each burst, so skip the odd tick while data keeps coming
        bool rd = rxMoved ? Random.Shared.Next(4) != 0 : now < _rxLitUntil;
        bool sd = txMoved ? Random.Shared.Next(4) != 0 : now < _txLitUntil;

        int bps = cm.EffectiveBaud;
        bool highSpeed = bps == 0 || bps >= 9600;
        ModemPanel.Set(hs: highSpeed, aa: false, cd: true, oh: true, rd: rd, sd: sd, tr: true, mr: true);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Re-hook events that were unhooked in OnUnloaded
        // (remove first to avoid double-subscription on first load)
        Terminal.InputGenerated -= OnTerminalInput;
        _viewModel.ScreenUpdatedEvent -= OnScreenUpdated;
        _viewModel.ConnectionManager.FontChanged -= OnFontChanged;
        _viewModel.TapPlusCommandReceived -= OnTapPlusCommand;
        _viewModel.ConnectionManager.PicCommandReceived -= OnPicCommand;
        Terminal.InputGenerated += OnTerminalInput;
        _viewModel.ScreenUpdatedEvent += OnScreenUpdated;
        _viewModel.ConnectionManager.FontChanged += OnFontChanged;
        _viewModel.TapPlusCommandReceived += OnTapPlusCommand;
        _viewModel.ConnectionManager.PicCommandReceived += OnPicCommand;

        FocusTerminal();
    }

    private void OnTerminalInput(byte[] data)
    {
        if (_viewModel.IsConnected)
        {
            _viewModel.ConnectionManager.SendData(data);

            // A keystroke or a key's escape sequence clicks; a paste arrives as one long run and doesn't
            if (data.Length <= 8)
                App.KeyClickService.Play(space: data.Length == 1 && data[0] == 0x20);
        }
    }

    private void OnScreenUpdated()
    {
        var cm = _viewModel.ConnectionManager;

        // Update palette
        Terminal.UpdatePalette(cm.Palette);

        // Update screen
        int width = cm.ScreenWidth;
        int height = cm.ScreenHeight;
        int cursorX = cm.CursorX;
        int cursorY = cm.CursorY;
        // UserHideCursor is the right-click "Hide Cursor" toggle. ANDed in here rather than
        // in the canvas so the BBS's own cursor state still wins when it hides it.
        bool cursorVisible = cm.CursorVisible && !Terminal.UserHideCursor;
        int cursorType = cm.CursorType;
        int cursorStart = cm.CursorStart;
        int cursorEnd = cm.CursorEnd;
        int cursorBlinks = cm.CursorBlinks;
        int ciolibFg = cm.CiolibFg;

        // Log cursor type changes for diagnostics
        if (cursorType != _lastLoggedCursorType)
        {
            string[] names = { "NOCURSOR", "SOLIDCURSOR", "NORMALCURSOR" };
            string name = cursorType >= 0 && cursorType <= 2 ? names[cursorType] : "?";
            Debug.WriteLine($"TerminalView: cursor type changed to {name}({cursorType}), visible={cursorVisible} start={cursorStart} end={cursorEnd} blinks={cursorBlinks}");
            _lastLoggedCursorType = cursorType;
        }

        Terminal.UpdateScreen(cm.ScreenBuffer, cm.ScreenFg, cm.ScreenBg, width, height,
                              cursorX, cursorY, cursorVisible, cursorType,
                              cursorStart, cursorEnd, cursorBlinks, ciolibFg);

#if DEBUG
        // Dump raw screen data every 50 updates, keep last 10 rolling files (Debug builds only: two file
        // writes per 50 redraws stall a graphics door)
        _screenUpdateCount++;
        if (_screenUpdateCount % 50 == 1)
        {
            try
            {
                var debugDir = System.IO.Path.Combine(AppSettings.GetAppDataDir(), "debug");
                System.IO.Directory.CreateDirectory(debugDir);

                // Native vmem_cell dump
                var path = System.IO.Path.Combine(debugDir, $"screen_dump_{_dumpIndex}.txt");
                NativeBridge.syncterm_debug_dump_screen(path, 10);

                // C# side dump: packed cells + font info + palette
                var csPath = System.IO.Path.Combine(debugDir, $"cs_dump_{_dumpIndex}.txt");
                DumpCSharpState(csPath, cm.ScreenBuffer, width, height);

                _dumpIndex = (_dumpIndex + 1) % 10;
            }
            catch { }
        }
#endif

        Terminal.RefreshSixelOverlay();
    }

    private void DumpCSharpState(string path, int[] screenBuffer, int width, int height)
    {
        using var f = new System.IO.StreamWriter(path);
        f.WriteLine($"Screen: {width}x{height}");
        f.WriteLine($"ScreenBuffer.Length: {screenBuffer.Length}");
        f.WriteLine($"FontDataHeight: {Terminal.FontDataHeight}");
        f.WriteLine($"HasSixelData: {NativeBridge.syncterm_has_sixel_data()}");
        f.WriteLine($"CurrentFontId: {NativeBridge.syncterm_get_current_font_id()}");
        f.WriteLine($"BitmapSize: {Terminal.BitmapWidth}x{Terminal.BitmapHeight}");

        // Dump font bitmap data for chars 0x2F(/), 0x5F(_), 0xAF(»), 0xDB(█)
        int[] testChars = { 0x2F, 0x5F, 0xAF, 0xDB };
        f.WriteLine("\nFont bitmap data for test characters:");
        foreach (int ch in testChars)
        {
            var rows = Terminal.GetFontRows(ch);
            if (rows == null)
                f.WriteLine($"  ch=0x{ch:X2}: NO FONT DATA");
            else
                f.WriteLine($"  ch=0x{ch:X2}: {string.Join(" ", rows.Select(b => $"{b:X2}"))}");
        }

        // Dump first 3 rows of packed cell data
        int rowsToDump = Math.Min(3, height);
        for (int row = 0; row < rowsToDump; row++)
        {
            f.WriteLine($"\nRow {row} (packed cells):");
            for (int col = 0; col < width; col++)
            {
                int idx = row * width + col;
                if (idx >= screenBuffer.Length) break;
                int cell = screenBuffer[idx];
                int ch2 = cell & 0xFF;
                int attr = (cell >> 8) & 0xFF;
                int fg = (cell >> 16) & 0x7F;
                int bg = (cell >> 24) & 0xFF;
                // Only dump non-space cells to keep output manageable
                if (ch2 != 0x20 || fg != 0 || bg != 0)
                    f.WriteLine($"  [{col:D2}] packed=0x{cell:X8} ch=0x{ch2:X2} attr=0x{attr:X2} fg={fg} bg={bg}");
            }
        }
    }

    private void OnFontChanged(byte[] fontData)
    {
        Dispatcher.BeginInvoke(() =>
        {
            Debug.WriteLine($"TerminalView: reloading font ({fontData.Length} bytes)");
            Terminal.SetFontData(fontData);
        });
    }

    // ================================================================
    // TAP+ Media Commands (image/video/tile overlays)
    // ================================================================

    private void OnTapPlusCommand(string command)
    {
        if (!_viewModel.IsTapPlusEnabled) return;

        var parts = command.Split(';');
        if (parts.Length == 0) return;

        switch (parts[0].ToLowerInvariant())
        {
            // --- Multi-channel image overlays ---
            case "imgshow":
                if (parts.Length >= 2)
                {
                    int ch = parts.Length >= 3 && int.TryParse(parts[2], out int showCh) ? showCh : 0;
                    if (ch >= 0 && ch < MaxImageChannels) ShowImage(parts[1], ch);
                }
                break;
            case "imghide":
                {
                    int ch = parts.Length >= 2 && int.TryParse(parts[1], out int hideCh) ? hideCh : 0;
                    if (ch >= 0 && ch < MaxImageChannels) HideImage(ch);
                }
                break;
            case "imgmove":
                if (parts.Length >= 3 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double imgRow) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double imgCol))
                {
                    int ch = parts.Length >= 4 && int.TryParse(parts[3], out int moveCh) ? moveCh : 0;
                    if (ch >= 0 && ch < MaxImageChannels)
                    {
                        _imageChannels[ch].Row = imgRow;
                        _imageChannels[ch].Col = imgCol;
                        _imageChannels[ch].PositionSet = true;
                        UpdateImagePosition(ch);
                    }
                }
                break;
            case "imgresize":
                if (parts.Length >= 3 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double imgW) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double imgH))
                {
                    int ch = parts.Length >= 4 && int.TryParse(parts[3], out int resizeCh) ? resizeCh : 0;
                    if (ch >= 0 && ch < MaxImageChannels)
                    {
                        _imageChannels[ch].CellW = imgW;
                        _imageChannels[ch].CellH = imgH;
                        _imageChannels[ch].PositionSet = true;
                        UpdateImagePosition(ch);
                    }
                }
                break;
            case "imgset":
                // Two-corner format: imgset;row1;col1;row2;col2[;channel]
                if (parts.Length >= 5 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sRow1) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sCol1) &&
                    double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sRow2) &&
                    double.TryParse(parts[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sCol2))
                {
                    int ch = parts.Length >= 6 && int.TryParse(parts[5], out int setCh) ? setCh : 0;
                    if (ch >= 0 && ch < MaxImageChannels)
                    {
                        _imageChannels[ch].Row = sRow1;
                        _imageChannels[ch].Col = sCol1;
                        _imageChannels[ch].CellW = sCol2 - sCol1 + 1;
                        _imageChannels[ch].CellH = sRow2 - sRow1 + 1;
                        _imageChannels[ch].PositionSet = true;
                        UpdateImagePosition(ch);
                    }
                }
                break;

            // --- Logo overlay (unchanged, separate from channels) ---
            case "logoshow":
                if (parts.Length >= 2) ShowLogo(parts[1]);
                break;
            case "logohide":
                HideLogo();
                break;
            case "logoset":
                if (parts.Length >= 5 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lRow1) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lCol1) &&
                    double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lRow2) &&
                    double.TryParse(parts[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lCol2))
                {
                    _logoRow = lRow1;
                    _logoCol = lCol1;
                    _logoCellW = lCol2 - lCol1 + 1;
                    _logoCellH = lRow2 - lRow1 + 1;
                    UpdateLogoPosition();
                }
                break;

            // --- Video overlay ---
            case "seek":
                if (parts.Length >= 2 && int.TryParse(parts[1], out int seekMs) && _videoActive && _mediaPlayer != null)
                {
                    try { _mediaPlayer.Time = Math.Max(0, seekMs); }
                    catch { /* ignore */ }
                }
                break;
            case "play":
                if (parts.Length >= 2) TryPlayVideo(parts[1]);
                break;
            case "stop":
                if (parts.Length >= 2 && int.TryParse(parts[1], out int stopCh) && stopCh >= 0 && stopCh < MaxImageChannels)
                {
                    HideImage(stopCh);
                }
                else
                {
                    for (int i = 0; i < MaxImageChannels; i++) HideImage(i);
                    HideVideo();
                    HideVisualizer();
                }
                break;
            case "stopall":
                StopAllTapPlus();
                break;
            case "video":
                if (parts.Length >= 2 && parts[1] == "on")
                {
                    if (parts.Length >= 6 &&
                        double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vRow1) &&
                        double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vCol1) &&
                        double.TryParse(parts[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vRow2) &&
                        double.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vCol2))
                    {
                        _videoRow = vRow1;
                        _videoCol = vCol1;
                        _videoCellW = vCol2 - vCol1 + 1;
                        _videoCellH = vRow2 - vRow1 + 1;
                        UpdateVideoPosition();
                    }
                    if (_videoActive && !_tapPlusHidden)
                        VideoContainer.Visibility = Visibility.Visible;
                }
                else if (parts.Length >= 2 && parts[1] == "off")
                    VideoContainer.Visibility = Visibility.Collapsed;
                break;
            case "videomove":
                if (parts.Length >= 3 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vmRow) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vmCol))
                {
                    _videoRow = vmRow;
                    _videoCol = vmCol;
                    UpdateVideoPosition();
                }
                break;
            case "videoset":
                if (parts.Length >= 5 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vsRow1) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vsCol1) &&
                    double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vsRow2) &&
                    double.TryParse(parts[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vsCol2))
                {
                    _videoRow = vsRow1;
                    _videoCol = vsCol1;
                    _videoCellW = vsCol2 - vsCol1 + 1;
                    _videoCellH = vsRow2 - vsRow1 + 1;
                    UpdateVideoPosition();
                }
                break;

            // --- Visualizer ---
            case "visualizer":
                if (parts.Length >= 2 && parts[1] == "on")
                {
                    double vizRow = 1, vizCol = 1;
                    double vizW = Terminal.Columns, vizH = Terminal.Rows;
                    string vizStyle = "bars";
                    if (parts.Length >= 6 &&
                        double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vzRow1) &&
                        double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vzCol1) &&
                        double.TryParse(parts[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vzRow2) &&
                        double.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vzCol2))
                    {
                        vizRow = vzRow1;
                        vizCol = vzCol1;
                        vizW = vzCol2 - vzCol1 + 1;
                        vizH = vzRow2 - vzRow1 + 1;
                        if (parts.Length >= 7) vizStyle = parts[6];
                    }
                    ShowVisualizer(vizRow, vizCol, vizW, vizH, vizStyle);
                }
                else if (parts.Length >= 2 && parts[1] == "off")
                {
                    HideVisualizer();
                }
                break;

            // --- Background image underlay ---
            case "bgshow":
                if (parts.Length >= 2) ShowBackground(parts[1]);
                break;
            case "bgset":
                if (parts.Length >= 5 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double bgR1) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double bgC1) &&
                    double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double bgR2) &&
                    double.TryParse(parts[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double bgC2))
                {
                    _bgRow = bgR1;
                    _bgCol = bgC1;
                    _bgCellW = bgC2 - bgC1 + 1;
                    _bgCellH = bgR2 - bgR1 + 1;
                    Terminal.SetBackgroundRegion((int)bgR1, (int)bgC1, (int)bgR2, (int)bgC2);
                    UpdateBackgroundPosition();
                }
                break;
            case "bghide":
                HideBackground();
                break;
            case "bgopacity":
                if (parts.Length >= 2 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double bgOp))
                {
                    BgContainer.Opacity = Math.Clamp(bgOp, 0.0, 1.0);
                }
                break;

            // --- Tile atlas system ---
            case "tileset":
                // tileset;filename;tileW;tileH
                if (parts.Length >= 4 &&
                    int.TryParse(parts[2], out int tileW) &&
                    int.TryParse(parts[3], out int tileH))
                {
                    LoadTileset(parts[1], tileW, tileH);
                }
                break;
            case "tilemap":
                // tilemap;r1;c1;r2;c2
                if (parts.Length >= 5 &&
                    int.TryParse(parts[1], out int tmR1) &&
                    int.TryParse(parts[2], out int tmC1) &&
                    int.TryParse(parts[3], out int tmR2) &&
                    int.TryParse(parts[4], out int tmC2))
                {
                    Terminal.SetTileRegion(tmR1, tmC1, tmR2, tmC2);
                }
                break;
            case "tile":
                // tile;screenRow;screenCol;spriteId
                if (parts.Length >= 4 &&
                    int.TryParse(parts[1], out int tRow) &&
                    int.TryParse(parts[2], out int tCol) &&
                    int.TryParse(parts[3], out int tId))
                {
                    Terminal.SetTile(tRow, tCol, tId);
                }
                break;
            case "tiles":
                // tiles;row;startCol;id1,id2,id3,...
                if (parts.Length >= 4 &&
                    int.TryParse(parts[1], out int tsRow) &&
                    int.TryParse(parts[2], out int tsStartCol))
                {
                    var ids = parts[3].Split(',')
                        .Select(s => int.TryParse(s.Trim(), out int v) ? v : -1)
                        .ToArray();
                    Terminal.SetTileRow(tsRow, tsStartCol, ids);
                }
                break;
            case "tilefill":
                // tilefill;r1;c1;r2;c2;spriteId
                if (parts.Length >= 6 &&
                    int.TryParse(parts[1], out int tfR1) &&
                    int.TryParse(parts[2], out int tfC1) &&
                    int.TryParse(parts[3], out int tfR2) &&
                    int.TryParse(parts[4], out int tfC2) &&
                    int.TryParse(parts[5], out int tfId))
                {
                    Terminal.FillTiles(tfR1, tfC1, tfR2, tfC2, tfId);
                }
                break;
            case "tileopacity":
                if (parts.Length >= 2 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double tileOp))
                {
                    Terminal.SetTileOpacity(tileOp);
                }
                break;
            case "tilemapclear":
                Terminal.ClearTiles();
                break;
            case "tilescale":
                if (parts.Length >= 2 && int.TryParse(parts[1], out int ts))
                {
                    Terminal.SetTileScale(ts);
                }
                break;
            case "tilebegin":
                Terminal.TileBeginBatch();
                break;
            case "tileend":
                Terminal.TileEndBatch();
                break;
            case "tilerle":
                // tilerle;row;startCol;id,count[,id,count,...]
                if (parts.Length >= 4 &&
                    int.TryParse(parts[1], out int rleRow) &&
                    int.TryParse(parts[2], out int rleStartCol))
                {
                    var tokens = parts[3].Split(',')
                        .Select(s => int.TryParse(s.Trim(), out int v) ? v : -1)
                        .ToArray();
                    if (tokens.Length >= 2 && tokens.Length % 2 == 0)
                        Terminal.TileRle(rleRow, rleStartCol, tokens);
                }
                break;
            case "tilescroll":
                // tilescroll;dx;dy
                if (parts.Length >= 3 &&
                    int.TryParse(parts[1], out int scrollDx) &&
                    int.TryParse(parts[2], out int scrollDy))
                {
                    Terminal.TileScroll(scrollDx, scrollDy);
                }
                break;
            case "tilecopy":
                // tilecopy;srcRow;srcCol;dstRow;dstCol;width;height
                if (parts.Length >= 7 &&
                    int.TryParse(parts[1], out int cpSrcRow) &&
                    int.TryParse(parts[2], out int cpSrcCol) &&
                    int.TryParse(parts[3], out int cpDstRow) &&
                    int.TryParse(parts[4], out int cpDstCol) &&
                    int.TryParse(parts[5], out int cpW) &&
                    int.TryParse(parts[6], out int cpH))
                {
                    Terminal.TileCopy(cpSrcRow, cpSrcCol, cpDstRow, cpDstCol, cpW, cpH);
                }
                break;
            case "tileswap":
                // tileswap;id1;id2
                if (parts.Length >= 3 &&
                    int.TryParse(parts[1], out int swapId1) &&
                    int.TryParse(parts[2], out int swapId2))
                {
                    Terminal.TileSwap(swapId1, swapId2);
                }
                break;
            case "tilesetswap":
                // tilesetswap;displayName;tileWidth;tileHeight — hot-swap atlas, keep grid
                if (parts.Length >= 4 &&
                    int.TryParse(parts[2], out int swTileW) &&
                    int.TryParse(parts[3], out int swTileH))
                {
                    LoadTileset(parts[1], swTileW, swTileH);
                }
                break;

            // --- TAP+ capability query (BBS → Client → BBS response) ---
            case "tapquery":
                SendTapReply();
                break;
        }
    }

    private void SendTapReply()
    {
        var data = System.Text.Encoding.ASCII.GetBytes("\x1b]800;tapreply\x1b\\");
        _viewModel.ConnectionManager.SendData(data);
    }

    // ================================================================
    // Multi-Channel Image Overlays
    // ================================================================

    private async void ShowImage(string displayName, int channel)
    {
        if (channel == 0) HideVideo(); // Legacy behavior: imgshow on ch0 hides video

        var filePath = _viewModel.ResolveMediaFile(displayName);

        // Wait for download if not yet cached
        if (filePath == null)
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(250);
                filePath = _viewModel.ResolveMediaFile(displayName);
                if (filePath != null) break;
            }
            if (filePath == null) return;
        }

        try
        {
            var ch = _imageChannels[channel];
            var uri = new Uri(filePath);
            bool isGif = Path.GetExtension(filePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

            if (isGif)
            {
                var bitmapImg = new BitmapImage();
                bitmapImg.BeginInit();
                bitmapImg.CacheOption = BitmapCacheOption.OnLoad;
                bitmapImg.UriSource = uri;
                bitmapImg.EndInit();
                ImageBehavior.SetAnimatedSource(ch.ImageControl, bitmapImg);
            }
            else
            {
                ImageBehavior.SetAnimatedSource(ch.ImageControl, null);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = uri;
                bitmap.EndInit();
                ch.ImageControl.Source = bitmap;
            }

            // Set default 80% centered position unless imgset/imgmove/imgresize already set it
            if (!ch.PositionSet)
            {
                int cols = Terminal.Columns;
                int rows = Terminal.Rows;
                if (cols > 0 && rows > 0)
                {
                    ch.CellW = cols * 0.8;
                    ch.CellH = rows * 0.8;
                    ch.Col = (cols - ch.CellW) / 2.0 + 1;
                    ch.Row = (rows - ch.CellH) / 2.0 + 1;
                }
            }
            if (!_tapPlusHidden)
                ch.Container.Visibility = Visibility.Visible;
            ch.Active = true;
            UpdateImagePosition(channel);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TerminalView: Error loading image on channel {channel}: {ex.Message}");
        }
    }

    private void HideImage(int channel)
    {
        var ch = _imageChannels[channel];
        if (!ch.Active) return;
        ch.Container.Visibility = Visibility.Collapsed;
        ImageBehavior.SetAnimatedSource(ch.ImageControl, null);
        ch.ImageControl.Source = null;
        ch.Active = false;
        ch.PositionSet = false;
    }

    private void UpdateImagePosition(int channel)
    {
        var ch = _imageChannels[channel];
        if (!ch.Active) return;

        var bbsRect = Terminal.GetBbsScreenRect();
        int cols = Terminal.Columns;
        int rows = Terminal.Rows;
        if (cols <= 0 || rows <= 0) return;

        double cellPixelW = bbsRect.Width / cols;
        double cellPixelH = bbsRect.Height / rows;
        var cellRect = TapCoordinateMapper.CellsToPixels(ch.Row, ch.Col, ch.CellW, ch.CellH, cellPixelW, cellPixelH);

        // Compute aspect-ratio-preserved fit
        double contentW = 0, contentH = 0;
        if (ch.ImageControl.Source is BitmapSource bmp)
        {
            contentW = bmp.PixelWidth;
            contentH = bmp.PixelHeight;
        }

        if (contentW > 0 && contentH > 0)
        {
            double scaleW = cellRect.Width / contentW;
            double scaleH = cellRect.Height / contentH;
            double scale = Math.Min(scaleW, scaleH);
            double fitW = contentW * scale;
            double fitH = contentH * scale;
            double offsetX = (cellRect.Width - fitW) / 2.0;
            double offsetY = (cellRect.Height - fitH) / 2.0;

            ch.Container.Width = fitW;
            ch.Container.Height = fitH;
            ch.Container.Margin = new Thickness(
                bbsRect.X + cellRect.Left + offsetX,
                bbsRect.Y + cellRect.Top + offsetY,
                0, 0);
        }
        else
        {
            ch.Container.Width = cellRect.Width;
            ch.Container.Height = cellRect.Height;
            ch.Container.Margin = new Thickness(bbsRect.X + cellRect.Left, bbsRect.Y + cellRect.Top, 0, 0);
        }
    }

    // ================================================================
    // TERMinator:Pic slots (Rainwire's pictures, native/pic_bridge.c)
    // ================================================================

    /// <summary>From the poll thread; handled on the UI thread in the order the board sent them.</summary>
    private void OnPicCommand(string command) => Dispatcher.BeginInvoke(() => HandlePicCommand(command));

    /// <summary>
    /// "Show;id=n;rect=r1,c1,r2,c2;path=..." (the native side checked the name and found the file in the board's
    /// cache), "Hide;id=n", or "HideAll" (also queued by a full screen clear, in stream order).
    /// </summary>
    private void HandlePicCommand(string command)
    {
        if (command == "HideAll")
        {
            HideAllPics();
            return;
        }
        if (command.StartsWith("Hide;id=", StringComparison.Ordinal))
        {
            if (int.TryParse(command.AsSpan(8), out int hideId) && hideId >= 0 && hideId < MaxPicSlots)
                HidePic(hideId);
            return;
        }
        if (!command.StartsWith("Show;", StringComparison.Ordinal))
            return;
        // Queued just before the call ended: the disconnect has cleared the slots already
        if (_viewModel.ConnectionManager.State == ConnectionState.Disconnected)
            return;

        // path= is last and runs to the end (a folder name may hold ';')
        int pathAt = command.IndexOf(";path=", StringComparison.Ordinal);
        if (pathAt < 0) return;
        string path = command[(pathAt + 6)..];
        int id = -1;
        int[]? rect = null;
        foreach (var part in command[5..pathAt].Split(';'))
        {
            if (part.StartsWith("id=", StringComparison.Ordinal) && int.TryParse(part.AsSpan(3), out int n))
                id = n;
            else if (part.StartsWith("rect=", StringComparison.Ordinal))
            {
                var nums = part[5..].Split(',');
                if (nums.Length == 4 && nums.All(x => int.TryParse(x, out _)))
                    rect = nums.Select(int.Parse).ToArray();
            }
        }
        if (id < 0 || id >= MaxPicSlots || rect == null || path.Length == 0)
            return;
        ShowPic(id, path, rect[0], rect[1], rect[2], rect[3]);
    }

    private void ShowPic(int id, string path, int row1, int col1, int row2, int col2)
    {
        var slot = _picSlots[id];
        try
        {
            string full = Path.GetFullPath(path);
            if (!File.Exists(full)) return;

            // OnLoad reads the whole file now, so the cache file isn't held open (the board may store it again)
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(full);
            bitmap.EndInit();

            // A Show on a busy slot replaces it
            ImageBehavior.SetAnimatedSource(slot.ImageControl, null);
            slot.ImageControl.Source = null;
            if (Path.GetExtension(full).Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                // An animated GIF loops forever whatever its own loop count says; one frame just shows still
                ImageBehavior.SetRepeatBehavior(slot.ImageControl, System.Windows.Media.Animation.RepeatBehavior.Forever);
                ImageBehavior.SetAnimatedSource(slot.ImageControl, bitmap);
            }
            else
            {
                slot.ImageControl.Source = bitmap;
            }

            slot.PixelW = bitmap.PixelWidth;
            slot.PixelH = bitmap.PixelHeight;
            slot.Row1 = row1;
            slot.Col1 = col1;
            slot.Row2 = row2;
            slot.Col2 = col2;
            slot.Active = true;
            slot.Container.Visibility = _scrollbackOverlayHidden ? Visibility.Collapsed : Visibility.Visible;
            UpdatePicPosition(id);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TerminalView: Pic slot {id} couldn't load {path}: {ex.Message}");
            HidePic(id);
        }
    }

    private void HidePic(int id)
    {
        var slot = _picSlots[id];
        if (!slot.Active) return;
        slot.Container.Visibility = Visibility.Collapsed;
        ImageBehavior.SetAnimatedSource(slot.ImageControl, null);
        slot.ImageControl.Source = null;
        slot.Active = false;
    }

    /// <summary>Hides every Pic slot: HideAll, a full screen clear, and disconnect.</summary>
    public void HideAllPics()
    {
        for (int i = 0; i < MaxPicSlots; i++) HidePic(i);
    }

    private void RepositionPics()
    {
        for (int i = 0; i < MaxPicSlots; i++)
            UpdatePicPosition(i);
    }

    /// <summary>Fits the picture inside its cell rect keeping its aspect, centred (as TAP+'s UpdateImagePosition).</summary>
    private void UpdatePicPosition(int id)
    {
        var slot = _picSlots[id];
        if (!slot.Active) return;

        var bbsRect = Terminal.GetBbsScreenRect();
        int cols = Terminal.Columns;
        int rows = Terminal.Rows;
        if (cols <= 0 || rows <= 0) return;

        double cellPixelW = bbsRect.Width / cols;
        double cellPixelH = bbsRect.Height / rows;
        var cellRect = TapCoordinateMapper.CellsToPixels(slot.Row1, slot.Col1, slot.Col2 - slot.Col1 + 1,
            slot.Row2 - slot.Row1 + 1, cellPixelW, cellPixelH);

        double fitW = cellRect.Width, fitH = cellRect.Height;
        if (slot.PixelW > 0 && slot.PixelH > 0)
        {
            // Fit as if cells were 8x16 (how the board draws the still under it), then stretch with the
            // screen: on cells taller than 1:2 an aspect fit sat lower and left the art's edge rows showing.
            double picW = slot.PixelW * cellPixelW / 8.0, picH = slot.PixelH * cellPixelH / 16.0;
            double scale = Math.Min(cellRect.Width / picW, cellRect.Height / picH);
            fitW = picW * scale;
            fitH = picH * scale;
        }
        slot.Container.Width = fitW;
        slot.Container.Height = fitH;
        slot.Container.Margin = new Thickness(
            bbsRect.X + cellRect.Left + (cellRect.Width - fitW) / 2.0,
            bbsRect.Y + cellRect.Top + (cellRect.Height - fitH) / 2.0,
            0, 0);
    }

    // ================================================================
    // Background Image Underlay (supports animated GIF)
    // ================================================================

    private async void ShowBackground(string displayName)
    {
        var filePath = _viewModel.ResolveMediaFile(displayName);

        if (filePath == null)
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(250);
                filePath = _viewModel.ResolveMediaFile(displayName);
                if (filePath != null) break;
            }
            if (filePath == null) return;
        }

        try
        {
            var uri = new Uri(filePath);
            bool isGif = Path.GetExtension(filePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

            if (isGif)
            {
                var bitmapImg = new BitmapImage();
                bitmapImg.BeginInit();
                bitmapImg.CacheOption = BitmapCacheOption.OnLoad;
                bitmapImg.UriSource = uri;
                bitmapImg.EndInit();
                ImageBehavior.SetAnimatedSource(BgOverlay, bitmapImg);
            }
            else
            {
                ImageBehavior.SetAnimatedSource(BgOverlay, null);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = uri;
                bitmap.EndInit();
                BgOverlay.Source = bitmap;
            }

            _bgActive = true;
            Terminal.SetBackgroundActive(true);
            if (!_tapPlusHidden)
                BgContainer.Visibility = Visibility.Visible;
            UpdateBackgroundPosition();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TerminalView: Error loading background: {ex.Message}");
        }
    }

    private void HideBackground()
    {
        if (!_bgActive) return;
        BgContainer.Visibility = Visibility.Collapsed;
        ImageBehavior.SetAnimatedSource(BgOverlay, null);
        BgOverlay.Source = null;
        BgContainer.Opacity = 1.0;
        _bgActive = false;
        Terminal.SetBackgroundActive(false);
    }

    private void UpdateBackgroundPosition()
    {
        if (!_bgActive) return;

        var bbsRect = Terminal.GetBbsScreenRect();
        int cols = Terminal.Columns;
        int rows = Terminal.Rows;
        if (cols <= 0 || rows <= 0) return;

        double cellPixelW = bbsRect.Width / cols;
        double cellPixelH = bbsRect.Height / rows;
        var rect = TapCoordinateMapper.CellsToPixels(_bgRow, _bgCol, _bgCellW, _bgCellH, cellPixelW, cellPixelH);

        BgContainer.Width = rect.Width;
        BgContainer.Height = rect.Height;
        BgContainer.Margin = new Thickness(bbsRect.X + rect.Left, bbsRect.Y + rect.Top, 0, 0);
    }

    // ================================================================
    // Tile Atlas System
    // ================================================================

    private async void LoadTileset(string displayName, int tileW, int tileH)
    {
        var filePath = _viewModel.ResolveMediaFile(displayName);

        if (filePath == null)
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(250);
                filePath = _viewModel.ResolveMediaFile(displayName);
                if (filePath != null) break;
            }
            if (filePath == null) return;
        }

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(filePath);
            bitmap.EndInit();
            bitmap.Freeze();
            Terminal.SetTileAtlas(bitmap, tileW, tileH);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TerminalView: Error loading tileset: {ex.Message}");
        }
    }

    // ================================================================
    // Logo Overlay (unchanged)
    // ================================================================

    private async void ShowLogo(string displayName)
    {
        var filePath = _viewModel.ResolveMediaFile(displayName);

        if (filePath == null)
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(250);
                filePath = _viewModel.ResolveMediaFile(displayName);
                if (filePath != null) break;
            }
            if (filePath == null) return;
        }

        try
        {
            bool isGif = Path.GetExtension(filePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

            if (isGif)
            {
                var bitmapImg = new BitmapImage();
                bitmapImg.BeginInit();
                bitmapImg.CacheOption = BitmapCacheOption.OnLoad;
                bitmapImg.UriSource = new Uri(filePath);
                bitmapImg.EndInit();
                ImageBehavior.SetAnimatedSource(LogoOverlay, bitmapImg);
            }
            else
            {
                ImageBehavior.SetAnimatedSource(LogoOverlay, null);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(filePath);
                bitmap.EndInit();
                LogoOverlay.Source = bitmap;
            }

            if (!_tapPlusHidden)
                LogoContainer.Visibility = Visibility.Visible;
            _logoActive = true;
            UpdateLogoPosition();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TerminalView: Error loading logo: {ex.Message}");
        }
    }

    private void HideLogo()
    {
        if (!_logoActive) return;
        LogoContainer.Visibility = Visibility.Collapsed;
        ImageBehavior.SetAnimatedSource(LogoOverlay, null);
        LogoOverlay.Source = null;
        _logoActive = false;
    }

    private void UpdateLogoPosition()
    {
        if (!_logoActive) return;

        var bbsRect = Terminal.GetBbsScreenRect();
        int cols = Terminal.Columns;
        int rows = Terminal.Rows;
        if (cols <= 0 || rows <= 0) return;

        double cellPixelW = bbsRect.Width / cols;
        double cellPixelH = bbsRect.Height / rows;
        var rect = TapCoordinateMapper.CellsToPixels(_logoRow, _logoCol, _logoCellW, _logoCellH, cellPixelW, cellPixelH);

        LogoContainer.Width = rect.Width;
        LogoContainer.Height = rect.Height;
        LogoContainer.Margin = new Thickness(bbsRect.X + rect.Left, bbsRect.Y + rect.Top, 0, 0);
    }

    // ================================================================
    // Video Overlay
    // ================================================================

    private async void TryPlayVideo(string displayName)
    {
        var filePath = _viewModel.ResolveMediaFile(displayName);

        if (filePath == null)
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(250);
                filePath = _viewModel.ResolveMediaFile(displayName);
                if (filePath != null) break;
            }
            if (filePath == null) return;
        }

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is not ".mp4" and not ".m4v" and not ".webm") return;

        HideImage(0);
        HideVideo();

        try
        {
            // Default video position: centered 80% of terminal
            int cols = Terminal.Columns;
            int rows = Terminal.Rows;
            if (cols > 0 && rows > 0)
            {
                _videoCellW = cols * 0.8;
                _videoCellH = rows * 0.8;
                _videoCol = (cols - _videoCellW) / 2.0 + 1;
                _videoRow = (rows - _videoCellH) / 2.0 + 1;
            }

            _videoActive = true;
            UpdateVideoPosition();
            if (!_tapPlusHidden)
                VideoContainer.Visibility = Visibility.Visible;

            _libVLC ??= new LibVLC();
            var media = new Media(_libVLC, new Uri(filePath));
            _mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(media);
            media.Dispose();
            _mediaPlayer.Volume = (int)(_viewModel.MediaVolume * 100);

            // Once playing, update position and stretch to fill (no black bars)
            _mediaPlayer.Playing += (s, e) =>
            {
                Dispatcher.BeginInvoke(() => UpdateVideoPosition());
            };

            VideoOverlay.MediaPlayer = _mediaPlayer;
            _mediaPlayer.Play();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TerminalView: Error playing video: {ex.Message}");
        }
    }

    private void HideVideo()
    {
        if (!_videoActive) return;
        try
        {
            _mediaPlayer?.Stop();
            VideoOverlay.MediaPlayer = null;
            _mediaPlayer?.Dispose();
            _mediaPlayer = null;
        }
        catch { /* ignore */ }
        VideoContainer.Visibility = Visibility.Collapsed;
        _videoActive = false;
    }

    private void UpdateVideoPosition()
    {
        if (!_videoActive) return;

        var bbsRect = Terminal.GetBbsScreenRect();
        int cols = Terminal.Columns;
        int rows = Terminal.Rows;
        if (cols <= 0 || rows <= 0) return;

        double cellPixelW = bbsRect.Width / cols;
        double cellPixelH = bbsRect.Height / rows;
        var cellRect = TapCoordinateMapper.CellsToPixels(_videoRow, _videoCol, _videoCellW, _videoCellH, cellPixelW, cellPixelH);

        VideoContainer.Width = cellRect.Width;
        VideoContainer.Height = cellRect.Height;
        VideoContainer.Margin = new Thickness(bbsRect.X + cellRect.Left, bbsRect.Y + cellRect.Top, 0, 0);

        // Force VLC to stretch video to fill container (no black bars)
        if (_mediaPlayer != null)
        {
            int w = (int)cellRect.Width;
            int h = (int)cellRect.Height;
            if (w > 0 && h > 0)
                _mediaPlayer.AspectRatio = $"{w}:{h}";
        }
    }

    // ================================================================
    // Visualizer
    // ================================================================

    private void ShowVisualizer(double row, double col, double width, double height, string style)
    {
        _vizRow = row;
        _vizCol = col;
        _vizCellW = width;
        _vizCellH = height;
        _vizStyle = style;
        _vizActive = true;

        var bbsRect = Terminal.GetBbsScreenRect();
        int cols = Terminal.Columns;
        int rows = Terminal.Rows;
        if (cols <= 0 || rows <= 0) return;

        double cellPixelW = bbsRect.Width / cols;
        double cellPixelH = bbsRect.Height / rows;
        var rect = TapCoordinateMapper.CellsToPixels(row, col, width, height, cellPixelW, cellPixelH);

        Visualizer.SetAnalyzer(_viewModel.AudioAnalyzer);
        if (!_tapPlusHidden)
            Visualizer.Show(bbsRect.X + rect.Left, bbsRect.Y + rect.Top, rect.Width, rect.Height, style);
    }

    private void HideVisualizer()
    {
        _vizActive = false;
        Visualizer.Hide();
    }

    // ================================================================
    // Overlay Repositioning
    // ================================================================

    private void RepositionOverlays()
    {
        UpdateBackgroundPosition();
        for (int i = 0; i < MaxImageChannels; i++)
            UpdateImagePosition(i);
        RepositionPics();
        UpdateLogoPosition();
        UpdateVideoPosition();
        if (_vizActive)
            ShowVisualizer(_vizRow, _vizCol, _vizCellW, _vizCellH, _vizStyle);
    }

    /// <summary>
    /// Stops ALL TAP+ subsystems: images, video, visualizer, audio, tiles, background, logo.
    /// Called by the "stopall" TAP+ command and on disconnect.
    /// </summary>
    public void StopAllTapPlus()
    {
        for (int i = 0; i < MaxImageChannels; i++) HideImage(i);
        HideVideo();
        HideVisualizer();
        HideBackground();
        HideLogo();
        Terminal.ClearTiles();
        _viewModel.StopAllAudio();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _statusTimer.Stop();
        // Unhook events to prevent leaks
        Terminal.InputGenerated -= OnTerminalInput;
        _viewModel.ScreenUpdatedEvent -= OnScreenUpdated;
        _viewModel.ConnectionManager.FontChanged -= OnFontChanged;
        _viewModel.TapPlusCommandReceived -= OnTapPlusCommand;
        _viewModel.ConnectionManager.PicCommandReceived -= OnPicCommand;
        HideAllPics();
        HideBackground();
        for (int i = 0; i < MaxImageChannels; i++) HideImage(i);
        HideLogo();
        HideVideo();
        HideVisualizer();
        Terminal.ClearTiles();
        // Dispose LibVLC resources
        _mediaPlayer?.Dispose();
        _mediaPlayer = null;
        _libVLC?.Dispose();
        _libVLC = null;
    }
}
