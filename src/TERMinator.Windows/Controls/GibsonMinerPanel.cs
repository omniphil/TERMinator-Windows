using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TERMinator.Windows.Controls;

/// <summary>
/// Screensaver prop: a (completely fake) GibsonCoin miner console that looks busy: a jittery hash rate, a share
/// progress bar, scrolling nonce / share log lines, GPU stats, a creeping balance and the occasional "BLOCK FOUND"
/// with a flashing border. The host calls <see cref="Tick"/> every frame; the text only changes once a second, like a
/// real miner's console, so the panel isn't re-laid-out every frame.
/// </summary>
public sealed class GibsonMinerPanel : Border
{
    private const int LogLines = 5;
    private const double LogLineHeight = 13;
    private const double BlockReward = 6.25;
    private const double TextUpdateInterval = 1.0; // seconds

    private static readonly Color Gold = Color.FromRgb(0xFF, 0xD7, 0x00);
    private static readonly Brush GoldBrush = Frozen(Gold);
    private static readonly Brush GreenBrush = Frozen(Color.FromRgb(0x55, 0xDD, 0x55));
    private static readonly Brush SuccessBrush = Frozen(Color.FromRgb(0x33, 0xFF, 0x33));
    private static readonly Brush ErrorBrush = Frozen(Color.FromRgb(0xFF, 0x55, 0x55));
    private static readonly Brush DimBrush = Frozen(Color.FromRgb(0x7A, 0x7A, 0x8C));
    private static readonly Brush AmberBrush = Frozen(Color.FromRgb(0xFF, 0xAA, 0x00));
    private static readonly FontFamily ConsoleFont = new("Consolas");

    private readonly ScaleTransform _progressScale = new(0, 1); // the fill is scaled, not resized: no layout pass
    private readonly TextBlock _hashrate;
    private readonly TextBlock _hardware;
    private readonly TextBlock _balance;
    private readonly StackPanel _log;
    private readonly SolidColorBrush _borderBrush = new(Gold);
    private readonly Random _rng = new();

    private double _nextTextUpdate;
    private double _progress;
    private double _balanceValue;
    private double _nextBlockTime;
    private double _flashUntil;
    private long _blockHeight;
    private int _accepted;
    private int _submitted;
    private bool _borderWhite;

