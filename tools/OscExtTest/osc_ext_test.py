#!/usr/bin/env python3
"""12.62 harness (PORT_TO_MAC_LINUX.md 12.62): drives libsyncterm-native.so over a local telnet socket and checks OSC 0/2/8/52 + Rainwire:Caps."""
import base64, ctypes, os, socket, sys, threading, time, tempfile

so = sys.argv[1] if len(sys.argv) > 1 else os.path.expanduser("~/tlinux-native/libsyncterm-native.so")
lib = ctypes.CDLL(so)
lib.syncterm_set_files_dir.argtypes = [ctypes.c_char_p]
lib.syncterm_connect.argtypes = [ctypes.c_char_p, ctypes.c_int, ctypes.c_int, ctypes.c_char_p, ctypes.c_char_p]
lib.syncterm_osc_poll_title.argtypes = [ctypes.c_char_p, ctypes.c_int]
lib.syncterm_osc_poll_clipboard.argtypes = [ctypes.c_char_p, ctypes.c_int]
lib.syncterm_osc_link_at.argtypes = [ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_char_p, ctypes.c_int,
                                     ctypes.POINTER(ctypes.c_int), ctypes.POINTER(ctypes.c_int)]

srv = socket.socket(); srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
srv.bind(("127.0.0.1", 0)); srv.listen(1)
port = srv.getsockname()[1]
conn = None
received = bytearray()
def accept():
    global conn
    conn, _ = srv.accept()
    conn.settimeout(0.05)
threading.Thread(target=accept, daemon=True).start()

lib.syncterm_set_files_dir(tempfile.mkdtemp().encode())
assert lib.syncterm_init()
assert lib.syncterm_connect(b"127.0.0.1", port, 3, b"", b""), "connect failed"
for _ in range(100):
    if conn: break
    time.sleep(0.02)

def drain_socket():
    try:
        while True:
            d = conn.recv(65536)
            if not d: break
            received.extend(d)
    except socket.timeout:
        pass

def send(*chunks):
    for c in chunks:
        conn.sendall(c if isinstance(c, bytes) else c.encode("latin-1"))
        pump()

def pump():
    t = time.time() + 0.3
    while time.time() < t:
        lib.syncterm_wait_for_data(20)
        while lib.syncterm_process_data() > 0:
            pass
    drain_socket()

W = lambda: lib.syncterm_get_screen_width()
def screen():
    w, h = W(), lib.syncterm_get_screen_height()
    buf = (ctypes.c_int * (w * h))()
    lib.syncterm_get_screen_buffer(buf, w * h)
    return [buf[i] & 0xff for i in range(w * h)], w

def row_text(r):
    s, w = screen()
    return bytes(s[r * w:(r + 1) * w]).decode("cp437").rstrip()

def title():
    b = ctypes.create_string_buffer(512)
    n = lib.syncterm_osc_poll_title(b, 512)
    return None if n < 0 else b.raw[:n].decode("utf-8", "replace")

def clip(size=70000):
    b = ctypes.create_string_buffer(size)
    n = lib.syncterm_osc_poll_clipboard(b, size)
    return n if n <= 0 else b.raw[:n]

def link(col, row, check=True):
    s, w = screen()
    ch = s[row * w + col] if check else -1
    b = ctypes.create_string_buffer(4096); a = ctypes.c_int(-1); z = ctypes.c_int(-1)
    n = lib.syncterm_osc_link_at(col, row, ch, b, 4096, ctypes.byref(a), ctypes.byref(z))
    return (b.raw[:n].decode(), a.value, z.value) if n > 0 else None

fails = 0; count = 0
def check(name, got, want):
    global fails, count
    count += 1
    ok = got == want
    if not ok: fails += 1
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f": got {got!r}, want {want!r}"))

CAPS = b"\x1b_Rainwire:Caps;Info;v=1;osc8=1;osc52=1;title=1;truecolor=1\x1b\\"
pump(); received.clear()

