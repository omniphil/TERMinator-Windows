namespace TERMinator.Windows.Services;

/// <summary>
/// Changelog and credits text, shared by the Help → Changelog / About boxes and the command line's
/// "changelog" / "about" commands so the two never drift apart.
/// </summary>
public static class AppInfoText
{
    /// <summary>Every version's list, newest first. Version headers start with "v"; "" separates versions.</summary>
    public static readonly string[] Changelog =
    [
        "v1.1.7",
        "• TAP+ improvements",
        "• Connection time out retries",
        "• SSH lockup fix",
        "",
        "v1.1.6",
        "• Rainwire screen engine support",
        "• Rainwire gadget engine support",
        "• CTRL-A fix",
        "• Removed F1 key for help",
        "• TRACE performance upgrades",
        "",
        "v1.1.5",
        "• Rainwire BBS support",
        "• ZMODEM 8K optimizations",
        "• Added Check for Updates in Help menu",
        "• Rainwire drag & drop file transfers",
        "• Rainwire multi-window support",
        "",
        "v1.1.4",
        "• Multi-window/multi-BBS support",
        "• Super ZMODEM 8K support",
        "• Ed25519 SSH key support",
        "",
        "v1.1.3",
        "• TRACE - GPU support",
        "• TRACE - gamepad support",
        "• TRACE - mouse support",
        "",
        "v1.1.2",
        "• TRACE support (TERMinator Render and Compute Engine)",
        "• Variable connection timeout",
        "",
        "v1.1.1",
        "• JPEG XL graphics for BBS doors",
        "• BBS door sound and music",
        "• Sixel performance improvements",
        "",
        "v1.1.0",
        "• Layout overhaul",
        "• Command line mode (Elite)",
        "• Side-by-side layout option",
        "• TelnetS fix for BBSs with misconfigured certs",
        "• Proper 4:3 aspect ratio",
        "• Phonebook import / export",
        "• In-app help (F1)",
        "• Save Screenshot, and the SSH debug log on demand",
        "• Terminal right-click menu",
        "• Per-connection BBS status line",
        "",
        "v1.0.5",
        "• Commodore PETSCII support (C64 / C128 screen modes)",
        "• XMODEM / YMODEM file transfers",
        "• Windows secure sockets support (WebSocket / Secure WebSocket)",
        "",
        "v1.0.4",
        "• CRT and scanline effects",
        "• ZMODEM fixes/improvements",
        "",
        "v1.0.3",
        "• Sixel screen clearing for Mystic",
        "",
        "v1.0.2",
        "• 132x60 screen modes added",
        "• True color support",
        "• Better Sixel support",
        "",
        "v1.0.1",
        "• ZMODEM batch uploads",
        "",
        "v1.0.0",
        "• Dynamic font switching",
        "• Added 5 Amiga fonts",
        "• Phonebook alphabetical sort"
    ];

    /// <summary>The credits, as runs of text; a run with a Uri is a clickable link in the About box.</summary>
    public static readonly (string Text, string? Uri)[] Credits =
    [
        ("Based on SyncTERM, we would not exist without the legendary work of\n" +
         "SyncTERM, so hats off to the SyncTERM folks!\n\n" +
         "Windows version by JSONBourne 2026\n" +
         "JSONBourne Innovations\n", null),
        ("jsonbourneinnovations@gmail.com", "mailto:jsonbourneinnovations@gmail.com"),
        ("\n", null),
        ("deadmodemsociety.com", "https://deadmodemsociety.com"),
        ("\n\n" +
         "Special thx to aNACHRONiST (aNSt) for the artwork and testing!\n" +
         "He may be reached at: ", null),
        ("aNSt@absinthebbs.net", "mailto:aNSt@absinthebbs.net"),
        (" for collaborations and commissions\n\n" +
         "This application is open source and licensed under the GNU GPL v2.\n" +
         "GitHub: ", null),
        ("github.com/omniphil/TERMinator-Windows", "https://github.com/omniphil/TERMinator-Windows")
    ];

    /// <summary>The credits as plain text lines (links shown as their text).</summary>
    public static string[] CreditsLines() => string.Concat(Credits.Select(run => run.Text)).Split('\n');
}
