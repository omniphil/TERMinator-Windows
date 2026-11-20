/*
 * gamesandbox_probe.c -- stands in for TERMinator so a TRACE module can be tested without a BBS or a window.
 *
 *   gamesandbox_probe.exe <gamesandbox.exe> <module.wasm> [-seconds N] [-assets <dir>] [-store <file>]
 *                       [-key <scancode>] [-keys <code@ms[:hold],...>] [-data <text>] [-shot <file.bmp>] [-saves <dir>] [-quiet]
 *                       [-type <ms>:<text>] [-recs <type,flags,a,b,c@ms;...>] [-size <width>x<height>]
 *                       [-msgs <file>] [-direct | -directtest] [-pmv2]
 *
 * -data may hold several messages separated by '|' ("mouse1|rumble"), sent in order at the start.
 * -msgs sends messages from a file, binary ones too (a header line, a newline, a payload), each at its time: records
 * of [u32 at_ms][u32 length][bytes], little-endian. What a door that sends binary state would send.
 * -recs sends raw input records at those times, e.g. "13,1,0,100,50@1500;4,1,1,0,0@1600" (a pointer position, then a
 * left click), for input TERMinator would send (mouse, gamepad) that has no switch of its own here.
 *
 * It does what TERMinator's EngineModuleHost does: creates the shared-memory frame buffer and its event, starts the
 * sandbox host, writes input records to it, reads the records it sends back, and feeds it the flow-control updates
 * that let it send sound and data. Then it reports what happened: frame rate, sound, what the module told the door.
 * Sound is counted, not played, and it is "consumed" at the real rate so the module sees a queue that drains.
 *
 * Linux/macOS: the same, the POSIX way (engine_contract.h): the frame buffer is a file passed with -frame, and frames
 * are counted from TE_OUT_FRAME records instead of the frame-ready event.
 */

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <signal.h>
#include <spawn.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>
#endif
#include <math.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "engine_contract.h"

#ifndef _WIN32
/* POSIX stand-ins for the few Win32 names the shared code uses */
typedef int           HANDLE;   /* a file descriptor */
typedef uint32_t      DWORD;
typedef long          LONG;
typedef uint64_t      ULONGLONG;
typedef pthread_mutex_t CRITICAL_SECTION;
#define InitializeCriticalSection(m) pthread_mutex_init((m), NULL)
#define EnterCriticalSection(m)      pthread_mutex_lock(m)
#define LeaveCriticalSection(m)      pthread_mutex_unlock(m)
#define InterlockedIncrement(p)      __atomic_add_fetch((p), 1, __ATOMIC_SEQ_CST)
#define InterlockedExchangeAdd(p, v) __atomic_fetch_add((p), (v), __ATOMIC_SEQ_CST)
#define Sleep(ms)                    usleep((useconds_t)(ms) * 1000)
#define strtok_s                     strtok_r

extern char **environ;

static ULONGLONG GetTickCount64(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (ULONGLONG)ts.tv_sec * 1000 + (ULONGLONG)ts.tv_nsec / 1000000;
}

/* WriteFile on a pipe: all of it, through EINTR and partial writes */
static int WriteFile(HANDLE fd, const void *buf, DWORD len, DWORD *wrote, void *unused)
{
    const char *p = (const char *)buf;
    size_t left = len;
    (void)unused;
    while (left > 0) {
        ssize_t n = write(fd, p, left);
        if (n < 0 && errno == EINTR)
            continue;
        if (n <= 0)
            break;
        p += n;
        left -= (size_t)n;
    }
    *wrote = (DWORD)(len - left);
    return left == 0;
}
#endif

#define CAP_W 3840   /* the same frame buffer TERMinator gives a module (TraceModules.WasmModule) */
#define CAP_H 2400
#define AUDIO_QUEUE_FRAMES 22050   /* the same half-second queue TERMinator keeps (TraceAudioStream) */
#define SEND_BYTES_PER_SEC (32 * 1024)

static HANDLE g_child_in, g_child_out;   /* our ends of the child's stdin/stdout */
static CRITICAL_SECTION g_in_lock;
static volatile LONG g_frames_seen, g_audio_frames, g_data_msgs, g_quiet, g_stop;
static volatile LONG g_direct_asked;   /* -direct: the module asked to present into the window (TE_OUT_DIRECT) */

static void send_record(uint8_t type, uint8_t flags, uint16_t a, int16_t b, int16_t c)
{
    te_input_t rec;
    DWORD wrote;
    rec.type = type;
    rec.flags = flags;
    rec.a = a;
    rec.b = b;
    rec.c = c;
    EnterCriticalSection(&g_in_lock);
    WriteFile(g_child_in, &rec, sizeof(rec), &wrote, NULL);
    LeaveCriticalSection(&g_in_lock);
}

static void send_data(const char *text)
{
    te_input_t rec = { 0 };
    DWORD wrote;
    size_t len = strlen(text);
    rec.type = TE_IN_DATA;
    rec.a = (uint16_t)len;
    EnterCriticalSection(&g_in_lock);
    WriteFile(g_child_in, &rec, sizeof(rec), &wrote, NULL);
    WriteFile(g_child_in, text, (DWORD)len, &wrote, NULL);
    LeaveCriticalSection(&g_in_lock);
}

#ifdef _WIN32
static bool read_exact(HANDLE h, void *buf, DWORD len)
{
    DWORD have = 0;
    while (have < len) {
        DWORD got;
        if (!ReadFile(h, (char *)buf + have, len - have, &got, NULL) || got == 0)
            return false;
        have += got;
    }
    return true;
}
#else
static bool read_exact(HANDLE h, void *buf, DWORD len)
{
    DWORD have = 0;
    while (have < len) {
        ssize_t got = read(h, (char *)buf + have, len - have);
        if (got < 0 && errno == EINTR)
            continue;
        if (got <= 0)
            return false;
        have += (DWORD)got;
    }
    return true;
}
#endif

