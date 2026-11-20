#!/usr/bin/env python3
r"""
trace_test_door.py -- a tiny stand-in BBS door for trying TRACE features in TERMinator without a BBS.

    python3 trace_test_door.py [--port 2323] [--module ../example/tracetest.wasm] [--exclusive]

Then in TERMinator connect to localhost, port 2323, connection type Raw (Telnet works too). The door:
  1. asks TERMinator what TRACE can do (Query) and shows the reply,
  2. sends the tracetest module (uploading it when TERMinator doesn't have it cached) and runs it over rows 3-21,
  3. then takes single keys:
       T  ask the module to turn text input on: type anything (accents, AltGr, emoji...), press Enter, and the door
          shows what arrived. While it's on the keyboard belongs to the module, so these keys don't reach the door.
       M  cycle the module's mouse mode: off -> pointer -> hidden pointer -> captured (mouselook) -> off. Clicks
          and movement show up here; in captured mode switch windows (Alt+Tab) to get the pointer back
       R  rumble gamepad 0. Plug in an Xbox-style pad any time: its sticks are drawn and its buttons show up here
       I  ask for the player's OWN copy of a file (--import-file names it: the door only knows its SHA-256, the way a
          real door knows the hash of a game release). TERMinator asks the player to pick it (or, once picked, to
          allow this board), checks the hash, and the module reads it by hash; the file never crosses the link
       Q  tell the module to quit (it stops with exit code 3, and TERMinator reports Closed)
       X  close the module and hang up

With --bin (and bin=1 in the Query reply) the upload and the messages both ways use binary frames instead of base64:
ESC _ TERMinator:TRACE;Bin;<escaped header line + raw payload> ESC \ (see bin_frame below).

It speaks exactly the APC protocol real doors use (BBSGames/Doom/ENGINE.md section 3a). Standard library only; runs
in WSL or Windows (WSL2 forwards localhost, so TERMinator on Windows reaches a door running in WSL).
"""

import argparse
import base64
import hashlib
import os
import re
import socket
import socketserver
import threading
import time

ESC = b"\x1b"
APC_RE = re.compile(rb"\x1b_TERMinator:TRACE;(.*?)\x1b\\", re.S)
CHUNK = 3072   # 4096 base64 characters per Put, under TERMinator's 8 KB command limit
MODULE_ID = "tracetest"


def apc(text):
    return b"\x1b_TERMinator:TRACE;" + text.encode("ascii") + b"\x1b\\"


# The nine byte values a binary frame never carries raw: '=' then the byte + 64 (mod 256) instead
BIN_ESCAPED = {0x00, 0x0A, 0x0D, 0x11, 0x13, 0x18, 0x1B, 0x3D, 0xFF}


def bin_frame(header, payload=b""):
    out = bytearray(b"\x1b_TERMinator:TRACE;Bin;")
    for b in header.encode("ascii") + b"\n" + payload:
        if b in BIN_ESCAPED:
            out += bytes((0x3D, (b + 64) & 0xFF))
        else:
            out.append(b)
    return bytes(out) + b"\x1b\\"


def bin_unescape(data):
    out, it = bytearray(), iter(data)
    for b in it:
        out.append((next(it, 64) - 64) & 0xFF if b == 0x3D else b)
    return bytes(out)


