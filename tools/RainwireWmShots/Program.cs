// Draws Rainwire's client-drawn windows offscreen, from a live Rainwire session, and saves screenshots: the real
// RainwireDeskLayer, frames and surfaces (linked from the app), fed by the real WmSession on the UI thread as
// RainwireDesk does, over a stand-in for the main screen. wmpipe.exe (beside this, or in %TEMP%) carries the SSH
// session; this answers the connect probe as TERMinator and native/wm_bridge.c do.
//   RainwireWmShots <host> <port> <output folder>

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TERMinator.Windows.RainwireWm;
using TERMinator.Windows.Services;

namespace RainwireWmShots;

static class Program
{
    private static readonly ConcurrentQueue<byte[]> Incoming = new();
    private static Stream _toServer = null!;
    private static WmSession _session = null!;
    private static readonly StringBuilder MainText = new();
    private static int _state;
    private static readonly List<byte> Apc = new();
    private static readonly StringBuilder CsiParams = new();
    private static int _fails;

    [STAThread]
    static int Main(string[] args)
    {
        string host = args[0], outDir = args[2];
        int port = int.Parse(args[1]);
        Directory.CreateDirectory(outDir);

        // The app's layout in miniature: the main screen (120x40 cells of 8x16) with the desk layer over it
        var root = new Grid { Width = 960, Height = 640, Background = Brushes.Black };
        var mainScreen = new Border { Width = 960, Height = 640, Background = new SolidColorBrush(Color.FromRgb(0x0a, 0x0f, 0x1f)) };
        var hostGrid = new Grid();
        root.Children.Add(mainScreen);
        root.Children.Add(hostGrid);

        _session = new WmSession(b => Send(b));
        WmFont? font = null;
        _session.Started += () =>
        {
            var buf = new byte[256 * 32 + 2];
            int len = NativeBridge.syncterm_get_font_bitmap(buf, buf.Length);
            font = new WmFont { Data = buf[2..len], Height = buf[1] };
        };
        var layer = new RainwireDeskLayer(_session, () => mainScreen, () => { }, () => font);
        hostGrid.Children.Add(layer);
        root.Measure(new Size(960, 640));
        root.Arrange(new Rect(0, 0, 960, 640));

        string pipe = Path.Combine(AppContext.BaseDirectory, "wmpipe.exe");
        if (!File.Exists(pipe))
            pipe = Path.Combine(Path.GetTempPath(), "wmpipe.exe");
        var proc = Process.Start(new ProcessStartInfo(pipe, $"{host}:{port} new 120 40")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        _toServer = proc.StandardInput.BaseStream;
        new Thread(() =>
        {
            var b = new byte[65536];
            int n;
            while ((n = proc.StandardOutput.BaseStream.Read(b, 0, b.Length)) > 0)
                Incoming.Enqueue(b[..n]);
        }) { IsBackground = true }.Start();

        // As RainwireDesk: everything from the board handled on the UI thread, on a timer
        var poll = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(15) };
        poll.Tick += (_, _) =>
        {
            while (Incoming.TryDequeue(out var chunk))
                foreach (byte c in chunk)
                    Step(c);
        };
        poll.Start();

        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            try
            {
                await Script(root, layer, outDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine("error: " + ex);
                _fails++;
            }
            try { proc.Kill(); } catch (InvalidOperationException) { }
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        Dispatcher.Run();
        Console.WriteLine(_fails == 0 ? "shots: all passed" : $"shots: {_fails} FAILED");
        return _fails == 0 ? 0 : 1;
    }

    private static async Task Script(Grid root, RainwireDeskLayer layer, string outDir)
    {
        Check(await Wait(() => MainText.ToString().Contains("New account"), 15), "signup form");
        string handle = "Shots" + Random.Shared.Next(1000, 9999);   // a new account each run
        Send(Encoding.ASCII.GetBytes($"{handle}\tshots-pass-99\tshots-pass-99\r"));
        Check(await Wait(() => MainText.ToString().Contains("Welcome"), 10), "welcome");
        Send("\r"u8.ToArray());
        await Task.Delay(1500);
        Send(" "u8.ToArray());
        await Task.Delay(1500);
        if (!_session.Active)
        {
            Send("n"u8.ToArray());
            await Task.Delay(1500);
        }
        Check(await Wait(() => _session.Active && _session.Windows.Count > 0, 15), "desk and first window");
        var frames = () => layer.Children.OfType<RainwireWindowFrame>().ToList();
        var first = frames().FirstOrDefault();
        if (first == null)
            return;
        Check(await Wait(() => first.Surface.Window.Terminal.Text().Contains("Main Menu"), 10), "first window draws");
        await Task.Delay(500);
        Shot(root, outDir, "1-first-window-maximized");
        Check(first.Restore != null, "opened maximized, as the board asked, and fitted to the desk");
        // A 120 x 40 cell main screen: every cell above the taskbar row, less the frame (a column each side, the
        // bottom row; the app's header row hides under the title row)
        Check(first.Surface.Window.Terminal.Width == 118 && first.Surface.Window.Terminal.Height == 38,
            $"maximized to the desk: {first.Surface.Window.Terminal.Width}x{first.Surface.Window.Terminal.Height} (want 118x38)");
        Check(_session.Theme.Font.Length == 0 && _session.Theme.StartText.Length > 0, "the board's theme arrived");

        // Restore it to a window, then open Who's online in it
        layer.ToggleMaximize(first);
        await Task.Delay(800);
        _session.Input(first.Id, "W"u8);
        Check(await Wait(() => first.Surface.Window.Terminal.Text().Contains(handle), 10), "Who's online");
        await Task.Delay(500);
        Shot(root, outDir, "2-restored-whos-online");

        // A second window from the start menu, on top
        var item = _session.Items.First(i => i.Id == "menu:main");
        _session.Launch(item.Id);
        Check(await Wait(() => frames().Count == 2, 10), "second window");
        var second = frames().First(f => f != first);
        Check(await Wait(() => second.Surface.Window.Terminal.Text().Contains("Main Menu"), 10), "second window draws");
        layer.MoveTo(second, 37, 7);
        Check(Canvas.GetLeft(second) == 37 * 8 && Canvas.GetTop(second) == 7 * 16, "windows sit on the main screen's cells");
        await Task.Delay(500);
        Shot(root, outDir, "3-two-windows");

        // A drag label, then minimize the second window to the taskbar
        layer.OpenMenu();
        await Task.Delay(300);
        Shot(root, outDir, "3b-start-menu");
        layer.ShowDragLabel(handle, new Point(200, 150));
        Shot(root, outDir, "4-drag-label");
        layer.HideDragLabel();
        layer.Minimize(second);
        await Task.Delay(300);
        Shot(root, outDir, "5-minimized");
        Check(second.Visibility == Visibility.Collapsed && second.Surface.Window.State == "min", "minimized");

        // Resize the first window by the grip's logic
        layer.Resize(first, 60, 20);
        Check(await Wait(() => first.Surface.Window.Terminal.Width == 60 && first.Surface.Window.Terminal.Text().Length > 0, 10), "resized to 60x20");
        await Task.Delay(800);
        Shot(root, outDir, "6-resized");

        _session.Launch("logoff");
        Check(await Wait(() => !_session.Active, 15), "Bye");
        Check(frames().Count == 0 && layer.Visibility == Visibility.Collapsed, "the desk is gone after Bye");
    }

    private static void Shot(Grid root, string dir, string name)
    {
        root.UpdateLayout();
        var bmp = new RenderTargetBitmap(960, 640, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(Path.Combine(dir, name + ".png"));
        png.Save(f);
        Console.WriteLine("  shot " + name);
    }

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
        if (!ok)
            _fails++;
    }

    private static async Task<bool> Wait(Func<bool> done, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (done())
                return true;
            await Task.Delay(50);
        }
        return done();
    }

