/**
 * ZMODEM Windows DLL Bridge
 *
 * Provides exported C functions to connect C#/WPF with the native
 * ZMODEM file transfer protocol implementation.
 *
 * Ported from zmodem_jni.c (Android JNI bridge).
 */

#include <string.h>
#include <stdlib.h>
#include <stdio.h>
#include <stdint.h>
#include <errno.h>
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <direct.h>

#include "safe_math.h"

/* xpdev headers - must come before zmodem.h for type definitions */
#include "gen_defs.h"   /* BOOL, BYTE, etc. */
#include "genwrap.h"
#include "filewrap.h"
#include "dirwrap.h"    /* MAX_PATH */

/* SBBS3 protocol headers */
#include "zmodem.h"
#include "xmodem.h"
#include "conn.h"

/* DLL export macro */
#ifdef SYNCTERM_BRIDGE_EXPORTS
#define SYNCTERM_API __declspec(dllexport)
#else
#define SYNCTERM_API __declspec(dllimport)
#endif

/* Windows debug logging */
#define LOGI(fmt, ...) do { char _buf[512]; snprintf(_buf, sizeof(_buf), "SyncTERM-ZMODEM: " fmt "\n", ##__VA_ARGS__); OutputDebugStringA(_buf); } while(0)
#define LOGD(fmt, ...) LOGI(fmt, ##__VA_ARGS__)
#define LOGE(fmt, ...) do { char _buf[512]; snprintf(_buf, sizeof(_buf), "SyncTERM-ZMODEM ERROR: " fmt "\n", ##__VA_ARGS__); OutputDebugStringA(_buf); } while(0)
#define LOGW(fmt, ...) do { char _buf[512]; snprintf(_buf, sizeof(_buf), "SyncTERM-ZMODEM WARN: " fmt "\n", ##__VA_ARGS__); OutputDebugStringA(_buf); } while(0)

/* Transfer states */
typedef enum {
    TRANSFER_IDLE = 0,
    TRANSFER_RECEIVING = 1,
    TRANSFER_SENDING = 2,
    TRANSFER_COMPLETE = 3,
    TRANSFER_ERROR = 4,
    TRANSFER_CANCELLED = 5
} transfer_state_t;

/* Transfer context */
typedef struct {
    zmodem_t zm;
    xmodem_t xm;
    transfer_state_t state;
    int cancelled;
    int64_t current_pos;
    int64_t total_size;
    char current_file[MAX_PATH + 1];
    char download_dir[MAX_PATH + 1];
    char error_message[256];
    int log_level;
    CRITICAL_SECTION lock;
} transfer_context_t;

/* Global transfer context */
static transfer_context_t g_transfer = {
    .state = TRANSFER_IDLE,
    .cancelled = 0,
    .current_pos = 0,
    .total_size = 0,
    .current_file = "",
    .download_dir = "",
    .error_message = "",
    .log_level = LOG_INFO
};

static int g_transfer_initialized = 0;

/* Create directory path recursively (like mkdir -p) */
static int mkpath_recursive(const char* path) {
    char tmp[MAX_PATH + 1];
    strncpy(tmp, path, MAX_PATH);
    tmp[MAX_PATH] = '\0';
    size_t len = strlen(tmp);

    /* Strip trailing slashes */
    while (len > 0 && (tmp[len - 1] == '/' || tmp[len - 1] == '\\'))
        tmp[--len] = '\0';

    if (len == 0) return 0;

    for (size_t i = 1; i <= len; i++) {
        if (tmp[i] == '/' || tmp[i] == '\\' || tmp[i] == '\0') {
            char saved = tmp[i];
            tmp[i] = '\0';

            /* Skip drive letter root like "C:" */
            if (!(i == 2 && tmp[1] == ':')) {
                int rc = _mkdir(tmp);
                if (rc != 0 && errno != EEXIST) {
                    return -1;
                }
            }

            tmp[i] = saved;
            if (saved == '\0') break;
        }
    }
    return 0;
}

/* Forward declarations for callbacks */
static int zmodem_lputs_cb(void* cbdata, int level, const char* str);
static int zmodem_send_byte_cb(void* cbdata, BYTE ch, unsigned timeout);
static int zmodem_recv_byte_cb(void* cbdata, unsigned timeout);
static void zmodem_progress_cb(void* cbdata, int64_t current_pos);
static BOOL zmodem_is_connected_cb(void* cbdata);
static BOOL zmodem_is_cancelled_cb(void* cbdata);
static BOOL zmodem_data_waiting_cb(void* cbdata, unsigned timeout);
static void zmodem_flush_cb(void* cbdata);

