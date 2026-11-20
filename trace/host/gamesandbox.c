/*
 * gamesandbox.c -- TRACE (TERMinator Render And Compute Engine): runs a door-supplied WebAssembly module in a sandbox.
 *
 *   gamesandbox.exe -engine <name> -module <file.wasm> [-assets <dir>] [-store <file>]             (Windows)
 *   gamesandbox -frame <file> [-engine <name>] -module <file.wasm> [-assets <dir>] [-store <file>] (Linux, macOS)
 *
 * One source for all three platforms. On POSIX the frame buffer is a file TERMinator created (-frame) that we mmap,
 * and "frame ready" is a TE_OUT_FRAME record on stdout instead of the Windows named event (engine_contract.h).
 *
 * TERMinator starts this like any engine module (include/engine_contract.h): frames go to the shared-memory frame
 * buffer, events arrive as records on stdin, and anything going back (data for the door, sound, log lines) is written
 * as the same kind of record on stdout. The module itself is WebAssembly that a BBS door sent and TERMinator
 * cached by SHA-256. It sees only the TRACE module API (include/trace_api.h) plus a WASI with no files, no
 * environment and no arguments, so code from a board can't reach the player's PC.
 *
 * The only files it can touch are the two TERMinator names on the command line, and it opens them itself: assets the
 * door uploaded (read-only, looked up by SHA-256, never listed) and the module's own settings blob. A module never
 * sees a path, so it can't ask for one of its own.
 *
 * Threads: modules built for wasm32-wasip1-threads use pthreads. Each pthread_create calls the "wasi" "thread-spawn"
 * import, which starts a native thread running a new instance of the module on the same shared memory
 * (the wasi-threads proposal).
 */

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <pthread.h>
#include <signal.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#endif
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <wasi.h>
#include <wasm.h>
#include <wasmtime.h>

#include "engine_contract.h"
#include "gpu.h"

#ifndef _WIN32
/* ---- POSIX stand-ins for the few Win32 names the shared code uses, so that code reads the same everywhere ---- */
typedef int32_t  LONG;
typedef uint64_t ULONGLONG;
typedef int64_t  LONGLONG;
typedef pthread_mutex_t CRITICAL_SECTION;
#define InitializeCriticalSection(m) pthread_mutex_init((m), NULL)
#define EnterCriticalSection(m)      pthread_mutex_lock(m)
#define LeaveCriticalSection(m)      pthread_mutex_unlock(m)
#define InterlockedExchange(p, v)    __atomic_exchange_n((p), (v), __ATOMIC_SEQ_CST)
#define InterlockedExchangeAdd(p, v) __atomic_fetch_add((p), (v), __ATOMIC_SEQ_CST)
#define InterlockedIncrement(p)      __atomic_add_fetch((p), 1, __ATOMIC_SEQ_CST)
#define InterlockedDecrement(p)      __atomic_sub_fetch((p), 1, __ATOMIC_SEQ_CST)

static int64_t mono_ns(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000000000 + ts.tv_nsec;
}

/* An auto-reset event, like Windows CreateEvent(NULL, FALSE, FALSE, NULL) */
typedef struct {
    pthread_mutex_t lock;
    pthread_cond_t  cond;
    bool            set;
} posix_event_t;
typedef posix_event_t *HANDLE;

static HANDLE event_new(void)
{
    posix_event_t *e = (posix_event_t *)calloc(1, sizeof(*e));
    if (!e)
        return NULL;
    pthread_mutex_init(&e->lock, NULL);
#ifdef __APPLE__
    pthread_cond_init(&e->cond, NULL);   /* no pthread_condattr_setclock: timed waits use the _relative_np call */
#else
    {
        pthread_condattr_t attr;
        pthread_condattr_init(&attr);
        pthread_condattr_setclock(&attr, CLOCK_MONOTONIC);
        pthread_cond_init(&e->cond, &attr);
        pthread_condattr_destroy(&attr);
    }
#endif
    return e;
}

static void SetEvent(HANDLE e)
{
    pthread_mutex_lock(&e->lock);
    e->set = true;
    pthread_cond_signal(&e->cond);
    pthread_mutex_unlock(&e->lock);
}

/* Waits up to timeout_ns (< 0: forever, 0: just poll). True when the event was set; that resets it. */
static bool event_wait(HANDLE e, int64_t timeout_ns)
{
    int64_t deadline = timeout_ns > 0 ? mono_ns() + timeout_ns : 0;
    bool got;
    pthread_mutex_lock(&e->lock);
    while (!e->set && timeout_ns != 0) {
        if (timeout_ns < 0) {
            pthread_cond_wait(&e->cond, &e->lock);
        } else {
            int64_t left = deadline - mono_ns();
            if (left <= 0)
                break;
#ifdef __APPLE__
            {
                struct timespec rel = { (time_t)(left / 1000000000), (long)(left % 1000000000) };
                pthread_cond_timedwait_relative_np(&e->cond, &e->lock, &rel);
            }
#else
            {
                struct timespec abs = { (time_t)(deadline / 1000000000), (long)(deadline % 1000000000) };
                pthread_cond_timedwait(&e->cond, &e->lock, &abs);
            }
#endif
        }
    }
    got = e->set;
    e->set = false;
    pthread_mutex_unlock(&e->lock);
    return got;
}

/* The seqlock in the frame header is read by another process, maybe on a weakly ordered CPU (Apple silicon, ARM
 * Linux); x86-64 Windows needs nothing here */
#define FRAME_FENCE() __atomic_thread_fence(__ATOMIC_SEQ_CST)
#else
#define FRAME_FENCE() ((void)0)
#endif

#define MAX_MODULE_BYTES   (16 * 1024 * 1024)
#define MAX_MEMORY_PAGES   (1024 * 1024 * 1024 / 65536)   /* 1 GB */
#define MAX_THREADS        64
#define MAX_TICK_HZ        240
#define TRACE_SEND_MAX     4096                           /* keep in step with trace_api.h */
#define MAX_ASSET_BYTES    (64 * 1024 * 1024)
#define STORE_MAX_BYTES    TE_STORE_MAX_BYTES

/* ---- frame buffer (engine contract) ---- */
static te_frame_header_t *g_frame;
static uint8_t           *g_frame_pixels;
static uint32_t           g_cap_w, g_cap_h;
#ifdef _WIN32
static HANDLE             g_frame_event;
#endif

/* ---- event queue from stdin ---- */
typedef struct event {
    te_input_t     rec;
    char          *payload;   /* TE_IN_DATA only */
    struct event  *next;
} event_t;

static CRITICAL_SECTION g_queue_lock;
static event_t         *g_queue_head, *g_queue_tail;
static HANDLE           g_queue_event;
static volatile LONG    g_pending;   /* events waiting, for trace_input_pending */
static volatile LONG    g_eof;

/* ---- the way back to TERMinator: te_output_t records on stdout ---- */
#ifdef _WIN32
static HANDLE           g_stdout;
#endif
static CRITICAL_SECTION g_out_lock;

/* Flow control. TERMinator owns the real queues and reports what is free (TE_IN_AUDIO_ROOM / TE_IN_SEND_ROOM); we
 * subtract what we write in between, so a module that runs ahead of those reports is told to hold off, never the
 * other way round. */
static volatile LONG g_audio_room;   /* frames */
static volatile LONG g_send_room;    /* bytes */

/* ---- the module's own files, named by TERMinator ---- */
static const char *g_assets_dir;
static const char *g_store_path;
static CRITICAL_SECTION g_asset_lock;
static char   g_asset_open[65];      /* the asset we have open (its hash), if any */
#ifdef _WIN32
static HANDLE g_asset_handle = INVALID_HANDLE_VALUE;
#else
static int    g_asset_fd = -1;
#endif

