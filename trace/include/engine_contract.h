//
// engine_contract.h -- TRACE (TERMinator Render And Compute Engine): the contract between TERMinator and a module.
// Not game-specific: every module (a fractal renderer, a game, ...) speaks exactly this. See ENGINE.md.
//
// Windows: TERMinator creates the shared-memory frame buffer and the frame event (both named after <name>), then
// starts the module with "-engine <name>" and writes input records to the module's stdin. (Linux/macOS: see POSIX.)
//
// The way back: the module writes the same 8-byte records (te_output_t, TE_OUT_*) on stdout, with any payload
// straight after the record. Module text goes to stderr, so stdout carries records only.
//
// Frame buffer: "Local\<name>.frame", TE_FRAME_HEADER_SIZE + capacity_width * capacity_height * 4 bytes.
//   te_frame_header_t, then width*height BGRA pixels (little-endian ARGB8888) starting at TE_FRAME_HEADER_SIZE.
//   TERMinator writes capacity_width/capacity_height before starting the module (a module that needs more than
//   TE_FRAME_MAX_W x TE_FRAME_MAX_H asks for it in TERMinator's module registry). A module maps the header first,
//   reads the capacity, then maps the whole buffer; 0 means the default TE_FRAME_MAX_W x TE_FRAME_MAX_H.
//   seq is a seqlock: odd while we write, even when the frame is complete. After each frame we set the auto-reset
//   event "Local\<name>.frame-ready".
//
// Input: a stream of 8-byte te_input_t records on stdin, TE_IN_DATA followed by its payload bytes. EOF (TERMinator
// went away) quits the module.
//
// ---- Linux and macOS (POSIX) ----
// Same records, same frame layout, same size rule; only the two named kernel objects differ:
//   * Frame buffer: a regular file. TERMinator creates it (Linux: /dev/shm or $XDG_RUNTIME_DIR, macOS: $TMPDIR),
//     sizes it to TE_FRAME_HEADER_SIZE + capacity_width * capacity_height * 4 (ftruncate), writes capacity_width /
//     capacity_height into the header, then starts the module with "-frame <path>". The module open()s it and
//     mmap(MAP_SHARED)s the header first to read the capacity, then the whole buffer. A file shorter than that is
//     refused (writing past the end of a mapped file is SIGBUS), and TERMinator must never shrink it while the module
//     runs. TERMinator maps the same file to read frames and deletes it when the session ends. (Not shm_open: macOS
//     caps those names at 31 characters and .NET has no named maps on Unix.)
//   * Frame ready: instead of the named event, the module writes a TE_OUT_FRAME record on stdout after every
//     presented frame (a = low 16 bits of the header's frames count, no payload). The seqlock rules are unchanged:
//     read seq, copy, re-read seq, retry if it was odd or moved. TERMinator must drain stdout continuously (it
//     already must, for sound), or present() blocks.
//   * "-engine <name>" is still accepted (logging only); "-frame" is required. The Windows host never writes
//     TE_OUT_FRAME, and a Windows TERMinator would ignore it anyway.
//   * Command line on POSIX: gamesandbox -frame <file> [-engine <name>] -module <file.wasm> [-assets <dir>]
//     [-store <file>]. The host ignores SIGPIPE (a closed stdout is just a failed write) and ends with _exit.
//

#ifndef ENGINE_CONTRACT_H
#define ENGINE_CONTRACT_H

#include <stdint.h>

#define TE_FRAME_MAGIC        0x42464554u  // "TEFB"
#define TE_FRAME_VERSION      1
#define TE_FRAME_HEADER_SIZE  64
#define TE_FRAME_MAX_W        1280         // default capacity (Crispy Doom's MAXWIDTH: hires + widescreen)
#define TE_FRAME_MAX_H        1024         // default capacity (Quake's MAXHEIGHT: Quake up to 1024x768 and beyond)
#define TE_FRAME_BYTES        (TE_FRAME_HEADER_SIZE + TE_FRAME_MAX_W * TE_FRAME_MAX_H * 4)

typedef struct
{
    uint32_t magic;
    uint32_t version;
    uint32_t width;
    uint32_t height;
    uint32_t seq;           // odd = being written
    uint32_t flags;         // TE_FLAG_*
    uint32_t frames;        // total frames published
    uint32_t capacity_width;   // set by TERMinator: largest frame the buffer holds (0 = TE_FRAME_MAX_W)
    uint32_t capacity_height;  // (0 = TE_FRAME_MAX_H)
    uint32_t reserved[7];
} te_frame_header_t;

#define TE_FLAG_ASPECT_4_3    0x01  // show the frame at 4:3 (aspect_ratio_correct is on); otherwise square pixels