/*
 * Stands in for the door's savegame handling: "get slot=N" sends the file back in pieces, "put slot=N ..." stores
 * what the game sends up. Files go in the -saves folder, named as the door names them.
 */
static const char *g_saves_dir;
static double g_audio_sumsq;     /* loudness of the module's sound: see TE_OUT_AUDIO */
static long long g_audio_samples;
static int g_audio_peak;

static void send_to_module(const char *head, const void *payload, size_t len)
{
    te_input_t rec = { 0 };
    DWORD wrote;
    size_t head_len = strlen(head);
    size_t total = head_len + (payload != NULL ? 1 + len : 0);
    char *message = (char *)malloc(total);

    if (message == NULL)
        return;
    memcpy(message, head, head_len);
    if (payload != NULL) {
        message[head_len] = '\n';
        memcpy(message + head_len + 1, payload, len);
    }
    rec.type = TE_IN_DATA;
    rec.a = (uint16_t)total;
    EnterCriticalSection(&g_in_lock);
    WriteFile(g_child_in, &rec, sizeof(rec), &wrote, NULL);
    WriteFile(g_child_in, message, (DWORD)total, &wrote, NULL);
    LeaveCriticalSection(&g_in_lock);
    free(message);
}

static void save_path(int slot, char *out, size_t size)
{
#ifdef _WIN32
    snprintf(out, size, "%s\\doomsav%d.dsg", g_saves_dir ? g_saves_dir : ".", slot);
#else
    snprintf(out, size, "%s/doomsav%d.dsg", g_saves_dir ? g_saves_dir : ".", slot);
#endif
}

static void handle_module_data(const char *data, size_t len)
{
    char head[128], path[512];
    const char *payload = NULL;
    size_t payload_len = 0, head_len;
    const char *newline = (const char *)memchr(data, '\n', len);
    int slot = -1;
    long off = 0, total = 0;

    if (len >= 6 && !memcmp(data, "typed=", 6)) {   /* tracetest's text input answer */
        printf("  probe: the module sent the door \"%.*s\"\n", (int)len, data);
        return;
    }
    head_len = newline != NULL ? (size_t)(newline - data) : len;
    if (head_len >= sizeof(head))
        head_len = sizeof(head) - 1;
    memcpy(head, data, head_len);
    head[head_len] = 0;
    if (newline != NULL) {
        payload = newline + 1;
        payload_len = len - (size_t)(payload - data);
    }
    if (strstr(head, "slot=")) sscanf(strstr(head, "slot="), "slot=%d", &slot);
    if (strstr(head, "off=")) sscanf(strstr(head, "off="), "off=%ld", &off);
    if (strstr(head, "total=")) sscanf(strstr(head, "total="), "total=%ld", &total);

    if (!strncmp(head, "get", 3)) {
        FILE *f;
        save_path(slot, path, sizeof(path));
        f = fopen(path, "rb");
        if (f == NULL) {
            char reply[64];
            snprintf(reply, sizeof(reply), "none slot=%d", slot);
            send_to_module(reply, NULL, 0);
            printf("  probe: the game asked for slot %d, which we don't have\n", slot);
            return;
        }
        {
            static unsigned char buffer[8 * 1024 * 1024];
            size_t size = fread(buffer, 1, sizeof(buffer), f);
            fclose(f);
            for (size_t o = 0; o < size; o += 3000) {
                char reply[96];
                size_t take = size - o < 3000 ? size - o : 3000;
                snprintf(reply, sizeof(reply), "data slot=%d off=%zu total=%zu", slot, o, size);
                send_to_module(reply, buffer + o, take);
            }
            printf("  probe: sent slot %d back to the game (%zu bytes)\n", slot, size);
        }
    } else if (!strncmp(head, "put", 3) && payload != NULL) {
        static unsigned char incoming[8 * 1024 * 1024];
        if (total > 0 && (size_t)off + payload_len <= sizeof(incoming)) {
            memcpy(incoming + off, payload, payload_len);
            if ((size_t)off + payload_len >= (size_t)total) {
                FILE *f;
                save_path(slot, path, sizeof(path));
                f = fopen(path, "wb");
                if (f != NULL) {
                    fwrite(incoming, 1, (size_t)total, f);
                    fclose(f);
                    printf("  probe: the game saved slot %d (%ld bytes)\n", slot, total);
                }
            }
        }
    } else if (!g_quiet) {
        printf("  door <- module: %.*s\n", (int)len, data);
    }
}

/* The records the module sends back: bytes for the door, sound, its tick rate, log lines (and frames, on POSIX). */
#ifndef _WIN32
static ULONGLONG g_run_start;
#endif
#ifdef _WIN32
static DWORD WINAPI record_thread(LPVOID param)
#else
static void *record_thread(void *param)
#endif
{
    static char payload[TE_AUDIO_MAX_FRAMES * 4];
    te_output_t rec;
    (void)param;

    while (read_exact(g_child_out, &rec, sizeof(rec))) {
        size_t len = rec.type == TE_OUT_AUDIO ? (size_t)rec.a * 4
                   : (rec.type == TE_OUT_DATA || rec.type == TE_OUT_LOG) ? rec.a : 0;
        if (len > sizeof(payload) || (len && !read_exact(g_child_out, payload, (DWORD)len)))
            break;
        switch (rec.type) {
        case TE_OUT_DATA:
            InterlockedIncrement(&g_data_msgs);
            handle_module_data(payload, len);
            break;
        case TE_OUT_AUDIO:
            InterlockedExchangeAdd(&g_audio_frames, rec.a);
            /* How loud: RMS and peak over everything sent, so modules' levels can be compared */
            for (size_t i = 0; i < len / 2; i++)
            {
                int v = ((int16_t *)payload)[i];
                g_audio_sumsq += (double)v * v;
                if (v < 0) v = -v;
                if (v > g_audio_peak) g_audio_peak = v;
            }
            g_audio_samples += len / 2;
            break;
        case TE_OUT_TICK:
            printf("  module asked for %d updates/s\n", rec.b);
            break;
        case TE_OUT_LOG:
            printf("  %.*s\n", (int)len, payload);
            break;
        case TE_OUT_MOUSE_MODE:
            printf("  module picked mouse mode %d\n", rec.b);
            break;
        case TE_OUT_PAD_RUMBLE:
            printf("  module rumbled pad %d: low %d, high %d for %d ms\n", rec.flags, rec.b, rec.c, rec.a);
            break;
        case TE_OUT_TEXT_INPUT:
            printf("  module turned text input %s\n", rec.b ? "on" : "off");
            break;
        case TE_OUT_DIRECT:
            printf("  module would present straight into the window (%s)\n", (rec.flags & 1) ? "on" : "off");
            g_direct_asked = rec.flags & 1;
            break;
        case TE_OUT_FRAME:   /* POSIX hosts only: stands in for the frame-ready event */
            InterlockedIncrement(&g_frames_seen);
            break;
        default:
            break;
        }
    }
#ifndef _WIN32
    printf("  probe: the host closed its output %llu ms in\n",
           (unsigned long long)(GetTickCount64() - g_run_start));
#endif
    return 0;
}

