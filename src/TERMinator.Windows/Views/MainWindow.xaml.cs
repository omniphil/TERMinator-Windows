using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using TERMinator.Windows.Models;
using TERMinator.Windows.ViewModels;

namespace TERMinator.Windows.Views;

public partial class MainWindow : Window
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint SWP_NOZORDER = 0x0004;

    public const string AppVersion = "1.0.0";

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
        var source = PresentationSource.FromVisual(this);
        var transform = source?.CompositionTarget?.TransformFromDevice;
        if (transform == null)
            return SystemParameters.WorkArea;

        var topLeft = transform.Value.Transform(new Point(mi.rcWork.Left, mi.rcWork.Top));
        var bottomRight = transform.Value.Transform(new Point(mi.rcWork.Right, mi.rcWork.Bottom));

        return new Rect(topLeft, bottomRight);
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

    // Pre-connection window size (restored on disconnect)
    private double _preConnectWidth;
    private double _preConnectHeight;

    // Fullscreen state
    private bool _isFullScreen;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private double _savedTop, _savedLeft, _savedWidth, _savedHeight;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"TERMinator - BBS Terminal - v{AppVersion}";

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

        _phonebookVm.ConnectRequested += OnConnectRequested;
        _phonebookVm.EditRequested += OnEditConnection;
        _phonebookVm.BackRequested += () => NavigateToHome();

        _terminalVm.DisconnectedEvent += () => NavigateToHome();

        _settingsVm.SaveRequested += () =>
        {
            _terminalView?.TerminalCanvas.SetFontSmoothing(
                App.SettingsService.Settings.FontSmoothing);
            NavigateAfterSettings();
        };
        _settingsVm.CancelRequested += () => NavigateAfterSettings();

        // Wire up ZMODEM auto-detect
        App.ConnectionManager.ZmodemDetected += OnZmodemDetected;

        // Wire up menu items
        MenuPhonebook.Click += (_, _) => NavigateToPhonebook();
        MenuDisconnect.Click += (_, _) => _terminalVm.DisconnectCommand.Execute(null);
        MenuCopy.Click += (_, _) => CopyFromTerminal();
        MenuPaste.Click += (_, _) => _terminalVm.PasteCommand.Execute(null);
        MenuSelectAll.Click += (_, _) => SelectAllInTerminal();
        MenuSendFile.Click += (_, _) => ShowSendFileDialog();
        MenuReceiveFile.Click += (_, _) => ShowReceiveTransfer();
        MenuToggleLogging.Click += (_, _) => _terminalVm.ToggleLoggingCommand.Execute(null);
        MenuClearTapCache.Click += (_, _) =>
        {
            App.AudioService.ClearCache();
            MessageBox.Show(this, "TAP+ cache cleared.", "TERMinator", MessageBoxButton.OK, MessageBoxImage.Information);
        };
        MenuSettings.Click += (_, _) => NavigateToSettings();
        MenuFullScreen.Click += (_, _) => ToggleFullScreen();

        // Show TAP+ — visual toggle that shows/hides overlays without destroying state
        MenuShowTapPlus.Unchecked += (_, _) => _terminalView?.SetTapPlusHidden(true);
        MenuShowTapPlus.Checked += (_, _) => _terminalView?.SetTapPlusHidden(false);

        // Alt+Enter fullscreen toggle
        PreviewKeyDown += OnWindowPreviewKeyDown;

        // Restore window size from settings
        var settings = App.SettingsService.Settings;
        if (settings.WindowWidth > 0) Width = settings.WindowWidth;
        if (settings.WindowHeight > 0) Height = settings.WindowHeight;
        if (settings.WindowMaximized) WindowState = WindowState.Maximized;

        // Install WM_SIZING hook for aspect ratio locking
        SourceInitialized += (_, _) =>
        {
            var hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            hwndSource?.AddHook(WndProc);
        };

        // Start on Home view
        NavigateToHome();
    }

    // ================================================================
    // Navigation
    // ================================================================

    private void NavigateToHome()
    {
        // Restore pre-connection window size if returning from a terminal session
        if (_preConnectWidth > 0 && _preConnectHeight > 0)
        {
            Width = _preConnectWidth;
            Height = _preConnectHeight;
            _preConnectWidth = 0;
            _preConnectHeight = 0;
        }

        _homeVm.LoadQuickConnects();
        _homeView ??= new HomeView { DataContext = _homeVm };
        ContentArea.Content = _homeView;
        Title = $"TERMinator - BBS Terminal - v{AppVersion}";
        UpdateMenuState(false);
    }

    private void NavigateToPhonebook()
    {
        _phonebookVm.Refresh();
        _phonebookView ??= new PhonebookView { DataContext = _phonebookVm };
        ContentArea.Content = _phonebookView;
        Title = $"TERMinator - BBS Terminal - v{AppVersion}";
        UpdateMenuState(false);
    }

    private void NavigateToTerminal()
    {
        if (_terminalView == null)
        {
            _terminalView = new TerminalView(_terminalVm);
            _terminalView.TerminalDimensionsChanged += OnTerminalDimensionsChanged;
        }
        ContentArea.Content = _terminalView;
        Title = $"TERMinator - BBS Terminal - v{AppVersion}";
        UpdateMenuState(true);

        // Focus the terminal canvas for keyboard input
        _terminalView.FocusTerminal();
    }

    private void NavigateToSettings()
    {
        _settingsView ??= new SettingsView { DataContext = _settingsVm };
        _settingsVm.RefreshCacheSize();
        ContentArea.Content = _settingsView;
        Title = $"TERMinator - BBS Terminal - v{AppVersion}";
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
        MenuDisconnect.IsEnabled = connected;
        MenuCopy.IsEnabled = connected;
        MenuPaste.IsEnabled = connected;
        MenuSelectAll.IsEnabled = connected;
        MenuSendFile.IsEnabled = connected;
        MenuReceiveFile.IsEnabled = connected;
        MenuToggleLogging.IsEnabled = connected;

        // Disable aspect ratio lock when not on terminal view
        if (!connected)
            _aspectRatioLocked = false;
    }

    // ================================================================
    // Connection handling
    // ================================================================

    private async void OnConnectRequested(SavedConnection connection)
    {
        string? password = null;

        // If SSH or credentials needed, prompt for password
        if (connection.Protocol == ConnectionProtocol.SSH && !connection.SaveCredentials)
        {
            password = PromptForPassword(connection);
            if (password == null) return; // User cancelled
        }
        else if (connection.SaveCredentials)
        {
            password = App.CredentialService.GetPassword(connection.Id);
        }

        // Save pre-connection window size so we can restore on disconnect
        _preConnectWidth = Width;
        _preConnectHeight = Height;

        NavigateToTerminal();

        // Clear stale display from any previous session
        _terminalView!.TerminalCanvas.ResetDisplay();

        // Show connecting overlay while the TCP connect runs
        _terminalView.ShowConnecting(connection.Name);
        _connectCancelled = false;
        _terminalView.CancelConnectRequested += OnCancelConnect;

        // Run connection on background thread so UI stays responsive
        bool success = await Task.Run(() => _terminalVm.ConnectTo(connection, password));

        _terminalView.CancelConnectRequested -= OnCancelConnect;

        if (!success)
        {
            // If user already cancelled, we've already navigated home — don't do it again
            if (_connectCancelled) return;

            _terminalView.HideConnecting();
            MessageBox.Show(
                $"Failed to connect to {connection.Host}:{connection.Port}",
                "Connection Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            NavigateToHome();
        }
        else
        {
            _terminalView.ShowConnected(connection);

            // Load font data (cached during Connect, safe to call here)
            var fontData = App.ConnectionManager.CachedFontBitmap;
            if (fontData != null)
                _terminalView.SetFontData(fontData);

            _terminalView.TerminalCanvas.SetFontSmoothing(
                App.SettingsService.Settings.FontSmoothing);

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

    private bool _connectCancelled;

    private void OnCancelConnect()
    {
        _connectCancelled = true;
        _terminalVm.ConnectionManager.Disconnect();
        _terminalView?.HideConnecting();
        NavigateToHome();
    }

    private string? PromptForPassword(SavedConnection connection)
    {
        // Simple password dialog
        var dialog = new Window
        {
            Title = $"Password for {connection.Host}",
            Width = 400,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new System.Windows.Controls.StackPanel
        {
            Margin = new Thickness(20)
        };

        var label = new System.Windows.Controls.Label
        {
            Content = connection.Username != null
                ? $"Password for {connection.Username}@{connection.Host}:"
                : $"Password for {connection.Host}:"
        };

        var passwordBox = new System.Windows.Controls.PasswordBox
        {
            Margin = new Thickness(0, 8, 0, 16)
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

        panel.Children.Add(label);
        panel.Children.Add(passwordBox);
        panel.Children.Add(buttonPanel);

        dialog.Content = panel;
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
        double contentH = bitmapH * scale + statusBarH;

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
                var source = PresentationSource.FromVisual(this);
                double dpiScale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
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
        return IntPtr.Zero;
    }

    // ================================================================
    // ZMODEM Transfer handling
    // ================================================================

    private void OnZmodemDetected(int direction)
    {
        Dispatcher.Invoke(() =>
        {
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
        dialog.ShowDialog();
        Services.NativeBridge.syncterm_clear_zmodem_detected();
    }

    private void ShowSendFileDialog()
    {
        var openFile = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select file to send",
            Filter = "All Files (*.*)|*.*"
        };

        if (openFile.ShowDialog(this) == true)
        {
            App.ConnectionManager.SetTransferInProgress(true);
            var dialog = new TransferDialog(App.ConnectionManager)
            {
                Owner = this
            };
            dialog.StartSend(openFile.FileName);
            dialog.ShowDialog();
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
    // Edit Connection Dialog
    // ================================================================

    private void OnEditConnection(SavedConnection connection)
    {
        var dialog = new Window
        {
            Title = "Edit Connection",
            Width = 440,
            Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };

        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(20) };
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

        // Screen Mode
        AddRow();
        var modeLabel = new System.Windows.Controls.Label { Content = "Screen Mode:" };
        System.Windows.Controls.Grid.SetRow(modeLabel, row); System.Windows.Controls.Grid.SetColumn(modeLabel, 0);
        var screenModes = new[] { "80x25", "80x30", "80x40", "80x50", "132x25", "132x30", "132x40", "132x50" };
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
        var fonts = new[] { "Codepage 437 English", "Topaz 1200 Plus" };
        var fontCombo = new System.Windows.Controls.ComboBox
        {
            ItemsSource = fonts,
            Margin = new Thickness(0, 2, 0, 6)
        };
        var fontForLookup = connection.FontName == "Topaz Plus (Amiga)" ? "Topaz 1200 Plus" : connection.FontName;
        fontCombo.SelectedIndex = string.IsNullOrEmpty(fontForLookup) ? 0
            : Array.IndexOf(fonts, fontForLookup) is int idx && idx >= 0 ? idx : 0;
        System.Windows.Controls.Grid.SetRow(fontCombo, row); System.Windows.Controls.Grid.SetColumn(fontCombo, 1);
        grid.Children.Add(fontLabel); grid.Children.Add(fontCombo); row++;

        // Username
        AddRow();
        var userLabel = new System.Windows.Controls.Label { Content = "Username:" };
        System.Windows.Controls.Grid.SetRow(userLabel, row); System.Windows.Controls.Grid.SetColumn(userLabel, 0);
        var userBox = new System.Windows.Controls.TextBox { Text = connection.Username ?? "", Margin = new Thickness(0, 2, 0, 6) };
        System.Windows.Controls.Grid.SetRow(userBox, row); System.Windows.Controls.Grid.SetColumn(userBox, 1);
        grid.Children.Add(userLabel); grid.Children.Add(userBox); row++;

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
        nameBox.SelectAll();

        if (dialog.ShowDialog() == true)
        {
            connection.Name = nameBox.Text.Trim();
            connection.Host = hostBox.Text.Trim();
            if (int.TryParse(portBox.Text.Trim(), out int port) && port > 0 && port <= 65535)
                connection.Port = port;
            connection.Protocol = (ConnectionProtocol)(protoCombo.SelectedItem ?? ConnectionProtocol.Telnet);
            connection.ScreenMode = modeCombo.SelectedIndex;
            connection.FontName = fontCombo.SelectedIndex == 0 ? null : fonts[fontCombo.SelectedIndex];
            connection.Username = string.IsNullOrWhiteSpace(userBox.Text) ? null : userBox.Text.Trim();
            connection.SaveCredentials = credCheck.IsChecked == true;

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

    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void MenuAbout_Click(object sender, RoutedEventArgs e)
    {
        // About text is built with Inlines so emails/URLs can be clickable hyperlinks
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

        var aboutDialog = new Window
        {
            Title = "About TERMinator",
            Width = 540,
            Height = 580,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Style = (Style)FindResource("RetroWindow")
        };

        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(20) };

        var scrollViewer = new System.Windows.Controls.ScrollViewer
        {
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            Height = 420
        };

        var textBlock = new System.Windows.Controls.TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
        };

        AddRun(textBlock,
            "TERMinator - BBS Terminal\n" +
            $"Version {AppVersion}\n\n" +
            "─── Credits ───\n\n" +
            "Based on SyncTERM, we would not exist without the legendary work of\n" +
            "SyncTERM, so hats off to the SyncTERM folks!\n\n" +
            "Windows version by JSONBourne 2026\n" +
            "JSONBourne Innovations\n");
        AddLink(textBlock, "jsonbourneinnovations@gmail.com", "mailto:jsonbourneinnovations@gmail.com");
        AddRun(textBlock, "\n");
        AddLink(textBlock, "deadmodemsociety.com", "https://deadmodemsociety.com");
        AddRun(textBlock,
            "\n\n" +
            "Special thx to aNACHRONiST (aNSt) for the artwork and testing!\n" +
            "He may be reached at: ");
        AddLink(textBlock, "aNSt@absinthebbs.net", "mailto:aNSt@absinthebbs.net");
        AddRun(textBlock,
            " for collaborations and commissions\n\n" +
            "This application is open source and licensed under the GNU GPL v2.\n" +
            "GitHub: ");
        AddLink(textBlock, "github.com/omniphil/TERMinator-Windows", "https://github.com/omniphil/TERMinator-Windows");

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

        aboutDialog.Content = panel;
        aboutDialog.ShowDialog();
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
            Height = 500,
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

        var okButton = new System.Windows.Controls.Button
        {
            Content = "OK",
            Width = 90,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
            IsDefault = true,
            IsCancel = true
        };
        okButton.Click += (_, _) => dialog.Close();
        panel.Children.Add(okButton);

        dialog.Content = panel;
        dialog.ShowDialog();
    }

    // ================================================================
    // Fullscreen
    // ================================================================

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Alt+Enter toggles fullscreen
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Return && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            ToggleFullScreen();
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
    // Window lifecycle
    // ================================================================

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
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
                if (_preConnectWidth > 0 && _preConnectHeight > 0)
                {
                    settings.WindowWidth = _preConnectWidth;
                    settings.WindowHeight = _preConnectHeight;
                }
                else
                {
                    settings.WindowWidth = Width;
                    settings.WindowHeight = Height;
                }
            }
        }
        App.SettingsService.Save();

        // Disconnect if still connected
        if (_terminalVm.IsConnected)
        {
            _terminalVm.DisconnectCommand.Execute(null);
        }

        base.OnClosing(e);
    }
}
