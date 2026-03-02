using System.Windows;
using TERMinator.Windows.Services;
using TERMinator.Windows.ViewModels;

namespace TERMinator.Windows.Views;

public partial class TransferDialog : Window
{
    private readonly TransferViewModel _viewModel;

    public TransferDialog(ConnectionManager? connectionManager = null)
    {
        InitializeComponent();
        _viewModel = new TransferViewModel(connectionManager);
        DataContext = _viewModel;

        _viewModel.TransferCompleted += OnTransferCompleted;
        _viewModel.TransferFailed += OnTransferFailed;
    }

    public void StartReceive()
    {
        _viewModel.StartReceive();
    }

    public void StartSend(string filePath)
    {
        _viewModel.StartSend(filePath);
    }

    private void OnTransferCompleted()
    {
        Dispatcher.Invoke(() =>
        {
            CancelButton.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
        });
    }

    private void OnTransferFailed(string error)
    {
        Dispatcher.Invoke(() =>
        {
            CancelButton.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
        });
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_viewModel.IsTransferring)
        {
            var result = MessageBox.Show(
                "A transfer is in progress. Cancel it?",
                "Transfer In Progress",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                _viewModel.CancelTransferCommand.Execute(null);
            }
            else
            {
                e.Cancel = true;
                return;
            }
        }

        _viewModel.Dispose();
        base.OnClosing(e);
    }
}