/* External connection API - declared in conn.h, implemented in conn.c */
/* Note: conn_connected(), conn_send(), conn_recv_upto(), conn_data_waiting() */
/* are all declared in conn.h which is included above */

/**
 * ZMODEM Callback: Log output
 */
static int zmodem_lputs_cb(void* cbdata, int level, const char* str) {
    (void)cbdata;

    switch (level) {
        case LOG_EMERG:
        case LOG_ALERT:
        case LOG_CRIT:
        case LOG_ERR:
            LOGE("%s", str);
            break;
        case LOG_WARNING:
            LOGW("%s", str);
            break;
        case LOG_NOTICE:
        case LOG_INFO:
            LOGI("%s", str);
            break;
        case LOG_DEBUG:
        default:
            LOGD("%s", str);
            break;
    }

    return 0;
}

/**
 * ZMODEM Callback: Send a byte with timeout
 */
static int zmodem_send_byte_cb(void* cbdata, BYTE ch, unsigned timeout) {
    (void)cbdata;

    if (!conn_connected()) {
        return -1;
    }

    /* Cap timeout to prevent overflow in multiplication (max ~4294 seconds) */
    if (timeout > 4000000) timeout = 4000000;
    int sent = conn_send(&ch, 1, timeout * 1000);  /* Convert to milliseconds */
    return (sent == 1) ? 0 : -1;
}

/**
 * ZMODEM Callback: Receive a byte with timeout
 */
static int zmodem_recv_byte_cb(void* cbdata, unsigned timeout) {
    (void)cbdata;
    static unsigned recv_call_count = 0;

    recv_call_count++;

    if (!conn_connected()) {
        LOGE("recv_byte: conn_connected() returned false! (call #%u)", recv_call_count);
        return -1;
    }

    /* Cap timeout to prevent overflow in multiplication (max ~4294 seconds) */
    if (timeout > 4000000) timeout = 4000000;
    BYTE ch;
    int received = conn_recv_upto(&ch, 1, timeout * 1000);  /* Convert to milliseconds */

    if (received == 1) {
        return ch;
    }

    return -1;  /* Timeout or error */
}

/**
 * ZMODEM Callback: Progress update
 */
static void zmodem_progress_cb(void* cbdata, int64_t current_pos) {
    (void)cbdata;

    int64_t total_size;
    char current_file[MAX_PATH + 1];

    EnterCriticalSection(&g_transfer.lock);
    g_transfer.current_pos = current_pos;

    /* Also update from zmodem structure */
    g_transfer.total_size = g_transfer.zm.current_file_size;
    if (g_transfer.zm.current_file_name[0] != '\0') {
        strncpy(g_transfer.current_file, g_transfer.zm.current_file_name, MAX_PATH);
        g_transfer.current_file[MAX_PATH] = '\0';
    }

    /* Copy for logging outside critical section */
    total_size = g_transfer.total_size;
    strncpy(current_file, g_transfer.current_file, MAX_PATH);
    current_file[MAX_PATH] = '\0';
    LeaveCriticalSection(&g_transfer.lock);

    LOGD("Progress: %lld / %lld - %s",
         (long long)current_pos,
         (long long)total_size,
         current_file);
}

/**
 * ZMODEM Callback: Check if connected
 */
static BOOL zmodem_is_connected_cb(void* cbdata) {
    (void)cbdata;
    BOOL connected = conn_connected() ? TRUE : FALSE;
    if (!connected) {
        LOGE("is_connected_cb: returning FALSE!");
    }
    return connected;
}

/**
 * ZMODEM Callback: Check if cancelled
 */
static BOOL zmodem_is_cancelled_cb(void* cbdata) {
    (void)cbdata;

    EnterCriticalSection(&g_transfer.lock);
    int cancelled = g_transfer.cancelled;
    LeaveCriticalSection(&g_transfer.lock);

    return cancelled ? TRUE : FALSE;
}

/**
 * ZMODEM Callback: Check if data is waiting
 */
static BOOL zmodem_data_waiting_cb(void* cbdata, unsigned timeout) {
    (void)cbdata;

    if (!conn_connected()) {
        return FALSE;
    }

    /* Cap timeout to prevent overflow in multiplication (max ~4294 seconds) */
    if (timeout > 4000000) timeout = 4000000;
    /* Poll for data with timeout */
    unsigned elapsed = 0;
    while (elapsed < timeout * 1000) {
        size_t waiting = conn_data_waiting();
        if (waiting > 0) {
            return TRUE;
        }

        /* Check for cancellation */
        EnterCriticalSection(&g_transfer.lock);
        int cancelled = g_transfer.cancelled;
        LeaveCriticalSection(&g_transfer.lock);
        if (cancelled) {
            return FALSE;
        }

        Sleep(10);  /* 10ms */
        elapsed += 10;
    }

    return conn_data_waiting() > 0 ? TRUE : FALSE;
}

