using System.Windows;

namespace TERMinator.Windows.Views;

public partial class SshDebugWindow : Window
{
    public SshDebugWindow(string logText)
    {
        InitializeComponent();
        LogTextBox.Text = logText;
        LogTextBox.ScrollToEnd();
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(LogTextBox.Text);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