    private static void Send(byte[] b)
    {
        _toServer.Write(b);
        _toServer.Flush();
    }

    // The terminal's side of the main channel, as in the harness's Live test
    private static void Step(byte c)
    {
        switch (_state)
        {
            case 0:
                if (c == 0x1b)
                    _state = 1;
                else if (c >= 0x20 && c < 0x7f)
                    MainText.Append((char)c);
                break;
            case 1:
                if (c == '_')
                {
                    Apc.Clear();
                    _state = 2;
                }
                else if (c == '[')
                {
                    CsiParams.Clear();
                    _state = 4;
                }
                else
                    _state = 0;
                break;
            case 2:
                if (c == 0x1b)
                    _state = 3;
                else
                    Apc.Add(c);
                break;
            case 3:
                if (c == '\\')
                {
                    _state = 0;
                    string s = Encoding.Latin1.GetString(Apc.ToArray());
                    if (s == "TERMinator:TRACE;Query")
                        Send("\x1b_TERMinator:TRACE;Info;v=1;wasm=1;audio=1;mouse=1;text=1;bin=1;import=1\x1b\\"u8.ToArray());
                    else if (s == "Rainwire:WM;Query")
                        Send("\x1b_Rainwire:WM;Info;v=1;channels=0;framed=1\x1b\\"u8.ToArray());
                    else if (s.StartsWith("Rainwire:WM;"))
                        _session.Handle(Apc.ToArray().AsSpan(12));
                }
                else
                {
                    Apc.Add(0x1b);
                    Apc.Add(c);
                    _state = 2;
                }
                break;
            case 4:
                if (c >= 0x40 && c <= 0x7e)
                {
                    _state = 0;
                    string p = CsiParams.ToString();
                    if (c == 'c' && p.Length == 0)
                        Send("\x1b[=67;84;101;114;109;1;332c"u8.ToArray());
                    else if (c == 't' && p == "16")
                        Send("\x1b[6;16;8t"u8.ToArray());
                    else if (c == 'n' && p == "6")
                        Send("\x1b[1;4R"u8.ToArray());
                }
                else
                    CsiParams.Append((char)c);
                break;
        }
    }
}