/* Watches the frame buffer the way TERMinator's frame reader does. */
#ifdef _WIN32
static DWORD WINAPI frame_thread(LPVOID param)
{
    HANDLE ready = (HANDLE)param;
    while (!g_stop) {
        if (WaitForSingleObject(ready, 200) == WAIT_OBJECT_0)
            InterlockedIncrement(&g_frames_seen);
    }
    return 0;
}
#endif

/* Writes the frame buffer's current contents as a .bmp, so a headless run can be looked at. */
static void save_bmp(const char *path, const te_frame_header_t *frame, const uint8_t *pixels)
{
    uint32_t w = frame->width, h = frame->height;
    uint32_t stride = w * 4, image = stride * h;
    uint8_t header[54] = { 'B', 'M' };
    FILE *f;

    if (w == 0 || h == 0 || (f = fopen(path, "wb")) == NULL)
        return;
    *(uint32_t *)(header + 2) = 54 + image;
    *(uint32_t *)(header + 10) = 54;
    *(uint32_t *)(header + 14) = 40;
    *(int32_t *)(header + 18) = (int32_t)w;
    *(int32_t *)(header + 22) = -(int32_t)h;   /* negative: top row first, as the frame buffer has it */
    *(uint16_t *)(header + 26) = 1;
    *(uint16_t *)(header + 28) = 32;
    *(uint32_t *)(header + 34) = image;
    fwrite(header, 1, sizeof(header), f);
    fwrite(pixels, 1, image, f);
    fclose(f);
    printf("probe: wrote %s (%ux%u)\n", path, w, h);
}

/*
 * -direct (-directtest also resizes and hides it): plays TERMinator's part in direct present (TE_OUT_DIRECT / TE_IN_SURFACE). When the module asks, a window
 * of the probe's own is opened at the -size and offered as the surface; at the end what's in it is saved as
 * <shot>.direct.bmp (taken from the screen on Windows, XGetImage on X11), so a run shows the picture really got there.
 * -pmv2 (Windows): the window is per-monitor DPI aware v2 like TERMinator's (app.manifest) instead of system aware,
 * which is what shows a host that isn't DPI aware itself on a scaled display (125%-250%).
 */
static int g_direct_w = 640, g_direct_h = 400;
static int g_direct_pmv2;

static void send_surface(uint32_t kind, uint64_t handle, int x, int y, int w, int h)
{
    te_input_t rec = { 0 };
    te_surface_t s;
    DWORD wrote;
    memset(&s, 0, sizeof(s));
    s.kind = kind;
    s.handle = handle;
    s.x = x;
    s.y = y;
    s.width = w;
    s.height = h;
    rec.type = TE_IN_SURFACE;
    rec.a = (uint16_t)sizeof(s);
    EnterCriticalSection(&g_in_lock);
    WriteFile(g_child_in, &rec, sizeof(rec), &wrote, NULL);
    WriteFile(g_child_in, &s, sizeof(s), &wrote, NULL);
    LeaveCriticalSection(&g_in_lock);
}

static LONG g_direct_hidden_at;
static void direct_offer(int w, int h);
static void save_pixels(const char *path, const uint8_t *bgra, int w, int h)
{
    te_frame_header_t fake;
    memset(&fake, 0, sizeof(fake));
    fake.width = (uint32_t)w;
    fake.height = (uint32_t)h;
    save_bmp(path, &fake, bgra);
}

