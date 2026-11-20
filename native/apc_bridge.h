/*
 * apc_bridge.h -- SyncTERM's APC handler (ESC _ SyncTERM:... ST) for the WPF bridge. See apc_bridge.c.
 */
#ifndef APC_BRIDGE_H
#define APC_BRIDGE_H

#include <stdbool.h>
#include <stddef.h>

struct cterminal;

/* Joins `rel` onto the board's cache directory (UTF-8, '/' separators). False when no cache directory
 * is set, `rel` is absolute or has ".." segments, or the result would resolve outside the cache. */
bool apc_cache_path(const char *rel, char *out, size_t outsz);

/* Diag's terminals (syncterm_set_term_mode): what detection sees this client as */
enum { TERM_MODE_TERMINATOR, TERM_MODE_SYNCTERM, TERM_MODE_OLD_SYNCTERM, TERM_MODE_ANSI, TERM_MODE_DUMB };
int wpf_term_mode(void);

/* Sends a reply to the BBS. */
void apc_send(const char *buf, size_t len);

/* Installs the handler on `cterm` if it isn't already (cheap; called before every cterm_write). */
void wpf_apc_attach(struct cterminal *cterm);
/* Once per processed chunk: audio Update notifications. */
void wpf_apc_poll(void);
/* Disconnect: frees image buffers, audio slots and channels. */
void wpf_apc_session_reset(void);

#endif /* APC_BRIDGE_H */
