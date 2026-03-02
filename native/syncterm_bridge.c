/**
 * SyncTERM Windows Bridge
 *
 * Provides plain C DLL exports to connect WPF/.NET with the native
 * SyncTERM terminal emulator and Telnet/SSH connection code.
 *
 * Ported from syncterm_jni.c (Android JNI bridge) with the following changes:
 * - JNI infrastructure removed (no JavaVM, JNIEnv, callbacks)
 * - JNI types replaced with plain C types
 * - pthread replaced with Windows CRITICAL_SECTION
 * - Android logging replaced with OutputDebugStringA
 * - gettimeofday replaced with GetSystemTimeAsFileTime
 * - android_ciolib replaced with wpf_ciolib
 * - WSAStartup added for Windows sockets
 */

#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <string.h>
#include <stdlib.h>
#include <stdint.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdarg.h>

#include "safe_math.h"
#include "wpf_ciolib.h"
#include "conn.h"
#include "conn_telnet.h"
#include "cterm.h"
#include "bbslist.h"
#include "ciolib.h"
#include "genwrap.h"
#include "sockwrap.h"

#ifndef WITHOUT_CRYPTLIB
#include "ssh.h"
#endif

/* ------------------------------------------------------------------ */
/* DLL export macro                                                    */
/* ------------------------------------------------------------------ */
#ifdef SYNCTERM_BRIDGE_EXPORTS
#define SYNCTERM_API __declspec(dllexport)
#else
#define SYNCTERM_API __declspec(dllimport)
#endif

/* ------------------------------------------------------------------ */
/* Logging macros (OutputDebugStringA)                                 */
/* ------------------------------------------------------------------ */
#define LOGI(fmt, ...) do { char _buf[512]; snprintf(_buf, sizeof(_buf), "SyncTERM-Bridge: " fmt "\n", ##__VA_ARGS__); OutputDebugStringA(_buf); } while(0)
#define LOGD(fmt, ...) LOGI(fmt, ##__VA_ARGS__)
#define LOGW(fmt, ...) do { char _buf[512]; snprintf(_buf, sizeof(_buf), "SyncTERM-Bridge WARN: " fmt "\n", ##__VA_ARGS__); OutputDebugStringA(_buf); } while(0)
#define LOGE(fmt, ...) do { char _buf[512]; snprintf(_buf, sizeof(_buf), "SyncTERM-Bridge ERROR: " fmt "\n", ##__VA_ARGS__); OutputDebugStringA(_buf); } while(0)

/* ------------------------------------------------------------------ */
/* TAP debug logging (forward declaration)                             */
/* ------------------------------------------------------------------ */
static char g_tap_logpath[512] = {0};
static void tap_debug_log(const char *fmt, ...);

/* ------------------------------------------------------------------ */
/* Constants                                                           */
/* ------------------------------------------------------------------ */

/* Maximum scrollback buffer size to prevent excessive memory usage (100 MB) */
#define MAX_SCROLLBACK_BYTES (100 * 1024 * 1024)

/* Maximum bytes to drain from connection buffer when clearing stale data */
#define MAX_DRAIN_BYTES 4096

/* ------------------------------------------------------------------ */
/* Global state                                                        */
/* ------------------------------------------------------------------ */
static struct cterminal *g_cterm = NULL;
static struct vmem_cell *g_scrollback = NULL;
static int g_scrollback_lines = 1000;
static int g_connected = 0;
static int g_initialized = 0;
static CRITICAL_SECTION g_lock;

/* Terminal dimensions */
int g_term_width = 80;
int g_term_height = 24;

/* Current font ID for bitmap rendering (non-static so wpf_ciolib.c can update it) */
int g_current_font_id = 0;

/* Connection settings (set before connect, applied during connect) */
static int g_hide_status_line = 1;  /* Default to hiding status line */
static int g_screen_mode = SCREEN_MODE_80X25;  /* Default screen mode */
static char g_font_name[256] = "Codepage 437 English";  /* Default font */

/* Connection config */
static struct bbslist g_bbs_config;

/* ZMODEM auto-detection */
static volatile int g_zmodem_detected = 0;      /* Download init (ZRQINIT) detected */
static volatile int g_zmodem_upload_ready = 0;   /* Upload init (ZRINIT) detected */
static unsigned char g_zmodem_buffer[4096];
static int g_zmodem_buffer_len = 0;
static CRITICAL_SECTION g_zmodem_lock;

/* Upload queue - file waiting to be sent when BBS is ready */
static char g_upload_queued_file[512] = {0};
static volatile int g_upload_file_queued = 0;

/* Bell detection - set when BEL character (0x07) is received */
static volatile int g_bell_detected = 0;

/* Audio command queue - receives OSC 800 commands from cterm */
#define AUDIO_CMD_BUFFER_SIZE 4096
#define AUDIO_CMD_QUEUE_SIZE 64
static char g_audio_cmd_queue[AUDIO_CMD_QUEUE_SIZE][AUDIO_CMD_BUFFER_SIZE];
static int  g_audio_cmd_lengths[AUDIO_CMD_QUEUE_SIZE];
static volatile int g_audio_queue_head = 0;   /* Next slot to write */
static volatile int g_audio_queue_tail = 0;   /* Next slot to read */
static volatile int g_audio_queue_count = 0;  /* Number of commands pending */
static CRITICAL_SECTION g_audio_lock;

/* Connection statistics */
static _Atomic uint64_t g_bytes_sent = 0;
static _Atomic uint64_t g_bytes_received = 0;
static _Atomic int64_t g_connect_time_ms = 0;  /* Timestamp when connected */

/* Session logging */
#define LOG_BUFFER_SIZE (64 * 1024)  /* 64KB circular buffer for logging */
static unsigned char g_log_buffer[LOG_BUFFER_SIZE];
static volatile int g_log_buffer_len = 0;
static volatile int g_logging_enabled = 0;
static CRITICAL_SECTION g_log_lock;

/* Track whether critical sections have been initialized */
static int g_locks_initialized = 0;

