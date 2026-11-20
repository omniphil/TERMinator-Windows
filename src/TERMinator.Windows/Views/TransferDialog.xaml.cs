using System.Windows;
using System.Windows.Threading;
using TERMinator.Windows.Services;
using TERMinator.Windows.ViewModels;

namespace TERMinator.Windows.Views;

public partial class TransferDialog : Window
{
    private readonly TransferViewModel _viewModel;

    /// <summary>Set while a scroll-to-bottom is already queued, so a burst of
    /// log lines produces one scroll rather than one per line.</summary>
    private bool _scrollQueued;

    /// <summary>The transfer ended: true when it completed, false when it failed, was cancelled or the dialog closed
    /// first. Raised once (Rainwire file drops wait on it rather than on the auto-close).</summary>
    public event Action<bool>? Finished;
    private bool _finished;

    private void RaiseFinished(bool ok)
    {
        if (_finished)
            return;
        _finished = true;
        Finished?.Invoke(ok);
    }

    public TransferDialog(ConnectionManager? connectionManager = null)
    {
        InitializeComponent();
        _viewModel = new TransferViewModel(connectionManager);
        DataContext = _viewModel;

        // Keep the newest status line in view.
        //
        // The scroll must NOT happen inside the CollectionChanged notification:
        // it forces a layout pass while the batch of adds is still being
        // applied, which is what threw "ItemsControl is inconsistent with its
        // items source". So coalesce -- one scroll queued per burst, run at
        // Background priority once layout has settled.
        _viewModel.LogLines.CollectionChanged += (_, _) =>
        {
            if (_scrollQueued)
                return;
            _scrollQueued = true;

            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _scrollQueued = false;
                LogScroll.ScrollToEnd();
            }));
        };

        _viewModel.TransferCompleted += OnTransferCompleted;
        _viewModel.TransferFailed += OnTransferFailed;
        _viewModel.AutoCloseRequested += OnAutoCloseRequested;
    }

    /// <summary>
    /// Any deliberate click or keypress inside the dialog stops the
    /// post-transfer auto-close countdown.
    /// </summary>
    private void OnUserInteraction(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _viewModel.CancelAutoClose();
    }

    private void OnUserInteraction(object sender, System.Windows.Input.KeyEventArgs e)
    {
        _viewModel.CancelAutoClose();
    }

    private void OnAutoCloseRequested()
    {
        Dispatcher.Invoke(() =>
        {
            if (!IsLoaded) return;
            try { DialogResult = true; } catch (InvalidOperationException) { /* not modal */ }
            Close();
        });
    }

    public void StartReceive()
    {
        _viewModel.StartReceive();
    }

    public void StartSend(string filePath)
    {
        _viewModel.StartSend(filePath);
    }

    public void StartSend(string[] filePaths)
    {
        _viewModel.StartSend(filePaths);
    }

    public void StartXmodemReceive(string? savePath, int mode)
    {
        _viewModel.StartXmodemReceive(savePath, mode);
    }

    public void StartXmodemSend(string filePath, int mode)
    {
        _viewModel.StartXmodemSend(filePath, mode);
    }

    private void OnTransferCompleted()
    {
        Dispatcher.Invoke(() =>
        {
            RaiseFinished(true);
            CancelButton.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
        });
    }

    private void OnTransferFailed(string error)
    {
        Dispatcher.Invoke(() =>
        {
            RaiseFinished(false);
            CancelButton.Visibility = Visibility.Collapsed;
            CloseButton.Visibility = Visibility.Visible;
        });
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.CancelAutoClose();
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
        RaiseFinished(false);
    }
}
