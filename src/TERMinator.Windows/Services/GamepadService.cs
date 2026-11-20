using System.Runtime.InteropServices;

namespace TERMinator.Windows.Services;

/// <summary>
/// Gamepads for TRACE modules: up to four Xbox-style controllers (XInput, which also covers most modern pads through
/// their Xbox mode or Steam Input). Polls while a module is running and reports changes as the engine contract's pad
/// events (engine_contract.h TE_IN_PAD_*): buttons in SDL GameController order, sticks with down/right positive,
/// triggers 0..32767, and pads coming and going. While TERMinator isn't the active window the pads read as
/// released and centred (and stop rumbling), so a game in the background never sees input meant for another app.
/// Events are raised on the polling thread.
/// </summary>
public sealed class GamepadService : IDisposable
{
    public const int MaxPads = 4;
    private const int AxisCount = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX, ThumbLY, ThumbRX, ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputVibration
    {
        public ushort LeftMotorSpeed;
        public ushort RightMotorSpeed;
    }

    [DllImport("xinput1_4.dll")]
    private static extern int XInputGetState(int userIndex, out XInputState state);

    [DllImport("xinput1_4.dll")]
    private static extern int XInputSetState(int userIndex, ref XInputVibration vibration);

    private const int ErrorSuccess = 0;

    /// <summary>XInput button bits and the contract's button numbers (TE_PAD_BUTTON_*).</summary>
    private static readonly (ushort Mask, int Button)[] ButtonMap =
    [
        (0x1000, 0), (0x2000, 1), (0x4000, 2), (0x8000, 3),   // A B X Y
        (0x0020, 4), (0x0010, 6),                             // Back, Start (Guide isn't in public XInput)
        (0x0040, 7), (0x0080, 8), (0x0100, 9), (0x0200, 10),  // stick clicks, shoulders
        (0x0001, 11), (0x0002, 12), (0x0004, 13), (0x0008, 14), // d-pad up, down, left, right
    ];

    /// <summary>What was last reported for one pad.</summary>
    private sealed class PadState
    {
        public bool Connected;
        public ushort Buttons;
        public readonly int[] Axes = new int[AxisCount];
        public long RumbleUntil;   // Environment.TickCount64; 0 = not rumbling
        public long NextProbe;     // when to look for it again while unplugged (XInput is slow on empty slots)
    }

    private readonly PadState[] _pads = [new(), new(), new(), new()];
    private readonly object _lock = new();
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _active = true;
    private bool _available = true;

    /// <summary>A pad was plugged in (true) or removed.</summary>
    public event Action<int, bool>? DeviceChanged;

    /// <summary>pad, button (TE_PAD_BUTTON_*), pressed.</summary>
    public event Action<int, int, bool>? ButtonChanged;

    /// <summary>pad, axis (TE_PAD_AXIS_*), value.</summary>
    public event Action<int, int, int>? AxisChanged;

    /// <summary>Whether TERMinator is the active window. While it isn't, pads read as released and centred.</summary>
    public bool Active
    {
        get => _active;
        set
        {
            _active = value;
            if (!value)
                StopAllRumble();
        }
    }

    /// <summary>Starts polling (a module is running).</summary>
    public void Start()
    {
        if (_running || !_available)
            return;
        _running = true;
        _thread = new Thread(Poll) { IsBackground = true, Name = "TRACE gamepads" };
        _thread.Start();
    }

    /// <summary>Stops polling (no module is running): stops any rumble and forgets the pads.</summary>
    public void Stop()
    {
        if (!_running)
            return;
        _running = false;
        _thread?.Join(500);
        _thread = null;
        StopAllRumble();
        lock (_lock)
        {
            for (int i = 0; i < MaxPads; i++)
                _pads[i] = new PadState();
        }
    }

    /// <summary>
    /// Tells a module that has just started about the pads already plugged in and how they are held right now,
    /// through the given callbacks (device, button, axis).
    /// </summary>
    public void Replay(Action<int, bool> device, Action<int, int, bool> button, Action<int, int, int> axis)
    {
        lock (_lock)
        {
            for (int pad = 0; pad < MaxPads; pad++)
            {
                var state = _pads[pad];
                if (!state.Connected)
                    continue;
                device(pad, true);
                foreach (var (mask, number) in ButtonMap)
                    if ((state.Buttons & mask) != 0)
                        button(pad, number, true);
                for (int a = 0; a < AxisCount; a++)
                    if (state.Axes[a] != 0)
                        axis(pad, a, state.Axes[a]);
            }
        }
    }

