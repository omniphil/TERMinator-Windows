using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using TERMinator.Windows.Models;
using TERMinator.Windows.ViewModels;

namespace TERMinator.Windows.Views;

public partial class MainWindow : Window, Controls.ICommandLineHost
{
    // Win32 message constants
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MAXIMIZE = 0xF030;
    // WM_SIZING constants for aspect ratio locking
    private const int WM_SIZING = 0x0214;
    private const int WMSZ_LEFT = 1;
    private const int WMSZ_RIGHT = 2;
    private const int WMSZ_TOP = 3;
    private const int WMSZ_TOPLEFT = 4;
    private const int WMSZ_TOPRIGHT = 5;
    private const int WMSZ_BOTTOM = 6;
    private const int WMSZ_BOTTOMLEFT = 7;
    private const int WMSZ_BOTTOMRIGHT = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    private const int MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    private const int SW_SHOWNORMAL = 1;
    private const int SW_SHOWMINIMIZED = 2;
    private const int SW_SHOWMAXIMIZED = 3;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const uint SWP_NOZORDER = 0x0004;

    public const string AppVersion = "1.1.6";

    /// <summary>
    /// Gets the work area of the monitor the window is currently on, in WPF device-independent units.
    /// </summary>
    private Rect GetCurrentMonitorWorkArea()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return SystemParameters.WorkArea;

