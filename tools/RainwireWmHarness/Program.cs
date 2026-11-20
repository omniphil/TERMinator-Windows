// Tests for Rainwire's window protocol layer (src/TERMinator.Windows/RainwireWm): the message codec against
// Rainwire's own Go encoder (testdata/wmproto-vectors.txt, made from Rainwire's internal/wmproto), the window
// terminal, and the session model. "live <host> <port>" also runs the protocol end to end against a real Rainwire
// server through wmpipe.exe (see Live.cs).

using System.Text;
using RainwireWmHarness;
using TERMinator.Windows.RainwireWm;
using TERMinator.Windows.Controls;

int fails = 0, passes = 0;

void Check(bool ok, string what)
{
    if (ok)
        passes++;
    else
    {
        fails++;
        Console.WriteLine("FAIL: " + what);
    }
}

// ---- codec, against Rainwire's own encodings ----
string vectors = Path.Combine(AppContext.BaseDirectory, "testdata", "wmproto-vectors.txt");
foreach (string line in File.ReadAllLines(vectors))
{
    var cols = line.Split('\t');
    if (cols[0] == "BAD")
    {
        byte[] bad = Convert.FromBase64String(cols[1]);
        Check(WmMessage.Parse(bad) == null, "refuses " + Encoding.UTF8.GetString(bad));
        continue;
    }
    byte[] wire = Convert.FromBase64String(cols[0]);
    var parts = cols[1].Split('|');
    var kv = new List<string>();
    bool validUtf8 = true;
    foreach (string p in parts.Skip(1))
    {
        int eq = p.IndexOf('=');
        byte[] raw = Convert.FromBase64String(p[(eq + 1)..]);
        try
        {
            kv.Add(p[..eq]);
            kv.Add(new UTF8Encoding(false, true).GetString(raw));
        }
        catch (DecoderFallbackException)
        {
            validUtf8 = false;
            kv.Add(Encoding.UTF8.GetString(raw));
        }
    }
    var msg = new WmMessage(parts[0], kv.ToArray());
    if (validUtf8)
        Check(msg.Encode().AsSpan().SequenceEqual(wire), $"encodes {parts[0]} exactly as Rainwire does");

    // Parse what Rainwire sent, as the native bridge hands it over: APC body without ESC _ and ESC \
    byte[] body = wire[2..^2];
    var back = WmMessage.Parse(body);
    Check(back != null && back.Verb == parts[0], $"parses Rainwire's {parts[0]}");
    if (back != null && validUtf8)
        for (int i = 0; i + 1 < kv.Count; i += 2)
            Check(back.Get(kv[i]) == kv[i + 1], $"{parts[0]} {kv[i]} round trip");
    // Without the prefix too, as native/wm_bridge.c queues it
    Check(WmMessage.Parse(body[12..])?.Verb == parts[0], $"parses {parts[0]} without its prefix");
}
{
    var m = WmMessage.Parse("Open;id=12;w=100;h=-7;n=123456;s=+5");
    Check(m != null && m.TryInt("id", out int id) && id == 12, "TryInt");
    Check(m != null && m.TryInt("h", out int h) && h == -7, "TryInt negative");
    Check(m != null && !m.TryInt("n", out _), "TryInt out of range");
    Check(m != null && !m.TryInt("missing", out _), "TryInt missing");
    var chunks = WmMessage.DataMessages("Input", 4, new byte[5000]);
    Check(chunks.Count == 3 && chunks.All(c => c.Data()!.Length <= WmMessage.MaxData)
          && chunks.Sum(c => c.Data()!.Length) == 5000, "Input splits at 2048 bytes");
    Check(WmMessage.Parse("Data;id=1;b64=!!!")?.Data() == null, "bad base64 gives no data");
    Check(WmMessage.Parse(new byte[WmMessage.MaxLen + 1]) == null, "oversized refused");
}

// ---- CP437 ----
Check(Cp437.ToChar(0xB3) == '│' && Cp437.ToChar(0xDB) == '█' && Cp437.ToChar(0x10) == '►', "CP437 table");
Check(Cp437.FromChar('é') == 0x82 && Cp437.FromChar('A') == (byte)'A' && Cp437.FromChar('€') == null, "CP437 reverse");
bool full = true;
for (int i = 0; i < 256; i++)
    full &= Cp437.ToChar((byte)i) != '\0' || i == 0;
Check(full, "CP437 table covers all 256 codes");

