using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TERMinator.Windows.Views;

public partial class HomeView : UserControl
{
    private Storyboard? _marqueeStoryboard;
    private readonly Random _rng = new();

    // Original marquee text (immutable reference for case-flip)
    private const string OriginalMarqueeText =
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

    // --- Splash glitch state ---
    private DispatcherTimer? _splashGlitchScheduleTimer;
    private BitmapSource? _splashBitmap;

    // --- Static burst state ---
    private DispatcherTimer? _staticBurstScheduleTimer;
    private DispatcherTimer? _staticBurstAnimTimer;
    private WriteableBitmap? _staticBurstBitmap;
    private int _staticBurstFramesLeft;

    // --- Scanline sweep state ---
    private DispatcherTimer? _scanlineTimer;
    private WriteableBitmap? _scanlineBitmap;
    private int _scanlineRow;
    private int _prevScanlineRow = -1;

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
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        StartMarquee();
        StartMarqueeGlitch();
        StartSplashGlitch();
        StartStaticBurst();
        StartScanlineSweep();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _marqueeStoryboard?.Stop();
        _marqueeJitterTimer?.Stop();
        _marqueeCaseFlipTimer?.Stop();
        _marqueeGlitchScheduleTimer?.Stop();
        _splashGlitchScheduleTimer?.Stop();
        _staticBurstScheduleTimer?.Stop();
        _staticBurstAnimTimer?.Stop();
        _scanlineTimer?.Stop();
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
        var chars = OriginalMarqueeText.ToCharArray();

        // Expire old flips
        var expired = new List<int>();
        foreach (var kvp in _activeCaseFlips)
        {
            if (kvp.Value <= now) expired.Add(kvp.Key);
        }
        foreach (var key in expired) _activeCaseFlips.Remove(key);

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
        double delay = 1.5 + _rng.NextDouble() * 2.5;
        _marqueeGlitchScheduleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(delay)
        };
        _marqueeGlitchScheduleTimer.Tick += OnMarqueeGlitchTrigger;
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
        double delay = 2.0 + _rng.NextDouble() * 3.0;
        _splashGlitchScheduleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(delay)
        };
        _splashGlitchScheduleTimer.Tick += OnSplashGlitchTrigger;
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
        double delay = 5.0 + _rng.NextDouble() * 3.0; // 5-8s
        _staticBurstScheduleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(delay)
        };
        _staticBurstScheduleTimer.Tick += OnStaticBurstTrigger;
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

        _staticBurstAnimTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _staticBurstAnimTimer.Tick += OnStaticBurstFrame;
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
            _staticBurstAnimTimer = null;

            // Clear to transparent
            if (_staticBurstBitmap != null)
            {
                int w = _staticBurstBitmap.PixelWidth;
                int h = _staticBurstBitmap.PixelHeight;
                var clear = new byte[w * 4 * h];
                _staticBurstBitmap.WritePixels(new Int32Rect(0, 0, w, h), clear, w * 4, 0);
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
        var pixels = new byte[stride * h];

        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (_rng.NextDouble() < 0.18)
            {
                byte brightness = (byte)_rng.Next(120, 255);
                pixels[i] = brightness;       // B
                pixels[i + 1] = brightness;   // G
                pixels[i + 2] = brightness;   // R
                pixels[i + 3] = (byte)_rng.Next(25, 70); // A
            }
        }

        _staticBurstBitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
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

        // Clear previous line
        if (_prevScanlineRow >= 0 && _prevScanlineRow < h)
        {
            int clearH = Math.Min(lineH, h - _prevScanlineRow);
            var clear = new byte[stride * clearH];
            _scanlineBitmap.WritePixels(new Int32Rect(0, _prevScanlineRow, w, clearH), clear, stride, 0);
        }

        // Advance (~8 seconds to traverse full image)
        double speed = h / 240.0; // source pixels per frame at ~30fps
        _scanlineRow = (_scanlineRow + Math.Max(1, (int)speed)) % h;

        // Draw new line
        int drawH = Math.Min(lineH, h - _scanlineRow);
        if (drawH > 0)
        {
            var line = new byte[stride * drawH];
            for (int i = 0; i < line.Length; i += 4)
            {
                line[i] = 0x66;       // B
                line[i + 1] = 0xEE;   // G
                line[i + 2] = 0x66;   // R
                line[i + 3] = 0x30;   // A (~19%)
            }
            _scanlineBitmap.WritePixels(new Int32Rect(0, _scanlineRow, w, drawH), line, stride, 0);
        }

        _prevScanlineRow = _scanlineRow;
    }
}