static ULONGLONG g_start_ms;
static volatile LONG g_tick_hz;
#ifdef _WIN32
static HANDLE   g_tick_timer;
static LONGLONG g_qpc_freq;
static LONGLONG g_next_tick;   /* when the next update is due, in QPC counts (0 = not ticking) */
#else
static LONGLONG g_next_tick;   /* when the next update is due, in CLOCK_MONOTONIC ns (0 = not ticking) */
#endif

/* ---- wasm ---- */
static wasm_engine_t           *g_engine;
static wasmtime_module_t       *g_module;
static wasmtime_linker_t       *g_linker;
static wasmtime_sharedmemory_t *g_memory;
static CRITICAL_SECTION         g_instantiate_lock;
static volatile LONG            g_next_tid = 1;
static volatile LONG            g_threads;

static void fail(const char *what, wasmtime_error_t *error, wasm_trap_t *trap)
{
    wasm_byte_vec_t msg = { 0 };
    if (error) {
        wasmtime_error_message(error, &msg);
        wasmtime_error_delete(error);
    } else if (trap) {
        wasm_trap_message(trap, &msg);
        wasm_trap_delete(trap);
    }
    fprintf(stderr, "gamesandbox: %s%s%.*s\n", what, msg.size ? ": " : "", (int)msg.size, msg.data ? msg.data : "");
    fflush(stderr);
    wasm_byte_vec_delete(&msg);
}

/* ---------------------------------------------------------------------------------------------------------------
 * Memory access: every pointer from the module is checked against the shared memory before use
 * --------------------------------------------------------------------------------------------------------------- */

static uint8_t *wasm_ptr(uint32_t offset, uint64_t length)
{
    uint8_t *base = wasmtime_sharedmemory_data(g_memory);
    size_t size = wasmtime_sharedmemory_data_size(g_memory);
    if ((uint64_t)offset + length > size)
        return NULL;
    return base + offset;
}

static wasm_trap_t *trap(const char *msg)
{
    return wasmtime_trap_new(msg, strlen(msg));
}

/* ---------------------------------------------------------------------------------------------------------------
 * Records to TERMinator. Any wasm thread can call these, so one lock keeps a record and its payload together.
 * --------------------------------------------------------------------------------------------------------------- */

#ifdef _WIN32
static bool write_all(const void *data, size_t len)
{
    const char *p = (const char *)data;
    while (len > 0) {
        DWORD wrote = 0;
        if (!WriteFile(g_stdout, p, (DWORD)len, &wrote, NULL) || wrote == 0)
            return false;
        p += wrote;
        len -= wrote;
    }
    return true;
}
#else
static bool write_all(const void *data, size_t len)
{
    const char *p = (const char *)data;
    while (len > 0) {
        ssize_t wrote = write(STDOUT_FILENO, p, len);
        if (wrote < 0 && errno == EINTR)
            continue;
        if (wrote <= 0)
            return false;   /* EPIPE (SIGPIPE is ignored): TERMinator went away */
        p += wrote;
        len -= (size_t)wrote;
    }
    return true;
}
#endif

static bool write_record_full(uint8_t type, uint8_t flags, uint16_t a, int16_t b, int16_t c, const void *payload,
                              size_t payload_len)
{
    te_output_t rec = { 0 };
    bool ok;
    rec.type = type;
    rec.flags = flags;
    rec.a = a;
    rec.b = b;
    rec.c = c;
    EnterCriticalSection(&g_out_lock);
    ok = write_all(&rec, sizeof(rec)) && (payload_len == 0 || write_all(payload, payload_len));
    LeaveCriticalSection(&g_out_lock);
    return ok;
}

static bool write_record(uint8_t type, uint16_t a, int16_t b, const void *payload, size_t payload_len)
{
    return write_record_full(type, 0, a, b, 0, payload, payload_len);
}

#ifdef _WIN32
static int32_t now_ms(void)
{
    return (int32_t)(GetTickCount64() - g_start_ms);
}
#else
static ULONGLONG mono_ms(void)
{
    return (ULONGLONG)(mono_ns() / 1000000);
}

static int32_t now_ms(void)
{
    return (int32_t)(mono_ms() - g_start_ms);
}
#endif

/* ---------------------------------------------------------------------------------------------------------------
 * Host functions ("trace" module)
 * --------------------------------------------------------------------------------------------------------------- */

/*
 * Puts a finished picture in the frame buffer and tells TERMinator. src_stride is the source's bytes per row, which
 * is the width for a module drawing on the CPU but padded when it comes back from the GPU (gpu.c).
 */
static void publish_frame(const uint8_t *src, int32_t w, int32_t h, int32_t flags, uint32_t src_stride)
{
    size_t row = (size_t)w * 4;

    g_frame->seq++;
    FRAME_FENCE();
    g_frame->width = (uint32_t)w;
    g_frame->height = (uint32_t)h;
    g_frame->flags = (flags & 1) ? TE_FLAG_ASPECT_4_3 : 0;
    if (src_stride == row) {
        memcpy(g_frame_pixels, src, row * (size_t)h);
    } else {
        for (int32_t y = 0; y < h; y++)
            memcpy(g_frame_pixels + row * (size_t)y, src + (size_t)src_stride * (size_t)y, row);
    }
    g_frame->frames++;
    FRAME_FENCE();
    g_frame->seq++;
#ifdef _WIN32
    SetEvent(g_frame_event);
#else
    FRAME_FENCE();
    write_record(TE_OUT_FRAME, (uint16_t)g_frame->frames, 0, NULL, 0);   /* no named events on POSIX */
#endif
}

static wasm_trap_t *host_present(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                 wasmtime_val_t *results, size_t nresults)
{
    uint32_t ptr = (uint32_t)args[0].of.i32;
    int32_t w = args[1].of.i32, h = args[2].of.i32, flags = args[3].of.i32;
    uint8_t *src;
    (void)env; (void)caller; (void)nargs; (void)results; (void)nresults;

    if (w <= 0 || h <= 0 || (uint32_t)w > g_cap_w || (uint32_t)h > g_cap_h)
        return trap("present: size out of range");
    src = wasm_ptr(ptr, (uint64_t)w * h * 4);
    if (!src)
        return trap("present: pixels out of bounds");
    publish_frame(src, w, h, flags, (uint32_t)(w * 4));
    return NULL;
}

/* What gpu.c needs from us: the module's memory, the frame buffer and the log (gpu.h). */
static void gpu_capacity(int32_t *w, int32_t *h)
{
    *w = (int32_t)g_cap_w;
    *h = (int32_t)g_cap_h;
}

static void gpu_log(const char *text)
{
    write_record(TE_OUT_LOG, (uint16_t)strlen(text), 0, text, strlen(text));
}

static void gpu_want_direct(bool on)
{
    write_record_full(TE_OUT_DIRECT, on ? 1 : 0, 0, 0, 0, NULL, 0);
}

static const gpu_host_t g_gpu_host = { wasm_ptr, trap, publish_frame, gpu_capacity, gpu_log, gpu_want_direct };

static wasm_trap_t *host_input_pending(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args,
                                       size_t nargs, wasmtime_val_t *results, size_t nresults)
{
    (void)env; (void)caller; (void)args; (void)nargs; (void)nresults;
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = (g_pending > 0 || g_eof) ? 1 : 0;
    return NULL;
}

static wasm_trap_t *host_cpu_count(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                   wasmtime_val_t *results, size_t nresults)
{
#ifdef _WIN32
    DWORD n = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
#else
    long n = sysconf(_SC_NPROCESSORS_ONLN);
#endif
    (void)env; (void)caller; (void)args; (void)nargs; (void)nresults;
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = n < 1 ? 1 : n > MAX_THREADS ? MAX_THREADS : (int32_t)n;
    return NULL;
}

static wasm_trap_t *host_frame_capacity(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args,
                                        size_t nargs, wasmtime_val_t *results, size_t nresults)
{
    uint8_t *pw = wasm_ptr((uint32_t)args[0].of.i32, 4), *ph = wasm_ptr((uint32_t)args[1].of.i32, 4);
    (void)env; (void)caller; (void)nargs; (void)results; (void)nresults;
    if (!pw || !ph)
        return trap("frame_capacity: pointer out of bounds");
    memcpy(pw, &g_cap_w, 4);
    memcpy(ph, &g_cap_h, 4);
    return NULL;
}