/**
 * ZMODEM Callback: Flush output
 */
static void zmodem_flush_cb(void* cbdata) {
    (void)cbdata;
    /* Connection is already unbuffered, nothing to do */
}

/**
 * Initialize the transfer system
 * Returns: 1 on success, 0 on failure
 */
SYNCTERM_API int syncterm_transfer_init(void) {
    LOGI("syncterm_transfer_init called");

    if (g_transfer_initialized) {
        LOGI("Transfer system already initialized");
        return 1;
    }

    /* Initialize critical section */
    InitializeCriticalSection(&g_transfer.lock);

    /* Initialize ZMODEM structure */
    zmodem_init(&g_transfer.zm,
                &g_transfer,           /* cbdata */
                zmodem_lputs_cb,       /* lputs */
                zmodem_progress_cb,    /* progress */
                zmodem_send_byte_cb,   /* send_byte */
                zmodem_recv_byte_cb,   /* recv_byte */
                zmodem_is_connected_cb,/* is_connected */
                zmodem_is_cancelled_cb,/* is_cancelled */
                zmodem_data_waiting_cb,/* data_waiting */
                zmodem_flush_cb);      /* flush */

    /* Configure ZMODEM */
    g_transfer.zm.log_level = &g_transfer.log_level;
    g_transfer.zm.max_errors = 10;
    g_transfer.zm.recv_timeout = 10;
    g_transfer.zm.send_timeout = 10;
    g_transfer.zm.escape_telnet_iac = TRUE;  /* Important for Telnet connections */

    g_transfer.state = TRANSFER_IDLE;
    g_transfer.cancelled = 0;
    g_transfer_initialized = 1;

    LOGI("Transfer system initialized successfully");
    return 1;
}

/**
 * Set download directory
 */
SYNCTERM_API void syncterm_set_download_dir(const char* dir) {
    if (!g_transfer_initialized) return;
    if (!dir) {
        LOGE("syncterm_set_download_dir: NULL directory");
        return;
    }

    EnterCriticalSection(&g_transfer.lock);
    strncpy(g_transfer.download_dir, dir, MAX_PATH - 1);
    g_transfer.download_dir[MAX_PATH - 1] = '\0';
    LeaveCriticalSection(&g_transfer.lock);

    LOGI("Download directory set to: %s", g_transfer.download_dir);
}

/**
 * Receive files via ZMODEM
 * Returns: number of files received, or negative on error
 */