# --- capability answer, in order with DA and CPR ---
send("\x1b[c\x1b_Rainwire:Caps;Query\x1b\\\x1b[6n")
import re
m_cpr = re.search(rb"\x1b\[\d+;\d+R", bytes(received)); m_da = re.search(rb"\x1b\[[?=][\d;]*c", bytes(received))
i_caps = received.find(CAPS)
check("caps answered", i_caps >= 0, True)
# apc_send goes out at once, DA/CPR when the chunk is done (same as WM/TRACE Info): Caps lands before the CPR
check("DA answered too", m_da is not None, True)
check("caps before CPR", bool(m_cpr and i_caps < m_cpr.start()), True)
received.clear()
send("\x1b_Rainwire:Caps;Other\x1b\\")
check("other Caps verbs ignored", bytes(received), b"")
send("\x1b[2J\x1b[H")

# --- titles ---
send("\x1b]2;Hello World\x1b\\")
check("OSC 2 ST", title(), "Hello World")
check("title polled once", title(), None)
send("\x1b]0;Bel title\x07after")
check("OSC 0 BEL", title(), "Bel title")
check("text after BEL-ended OSC prints", row_text(0), "after")
send("\x1b]2;Spl", "it acr", "oss reads\x07")
check("split across reads", title(), "Split across reads")
send("\x1b]2;Caf\xc3\xa9\tX\x1b\\".encode("latin-1") if False else b"\x1b]2;Caf\xc3\xa9\tX\x1b\\")
check("UTF-8 + tab", title(), "Caf\u00e9 X")
send("\x1b]2;" + "A" * 300 + "\x07")
check("capped at 128", title(), "A" * 128)
send("\x1b]2;" + "A" * 127 + "\xc3\xa9\x07")
check("cap never splits UTF-8", title(), "A" * 127)
send("\x1b]2;\x07")
check("empty title = restore", title(), "")
send("\x1b]1;icon\x07")
check("OSC 1 ignored", title(), None)
send("\x1b[2J\x1b[H")

# --- clipboard ---
received.clear()
send("\x1b]52;c;" + base64.b64encode(b"hello clip").decode() + "\x07")
check("OSC 52 BEL", clip(), b"hello clip")
check("clipboard polled once", clip(), 0)
send("\x1b]52;;" + base64.b64encode("caf\u00e9".encode()).decode() + "\x1b\\")
check("OSC 52 empty Pc, ST, UTF-8", clip(), "caf\u00e9".encode())
send("\x1b]52;c;" + base64.b64encode(b"abcd").decode().rstrip("=") + "\x07")
check("no padding ok", clip(), b"abcd")
send("\x1b]52;c;?\x07")
check("read request ignored", clip(), 0)
check("read request not answered", bytes(received), b"")
send("\x1b]52;c;@@@notbase64\x07")
check("bad base64 ignored", clip(), 0)
send("\x1b]52;c;QQ=x\x07")
check("data after padding ignored", clip(), 0)
big = base64.b64encode(b"x" * (64 * 1024 + 1)).decode()
send("\x1b]52;c;" + big[:40000], big[40000:] + "\x07")
check("over 64 KB ignored", clip(), 0)
ok = base64.b64encode(b"y" * (64 * 1024)).decode()
send("\x1b]52;c;" + ok + "\x07")
got = clip()
check("exactly 64 KB ok", len(got) if isinstance(got, bytes) else got, 64 * 1024)
send("\x1b]52;c;" + base64.b64encode(b"first").decode() + "\x07\x1b]52;c;" + base64.b64encode(b"second").decode() + "\x07")
check("latest wins", clip(), b"second")
send("\x1b]52;c;" + base64.b64encode(b"tiny").decode() + "\x07")
check("small buffer -> -1, stays", clip(3), -1)
check("then delivered", clip(), b"tiny")

