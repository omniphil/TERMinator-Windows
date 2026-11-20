using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using TERMinator.Windows.Models;
using TERMinator.Windows.Services;

namespace TERMinator.Windows;

public partial class App : Application
{
    // Singleton services accessible throughout the application
    public static ConnectionManager ConnectionManager { get; private set; } = null!;
    public static PhonebookService PhonebookService { get; private set; } = null!;
    public static CredentialService CredentialService { get; private set; } = null!;
    public static SettingsService SettingsService { get; private set; } = null!;
    public static AudioService AudioService { get; private set; } = null!;
    public static BellService BellService { get; private set; } = null!;
    public static SessionLogger SessionLogger { get; private set; } = null!;
    public static SnapshotService SnapshotService { get; private set; } = null!;
    public static CallStatsService CallStatsService { get; private set; } = null!;
    public static KeyClickService KeyClickService { get; private set; } = null!;

    /// <summary>Set while the boss key spreadsheet covers the window; bells stay quiet meanwhile.</summary>
    public static bool BossKeyActive { get; set; }

    /// <summary>
    /// Each BBS gets a window, and a process, of its own: the terminal engine (syncterm-native.dll) holds exactly one
    /// session per process. The main window starts one with <c>--session &lt;connection&gt;</c> (MainWindow.LaunchSession)
    /// and this is that connection; null in the main window.
    /// </summary>
    public static SavedConnection? SessionConnection { get; private set; }

    /// <summary>The main window's process, for a session: it signals its sessions to close when it's closed.</summary>
    public static int ParentProcessId { get; private set; }

    /// <summary>Where a session opens when its board has no remembered window: left, top, right, bottom in screen
    /// pixels (Win32 placement coordinates).</summary>
    public static int[]? SessionCascade { get; private set; }

    /// <summary>A session that opens without taking the focus (--focus 0: a board's linked window sent focus=0).</summary>
    public static bool SessionNoActivate { get; private set; }

    /// <summary>The main window's Diag terminal (--diag N, MainWindow.SetDiagMode): a session answers detection as it.
    /// 0 (TERMinator) when not passed.</summary>
    public static int SessionDiagMode { get; private set; }

    /// <summary>
    /// The arguments the main window starts a session with:
    ///   --session &lt;base64 JSON of the SavedConnection&gt;   (the whole entry, so a board typed in the command line works too)
    ///   --parent &lt;pid&gt;
    ///   --cascade &lt;left&gt;,&lt;top&gt;,&lt;right&gt;,&lt;bottom&gt;
    ///   --focus 0                                         (open without activating; 12.73 linked windows)
    ///   --diag &lt;mode&gt;                                     (the main window's Diag terminal, 1-4)
    /// </summary>
    private static void ReadArguments(string[] args)
    {
        for (int i = 0; i + 1 < args.Length; i++)
        {
            try
            {
                switch (args[i])
                {
                    case "--session":
                        SessionConnection = JsonSerializer.Deserialize<SavedConnection>(
                            Encoding.UTF8.GetString(Convert.FromBase64String(args[++i])));
                        break;
                    case "--parent":
                        ParentProcessId = int.Parse(args[++i]);
                        break;
                    case "--focus":
                        SessionNoActivate = args[++i] == "0";
                        break;
                    case "--diag":
                        SessionDiagMode = int.Parse(args[++i]);
                        break;
                    case "--cascade":
                        var r = args[++i].Split(',').Select(int.Parse).ToArray();
                        if (r.Length == 4)
                            SessionCascade = r;
                        break;
                }
            }
            catch
            {
                // a malformed argument is ignored: without --session this is simply the main window
            }
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ReadArguments(e.Args);

        // Catch unhandled exceptions so they don't silently kill the app
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"Unhandled exception:\n\n{args.Exception}",
                "TERMinator - Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
            Shutdown(1);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            MessageBox.Show(
                $"Fatal error:\n\n{ex}",
                "TERMinator - Fatal Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        };

        try
        {
            // Initialize services
            SettingsService = new SettingsService();
            // A modem speed saved before the list followed the real standards (57600 / 115200) moves to the nearest one
            SettingsService.Settings.EmulatedBaud = ModemSpeeds.Normalize(SettingsService.Settings.EmulatedBaud);
            PhonebookService = new PhonebookService();
            CredentialService = new CredentialService();
            AudioService = new AudioService(SettingsService);
            BellService = new BellService();
            BellService.WarmUp(); // Pre-open audio device to avoid first-play latency
            SessionLogger = new SessionLogger();
            ConnectionManager = new ConnectionManager();
            SnapshotService = new SnapshotService(PhonebookService);
            CallStatsService = new CallStatsService();
            KeyClickService = new KeyClickService(SettingsService);
            if (SettingsService.Settings.KeyClicksEnabled)
                KeyClickService.WarmUp(); // load the clips and open the device before the first keystroke

            // Initialize the native bridge
            if (!ConnectionManager.Initialize())
            {
                MessageBox.Show(
                    "Failed to initialize the native terminal engine.\n\n" +
                    "syncterm_init() returned failure.\n" +
                    $"DLL search path: {AppContext.BaseDirectory}",
                    "TERMinator - Initialization Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Shutdown(1);
            }
        }
        catch (DllNotFoundException ex)
        {
            MessageBox.Show(
                $"Could not load native DLL:\n\n{ex.Message}\n\n" +
                $"Looked in: {AppContext.BaseDirectory}\n" +
                $"DLL exists: {File.Exists(Path.Combine(AppContext.BaseDirectory, "syncterm-native.dll"))}",
                "TERMinator - Missing DLL",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
        catch (BadImageFormatException ex)
        {
            MessageBox.Show(
                $"Native DLL architecture mismatch:\n\n{ex.Message}\n\n" +
                "Ensure the DLL is built for x64.",
                "TERMinator - DLL Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Startup error:\n\n{ex}",
                "TERMinator - Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Dispose services in reverse order
        SessionLogger?.Dispose();
        BellService?.Dispose();
        KeyClickService?.Dispose();
        AudioService?.Dispose();
        AudioOutput.DisposeAll(); // after everything that plays through it
        ConnectionManager?.Dispose();

        base.OnExit(e);
    }
}