SYNCTERM_API int syncterm_zmodem_receive(void) {
    LOGI("syncterm_zmodem_receive called");

    if (!g_transfer_initialized) {
        LOGE("Transfer system not initialized");
        return -1;
    }

    if (!conn_connected()) {
        LOGE("Not connected");
        return -2;
    }

    EnterCriticalSection(&g_transfer.lock);
    if (g_transfer.state != TRANSFER_IDLE) {
        LeaveCriticalSection(&g_transfer.lock);
        LOGE("Transfer already in progress");
        return -3;
    }

    g_transfer.state = TRANSFER_RECEIVING;
    g_transfer.cancelled = 0;
    g_transfer.current_pos = 0;
    g_transfer.total_size = 0;
    g_transfer.current_file[0] = '\0';
    g_transfer.error_message[0] = '\0';

    char download_dir[MAX_PATH + 1];
    strncpy(download_dir, g_transfer.download_dir, MAX_PATH);
    download_dir[MAX_PATH] = '\0';
    LeaveCriticalSection(&g_transfer.lock);

    if (download_dir[0] == '\0') {
        LOGE("Download directory not set");
        EnterCriticalSection(&g_transfer.lock);
        g_transfer.state = TRANSFER_ERROR;
        strncpy(g_transfer.error_message, "Download directory not set", sizeof(g_transfer.error_message) - 1);
        LeaveCriticalSection(&g_transfer.lock);
        return -4;
    }

    /* Create download directory recursively if it doesn't exist */
    if (mkpath_recursive(download_dir) != 0) {
        int saved_errno = errno;
        LOGE("Failed to create download directory: %s", strerror(saved_errno));
        EnterCriticalSection(&g_transfer.lock);
        g_transfer.state = TRANSFER_ERROR;
        snprintf(g_transfer.error_message, sizeof(g_transfer.error_message),
                 "Failed to create directory: %s", strerror(saved_errno));
        LeaveCriticalSection(&g_transfer.lock);
        return -5;
    }

    LOGI("Starting ZMODEM receive to: %s", download_dir);

    /* Perform ZMODEM receive */
    uint64_t bytes_received = 0;
    LOGI("Calling zmodem_recv_files...");
    int result = zmodem_recv_files(&g_transfer.zm, download_dir, &bytes_received);
    LOGI("zmodem_recv_files returned: %d, bytes_received: %llu", result, (unsigned long long)bytes_received);

    EnterCriticalSection(&g_transfer.lock);
    if (g_transfer.cancelled) {
        g_transfer.state = TRANSFER_CANCELLED;
        LOGI("ZMODEM receive cancelled");
    } else if (result < 0) {
        g_transfer.state = TRANSFER_ERROR;
        snprintf(g_transfer.error_message, sizeof(g_transfer.error_message),
                 "ZMODEM receive failed (code %d)", result);
        LOGE("ZMODEM receive failed: %d, file: %s, pos: %lld/%lld",
             result, g_transfer.current_file,
             (long long)g_transfer.current_pos, (long long)g_transfer.total_size);
    } else if (result == 0 && bytes_received == 0) {
        g_transfer.state = TRANSFER_ERROR;
        snprintf(g_transfer.error_message, sizeof(g_transfer.error_message),
                 "No files received - check BBS is sending");
        LOGE("ZMODEM receive: no files received");
    } else {
        g_transfer.state = TRANSFER_COMPLETE;
        LOGI("ZMODEM receive complete: %d files, %llu bytes", result, (unsigned long long)bytes_received);
    }
    LeaveCriticalSection(&g_transfer.lock);

    return result;
}

/**
 * Send a file via ZMODEM
 * Returns: 0 on success, negative on error
 */
SYNCTERM_API int syncterm_zmodem_send(const char* filePath) {
    LOGI("syncterm_zmodem_send called");

    if (!g_transfer_initialized) {
        LOGE("Transfer system not initialized");
        return -1;
    }

    if (!conn_connected()) {
        LOGE("Not connected");
        return -2;
    }

    if (!filePath) {
        LOGE("NULL file path");
        return -3;
    }

    EnterCriticalSection(&g_transfer.lock);
    if (g_transfer.state != TRANSFER_IDLE) {
        LeaveCriticalSection(&g_transfer.lock);
        LOGE("Transfer already in progress");
        return -4;
    }

    g_transfer.state = TRANSFER_SENDING;
    g_transfer.cancelled = 0;
    g_transfer.current_pos = 0;
    g_transfer.total_size = 0;
    strncpy(g_transfer.current_file, filePath, MAX_PATH);
    g_transfer.current_file[MAX_PATH] = '\0';
    g_transfer.error_message[0] = '\0';
    LeaveCriticalSection(&g_transfer.lock);

    LOGI("Starting ZMODEM send: %s", filePath);

    /* Open the file */
    FILE *fp = fopen(filePath, "rb");
    if (!fp) {
        int saved_errno = errno;  /* Save errno immediately for thread safety */
        LOGE("Failed to open file: %s - %s", filePath, strerror(saved_errno));

        EnterCriticalSection(&g_transfer.lock);
        g_transfer.state = TRANSFER_ERROR;
        snprintf(g_transfer.error_message, sizeof(g_transfer.error_message),
                 "Failed to open file: %s", strerror(saved_errno));
        LeaveCriticalSection(&g_transfer.lock);
        return -5;
    }

    /* Get file name from path - check both slash types on Windows */
    const char *filename = strrchr(filePath, '/');
    const char *filename_bs = strrchr(filePath, '\\');
    if (filename_bs && (!filename || filename_bs > filename)) {
        filename = filename_bs;
    }
    if (filename) {
        filename++;  /* Skip the slash */
    } else {
        filename = filePath;
    }

    /* Make a mutable copy of filename for zmodem_send_file */
    char name_buf[MAX_PATH + 1];
    strncpy(name_buf, filename, MAX_PATH);
    name_buf[MAX_PATH] = '\0';

    /* Perform ZMODEM send */
    time_t start_time = 0;
    uint64_t bytes_sent = 0;
    BOOL success = zmodem_send_file(&g_transfer.zm, name_buf, fp, TRUE, &start_time, &bytes_sent);

    fclose(fp);

    /* On success, end the ZMODEM session BEFORE setting TRANSFER_COMPLETE.
     * zmodem_get_zfin() sends ZFIN, waits for response, and sends OO.
     * We must finish all I/O before the C# poll loop sees "complete" and
     * resumes connection data processing. Skip on failure/cancel to avoid
     * a needless timeout waiting for a ZFIN response that won't come. */
    if (success && !g_transfer.cancelled) {
        zmodem_get_zfin(&g_transfer.zm);
    }

    EnterCriticalSection(&g_transfer.lock);
    if (g_transfer.cancelled) {
        g_transfer.state = TRANSFER_CANCELLED;
        LOGI("ZMODEM send cancelled");
    } else if (!success) {
        g_transfer.state = TRANSFER_ERROR;
        strncpy(g_transfer.error_message, "ZMODEM send failed", sizeof(g_transfer.error_message) - 1);
        LOGE("ZMODEM send failed");
    } else {
        g_transfer.state = TRANSFER_COMPLETE;
        LOGI("ZMODEM send complete: %llu bytes", (unsigned long long)bytes_sent);
    }
    LeaveCriticalSection(&g_transfer.lock);

    return success ? 0 : -6;
}

