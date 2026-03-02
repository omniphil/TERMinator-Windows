using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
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
    private readonly TerminalViewModel _viewModel;
    private readonly DispatcherTimer _statusTimer;
    private DateTime _connectTime;
    private int _lastLoggedCursorType = -1;
    private int _screenUpdateCount;
    private int _dumpIndex;
    private bool _imageActive;
    private bool _imagePositionSet;
    private bool _videoActive;
    private LibVLC? _libVLC;
    private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
    private double _imageRow = 1;
    private double _imageCol = 1;
    private double _imageCellW = 78;
    private double _imageCellH = 23;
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

    public event Action<int, int>? TerminalDimensionsChanged;
    public event Action? CancelConnectRequested;

    public Controls.TerminalCanvas TerminalCanvas => Terminal;

    public double StatusBarActualHeight => StatusBar.ActualHeight;

    public TerminalView(TerminalViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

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

        // Status bar update timer (1 second interval, like Android)
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += (_, _) => UpdateStatusBar();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void FocusTerminal()
    {
        Terminal.Focus();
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
            ImageContainer.Visibility = Visibility.Collapsed;
            LogoContainer.Visibility = Visibility.Collapsed;
            VideoContainer.Visibility = Visibility.Collapsed;
            Visualizer.Hide();
        }
        else
        {
            if (_imageActive) ImageContainer.Visibility = Visibility.Visible;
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
        ConnectingOverlay.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Hide the connecting overlay and start the status bar.
    /// </summary>
    public void ShowConnected(SavedConnection connection)
    {
        ConnectingOverlay.Visibility = Visibility.Collapsed;

        // Set status bar fields
        string protocol = connection.Protocol.ToString().ToUpper();
        StatusName.Text = $"{connection.Name} ({protocol})";

        var (cols, rows) = ConnectionManager.GetScreenModeDimensions(connection.ScreenMode);
        StatusMode.Text = $"{cols}x{rows}";

        _connectTime = DateTime.UtcNow;
        StatusTime.Text = "00:00:00";
        StatusBytes.Text = "\u2191 0  \u2193 0";

        _statusTimer.Start();
    }

    /// <summary>
    /// Hide the connecting overlay (e.g. on cancel or failure).
    /// </summary>
    public void HideConnecting()
    {
        ConnectingOverlay.Visibility = Visibility.Collapsed;
        _statusTimer.Stop();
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

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Re-hook events that were unhooked in OnUnloaded
        // (remove first to avoid double-subscription on first load)
        Terminal.InputGenerated -= OnTerminalInput;
        _viewModel.ScreenUpdatedEvent -= OnScreenUpdated;
        _viewModel.ConnectionManager.FontChanged -= OnFontChanged;
        _viewModel.TapPlusCommandReceived -= OnTapPlusCommand;
        Terminal.InputGenerated += OnTerminalInput;
        _viewModel.ScreenUpdatedEvent += OnScreenUpdated;
        _viewModel.ConnectionManager.FontChanged += OnFontChanged;
        _viewModel.TapPlusCommandReceived += OnTapPlusCommand;

        FocusTerminal();
    }

    private void OnTerminalInput(byte[] data)
    {
        if (_viewModel.IsConnected)
        {
            _viewModel.ConnectionManager.SendData(data);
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
        int cursorX = NativeBridge.syncterm_get_cursor_x();
        int cursorY = NativeBridge.syncterm_get_cursor_y();
        bool cursorVisible = NativeBridge.syncterm_is_cursor_visible() != 0;
        int cursorType;
        try { cursorType = NativeBridge.syncterm_get_cursor_type(); }
        catch (EntryPointNotFoundException) { cursorType = 2; } // Default to normal cursor

        // Log cursor type changes for diagnostics
        if (cursorType != _lastLoggedCursorType)
        {
            string[] names = { "NOCURSOR", "SOLIDCURSOR", "NORMALCURSOR" };
            string name = cursorType >= 0 && cursorType <= 2 ? names[cursorType] : "?";
            Debug.WriteLine($"TerminalView: cursor type changed to {name}({cursorType}), visible={cursorVisible}");
            _lastLoggedCursorType = cursorType;
        }

        Terminal.UpdateScreen(cm.ScreenBuffer, width, height, cursorX, cursorY, cursorVisible, cursorType);

        // Dump raw screen data every 50 updates, keep last 10 rolling files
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
                int ch = cell & 0xFF;
                int attr = (cell >> 8) & 0xFF;
                int fg = (cell >> 16) & 0x7F;
                int bg = (cell >> 24) & 0xFF;
                // Only dump non-space cells to keep output manageable
                if (ch != 0x20 || fg != 0 || bg != 0)
                    f.WriteLine($"  [{col:D2}] packed=0x{cell:X8} ch=0x{ch:X2} attr=0x{attr:X2} fg={fg} bg={bg}");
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
    // TAP+ Media Commands (image/video overlays)
    // ================================================================

    private void OnTapPlusCommand(string command)
    {
        if (!_viewModel.IsTapPlusEnabled) return;

        var parts = command.Split(';');
        if (parts.Length == 0) return;

        switch (parts[0].ToLowerInvariant())
        {
            case "imgshow":
                if (parts.Length >= 2) ShowImage(parts[1]);
                break;
            case "imghide":
                HideImage();
                break;
            case "imgmove":
                if (parts.Length >= 3 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double imgRow) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double imgCol))
                {
                    _imageRow = imgRow;
                    _imageCol = imgCol;
                    _imagePositionSet = true;
                    UpdateImagePosition();
                }
                break;
            case "imgresize":
                if (parts.Length >= 3 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double imgW) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double imgH))
                {
                    _imageCellW = imgW;
                    _imageCellH = imgH;
                    _imagePositionSet = true;
                    UpdateImagePosition();
                }
                break;
            case "imgset":
                // Two-corner format: imgset;row1;col1;row2;col2
                if (parts.Length >= 5 &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sRow1) &&
                    double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sCol1) &&
                    double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sRow2) &&
                    double.TryParse(parts[4], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sCol2))
                {
                    _imageRow = sRow1;
                    _imageCol = sCol1;
                    _imageCellW = sCol2 - sCol1 + 1;
                    _imageCellH = sRow2 - sRow1 + 1;
                    _imagePositionSet = true;
                    UpdateImagePosition();
                }
                break;
            case "logoshow":
                if (parts.Length >= 2) ShowLogo(parts[1]);
                break;
            case "logohide":
                HideLogo();
                break;
            case "logoset":
                // Two-corner format: logoset;row1;col1;row2;col2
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
                HideImage();
                HideVideo();
                HideVisualizer();
                break;
            case "video":
                if (parts.Length >= 2 && parts[1] == "on")
                {
                    // Two-corner format: video;on;row1;col1;row2;col2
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
                // Two-corner format: videoset;row1;col1;row2;col2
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
            case "visualizer":
                if (parts.Length >= 2 && parts[1] == "on")
                {
                    // Two-corner format: visualizer;on;row1;col1;row2;col2[;style]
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
        }
    }

    private async void ShowImage(string displayName)
    {
        HideVideo();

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
            var uri = new Uri(filePath);
            bool isGif = Path.GetExtension(filePath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

            if (isGif)
            {
                var bitmapImg = new BitmapImage();
                bitmapImg.BeginInit();
                bitmapImg.CacheOption = BitmapCacheOption.OnLoad;
                bitmapImg.UriSource = uri;
                bitmapImg.EndInit();
                ImageBehavior.SetAnimatedSource(ImageOverlay, bitmapImg);
            }
            else
            {
                ImageBehavior.SetAnimatedSource(ImageOverlay, null);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = uri;
                bitmap.EndInit();
                ImageOverlay.Source = bitmap;
            }

            // Set default 80% centered position unless imgset/imgmove/imgresize already set it
            if (!_imagePositionSet)
            {
                int cols = Terminal.Columns;
                int rows = Terminal.Rows;
                if (cols > 0 && rows > 0)
                {
                    _imageCellW = cols * 0.8;
                    _imageCellH = rows * 0.8;
                    _imageCol = (cols - _imageCellW) / 2.0 + 1;
                    _imageRow = (rows - _imageCellH) / 2.0 + 1;
                }
            }
            if (!_tapPlusHidden)
                ImageContainer.Visibility = Visibility.Visible;
            _imageActive = true;
            UpdateImagePosition();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TerminalView: Error loading image: {ex.Message}");
        }
    }

    private void HideImage()
    {
        if (!_imageActive) return;
        ImageContainer.Visibility = Visibility.Collapsed;
        ImageBehavior.SetAnimatedSource(ImageOverlay, null);
        ImageOverlay.Source = null;
        _imageActive = false;
        _imagePositionSet = false;
    }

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

    private void UpdateImagePosition()
    {
        if (!_imageActive) return;

        var bbsRect = Terminal.GetBbsScreenRect();
        int cols = Terminal.Columns;
        int rows = Terminal.Rows;
        if (cols <= 0 || rows <= 0) return;

        double cellPixelW = bbsRect.Width / cols;
        double cellPixelH = bbsRect.Height / rows;
        var cellRect = TapCoordinateMapper.CellsToPixels(_imageRow, _imageCol, _imageCellW, _imageCellH, cellPixelW, cellPixelH);

        // Compute aspect-ratio-preserved fit so the container matches the
        // actual rendered image dimensions (no pillarboxing/letterboxing gaps).
        double contentW = 0, contentH = 0;
        if (ImageOverlay.Source is System.Windows.Media.Imaging.BitmapSource bmp)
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

            ImageContainer.Width = fitW;
            ImageContainer.Height = fitH;
            ImageContainer.Margin = new Thickness(
                bbsRect.X + cellRect.Left + offsetX,
                bbsRect.Y + cellRect.Top + offsetY,
                0, 0);
        }
        else
        {
            ImageContainer.Width = cellRect.Width;
            ImageContainer.Height = cellRect.Height;
            ImageContainer.Margin = new Thickness(bbsRect.X + cellRect.Left, bbsRect.Y + cellRect.Top, 0, 0);
        }
    }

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

        HideImage();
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

    private void RepositionOverlays()
    {
        UpdateImagePosition();
        UpdateLogoPosition();
        UpdateVideoPosition();
        if (_vizActive)
            ShowVisualizer(_vizRow, _vizCol, _vizCellW, _vizCellH, _vizStyle);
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

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _statusTimer.Stop();
        // Unhook events to prevent leaks
        Terminal.InputGenerated -= OnTerminalInput;
        _viewModel.ScreenUpdatedEvent -= OnScreenUpdated;
        _viewModel.ConnectionManager.FontChanged -= OnFontChanged;
        _viewModel.TapPlusCommandReceived -= OnTapPlusCommand;
        HideImage();
        HideLogo();
        HideVideo();
        HideVisualizer();
        // Dispose LibVLC resources
        _mediaPlayer?.Dispose();
        _mediaPlayer = null;
        _libVLC?.Dispose();
        _libVLC = null;
    }
}