static wasm_trap_t *host_log(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                             wasmtime_val_t *results, size_t nresults)
{
    int32_t len = args[1].of.i32;
    uint8_t *text;
    (void)env; (void)caller; (void)nargs; (void)results; (void)nresults;
    if (len < 0 || len > 4096)
        return NULL;
    text = wasm_ptr((uint32_t)args[0].of.i32, (uint64_t)len);
    if (text)
        write_record(TE_OUT_LOG, (uint16_t)len, 0, text, (size_t)len);
    return NULL;
}

/* ---------------------------------------------------------------------------------------------------------------
 * Host functions: clock and tick, the door, sound, assets, settings
 * --------------------------------------------------------------------------------------------------------------- */

/* The module is finished: end the process, which is how TERMinator learns the player quit. */
static wasm_trap_t *host_quit(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                              wasmtime_val_t *results, size_t nresults)
{
    int32_t code = args[0].of.i32;
    (void)env; (void)caller; (void)nargs; (void)results; (void)nresults;
    fflush(stdout);
#ifdef _WIN32
    ExitProcess((UINT)(code >= 0 && code < 126 ? code : 1));
#else
    _exit(code >= 0 && code < 126 ? code : 1);   /* no atexit: worker threads may still be inside the module */
#endif
    return NULL;
}

/* Typed text on or off: TERMinator decides where the keyboard goes, so this only tells it (engine_contract.h). */
static wasm_trap_t *host_text_input(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    (void)env; (void)caller; (void)nargs; (void)results; (void)nresults;
    write_record(TE_OUT_TEXT_INPUT, 0, (int16_t)(args[0].of.i32 != 0), NULL, 0);
    return NULL;
}

/* What the module wants the mouse for (TE_MOUSE_*): TERMinator does the rest, so this only tells it. */
static wasm_trap_t *host_mouse_mode(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    int32_t mode = args[0].of.i32;
    (void)env; (void)caller; (void)nargs; (void)results; (void)nresults;
    if (mode < TE_MOUSE_OFF || mode > TE_MOUSE_CAPTURED)
        mode = TE_MOUSE_OFF;
    write_record(TE_OUT_MOUSE_MODE, 0, (int16_t)mode, NULL, 0);
    return NULL;
}

static int32_t clamp_i32(int32_t v, int32_t lo, int32_t hi)
{
    return v < lo ? lo : v > hi ? hi : v;
}

/* Rumble: TERMinator drives the pad, so this only tells it. */
static wasm_trap_t *host_pad_rumble(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    (void)env; (void)caller; (void)nargs; (void)results; (void)nresults;
    write_record_full(TE_OUT_PAD_RUMBLE, (uint8_t)clamp_i32(args[0].of.i32, 0, 3),
                      (uint16_t)clamp_i32(args[3].of.i32, 0, 65535), (int16_t)clamp_i32(args[1].of.i32, 0, 32767),
                      (int16_t)clamp_i32(args[2].of.i32, 0, 32767), NULL, 0);
    return NULL;
}

static wasm_trap_t *host_time_ms(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                 wasmtime_val_t *results, size_t nresults)
{
    (void)env; (void)caller; (void)args; (void)nargs; (void)nresults;
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = now_ms();
    return NULL;
}

static wasm_trap_t *host_set_tick(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                  wasmtime_val_t *results, size_t nresults)
{
    int32_t hz = args[0].of.i32;
    (void)env; (void)caller; (void)nargs; (void)results; (void)nresults;
    if (hz < 0)
        hz = 0;
    if (hz > MAX_TICK_HZ)
        hz = MAX_TICK_HZ;
    InterlockedExchange(&g_tick_hz, hz);
    write_record(TE_OUT_TICK, 0, (int16_t)hz, NULL, 0);   /* TERMinator logs it; the loop below does the timing */
    SetEvent(g_queue_event);                              /* re-arm the timer with the new rate */
    return NULL;
}

static wasm_trap_t *host_send(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                              wasmtime_val_t *results, size_t nresults)
{
    int32_t len = args[1].of.i32;
    uint8_t *data;
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (len <= 0 || len > TRACE_SEND_MAX || g_send_room < len)
        return NULL;
    data = wasm_ptr((uint32_t)args[0].of.i32, (uint64_t)len);
    if (!data)
        return trap("send: data out of bounds");
    if (!write_record(TE_OUT_DATA, (uint16_t)len, 0, data, (size_t)len))
        return NULL;
    InterlockedExchangeAdd(&g_send_room, -len);
    results[0].of.i32 = len;
    return NULL;
}

static wasm_trap_t *host_send_room(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                   wasmtime_val_t *results, size_t nresults)
{
    LONG room = g_send_room;
    (void)env; (void)caller; (void)args; (void)nargs; (void)nresults;
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = room < 0 ? 0 : room > TRACE_SEND_MAX ? TRACE_SEND_MAX : (int32_t)room;
    return NULL;
}

static wasm_trap_t *host_audio_write(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                     wasmtime_val_t *results, size_t nresults)
{
    int32_t frames = args[1].of.i32;
    LONG room = g_audio_room;
    uint8_t *pcm;
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (frames <= 0 || room <= 0)
        return NULL;
    if (frames > TE_AUDIO_MAX_FRAMES)
        frames = TE_AUDIO_MAX_FRAMES;
    if (frames > room)
        frames = (int32_t)room;
    pcm = wasm_ptr((uint32_t)args[0].of.i32, (uint64_t)frames * 4);   /* S16 stereo */
    if (!pcm)
        return trap("audio_write: frames out of bounds");
    if (!write_record(TE_OUT_AUDIO, (uint16_t)frames, 0, pcm, (size_t)frames * 4))
        return NULL;
    InterlockedExchangeAdd(&g_audio_room, -frames);
    results[0].of.i32 = frames;
    return NULL;
}

static wasm_trap_t *host_audio_room(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    LONG room = g_audio_room;
    (void)env; (void)caller; (void)args; (void)nargs; (void)nresults;
    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = room < 0 ? 0 : (int32_t)room;
    return NULL;
}

/* An asset is only ever opened by its hash, so a module can't name a file of its own. */
static bool valid_hash(const char *hash)
{
    for (int i = 0; i < 64; i++) {
        char c = hash[i];
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            return false;
    }
    return true;
}

/* Reads the 64-character hash a module passed, into hash[65]. */
static bool read_hash(uint32_t ptr, char *hash)
{
    uint8_t *src = wasm_ptr(ptr, 64);
    if (!src)
        return false;
    memcpy(hash, src, 64);
    hash[64] = 0;
    return valid_hash(hash);
}

/* The open asset, kept open between calls: a game reads its WAD thousands of times. Call with g_asset_lock held. */
#ifdef _WIN32
static HANDLE asset_handle(const char *hash)
{
    char path[MAX_PATH];
    if (g_asset_handle != INVALID_HANDLE_VALUE && !strcmp(g_asset_open, hash))
        return g_asset_handle;
    if (!g_assets_dir)
        return INVALID_HANDLE_VALUE;
    if (g_asset_handle != INVALID_HANDLE_VALUE) {
        CloseHandle(g_asset_handle);
        g_asset_handle = INVALID_HANDLE_VALUE;
    }
    snprintf(path, sizeof(path), "%s\\%s.bin", g_assets_dir, hash);
    g_asset_handle = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING,
                                 FILE_ATTRIBUTE_NORMAL | FILE_FLAG_RANDOM_ACCESS, NULL);
    if (g_asset_handle == INVALID_HANDLE_VALUE)
        return INVALID_HANDLE_VALUE;
    memcpy(g_asset_open, hash, 65);
    return g_asset_handle;
}