#ifdef _WIN32
static HWND g_dwin;
static HANDLE g_dwin_ready;
static LRESULT CALLBACK dwin_proc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    if (m == WM_ERASEBKGND)
        return 1;
    return DefWindowProcA(h, m, w, l);
}
static DWORD WINAPI dwin_thread(LPVOID param)
{
    WNDCLASSA wc;
    RECT r = { 0, 0, g_direct_w, g_direct_h };
    MSG msg;
    (void)param;
    memset(&wc, 0, sizeof(wc));
    wc.lpfnWndProc = dwin_proc;
    wc.hInstance = GetModuleHandleA(NULL);
    wc.lpszClassName = "ProbeDirect";
    wc.hbrBackground = (HBRUSH)GetStockObject(GRAY_BRUSH);
    RegisterClassA(&wc);
    AdjustWindowRect(&r, WS_OVERLAPPEDWINDOW, FALSE);
    g_dwin = CreateWindowExA(WS_EX_TOPMOST, "ProbeDirect", "probe: direct present", WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN | WS_VISIBLE,
                             40, 40, r.right - r.left, r.bottom - r.top, NULL, NULL, wc.hInstance, NULL);
    SetEvent(g_dwin_ready);
    while (GetMessageA(&msg, NULL, 0, 0) > 0)
        DispatchMessageA(&msg);
    return 0;
}
static void direct_open(void)
{
    typedef BOOL (WINAPI *set_ctx_t)(void *);
    set_ctx_t set_ctx = (set_ctx_t)(void *)GetProcAddress(GetModuleHandleA("user32.dll"), "SetProcessDpiAwarenessContext");
    BOOL pmv2 = g_direct_pmv2 && set_ctx && set_ctx((void *)(INT_PTR)-4);   /* -4: PER_MONITOR_AWARE_V2 */
    if (!pmv2)
        SetProcessDPIAware();
    printf("  probe: window is %s\n", pmv2 ? "per-monitor DPI aware v2" : "system DPI aware");
    g_dwin_ready = CreateEventA(NULL, FALSE, FALSE, NULL);
    CreateThread(NULL, 0, dwin_thread, NULL, 0, NULL);
    WaitForSingleObject(g_dwin_ready, 3000);
    if (g_dwin) {
        printf("  probe: offering window %p (%dx%d) for direct present\n", (void *)g_dwin, g_direct_w, g_direct_h);
        send_surface(TE_SURFACE_HWND, (uint64_t)(UINT_PTR)g_dwin, 0, 0, g_direct_w, g_direct_h);
    }
}
static void direct_offer(int w, int h)   /* (centred, as TERMinator letterboxes: an offset shows a DPI mix-up too) */
{
    if (g_dwin)
        send_surface(TE_SURFACE_HWND, (uint64_t)(UINT_PTR)g_dwin, w > 0 ? (g_direct_w - w) / 2 : 0,
                     h > 0 ? (g_direct_h - h) / 2 : 0, w, h);
}
/* Where the module's child window really is (device pixels, in our client area): it should be where we asked */
static void direct_report(void)
{
    typedef UINT (WINAPI *dpi_t)(HWND);
    dpi_t dpi_for = (dpi_t)(void *)GetProcAddress(GetModuleHandleA("user32.dll"), "GetDpiForWindow");
    HWND child = g_dwin ? FindWindowExW(g_dwin, NULL, L"TRACEDirect", NULL) : NULL;
    RECT r;
    if (!child || !GetWindowRect(child, &r)) {
        printf("  probe: no child window from the module\n");
        return;
    }
    MapWindowPoints(NULL, g_dwin, (POINT *)&r, 2);
    printf("  probe: the module's window is at %ld,%ld %ldx%ld, dpi %u (ours %u)%s\n", r.left, r.top,
           r.right - r.left, r.bottom - r.top, dpi_for ? dpi_for(child) : 0, dpi_for ? dpi_for(g_dwin) : 0,
           IsWindowVisible(child) ? "" : ", hidden");
}
static void direct_capture(const char *path)
{
    POINT o = { 0, 0 };
    HDC screen, mem;
    HBITMAP bmp;
    BITMAPINFO bi;
    uint8_t *px;
    if (!g_dwin)
        return;
    ClientToScreen(g_dwin, &o);
    screen = GetDC(NULL);
    mem = CreateCompatibleDC(screen);
    bmp = CreateCompatibleBitmap(screen, g_direct_w, g_direct_h);
    SelectObject(mem, bmp);
    BitBlt(mem, 0, 0, g_direct_w, g_direct_h, screen, o.x, o.y, SRCCOPY);
    memset(&bi, 0, sizeof(bi));
    bi.bmiHeader.biSize = sizeof(bi.bmiHeader);
    bi.bmiHeader.biWidth = g_direct_w;
    bi.bmiHeader.biHeight = -g_direct_h;
    bi.bmiHeader.biPlanes = 1;
    bi.bmiHeader.biBitCount = 32;
    px = (uint8_t *)malloc((size_t)g_direct_w * g_direct_h * 4);
    if (px && GetDIBits(mem, bmp, 0, (UINT)g_direct_h, px, &bi, DIB_RGB_COLORS))
        save_pixels(path, px, g_direct_w, g_direct_h);
    free(px);
    DeleteObject(bmp);
    DeleteDC(mem);
    ReleaseDC(NULL, screen);
}
#else
#include <dlfcn.h>
typedef struct _XDisplay XDisplay;
typedef struct { int width, height, xoffset, format; char *data; int byte_order, bitmap_unit, bitmap_bit_order,
                 bitmap_pad, depth, bytes_per_line, bits_per_pixel; } XImageHead;   /* (the start of XImage) */
static XDisplay *g_dpy;
static unsigned long g_xwin;
static void *(*pXGetImage)(XDisplay *, unsigned long, int, int, unsigned, unsigned, unsigned long, int);
static void direct_open(void)
{
    void *x11 = dlopen("libX11.so.6", RTLD_NOW);
    XDisplay *(*pXOpenDisplay)(const char *);
    unsigned long (*pXDefaultRootWindow)(XDisplay *);
    unsigned long (*pXCreateSimpleWindow)(XDisplay *, unsigned long, int, int, unsigned, unsigned, unsigned,
                                          unsigned long, unsigned long);
    int (*pXMapWindow)(XDisplay *, unsigned long), (*pXFlush)(XDisplay *), (*pXSync)(XDisplay *, int);
    if (!x11) {
        printf("  probe: no libX11 for -direct\n");
        return;
    }
    *(void **)&pXOpenDisplay = dlsym(x11, "XOpenDisplay");
    *(void **)&pXDefaultRootWindow = dlsym(x11, "XDefaultRootWindow");
    *(void **)&pXCreateSimpleWindow = dlsym(x11, "XCreateSimpleWindow");
    *(void **)&pXMapWindow = dlsym(x11, "XMapWindow");
    *(void **)&pXFlush = dlsym(x11, "XFlush");
    *(void **)&pXSync = dlsym(x11, "XSync");
    *(void **)&pXGetImage = dlsym(x11, "XGetImage");
    g_dpy = pXOpenDisplay(NULL);
    if (!g_dpy) {
        printf("  probe: no X display for -direct\n");
        return;
    }
    g_xwin = pXCreateSimpleWindow(g_dpy, pXDefaultRootWindow(g_dpy), 40, 40, (unsigned)g_direct_w,
                                  (unsigned)g_direct_h, 0, 0, 0x808080);
    pXMapWindow(g_dpy, g_xwin);
    pXSync(g_dpy, 0);
    printf("  probe: offering X window 0x%lx (%dx%d) for direct present\n", g_xwin, g_direct_w, g_direct_h);
    send_surface(TE_SURFACE_X11, g_xwin, 0, 0, g_direct_w, g_direct_h);
}
static void direct_offer(int w, int h)
{
    if (g_xwin)
        send_surface(TE_SURFACE_X11, g_xwin, 0, 0, w, h);
}
static void direct_report(void) { }
static void direct_capture(const char *path)
{
    XImageHead *img;
    uint8_t *px;
    if (!g_dpy || !g_xwin || !pXGetImage)
        return;
    img = (XImageHead *)pXGetImage(g_dpy, g_xwin, 0, 0, (unsigned)g_direct_w, (unsigned)g_direct_h, ~0UL, 2 /* ZPixmap */);
    if (!img || img->bits_per_pixel != 32) {
        printf("  probe: couldn't read the X window back\n");
        return;
    }
    px = (uint8_t *)malloc((size_t)g_direct_w * g_direct_h * 4);
    for (int y = 0; px && y < g_direct_h; y++)
        memcpy(px + (size_t)y * g_direct_w * 4, img->data + (size_t)y * img->bytes_per_line, (size_t)g_direct_w * 4);
    if (px)
        save_pixels(path, px, g_direct_w, g_direct_h);
    free(px);
}
#endif

