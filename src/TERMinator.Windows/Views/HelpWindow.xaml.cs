using System.Windows;

namespace TERMinator.Windows.Views;

/// <summary>
/// The in-app manual. Content mirrors the macOS client's help sheet section for section, but
/// the shortcuts and menu paths are the WINDOWS ones — copying the Cmd-key text across would
/// document an app the user is not running.
/// </summary>
public partial class HelpWindow : Window
{
    public HelpWindow()
    {
        InitializeComponent();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