static wasm_trap_t *host_asset_size(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    char hash[65];
    LARGE_INTEGER size = { 0 };
    HANDLE h;
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!read_hash((uint32_t)args[0].of.i32, hash))
        return NULL;
    EnterCriticalSection(&g_asset_lock);
    h = asset_handle(hash);
    if (h != INVALID_HANDLE_VALUE && GetFileSizeEx(h, &size) && size.QuadPart <= MAX_ASSET_BYTES)
        results[0].of.i32 = (int32_t)size.QuadPart;
    LeaveCriticalSection(&g_asset_lock);
    return NULL;
}

static wasm_trap_t *host_asset_read(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    int32_t offset = args[1].of.i32, length = args[3].of.i32;
    char hash[65];
    uint8_t *dst;
    HANDLE h;
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (offset < 0 || length <= 0 || length > MAX_ASSET_BYTES || !read_hash((uint32_t)args[0].of.i32, hash))
        return NULL;
    dst = wasm_ptr((uint32_t)args[2].of.i32, (uint64_t)length);
    if (!dst)
        return trap("asset_read: buffer out of bounds");

    EnterCriticalSection(&g_asset_lock);
    h = asset_handle(hash);
    if (h != INVALID_HANDLE_VALUE) {
        /* Overlapped offsets, so reads from different module threads don't move each other's file pointer */
        DWORD got = 0;
        OVERLAPPED ov = { 0 };
        ov.Offset = (DWORD)offset;
        if (ReadFile(h, dst, (DWORD)length, &got, &ov))
            results[0].of.i32 = (int32_t)got;
        else if (GetLastError() == ERROR_HANDLE_EOF)
            results[0].of.i32 = 0;
    }
    LeaveCriticalSection(&g_asset_lock);
    return NULL;
}
#else
static int asset_handle(const char *hash)
{
    char path[PATH_MAX];
    if (g_asset_fd >= 0 && !strcmp(g_asset_open, hash))
        return g_asset_fd;
    if (!g_assets_dir)
        return -1;
    if (g_asset_fd >= 0) {
        close(g_asset_fd);
        g_asset_fd = -1;
    }
    snprintf(path, sizeof(path), "%s/%s.bin", g_assets_dir, hash);
    g_asset_fd = open(path, O_RDONLY | O_CLOEXEC);
    if (g_asset_fd < 0)
        return -1;
    memcpy(g_asset_open, hash, 65);
    return g_asset_fd;
}

static wasm_trap_t *host_asset_size(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    char hash[65];
    struct stat st;
    int fd;
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (!read_hash((uint32_t)args[0].of.i32, hash))
        return NULL;
    EnterCriticalSection(&g_asset_lock);
    fd = asset_handle(hash);
    if (fd >= 0 && fstat(fd, &st) == 0 && st.st_size <= MAX_ASSET_BYTES)
        results[0].of.i32 = (int32_t)st.st_size;
    LeaveCriticalSection(&g_asset_lock);
    return NULL;
}

static wasm_trap_t *host_asset_read(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    int32_t offset = args[1].of.i32, length = args[3].of.i32;
    char hash[65];
    uint8_t *dst;
    int fd;
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (offset < 0 || length <= 0 || length > MAX_ASSET_BYTES || !read_hash((uint32_t)args[0].of.i32, hash))
        return NULL;
    dst = wasm_ptr((uint32_t)args[2].of.i32, (uint64_t)length);
    if (!dst)
        return trap("asset_read: buffer out of bounds");

    EnterCriticalSection(&g_asset_lock);
    fd = asset_handle(hash);
    if (fd >= 0) {
        /* pread, so reads from different module threads don't move each other's file offset */
        ssize_t got;
        do
            got = pread(fd, dst, (size_t)length, (off_t)offset);
        while (got < 0 && errno == EINTR);
        if (got > 0)
            results[0].of.i32 = (int32_t)got;
    }
    LeaveCriticalSection(&g_asset_lock);
    return NULL;
}
#endif

static wasm_trap_t *host_store_read(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                    wasmtime_val_t *results, size_t nresults)
{
    int32_t length = args[1].of.i32;
    uint8_t *dst;
    FILE *f;
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = 0;
    if (length <= 0 || length > STORE_MAX_BYTES || !g_store_path)
        return NULL;
    dst = wasm_ptr((uint32_t)args[0].of.i32, (uint64_t)length);
    if (!dst)
        return trap("store_read: buffer out of bounds");
    f = fopen(g_store_path, "rb");
    if (f) {
        results[0].of.i32 = (int32_t)fread(dst, 1, (size_t)length, f);
        fclose(f);
    }
    return NULL;
}

static wasm_trap_t *host_store_write(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args, size_t nargs,
                                     wasmtime_val_t *results, size_t nresults)
{
    int32_t length = args[1].of.i32;
    uint8_t *src;
    FILE *f;
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    results[0].of.i32 = -1;
    if (length < 0 || length > STORE_MAX_BYTES || !g_store_path)
        return NULL;
    if (length == 0) {
        remove(g_store_path);
        results[0].of.i32 = 0;
        return NULL;
    }
    src = wasm_ptr((uint32_t)args[0].of.i32, (uint64_t)length);
    if (!src)
        return trap("store_write: data out of bounds");
    f = fopen(g_store_path, "wb");
    if (f) {
        if (fwrite(src, 1, (size_t)length, f) == (size_t)length)
            results[0].of.i32 = 0;
        fclose(f);
    }
    return NULL;
}

/* ---------------------------------------------------------------------------------------------------------------
 * wasi-threads: "wasi" "thread-spawn"(start_arg) -> tid
 * --------------------------------------------------------------------------------------------------------------- */

typedef struct {
    int32_t tid;
    int32_t start_arg;
} thread_start_t;

static bool new_instance(wasmtime_store_t **store_out, wasmtime_instance_t *instance)
{
    wasmtime_store_t *store = wasmtime_store_new(g_engine, NULL, NULL);
    wasmtime_context_t *ctx = wasmtime_store_context(store);
    wasmtime_error_t *error;
    wasm_trap_t *trap_out = NULL;

    /* WASI with nothing: no preopened directories, no environment, no arguments, output discarded */
    error = wasmtime_context_set_wasi(ctx, wasi_config_new());
    if (error) {
        fail("wasi", error, NULL);
        wasmtime_store_delete(store);
        return false;
    }
    EnterCriticalSection(&g_instantiate_lock);
    error = wasmtime_linker_instantiate(g_linker, ctx, g_module, instance, &trap_out);
    LeaveCriticalSection(&g_instantiate_lock);
    if (error || trap_out) {
        fail("instantiate", error, trap_out);
        wasmtime_store_delete(store);
        return false;
    }
    *store_out = store;
    return true;
}

#ifdef _WIN32
static DWORD WINAPI wasm_thread(LPVOID param)
#else
static void *wasm_thread(void *param)
#endif
{
    thread_start_t start = *(thread_start_t *)param;
    wasmtime_store_t *store;
    wasmtime_instance_t instance;
    free(param);

    if (new_instance(&store, &instance)) {
        wasmtime_context_t *ctx = wasmtime_store_context(store);
        wasmtime_extern_t entry;
        if (wasmtime_instance_export_get(ctx, &instance, "wasi_thread_start", 17, &entry)
            && entry.kind == WASMTIME_EXTERN_FUNC) {
            wasmtime_val_t args[2] = { { .kind = WASMTIME_I32, .of.i32 = start.tid },
                                       { .kind = WASMTIME_I32, .of.i32 = start.start_arg } };
            wasm_trap_t *t = NULL;
            wasmtime_error_t *e = wasmtime_func_call(ctx, &entry.of.func, args, 2, NULL, 0, &t);
            if (e || t)
                fail("thread", e, t);
        }
        wasmtime_store_delete(store);
    }
    InterlockedDecrement(&g_threads);
    return 0;
}