// ---- window terminal ----
{
    var t = new WmTerminal(40, 10);
    t.Feed(Encoding.Latin1.GetBytes("\x1b[2J\x1b[1;1H\x1b[0;38;2;90;209;255;48;2;10;15;31mMain Menu\x1b[3;5H\xb3\xc4\xda"));
    Check(t.RowText(0) == "Main Menu", "text at the top");
    Check(t[0, 0].Fg == unchecked((int)0xFF5AD1FF) && t[0, 0].Bg == unchecked((int)0xFF0A0F1F), "24-bit colour");
    Check(t.RowText(2) == "    │─┌", "CP437 box drawing and CUP");
    t.Feed("\x1b[0;1;34mX\x1b[0;44mY"u8);
    Check(t[7, 2].Fg == unchecked((int)0xFF5555FF), "bold brightens a palette colour");
    Check(t[8, 2].Bg == unchecked((int)0xFF0000AA), "ANSI background");
    t.Feed("\x1b[5;1H0123456789012345678901234567890123456789AB"u8);
    Check(t.RowText(4) == "0123456789012345678901234567890123456789" && t.RowText(5) == "AB", "wraps at the edge");
    t.Feed("\x1b[1;1H\x1b[K"u8);
    Check(t.RowText(0) == "", "erase line");
    t.Feed("\x1b[10;1Hlast\r\nscrolled"u8);
    Check(t.RowText(8) == "last" && t.RowText(9) == "scrolled", "scrolls at the bottom");
    t.Feed("\x1b[?1000h\x1b[?1006h\x1b[?25l"u8);
    Check(t.MouseReporting && t.MouseSgr && !t.CursorVisible, "mouse and cursor modes");
    t.Feed("\x1b[?1000l"u8);
    Check(!t.MouseReporting, "mouse off");
    byte[]? reply = null;
    t.Reply = b => reply = b;
    t.Feed("\x1b[3;7H\x1b[6n"u8);
    Check(reply != null && Encoding.ASCII.GetString(reply) == "\x1b[3;7R", "cursor position report");
    t.Feed("\x1b_TERMinator:TRACE;Query\x1b\\\x1b]0;title\x07ok"u8);
    Check(t.RowText(2).EndsWith("ok"), "APC and OSC are skipped");
    t.Resize(60, 20);
    Check(t.Width == 60 && t.Height == 20 && t.RowText(9) == "scrolled", "resize keeps the contents");
    t.Resize(5, 2);
    Check(t.Width == WmTerminal.MinWidth && t.Height == WmTerminal.MinHeight, "resize clamps");
    // Glyphs for C0 codes: Rainwire sends 0x10/0x11 as the CP437 triangles
    t.Feed("\x1b[1;1H\x10\x11"u8);
    Check(t[0, 0].Ch == 0x10 && t[1, 0].Ch == 0x11, "0x10 and 0x11 are glyphs");
    // A red 4x6 sixel, clear background
    t.Feed("\x1b[2;3H\x1bP0;1;0q\"1;1;4;6#1;2;100;0;0#1!4~\x1b\\"u8);
    Check(t.Pictures.Count == 1 && t.Pictures[0].Width == 4 && t.Pictures[0].Height == 6
          && t.Pictures[0].Pixels.All(p => p == unchecked((int)0xFFFF0000)) && t.Pictures[0].Col == 2 && t.Pictures[0].Row == 1,
          "sixel picture");
    t.Feed("\x1b[2J"u8);
    Check(t.Pictures.Count == 0, "clear screen drops pictures");
    // Garbage never throws
    var rnd = new Random(1);
    var junk = new byte[200000];
    rnd.NextBytes(junk);
    t.Feed(junk);
    Check(true, "random input");
}

