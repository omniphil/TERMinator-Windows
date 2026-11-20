using System.Diagnostics;
using System.Text;
using TERMinator.Windows.RainwireWm;

namespace RainwireWmHarness;

/// <summary>
/// Rainwire's window protocol end to end, against a real Rainwire server. wmpipe.exe (a tiny SSH client, beside this
/// harness or in %TEMP%) carries the session's bytes; this plays TERMinator's part: it answers the connect probe as
/// TERMinator and native/wm_bridge.c do (CTerm device attributes, TRACE Info, Rainwire:WM Info with channels=0 and
/// framed=1, a CP437 cursor report), feeds the Rainwire:WM messages to the real WmSession, and drives the desk:
/// signup, the first window, Resized, typing, a title change, Launch, a drag and drop, closing and logging off.
/// </summary>
static class Live
{
    private static readonly object Lock = new();
    private static readonly StringBuilder MainText = new();   // what the main channel showed, for waiting on prompts
    private static WmSession _session = null!;
    private static Stream _toServer = null!;
    private static int _fails;

    public static async Task<int> Run(string host, int port)
    {
        string pipe = Path.Combine(AppContext.BaseDirectory, "wmpipe.exe");
        if (!File.Exists(pipe))
            pipe = Path.Combine(Path.GetTempPath(), "wmpipe.exe");
        var psi = new ProcessStartInfo(pipe, $"{host}:{port} new 120 40")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        _toServer = proc.StandardInput.BaseStream;
        _session = new WmSession(b => Send(b));
        var log = new List<string>();
        _session.Started += () => log.Add("Hello " + _session.Mode);
        _session.Opened += w => log.Add($"Open {w.Id} {w.Title} {w.Terminal.Width}x{w.Terminal.Height} {w.State}");
        _session.TitleChanged += w => log.Add($"Title {w.Id} {w.Title}");
        _session.Closed += id => log.Add($"Close {id}");
        _session.Ended += () => log.Add("Bye");
        string? dragLabel = null;
        bool? dragOk = null;
        _session.DragInfo += (id, ok, label) =>
        {
            dragOk = ok;
            dragLabel = label;
        };

        var reader = new Thread(() => ReadLoop(proc.StandardOutput.BaseStream)) { IsBackground = true };
        reader.Start();

        Console.WriteLine("live: signing up");
        Check(await WaitMain("New account", 15), "signup form");
        string handle = "Tester" + Random.Shared.Next(1000, 9999);   // a new account each run
        Send(Encoding.ASCII.GetBytes($"{handle}\tlive-pass-99\tlive-pass-99\r"));
        Check(await WaitMain("Welcome", 10), "welcome after signup");
        Send("\r"u8.ToArray());            // the welcome dialog
        await Task.Delay(1500);
        Send(" "u8.ToArray());             // the home page, or a new-mail prompt
        await Task.Delay(1500);
        if (!Active())
        {
            Send("n"u8.ToArray());         // "read it now?" for the welcome letter: later
            await Task.Delay(1500);
        }
        Check(await Wait(() => _session.Active, 15), "Hello: the desk starts in client-drawn mode");
        Check(_session.Mode == "framed", "framed mode, since the terminal said channels=0");
        Check(await Wait(() => _session.Items.Any(i => i.Id == "logoff"), 5),
            "start menu items: " + string.Join(", ", _session.Items.Select(i => $"{i.Id}={i.Label}")));

        Check(await Wait(() => _session.Windows.Count >= 1, 10), "the first window opens");
        var first = _session.Windows.Values.FirstOrDefault();
        if (first == null)
            return Finish(proc, log);
        Check(await Wait(() => Screen(first).Contains("Main Menu"), 10), "its screen arrives in Data messages and draws");
        Console.WriteLine($"live: window {first.Id} \"{first.Title}\" {first.Terminal.Width}x{first.Terminal.Height} {first.State}");

        // The user resizes it: one Resized, and the app redraws at the new size
        int before = first.Terminal.Version;
        _session.Resized(first.Id, 90, 26);
        Check(await Wait(() => first.Terminal.Version > before && Screen(first).Contains("Main Menu"), 10)
              && first.Terminal.Width == 90 && first.Terminal.Height == 26, "Resized: the app redraws at 90x26");
        Check(RowsWithin(first, 90), "nothing drawn past the new width");

        // Typing into the window: W opens Who's online in it, and its title follows
        _session.Focused(first.Id);
        _session.Input(first.Id, "W"u8);
        Check(await Wait(() => Screen(first).Contains(handle), 10), "Input: keys reach the window's app");
        Check(await Wait(() => first.Title.Contains("online", StringComparison.OrdinalIgnoreCase), 5),
            $"Title follows the app (now \"{first.Title}\")");

        // Drag the caller's own name out of Who's online and drop it on the desktop: a letter opens
        var (dx, dy) = Find(first, handle);
        Check(dx >= 0, $"{handle} is listed");
        int windowsBefore = _session.Windows.Count;
        _session.Drag(first.Id, dx, dy);
        Check(await Wait(() => dragOk != null, 5) && dragOk == true, $"DragInfo ok with a label (\"{dragLabel}\")");
        _session.Drop(first.Id, dx, dy, 0, 0, 0);
        Check(await Wait(() => _session.Windows.Count > windowsBefore, 10), "Drop on the desktop opens a new window");
        var letter = _session.Windows.Values.FirstOrDefault(w => w.Id != first.Id);
        if (letter != null)
        {
            Check(await Wait(() => Screen(letter).Length > 0, 10), $"the dropped window draws (\"{letter.Title}\")");
            _session.RequestClose(letter.Id);
            Check(await Wait(() => !_session.Windows.ContainsKey(letter.Id), 10), "close button: the board closes it");
        }

        // A start menu choice opens another window
        var item = _session.Items.FirstOrDefault(i => i.Id != "logoff" && i.Id != "new");
        if (item != null)
        {
            int count = _session.Windows.Count;
            _session.Launch(item.Id);
            Check(await Wait(() => _session.Windows.Count > count, 10), $"Launch {item.Id} opens a window");
        }
        _session.Moved(first.Id, 3, 2);
        _session.SetState(first.Id, "max");

        // Log off from the start menu: Bye
        _session.Launch("logoff");
        Check(await Wait(() => !_session.Active, 15), "Launch logoff: Bye ends the desk");
        Check(await WaitMain("Thanks for calling", 10), "the goodbye screen follows on the main channel");
        return Finish(proc, log);
    }

