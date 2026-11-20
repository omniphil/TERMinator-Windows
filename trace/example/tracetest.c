/*
 * tracetest.c -- a small TRACE module that uses every part of the TRACE API, as both a test and an example.
 *
 * Build (WSL/Linux, wasi-sdk): make -C trace/example
 * Run headless:               trace/bin/gamesandbox_probe.exe (see trace/tools/gamesandbox_probe.c)
 *
 * What it does, once a second and on every tick:
 *   - asks for 35 updates a second and draws a bar that moves with the clock (tick + time)
 *   - plays a quiet tone, topping the queue up as it drains          (audio)
 *   - counts how many times it has ever been run and shows it        (store)
 *   - tells the door how it's doing                                  (send)
 *   - shows the size of an asset the door named, and its first bytes (assets)
 *   - draws the last key it was sent                                 (input)
 *   - stops with exit code 3 when the door sends "quit"               (quit)
 *   - when the door sends "text", turns text input on, collects what the player types and, on Enter, sends the door
 *     "typed=<text>" (UTF-8) and turns it off again                   (text input)
 *   - "mouse0".."mouse3" picks a mouse mode; draws a cross at the pointer (pointer modes) or a dot that the relative
 *     movement pushes around (captured), and tells the door "click x,y button b" / "move dx,dy"   (mouse)
 *   - draws each gamepad's sticks and triggers, tells the door about buttons and pads coming and going, and rumbles
 *     pad 0 when the door sends "rumble"                                (gamepad)
 */

#include <stdint.h>
#include <string.h>
#include <stdio.h>

#include "trace_api.h"

#define WIDTH   320
#define HEIGHT  200

static uint32_t g_pixels[WIDTH * HEIGHT];
static int32_t  g_runs;            /* from the settings blob: how many times this module has been run */
static int32_t  g_last_key;
static int32_t  g_last_send_ms;
static int32_t  g_last_move_ms;
static char     g_asset[65];       /* the asset hash the door gave us, if any */
static int32_t  g_asset_bytes;
static double   g_phase;
static int      g_typing;          /* text input is on */
static char     g_typed[256];      /* what the player has typed so far, UTF-8 */
static int      g_typed_len;
static uint16_t g_high_surrogate;  /* first half of a character outside the BMP */
static int      g_mouse_mode;
static int      g_mouse_x = -1, g_mouse_y = -1, g_mouse_over; /* pointer position in our frame (pointer modes) */
static int      g_dot_x = WIDTH / 2, g_dot_y = HEIGHT / 2;    /* pushed around by relative movement (captured) */
static int      g_moved_x, g_moved_y;                        /* relative movement since the last report */
static int16_t  g_axes[4][6];                                /* each pad's sticks and triggers */
static int      g_pads;                                      /* bit per connected pad */

static void log_line(const char *text)
{
    trace_log(text, (int32_t)strlen(text));
}

/* A 5x7 block font is overkill for a test: draw a bar per value instead. */
static void bar(int row, int width, uint32_t colour)
{
    if (row < 0 || row + 6 >= HEIGHT)
        return;
    if (width < 0)
        width = 0;
    if (width > WIDTH)
        width = WIDTH;
    for (int y = row; y < row + 6; y++)
        for (int x = 0; x < width; x++)
            g_pixels[y * WIDTH + x] = colour;
}

int32_t trace_init(void)
{
    /* Settings that survive between sessions: count the runs and write it straight back */
    if (trace_store_read(&g_runs, (int32_t)sizeof(g_runs)) != (int32_t)sizeof(g_runs))
        g_runs = 0;
    g_runs++;
    trace_store_write(&g_runs, (int32_t)sizeof(g_runs));

    trace_set_tick(35);            /* a game's rate: 35 updates a second, whether or not anything happens */
    log_line("tracetest: started");
    return 0;
}

