using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TERMinator.Windows.Services;

namespace TERMinator.Windows.Controls;

/// <summary>
/// TRACE's display layer (TERMinator Render And Compute Engine): shows a running module's frames over the terminal area and sends it the
/// keyboard: always for an exclusive module (a game), and for any module while it has text input on (a chat line in a
/// module drawn over part of the screen), when typed characters go to it as well as the keys. While the layer is showing it takes every key typed into the window (not just while it holds WPF
/// keyboard focus, which a closing dialog or a click elsewhere can quietly move). It's its own layer (MainWindow's EngineHost grid), separate from the terminal canvas and from every
/// TAP+ overlay, which carry on untouched underneath. See BBSGames/Doom/ENGINE.md.
/// </summary>
public sealed partial class EngineHostLayer : Grid
{
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_CHAR = 0x0102;
    private const int WM_DEADCHAR = 0x0103;
    private const int VK_RETURN = 0x0D;
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_INSERT = 0x2D, VK_V = 0x56;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    private static bool Down(int vk) => (GetKeyState(vk) & 0x8000) != 0;

    /// <summary>The layer whose module has text input on, if any: it gets the keyboard ahead of an exclusive game.</summary>
    private static EngineHostLayer? s_textOwner;

    private readonly EngineModuleHost _module;
    private readonly bool _exclusiveInput;
    private bool _textInput;
    private int _sentWidth, _sentHeight, _sentScale;
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private WriteableBitmap? _bitmap;
    private long _lastFrame;
    private int _frameWidth, _frameHeight;
    private bool _aspect43 = true;
    private volatile bool _frameWaiting;
    private Window? _window;

    // Keys we've reported pressed, as (scancode, extended, vk), so they can be released when focus leaves
    private readonly HashSet<(int Scan, bool Extended, int Vk)> _held = [];

    /// <summary>The module has exited, with its exit code. Raised on the UI thread; the owner removes the layer.</summary>
    public event Action<EngineHostLayer, int>? Closed;

    /// <summary>The module turned text input on or off. Raised on the UI thread.</summary>
    public event Action<EngineHostLayer, bool>? TextInputChanged;

    /// <summary>The module has text input on: it has the keyboard, and typed characters go to it.</summary>
    public bool TextInputOn => _textInput;

    /// <summary>Whether key presses go to this module right now (another module's text input comes first).</summary>
    private bool CapturesKeyboard => s_textOwner == null ? _exclusiveInput : s_textOwner == this;

    public EngineModuleHost Module => _module;

    /// <summary>
    /// Hidden but kept running (TRACE Hide with keep=1, 1.1.6): no keys, typed text, mouse or focus reach the module
    /// until it is shown again, and another module may have the keyboard meanwhile. The module isn't told: it keeps
    /// its state, so a board that opens it again finds it where it was.
    /// </summary>
    public void Suspend(bool on)
    {
        if (on == _suspended)
            return;
        _suspended = on;
        UpdateDirect();   // hidden: frames back through the frame buffer
        if (on)
        {
            ReleaseHeldKeys();
            MouseLost();
            if (s_textOwner == this)
                s_textOwner = null;
            if (_exclusiveInput)
                _module.SendFocus(false);
            return;
        }
        if (_textInput && s_textOwner == null)
            s_textOwner = this;
        if (_exclusiveInput)
        {
            if (_window is { IsActive: true })
                _module.SendFocus(true);
            Keyboard.Focus(this);
        }
        MouseRegained();
    }

    /// <summary>Hidden and kept running: see Suspend.</summary>
    public bool Suspended => _suspended;
    private bool _suspended;