    private static bool Active() => _session.Active;

    private static int Finish(Process proc, List<string> log)
    {
        Console.WriteLine("live: messages seen: " + string.Join(" | ", log));
        try
        {
            if (!proc.WaitForExit(5000))
                proc.Kill();
        }
        catch (InvalidOperationException) { }
        Console.WriteLine(_fails == 0 ? "live: all passed" : $"live: {_fails} FAILED");
        return _fails;
    }

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
        if (!ok)
            _fails++;
    }

    private static void Send(byte[] b)
    {
        lock (_toServer)
        {
            _toServer.Write(b);
            _toServer.Flush();
        }
    }

    private static string Screen(WmWindow w)
    {
        lock (Lock)
            return w.Terminal.Text();
    }

    private static bool RowsWithin(WmWindow w, int width)
    {
        lock (Lock)
            return Enumerable.Range(0, w.Terminal.Height).All(y => w.Terminal.RowText(y).Length <= width);
    }

    private static (int, int) Find(WmWindow w, string text)
    {
        lock (Lock)
        {
            for (int y = 0; y < w.Terminal.Height; y++)
            {
                int x = w.Terminal.RowText(y).IndexOf(text, StringComparison.Ordinal);
                if (x >= 0)
                    return (x, y);
            }
        }
        return (-1, -1);
    }

    private static async Task<bool> Wait(Func<bool> done, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            lock (Lock)
                if (done())
                    return true;
            await Task.Delay(50);
        }
        lock (Lock)
            return done();
    }

    private static Task<bool> WaitMain(string text, int seconds) => Wait(() => MainText.ToString().Contains(text), seconds);

    /// <summary>The terminal's side of the main channel: probe answers, APC routing, and printable text kept.</summary>
    private static void ReadLoop(Stream s)
    {
        var buf = new byte[65536];
        var apc = new List<byte>();
        int state = 0;   // 0 text, 1 after ESC, 2 in APC, 3 APC saw ESC, 4 in CSI
        var csi = new StringBuilder();
        while (true)
        {
            int n;
            try
            {
                n = s.Read(buf, 0, buf.Length);
            }
            catch (IOException)
            {
                return;
            }
            if (n <= 0)
                return;
            lock (Lock)
            {
                for (int i = 0; i < n; i++)
                {
                    byte c = buf[i];
                    switch (state)
                    {
                        case 0:
                            if (c == 0x1b)
                                state = 1;
                            else if (c >= 0x20 && c < 0x7f)
                                MainText.Append((char)c);
                            else if (c == '\r' || c == '\n')
                                MainText.Append(' ');
                            break;
                        case 1:
                            if (c == '_')
                            {
                                apc.Clear();
                                state = 2;
                            }
                            else if (c == '[')
                            {
                                csi.Clear();
                                state = 4;
                            }
                            else
                                state = 0;
                            break;
                        case 2:
                            if (c == 0x1b)
                                state = 3;
                            else
                                apc.Add(c);
                            break;
                        case 3:
                            if (c == '\\')
                            {
                                state = 0;
                                Apc(apc.ToArray());
                            }
                            else
                            {
                                apc.Add(0x1b);
                                apc.Add(c);
                                state = 2;
                            }
                            break;
                        case 4:
                            if (c >= 0x40 && c <= 0x7e)
                            {
                                state = 0;
                                Csi(csi.ToString(), (char)c);
                            }
                            else
                                csi.Append((char)c);
                            break;
                    }
                }
                if (MainText.Length > 200000)
                    MainText.Remove(0, 100000);
            }
        }
    }

    private static void Csi(string p, char final)
    {
        // What TERMinator's cterm answers in the connect probe
        if (final == 'c' && p.Length == 0)
            Send("\x1b[=67;84;101;114;109;1;332c"u8.ToArray());
        else if (final == 't' && p == "16")
            Send("\x1b[6;16;8t"u8.ToArray());
        else if (final == 'n' && p == "6")
            Send("\x1b[1;4R"u8.ToArray());   // the probe's U+2500 took three CP437 cells: CP437
    }

    private static void Apc(byte[] body)
    {
        string s = Encoding.Latin1.GetString(body);
        if (s == "TERMinator:TRACE;Query")
            Send("\x1b_TERMinator:TRACE;Info;v=1;wasm=1;audio=1;mouse=1;text=1;bin=1;import=1\x1b\\"u8.ToArray());
        else if (s == "Rainwire:WM;Query")
            Send("\x1b_Rainwire:WM;Info;v=1;channels=0;framed=1\x1b\\"u8.ToArray());   // as native/wm_bridge.c
        else if (s.StartsWith("Rainwire:WM;"))
            _session.Handle(body.AsSpan(12));
    }
}