# --- hyperlinks ---
send("\x1b[2J\x1b[H")
check("no links yet", lib.syncterm_osc_links_active(), 0)
send("\x1b[1;1H\x1b]8;;https://example.com/\x1b\\Click\x1b]8;;\x1b\\ plain")
check("links active", lib.syncterm_osc_links_active(), 1)
check("link text drawn", row_text(0), "Click plain")
check("link at col 0", link(0, 0), ("https://example.com/", 0, 4))
check("link at col 4", link(4, 0), ("https://example.com/", 0, 4))
check("no link after it", link(6, 0), None)
a_ = ctypes.c_int(-1); z_ = ctypes.c_int(-1)
check("NULL buffer: -1 and span filled", (lib.syncterm_osc_link_at(2, 0, -1, None, 0, ctypes.byref(a_), ctypes.byref(z_)), a_.value, z_.value), (-1, 0, 4))
check("wrong char -> no link", lib.syncterm_osc_link_at(0, 0, ord('Z'), ctypes.create_string_buffer(99), 99, None, None), 0)
send("\x1b[2;1H\x1b]8;id=x;mailto:sysop@example.org\x07Mail\x1b]8;;\x07")
check("BEL + params, mailto", link(1, 1), ("mailto:sysop@example.org", 0, 3))
send("\x1b[3;1H\x1b]8;;javascript:alert(1)\x07JS\x1b]8;;\x07")
check("javascript: not linked", link(0, 2), None)
check("javascript text still drawn", row_text(2), "JS")
send("\x1b[4;1H\x1b]8;;file:///etc/passwd\x07F\x1b]8;;\x07 \x1b]8;;ftp://x/\x07G\x1b]8;;\x07")
check("file: not linked", link(0, 3), None)
check("ftp: not linked", link(2, 3), None)
send("\x1b[5;1H\x1b]8;;https://exa", "mple.com/split\x1b", "\\Split\x1b]8;;\x1b\\")
check("split OSC 8", link(2, 4), ("https://example.com/split", 0, 4))
send("\x1b[6;1H\x1b]8;;https://" + "a" * 2100 + "\x07Long\x1b]8;;\x07")
check("over-long URI not linked", link(0, 5), None)
send("\x1b[7;1H\x1b]8;;telnet://bbs.example.com:23\x07T\x1b]8;;\x07 \x1b]8;;SSH://bbs.example.com\x07S\x1b]8;;\x07")
check("telnet link", link(0, 6)[0], "telnet://bbs.example.com:23")
check("SSH (upper case) link", link(2, 6)[0], "SSH://bbs.example.com")
send("\x1b[8;1H\x1b]8;;https://a.example/\x07AB\x1b[1mCD\x1b]8;;\x07")
check("one link across SGR runs", link(3, 7), ("https://a.example/", 0, 3))
send("\x1b[1;1Hxx")
check("overwritten cell not a link", link(0, 0), None)
check("rest still a link", link(2, 0), ("https://example.com/", 2, 4))
send("\x1b[1;3H\x1b[K")
check("EL: blanked cell no longer a link (char check)", link(2, 0), None)
# scrolling
h = lib.syncterm_get_screen_height()
send(f"\x1b[{h};1H\x1b]8;;https://scroll.example/\x07Bottom\x1b]8;;\x07")
bot = h - 1
for r in range(h):
    if row_text(r).startswith("Bottom"): bot = r
check("bottom link", link(0, bot)[0] if link(0, bot) else None, "https://scroll.example/")
send("\r\n\r\n")
check("link scrolled up two rows", link(0, bot - 2)[0] if link(0, bot - 2) else None, "https://scroll.example/")
check("old row no longer a link", link(0, bot, check=False), None)
send("\x1b[2J")
check("ED 2 clears links", link(0, bot - 2, check=False), None)
send("\x1b[1;1H\x1b]8;;https://open.example/\x07Open")
check("still-open link", link(0, 0)[0], "https://open.example/")
send(" more\x1b]8;;\x07 after")
check("text up to close linked", link(6, 0)[0], "https://open.example/")
check("after close plain", link(10, 0), None)

# --- disconnect resets everything ---
send("\x1b]2;pending\x07")
lib.syncterm_disconnect()
check("reset drops pending title", title(), None)
check("reset drops links", lib.syncterm_osc_links_active(), 0)

print(f"{count - fails}/{count} passed")
sys.exit(1 if fails else 0)
