/*
 * doom_timing.c -- TEMPORARY latency log for SyncDOOM-style doors (2026-09-17).
 *
 * SyncDOOM paces itself on us: after each frame it sends ESC[6n and waits for our cursor-position report before it
 * renders the next one. So one frame cycle, seen from here, is
 *
 *   our report sent --(door gets it, renders + encodes, first bytes cross the net)--> first byte of the next frame
 *   first byte --(rest of the frame downloads, we decode + draw it)--> our next report sent
 *
 * and this logs both halves per frame, plus how much of the second half was our own CPU. Key reports ride the same
 * TCP stream, so the door always sees a key before the next report queued after it: the key shows up in the frame
 * that ends at the report after that one. Per key it logs how long that took, split into waiting for the frame that
 * was already in flight and the frame that carried it.
 *
 * Writes %APPDATA%\TERMinator\syncdoom_timing.log, appending a header per session, and only while the door has
 * physical key reports on, so ordinary BBS sessions never touch the file. Every 2 s it adds a summary line with the
 * TCP round-trip time from Windows (SIO_TCP_INFO) so network delay can be told apart from the door.
 *
 * To remove: delete this file and doom_timing.h, their line in CMakeLists.txt, and the timing_* calls in
 * syncterm_bridge.c.
 */

#include <winsock2.h>
#include <ws2tcpip.h>
#include <mstcpip.h>
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "doom_timing.h"

#define SUMMARY_US  2000000
#define MAX_PENDING 64

struct pending_key {
    int64_t  sent_us;
    int64_t  first_report_us;  /* the first report queued after the key: the frame in flight when it was pressed ends */
    uint16_t evdev;
    uint8_t  pressed;
    uint8_t  used;
};

struct window {
    int64_t  start_us;
    unsigned frames;
    double   kb;
    int64_t  wait_sum, wait_max;
    int64_t  recv_sum, recv_max;
    int64_t  cpu_sum, cpu_max;
    unsigned keys;
    int64_t  key_sum, key_max, inflight_sum, carry_sum;
    unsigned keys_dropped;
};

static INIT_ONCE        g_once = INIT_ONCE_STATIC_INIT;
static CRITICAL_SECTION g_tlock;
static LARGE_INTEGER    g_qpf;

static FILE   *g_fp;
static SOCKET  g_sock = INVALID_SOCKET;
static int     g_nodelay;
static int     g_warned_bps;

static int64_t g_last_report_us;  /* 0 until the first report of the session */
static int64_t g_first_rx_us;     /* first byte processed after the last report, 0 if none yet */
static size_t  g_frame_bytes;
static int64_t g_frame_cpu_us;
static unsigned g_frame_no;

static struct pending_key g_keys[MAX_PENDING];
static struct window      g_win;

static BOOL CALLBACK init_once(PINIT_ONCE once, PVOID param, PVOID *ctx) {
    (void)once; (void)param; (void)ctx;
    InitializeCriticalSection(&g_tlock);
    QueryPerformanceFrequency(&g_qpf);
    return TRUE;
}

static void ensure_init(void) {
    InitOnceExecuteOnce(&g_once, init_once, NULL, NULL);
}

int64_t timing_now_us(void) {
    LARGE_INTEGER now;
    ensure_init();
    QueryPerformanceCounter(&now);
    return (int64_t)(now.QuadPart / g_qpf.QuadPart) * 1000000
         + (int64_t)(now.QuadPart % g_qpf.QuadPart) * 1000000 / g_qpf.QuadPart;
}

static int ms(int64_t us) {
    return (int)((us + 500) / 1000);
}

