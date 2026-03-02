using System.IO;
using System.Windows;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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
            PhonebookService = new PhonebookService();
            CredentialService = new CredentialService();
            AudioService = new AudioService(SettingsService);
            BellService = new BellService();
            SessionLogger = new SessionLogger();
            ConnectionManager = new ConnectionManager();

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
        AudioService?.Dispose();
        ConnectionManager?.Dispose();

        base.OnExit(e);
    }
}