enum
{
    TE_IN_KEY          = 1,  // flags bit0 = pressed, bit1 = extended (E0); a = set-1 scancode; b = Windows VK
    TE_IN_TEXT         = 2,  // a = UTF-16 code unit of a typed character (only while text input is on, see
                             // TE_OUT_TEXT_INPUT; a character outside the BMP arrives as two records, a surrogate pair)
    TE_IN_MOUSE_MOVE   = 3,  // b = dx, c = dy (raw counts); only in mouse mode TE_MOUSE_CAPTURED
    TE_IN_MOUSE_BUTTON = 4,  // flags bit0 = pressed; a = 1 left, 2 middle, 3 right, 4 wheel up, 5 wheel down,
                             // 6 back (X1), 7 forward (X2); wheel notches arrive as a press then a release.
                             // In the pointer modes a TE_IN_MOUSE_POS for where it happened comes first
    TE_IN_FOCUS        = 5,  // flags bit0 = focused
    TE_IN_QUIT         = 6,  // ask the module to quit (Doom shows its quit prompt)
    TE_IN_DATA         = 7,  // a = payload length in bytes; that many payload bytes follow the record. Opaque to
                             // TERMinator: what the door sent for this module (e.g. the fractal viewport)
    TE_IN_RESIZE       = 8,  // b = width, c = height: the device pixels the module is being shown at; a = the
                             // display scale in percent (100, 125, 150, 250...; 1.1.6), 0 = unknown (older hosts).
                             // The sandbox passes a known change to the module's optional trace_on_scale export
                             // just before trace_on_resize. Sent again when the window moves to a monitor with
                             // another scale, even if the device-pixel size didn't change
    TE_IN_AUDIO_ROOM   = 9,  // a = frames the audio queue can still take (TERMinator's answer to TE_OUT_AUDIO)
    TE_IN_SEND_ROOM    = 10, // a = bytes TERMinator will take for the door right now, in units of 64 bytes
    TE_IN_PAD_BUTTON   = 11, // a gamepad button: flags bit0 = pressed, a = TE_PAD_BUTTON_*, b = pad index (0-3)
    TE_IN_PAD_AXIS     = 12, // a stick or trigger moved: a = TE_PAD_AXIS_*, b = value, c = pad index. Sticks
                             // -32768..32767 with down and right positive, triggers 0..32767; raw, so the module
                             // picks its own dead zone
    TE_IN_MOUSE_POS    = 13, // pointer modes: b = x, c = y in the pixels of the module's last presented frame
                             // (clamped to it); flags bit0 = the pointer is over the picture; a = buttons held
                             // (bit0 left, bit1 middle, bit2 right)
    TE_IN_PAD_DEVICE   = 14, // a gamepad was plugged in (flags bit0 = 1) or removed (0): a = pad index. Pads
                             // connected when the module starts are reported straight away
    TE_IN_SURFACE      = 16, // a = payload length (sizeof te_surface_t), the payload follows: where a module that asked
                             // with TE_OUT_DIRECT may draw straight into TERMinator's window (1.1.6). kind
                             // TE_SURFACE_NONE, or width/height 0, means not now: back to the frame buffer. Sent again
                             // whenever the picture's place changes. Never sent to a module that didn't ask.
    TE_IN_PASTE        = 15, // a paste (only while text input is on): flags bit0 = 1 starts it (a = UTF-16 units to
                             // come, at most TE_PASTE_MAX), then each unit as a TE_IN_TEXT, then flags bit0 = 0 ends it.
                             // Line breaks arrive as '\n' (10), tabs as 9; no other control characters. The host
                             // passes it on like any record, so a module that doesn't know it just sees typing
};

#define TE_PASTE_MAX 4096    // UTF-16 units in one paste (a longer clipboard is cut, never inside a surrogate pair)

// Gamepad buttons and axes: the Xbox layout, in SDL's GameController order (a PlayStation pad's cross is A)
enum
{
    TE_PAD_BUTTON_A = 0, TE_PAD_BUTTON_B, TE_PAD_BUTTON_X, TE_PAD_BUTTON_Y,
    TE_PAD_BUTTON_BACK, TE_PAD_BUTTON_GUIDE, TE_PAD_BUTTON_START,
    TE_PAD_BUTTON_LEFTSTICK, TE_PAD_BUTTON_RIGHTSTICK, TE_PAD_BUTTON_LEFTSHOULDER, TE_PAD_BUTTON_RIGHTSHOULDER,
    TE_PAD_BUTTON_DPAD_UP, TE_PAD_BUTTON_DPAD_DOWN, TE_PAD_BUTTON_DPAD_LEFT, TE_PAD_BUTTON_DPAD_RIGHT,
};
enum
{
    TE_PAD_AXIS_LEFTX = 0, TE_PAD_AXIS_LEFTY, TE_PAD_AXIS_RIGHTX, TE_PAD_AXIS_RIGHTY,
    TE_PAD_AXIS_TRIGGERLEFT, TE_PAD_AXIS_TRIGGERRIGHT,
};

