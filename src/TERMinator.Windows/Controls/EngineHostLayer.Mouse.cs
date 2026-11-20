using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace TERMinator.Windows.Controls;

/// <summary>
/// The mouse for a TRACE module, in the mode the module picked (engine_contract.h TE_MOUSE_*):
///   0 off       the mouse stays with the terminal (the default)
///   1 pointer   positions in the module's frame pixels + buttons, the Windows pointer shown
///   2 hidden    the same with the pointer hidden over the picture (the module draws its own)
///   3 captured  relative movement + buttons from raw input, the pointer hidden and clipped to the picture while the
///               window is active (mouselook). Switching away lets it go; a click on the picture takes it again (an
///               exclusive game takes it straight back when the window is activated with the pointer over it).
/// A module drawn over part of the screen takes the clicks over its picture while the keyboard stays with the door.
/// </summary>
public sealed partial class EngineHostLayer
{
    private const int WM_INPUT = 0x00FF;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    private static extern bool ClipCursor(ref RECT rect);

    [DllImport("user32.dll", EntryPoint = "ClipCursor")]
    private static extern bool ClipCursorOff(IntPtr rect);

    // Raw input button flags (RAWMOUSE.usButtonFlags): down/up pairs for left, right, middle, back, forward, then wheel
    private static readonly (ushort Down, ushort Up, int Button)[] RawButtons =
    [
        (0x0001, 0x0002, 1), (0x0004, 0x0008, 3), (0x0010, 0x0020, 2), (0x0040, 0x0080, 6), (0x0100, 0x0200, 7),
    ];
    private const ushort RI_MOUSE_WHEEL = 0x0400;

    private int _mouseMode;
    private bool _captured;
    private HwndSource? _rawSource;
    private int _buttonsHeld;            // pointer modes: bit0 left, bit1 middle, bit2 right
    private readonly HashSet<int> _capturedButtons = [];
    private int _wheelRemainder;
    private (int X, int Y, bool Over, int Buttons) _lastPos = (int.MinValue, 0, false, 0);
    private IntPtr _rawBuffer = IntPtr.Zero;
    private uint _rawBufferSize;

    /// <summary>The mouse mode the module picked (0 = the mouse is the terminal's).</summary>
    public int MouseMode => _mouseMode;

    private void InitMouse()
    {
        _module.MouseModeChanged += mode => Dispatcher.BeginInvoke(() => SetMouseMode(mode));
        MouseMove += OnLayerMouseMove;
        MouseDown += OnLayerMouseDown;
        MouseUp += OnLayerMouseUp;
        MouseWheel += OnLayerMouseWheel;
        MouseLeave += (_, _) =>
        {
            if (_mouseMode is 1 or 2 && _buttonsHeld == 0)
                SendPos(_lastPos.X == int.MinValue ? 0 : _lastPos.X, _lastPos.Y, false);
        };
        SizeChanged += (_, _) => ClipToLayer();
    }

    private void SetMouseMode(int mode)
    {
        if (mode == _mouseMode || _closed)
            return;
        ReleaseMouse();
        ReleasePointerButtons();
        _mouseMode = mode;
        // Mode 0 on a drawing module: clicks go through to the terminal, as before
        IsHitTestVisible = _exclusiveInput || mode != 0;
        Cursor = mode is 2 or 3 ? Cursors.None : null;
        _lastPos = (int.MinValue, 0, false, 0);
        if (mode == 3 && _exclusiveInput && IsMouseOver)
            CaptureRelative();
    }

    // ---- pointer modes (1, 2): WPF mouse events, mapped to the module's frame pixels ----

    /// <summary>Where a point on the layer falls in the module's frame; false before the first frame.</summary>
    private bool ToFrame(MouseEventArgs e, out int x, out int y, out bool over)
    {
        x = y = 0;
        over = false;
        if (_frameWidth <= 0 || _frameHeight <= 0 || _image.ActualWidth <= 0 || _image.ActualHeight <= 0)
            return false;
        Point p = e.GetPosition(_image);
        double fx = p.X * _frameWidth / _image.ActualWidth, fy = p.Y * _frameHeight / _image.ActualHeight;
        over = fx >= 0 && fy >= 0 && fx < _frameWidth && fy < _frameHeight;
        x = Math.Clamp((int)Math.Floor(fx), 0, _frameWidth - 1);
        y = Math.Clamp((int)Math.Floor(fy), 0, _frameHeight - 1);
        return true;
    }

    private void SendPos(int x, int y, bool over)
    {
        var pos = (x, y, over, _buttonsHeld);
        if (pos == _lastPos)
            return;
        _lastPos = pos;
        _module.SendMousePos(x, y, over, _buttonsHeld);
    }

    private static int ButtonNumber(MouseButton button) => button switch
    {
        MouseButton.Left => 1,
        MouseButton.Middle => 2,
        MouseButton.Right => 3,
        MouseButton.XButton1 => 6,
        _ => 7,
    };

