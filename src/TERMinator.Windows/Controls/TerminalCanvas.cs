using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TERMinator.Windows.Services;

namespace TERMinator.Windows.Controls;

/// <summary>
/// Custom FrameworkElement that renders the terminal screen using WriteableBitmap.
/// Uses pre-rendered glyph cache for fast blitting. 8x16 font, crisp pixel rendering.
/// </summary>
public class TerminalCanvas : FrameworkElement
{
    private const int FontWidth = 8;
    private const int FontHeight = 16;
    private const int DefaultCols = 80;
    private const int DefaultRows = 25;

    private WriteableBitmap? _bitmap;
    private int _cols = DefaultCols;
    private int _rows = DefaultRows;

    // Font bitmap data: 256 chars * FontHeight rows, 1 byte per row (8 pixels)
    private byte[]? _fontData;
    private int _fontDataHeight = FontHeight;

    // Glyph cache: key = (ch << 16 | fg << 8 | bg), value = pre-rendered pixels
    private readonly Dictionary<int, int[]> _glyphCache = new();

    // Current palette (16 ARGB colors)
    private readonly int[] _paletteArgb = new int[16];

    // Previous screen state for dirty optimization
    private int[]? _prevScreen;

    // Last received screen buffer (kept for re-render after font change)
    private int[]? _lastScreenBuffer;

    // Persistent pixel buffer (reused across frames to avoid black flicker)
    private int[]? _pixels;

    // Sixel overlay
    private WriteableBitmap? _sixelBitmap;
    private int _sixelWidth;
    private int _sixelHeight;
    private bool _hasSixelData;

    // Cursor state
    private const int CursorTypeNone = 0;
    private const int CursorTypeSolid = 1;
    private const int CursorTypeNormal = 2;
    private int _cursorX, _cursorY;
    private bool _cursorVisible;
    private int _cursorType = CursorTypeNormal;
    private bool _cursorBlinkOn = true;
    private System.Windows.Threading.DispatcherTimer? _cursorTimer;
    private DateTime _lastScreenUpdateTime = DateTime.MinValue;

    // Only show cursor after the screen has been idle (no screen updates)
    // for this long. While data is flowing (BBS drawing), cursor stays
    // hidden. When data stops (BBS waiting for input), cursor appears.
    // Matches SyncTERM behavior where cursor is only visible at rest.
    private const int CursorIdleThresholdMs = 200;

    // Text blink state (SGR 5/6 — ANSI blink attribute)
    private bool _hasBlinkingCells;

    // Scrollback
    private int _scrollOffset; // 0 = live view, >0 = lines scrolled back

    // Selection state
    private bool _isSelecting;
    private int _selAnchorCol = -1, _selAnchorRow = -1;
    private int _selEndCol = -1, _selEndRow = -1;
    private int _selMinCol = -1, _selMinRow = -1, _selMaxCol = -1, _selMaxRow = -1;
    private bool _isDragging; // true while mouse button is held during selection

    // Selection visual brushes
    private static readonly Brush SelectionFillBrush = new SolidColorBrush(Color.FromArgb(0x60, 0x33, 0xAA, 0xFF));
    private static readonly Pen SelectionBorderPen = new(new SolidColorBrush(Color.FromArgb(0xFF, 0x33, 0xAA, 0xFF)), 2);