// Mouse modes a module picks with TE_OUT_MOUSE_MODE (b). Until it picks one the mouse stays with the terminal.
enum
{
    TE_MOUSE_OFF      = 0,  // the mouse is the terminal's (the default)
    TE_MOUSE_POINTER  = 1,  // absolute positions (TE_IN_MOUSE_POS) and buttons, the Windows pointer shown
    TE_MOUSE_HIDDEN   = 2,  // the same with the pointer hidden over the picture: the module draws its own
    TE_MOUSE_CAPTURED = 3,  // relative movement (TE_IN_MOUSE_MOVE) and buttons, the pointer hidden and held inside
                            // the picture while the window is active (mouselook); switching away lets it go and a
                            // click on the picture takes it again
};

typedef struct
{
    uint8_t  type;
    uint8_t  flags;
    uint16_t a;
    int16_t  b;
    int16_t  c;
} te_input_t;

//
// Module -> TERMinator: 8-byte records on stdout, same layout as the input records. A record with a payload is
// followed by exactly that many bytes. TERMinator ignores record types it doesn't know (and skips their payload), so
// a newer module still runs on an older client.
//
enum
{
    TE_OUT_DATA      = 1,  // a = payload length: bytes for the door (TERMinator relays them as a TRACE Data reply)
    TE_OUT_AUDIO     = 2,  // a = frame count: that many S16 stereo frames follow (TE_AUDIO_RATE)
    TE_OUT_TICK      = 3,  // b = updates per second even when nothing happens (0 = only when events arrive)
    TE_OUT_LOG       = 4,  // a = payload length: a line of text for TERMinator's debug output
    TE_OUT_FRAME     = 5,  // POSIX only: a frame was just presented (a = low 16 bits of frames, no payload); stands in
                           // for the Windows frame-ready event
    TE_OUT_TEXT_INPUT = 6, // b = 1: text input on, b = 0: off (no payload). While it's on, TERMinator gives this
                           // module the keyboard (a drawing module too, not just an exclusive one) and sends
                           // TE_IN_TEXT for every character typed, as the player's keyboard layout makes it
                           // (Shift, AltGr, dead keys), alongside the usual TE_IN_KEY records
    TE_OUT_MOUSE_MODE = 7, // b = TE_MOUSE_* (no payload): what the module wants the mouse for. A module drawn over
                           // part of the screen takes the clicks over its picture; the keyboard stays with the door
    TE_OUT_PAD_RUMBLE = 8, // flags = pad index, a = milliseconds (0 stops it), b = the low-frequency (heavy) motor,
                           // c = the high-frequency (light) motor, each 0..32767 (no payload)
    TE_OUT_DIRECT     = 9, // flags bit0 = 1: the module presents with TRACE_GPU_PRESENT_DIRECT and would draw straight
                           // into the window (no payload; 1.1.6). TERMinator answers with TE_IN_SURFACE where it
                           // can (an exclusive layer on Windows or X11), or not at all; frames keep coming through
                           // the frame buffer until a surface arrives. macOS shows such a module's frames through
                           // an IOSurface of its own instead (fewer copies, same frame buffer).
};

// TE_IN_SURFACE's payload (little-endian, 32 bytes). x, y, width, height: the picture's rectangle in device pixels
// of the parent's client area. The module makes its own child window there (disabled, so the mouse goes through to
// TERMinator's window and the keyboard never leaves it) and presents into it.
enum
{
    TE_SURFACE_NONE = 0,
    TE_SURFACE_HWND = 1,     // handle: TERMinator's top-level HWND (Windows)
    TE_SURFACE_X11  = 2,     // handle: TERMinator's X11 window (Linux; the display is $DISPLAY)
};
typedef struct
{
    uint32_t kind;
    uint32_t reserved;
    uint64_t handle;
    int32_t  x, y, width, height;
} te_surface_t;

//
// Files a module may use, both named on its command line by TERMinator (the module itself never sees a path):
//   -assets <dir>   read-only assets the door uploaded, each one <sha256>.bin; a module reads one by its hash
//   -store <file>   the module's own small settings blob (TE_STORE_MAX_BYTES), read and rewritten in place
//

typedef struct
{
    uint8_t  type;
    uint8_t  flags;
    uint16_t a;
    int16_t  b;
    int16_t  c;
} te_output_t;

#define TE_AUDIO_RATE        44100  // module audio is always S16 stereo at this rate; TERMinator mixes it
#define TE_AUDIO_MAX_FRAMES  8192   // the most frames one TE_OUT_AUDIO record may carry
#define TE_STORE_MAX_BYTES   65536  // the most a module may keep in its settings blob

#endif