    /// <param name="exclusiveInput">
    /// True: the layer takes the keyboard (a local game such as the Doom test). False: display only; the keyboard
    /// and mouse stay with the terminal underneath, as when a door drives the module (TraceSessionManager).
    /// </param>
    public EngineHostLayer(EngineModuleHost module, bool exclusiveInput = true)
    {
        _module = module;
        _exclusiveInput = exclusiveInput;
        Background = Brushes.Black;
        Focusable = exclusiveInput;
        IsHitTestVisible = exclusiveInput;
        FocusVisualStyle = null;
        ClipToBounds = true;

        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.NearestNeighbor);
        _image.HorizontalAlignment = HorizontalAlignment.Left;   // placed by LayoutImage, on a whole device pixel
        _image.VerticalAlignment = VerticalAlignment.Top;
        Children.Add(_image);

        _module.FrameArrived += () => _frameWaiting = true;
        _module.DirectRequested += on => Dispatcher.BeginInvoke(() =>
        {
            _directWanted = on;
            UpdateDirect();
        });
        _module.TextInputChanged += on => Dispatcher.BeginInvoke(() => SetTextInput(on));
        _module.Exited += code => Dispatcher.BeginInvoke(() => RaiseClosed(code));
        if (_module.HasExited)  // died before we subscribed
            Dispatcher.BeginInvoke(() => RaiseClosed(_module.ExitCode));