// ---- session model ----
{
    var sent = new List<string>();
    var s = new WmSession(b => sent.Add(Encoding.UTF8.GetString(b)));
    int opened = 0, closed = 0, ended = 0, output = 0;
    s.Opened += _ => opened++;
    s.Closed += _ => closed++;
    s.Ended += () => ended++;
    s.Output += _ => output++;

    s.Handle("Open;id=1;w=80;h=25"u8);
    Check(opened == 0 && !s.Active, "nothing before Hello");
    s.Launch("x");
    Check(sent.Count == 0, "nothing sent before Hello");

    s.Handle("Hello;v=1;mode=framed"u8);
    Check(s.Active && s.Mode == "framed", "Hello");
    s.Handle("Item;id=main;key=M;label=Main Menu"u8);
    s.Handle("Item;id=logoff;key=G;label=Goodbye"u8);
    s.Handle("Item;id=main;key=M;label=again"u8);
    Check(s.Items.Count == 2 && s.Items[0].Label == "Main Menu", "Items, no duplicates");
    Check(!s.Launch("sysop") && sent.Count == 0, "Launch refuses what wasn't offered");
    Check(s.Launch("main") && sent[^1] == "\x1b_Rainwire:WM;Launch;item=main\x1b\\", "Launch");

    s.Handle("Open;id=3;title=Main Menu;x=2;y=1;w=90;h=28;state=normal"u8);
    Check(opened == 1 && s.Windows[3].Terminal.Width == 90 && s.Windows[3].Title == "Main Menu", "Open");
    s.Handle("Open;id=3;w=10;h=10"u8);
    Check(opened == 1, "a second Open for the same window is ignored");
    s.Handle("Open;id=4;w=99999;h=1"u8);
    Check(s.Windows[4].Terminal.Width == WmTerminal.MaxWidth && s.Windows[4].Terminal.Height == WmTerminal.MinHeight, "Open clamps");

    string b64 = Convert.ToBase64String(Encoding.Latin1.GetBytes("\x1b[1;1HHello \xb3"));
    s.Handle(Encoding.ASCII.GetBytes($"Data;id=3;b64={b64}"));
    Check(output == 1 && s.Windows[3].Terminal.RowText(0) == "Hello │", "Data reaches the window");
    s.Handle(Encoding.ASCII.GetBytes($"Data;id=99;b64={b64}"));
    Check(output == 1, "Data for an unknown window is ignored");
    s.Handle("Title;id=3;title=Who%3bs online"u8);
    Check(s.Windows[3].Title == "Who;s online", "Title");

    sent.Clear();
    s.Resized(3, 100, 30);
    Check(sent.Count == 1 && sent[0] == "\x1b_Rainwire:WM;Resized;id=3;w=100;h=30\x1b\\" && s.Windows[3].Terminal.Width == 100, "Resized");
    s.Resized(3, 100, 30);
    Check(sent.Count == 1, "no Resized when nothing changed");
    s.Moved(3, -2, 4);
    s.SetState(3, "max");
    s.SetState(3, "max");
    s.Focused(4);
    s.Focused(3);
    s.Focused(3);
    Check(sent.Skip(1).SequenceEqual(new[]
    {
        "\x1b_Rainwire:WM;Moved;id=3;x=-2;y=4\x1b\\",
        "\x1b_Rainwire:WM;State;id=3;state=max\x1b\\",
        "\x1b_Rainwire:WM;Focused;id=3\x1b\\",
    }), "Moved, State and Focused, each only on a change: " + string.Join(" ", sent.Skip(1)));
    // (Focused;id=4 wasn't sent: 4 was focused already, as the newest window)

    sent.Clear();
    s.Input(3, new byte[3000]);
    Check(sent.Count == 2 && sent.All(x => x.StartsWith("\x1b_Rainwire:WM;Input;id=3;b64=")), "Input in 2048-byte pieces");
    sent.Clear();
    s.Drag(3, 5, 6);
    s.Drop(3, 5, 6, 77, 1, 2);
    Check(sent.SequenceEqual(new[]
    {
        "\x1b_Rainwire:WM;Drag;id=3;x=5;y=6\x1b\\",
        "\x1b_Rainwire:WM;Drop;from=3;x=5;y=6;to=0;tx=1;ty=2\x1b\\",
    }), "Drag and Drop (an unknown target is the desktop)");
    bool? dragOk = null;
    s.DragInfo += (id, ok, label) => dragOk = ok && label == "Mail Bob";
    s.Handle("DragInfo;id=3;ok=1;label=Mail Bob"u8);
    Check(dragOk == true, "DragInfo");

    sent.Clear();
    s.RequestClose(3);
    s.RequestClose(3);
    Check(sent.Count == 1 && s.Windows.ContainsKey(3), "close asks once and waits");
    s.Handle("Close;id=3"u8);
    Check(closed == 1 && !s.Windows.ContainsKey(3), "Close");

    s.Handle("Suspend"u8);
    Check(s.Suspended, "Suspend");
    sent.Clear();
    s.Input(4, "x"u8);
    Check(sent.Count == 0, "no Input while suspended");
    s.Handle("Resume"u8);
    Check(!s.Suspended, "Resume");

    s.Handle("Bye"u8);
    Check(!s.Active && s.Windows.Count == 0 && ended == 1 && closed == 2, "Bye closes everything");
    sent.Clear();
    s.Resized(4, 50, 20);
    Check(sent.Count == 0, "nothing sent after Bye");
}