    // CP437 to Unicode lookup table
    private static readonly char[] Cp437ToUnicode =
    {
        // 0x00-0x0F
        ' ',      '\u263A', '\u263B', '\u2665', '\u2666', '\u2663', '\u2660', '\u2022',
        '\u25D8', '\u25CB', '\u25D9', '\u2642', '\u2640', '\u266A', '\u266B', '\u263C',
        // 0x10-0x1F
        '\u25BA', '\u25C4', '\u2195', '\u203C', '\u00B6', '\u00A7', '\u25AC', '\u21A8',
        '\u2191', '\u2193', '\u2192', '\u2190', '\u221F', '\u2194', '\u25B2', '\u25BC',
        // 0x20-0x7E: Standard ASCII
        ' ', '!', '"', '#', '$', '%', '&', '\'', '(', ')', '*', '+', ',', '-', '.', '/',
        '0', '1', '2', '3', '4', '5', '6', '7', '8', '9', ':', ';', '<', '=', '>', '?',
        '@', 'A', 'B', 'C', 'D', 'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M', 'N', 'O',
        'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z', '[', '\\', ']', '^', '_',
        '`', 'a', 'b', 'c', 'd', 'e', 'f', 'g', 'h', 'i', 'j', 'k', 'l', 'm', 'n', 'o',
        'p', 'q', 'r', 's', 't', 'u', 'v', 'w', 'x', 'y', 'z', '{', '|', '}', '~', '\u2302',
        // 0x80-0x8F
        '\u00C7', '\u00FC', '\u00E9', '\u00E2', '\u00E4', '\u00E0', '\u00E5', '\u00E7',
        '\u00EA', '\u00EB', '\u00E8', '\u00EF', '\u00EE', '\u00EC', '\u00C4', '\u00C5',
        // 0x90-0x9F
        '\u00C9', '\u00E6', '\u00C6', '\u00F4', '\u00F6', '\u00F2', '\u00FB', '\u00F9',
        '\u00FF', '\u00D6', '\u00DC', '\u00A2', '\u00A3', '\u00A5', '\u20A7', '\u0192',
        // 0xA0-0xAF
        '\u00E1', '\u00ED', '\u00F3', '\u00FA', '\u00F1', '\u00D1', '\u00AA', '\u00BA',
        '\u00BF', '\u2310', '\u00AC', '\u00BD', '\u00BC', '\u00A1', '\u00AB', '\u00BB',
        // 0xB0-0xBF
        '\u2591', '\u2592', '\u2593', '\u2502', '\u2524', '\u2561', '\u2562', '\u2556',
        '\u2555', '\u2563', '\u2551', '\u2557', '\u255D', '\u255C', '\u255B', '\u2510',
        // 0xC0-0xCF
        '\u2514', '\u2534', '\u252C', '\u251C', '\u2500', '\u253C', '\u255E', '\u255F',
        '\u255A', '\u2554', '\u2569', '\u2566', '\u2560', '\u2550', '\u256C', '\u2567',
        // 0xD0-0xDF
        '\u2568', '\u2564', '\u2565', '\u2559', '\u2558', '\u2552', '\u2553', '\u256B',
        '\u256A', '\u2518', '\u250C', '\u2588', '\u2584', '\u258C', '\u2590', '\u2580',
        // 0xE0-0xEF
        '\u03B1', '\u00DF', '\u0393', '\u03C0', '\u03A3', '\u03C3', '\u00B5', '\u03C4',
        '\u03A6', '\u0398', '\u03A9', '\u03B4', '\u221E', '\u03C6', '\u03B5', '\u2229',
        // 0xF0-0xFF
        '\u2261', '\u00B1', '\u2265', '\u2264', '\u2320', '\u2321', '\u00F7', '\u2248',
        '\u00B0', '\u2219', '\u00B7', '\u221A', '\u207F', '\u00B2', '\u25A0', '\u00A0'
    };

    /// <summary>
    /// Get the screen-space rectangle where the BBS terminal content is rendered.
    /// Used for positioning overlays (images, video) relative to the terminal area.
    /// </summary>
    public Rect GetBbsScreenRect()
    {
        if (_bitmap == null) return new Rect(0, 0, ActualWidth, ActualHeight);

        double scaleX = ActualWidth / _bitmap.PixelWidth;
        double scaleY = ActualHeight / _bitmap.PixelHeight;
        double scale = Math.Min(scaleX, scaleY);
        double renderW = _bitmap.PixelWidth * scale;
        double renderH = _bitmap.PixelHeight * scale;
        double offsetX = (ActualWidth - renderW) / 2;

        return new Rect(offsetX, 0, renderW, renderH);
    }

    public event Action<byte[]>? InputGenerated;
    public event Action<int>? ScrollbackChanged;
    public event Action<int, int>? TerminalDimensionsChanged;
    public event Action<bool>? SelectionChanged;

    public int Columns => _cols;
    public int Rows => _rows;
    public int FontDataHeight => _fontDataHeight;
    public int BitmapWidth => _bitmap?.PixelWidth ?? 0;
    public int BitmapHeight => _bitmap?.PixelHeight ?? 0;
    public bool IsSelecting => _isSelecting;

    /// <summary>
    /// Get raw font bitmap rows for a character (for diagnostics).
    /// </summary>
    public byte[]? GetFontRows(int ch)
    {
        if (_fontData == null || ch < 0 || ch >= 256) return null;
        int offset = ch * _fontDataHeight;
        if (offset + _fontDataHeight > _fontData.Length) return null;
        var rows = new byte[_fontDataHeight];
        Array.Copy(_fontData, offset, rows, 0, _fontDataHeight);
        return rows;
    }

    /// <summary>
    /// Aspect ratio of the terminal bitmap (width / height).
    /// </summary>
    public double BitmapAspectRatio
    {
        get
        {
            double h = _rows * _fontDataHeight;
            return h > 0 ? (_cols * FontWidth) / h : 1.6;
        }
    }

    private bool _fontSmoothing;

    public void SetFontSmoothing(bool enabled)
    {
        _fontSmoothing = enabled;
        if (enabled)
        {
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
            RenderOptions.SetEdgeMode(this, EdgeMode.Unspecified);
        }
        else
        {
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
            RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        }
        InvalidateVisual();
    }

    public TerminalCanvas()
    {
        Focusable = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);

        // Initialize default palette
        var defaultPalette = new uint[]
        {
            0x000000, 0x0000AA, 0x00AA00, 0x00AAAA,
            0xAA0000, 0xAA00AA, 0xAA5500, 0xAAAAAA,
            0x555555, 0x5555FF, 0x55FF55, 0x55FFFF,
            0xFF5555, 0xFF55FF, 0xFFFF55, 0xFFFFFF
        };
        for (int i = 0; i < 16; i++)
            _paletteArgb[i] = unchecked((int)(0xFF000000 | defaultPalette[i]));