class Door(socketserver.BaseRequestHandler):
    def setup(self):
        self.buf = b""
        self.lock = threading.Lock()
        self.replies = []          # APC replies from TERMinator, in order
        self.keys = []             # everything else: the player's keys
        self.cond = threading.Condition()
        self.alive = True

    # ---- the link ----

    def send(self, data):
        if isinstance(data, str):
            data = data.encode("utf-8")
        data = data.replace(b"\xff", b"\xff\xff") if self.server.telnet else data
        self.request.sendall(data)

    def reader(self):
        """Splits what TERMinator sends into APC replies and ordinary keys."""
        try:
            while self.alive:
                chunk = self.request.recv(65536)
                if not chunk:
                    break
                with self.cond:
                    self.buf += chunk
                    while True:
                        m = APC_RE.search(self.buf)
                        start = self.buf.find(b"\x1b_")
                        if m and m.start() == start:
                            self.keys.extend(self.buf[:start])
                            body = m.group(1)
                            if body.startswith(b"Bin;"):
                                # "Data;module=x\n<raw>" -> a reply that reads like a text one, payload kept raw
                                header, _, raw = bin_unescape(body[4:]).partition(b"\n")
                                self.replies.append(("bin", header.decode("ascii", "replace"), raw))
                            else:
                                self.replies.append(body.decode("utf-8", "replace"))
                            self.buf = self.buf[m.end():]
                            continue
                        if start == -1:
                            self.keys.extend(self.buf)
                            self.buf = b""
                        elif start > 0:
                            self.keys.extend(self.buf[:start])   # keys before a reply that's still arriving
                            self.buf = self.buf[start:]
                        break
                    self.cond.notify_all()
        except OSError:
            pass
        with self.cond:
            self.alive = False
            self.cond.notify_all()

    def wait_reply(self, prefixes, timeout):
        """The next reply starting with one of prefixes, or None."""
        deadline = time.time() + timeout
        with self.cond:
            while self.alive:
                for i, r in enumerate(self.replies):
                    if (r[1] if isinstance(r, tuple) else r).startswith(prefixes):
                        return self.replies.pop(i)
                left = deadline - time.time()
                if left <= 0:
                    return None
                self.cond.wait(left)
        return None

    def next_key(self, timeout):
        with self.cond:
            if not self.keys and self.alive:
                self.cond.wait(timeout)
            return self.keys.pop(0) if self.keys else None

    # ---- screen ----

    def status(self, text, row=23):
        self.send(f"\x1b[{row};1H\x1b[2K\x1b[1;35m{text}\x1b[0m")

    # ---- the door ----

    def handle(self):
        threading.Thread(target=self.reader, daemon=True).start()
        module = self.server.module
        sha = hashlib.sha256(module).hexdigest()

        self.send("\x1b[0m\x1b[2J\x1b[1;1H\x1b[1;36mTRACE test door\x1b[0m  (T text, M mouse, R rumble, I import, Q quit, X hang up)\r\n")

        self.send(apc("Query"))
        info = self.wait_reply(("Info",), 2.0)
        self.status(f"Query reply: {info or '(none: no TRACE, or it is switched off)'}", 22)
        if not info or "wasm=1" not in info:
            self.status("TRACE graphics require TERMinator. Hanging up in 5 s.")
            time.sleep(5)
            return
        missing = [f for f in ("text=1", "mouse=1", "pad=1", "import=1") if f not in info]
        if missing:
            self.status(f"This TERMinator lacks {', '.join(missing)}: those tests won't do anything.")

        use_bin = self.server.binary and "bin=1" in info
        if self.server.binary and not use_bin:
            self.status("--bin asked for, but this TERMinator has no bin=1: using base64")
        rect = "" if self.server.exclusive else ";rect=3,1,21,80"
        excl = ";exclusive=1" if self.server.exclusive else ""
        binflag = ";bin=1" if use_bin else ""
        self.send(apc(f"Open;module={MODULE_ID};wasm={sha};size={len(module)}{rect}{excl}{binflag}"))
        reply = self.wait_reply(("Ready", "Need", "Closed"), 10.0)
        if reply and reply.startswith("Need"):
            self.status(f"Uploading the module ({len(module)} bytes{', binary' if use_bin else ''})...")
            sent = 0
            chunk = 60000 if use_bin else CHUNK
            for off in range(0, len(module), chunk):
                piece = module[off:off + chunk]
                if use_bin:
                    frame = bin_frame(f"Put;module={MODULE_ID};offset={off}", piece)
                else:
                    frame = apc(f"Put;module={MODULE_ID};offset={off};data={base64.b64encode(piece).decode('ascii')}")
                sent += len(frame)
                self.send(frame)
            self.status(f"Uploaded {len(module)} bytes as {sent} on the wire ({100 * (sent - len(module)) / len(module):.1f}% extra)", 22)
            self.send(apc(f"PutDone;module={MODULE_ID}"))
            reply = self.wait_reply(("Ready", "Closed"), 20.0)
        if not reply or not reply.startswith("Ready"):
            self.status(f"The module didn't start: {reply}")
            time.sleep(5)
            return
        self.status("Module running. T text, M mouse, R rumble, I import, Q quit module, X hang up")
        mouse_mode = 0
        mouse_names = ["off", "pointer", "hidden pointer", "captured (mouselook)"]

        while self.alive:
            reply = self.wait_reply(("Data", "Closed", "Have", "NoImport"), 0.05)
            payload = None
            if isinstance(reply, tuple):
                payload = reply[2]   # a binary frame: the payload is raw already
            elif reply and reply.startswith("Have"):
                sha_have = reply.split("sha256=")[-1]
                self.status(f"Import: TERMinator has the file ({sha_have[:16]}...); the module reads it now")
                self.send(apc(f"Data;module={MODULE_ID};asset={sha_have}"))
            elif reply and reply.startswith("NoImport"):
                self.status(f"Import: {reply}")
            elif reply and reply.startswith("Closed"):
                self.status(f"Module ended: {reply}   (X to hang up)")
            elif reply:
                m = re.search(r"b64=([A-Za-z0-9+/=]+)", reply)
                payload = base64.b64decode(m.group(1)) if m else b""
            if payload and payload.startswith(b"typed="):
                text = payload[6:].decode("utf-8", "replace")
                codes = " ".join(f"U+{ord(c):04X}" for c in text)
                self.status(f"Typed: {text}", 22)
                self.status(f"({codes})"[:79])
            elif payload and not payload.startswith(b"tracetest "):   # clicks, movement, pads, asset reads
                self.status(payload.decode("utf-8", "replace")[:79], 22)
            key = self.next_key(0.05)
            if key is None:
                continue
            ch = chr(key).upper()
            if ch == "T":
                self.send(apc(f"Data;module={MODULE_ID};text"))
                self.status("Text input on: type, then press Enter (the keyboard is the module's until then)")
            elif ch == "M":
                mouse_mode = (mouse_mode + 1) % 4
                self.send(apc(f"Data;module={MODULE_ID};mouse{mouse_mode}"))
                self.status(f"Mouse mode: {mouse_names[mouse_mode]}")
            elif ch == "R":
                self.send(apc(f"Data;module={MODULE_ID};rumble"))
                self.status("Rumbling pad 0 for 0.4 s")
            elif ch == "I":
                if not self.server.import_sha:
                    self.status("Start the door with --import-file <file> to test importing")
                else:
                    name = self.server.import_name
                    self.send(apc(f"Import;module={MODULE_ID};sha256={self.server.import_sha};name={name}"))
                    self.status(f"Asked for your own copy of {name}: answer TERMinator's question")
            elif ch == "Q":
                self.send(apc(f"Data;module={MODULE_ID};quit"))
            elif ch == "X":
                self.send(apc(f"Close;module={MODULE_ID}"))
                self.status("Bye.")
                time.sleep(0.5)
                break
        self.alive = False


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


