/**
 * suppress_beep.h - Suppress Windows MessageBeep calls in SyncTERM cterm.c
 *
 * Force-included via /FI before cterm.c so that windows.h is processed first,
 * then MessageBeep is redefined as a no-op. This prevents the Windows system
 * beep from playing alongside our custom BellService sounds.
 */
#ifndef SUPPRESS_BEEP_H
#define SUPPRESS_BEEP_H

/* Ensure windows.h is fully included (with its include guard set)
 * before we override MessageBeep. winsock2.h must come first. */
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

/* Replace MessageBeep with a no-op macro.
 * The declaration from winuser.h already happened above and is valid.
 * This #define only affects subsequent USES of MessageBeep in the
 * source file (cterm.c), replacing them with a constant TRUE. */
#undef MessageBeep
#define MessageBeep(uType) ((BOOL)TRUE)

#endif /* SUPPRESS_BEEP_H */