void *trace_alloc(int32_t size)
{
    static char pool[8192];        /* the host only passes small payloads in */
    return size > 0 && size <= (int32_t)sizeof(pool) ? pool : 0;
}

void trace_free(void *ptr) { (void)ptr; }

void trace_on_resize(int32_t width, int32_t height) { (void)width; (void)height; }

/* The door sends "asset=<64 hex>" to point us at a file it uploaded, or "quit". Anything else is just logged. */
void trace_on_data(const char *data, int32_t length)
{
    if (length == 4 && !memcmp(data, "quit", 4)) {
        log_line("tracetest: the door said quit");
        trace_quit(3);             /* ends the sandbox process with exit code 3 */
    }
    if (length == 6 && !memcmp(data, "mouse", 5) && data[5] >= '0' && data[5] <= '3') {
        g_mouse_mode = data[5] - '0';
        trace_mouse_mode(g_mouse_mode);
    }
    if (length == 6 && !memcmp(data, "rumble", 6))
        trace_pad_rumble(0, 24000, 16000, 400);
    if (length == 4 && !memcmp(data, "text", 4)) {
        g_typing = 1;
        g_typed_len = 0;
        trace_text_input(1);       /* the keyboard is ours now, and typed characters come in as TRACE_INPUT_TEXT */
        log_line("tracetest: text input on");
    }
    if (length == 6 + 64 && !memcmp(data, "asset=", 6)) {
        memcpy(g_asset, data + 6, 64);
        g_asset[64] = 0;
        g_asset_bytes = trace_asset_size(g_asset);
        {
            /* Read its first bytes, and across its end (only what is there comes back) */
            uint8_t head[4] = { 0 }, tail[100];
            int32_t got_head = trace_asset_read(g_asset, 0, head, 4);
            int32_t got_tail = trace_asset_read(g_asset, g_asset_bytes - 10, tail, (int32_t)sizeof(tail));
            char msg[160];
            snprintf(msg, sizeof(msg), "tracetest: asset %.8s... is %d bytes, starts %02x%02x%02x%02x (%d), %d at the end",
                     g_asset, g_asset_bytes, head[0], head[1], head[2], head[3], got_head, got_tail);
            log_line(msg);
            /* ...and tell the door what we could read (an imported file reads exactly like a sent one) */
            trace_send(msg + 11, (int32_t)strlen(msg + 11));
        }
    } else {
        char msg[128];
        int n = length < 100 ? length : 100;
        snprintf(msg, sizeof(msg), "tracetest: door said %.*s", n, data);
        log_line(msg);
    }
}

/* Appends one Unicode character to g_typed as UTF-8. */
static void add_typed(uint32_t cp)
{
    char out[4];
    int n = cp < 0x80 ? 1 : cp < 0x800 ? 2 : cp < 0x10000 ? 3 : 4;
    if (g_typed_len + n >= (int)sizeof(g_typed))
        return;
    if (n == 1) out[0] = (char)cp;
    else if (n == 2) { out[0] = (char)(0xC0 | cp >> 6); out[1] = (char)(0x80 | (cp & 0x3F)); }
    else if (n == 3) { out[0] = (char)(0xE0 | cp >> 12); out[1] = (char)(0x80 | (cp >> 6 & 0x3F)); out[2] = (char)(0x80 | (cp & 0x3F)); }
    else { out[0] = (char)(0xF0 | cp >> 18); out[1] = (char)(0x80 | (cp >> 12 & 0x3F)); out[2] = (char)(0x80 | (cp >> 6 & 0x3F)); out[3] = (char)(0x80 | (cp & 0x3F)); }
    memcpy(g_typed + g_typed_len, out, (size_t)n);
    g_typed_len += n;
}

