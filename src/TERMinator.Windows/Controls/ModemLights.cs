using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace TERMinator.Windows.Controls;

/// <summary>
/// The front panel of an external modem, in the US Robotics Sportster order: HS AA CD OH RD SD TR MR, a red LED over
/// each label. TerminalView drives it from the connection: RD and SD flicker on real received and sent bytes, CD and OH
/// light while connected, HS while the line runs at 9600 bps or faster.
/// </summary>
public sealed class ModemLights : StackPanel
{
    public static readonly string[] Labels = ["HS", "AA", "CD", "OH", "RD", "SD", "TR", "MR"];

    private static readonly Brush LitBrush = Frozen(Color.FromRgb(0xFF, 0x3B, 0x2F));
    private static readonly Brush DarkBrush = Frozen(Color.FromRgb(0x3A, 0x12, 0x12));
    private static readonly Brush LabelBrush = Frozen(Color.FromRgb(0x77, 0x77, 0x99));
    private static readonly FontFamily LabelFont = new("Consolas");
    private static readonly DropShadowEffect Glow = CreateGlow();

    private readonly Ellipse[] _leds = new Ellipse[Labels.Length];
    private readonly bool[] _lit = new bool[Labels.Length];

    public ModemLights()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        ToolTip = "HS high speed · AA auto answer · CD carrier detect · OH off hook · " +
                  "RD receive data · SD send data · TR terminal ready · MR modem ready";

        for (int i = 0; i < Labels.Length; i++)
        {
            var led = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = DarkBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 1)
            };
            var label = new TextBlock
            {
                Text = Labels[i],
                FontFamily = LabelFont,
                FontSize = 9,
                Foreground = LabelBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var cell = new StackPanel { Margin = new Thickness(i == 0 ? 0 : 5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            cell.Children.Add(led);
            cell.Children.Add(label);
            Children.Add(cell);
            _leds[i] = led;
        }
    }

    public void Set(bool hs, bool aa, bool cd, bool oh, bool rd, bool sd, bool tr, bool mr)
    {
        Light(0, hs);
        Light(1, aa);
        Light(2, cd);
        Light(3, oh);
        Light(4, rd);
        Light(5, sd);
        Light(6, tr);
        Light(7, mr);
    }

    public void AllOff() => Set(false, false, false, false, false, false, false, false);

    private void Light(int index, bool on)
    {
        if (_lit[index] == on)
            return;
        _lit[index] = on;
        _leds[index].Fill = on ? LitBrush : DarkBrush;
        _leds[index].Effect = on ? Glow : null;
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static DropShadowEffect CreateGlow()
    {
        var glow = new DropShadowEffect
        {
            Color = Color.FromRgb(0xFF, 0x30, 0x20),
            BlurRadius = 8,
            ShadowDepth = 0,
            Opacity = 0.9
        };
        glow.Freeze();
        return glow;
    }
}
