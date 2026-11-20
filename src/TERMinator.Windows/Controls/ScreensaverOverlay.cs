using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TERMinator.Windows.Controls;

/// <summary>
/// Idle screensaver: a slideshow of the phonebook boards' snapshots, each with its name decrypting underneath and a
/// glitch burst on every change, over faint digital rain. The picture and the miner hop to a new spot now and then
/// rather than sliding around, the frame loop is capped at 30 fps, and after a while (or once the PC is locked or the
/// display turns off) it fades to black and stops animating altogether, so an idle client doesn't spin the fans up.
/// Any key (forwarded by the host through <see cref="Dismiss"/>), a click or real mouse movement ends it;
/// <see cref="Finished"/> is raised once it has faded.
/// </summary>
public sealed class ScreensaverOverlay : Grid
{
    public event EventHandler? Finished;

    private static readonly TimeSpan SlideDuration = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1.0 / 30);
    private static readonly TimeSpan SleepAfter = TimeSpan.FromMinutes(15);
    private const double MouseMoveThreshold = 12;

    private readonly (string Name, ImageSource Image)[] _slides;
    // The digital rain as one pre-rendered, vertically tiling frame that just scrolls down: the fully animated rain was
    // too heavy under the moving picture and credits
    private const double RainScrollSpeed = 40; // px per second
    private readonly Canvas _rainLayer = new() { ClipToBounds = true, Opacity = 0.18 };
    private readonly TranslateTransform _rainShift = new();
    private double _rainHeight;
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly TextBlock _caption;
    private readonly TranslateTransform _jitter = new();
    private readonly Random _rng = new();
    private DispatcherTimer? _slideTimer;
    private DispatcherTimer? _frameTimer;
    private readonly Viewbox _drifter;
    private readonly TranslateTransform _drift = new();
    private readonly System.Diagnostics.Stopwatch _clock = new();
    private double _lastFrameTime;
    private bool _artworkJumpPending = true; // the picture hops to a new spot with each slide (under its glitch burst)
    private const double CreditsBandHeight = 64;  // the scrolling credits along the bottom
    private const double CreditsBottomMargin = 12;
    private const double CreditsSpeed = 110;      // px per second
    private readonly TextBlock _credits;
    private readonly TranslateTransform _creditsShift = new();
    private bool _creditsStarted;
    // One plane behind the BBS artwork: a (fake) GibsonCoin miner hopping about on its own clock, offset from the
    // slides (at 5, 9, 13, ... s against the slides' 0, 6, 12, ...) so the two never move at the same moment
    private const double MinerJumpInterval = 4;
    private readonly GibsonMinerPanel _miner = new();
    private readonly TranslateTransform _minerDrift = new();
    private double _nextMinerJump = 1 + MinerJumpInterval;
    private bool _minerPlaced;
    private readonly Border _blackout = new() { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
    private int _index = -1;
    private Point? _mouseOrigin;
    private bool _started, _closing, _asleep;

    // Display on/off notifications, so the saver goes to sleep along with the monitor
    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private HwndSource? _hwndSource;
    private IntPtr _powerNotify;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    public ScreensaverOverlay(IEnumerable<(string Name, ImageSource Image)> slides)
    {
        _slides = slides.ToArray();
        Background = new SolidColorBrush(Color.FromRgb(0x02, 0x02, 0x04));
        Cursor = Cursors.None;
        Opacity = 0;
        Children.Add(_rainLayer);

        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.NearestNeighbor);
        _image.RenderTransform = _jitter;

        var cyan = Color.FromRgb(0x55, 0xFF, 0xFF);
        var frame = new Border
        {
            Width = 448,
            Height = 336, // 4:3, like the terminal's picture (70% of 640×480)
            BorderBrush = new SolidColorBrush(cyan),
            BorderThickness = new Thickness(1),
            Background = Brushes.Black,
            ClipToBounds = true,
            Child = _image,
            Effect = new DropShadowEffect { Color = cyan, ShadowDepth = 0, BlurRadius = 21, Opacity = 0.45 }
        };

        _caption = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(cyan),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 13, 0, 0)
        };

        var stack = new StackPanel();
        stack.Children.Add(frame);
        stack.Children.Add(_caption);
        // Sized to its (possibly shrunk) content and centered, so the free space around it is where it can hop to
        _drifter = new Viewbox
        {
            Child = stack,
            StretchDirection = StretchDirection.DownOnly,
            Margin = new Thickness(40, 40, 40, 40 + CreditsBandHeight + CreditsBottomMargin), // clear of the credits
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _drift,
            // Rasterize once (glow included) and move the bitmap, rather than re-rendering the glow every frame
            CacheMode = new BitmapCache()
        };
        _miner.HorizontalAlignment = HorizontalAlignment.Center;
        _miner.VerticalAlignment = VerticalAlignment.Center;
        _miner.Margin = new Thickness(30, 30, 30, 30 + CreditsBandHeight + CreditsBottomMargin);
        _miner.RenderTransform = _minerDrift;
        Children.Add(_miner); // added before the artwork, so the artwork sits over it
        Children.Add(_drifter);

        // Big credits scrolling right to left along the bottom; "TERMinator" in the command line prompt's colors
        _credits = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 34,
            FontWeight = FontWeights.Bold,
            RenderTransform = _creditsShift,
            Effect = new DropShadowEffect { Color = cyan, ShadowDepth = 0, BlurRadius = 14, Opacity = 0.5 },
            CacheMode = new BitmapCache() // drawn once, then slid smoothly
        };
        TextOptions.SetTextHintingMode(_credits, TextHintingMode.Animated);
        _credits.Inlines.Add(new Run("TERM") { Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x55, 0xFF)) });
        _credits.Inlines.Add(new Run("inator") { Foreground = new SolidColorBrush(Color.FromRgb(0x55, 0xFF, 0xFF)) });
        _credits.Inlines.Add(new Run(" - Shoddily slapped together by JSONBourne, Artwork by aNACHRONiST (aNSt).   " +
                              "No, we aren't really mining GibsonCoins, Sheesh, who do you think we are? :)")
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0x55, 0xDD, 0x55))
        });
        var creditsBand = new Canvas
        {
            Height = CreditsBandHeight,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, CreditsBottomMargin),
            ClipToBounds = true
        };
        Canvas.SetTop(_credits, 10);
        creditsBand.Children.Add(_credits);
        Children.Add(creditsBand);
        Children.Add(_blackout); // on top of everything: faded in when the saver goes to sleep

        Loaded += (_, _) => Start();
        Unloaded += (_, _) => StopEverything();
        MouseDown += (_, e) =>
        {
            Dismiss();
            e.Handled = true;
        };
        MouseMove += OnMouseMove;
    }

    /// <summary>Fades out, then raises <see cref="Finished"/>.</summary>
    public void Dismiss()
    {
        if (_closing)
            return;
        _closing = true;
        StopEverything();

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(250));
        fade.Completed += (_, _) => Finished?.Invoke(this, EventArgs.Empty);
        BeginAnimation(OpacityProperty, fade);
    }

    // Never influence the window's size-to-content fit: the overlay just fills whatever space the window has.
    protected override Size MeasureOverride(Size constraint)
    {
        base.MeasureOverride(constraint);
        return new Size(0, 0);
    }

    private void Start()
    {
        if (_started)
            return;
        _started = true;

        // Two copies of the tiling rain frame, one above the other, slid down together and wrapped every screen height
        double rainWidth = Math.Max(1, ActualWidth);
        _rainHeight = Math.Max(1, ActualHeight);
        var rainFrame = DigitalRain.RenderStill(rainWidth, _rainHeight, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        var rainStrip = new Canvas { RenderTransform = _rainShift };
        for (int copy = 0; copy < 2; copy++)
        {
            var image = new Image { Source = rainFrame, Width = rainWidth, Height = _rainHeight, Stretch = Stretch.Fill };
            Canvas.SetTop(image, -copy * _rainHeight);
            rainStrip.Children.Add(image);
        }
        _rainLayer.Children.Add(rainStrip);
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(600)));

        NextSlide();
        _slideTimer = new DispatcherTimer { Interval = SlideDuration };
        _slideTimer.Tick += (_, _) => NextSlide();
        _slideTimer.Start();

        // A plain 30 fps timer rather than CompositionTarget.Rendering, which runs at the monitor's full refresh rate
        _clock.Start();
        _frameTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = FrameInterval };
        _frameTimer.Tick += OnFrame;
        _frameTimer.Start();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        if (_hwndSource != null)
        {
            _hwndSource.AddHook(PowerHook);
            var guid = ConsoleDisplayState;
            _powerNotify = RegisterPowerSettingNotification(_hwndSource.Handle, ref guid, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */);
        }
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Min(0.1, now - _lastFrameTime);
        _lastFrameTime = now;

        if (now >= SleepAfter.TotalSeconds)
        {
            GoToSleep();
            return;
        }
        // Nothing to see while the window is minimized
        if (Window.GetWindow(this) is { WindowState: WindowState.Minimized })
            return;

        if (_rainHeight > 0)
            _rainShift.Y = (_rainShift.Y + RainScrollSpeed * dt) % _rainHeight;

        // The credits: start just off the right edge, scroll left, and come round again once fully off the left
        double creditsWidth = _credits.ActualWidth;
        if (creditsWidth > 0 && ActualWidth > 0)
        {
            if (!_creditsStarted)
            {
                _creditsShift.X = ActualWidth;
                _creditsStarted = true;
            }
            double creditsX = _creditsShift.X - CreditsSpeed * dt;
            _creditsShift.X = creditsX < -creditsWidth ? ActualWidth : creditsX;
        }

        // The picture hops with each new slide (once it has been measured), the miner on its own clock; each picks
        // the spot that overlaps the other the least, so the miner isn't left hidden behind the artwork
        if (_artworkJumpPending && _drifter.ActualWidth > 0)
        {
            _artworkJumpPending = false;
            Jump(_drift, _drifter, 80, _minerDrift, _miner);
        }
        if ((!_minerPlaced || now >= _nextMinerJump) && _miner.ActualWidth > 0)
        {
            if (_minerPlaced)
                _nextMinerJump += MinerJumpInterval;
            _minerPlaced = true;
            Jump(_minerDrift, _miner, 60, _drift, _drifter);
        }
        _miner.Tick(now, dt);
    }

    /// <summary>
    /// Moves <paramref name="element"/> (centered, offset by <paramref name="shift"/>) to a random spot inside the free
    /// space above the credits, choosing the best of a few tries for staying clear of <paramref name="other"/>.
    /// </summary>
    private void Jump(TranslateTransform shift, FrameworkElement element, double margin,
                      TranslateTransform otherShift, FrameworkElement other)
    {
        double rangeX = Math.Max(0, (ActualWidth - margin - element.ActualWidth) / 2);
        double rangeY = Math.Max(0, (ActualHeight - margin - CreditsBandHeight - CreditsBottomMargin - element.ActualHeight) / 2);
        double bestX = 0, bestY = 0, bestOverlap = double.MaxValue;
        for (int attempt = 0; attempt < 8 && bestOverlap > 0; attempt++)
        {
            double x = (_rng.NextDouble() * 2 - 1) * rangeX;
            double y = (_rng.NextDouble() * 2 - 1) * rangeY;
            // Both are centered in (nearly) the same space, so their offsets are directly comparable
            double overlapX = (element.ActualWidth + other.ActualWidth) / 2 - Math.Abs(x - otherShift.X);
            double overlapY = (element.ActualHeight + other.ActualHeight) / 2 - Math.Abs(y - otherShift.Y);
            double overlap = Math.Max(0, overlapX) * Math.Max(0, overlapY);
            if (overlap < bestOverlap)
            {
                bestOverlap = overlap;
                bestX = x;
                bestY = y;
            }
        }
        shift.X = Math.Round(bestX);
        shift.Y = Math.Round(bestY);
    }

    /// <summary>Fades to black and stops every timer: nothing left to render until the user comes back.</summary>
    private void GoToSleep()
    {
        if (_asleep || _closing)
            return;
        _asleep = true;
        StopEverything();

        var fade = new DoubleAnimation(1, TimeSpan.FromSeconds(1.5));
        fade.Completed += (_, _) =>
        {
            // Collapse what's under the blackout so it isn't composed any more
            foreach (UIElement child in Children)
                if (child != _blackout)
                    child.Visibility = Visibility.Collapsed;
        };
        _blackout.BeginAnimation(OpacityProperty, fade);
    }

    private void StopEverything()
    {
        _slideTimer?.Stop();
        _frameTimer?.Stop();
        _clock.Stop();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (_powerNotify != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(_powerNotify);
            _powerNotify = IntPtr.Zero;
        }
        _hwndSource?.RemoveHook(PowerHook);
        _hwndSource = null;
    }

    // SystemEvents fire on their own thread
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            Dispatcher.BeginInvoke(GoToSleep);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
            Dispatcher.BeginInvoke(GoToSleep);
    }

    private IntPtr PowerHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // POWERBROADCAST_SETTING: a GUID, a DWORD data length, then the data (display state: 0 off, 1 on, 2 dimmed)
        if (msg == WM_POWERBROADCAST && wParam.ToInt32() == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero
            && Marshal.PtrToStructure<Guid>(lParam) == ConsoleDisplayState
            && Marshal.ReadInt32(lParam, 20) == 0)
            Dispatcher.BeginInvoke(GoToSleep); // not from inside the hook: going to sleep removes it
        return IntPtr.Zero;
    }

    private void NextSlide()
    {
        if (_slides.Length == 0)
            return;

        // Random order, never the same board twice in a row
        _index = _slides.Length == 1 ? 0 : (_index + 1 + _rng.Next(_slides.Length - 1)) % _slides.Length;
        var (name, image) = _slides[_index];
        _image.Source = image;
        _artworkJumpPending = true;
        DecryptText.Play(_caption, name, TimeSpan.FromMilliseconds(700));
        GlitchBurst();
    }

    private void GlitchBurst()
    {
        int frame = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(45) };
        timer.Tick += (_, _) =>
        {
            if (frame++ < 6)
            {
                _jitter.X = _rng.Next(-13, 14);
                _image.Opacity = frame % 2 == 0 ? 0.4 : 1.0;
                return;
            }
            timer.Stop();
            _jitter.X = 0;
            _image.Opacity = 1;
        };
        timer.Start();
    }

    /// <summary>Only real movement counts: the first event just records where the pointer was.</summary>
    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        if (_mouseOrigin is not Point origin)
        {
            _mouseOrigin = position;
            return;
        }
        if (Math.Abs(position.X - origin.X) + Math.Abs(position.Y - origin.Y) > MouseMoveThreshold)
            Dismiss();
    }
}
