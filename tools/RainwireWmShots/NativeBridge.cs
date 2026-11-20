using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TERMinator.Windows.RainwireWm;

namespace TERMinator.Windows.Services;

/// <summary>
/// Stands in for the app's NativeBridge in this offscreen tool: the main screen's size, and a CP437 font. SyncTERM's
/// own font lives in the native DLL, so this draws an 8x16 one from Consolas, for layout checks only.
/// </summary>
public static class NativeBridge
{
    public static int ScreenCols = 120, ScreenRows = 40;

    public static int syncterm_get_screen_width() => ScreenCols;
    public static int syncterm_get_screen_height() => ScreenRows;
    public static int syncterm_send_data(byte[] data, int len) => len;

    private static byte[]? _font;

    public static int syncterm_get_font_bitmap(byte[] buffer, int bufferLen)
    {
        _font ??= DrawFont();
        if (bufferLen < _font.Length + 2)
            return -1;
        buffer[0] = 8;
        buffer[1] = 16;
        Array.Copy(_font, 0, buffer, 2, _font.Length);
        return _font.Length + 2;
    }

    private static byte[] DrawFont()
    {
        var data = new byte[256 * 16];
        var face = new Typeface("Consolas");
        for (int code = 1; code < 256; code++)
        {
            char c = Cp437.ToChar((byte)code);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, 8, 16));
                if (c is >= '─' and <= '▟')
                    DrawBox(dc, c);
                else
                {
                    var text = new FormattedText(c.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 13, Brushes.White, 1.0);
                    dc.DrawText(text, new Point((8 - text.Width) / 2, (16 - text.Height) / 2));
                }
            }
            var bmp = new RenderTargetBitmap(8, 16, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(visual);
            var px = new int[8 * 16];
            bmp.CopyPixels(px, 8 * 4, 0);
            for (int row = 0; row < 16; row++)
            {
                byte bits = 0;
                for (int col = 0; col < 8; col++)
                    if ((px[row * 8 + col] & 0xFF) > 0x70)
                        bits |= (byte)(0x80 >> col);
                data[code * 16 + row] = bits;
            }
        }
        return data;
    }

    // Box drawing and blocks drawn as lines and rectangles, so they join up as in a real CP437 font
    private static void DrawBox(DrawingContext dc, char c)
    {
        void H(double x0, double x1, double y) => dc.DrawRectangle(Brushes.White, null, new Rect(x0, y, x1 - x0, 1));
        void V(double y0, double y1, double x) => dc.DrawRectangle(Brushes.White, null, new Rect(x, y0, 1, y1 - y0));
        switch (c)
        {
            case '─': H(0, 8, 7); break;
            case '│': V(0, 16, 3); break;
            case '┌': H(3, 8, 7); V(7, 16, 3); break;
            case '┐': H(0, 4, 7); V(7, 16, 3); break;
            case '└': H(3, 8, 7); V(0, 8, 3); break;
            case '┘': H(0, 4, 7); V(0, 8, 3); break;
            case '├': V(0, 16, 3); H(3, 8, 7); break;
            case '┤': V(0, 16, 3); H(0, 4, 7); break;
            case '┬': H(0, 8, 7); V(7, 16, 3); break;
            case '┴': H(0, 8, 7); V(0, 8, 3); break;
            case '┼': H(0, 8, 7); V(0, 16, 3); break;
            case '═': H(0, 8, 6); H(0, 8, 8); break;
            case '║': V(0, 16, 2); V(0, 16, 4); break;
            case '╔': H(2, 8, 6); H(4, 8, 8); V(6, 16, 2); V(8, 16, 4); break;
            case '╗': H(0, 5, 6); H(0, 3, 8); V(6, 16, 4); V(8, 16, 2); break;
            case '╚': H(2, 8, 8); H(4, 8, 6); V(0, 9, 2); V(0, 7, 4); break;
            case '╝': H(0, 5, 8); H(0, 3, 6); V(0, 9, 4); V(0, 7, 2); break;
            case '█': dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 8, 16)); break;
            case '▀': dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 8, 8)); break;
            case '▄': dc.DrawRectangle(Brushes.White, null, new Rect(0, 8, 8, 8)); break;
            case '▌': dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 4, 16)); break;
            case '▐': dc.DrawRectangle(Brushes.White, null, new Rect(4, 0, 4, 16)); break;
            case '░':
            case '▒':
            case '▓':
                int every = c == '░' ? 4 : c == '▒' ? 2 : 1;
                for (int y = 0; y < 16; y++)
                    for (int x = (y % 2) * (every > 1 ? 1 : 0); x < 8; x += every == 1 ? 1 : every)
                        if (every > 1 || (x + y) % 4 != 0)
                            dc.DrawRectangle(Brushes.White, null, new Rect(x, y, 1, 1));
                break;
            default:
                H(0, 8, 7);
                break;
        }
    }
}
