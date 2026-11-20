using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TERMinator.Windows.Services;

/// <summary>
/// The board's OSC 777 notifications as Windows notifications (PORT_TO_MAC_LINUX.md 12.72, Rainwire
/// docs/CLIENT_CAPS.md "Notifications"). Plain Shell_NotifyIcon balloons, which Windows 10/11 shows as toasts: no
/// package, no AppUserModelID or Start-menu shortcut needed. The tray icon only exists while a notification is unseen:
/// it's added for the first one and removed when the window comes to front. Clicking the notification (or the icon)
/// brings the window back. At most one is shown every 5 seconds; one arriving inside that wait replaces the one
/// waiting, and the latest is shown when the wait is over. UI thread only.
/// </summary>
public sealed class BoardNotifier : IDisposable
{
    /// <summary>The 5 s between two notifications (CLIENT_CAPS.md).</summary>
    private const long MinGapMs = 5000;

    private const uint IconId = 1;
    private const int CallbackMessage = 0x8000 + 0x72;    // WM_APP + 0x72 (12.72)

    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    private const uint NIIF_USER = 0x04, NIIF_LARGE_ICON = 0x20;
    private const uint NOTIFYICON_VERSION_4 = 4;
    private const int NIN_SELECT = 0x400, NIN_KEYSELECT = 0x401, NIN_BALLOONUSERCLICK = 0x405;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATAW data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int index, IntPtr[]? large, IntPtr[]? small, uint icons);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    private readonly Window _window;
    private readonly Func<bool> _suppress;
    private readonly Action _bringToFront;
    private readonly DispatcherTimer _gapTimer;
    private readonly uint _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");

    private HwndSource? _source;
    private IntPtr _smallIcon, _largeIcon;
    private bool _iconAdded;
    private long _lastShown = -MinGapMs;                  // Environment.TickCount64 of the last one shown
    private (string Title, string Body)? _waiting;

    /// <param name="window">The window the notification brings back (its handle receives the tray messages).</param>
    /// <param name="suppress">True while a notification must not be shown: the session is on screen in the active
    /// window (checked again when a waiting one's turn comes).</param>
    /// <param name="bringToFront">Restores and activates the window and shows the session.</param>
    public BoardNotifier(Window window, Func<bool> suppress, Action bringToFront)
    {
        _window = window;
        _suppress = suppress;
        _bringToFront = bringToFront;
        _gapTimer = new DispatcherTimer(DispatcherPriority.Normal, window.Dispatcher);
        _gapTimer.Tick += (_, _) =>
        {
            _gapTimer.Stop();
            if (_waiting is { } note)
            {
                _waiting = null;
                Post(note.Title, note.Body);
            }
        };
        // Back in front: the notification has done its job
        window.Activated += (_, _) => RemoveIcon();
        window.Closed += (_, _) => Dispose();
    }

    /// <summary>A notification from the board (title already filled in with the board's name when it was empty).</summary>
    public void Post(string title, string body)
    {
        if (_suppress())
            return;
        long sinceLast = Environment.TickCount64 - _lastShown;
        if (sinceLast < MinGapMs || _gapTimer.IsEnabled)
        {
            // Inside the 5 s: this one replaces any waiting, and is shown when the gap is over
            _waiting = (title, body);
            if (!_gapTimer.IsEnabled)
            {
                _gapTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, MinGapMs - sinceLast));
                _gapTimer.Start();
            }
            return;
        }
        if (Show(title, body))
            _lastShown = Environment.TickCount64;
    }

    /// <summary>The call ended: forget the one waiting (the native side drops its queue too).</summary>
    public void Reset()
    {
        _gapTimer.Stop();
        _waiting = null;
    }

    public void Dispose()
    {
        Reset();
        RemoveIcon();
        _source?.RemoveHook(Hook);
        _source = null;
        if (_smallIcon != IntPtr.Zero) DestroyIcon(_smallIcon);
        if (_largeIcon != IntPtr.Zero) DestroyIcon(_largeIcon);
        _smallIcon = _largeIcon = IntPtr.Zero;
    }

    private bool Show(string title, string body)
    {
        if (!EnsureIcon())
            return false;
        var data = NewData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = Fit(title, 63);
        data.szInfo = Fit(body.Length == 0 ? " " : body, 255);   // an empty szInfo would remove the balloon instead
        data.dwInfoFlags = NIIF_USER | (_largeIcon != IntPtr.Zero ? NIIF_LARGE_ICON : 0);
        data.hBalloonIcon = _largeIcon != IntPtr.Zero ? _largeIcon : _smallIcon;
        if (Shell_NotifyIconW(NIM_MODIFY, ref data))
            return true;
        // Explorer restarted meanwhile and took the icon with it: add it again and retry once
        _iconAdded = false;
        return EnsureIcon() && Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private bool EnsureIcon()
    {
        if (_iconAdded)
            return true;
        if (_source == null)
        {
            IntPtr hwnd = new WindowInteropHelper(_window).Handle;
            if (hwnd == IntPtr.Zero || HwndSource.FromHwnd(hwnd) is not { } source)
                return false;
            _source = source;
            _source.AddHook(Hook);
        }
        if (_smallIcon == IntPtr.Zero)
            LoadIcons();

        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _smallIcon;
        data.szTip = "TERMinator";
        if (!Shell_NotifyIconW(NIM_ADD, ref data))
        {
            // Still there from before Explorer lost track of it: take it away and add it fresh
            Shell_NotifyIconW(NIM_DELETE, ref data);
            if (!Shell_NotifyIconW(NIM_ADD, ref data))
                return false;
        }
        data.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIconW(NIM_SETVERSION, ref data);
        _iconAdded = true;
        return true;
    }

    private void RemoveIcon()
    {
        if (!_iconAdded)
            return;
        var data = NewData();
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _iconAdded = false;
    }

    private NOTIFYICONDATAW NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _source?.Handle ?? IntPtr.Zero,
        uID = IconId,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    /// <summary>The exe's own icon (ApplicationIcon), small for the tray and large for the notification.</summary>
    private void LoadIcons()
    {
        if (Environment.ProcessPath is not { } exe)
            return;
        var large = new IntPtr[1];
        var small = new IntPtr[1];
        if (ExtractIconExW(exe, 0, large, small, 1) > 0)
        {
            _largeIcon = large[0];
            _smallIcon = small[0] != IntPtr.Zero ? small[0] : large[0];
            if (_smallIcon == _largeIcon)
                _largeIcon = IntPtr.Zero;   // destroyed once, as the small one
        }
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            // NOTIFYICON_VERSION_4: the event is the low word of lParam
            int ev = (int)(lParam.ToInt64() & 0xFFFF);
            if (ev is NIN_BALLOONUSERCLICK or NIN_SELECT or NIN_KEYSELECT)
            {
                RemoveIcon();
                _bringToFront();
            }
            handled = true;
        }
        else if (_taskbarCreated != 0 && msg == (int)_taskbarCreated)
        {
            // Explorer restarted: its tray no longer has the icon
            _iconAdded = false;
        }
        return IntPtr.Zero;
    }

    /// <summary>Cuts to the shell's field size (characters, the NUL not counted) without splitting a surrogate pair.</summary>
    private static string Fit(string s, int max)
    {
        if (s.Length <= max)
            return s;
        int n = max;
        if (char.IsHighSurrogate(s[n - 1]))
            n--;
        return s[..n];
    }
}