/**
 * Cancel current transfer
 */
SYNCTERM_API void syncterm_transfer_cancel(void) {
    LOGI("syncterm_transfer_cancel called");

    EnterCriticalSection(&g_transfer.lock);
    g_transfer.cancelled = 1;
    LeaveCriticalSection(&g_transfer.lock);

    /* Send CAN abort sequence. This may race with the transfer thread also
     * calling zmodem_send_zabort(), but CAN bytes are idempotent — sending
     * extra CAN characters is the standard ZMODEM cancel pattern and is
     * harmless.  The important thing is that at least one abort gets through. */
    if (g_transfer_initialized) {
        zmodem_send_zabort(&g_transfer.zm);
    }
}

/**
 * Get current transfer state
 * Returns: transfer_state_t enum value
 */
SYNCTERM_API int syncterm_get_transfer_state(void) {
    EnterCriticalSection(&g_transfer.lock);
    int state = (int)g_transfer.state;
    LeaveCriticalSection(&g_transfer.lock);

    return state;
}

/**
 * Get transfer progress
 * Writes current_pos and total_size into the progress array (2 elements).
 * Returns: 1 on success
 */
SYNCTERM_API int syncterm_get_transfer_progress(int64_t* progress) {
    if (!progress) {
        return 0;
    }

    EnterCriticalSection(&g_transfer.lock);
    progress[0] = g_transfer.current_pos;
    progress[1] = g_transfer.total_size;
    LeaveCriticalSection(&g_transfer.lock);

    return 1;
}

/**
 * Get current file name being transferred
 * Copies the filename into the provided buffer.
 * Returns: length of the filename string, or 0 if empty
 */
SYNCTERM_API int syncterm_get_transfer_filename(char* buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    EnterCriticalSection(&g_transfer.lock);
    strncpy(buffer, g_transfer.current_file, buffer_len - 1);
    buffer[buffer_len - 1] = '\0';
    LeaveCriticalSection(&g_transfer.lock);

    return (int)strlen(buffer);
}

/**
 * Get last error message
 * Copies the error message into the provided buffer.
 * Returns: length of the error string, or 0 if empty
 */
SYNCTERM_API int syncterm_get_transfer_error(char* buffer, int buffer_len) {
    if (!buffer || buffer_len <= 0) {
        return 0;
    }

    EnterCriticalSection(&g_transfer.lock);
    strncpy(buffer, g_transfer.error_message, buffer_len - 1);
    buffer[buffer_len - 1] = '\0';
    LeaveCriticalSection(&g_transfer.lock);

    return (int)strlen(buffer);
}

/**
 * Reset transfer state to idle
 */
SYNCTERM_API void syncterm_transfer_reset(void) {
    LOGI("syncterm_transfer_reset called");

    EnterCriticalSection(&g_transfer.lock);
    g_transfer.state = TRANSFER_IDLE;
    g_transfer.cancelled = 0;
    g_transfer.current_pos = 0;
    g_transfer.total_size = 0;
    g_transfer.current_file[0] = '\0';
    g_transfer.error_message[0] = '\0';
    LeaveCriticalSection(&g_transfer.lock);
}

/**
 * Cleanup transfer system
 */
SYNCTERM_API void syncterm_transfer_cleanup(void) {
    LOGI("syncterm_transfer_cleanup called");

    if (!g_transfer_initialized) {
        return;
    }

    DeleteCriticalSection(&g_transfer.lock);
    g_transfer_initialized = 0;
}
