using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using TERMinator.Windows.Models;

namespace TERMinator.Windows.Views;

public partial class HomeView : UserControl
{
    private Storyboard? _marqueeStoryboard;
    private readonly Random _rng = new();

    // True while the home screen's animations run (marquee, glitches, static, scanline, CRT thumbnails, facts ticker).
    // They only run while the view is actually seen: loaded, visible (the screensaver hides it) and the window not
    // minimized. Every glitch/burst re-schedule checks this, so a one-shot timer already in flight can't restart them.
    private bool _animating;
    private Window? _hostWindow;

    // Original marquee text (immutable reference for case-flip). Also the About box's cracktro scroller.
    internal const string OriginalMarqueeText =
        ">>> You're looking at a fresh zero day drop from JSONBourne <<< " +
        "TERMinator, a fresh new BBS terminal app for people who live their life 64K at a time. " +
        "Greetings to all the crews still pushing pixels in 16 colors, all the SysOps who never sleep, " +
        "and anyone still rocking a 1084S monitor like it's 1989. " +
        "Special thx to aNACHRONiST (aNSt) for providing his excellent skillz and for making textmode look like pixel CG! " +
        "If this thing breaks, you get to keep both pieces. Send fixes, not complaints. " +
        ">>> end of line <<<";

    // --- Marquee glitch state ---
    private DispatcherTimer? _marqueeJitterTimer;
    private DispatcherTimer? _marqueeCaseFlipTimer;
    private DispatcherTimer? _marqueeGlitchScheduleTimer;
    private readonly Dictionary<int, DateTime> _activeCaseFlips = new();
    private readonly List<int> _expiredFlipKeys = new();  // reused each tick
    private char[]? _caseFlipBuffer;  // reused each tick

    // --- Splash glitch state ---
    private DispatcherTimer? _splashGlitchScheduleTimer;
    private BitmapSource? _splashBitmap;

    // --- Static burst state ---
    private DispatcherTimer? _staticBurstScheduleTimer;
    private DispatcherTimer? _staticBurstAnimTimer;
    private WriteableBitmap? _staticBurstBitmap;
    private int _staticBurstFramesLeft;
    private byte[]? _staticNoiseBuffer;  // reused across frames

    // --- Scanline sweep state ---
    private DispatcherTimer? _scanlineTimer;
    private WriteableBitmap? _scanlineBitmap;
    private int _scanlineRow;
    private int _prevScanlineRow = -1;
    private byte[]? _scanlineClearBuffer;  // reused each tick
    private byte[]? _scanlineDrawBuffer;   // reused each tick

    private record GlitchSlice(
        int StartY,        // Start row in source pixels
        int Height,        // Height in source pixels
        double XOffset,    // Horizontal displacement in display points
        double RgbShift    // RGB separation amount (0 = none)
    );

    public HomeView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateAnimationState();

        FactsTicker.FactsRequested += (_, _) => ShowFactsOverlay();

