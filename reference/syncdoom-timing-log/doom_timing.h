/*
 * doom_timing.h -- TEMPORARY latency log for SyncDOOM-style doors (2026-09-17). See doom_timing.c.
 *
 * To remove: delete doom_timing.c/.h, their line in CMakeLists.txt, and the timing_* calls in syncterm_bridge.c.
 */
#ifndef DOOM_TIMING_H
#define DOOM_TIMING_H

#include <winsock2.h>
#include <stddef.h>
#include <stdint.h>

int64_t timing_now_us(void);

/* After a successful connect. sock is the TCP socket (INVALID_SOCKET when it isn't reachable, e.g. SSH);
 * nodelay is 1 when TCP_NODELAY is on, 0 when Nagle was left on, -1 when setting it failed. */
void timing_session_start(SOCKET sock, int nodelay);
/* Disconnect: writes the last summary and closes the file. */
void timing_session_end(void);

/* The calls below only log while the door has physical key reports on (CSI = 1 h), which SyncDOOM does, so
 * ordinary BBS sessions never touch the file. */

/* One chunk through cterm_write: its size, when the write started and ended (includes JXL decode + blit), and the
 * modem speed meter's rate (0 = off). */
void timing_rx(size_t bytes, int64_t start_us, int64_t end_us, int bps);
/* The terminal's reply bytes for that chunk, right after they were queued to send. A cursor-position report in
 * here marks the end of a frame. */
void timing_reply(const char *reply, size_t len, int64_t sent_us);
/* A physical key report was queued to send. */
void timing_key(uint16_t evdev, int pressed, int64_t sent_us);

#endif /* DOOM_TIMING_H */
