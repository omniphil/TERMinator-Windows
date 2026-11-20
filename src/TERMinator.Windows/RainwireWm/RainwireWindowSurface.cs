using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TERMinator.Windows.RainwireWm;

/// <summary>
/// One Rainwire window's content: its WmTerminal drawn with the main screen's own bitmap font, so boxes, blocks and
/// colours look exactly as they do on the main screen, scaled to the main screen's cell size. Takes the keyboard and
/// mouse for the window and sends them to the board as the window's input. Pressing and dragging (no modifier) starts
/// a Rainwire drag instead; if the board says there's nothing to drag there, the press and release go to the app as a
/// plain click.
/// </summary>
public sealed class RainwireWindowSurface : FrameworkElement
{
    /// <summary>
    /// The app's first row is its header bar (the BBS name and the screen's title), which TERMinator's own title bar
    /// replaces, so it's kept out of sight: the surface shows rows 1 and down, and mouse rows count from there.
    /// </summary>
    public const int HiddenRows = 1;

    private readonly WmWindow _win;
    private readonly WmSession _session;
    private readonly RainwireDeskLayer _layer;
    private readonly Func<WmFont?> _font;
    private WriteableBitmap? _bitmap;
    private int[] _pixels = Array.Empty<int>();
    private int _drawnVersion = -1;
    private bool _redrawQueued;

    // Mouse: a left press is held until we know whether it is a click or a drag
    private enum Press { None, Held, Dragging, Passing }
    private Press _press;
    private (int X, int Y) _pressCell;
    private bool? _dragOk;           // the board's answer, once it comes
    private Point? _releasedAt;      // released before the answer came
    private (int X, int Y) _lastMotionCell = (-1, -1);
    private string _dragLabelText = "";

    public RainwireWindowSurface(WmWindow win, WmSession session, RainwireDeskLayer layer, Func<WmFont?> font)
    {
        _win = win;
        _session = session;
        _layer = layer;
        _font = font;
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        WmPaint.Apply(this);
        Cursor = Cursors.IBeam;
    }

    public WmWindow Window => _win;

    /// <summary>The theme, font or smoothing changed: draw it all again.</summary>
    public void Refresh()
    {
        WmPaint.Apply(this);
        _drawnVersion = -1;
        InvalidateVisual();
    }