// ---- the board's look: Theme and Font ----
{
    var s = new WmSession(_ => { });
    int themed = 0;
    s.ThemeChanged += () => themed++;
    s.Handle("Theme;frame=ff0000"u8);
    Check(themed == 0 && s.Theme.Frame == new WmTheme().Frame, "no Theme before Hello");
    s.Handle("Hello;v=1;mode=framed"u8);
    Check(s.Theme.Box[0] == 0xC9 && s.Theme.Buttons[2] == (byte)'x', "the classic look until the board says");

    s.Handle(Encoding.UTF8.GetBytes("Theme;bg=0a0f1f;frame=2B3D73;frame_focus=zzzzzz;hot=5ad1ff;box=┌┐└┘─│;buttons=_■x;start=≡;grip=┘;start_text=Dead Modem;menu_text=Start;font=topaz;shadow=050810"));
    var t = s.Theme;
    Check(themed == 1, "Theme raises ThemeChanged");
    Check(t.Bg == unchecked((int)0xFF0A0F1F) && t.Frame == unchecked((int)0xFF2B3D73) && t.Hot == unchecked((int)0xFF5AD1FF), "Theme colours");
    Check(t.FrameFocus == new WmTheme().FrameFocus, "a bad colour keeps its default");
    Check(t.Shadow == unchecked((int)0xFF050810), "a shadow");
    Check(t.TL == 0xDA && t.TR == 0xBF && t.BL == 0xC0 && t.BR == 0xD9 && t.H == 0xC4 && t.V == 0xB3, "box glyphs as CP437");
    Check(t.Buttons[0] == (byte)'_' && t.Buttons[1] == 0xFE && t.Start[0] == 0xF0 && t.Grip[0] == 0xD9, "buttons, start and grip");
    Check(Encoding.ASCII.GetString(t.StartText) == "Dead Modem" && t.Font == "topaz", "start text and font name");
    s.Handle(Encoding.UTF8.GetBytes("Theme;box=╭╮;buttons=ab"));
    Check(s.Theme.Box[0] == 0xC9 && s.Theme.Buttons[2] == (byte)'x' && s.Theme.Shadow == null, "a short box or button set keeps the defaults");
    Check(WmTheme.Cp("a\u0007b\u2603")[1] == (byte)'?' && WmTheme.Cp("a\u0007b\u2603")[3] == (byte)'?', "no control codes or unknown characters in theme text");

    // A font in pieces: only whole, in order, is it used
    var data = new byte[256 * 16];
    for (int i = 0; i < data.Length; i++)
        data[i] = (byte)(i * 7);
    Check(s.FontNamed("topaz") == null, "no font before it arrives");
    s.Handle(Encoding.ASCII.GetBytes($"Font;name=topaz;h=16;at=0;b64={Convert.ToBase64String(data, 0, 2048)}"));
    Check(s.FontNamed("topaz") == null, "half a font isn't used");
    s.Handle(Encoding.ASCII.GetBytes($"Font;name=topaz;h=16;at=4000;b64={Convert.ToBase64String(data, 2048, 96)}"));
    Check(s.FontNamed("topaz") == null, "a piece out of order is ignored");
    int before = themed;
    s.Handle(Encoding.ASCII.GetBytes($"Font;name=topaz;h=16;at=2048;b64={Convert.ToBase64String(data, 2048, 2048)}"));
    Check(s.FontNamed("topaz") is { Height: 16 } f && f.Data.SequenceEqual(data) && themed == before + 1, "the whole font, and a redraw");
    s.Handle(Encoding.ASCII.GetBytes($"Font;name=big;h=16;at=0;b64={Convert.ToBase64String(new byte[4097 - 2048])}"));
    s.Handle(Encoding.ASCII.GetBytes($"Font;name=big;h=16;at=2049;b64={Convert.ToBase64String(new byte[2048])}"));
    Check(s.FontNamed("big") == null, "a font that overruns is never used");
    s.Handle("Font;name=tiny;h=3;at=0;b64=AAAA"u8);
    Check(s.FontNamed("tiny") == null, "a font height out of range is refused");
    for (int i = 0; i < 12; i++)
        s.Handle(Encoding.ASCII.GetBytes($"Font;name=f{i};h=6;at=0;b64={Convert.ToBase64String(new byte[1536])}"));
    Check(s.FontNamed("f11") == null, "at most MaxFonts fonts");

    s.Handle("Open;id=1;w=80;h=25;font=topaz"u8);
    Check(s.Windows[1].Font == "topaz", "a window's own font");
    s.Handle("Bye"u8);
    Check(s.FontNamed("topaz") == null && s.Theme.Font == "", "Bye forgets the theme and fonts");
}