void trace_on_input(int32_t type, int32_t flags, int32_t a, int32_t b, int32_t c)
{
    (void)b; (void)c;
    if (type == 1 && (flags & 1))   /* TE_IN_KEY, pressed */
    {
        g_last_key = a;
        if (g_typing && a == 28)    /* Enter: the player is done */
        {
            char msg[6 + sizeof(g_typed)];
            memcpy(msg, "typed=", 6);
            memcpy(msg + 6, g_typed, (size_t)g_typed_len);
            trace_send(msg, 6 + g_typed_len);
            trace_text_input(0);    /* the keyboard goes back to where it was */
            g_typing = 0;
            log_line("tracetest: text input off");
        }
    }
    if (type == TRACE_INPUT_MOUSE_POS)
    {
        g_mouse_x = b;
        g_mouse_y = c;
        g_mouse_over = flags & 1;
    }
    if (type == TRACE_INPUT_MOUSE_MOVE)
    {
        g_moved_x += b;
        g_moved_y += c;
        g_dot_x = (g_dot_x + b / 2 + WIDTH) % WIDTH;
        g_dot_y = (g_dot_y + c / 2 + HEIGHT) % HEIGHT;
    }
    if (type == TRACE_INPUT_MOUSE_BUTTON && (flags & 1))
    {
        char msg[64];
        int n = g_mouse_mode == TRACE_MOUSE_CAPTURED
            ? snprintf(msg, sizeof(msg), "click button %d (captured)", a)
            : snprintf(msg, sizeof(msg), "click %d,%d button %d%s", g_mouse_x, g_mouse_y, a, g_mouse_over ? "" : " (off the picture)");
        trace_send(msg, n);
    }
    if (type == TRACE_INPUT_PAD_AXIS && c >= 0 && c < 4 && a >= 0 && a < 6)
        g_axes[c][a] = (int16_t)b;
    if (type == TRACE_INPUT_PAD_BUTTON)
    {
        char msg[48];
        int n = snprintf(msg, sizeof(msg), "pad %d button %d %s", b, a, (flags & 1) ? "down" : "up");
        trace_send(msg, n);
    }
    if (type == TRACE_INPUT_PAD_DEVICE && a >= 0 && a < 4)
    {
        char msg[32];
        int n = snprintf(msg, sizeof(msg), "pad %d %s", a, (flags & 1) ? "plugged in" : "removed");
        g_pads = (flags & 1) ? g_pads | 1 << a : g_pads & ~(1 << a);
        trace_send(msg, n);
    }
    if (type == TRACE_INPUT_TEXT && g_typing)
    {
        uint16_t u = (uint16_t)a;
        if (u >= 0xD800 && u < 0xDC00)
            g_high_surrogate = u;   /* the second half follows */
        else if (u >= 0xDC00 && u < 0xE000 && g_high_surrogate)
        {
            add_typed(0x10000 + ((uint32_t)(g_high_surrogate - 0xD800) << 10) + (u - 0xDC00));
            g_high_surrogate = 0;
        }
        else
            add_typed(u);
    }
}

/* Keep the sound queue topped up with a quiet tone, so a gap in it is audible at once. */
static void fill_audio(void)
{
    static int16_t frames[1024 * 2];
    int room = trace_audio_room();
    while (room >= 1024) {
        for (int i = 0; i < 1024; i++) {
            /* ~440 Hz, well below full scale */
            double s = g_phase;
            int16_t v = (int16_t)(3000.0 * (s < 0.5 ? 1.0 : -1.0));
            frames[i * 2] = v;
            frames[i * 2 + 1] = v;
            g_phase += 440.0 / 44100.0;
            if (g_phase >= 1.0)
                g_phase -= 1.0;
        }
        if (trace_audio_write(frames, 1024) <= 0)
            break;
        room = trace_audio_room();
    }
}