static wasm_trap_t *host_thread_spawn(void *env, wasmtime_caller_t *caller, const wasmtime_val_t *args,
                                      size_t nargs, wasmtime_val_t *results, size_t nresults)
{
    thread_start_t *start;
#ifdef _WIN32
    HANDLE thread;
#else
    pthread_t thread;
    pthread_attr_t attr;
    int rc;
#endif
    (void)env; (void)caller; (void)nargs; (void)nresults;

    results[0].kind = WASMTIME_I32;
    if (InterlockedIncrement(&g_threads) > MAX_THREADS) {
        InterlockedDecrement(&g_threads);
        results[0].of.i32 = -1;  /* pthread_create fails with EAGAIN */
        return NULL;
    }
    start = (thread_start_t *)malloc(sizeof(*start));
    start->tid = InterlockedIncrement(&g_next_tid) & 0x1FFFFFFF;
    start->start_arg = args[0].of.i32;
    results[0].of.i32 = start->tid;
#ifdef _WIN32
    thread = CreateThread(NULL, 0, wasm_thread, start, 0, NULL);
    if (!thread) {
        free(start);
        InterlockedDecrement(&g_threads);
        results[0].of.i32 = -1;
        return NULL;
    }
    CloseHandle(thread);
#else
    /* An explicit stack: macOS gives secondary threads only 512 KB, which is Wasmtime's own wasm stack limit */
    pthread_attr_init(&attr);
    pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
    pthread_attr_setstacksize(&attr, 8 * 1024 * 1024);
    rc = pthread_create(&thread, &attr, wasm_thread, start);
    pthread_attr_destroy(&attr);
    if (rc != 0) {
        free(start);
        InterlockedDecrement(&g_threads);
        results[0].of.i32 = -1;
        return NULL;
    }
#endif
    return NULL;
}

/* ---------------------------------------------------------------------------------------------------------------
 * Events from TERMinator
 * --------------------------------------------------------------------------------------------------------------- */

#ifdef _WIN32
static bool read_exact(HANDLE in, void *buf, DWORD len)
{
    DWORD have = 0;
    while (have < len) {
        DWORD got;
        if (!ReadFile(in, (char *)buf + have, len - have, &got, NULL) || got == 0)
            return false;
        have += got;
    }
    return true;
}
#else
static bool read_exact(int in, void *buf, size_t len)
{
    size_t have = 0;
    while (have < len) {
        ssize_t got = read(in, (char *)buf + have, len - have);
        if (got < 0 && errno == EINTR)
            continue;
        if (got <= 0)
            return false;
        have += (size_t)got;
    }
    return true;
}
#endif

/* Folds rec into the newest queued event when both report the same continuous thing (see input_thread). */
static bool coalesce(event_t *last, const te_input_t *rec)
{
    if (last == NULL || last->rec.type != rec->type)
        return false;
    switch (rec->type) {
    case TE_IN_MOUSE_MOVE: {
        int dx = last->rec.b + rec->b, dy = last->rec.c + rec->c;
        if (dx < -32768 || dx > 32767 || dy < -32768 || dy > 32767)
            return false;
        last->rec.b = (int16_t)dx;
        last->rec.c = (int16_t)dy;
        return true;
    }
    case TE_IN_MOUSE_POS:
        if (last->rec.a != rec->a || last->rec.flags != rec->flags)
            return false;   /* a button or the over-the-picture state changed: keep both */
        last->rec.b = rec->b;
        last->rec.c = rec->c;
        return true;
    case TE_IN_PAD_AXIS:
        if (last->rec.a != rec->a || last->rec.c != rec->c)
            return false;   /* another axis or pad */
        last->rec.b = rec->b;
        return true;
    default:
        return false;
    }
}

#ifdef _WIN32
static DWORD WINAPI input_thread(LPVOID param)
{
    HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
#else
static void *input_thread(void *param)
{
    int in = STDIN_FILENO;
#endif
    (void)param;

    for (;;) {
        event_t *ev = (event_t *)calloc(1, sizeof(*ev));
        if (!ev || !read_exact(in, &ev->rec, sizeof(ev->rec))) {
            free(ev);
            break;
        }
        /* How much room TERMinator has left: flow control, not an event. It must never wake the module or make
         * trace_input_pending() say the current frame is out of date. */
        if (ev->rec.type == TE_IN_AUDIO_ROOM || ev->rec.type == TE_IN_SEND_ROOM) {
            InterlockedExchange(ev->rec.type == TE_IN_AUDIO_ROOM ? &g_audio_room : &g_send_room,
                                ev->rec.type == TE_IN_AUDIO_ROOM ? ev->rec.a : (LONG)ev->rec.a * 64);
            free(ev);
            continue;
        }
        /* Where to draw straight into TERMinator's window: for gpu.c, not an event for the module */
        if (ev->rec.type == TE_IN_SURFACE) {
            uint8_t surface[256];
            size_t n = ev->rec.a;
            bool ok = n <= sizeof(surface) && read_exact(in, surface, (unsigned)n);
            free(ev);
            if (!ok)
                break;
            gpu_set_surface(surface, n);
            continue;
        }
        if (ev->rec.type == TE_IN_DATA) {
            ev->payload = (char *)malloc((size_t)ev->rec.a + 1);
            if (!ev->payload || !read_exact(in, ev->payload, ev->rec.a)) {
                free(ev->payload);
                free(ev);
                break;
            }
        }
        EnterCriticalSection(&g_queue_lock);
        /* A mouse or a stick can report a thousand times a second. While the module hasn't taken the last report
         * yet, fold the new one into it (movement adds up; a position or an axis just takes the newer value), so a
         * busy module sees one up-to-date event instead of a backlog. Only the newest queued event is touched, so
         * the order of everything else (a click between two moves) is kept. */
        if (coalesce(g_queue_tail, &ev->rec)) {
            LeaveCriticalSection(&g_queue_lock);
            free(ev);
            SetEvent(g_queue_event);
            continue;
        }
        if (g_queue_tail)
            g_queue_tail->next = ev;
        else
            g_queue_head = ev;
        g_queue_tail = ev;
        LeaveCriticalSection(&g_queue_lock);
        InterlockedIncrement(&g_pending);
        SetEvent(g_queue_event);
    }
    InterlockedExchange(&g_eof, 1);
    SetEvent(g_queue_event);
    return 0;
}

/* ---------------------------------------------------------------------------------------------------------------
 * Setup
 * --------------------------------------------------------------------------------------------------------------- */

#ifdef _WIN32
static bool connect_frame(const char *name)
{
    char path[256];
    HANDLE mapping;
    te_frame_header_t *head;

    snprintf(path, sizeof(path), "Local\\%s.frame", name);
    mapping = OpenFileMappingA(FILE_MAP_ALL_ACCESS, FALSE, path);
    snprintf(path, sizeof(path), "Local\\%s.frame-ready", name);
    g_frame_event = OpenEventA(EVENT_MODIFY_STATE, FALSE, path);
    if (!mapping || !g_frame_event)
        return false;
    head = (te_frame_header_t *)MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, TE_FRAME_HEADER_SIZE);
    if (!head)
        return false;
    g_cap_w = head->capacity_width ? head->capacity_width : TE_FRAME_MAX_W;
    g_cap_h = head->capacity_height ? head->capacity_height : TE_FRAME_MAX_H;
    UnmapViewOfFile(head);
    g_frame = (te_frame_header_t *)MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0,
                                                TE_FRAME_HEADER_SIZE + (size_t)g_cap_w * g_cap_h * 4);
    if (!g_frame)
        return false;
    g_frame_pixels = (uint8_t *)g_frame + TE_FRAME_HEADER_SIZE;
    g_frame->magic = TE_FRAME_MAGIC;
    g_frame->version = TE_FRAME_VERSION;
    return true;
}
#else
/* POSIX: TERMinator created a plain file (on /dev/shm, $XDG_RUNTIME_DIR or $TMPDIR) and named it with -frame. Same
 * layout and size rule as the Windows mapping: header first for the capacity, then the whole buffer. */
