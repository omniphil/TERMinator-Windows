using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace TERMinator.Windows.Controls;

/// <summary>
/// Konami-code easter egg: full-window digital rain with a decrypting "GOD MODE ACTIVATED". It dismisses itself after a
/// few seconds, or on any key (forwarded by the host through <see cref="Dismiss"/>) or click, and raises
/// <see cref="Finished"/> once faded out so the host can remove it.
/// </summary>
public sealed class MatrixRainOverlay : Grid
{
    public event EventHandler? Finished;

    private static readonly Color Green = Color.FromRgb(0x33, 0xFF, 0x33);

    private readonly DigitalRain _rain = new();
    private readonly TextBlock _banner;
    private DispatcherTimer? _autoCloseTimer;
    private bool _started, _closing;

    public MatrixRainOverlay()
    {
        Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x00, 0x00, 0x00));
        ClipToBounds = true;
        Children.Add(_rain);

        _banner = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 42,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Green),
            Effect = new DropShadowEffect { Color = Green, ShadowDepth = 0, BlurRadius = 24, Opacity = 1 }
        };
        Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x00, 0x00, 0x00)),
            BorderBrush = new SolidColorBrush(Green),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(36, 18, 36, 18),
            Child = _banner
        });

        Loaded += (_, _) => Start();
        MouseDown += (_, e) =>
        {
            Dismiss();
            e.Handled = true;
        };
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

        _rain.Start();
        DecryptText.Play(_banner, "GOD MODE ACTIVATED", TimeSpan.FromMilliseconds(1100));

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6.5) };
        _autoCloseTimer.Tick += (_, _) => Dismiss();
        _autoCloseTimer.Start();
    }

    /// <summary>Fades the overlay out, then raises <see cref="Finished"/>.</summary>
    public void Dismiss()
    {
        if (_closing)
            return;
        _closing = true;
        _autoCloseTimer?.Stop();

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(400));
        fade.Completed += (_, _) =>
        {
            _rain.Stop();
            Finished?.Invoke(this, EventArgs.Empty);
        };
        BeginAnimation(OpacityProperty, fade);
    }
}