void trace_update(void)
{
    int32_t now = trace_time_ms();

    memset(g_pixels, 0, sizeof(g_pixels));
    bar(10, (now / 10) % WIDTH, 0xFF55FFFF);          /* moves with the clock: proves the tick runs */
    bar(30, g_runs * 4, 0xFF55FF55);                  /* how many times this module has ever run */
    bar(50, g_last_key * 2, 0xFFFFAA00);              /* the last key TERMinator sent */
    bar(70, g_asset_bytes / 4096, 0xFF5599FF);        /* the size of the door's asset */
    bar(90, trace_audio_room() / 128, 0xFFAAAAAA);    /* room left in the sound queue */

    /* The mouse: a cross at the pointer, or the dot that relative movement pushes */
    if (g_mouse_mode == TRACE_MOUSE_CAPTURED)
    {
        for (int d = -3; d <= 3; d++)
            for (int e = -3; e <= 3; e++)
                if (g_dot_x + d >= 0 && g_dot_x + d < WIDTH && g_dot_y + e >= 0 && g_dot_y + e < HEIGHT)
                    g_pixels[(g_dot_y + e) * WIDTH + g_dot_x + d] = 0xFFFF5555;
    }
    else if (g_mouse_mode != TRACE_MOUSE_OFF && g_mouse_over)
    {
        for (int d = -6; d <= 6; d++)
        {
            if (g_mouse_x + d >= 0 && g_mouse_x + d < WIDTH && g_mouse_y >= 0 && g_mouse_y < HEIGHT)
                g_pixels[g_mouse_y * WIDTH + g_mouse_x + d] = 0xFFFFFFFF;
            if (g_mouse_y + d >= 0 && g_mouse_y + d < HEIGHT && g_mouse_x >= 0 && g_mouse_x < WIDTH)
                g_pixels[(g_mouse_y + d) * WIDTH + g_mouse_x] = 0xFFFFFFFF;
        }
    }
    /* Each connected pad: its two sticks as dots in boxes, its triggers as bars */
    for (int pad = 0; pad < 4; pad++)
    {
        if (!(g_pads & 1 << pad))
            continue;
        int bx = 10 + pad * 78, by = 120;
        for (int stick = 0; stick < 2; stick++)
        {
            int cx = bx + 18 + stick * 36, cy = by + 20;
            int x = cx + g_axes[pad][stick * 2] * 15 / 32768, y = cy + g_axes[pad][stick * 2 + 1] * 15 / 32768;
            for (int d = -16; d <= 16; d++)
            {
                g_pixels[(cy - 16) * WIDTH + cx + d] = g_pixels[(cy + 16) * WIDTH + cx + d] = 0xFF555555;
                g_pixels[(cy + d) * WIDTH + cx - 16] = g_pixels[(cy + d) * WIDTH + cx + 16] = 0xFF555555;
            }
            for (int d = -1; d <= 1; d++)
                for (int e = -1; e <= 1; e++)
                    g_pixels[(y + e) * WIDTH + x + d] = 0xFF55FF55;
        }
        for (int t = 0; t < 2; t++)
            for (int y = by + 44; y < by + 48; y++)
                for (int x = 0; x < g_axes[pad][4 + t] * 34 / 32768; x++)
                    g_pixels[(y + t * 6) * WIDTH + bx + x] = 0xFFFFAA00;
    }

    fill_audio();

    /* Relative movement, reported to the door every half second while there is some */
    if ((g_moved_x || g_moved_y) && now - g_last_move_ms >= 500 && trace_send_room() >= 64)
    {
        char msg[48];
        int n = snprintf(msg, sizeof(msg), "move %d,%d", g_moved_x, g_moved_y);
        trace_send(msg, n);
        g_moved_x = g_moved_y = 0;
        g_last_move_ms = now;
    }

    /* Tell the door how we're doing, about once a second, and only when the link has room */
    if (now - g_last_send_ms >= 1000 && trace_send_room() >= 64) {
        char msg[64];
        int n = snprintf(msg, sizeof(msg), "tracetest %d ms, run %d, key %d", now, g_runs, g_last_key);
        trace_send(msg, n);
        g_last_send_ms = now;
    }

    trace_present(g_pixels, WIDTH, HEIGHT, TRACE_PRESENT_ASPECT_4_3);
}