static bool connect_frame(const char *path)
{
    int fd = open(path, O_RDWR | O_CLOEXEC);
    struct stat st;
    te_frame_header_t *head;
    size_t size;
    void *map;

    if (fd < 0)
        return false;
    if (fstat(fd, &st) != 0 || st.st_size < TE_FRAME_HEADER_SIZE) {
        close(fd);
        return false;
    }
    head = (te_frame_header_t *)mmap(NULL, TE_FRAME_HEADER_SIZE, PROT_READ, MAP_SHARED, fd, 0);
    if (head == MAP_FAILED) {
        close(fd);
        return false;
    }
    g_cap_w = head->capacity_width ? head->capacity_width : TE_FRAME_MAX_W;
    g_cap_h = head->capacity_height ? head->capacity_height : TE_FRAME_MAX_H;
    munmap(head, TE_FRAME_HEADER_SIZE);
    size = TE_FRAME_HEADER_SIZE + (size_t)g_cap_w * g_cap_h * 4;
    /* Writing past the end of a mapped file is SIGBUS, where Windows would just refuse the view */
    if ((uint64_t)st.st_size < (uint64_t)size) {
        close(fd);
        errno = EINVAL;
        return false;
    }
    map = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    close(fd);   /* the mapping stays */
    if (map == MAP_FAILED)
        return false;
    g_frame = (te_frame_header_t *)map;
    g_frame_pixels = (uint8_t *)g_frame + TE_FRAME_HEADER_SIZE;
    g_frame->magic = TE_FRAME_MAGIC;
    g_frame->version = TE_FRAME_VERSION;
    return true;
}
#endif

static wasm_functype_t *functype_i32(size_t params, size_t results)
{
    wasm_valtype_vec_t p, r;
    wasm_valtype_vec_new_uninitialized(&p, params);
    wasm_valtype_vec_new_uninitialized(&r, results);
    for (size_t i = 0; i < params; i++)
        p.data[i] = wasm_valtype_new_i32();
    for (size_t i = 0; i < results; i++)
        r.data[i] = wasm_valtype_new_i32();
    return wasm_functype_new(&p, &r);
}

static bool define_func(const char *module, const char *name, size_t params, size_t results,
                        wasmtime_func_callback_t cb)
{
    wasm_functype_t *ty = functype_i32(params, results);
    wasmtime_error_t *error = wasmtime_linker_define_func(g_linker, module, strlen(module), name, strlen(name),
                                                          ty, cb, NULL, NULL);
    wasm_functype_delete(ty);
    if (error) {
        fail(name, error, NULL);
        return false;
    }
    return true;
}

/* The module must import one shared memory ("env" "memory"); create it with the module's own limits */
static bool create_memory(wasmtime_context_t *ctx)
{
    wasm_importtype_vec_t imports;
    bool ok = false;

    wasmtime_module_imports(g_module, &imports);
    for (size_t i = 0; i < imports.size; i++) {
        const wasm_externtype_t *et = wasm_importtype_type(imports.data[i]);
        const wasm_memorytype_t *mt = wasm_externtype_as_memorytype_const(et);
        const wasm_name_t *mod = wasm_importtype_module(imports.data[i]);
        const wasm_name_t *name = wasm_importtype_name(imports.data[i]);
        if (!mt)
            continue;
        if (!wasmtime_memorytype_isshared(mt)) {
            fprintf(stderr, "gamesandbox: the module's memory must be shared (build with -pthread)\n");
            break;
        }
        {
            uint64_t max;
            if (!wasmtime_memorytype_maximum(mt, &max) || max > MAX_MEMORY_PAGES) {
                fprintf(stderr, "gamesandbox: the module asks for more than 1 GB of memory\n");
                break;
            }
        }
        {
            wasmtime_error_t *error = wasmtime_sharedmemory_new(g_engine, mt, &g_memory);
            if (error) {
                fail("shared memory", error, NULL);
                break;
            }
        }
        {
            wasmtime_extern_t item = { .kind = WASMTIME_EXTERN_SHAREDMEMORY };
            wasmtime_error_t *error;
            item.of.sharedmemory = g_memory;
            error = wasmtime_linker_define(g_linker, ctx, mod->data, mod->size, name->data, name->size, &item);
            if (error) {
                fail("define memory", error, NULL);
                break;
            }
        }
        ok = true;
        break;
    }
    wasm_importtype_vec_delete(&imports);
    if (!g_memory && ok == false)
        fprintf(stderr, "gamesandbox: the module doesn't import a shared memory\n");
    return ok;
}

static bool get_func(wasmtime_context_t *ctx, wasmtime_instance_t *instance, const char *name, wasmtime_func_t *out)
{
    wasmtime_extern_t item;
    if (!wasmtime_instance_export_get(ctx, instance, name, strlen(name), &item) || item.kind != WASMTIME_EXTERN_FUNC)
        return false;
    *out = item.of.func;
    return true;
}

static bool call(wasmtime_context_t *ctx, wasmtime_func_t *f, const char *what, wasmtime_val_t *args, size_t nargs,
                 wasmtime_val_t *results, size_t nresults)
{
    wasm_trap_t *t = NULL;
    wasmtime_error_t *e = wasmtime_func_call(ctx, f, args, nargs, results, nresults, &t);
    if (e || t) {
        fail(what, e, t);
        return false;
    }
    return true;
}

static uint8_t *read_file(const char *path, size_t *size)
{
    FILE *f = fopen(path, "rb");
    uint8_t *data;
    long len;
    if (!f)
        return NULL;
    fseek(f, 0, SEEK_END);
    len = ftell(f);
    fseek(f, 0, SEEK_SET);
    if (len <= 0 || len > MAX_MODULE_BYTES) {
        fclose(f);
        return NULL;
    }
    data = (uint8_t *)malloc((size_t)len);
    if (data && fread(data, 1, (size_t)len, f) != (size_t)len) {
        free(data);
        data = NULL;
    }
    fclose(f);
    *size = (size_t)len;
    return data;
}

/*
 * Waits for the next thing to do: an event from TERMinator, or the next update a ticking module asked for. A module
 * that can't keep up simply gets fewer updates; missed ticks are dropped rather than run back to back.
 *
 * While a GPU frame is still on its way out of the card (trace_gpu_present no longer waits for it), the wait is cut
 * into slices of about a millisecond and the frame is looked for in between, so it's shown as soon as it's ready.
 */
static void wait_for_work_now(void);

static bool tick_due(void)
{
    LONG hz = g_tick_hz;
    if (hz <= 0 || g_next_tick == 0)
        return false;           /* not ticking, or the first tick isn't set yet: keep looking for the frame */
#ifdef _WIN32
    {
        LARGE_INTEGER now;
        QueryPerformanceCounter(&now);
        return now.QuadPart >= g_next_tick;
    }
#else
    return mono_ns() >= g_next_tick;
#endif
}

/* About a millisecond, or until TERMinator sends something (true: there's work, and the event has been taken). */
static bool wait_slice(void)
{
#ifdef _WIN32
    if (g_tick_timer) {
        HANDLE handles[2] = { g_queue_event, g_tick_timer };
        LARGE_INTEGER due;
        DWORD r;
        due.QuadPart = -10000;   /* 1 ms, relative, in 100 ns units */
        SetWaitableTimer(g_tick_timer, &due, 0, NULL, NULL, FALSE);
        r = WaitForMultipleObjects(2, handles, FALSE, INFINITE);
        CancelWaitableTimer(g_tick_timer);
        return r == WAIT_OBJECT_0;
    }
    return WaitForSingleObject(g_queue_event, 1) == WAIT_OBJECT_0;
#else
    return event_wait(g_queue_event, 1000000);
#endif
}

static void wait_for_work(void)
{
    while (gpu_frames_pending()) {
        if (tick_due())
            break;              /* the normal wait sees it's due and returns at once */
        if (wait_slice())
            return;             /* an event: go and handle it */
        gpu_poll_frames();
    }
    wait_for_work_now();
}