static void stamp(void) {
    SYSTEMTIME st;
    GetLocalTime(&st);
    fprintf(g_fp, "%02d:%02d:%02d.%03d ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
}

/* Opens the log on the first event worth logging. Caller holds g_tlock. */
static int log_open(void) {
    char dir[MAX_PATH], path[MAX_PATH];
    DWORD n;

    if (g_fp)
        return 1;
    n = GetEnvironmentVariableA("APPDATA", dir, sizeof(dir));
    if (n == 0 || n >= sizeof(dir))
        return 0;
    snprintf(path, sizeof(path), "%s\\TERMinator", dir);
    CreateDirectoryA(path, NULL);
    snprintf(path, sizeof(path), "%s\\TERMinator\\syncdoom_timing.log", dir);
    g_fp = fopen(path, "a");
    if (!g_fp)
        return 0;
    setvbuf(g_fp, NULL, _IOFBF, 65536);
    fprintf(g_fp, "\n");
    stamp();
    fprintf(g_fp, "=== session: TCP_NODELAY %s ===\n",
            g_nodelay > 0 ? "on" : g_nodelay == 0 ? "OFF (Nagle on, TERMINATOR_NAGLE set)" :
            g_sock == INVALID_SOCKET ? "n/a (not a plain telnet/raw socket)" : "FAILED to set");
    fprintf(g_fp, "frame lines: gap = door+net (report sent -> first byte back) + download (first byte -> next report,"
                  " includes client cpu = our decode + draw)\n");
    fprintf(g_fp, "key lines: visible = in-flight frame (key -> next report) + carrying frame (-> report after that)\n");
    memset(&g_win, 0, sizeof(g_win));
    return 1;
}

/* Caller holds g_tlock and has the file open. */
static void summary(int64_t now_us) {
    int64_t span = now_us - g_win.start_us;
    unsigned f = g_win.frames;

    if (g_win.start_us == 0 || (f == 0 && g_win.keys == 0))
        return;
    stamp();
    fprintf(g_fp, "-- %.1f s: %u frames = %.1f fps", span / 1e6, f, span > 0 ? f * 1e6 / span : 0.0);
    if (f > 0)
        fprintf(g_fp, " | avg %.1f KB | door+net avg %d max %d | download avg %d max %d | client cpu avg %d max %d",
                g_win.kb / f, ms(g_win.wait_sum / f), ms(g_win.wait_max), ms(g_win.recv_sum / f),
                ms(g_win.recv_max), ms(g_win.cpu_sum / f), ms(g_win.cpu_max));
    if (g_win.keys > 0)
        fprintf(g_fp, " | %u keys visible after avg %d max %d ms (in-flight %d + carrying %d)", g_win.keys,
                ms(g_win.key_sum / g_win.keys), ms(g_win.key_max), ms(g_win.inflight_sum / g_win.keys),
                ms(g_win.carry_sum / g_win.keys));
    if (g_win.keys_dropped > 0)
        fprintf(g_fp, " | %u keys not tracked", g_win.keys_dropped);
#ifdef SIO_TCP_INFO
    if (g_sock != INVALID_SOCKET) {
        TCP_INFO_v0 info;
        DWORD ver = 0, got = 0;
        if (WSAIoctl(g_sock, SIO_TCP_INFO, &ver, sizeof(ver), &info, sizeof(info), &got, NULL, NULL) == 0)
            fprintf(g_fp, " | tcp rtt %lu ms (min %lu), retrans %llu B, timeouts %lu",
                    (unsigned long)(info.RttUs / 1000), (unsigned long)(info.MinRttUs / 1000),
                    (unsigned long long)info.BytesRetrans, (unsigned long)info.TimeoutEpisodes);
    }
#endif
    fprintf(g_fp, "\n");
    fflush(g_fp);
    memset(&g_win, 0, sizeof(g_win));
    g_win.start_us = now_us;
}

void timing_session_start(SOCKET sock, int nodelay) {
    ensure_init();
    EnterCriticalSection(&g_tlock);
    g_sock = sock;
    g_nodelay = nodelay;
    g_warned_bps = 0;
    g_last_report_us = 0;
    g_first_rx_us = 0;
    g_frame_bytes = 0;
    g_frame_cpu_us = 0;
    g_frame_no = 0;
    memset(g_keys, 0, sizeof(g_keys));
    memset(&g_win, 0, sizeof(g_win));
    LeaveCriticalSection(&g_tlock);
}

void timing_session_end(void) {
    ensure_init();
    EnterCriticalSection(&g_tlock);
    if (g_fp) {
        summary(timing_now_us());
        stamp();
        fprintf(g_fp, "=== session end ===\n");
        fclose(g_fp);
        g_fp = NULL;
    }
    g_sock = INVALID_SOCKET;
    LeaveCriticalSection(&g_tlock);
}

void timing_rx(size_t bytes, int64_t start_us, int64_t end_us, int bps) {
    ensure_init();
    EnterCriticalSection(&g_tlock);
    if (log_open()) {
        if (bps > 0 && !g_warned_bps) {
            g_warned_bps = 1;
            stamp();
            fprintf(g_fp, "WARNING: modem speed emulation is on at %d bps and is throttling every frame\n", bps);
        }
        if (g_first_rx_us == 0)
            g_first_rx_us = start_us;
        g_frame_bytes += bytes;
        g_frame_cpu_us += end_us - start_us;
    }
    LeaveCriticalSection(&g_tlock);
}

/* True when buf holds a cursor-position report: ESC [ [?] digits ; digits [; digits] R */
static int has_cpr(const char *buf, size_t len) {
    for (size_t i = 0; i + 1 < len; i++) {
        size_t j;
        int fields = 0;

        if (buf[i] != 0x1b || buf[i + 1] != '[')
            continue;
        j = i + 2;
        if (j < len && buf[j] == '?')
            j++;
        for (;;) {
            size_t d = j;
            while (j < len && buf[j] >= '0' && buf[j] <= '9')
                j++;
            if (j == d)
                break;
            fields++;
            if (j < len && buf[j] == ';') {
                j++;
                continue;
            }
            break;
        }
        if (fields >= 2 && j < len && buf[j] == 'R')
            return 1;
    }
    return 0;
}

void timing_reply(const char *reply, size_t len, int64_t sent_us) {
    if (len == 0 || !has_cpr(reply, len))
        return;
    ensure_init();
    EnterCriticalSection(&g_tlock);
    if (!log_open())
        goto out;

    if (g_win.start_us == 0)
        g_win.start_us = sent_us;

    if (g_last_report_us != 0 && g_first_rx_us != 0) {
        int64_t wait = g_first_rx_us - g_last_report_us;
        int64_t recv = sent_us - g_first_rx_us;
        double kb = g_frame_bytes / 1024.0;

        g_frame_no++;
        stamp();
        fprintf(g_fp, "frame %5u %6.1f KB | gap %4d ms = door+net %4d + download %4d (client cpu %3d)\n",
                g_frame_no, kb, ms(sent_us - g_last_report_us), ms(wait), ms(recv), ms(g_frame_cpu_us));
        g_win.frames++;
        g_win.kb += kb;
        g_win.wait_sum += wait;
        g_win.recv_sum += recv;
        g_win.cpu_sum += g_frame_cpu_us;
        if (wait > g_win.wait_max) g_win.wait_max = wait;
        if (recv > g_win.recv_max) g_win.recv_max = recv;
        if (g_frame_cpu_us > g_win.cpu_max) g_win.cpu_max = g_frame_cpu_us;
    }

    for (int i = 0; i < MAX_PENDING; i++) {
        struct pending_key *k = &g_keys[i];
        if (!k->used || k->sent_us > sent_us)
            continue;
        if (k->first_report_us == 0) {
            k->first_report_us = sent_us;
            continue;
        }
        {
            int64_t total = sent_us - k->sent_us;
            int64_t inflight = k->first_report_us - k->sent_us;
            stamp();
            fprintf(g_fp, "  key %3u %-4s visible after ~%4d ms (in-flight frame %4d + carrying frame %4d)\n",
                    k->evdev, k->pressed ? "down" : "up", ms(total), ms(inflight), ms(total - inflight));
            g_win.keys++;
            g_win.key_sum += total;
            g_win.inflight_sum += inflight;
            g_win.carry_sum += total - inflight;
            if (total > g_win.key_max) g_win.key_max = total;
            k->used = 0;
        }
    }

    g_last_report_us = sent_us;
    g_first_rx_us = 0;
    g_frame_bytes = 0;
    g_frame_cpu_us = 0;

    if (sent_us - g_win.start_us >= SUMMARY_US)
        summary(sent_us);
out:
    LeaveCriticalSection(&g_tlock);
}

void timing_key(uint16_t evdev, int pressed, int64_t sent_us) {
    int slot = -1;

    ensure_init();
    EnterCriticalSection(&g_tlock);
    if (log_open()) {
        for (int i = 0; i < MAX_PENDING; i++) {
            if (!g_keys[i].used) {
                slot = i;
                break;
            }
        }
        if (slot < 0) {
            g_win.keys_dropped++;
        } else {
            g_keys[slot].sent_us = sent_us;
            g_keys[slot].first_report_us = 0;
            g_keys[slot].evdev = evdev;
            g_keys[slot].pressed = (uint8_t)(pressed != 0);
            g_keys[slot].used = 1;
        }
    }
    LeaveCriticalSection(&g_tlock);
}
