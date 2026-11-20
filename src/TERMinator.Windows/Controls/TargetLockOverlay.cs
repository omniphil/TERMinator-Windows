using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace TERMinator.Windows.Controls;

/// <summary>
/// HUD "target lock" laid over a Quick Connect snapshot. When the pointer enters the tile, corner brackets snap in
/// around the image and the connection target decrypts across a caption strip. It is hit-test invisible, so clicks
/// still reach the tile button underneath.
/// </summary>
public sealed class TargetLockOverlay : Grid
{
    public static readonly DependencyProperty TargetProperty =
        DependencyProperty.Register(nameof(Target), typeof(string), typeof(TargetLockOverlay),
            new PropertyMetadata(string.Empty));

    /// <summary>Caption text, e.g. "TELNET // absinthebbs.net:1940". Nothing is shown while it's empty.</summary>
    public string Target
    {
        get => (string)GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    private static readonly Color HudGreen = Color.FromRgb(0x33, 0xFF, 0x33);

    private readonly ScaleTransform _snap = new(1, 1);
    private readonly TextBlock _caption;
    private ButtonBase? _host;

    public TargetLockOverlay()
    {
        IsHitTestVisible = false;
        Opacity = 0;

        _caption = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10,
            Foreground = new SolidColorBrush(HudGreen),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(3, 0, 3, 3),
            Padding = new Thickness(6, 2, 6, 2),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x00, 0x00, 0x00)),
            Child = _caption
        });

        // Brackets go on top of the caption strip
        var brackets = new Grid
        {
            RenderTransform = _snap,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Effect = new DropShadowEffect { Color = HudGreen, ShadowDepth = 0, BlurRadius = 6, Opacity = 0.9 }
        };
        brackets.Children.Add(Corner("M0,14 L0,0 L14,0", HorizontalAlignment.Left, VerticalAlignment.Top));
        brackets.Children.Add(Corner("M0,0 L14,0 L14,14", HorizontalAlignment.Right, VerticalAlignment.Top));
        brackets.Children.Add(Corner("M0,0 L0,14 L14,14", HorizontalAlignment.Left, VerticalAlignment.Bottom));
        brackets.Children.Add(Corner("M14,0 L14,14 L0,14", HorizontalAlignment.Right, VerticalAlignment.Bottom));
        Children.Add(brackets);

        Loaded += (_, _) => HookHost();
    }

    private static Path Corner(string data, HorizontalAlignment horizontal, VerticalAlignment vertical) => new()
    {
        Data = Geometry.Parse(data),
        Stroke = new SolidColorBrush(HudGreen),
        StrokeThickness = 2,
        Width = 14,
        Height = 14,
        HorizontalAlignment = horizontal,
        VerticalAlignment = vertical,
        Margin = new Thickness(3)
    };

    /// <summary>Finds the enclosing tile button once; the home view is reused, so Loaded fires repeatedly.</summary>
    private void HookHost()
    {
        if (_host != null)
            return;

        for (var parent = VisualTreeHelper.GetParent(this); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ButtonBase button)
            {
                _host = button;
                break;
            }
        }
        if (_host == null)
            return;

        _host.MouseEnter += (_, _) => Lock();
        _host.MouseLeave += (_, _) => Release();
    }

    private void Lock()
    {
        if (string.IsNullOrEmpty(Target))
            return;

        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(110)));

        var snap = new DoubleAnimation(1.22, 1, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _snap.BeginAnimation(ScaleTransform.ScaleXProperty, snap);
        _snap.BeginAnimation(ScaleTransform.ScaleYProperty, snap);

        DecryptText.Play(_caption, Target, TimeSpan.FromMilliseconds(420));
    }

    private void Release() =>
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)));
}