        SizeChanged += (_, _) =>
        {
            LayoutImage();
            ReportSize();
        };
        LayoutUpdated += (_, _) =>
        {
            LayoutImage();   // moved without resizing: keep the picture on whole device pixels
            UpdateDirect();
        };
        IsVisibleChanged += (_, _) => UpdateDirect();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        InitMouse();   // EngineHostLayer.Mouse.cs
    }

    private bool _closed;
    private bool _shownFrame;

    /// <summary>The module's first frame is on screen (a held picture of its last run can go).</summary>
    public event Action<EngineHostLayer>? FirstFrame;

    /// <summary>
    /// The module's last frame as a still picture in the layer's place, dimmed, taking no input to the module but
    /// covering what's under it: shown while Rainwire runs a transfer with the module closed (Close;hold=1).
    /// Null before the first frame.
    /// </summary>
    public FrameworkElement? HeldSnapshot()
    {
        if (_bitmap == null || _frameWidth <= 0)
            return null;
        var still = _bitmap.Clone();
        still.Freeze();
        var image = new Image
        {
            Source = still,
            Stretch = Stretch.Fill,
            Width = _image.Width,
            Height = _image.Height,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = _image.Margin,
            Opacity = 0.6,   // on black: about 60% brightness
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        var held = new Grid
        {
            Background = Brushes.Black,
            ClipToBounds = true,
            IsHitTestVisible = true,   // clicks stop here, not on the terminal text underneath
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment,
            VerticalAlignment = VerticalAlignment,
            Margin = Margin,
            Width = Width,
            Height = Height,
        };
        held.Children.Add(image);
        // Fit the picture as LayoutImage does, should the area change size while it's held
        bool aspect43 = _aspect43;
        int fw = _frameWidth, fh = _frameHeight;
        held.SizeChanged += (_, _) =>
        {
            if (PresentationSource.FromVisual(held) is not { CompositionTarget: { } target })
                return;
            double sx = target.TransformToDevice.M11, sy = target.TransformToDevice.M22;
            var (w, h) = FitDevice((int)Math.Round(held.ActualWidth * sx), (int)Math.Round(held.ActualHeight * sy),
                                   fw, fh, aspect43);
            image.Width = w / sx;
            image.Height = h / sy;
            image.Margin = new Thickness(Math.Round((held.ActualWidth * sx - w) / 2) / sx,
                                         Math.Round((held.ActualHeight * sy - h) / 2) / sy, 0, 0);
        };
        return held;
    }

    private void RaiseClosed(int exitCode)
    {
        if (_closed)
            return;
        _closed = true;
        Closed?.Invoke(this, exitCode);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CompositionTarget.Rendering += OnRendering;
        ReportSize();
        // Every layer watches the keyboard, since any module can turn text input on; one that doesn't have it lets
        // the keys go by untouched (OnThreadPreprocessMessage)
        ComponentDispatcher.ThreadPreprocessMessage += OnThreadPreprocessMessage;
        _window = Window.GetWindow(this);
        if (_window != null)
        {
            _window.Deactivated += OnWindowDeactivated;
            _window.Activated += OnWindowActivated;
            if (_exclusiveInput && _window.IsActive)
                _module.SendFocus(true);
        }
        if (_exclusiveInput)
            Keyboard.Focus(this);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _directSent = default;
        if (_directWanted && !_closed)
            _module.SendSurface(EngineModuleHost.SurfaceNone, 0, 0, 0, 0, 0);
        FreeMouse();
        CompositionTarget.Rendering -= OnRendering;
        ComponentDispatcher.ThreadPreprocessMessage -= OnThreadPreprocessMessage;
        if (_window != null)
        {
            _window.Deactivated -= OnWindowDeactivated;
            _window.Activated -= OnWindowActivated;
        }
        _window = null;
        if (s_textOwner == this)
            s_textOwner = null;   // closed while typing: the keyboard goes back
    }

    /// <summary>
    /// The module turned text input on or off. On: it takes the keyboard (ahead of an exclusive game) and gets typed
    /// characters as well as keys. Off: the keyboard goes back where it was (the terminal, or the game).
    /// </summary>
    private void SetTextInput(bool on)
    {
        if (on == _textInput || _closed)
            return;
        _textInput = on;
        if (on)
            s_textOwner = this;
        else if (s_textOwner == this)
            s_textOwner = null;
        TextInputChanged?.Invoke(this, on);
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_frameWaiting)
            return;
        _frameWaiting = false;
        _module.TryConsumeFrame(ref _lastFrame, (pixels, width, height, aspect43) =>
        {
            if (_bitmap == null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
            {
                _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                _image.Source = _bitmap;
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
            if (!_shownFrame)
            {
                _shownFrame = true;
                Dispatcher.BeginInvoke(() => FirstFrame?.Invoke(this), System.Windows.Threading.DispatcherPriority.Render);
            }
            if (width != _frameWidth || height != _frameHeight || aspect43 != _aspect43)
            {
                _frameWidth = width;
                _frameHeight = height;
                _aspect43 = aspect43;
                LayoutImage();
            }
        });
    }

    /// <summary>
    /// Tells the module the device-pixel size it's shown at, so it can render 1:1 (the fractal module does), and the
    /// display scale in percent (1.1.6), so a UI drawn in device pixels can size itself for the screen.
    /// </summary>
    private void ReportSize()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || PresentationSource.FromVisual(this) is not { CompositionTarget: { } target })
            return;
        var toDevice = target.TransformToDevice;
        int w = (int)Math.Round(ActualWidth * toDevice.M11), h = (int)Math.Round(ActualHeight * toDevice.M22);
        int scale = (int)Math.Round(toDevice.M11 * 100);
        if (w == _sentWidth && h == _sentHeight && scale == _sentScale)
            return;
        _sentWidth = w;
        _sentHeight = h;
        _sentScale = scale;
        _module.SendResize(w, h, scale);
    }

    /// <summary>Moved to a monitor with another scale: the size in device pixels and the scale both change.</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        LayoutImage();
        ReportSize();
    }

    /// <summary>
    /// Fits the picture in the layer: 4:3 when the module asks for it (Doom's tall pixels), else square pixels. Worked
    /// in whole device pixels, and the picture is put on a whole device pixel: nearest-neighbour scaling drops a row
    /// or column whenever the picture is even one pixel smaller than the frame, and a half-pixel position makes the
    /// GPU pick rows inconsistently. A UI module renders exactly the size ReportSize sends, so that comes out 1:1.
    /// </summary>
    // ---- Direct present (TE_OUT_DIRECT / TE_IN_SURFACE, 1.1.6): a game that asks draws straight into the window ----
    // Only an exclusive layer offers it: the module's own child window covers the picture's rectangle, and nothing
    // WPF draws can go over it (a display-only layer may sit under the terminal's overlays). The child window is
    // disabled, so the mouse comes through to this window as before and the keyboard never leaves it. While it's
    // offered the frames stop coming (_image keeps the last one underneath); hidden, unloaded or not shown, the
    // offer is withdrawn and frames come through the frame buffer again.
    private bool _directWanted;
    private (ulong Hwnd, int X, int Y, int W, int H) _directSent;

    private void UpdateDirect()
    {
        if (!_directWanted || _closed)
            return;
        (ulong Hwnd, int X, int Y, int W, int H) want = default;
        if (_exclusiveInput && !_suspended && IsVisible && _image.Width > 0 && _image.Height > 0
            && PresentationSource.FromVisual(this) is HwndSource { CompositionTarget: { } target, RootVisual: { } root } src)
        {
            try
            {
                var toDevice = target.TransformToDevice;
                var r = _image.TransformToAncestor(root).TransformBounds(new Rect(0, 0, _image.Width, _image.Height));
                want = ((ulong)src.Handle, (int)Math.Round(r.X * toDevice.M11), (int)Math.Round(r.Y * toDevice.M22),
                        (int)Math.Round(r.Width * toDevice.M11), (int)Math.Round(r.Height * toDevice.M22));
            }
            catch (InvalidOperationException)
            {
                want = default;   // not in the window's tree right now
            }
        }
        if (want == _directSent)
            return;
        _directSent = want;
        if (want.Hwnd == 0 || want.W <= 0 || want.H <= 0)
            _module.SendSurface(EngineModuleHost.SurfaceNone, 0, 0, 0, 0, 0);
        else
            _module.SendSurface(EngineModuleHost.SurfaceHwnd, want.Hwnd, want.X, want.Y, want.W, want.H);
    }

    private void LayoutImage()
    {
        if (_frameWidth == 0 || ActualWidth <= 0 || ActualHeight <= 0
            || PresentationSource.FromVisual(this) is not { CompositionTarget: { } target, RootVisual: { } root })
            return;
        var toDevice = target.TransformToDevice;
        double sx = toDevice.M11, sy = toDevice.M22;
        var (w, h) = FitDevice((int)Math.Round(ActualWidth * sx), (int)Math.Round(ActualHeight * sy),
                               _frameWidth, _frameHeight, _aspect43);
        if (w <= 0 || h <= 0)
            return;
        // Where the layer starts on the screen, in device pixels (a parent can put it at a fraction of one)
        Point origin;
        try
        {
            origin = TransformToAncestor(root).Transform(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return;
        }
        double ox = origin.X * sx, oy = origin.Y * sy;
        double x = Math.Round(ox + (ActualWidth * sx - w) / 2) - ox, y = Math.Round(oy + (ActualHeight * sy - h) / 2) - oy;
        var margin = new Thickness(x / sx, y / sy, 0, 0);
        double iw = w / sx, ih = h / sy;
        if (_image.Width != iw)
            _image.Width = iw;
        if (_image.Height != ih)
            _image.Height = ih;
        if (_image.Margin != margin)
            _image.Margin = margin;
    }

    /// <summary>The picture's size in device pixels: the most of availW x availH that keeps its shape. Integer maths,
    /// so a frame of exactly the available size is exactly that size (floating point made it a pixel short).</summary>
    private static (int W, int H) FitDevice(int availW, int availH, int frameW, int frameH, bool aspect43)
    {
        long num = aspect43 ? 4 : frameW, den = aspect43 ? 3 : frameH;
        if (availW <= 0 || availH <= 0 || num <= 0 || den <= 0)
            return (0, 0);
        if (availW * den <= availH * num)
            return (availW, (int)(availW * den / num));   // width-limited
        return ((int)(availH * num / den), availH);
    }

    // Raw WM_KEY* messages carry the scancode that WPF's KeyEventArgs hides, and taking them here keeps Alt/F10
    // from opening the menu mid-game. Presses count while the layer is showing, has the keyboard (CapturesKeyboard)
    // and the key is for our window in the active app (an open menu or dialog has its own window, so it keeps its
    // keys); releases of keys we reported always go through so nothing sticks.
    //
    // Text input: taking a key here means the message loop never translates it, so we do (TranslateMessage), and the
    // WM_CHAR it posts comes back through here as the character the player's layout makes: Shift, AltGr (Ctrl+Alt,
    // so a plain WM_KEYDOWN) and dead keys (WM_DEADCHAR, then the accented WM_CHAR) all worked out by Windows.
    private void OnThreadPreprocessMessage(ref MSG msg, ref bool handled)
    {
        if (msg.message is WM_CHAR or WM_DEADCHAR)
        {
            if (!_textInput || s_textOwner != this || !IsVisible || _suspended
                || PresentationSource.FromVisual(this) is not HwndSource charSrc || charSrc.Handle != msg.hwnd)
                return;
            char c = (char)msg.wParam.ToInt64();
            // Control characters (Enter, Backspace, Tab, Esc, Ctrl+letter) already went as keys
            if (msg.message == WM_CHAR && c >= ' ' && c != '\x7F')
                _module.SendText(c);
            handled = true;
            return;
        }

        bool pressed;
        switch (msg.message)
        {
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                pressed = true;
                break;
            case WM_KEYUP:
            case WM_SYSKEYUP:
                pressed = false;
                break;
            default:
                return;
        }

        long lParam = msg.lParam.ToInt64();
        int vk = (int)msg.wParam.ToInt64();
        int scan = (int)((lParam >> 16) & 0xFF);
        bool extended = ((lParam >> 24) & 1) != 0;
        var key = (scan, extended, vk);

        bool ours = PresentationSource.FromVisual(this) is HwndSource src && src.Handle == msg.hwnd;
        if (pressed)
        {
            if (!(CapturesKeyboard && IsVisible && !_suspended && ours && _window is { IsActive: true }))
                return;
            // Alt+Enter stays TERMinator's full-screen toggle
            if (vk == VK_RETURN && msg.message == WM_SYSKEYDOWN)
                return;
            // Ctrl+V and Shift+Insert paste into a module that's taking text (TE_IN_PASTE); the key itself isn't
            // sent, and its release goes by untouched since it never went in _held. Ctrl+Alt is AltGr: not a paste.
            if (_textInput && s_textOwner == this && msg.message == WM_KEYDOWN && !Down(VK_MENU)
                && ((vk == VK_V && Down(VK_CONTROL) && !Down(VK_SHIFT)) || (vk == VK_INSERT && Down(VK_SHIFT) && !Down(VK_CONTROL))))
            {
                PasteFromClipboard();
                handled = true;
                return;
            }
            _held.Add(key);
        }
        else if (!_held.Remove(key))
        {
            return;
        }

        _module.SendKey(scan, extended, vk, pressed);
        if (pressed && _textInput && msg.message == WM_KEYDOWN)
            TranslateMessage(ref msg);   // posts the WM_CHAR we pick up above
        handled = true;
    }

    /// <summary>
    /// Pastes the clipboard's text into the module (TE_IN_PASTE) when it has text input on: Ctrl+V / Shift+Insert, or
    /// the door's Paste request (TraceSessionManager, which checks the player just clicked or pressed a key here).
    /// </summary>
    public void PasteFromClipboard()
    {
        if (!_textInput || _closed)
            return;
        string? text = null;
        try
        {
            if (Clipboard.ContainsText())
                text = Clipboard.GetText();
        }
        catch { /* the clipboard can be locked by another app: nothing to paste */ }
        if (!string.IsNullOrEmpty(text))
            _module.SendPaste(text);
    }

    private void ReleaseHeldKeys()
    {
        foreach (var (scan, extended, vk) in _held)
            _module.SendKey(scan, extended, vk, false);
        _held.Clear();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        ReleaseHeldKeys();
        MouseLost();
        if (_exclusiveInput)
            _module.SendFocus(false);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_exclusiveInput)
            _module.SendFocus(true);
        MouseRegained();
    }
}
