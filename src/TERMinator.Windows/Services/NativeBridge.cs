using System.Runtime.InteropServices;

namespace TERMinator.Windows.Services;

/// <summary>
/// P/Invoke declarations for syncterm-native.dll.
/// Maps all exported C functions to managed signatures.
/// </summary>
public static class NativeBridge
{
    private const string DllName = "syncterm-native";

    // Connection type constants (from conn.h)
    public const int CONN_TYPE_TELNET = 3;
    public const int CONN_TYPE_SSH = 5;
    public const int CONN_TYPE_TELNETS = 12;

    // Transfer state constants
    public const int TRANSFER_IDLE = 0;
    public const int TRANSFER_RECEIVING = 1;
    public const int TRANSFER_SENDING = 2;
    public const int TRANSFER_COMPLETE = 3;
    public const int TRANSFER_ERROR = 4;
    public const int TRANSFER_CANCELLED = 5;

    // Screen mode constants
    public const int SCREEN_MODE_80X25 = 0;
    public const int SCREEN_MODE_80X30 = 1;
    public const int SCREEN_MODE_80X40 = 2;
    public const int SCREEN_MODE_80X50 = 3;
    public const int SCREEN_MODE_132X25 = 4;
    public const int SCREEN_MODE_132X30 = 5;
    public const int SCREEN_MODE_132X40 = 6;
    public const int SCREEN_MODE_132X50 = 7;

    // ================================================================
    // Lifecycle
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_set_files_dir(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_init();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_destroy();

    // ================================================================
    // Connection
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_connect(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string host,
        int port,
        int protocol,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? username,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_disconnect();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_is_connected();

    // ================================================================
    // Data I/O
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_send_data(byte[] data, int len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_send_key(int keyCode);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_send_string(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string str);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_process_data();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_data_waiting();

    // ================================================================
    // Screen Buffer
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_screen_buffer(int[] buffer, int bufferLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_palette(int[] palette);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_screen_width();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_screen_height();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_cursor_x();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_cursor_y();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_is_cursor_visible();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_cursor_type();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_is_screen_dirty();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_dirty_region(
        out int minX, out int minY, out int maxX, out int maxY);

    // ================================================================
    // Terminal Control
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_set_terminal_size(int width, int height);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_set_font(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string fontName);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_set_font_by_id(int fontId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_clear_screen();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_push_input(byte[] data, int len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_set_hide_status_line(int hide);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_set_screen_mode(int mode);

    // ================================================================
    // Status & Statistics
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_status_info(byte[] buffer, int bufferLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_connection_stats(long[] stats);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_font_bitmap(byte[] buffer, int bufferLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_current_font_id();

    // ================================================================
    // Debug/Diagnostics
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_debug_dump_screen(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filepath, int numRows);

    // ================================================================
    // ZMODEM File Transfer
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_transfer_init();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_set_download_dir(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string dir);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_zmodem_receive();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_zmodem_send(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_transfer_cancel();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_transfer_state();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_transfer_progress(long[] progress);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_transfer_filename(byte[] buffer, int bufferLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_transfer_error(byte[] buffer, int bufferLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_transfer_reset();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_transfer_cleanup();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_is_zmodem_detected();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_zmodem_buffer(byte[] buffer, int bufferLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_clear_zmodem_detected();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_push_zmodem_buffer();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_queue_upload(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_is_upload_queued();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_is_upload_ready();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_queued_upload(byte[] buffer, int bufferLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_clear_upload_queue();

    // ================================================================
    // Bell & Audio
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_check_bell();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_check_audio_command();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_audio_command(byte[] buffer, int bufferLen);

    // ================================================================
    // Session Logging
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_set_logging_enabled(int enabled);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_logged_data(byte[] buffer, int bufferLen);

    // ================================================================
    // Scrollback
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_scrollback_info(int[] info);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_scrollback_buffer(
        int offset, int count, int[] buffer, int bufferLen);

    // ================================================================
    // Sixel Graphics
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_has_sixel_data();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_is_sixel_dirty();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_sixel_dimensions(out int width, out int height);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_get_sixel_buffer(int[] buffer, int bufferLen);

    // ================================================================
    // MOD/Tracker Audio
    // ================================================================

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_mod_load(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_mod_get_pcm(short[] buffer, int frames);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_mod_stop();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_mod_set_volume(float volume);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int syncterm_mod_is_playing();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void syncterm_mod_seek(int positionMs);

    // ================================================================
    // Helper methods (managed side)
    // ================================================================

    /// <summary>Unpack character from packed screen cell.</summary>
    public static char UnpackChar(int cell) => (char)(cell & 0xFF);

    /// <summary>Unpack legacy attribute from packed screen cell.</summary>
    public static int UnpackAttr(int cell) => (cell >> 8) & 0xFF;

    /// <summary>Extract foreground color index (0-15) from packed cell.</summary>
    public static int UnpackFg(int cell) => (cell >> 16) & 0x7F;

    /// <summary>Extract background color index (0-7) from packed cell.</summary>
    public static int UnpackBg(int cell) => (cell >> 24) & 0xFF;

    /// <summary>Check if cell has underline flag set.</summary>
    public static bool IsUnderline(int cell) => ((cell >> 23) & 1) == 1;

    /// <summary>Get foreground color index from legacy attribute byte.</summary>
    public static int AttrToFg(int attr) => attr & 0x0F;

    /// <summary>Get background color index from legacy attribute byte.</summary>
    public static int AttrToBg(int attr) => (attr >> 4) & 0x0F;

    /// <summary>Read a UTF-8 string from a native buffer.</summary>
    public static string GetNativeString(byte[] buffer, int length)
    {
        if (length <= 0) return string.Empty;
        return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
    }
}
