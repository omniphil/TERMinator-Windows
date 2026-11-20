using System.Windows;
using TERMinator.Windows.Effects;
using TERMinator.Windows.Models;
using TERMinator.Windows.ViewModels;

namespace TERMinator.Windows.Views;

/// <summary>
/// Live editor for the CRT / scanline post-process. Every slider writes
/// straight through to the terminal behind the dialog, so the user can leave a
/// BBS session on screen and dial the look in against real ANSI art.
/// </summary>
public partial class CrtSettingsWindow : Window
{
    private readonly CrtSettingsViewModel _viewModel;
    private readonly Action<CrtSettings> _apply;

    public CrtSettingsWindow(CrtSettings current, Action<CrtSettings> apply)
    {
        InitializeComponent();

        _apply = apply;

        _viewModel = new CrtSettingsViewModel(current);
        _viewModel.Changed += OnSettingsChanged;
        DataContext = _viewModel;

        if (!CrtShaderEffect.IsSupported)
        {
            UnsupportedNote.Visibility = Visibility.Visible;
            EnableCheck.IsEnabled = false;
        }
    }

    /// <summary>The settings as last edited — the caller persists these.</summary>
    public CrtSettings Result => _viewModel.ToSettings();

    private void OnSettingsChanged(CrtSettings settings) => _apply(settings);

    /// <summary>
    /// Restores factory settings — every slider, the preset selection and the
    /// tube color all go back to defaults. The on/off switch is left alone, so
    /// Reset never turns the effect on behind the user's back.
    /// </summary>
    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        var factory = CrtSettings.Factory();
        factory.Enabled = _viewModel.Enabled;
        _viewModel.Load(factory);
    }

    private void DoneButton_Click(object sender, RoutedEventArgs e)
    {
        // This window is shown modeless with Show(), so it must never touch
        // DialogResult — that setter throws on a non-modal window, and
        // App.OnStartup turns an unhandled dispatcher exception into
        // Shutdown(1), taking the whole client (and the live session) down.
        Close();
    }
}