int main(int argc, char **argv)
{
    const char *host_exe, *module, *assets = NULL, *store = NULL, *data = NULL, *shot = NULL, *keys = NULL;
    /* -type "3000:hello": that many milliseconds in, type the text as TE_IN_TEXT records (UTF-16). ASCII as is, anything
     * else as \uXXXX or \UXXXXXXXX (Windows hands a program its command line in the ANSI code page, not UTF-8) */
    const char *type_text = NULL;
    int typed = 0;
    int size_w = 0, size_h = 0;
    int scale = 0;   /* -scale N: the display scale in percent TERMinator would report in TE_IN_RESIZE's a (1.1.6) */
    const char *recs_text = NULL;
    struct { int type, flags, a, b, c, at_ms, sent; } recs[64];
    int nrecs = 0;
    const char *msgs_file = NULL;
    struct { unsigned char *data; uint32_t len, at_ms; int sent; } msgs[512];
    int nmsgs = 0;
    int seconds = 3, key = 0;
    char keyscript[512];
    struct { int scancode, at_ms, hold_ms, sent; } script[32];
    int nscript = 0;
#ifdef _WIN32
    char name[128], path[256], cmdline[1024];
    HANDLE mapping, ready, in_read, in_write, out_read, out_write;
    te_frame_header_t *frame;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), NULL, TRUE };
    STARTUPINFOA si = { sizeof(si) };
    PROCESS_INFORMATION pi = { 0 };
#else
    char name[128], path[512];
    const char *child_argv[16];
    int nargv = 0, fd, in_pipe[2], out_pipe[2];
    size_t frame_bytes = TE_FRAME_HEADER_SIZE + (size_t)CAP_W * CAP_H * 4;
    te_frame_header_t *frame;
    posix_spawn_file_actions_t actions;
    pid_t pid;
    pthread_t thread;
#endif
    ULONGLONG start, audio_clock;
    int direct = 0, direct_sent = 0;
    LONG audio_queued = 0;
    double send_room = 0;

    if (argc < 3) {
        fprintf(stderr, "usage: gamesandbox_probe <gamesandbox.exe> <module.wasm> [-seconds N] [-assets <dir>]\n"
                        "                       [-store <file>] [-key <scancode>] [-keys <code@ms,...>] [-data <text>] [-shot <file.bmp>] [-saves <dir>] [-quiet]\n"
                        "                       [-type <ms>:<text>] [-recs <type,flags,a,b,c@ms;...>] [-size <w>x<h>] [-scale <percent>] [-direct | -directtest] [-pmv2]\n");
        return 2;
    }
    host_exe = argv[1];
    module = argv[2];
    for (int i = 3; i < argc; i++) {
        if (!strcmp(argv[i], "-seconds") && i + 1 < argc)
            seconds = atoi(argv[++i]);
        else if (!strcmp(argv[i], "-assets") && i + 1 < argc)
            assets = argv[++i];
        else if (!strcmp(argv[i], "-store") && i + 1 < argc)
            store = argv[++i];
        else if (!strcmp(argv[i], "-key") && i + 1 < argc)
            key = atoi(argv[++i]);
        else if (!strcmp(argv[i], "-data") && i + 1 < argc)
            data = argv[++i];
        else if (!strcmp(argv[i], "-keys") && i + 1 < argc)
            keys = argv[++i];
        else if (!strcmp(argv[i], "-saves") && i + 1 < argc)
            g_saves_dir = argv[++i];
        else if (!strcmp(argv[i], "-shot") && i + 1 < argc)
            shot = argv[++i];
        else if (!strcmp(argv[i], "-size") && i + 1 < argc)
            sscanf(argv[++i], "%dx%d", &size_w, &size_h);   /* the on-screen size TERMinator would report */
        else if (!strcmp(argv[i], "-scale") && i + 1 < argc)
            scale = atoi(argv[++i]);
        else if (!strcmp(argv[i], "-recs") && i + 1 < argc)
            recs_text = argv[++i];
        else if (!strcmp(argv[i], "-type") && i + 1 < argc)
            type_text = argv[++i];
        else if (!strcmp(argv[i], "-direct"))
            direct = 1;
        else if (!strcmp(argv[i], "-directtest"))
            direct = 2;
        else if (!strcmp(argv[i], "-pmv2"))
            g_direct_pmv2 = 1;
        else if (!strcmp(argv[i], "-quiet"))
            g_quiet = 1;
        else if (!strcmp(argv[i], "-msgs") && i + 1 < argc)
            msgs_file = argv[++i];
    }

    /* -keys "1@1500,28@2000": press this scancode that many milliseconds in, so a run can walk through menus */
    if (keys != NULL)
    {
        char *tok;
        snprintf(keyscript, sizeof(keyscript), "%s", keys);
        for (tok = strtok(keyscript, ","); tok != NULL && nscript < 32; tok = strtok(NULL, ","))
        {
            char *at = strchr(tok, '@');
            if (at == NULL)
                continue;
            *at++ = 0;
            script[nscript].scancode = atoi(tok);
            script[nscript].at_ms = atoi(at);
            script[nscript].hold_ms = strchr(at, ':') != NULL ? atoi(strchr(at, ':') + 1) : 0;
            script[nscript].sent = 0;
            nscript++;
        }
    }

    InitializeCriticalSection(&g_in_lock);