        var hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMonitor, ref mi))
            return SystemParameters.WorkArea;

        // Convert from physical pixels to WPF device-independent units
        // Use per-monitor DPI query to handle external displays with different scaling
        double dpiScale;
        if (GetDpiForMonitor(hMonitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
            dpiScale = dpiX / 96.0;
        else
        {
            var source = PresentationSource.FromVisual(this);
            dpiScale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        }

        var topLeft = new Point(mi.rcWork.Left / dpiScale, mi.rcWork.Top / dpiScale);
        var bottomRight = new Point(mi.rcWork.Right / dpiScale, mi.rcWork.Bottom / dpiScale);

        return new Rect(topLeft, bottomRight);
    }

    /// <summary>
    /// The window's normal (restored) bounds in Win32 placement coordinates: its position and shape, still
    /// valid while maximized or full screen. Restored with <see cref="SetNormalBounds"/>, which puts the window
    /// back on the same monitor regardless of per-monitor DPI, and onto a visible monitor if that one is gone.
    /// </summary>
    private RECT? GetNormalBounds()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return null;

        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hwnd, ref wp))
            return null;

        var r = wp.rcNormalPosition;
        return r.Right > r.Left && r.Bottom > r.Top ? r : null;
    }

    /// <param name="maximized">Force normal/maximized; null keeps the current state (un-minimizing if needed).</param>
    private void SetNormalBounds(RECT bounds, bool? maximized = null)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hwnd, ref wp))
            return;

        wp.length = Marshal.SizeOf<WINDOWPLACEMENT>();
        wp.flags = 0;
        wp.rcNormalPosition = bounds;
        if (maximized.HasValue)
            wp.showCmd = maximized.Value ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL;
        else if (wp.showCmd == SW_SHOWMINIMIZED)
            wp.showCmd = SW_SHOWNORMAL;
        SetWindowPlacement(hwnd, ref wp);
    }

    // ViewModels
    private readonly HomeViewModel _homeVm;
    private readonly PhonebookViewModel _phonebookVm;
    private readonly TerminalViewModel _terminalVm;
    private readonly SettingsViewModel _settingsVm;

    // Views (lazy-created, cached)
    private HomeView? _homeView;
    private PhonebookView? _phonebookView;
    private TerminalView? _terminalView;
    private SettingsView? _settingsView;

    // Aspect ratio locking
    private double _terminalAspectRatio; // width/height of terminal bitmap
    private double _chromeWidth;  // window width minus client content width
    private double _chromeHeight; // window height minus client content height (title, menu, borders)
    private double _statusBarHeight; // status bar height inside the content area
    private bool _aspectRatioLocked;
    private bool _aspectRatioMaximized; // true when "fake maximized" with aspect ratio
    private double _preMaxWidth, _preMaxHeight, _preMaxLeft, _preMaxTop;

    // Pre-connection window position and shape (restored on disconnect)
    private RECT? _preConnectBounds;

    // Active connection (for Send Login)
    private SavedConnection? _activeConnection;

    // ---- One window per BBS ----
    // Every BBS opens in a window, and a process, of its own (App.SessionConnection): the terminal engine holds one
    // session per process. The main window keeps the home screen and phonebook and never turns into a terminal; it
    // starts a session process for each board (LaunchSession). A session window connects as it opens and closes when
    // its call ends.

    /// <summary>This window is one BBS session rather than the main window.</summary>
    private static bool IsSession => App.SessionConnection != null;

    /// <summary>Main window: connections open in windows of their own (Options > Separate Window per BBS). Off, the
    /// main window becomes the terminal as it did before 1.1.5.</summary>
    private static bool LaunchesSessions => !IsSession && App.SettingsService.Settings.MultiWindow;

    /// <summary>Main window: the session processes it started, for closing them with it.</summary>
    private readonly List<Process> _sessions = [];

    /// <summary>Main window: set when it closes, telling its sessions to close too (they wait on it).</summary>
    private EventWaitHandle? _closeSessionsSignal;
    private bool _sessionsConfirmed;

    /// <summary>Session: closing, so the end of the call shows no Disconnected dialog and nothing reopens.</summary>
    private bool _sessionClosing;

    private static string CloseSessionsSignalName(int mainPid) => $@"Local\TERMinator-CloseSessions-{mainPid}";

    // Fullscreen state
    private bool _isFullScreen;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private double _savedTop, _savedLeft, _savedWidth, _savedHeight;

    public MainWindow()
    {
        InitializeComponent();
        SetAppTitle();

        // Create ViewModels with service singletons from App
        _homeVm = new HomeViewModel(App.PhonebookService, App.SettingsService);
        _phonebookVm = new PhonebookViewModel(App.PhonebookService, App.CredentialService, App.SettingsService);
        _terminalVm = new TerminalViewModel(
            App.ConnectionManager,
            App.SessionLogger,
            App.AudioService,
            App.SettingsService,
            App.CredentialService);
        _settingsVm = new SettingsViewModel(App.SettingsService);

        // Wire up navigation events
        _homeVm.ConnectRequested += OnConnectRequested;
        _homeVm.PhonebookRequested += () => NavigateToPhonebook();
        _homeVm.SettingsRequested += () => NavigateToSettings();
        _homeVm.PickQuickConnectRequested += OnPickQuickConnect;
        _homeVm.CrtRequested += ShowCrtOptions;
        // Flip the View menu item so the menu checkmark, the saved setting and the window fit all stay in step
        _homeVm.ToggleLayoutRequested += () => MenuSideBySideHome.IsChecked = !MenuSideBySideHome.IsChecked;
        _homeVm.CommandLineRequested += () =>
        {
            if (ConfirmCommandLineMode())
                ShowCommandLine(notice: null, boot: true);
        };

        _phonebookVm.ConnectRequested += OnConnectRequested;
        _phonebookVm.EditRequested += OnEditConnection;
        _phonebookVm.BackRequested += () => NavigateToHome();

        // TRACE: modules a door asks for during a session (Services/TraceSessionManager.cs)
        _trace = new Services.TraceSessionManager(EngineHost,
            () => _terminalView != null && ContentArea.Content == _terminalView ? _terminalView.TerminalCanvas : null,
            bytes => Services.NativeBridge.syncterm_send_data(bytes, bytes.Length),
            () =>
            {
                if (_terminalView != null && ContentArea.Content == _terminalView)
                    _terminalView.FocusTerminal();
            },
            () => App.SettingsService.Settings.TraceEnabled,
            () => App.SettingsService.Settings.TraceCacheLimitMb,
            // Module sound plays at exactly the SyncTERM door volume (soundtrack volume x master gain)
            () => App.SettingsService.Settings.SoundtrackEnabled ? Services.AudioService.ToAmplitude(App.SettingsService.Settings.ModPlayerVolume) : 0f,
            // The board a door's modules came from, recorded beside them in the cache (Settings lists it)
            () => _activeConnection is { } c ? (string.IsNullOrWhiteSpace(c.Name) ? c.Host : c.Name) : null,
            // ...and as host:port, which the player's permissions for their imported files are kept by
            () => _activeConnection is { } k ? $"{k.Host.Trim().ToLowerInvariant()}:{k.Port}" : null);
        // Settings won't delete a cached module or asset a running module is using
        _settingsVm.TraceFilesInUse = () => _trace.FilesInUse;
        _terminalVm.ConnectionManager.TraceCommandReceived += command =>
            Dispatcher.BeginInvoke(() => _trace.Handle(command));
        _terminalVm.ConnectionManager.TraceBinaryReceived += frame =>
            Dispatcher.BeginInvoke(() => _trace.HandleBinary(frame));

        // The board's OSC 52 clipboard writes (Services/OscExtras.cs, 12.62); its OSC 0/2 title is not shown
        _terminalVm.ConnectionManager.BoardClipboardWrite += text =>
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    Clipboard.SetText(text);
                    _terminalView?.ShowToast("Copied from the BBS");
                }
                catch { /* the clipboard can be locked by another app: skip this one */ }
            });
        // The board's OSC 777 notifications (Services/BoardNotifier.cs, 12.72): a Windows notification only while this
        // call isn't in front, and only with Settings' Board Notifications on when it connected (else dropped); an
        // empty title shows the board's name
        _boardNotifier = new Services.BoardNotifier(this, BoardNotificationSuppressed, BringSessionToFront);
        _terminalVm.ConnectionManager.BoardNotification += (title, body) =>
            Dispatcher.BeginInvoke(() =>
            {
                if (!_terminalVm.ConnectionManager.BoardNotificationsOn)
                    return;
                if (title.Length == 0)
                    title = _activeConnection is { } c ? (string.IsNullOrWhiteSpace(c.Name) ? c.Host : c.Name) : "TERMinator";
                _boardNotifier.Post(title, body);
            });
        // The board's linked windows (Rainwire:Link, 12.73): Open starts one beside this window, Raise brings it forward
        _terminalVm.ConnectionManager.LinkRequested += request =>
            Dispatcher.BeginInvoke(() => OpenLinkedWindow(request));
        // A linked window shows the board's own title (OSC 0/2) after the board's name; other windows ignore it
        _terminalVm.ConnectionManager.BoardTitleChanged += title => Dispatcher.BeginInvoke(() =>
        {
            if (!IsLinked)
                return;
            _boardTitle = title;
            SetAppTitle();
        });
        _terminalVm.ConnectionManager.LinkRaise += kind => Dispatcher.BeginInvoke(() => RaiseLinkedWindow(kind));
        // ...and only right after the caller's own key or click on the call
        PreviewKeyDown += (_, _) => StampBoardGesture();
        PreviewMouseDown += (_, _) => StampBoardGesture();
        Services.NativeBridge.syncterm_trace_set_modules(
            Services.TraceModules.Capabilities(App.SettingsService.Settings.TraceEnabled));

        // Rainwire: a board's menus drawn here, over the terminal (1.1.6, Controls/RainwireMenu.cs). Answers go back as
        // Rainwire:UI APC strings; the board's messages come in order from native/ui_bridge.c.
        _rainwireMenu.Send += reply =>
            _terminalVm.ConnectionManager.SendData(System.Text.Encoding.UTF8.GetBytes("\x1b_Rainwire:UI;" + reply + "\x1b\\"));
        RainwireMenuHost.Children.Add(_rainwireMenu);
        _rainwireMenu.IsVisibleChanged += (_, _) => FitRainwireMenu();
        RainwireMenuHost.SizeChanged += (_, _) => FitRainwireMenu();
        _rainwireMenu.PictureRect = () =>
        {
            var canvas = _terminalView != null && ContentArea.Content == _terminalView ? _terminalView.TerminalCanvas : null;
            if (canvas == null || !canvas.IsVisible) return null;
            try { return canvas.TransformToVisual(_rainwireMenu).TransformBounds(canvas.GetBbsScreenRect()); }
            catch (InvalidOperationException) { return null; }   // not in the same visual tree right now
        };
        _rainwireMenu.Hidden += () =>
        {
            if (_terminalView != null && ContentArea.Content == _terminalView)
                _terminalView.FocusTerminal();
        };
        _terminalVm.ConnectionManager.UiMessageReceived += msg => Dispatcher.BeginInvoke(() => _rainwireMenu.Handle(msg));

        // Rainwire: a board's windows drawn here, over the terminal (RainwireWm/RainwireDesk.cs)
        _rainwireDesk = new RainwireWm.RainwireDesk(RainwireDeskHost,
            () => _terminalView != null && ContentArea.Content == _terminalView ? _terminalView.TerminalCanvas : null,
            () =>
            {
                if (_terminalView != null && ContentArea.Content == _terminalView)
                    _terminalView.FocusTerminal();
            });
        _rainwireDesk.ApplySmoothing(App.SettingsService.Settings.FontSmoothing);
        _rainwireDesk.ApplyLook(App.SettingsService.Settings.RainwireGraphicalWindows);

        // Rainwire file drops (files=1): OS files onto desk windows and the Files module, and drags out onto the OS
        _fileDrops = new RainwireWm.RainwireFileDrops(_rainwireDesk.Session, _rainwireDesk.Layer,
            id => _trace.LayerFor(id),
            text => _terminalView?.ShowToast(text, 6),
            RunDropSend, RunDropReceive)
        {
            DrainMessages = _rainwireDesk.PollNow,
        };
        _trace.LayerOpened += _fileDrops.ModuleLayerOpened;
        _fileDrops.AttachScene(_rainwireMenu);   // Files as a scene (scenes version 5): its drops and drags
        AllowDrop = true;
        PreviewDragEnter += OnOsFilesDragOver;
        PreviewDragOver += OnOsFilesDragOver;
        PreviewDragLeave += (_, _) => _fileDrops.DragLeft();
        PreviewDrop += OnOsFilesDrop;

        _terminalVm.DisconnectedEvent += () => Dispatcher.BeginInvoke(_rainwireMenu.Reset);
        _terminalVm.DisconnectedEvent += () =>
        {
            Dispatcher.Invoke(() =>
            {
                _trace.CloseAll();
                _rainwireDesk.Reset();
                _fileDrops.Reset();
                _boardNotifier.Reset();
                _boardTitle = string.Empty;
                SetAppTitle();
                // Close the call in the call log (the byte counts were saved before the native state was reset)
                var (sent, received) = _terminalVm.ConnectionManager.LastSessionBytes;
                App.CallStatsService.EndCall(sent, received);

                _terminalView?.StopAllTapPlus();
                _terminalView?.HideAllPics();   // Rainwire's TERMinator:Pic pictures go with the call too
                var bbsName = _activeConnection?.Name ?? "BBS";
                // A linked window (12.73) closes quietly: the board ends it when the main call ends. (Not by setting
                // _sessionClosing here: CloseSession would then return early and leave the window open.)
                if (!_sessionClosing && !IsLinked)
                    ShowDisconnectedDialog(bbsName);
                NavigateToHome();
            });
        };

        _settingsVm.SaveRequested += () =>
        {
            // TRACE on/off: what doors are told when they ask, and stop running modules when it's switched off
            bool traceEnabled = App.SettingsService.Settings.TraceEnabled;
            Services.NativeBridge.syncterm_trace_set_modules(Services.TraceModules.Capabilities(traceEnabled));
            if (!traceEnabled)
                _trace.Disable();

            _terminalView?.TerminalCanvas.SetFontSmoothing(
                App.SettingsService.Settings.FontSmoothing);
            _rainwireDesk?.ApplySmoothing(App.SettingsService.Settings.FontSmoothing);
            _rainwireMenu.SmoothPixels = App.SettingsService.Settings.FontSmoothing;
            _rainwireDesk?.ApplyLook(App.SettingsService.Settings.RainwireGraphicalWindows);
            // Read before the menu is brought in step, since that's what records the old layout
            bool layoutChanged = MenuSideBySideHome.IsChecked != App.SettingsService.Settings.HomeSideBySide;
            ApplyDisplaySettings();
            ApplyModemSettings();
            NavigateAfterSettings();
            if (layoutChanged)
                FitWindowToHome(); // does nothing unless the home screen is what's showing
        };
        _settingsVm.CrtSettingsRequested += ShowCrtOptions;
        _settingsVm.ScreensaverTestRequested += ShowScreensaver;
        _settingsVm.PhosphorPreviewRequested += mode => ApplyPhosphor(mode);
        _settingsVm.CancelRequested += () => NavigateAfterSettings();

        // Wire up ZMODEM auto-detect
        App.ConnectionManager.ZmodemDetected += OnZmodemDetected;

        // Wire up menu items
        MenuPhonebook.Click += (_, _) => NavigateToPhonebook();
        MenuImportPhonebook.Click += (_, _) => ImportPhonebook();
        MenuExportPhonebook.Click += (_, _) => ExportPhonebook();
        MenuDisconnect.Click += (_, _) => _terminalVm.DisconnectCommand.Execute(null);
        MenuSendLogin.Click += async (_, _) => await SendLoginSequence();
        MenuCopy.Click += (_, _) => CopyFromTerminal();
        MenuPaste.Click += (_, _) => _terminalVm.PasteCommand.Execute(null);
        MenuSelectAll.Click += (_, _) => SelectAllInTerminal();
        MenuSendFile.Click += (_, _) => ShowSendFileDialog();
        MenuReceiveFile.Click += (_, _) => ShowReceiveTransfer();
        MenuSendXmodem.Click += (_, _) => ShowXmodemSendDialog(
            Services.NativeBridge.XferMode.Xmodem | Services.NativeBridge.XferMode.Crc, "XMODEM");
        MenuSendXmodem128.Click += (_, _) => ShowXmodemSendDialog(
            Services.NativeBridge.XferMode.Xmodem | Services.NativeBridge.XferMode.Crc | Services.NativeBridge.XferMode.Xmodem128B, "XMODEM");
        MenuSendYmodem.Click += (_, _) => ShowXmodemSendDialog(
            Services.NativeBridge.XferMode.Ymodem | Services.NativeBridge.XferMode.Crc, "YMODEM");
        MenuRecvXmodem.Click += (_, _) => ShowXmodemReceive(
            Services.NativeBridge.XferMode.Xmodem | Services.NativeBridge.XferMode.Crc, "XMODEM");
        MenuRecvYmodem.Click += (_, _) => ShowXmodemReceive(
            Services.NativeBridge.XferMode.Ymodem | Services.NativeBridge.XferMode.Crc, "YMODEM");
        MenuRecvYmodemG.Click += (_, _) => ShowXmodemReceive(
            Services.NativeBridge.XferMode.Ymodem | Services.NativeBridge.XferMode.Crc | Services.NativeBridge.XferMode.GMode, "YMODEM-G");
        // Call → Log Session: ticked while a transcript is being written, however logging was started
        MenuLogSession.Click += (_, _) =>
        {
            _terminalVm.ToggleLoggingCommand.Execute(null);
            MenuLogSession.IsChecked = _terminalVm.IsLogging;
        };
        _terminalVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(_terminalVm.IsLogging))
                MenuLogSession.IsChecked = _terminalVm.IsLogging;
        };
        MenuSettings.Click += (_, _) => NavigateToSettings();
        MenuFullScreen.Click += (_, _) => ToggleFullScreen();
        MenuScrollback.Click += (_, _) => ToggleScrollback();
        MenuSnapshot.Click += (_, _) => CaptureBbsSnapshot();
        MenuSaveScreenshot.Click += (_, _) => SaveScreenshot();
        MenuHelp.Click += (_, _) => ShowHelp();
        MenuSshLog.Click += (_, _) => ShowSshDebugLog();


        MenuCrt.Click += (_, _) => ShowCrtOptions();

        // Side-by-side home screen: the Quick Connect block sits to the right of the splash instead of below it.
        // Set IsChecked before subscribing so restoring the saved choice doesn't immediately re-save it.
        MenuSideBySideHome.IsChecked = App.SettingsService.Settings.HomeSideBySide;
        MenuZmodem8k.IsChecked = App.SettingsService.Settings.Zmodem8k;
        Services.NativeBridge.syncterm_zmodem_set_8k(MenuZmodem8k.IsChecked ? 1 : 0);
        MenuZmodem8k.Checked += (_, _) => SetZmodem8k(true);
        MenuZmodem8k.Unchecked += (_, _) => SetZmodem8k(false);
        MenuSideBySideHome.Checked += (_, _) => SetHomeSideBySide(true);
        MenuSideBySideHome.Unchecked += (_, _) => SetHomeSideBySide(false);

        // Boot sequence on startup (on by default)
        MenuBootSequence.IsChecked = App.SettingsService.Settings.ShowBootSequence;
        MenuBootSequence.Checked += (_, _) => SetShowBootSequence(true);
        MenuBootSequence.Unchecked += (_, _) => SetShowBootSequence(false);

        // Command line mode is a home-screen alternative, so it only opens from the home screen
        MenuCommandLine.Click += (_, _) =>
        {
            if (ContentArea.Content == _homeView && ConfirmCommandLineMode())
                ShowCommandLine(notice: null, boot: true);
        };

        // Modem speed emulation: one checkable item per speed. The checks are refreshed whenever the submenu opens,
        // so the command line's "baud" and the Settings screen never leave it showing a stale speed.
        foreach (int bps in Services.ModemSpeeds.Rates)
        {
            var item = new System.Windows.Controls.MenuItem
            {
                Header = Services.ModemSpeeds.Label(bps),
                IsCheckable = true,
                Tag = bps
            };
            // Items built in code don't reliably pick up the theme's implicit MenuItem style (they came out in the
            // menu bar's grey instead of the white the XAML items get), so point them at it explicitly
            item.SetResourceReference(StyleProperty, typeof(System.Windows.Controls.MenuItem));
            item.Click += (_, _) => SetEmulatedBaud(bps);
            MenuModemSpeed.Items.Add(item);
            if (bps == 0)
            {
                var separator = new System.Windows.Controls.Separator();
                separator.SetResourceReference(StyleProperty, System.Windows.Controls.MenuItem.SeparatorStyleKey);
                MenuModemSpeed.Items.Add(separator);
            }
        }
        MenuModemSpeed.SubmenuOpened += (_, _) => UpdateModemSpeedMenu();
        UpdateModemSpeedMenu();

        // Modem lights in the terminal status bar (on by default). IsChecked before subscribing, as above.
        MenuModemLights.IsChecked = App.SettingsService.Settings.ShowModemLights;
        MenuModemLights.Checked += (_, _) => SetShowModemLights(true);
        MenuModemLights.Unchecked += (_, _) => SetShowModemLights(false);

        // Diag (between Options and Help, hidden until switched on in Open Source Licenses; never saved)
        foreach (var item in DiagModeItems())
            item.Click += (s, _) => SetDiagMode(int.Parse((string)((MenuItem)s).Tag));
        RefreshDiagMenu();

        // Separate Window per BBS (on by default). IsChecked before subscribing, as above.
        MenuMultiWindow.IsChecked = App.SettingsService.Settings.MultiWindow;
        MenuMultiWindow.Checked += (_, _) => SetMultiWindow(true);
        MenuMultiWindow.Unchecked += (_, _) => SetMultiWindow(false);

        // Let Boards Open Extra Windows (12.73, on by default): mw=1 in the Caps answer. IsChecked before subscribing.
        MenuLinkedWindows.IsChecked = App.SettingsService.Settings.LinkedWindows;
        MenuLinkedWindows.Checked += (_, _) => SetLinkedWindows(true);
        MenuLinkedWindows.Unchecked += (_, _) => SetLinkedWindows(false);

        // IBM Model M key clicks while typing into a board or the command line (off by default)
        MenuKeyClicks.IsChecked = App.SettingsService.Settings.KeyClicksEnabled;
        MenuKeyClicks.Checked += (_, _) => SetKeyClicksEnabled(true);
        MenuKeyClicks.Unchecked += (_, _) => SetKeyClicksEnabled(false);

        // Boss key: the menu entry is mainly there to advertise Pause / Ctrl+Shift+B. The spreadsheet covers the menu
        // too; any key brings TERMinator back.
        MenuBossKey.Click += (_, _) => ToggleBossKey();

        // Idle screensaver on the home screen (on by default)
        MenuScreensaver.IsChecked = App.SettingsService.Settings.ScreensaverEnabled;
        MenuScreensaver.Checked += (_, _) => SetScreensaverEnabled(true);
        MenuScreensaver.Unchecked += (_, _) => SetScreensaverEnabled(false);
        StartIdleWatch();

        // Phosphor: monochrome tube colors for the home screen and the command line
        MenuPhosphorColor.Click += (_, _) => SetPhosphor("Color");
        MenuPhosphorGreen.Click += (_, _) => SetPhosphor("Green");
        MenuPhosphorAmber.Click += (_, _) => SetPhosphor("Amber");
        MenuPhosphorWhite.Click += (_, _) => SetPhosphor("White");
        UpdatePhosphorMenu();

        if (IsSession)
            SetUpSessionWindow();
        else
        {
            _closeSessionsSignal = new EventWaitHandle(false, EventResetMode.ManualReset,
                                                       CloseSessionsSignalName(Environment.ProcessId));
            // What the BBS windows saved meanwhile (their last calls, snapshots, settings changed there)
            Activated += (_, _) => RefreshFromSessions();
        }

        // Alt+Enter fullscreen toggle, Alt+I send login
        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewKeyUp += OnWindowPreviewKeyUp;
        PreviewTextInput += (_, e) =>
        {
            if (_rainwireMenu.IsUp && ContentArea.Content == _terminalView)
            {
                _rainwireMenu.HandleText(e.Text);   // a typed key picks its item
                e.Handled = true;
            }
            else if (_trace.OwnsKeyboard)
                e.Handled = true;  // typed characters don't reach controls behind TRACE either
        };

        // Restore the window's last position (monitor included) and shape. It's applied as Win32 placement in
        // SourceInitialized below, so mixed-DPI multi-monitor setups land exactly where they were and a monitor
        // that's no longer attached falls back to a visible one. With nothing saved yet (first run, or settings
        // from before bounds were stored) the window is fitted to the home layout instead.
        var settings = App.SettingsService.Settings;
        int[]? wb = IsSession ? SessionStartBounds() : settings.WindowBounds;
        // A linked window the board opened with focus=0 (12.73) shows without taking the focus
        if (IsSession && App.SessionNoActivate)
            ShowActivated = false;
        bool startMaximized = !IsSession && settings.WindowMaximized;
        RECT? savedBounds = wb is { Length: 4 } && wb[2] > wb[0] && wb[3] > wb[1]
            ? new RECT { Left = wb[0], Top = wb[1], Right = wb[2], Bottom = wb[3] }
            : null;
        if (savedBounds != null)
            WindowStartupLocation = WindowStartupLocation.Manual;
        else if (startMaximized)
            WindowState = WindowState.Maximized;

        // Install WM_SIZING hook and enable dark title bar
        SourceInitialized += (_, _) =>
        {
            var hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            hwndSource?.AddHook(WndProc);

            if (savedBounds is RECT bounds)
                SetNormalBounds(bounds, startMaximized);

            // Enable dark title bar to match the app's dark retro theme
            if (hwndSource != null)
            {
                int darkMode = 1;
                DwmSetWindowAttribute(hwndSource.Handle,
                    DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                // Set title bar caption color to match BackgroundMedium (#1A1A2E)
                int captionColor = 0x002E1A1A; // COLORREF: 0x00BBGGRR
                DwmSetWindowAttribute(hwndSource.Handle,
                    DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
            }
        };

        // A session window goes straight to its board, once it's showing
        if (IsSession)
        {
            if (App.SessionDiagMode != 0)
            {
                SetDiagOn(true);
                SetDiagMode(App.SessionDiagMode);
                RefreshDiagMenu();      // this window may not be in Application.Windows yet
            }
            void ConnectWhenShown(object? sender, EventArgs e)
            {
                ContentRendered -= ConnectWhenShown;
                OnConnectRequested(App.SessionConnection!);
            }
            ContentRendered += ConnectWhenShown;
            return;
        }

        // Start on Home view. The saved placement wins; only a first run is fitted to the home layout.
        NavigateToHome();
        if (savedBounds == null)
            FitWindowToHome();
        if (App.SettingsService.Settings.ShowBootSequence)
        {
            ShowBootSequence();
        }
        else
        {
            // Power the home screen on once the window is actually showing, so the start of the effect isn't missed
            ContentArea.RenderTransform = new System.Windows.Media.ScaleTransform(0, 0);
            void PowerOnHome(object? sender, EventArgs e)
            {
                ContentRendered -= PowerOnHome;
                Effects.CrtPower.PowerOn(ContentArea, CrtPowerHost);
            }
            ContentRendered += PowerOnHome;
        }
    }

    // ================================================================
    // Navigation
    // ================================================================

    private void NavigateToHome()
    {
        // A session window has no home screen: where the main window would go home, it closes
        if (IsSession)
        {
            CloseSession();
            return;
        }

        // Returning from a terminal session: put the window back exactly where it was and in the shape it had,
        // on the same monitor, instead of restoring only the size wherever the terminal left it
        if (_preConnectBounds is RECT preConnect)
        {
            SetNormalBounds(preConnect);
            _preConnectBounds = null;
        }

        _homeVm.LoadQuickConnects();
        _homeView ??= new HomeView { DataContext = _homeVm };
        _homeView.SetSideBySide(App.SettingsService.Settings.HomeSideBySide);
        ApplyCrtToHome();
        ApplyPhosphor();
        ContentArea.Content = _homeView;
        SetAppTitle();
        UpdateMenuState(false);

        // A session started from the command line returns there when it ends (or fails, or is cancelled)
        if (_returnToCommandLine)
        {
            _returnToCommandLine = false;
            string board = _commandLineSessionBoard ?? "the board";
            ShowCommandLine(_commandLineSessionConnected ? $"Disconnected from {board}" : $"Couldn't connect to {board}");
        }
    }

    // ================================================================
    // Flair: boot sequence and Konami easter egg
    // ================================================================

    private void SetShowBootSequence(bool show)
    {
        App.SettingsService.Settings.ShowBootSequence = show;
        App.SettingsService.Save();
    }

    /// <summary>The boot sequence text: fixed BIOS flavor plus the real version, board count, TAP+ and CRT status.</summary>
    private string[] BuildBootLines()
    {
        var settings = App.SettingsService.Settings;
        int boards = App.PhonebookService.Connections.Count;
        string soundtrack = settings.SoundtrackEnabled
            ? $"Enabled  (cache limit {settings.SoundtrackCacheLimitMb} MB)"
            : "Disabled";
        string crt = settings.Crt.Enabled ? $"ON  ({settings.Crt.Preset})" : "OFF";
        return
        [
            $"TERMinator BIOS v{AppVersion}    (C) 1989-2026 JSONBourne Innovations",
            "",
            "CPU    : 80486DX2-66 ........................ OK",
            "MEMORY : 640K base, 15360K extended ......... OK",
            "UART   : COM1 16550A @ 115200 bps ........... OK",
            "",
            "ATZ",
            "OK",
            "AT&F1 S0=0 E1 Q0 V1",
            "OK",
            $"PHONEBOOK : {boards} board{(boards == 1 ? "" : "s")} loaded",
            $"TAP+      : {soundtrack}",
            $"CRT MODE  : {crt}",
            $"RANK      : {Services.EliteRank.NameFor(settings.TotalCalls)}  ({settings.TotalCalls} call{(settings.TotalCalls == 1 ? "" : "s")})",
            "",
            "CARRIER DETECT",
            "CONNECT 115200"
        ];
    }

    /// <summary>
    /// Launch: the tube turns on (the CRT power-on effect opens the boot screen from a dot and a line), the boot text
    /// types out, then it cuts straight to the app.
    /// </summary>
    private void ShowBootSequence()
    {
        var boot = new Controls.BootSequenceOverlay(BuildBootLines());

        // Start with a dark window: the app and menu stay hidden (still laid out, so the window fit still works) until
        // the boot screen hands over, and the boot screen itself starts collapsed so the first frame is black
        ContentArea.Visibility = Visibility.Hidden;
        MainMenu.Visibility = Visibility.Hidden;
        boot.RenderTransform = new System.Windows.Media.ScaleTransform(0, 0);
        FxOverlayHost.Children.Add(boot);

        void RevealApp()
        {
            FxOverlayHost.Children.Remove(boot);
            ContentArea.Visibility = Visibility.Visible;
            MainMenu.Visibility = Visibility.Visible;
        }

        // Once the window is actually on screen, warm the tube up, then start typing when the picture is open
        void PowerOnBoot(object? sender, EventArgs e)
        {
            ContentRendered -= PowerOnBoot;
            Effects.CrtPower.PowerOn(boot, CrtPowerHost);
            boot.Start(Effects.CrtPower.PowerOnDuration);
        }
        ContentRendered += PowerOnBoot;

        boot.Finished += (_, _) => RevealApp();
        boot.CommandLineRequested += (_, _) =>
        {
            RevealApp();
            ShowCommandLine(notice: null);
        };
    }

    // ================================================================
    // Command line mode
    // ================================================================

    private Controls.CommandLineOverlay? _commandLine;

    /// <summary>Set when a session was started from the command line, so ending it returns there.</summary>
    private bool _returnToCommandLine;

    /// <summary>The board that command line session was for (the window forgets its active connection on the way home).</summary>
    private string? _commandLineSessionBoard;

    /// <summary>Whether that session actually got connected, to tell a disconnect from a failed or cancelled call.</summary>
    private bool _commandLineSessionConnected;

    /// <summary>
    /// Shows the command line (one instance, so its history survives between visits). <paramref name="boot"/> types
    /// the boot sequence into it first, for entering from the home screen.
    /// </summary>
    private void ShowCommandLine(string? notice, bool boot = false)
    {
        if (_commandLine == null)
        {
            _commandLine = new Controls.CommandLineOverlay(this);
            ApplyPhosphor();
        }
        if (!FxOverlayHost.Children.Contains(_commandLine))
            FxOverlayHost.Children.Add(_commandLine);
        if (notice != null)
            _commandLine.WriteNotice(notice);
        if (boot)
            _commandLine.PlayBootIntro();
        else
            _commandLine.FocusInput();
    }

    /// <summary>
    /// "Are you Elite enough?" check before entering command line mode from the home screen (the COMMAND tile or the
    /// View menu). Pressing C at the boot prompt skips it, since that's already a deliberate choice.
    /// </summary>
    private bool ConfirmCommandLineMode()
    {
        var dialog = new Window
        {
            Title = "Command Line Mode",
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(28, 24, 28, 20) };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Are you Elite enough for command line mode?",
            Foreground = (System.Windows.Media.Brush)FindResource("AccentAmberBrush"),
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Type \"help\" once you're in. \"gui\" gets you back.",
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 18)
        });

        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var yes = new System.Windows.Controls.Button
        {
            Content = "YES, I'M ELITE",
            Style = (Style)FindResource("AmberButton"),
            IsDefault = true,
            Margin = new Thickness(0, 0, 10, 0)
        };
        yes.Click += (_, _) => dialog.DialogResult = true;
        var no = new System.Windows.Controls.Button
        {
            Content = "NOT TODAY",
            IsCancel = true
        };
        buttons.Children.Add(yes);
        buttons.Children.Add(no);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        return dialog.ShowDialog() == true;
    }

    private void HideCommandLine()
    {
        if (_commandLine != null)
            FxOverlayHost.Children.Remove(_commandLine);
    }

    IReadOnlyList<SavedConnection> Controls.ICommandLineHost.Boards => App.PhonebookService.Connections.ToList();

    string Controls.ICommandLineHost.VersionText => AppVersion;

    bool Controls.ICommandLineHost.CrtEnabled => App.SettingsService.Settings.Crt.Enabled;

    void Controls.ICommandLineHost.SetCrtEnabled(bool enabled)
    {
        App.SettingsService.Settings.Crt.Enabled = enabled;
        App.SettingsService.Save();
        ApplyCrtToTerminal();
        ApplyCrtToHome();
        ApplyConsoleEffect();
    }

    SavedConnection Controls.ICommandLineHost.CreateConnection(string host, int port, ConnectionProtocol protocol, string? username)
    {
        var settings = App.SettingsService.Settings;
        return new SavedConnection
        {
            Name = host,
            Host = host,
            Port = port,
            Protocol = protocol,
            Username = username,
            FontName = settings.DefaultFont,
            ScreenMode = settings.DefaultScreenMode
        };
    }

    void Controls.ICommandLineHost.ConnectTo(SavedConnection connection)
    {
        // The board opens in a window of its own and the command line stays where it is
        if (LaunchesSessions)
        {
            LaunchSession(connection);
            return;
        }

        HideCommandLine();
        _returnToCommandLine = true;
        _commandLineSessionBoard = connection.Name;
        _commandLineSessionConnected = false;
        OnConnectRequested(connection);

        // OnConnectRequested bails out before reaching the terminal if, say, the SSH password prompt is cancelled.
        // Nothing will navigate home in that case, so come straight back to the command line.
        if (ContentArea.Content != _terminalView)
        {
            _returnToCommandLine = false;
            ShowCommandLine("connection cancelled");
        }
    }

    void Controls.ICommandLineHost.AddBoard(SavedConnection board)
    {
        App.PhonebookService.Add(board);
        _phonebookVm.Refresh();
    }

    void Controls.ICommandLineHost.RemoveBoard(SavedConnection board)
    {
        App.PhonebookService.Remove(board.Id);
        _phonebookVm.Refresh();
        _homeVm.LoadQuickConnects(); // it may have been on a Quick Connect tile
    }

    SavedConnection? Controls.ICommandLineHost.GetQuickConnect(int slot) => slot switch
    {
        1 => _homeVm.QuickConnect1,
        2 => _homeVm.QuickConnect2,
        3 => _homeVm.QuickConnect3,
        4 => _homeVm.QuickConnect4,
        _ => null
    };

    void Controls.ICommandLineHost.SetQuickConnect(int slot, SavedConnection? board)
    {
        if (board == null)
            _homeVm.ClearQuickConnect(slot);
        else
            _homeVm.SetQuickConnect(slot, board);
    }

    void Controls.ICommandLineHost.ExportPhonebook()
    {
        ExportPhonebook();
        _commandLine?.FocusInput();
    }

    void Controls.ICommandLineHost.ImportPhonebook()
    {
        ImportPhonebook();
        _commandLine?.FocusInput();
    }

    IReadOnlyList<string> Controls.ICommandLineHost.BootLines => BuildBootLines();

    int Controls.ICommandLineHost.EmulatedBaud => App.SettingsService.Settings.EmulatedBaud;

    void Controls.ICommandLineHost.SetEmulatedBaud(int bps) => SetEmulatedBaud(bps);

    void Controls.ICommandLineHost.ShowMatrix() => ShowMatrixRain();

    int Controls.ICommandLineHost.TotalCalls => App.SettingsService.Settings.TotalCalls;

    string Controls.ICommandLineHost.Phosphor => App.SettingsService.Settings.Phosphor;

    void Controls.ICommandLineHost.SetPhosphor(string mode) => SetPhosphor(mode);

    void Controls.ICommandLineHost.LoadGui() => HideCommandLine();

    // ================================================================
    // Retro effects: phosphor, CRT power, idle screensaver
    // ================================================================

    private bool _poweredOffForClose;

    private async Task PowerOffAndCloseAsync()
    {
        await Effects.CrtPower.PowerOffAsync(ContentArea, CrtPowerHost);
        Close();
    }

    private void SetPhosphor(string mode)
    {
        App.SettingsService.Settings.Phosphor = mode;
        App.SettingsService.Save();
        ApplyPhosphor();
        UpdatePhosphorMenu();
    }

    private void UpdatePhosphorMenu()
    {
        string mode = App.SettingsService.Settings.Phosphor;
        MenuPhosphorColor.IsChecked = mode is not ("Green" or "Amber" or "White");
        MenuPhosphorGreen.IsChecked = mode == "Green";
        MenuPhosphorAmber.IsChecked = mode == "Amber";
        MenuPhosphorWhite.IsChecked = mode == "White";
    }

    /// <summary>
    /// Phosphor modes turn the whole app into a monochrome tube: the CRT shader with only its tint engaged (every
    /// other stage at its neutral value). It sits on ContentArea, so every screen swapped in there is covered — home,
    /// phonebook, preferences and the terminal session with its status bar (over the terminal's own CRT effect, which
    /// nests fine). The command line lives in the overlay layer and gets the tint through its own screen effect. The
    /// menu bar and separate windows stay in color. Color mode removes the effect.
    /// </summary>
    private void ApplyPhosphor(string? previewMode = null)
    {
        // previewMode: Preferences showing a pick that isn't saved yet
        var tint = PhosphorTint(previewMode ?? App.SettingsService.Settings.Phosphor);
        ContentArea.Effect = tint is { } contentTint ? Effects.CrtShaderEffect.CreateTintOnly(contentTint) : null;
        ApplyConsoleEffect();
    }

    /// <summary>
    /// The command line's screen effect: the full CRT effect when CRT mode is on (in the phosphor color, if one is
    /// set), otherwise just the phosphor tint. Re-applied whenever either setting changes. Fail-soft like the terminal.
    /// </summary>
    private void ApplyConsoleEffect()
    {
        if (_commandLine == null)
            return;
        var settings = App.SettingsService.Settings;
        try
        {
            _commandLine.ApplyScreenEffect(settings.Crt, PhosphorTint(settings.Phosphor));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Command line screen effect could not be applied: {ex}");
            _commandLine.Effect = null;
        }
    }

    private static System.Windows.Media.Color? PhosphorTint(string mode) => mode switch
    {
        "Green" => System.Windows.Media.Color.FromRgb(0x33, 0xFF, 0x66),
        "Amber" => System.Windows.Media.Color.FromRgb(0xFF, 0xB0, 0x00),
        "White" => System.Windows.Media.Color.FromRgb(0xEE, 0xF4, 0xFF),
        _ => null
    };

    private static readonly TimeSpan ScreensaverIdleTime = TimeSpan.FromMinutes(3);
    private DateTime _lastInputUtc = DateTime.UtcNow;
    private System.Windows.Threading.DispatcherTimer? _idleTimer;

    private void SetScreensaverEnabled(bool enabled)
    {
        App.SettingsService.Settings.ScreensaverEnabled = enabled;
        App.SettingsService.Save();
        _lastInputUtc = DateTime.UtcNow;
    }

    private void StartIdleWatch()
    {
        PreviewMouseMove += (_, _) => _lastInputUtc = DateTime.UtcNow;
        PreviewMouseDown += (_, _) => _lastInputUtc = DateTime.UtcNow;
        PreviewKeyDown += (_, _) => _lastInputUtc = DateTime.UtcNow;

        _idleTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _idleTimer.Tick += (_, _) =>
        {
            // Only on a quiet home screen: not while connected, in the command line, or under another effect
            if (!App.SettingsService.Settings.ScreensaverEnabled
                || WindowState == WindowState.Minimized
                || _homeView == null || ContentArea.Content != _homeView
                || FxOverlayHost.Children.Count > 0 || EngineHost.Children.Count > 0
                || DateTime.UtcNow - _lastInputUtc < ScreensaverIdleTime)
                return;
            ShowScreensaver();
        };
        _idleTimer.Start();
    }

    private void ShowScreensaver()
    {
        var converter = new Converters.SnapshotPathToImageConverter();
        var slides = App.PhonebookService.Connections
            // Snapshots saved on disk, plus the bundled ones the preloaded boards use (never the "no snapshot" placeholder)
            .Where(c => !string.IsNullOrEmpty(c.SnapshotPath)
                        && (c.SnapshotPath.StartsWith("/Assets/snapshots/snapshot_", StringComparison.OrdinalIgnoreCase)
                            || System.IO.File.Exists(c.SnapshotPath)))
            .Select(c => (c.Name, Image: converter.Convert(
                c.SnapshotImagePath, typeof(System.Windows.Media.ImageSource), null,
                System.Globalization.CultureInfo.InvariantCulture) as System.Windows.Media.ImageSource))
            .Where(slide => slide.Image != null)
            .Select(slide => (slide.Name, slide.Image!))
            .ToList();
        if (slides.Count == 0)
        {
            var splash = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/splash_screen.png"));
            slides.Add(("TERMinator", splash));
        }

        var saver = new Controls.ScreensaverOverlay(slides);
        ShowFxOverlay(saver, handler => saver.Finished += handler);

        // The saver covers everything, so stop rendering the home screen underneath while it runs. Otherwise every
        // frame of the drifting picture re-renders the cards' glow effects (and any CRT shader) below it, which made
        // the movement lag badly. Hidden keeps the layout, so the window size doesn't change.
        ContentArea.Visibility = Visibility.Hidden;
        saver.Finished += (_, _) =>
        {
            ContentArea.Visibility = Visibility.Visible;
            _lastInputUtc = DateTime.UtcNow;
        };
    }

    void Controls.ICommandLineHost.QuitApp() => Close();

    /// <summary>Adds a full-window effect on top of everything and removes it again when it reports it's finished.</summary>
    private void ShowFxOverlay(FrameworkElement overlay, Action<EventHandler> subscribeFinished)
    {
        FxOverlayHost.Children.Add(overlay);
        subscribeFinished((_, _) =>
        {
            FxOverlayHost.Children.Remove(overlay);
            // Back to the command line underneath, if the effect was played from there
            if (_commandLine != null && FxOverlayHost.Children.Contains(_commandLine))
                _commandLine.FocusInput();
        });
    }

    private static readonly Key[] KonamiCode =
        [Key.Up, Key.Up, Key.Down, Key.Down, Key.Left, Key.Right, Key.Left, Key.Right, Key.B, Key.A];
    private readonly Queue<Key> _recentKeys = new();

    /// <summary>Up Up Down Down Left Right Left Right B A on the home screen plays the digital rain easter egg.</summary>
    private void TrackKonamiCode(Key key)
    {
        if (_homeView == null || ContentArea.Content != _homeView)
        {
            _recentKeys.Clear();
            return;
        }

        _recentKeys.Enqueue(key);
        while (_recentKeys.Count > KonamiCode.Length)
            _recentKeys.Dequeue();

        if (_recentKeys.Count == KonamiCode.Length && _recentKeys.SequenceEqual(KonamiCode))
        {
            _recentKeys.Clear();
            ShowMatrixRain();
        }
    }

    private void ShowMatrixRain()
    {
        var rain = new Controls.MatrixRainOverlay();
        ShowFxOverlay(rain, handler => rain.Finished += handler);
    }

    private static void SetZmodem8k(bool enable)
    {
        App.SettingsService.Settings.Zmodem8k = enable;
        App.SettingsService.Save();
        Services.NativeBridge.syncterm_zmodem_set_8k(enable ? 1 : 0);
    }

    private void SetHomeSideBySide(bool sideBySide)
    {
        App.SettingsService.Settings.HomeSideBySide = sideBySide;
        App.SettingsService.Save();
        _homeView?.SetSideBySide(sideBySide);
        FitWindowToHome();
    }

    /// <summary>
    /// Size the window to the home layout, which carries its own margins, instead of an arbitrary saved size.
    /// Runs on first launch (no saved placement yet) and when the side-by-side toggle changes the layout's footprint. Capped to the work area
    /// (the home view scales down if it still doesn't fit), then handed straight back to normal manual resizing.
    /// A maximized window is left alone.
    /// </summary>
    private void FitWindowToHome()
    {
        if (WindowState != WindowState.Normal || _homeView == null || ContentArea.Content != _homeView)
            return;

        // Settle any pending layout change first (e.g. the layout toggle). Fitting straight after SetSideBySide
        // measured stale card sizes, leaving the stacked Quick Connect card at its stretched side-by-side height.
        UpdateLayout();

        var work = GetCurrentMonitorWorkArea();
        MaxWidth = work.Width;
        MaxHeight = work.Height;

        // Measure the home layout at its natural size. With StretchDirection.Both the Viewbox scaled the layout up
        // to the work-area limits, so the "fit" just grew the window to fill the monitor. DownOnly still shrinks
        // it when the layout is bigger than the screen; ReleaseFit restores normal scaling afterwards.
        _homeView.HomeViewbox.StretchDirection = StretchDirection.DownOnly;
        SizeToContent = SizeToContent.WidthAndHeight;

        if (!IsLoaded)
        {
            // Launch: WindowStartupLocation centres the fitted size; release it once the first frame is up
            ContentRendered += ReleaseFitOnFirstRender;
            return;
        }

        // Already on screen: fit now, keeping the window centred where it was and inside the work area
        double centerX = Left + ActualWidth / 2;
        double centerY = Top + ActualHeight / 2;
        UpdateLayout();
        ReleaseFit();
        Left = Math.Clamp(centerX - ActualWidth / 2, work.Left, Math.Max(work.Left, work.Right - ActualWidth));
        Top = Math.Clamp(centerY - ActualHeight / 2, work.Top, Math.Max(work.Top, work.Bottom - ActualHeight));
    }

    private void ReleaseFitOnFirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= ReleaseFitOnFirstRender;
        ReleaseFit();
    }

    private void ReleaseFit()
    {
        SizeToContent = SizeToContent.Manual;
        MaxWidth = double.PositiveInfinity;
        MaxHeight = double.PositiveInfinity;
        if (_homeView != null)
            _homeView.HomeViewbox.StretchDirection = StretchDirection.Both;
    }

    private void NavigateToPhonebook()
    {
        _phonebookVm.Refresh();
        _phonebookView ??= new PhonebookView { DataContext = _phonebookVm };
        ContentArea.Content = _phonebookView;
        ApplyPhosphor(); // drops an unsaved preview if Preferences was left without Save or Cancel
        SetAppTitle();
        UpdateMenuState(false);
    }

    private void NavigateToTerminal()
    {
        if (_terminalView == null)
        {
            _terminalView = new TerminalView(_terminalVm);
            _terminalView.TerminalDimensionsChanged += OnTerminalDimensionsChanged;
            _terminalView.RainwireTrayHost.Content = _rainwireMenu.Tray;   // a Rainwire board's tray gadgets (RainwireGadgets.cs)
            _terminalView.TerminalCanvas.SizeChanged += (_, _) => FitRainwireMenu();
            // TRACE pictures belong to the live screen: hide them while scrolled back (UpdatePlacement)
            _terminalView.TerminalCanvas.ScrollbackChanged += _ => _trace.UpdatePlacement();
            // The view is created lazily, so hand it the stored CRT settings
            // the first time it exists.
            ApplyCrtToTerminal();
            AttachTerminalContextMenu();
        }
        ContentArea.Content = _terminalView;
        ApplyPhosphor(); // drops an unsaved preview if Preferences was left without Save or Cancel
        SetAppTitle();
        UpdateMenuState(true);

        // Focus the terminal canvas for keyboard input
        _terminalView.FocusTerminal();
    }

    private void NavigateToSettings()
    {
        _settingsView ??= new SettingsView { DataContext = _settingsVm };
        _settingsVm.Reload(); // the command line may have changed a setting since the view model last read them
        _settingsVm.RefreshCacheSize();
        ContentArea.Content = _settingsView;
        SetAppTitle();
        UpdateMenuState(false);
    }

    private void NavigateAfterSettings()
    {
        if (App.ConnectionManager.State == Services.ConnectionState.Connected)
            NavigateToTerminal();
        else
            NavigateToHome();
    }

    private void UpdateMenuState(bool connected)
    {
        // A board's menu drawn here (1.1.6) shows only over the terminal, not over Settings or the phonebook
        RainwireMenuHost.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        MenuDisconnect.IsEnabled = connected;
        MenuCopy.IsEnabled = connected;
        MenuPaste.IsEnabled = connected;
        MenuSelectAll.IsEnabled = connected;
        MenuSendFile.IsEnabled = connected;
        MenuReceiveFile.IsEnabled = connected;
        MenuSendXY.IsEnabled = connected;
        MenuReceiveXY.IsEnabled = connected;
        MenuLogSession.IsEnabled = connected;
        MenuSnapshot.IsEnabled = connected;
        MenuSaveScreenshot.IsEnabled = connected;
        MenuScrollback.IsEnabled = connected;

        // Send Login: only enabled when connected AND connection has saved credentials
        bool hasCredentials = connected && _activeConnection != null
            && !string.IsNullOrEmpty(_activeConnection.Username)
            && _activeConnection.SaveCredentials
            && App.CredentialService.GetPassword(_activeConnection.Id) != null;
        MenuSendLogin.IsEnabled = hasCredentials;

        // Disable aspect ratio lock when not on terminal view
        if (!connected)
        {
            _aspectRatioLocked = false;
            _activeConnection = null;
        }
    }

    // ================================================================
    // Connection handling
    // ================================================================

    /// <summary>What ssh.c logs (BLANK_LOGIN_NEEDS_CREDENTIALS) when a blank SSH login is refused.</summary>
    private const string BlankLoginNeedsCredentials =
        "This board wants an SSH username/password: tick Save credentials and enter them";

    private async void OnConnectRequested(SavedConnection connection)
    {
        // Each board opens in a window of its own, unless that's switched off
        if (LaunchesSessions)
        {
            LaunchSession(connection);
            return;
        }

        string? password = null;

        // Try to load saved credentials first
        if (connection.SaveCredentials)
            password = App.CredentialService.GetPassword(connection.Id);

        // SSH with saved credentials but no password saved yet: ask once (PromptForPassword saves it). With "Save
        // credentials" off there is no dialog at all: the call logs in blank and the board shows its own login
        // screen (SavedConnection.UsesBlankSshLogin).
        if (connection.Protocol == ConnectionProtocol.SSH && connection.SaveCredentials && string.IsNullOrEmpty(password))
        {
            password = PromptForPassword(connection);
            if (password == null) return; // User cancelled
        }

        // Save the pre-connection position and shape so disconnecting puts the window back exactly
        _preConnectBounds = GetNormalBounds();

        _activeConnection = connection;
        NavigateToTerminal();

        // Clear stale display from any previous session
        _terminalView!.TerminalCanvas.ResetDisplay();

        // Show connecting overlay while the TCP connect runs
        _terminalView.ShowConnecting(connection.Name);
        var connectLogShown = Stopwatch.StartNew();

        // If a previous connection was aborted (timeout/cancel), the native
        // syncterm_connect() was interrupted by closing its socket. Wait for it
        // to actually return before starting a new connection.
        // The overlay is already showing so the user just sees "Connecting to X...".
        if (_abortedConnectTask != null)
        {
            Services.ConnectionManager.Log("MainWindow: waiting for previous connect to finish...");
            _terminalView.AppendConnectLog("waiting for the previous attempt to release the line...",
                                           Services.ConnectionTracer.LineKind.Info);
            // The native TCP connect can't be interrupted — wait for it to time out.
            // Show "Connecting to X..." overlay during the wait.
            await _abortedConnectTask;
            Services.ConnectionManager.Log("MainWindow: previous connect finished, proceeding");
            _abortedConnectTask = null;
        }

        _connectCancelled = false;
        _connectCts?.Dispose();
        _connectCts = new CancellationTokenSource();
        _terminalView.CancelConnectRequested += OnCancelConnect;

        // Run connection on background thread, but race against the user's connection timeout
        // (Preferences > TERMINAL > Connection Timeout, default 10s)
        // and the cancel button. syncterm_connect() is a blocking native call
        // that can hang indefinitely — we can't cancel it, but we can stop waiting.
        // Narrate the attempt in the connecting overlay (resolve / tcp / handshake), so a stalled board shows where
        var tracer = new Services.ConnectionTracer(connection,
            (text, kind) => _terminalView?.AppendConnectLog(text, kind),
            status => _terminalView?.SetConnectStatus(status));
        tracer.Start();

        Services.ConnectionManager.Log($"MainWindow: starting ConnectTo for {connection.Name}");
        var connectTask = Task.Run(() => _terminalVm.ConnectTo(connection, password));
        int connectTimeoutSec = Models.AppSettings.ValidConnectionTimeout(App.SettingsService.Settings.ConnectionTimeoutSeconds);
        var timeoutTask = Task.Delay(connectTimeoutSec * 1000, _connectCts.Token);
        var winner = await Task.WhenAny(connectTask, timeoutTask);

        _terminalView.CancelConnectRequested -= OnCancelConnect;

        // If the user cancelled or we timed out, interrupt the hung native
        // connect so it returns quickly, then stash the task for cleanup later.
        if (_connectCancelled || (winner == timeoutTask && !connectTask.IsCompleted))
        {
            Services.ConnectionManager.Log($"MainWindow: connection {(_connectCancelled ? "cancelled" : "timed out")}, interrupting...");

            // Tell Connect() to bail out when syncterm_connect() returns
            _terminalVm.ConnectionManager.ConnectAborted = true;

            // Interrupt the blocking conn_connect() by calling syncterm_disconnect()
            // which closes the socket. Now safe — g_lock is not held during conn_connect().
            Task.Run(() =>
            {
                Services.ConnectionManager.Log("MainWindow: calling syncterm_disconnect...");
                try { Services.NativeBridge.syncterm_disconnect(); }
                catch (Exception ex) { Services.ConnectionManager.Log($"MainWindow: disconnect failed: {ex.Message}"); }
                Services.ConnectionManager.Log("MainWindow: syncterm_disconnect done");
            });

            // Stash the task — it will be awaited before the next connect
            _abortedConnectTask = connectTask;

            if (_connectCancelled)
            {
                tracer.Complete(success: false, timedOut: false, cancelled: true);
                return;
            }

            // Timed out — show failure dialog below
        }

        bool success;
        if (winner == timeoutTask)
        {
            success = false;
        }
        else
        {
            success = await connectTask;
        }
        tracer.Complete(success, timedOut: !success && winner == timeoutTask, cancelled: _connectCancelled);

        // Retrieve SSH debug log for encrypted protocols
        string? sshLog = null;
        if (connection.Protocol == ConnectionProtocol.SSH ||
            connection.Protocol == ConnectionProtocol.TelnetS)
        {
            sshLog = Services.ConnectionManager.GetSshDebugLog();
        }

        if (!success)
        {
            // If user already cancelled, we've already navigated home — don't do it again
            if (_connectCancelled) return;

            // The connection log stays up behind the failure dialog (it shows where the attempt stalled) and is
            // hidden once the dialog closes

            // A blank SSH login the board turned down (it wants a real SSH username/password): say what to do
            // rather than show the SSH log. The native side logs BlankLoginNeedsCredentials (ssh.c) in that case.
            if (connection.UsesBlankSshLogin && sshLog != null
                && sshLog.Contains(BlankLoginNeedsCredentials, StringComparison.Ordinal))
            {
                MessageBox.Show(this, $"{connection.Name}: {BlankLoginNeedsCredentials} in the phonebook entry.",
                                "TERMinator", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            // Always show SSH debug window for encrypted protocol failures
            else if (connection.Protocol == ConnectionProtocol.SSH ||
                     connection.Protocol == ConnectionProtocol.TelnetS)
            {
                var logText = !string.IsNullOrEmpty(sshLog)
                    ? sshLog
                    : $"Connection to {connection.Host}:{connection.Port} failed.\n" +
                      $"Protocol: {connection.Protocol}\n" +
                      $"Username: {connection.Username}\n\n" +
                      "(No SSH debug log was captured — the connection may have failed before SSH negotiation.)";
                var debugWindow = new SshDebugWindow(logText) { Owner = this };
                debugWindow.ShowDialog();
            }
            else
            {
                bool timedOut = winner == timeoutTask;
                ShowConnectionFailedDialog(connection.Name, timedOut);
            }
            _terminalView.HideConnecting();
            NavigateToHome();
        }
        else
        {
            _commandLineSessionConnected = true;

            // A linked window (12.73) is part of its parent's call, not a call of its own: no call count, last call,
            // recent list or call log
            if (!connection.Linked)
            {
                // Every successful call counts toward the elite rank. Added to the count on disk, since other BBS
                // windows count their calls too.
                App.SettingsService.Update(s => s.TotalCalls++);
                // The phonebook's "last call" (TerminalViewModel set it on this window's copy of the entry)
                App.PhonebookService.UpdateEntry(connection.Id, c => c.LastConnected = connection.LastConnected);

                // Per-board call log; time online and data are added when the call ends
                App.CallStatsService.BeginCall(connection);
            }

            // On success, log to debug output (not a popup)
            if (!string.IsNullOrEmpty(sshLog))
                System.Diagnostics.Debug.WriteLine($"SSH Debug Log:\n{sshLog}");

            // Fast connections would flash the connection log past unread: hold it until it has been up for a
            // moment and has finished typing out (ending on CONNECT), capped so a long log can't stall the session.
            // The session is already live, so the board's output keeps drawing behind the overlay.
            var holds = new List<Task> { _terminalView.WhenConnectLogTypedAsync(MaxConnectLogTypingWait) };
            var holdLog = MinConnectLogDisplay - connectLogShown.Elapsed;
            if (holdLog > TimeSpan.Zero)
                holds.Add(Task.Delay(holdLog));
            await Task.WhenAll(holds);

            // The board may have hung up, or the user left, during the hold
            if (ContentArea.Content != _terminalView || !_terminalVm.IsConnected)
                return;

            _terminalView.ShowConnected(connection);

            // PETSCII keyboard translation for the Commodore modes, and the display aspect the
            // mode's picture had on real hardware — 4:3 for the ANSI modes, 6:5 for C64/C128 40-col.
            _terminalView.TerminalCanvas.PetsciiMode =
                Services.ConnectionManager.IsCommodoreMode(connection.ScreenMode);
            _terminalView.TerminalCanvas.DisplayAspect =
                Services.ConnectionManager.GetDisplayAspect(connection.ScreenMode);

            // Load font data (cached during Connect, safe to call here)
            var fontData = App.ConnectionManager.CachedFontBitmap;
            if (fontData != null)
                _terminalView.SetFontData(fontData);

            _terminalView.TerminalCanvas.SetFontSmoothing(
                App.SettingsService.Settings.FontSmoothing);
            _rainwireMenu.SmoothPixels = App.SettingsService.Settings.FontSmoothing;

            // Trigger aspect ratio lock using the connection's configured screen mode.
            // We use the known dimensions rather than canvas.Columns/Rows because
            // the first screen update may not have arrived yet (canvas still at defaults).
            var (connectCols, connectRows) = Services.ConnectionManager.GetScreenModeDimensions(connection.ScreenMode);
            Dispatcher.BeginInvoke(() =>
            {
                AdjustWindowForTerminal(connectCols, connectRows);
            }, System.Windows.Threading.DispatcherPriority.Loaded);

            _terminalView.FocusTerminal();
        }
    }

    /// <summary>Minimum time the connection log stays up on a successful connect, so it can be read.</summary>
    private static readonly TimeSpan MinConnectLogDisplay = TimeSpan.FromSeconds(1.2);

    /// <summary>Longest a successful connect waits for the connection log to finish typing out.</summary>
    private static readonly TimeSpan MaxConnectLogTypingWait = TimeSpan.FromSeconds(2.5);

    private bool _connectCancelled;
    private CancellationTokenSource? _connectCts;
    private Task? _abortedConnectTask;

    private void OnCancelConnect()
    {
        _connectCancelled = true;
        _connectCts?.Cancel();
        _terminalView?.HideConnecting();
        NavigateToHome();
    }

    private void ShowDisconnectedDialog(string bbsName)
    {
        var dlg = new Window
        {
            Title = "Disconnected",
            Width = 380,
            Height = 220,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new StackPanel { Margin = new Thickness(24) };

        panel.Children.Add(new TextBlock
        {
            Text = "DISCONNECTED",
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = (System.Windows.Media.Brush)FindResource("AccentAmberBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        });

        panel.Children.Add(new TextBlock
        {
            Text = $"Session with {bbsName} has ended.",
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 6)
        });

        // Closes itself after a countdown, like the transfer window (user 2026-10-08); OK closes it at once
        var countdown = new TextBlock
        {
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 14)
        };
        panel.Children.Add(countdown);

        var btn = new Button
        {
            Content = "OK",
            Width = 100,
            HorizontalAlignment = HorizontalAlignment.Right,
            IsDefault = true
        };
        btn.Click += (_, _) => dlg.Close();
        panel.Children.Add(btn);

        int secondsLeft = DisconnectedAutoCloseSeconds;
        countdown.Text = $"Closing in {secondsLeft}s";
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (--secondsLeft <= 0)
            {
                timer.Stop();
                dlg.Close();
                return;
            }
            countdown.Text = $"Closing in {secondsLeft}s";
        };
        dlg.Closed += (_, _) => timer.Stop();
        timer.Start();

        dlg.Content = panel;
        dlg.ShowDialog();
    }

    /// <summary>Seconds the "Disconnected" notice stays up before closing itself.</summary>
    private const int DisconnectedAutoCloseSeconds = 10;

    private void ShowConnectionFailedDialog(string bbsName, bool timedOut)
    {
        var title = timedOut ? "CONNECTION TIMED OUT" : "CONNECTION FAILED";
        var message = timedOut
            ? $"Could not reach {bbsName} within {Models.AppSettings.ValidConnectionTimeout(App.SettingsService.Settings.ConnectionTimeoutSeconds)} seconds."
            : $"Failed to connect to {bbsName}.";

        var dlg = new Window
        {
            Title = title,
            Width = 380,
            Height = 220,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new StackPanel { Margin = new Thickness(24) };

        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = (System.Windows.Media.Brush)FindResource("AccentAmberBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        });

        panel.Children.Add(new TextBlock
        {
            Text = message,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 20)
        });

        var btn = new Button
        {
            Content = "OK",
            Width = 100,
            HorizontalAlignment = HorizontalAlignment.Right,
            IsDefault = true
        };
        btn.Click += (_, _) => dlg.Close();
        panel.Children.Add(btn);

        dlg.Content = panel;
        dlg.ShowDialog();
    }

    private async Task SendLoginSequence()
    {
        if (_activeConnection == null) return;

        var username = _activeConnection.Username;
        var password = App.CredentialService.GetPassword(_activeConnection.Id);
        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password)) return;

        // Disable the menu item while sending to prevent double-clicks
        MenuSendLogin.IsEnabled = false;
        try
        {
            await App.ConnectionManager.SendLoginSequenceAsync(username, password);
        }
        finally
        {
            // Re-enable if still connected
            if (App.ConnectionManager.State == Services.ConnectionState.Connected)
                MenuSendLogin.IsEnabled = true;
        }
    }

    private string? PromptForPassword(SavedConnection connection)
    {
        bool needUsername = string.IsNullOrEmpty(connection.Username);

        var dialog = new Window
        {
            Title = $"SSH Login — {connection.Host}",
            Width = 400,
            Height = needUsername ? 240 : 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new System.Windows.Controls.StackPanel
        {
            Margin = new Thickness(20)
        };

        // Username field (only shown when connection has no username)
        System.Windows.Controls.TextBox? usernameBox = null;
        if (needUsername)
        {
            var usernameLabel = new System.Windows.Controls.Label
            {
                Content = "Username:"
            };
            usernameBox = new System.Windows.Controls.TextBox
            {
                Margin = new Thickness(0, 4, 0, 12)
            };
            panel.Children.Add(usernameLabel);
            panel.Children.Add(usernameBox);
        }

        var passwordLabel = new System.Windows.Controls.Label
        {
            Content = needUsername
                ? "Password:"
                : $"Password for {connection.Username}@{connection.Host}:"
        };

        var passwordBox = new System.Windows.Controls.PasswordBox
        {
            Margin = new Thickness(0, 4, 0, 16)
        };

        var buttonPanel = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        string? result = null;

        var okButton = new System.Windows.Controls.Button
        {
            Content = "Connect",
            Width = 90,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        okButton.Click += (_, _) =>
        {
            // Set username on the connection if it was prompted
            if (usernameBox != null && !string.IsNullOrWhiteSpace(usernameBox.Text))
                connection.Username = usernameBox.Text.Trim();

            result = passwordBox.Password;
            dialog.DialogResult = true;
        };

        var cancelButton = new System.Windows.Controls.Button
        {
            Content = "Cancel",
            Width = 90,
            Style = (Style)FindResource("DangerButton"),
            IsCancel = true
        };

        buttonPanel.Children.Add(okButton);
        buttonPanel.Children.Add(cancelButton);

        panel.Children.Add(passwordLabel);
        panel.Children.Add(passwordBox);
        panel.Children.Add(buttonPanel);

        dialog.Content = panel;

        // Focus the first empty field
        if (usernameBox != null)
            usernameBox.Focus();
        else
            passwordBox.Focus();

        if (dialog.ShowDialog() == true)
        {
            // Save credentials if requested
            if (connection.SaveCredentials && result != null)
                App.CredentialService.SavePassword(connection.Id, result);
            return result;
        }

        return null;
    }

    private void OnTerminalDimensionsChanged(int cols, int rows)
    {
        // Defer to after layout so canvas has been arranged
        Dispatcher.BeginInvoke(() => AdjustWindowForTerminal(cols, rows),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void AdjustWindowForTerminal(int cols, int rows)
    {
        if (_terminalView == null)
            return;

        int fontH = _terminalView.TerminalCanvas.FontDataHeight;
        double bitmapW = cols * 8.0;
        double bitmapH = rows * fontH;
        // The forced display aspect (4:3 for the ANSI modes, 6:5 for the 40-column Commodore
        // ones) sizes the window by that aspect rather than by the raw bitmap, so the picture
        // keeps the shape it had on the hardware instead of the shape of its pixel grid.
        if (_terminalView.TerminalCanvas.DisplayAspect is double forcedAspect && forcedAspect > 0)
            bitmapH = bitmapW / forcedAspect;

        // Calculate chrome (non-content area) by measuring the difference
        // between window size and content area
        double chromeW = Width - ContentArea.ActualWidth;
        double chromeH = Height - ContentArea.ActualHeight;
        // Use sensible defaults if layout hasn't happened yet
        if (chromeW <= 0 || double.IsNaN(chromeW)) chromeW = _chromeWidth > 0 ? _chromeWidth : 16;
        if (chromeH <= 0 || double.IsNaN(chromeH)) chromeH = _chromeHeight > 0 ? _chromeHeight : 60;
        _chromeWidth = chromeW;
        _chromeHeight = chromeH;

        // Account for status bar height inside the content area.
        // Use measured height, or a fallback estimate (~28px) if not laid out yet.
        double statusBarH = _terminalView.StatusBarActualHeight;
        if (statusBarH <= 0) statusBarH = 28;
        _statusBarHeight = statusBarH;

        // Store the terminal bitmap aspect ratio for resize locking
        _terminalAspectRatio = bitmapW / bitmapH;

        // Size window to fit the terminal bitmap at the current width
        double contentW = Width - _chromeWidth;
        double scale = contentW / bitmapW;
        double contentH = Math.Ceiling(bitmapH * scale) + statusBarH;

        // Clamp to current monitor work area
        var workArea = GetCurrentMonitorWorkArea();
        double newWindowW = Width;
        double newWindowH = contentH + _chromeHeight;

        // If the computed height exceeds the work area, shrink width to fit
        if (newWindowH > workArea.Height)
        {
            newWindowH = workArea.Height;
            contentH = newWindowH - _chromeHeight;
            double termContentH = contentH - statusBarH;
            scale = termContentH / bitmapH;
            contentW = bitmapW * scale;
            newWindowW = contentW + _chromeWidth;
        }

        newWindowH = Math.Max(newWindowH, MinHeight);
        newWindowW = Math.Max(newWindowW, MinWidth);

        Width = newWindowW;
        Height = newWindowH;

        // Enable aspect ratio locking now that we know the ratio
        _aspectRatioLocked = true;

        // Keep window on screen
        if (Top + newWindowH > workArea.Bottom)
            Top = Math.Max(workArea.Top, workArea.Bottom - newWindowH);
        if (Left + newWindowW > workArea.Right)
            Left = Math.Max(workArea.Left, workArea.Right - newWindowW);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Intercept maximize when aspect ratio is locked — toggle between
        // aspect-ratio-maximized and the previous normal size
        if (msg == WM_SYSCOMMAND && (wParam.ToInt32() & 0xFFF0) == SC_MAXIMIZE
            && _aspectRatioLocked && _terminalAspectRatio > 0)
        {
            if (_aspectRatioMaximized)
            {
                // Restore to pre-maximize size/position
                Width = _preMaxWidth;
                Height = _preMaxHeight;
                Left = _preMaxLeft;
                Top = _preMaxTop;
                _aspectRatioMaximized = false;
            }
            else
            {
                // Save current size/position before maximizing
                _preMaxWidth = Width;
                _preMaxHeight = Height;
                _preMaxLeft = Left;
                _preMaxTop = Top;

                // Re-measure chrome and status bar for accuracy
                double chromeW = Width - ContentArea.ActualWidth;
                double chromeH = Height - ContentArea.ActualHeight;
                if (chromeW > 0 && !double.IsNaN(chromeW)) _chromeWidth = chromeW;
                if (chromeH > 0 && !double.IsNaN(chromeH)) _chromeHeight = chromeH;
                if (_terminalView != null)
                {
                    double sbH = _terminalView.StatusBarActualHeight;
                    if (sbH > 0) _statusBarHeight = sbH;
                }

                // Work in physical pixels via Win32 to avoid DPI rounding gaps
                var hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                GetMonitorInfo(hMonitor, ref mi);

                int waX = mi.rcWork.Left;
                int waY = mi.rcWork.Top;
                int waW = mi.rcWork.Right - mi.rcWork.Left;
                int waH = mi.rcWork.Bottom - mi.rcWork.Top;

                // Get DPI scale to convert chrome/statusbar (in DIPs) to pixels
                // Use per-monitor DPI query for correct scaling on external displays
                double dpiScale;
                if (GetDpiForMonitor(hMonitor, 0, out uint monDpiX, out _) == 0 && monDpiX > 0)
                    dpiScale = monDpiX / 96.0;
                else
                {
                    var source = PresentationSource.FromVisual(this);
                    dpiScale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                }
                int chromePxW = (int)Math.Round(_chromeWidth * dpiScale);
                int chromePxH = (int)Math.Round(_chromeHeight * dpiScale);
                int statusPxH = (int)Math.Round(_statusBarHeight * dpiScale);

                int contentPxW = waW - chromePxW;
                int contentPxH = waH - chromePxH - statusPxH;

                double termH, contentW;
                if ((double)contentPxW / contentPxH > _terminalAspectRatio)
                {
                    termH = contentPxH;
                    contentW = termH * _terminalAspectRatio;
                }
                else
                {
                    contentW = contentPxW;
                    termH = contentW / _terminalAspectRatio;
                }

                int winW = (int)Math.Round(contentW) + chromePxW;
                int winH = waH;
                int winX = waX + (waW - winW) / 2;
                int winY = waY;

                // Compensate for DWM invisible border/shadow (Win10/11)
                // The window rect includes invisible pixels that don't render,
                // so we need to extend the rect to make the visible area fill the work area.
                GetWindowRect(hwnd, out RECT winRect);
                if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT visibleRect, Marshal.SizeOf<RECT>()) == 0)
                {
                    int borderL = visibleRect.Left - winRect.Left;
                    int borderR = winRect.Right - visibleRect.Right;
                    int borderT = visibleRect.Top - winRect.Top;
                    int borderB = winRect.Bottom - visibleRect.Bottom;
                    winX -= borderL;
                    winY -= borderT;
                    winW += borderL + borderR;
                    winH += borderT + borderB;
                }

                SetWindowPos(hwnd, IntPtr.Zero, winX, winY, winW, winH, SWP_NOZORDER);
                _aspectRatioMaximized = true;
            }

            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_SIZING && _aspectRatioLocked && _terminalAspectRatio > 0)
        {
            _aspectRatioMaximized = false; // manual resize exits maximized state
            var rect = Marshal.PtrToStructure<RECT>(lParam);
            int edge = wParam.ToInt32();

            double windowW = rect.Right - rect.Left;
            double windowH = rect.Bottom - rect.Top;
            double contentW = windowW - _chromeWidth;
            double contentH = windowH - _chromeHeight;

            // The content area = terminal bitmap + status bar.
            // Aspect ratio applies only to the terminal bitmap portion.
            double sbH = _statusBarHeight;

            // Enforce the terminal aspect ratio on the content area
            double termH;
            switch (edge)
            {
                case WMSZ_LEFT:
                case WMSZ_RIGHT:
                    // Width is driving — compute terminal height from width
                    termH = contentW / _terminalAspectRatio;
                    rect.Bottom = rect.Top + (int)(termH + sbH + _chromeHeight);
                    break;
                case WMSZ_TOP:
                case WMSZ_BOTTOM:
                    // Height is driving — compute width from terminal height
                    termH = contentH - sbH;
                    if (termH < 1) termH = 1;
                    contentW = termH * _terminalAspectRatio;
                    rect.Right = rect.Left + (int)(contentW + _chromeWidth);
                    break;
                case WMSZ_TOPLEFT:
                    termH = contentW / _terminalAspectRatio;
                    rect.Top = rect.Bottom - (int)(termH + sbH + _chromeHeight);
                    break;
                case WMSZ_TOPRIGHT:
                    termH = contentW / _terminalAspectRatio;
                    rect.Top = rect.Bottom - (int)(termH + sbH + _chromeHeight);
                    break;
                case WMSZ_BOTTOMLEFT:
                case WMSZ_BOTTOMRIGHT:
                    termH = contentW / _terminalAspectRatio;
                    rect.Bottom = rect.Top + (int)(termH + sbH + _chromeHeight);
                    break;
            }

            Marshal.StructureToPtr(rect, lParam, false);
            handled = true;
        }

        // Home screen: keep the content area at the home layout's shape while drag-resizing, so the scaling Viewbox
        // fills it with no empty bands at the sides. Full screen and maximized windows aren't drag-sized, so they
        // simply centre the layout.
        if (msg == WM_SIZING && !handled && HomeResizeAspect() is double homeAspect)
        {
            var rect = Marshal.PtrToStructure<RECT>(lParam);
            int edge = wParam.ToInt32();

            // WM_SIZING works in device pixels, so measure the chrome (borders, title bar, menu) in the same units
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            double chromeW = Math.Max(0, (ActualWidth - ContentArea.ActualWidth) * dpi.DpiScaleX);
            double chromeH = Math.Max(0, (ActualHeight - ContentArea.ActualHeight) * dpi.DpiScaleY);
            double contentW = Math.Max(1, rect.Right - rect.Left - chromeW);
            double contentH = Math.Max(1, rect.Bottom - rect.Top - chromeH);

            switch (edge)
            {
                case WMSZ_TOP:
                case WMSZ_BOTTOM:
                    // Height is driving: derive the width
                    rect.Right = rect.Left + (int)Math.Round(contentH * homeAspect + chromeW);
                    break;
                case WMSZ_TOPLEFT:
                case WMSZ_TOPRIGHT:
                    // Width is driving, and the top edge is the one being dragged
                    rect.Top = rect.Bottom - (int)Math.Round(contentW / homeAspect + chromeH);
                    break;
                default:
                    // Left, right and the bottom corners: width is driving, derive the height
                    rect.Bottom = rect.Top + (int)Math.Round(contentW / homeAspect + chromeH);
                    break;
            }

            Marshal.StructureToPtr(rect, lParam, false);
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>The home layout's aspect ratio when a drag-resize should keep it; null when it shouldn't apply.</summary>
    private double? HomeResizeAspect()
    {
        if (_homeView == null || ContentArea.Content != _homeView || _isFullScreen || WindowState != WindowState.Normal)
            return null;

        double aspect = _homeView.LayoutAspectRatio;
        return aspect > 0 ? aspect : null;
    }

    // ================================================================
    // CRT / Scanline effect
    // ================================================================

    private CrtSettingsWindow? _crtOptionsWindow;

    /// <summary>
    /// Opens the CRT tuning window. Everything — the on/off switch, the
    /// presets and the individual sliders — lives in that one window, so the
    /// View menu stays a single entry and there is no second copy of the state
    /// to keep in step.
    /// </summary>
    private void ShowCrtOptions()
    {
        if (_crtOptionsWindow != null)
        {
            _crtOptionsWindow.Activate();
            return;
        }

        var crt = App.SettingsService.Settings.Crt;

        // Modeless, so the terminal keeps running behind it and the look can be
        // dialed in against real ANSI art.
        var dialog = new CrtSettingsWindow(crt, live =>
        {
            crt.CopyFrom(live);
            ApplyCrtToTerminal();
            ApplyCrtToHome();
            ApplyConsoleEffect();
        })
        {
            Owner = this
        };

        dialog.Closed += (_, _) =>
        {
            _crtOptionsWindow = null;
            App.SettingsService.Save();
        };
        _crtOptionsWindow = dialog;
        dialog.Show();
    }

    /// <summary>
    /// Pushes the current CRT settings at the live terminal.
    ///
    /// Deliberately fail-soft: App.OnStartup turns any unhandled dispatcher
    /// exception into Shutdown(1), and a cosmetic filter must never be able to
    /// drop a connected BBS session. A broken effect degrades to no effect.
    /// </summary>
    private void ApplyCrtToTerminal()
    {
        try
        {
            _terminalView?.ApplyCrtSettings(App.SettingsService.Settings.Crt);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CRT effect could not be applied: {ex}");
            _terminalView?.DisableCrtEffect();
        }
    }

    /// <summary>
    /// Pushes the current CRT settings at the home screen's Quick Connect thumbnails, so toggling CRT mode changes
    /// how they look too. Fail-soft for the same reason as the terminal: a cosmetic filter must never take the app down.
    /// </summary>
    private void ApplyCrtToHome()
    {
        try
        {
            _homeView?.ApplyCrtSettings(App.SettingsService.Settings.Crt);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"CRT effect could not be applied to the home screen: {ex}");
            _homeView?.DisableCrtEffect();
        }
    }

    // ================================================================
    // ZMODEM Transfer handling
    // ================================================================

    private void OnZmodemDetected(int direction)
    {
        Dispatcher.Invoke(() =>
        {
            // A Rainwire file drop's transfer runs whatever the auto-detect setting, and with no picker
            if (_fileDrops.HandleZmodem(direction))
                return;
            if (!App.SettingsService.Settings.AutoDetectZmodem)
            {
                Services.NativeBridge.syncterm_clear_zmodem_detected();
                return;
            }

            if (direction == -100)
            {
                // Download detected
                ShowReceiveTransfer();
            }
            else if (direction == -101)
            {
                // Upload detected
                ShowSendFileDialog();
            }
        });
    }

    private void ShowReceiveTransfer()
    {
        App.ConnectionManager.SetTransferInProgress(true);
        var dialog = new TransferDialog(App.ConnectionManager)
        {
            Owner = this
        };

        dialog.StartReceive();

        _trace.TransferStarted();   // a module Rainwire closed for this stays on screen, dimmed (Close;hold=1)
        dialog.ShowDialog();
        _trace.TransferEnded();
        _rainwireDesk.RefocusAfterDialog();
        Services.NativeBridge.syncterm_clear_zmodem_detected();
    }

    private void ShowSendFileDialog()
    {
        _trace.TransferStarted();
        try
        {
            ShowSendFileDialogCore();
        }
        finally
        {
            _trace.TransferEnded();
        }
    }

    private void ShowSendFileDialogCore()
    {
        var openFile = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select file(s) to send",
            Filter = "All Files (*.*)|*.*",
            Multiselect = true
        };

        if (openFile.ShowDialog(this) == true)
        {
            App.ConnectionManager.SetTransferInProgress(true);
            var dialog = new TransferDialog(App.ConnectionManager)
            {
                Owner = this
            };

            dialog.StartSend(openFile.FileNames);

            dialog.ShowDialog();
            _rainwireDesk.RefocusAfterDialog();
            Services.NativeBridge.syncterm_clear_zmodem_detected();
        }
        else
        {
            // User cancelled file picker — clear the ZMODEM detected flag
            // so the auto-detect can fire again for the next transfer
            Services.NativeBridge.syncterm_clear_zmodem_detected();
        }
    }

    // ================================================================
    // Rainwire file drops (RainwireWm/RainwireFileDrops.cs)
    // ================================================================

    private void OnOsFilesDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;   // not files from the OS (the phonebook's own tile drags)
        e.Effects = _fileDrops.CanTake(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnOsFilesDrop(object sender, DragEventArgs e)
    {
        string[] paths;
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] p)
                return;
            paths = p;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or OutOfMemoryException)
        {
            return;   // some drag sources (Outlook, a zip folder) offer files they can't hand over: not ours to take
        }
        if (_fileDrops.Drop(e, paths))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    /// <summary>FileGo: the board's ZRINIT came; send exactly these files, no picker, the dialog for progress.</summary>
    private void RunDropSend(string[] paths)
    {
        App.ConnectionManager.SetTransferInProgress(true);
        var dialog = new TransferDialog(App.ConnectionManager) { Owner = this };
        dialog.StartSend(paths);
        _trace.TransferStarted();
        dialog.ShowDialog();
        _trace.TransferEnded();
        _rainwireDesk.RefocusAfterDialog();
        Services.NativeBridge.syncterm_clear_zmodem_detected();
    }

    /// <summary>
    /// FileGet: the board's ZMODEM send came; receive into a temporary folder with no dialog but the progress one.
    /// Not modal: an OS drop target may be waiting for the file inside its own call (OsFileDrag), and done says when
    /// it's there, without waiting for the dialog's auto-close.
    /// </summary>
    private void RunDropReceive(string folder, Action<bool> done)
    {
        Services.NativeBridge.syncterm_set_download_dir(folder);
        bool restored = false;
        void Restore()
        {
            if (restored)
                return;
            restored = true;
            var dir = App.SettingsService.Settings.DownloadDirectory;
            if (string.IsNullOrWhiteSpace(dir))
                dir = Models.AppSettings.GetDefaultDownloadDir();
            Services.NativeBridge.syncterm_set_download_dir(dir);
        }
        App.ConnectionManager.SetTransferInProgress(true);
        var dialog = new TransferDialog(App.ConnectionManager) { Owner = this };
        dialog.Finished += ok =>
        {
            Restore();
            done(ok);
        };
        dialog.Closed += (_, _) =>
        {
            Restore();
            _trace.TransferEnded();
            _rainwireDesk.RefocusAfterDialog();
            Services.NativeBridge.syncterm_clear_zmodem_detected();
        };
        _trace.TransferStarted();
        dialog.StartReceive();
        dialog.Show();
    }

    // ================================================================
    // X/YMODEM Transfer handling
    //
    // Nothing here is auto-detected. ZMODEM announces itself with "**\x18B00"
    // and we pop the dialog off the back of that; an X/YMODEM sender just starts
    // NAKing into the void, so the user tells the BBS which protocol to use and
    // then picks the same one from this menu. Order matters: start it on the
    // BBS first, then here — the protocol retries the handshake for a while, so
    // a few seconds of slack either way is fine.
    // ================================================================

    private void ShowXmodemSendDialog(int mode, string protocolName)
    {
        var openFile = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Select a file to send via {protocolName}",
            Filter = "All Files (*.*)|*.*",
            Multiselect = false   // X/YMODEM batch is not supported — see StartXmodemSend
        };

        if (openFile.ShowDialog(this) != true)
            return;

        App.ConnectionManager.SetTransferInProgress(true);
        var dialog = new TransferDialog(App.ConnectionManager)
        {
            Owner = this,
            Title = $"{protocolName} Upload"
        };

        dialog.StartXmodemSend(openFile.FileName, mode);
        dialog.ShowDialog();
        _rainwireDesk.RefocusAfterDialog();
    }

    private void ShowXmodemReceive(int mode, string protocolName)
    {
        string? savePath = null;

        // XMODEM carries no filename, so the only way to know where this lands
        // is to ask. YMODEM sends the name in its header block and goes straight
        // to the download directory.
        if ((mode & Services.NativeBridge.XferMode.Xmodem) != 0)
        {
            var downloadDir = App.SettingsService.Settings.DownloadDirectory;
            if (string.IsNullOrWhiteSpace(downloadDir))
                downloadDir = Models.AppSettings.GetDefaultDownloadDir();

            try { System.IO.Directory.CreateDirectory(downloadDir); } catch { /* the save dialog will complain */ }

            var saveFile = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save the incoming XMODEM file as",
                Filter = "All Files (*.*)|*.*",
                InitialDirectory = downloadDir,
                FileName = "download.bin",
                OverwritePrompt = true
            };

            if (saveFile.ShowDialog(this) != true)
                return;

            savePath = saveFile.FileName;

            // The Save dialog has already asked about an existing file and the
            // user said yes, so tell the native side to honour that. Without
            // the flag xmodem_recv_files() side-steps the collision by writing
            // "download (1).bin" instead — which looks exactly like a transfer
            // that silently did nothing, because the file the user was watching
            // never changes.
            mode |= Services.NativeBridge.XferMode.Overwrite;
        }

        App.ConnectionManager.SetTransferInProgress(true);
        var dialog = new TransferDialog(App.ConnectionManager)
        {
            Owner = this,
            Title = $"{protocolName} Download"
        };

        dialog.StartXmodemReceive(savePath, mode);
        dialog.ShowDialog();
        _rainwireDesk.RefocusAfterDialog();
    }

    // ================================================================
    // Edit Connection Dialog
    // ================================================================

    private void OnEditConnection(SavedConnection connection)
    {
        var dialog = new Window
        {
            Title = "Edit Connection",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };

        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(20), VerticalAlignment = VerticalAlignment.Top };
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int row = 0;
        void AddRow() { grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto }); }

        // Name
        AddRow();
        var nameLabel = new System.Windows.Controls.Label { Content = "Name:" };
        System.Windows.Controls.Grid.SetRow(nameLabel, row); System.Windows.Controls.Grid.SetColumn(nameLabel, 0);
        var nameBox = new System.Windows.Controls.TextBox { Text = connection.Name, Margin = new Thickness(0, 2, 0, 6) };
        System.Windows.Controls.Grid.SetRow(nameBox, row); System.Windows.Controls.Grid.SetColumn(nameBox, 1);
        grid.Children.Add(nameLabel); grid.Children.Add(nameBox); row++;

        // Host
        AddRow();
        var hostLabel = new System.Windows.Controls.Label { Content = "Host:" };
        System.Windows.Controls.Grid.SetRow(hostLabel, row); System.Windows.Controls.Grid.SetColumn(hostLabel, 0);
        var hostBox = new System.Windows.Controls.TextBox { Text = connection.Host, Margin = new Thickness(0, 2, 0, 6) };
        System.Windows.Controls.Grid.SetRow(hostBox, row); System.Windows.Controls.Grid.SetColumn(hostBox, 1);
        grid.Children.Add(hostLabel); grid.Children.Add(hostBox); row++;

        // Port
        AddRow();
        var portLabel = new System.Windows.Controls.Label { Content = "Port:" };
        System.Windows.Controls.Grid.SetRow(portLabel, row); System.Windows.Controls.Grid.SetColumn(portLabel, 0);
        var portBox = new System.Windows.Controls.TextBox { Text = connection.Port.ToString(), Margin = new Thickness(0, 2, 0, 6) };
        System.Windows.Controls.Grid.SetRow(portBox, row); System.Windows.Controls.Grid.SetColumn(portBox, 1);
        grid.Children.Add(portLabel); grid.Children.Add(portBox); row++;

        // Protocol
        AddRow();
        var protoLabel = new System.Windows.Controls.Label { Content = "Protocol:" };
        System.Windows.Controls.Grid.SetRow(protoLabel, row); System.Windows.Controls.Grid.SetColumn(protoLabel, 0);
        var protoCombo = new System.Windows.Controls.ComboBox
        {
            ItemsSource = Enum.GetValues<ConnectionProtocol>(),
            SelectedItem = connection.Protocol,
            Margin = new Thickness(0, 2, 0, 6)
        };
        System.Windows.Controls.Grid.SetRow(protoCombo, row); System.Windows.Controls.Grid.SetColumn(protoCombo, 1);
        grid.Children.Add(protoLabel); grid.Children.Add(protoCombo); row++;

        // Changing protocol swaps in that protocol's default port, but only if the port
        // box still holds the previous protocol's default (a custom port is left alone).
        var previousProtocol = connection.Protocol;
        protoCombo.SelectionChanged += (_, _) =>
        {
            if (protoCombo.SelectedItem is not ConnectionProtocol newProto) return;
            if (int.TryParse(portBox.Text.Trim(), out int cur) && cur == SavedConnection.GetDefaultPort(previousProtocol))
                portBox.Text = SavedConnection.GetDefaultPort(newProto).ToString();
            previousProtocol = newProto;
        };

        // Screen Mode
        AddRow();
        var modeLabel = new System.Windows.Controls.Label { Content = "Screen Mode:" };
        System.Windows.Controls.Grid.SetRow(modeLabel, row); System.Windows.Controls.Grid.SetColumn(modeLabel, 0);
        var screenModes = new[] { "80x25", "80x30", "80x40", "80x50", "132x25", "132x30", "132x40", "132x50", "132x60",
                                  "C64 40x25 (PETSCII)", "C128 40x25 (PETSCII)", "C128 80x25 (PETSCII)" };
        var modeCombo = new System.Windows.Controls.ComboBox
        {
            ItemsSource = screenModes,
            SelectedIndex = connection.ScreenMode >= 0 && connection.ScreenMode < screenModes.Length
                ? connection.ScreenMode : 0,
            Margin = new Thickness(0, 2, 0, 6)
        };
        System.Windows.Controls.Grid.SetRow(modeCombo, row); System.Windows.Controls.Grid.SetColumn(modeCombo, 1);
        grid.Children.Add(modeLabel); grid.Children.Add(modeCombo); row++;

        // Font
        AddRow();
        var fontLabel = new System.Windows.Controls.Label { Content = "Font:" };
        System.Windows.Controls.Grid.SetRow(fontLabel, row); System.Windows.Controls.Grid.SetColumn(fontLabel, 0);
        // No Commodore entries on purpose: in a C64/C128 screen mode the board drives the
        // character set with PETSCII 0x0E / 0x8E, so a manual upper/lower choice is redundant and
        // would only fight the board. The font picker applies to the ANSI modes.
        var fonts = new[] { "Codepage 437 English", "P0T NOoDLE", "mO'sOul", "MicroKnight Plus", "Topaz Plus", "MicroKnight", "Topaz" };
        var fontCombo = new System.Windows.Controls.ComboBox
        {
            ItemsSource = fonts,
            Margin = new Thickness(0, 2, 0, 6)
        };
        var fontForLookup = connection.FontName switch
        {
            "Topaz Plus (Amiga)" => "Topaz Plus",
            "P0T NOoDLE (Amiga)" => "P0T NOoDLE",
            "mO'sOul (Amiga)" => "mO'sOul",
            "MicroKnight Plus (Amiga)" => "MicroKnight Plus",
            "MicroKnight (Amiga)" => "MicroKnight",
            "Topaz (Amiga)" => "Topaz",
            _ => connection.FontName
        };
        fontCombo.SelectedIndex = string.IsNullOrEmpty(fontForLookup) ? 0
            : Array.IndexOf(fonts, fontForLookup) is int idx && idx >= 0 ? idx : 0;
        System.Windows.Controls.Grid.SetRow(fontCombo, row); System.Windows.Controls.Grid.SetColumn(fontCombo, 1);
        grid.Children.Add(fontLabel); grid.Children.Add(fontCombo); row++;

        // A Commodore screen mode supplies its own character ROM, and the BBS switches between its
        // upper and lower sets itself, so there is no font to choose. Show that IN the picker rather
        // than as a suffix on the label, which had nowhere to fit and got clipped.
        var petsciiFont = new[] { "PETSCII" };
        int lastAnsiFont = fontCombo.SelectedIndex;
        void SyncFontToMode()
        {
            bool commodore = Services.ConnectionManager.IsCommodoreMode(modeCombo.SelectedIndex);
            if (commodore)
            {
                if (!ReferenceEquals(fontCombo.ItemsSource, petsciiFont))
                {
                    lastAnsiFont = fontCombo.SelectedIndex;
                    fontCombo.ItemsSource = petsciiFont;
                }
                fontCombo.SelectedIndex = 0;
                fontCombo.IsEnabled = false;
            }
            else
            {
                if (!ReferenceEquals(fontCombo.ItemsSource, fonts))
                {
                    fontCombo.ItemsSource = fonts;
                    fontCombo.SelectedIndex = lastAnsiFont >= 0 && lastAnsiFont < fonts.Length ? lastAnsiFont : 0;
                }
                fontCombo.IsEnabled = true;
            }
        }
        modeCombo.SelectionChanged += (_, _) => SyncFontToMode();
        SyncFontToMode();

        // Username
        AddRow();
        var userLabel = new System.Windows.Controls.Label { Content = "Username:" };
        System.Windows.Controls.Grid.SetRow(userLabel, row); System.Windows.Controls.Grid.SetColumn(userLabel, 0);
        var userBox = new System.Windows.Controls.TextBox { Text = connection.Username ?? "", Margin = new Thickness(0, 2, 0, 6), MaxLines = 1, VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Controls.Grid.SetRow(userBox, row); System.Windows.Controls.Grid.SetColumn(userBox, 1);
        grid.Children.Add(userLabel); grid.Children.Add(userBox); row++;

        // Password
        AddRow();
        var passLabel = new System.Windows.Controls.Label { Content = "Password:" };
        System.Windows.Controls.Grid.SetRow(passLabel, row); System.Windows.Controls.Grid.SetColumn(passLabel, 0);
        var passBox = new System.Windows.Controls.PasswordBox { Margin = new Thickness(0, 2, 0, 6) };
        // Pre-fill with saved password if available
        if (connection.SaveCredentials)
        {
            var savedPass = App.CredentialService.GetPassword(connection.Id);
            if (savedPass != null) passBox.Password = savedPass;
        }
        System.Windows.Controls.Grid.SetRow(passBox, row); System.Windows.Controls.Grid.SetColumn(passBox, 1);
        grid.Children.Add(passLabel); grid.Children.Add(passBox); row++;

        // Save Credentials
        AddRow();
        var credCheck = new System.Windows.Controls.CheckBox
        {
            Content = "Save Credentials",
            IsChecked = connection.SaveCredentials,
            Margin = new Thickness(0, 0, 0, 16)
        };
        System.Windows.Controls.Grid.SetRow(credCheck, row); System.Windows.Controls.Grid.SetColumn(credCheck, 1);
        grid.Children.Add(credCheck); row++;

        // Show the BBS's OWN status line (SyncTERM's nostatus, inverted). Not the app's status
        // bar along the bottom of the window — that one is always on.
        AddRow();
        var statusCheck = new System.Windows.Controls.CheckBox
        {
            Content = "Show BBS Status Line",
            IsChecked = connection.ShowStatusBar,
            Margin = new Thickness(0, 0, 0, 16)
        };
        System.Windows.Controls.Grid.SetRow(statusCheck, row); System.Windows.Controls.Grid.SetColumn(statusCheck, 1);
        grid.Children.Add(statusCheck); row++;

        // Buttons
        AddRow();
        var buttonPanel = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var saveBtn = new System.Windows.Controls.Button
        {
            Content = "SAVE",
            Width = 90,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        var cancelBtn = new System.Windows.Controls.Button
        {
            Content = "CANCEL",
            Width = 90,
            Style = (Style)FindResource("DangerButton"),
            IsCancel = true
        };
        saveBtn.Click += (_, _) => { dialog.DialogResult = true; };
        buttonPanel.Children.Add(saveBtn);
        buttonPanel.Children.Add(cancelBtn);
        System.Windows.Controls.Grid.SetRow(buttonPanel, row);
        System.Windows.Controls.Grid.SetColumn(buttonPanel, 0);
        System.Windows.Controls.Grid.SetColumnSpan(buttonPanel, 2);
        grid.Children.Add(buttonPanel);

        dialog.Content = grid;
        nameBox.Focus();
        nameBox.CaretIndex = nameBox.Text.Length;

        if (dialog.ShowDialog() == true)
        {
            connection.Name = nameBox.Text.Trim();
            connection.Host = hostBox.Text.Trim();
            if (int.TryParse(portBox.Text.Trim(), out int port) && port > 0 && port <= 65535)
                connection.Port = port;
            connection.Protocol = (ConnectionProtocol)(protoCombo.SelectedItem ?? ConnectionProtocol.Telnet);
            connection.ScreenMode = modeCombo.SelectedIndex;
            connection.ShowStatusBar = statusCheck.IsChecked == true;
            // Read the SelectedItem, not fonts[index] — in a Commodore mode the picker is showing
            // its own one-item list, so indexing the ANSI array would be wrong. "PETSCII" and the
            // default CP437 both persist as null, i.e. "no font override".
            var pickedFont = fontCombo.SelectedItem as string;
            connection.FontName =
                (pickedFont == null || pickedFont == "PETSCII" || pickedFont == fonts[0]) ? null : pickedFont;
            connection.Username = string.IsNullOrWhiteSpace(userBox.Text) ? null : userBox.Text.Trim();
            connection.SaveCredentials = credCheck.IsChecked == true;

            // Save or clear password via credential service
            if (connection.SaveCredentials && !string.IsNullOrEmpty(passBox.Password))
                App.CredentialService.SavePassword(connection.Id, passBox.Password);
            else if (!connection.SaveCredentials)
                App.CredentialService.DeletePassword(connection.Id);

            _phonebookVm.SaveEditedConnection(connection);
        }
    }

    // ================================================================
    // Quick Connect Picker Dialog
    // ================================================================

    private void OnPickQuickConnect(int slot)
    {
        var entries = App.PhonebookService.Connections;
        if (entries.Count == 0)
        {
            MessageBox.Show("No phonebook entries. Add connections in the Phonebook first.",
                "No Connections", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new Window
        {
            Title = "Select Connection",
            Width = 520,
            Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(16) };

        var listBox = new System.Windows.Controls.ListBox
        {
            Height = 440,
            Background = (System.Windows.Media.Brush)FindResource("BackgroundDarkBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Foreground = (System.Windows.Media.Brush)FindResource("AccentGreenBrush")
        };

        foreach (var entry in entries)
        {
            var item = new System.Windows.Controls.ListBoxItem
            {
                Content = $"{entry.Name}  —  {entry.DisplayAddress}",
                Tag = entry,
                Foreground = (System.Windows.Media.Brush)FindResource("AccentGreenBrush"),
                Padding = new Thickness(8, 6, 8, 6)
            };
            listBox.Items.Add(item);
        }

        // Double-click to select
        listBox.MouseDoubleClick += (_, _) =>
        {
            if (listBox.SelectedItem != null)
                dialog.DialogResult = true;
        };

        bool cleared = false;

        var buttonPanel = new System.Windows.Controls.DockPanel
        {
            Margin = new Thickness(0, 12, 0, 0)
        };

        var clearBtn = new System.Windows.Controls.Button
        {
            Content = "CLEAR",
            Width = 90,
            Style = (Style)FindResource("DangerButton")
        };
        clearBtn.Click += (_, _) => { cleared = true; dialog.DialogResult = true; };
        System.Windows.Controls.DockPanel.SetDock(clearBtn, System.Windows.Controls.Dock.Left);

        var rightButtons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var selectBtn = new System.Windows.Controls.Button
        {
            Content = "SELECT",
            Width = 90,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true,
            IsEnabled = false
        };
        selectBtn.Click += (_, _) => { dialog.DialogResult = true; };

        // Enable SELECT only when an item is selected
        listBox.SelectionChanged += (_, _) =>
        {
            selectBtn.IsEnabled = listBox.SelectedItem != null;
        };

        var cancelBtn = new System.Windows.Controls.Button
        {
            Content = "CANCEL",
            Width = 90,
            IsCancel = true
        };

        rightButtons.Children.Add(selectBtn);
        rightButtons.Children.Add(cancelBtn);

        buttonPanel.Children.Add(clearBtn);
        buttonPanel.Children.Add(rightButtons);

        panel.Children.Add(listBox);
        panel.Children.Add(buttonPanel);

        dialog.Content = panel;

        if (dialog.ShowDialog() == true)
        {
            if (cleared)
            {
                _homeVm.ClearQuickConnect(slot);
            }
            else if (listBox.SelectedItem is System.Windows.Controls.ListBoxItem selected)
            {
                var conn = (Models.SavedConnection)selected.Tag;
                _homeVm.SetQuickConnect(slot, conn);
            }
        }
    }

    // ================================================================
    // Menu Handlers
    // ================================================================

    private void CopyFromTerminal()
    {
        if (_terminalView != null)
        {
            bool copied = _terminalView.TerminalCanvas.CopySelectionToClipboard();
            if (!copied)
            {
                // Nothing selected — select all then copy
                _terminalView.TerminalCanvas.SelectAll();
                _terminalView.TerminalCanvas.CopySelectionToClipboard();
            }
        }
    }

    private void SelectAllInTerminal()
    {
        _terminalView?.TerminalCanvas.SelectAll();
    }

    private void CaptureBbsSnapshot()
    {
        if (_terminalView == null || _activeConnection == null) return;

        try
        {
            var path = App.SnapshotService.CaptureAndSave(
                _terminalView.TerminalCanvas, _activeConnection);

            if (path == null)
            {
                MessageBox.Show(this,
                    "Could not capture the terminal — the screen has not been rendered yet.",
                    "TERMinator - Snapshot",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // Refresh views that show the snapshot so the new image appears.
            _phonebookVm.Refresh();
            _homeVm.LoadQuickConnects();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"Failed to save snapshot:\n\n{ex.Message}",
                "TERMinator - Snapshot",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void MenuChangelog_Click(object sender, RoutedEventArgs e)
    {
        var changelogDialog = new Window
        {
            Title = "Changelog",
            Width = 540,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };
        changelogDialog.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
                changelogDialog.Close();
        };

        // Colorized like the console's "changelog" command: the logo colors on the name, amber headers, green bullets
        var textBlock = new System.Windows.Controls.TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };
        var amber = (System.Windows.Media.Brush)FindResource("AccentAmberBrush");
        var secondary = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        var green = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0xDD, 0x55));
        System.Windows.Documents.Run Run(string text, System.Windows.Media.Brush brush, bool bold = false) =>
            new(text) { Foreground = brush, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal };
        var termBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x55, 0xFF));
        var inatorBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0xFF, 0xFF));
        textBlock.Inlines.Add(Run("TERM", termBrush, bold: true));
        textBlock.Inlines.Add(Run("inator", inatorBrush, bold: true));
        textBlock.Inlines.Add(Run(" - BBS Terminal\n", textBlock.Foreground));
        textBlock.Inlines.Add(Run($"Version {AppVersion}\n\n", secondary));
        textBlock.Inlines.Add(Run("─── What's New ───\n\n", amber, bold: true));
        foreach (var line in Services.AppInfoText.Changelog)
        {
            if (line.StartsWith('v'))
                textBlock.Inlines.Add(Run(line + "\n", amber, bold: true));
            else if (line.StartsWith("• "))
            {
                textBlock.Inlines.Add(Run("• ", amber));
                textBlock.Inlines.Add(Run(line[2..] + "\n", green));
            }
            else
                textBlock.Inlines.Add(Run(line + "\n", green));
        }

        changelogDialog.Content = new System.Windows.Controls.ScrollViewer
        {
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            Height = 420,
            Margin = new Thickness(20),
            Content = textBlock
        };
        changelogDialog.ShowDialog();
    }

    /// <summary>Help > Check for Updates (manual only). Main window only: installing closes every TERMinator window.</summary>
    private void MenuCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        string? HangUpWarning()
        {
            _sessions.RemoveAll(p => p.HasExited);
            int windows = _sessions.Count;
            if (_terminalVm.IsConnected)
                return windows > 0 ? "Installing hangs up this call and closes your BBS windows." : "Installing hangs up this call.";
            if (windows > 0)
                return windows == 1 ? "Installing closes your open BBS window and hangs up its call."
                                    : $"Installing closes your {windows} open BBS windows and hangs up their calls.";
            return null;
        }

        new UpdateWindow(this, HangUpWarning, () =>
        {
            // Close everything now, without the "BBS windows are still open" question, so the installer finds
            // nothing running
            _sessionsConfirmed = true;
            _closeSessionsSignal?.Set();
            Close();
        }).ShowDialog();
    }

    private void MenuAbout_Click(object sender, RoutedEventArgs e)
    {
        // About text is built with Inlines so emails/URLs can be clickable hyperlinks. Colorized like the console's
        // "about" command: the logo colors on the name, amber header and links, green credits.
        var amber = (System.Windows.Media.Brush)FindResource("AccentAmberBrush");
        var green = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0xDD, 0x55));
        void AddRun(System.Windows.Controls.TextBlock tb, string text, System.Windows.Media.Brush? brush = null, bool bold = false) =>
            tb.Inlines.Add(new System.Windows.Documents.Run(text)
            {
                Foreground = brush ?? green,
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal
            });

        void AddLink(System.Windows.Controls.TextBlock tb, string text, string uri)
        {
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text))
            {
                NavigateUri = new Uri(uri),
                Foreground = amber
            };
            link.RequestNavigate += (_, args) =>
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true });
                args.Handled = true;
            };
            tb.Inlines.Add(link);
        }

        var aboutDialog = new Window
        {
            Title = "About TERMinator",
            Width = 540,
            // Size to the content rather than a fixed Height: the RetroWindow chrome and button style add height
            // that a hard-coded 580 didn't account for, which clipped the bottom of the button row.
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };

        // Cracktro across the top, edge to edge; the text and buttons below keep their margins
        var root = new System.Windows.Controls.StackPanel();
        root.Children.Add(new Controls.CracktroScroller(HomeView.OriginalMarqueeText));

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(20, 16, 20, 12) }; // tighter than the 20px sides, but not flush with the bottom edge
        root.Children.Add(panel);

        var scrollViewer = new System.Windows.Controls.ScrollViewer
        {
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            MaxHeight = 360 // room for the music credit line without a scrollbar
        };

        var textBlock = new System.Windows.Controls.TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };

        AddRun(textBlock, "TERM", new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x55, 0xFF)), bold: true);
        AddRun(textBlock, "inator", new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0xFF, 0xFF)), bold: true);
        AddRun(textBlock, " - BBS Terminal\n", textBlock.Foreground);
        AddRun(textBlock, $"Version {AppVersion}\n\n", (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"));
        AddRun(textBlock, "─── Credits ───\n\n", amber, bold: true);
        AddRun(textBlock, "MOD Tracker Music by Jester of Sanity\n\n"); // credit for the About music (AudioService.PlayAboutMusic)
        foreach (var (text, uri) in Services.AppInfoText.Credits)
        {
            if (uri == null)
                AddRun(textBlock, text);
            else
                AddLink(textBlock, text, uri);
        }

        scrollViewer.Content = textBlock;
        panel.Children.Add(scrollViewer);

        var buttonBar = new System.Windows.Controls.DockPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            LastChildFill = false
        };

        var licensesButton = new System.Windows.Controls.Button
        {
            Content = "Open Source Licenses...",
            Width = 170,
            Padding = new Thickness(4, 2, 4, 2)
        };
        licensesButton.Click += (_, _) => ShowLicensesDialog(aboutDialog);
        System.Windows.Controls.DockPanel.SetDock(licensesButton, System.Windows.Controls.Dock.Left);
        buttonBar.Children.Add(licensesButton);

        var okButton = new System.Windows.Controls.Button
        {
            Content = "OK",
            Width = 90,
            IsDefault = true,
            IsCancel = true
        };
        okButton.Click += (_, _) => aboutDialog.Close();
        System.Windows.Controls.DockPanel.SetDock(okButton, System.Windows.Controls.Dock.Right);
        buttonBar.Children.Add(okButton);

        panel.Children.Add(buttonBar);

        aboutDialog.Content = root;
        // Elysium (Jester of Sanity), played once; Closed fires however the box is left (OK, Esc, X, Alt+F4)
        App.AudioService.PlayAboutMusic();
        aboutDialog.Closed += (_, _) => App.AudioService.StopAboutMusic();
        aboutDialog.ShowDialog();
    }

    // ================================================================
    // Diag: answer detection as another terminal (in memory only, off again at every start)
    // ================================================================

    private static bool s_diagOn;
    private static int s_diagMode;      // 0 TERMinator, 1 SyncTERM 1.10a, 2 older SyncTERM, 3 plain ANSI, 4 dumb

    private static readonly string[] DiagModeNames =
        { "TERMinator, Tier 3", "SyncTERM 1.10a, Tier 2", "Older SyncTERM, Tier 1", "Standard ANSI, Tier 1",
          "Dumb Terminal, Tier 0" };

    private MenuItem[] DiagModeItems() =>
        new[] { MenuDiagTerminator, MenuDiagSyncterm, MenuDiagOldSyncterm, MenuDiagAnsi, MenuDiagDumb };

    private void RefreshDiagMenu()
    {
        MenuDiag.Visibility = s_diagOn ? Visibility.Visible : Visibility.Collapsed;
        MenuDiag.Header = s_diagOn && s_diagMode != 0 ? $"_Diag ({DiagModeNames[s_diagMode]})" : "_Diag";
        var items = DiagModeItems();
        for (int i = 0; i < items.Length; i++)
            items[i].IsChecked = i == s_diagMode;
    }

    private static void RefreshAllDiagMenus()
    {
        foreach (var w in Application.Current.Windows.OfType<MainWindow>())
            w.RefreshDiagMenu();
    }

    private static void SetDiagMode(int mode)
    {
        s_diagMode = mode;
        try { Services.NativeBridge.syncterm_set_term_mode(mode); }
        catch (Exception) { /* an older native DLL without Diag: the menu just shows the choice */ }
        RefreshAllDiagMenus();
    }

    private static void SetDiagOn(bool on)
    {
        s_diagOn = on;
        if (!on)
            SetDiagMode(0);         // off: back to answering as TERMinator
        RefreshAllDiagMenus();
    }

    private void ShowLicensesDialog(Window owner)
    {
        void AddRun(System.Windows.Controls.TextBlock tb, string text) =>
            tb.Inlines.Add(new System.Windows.Documents.Run(text));

        void AddLink(System.Windows.Controls.TextBlock tb, string text, string uri)
        {
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text))
            {
                NavigateUri = new Uri(uri),
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
            };
            link.RequestNavigate += (_, args) =>
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true });
                args.Handled = true;
            };
            tb.Inlines.Add(link);
        }

        var dialog = new Window
        {
            Title = "Open Source Licenses",
            Width = 640,
            SizeToContent = SizeToContent.Height, // same fixed-Height clipping as the About box
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(20) };

        var scrollViewer = new System.Windows.Controls.ScrollViewer
        {
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            Height = 360
        };

        var textBlock = new System.Windows.Controls.TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };

        AddRun(textBlock,
            "TERMinator includes the following open source software:\n\n");

        // SyncTERM
        AddRun(textBlock, "SyncTERM 1.8b\n");
        AddRun(textBlock, "Copyright 2007 Stephen Hurd\n");
        AddRun(textBlock, "License: GNU GPL v2\n");
        AddLink(textBlock, "syncterm.net", "https://syncterm.net");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // cryptlib
        AddRun(textBlock, "cryptlib\n");
        AddRun(textBlock, "Copyright 1992-2023 Peter Gutmann\n");
        AddRun(textBlock, "License: Sleepycat License\n");
        AddLink(textBlock, "cryptlib.com", "https://www.cryptlib.com");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // libxmp
        AddRun(textBlock, "libxmp 4.6.0\n");
        AddRun(textBlock, "Copyright 1996-2024 Claudio Matsuoka & Hipolito Carraro Jr\n");
        AddRun(textBlock, "License: MIT\n");
        AddLink(textBlock, "github.com/libxmp/libxmp", "https://github.com/libxmp/libxmp");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // LibVLC / LibVLCSharp
        AddRun(textBlock, "LibVLC / LibVLCSharp / VideoLAN.LibVLC.Windows\n");
        AddRun(textBlock, "Copyright VideoLAN\n");
        AddRun(textBlock, "License: LGPL 2.1\n");
        AddRun(textBlock, "Source: ");
        AddLink(textBlock, "code.videolan.org/videolan/LibVLCSharp", "https://code.videolan.org/videolan/LibVLCSharp");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // libsndfile
        AddRun(textBlock, "libsndfile 1.2.2\n");
        AddRun(textBlock, "Copyright 1999-2023 Erik de Castro Lopo and contributors\n");
        AddRun(textBlock, "License: GNU LGPL 2.1 (bundles libogg, libvorbis, FLAC, Opus under BSD; mpg123, LAME under LGPL)\n");
        AddLink(textBlock, "github.com/libsndfile/libsndfile", "https://github.com/libsndfile/libsndfile");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // libjxl
        AddRun(textBlock, "libjxl 0.12.0 (JPEG XL)\n");
        AddRun(textBlock, "Copyright the JPEG XL Project Authors\n");
        AddRun(textBlock, "License: BSD 3-Clause. Bundled with Brotli, Highway, Little CMS, the GCC runtime and winpthreads; license texts are in the jxl\\licenses folder\n");
        AddLink(textBlock, "github.com/libjxl/libjxl", "https://github.com/libjxl/libjxl");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // NAudio
        AddRun(textBlock, "NAudio\n");
        AddRun(textBlock, "Copyright Mark Heath\n");
        AddRun(textBlock, "License: MIT\n");
        AddLink(textBlock, "github.com/naudio/NAudio", "https://github.com/naudio/NAudio");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // CommunityToolkit.Mvvm
        AddRun(textBlock, "CommunityToolkit.Mvvm\n");
        AddRun(textBlock, "Copyright Microsoft\n");
        AddRun(textBlock, "License: MIT\n");
        AddLink(textBlock, "github.com/CommunityToolkit/dotnet", "https://github.com/CommunityToolkit/dotnet");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // WpfAnimatedGif
        AddRun(textBlock, "WpfAnimatedGif\n");
        AddRun(textBlock, "Copyright Thomas Levesque\n");
        AddRun(textBlock, "License: Apache 2.0\n");
        AddLink(textBlock, "github.com/XamlAnimatedGif/WpfAnimatedGif", "https://github.com/XamlAnimatedGif/WpfAnimatedGif");

        AddRun(textBlock, "\n\n────────────────────────────────────────\n\n");

        // System.Security.Cryptography.ProtectedData
        AddRun(textBlock, "System.Security.Cryptography.ProtectedData\n");
        AddRun(textBlock, "Copyright Microsoft / .NET Foundation\n");
        AddRun(textBlock, "License: MIT\n");
        AddLink(textBlock, "github.com/dotnet/runtime", "https://github.com/dotnet/runtime");

        scrollViewer.Content = textBlock;
        panel.Children.Add(scrollViewer);

        // The bottom row: Diag on/off on the left (off at every start), OK on the right
        var buttons = new System.Windows.Controls.DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
        var diagButton = new System.Windows.Controls.Button
        {
            Content = s_diagOn ? "Diag on" : "Diag off",
            Width = 90
        };
        diagButton.Click += (_, _) =>
        {
            SetDiagOn(!s_diagOn);
            diagButton.Content = s_diagOn ? "Diag on" : "Diag off";
        };
        System.Windows.Controls.DockPanel.SetDock(diagButton, System.Windows.Controls.Dock.Left);
        buttons.Children.Add(diagButton);

        var okButton = new System.Windows.Controls.Button
        {
            Content = "OK",
            Width = 90,
            IsDefault = true,
            IsCancel = true
        };
        okButton.Click += (_, _) => dialog.Close();
        System.Windows.Controls.DockPanel.SetDock(okButton, System.Windows.Controls.Dock.Right);
        buttons.Children.Add(okButton);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        dialog.ShowDialog();
    }

    // ================================================================
    // Fullscreen
    // ================================================================

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // F1 is not TERMinator's: it goes to the board (C64 doors want it). Help is on the menu.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // A Rainwire menu drawn here (1.1.6) has the keyboard while it's up (it holds the focus, so the terminal sends
        // nothing): its keys stop here; any other key is left unhandled so WPF turns it into typed text, which
        // PreviewTextInput hands the menu as a hotkey. Alt+Enter stays full screen.
        if (_rainwireMenu.IsUp && ContentArea.Content == _terminalView)
        {
            if (key == Key.Return && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
            {
                if (!e.IsRepeat)
                    ToggleFullScreen();
                e.Handled = true;
            }
            else if (_rainwireMenu.HandleKey(key))
            {
                e.Handled = true;
            }
            return;
        }

        // TRACE owns the keyboard while a game's layer is up, or while a module has text input on. EngineHostLayer
        // sends it the raw key messages, but WPF still turns each one into key events for whatever control had focus
        // behind the game (Enter would open a board card), so every key stops here. Only Alt+Enter full screen stays
        // TERMinator's.
        if (_trace.OwnsKeyboard)
        {
            if (key == Key.Return && (Keyboard.Modifiers & ModifierKeys.Alt) != 0 && !e.IsRepeat)
                ToggleFullScreen();
            e.Handled = true;
            return;
        }

        // Boss key: while the spreadsheet is up, any key brings TERMinator back, and that key goes no further, so
        // nothing lands in the session underneath. Auto-repeat is ignored so a held key can't flicker it straight back.
        if (_bossOverlay != null)
        {
            if (!e.IsRepeat)
                ToggleBossKey();
            e.Handled = true;
            return;
        }

        // Pause/Break or Ctrl+Shift+B puts it up. Neither reaches a board.
        bool bossChord = key == Key.Pause
                         || (key == Key.B && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift));
        if (bossChord)
        {
            if (!e.IsRepeat)
                ToggleBossKey();
            e.Handled = true;
            return;
        }

        // A full-window effect is up. When the boot screen or the rain is on top it takes the key; when the command
        // line is on top its own keys fall through to it (Alt+Enter still works from there).
        if (FxOverlayHost.Children.Count > 0)
        {
            if (FxOverlayHost.Children[FxOverlayHost.Children.Count - 1] is not Controls.CommandLineOverlay)
            {
                foreach (var boot in FxOverlayHost.Children.OfType<Controls.BootSequenceOverlay>().ToList())
                    boot.HandleKey(key);
                foreach (var rain in FxOverlayHost.Children.OfType<Controls.MatrixRainOverlay>().ToList())
                    rain.Dismiss();
                foreach (var saver in FxOverlayHost.Children.OfType<Controls.ScreensaverOverlay>().ToList())
                    saver.Dismiss();
                e.Handled = true;
                return;
            }
        }
        else
        {
            TrackKonamiCode(key);
        }

        // Alt+Enter toggles fullscreen
        if (key == Key.Return && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
        // Alt+H hangs up, as in Telix, Qmodem and Procomm. Only while connected (when the Disconnect item is enabled);
        // otherwise Alt+H still opens the Help menu. Boards never receive Alt+letter from the terminal.
        else if (key == Key.H && (Keyboard.Modifiers & ModifierKeys.Alt) != 0 && MenuDisconnect.IsEnabled)
        {
            _terminalVm.DisconnectCommand.Execute(null);
            e.Handled = true;
        }
        // Alt+I sends login sequence
        else if (key == Key.I && (Keyboard.Modifiers & ModifierKeys.Alt) != 0 && MenuSendLogin.IsEnabled)
        {
            _ = SendLoginSequence();
            e.Handled = true;
        }
        // Ctrl+Shift+S captures a BBS snapshot for the active connection
        else if (key == Key.S
                 && (Keyboard.Modifiers & ModifierKeys.Control) != 0
                 && (Keyboard.Modifiers & ModifierKeys.Shift) != 0
                 && MenuSnapshot.IsEnabled)
        {
            CaptureBbsSnapshot();
            e.Handled = true;
        }
        // While in terminal view, suppress Alt from activating the menu bar.
        // WPF treats bare Alt (Key.System) as a menu accelerator — block it so
        // Alt+key combos don't steal focus from the terminal.
        else if (_terminalView != null && ContentArea.Content == _terminalView
                 && e.Key == Key.System && _terminalVm.IsConnected)
        {
            e.Handled = true;
        }
    }

    // ================================================================
    // TRACE: TERMinator Render And Compute Engine (BBSGames/Doom/ENGINE.md)
    // ================================================================

    private Services.TraceSessionManager _trace = null!;
    private RainwireWm.RainwireDesk _rainwireDesk = null!;
    private readonly Controls.RainwireMenu _rainwireMenu = new();

    /// <summary>The board's menu covers the terminal's area only, so the status bar under it (connection, modem lights,
    /// bytes) stays in sight, as with the TRACE Menu module.</summary>
    private void FitRainwireMenu()
    {
        var canvas = _terminalView != null && ContentArea.Content == _terminalView ? _terminalView.TerminalCanvas : null;
        if (canvas == null || !canvas.IsVisible || RainwireMenuHost.ActualWidth <= 0)
        {
            _rainwireMenu.Margin = default;
            return;
        }
        try
        {
            var r = canvas.TransformToVisual(RainwireMenuHost).TransformBounds(new Rect(0, 0, canvas.ActualWidth, canvas.ActualHeight));
            _rainwireMenu.Margin = new Thickness(Math.Max(r.Left, 0), Math.Max(r.Top, 0),
                Math.Max(RainwireMenuHost.ActualWidth - r.Right, 0), Math.Max(RainwireMenuHost.ActualHeight - r.Bottom, 0));
        }
        catch (InvalidOperationException)
        {
            _rainwireMenu.Margin = default;   // not in the same visual tree right now
        }
    }
    private RainwireWm.RainwireFileDrops _fileDrops = null!;
    private Services.BoardNotifier _boardNotifier = null!;

    // ================================================================
    // Board notifications (OSC 777, 12.72)
    // ================================================================

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    private const int SW_RESTORE = 9;

    /// <summary>The call is on screen in the active window (the board says it there too), or the boss key is up (a
    /// notification would give the game away): no notification.</summary>
    private bool BoardNotificationSuppressed() =>
        App.BossKeyActive
        || (IsActive && WindowState != WindowState.Minimized && _terminalView != null && ContentArea.Content == _terminalView);

    /// <summary>A board notification was clicked: this window to front (un-minimized to the state it had) and the
    /// call on screen.</summary>
    private void BringSessionToFront()
    {
        if (WindowState == WindowState.Minimized)
            ShowWindow(new WindowInteropHelper(this).Handle, SW_RESTORE);
        Activate();
        if (_bossOverlay == null && App.ConnectionManager.State == Services.ConnectionState.Connected
            && _terminalView != null && ContentArea.Content != _terminalView)
            NavigateToTerminal();
    }

    // ================================================================
    // Boss key
    // ================================================================

    private Controls.BossKeyOverlay? _bossOverlay;

    /// <summary>The window's real title, kept while the boss key screen is showing a fake one.</summary>
    private string _appTitle = string.Empty;

    /// <summary>A linked window's title from the board (OSC 0/2), "" = none; other windows never set it.</summary>
    private string _boardTitle = string.Empty;

    /// <summary>Sets the app's title; while the boss key screen is up it's only remembered for later.</summary>
    private void SetAppTitle()
    {
        // the board's OSC 0/2 title is no longer shown: the app's own title stays up. A linked window (12.73) is the
        // exception: "<board> — <board's title>", or its Open title until the board sets one.
        _appTitle = (App.SessionConnection is { } session
                ? session.Linked && _boardTitle.Length > 0 && !string.IsNullOrWhiteSpace(session.LinkBoard)
                    ? $"{session.LinkBoard} — {_boardTitle} - TERMinator"
                    : $"{(string.IsNullOrWhiteSpace(session.Name) ? session.Host : session.Name)} - TERMinator"
                : $"TERMinator - BBS Terminal - v{AppVersion}");
        if (_bossOverlay == null)
            Title = _appTitle;
    }

    /// <summary>
    /// Covers the whole window (menu included) with a boring spreadsheet and a matching window title, or puts
    /// everything back. The session carries on underneath; bells and key clicks stay quiet while it's up.
    /// </summary>
    private void ToggleBossKey()
    {
        if (_bossOverlay != null)
        {
            FxOverlayHost.Children.Remove(_bossOverlay);
            _bossOverlay = null;
            App.BossKeyActive = false;
            Title = _appTitle;

            if (_commandLine != null && FxOverlayHost.Children.Contains(_commandLine))
                _commandLine.FocusInput();
            else if (_terminalView != null && ContentArea.Content == _terminalView)
                _terminalView.FocusTerminal();
            return;
        }

        _bossOverlay = new Controls.BossKeyOverlay();
        FxOverlayHost.Children.Add(_bossOverlay);
        App.BossKeyActive = true;
        Title = Controls.BossKeyOverlay.FakeTitle;
        Keyboard.Focus(_bossOverlay);
    }

    /// <summary>
    /// Brings the menu checks and the screen in step with the Display settings saved from Preferences. Setting a
    /// check to the value it already has raises nothing, so only what actually changed is re-applied.
    /// </summary>
    private void ApplyDisplaySettings()
    {
        var settings = App.SettingsService.Settings;
        MenuBootSequence.IsChecked = settings.ShowBootSequence;
        MenuScreensaver.IsChecked = settings.ScreensaverEnabled;
        MenuSideBySideHome.IsChecked = settings.HomeSideBySide;
        ApplyPhosphor();
        UpdatePhosphorMenu();
    }

    /// <summary>Pushes the modem settings (speed emulation, lights, key clicks) to where they take effect.</summary>
    private void ApplyModemSettings()
    {
        var settings = App.SettingsService.Settings;
        Services.NativeBridge.syncterm_set_emulated_bps(settings.EmulatedBaud);
        UpdateModemSpeedMenu();
        MenuModemLights.IsChecked = settings.ShowModemLights; // no-op when already in step
        MenuKeyClicks.IsChecked = settings.KeyClicksEnabled;
        _terminalView?.ApplyModemLightsSetting();
        if (settings.KeyClicksEnabled)
            App.KeyClickService.WarmUp();
    }

    /// <summary>Options → Model M Key Clicks: turns the clicks on or off; turning them on loads the clips right away.</summary>
    private void SetKeyClicksEnabled(bool enabled)
    {
        if (App.SettingsService.Settings.KeyClicksEnabled != enabled)
        {
            App.SettingsService.Settings.KeyClicksEnabled = enabled;
            App.SettingsService.Save();
        }
        if (enabled)
            App.KeyClickService.WarmUp();
    }

    /// <summary>View → Modem Lights: shows or hides the lights at once, mid-session included.</summary>
    private void SetShowModemLights(bool show)
    {
        if (App.SettingsService.Settings.ShowModemLights != show)
        {
            App.SettingsService.Settings.ShowModemLights = show;
            App.SettingsService.Save();
        }
        _terminalView?.ApplyModemLightsSetting();
    }

    /// <summary>Stores the emulated modem speed (0 = full speed) and applies it at once, mid-session included.</summary>
    private void SetEmulatedBaud(int bps)
    {
        App.SettingsService.Settings.EmulatedBaud = bps;
        App.SettingsService.Save();
        Services.NativeBridge.syncterm_set_emulated_bps(bps);
        UpdateModemSpeedMenu();
    }

    /// <summary>Checks exactly the Call → Modem Speed item for the stored speed.</summary>
    private void UpdateModemSpeedMenu()
    {
        int current = App.SettingsService.Settings.EmulatedBaud;
        foreach (var item in MenuModemSpeed.Items.OfType<System.Windows.Controls.MenuItem>())
            item.IsChecked = item.Tag is int bps && bps == current;
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        // TRACE owns the keyboard (see OnWindowPreviewKeyDown); this also stops a released Alt opening the menu
        if (_bossOverlay != null || _trace.OwnsKeyboard)
        {
            e.Handled = true;
            return;
        }

        // WPF activates the menu bar on Alt key release. Suppress this while
        // the terminal is active so Alt+key shortcuts don't shift focus to the menu.
        if (_terminalView != null && ContentArea.Content == _terminalView
            && (e.Key == Key.System || e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt)
            && _terminalVm.IsConnected)
        {
            e.Handled = true;
        }
    }

    private void ToggleFullScreen()
    {
        if (_isFullScreen)
        {
            // Exit fullscreen — restore saved state
            WindowStyle = _savedWindowStyle;
            WindowState = _savedWindowState;
            Top = _savedTop;
            Left = _savedLeft;
            Width = _savedWidth;
            Height = _savedHeight;
            MainMenu.Visibility = Visibility.Visible;
            _isFullScreen = false;
        }
        else
        {
            // Enter fullscreen — save current state
            _savedWindowStyle = WindowStyle;
            _savedWindowState = WindowState;
            _savedTop = Top;
            _savedLeft = Left;
            _savedWidth = Width;
            _savedHeight = Height;

            // Must go to Normal first if maximized, then set None + Maximized
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            MainMenu.Visibility = Visibility.Collapsed;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _isFullScreen = true;
        }
    }

    // ================================================================
    // One window per BBS
    // ================================================================

    /// <summary>Main window: opens <paramref name="connection"/> in a window and process of its own. The whole entry
    /// goes along (a board typed in the command line isn't in the phonebook), and so does where to open when the
    /// board has no remembered window: cascaded down from this one.</summary>
    /// <remarks>A session window calls it too, for a board's linked window (12.73): that passes where to open
    /// (<paramref name="start"/>) and keeps the process itself, so it isn't one of <see cref="_sessions"/>.</remarks>
    private Process? LaunchSession(SavedConnection connection, RECT? start = null, bool activate = true)
    {
        _sessions.RemoveAll(p => p.HasExited);
        string entry = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(connection)));
        string args = $"--session {entry} --parent {Environment.ProcessId}";
        if (start is RECT at)
            args += $" --cascade {at.Left},{at.Top},{at.Right},{at.Bottom}";
        else if (GetNormalBounds() is RECT here)
        {
            int step = 32 * (_sessions.Count + 1);
            args += $" --cascade {here.Left + step},{here.Top + step},{here.Right + step},{here.Bottom + step}";
        }
        if (!activate)
            args += " --focus 0";
        // Diag lives in this process's native DLL; the session's own process makes the call, so it's told (not for a
        // linked window: that is found by its Rainwire:Caps answer, which the Diag terminals don't give)
        if (s_diagOn && s_diagMode != 0 && start == null)
            args += $" --diag {s_diagMode}";

        try
        {
            var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = false });
            if (process != null && start == null)
                _sessions.Add(process);
            return process;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't open a window for {connection.Name}:\n\n{ex.Message}", "TERMinator",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }

    // ================================================================
    // Linked windows (Rainwire:Link, 12.73; Rainwire docs/MRC_WINDOW.md)
    // ================================================================
    // A board can open more windows onto the same call, one per kind: Rainwire's Multi Relay Chat (mrc) or Dead
    // Modem TV (tv), after the caller says yes to "Open ... in a new window?". Any kind the native side passed
    // ([a-z0-9_], 16 at most) is fine: the window only ever connects back to this board, so the kind only names it. It's one more session process with an ad-hoc entry for this
    // board (never a host the board names) that sends the board's single-use token in its Caps answer. The board
    // ends it when this call ends, so nothing here tracks it beyond the process, kept for Raise.

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    private const int MONITOR_DEFAULTTOPRIMARY = 1;

    /// <summary>How long after the caller's key or click on the call a board may open a linked window.</summary>
    private const long LinkGestureWindowMs = 10_000;

    /// <summary>This window is a board's linked window (opened by another window's call).</summary>
    private static bool IsLinked => App.SessionConnection?.Linked == true;

    /// <summary>The linked windows this window's call opened, by kind.</summary>
    private readonly Dictionary<string, Process> _linkedWindows = [];

    private long _boardGestureAt;   // Environment.TickCount64 of the caller's last key or click on the call (0: none)

    private static string RaiseSignalName(int pid) => $@"Local\TERMinator-Raise-{pid}";

    /// <summary>A key or click while the call is on screen: the board may open a linked window for the next 10 s.</summary>
    private void StampBoardGesture()
    {
        if (_terminalView != null && ContentArea.Content == _terminalView && _terminalVm.IsConnected)
            _boardGestureAt = Environment.TickCount64;
    }

    /// <summary>Options > Let Boards Open Extra Windows. Applies from the next connection (it decides mw=1).</summary>
    private static void SetLinkedWindows(bool on)
    {
        if (App.SettingsService.Settings.LinkedWindows == on)
            return;
        App.SettingsService.Settings.LinkedWindows = on;
        App.SettingsService.Save();
    }

    /// <summary>
    /// Rainwire:Link;Open. Opened only when all hold, else ignored without a word (the board falls back after 15 s):
    /// the setting was on when this call connected and still is; the caller pressed a key or clicked on the call in
    /// the last 10 s (used up); none of that kind is open from this call; this isn't a
    /// linked window itself. The optional hints (Rainwire docs/MRC_WINDOW.md): cols/rows pick the screen mode (else
    /// this window's), place=right|left|below|above where it first opens (else right), focus=0 opens it without
    /// taking the focus. Any other key is ignored.
    /// </summary>
    private void OpenLinkedWindow(Services.OscExtras.LinkRequest request)
    {
        string kind = request.Kind, token = request.Token, title = request.Title;
        if (IsLinked || kind.Length == 0 || !Services.OscExtras.IsLinkToken(token))
            return;
        if (!_terminalVm.IsConnected || _activeConnection is not { } parent)
            return;
        App.SettingsService.ReloadIfChanged();
        if (!_terminalVm.ConnectionManager.LinkedWindowsOn || !App.SettingsService.Settings.LinkedWindows)
            return;
        long gesture = _boardGestureAt;
        _boardGestureAt = 0;
        if (gesture == 0 || Environment.TickCount64 - gesture > LinkGestureWindowMs)
            return;
        if (_linkedWindows.TryGetValue(kind, out var open))
        {
            if (!open.HasExited)
                return;
            _linkedWindows.Remove(kind);
        }

        // The same board as this window, and nothing else from the board but the token and the title text. Its own
        // Id, so its window remembers its own place; no credentials, so SSH logs in blank and the token does the rest.
        string board = string.IsNullOrWhiteSpace(parent.Name) ? parent.Host : parent.Name;
        var linked = new SavedConnection
        {
            Id = $"{parent.Id}-{kind}",
            Name = $"{board} — {(title.Length > 0 ? title : kind.ToUpperInvariant())}",
            Host = parent.Host,
            Port = parent.Port,
            Protocol = parent.Protocol,
            SaveCredentials = false,
            FontName = parent.FontName,
            ScreenMode = LinkedScreenMode(parent.ScreenMode, request.Int("cols"), request.Int("rows")),
            ShowStatusBar = parent.ShowStatusBar,
            Linked = true,
            LinkToken = token,
            LinkBoard = board
        };
        // First time: beside this window (place=, right by default), on its screen, as wide as its columns need.
        // Afterwards the window's own remembered place wins. (An empty RECT, when this window has no bounds yet, lets
        // it open wherever Windows puts it.)
        int parentCols = Services.ConnectionManager.GetScreenModeDimensions(parent.ScreenMode).cols;
        int linkedCols = Services.ConnectionManager.GetScreenModeDimensions(linked.ScreenMode).cols;
        request.Args.TryGetValue("place", out var place);
        bool activate = !(request.Args.TryGetValue("focus", out var focus) && focus == "0");
        if (LaunchSession(linked, LinkedStartBounds(OpenLinkedCount(), place, (double)linkedCols / parentCols) ?? default,
                          activate) is { } process)
            _linkedWindows[kind] = process;
    }

    /// <summary>The linked window's screen mode: with no cols/rows hint (or one that isn't a number), the parent's;
    /// else the smallest text mode (80/132 by 25-60) that holds cols x rows, clamped to 20-255 by 5-100 first, or
    /// 132x60 when nothing does. The Commodore modes are never picked for a hint.</summary>
    private static int LinkedScreenMode(int parentMode, int? cols, int? rows)
    {
        if (cols == null && rows == null)
            return parentMode;
        var (pc, pr) = Services.ConnectionManager.GetScreenModeDimensions(parentMode);
        int wantCols = Math.Clamp(cols ?? pc, 20, 255), wantRows = Math.Clamp(rows ?? pr, 5, 100);
        int best = Services.NativeBridge.SCREEN_MODE_132X60, bestArea = int.MaxValue;
        foreach (int mode in new[]
                 {
                     Services.NativeBridge.SCREEN_MODE_80X25, Services.NativeBridge.SCREEN_MODE_80X30,
                     Services.NativeBridge.SCREEN_MODE_80X40, Services.NativeBridge.SCREEN_MODE_80X50,
                     Services.NativeBridge.SCREEN_MODE_132X25, Services.NativeBridge.SCREEN_MODE_132X30,
                     Services.NativeBridge.SCREEN_MODE_132X40, Services.NativeBridge.SCREEN_MODE_132X50,
                     Services.NativeBridge.SCREEN_MODE_132X60
                 })
        {
            var (c, r) = Services.ConnectionManager.GetScreenModeDimensions(mode);
            if (c >= wantCols && r >= wantRows && c * r < bestArea)
                (best, bestArea) = (mode, c * r);
        }
        return best;
    }

    /// <summary>Rainwire:Link;Raise: the linked window of this kind comes to the front (it restores and activates
    /// itself when signaled; Windows lets it take the foreground because we allow it first).</summary>
    private void RaiseLinkedWindow(string kind)
    {
        if (!_linkedWindows.TryGetValue(kind, out var process))
            return;
        try
        {
            if (process.HasExited)
            {
                _linkedWindows.Remove(kind);
                return;
            }
            AllowSetForegroundWindow(process.Id);
            if (EventWaitHandle.TryOpenExisting(RaiseSignalName(process.Id), out var raise))
                using (raise)
                    raise.Set();
        }
        catch
        {
            // gone meanwhile
        }
    }

    /// <summary>How many of this call's linked windows are still open.</summary>
    private int OpenLinkedCount()
    {
        int n = 0;
        foreach (var p in _linkedWindows.Values)
        {
            try { if (!p.HasExited) n++; }
            catch { /* gone */ }
        }
        return n;
    }

    /// <summary>Where a linked window first opens (placement coordinates): this window's normal bounds moved past
    /// its right edge (place "left", "below", "above": that edge instead; anything else is right), 32 px further
    /// along for each linked window already open, kept inside the work area of this window's monitor. widthScale:
    /// its columns over this window's (the terminal then sets its height to fit).</summary>
    private RECT? LinkedStartBounds(int open, string? place = null, double widthScale = 1.0)
    {
        if (GetNormalBounds() is not RECT here)
            return null;
        int width = (int)Math.Round((here.Right - here.Left) * Math.Clamp(widthScale, 0.25, 4.0));
        int height = here.Bottom - here.Top, step = 32 * open;
        var (x, y) = place switch
        {
            "left" => (here.Left - width - step, here.Top + step),
            "below" => (here.Left + step, here.Bottom + step),
            "above" => (here.Left + step, here.Top - height - step),
            _ => (here.Right + step, here.Top + step)
        };
        var bounds = new RECT { Left = x, Top = y, Right = x + width, Bottom = y + height };

        // Placement coordinates are workspace coordinates: screen coordinates less the primary work area's offset
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        var primary = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi) ||
            !GetMonitorInfo(MonitorFromWindow(IntPtr.Zero, MONITOR_DEFAULTTOPRIMARY), ref primary))
            return bounds;
        int dx = primary.rcWork.Left - primary.rcMonitor.Left, dy = primary.rcWork.Top - primary.rcMonitor.Top;
        var work = new RECT { Left = mi.rcWork.Left - dx, Top = mi.rcWork.Top - dy,
                              Right = mi.rcWork.Right - dx, Bottom = mi.rcWork.Bottom - dy };

        int left = Math.Max(work.Left, Math.Min(bounds.Left, work.Right - width));
        int top = Math.Max(work.Top, Math.Min(bounds.Top, work.Bottom - height));
        return new RECT { Left = left, Top = top, Right = left + width, Bottom = top + height };
    }

    /// <summary>Main window closing with BBS windows open: close them too? Themed like the app's other questions
    /// (ConfirmCommandLineMode).</summary>
    private bool ConfirmCloseSessions(int count)
    {
        var dialog = new Window
        {
            Title = "Close TERMinator",
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(28, 24, 28, 20) };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = count == 1 ? "1 BBS window is still open" : $"{count} BBS windows are still open",
            Foreground = (System.Windows.Media.Brush)FindResource("AccentAmberBrush"),
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = count == 1 ? "Closing TERMinator hangs up that call too." : "Closing TERMinator hangs up every one of those calls.",
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 18)
        });

        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var close = new System.Windows.Controls.Button
        {
            Content = "CLOSE ALL",
            Style = (Style)FindResource("AmberButton"),
            IsDefault = true,
            Margin = new Thickness(0, 0, 10, 0)
        };
        close.Click += (_, _) => dialog.DialogResult = true;
        var cancel = new System.Windows.Controls.Button
        {
            Content = "CANCEL",
            IsCancel = true
        };
        buttons.Children.Add(close);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        return dialog.ShowDialog() == true;
    }

    /// <summary>Session: where to open. The board's own remembered window, else cascaded from the main window at
    /// the main window's size (the terminal then sets its height to fit).</summary>
    private int[]? SessionStartBounds()
    {
        var board = App.SessionConnection!;
        if (App.SettingsService.Settings.SessionWindowBounds.TryGetValue(board.Id, out var remembered) &&
            remembered is { Length: 4 })
            return remembered;
        return App.SessionCascade;
    }

    /// <summary>Session: the menu has no home-screen items, and the window closes when the main window does.</summary>
    private void SetUpSessionWindow()
    {
        foreach (var item in new System.Windows.Controls.MenuItem[]
                 { MenuPhonebook, MenuImportPhonebook, MenuExportPhonebook, MenuCommandLine, MenuSideBySideHome,
                   MenuBootSequence, MenuScreensaver, MenuMultiWindow, MenuCheckUpdates })
            item.Visibility = Visibility.Collapsed;

        // A linked window (12.73): no login to send and no phonebook entry to snapshot for; it comes to the front when
        // the window that opened it says so (RaiseLinkedWindow)
        if (IsLinked)
        {
            MenuSendLogin.Visibility = Visibility.Collapsed;
            MenuSnapshot.Visibility = Visibility.Collapsed;
            // View > Always on Top, remembered per linked window (its Id, <parentId>-<kind>)
            string id = App.SessionConnection!.Id;
            MenuAlwaysOnTop.Visibility = Visibility.Visible;
            MenuAlwaysOnTop.IsChecked = Topmost = App.SettingsService.Settings.LinkedWindowsOnTop.Contains(id);
            MenuAlwaysOnTop.Checked += (_, _) => SetLinkedOnTop(id, true);
            MenuAlwaysOnTop.Unchecked += (_, _) => SetLinkedOnTop(id, false);
            var raise = new EventWaitHandle(false, EventResetMode.AutoReset, RaiseSignalName(Environment.ProcessId));
            ThreadPool.RegisterWaitForSingleObject(raise, (_, _) => Dispatcher.BeginInvoke(BringSessionToFront),
                                                   null, Timeout.Infinite, executeOnlyOnce: false);
        }

        if (App.ParentProcessId > 0 &&
            EventWaitHandle.TryOpenExisting(CloseSessionsSignalName(App.ParentProcessId), out var closeSignal))
        {
            ThreadPool.RegisterWaitForSingleObject(closeSignal, (_, _) => Dispatcher.BeginInvoke(() =>
            {
                _sessionClosing = true;
                Close();
            }), null, Timeout.Infinite, executeOnlyOnce: true);
        }
    }

    /// <summary>A linked window's View > Always on Top: applied now and remembered for that window's Id.</summary>
    private void SetLinkedOnTop(string id, bool on)
    {
        Topmost = on;
        App.SettingsService.Update(s =>
        {
            if (on)
                s.LinkedWindowsOnTop.Add(id);
            else
                s.LinkedWindowsOnTop.Remove(id);
        });
    }

    /// <summary>Options > Separate Window per BBS. Applies from the next connection; a call already running stays
    /// where it is.</summary>
    private static void SetMultiWindow(bool on)
    {
        if (App.SettingsService.Settings.MultiWindow == on)
            return;
        App.SettingsService.Settings.MultiWindow = on;
        App.SettingsService.Save();
    }

    /// <summary>Session: the call is over (or never started), so the window goes.</summary>
    private void CloseSession()
    {
        if (_sessionClosing)
            return;
        _sessionClosing = true;
        Dispatcher.BeginInvoke(Close);
    }

    /// <summary>Main window, on being brought back to the front: the phonebook, call log and settings as the BBS
    /// windows left them.</summary>
    private void RefreshFromSessions()
    {
        App.SettingsService.ReloadIfChanged();
        if (App.PhonebookService.ReloadIfChanged())
        {
            _phonebookVm.Refresh();
            _homeVm.LoadQuickConnects();
        }
    }

    // ================================================================
    // Window lifecycle
    // ================================================================

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Main window with BBS windows still open: ask once, then close them all with it
        if (!IsSession && !_sessionsConfirmed)
        {
            _sessions.RemoveAll(p => p.HasExited);
            if (_sessions.Count > 0)
            {
                if (!ConfirmCloseSessions(_sessions.Count))
                {
                    e.Cancel = true;
                    return;
                }
                _sessionsConfirmed = true;
                _closeSessionsSignal?.Set();
            }
        }

        // Old-tube power-off first: cancel this close, play the effect, then close for real
        if (!_poweredOffForClose && IsVisible && WindowState != WindowState.Minimized)
        {
            e.Cancel = true;
            _poweredOffForClose = true;
            _ = PowerOffAndCloseAsync();
            return;
        }

        _sessionClosing = true;

        // A BBS window remembers its own place, for the next time that board is opened, and leaves the main window's
        // alone
        if (IsSession)
        {
            if (GetNormalBounds() is RECT sessionBounds && App.SessionConnection is { } board)
                App.SettingsService.Update(s => s.SessionWindowBounds[board.Id] =
                    [sessionBounds.Left, sessionBounds.Top, sessionBounds.Right, sessionBounds.Bottom]);
            if (_terminalVm.IsConnected)
                _terminalVm.DisconnectCommand.Execute(null);
            base.OnClosing(e);
            if (App.ConnectionManager.NativeConnectInProgress)
                Environment.Exit(0);
            return;
        }

        // Save window size — use pre-fullscreen/pre-connect size as appropriate
        // so special modes don't become the startup size
        var settings = App.SettingsService.Settings;

        if (_isFullScreen)
        {
            // In fullscreen: save the pre-fullscreen state
            settings.WindowMaximized = _savedWindowState == WindowState.Maximized;
            settings.WindowWidth = _savedWidth;
            settings.WindowHeight = _savedHeight;
        }
        else
        {
            settings.WindowMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal)
            {
                settings.WindowWidth = Width;
                settings.WindowHeight = Height;
            }
        }

        // Position and shape for next launch: the normal (restored) bounds, so a maximized or full-screen window
        // still remembers where it returns to. Mid-session that's the home-screen placement from before
        // connecting, since launch always opens on the home screen.
        if ((_preConnectBounds ?? GetNormalBounds()) is RECT closingBounds)
            settings.WindowBounds = new[] { closingBounds.Left, closingBounds.Top, closingBounds.Right, closingBounds.Bottom };
        App.SettingsService.Save();

        // Disconnect if still connected
        if (_terminalVm.IsConnected)
        {
            _terminalVm.DisconnectCommand.Execute(null);
        }

        base.OnClosing(e);

        // If a native syncterm_connect() is still blocked on a background thread,
        // the process will hang indefinitely. Force-terminate so we don't leave
        // a zombie process that blocks the next launch.
        if (App.ConnectionManager.NativeConnectInProgress)
        {
            Environment.Exit(0);
        }
    }

    // ================================================================
    // Phonebook import / export
    // ================================================================

    /// <summary>
    /// Writes the whole phonebook out as a .zip (connections plus their snapshots) or a single
    /// .xml. The format matches the macOS client, so a phonebook moves between the two.
    /// </summary>
    private void ExportPhonebook()
    {
        if (App.PhonebookService.Connections.Count == 0)
        {
            MessageBox.Show(this, "There are no saved connections to export.",
                            "Export Phonebook", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var saveFile = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Phonebook",
            Filter = "TERMinator phonebook (*.zip)|*.zip|Connections XML (*.xml)|*.xml",
            DefaultExt = ".zip",
            FileName = $"TERMinator_Export_{DateTime.Now:yyyyMMdd_HHmmss}.zip"
        };
        if (saveFile.ShowDialog(this) != true)
            return;

        try
        {
            int count = Services.PhonebookImportExportService.Export(
                App.PhonebookService, saveFile.FileName);
            MessageBox.Show(this,
                $"Exported {count} connection{(count == 1 ? "" : "s")}.",
                "Export Phonebook", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Phonebook export failed: {ex}");
            MessageBox.Show(this, $"Export failed:\n\n{ex.Message}",
                            "Export Phonebook", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// Reads a .zip or .xml phonebook back in. The user chooses between merging into the
    /// current list and replacing it outright; merging updates any connection whose id already
    /// exists, so importing the same file twice does not duplicate the phonebook.
    /// </summary>
    private void ImportPhonebook()
    {
        var openFile = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Phonebook",
            Filter = "TERMinator phonebook (*.zip;*.xml)|*.zip;*.xml|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (openFile.ShowDialog(this) != true)
            return;

        // Yes = replace everything, No = merge, Cancel = back out. Replace is destructive, so
        // it is never the default button.
        var choice = MessageBox.Show(this,
            "Replace the current phonebook with the imported one?\n\n" +
            "Yes  - discard the existing connections\n" +
            "No   - merge the imported connections into the current list",
            "Import Phonebook", MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
            MessageBoxResult.No);
        if (choice == MessageBoxResult.Cancel)
            return;

        try
        {
            int count = Services.PhonebookImportExportService.Import(
                App.PhonebookService, openFile.FileName, replace: choice == MessageBoxResult.Yes);

            if (count == 0)
            {
                MessageBox.Show(this, "No connections were found in that file.",
                                "Import Phonebook", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // The phonebook list and the home screen's quick-connect tiles both read the
            // service, so both need a nudge after the list changes underneath them.
            _phonebookVm.Refresh();
            _homeVm.LoadQuickConnects();

            MessageBox.Show(this,
                $"Imported {count} connection{(count == 1 ? "" : "s")}.",
                "Import Phonebook", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Phonebook import failed: {ex}");
            MessageBox.Show(this, $"Import failed:\n\n{ex.Message}",
                            "Import Phonebook", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }


    // ================================================================
    // Help, SSH log and screenshots
    // ================================================================

    private HelpWindow? _helpWindow;

    /// <summary>The in-app manual. Modeless and single-instance, like the CRT window.</summary>
    private void ShowHelp()
    {
        if (_helpWindow != null)
        {
            _helpWindow.Activate();
            return;
        }

        var win = new HelpWindow { Owner = this };
        win.Closed += (_, _) => _helpWindow = null;
        _helpWindow = win;
        win.Show();
    }

    /// <summary>
    /// The SSH negotiation log, on demand rather than only after a failed connection.
    /// Cryptlib keeps the log from the last attempt, so this is worth reading even once the
    /// session is up — and it is the only way to see it after a connection that succeeded.
    /// </summary>
    private void ShowSshDebugLog()
    {
        string log = Services.ConnectionManager.GetSshDebugLog();
        if (string.IsNullOrWhiteSpace(log))
            log = "No SSH debug log has been captured yet.\n\n" +
                  "The log is written while an SSH or Telnet/SSL connection negotiates, so " +
                  "connect to a board using one of those protocols and look again.";

        var win = new SshDebugWindow(log) { Owner = this };
        win.ShowDialog();
    }

    /// <summary>
    /// Save the terminal as a PNG the user chooses. Distinct from Take BBS Snapshot, which
    /// writes into AppData and becomes the phonebook tile — this one is just a picture.
    /// </summary>
    private void SaveScreenshot()
    {
        if (_terminalView == null) return;

        var bitmap = _terminalView.TerminalCanvas.CaptureSnapshot();
        if (bitmap == null)
        {
            MessageBox.Show(this,
                "Could not capture the terminal — the screen has not been rendered yet.",
                "TERMinator - Screenshot", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string name = _activeConnection?.Name ?? "TERMinator";
        foreach (char bad in System.IO.Path.GetInvalidFileNameChars())
            name = name.Replace(bad, '_');

        var saveFile = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Screenshot",
            Filter = "PNG image (*.png)|*.png",
            DefaultExt = ".png",
            FileName = $"{name}_{stamp}.png"
        };
        if (saveFile.ShowDialog(this) != true)
            return;

        try
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var stream = System.IO.File.Create(saveFile.FileName);
            encoder.Save(stream);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Screenshot save failed: {ex}");
            MessageBox.Show(this, $"Could not save the screenshot:\n\n{ex.Message}",
                            "TERMinator - Screenshot", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }


    // ================================================================
    // Terminal right-click menu
    // ================================================================

    /// <summary>
    /// Build the terminal's context menu fresh on every open.
    ///
    /// Rebuilt rather than kept around because three of the entries read live state — whether
    /// there is a selection, whether the clipboard has text, and whether logging is running —
    /// and a cached menu would show yesterday's answer. Mirrors the macOS client's menu.
    /// </summary>
    private void BuildTerminalContextMenu()
    {
        if (_terminalView == null) return;

        var menu = new System.Windows.Controls.ContextMenu();

        void Add(string header, bool enabled, Action action)
        {
            var item = new System.Windows.Controls.MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        var canvas = _terminalView.TerminalCanvas;
        bool connected = _terminalVm.IsConnected;

        Add("Copy", canvas.IsSelecting, () => CopyFromTerminal());
        Add("Paste", Clipboard.ContainsText() && connected,
            () => _terminalVm.PasteCommand.Execute(null));

        Add(canvas.IsScrolledBack ? "Back to Live Screen" : "Scrollback", connected, () => ToggleScrollback());

        menu.Items.Add(new System.Windows.Controls.Separator());
        Add(canvas.UserHideCursor ? "Show Cursor" : "Hide Cursor", connected,
            () => canvas.UserHideCursor = !canvas.UserHideCursor);

        menu.Items.Add(new System.Windows.Controls.Separator());
        Add("Send File (ZMODEM)...", connected, () => ShowSendFileDialog());

        menu.Items.Add(new System.Windows.Controls.Separator());
        Add("Save Screenshot...", connected, () => SaveScreenshot());
        if (!IsLinked)
            Add("Take BBS Snapshot", connected, () => CaptureBbsSnapshot());

        menu.Items.Add(new System.Windows.Controls.Separator());
        Add(_terminalVm.IsLogging ? "Stop Logging" : "Start Logging", connected,
            () => _terminalVm.ToggleLoggingCommand.Execute(null));

        menu.Items.Add(new System.Windows.Controls.Separator());
        Add("Disconnect", connected, () => _terminalVm.DisconnectCommand.Execute(null));

        canvas.ContextMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>View > Scrollback and the terminal's right-click menu (Ctrl+B does the same in the canvas).</summary>
    private void ToggleScrollback()
    {
        if (_terminalView == null) return;
        var canvas = _terminalView.TerminalCanvas;
        if (!canvas.ToggleScrollback())
            _terminalView.ShowToast("Nothing to scroll back to yet");
        else if (canvas.IsScrolledBack)
            _terminalView.ShowToast("Scrollback: mouse wheel scrolls, any key returns");
        _terminalView.FocusTerminal();
    }

    /// <summary>Hook the terminal up to the context menu once the view exists.</summary>
    private void AttachTerminalContextMenu()
    {
        if (_terminalView == null || _contextMenuHooked) return;
        _contextMenuHooked = true;
        _terminalView.TerminalCanvas.MouseRightButtonUp += (_, e) =>
        {
            BuildTerminalContextMenu();
            e.Handled = true;
        };
    }

    private bool _contextMenuHooked;

}