        // CRT thumbnail geometry follows the on-screen size: window resizes rescale the Viewbox, and a thumbnail
        // only gets a size once its slot is filled and visible
        SizeChanged += (_, _) => QueueCrtGeometryUpdate();
        foreach (var img in QuickConnectImages)
        {
            img.SizeChanged += (_, _) => QueueCrtGeometryUpdate();
            img.IsVisibleChanged += (_, _) => QueueCrtGeometryUpdate();
        }
    }

    /// <summary>
    /// Desktop layout toggle (View > Side-by-Side Home Screen). Moves the bottom block (Quick Connect and
    /// everything under it) beside the top block instead of below it. Only the bottom block moves, so the
    /// splash, marquee and their glitch overlays keep the same 600px column in both layouts.
    /// </summary>
    public void SetSideBySide(bool sideBySide)
    {
        // The card it covers changes size with the layout
        HideFactsOverlay();

        // The Quick Connect and shortcuts cards travel together as one column
        Grid.SetRow(HomeSideColumn, sideBySide ? 0 : 1);
        Grid.SetColumn(HomeSideColumn, sideBySide ? 1 : 0);
        HomeSideColumn.Margin = sideBySide ? new Thickness(24, 0, 0, 0) : new Thickness(0, 16, 0, 0);
        HomeBottomPanel.Width = sideBySide ? 420 : 600;
        HomeShortcutsPanel.Width = sideBySide ? 420 : 600;

        // Side-by-side: the column stretches to the row height and the Quick Connect card takes up any slack, so
        // both sides line up top and bottom. Content centres in whichever side ends up with room to spare.
        HomeSideColumn.VerticalAlignment = sideBySide ? VerticalAlignment.Stretch : VerticalAlignment.Top;
        HomeBottomPanel.VerticalAlignment = sideBySide ? VerticalAlignment.Center : VerticalAlignment.Top;
        HomeTopPanel.VerticalAlignment = sideBySide ? VerticalAlignment.Center : VerticalAlignment.Top;

        // Side-by-side shows Quick Connects 1-4 (2x2); stacked shows just 1-2
        QuickConnectRow2.Visibility = sideBySide ? Visibility.Visible : Visibility.Collapsed;

        // Stacked shows a single row of Quick Connects, so its card is tightened. Side-by-side keeps the roomier
        // spacing that suits the taller 2x2 column.
        HomeBottomCardBorder.Padding = sideBySide ? new Thickness(20) : new Thickness(20, 14, 20, 14);

        // Side-by-side is top-aligned (no vertical centring) with a small top margin; stacked keeps its original margin
        HomeLayoutGrid.VerticalAlignment = VerticalAlignment.Top;
        HomeLayoutGrid.Margin = sideBySide ? new Thickness(20, 12, 20, 20) : new Thickness(20);

        // The layout's footprint changes, so the Viewbox scale (and the thumbnails' on-screen size) does too
        QueueCrtGeometryUpdate();
    }

    // ================================================================
    //  Facts overlay (opened by clicking the history ticker)
    // ================================================================

    private void ShowFactsOverlay()
    {
        FactsList.ItemsSource ??= Controls.HistoryTicker.AllFacts;

        // Cover the card exactly, so the overlay never makes it grow, with the facts card at 90% of its size
        FactsOverlay.Width = HomeTopCard.ActualWidth;
        FactsOverlay.Height = HomeTopCard.ActualHeight;
        FactsCard.Width = HomeTopCard.ActualWidth * 0.9;
        FactsCard.Height = HomeTopCard.ActualHeight * 0.9;

        FactsOverlay.Visibility = Visibility.Visible;
        FactsOverlay.Focus();
    }

    private void HideFactsOverlay() => FactsOverlay.Visibility = Visibility.Collapsed;

    private void FactsOverlay_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        HideFactsOverlay();
        e.Handled = true;
    }

    private void FactsBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        HideFactsOverlay();
        e.Handled = true;
    }

    private void FactsClose_Click(object sender, RoutedEventArgs e) => HideFactsOverlay();

    // ================================================================
    //  Header logo and splash art links
    // ================================================================

    private const string HeaderLogoUrl = "https://deadmodemsociety.com/terminator/";
    private const string SplashArtUrl = "https://absinthebbs.net/";

    private void HeaderLogo_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        OpenInBrowser(HeaderLogoUrl);
        e.Handled = true;
    }

    private void SplashContainer_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        OpenInBrowser(SplashArtUrl);
        e.Handled = true;
    }

    private static void OpenInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // No browser registered, blocked by policy, etc. A link must never take the home screen down.
            Debug.WriteLine($"Could not open {url}: {ex.Message}");
        }
    }

    /// <summary>
    /// Width / height of the home layout at its natural size, margins included: the shape the window's content area
    /// should keep so the scaling Viewbox fills it edge to edge. Changes with the side-by-side toggle. 0 before the
    /// first layout pass.
    /// </summary>
    public double LayoutAspectRatio =>
        HomeLayoutGrid.DesiredSize is { Width: > 0, Height: > 0 } d ? d.Width / d.Height : 0;

    // ================================================================
    //  CRT effect on the Quick Connect thumbnails
    // ================================================================

    private CrtSettings? _crtSettings;
    private Effects.CrtShaderEffect[]? _crtThumbEffects;
    private DispatcherTimer? _crtAnimTimer;
    private readonly Stopwatch _crtClock = new();

    private Image[] QuickConnectImages =>
        new[] { QuickConnectImage1, QuickConnectImage2, QuickConnectImage3, QuickConnectImage4 };

    /// <summary>
    /// Mirrors the terminal's CRT / scanline setting onto the Quick Connect snapshots, so they look the way the boards
    /// will once connected. Disabled settings (or a GPU without ps_3_0) remove the effect entirely.
    /// </summary>
    public void ApplyCrtSettings(CrtSettings? settings)
    {
        _crtSettings = settings;

        if (settings == null || !settings.Enabled || !Effects.CrtShaderEffect.IsSupported)
        {
            DisableCrtEffect();
            return;
        }

        var images = QuickConnectImages;
        if (_crtThumbEffects == null)
        {
            _crtThumbEffects = new Effects.CrtShaderEffect[images.Length];
            for (int i = 0; i < images.Length; i++)
            {
                _crtThumbEffects[i] = new Effects.CrtShaderEffect();
                images[i].Effect = _crtThumbEffects[i];
            }
        }

        foreach (var fx in _crtThumbEffects)
            fx.ApplySettings(settings);
        UpdateCrtGeometry();

        if (Effects.CrtShaderEffect.IsAnimated(settings) && _animating)
            StartCrtAnimation();
        else
            StopCrtAnimation();
    }

    /// <summary>Removes the effect from the thumbnails. Also the recovery path if applying it fails.</summary>
    public void DisableCrtEffect()
    {
        StopCrtAnimation();
        foreach (var img in QuickConnectImages)
            img.Effect = null;
        _crtThumbEffects = null;
    }

    private void QueueCrtGeometryUpdate()
    {
        if (_crtThumbEffects != null)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateCrtGeometry));
    }

    /// <summary>
    /// Scanline and grille pitch are in real device pixels, as on the terminal. The thumbnails sit inside the scaling
    /// Viewbox, so this measures the area each one actually covers on screen rather than its unscaled layout size.
    /// </summary>
    private void UpdateCrtGeometry()
    {
        if (_crtThumbEffects == null || _crtSettings == null)
            return;

        var source = PresentationSource.FromVisual(this);
        if (source?.RootVisual == null || source.CompositionTarget == null)
            return;

        var toDevice = source.CompositionTarget.TransformToDevice;
        var images = QuickConnectImages;
        for (int i = 0; i < images.Length; i++)
        {
            var img = images[i];
            if (!img.IsVisible || img.ActualWidth <= 0 || img.ActualHeight <= 0)
                continue;

            var onScreen = img.TransformToAncestor(source.RootVisual)
                              .TransformBounds(new Rect(0, 0, img.ActualWidth, img.ActualHeight));
            _crtThumbEffects[i].SetOutputGeometry(onScreen.Width * toDevice.M11, onScreen.Height * toDevice.M22,
                                                  _crtSettings.ScanlinePitch);
        }
    }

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
            if (_crtThumbEffects == null) return;
            double t = _crtClock.Elapsed.TotalSeconds;
            foreach (var fx in _crtThumbEffects)
                fx.Time = t;
        };
        _crtAnimTimer.Start();
    }

    private void StopCrtAnimation()
    {
        _crtAnimTimer?.Stop();
        _crtAnimTimer = null;
        _crtClock.Stop();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Minimizing doesn't change IsVisible, so the window's state is watched separately
        _hostWindow = Window.GetWindow(this);
        if (_hostWindow != null)
            _hostWindow.StateChanged += OnHostWindowStateChanged;
        UpdateAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_hostWindow != null)
            _hostWindow.StateChanged -= OnHostWindowStateChanged;
        _hostWindow = null;
        StopAnimations();
    }

    private void OnHostWindowStateChanged(object? sender, EventArgs e) => UpdateAnimationState();

    /// <summary>
    /// Runs the animations only while someone can see them. Leaving the home screen unloads the view; the idle
    /// screensaver only hides it (Visibility.Hidden keeps it loaded), and minimizing does neither, so without this
    /// gate a dozen 33-100ms timers and the marquee's endless storyboard kept burning CPU behind the saver or the
    /// taskbar.
    /// </summary>
    private void UpdateAnimationState()
    {
        bool shouldRun = IsLoaded && IsVisible && _hostWindow?.WindowState != WindowState.Minimized;
        if (shouldRun && !_animating)
            StartAnimations();
        else if (!shouldRun && _animating)
            StopAnimations();
    }

    private void StartAnimations()
    {
        _animating = true;
        StartMarquee();
        StartMarqueeGlitch();
        StartSplashGlitch();
        StartStaticBurst();
        StartScanlineSweep();
        FactsTicker.Resume();

        // Resume the thumbnail CRT effect (its animation stops while the home screen is off screen)
        if (_crtSettings != null)
            ApplyCrtSettings(_crtSettings);
    }

    private void StopAnimations()
    {
        _animating = false;
        MarqueeCanvas.SizeChanged -= OnCanvasSizeChanged;
        _marqueeStoryboard?.Stop();
        _marqueeJitterTimer?.Stop();
        _marqueeCaseFlipTimer?.Stop();
        _marqueeGlitchScheduleTimer?.Stop();
        _splashGlitchScheduleTimer?.Stop();
        _staticBurstScheduleTimer?.Stop();
        _staticBurstAnimTimer?.Stop();
        _scanlineTimer?.Stop();
        StopCrtAnimation();
        FactsTicker.Pause();

        // Don't leave a half-finished glitch or static frame frozen on the logo
        GlitchCanvas.Children.Clear();
        StaticBurstImage.Source = null;
        MarqueeJitter.X = 0;
        MarqueeJitter.Y = 0;
        MarqueeText.Opacity = 1.0;
        MarqueeText.Text = OriginalMarqueeText;
        _activeCaseFlips.Clear();
    }

    // ================================================================
    //  Marquee scroll animation
    // ================================================================

    private void StartMarquee()
    {
        MarqueeText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double textWidth = MarqueeText.DesiredSize.Width;
        double canvasWidth = MarqueeCanvas.ActualWidth;

        if (canvasWidth <= 0)
        {
            MarqueeCanvas.SizeChanged += OnCanvasSizeChanged;
            return;
        }

        SetupAnimation(textWidth, canvasWidth);
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        MarqueeCanvas.SizeChanged -= OnCanvasSizeChanged;
        MarqueeText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double textWidth = MarqueeText.DesiredSize.Width;
        SetupAnimation(textWidth, e.NewSize.Width);
    }

    private void SetupAnimation(double textWidth, double canvasWidth)
    {
        _marqueeStoryboard?.Stop();

        var animation = new DoubleAnimation
        {
            From = canvasWidth,
            To = -textWidth,
            Duration = TimeSpan.FromSeconds(textWidth / 45),
            RepeatBehavior = RepeatBehavior.Forever
        };

        _marqueeStoryboard = new Storyboard();
        _marqueeStoryboard.Children.Add(animation);
        Storyboard.SetTarget(animation, MarqueeText);
        Storyboard.SetTargetProperty(animation, new PropertyPath("(Canvas.Left)"));
        _marqueeStoryboard.Begin();
    }

    // ================================================================
    //  Marquee CRT glitch
    //  - Subtle horizontal micro-jitter (±2px) every 80ms
    //  - Major glitch every 1.5-4s: brief 30-80ms flicker
    //  - 1-2 random case flips every 100ms, persist ~350ms
    // ================================================================

    private void StartMarqueeGlitch()
    {
        _marqueeJitterTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _marqueeJitterTimer.Tick += OnMarqueeJitterTick;
        _marqueeJitterTimer.Start();

        _marqueeCaseFlipTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _marqueeCaseFlipTimer.Tick += OnMarqueeCaseFlipTick;
        _marqueeCaseFlipTimer.Start();

        ScheduleNextMarqueeGlitch();
    }

    private void OnMarqueeJitterTick(object? sender, EventArgs e)
    {
        MarqueeJitter.X = _rng.NextDouble() * 4.0 - 2.0;
    }

    private void OnMarqueeCaseFlipTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        _caseFlipBuffer ??= new char[OriginalMarqueeText.Length];
        OriginalMarqueeText.CopyTo(0, _caseFlipBuffer, 0, OriginalMarqueeText.Length);
        var chars = _caseFlipBuffer;

        // Expire old flips (reuse list to avoid allocation)
        _expiredFlipKeys.Clear();
        foreach (var kvp in _activeCaseFlips)
        {
            if (kvp.Value <= now) _expiredFlipKeys.Add(kvp.Key);
        }
        foreach (var key in _expiredFlipKeys) _activeCaseFlips.Remove(key);

        // Add 1-2 new flips, each lasting ~350ms
        int flipCount = _rng.Next(1, 3);
        for (int i = 0; i < flipCount; i++)
        {
            int idx = _rng.Next(chars.Length);
            if (char.IsLetter(chars[idx]))
            {
                _activeCaseFlips[idx] = now.AddMilliseconds(350);
            }
        }

        // Apply all active flips
        foreach (var idx in _activeCaseFlips.Keys)
        {
            if (idx < chars.Length && char.IsLetter(chars[idx]))
            {
                chars[idx] = char.IsUpper(chars[idx])
                    ? char.ToLower(chars[idx])
                    : char.ToUpper(chars[idx]);
            }
        }

        MarqueeText.Text = new string(chars);
    }

    private void ScheduleNextMarqueeGlitch()
    {
        if (!_animating) return;
        double delay = 1.5 + _rng.NextDouble() * 2.5;
        if (_marqueeGlitchScheduleTimer == null)
        {
            _marqueeGlitchScheduleTimer = new DispatcherTimer();
            _marqueeGlitchScheduleTimer.Tick += OnMarqueeGlitchTrigger;
        }
        _marqueeGlitchScheduleTimer.Interval = TimeSpan.FromSeconds(delay);
        _marqueeGlitchScheduleTimer.Start();
    }

    private void OnMarqueeGlitchTrigger(object? sender, EventArgs e)
    {
        _marqueeGlitchScheduleTimer?.Stop();

        MarqueeJitter.X = _rng.NextDouble() * 4.0 - 2.0;
        MarqueeJitter.Y = _rng.NextDouble() * 2.0 - 1.0;
        MarqueeText.Opacity = 0.7 + _rng.NextDouble() * 0.15;

        double duration = 0.03 + _rng.NextDouble() * 0.05;
        var clearTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(duration)
        };
        clearTimer.Tick += (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            MarqueeJitter.Y = 0;
            MarqueeText.Opacity = 1.0;
            ScheduleNextMarqueeGlitch();
        };
        clearTimer.Start();
    }

    // ================================================================
    //  Splash image glitch
    //  - Every 2-5s, 3-6 horizontal slices displace ±25px
    //  - One-shot flash for 30-80ms, then clear
    // ================================================================

    private void StartSplashGlitch()
    {
        LoadSplashBitmap();
        ScheduleNextSplashGlitch();
    }

    private void LoadSplashBitmap()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/splash_screen.png");
            var bmp = new BitmapImage(uri);
            bmp.Freeze();
            _splashBitmap = bmp;
        }
        catch
        {
            _splashBitmap = null;
        }
    }

    private void ScheduleNextSplashGlitch()
    {
        if (!_animating) return;
        double delay = 2.0 + _rng.NextDouble() * 3.0;
        if (_splashGlitchScheduleTimer == null)
        {
            _splashGlitchScheduleTimer = new DispatcherTimer();
            _splashGlitchScheduleTimer.Tick += OnSplashGlitchTrigger;
        }
        _splashGlitchScheduleTimer.Interval = TimeSpan.FromSeconds(delay);
        _splashGlitchScheduleTimer.Start();
    }

    private void OnSplashGlitchTrigger(object? sender, EventArgs e)
    {
        _splashGlitchScheduleTimer?.Stop();

        if (_splashBitmap == null || SplashImage.ActualWidth <= 0 || SplashImage.ActualHeight <= 0)
        {
            ScheduleNextSplashGlitch();
            return;
        }

        int srcHeight = _splashBitmap.PixelHeight;

        int sliceCount = _rng.Next(3, 7);
        var slices = new List<GlitchSlice>(sliceCount);

        for (int i = 0; i < sliceCount; i++)
        {
            int startY = _rng.Next(srcHeight);
            int maxH = Math.Min(srcHeight - startY, srcHeight / 5);
            int height = _rng.Next(5, Math.Max(10, maxH));
            double xOffset = _rng.NextDouble() * 50.0 - 25.0;
            double rgbShift = _rng.Next(2) == 0 ? _rng.NextDouble() * 4.0 + 2.0 : 0;

            slices.Add(new GlitchSlice(startY, height, xOffset, rgbShift));
        }

        RenderSplashGlitch(slices);

        double duration = 0.03 + _rng.NextDouble() * 0.05;
        var clearTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(duration)
        };
        clearTimer.Tick += (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            GlitchCanvas.Children.Clear();
            ScheduleNextSplashGlitch();
        };
        clearTimer.Start();
    }

    private void RenderSplashGlitch(List<GlitchSlice> slices)
    {
        GlitchCanvas.Children.Clear();

        if (_splashBitmap == null) return;

        double renderWidth = SplashImage.ActualWidth;
        double renderHeight = SplashImage.ActualHeight;
        if (renderWidth <= 0 || renderHeight <= 0) return;

        int srcWidth = _splashBitmap.PixelWidth;
        int srcHeight = _splashBitmap.PixelHeight;
        double scaleY = renderHeight / srcHeight;

        double offsetLeft = (SplashContainer.ActualWidth - renderWidth) / 2.0;
        double offsetTop = (SplashContainer.ActualHeight - renderHeight) / 2.0;

        foreach (var slice in slices)
        {
            int srcY = Math.Min(slice.StartY, srcHeight - 1);
            int srcH = Math.Min(slice.Height, srcHeight - srcY);
            if (srcH <= 0) continue;

            var cropped = new CroppedBitmap(_splashBitmap, new Int32Rect(0, srcY, srcWidth, srcH));

            double displayY = offsetTop + srcY * scaleY;
            double displayH = srcH * scaleY;

            if (slice.RgbShift > 0)
            {
                var redImg = new Image
                {
                    Source = cropped,
                    Width = renderWidth,
                    Height = displayH,
                    Stretch = Stretch.Fill,
                    Opacity = 0.35,
                };
                RenderOptions.SetBitmapScalingMode(redImg, BitmapScalingMode.NearestNeighbor);
                Canvas.SetLeft(redImg, offsetLeft + slice.XOffset + slice.RgbShift);
                Canvas.SetTop(redImg, displayY);
                GlitchCanvas.Children.Add(redImg);

                var cyanImg = new Image
                {
                    Source = cropped,
                    Width = renderWidth,
                    Height = displayH,
                    Stretch = Stretch.Fill,
                    Opacity = 0.35,
                };
                RenderOptions.SetBitmapScalingMode(cyanImg, BitmapScalingMode.NearestNeighbor);
                Canvas.SetLeft(cyanImg, offsetLeft + slice.XOffset - slice.RgbShift);
                Canvas.SetTop(cyanImg, displayY);
                GlitchCanvas.Children.Add(cyanImg);
            }

            var img = new Image
            {
                Source = cropped,
                Width = renderWidth,
                Height = displayH,
                Stretch = Stretch.Fill,
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            Canvas.SetLeft(img, offsetLeft + slice.XOffset);
            Canvas.SetTop(img, displayY);
            GlitchCanvas.Children.Add(img);
        }
    }

    // ================================================================
    //  Static burst — brief flash of TV static over the image
    //  - Every 5-8s, fills a bitmap with random noise for 30-80ms
    //  - Same dimensions/stretch as splash so it stays inside the image
    // ================================================================

    private void StartStaticBurst()
    {
        if (_splashBitmap == null) return;

        // Use a lower-res bitmap for chunky static look (1/4 resolution)
        int w = _splashBitmap.PixelWidth / 4;
        int h = _splashBitmap.PixelHeight / 4;
        _staticBurstBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        StaticBurstImage.Source = _staticBurstBitmap;

        ScheduleNextStaticBurst();
    }

    private void ScheduleNextStaticBurst()
    {
        if (!_animating) return;
        double delay = 5.0 + _rng.NextDouble() * 3.0; // 5-8s
        if (_staticBurstScheduleTimer == null)
        {
            _staticBurstScheduleTimer = new DispatcherTimer();
            _staticBurstScheduleTimer.Tick += OnStaticBurstTrigger;
        }
        _staticBurstScheduleTimer.Interval = TimeSpan.FromSeconds(delay);
        _staticBurstScheduleTimer.Start();
    }

    private void OnStaticBurstTrigger(object? sender, EventArgs e)
    {
        _staticBurstScheduleTimer?.Stop();

        if (_staticBurstBitmap == null)
        {
            ScheduleNextStaticBurst();
            return;
        }

        // Animate for 120-800ms, regenerating noise every 60ms like a TV
        _staticBurstFramesLeft = _rng.Next(2, 14); // 2-13 frames at 60ms = 120-780ms

        if (_staticBurstAnimTimer == null)
        {
            _staticBurstAnimTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(60)
            };
            _staticBurstAnimTimer.Tick += OnStaticBurstFrame;
        }
        _staticBurstAnimTimer.Start();

        // Draw the first frame immediately
        DrawStaticNoise();
    }

    private void OnStaticBurstFrame(object? sender, EventArgs e)
    {
        _staticBurstFramesLeft--;

        if (_staticBurstFramesLeft <= 0)
        {
            _staticBurstAnimTimer?.Stop();

            // Clear to transparent (reuse noise buffer)
            if (_staticBurstBitmap != null && _staticNoiseBuffer != null)
            {
                int w = _staticBurstBitmap.PixelWidth;
                int h = _staticBurstBitmap.PixelHeight;
                Array.Clear(_staticNoiseBuffer, 0, _staticNoiseBuffer.Length);
                _staticBurstBitmap.WritePixels(new Int32Rect(0, 0, w, h), _staticNoiseBuffer, w * 4, 0);
            }

            ScheduleNextStaticBurst();
            return;
        }

        DrawStaticNoise();
    }

    private void DrawStaticNoise()
    {
        if (_staticBurstBitmap == null) return;

        int w = _staticBurstBitmap.PixelWidth;
        int h = _staticBurstBitmap.PixelHeight;
        int stride = w * 4;
        int bufSize = stride * h;

        // Reuse buffer across frames
        if (_staticNoiseBuffer == null || _staticNoiseBuffer.Length != bufSize)
            _staticNoiseBuffer = new byte[bufSize];

        Array.Clear(_staticNoiseBuffer, 0, bufSize);

        for (int i = 0; i < bufSize; i += 4)
        {
            if (_rng.NextDouble() < 0.18)
            {
                byte brightness = (byte)_rng.Next(120, 255);
                _staticNoiseBuffer[i] = brightness;       // B
                _staticNoiseBuffer[i + 1] = brightness;   // G
                _staticNoiseBuffer[i + 2] = brightness;   // R
                _staticNoiseBuffer[i + 3] = (byte)_rng.Next(25, 70); // A
            }
        }

        _staticBurstBitmap.WritePixels(new Int32Rect(0, 0, w, h), _staticNoiseBuffer, stride, 0);
    }

    // ================================================================
    //  Single CRT scanline sweep (drawn into a bitmap matching the
    //  splash image dimensions — cannot exist outside the image)
    // ================================================================

    private void StartScanlineSweep()
    {
        if (_splashBitmap == null) return;

        int w = _splashBitmap.PixelWidth;
        int h = _splashBitmap.PixelHeight;

        _scanlineBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        ScanlineImage.Source = _scanlineBitmap;

        _scanlineRow = 0;
        _prevScanlineRow = -1;

        _scanlineTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _scanlineTimer.Tick += OnScanlineTick;
        _scanlineTimer.Start();
    }

    private void OnScanlineTick(object? sender, EventArgs e)
    {
        if (_scanlineBitmap == null) return;

        int w = _scanlineBitmap.PixelWidth;
        int h = _scanlineBitmap.PixelHeight;
        int stride = w * 4;
        const int lineH = 2;
        int bufSize = stride * lineH;

        // Allocate reusable buffers once
        if (_scanlineClearBuffer == null || _scanlineClearBuffer.Length != bufSize)
            _scanlineClearBuffer = new byte[bufSize];

        if (_scanlineDrawBuffer == null || _scanlineDrawBuffer.Length != bufSize)
        {
            _scanlineDrawBuffer = new byte[bufSize];
            // Pre-fill the draw buffer with the scanline color (never changes)
            for (int i = 0; i < _scanlineDrawBuffer.Length; i += 4)
            {
                _scanlineDrawBuffer[i] = 0x66;       // B
                _scanlineDrawBuffer[i + 1] = 0xEE;   // G
                _scanlineDrawBuffer[i + 2] = 0x66;   // R
                _scanlineDrawBuffer[i + 3] = 0x30;   // A (~19%)
            }
        }

        // Clear previous line
        if (_prevScanlineRow >= 0 && _prevScanlineRow < h)
        {
            int clearH = Math.Min(lineH, h - _prevScanlineRow);
            _scanlineBitmap.WritePixels(new Int32Rect(0, _prevScanlineRow, w, clearH), _scanlineClearBuffer, stride, 0);
        }

        // Advance (~8 seconds to traverse full image)
        double speed = h / 240.0; // source pixels per frame at ~30fps
        _scanlineRow = (_scanlineRow + Math.Max(1, (int)speed)) % h;

        // Draw new line
        int drawH = Math.Min(lineH, h - _scanlineRow);
        if (drawH > 0)
        {
            _scanlineBitmap.WritePixels(new Int32Rect(0, _scanlineRow, w, drawH), _scanlineDrawBuffer, stride, 0);
        }

        _prevScanlineRow = _scanlineRow;
    }
}