#ifdef _WIN32
static void wait_for_work_now(void)
{
    LONG hz = g_tick_hz;
    LARGE_INTEGER now;
    LONGLONG period, delay;

    if (hz <= 0) {
        WaitForSingleObject(g_queue_event, INFINITE);
        g_next_tick = 0;
        return;
    }
    if (!g_tick_timer) {
        WaitForSingleObject(g_queue_event, (DWORD)(1000 / hz));   /* no timer: the coarse clock has to do */
        return;
    }

    QueryPerformanceCounter(&now);
    period = g_qpc_freq / hz;
    if (g_next_tick == 0 || g_next_tick > now.QuadPart + period)
        g_next_tick = now.QuadPart + period;   /* first tick, or the rate just changed */
    delay = g_next_tick - now.QuadPart;
    if (delay <= 0) {
        g_next_tick = now.QuadPart + period;
        WaitForSingleObject(g_queue_event, 0);
        return;
    }
    {
        HANDLE handles[2] = { g_queue_event, g_tick_timer };
        LARGE_INTEGER due;
        due.QuadPart = -(delay * 10000000 / g_qpc_freq);   /* relative, in 100 ns units */
        SetWaitableTimer(g_tick_timer, &due, 0, NULL, NULL, FALSE);
        if (WaitForMultipleObjects(2, handles, FALSE, INFINITE) == WAIT_OBJECT_0 + 1)
            g_next_tick += period;
        CancelWaitableTimer(g_tick_timer);
    }
}
#else
/* The same, on CLOCK_MONOTONIC: a condition-variable wait with a deadline stands in for the waitable timer */
static void wait_for_work_now(void)
{
    LONG hz = g_tick_hz;
    LONGLONG now, period, delay;

    if (hz <= 0) {
        event_wait(g_queue_event, -1);
        g_next_tick = 0;
        return;
    }

    now = mono_ns();
    period = 1000000000LL / hz;
    if (g_next_tick == 0 || g_next_tick > now + period)
        g_next_tick = now + period;   /* first tick, or the rate just changed */
    delay = g_next_tick - now;
    if (delay <= 0) {
        g_next_tick = now + period;
        event_wait(g_queue_event, 0);
        return;
    }
    if (!event_wait(g_queue_event, delay))
        g_next_tick += period;        /* the tick came first */
}
#endif

#ifdef _WIN32
/* Per-monitor DPI aware (v2), like TERMinator's own window. Without it Windows treats this process as 96 dpi and
 * scales what it puts on screen: the child window gpu.c makes for direct present was given TERMinator's device-pixel
 * rectangle and then blown up again by the display scale (2.5x at 250%), offset, cut off and blurry. Must run before
 * any window exists. Looked up at run time so the build needs no newer SDK; older Windows get the closest it has. */
static void dpi_aware(void)
{
    typedef BOOL (WINAPI *set_ctx_t)(void *);
    typedef HRESULT (WINAPI *set_aw_t)(int);
    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    HMODULE shcore;
    set_ctx_t set_ctx = user32 ? (set_ctx_t)(void *)GetProcAddress(user32, "SetProcessDpiAwarenessContext") : NULL;
    if (set_ctx && (set_ctx((void *)(INT_PTR)-4) ||                            /* PER_MONITOR_AWARE_V2 (1703+) */
                    set_ctx((void *)(INT_PTR)-3)))                             /* PER_MONITOR_AWARE (1607) */
        return;
    shcore = LoadLibraryW(L"shcore.dll");                                     /* Windows 8.1 */
    if (shcore) {
        set_aw_t set_aw = (set_aw_t)(void *)GetProcAddress(shcore, "SetProcessDpiAwareness");
        if (set_aw && SUCCEEDED(set_aw(2)))                                    /* PROCESS_PER_MONITOR_DPI_AWARE */
            return;
    }
    SetProcessDPIAware();                                                      /* Vista: system aware */
}
#endif