    /// <summary>The window's output changed: redraw once the dispatcher gets to it.</summary>
    public void MarkDirty()
    {
        if (_redrawQueued)
            return;
        _redrawQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _redrawQueued = false;
            InvalidateVisual();
        }, System.Windows.Threading.DispatcherPriority.Render);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        _drawnVersion = -1;   // redraw with the cursor
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _drawnVersion = -1;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var t = _win.Terminal;
        var font = _font();
        int fh = font?.Height ?? 16;
        int pw = t.Width * 8, ph = t.Height * fh;
        if (_bitmap == null || _bitmap.PixelWidth != pw || _bitmap.PixelHeight != ph)
        {
            _bitmap = new WriteableBitmap(pw, ph, 96, 96, PixelFormats.Bgra32, null);
            _pixels = new int[pw * ph];
            _drawnVersion = -1;
        }
        if (_drawnVersion != t.Version)
        {
            Paint(t, font, pw, fh);
            _bitmap.WritePixels(new Int32Rect(0, 0, pw, ph), _pixels, pw * 4, 0);
            _drawnVersion = t.Version;
        }
        dc.DrawRectangle(Brushes.Black, null, new Rect(RenderSize));
        double rowH = ActualHeight / Math.Max(1, t.Height - HiddenRows);
        dc.DrawImage(_bitmap, new Rect(0, -HiddenRows * rowH, ActualWidth, t.Height * rowH));
    }

    private void Paint(WmTerminal t, WmFont? font, int pw, int fh)
    {
        for (int cy = 0; cy < t.Height; cy++)
        {
            for (int cx = 0; cx < t.Width; cx++)
            {
                var cell = t[cx, cy];
                WmPaint.Glyph(_pixels, pw, cx, cy, cell.Ch, cell.Fg | unchecked((int)0xFF000000),
                    cell.Bg | unchecked((int)0xFF000000), font, fh, cell.Underline);
            }
        }
        foreach (var pic in t.Pictures)
        {
            int ox = pic.Col * 8, oy = pic.Row * fh;
            for (int y = 0; y < pic.Height && oy + y < t.Height * fh; y++)
                for (int x = 0; x < pic.Width && ox + x < pw; x++)
                {
                    int p = pic.Pixels[y * pic.Width + x];
                    if ((p & unchecked((int)0xFF000000)) != 0)
                        _pixels[(oy + y) * pw + ox + x] = p;
                }
        }
        if (IsKeyboardFocused && t.CursorVisible && t.CursorX < t.Width && t.CursorY < t.Height)
        {
            // An underline cursor in the cell's text colour, as the main screen shows it
            int fg = t[t.CursorX, t.CursorY].Fg | unchecked((int)0xFF000000);
            for (int row = fh - 2; row < fh; row++)
                for (int col = 0; col < 8; col++)
                    _pixels[(t.CursorY * fh + row) * pw + t.CursorX * 8 + col] = fg;
        }
    }

    // ---- keyboard ----

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;

        // Window keys: Ctrl+Tab and Ctrl+Shift+Tab switch windows, Ctrl+F4 closes this one
        if (key == Key.Tab && (mods & ModifierKeys.Control) != 0)
        {
            _layer.CycleFocus((mods & ModifierKeys.Shift) == 0);
            e.Handled = true;
            return;
        }
        if (key == Key.F4 && mods == ModifierKeys.Control)
        {
            _session.RequestClose(_win.Id);
            e.Handled = true;
            return;
        }
        if ((mods & ModifierKeys.Alt) != 0)
            return;   // Alt keys are TERMinator's own (menus, full screen)

        string? seq = key switch
        {
            Key.Enter => "\r",
            Key.Back => "\b",
            Key.Tab when (mods & ModifierKeys.Shift) != 0 => "\x1b[Z",
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Up => "\x1b[A",
            Key.Down => "\x1b[B",
            Key.Right => "\x1b[C",
            Key.Left => "\x1b[D",
            Key.Home => "\x1b[H",
            Key.End => "\x1b[F",
            Key.Insert => "\x1b[2~",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            Key.F1 => "\x1bOP",
            Key.F2 => "\x1bOQ",
            Key.F3 => "\x1bOR",
            Key.F4 => "\x1bOS",
            Key.F5 => "\x1b[15~",
            Key.F6 => "\x1b[17~",
            Key.F7 => "\x1b[18~",
            Key.F8 => "\x1b[19~",
            Key.F9 => "\x1b[20~",
            Key.F10 => "\x1b[21~",
            Key.F11 => "\x1b[23~",
            Key.F12 => "\x1b[24~",
            _ => null,
        };
        if (seq == null && mods == ModifierKeys.Control)
        {
            if (key >= Key.A && key <= Key.Z)
                seq = ((char)(key - Key.A + 1)).ToString();          // Ctrl+A..Z: 0x01-0x1A
            else if (key == Key.OemOpenBrackets)
                seq = "\x1b";
        }
        if (seq != null)
        {
            _session.Input(_win.Id, Encoding.ASCII.GetBytes(seq));
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        var bytes = new List<byte>();
        foreach (char c in e.Text)
            if (Cp437.FromChar(c) is byte b)
                bytes.Add(b);
        if (bytes.Count > 0)
        {
            _session.Input(_win.Id, bytes.ToArray());
            e.Handled = true;
        }
        base.OnTextInput(e);
    }

    // ---- mouse ----

    /// <summary>The 0-based cell under a point in this surface.</summary>
    public (int X, int Y) CellAt(Point p)
    {
        var t = _win.Terminal;
        double cw = ActualWidth / t.Width, ch = ActualHeight / Math.Max(1, t.Height - HiddenRows);
        int x = (int)Math.Floor(p.X / Math.Max(cw, 1e-6)), y = (int)Math.Floor(p.Y / Math.Max(ch, 1e-6)) + HiddenRows;
        return (Math.Clamp(x, 0, t.Width - 1), Math.Clamp(y, HiddenRows, t.Height - 1));
    }

    private void Report(int button, (int X, int Y) cell, bool press)
    {
        var t = _win.Terminal;
        if (!t.MouseReporting)
            return;
        int x = cell.X + 1, y = cell.Y + 1;   // mouse reports are 1-based within the window
        byte[] b;
        if (t.MouseSgr)
            b = Encoding.ASCII.GetBytes($"\x1b[<{button};{x};{y}{(press ? 'M' : 'm')}");
        else
        {
            int code = press ? button : 3;
            b = new byte[] { 0x1b, (byte)'[', (byte)'M', (byte)(32 + code), (byte)Math.Min(32 + x, 255), (byte)Math.Min(32 + y, 255) };
        }
        _session.Input(_win.Id, b);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        Focus();
        _layer.Activate(_win.Id);
        var cell = CellAt(e.GetPosition(this));
        if (e.ChangedButton == MouseButton.Left && Keyboard.Modifiers == ModifierKeys.None)
        {
            // Held until it's either a click (released in place) or a drag (moved to another cell)
            _press = Press.Held;
            _pressCell = cell;
            _dragOk = null;
            _releasedAt = null;
            CaptureMouse();
        }
        else if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
            Report(e.ChangedButton == MouseButton.Middle ? 1 : 2, cell, true);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        var cell = CellAt(pos);
        switch (_press)
        {
            case Press.Held when e.LeftButton == MouseButtonState.Pressed && cell != _pressCell:
                // Moved off the cell it was pressed in: a drag. The board says what, if anything, is there.
                _press = Press.Dragging;
                _session.Drag(_win.Id, _pressCell.X, _pressCell.Y);
                break;
            case Press.Dragging when _dragOk == true:
                if (e.LeftButton == MouseButtonState.Pressed && TryDragOut())
                    break;
                _layer.MoveDragLabel(e.GetPosition(_layer));
                break;
            case Press.Passing when e.LeftButton == MouseButtonState.Pressed && _win.Terminal.MouseMotion && cell != _lastMotionCell:
                // A drag the app wants (button-motion reporting): button 0 plus motion
                _lastMotionCell = cell;
                Report(32, cell, true);
                break;
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(this);
        var cell = CellAt(pos);
        if (e.ChangedButton == MouseButton.Left)
        {
            switch (_press)
            {
                case Press.Held:
                    Report(0, _pressCell, true);
                    Report(0, cell, false);
                    EndPress();
                    break;
                case Press.Dragging when _dragOk == null:
                    _releasedAt = e.GetPosition(_layer);   // finish when the board answers
                    break;
                case Press.Dragging:
                    FinishDrag(e.GetPosition(_layer));
                    break;
                case Press.Passing:
                    Report(0, cell, false);
                    EndPress();
                    break;
            }
        }
        else if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
            Report(e.ChangedButton == MouseButton.Middle ? 1 : 2, cell, false);
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        Report(e.Delta > 0 ? 64 : 65, CellAt(e.GetPosition(this)), true);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_press == Press.Dragging && _dragOk == null && _releasedAt != null)
            return;   // still waiting on the board's answer to finish it
        if (_press != Press.None && !IsMouseCaptured)
        {
            _layer.HideDragLabel();
            _press = Press.None;
        }
    }

    /// <summary>The board's answer to our Drag.</summary>
    public void OnDragInfo(bool ok, string label)
    {
        if (_press != Press.Dragging || _dragOk != null)
            return;
        _dragOk = ok;
        if (ok)
        {
            _dragLabelText = label;
            _layer.ShowDragLabel(label, Mouse.GetPosition(_layer));
            if (_releasedAt is Point at)
                FinishDrag(at);
            else
                // Already outside the window? Not from inside the WM poll's tick: the OS drag is a modal loop
                Dispatcher.BeginInvoke(() =>
                {
                    if (_press == Press.Dragging && _dragOk == true && Mouse.LeftButton == MouseButtonState.Pressed)
                        TryDragOut();
                }, System.Windows.Threading.DispatcherPriority.Input);
        }
        else
        {
            // Nothing to drag there: it was a click (or a drag the app wants) after all
            _press = Press.Passing;
            Report(0, _pressCell, true);
            if (_releasedAt is Point at)
            {
                Report(0, CellAt(_layer.TranslatePoint(at, this)), false);
                EndPress();
            }
        }
    }

    /// <summary>
    /// File drops (item 13): the drag has left the TERMinator window with the button down. It becomes an OS drag;
    /// let go on the OS, the board hears DropOut (RainwireFileDrops). Nothing goes to the app either way.
    /// </summary>
    private bool TryDragOut()
    {
        if (_layer.DragOutOfWindow is not { } dragOut || !RainwireFileDrops.PointerOutsideWindow(this))
            return false;
        var cell = _pressCell;
        _press = Press.None;   // so losing the capture to OLE ends nothing else
        _layer.HideDragLabel();
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        dragOut(_win.Id, cell.X, cell.Y, _dragLabelText);
        EndPress();
        return true;
    }

    private void FinishDrag(Point layerPoint)
    {
        if (_dragOk == true)
        {
            var (to, tx, ty) = _layer.DropTarget(layerPoint);
            _session.Drop(_win.Id, _pressCell.X, _pressCell.Y, to, tx, ty);
        }
        EndPress();
    }

    private void EndPress()
    {
        _press = Press.None;
        _layer.HideDragLabel();
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }
}