    private static int HeldBit(int button) => button switch { 1 => 1, 2 => 2, 3 => 4, _ => 0 };

    private void OnLayerMouseMove(object sender, MouseEventArgs e)
    {
        if (_mouseMode is not (1 or 2) || _externalDrag)
            return;
        if (ToFrame(e, out int x, out int y, out bool over))
            SendPos(x, y, over);
        e.Handled = true;
        if ((_buttonsHeld & 1) != 0 && PointerLeftWindow != null
            && RainwireWm.RainwireFileDrops.PointerOutsideWindow(this))
            PointerLeftWindow(this);
    }

    // ---- Rainwire file drops: a drag out of the module onto the OS (RainwireWm/RainwireFileDrops.cs) ----

    private bool _externalDrag;

    /// <summary>The left button is held (pointer modes) and the pointer has left the TERMinator window.</summary>
    public event Action<EngineHostLayer>? PointerLeftWindow;

    /// <summary>The left button is held in a pointer mode and the pointer is outside the TERMinator window.</summary>
    public bool LeftHeldOutsideWindow() =>
        _mouseMode is 1 or 2 && !_externalDrag && (_buttonsHeld & 1) != 0
        && RainwireWm.RainwireFileDrops.PointerOutsideWindow(this);

    /// <summary>An OS drag takes over the held press: the module keeps seeing the button down until it ends.</summary>
    public void BeginExternalDrag()
    {
        _externalDrag = true;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }

    /// <summary>The OS drag ended: the module sees the left button let go off its picture.</summary>
    public void EndExternalDrag()
    {
        _externalDrag = false;
        if ((_buttonsHeld & 1) == 0)
            return;
        _buttonsHeld &= ~1;
        int lx = _lastPos.X == int.MinValue ? 0 : _lastPos.X, ly = _lastPos.Y;
        SendPos(lx, ly, false);
        _module.SendMouseButton(1, false);
    }

    /// <summary>Where an OS file drop falls in the module's frame pixels; false off the picture.</summary>
    public bool FramePoint(DragEventArgs e, out int x, out int y)
    {
        x = y = 0;
        if (_frameWidth <= 0 || _frameHeight <= 0 || _image.ActualWidth <= 0 || _image.ActualHeight <= 0)
            return false;
        Point p = e.GetPosition(_image);
        double fx = p.X * _frameWidth / _image.ActualWidth, fy = p.Y * _frameHeight / _image.ActualHeight;
        if (fx < 0 || fy < 0 || fx >= _frameWidth || fy >= _frameHeight)
            return false;
        x = (int)fx;
        y = (int)fy;
        return true;
    }