def main():
    here = os.path.dirname(os.path.abspath(__file__))
    ap = argparse.ArgumentParser(description="A stand-in BBS door for testing TRACE in TERMinator.")
    ap.add_argument("--port", type=int, default=2323)
    ap.add_argument("--module", default=os.path.join(here, "..", "example", "tracetest.wasm"))
    ap.add_argument("--exclusive", action="store_true", help="run the module full-window with the keyboard (like a game)")
    ap.add_argument("--telnet", action="store_true", help="double 0xFF bytes (only needed when connecting as Telnet)")
    ap.add_argument("--bin", action="store_true", help="use binary frames (no base64) when TERMinator offers bin=1")
    ap.add_argument("--import-file", help="a file for the I test: the door sends only its SHA-256, never the file")
    args = ap.parse_args()

    server = Server(("0.0.0.0", args.port), Door)
    with open(args.module, "rb") as f:
        server.module = f.read()
    server.exclusive = args.exclusive
    server.telnet = args.telnet
    server.binary = args.bin
    server.import_sha = server.import_name = None
    if args.import_file:
        with open(args.import_file, "rb") as f:
            server.import_sha = hashlib.sha256(f.read()).hexdigest()
        server.import_name = os.path.basename(args.import_file).replace(";", "_")
    print(f"TRACE test door on port {args.port}: connect TERMinator to localhost:{args.port} (Raw)")
    server.serve_forever()


if __name__ == "__main__":
    main()
