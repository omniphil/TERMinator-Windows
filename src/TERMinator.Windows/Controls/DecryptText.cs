using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace TERMinator.Windows.Controls;

/// <summary>
/// "Decrypt" text effect: the characters churn through random glyphs and lock in left to right.
///
/// Set <c>DecryptText.Text</c> instead of <c>TextBlock.Text</c> (bindings welcome). The effect plays whenever the
/// value changes and each time the TextBlock is loaded, so it replays every time the home screen comes back. With
/// <c>DecryptText.ReplayOnHover</c> it also replays when the pointer enters the nearest enclosing button.
/// </summary>
public static class DecryptText
{
    private const string Glyphs = "!<>-_\\/[]{}=+*^?#%&$@01";
    private static readonly Random Rng = new();

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(DecryptText),
            new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject d) => (string?)d.GetValue(TextProperty);
    public static void SetText(DependencyObject d, string? value) => d.SetValue(TextProperty, value);

    public static readonly DependencyProperty ReplayOnHoverProperty =
        DependencyProperty.RegisterAttached("ReplayOnHover", typeof(bool), typeof(DecryptText),
            new PropertyMetadata(false));

    public static bool GetReplayOnHover(DependencyObject d) => (bool)d.GetValue(ReplayOnHoverProperty);
    public static void SetReplayOnHover(DependencyObject d, bool value) => d.SetValue(ReplayOnHoverProperty, value);

    // Per-TextBlock state: the running animation, and the one-time Loaded / hover hooks
    private static readonly DependencyProperty TimerProperty =
        DependencyProperty.RegisterAttached("Timer", typeof(DispatcherTimer), typeof(DecryptText));
    private static readonly DependencyProperty HookedProperty =
        DependencyProperty.RegisterAttached("Hooked", typeof(bool), typeof(DecryptText));
    private static readonly DependencyProperty HoverHostProperty =
        DependencyProperty.RegisterAttached("HoverHost", typeof(ButtonBase), typeof(DecryptText));

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb)
            return;

        if (!(bool)tb.GetValue(HookedProperty))
        {
            tb.SetValue(HookedProperty, true);
            tb.Loaded += OnLoaded;
            tb.Unloaded += (_, _) => Stop(tb, snapToFinal: true);
        }

        var text = e.NewValue as string ?? string.Empty;
        if (tb.IsLoaded)
            Play(tb, text);
        else
            tb.Text = text;
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        var tb = (TextBlock)sender;
        Play(tb, GetText(tb) ?? string.Empty);

        // Hook the hover replay once, even though the view (and this Loaded) comes and goes
        if (GetReplayOnHover(tb) && tb.GetValue(HoverHostProperty) == null && FindAncestor<ButtonBase>(tb) is { } host)
        {
            tb.SetValue(HoverHostProperty, host);
            host.MouseEnter += (_, _) => Play(tb, GetText(tb) ?? string.Empty);
        }
    }

    /// <summary>Plays the effect on <paramref name="tb"/>, ending on <paramref name="finalText"/>.</summary>
    public static void Play(TextBlock tb, string finalText, TimeSpan? duration = null)
    {
        Stop(tb, snapToFinal: false);
        if (finalText.Length == 0)
        {
            tb.Text = finalText;
            return;
        }

        var total = duration ?? TimeSpan.FromMilliseconds(Math.Clamp(220 + finalText.Length * 14, 250, 700));
        var started = DateTime.UtcNow;
        var buffer = new char[finalText.Length];

        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            double progress = (DateTime.UtcNow - started).TotalMilliseconds / total.TotalMilliseconds;
            if (progress >= 1)
            {
                Stop(tb, snapToFinal: false);
                tb.Text = finalText;
                return;
            }

            int locked = (int)(progress * finalText.Length);
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = i < locked || char.IsWhiteSpace(finalText[i])
                    ? finalText[i]
                    : Glyphs[Rng.Next(Glyphs.Length)];
            tb.Text = new string(buffer);
        };
        tb.SetValue(TimerProperty, timer);
        timer.Start();
    }

    private static void Stop(TextBlock tb, bool snapToFinal)
    {
        if (tb.GetValue(TimerProperty) is DispatcherTimer timer)
        {
            timer.Stop();
            tb.ClearValue(TimerProperty);
        }
        if (snapToFinal && GetText(tb) is { } final)
            tb.Text = final;
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        for (var parent = VisualTreeHelper.GetParent(start); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is T match)
                return match;
        }
        return null;
    }
}