#ifdef _WIN32
    /* The frame buffer and its event, exactly as TERMinator sets them up */
    snprintf(name, sizeof(name), "TRACEPROBE-%lu", GetCurrentProcessId());
    snprintf(path, sizeof(path), "Local\\%s.frame", name);
    mapping = CreateFileMappingA(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0,
                                 TE_FRAME_HEADER_SIZE + CAP_W * CAP_H * 4, path);
    snprintf(path, sizeof(path), "Local\\%s.frame-ready", name);
    ready = CreateEventA(NULL, FALSE, FALSE, path);
    if (!mapping || !ready) {
        fprintf(stderr, "probe: can't create the frame buffer (%lu)\n", GetLastError());
        return 1;
    }
    frame = (te_frame_header_t *)MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, 0);
    frame->capacity_width = CAP_W;
    frame->capacity_height = CAP_H;

    /* Pipes for the module's stdin/stdout, with only the child's ends inheritable */
    CreatePipe(&in_read, &in_write, &sa, 0);
    CreatePipe(&out_read, &out_write, &sa, 0);
    SetHandleInformation(in_write, HANDLE_FLAG_INHERIT, 0);
    SetHandleInformation(out_read, HANDLE_FLAG_INHERIT, 0);
    g_child_in = in_write;
    g_child_out = out_read;

    snprintf(cmdline, sizeof(cmdline), "\"%s\" -engine %s -module \"%s\"%s%s%s%s",
             host_exe, name, module,
             assets ? " -assets \"" : "", assets ? assets : "", assets ? "\"" : "",
             "");
    if (store) {
        char tail[512];
        snprintf(tail, sizeof(tail), " -store \"%s\"", store);
        strncat(cmdline, tail, sizeof(cmdline) - strlen(cmdline) - 1);
    }
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = in_read;
    si.hStdOutput = out_write;
    si.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    printf("probe: %s\n", cmdline);
    if (!CreateProcessA(NULL, cmdline, NULL, NULL, TRUE, 0, NULL, NULL, &si, &pi)) {
        fprintf(stderr, "probe: can't start the host (%lu)\n", GetLastError());
        return 1;
    }
    CloseHandle(in_read);
    CloseHandle(out_write);

    CloseHandle(CreateThread(NULL, 0, record_thread, NULL, 0, NULL));
    CloseHandle(CreateThread(NULL, 0, frame_thread, ready, 0, NULL));