// ---- the main terminal's mouse: the board's, or TERMinator's own (Controls/TerminalMouseRules.cs) ----
{
    const int Off = TerminalMouseRules.Off, X10 = TerminalMouseRules.X10, Normal = TerminalMouseRules.Normal;
    const int Btn = TerminalMouseRules.ButtonEvent, Any = TerminalMouseRules.AnyEvent;
    const int L = TerminalMouseRules.Left, M = TerminalMouseRules.Middle, R = TerminalMouseRules.Right;

    Check(TerminalMouseRules.Mode(1002 | 0x10000) == 1002 && TerminalMouseRules.Mode(0x10000) == Off, "mode word drops the SGR flag");

    Check(!TerminalMouseRules.PressToBoard(Off, L, false, false), "no mode: clicks stay TERMinator's (selection)");
    Check(TerminalMouseRules.PressToBoard(Normal, L, false, false), "1000: a left click goes to the board");
    Check(TerminalMouseRules.PressToBoard(X10, R, false, false), "X10: a right click goes to the board");
    Check(TerminalMouseRules.PressToBoard(Any, M, false, false), "1003: a middle click goes to the board");
    Check(!TerminalMouseRules.PressToBoard(Normal, L, true, false), "Shift+click stays TERMinator's (Shift+drag selects)");
    Check(!TerminalMouseRules.PressToBoard(Normal, L, false, true), "scrolled back: a click returns to live, not to the board");
    Check(!TerminalMouseRules.PressToBoard(Normal, -1, false, false), "other buttons (XButton) stay TERMinator's");

    Check(!TerminalMouseRules.WheelToBoard(Off, false, false), "no mode: the wheel scrolls back");
    Check(!TerminalMouseRules.WheelToBoard(X10, false, false), "X10: the wheel scrolls back, as in SyncTERM");
    Check(TerminalMouseRules.WheelToBoard(Normal, false, false) && TerminalMouseRules.WheelToBoard(Btn, false, false)
        && TerminalMouseRules.WheelToBoard(Any, false, false), "1000/1002/1003: the wheel goes to the board");
    Check(!TerminalMouseRules.WheelToBoard(Normal, true, false), "Shift+wheel still scrolls back");
    Check(!TerminalMouseRules.WheelToBoard(Normal, false, true), "wheel while scrolled back keeps scrolling");

    Check(!TerminalMouseRules.MoveToBoard(Normal, true, false), "1000: no moves");
    Check(!TerminalMouseRules.MoveToBoard(X10, true, false), "X10: no moves");
    Check(TerminalMouseRules.MoveToBoard(Btn, true, false) && !TerminalMouseRules.MoveToBoard(Btn, false, false), "1002: moves only with a button held");
    Check(TerminalMouseRules.MoveToBoard(Any, false, false) && TerminalMouseRules.MoveToBoard(Any, true, false), "1003: every move");
    Check(!TerminalMouseRules.MoveToBoard(Any, false, true), "1003: Shift with no button held is the user's own");
    Check(TerminalMouseRules.MoveToBoard(Any, true, true), "1003: a drag the board owns keeps reporting under Shift");

    Check(TerminalMouseRules.MoveButton(0) == -1 && TerminalMouseRules.MoveButton(1) == L && TerminalMouseRules.MoveButton(6) == M
        && TerminalMouseRules.MoveButton(4) == R, "move reports the lowest held button");
    Check(TerminalMouseRules.Notches(120) == 1 && TerminalMouseRules.Notches(-360) == 3 && TerminalMouseRules.Notches(40) == 1,
        "a wheel report per notch, at least one");
    Check(TerminalMouseRules.ReportCell(0, 0, 80, 25) == (1, 1) && TerminalMouseRules.ReportCell(79, 24, 80, 25) == (80, 25),
        "cells report 1-based");
    Check(TerminalMouseRules.ReportCell(-1, -1, 80, 25) == null && TerminalMouseRules.ReportCell(80, 0, 80, 25) == null,
        "no report off the screen (or before the canvas has a bitmap)");
}

Console.WriteLine($"{passes} passed, {fails} failed");

if (args.Length >= 3 && args[0] == "live")
    fails += await Live.Run(args[1], int.Parse(args[2]));

return fails == 0 ? 0 : 1;