        // Cursor blink timer
        _cursorTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(530)
        };
        _cursorTimer.Tick += (_, _) =>
        {
            _cursorBlinkOn = !_cursorBlinkOn;
            // Re-render blinking cells when blink state changes
            if (_hasBlinkingCells && _lastScreenBuffer != null && _scrollOffset == 0)
            {
                _prevScreen = null; // Force full redraw so blink state applies
                RenderScreen(_lastScreenBuffer);
            }
            InvalidateVisual();
        };

        Loaded += (_, _) => _cursorTimer.Start();
        Unloaded += (_, _) => _cursorTimer.Stop();
    }

    /// <summary>
    /// Clear all display state so the next connection starts with a blank screen.
    /// </summary>
    public void ResetDisplay()
    {
        _prevScreen = null;
        _pixels = null;
        _lastScreenBuffer = null;
        _fontData = null;
        _fontDataHeight = FontHeight;
        _glyphCache.Clear();
        _scrollOffset = 0;
        _cursorX = 0;
        _cursorY = 0;
        _cursorVisible = false;
        CancelSelection();

        // Reset palette to default CGA colors
        var defaultPalette = new uint[]
        {
            0x000000, 0x0000AA, 0x00AA00, 0x00AAAA,
            0xAA0000, 0xAA00AA, 0xAA5500, 0xAAAAAA,
            0x555555, 0x5555FF, 0x55FF55, 0x55FFFF,
            0xFF5555, 0xFF55FF, 0xFFFF55, 0xFFFFFF
        };
        for (int i = 0; i < 16; i++)
            _paletteArgb[i] = unchecked((int)(0xFF000000 | defaultPalette[i]));
        if (_bitmap != null)
        {
            int bmpW = _bitmap.PixelWidth;
            int bmpH = _bitmap.PixelHeight;
            var black = new int[bmpW * bmpH];
            _bitmap.WritePixels(new Int32Rect(0, 0, bmpW, bmpH), black, bmpW * 4, 0);
        }
        InvalidateVisual();
    }

    public void SetFontData(byte[] fontBitmapData)
    {
        if (fontBitmapData.Length < 3) return;

        int newHeight = fontBitmapData[1];
        bool heightChanged = newHeight != _fontDataHeight;

        // First 2 bytes: width (always 8), height
        _fontDataHeight = newHeight;
        _fontData = new byte[fontBitmapData.Length - 2];
        Array.Copy(fontBitmapData, 2, _fontData, 0, _fontData.Length);

        // Force full redraw: clear glyph cache and previous screen state
        // so the dirty optimization doesn't skip cells rendered with the old font
        _glyphCache.Clear();
        _prevScreen = null;
        _pixels = null;

        // Recreate bitmap if font height changed
        if (heightChanged && _bitmap != null)
        {
            int bmpW = _cols * FontWidth;
            int bmpH = _rows * _fontDataHeight;
            _bitmap = new WriteableBitmap(bmpW, bmpH, 96, 96, PixelFormats.Bgra32, null);
        }

        // Re-render immediately with the last known screen buffer
        // so the screen isn't stuck black if the BBS is idle
        if (_lastScreenBuffer != null && _bitmap != null)
        {
            RenderScreen(_lastScreenBuffer);
            InvalidateVisual();
        }
    }

    public void UpdatePalette(int[] palette)
    {
        bool changed = false;
        for (int i = 0; i < 16 && i < palette.Length; i++)
        {
            int argb = unchecked((int)(0xFF000000 | (uint)palette[i]));
            if (_paletteArgb[i] != argb)
            {
                _paletteArgb[i] = argb;
                changed = true;
            }
        }
        if (changed)
        {
            _glyphCache.Clear(); // Palette change invalidates all cached glyphs
            _prevScreen = null;  // Force full redraw so all cells pick up new palette
        }
    }

    public void UpdateScreen(int[] screenBuffer, int width, int height,
                              int cursorX, int cursorY, bool cursorVisible, int cursorType = CursorTypeNormal)
    {
        if (width != _cols || height != _rows || _bitmap == null)
        {
            bool dimensionsChanged = width != _cols || height != _rows;
            _cols = width;
            _rows = height;
            int bmpW = _cols * FontWidth;
            int bmpH = _rows * _fontDataHeight;
            _bitmap = new WriteableBitmap(bmpW, bmpH, 96, 96, PixelFormats.Bgra32, null);
            _prevScreen = null;
            _pixels = null;
            _glyphCache.Clear();

            if (dimensionsChanged)
            {
                InvalidateMeasure();
                TerminalDimensionsChanged?.Invoke(_cols, _rows);
            }
        }

        _cursorX = cursorX;
        _cursorY = cursorY;
        _cursorVisible = cursorVisible;
        _cursorType = cursorType;
        _lastScreenUpdateTime = DateTime.UtcNow;

        // Keep a copy for re-render after font change
        int cellCount2 = width * height;
        if (_lastScreenBuffer == null || _lastScreenBuffer.Length != cellCount2)
            _lastScreenBuffer = new int[cellCount2];
        Array.Copy(screenBuffer, _lastScreenBuffer, Math.Min(screenBuffer.Length, cellCount2));

        // If scrolled back, save live data but don't render it
        if (_scrollOffset > 0)
            return;

        RenderScreen(screenBuffer);
        InvalidateVisual();
    }

    private void RenderScreen(int[] screenBuffer)
    {
        if (_bitmap == null) return;

        // If no font data, try to load it from the native side on demand.
        // This handles the case where ResetDisplay() cleared _fontData
        // and CachedFontBitmap was not yet available when SetFontData was called.
        if (_fontData == null)
        {
            TryLoadFontFromNative();
            if (_fontData == null) return; // Still no font available
        }

        int bmpW = _bitmap.PixelWidth;
        int bmpH = _bitmap.PixelHeight;
        int stride = bmpW;
        int pixelCount = bmpW * bmpH;

        // Reuse pixel buffer across frames so unchanged cells retain their pixels
        if (_pixels == null || _pixels.Length != pixelCount)
            _pixels = new int[pixelCount];

        int cellCount = _cols * _rows;
        bool fullRedraw = _prevScreen == null || _prevScreen.Length != cellCount;
        _hasBlinkingCells = false;

        for (int i = 0; i < cellCount && i < screenBuffer.Length; i++)
        {
            int cell = screenBuffer[i];

            // Track blink attribute regardless of dirty state
            if ((cell & 0x8000) != 0)
                _hasBlinkingCells = true;

            // Skip unchanged cells
            if (!fullRedraw && _prevScreen![i] == cell)
                continue;

            int ch = cell & 0xFF;
            int fg = (cell >> 16) & 0x7F; // 7 bits for fg color index
            int bg = (cell >> 24) & 0xFF;

            // Blink attribute (bit 7 of legacy attr = bit 15 of packed cell)
            if ((cell & 0x8000) != 0)
            {
                bg &= 0x07; // Strip leaked blink bit from background
                if (!_cursorBlinkOn)
                    fg = bg; // Hide text during blink-off phase
            }

            // Clamp to palette range
            if (fg >= 16) fg &= 0x0F;
            if (bg >= 16) bg &= 0x0F;

            int cellX = (i % _cols) * FontWidth;
            int cellY = (i / _cols) * _fontDataHeight;

            int[] glyph = GetOrCreateGlyph(ch, fg, bg);
            BlitGlyph(_pixels, stride, cellX, cellY, glyph);

            // Draw underline if ESC[4m attribute is set (bit 23 of packed cell)
            if ((cell & 0x800000) != 0)
            {
                int fgColor = _paletteArgb[fg];
                // Position at ~90% down the cell (matches Android), row 14 of 16
                int underlineY = cellY + _fontDataHeight - 2;
                int dstOffset = underlineY * stride + cellX;
                if (dstOffset >= 0 && dstOffset + FontWidth <= _pixels.Length)
                {
                    for (int col = 0; col < FontWidth; col++)
                        _pixels[dstOffset + col] = fgColor;
                }
            }
        }

        _bitmap.WritePixels(new Int32Rect(0, 0, bmpW, bmpH), _pixels, bmpW * 4, 0);

        // Save current screen for next dirty check
        if (_prevScreen == null || _prevScreen.Length != cellCount)
            _prevScreen = new int[cellCount];
        Array.Copy(screenBuffer, _prevScreen, Math.Min(cellCount, screenBuffer.Length));
    }

    /// <summary>
    /// Refresh the sixel pixel overlay bitmap from native data.
    /// Call after RenderScreen in the update cycle.
    /// </summary>
    public void RefreshSixelOverlay()
    {
        bool hasSixel = NativeBridge.syncterm_has_sixel_data() != 0;

        if (!hasSixel)
        {
            if (_hasSixelData)
            {
                // Had data before, now gone — clear
                _sixelBitmap = null;
                _hasSixelData = false;
            }
            return;
        }

        bool isDirty = NativeBridge.syncterm_is_sixel_dirty() != 0;
        if (!isDirty && _sixelBitmap != null)
            return; // No new data, keep existing bitmap

        NativeBridge.syncterm_get_sixel_dimensions(out int pw, out int ph);
        if (pw <= 0 || ph <= 0) return;

        int totalPixels = pw * ph;
        int[] pixelData = new int[totalPixels];
        int written = NativeBridge.syncterm_get_sixel_buffer(pixelData, totalPixels);
        if (written <= 0) return;

        // Create or resize bitmap
        if (_sixelBitmap == null || _sixelWidth != pw || _sixelHeight != ph)
        {
            _sixelBitmap = new WriteableBitmap(pw, ph, 96, 96, PixelFormats.Bgra32, null);
            _sixelWidth = pw;
            _sixelHeight = ph;
        }

        // ARGB packed ints match WPF's Bgra32 on little-endian (0xAARRGGBB → bytes B,G,R,A)
        _sixelBitmap.WritePixels(new Int32Rect(0, 0, pw, ph), pixelData, pw * 4, 0);
        _hasSixelData = true;
    }

    /// <summary>
    /// Attempt to load font bitmap data directly from the native library.
    /// Used as a fallback when _fontData is null (e.g. after ResetDisplay).
    /// </summary>
    private void TryLoadFontFromNative()
    {
        var buffer = new byte[256 * 32 + 2]; // Support font heights up to 32px
        int len = NativeBridge.syncterm_get_font_bitmap(buffer, buffer.Length);
        if (len <= 2) return;

        int newHeight = buffer[1];
        if (newHeight <= 0 || newHeight > 32) return;

        _fontDataHeight = newHeight;
        _fontData = new byte[len - 2];
        Array.Copy(buffer, 2, _fontData, 0, len - 2);
        _glyphCache.Clear();
    }

    private int[] GetOrCreateGlyph(int ch, int fg, int bg)
    {
        int key = (ch << 16) | (fg << 8) | bg;
        if (_glyphCache.TryGetValue(key, out var cached))
            return cached;

        int fgColor = _paletteArgb[fg];
        int bgColor = _paletteArgb[bg];
        var glyph = new int[FontWidth * _fontDataHeight];

        if (_fontData != null && ch < 256)
        {
            int fontOffset = ch * _fontDataHeight;
            for (int row = 0; row < _fontDataHeight; row++)
            {
                if (fontOffset + row >= _fontData.Length) break;
                byte rowBits = _fontData[fontOffset + row];
                for (int col = 0; col < FontWidth; col++)
                {
                    bool lit = (rowBits & (0x80 >> col)) != 0;
                    glyph[row * FontWidth + col] = lit ? fgColor : bgColor;
                }
            }
        }
        else
        {
            // Unknown char: fill with background
            Array.Fill(glyph, bgColor);
        }

        _glyphCache[key] = glyph;
        return glyph;
    }

    private void BlitGlyph(int[] pixels, int stride, int x, int y, int[] glyph)
    {
        for (int row = 0; row < _fontDataHeight; row++)
        {
            int dstOffset = (y + row) * stride + x;
            int srcOffset = row * FontWidth;
            if (dstOffset + FontWidth > pixels.Length) break;
            Array.Copy(glyph, srcOffset, pixels, dstOffset, FontWidth);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        // Fill background black
        dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, ActualWidth, ActualHeight));

        if (_bitmap != null)
        {
            // Scale uniformly to fill available space without squishing
            double scaleX = ActualWidth / _bitmap.PixelWidth;
            double scaleY = ActualHeight / _bitmap.PixelHeight;
            double scale = Math.Min(scaleX, scaleY);
            double renderW = _bitmap.PixelWidth * scale;
            double renderH = _bitmap.PixelHeight * scale;

            // Center horizontally if height-limited (e.g. window can't grow enough)
            double offsetX = (ActualWidth - renderW) / 2;
            dc.DrawImage(_bitmap, new Rect(offsetX, 0, renderW, renderH));

            // Sixel overlay — scale proportionally to match terminal bitmap
            if (_hasSixelData && _sixelBitmap != null && _scrollOffset == 0)
            {
                double sx = renderW / _bitmap.PixelWidth;
                double sy = renderH / _bitmap.PixelHeight;
                double sixelRenderW = _sixelWidth * sx;
                double sixelRenderH = _sixelHeight * sy;
                dc.DrawImage(_sixelBitmap, new Rect(offsetX, 0, sixelRenderW, sixelRenderH));
            }

            // Draw scrollback indicator when scrolled back
            if (_scrollOffset > 0)
            {
                var indicatorText = new FormattedText(
                    $"SCROLLBACK ({_scrollOffset} lines)",
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Consolas"),
                    12,
                    Brushes.White,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
                double textX = (ActualWidth - indicatorText.Width) / 2;
                var bgRect = new Rect(textX - 6, 0, indicatorText.Width + 12, indicatorText.Height + 4);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0xCC, 0x00, 0x00, 0x00)), null, bgRect);
                dc.DrawText(indicatorText, new Point(textX, 2));
            }

            // Draw cursor overlay — style depends on cursor type:
            //   _SOLIDCURSOR (1): full cell block (message editors)
            //   _NORMALCURSOR (2): bottom 2 scanlines underline (default)
            // Only visible when screen idle (no data flowing), blink is on, and not scrolled back
            bool screenIdle = (DateTime.UtcNow - _lastScreenUpdateTime).TotalMilliseconds > CursorIdleThresholdMs;
            if (_cursorVisible && _cursorBlinkOn && screenIdle && _scrollOffset == 0 &&
                _cursorX >= 1 && _cursorX <= _cols &&
                _cursorY >= 1 && _cursorY <= _rows)
            {
                double cellW = (double)FontWidth * scale;
                double cellH = (double)_fontDataHeight * scale;
                double cx = offsetX + (_cursorX - 1) * cellW;

                double cursorH, cy;
                if (_cursorType == CursorTypeSolid)
                {
                    // Full block cursor
                    cursorH = cellH;
                    cy = (_cursorY - 1) * cellH;
                }
                else
                {
                    // Normal underline cursor: bottom 2 scanlines
                    cursorH = Math.Max(cellH * 2.0 / 16.0, 1);
                    cy = (_cursorY - 1) * cellH + cellH - cursorH;
                }

                // Use the foreground color of the character at cursor position
                int fgColorArgb = _paletteArgb[7]; // fallback: light gray
                if (_lastScreenBuffer != null)
                {
                    int idx = (_cursorY - 1) * _cols + (_cursorX - 1);
                    if (idx >= 0 && idx < _lastScreenBuffer.Length)
                    {
                        int fgIdx = NativeBridge.UnpackFg(_lastScreenBuffer[idx]) & 0x0F;
                        if (fgIdx >= 0 && fgIdx < 16)
                            fgColorArgb = _paletteArgb[fgIdx];
                    }
                }
                var cursorBrush = new SolidColorBrush(Color.FromArgb(
                    (byte)((fgColorArgb >> 24) & 0xFF),
                    (byte)((fgColorArgb >> 16) & 0xFF),
                    (byte)((fgColorArgb >> 8) & 0xFF),
                    (byte)(fgColorArgb & 0xFF)));
                dc.DrawRectangle(cursorBrush, null, new Rect(cx, cy, cellW, cursorH));
            }

            // Draw selection overlay
            if (_isSelecting && _selMinCol >= 0)
            {
                double cellW = (double)FontWidth * scale;
                double cellH = (double)_fontDataHeight * scale;
                double x1 = offsetX + _selMinCol * cellW;
                double y1 = _selMinRow * cellH;
                double x2 = offsetX + (_selMaxCol + 1) * cellW;
                double y2 = (_selMaxRow + 1) * cellH;
                var selRect = new Rect(x1, y1, x2 - x1, y2 - y1);
                dc.DrawRectangle(SelectionFillBrush, SelectionBorderPen, selRect);
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double bitmapW = _cols * FontWidth;
        double bitmapH = _rows * (_fontData != null ? _fontDataHeight : FontHeight);

        // If we have a finite available width, scale proportionally
        if (!double.IsInfinity(availableSize.Width) && availableSize.Width > 0)
        {
            double scale = availableSize.Width / bitmapW;
            double h = bitmapH * scale;
            return new Size(availableSize.Width, h);
        }

        return new Size(bitmapW, bitmapH);
    }

    // ================================================================
    // Keyboard Input
    // ================================================================

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Ctrl+C: copy selection if active, otherwise send ^C to terminal
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_isSelecting)
            {
                CopySelectionToClipboard();
                e.Handled = true;
                base.OnPreviewKeyDown(e);
                return;
            }
        }

        // Escape cancels selection
        if (e.Key == Key.Escape && _isSelecting)
        {
            CancelSelection();
            e.Handled = true;
            base.OnPreviewKeyDown(e);
            return;
        }

        byte[]? sequence = MapKeyToSequence(e.Key, Keyboard.Modifiers);
        if (sequence != null)
        {
            // Any terminal input returns to live view and cancels selection
            if (_scrollOffset > 0)
                ReturnToLive();
            if (_isSelecting)
                CancelSelection();
            InputGenerated?.Invoke(sequence);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Text))
        {
            foreach (char c in e.Text)
            {
                if (c >= 0x20 && c <= 0x7E)
                {
                    InputGenerated?.Invoke([(byte)c]);
                }
            }
            e.Handled = true;
        }
        base.OnTextInput(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_isSelecting)
            CancelSelection();

        int delta = e.Delta > 0 ? 3 : -3; // Scroll 3 lines at a time
        int prevOffset = _scrollOffset;
        _scrollOffset = Math.Max(0, _scrollOffset + delta);

        // Clamp to available scrollback lines
        var info = new int[4];
        NativeBridge.syncterm_get_scrollback_info(info);
        int filled = info[0];
        if (filled > 0 && _scrollOffset > filled - _rows)
            _scrollOffset = Math.Max(0, filled - _rows);

        if (_scrollOffset != prevOffset)
        {
            if (_scrollOffset > 0)
            {
                RenderScrollback();
            }
            else
            {
                // Return to live view — re-render with last screen buffer
                _prevScreen = null;
                if (_lastScreenBuffer != null)
                {
                    RenderScreen(_lastScreenBuffer);
                    InvalidateVisual();
                }
            }
            ScrollbackChanged?.Invoke(_scrollOffset);
        }

        e.Handled = true;
        base.OnMouseWheel(e);
    }

    /// <summary>
    /// Return to live view (scroll offset 0) and re-render.
    /// </summary>
    public void ReturnToLive()
    {
        if (_scrollOffset == 0) return;
        _scrollOffset = 0;
        _prevScreen = null;
        if (_lastScreenBuffer != null)
        {
            RenderScreen(_lastScreenBuffer);
            InvalidateVisual();
        }
        ScrollbackChanged?.Invoke(0);
    }

    public void ResetScrollback()
    {
        _scrollOffset = 0;
    }

    /// <summary>
    /// Render scrollback buffer content at the current scroll offset.
    /// Reads lines from the native scrollback ring buffer and displays them.
    /// </summary>
    private void RenderScrollback()
    {
        if (_bitmap == null) return;
        if (_fontData == null)
        {
            TryLoadFontFromNative();
            if (_fontData == null) return;
        }

        var info = new int[4];
        NativeBridge.syncterm_get_scrollback_info(info);
        int filled = info[0];
        int sbCols = info[2];

        if (filled <= 0 || sbCols <= 0) return;

        // Read _rows lines from scrollback. The native API returns lines with
        // offset 0 = most recent scrollback line. We want to display _rows lines
        // ending at _scrollOffset lines back from the most recent.
        int linesToRead = Math.Min(_rows, filled);
        int offset = _scrollOffset;

        // Clamp so we don't read past the end
        if (offset + linesToRead > filled)
            linesToRead = filled - offset;
        if (linesToRead <= 0) return;

        // Read from native — buffer contains lines from offset (most recent of range)
        // going further back. For display, we need to reverse so oldest is at top.
        int bufSize = linesToRead * sbCols;
        var rawBuffer = new int[bufSize];
        int cellsRead = NativeBridge.syncterm_get_scrollback_buffer(offset, linesToRead, rawBuffer, bufSize);
        if (cellsRead <= 0) return;

        // Build a screen-sized buffer with the scrollback lines reversed
        // (native returns newest-first, but we want oldest-first for top-to-bottom display)
        int screenSize = _cols * _rows;
        var screenBuffer = new int[screenSize];

        for (int line = 0; line < linesToRead; line++)
        {
            // Reverse: native line 0 (newest) goes to display bottom, last line to top
            int srcLine = linesToRead - 1 - line;
            int displayLine = (_rows - linesToRead) + line; // Top-align if fewer lines than rows
            if (displayLine < 0) continue;

            for (int col = 0; col < _cols && col < sbCols; col++)
            {
                int srcIdx = srcLine * sbCols + col;
                int dstIdx = displayLine * _cols + col;
                if (srcIdx < rawBuffer.Length && dstIdx < screenBuffer.Length)
                    screenBuffer[dstIdx] = rawBuffer[srcIdx];
            }
        }

        // Force full redraw for scrollback
        _prevScreen = null;
        RenderScreen(screenBuffer);
        InvalidateVisual();
    }

    private static byte[]? MapKeyToSequence(Key key, ModifierKeys modifiers)
    {
        // Ctrl+A through Ctrl+Z → 0x01-0x1A
        if (modifiers == ModifierKeys.Control && key >= Key.A && key <= Key.Z)
        {
            return [(byte)(key - Key.A + 1)];
        }

        // Special keys → ANSI escape sequences
        return key switch
        {
            Key.Up => "\x1b[A"u8.ToArray(),
            Key.Down => "\x1b[B"u8.ToArray(),
            Key.Right => "\x1b[C"u8.ToArray(),
            Key.Left => "\x1b[D"u8.ToArray(),
            Key.Home => "\x1b[H"u8.ToArray(),
            Key.End => "\x1b[F"u8.ToArray(),
            Key.Insert => "\x1b[2~"u8.ToArray(),
            Key.Delete => "\x1b[3~"u8.ToArray(),
            Key.PageUp => "\x1b[5~"u8.ToArray(),
            Key.PageDown => "\x1b[6~"u8.ToArray(),
            Key.F1 => "\x1bOP"u8.ToArray(),
            Key.F2 => "\x1bOQ"u8.ToArray(),
            Key.F3 => "\x1bOR"u8.ToArray(),
            Key.F4 => "\x1bOS"u8.ToArray(),
            Key.F5 => "\x1b[15~"u8.ToArray(),
            Key.F6 => "\x1b[17~"u8.ToArray(),
            Key.F7 => "\x1b[18~"u8.ToArray(),
            Key.F8 => "\x1b[19~"u8.ToArray(),
            Key.F9 => "\x1b[20~"u8.ToArray(),
            Key.F10 => "\x1b[21~"u8.ToArray(),
            Key.F11 => "\x1b[23~"u8.ToArray(),
            Key.F12 => "\x1b[24~"u8.ToArray(),
            Key.Enter => [(byte)'\r'],
            Key.Tab => [(byte)'\t'],
            Key.Back => [(byte)0x08],
            Key.Escape => [(byte)0x1B],
            _ => null
        };
    }

    // ================================================================
    // Mouse Selection
    // ================================================================

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        // Click returns to live view when scrolled back
        if (_scrollOffset > 0)
        {
            ReturnToLive();
            e.Handled = true;
            base.OnMouseLeftButtonDown(e);
            return;
        }

        CaptureMouse();
        var pos = e.GetPosition(this);
        var (col, row) = ScreenToCell(pos.X, pos.Y);
        if (col < 0) { base.OnMouseLeftButtonDown(e); return; }

        _isSelecting = true;
        _isDragging = true;
        _selAnchorCol = col;
        _selAnchorRow = row;
        _selEndCol = col;
        _selEndRow = row;
        NormalizeSelection();
        SelectionChanged?.Invoke(true);
        InvalidateVisual();
        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_isDragging && _isSelecting)
        {
            var pos = e.GetPosition(this);
            var (col, row) = ScreenToCell(pos.X, pos.Y);
            col = Math.Clamp(col, 0, _cols - 1);
            row = Math.Clamp(row, 0, _rows - 1);
            _selEndCol = col;
            _selEndRow = row;
            NormalizeSelection();
            InvalidateVisual();
            e.Handled = true;
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            ReleaseMouseCapture();

            // If anchor == end (single click, no drag), cancel selection
            if (_selAnchorCol == _selEndCol && _selAnchorRow == _selEndRow)
            {
                CancelSelection();
                // Re-focus for keyboard input
                Focus();
            }
            e.Handled = true;
        }
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        if (_isSelecting)
        {
            CancelSelection();
            e.Handled = true;
        }
        base.OnMouseRightButtonDown(e);
    }

    private (int col, int row) ScreenToCell(double screenX, double screenY)
    {
        if (_bitmap == null) return (-1, -1);

        double scaleX = ActualWidth / _bitmap.PixelWidth;
        double scaleY = ActualHeight / _bitmap.PixelHeight;
        double scale = Math.Min(scaleX, scaleY);
        double offsetX = (ActualWidth - _bitmap.PixelWidth * scale) / 2;

        double cellW = FontWidth * scale;
        double cellH = _fontDataHeight * scale;

        int col = (int)((screenX - offsetX) / cellW);
        int row = (int)(screenY / cellH);

        col = Math.Clamp(col, 0, _cols - 1);
        row = Math.Clamp(row, 0, _rows - 1);
        return (col, row);
    }

    private void NormalizeSelection()
    {
        _selMinCol = Math.Min(_selAnchorCol, _selEndCol);
        _selMinRow = Math.Min(_selAnchorRow, _selEndRow);
        _selMaxCol = Math.Max(_selAnchorCol, _selEndCol);
        _selMaxRow = Math.Max(_selAnchorRow, _selEndRow);
    }

    // ================================================================
    // Public Selection API
    // ================================================================

    public void CancelSelection()
    {
        if (!_isSelecting) return;
        _isSelecting = false;
        _isDragging = false;
        _selAnchorCol = _selAnchorRow = -1;
        _selEndCol = _selEndRow = -1;
        _selMinCol = _selMinRow = _selMaxCol = _selMaxRow = -1;
        if (IsMouseCaptured) ReleaseMouseCapture();
        SelectionChanged?.Invoke(false);
        InvalidateVisual();
    }

    public void SelectAll()
    {
        _isSelecting = true;
        _selAnchorCol = 0;
        _selAnchorRow = 0;
        _selEndCol = _cols - 1;
        _selEndRow = _rows - 1;
        NormalizeSelection();
        SelectionChanged?.Invoke(true);
        InvalidateVisual();
    }

    public string? GetSelectedText()
    {
        if (!_isSelecting || _selMinCol < 0) return null;

        int[] buffer;
        int bufCols = _cols;

        if (_scrollOffset == 0)
        {
            // Live view: use the cached screen buffer
            buffer = _prevScreen ?? Array.Empty<int>();
            if (buffer.Length == 0) return null;
        }
        else
        {
            // Scrollback view: read from native
            int lineCount = _selMaxRow - _selMinRow + 1;
            buffer = new int[lineCount * _cols];
            int offset = _scrollOffset - _selMinRow;
            NativeBridge.syncterm_get_scrollback_buffer(offset, lineCount, buffer, buffer.Length);
        }

        var sb = new StringBuilder();
        int startRow = _scrollOffset == 0 ? _selMinRow : 0;
        int endRow = _scrollOffset == 0 ? _selMaxRow : (_selMaxRow - _selMinRow);

        for (int row = startRow; row <= endRow; row++)
        {
            if (row > startRow) sb.Append('\n');
            var line = new StringBuilder();
            for (int col = _selMinCol; col <= _selMaxCol; col++)
            {
                int idx = row * bufCols + col;
                if (idx >= buffer.Length) break;
                int ch = buffer[idx] & 0xFF;
                line.Append(ch < Cp437ToUnicode.Length ? Cp437ToUnicode[ch] : ' ');
            }
            // Trim trailing spaces
            string trimmed = line.ToString().TrimEnd();
            sb.Append(trimmed);
        }

        return sb.ToString();
    }

    public bool CopySelectionToClipboard()
    {
        string? text = GetSelectedText();
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            Clipboard.SetText(text);
            CancelSelection();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