    /// <summary>Rumbles a pad: low (heavy) and high (light) motors 0..32767 for ms milliseconds; 0 ms stops it.</summary>
    public void Rumble(int pad, int low, int high, int ms)
    {
        if (!_available || pad < 0 || pad >= MaxPads || (!_active && ms > 0))
            return;
        var vibration = new XInputVibration
        {
            LeftMotorSpeed = (ushort)Math.Clamp(low * 2, 0, 65535),
            RightMotorSpeed = (ushort)Math.Clamp(high * 2, 0, 65535),
        };
        if (ms <= 0)
            vibration = default;
        try
        {
            if (XInputSetState(pad, ref vibration) != ErrorSuccess)
                return;
        }
        catch (DllNotFoundException) { _available = false; return; }
        lock (_lock)
            _pads[pad].RumbleUntil = ms > 0 ? Environment.TickCount64 + ms : 0;
    }

    private void StopAllRumble()
    {
        for (int pad = 0; pad < MaxPads; pad++)
        {
            bool rumbling;
            lock (_lock)
                rumbling = _pads[pad].RumbleUntil != 0;
            if (rumbling)
                Rumble(pad, 0, 0, 0);
        }
    }

    private static int Stick(short value) => value;

    /// <summary>XInput's Y axes point up; the contract's point down (as SDL's do).</summary>
    private static int StickY(short value) => Math.Clamp(-(int)value, short.MinValue, short.MaxValue);

    private static int Trigger(byte value) => value * 32767 / 255;

    private void Poll()
    {
        var reported = new List<Action>();
        while (_running)
        {
            long now = Environment.TickCount64;
            reported.Clear();
            lock (_lock)
            {
                for (int pad = 0; pad < MaxPads; pad++)
                {
                    var state = _pads[pad];
                    if (!state.Connected && now < state.NextProbe)
                        continue;
                    XInputState raw;
                    int result;
                    try
                    {
                        result = XInputGetState(pad, out raw);
                    }
                    catch (DllNotFoundException)
                    {
                        _available = false;
                        _running = false;
                        return;
                    }

                    if (result != ErrorSuccess)
                    {
                        state.NextProbe = now + 1000;
                        if (state.Connected)
                        {
                            // Unplugged: let go of everything it was holding, then say it's gone
                            ReportChanges(pad, state, 0, new int[AxisCount], reported);
                            state.Connected = false;
                            int p = pad;
                            reported.Add(() => DeviceChanged?.Invoke(p, false));
                        }
                        continue;
                    }
                    if (!state.Connected)
                    {
                        state.Connected = true;
                        int p = pad;
                        reported.Add(() => DeviceChanged?.Invoke(p, true));
                    }

                    var g = raw.Gamepad;
                    ushort buttons = _active ? g.Buttons : (ushort)0;
                    int[] axes = _active
                        ? [Stick(g.ThumbLX), StickY(g.ThumbLY), Stick(g.ThumbRX), StickY(g.ThumbRY),
                           Trigger(g.LeftTrigger), Trigger(g.RightTrigger)]
                        : new int[AxisCount];
                    ReportChanges(pad, state, buttons, axes, reported);

                    if (state.RumbleUntil != 0 && now >= state.RumbleUntil)
                    {
                        var stop = default(XInputVibration);
                        XInputSetState(pad, ref stop);
                        state.RumbleUntil = 0;
                    }
                }
            }
            foreach (var report in reported)
                report();
            Thread.Sleep(4);   // ~250 checks a second: well under a frame of lag
        }
    }

    /// <summary>Queues the button and axis changes since the last report (called under the lock).</summary>
    private void ReportChanges(int pad, PadState state, ushort buttons, int[] axes, List<Action> reported)
    {
        ushort changed = (ushort)(buttons ^ state.Buttons);
        foreach (var (mask, number) in ButtonMap)
        {
            if ((changed & mask) == 0)
                continue;
            bool pressed = (buttons & mask) != 0;
            int b = number;
            reported.Add(() => ButtonChanged?.Invoke(pad, b, pressed));
        }
        state.Buttons = buttons;

        for (int a = 0; a < AxisCount; a++)
        {
            int value = axes[a], old = state.Axes[a];
            // Sticks jitter by a few counts at rest: skip changes too small to matter, but always report reaching
            // the centre or an end, so a released stick reads exactly 0
            bool edge = value == 0 || value == short.MaxValue || value == short.MinValue;
            if (value == old || (!edge && Math.Abs(value - old) < 128))
                continue;
            state.Axes[a] = value;
            int axis = a;
            reported.Add(() => AxisChanged?.Invoke(pad, axis, value));
        }
    }

    public void Dispose() => Stop();
}
