using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace TERMinator.Windows.Effects;

/// <summary>
/// Old-tube power effects on the window's content.
/// Power on (~0.92 s): a small glowing dot appears in the middle, stretches into a bright horizontal line, and the line
/// opens up into the picture. Power off (~0.69 s): the picture collapses to that line, the line squeezes down into the
/// glowing dot, and the dot lingers and fades away.
/// The content is animated with a render transform only (layout never changes); the line and dot live in
/// <c>lineHost</c>, a hit-test invisible layer above everything.
/// </summary>
public static class CrtPower
{
    private const double LineScaleY = 0.004;
    private const double DotSize = 9;

    private static readonly TimeSpan DotDuration = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan SpreadDuration = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(360);
    private static readonly TimeSpan CollapseDuration = TimeSpan.FromMilliseconds(170);
    private static readonly TimeSpan SqueezeDuration = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan DotLingerDuration = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan DotFadeDuration = TimeSpan.FromMilliseconds(260);

    /// <summary>How long <see cref="PowerOn"/> takes, e.g. to start something once the picture is fully open.</summary>
    public static TimeSpan PowerOnDuration => DotDuration + SpreadDuration + OpenDuration;

    private sealed record Parts(ScaleTransform Scale, Rectangle Line, ScaleTransform LineScale, Ellipse Dot, ScaleTransform DotScale);

    public static void PowerOn(FrameworkElement content, Panel lineHost)
    {
        var parts = Prepare(content, lineHost, contentScaleX: 0, contentScaleY: LineScaleY, lineScaleX: 0);
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        TimeSpan spreadStart = DotDuration;
        TimeSpan openStart = DotDuration + SpreadDuration;

        // A glowing dot pops up in the middle of the tube...
        var pop = new DoubleAnimation(0.2, 1, Ms(120)) { EasingFunction = easeOut };
        parts.DotScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        parts.DotScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        parts.Dot.BeginAnimation(UIElement.OpacityProperty,
                                 Keyframes((Ms(0), 1), (spreadStart, 1), (spreadStart + Ms(140), 0)));

        // ...stretches out into a line...
        var spread = new DoubleAnimation(0, 1, SpreadDuration) { BeginTime = spreadStart, EasingFunction = easeOut };
        parts.LineScale.BeginAnimation(ScaleTransform.ScaleXProperty, spread);
        parts.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, spread);
        parts.Line.BeginAnimation(UIElement.OpacityProperty,
                                  Keyframes((Ms(0), 0), (spreadStart, 0), (spreadStart + Ms(80), 1), (openStart, 1),
                                            (openStart + OpenDuration, 0)));

        // ...then opens up into the picture as the line fades
        var open = new DoubleAnimation(LineScaleY, 1, OpenDuration) { BeginTime = openStart, EasingFunction = easeOut };
        open.Completed += (_, _) =>
        {
            Remove(lineHost, parts);
            content.RenderTransform = Transform.Identity;
        };
        parts.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, open);
    }

    /// <summary>
    /// Completes when the dot has faded. The content is left collapsed so nothing flashes before the caller swaps the
    /// view; follow up with <see cref="PowerOn"/> (or close the window).
    /// </summary>
    public static Task PowerOffAsync(FrameworkElement content, Panel lineHost)
    {
        var done = new TaskCompletionSource();
        var parts = Prepare(content, lineHost, contentScaleX: 1, contentScaleY: 1, lineScaleX: 1);
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        TimeSpan squeezeEnd = CollapseDuration + SqueezeDuration;
        TimeSpan fadeStart = squeezeEnd + DotLingerDuration;

        // The picture collapses to a line as the line lights up...
        parts.Scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                                   new DoubleAnimation(1, LineScaleY, CollapseDuration) { EasingFunction = easeIn });
        parts.Line.BeginAnimation(UIElement.OpacityProperty,
                                  Keyframes((Ms(0), 0), (Ms(80), 0), (Ms(200), 1), (squeezeEnd - Ms(30), 1), (squeezeEnd, 0)));

        // ...the line squeezes down into a glowing dot...
        var squeeze = new DoubleAnimation(1, 0, SqueezeDuration) { BeginTime = CollapseDuration, EasingFunction = easeIn };
        parts.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, squeeze);
        parts.LineScale.BeginAnimation(ScaleTransform.ScaleXProperty, squeeze);

        // ...which lingers for a moment, then shrinks and fades away
        var dotLife = Keyframes((Ms(0), 0), (squeezeEnd - Ms(60), 0), (squeezeEnd, 1), (fadeStart, 1),
                                (fadeStart + DotFadeDuration, 0));
        dotLife.Completed += (_, _) =>
        {
            Remove(lineHost, parts);
            done.TrySetResult();
        };
        parts.Dot.BeginAnimation(UIElement.OpacityProperty, dotLife);
        var shrink = new DoubleAnimation(1, 0.3, DotFadeDuration) { BeginTime = fadeStart };
        parts.DotScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
        parts.DotScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
        return done.Task;
    }

    private static Parts Prepare(FrameworkElement content, Panel lineHost, double contentScaleX, double contentScaleY,
                                 double lineScaleX)
    {
        // An effect already running (e.g. a quick disconnect during power-on) is simply replaced
        foreach (var stale in lineHost.Children.OfType<Shape>().ToList())
            lineHost.Children.Remove(stale);

        var scale = new ScaleTransform(contentScaleX, contentScaleY);
        content.RenderTransformOrigin = new Point(0.5, 0.5);
        content.RenderTransform = scale;

        var glowColor = Color.FromRgb(0xE8, 0xFF, 0xFF);

        var lineScale = new ScaleTransform(lineScaleX, 1);
        var line = new Rectangle
        {
            Height = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(glowColor),
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = lineScale,
            Effect = new DropShadowEffect { Color = Colors.White, ShadowDepth = 0, BlurRadius = 18, Opacity = 1 }
        };

        var dotScale = new ScaleTransform(1, 1);
        var dot = new Ellipse
        {
            Width = DotSize,
            Height = DotSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(Color.FromRgb(0xF4, 0xFF, 0xFF)),
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = dotScale,
            // A wide soft halo, so it reads as a glowing point of light rather than a speck
            Effect = new DropShadowEffect { Color = glowColor, ShadowDepth = 0, BlurRadius = 28, Opacity = 1 }
        };

        lineHost.Children.Add(line);
        lineHost.Children.Add(dot);
        return new Parts(scale, line, lineScale, dot, dotScale);
    }

    private static void Remove(Panel lineHost, Parts parts)
    {
        lineHost.Children.Remove(parts.Line);
        lineHost.Children.Remove(parts.Dot);
    }

    private static DoubleAnimationUsingKeyFrames Keyframes(params (TimeSpan Time, double Value)[] frames)
    {
        var animation = new DoubleAnimationUsingKeyFrames();
        foreach (var (time, value) in frames)
            animation.KeyFrames.Add(new LinearDoubleKeyFrame(value, KeyTime.FromTimeSpan(time)));
        return animation;
    }

    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
}