int main(int argc, char **argv)
{
    const char *name = NULL, *module_path = NULL;
#ifndef _WIN32
    const char *frame_path = NULL;
#endif
    wasm_config_t *config;
    wasmtime_store_t *store;
    wasmtime_context_t *ctx;
    wasmtime_instance_t instance;
    wasmtime_error_t *error;
    wasm_trap_t *t = NULL;
    wasmtime_func_t f_init, f_alloc, f_free, f_resize, f_data, f_input, f_update;
    uint8_t *bytes;
    size_t size = 0;

#ifdef _WIN32
    dpi_aware();
#endif
    for (int i = 1; i + 1 < argc; i++) {
        if (!strcmp(argv[i], "-engine"))
            name = argv[i + 1];
        else if (!strcmp(argv[i], "-module"))
            module_path = argv[i + 1];
        else if (!strcmp(argv[i], "-assets"))
            g_assets_dir = argv[i + 1];
        else if (!strcmp(argv[i], "-store"))
            g_store_path = argv[i + 1];
#ifndef _WIN32
        else if (!strcmp(argv[i], "-frame"))
            frame_path = argv[i + 1];
#endif
    }
#ifdef _WIN32
    if (!name || !module_path) {
        fprintf(stderr, "usage: gamesandbox -engine <name> -module <file.wasm>\n");
        return 2;
    }
    if (!connect_frame(name)) {
        fprintf(stderr, "gamesandbox: can't open the frame buffer for '%s' (%lu)\n", name, GetLastError());
        return 1;
    }
#else
    if (!frame_path || !module_path) {
        fprintf(stderr, "usage: gamesandbox -frame <file> [-engine <name>] -module <file.wasm>\n");
        return 2;
    }
    if (!connect_frame(frame_path)) {
        fprintf(stderr, "gamesandbox: can't open the frame buffer %s for '%s' (%s)\n", frame_path,
                name ? name : "", strerror(errno));
        return 1;
    }
    signal(SIGPIPE, SIG_IGN);   /* a closed stdout is a failed write, not a dead process */
#endif
    bytes = read_file(module_path, &size);
    if (!bytes) {
        fprintf(stderr, "gamesandbox: can't read module %s\n", module_path);
        return 1;
    }

    InitializeCriticalSection(&g_queue_lock);
    InitializeCriticalSection(&g_instantiate_lock);
    InitializeCriticalSection(&g_out_lock);
    InitializeCriticalSection(&g_asset_lock);
#ifdef _WIN32
    g_queue_event = CreateEventA(NULL, FALSE, FALSE, NULL);
    g_stdout = GetStdHandle(STD_OUTPUT_HANDLE);
    g_start_ms = GetTickCount64();
    {
        LARGE_INTEGER freq;
        QueryPerformanceFrequency(&freq);
        g_qpc_freq = freq.QuadPart;
    }
#else
    g_queue_event = event_new();
    g_start_ms = mono_ms();
#endif

    config = wasm_config_new();
    wasmtime_config_wasm_threads_set(config, true);
    wasmtime_config_shared_memory_set(config, true);
    wasmtime_config_wasm_simd_set(config, true);
    /* What C and C++ game ports reach for. Wasmtime 48 has these on already; they're set here so a later Wasmtime
     * changing its defaults can't quietly break doors that rely on them (the Quake door's setjmp does):
     *   exceptions    real setjmp/longjmp (clang -mllvm -wasm-enable-sjlj -mllvm -wasm-use-legacy-eh=false, link
     *                 -lsetjmp) and C++ exceptions (-fwasm-exceptions)
     *   tail calls    -mtail-call
     *   relaxed SIMD  -mrelaxed-simd: faster vector maths where the exact result may vary by CPU */
    wasmtime_config_wasm_exceptions_set(config, true);
    wasmtime_config_wasm_tail_call_set(config, true);
    wasmtime_config_wasm_relaxed_simd_set(config, true);
    wasmtime_config_cranelift_opt_level_set(config, WASMTIME_OPT_LEVEL_SPEED);
    g_engine = wasm_engine_new_with_config(config);

    error = wasmtime_module_new(g_engine, bytes, size, &g_module);
    free(bytes);
    if (error) {
        fail("compile", error, NULL);
        return 1;
    }

    g_linker = wasmtime_linker_new(g_engine);
    error = wasmtime_linker_define_wasi(g_linker);
    if (error) {
        fail("define wasi", error, NULL);
        return 1;
    }
    if (!define_func("trace", "present", 4, 0, host_present)
        || !define_func("trace", "input_pending", 0, 1, host_input_pending)
        || !define_func("trace", "cpu_count", 0, 1, host_cpu_count)
        || !define_func("trace", "frame_capacity", 2, 0, host_frame_capacity)
        || !define_func("trace", "log", 2, 0, host_log)
        || !define_func("trace", "quit", 1, 0, host_quit)
        || !define_func("trace", "time_ms", 0, 1, host_time_ms)
        || !define_func("trace", "set_tick", 1, 0, host_set_tick)
        || !define_func("trace", "text_input", 1, 0, host_text_input)
        || !define_func("trace", "mouse_mode", 1, 0, host_mouse_mode)
        || !define_func("trace", "pad_rumble", 4, 0, host_pad_rumble)
        || !define_func("trace", "send", 2, 1, host_send)
        || !define_func("trace", "send_room", 0, 1, host_send_room)
        || !define_func("trace", "audio_write", 2, 1, host_audio_write)
        || !define_func("trace", "audio_room", 0, 1, host_audio_room)
        || !define_func("trace", "asset_size", 1, 1, host_asset_size)
        || !define_func("trace", "asset_read", 4, 1, host_asset_read)
        || !define_func("trace", "store_read", 2, 1, host_store_read)
        || !define_func("trace", "store_write", 2, 1, host_store_write)
        || !define_func("wasi", "thread-spawn", 1, 1, host_thread_spawn)
        /* The graphics card (trace_gpu.h). Nothing starts until the module calls trace_gpu_available(). */
        || !gpu_register(&g_gpu_host, define_func))
        return 1;

    store = wasmtime_store_new(g_engine, NULL, NULL);
    ctx = wasmtime_store_context(store);
    error = wasmtime_context_set_wasi(ctx, wasi_config_new());
    if (error) {
        fail("wasi", error, NULL);
        return 1;
    }
    if (!create_memory(ctx))
        return 1;
    error = wasmtime_linker_instantiate(g_linker, ctx, g_module, &instance, &t);
    if (error || t) {
        fail("instantiate", error, t);
        return 1;
    }

    {
        wasmtime_func_t f_initialize;
        if (get_func(ctx, &instance, "_initialize", &f_initialize) && !call(ctx, &f_initialize, "_initialize", NULL, 0, NULL, 0))
            return 1;
    }
    if (!get_func(ctx, &instance, "trace_init", &f_init) || !get_func(ctx, &instance, "trace_alloc", &f_alloc)
        || !get_func(ctx, &instance, "trace_free", &f_free) || !get_func(ctx, &instance, "trace_on_resize", &f_resize)
        || !get_func(ctx, &instance, "trace_on_data", &f_data) || !get_func(ctx, &instance, "trace_update", &f_update)) {
        fprintf(stderr, "gamesandbox: the module is missing a trace_* export (see trace_api.h)\n");
        return 1;
    }
    bool has_input = get_func(ctx, &instance, "trace_on_input", &f_input);
    /* Optional (1.1.6): the display scale in percent, from TE_IN_RESIZE's a. A module without it never hears it */
    wasmtime_func_t f_scale;
    bool has_scale = get_func(ctx, &instance, "trace_on_scale", &f_scale);
    int32_t scale_told = 0;   /* the percent the module was last given; 0 = none yet */

    {
        wasmtime_val_t r;
        if (!call(ctx, &f_init, "trace_init", NULL, 0, &r, 1) || r.of.i32 != 0) {
            fprintf(stderr, "gamesandbox: trace_init failed\n");
            return 1;
        }
    }

#ifdef _WIN32
    CloseHandle(CreateThread(NULL, 0, input_thread, NULL, 0, NULL));

    /* A high-resolution timer for modules that asked for a tick; without one, Windows would wake us on the ~15 ms
     * scheduler clock, too coarse for 35 or 60 updates a second. Falls back to an ordinary timer on older Windows. */
    {
        HANDLE timer = CreateWaitableTimerExW(NULL, NULL, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (!timer)
            timer = CreateWaitableTimerW(NULL, FALSE, NULL);
        g_tick_timer = timer;
    }
#else
    {
        pthread_t reader;
        if (pthread_create(&reader, NULL, input_thread, NULL) != 0) {
            fprintf(stderr, "gamesandbox: can't start the input thread\n");
            return 1;
        }
        pthread_detach(reader);
    }
#endif

    for (;;) {
        event_t *batch;
        bool quit = false;

        wait_for_work();
        EnterCriticalSection(&g_queue_lock);
        batch = g_queue_head;
        g_queue_head = g_queue_tail = NULL;
        LeaveCriticalSection(&g_queue_lock);
        if (!batch && g_eof)
            break;

        while (batch) {
            event_t *ev = batch;
            batch = ev->next;
            InterlockedDecrement(&g_pending);

            switch (ev->rec.type) {
            case TE_IN_DATA: {
                wasmtime_val_t a = { .kind = WASMTIME_I32, .of.i32 = ev->rec.a }, p;
                if (call(ctx, &f_alloc, "trace_alloc", &a, 1, &p, 1) && p.of.i32 != 0) {
                    uint8_t *dst = wasm_ptr((uint32_t)p.of.i32, ev->rec.a);
                    if (dst) {
                        wasmtime_val_t args[2] = { p, a };
                        memcpy(dst, ev->payload, ev->rec.a);
                        call(ctx, &f_data, "trace_on_data", args, 2, NULL, 0);
                    }
                    call(ctx, &f_free, "trace_free", &p, 1, NULL, 0);
                }
                break;
            }
            case TE_IN_RESIZE: {
                /* The scale first, so the module's resize already knows it. Only a known (nonzero) change is passed:
                 * an older TERMinator sends 0 and the module keeps whatever it had (its own default, 100) */
                if (has_scale && ev->rec.a != 0 && (int32_t)ev->rec.a != scale_told) {
                    wasmtime_val_t pct = { .kind = WASMTIME_I32, .of.i32 = (int32_t)ev->rec.a };
                    scale_told = pct.of.i32;
                    call(ctx, &f_scale, "trace_on_scale", &pct, 1, NULL, 0);
                }
                wasmtime_val_t args[2] = { { .kind = WASMTIME_I32, .of.i32 = ev->rec.b },
                                           { .kind = WASMTIME_I32, .of.i32 = ev->rec.c } };
                call(ctx, &f_resize, "trace_on_resize", args, 2, NULL, 0);
                break;
            }
            case TE_IN_QUIT:
                quit = true;
                break;
            default:
                if (has_input) {
                    wasmtime_val_t args[5] = { { .kind = WASMTIME_I32, .of.i32 = ev->rec.type },
                                               { .kind = WASMTIME_I32, .of.i32 = ev->rec.flags },
                                               { .kind = WASMTIME_I32, .of.i32 = ev->rec.a },
                                               { .kind = WASMTIME_I32, .of.i32 = ev->rec.b },
                                               { .kind = WASMTIME_I32, .of.i32 = ev->rec.c } };
                    call(ctx, &f_input, "trace_on_input", args, 5, NULL, 0);
                }
                break;
            }
            free(ev->payload);
            free(ev);
        }
        if (quit)
            break;
        if (!call(ctx, &f_update, "trace_update", NULL, 0, NULL, 0))
            return 1;  /* a trapped module is done */
    }

    /* Worker threads are blocked inside the module; the process exit ends them */
#ifdef _WIN32
    ExitProcess(0);
#else
    _exit(0);
#endif
}