/* ------------------------------------------------------------------ */
/* Windows time helper                                                 */
/* ------------------------------------------------------------------ */
static int64_t get_current_time_ms(void) {
    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    uint64_t t = ((uint64_t)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
    return (int64_t)(t / 10000 - 11644473600000LL);
}

/* ------------------------------------------------------------------ */
/* ZMODEM frame types                                                  */
/* ------------------------------------------------------------------ */
#define ZMODEM_FRAME_ZRQINIT  0x00  /* Request receive init (sender -> receiver, download) */
#define ZMODEM_FRAME_ZRINIT   0x01  /* Receive init (receiver -> sender, upload ready) */

/* Structure to hold ZMODEM detection result */
typedef struct {
    int position;    /* Start position of header (-1 if not found) */
    int frame_type;  /* Frame type (ZRQINIT, ZRINIT, etc.) or -1 */
} zmodem_detect_result_t;

/* ------------------------------------------------------------------ */
/* Check if buffer contains ZMODEM init sequence and identify frame    */
/* type.                                                               */
/* ZMODEM headers start with: ZPAD ZPAD ZDLE <type>                    */
/* where ZPAD = '*' (0x2a), ZDLE = CAN (0x18)                         */
/* and <type> is 'A' (ZBIN), 'B' (ZHEX), or 'C' (ZBIN32)             */
/* We detect ZDLE + type, then back up to include preceding ZPAD bytes */
/* ------------------------------------------------------------------ */
static zmodem_detect_result_t detect_zmodem_ex(const unsigned char *buf, int len) {
    zmodem_detect_result_t result = { -1, -1 };

    /* Need at least 2 bytes for ZDLE + type detection (prevents len-1 underflow) */
    if (len < 2) {
        return result;
    }

    for (int i = 0; i < len - 1; i++) {
        /* Look for ZDLE (CAN/0x18) byte followed by header type */
        if (buf[i] == 0x18 && (buf[i+1] == 'A' || buf[i+1] == 'B' || buf[i+1] == 'C')) {
            LOGI("ZMODEM header detected: ZDLE(0x18) + '%c'(0x%02x) at position %d, buflen=%d",
                 buf[i+1], buf[i+1], i, len);

            /* Back up to include preceding ZPAD ('*' = 0x2a) bytes */
            /* ZMODEM headers start with one or two ZPAD bytes before ZDLE */
            /* This is CRITICAL - zmodem_recv_header_raw() expects ZPAD first! */
            int start = i;
            while (start > 0 && buf[start - 1] == 0x2a) {  /* 0x2a = '*' = ZPAD */
                start--;
            }

            if (start < i) {
                LOGI("  Backed up to include %d ZPAD byte(s), new start position: %d", i - start, start);
            }

            /* Extract frame type based on header encoding */
            int frame_type = -1;
            if (buf[i+1] == 'B' && i + 3 < len) {
                /* ZHEX: frame type is two hex digits after 'B' */
                char hex[3] = { (char)buf[i+2], (char)buf[i+3], 0 };
                frame_type = (int)strtol(hex, NULL, 16);
                LOGI("  ZHEX frame type: 0x%02x (from '%s')", frame_type, hex);
            } else if ((buf[i+1] == 'A' || buf[i+1] == 'C') && i + 2 < len) {
                /* ZBIN/ZBIN32: frame type is raw byte after 'A' or 'C' */
                frame_type = buf[i+2];
                LOGI("  ZBIN frame type: 0x%02x", frame_type);
            }

            /* Log a few more bytes for debugging */
            if (i + 7 < len) {
                LOGI("  Following bytes: %02x %02x %02x %02x %02x %02x",
                     buf[i+2], buf[i+3], buf[i+4], buf[i+5], buf[i+6], buf[i+7]);
            }

            result.position = start;
            result.frame_type = frame_type;
            return result;
        }
    }
    return result;  /* Not found */
}

/* Legacy function for backward compatibility */
static int detect_zmodem(const unsigned char *buf, int len) {
    return detect_zmodem_ex(buf, len).position;
}

/* ------------------------------------------------------------------ */
/* Initialize all critical sections                                    */
/* ------------------------------------------------------------------ */
static void syncterm_bridge_init_locks(void) {
    if (!g_locks_initialized) {
        InitializeCriticalSection(&g_lock);
        InitializeCriticalSection(&g_zmodem_lock);
        InitializeCriticalSection(&g_audio_lock);
        InitializeCriticalSection(&g_log_lock);
        g_locks_initialized = 1;
    }
}

/* ------------------------------------------------------------------ */
/* External function from wpf_stubs.c                                  */
/* ------------------------------------------------------------------ */
extern void wpf_set_files_dir(const char *path);

/* ------------------------------------------------------------------ */
/* Lifecycle functions                                                  */
/* ------------------------------------------------------------------ */

/* Set the files directory for SSH keys and config files */
SYNCTERM_API void syncterm_set_files_dir(const char *path) {
    if (!path) {
        LOGE("Failed to get files directory path string");
        return;
    }
    wpf_set_files_dir(path);
}

/* Initialize the terminal system */
SYNCTERM_API int syncterm_init(void) {
    LOGI("syncterm_init called");
    tap_debug_log("=== syncterm_init: TAP debug logging active (logpath=%s) ===", g_tap_logpath);

    /* Initialize critical sections first */
    syncterm_bridge_init_locks();

    EnterCriticalSection(&g_lock);

    if (g_initialized) {
        LOGI("Already initialized");
        LeaveCriticalSection(&g_lock);
        return 1;
    }

    /* Windows sockets initialization */
    {
        WSADATA wsaData;
        WSAStartup(MAKEWORD(2, 2), &wsaData);
    }

#ifndef WITHOUT_CRYPTLIB
    /* Initialize cryptlib for SSH support - MUST be done before ciolib init */
    LOGI("Initializing cryptlib for SSH support");
    init_crypt();
#endif

    /* Initialize ciolib */
    if (initciolib(CIOLIB_MODE_AUTO) != 0) {
        LOGE("Failed to initialize ciolib");
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* Allocate scrollback buffer with overflow check */
    int scrollback_cols = g_term_width > 132 ? g_term_width : 132;
    size_t scrollback_alloc_size;
    if (!validate_alloc_size(g_scrollback_lines, scrollback_cols,
                             sizeof(struct vmem_cell), &scrollback_alloc_size)) {
        LOGE("Scrollback buffer size overflow: %d x %d", g_scrollback_lines, scrollback_cols);
        LeaveCriticalSection(&g_lock);
        return 0;
    }
    /* Ensure allocation doesn't exceed maximum allowed size */
    if (scrollback_alloc_size > MAX_SCROLLBACK_BYTES) {
        LOGE("Scrollback buffer too large: %zu bytes (max: %d)", scrollback_alloc_size, MAX_SCROLLBACK_BYTES);
        LeaveCriticalSection(&g_lock);
        return 0;
    }
    g_scrollback = calloc(1, scrollback_alloc_size);
    if (!g_scrollback) {
        LOGE("Failed to allocate scrollback buffer");
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* Initialize terminal emulator */
    g_cterm = cterm_init(g_term_height, g_term_width, 1, 1,
                         g_scrollback_lines, scrollback_cols,
                         g_scrollback, CTERM_EMULATION_ANSI_BBS);
    if (!g_cterm) {
        LOGE("Failed to initialize cterm");
        free(g_scrollback);
        g_scrollback = NULL;
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* Start terminal */
    cterm_start(g_cterm);

    g_initialized = 1;
    LOGI("Terminal initialized: %dx%d", g_term_width, g_term_height);

    LeaveCriticalSection(&g_lock);
    return 1;
}

/* Cleanup and destroy */
SYNCTERM_API void syncterm_destroy(void) {
    LOGI("syncterm_destroy called");

    EnterCriticalSection(&g_lock);

    /* Disconnect if connected */
    if (g_connected) {
        conn_close();
        g_connected = 0;
    }

    /* Cleanup cterm */
    if (g_cterm) {
        cterm_end(g_cterm, 0);
        g_cterm = NULL;
    }

    /* Free scrollback */
    if (g_scrollback) {
        free(g_scrollback);
        g_scrollback = NULL;
    }

    /* Cleanup ciolib */
    wpf_ciolib_cleanup();

    /* Reset font state to defaults so next connection starts clean */
    g_current_font_id = 0;
    strcpy(g_font_name, "Codepage 437 English");

    g_initialized = 0;

    LeaveCriticalSection(&g_lock);

    /* Cleanup Winsock */
    WSACleanup();

    LOGI("Cleanup complete");
}

/* ------------------------------------------------------------------ */
/* Connection functions                                                */
/* ------------------------------------------------------------------ */

/* Connect to a server (Telnet or SSH) */
/* protocol: CONN_TYPE_TELNET (3) or CONN_TYPE_SSH (5) */
SYNCTERM_API int syncterm_connect(const char *host, int port, int protocol,
                                  const char *username, const char *password) {
    LOGI("syncterm_connect called (protocol=%d)", protocol);

    if (!g_initialized) {
        LOGE("Not initialized");
        return 0;
    }

    if (g_connected) {
        LOGE("Already connected");
        return 0;
    }

    if (!host) {
        LOGE("Host string is NULL");
        return 0;
    }

    EnterCriticalSection(&g_lock);

    /* Set up connection config */
    memset(&g_bbs_config, 0, sizeof(g_bbs_config));
    strncpy(g_bbs_config.name, "Windows Connection", sizeof(g_bbs_config.name) - 1);
    g_bbs_config.name[sizeof(g_bbs_config.name) - 1] = '\0';
    strncpy(g_bbs_config.addr, host, sizeof(g_bbs_config.addr) - 1);
    g_bbs_config.addr[sizeof(g_bbs_config.addr) - 1] = '\0';

    /* Validate port number to prevent truncation */
    if (!validate_port(port, &g_bbs_config.port)) {
        LOGE("Invalid port number: %d (must be 1-65535)", port);
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* Set connection type based on protocol parameter */
    /* CONN_TYPE_TELNET = 3, CONN_TYPE_SSH = 5, CONN_TYPE_TELNETS = 12 (from conn.h) */
    if (protocol == 5) {  /* SSH */
#ifndef WITHOUT_CRYPTLIB
        g_bbs_config.type = CONN_TYPE_SSH;
        g_bbs_config.conn_type = CONN_TYPE_SSH;
        LOGI("SSH connection requested");

        /* Copy username for SSH */
        if (username && username[0] != '\0') {
            strncpy(g_bbs_config.user, username, sizeof(g_bbs_config.user) - 1);
            g_bbs_config.user[sizeof(g_bbs_config.user) - 1] = '\0';
            LOGI("SSH username set: %s", g_bbs_config.user);
        }

        /* Copy password for SSH */
        if (password && password[0] != '\0') {
            strncpy(g_bbs_config.password, password, sizeof(g_bbs_config.password) - 1);
            g_bbs_config.password[sizeof(g_bbs_config.password) - 1] = '\0';
            LOGI("SSH password set (length=%zu)", strlen(password));
        }
#else
        LOGE("SSH requested but cryptlib not available - falling back to Telnet");
        g_bbs_config.type = CONN_TYPE_TELNET;
        g_bbs_config.conn_type = CONN_TYPE_TELNET;
#endif
    } else if (protocol == 12) {  /* TelnetS (Telnet over SSL) */
#ifndef WITHOUT_CRYPTLIB
        g_bbs_config.type = CONN_TYPE_TELNETS;
        g_bbs_config.conn_type = CONN_TYPE_TELNETS;
        LOGI("TelnetS connection requested");
#else
        LOGE("TelnetS requested but cryptlib not available - falling back to Telnet");
        g_bbs_config.type = CONN_TYPE_TELNET;
        g_bbs_config.conn_type = CONN_TYPE_TELNET;
#endif
    } else {
        g_bbs_config.type = CONN_TYPE_TELNET;
        g_bbs_config.conn_type = CONN_TYPE_TELNET;
    }
    g_bbs_config.screen_mode = g_screen_mode;  /* Apply screen mode setting */
    g_bbs_config.hidepopups = 1;  /* No UI popups in bridge mode */
    g_bbs_config.address_family = ADDRESS_FAMILY_UNSPEC;
    g_bbs_config.music = 0;
    g_bbs_config.nostatus = g_hide_status_line;  /* Apply hide status line setting */
    strncpy(g_bbs_config.font, g_font_name, sizeof(g_bbs_config.font) - 1);  /* Apply font setting */
    g_bbs_config.font[sizeof(g_bbs_config.font) - 1] = '\0';

    /* Initialize palette with DOS colors */
    g_bbs_config.palette[0]  = 0x000000;  /* Black */
    g_bbs_config.palette[1]  = 0x0000AA;  /* Blue */
    g_bbs_config.palette[2]  = 0x00AA00;  /* Green */
    g_bbs_config.palette[3]  = 0x00AAAA;  /* Cyan */
    g_bbs_config.palette[4]  = 0xAA0000;  /* Red */
    g_bbs_config.palette[5]  = 0xAA00AA;  /* Magenta */
    g_bbs_config.palette[6]  = 0xAA5500;  /* Brown */
    g_bbs_config.palette[7]  = 0xAAAAAA;  /* Light Gray */
    g_bbs_config.palette[8]  = 0x555555;  /* Dark Gray */
    g_bbs_config.palette[9]  = 0x5555FF;  /* Light Blue */
    g_bbs_config.palette[10] = 0x55FF55;  /* Light Green */
    g_bbs_config.palette[11] = 0x55FFFF;  /* Light Cyan */
    g_bbs_config.palette[12] = 0xFF5555;  /* Light Red */
    g_bbs_config.palette[13] = 0xFF55FF;  /* Light Magenta */
    g_bbs_config.palette[14] = 0xFFFF55;  /* Yellow */
    g_bbs_config.palette[15] = 0xFFFFFF;  /* White */

    LOGI("Connecting to %s:%d (type=%d)", host, port, g_bbs_config.conn_type);

    /* Attempt connection */
    /* NOTE: conn_connect() returns conn_api.terminate which is: */
    /*   - true (non-zero) on FAILURE (connection was terminated) */
    /*   - false (0) on SUCCESS (connection is active) */
    bool terminated = conn_connect(&g_bbs_config);

    if (!terminated) {
        g_connected = 1;
        /* Reset connection stats */
        g_bytes_sent = 0;
        g_bytes_received = 0;
        g_connect_time_ms = get_current_time_ms();
        LOGI("Connected successfully");
    } else {
        LOGE("Connection failed (terminated=%d)", terminated);
    }

    LeaveCriticalSection(&g_lock);
    return !terminated ? 1 : 0;
}

/* Disconnect from server */
SYNCTERM_API void syncterm_disconnect(void) {
    LOGI("syncterm_disconnect called");

    EnterCriticalSection(&g_lock);

    if (g_connected) {
        conn_close();
        g_connected = 0;
        LOGI("Disconnected");
    }

    LeaveCriticalSection(&g_lock);
}

/* Check if connected */
SYNCTERM_API int syncterm_is_connected(void) {
    EnterCriticalSection(&g_lock);
    int result = (g_connected && conn_connected()) ? 1 : 0;
    LeaveCriticalSection(&g_lock);
    return result;
}

/* ------------------------------------------------------------------ */
/* Data I/O functions                                                  */
/* ------------------------------------------------------------------ */

/* Send data to the remote server */
SYNCTERM_API int syncterm_send_data(const uint8_t *data, int len) {
    if (!g_connected) {
        return -1;
    }

    if (!data || len <= 0) {
        return 0;
    }

    /* Validate len is within reasonable bounds for conn_send */
    if (len > INT_MAX) {
        LOGE("Data length too large: %d", len);
        return -1;
    }

    int sent = conn_send(data, (size_t)len, 1000);

    /* Track bytes sent */
    if (sent > 0) {
        g_bytes_sent += sent;
    }

    return sent;
}

/* Send a single key code */
SYNCTERM_API int syncterm_send_key(int keyCode) {
    if (!g_connected) {
        return -1;
    }

    unsigned char c = (unsigned char)keyCode;
    return conn_send(&c, 1, 1000);
}

/* Send a string */
SYNCTERM_API int syncterm_send_string(const char *str) {
    if (!g_connected) {
        return -1;
    }

    if (!str) {
        return -1;
    }

    /* Validate string length to prevent size_t to int overflow */
    size_t str_len = strlen(str);
    if (str_len > INT_MAX) {
        LOGE("String too long: %zu", str_len);
        return -1;
    }
    int len = (int)str_len;
    int sent = conn_send(str, (size_t)len, 1000);

    return sent;
}

/* Process incoming data and update terminal */
/* Returns: bytes processed, or -100 if ZMODEM download detected, -101 if upload ready */
SYNCTERM_API int syncterm_process_data(void) {
    EnterCriticalSection(&g_lock);

    if (!g_connected || !g_cterm) {
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* If ZMODEM already detected, don't consume more data */
    EnterCriticalSection(&g_zmodem_lock);
    if (g_zmodem_detected) {
        LeaveCriticalSection(&g_zmodem_lock);
        LeaveCriticalSection(&g_lock);
        return -100;  /* Signal ZMODEM detected */
    }
    LeaveCriticalSection(&g_zmodem_lock);

    /* Check for data waiting */
    size_t waiting = conn_data_waiting();
    if (waiting == 0) {
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* Read up to 4KB at a time */
    unsigned char buffer[4096];
    int len = conn_recv_upto(buffer, sizeof(buffer), 0);

    if (len <= 0) {
        LeaveCriticalSection(&g_lock);
        return len;
    }

    /* Track bytes received */
    g_bytes_received += len;

    /* Buffer data for logging if enabled */
    if (g_logging_enabled) {
        EnterCriticalSection(&g_log_lock);
        if (g_logging_enabled) {  /* Re-check under lock to avoid TOCTOU */
            int space_available = LOG_BUFFER_SIZE - g_log_buffer_len;
            int to_copy = (len < space_available) ? len : space_available;
            if (to_copy > 0) {
                memcpy(g_log_buffer + g_log_buffer_len, buffer, to_copy);
                g_log_buffer_len += to_copy;
            }
        }
        LeaveCriticalSection(&g_log_lock);
    }

    /* Check for ZMODEM init sequence */
    zmodem_detect_result_t zmodem_result = detect_zmodem_ex(buffer, len);
    /* Use < len (not <=) to prevent off-by-one boundary access */
    if (zmodem_result.position >= 0 && zmodem_result.position < len) {
        int zmodem_pos = zmodem_result.position;
        LOGI("ZMODEM detected at position %d, frame type 0x%02x", zmodem_pos, zmodem_result.frame_type);

        /* Process any data before ZMODEM start through terminal */
        if (zmodem_pos > 0) {
            char retbuf[256];
            memset(retbuf, 0, sizeof(retbuf));
            int speed = 0;
            cterm_write(g_cterm, buffer, zmodem_pos, retbuf, sizeof(retbuf), &speed);
            retbuf[sizeof(retbuf) - 1] = '\0';  /* Ensure null termination */
            if (retbuf[0] != '\0') {
                conn_send(retbuf, strlen(retbuf), 1000);
            }
        }

        /* Save ZMODEM data for later */
        EnterCriticalSection(&g_zmodem_lock);
        g_zmodem_buffer_len = len - zmodem_pos;
        /* Validate buffer length is positive and within bounds (prevents signed wrap) */
        if (g_zmodem_buffer_len <= 0) {
            g_zmodem_buffer_len = 0;
            LeaveCriticalSection(&g_zmodem_lock);
            LeaveCriticalSection(&g_lock);
            return 0;  /* Nothing to copy */
        }
        if (g_zmodem_buffer_len > (int)sizeof(g_zmodem_buffer)) {
            g_zmodem_buffer_len = sizeof(g_zmodem_buffer);
        }
        memcpy(g_zmodem_buffer, buffer + zmodem_pos, g_zmodem_buffer_len);

        /* Set appropriate flag based on frame type */
        if (zmodem_result.frame_type == ZMODEM_FRAME_ZRINIT) {
            /* BBS is ready to receive - this is for uploads */
            LOGI("ZRINIT detected - BBS ready to receive upload");
            g_zmodem_upload_ready = 1;
            g_zmodem_detected = 0;
            LeaveCriticalSection(&g_zmodem_lock);
            LeaveCriticalSection(&g_lock);
            return -101;  /* Signal ZMODEM upload ready */
        } else {
            /* ZRQINIT or other - this is for downloads */
            LOGI("ZRQINIT detected - BBS wants to send download");
            g_zmodem_detected = 1;
            g_zmodem_upload_ready = 0;
            LeaveCriticalSection(&g_zmodem_lock);
            LeaveCriticalSection(&g_lock);
            return -100;  /* Signal ZMODEM download detected */
        }
    }

    /* Check for BEL character (0x07) before processing */
    for (int i = 0; i < len; i++) {
        if (buffer[i] == 0x07) {
            g_bell_detected = 1;
            break;
        }
    }

    /* Scan for ESC]800; in buffer — TAP debug diagnostic */
    for (int i = 0; i + 5 < len; i++) {
        if (buffer[i] == 0x1B && buffer[i+1] == ']' &&
            buffer[i+2] == '8' && buffer[i+3] == '0' &&
            buffer[i+4] == '0' && buffer[i+5] == ';') {
            tap_debug_log("syncterm_process_data: ESC]800; FOUND at offset %d in %d-byte buffer", i, len);
            /* Log first 128 bytes of the OSC for context */
            int loglen = len - i;
            if (loglen > 128) loglen = 128;
            char hexbuf[260];
            for (int h = 0; h < loglen && h < 128; h++)
                sprintf(hexbuf + h*2, "%02x", buffer[i+h]);
            hexbuf[loglen*2] = '\0';
            tap_debug_log("syncterm_process_data: hex from ESC: %s", hexbuf);
            break;
        }
    }

    /* Normal processing through terminal emulator */
    char retbuf[256];
    memset(retbuf, 0, sizeof(retbuf));
    int speed = 0;

    cterm_write(g_cterm, buffer, len, retbuf, sizeof(retbuf), &speed);
    retbuf[sizeof(retbuf) - 1] = '\0';  /* Ensure null termination */

    LeaveCriticalSection(&g_lock);

    /* Send any return data (e.g., terminal queries) */
    if (retbuf[0] != '\0') {
        conn_send(retbuf, strlen(retbuf), 1000);
    }

    return len;
}

/* Check how much data is waiting */
SYNCTERM_API int syncterm_data_waiting(void) {
    if (!g_connected) {
        return 0;
    }
    return (int)conn_data_waiting();
}

/* ------------------------------------------------------------------ */
/* Screen buffer functions                                             */
/* ------------------------------------------------------------------ */

/* Convert an RGB color (0x00RRGGBB) to the nearest palette index (0-15). */
/* Uses squared Euclidean distance in RGB space. */
static int rgb_to_nearest_palette(uint32_t rgb, uint32_t *palette) {
    int r = (rgb >> 16) & 0xFF;
    int g = (rgb >> 8) & 0xFF;
    int b = rgb & 0xFF;
    int best_idx = 0;
    int best_dist = INT_MAX;
    for (int i = 0; i < 16; i++) {
        int pr = (palette[i] >> 16) & 0xFF;
        int pg = (palette[i] >> 8) & 0xFF;
        int pb = palette[i] & 0xFF;
        int dr = r - pr;
        int dg = g - pg;
        int db = b - pb;
        int dist = dr*dr + dg*dg + db*db;
        if (dist < best_dist) {
            best_dist = dist;
            best_idx = i;
        }
    }
    return best_idx;
}

/* Get screen buffer for rendering */
/* Writes packed int array: [char | (attr << 8) | (fg << 16) | (bg << 24)] */
/* Returns number of cells written */
SYNCTERM_API int syncterm_get_screen_buffer(int *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    EnterCriticalSection(&g_lock);

    wpf_ciolib_lock();

    int width = wpf_ciolib_get_screen_width();
    int height = wpf_ciolib_get_screen_height();

    /* Validate dimensions and calculate size with overflow protection */
    int size;
    if (!validate_dimensions(width, height, &size)) {
        LOGE("Invalid screen dimensions: %dx%d", width, height);
        wpf_ciolib_unlock();
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    struct vmem_cell *screen = wpf_ciolib_get_screen_buffer();
    if (!screen) {
        wpf_ciolib_unlock();
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* Get current palette for RGB-to-palette conversion */
    uint32_t *pal = wpf_ciolib_get_palette();

    /* Clamp to caller's buffer size */
    if (size > buffer_len) {
        size = buffer_len;
    }

    /* Pack cell data for caller.                                          */
    /* Both FG and BG are derived from legacy_attr — the authoritative      */
    /* DOS attribute byte maintained by cterm via textattr().                */
    /* When CIOLIB_COLOR_RGB flag (0x80000000) is set on vmem_cell.fg/bg,   */
    /* fall back to RGB-to-palette conversion for that component.           */
    /* Bit 23 (bit 7 of fg byte) carries the underline flag.               */
    for (int i = 0; i < size; i++) {
        unsigned int ch = screen[i].ch & 0xFFu;
        unsigned int attr = screen[i].legacy_attr & 0xFFu;

        unsigned int fg;
        if (screen[i].fg & 0x80000000u) {
            /* Direct RGB foreground — convert to nearest 16-color palette entry */
            fg = pal ? (unsigned int)rgb_to_nearest_palette(screen[i].fg & 0x00FFFFFFu, pal) : 0u;
        } else {
            /* Use legacy_attr lower nibble for foreground (0-15) */
            fg = attr & 0x0Fu;
        }
        if (screen[i].flags & VMEM_FLAG_UNDERLINE)
            fg |= 0x80u;

        unsigned int bg;
        if (screen[i].bg & 0x80000000u) {
            /* Direct RGB background — convert to nearest 16-color palette entry */
            bg = pal ? (unsigned int)rgb_to_nearest_palette(screen[i].bg & 0x00FFFFFFu, pal) : 0u;
        } else {
            /* Use legacy_attr upper nibble for background (0-7, +bright) */
            bg = (attr >> 4) & 0x0Fu;
        }

        buffer[i] = (int)(ch | (attr << 8) | (fg << 16) | (bg << 24));
    }

    wpf_ciolib_clear_dirty();
    wpf_ciolib_unlock();

    LeaveCriticalSection(&g_lock);
    return size;
}

/* Get color palette */
/* Writes 16 ints, returns 1 on success */
SYNCTERM_API int syncterm_get_palette(int *palette) {
    if (!palette) {
        return 0;
    }

    wpf_ciolib_lock();
    uint32_t *pal = wpf_ciolib_get_palette();

    if (!pal) {
        wpf_ciolib_unlock();
        return 0;
    }

    for (int i = 0; i < 16; i++) {
        palette[i] = (int)pal[i];
    }

    wpf_ciolib_unlock();
    return 1;
}

/* Get screen width */
SYNCTERM_API int syncterm_get_screen_width(void) {
    return wpf_ciolib_get_screen_width();
}

/* Get screen height */
SYNCTERM_API int syncterm_get_screen_height(void) {
    return wpf_ciolib_get_screen_height();
}

/* Get cursor X position */
SYNCTERM_API int syncterm_get_cursor_x(void) {
    return wpf_ciolib_get_cursor_x();
}

/* Get cursor Y position */
SYNCTERM_API int syncterm_get_cursor_y(void) {
    return wpf_ciolib_get_cursor_y();
}

/* Check if cursor is visible */
SYNCTERM_API int syncterm_is_cursor_visible(void) {
    return wpf_ciolib_is_cursor_visible() ? 1 : 0;
}

/* Get cursor type: 0=hidden, 1=solid block, 2=normal underline */
SYNCTERM_API int syncterm_get_cursor_type(void) {
    return wpf_ciolib_get_cursor_type();
}

/* Check if screen is dirty (needs redraw) */
SYNCTERM_API int syncterm_is_screen_dirty(void) {
    return wpf_ciolib_is_dirty() ? 1 : 0;
}

/* Get dirty region bounds (for partial redraw optimization) */
/* Writes min_x, min_y, max_x, max_y; returns 1 if dirty */
SYNCTERM_API int syncterm_get_dirty_region(int *min_x, int *min_y, int *max_x, int *max_y) {
    if (!min_x || !min_y || !max_x || !max_y) {
        return 0;
    }

    wpf_ciolib_lock();

    int has_dirty = wpf_ciolib_get_dirty_region(min_x, min_y, max_x, max_y);

    wpf_ciolib_unlock();
    return has_dirty ? 1 : 0;
}

/* ------------------------------------------------------------------ */
/* Terminal control functions                                           */
/* ------------------------------------------------------------------ */

/* Set terminal size */
SYNCTERM_API void syncterm_set_terminal_size(int width, int height) {
    LOGI("syncterm_set_terminal_size: %dx%d", width, height);

    /* Validate input dimensions */
    if (width <= 0 || height <= 0 || width > 1000 || height > 1000) {
        LOGE("Invalid terminal dimensions: %dx%d", width, height);
        return;
    }

    EnterCriticalSection(&g_lock);

    /* Check if size is actually changing - skip if same to preserve screen content */
    if (g_term_width == width && g_term_height == height) {
        LOGI("Terminal size unchanged (%dx%d), skipping resize", width, height);
        LeaveCriticalSection(&g_lock);
        return;
    }

    g_term_width = width;
    g_term_height = height;

    /* Resize the ciolib screen */
    wpf_ciolib_resize(width, height);

    /* Reinitialize cterm with new size if already initialized */
    if (g_cterm && g_initialized) {
        struct cterminal *old_cterm = g_cterm;
        g_cterm = NULL;  /* Set to NULL first to prevent race conditions */
        cterm_end(old_cterm, 0);

        /* Reallocate scrollback if needed with overflow protection */
        int scrollback_cols = width > 132 ? width : 132;
        size_t scrollback_alloc_size;
        if (!validate_alloc_size(g_scrollback_lines, scrollback_cols,
                                 sizeof(struct vmem_cell), &scrollback_alloc_size) ||
            scrollback_alloc_size > MAX_SCROLLBACK_BYTES) {
            LOGE("Scrollback buffer size overflow during resize: %d x %d (max: %d bytes)",
                 g_scrollback_lines, scrollback_cols, MAX_SCROLLBACK_BYTES);
            /* Keep old scrollback and try to reinitialize with it */
            g_cterm = cterm_init(height, width, 1, 1,
                                 g_scrollback_lines, scrollback_cols,
                                 g_scrollback, CTERM_EMULATION_ANSI_BBS);
            if (g_cterm) {
                cterm_start(g_cterm);
            }
            LeaveCriticalSection(&g_lock);
            return;
        }

        struct vmem_cell *old_scrollback = g_scrollback;
        g_scrollback = calloc(1, scrollback_alloc_size);

        if (g_scrollback) {
            free(old_scrollback);
            g_cterm = cterm_init(height, width, 1, 1,
                                 g_scrollback_lines, scrollback_cols,
                                 g_scrollback, CTERM_EMULATION_ANSI_BBS);
            if (g_cterm) {
                cterm_start(g_cterm);
            } else {
                LOGE("Failed to reinitialize cterm after resize");
            }
        } else {
            LOGE("Failed to allocate scrollback buffer during resize");
            g_scrollback = old_scrollback;  /* Restore old buffer */
        }
    }

    LeaveCriticalSection(&g_lock);
}

/* Set font by name */
SYNCTERM_API int syncterm_set_font(const char *fontName) {
    LOGI("syncterm_set_font called");

    if (!g_initialized) {
        LOGE("Not initialized");
        return 0;
    }

    if (!fontName) {
        LOGE("Font name is NULL");
        return 0;
    }

    EnterCriticalSection(&g_lock);

    /* Search for the font in conio_fontdata array */
    int font_id = -1;
    for (int i = 0; i < 256; i++) {
        if (conio_fontdata[i].desc != NULL &&
            strcmp(conio_fontdata[i].desc, fontName) == 0) {
            font_id = i;
            break;
        }
    }

    if (font_id >= 0) {
        /* Save to global for use in syncterm_connect */
        strncpy(g_font_name, fontName, sizeof(g_font_name) - 1);
        g_font_name[sizeof(g_font_name) - 1] = '\0';

        /* Also update current config (for active connections) */
        strncpy(g_bbs_config.font, fontName, sizeof(g_bbs_config.font) - 1);
        g_bbs_config.font[sizeof(g_bbs_config.font) - 1] = '\0';

        /* Track current font for bitmap rendering */
        g_current_font_id = font_id;

        /* Set the font in ciolib (font_id, force=1, font_num=0 for primary) */
        int result = ciolib_setfont(font_id, 1, 0);
        LOGI("setfont: '%s' (id=%d) result=%d", fontName, font_id, result);

        LeaveCriticalSection(&g_lock);
        return result == 0 ? 1 : 0;
    }

    LOGE("Font not found: %s", fontName);
    LeaveCriticalSection(&g_lock);
    return 0;
}

/* Set font by ID */
SYNCTERM_API int syncterm_set_font_by_id(int fontId) {
    if (fontId < 0 || fontId >= 256) {
        return 0;
    }

    EnterCriticalSection(&g_lock);
    g_current_font_id = fontId;

    /* Also set in ciolib */
    int result = ciolib_setfont(fontId, 1, 0);
    LOGI("setfont by id: %d result=%d", fontId, result);

    LeaveCriticalSection(&g_lock);
    return result == 0 ? 1 : 0;
}

/* Get current font ID (polled by C# to detect BBS-driven font changes) */
SYNCTERM_API int syncterm_get_current_font_id(void) {
    return g_current_font_id;
}

/* Clear the screen and reset terminal state for a fresh connection.
   Destroys and recreates cterm so all state (colors, cursor, modes) is clean. */
SYNCTERM_API void syncterm_clear_screen(void) {
    EnterCriticalSection(&g_lock);
    if (g_cterm && g_initialized) {
        /* Destroy old cterm to fully reset terminal state */
        cterm_end(g_cterm, 0);
        g_cterm = NULL;

        /* Clear and reuse existing scrollback buffer */
        if (g_scrollback) {
            int scrollback_cols = g_term_width > 132 ? g_term_width : 132;
            size_t scrollback_alloc_size;
            if (validate_alloc_size(g_scrollback_lines, scrollback_cols,
                                     sizeof(struct vmem_cell), &scrollback_alloc_size) &&
                scrollback_alloc_size <= MAX_SCROLLBACK_BYTES) {
                memset(g_scrollback, 0, scrollback_alloc_size);
            }
        }

        /* Recreate cterm with fresh state */
        int scrollback_cols = g_term_width > 132 ? g_term_width : 132;
        g_cterm = cterm_init(g_term_height, g_term_width, 1, 1,
                             g_scrollback_lines, scrollback_cols,
                             g_scrollback, CTERM_EMULATION_ANSI_BBS);
        if (g_cterm) {
            cterm_start(g_cterm);
            LOGI("Terminal reset: %dx%d (fresh cterm)", g_term_width, g_term_height);
        } else {
            LOGE("Failed to recreate cterm during reset");
        }
    } else if (g_cterm) {
        cterm_clearscreen(g_cterm, 7);
    }
    LeaveCriticalSection(&g_lock);
}

/* Push keyboard input */
SYNCTERM_API void syncterm_push_input(const uint8_t *data, int len) {
    if (!data || len <= 0) return;

    wpf_ciolib_push_input_buffer((const unsigned char *)data, len);
}

/* Set hide status line option (call before connect) */
SYNCTERM_API void syncterm_set_hide_status_line(int hide) {
    EnterCriticalSection(&g_lock);
    g_hide_status_line = hide ? 1 : 0;
    LOGI("Hide status line set to: %d", g_hide_status_line);
    LeaveCriticalSection(&g_lock);
}

/* Set screen mode option (call before connect) */
/* WPF mode indices: 0=80x25, 1=80x30, 2=80x40, 3=80x50, 4=132x25, 5=132x30, 6=132x40, 7=132x50 */
/* These must be mapped to native SyncTERM SCREEN_MODE_* enum values. */
static const int wpf_to_native_screen_mode[] = {
    SCREEN_MODE_80X25,   /* WPF 0 -> 80x25 */
    SCREEN_MODE_80X30,   /* WPF 1 -> 80x30 */
    SCREEN_MODE_80X43,   /* WPF 2 -> 80x40 (closest: 80x43) */
    SCREEN_MODE_80X50,   /* WPF 3 -> 80x50 */
    SCREEN_MODE_132X25,  /* WPF 4 -> 132x25 */
    SCREEN_MODE_132X30,  /* WPF 5 -> 132x30 */
    SCREEN_MODE_132X43,  /* WPF 6 -> 132x40 (closest: 132x43) */
    SCREEN_MODE_132X50,  /* WPF 7 -> 132x50 */
};
#define WPF_SCREEN_MODE_COUNT (sizeof(wpf_to_native_screen_mode) / sizeof(wpf_to_native_screen_mode[0]))

SYNCTERM_API void syncterm_set_screen_mode(int mode) {
    EnterCriticalSection(&g_lock);
    if (mode < 0 || mode >= (int)WPF_SCREEN_MODE_COUNT) {
        mode = 0;
    }
    g_screen_mode = wpf_to_native_screen_mode[mode];
    LOGI("Screen mode set to: WPF %d -> native %d", mode, g_screen_mode);
    LeaveCriticalSection(&g_lock);
}

/* ------------------------------------------------------------------ */
/* Status / stats functions                                            */
/* ------------------------------------------------------------------ */

/* Get connection status info */
/* Writes status string to buffer, returns length written */
SYNCTERM_API int syncterm_get_status_info(char *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    char status[256];

    if (!g_initialized) {
        snprintf(status, sizeof(status), "Not initialized");
    } else if (!g_connected) {
        snprintf(status, sizeof(status), "Disconnected");
    } else {
        snprintf(status, sizeof(status), "Connected to %s:%d (%dx%d)",
                 g_bbs_config.addr, g_bbs_config.port,
                 g_term_width, g_term_height);
    }

    int len = (int)strlen(status);
    if (len >= buffer_len) {
        len = buffer_len - 1;
    }
    memcpy(buffer, status, len);
    buffer[len] = '\0';

    return len;
}

/* Get connection statistics */
/* Writes 4 int64s: [bytes_sent, bytes_received, connect_time_ms, current_time_ms] */
/* Returns 1 on success */
SYNCTERM_API int syncterm_get_connection_stats(int64_t *stats) {
    if (!stats) {
        return 0;
    }

    int64_t current_time = get_current_time_ms();
    stats[0] = (int64_t)g_bytes_sent;
    stats[1] = (int64_t)g_bytes_received;
    stats[2] = (int64_t)g_connect_time_ms;
    stats[3] = current_time;

    return 1;
}

/* Get font bitmap data for rendering */
/* Returns the 8xN bitmap data for all 256 characters */
/* Format: first 2 bytes are width (8) and height, rest is bitmap data */
/* Returns bytes written, or 0 on failure */
SYNCTERM_API int syncterm_get_font_bitmap(uint8_t *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 2) {
        return 0;
    }

    EnterCriticalSection(&g_lock);

    LOGI("syncterm_get_font_bitmap: current_font_id=%d", g_current_font_id);

    /* Find font with 8x16 data */
    const char *bitmap_data = NULL;
    int font_height = 16;

    /* First try current font */
    if (g_current_font_id >= 0 && g_current_font_id < 256) {
        const char *desc = conio_fontdata[g_current_font_id].desc;
        LOGI("Font %d desc: %s", g_current_font_id, desc ? desc : "(null)");
        LOGI("Font %d 8x16: %p, 8x14: %p, 8x8: %p", g_current_font_id,
             (const void *)conio_fontdata[g_current_font_id].eight_by_sixteen,
             (const void *)conio_fontdata[g_current_font_id].eight_by_fourteen,
             (const void *)conio_fontdata[g_current_font_id].eight_by_eight);

        if (conio_fontdata[g_current_font_id].eight_by_sixteen != NULL) {
            bitmap_data = conio_fontdata[g_current_font_id].eight_by_sixteen;
            font_height = 16;
            LOGI("Using 8x16 font from font %d", g_current_font_id);
        } else if (conio_fontdata[g_current_font_id].eight_by_fourteen != NULL) {
            bitmap_data = conio_fontdata[g_current_font_id].eight_by_fourteen;
            font_height = 14;
            LOGI("Using 8x14 font from font %d", g_current_font_id);
        } else if (conio_fontdata[g_current_font_id].eight_by_eight != NULL) {
            bitmap_data = conio_fontdata[g_current_font_id].eight_by_eight;
            font_height = 8;
            LOGI("Using 8x8 font from font %d", g_current_font_id);
        }
    }

    /* Fallback to Codepage 437 English (font 0) */
    /* Font 0 is always valid since conio_fontdata array size is 257 (indices 0-256) */
    #define CONIO_FONTDATA_SIZE 257
    if (bitmap_data == NULL && 0 < CONIO_FONTDATA_SIZE) {
        LOGI("Trying fallback to font 0");
        LOGI("Font 0 8x16: %p", (const void *)conio_fontdata[0].eight_by_sixteen);
        if (conio_fontdata[0].eight_by_sixteen != NULL) {
            bitmap_data = conio_fontdata[0].eight_by_sixteen;
            font_height = 16;
            LOGI("Using fallback 8x16 font from font 0");
        }
    }
    #undef CONIO_FONTDATA_SIZE

    if (bitmap_data == NULL) {
        LOGE("No font bitmap data available!");
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    LOGI("Got font bitmap data, height=%d", font_height);

    /* Update char_pixel_height for sixel scroll calculations */
    wpf_ciolib_set_char_pixel_height(font_height);

    /* Create buffer with font data */
    /* Format: first 2 bytes are width (8) and height, rest is bitmap data */
    /* font_height is 8, 14, or 16; max data_size = 256 * 16 = 4096 */
    int data_size = 256 * font_height;
    if (data_size <= 0 || data_size > 256 * 64) {
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    int total_size = data_size + 2;
    if (total_size > buffer_len) {
        LOGE("Font bitmap buffer too small: need %d, have %d", total_size, buffer_len);
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    buffer[0] = 8;
    buffer[1] = (uint8_t)font_height;
    memcpy(buffer + 2, bitmap_data, data_size);

    LeaveCriticalSection(&g_lock);
    return total_size;
}

/* ------------------------------------------------------------------ */
/* ZMODEM functions                                                    */
/* ------------------------------------------------------------------ */

/* Check if ZMODEM auto-download was detected */
SYNCTERM_API int syncterm_is_zmodem_detected(void) {
    EnterCriticalSection(&g_zmodem_lock);
    int result = g_zmodem_detected ? 1 : 0;
    LeaveCriticalSection(&g_zmodem_lock);
    return result;
}

/* Get buffered ZMODEM data (call before starting ZMODEM receive) */
/* Returns bytes written, or 0 if no data */
SYNCTERM_API int syncterm_get_zmodem_buffer(uint8_t *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    EnterCriticalSection(&g_zmodem_lock);

    if (g_zmodem_buffer_len <= 0) {
        LeaveCriticalSection(&g_zmodem_lock);
        return 0;
    }

    int to_copy = g_zmodem_buffer_len;
    if (to_copy > buffer_len) {
        to_copy = buffer_len;
    }

    memcpy(buffer, g_zmodem_buffer, to_copy);

    LeaveCriticalSection(&g_zmodem_lock);
    return to_copy;
}

/* Clear ZMODEM detection state (call after transfer completes or is cancelled) */
SYNCTERM_API void syncterm_clear_zmodem_detected(void) {
    EnterCriticalSection(&g_zmodem_lock);
    g_zmodem_detected = 0;
    g_zmodem_upload_ready = 0;
    g_zmodem_buffer_len = 0;
    LeaveCriticalSection(&g_zmodem_lock);
    LOGI("ZMODEM detection cleared");
}

/* Clear buffered ZMODEM data, detection state, AND drain connection buffer */
/* The buffered data was ZRQINIT (BBS requesting to send) - we don't need to */
/* re-process it. zmodem_recv_init() will send ZRINIT and wait for ZFILE. */
/* We also drain any leftover data in the connection buffer that arrived */
/* between ZMODEM detection and starting the receive - this stale data */
/* would otherwise be read by zmodem_recv_header() causing failure. */
SYNCTERM_API int syncterm_push_zmodem_buffer(void) {
    EnterCriticalSection(&g_zmodem_lock);

    int len = g_zmodem_buffer_len;

    if (len > 0) {
        LOGI("Clearing %d bytes of ZMODEM buffer (ZRQINIT signal - not pushing back)", len);
        LOGI("  First bytes were: %02x %02x %02x %02x",
             g_zmodem_buffer[0], g_zmodem_buffer[1],
             len > 2 ? g_zmodem_buffer[2] : 0, len > 3 ? g_zmodem_buffer[3] : 0);
    }

    /* Clear the buffer and detection state */
    g_zmodem_buffer_len = 0;
    g_zmodem_detected = 0;

    LeaveCriticalSection(&g_zmodem_lock);

    /* CRITICAL: Drain any stale data from the connection buffer */
    /* Between ZMODEM detection and now, there may be leftover data from: */
    /* 1. Additional terminal output from the BBS (status messages, etc.) */
    /* 2. Data that arrived after the ZRQINIT but before we processed it */
    /* This stale data would confuse zmodem_recv_header() if not drained. */
    /* The BBS is waiting for our ZRINIT before sending ZFILE, so there */
    /* shouldn't be any important ZMODEM data to preserve here. */
    size_t waiting = conn_data_waiting();
    if (waiting > 0) {
        LOGI("Draining %zu bytes of stale data from connection buffer", waiting);
        unsigned char drain_buf[256];
        size_t total_drained = 0;
        while (conn_data_waiting() > 0 && total_drained < MAX_DRAIN_BYTES) {
            int n = conn_recv_upto(drain_buf, sizeof(drain_buf), 10);  /* 10ms timeout */
            if (n <= 0) break;
            total_drained += (size_t)n;  /* Explicit cast for type consistency */
            /* Log first few bytes for debugging */
            if (total_drained == (size_t)n) {
                LOGI("  First drained bytes: %02x %02x %02x %02x",
                     drain_buf[0], n > 1 ? drain_buf[1] : 0,
                     n > 2 ? drain_buf[2] : 0, n > 3 ? drain_buf[3] : 0);
            }
        }
        LOGI("Drained %zu total bytes", total_drained);
    } else {
        LOGI("Connection buffer is empty - good");
    }

    return 0;
}

/* Queue a file for upload (will be sent when BBS sends ZRINIT) */
SYNCTERM_API void syncterm_queue_upload(const char *filePath) {
    if (!filePath) {
        LOGE("Upload file path is NULL");
        return;
    }

    EnterCriticalSection(&g_zmodem_lock);
    strncpy(g_upload_queued_file, filePath, sizeof(g_upload_queued_file) - 1);
    g_upload_queued_file[sizeof(g_upload_queued_file) - 1] = '\0';
    g_upload_file_queued = 1;
    LeaveCriticalSection(&g_zmodem_lock);

    LOGI("File queued for upload: %s", g_upload_queued_file);
}

/* Check if a file is queued for upload */
SYNCTERM_API int syncterm_is_upload_queued(void) {
    EnterCriticalSection(&g_zmodem_lock);
    int result = g_upload_file_queued ? 1 : 0;
    LeaveCriticalSection(&g_zmodem_lock);
    return result;
}

/* Check if BBS is ready for upload (ZRINIT received) */
SYNCTERM_API int syncterm_is_upload_ready(void) {
    EnterCriticalSection(&g_zmodem_lock);
    int result = g_zmodem_upload_ready ? 1 : 0;
    LeaveCriticalSection(&g_zmodem_lock);
    return result;
}

/* Get the queued upload file path */
/* Writes to buffer, returns length written, or 0 if no file queued */
SYNCTERM_API int syncterm_get_queued_upload(char *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    EnterCriticalSection(&g_zmodem_lock);

    if (!g_upload_file_queued || g_upload_queued_file[0] == '\0') {
        LeaveCriticalSection(&g_zmodem_lock);
        return 0;
    }

    int len = (int)strlen(g_upload_queued_file);
    if (len >= buffer_len) {
        len = buffer_len - 1;
    }
    memcpy(buffer, g_upload_queued_file, len);
    buffer[len] = '\0';

    LeaveCriticalSection(&g_zmodem_lock);
    return len;
}

/* Clear the upload queue */
SYNCTERM_API void syncterm_clear_upload_queue(void) {
    EnterCriticalSection(&g_zmodem_lock);
    g_upload_file_queued = 0;
    g_upload_queued_file[0] = '\0';
    g_zmodem_upload_ready = 0;
    LeaveCriticalSection(&g_zmodem_lock);
    LOGI("Upload queue cleared");
}

/* ------------------------------------------------------------------ */
/* Bell / Audio functions                                              */
/* ------------------------------------------------------------------ */

/* Check if bell was detected and clear the flag (atomic read-and-clear) */
/* Returns: 1 if bell was detected, 0 otherwise */
SYNCTERM_API int syncterm_check_bell(void) {
    EnterCriticalSection(&g_lock);
    int detected = g_bell_detected;
    g_bell_detected = 0;  /* Clear flag after reading */
    LeaveCriticalSection(&g_lock);
    return detected ? 1 : 0;
}

/* Audio command functions (OSC 800 protocol) */

/* Debug file logging for TAP audio pipeline diagnostics */
static void tap_debug_log(const char *fmt, ...) {
    if (g_tap_logpath[0] == '\0') {
        /* Try multiple paths */
        char buf[512];
        DWORD len = GetEnvironmentVariableA("APPDATA", buf, sizeof(buf));
        if (len > 0 && len < sizeof(buf)) {
            snprintf(g_tap_logpath, sizeof(g_tap_logpath), "%s\\TERMinator\\tap_native_debug.log", buf);
        } else {
            /* Fallback: write next to executable */
            GetModuleFileNameA(NULL, buf, sizeof(buf));
            char *last = strrchr(buf, '\\');
            if (last) *last = '\0';
            snprintf(g_tap_logpath, sizeof(g_tap_logpath), "%s\\tap_native_debug.log", buf);
        }
    }
    FILE *fp = fopen(g_tap_logpath, "a");
    if (!fp) return;
    SYSTEMTIME st;
    GetLocalTime(&st);
    fprintf(fp, "%02d:%02d:%02d.%03d ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    va_list args;
    va_start(args, fmt);
    vfprintf(fp, fmt, args);
    va_end(args);
    fprintf(fp, "\n");
    fclose(fp);
}

/* Called from cterm.c when OSC 800 sequence is received */
void wpf_audio_command(const char *cmd, size_t len) {
    tap_debug_log("wpf_audio_command: called with len=%zu cmd='%.128s'", len, cmd ? cmd : "(null)");

    if (cmd == NULL || len == 0 || len >= AUDIO_CMD_BUFFER_SIZE) {
        tap_debug_log("wpf_audio_command: REJECTED (null=%d len=%zu max=%d)", cmd==NULL, len, AUDIO_CMD_BUFFER_SIZE);
        return;
    }

    EnterCriticalSection(&g_audio_lock);
    if (g_audio_queue_count < AUDIO_CMD_QUEUE_SIZE) {
        memcpy(g_audio_cmd_queue[g_audio_queue_head], cmd, len);
        g_audio_cmd_queue[g_audio_queue_head][len] = '\0';
        g_audio_cmd_lengths[g_audio_queue_head] = (int)len;
        g_audio_queue_head = (g_audio_queue_head + 1) % AUDIO_CMD_QUEUE_SIZE;
        g_audio_queue_count++;
        tap_debug_log("wpf_audio_command: QUEUED OK (len=%d count=%d)", (int)len, g_audio_queue_count);
    } else {
        tap_debug_log("wpf_audio_command: DROPPED (queue full, count=%d): %.64s", g_audio_queue_count, cmd);
        LOGW("Audio command dropped (queue full): %.64s", cmd);
    }
    LeaveCriticalSection(&g_audio_lock);
}

/* Check if an audio command is pending */
SYNCTERM_API int syncterm_check_audio_command(void) {
    int ready = g_audio_queue_count > 0 ? 1 : 0;
    if (ready)
        tap_debug_log("syncterm_check_audio_command: READY (count=%d)", g_audio_queue_count);
    return ready;
}

/* Dequeue the next pending audio command string */
/* Writes to buffer, returns length written, or 0 if no command */
SYNCTERM_API int syncterm_get_audio_command(char *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    EnterCriticalSection(&g_audio_lock);

    if (g_audio_queue_count <= 0) {
        LeaveCriticalSection(&g_audio_lock);
        return 0;
    }

    int len = g_audio_cmd_lengths[g_audio_queue_tail];
    g_audio_cmd_queue[g_audio_queue_tail][len] = '\0';

    if (len >= buffer_len) {
        len = buffer_len - 1;
    }
    memcpy(buffer, g_audio_cmd_queue[g_audio_queue_tail], len);
    buffer[len] = '\0';

    g_audio_queue_tail = (g_audio_queue_tail + 1) % AUDIO_CMD_QUEUE_SIZE;
    g_audio_queue_count--;

    LeaveCriticalSection(&g_audio_lock);
    tap_debug_log("syncterm_get_audio_command: returned len=%d count=%d cmd='%.128s'", len, g_audio_queue_count, buffer);
    return len;
}

/* ------------------------------------------------------------------ */
/* Logging functions                                                   */
/* ------------------------------------------------------------------ */

/* Enable or disable session logging */
SYNCTERM_API void syncterm_set_logging_enabled(int enabled) {
    EnterCriticalSection(&g_log_lock);
    g_logging_enabled = enabled ? 1 : 0;
    if (!enabled) {
        /* Clear buffer when logging is disabled */
        g_log_buffer_len = 0;
    }
    LeaveCriticalSection(&g_log_lock);
    LOGI("Session logging %s", enabled ? "enabled" : "disabled");
}

/* Get and clear logged data */
/* Returns bytes written, or 0 if no data */
SYNCTERM_API int syncterm_get_logged_data(uint8_t *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    EnterCriticalSection(&g_log_lock);

    if (g_log_buffer_len <= 0) {
        LeaveCriticalSection(&g_log_lock);
        return 0;
    }

    int to_copy = g_log_buffer_len;
    if (to_copy > buffer_len) {
        to_copy = buffer_len;
    }

    memcpy(buffer, g_log_buffer, to_copy);

    /* Clear the buffer after reading */
    g_log_buffer_len = 0;

    LeaveCriticalSection(&g_log_lock);
    return to_copy;
}

/* ------------------------------------------------------------------ */
/* Scrollback functions                                                */
/* ------------------------------------------------------------------ */

/* Get scrollback buffer info */
/* Writes 3 ints: [filled_lines, total_capacity, columns] */
/* Returns 1 on success */
SYNCTERM_API int syncterm_get_scrollback_info(int *info) {
    if (!info) {
        return 0;
    }

    EnterCriticalSection(&g_lock);

    info[0] = 0;
    info[1] = 0;
    info[2] = 0;

    if (g_cterm && g_cterm->scrollback) {
        info[0] = g_cterm->backfilled;   /* Lines actually filled */
        info[1] = g_cterm->backlines;    /* Total capacity */
        info[2] = g_cterm->backwidth;    /* Columns per line */
    }

    LeaveCriticalSection(&g_lock);
    return 1;
}

/* Get scrollback buffer content */
/* offset: lines back from most recent (0 = most recent scrollback line) */
/* count: number of lines to retrieve */
/* Returns cells written to buffer, or 0 if invalid */
SYNCTERM_API int syncterm_get_scrollback_buffer(int offset, int count, int *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    EnterCriticalSection(&g_lock);

    if (!g_cterm || !g_cterm->scrollback || g_cterm->backfilled <= 0) {
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    int filled = g_cterm->backfilled;
    int capacity = g_cterm->backlines;
    int cols = g_cterm->backwidth;
    int backpos = g_cterm->backpos;  /* Next write position (one past most recent) */

    /* Validate parameters */
    if (offset < 0 || count <= 0 || offset >= filled) {
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* Clamp count to available lines (use subtraction to avoid overflow) */
    /* Instead of: if (offset + count > filled) which can overflow */
    /* Use: if (count > filled - offset) which is safe since offset < filled */
    if (count > filled - offset) {
        count = filled - offset;
    }

    /* Calculate size with overflow check */
    long long size_check = (long long)count * (long long)cols;
    if (size_check > INT_MAX || size_check <= 0) {
        LeaveCriticalSection(&g_lock);
        return 0;
    }
    int size = (int)size_check;

    /* Clamp to caller's buffer size */
    if (size > buffer_len) {
        size = buffer_len;
    }

    /* Pre-calculate maximum valid cell index to avoid repeated overflow checks */
    int max_valid_cell_idx;
    if (!safe_mult_int(capacity, cols, &max_valid_cell_idx)) {
        /* Overflow in capacity * cols - shouldn't happen with valid cterm */
        LeaveCriticalSection(&g_lock);
        return 0;
    }

    /* The scrollback is a ring buffer */
    /* backpos points to the NEXT write position (one past the most recent line) */
    /* Most recent line is at (backpos - 1 + capacity) % capacity */
    /* offset=0 means the most recent line, offset=1 means the one before that, etc. */

    struct vmem_cell *scrollback = g_cterm->scrollback;
    int arr_idx = 0;

    for (int line = 0; line < count; line++) {
        /* Calculate ring buffer index for this line */
        /* We're reading 'offset + line' lines back from the most recent */
        int lines_back = offset + line;

        /* Validate lines_back doesn't exceed filled (prevents reading uninitialized data) */
        if (lines_back >= filled) {
            break;  /* Stop if we've exceeded available data */
        }

        /* Safe modulo calculation for ring index */
        /* Use long long to prevent overflow in intermediate calculation */
        long long ring_calc = (long long)backpos - 1 - lines_back + (long long)capacity * 2;
        int ring_idx = (int)(ring_calc % capacity);
        if (ring_idx < 0) ring_idx += capacity;  /* Handle negative modulo */

        /* Validate ring_idx is within bounds */
        if (ring_idx < 0 || ring_idx >= capacity) {
            continue;  /* Skip invalid index */
        }

        /* Copy this line's cells */
        for (int col = 0; col < cols; col++) {
            /* Safe multiplication for cell index */
            int line_offset;
            if (!safe_mult_int(ring_idx, cols, &line_offset)) {
                continue;  /* Skip on overflow */
            }
            int cell_idx;
            if (!safe_add_int(line_offset, col, &cell_idx)) {
                continue;  /* Skip on overflow */
            }

            /* Validate cell_idx is within scrollback buffer bounds */
            if (cell_idx < 0 || cell_idx >= max_valid_cell_idx) {
                continue;  /* Skip invalid index */
            }

            /* Validate arr_idx is within output array bounds */
            if (arr_idx >= size) {
                break;  /* Stop if output array is full */
            }

            struct vmem_cell *cell = &scrollback[cell_idx];

            unsigned int ch = cell->ch & 0xFFu;
            unsigned int attr = cell->legacy_attr & 0xFFu;
            /* Use legacy_attr for fg, vmem_cell.bg for bg (matching screen buffer approach) */
            unsigned int fg = attr & 0x0Fu;
            if (cell->flags & VMEM_FLAG_UNDERLINE)
                fg |= 0x80u;
            unsigned int bg = cell->bg & 0x0Fu;
            buffer[arr_idx++] = (int)(ch | (attr << 8) | (fg << 16) | (bg << 24));
        }
        /* Check if we filled the array (outer loop break) */
        if (arr_idx >= size) {
            break;
        }
    }

    LeaveCriticalSection(&g_lock);
    return arr_idx;
}

/* ------------------------------------------------------------------ */
/* Debug/diagnostic functions                                          */
/* ------------------------------------------------------------------ */

/* Dump raw vmem_cell data for the first N rows to a file.             */
/* Writes ch, legacy_attr, fg (raw uint32), bg (raw uint32), flags.    */
SYNCTERM_API int syncterm_debug_dump_screen(const char *filepath, int num_rows) {
    if (!filepath || num_rows <= 0) return 0;

    FILE *f = fopen(filepath, "w");
    if (!f) return 0;

    wpf_ciolib_lock();
    struct vmem_cell *screen = wpf_ciolib_get_screen_buffer();
    int w = wpf_ciolib_get_screen_width();
    int h = wpf_ciolib_get_screen_height();
    uint32_t *pal = wpf_ciolib_get_palette();

    fprintf(f, "Screen: %dx%d\n", w, h);
    fprintf(f, "Palette[0..15]:");
    if (pal) {
        for (int i = 0; i < 16; i++)
            fprintf(f, " %06X", pal[i] & 0xFFFFFF);
    }
    fprintf(f, "\n\n");

    if (screen) {
        int rows = num_rows < h ? num_rows : h;
        for (int row = 0; row < rows; row++) {
            fprintf(f, "Row %d:\n", row);
            for (int col = 0; col < w; col++) {
                int idx = row * w + col;
                struct vmem_cell *c = &screen[idx];
                fprintf(f, "  [%02d] ch=0x%02X attr=0x%02X fg=0x%08X bg=0x%08X flags=0x%02X\n",
                        col, c->ch, c->legacy_attr, c->fg, c->bg, c->flags);
            }
        }
    }
    wpf_ciolib_unlock();

    fprintf(f, "\nCursor: type=%d visible=%d x=%d y=%d\n",
            wpf_ciolib_get_cursor_type(),
            wpf_ciolib_is_cursor_visible(),
            wpf_ciolib_get_cursor_x(),
            wpf_ciolib_get_cursor_y());

    fclose(f);
    return 1;
}

/* ------------------------------------------------------------------ */
/* Sixel graphics functions                                            */
/* ------------------------------------------------------------------ */

/* Check if any sixel pixel data has been written */
SYNCTERM_API int syncterm_has_sixel_data(void) {
    return wpf_ciolib_has_sixel_data();
}

/* Check if the sixel pixel buffer has new data since last read */
SYNCTERM_API int syncterm_is_sixel_dirty(void) {
    return wpf_ciolib_is_pixel_dirty();
}

/* Get sixel pixel buffer dimensions */
/* Writes width and height; returns 1 on success */
SYNCTERM_API int syncterm_get_sixel_dimensions(int *width, int *height) {
    if (!width || !height) return 0;
    *width = wpf_ciolib_get_pixel_width();
    *height = wpf_ciolib_get_pixel_height();
    return 1;
}

/* Get the sixel pixel buffer as ARGB int array and clear dirty flag */
/* Returns number of pixels written, or 0 if no data */
SYNCTERM_API int syncterm_get_sixel_buffer(int *buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) return 0;

    wpf_ciolib_lock();

    if (!wpf_ciolib_has_sixel_data()) {
        wpf_ciolib_unlock();
        return 0;
    }

    uint32_t *pixel_buf = wpf_ciolib_get_pixel_buffer();
    int pw = wpf_ciolib_get_pixel_width();
    int ph = wpf_ciolib_get_pixel_height();

    if (!pixel_buf || pw <= 0 || ph <= 0) {
        wpf_ciolib_unlock();
        return 0;
    }

    int total_pixels = pw * ph;
    if (total_pixels > buffer_len) {
        total_pixels = buffer_len;
    }

    memcpy(buffer, pixel_buf, total_pixels * sizeof(int));
    wpf_ciolib_clear_pixel_dirty();

    wpf_ciolib_unlock();
    return total_pixels;
}
