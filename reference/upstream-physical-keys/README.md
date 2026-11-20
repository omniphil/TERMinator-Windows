# Upstream SyncTERM physical key reports: reference copies

These were fetched 2026-09-16 from `gitlab.synchro.net/main/sbbs` (master) for porting §12.19 of
`PORT_TO_MAC_LINUX.md` and §11 of `PORT_SYNCDOOM_TO_MAC_LINUX.md`. They are reference only and are not built.

| File | What to take from it |
|---|---|
| `ee025717-physical-keys.diff` | The whole upstream commit: cterm, `CSI < c` cap 8, term.c glue, `test_physical_keys.py` |
| `win32cio.c` | `win32_evdev_key()`, already ported into `native/syncterm_bridge.c` |
| `cg_events.m` | macOS: `vk_to_at[]` + `cg_evdev_from_vk()`, `keyDown`/`keyUp`/`flagsChanged` edges, focus-lost clear |
| `x_events.c` | X11: keycode→evdev (XKB key names, X keycode = evdev + 8 on evdev-driven servers) |
| `key.c` | ciokey queue: held-state dedup, `focus_lost` clears everything |
| `evdev_codes.h` | The evdev numbers (same copy as `native/evdev_codes.h`) |