#else
    /* The frame buffer as a Linux/macOS TERMinator sets it up: a plain file, sized, capacity written, then -frame */
    {
        const char *dir = getenv("XDG_RUNTIME_DIR");
        struct stat st;
        if (dir == NULL || stat(dir, &st) != 0)
            dir = stat("/dev/shm", &st) == 0 ? "/dev/shm" : getenv("TMPDIR");
        if (dir == NULL)
            dir = "/tmp";
        snprintf(name, sizeof(name), "TRACEPROBE-%ld", (long)getpid());
        snprintf(path, sizeof(path), "%s/%s.frame", dir, name);
    }
    fd = open(path, O_RDWR | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
    if (fd < 0 || ftruncate(fd, (off_t)frame_bytes) != 0) {
        fprintf(stderr, "probe: can't create the frame buffer %s (%s)\n", path, strerror(errno));
        return 1;
    }
    frame = (te_frame_header_t *)mmap(NULL, frame_bytes, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    close(fd);
    if (frame == MAP_FAILED) {
        fprintf(stderr, "probe: can't map the frame buffer (%s)\n", strerror(errno));
        return 1;
    }
    frame->capacity_width = CAP_W;
    frame->capacity_height = CAP_H;

    /* Pipes for the module's stdin/stdout; our ends close on exec */
    signal(SIGPIPE, SIG_IGN);
    if (pipe(in_pipe) != 0 || pipe(out_pipe) != 0) {
        fprintf(stderr, "probe: pipe failed\n");
        return 1;
    }
    fcntl(in_pipe[1], F_SETFD, FD_CLOEXEC);
    fcntl(out_pipe[0], F_SETFD, FD_CLOEXEC);
    g_child_in = in_pipe[1];
    g_child_out = out_pipe[0];

    child_argv[nargv++] = host_exe;
    child_argv[nargv++] = "-engine";
    child_argv[nargv++] = name;
    child_argv[nargv++] = "-frame";
    child_argv[nargv++] = path;
    child_argv[nargv++] = "-module";
    child_argv[nargv++] = module;
    if (assets) {
        child_argv[nargv++] = "-assets";
        child_argv[nargv++] = assets;
    }
    if (store) {
        child_argv[nargv++] = "-store";
        child_argv[nargv++] = store;
    }
    child_argv[nargv] = NULL;
    printf("probe:");
    for (int i = 0; i < nargv; i++)
        printf(" %s", child_argv[i]);
    printf("\n");
    fflush(stdout);

    posix_spawn_file_actions_init(&actions);
    posix_spawn_file_actions_adddup2(&actions, in_pipe[0], STDIN_FILENO);
    posix_spawn_file_actions_adddup2(&actions, out_pipe[1], STDOUT_FILENO);
    posix_spawn_file_actions_addclose(&actions, in_pipe[0]);
    posix_spawn_file_actions_addclose(&actions, out_pipe[1]);
    if ((fd = posix_spawn(&pid, host_exe, &actions, NULL, (char *const *)child_argv, environ)) != 0) {
        fprintf(stderr, "probe: can't start the host (%s)\n", strerror(fd));
        return 1;
    }
    posix_spawn_file_actions_destroy(&actions);
    close(in_pipe[0]);
    close(out_pipe[1]);

    g_run_start = GetTickCount64();
    pthread_create(&thread, NULL, record_thread, NULL);
    pthread_detach(thread);
#endif

    send_record(TE_IN_RESIZE, 0, (uint16_t)scale, 640, 400);
    if (data) {
        char messages[1024], *msg, *next;
        snprintf(messages, sizeof(messages), "%s", data);
        for (msg = messages; msg != NULL; msg = next) {
            next = strchr(msg, '|');
            if (next != NULL)
                *next++ = 0;
            send_data(msg);
        }
    }
    if (msgs_file) {
        FILE *mf = fopen(msgs_file, "rb");
        uint32_t head[2];
        while (mf != NULL && nmsgs < 512 && fread(head, 4, 2, mf) == 2) {
            msgs[nmsgs].at_ms = head[0];
            msgs[nmsgs].len = head[1];
            msgs[nmsgs].data = (unsigned char *)malloc(head[1] ? head[1] : 1);
            msgs[nmsgs].sent = 0;
            if (msgs[nmsgs].data == NULL || fread(msgs[nmsgs].data, 1, head[1], mf) != head[1])
                break;
            nmsgs++;
        }
        if (mf != NULL)
            fclose(mf);
        else
            fprintf(stderr, "probe: can't read %s\n", msgs_file);
    }
    if (recs_text) {
        char list[1024], *tok, *save = NULL;
        snprintf(list, sizeof(list), "%s", recs_text);
        for (tok = strtok_s(list, ";", &save); tok != NULL && nrecs < 64; tok = strtok_s(NULL, ";", &save)) {
            if (sscanf(tok, "%d,%d,%d,%d,%d@%d", &recs[nrecs].type, &recs[nrecs].flags, &recs[nrecs].a,
                       &recs[nrecs].b, &recs[nrecs].c, &recs[nrecs].at_ms) == 6) {
                recs[nrecs].sent = 0;
                nrecs++;
            }
        }
    }

    /* Like the door: tell the game which saves this player has, sending only each one's description */
    if (g_saves_dir) {
        for (int slot = 0; slot < 80; slot++) {
            char path[512], head[64];
            unsigned char description[24];
            FILE *f;
            save_path(slot, path, sizeof(path));
            f = fopen(path, "rb");
            if (f == NULL)
                continue;
            if (fread(description, 1, sizeof(description), f) == sizeof(description)) {
                snprintf(head, sizeof(head), "list slot=%d", slot);
                send_to_module(head, description, sizeof(description));
                printf("  probe: this player has a save in slot %d\n", slot);
            }
            fclose(f);
        }
    }
    if (size_w > 0 && size_h > 0) {
        printf("  probe: shown at %dx%d device pixels, scale %d%%\n", size_w, size_h, scale);
        send_record(TE_IN_RESIZE, 0, (uint16_t)scale, (int16_t)size_w, (int16_t)size_h);
    }
    if (key) {
        send_record(TE_IN_KEY, 1, (uint16_t)key, 0, 0);
        send_record(TE_IN_KEY, 0, (uint16_t)key, 0, 0);
    }

    /* Run for a while, keeping the module told how much room it has. Sound is drained at the real rate, so the
     * module has to keep up with a sound card the way it would on a player's PC. */
    start = audio_clock = GetTickCount64();
    while (GetTickCount64() - start < (ULONGLONG)seconds * 1000) {
        ULONGLONG now = GetTickCount64();
        /* A sound card plays TE_AUDIO_RATE frames a second, so that is what has left the queue by now */
        LONG played = (LONG)((now - start) * TE_AUDIO_RATE / 1000);
        LONG queued = g_audio_frames - played;
        LONG room;

        if (queued < 0)
            queued = 0;
        audio_queued = queued;
        room = AUDIO_QUEUE_FRAMES - queued;
        if (room < 0)
            room = 0;
        send_record(TE_IN_AUDIO_ROOM, 0, (uint16_t)(room > 65535 ? 65535 : room), 0, 0);
        if (direct && g_direct_asked && !direct_sent) {
            direct_sent = 1;
            if (size_w > 0 && size_h > 0) {
                g_direct_w = size_w;
                g_direct_h = size_h;
            }
            direct_open();
        }
        /* -direct also tries the changes a real window makes: smaller halfway through, hidden at three quarters (frames
         * should then come through the frame buffer again): -directtest */
        if (direct == 2 && direct_sent == 1 && (long)(now - start) >= (long)seconds * 500) {
            direct_sent = 2;
            printf("  probe: the picture's place shrinks to %dx%d\n", g_direct_w * 3 / 4, g_direct_h * 3 / 4);
            direct_offer(g_direct_w * 3 / 4, g_direct_h * 3 / 4);
        }
        if (direct_sent == 2 && (long)(now - start) >= (long)seconds * 750) {
            direct_sent = 3;
            direct_report();
            g_direct_hidden_at = g_frames_seen;
            printf("  probe: the picture is hidden (frames so far %ld)\n", (long)g_frames_seen);
            direct_offer(0, 0);
        }

        for (int i = 0; i < nmsgs; i++) {
            if (!msgs[i].sent && (long)(now - start) >= (long)msgs[i].at_ms) {
                te_input_t rec = { 0 };
                DWORD wrote;
                msgs[i].sent = 1;
                rec.type = TE_IN_DATA;
                rec.a = (uint16_t)msgs[i].len;
                EnterCriticalSection(&g_in_lock);
                WriteFile(g_child_in, &rec, sizeof(rec), &wrote, NULL);
                WriteFile(g_child_in, msgs[i].data, msgs[i].len, &wrote, NULL);
                LeaveCriticalSection(&g_in_lock);
            }
        }
        for (int i = 0; i < nrecs; i++) {
            if (!recs[i].sent && (long)(now - start) >= recs[i].at_ms) {
                recs[i].sent = 1;
                send_record((uint8_t)recs[i].type, (uint8_t)recs[i].flags, (uint16_t)recs[i].a,
                            (int16_t)recs[i].b, (int16_t)recs[i].c);
            }
        }
        if (type_text != NULL && !typed && strchr(type_text, ':') != NULL
            && (long)(now - start) >= atoi(type_text))
        {
            const unsigned char *t = (const unsigned char *)strchr(type_text, ':') + 1;
            typed = 1;
            while (*t) {
                uint32_t cp = *t++;
                if (cp == '{' && strchr((const char *)t, '}') != NULL) {
                    cp = (uint32_t)strtoul((const char *)t, NULL, 16);
                    t = (const unsigned char *)strchr((const char *)t, '}') + 1;
                }
                if (cp >= 0x10000) {
                    send_record(TE_IN_TEXT, 0, (uint16_t)(0xD800 + ((cp - 0x10000) >> 10)), 0, 0);
                    send_record(TE_IN_TEXT, 0, (uint16_t)(0xDC00 + ((cp - 0x10000) & 0x3FF)), 0, 0);
                } else {
                    send_record(TE_IN_TEXT, 0, (uint16_t)cp, 0, 0);
                }
            }
            printf("  probe: typed \"%s\"\n", (const char *)strchr(type_text, ':') + 1);
        }

        for (int i = 0; i < nscript; i++)
        {
            /* 256 + scancode is the E0 (extended) key, e.g. 328 = Up; ":ms" holds it down that long */
            uint8_t ext = script[i].scancode >= 256 ? 2 : 0;
            uint16_t code = (uint16_t)(script[i].scancode & 0xFF);
            if (script[i].sent == 0 && (long)(now - start) >= script[i].at_ms)
            {
                script[i].sent = 1;
                send_record(TE_IN_KEY, 1 | ext, code, 0, 0);
                if (script[i].hold_ms <= 0)
                {
                    send_record(TE_IN_KEY, ext, code, 0, 0);
                    script[i].sent = 2;
                }
                printf("  probe: key %d at %ld ms\n", script[i].scancode, (long)(now - start));
            }
            else if (script[i].sent == 1 && (long)(now - start) >= script[i].at_ms + script[i].hold_ms)
            {
                send_record(TE_IN_KEY, ext, code, 0, 0);
                script[i].sent = 2;
            }
        }

        send_room += 10.0 * SEND_BYTES_PER_SEC / 1000.0;
        if (send_room > 4096)
            send_room = 4096;
        send_record(TE_IN_SEND_ROOM, 0, (uint16_t)((int)send_room / 64), 0, 0);
        Sleep(10);
    }
    g_stop = 1;

    {
        double elapsed = (GetTickCount64() - start) / 1000.0;
        printf("\nprobe: %ld frames in %.1f s (%.1f fps), %ld audio frames (%.2f s of sound), %ld messages to the door\n",
               g_frames_seen, elapsed, g_frames_seen / elapsed, g_audio_frames,
               g_audio_frames / (double)TE_AUDIO_RATE, g_data_msgs);
        if (g_audio_samples > 0)
            printf("probe: sound level %.1f dBFS RMS, peak %.1f dBFS\n",
                   10.0 * log10(g_audio_sumsq / g_audio_samples / (32768.0 * 32768.0) + 1e-12),
                   20.0 * log10(g_audio_peak / 32768.0 + 1e-12));
        printf("probe: last frame %ux%u%s\n", frame->width, frame->height,
               (frame->flags & TE_FLAG_ASPECT_4_3) ? " (shown at 4:3)" : "");
    }

    if (shot)
        save_bmp(shot, frame, (const uint8_t *)frame + TE_FRAME_HEADER_SIZE);
    if (direct_sent == 3)
        printf("probe: %ld frames through the frame buffer after the picture was hidden\n",
               (long)(g_frames_seen - g_direct_hidden_at));
    if (direct_sent) {
        char path[600];
        direct_report();
        snprintf(path, sizeof(path), "%s.direct.bmp", shot ? shot : "probe");
        direct_capture(path);
    }

#ifdef _WIN32
    CloseHandle(g_child_in);   /* EOF: the module quits, like TERMinator closing the session */
    if (WaitForSingleObject(pi.hProcess, 3000) == WAIT_TIMEOUT) {
        printf("probe: the module didn't quit on EOF; killing it\n");
        TerminateProcess(pi.hProcess, 1);
    }
    {
        DWORD code = 0;
        GetExitCodeProcess(pi.hProcess, &code);
        printf("probe: host exit code %lu\n", code);
        return code == 0 ? 0 : 1;
    }
#else
    close(g_child_in);   /* EOF: the module quits, like TERMinator closing the session */
    {
        int status = 0;
        pid_t done = 0;
        for (int waited = 0; waited < 3000 && (done = waitpid(pid, &status, WNOHANG)) == 0; waited += 10)
            usleep(10000);
        if (done == 0) {
            printf("probe: the module didn't quit on EOF; killing it\n");
            kill(pid, SIGKILL);
            waitpid(pid, &status, 0);
        }
        munmap(frame, frame_bytes);
        unlink(path);
        if (WIFSIGNALED(status)) {
            printf("probe: host killed by signal %d\n", WTERMSIG(status));
            return 1;
        }
        printf("probe: host exit code %d\n", WEXITSTATUS(status));
        return WEXITSTATUS(status) == 0 ? 0 : 1;
    }
#endif
}