    private void OnLayerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_exclusiveInput)
            Keyboard.Focus(this);   // a game has the keyboard; a drawing module leaves it with the door
        switch (_mouseMode)
        {
            case 1 or 2:
                if (!ToFrame(e, out int x, out int y, out bool over))
                    return;
                SendPos(x, y, over);
                int button = ButtonNumber(e.ChangedButton);
                _buttonsHeld |= HeldBit(button);
                _module.SendMouseButton(button, true);
                SendPos(x, y, over);   // the held buttons changed
                CaptureMouse();        // a drag that leaves the picture still ends here
                e.Handled = true;
                break;
            case 3:
                if (!_captured)
                    CaptureRelative();   // this click only takes the mouse; the module doesn't see it
                e.Handled = true;
                break;
        }
    }

    private void OnLayerMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_mouseMode is 3)
        {
            e.Handled = true;
            return;
        }
        if (_mouseMode is not (1 or 2))
            return;
        int button = ButtonNumber(e.ChangedButton);
        int bit = HeldBit(button);
        if (bit != 0 && (_buttonsHeld & bit) == 0)
            return;   // pressed before the mode was picked (or an OS drag already let it go)
        _buttonsHeld &= ~bit;
        if (ToFrame(e, out int x, out int y, out bool over))
            SendPos(x, y, over);
        _module.SendMouseButton(button, false);
        if (_buttonsHeld == 0 && IsMouseCaptured)
            ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnLayerMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_mouseMode is not (1 or 2))
            return;
        if (ToFrame(e, out int x, out int y, out bool over))
            SendPos(x, y, over);
        SendWheel(e.Delta);
        e.Handled = true;
    }

    /// <summary>Wheel movement as notches (120 a notch, the rest kept for next time): a press then a release each.</summary>
    private void SendWheel(int delta)
    {
        _wheelRemainder += delta;
        while (Math.Abs(_wheelRemainder) >= 120)
        {
            int button = _wheelRemainder > 0 ? 4 : 5;
            _module.SendMouseButton(button, true);
            _module.SendMouseButton(button, false);
            _wheelRemainder -= Math.Sign(_wheelRemainder) * 120;
        }
    }

    private void ReleasePointerButtons()
    {
        foreach (int button in new[] { 1, 2, 3 })
            if ((_buttonsHeld & HeldBit(button)) != 0)
                _module.SendMouseButton(button, false);
        _buttonsHeld = 0;
        _wheelRemainder = 0;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }

    // ---- captured mode (3): raw input, the pointer hidden and clipped to the picture ----

    private void CaptureRelative()
    {
        if (_captured || _mouseMode != 3 || _window is not { IsActive: true } || !IsVisible
            || PresentationSource.FromVisual(this) is not HwndSource source)
            return;
        var device = new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x02, Flags = 0, Target = source.Handle };
        if (!RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
            return;
        _rawSource = source;
        source.AddHook(RawInputHook);
        _captured = true;
        CaptureMouse();
        ClipToLayer();
    }

    /// <summary>Holds the pointer inside the layer while captured (again after the window moves or resizes).</summary>
    private void ClipToLayer()
    {
        if (!_captured || ActualWidth <= 0 || ActualHeight <= 0 || PresentationSource.FromVisual(this) == null)
            return;
        Point topLeft = PointToScreen(new Point(0, 0)), bottomRight = PointToScreen(new Point(ActualWidth, ActualHeight));
        var rect = new RECT
        {
            Left = (int)Math.Ceiling(topLeft.X), Top = (int)Math.Ceiling(topLeft.Y),
            Right = (int)Math.Floor(bottomRight.X), Bottom = (int)Math.Floor(bottomRight.Y),
        };
        ClipCursor(ref rect);
    }

    private void ReleaseMouse()
    {
        if (!_captured)
            return;
        _captured = false;
        ClipCursorOff(IntPtr.Zero);
        var device = new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x02, Flags = RIDEV_REMOVE, Target = IntPtr.Zero };
        RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        _rawSource?.RemoveHook(RawInputHook);
        _rawSource = null;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        foreach (int button in _capturedButtons)
            _module.SendMouseButton(button, false);   // nothing stays held down in the game
        _capturedButtons.Clear();
    }

    private IntPtr RawInputHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_INPUT || !_captured)
            return IntPtr.Zero;
        uint headerSize = (uint)(8 + 2 * IntPtr.Size), size = 0;
        GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref size, headerSize);
        if (size == 0)
            return IntPtr.Zero;
        if (size > _rawBufferSize)
        {
            if (_rawBuffer != IntPtr.Zero)
                Marshal.FreeHGlobal(_rawBuffer);
            _rawBuffer = Marshal.AllocHGlobal((int)size);
            _rawBufferSize = size;
        }
        if (GetRawInputData(lParam, RID_INPUT, _rawBuffer, ref size, headerSize) != size
            || Marshal.ReadInt32(_rawBuffer) != 0)   // RIM_TYPEMOUSE
            return IntPtr.Zero;

        // RAWMOUSE after the header: usFlags, (pad), usButtonFlags, usButtonData, ulRawButtons, lLastX, lLastY
        IntPtr mouse = _rawBuffer + (int)headerSize;
        ushort flags = (ushort)Marshal.ReadInt16(mouse, 0);
        ushort buttonFlags = (ushort)Marshal.ReadInt16(mouse, 4);
        short buttonData = Marshal.ReadInt16(mouse, 6);
        int dx = Marshal.ReadInt32(mouse, 12), dy = Marshal.ReadInt32(mouse, 16);

        if ((flags & MOUSE_MOVE_ABSOLUTE) == 0 && (dx != 0 || dy != 0))
            _module.SendMouseMove(dx, dy);   // (absolute devices, a pen or a remote desktop, don't do mouselook)
        foreach (var (down, up, button) in RawButtons)
        {
            if ((buttonFlags & down) != 0 && _capturedButtons.Add(button))
                _module.SendMouseButton(button, true);
            if ((buttonFlags & up) != 0 && _capturedButtons.Remove(button))
                _module.SendMouseButton(button, false);
        }
        if ((buttonFlags & RI_MOUSE_WHEEL) != 0)
            SendWheel(buttonData);
        return IntPtr.Zero;
    }

    /// <summary>The window lost focus or the layer went away: give the mouse back and let go of held buttons.</summary>
    private void MouseLost()
    {
        ReleaseMouse();
        ReleasePointerButtons();
    }

    /// <summary>The window became active again: an exclusive game in captured mode takes the mouse straight back.</summary>
    private void MouseRegained()
    {
        if (_mouseMode == 3 && _exclusiveInput && IsMouseOver)
            CaptureRelative();
    }

    private void FreeMouse()
    {
        MouseLost();
        if (_rawBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_rawBuffer);
            _rawBuffer = IntPtr.Zero;
            _rawBufferSize = 0;
        }
    }
}
