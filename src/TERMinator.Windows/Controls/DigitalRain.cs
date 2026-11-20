using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TERMinator.Windows.Controls;

/// <summary>
/// Falling columns of half-width katakana and digits, fading toward the top of each column. Shared by the Konami
/// easter egg and the screensaver. Call <see cref="Start"/> once the canvas has its size, <see cref="Stop"/> when done.
/// </summary>
public sealed class DigitalRain : Canvas
{
    private const string Glyphs = "ｱｲｳｴｵｶｷｸｹｺｻｼｽｾｿﾀﾁﾂﾃﾄﾅﾆﾇﾈﾉﾊﾋﾌﾍﾎﾏﾐﾑﾒﾓﾔﾕﾖﾗﾘﾙﾚﾛﾜﾝ0123456789";
    private const double ColumnWidth = 16;
    private const double RainLineHeight = 17;
    private static readonly Color Green = Color.FromRgb(0x33, 0xFF, 0x33);

    private readonly List<char[]> _columns = [];
    private readonly List<TextBlock> _columnBlocks = [];
    private readonly Random _rng = new();
    private DispatcherTimer? _mutateTimer;

    public DigitalRain()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    public void Start()
    {
        if (_mutateTimer != null)
            return;

        double width = Math.Max(1, ActualWidth);
        double height = Math.Max(1, ActualHeight);
        int rows = (int)(height / RainLineHeight) + 8;
        int count = (int)Math.Ceiling(width / ColumnWidth);

        for (int i = 0; i < count; i++)
        {
            var chars = new char[rows];
            for (int r = 0; r < rows; r++)
                chars[r] = RandomGlyph();

            var transform = new TranslateTransform();
            var column = new TextBlock
            {
                Text = string.Join("\n", chars),
                FontFamily = new FontFamily("Consolas, MS Gothic"),
                FontSize = 14,
                LineHeight = RainLineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = new SolidColorBrush(Green),
                // Fade the tail: transparent at the top of the column, bright at its leading edge
                OpacityMask = new LinearGradientBrush(Colors.Transparent, Colors.White, 90),
                RenderTransform = transform,
                // Rendered once (text + fade mask) and slid on the GPU; only re-rendered when a glyph changes
                CacheMode = new BitmapCache()
            };
            TextOptions.SetTextHintingMode(column, TextHintingMode.Animated); // glyphs aren't pixel-snapped while falling
            SetLeft(column, i * ColumnWidth);
            Children.Add(column);
            _columns.Add(chars);
            _columnBlocks.Add(column);

            var fall = new DoubleAnimation(-rows * RainLineHeight, height, TimeSpan.FromSeconds(2.5 + _rng.NextDouble() * 4))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = TimeSpan.FromSeconds(_rng.NextDouble() * 1.5)
            };
            transform.BeginAnimation(TranslateTransform.YProperty, fall);
        }

        // Keep the glyphs churning
        _mutateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(90) };
        _mutateTimer.Tick += (_, _) =>
        {
            if (_columns.Count == 0)
                return;
            for (int n = 0; n < Math.Max(1, _columns.Count / 4); n++)
            {
                int c = _rng.Next(_columns.Count);
                var chars = _columns[c];
                chars[_rng.Next(chars.Length)] = RandomGlyph();
                _columnBlocks[c].Text = string.Join("\n", chars);
            }
        };
        _mutateTimer.Start();
    }

    public void Stop() => _mutateTimer?.Stop();

    /// <summary>
    /// One still frame of the rain as a bitmap, for a background that shouldn't cost anything per frame (the
    /// screensaver). Columns get random lengths and positions, each fading toward its top like the animated version.
    /// </summary>
    public static BitmapSource RenderStill(double width, double height, double pixelsPerDip)
    {
        var rng = new Random();
        var typeface = new Typeface(new FontFamily("Consolas, MS Gothic"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var green = new SolidColorBrush(Green);
        green.Freeze();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            int columns = (int)Math.Ceiling(width / ColumnWidth);
            int maxLength = (int)(height / RainLineHeight) + 4;
            for (int i = 0; i < columns; i++)
            {
                int length = rng.Next(6, Math.Max(7, maxLength));
                double top = rng.NextDouble() * (height + length * RainLineHeight * 0.5) - length * RainLineHeight;
                var text = new FormattedText(
                    new string(Enumerable.Range(0, length).SelectMany(_ => new[] { Glyphs[rng.Next(Glyphs.Length)], '\n' }).ToArray()),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 14, green, pixelsPerDip)
                {
                    LineHeight = RainLineHeight
                };
                // Drawn a screen above and below too, so the bitmap tiles vertically without a seam when scrolled
                foreach (double shift in new[] { -height, 0, height })
                {
                    dc.PushOpacityMask(new LinearGradientBrush(Colors.Transparent, Colors.White, 90));
                    dc.DrawText(text, new Point(i * ColumnWidth, top + shift));
                    dc.Pop();
                }
            }
        }

        var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(width * pixelsPerDip)),
                                            Math.Max(1, (int)Math.Ceiling(height * pixelsPerDip)),
                                            96 * pixelsPerDip, 96 * pixelsPerDip, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private char RandomGlyph() => Glyphs[_rng.Next(Glyphs.Length)];
}