    public GibsonMinerPanel()
    {
        Width = 310;
        Background = Frozen(Color.FromArgb(0xEE, 0x06, 0x06, 0x10));
        BorderBrush = _borderBrush;
        BorderThickness = new Thickness(1.5);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(12, 10, 12, 10);
        IsHitTestVisible = false;

        _balanceValue = 12.48213377 + _rng.NextDouble() * 3;
        _blockHeight = 482113 + _rng.Next(5000);
        _nextBlockTime = 6 + _rng.NextDouble() * 6;

        var stack = new StackPanel();

        // Header: coin and title
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var coin = new Grid
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(0, 0, 8, 0)
        };
        coin.Children.Add(new Ellipse
        {
            Fill = new RadialGradientBrush(Color.FromRgb(0xFF, 0xF3, 0xA0), Color.FromRgb(0xC8, 0x92, 0x00))
            {
                GradientOrigin = new Point(0.35, 0.3)
            },
            Stroke = Frozen(Color.FromRgb(0x8A, 0x62, 0x00)),
            StrokeThickness = 1.5
        });
        coin.Children.Add(new TextBlock
        {
            Text = "G",
            FontFamily = ConsoleFont,
            FontWeight = FontWeights.Bold,
            FontSize = 14,
            Foreground = Frozen(Color.FromRgb(0x6A, 0x48, 0x00)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(coin, Dock.Left);
        header.Children.Add(coin);

        var title = Line("GIBSONCOIN MINER", 14, GoldBrush, bold: true);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        stack.Children.Add(header);

        stack.Children.Add(Line("rig GIBSON-01  pool stratum+tcp://gibson.pool:1337", 10, DimBrush));

        _hashrate = Line("", 13, GreenBrush, bold: true);
        _hashrate.Margin = new Thickness(0, 6, 0, 4);
        stack.Children.Add(_hashrate);

        // Share progress bar
        var progressFill = new Rectangle
        {
            Fill = new LinearGradientBrush(Color.FromRgb(0x55, 0xFF, 0xFF), Color.FromRgb(0x22, 0x88, 0xFF), 0),
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = _progressScale
        };
        var progressBar = new Border
        {
            Height = 8,
            BorderBrush = Frozen(Color.FromRgb(0x2A, 0x2A, 0x4A)),
            BorderThickness = new Thickness(1),
            Background = Frozen(Color.FromRgb(0x10, 0x10, 0x20)),
            Child = progressFill
        };
        stack.Children.Add(progressBar);

        _log = new StackPanel { Height = LogLines * LogLineHeight, Margin = new Thickness(0, 6, 0, 6), ClipToBounds = true };
        stack.Children.Add(_log);

        _hardware = Line("", 10, AmberBrush);
        stack.Children.Add(_hardware);

        _balance = Line("", 13, GoldBrush, bold: true);
        _balance.Margin = new Thickness(0, 4, 0, 0);
        stack.Children.Add(_balance);

        Child = stack;
        AddLog("connecting to pool... authorized", SuccessBrush);
    }

    /// <summary>Advances the fake mining. <paramref name="t"/> is seconds since the screensaver started.</summary>
    public void Tick(double t, double dt)
    {
        // Share progress fills up; each full bar submits a share (the odd one gets rejected)
        _progress += dt * (0.35 + _rng.NextDouble() * 0.3);
        if (_progress >= 1)
        {
            _progress = 0;
            _submitted++;
            bool accepted = _rng.NextDouble() > 0.08;
            if (accepted)
                _accepted++;
            AddLog(accepted ? $"✔ share accepted ({_accepted}/{_submitted})" : $"✘ share rejected ({_accepted}/{_submitted})",
                   accepted ? SuccessBrush : ErrorBrush);
        }
        _progressScale.ScaleX = _progress;

        _balanceValue += dt * 0.00042;

        // Now and then: a block!
        if (t >= _nextBlockTime)
        {
            _blockHeight++;
            _balanceValue += BlockReward;
            AddLog(FormattableString.Invariant($"*** BLOCK #{_blockHeight:N0} FOUND! +{BlockReward} GBC ***"), GoldBrush);
            _flashUntil = t + 0.7;
            _nextBlockTime = t + 12 + _rng.NextDouble() * 8;
        }
        bool white = t < _flashUntil && (int)(t * 12) % 2 == 0;
        if (white != _borderWhite)
        {
            _borderWhite = white;
            _borderBrush.Color = white ? Colors.White : Gold;
        }

        // The stats refresh once a second
        if (t < _nextTextUpdate)
            return;
        _nextTextUpdate = t + TextUpdateInterval;

        double rate = 1337 + Math.Sin(t * 0.7) * 120 + _rng.NextDouble() * 40;
        _hashrate.Text = FormattableString.Invariant($"HASH  {rate:N2} GH/s");
        _hardware.Text = $"GPU0 {84 + _rng.Next(5)}°C  FAN 100%  PWR {410 + _rng.Next(25)}W";
        _balance.Text = FormattableString.Invariant($"BALANCE  {_balanceValue:F8} GBC");
        if (_rng.NextDouble() < 0.8)
            AddLog($"nonce 0x{_rng.Next():X8}  hash 0000{RandomHex(12)}", DimBrush);
    }

    private void AddLog(string text, Brush brush)
    {
        var line = Line(text, 10, brush);
        line.Height = LogLineHeight;
        line.TextTrimming = TextTrimming.CharacterEllipsis;
        _log.Children.Add(line);
        while (_log.Children.Count > LogLines)
            _log.Children.RemoveAt(0);
    }

    private string RandomHex(int length)
    {
        const string hex = "0123456789abcdef";
        var chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = hex[_rng.Next(hex.Length)];
        return new string(chars);
    }

    private static TextBlock Line(string text, double size, Brush brush, bool bold = false) => new()
    {
        Text = text,
        FontFamily = ConsoleFont,
        FontSize = size,
        FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
        Foreground = brush
    };

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
