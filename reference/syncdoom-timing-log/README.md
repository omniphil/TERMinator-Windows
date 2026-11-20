# SyncDOOM latency log (parked 2026-09-17)

A debug-only timing log, taken out of the build after one test run. To bring it back: copy both files into
`native/`, add `doom_timing.c` to `WPF_SOURCES` in `native/CMakeLists.txt`, and re-add the calls in
`syncterm_bridge.c`: `timing_session_start` after connect, `timing_session_end` before each `conn_close()`,
`timing_key` in `keyev_emit_locked`, and `timing_rx`/`timing_reply` around the `cterm_write` in
`syncterm_process_data`.

The first run showed 12–13 fps at ~15 KB frames over a steady ~200 KB/s link, and 3 ms of client CPU per
frame. The connection limits the frame rate, not the client.
