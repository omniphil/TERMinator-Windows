using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TERMinator.Windows.Models;
using TERMinator.Windows.Services;

namespace TERMinator.Windows.ViewModels;

public partial class TransferViewModel : ObservableObject, IDisposable
{
    private readonly ConnectionManager? _connectionManager;
    private CancellationTokenSource? _pollCts;

    [ObservableProperty] private string _fileName = string.Empty;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _progressText = string.Empty;
    [ObservableProperty] private string _statusText = "Idle";
    [ObservableProperty] private bool _isTransferring;

    public event Action? TransferCompleted;
    public event Action<string>? TransferFailed;

    public TransferViewModel(ConnectionManager? connectionManager = null)
    {
        _connectionManager = connectionManager;
    }

    [RelayCommand]
    private void CancelTransfer()
    {
        NativeBridge.syncterm_transfer_cancel();
        _pollCts?.Cancel();
        StatusText = "Cancelled";
        IsTransferring = false;
    }

    public void StartReceive()
    {
        NativeBridge.syncterm_transfer_reset();
        // Drain any stale data from the connection buffer into ZMODEM's
        // internal buffer so the receive sees the full ZMODEM header.
        NativeBridge.syncterm_push_zmodem_buffer();

        StatusText = "Receiving...";
        IsTransferring = true;
        StartPolling();

        // Run blocking native call on background thread so the UI stays responsive
        Task.Run(() =>
        {
            try
            {
                int result = NativeBridge.syncterm_zmodem_receive();
                if (result < 0)
                {
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        if (IsTransferring)
                        {
                            StatusText = "Failed to start receive";
                            IsTransferring = false;
                            _pollCts?.Cancel();
                            TransferFailed?.Invoke("Failed to start ZMODEM receive");
                        }
                    });
                }
            }
            finally
            {
                _connectionManager?.SetTransferInProgress(false);
            }
        });
    }

    public void StartSend(string filePath)
    {
        if (!System.IO.File.Exists(filePath))
        {
            _connectionManager?.SetTransferInProgress(false);
            StatusText = "File not found";
            TransferFailed?.Invoke($"File not found: {filePath}");
            return;
        }

        FileName = System.IO.Path.GetFileName(filePath);
        NativeBridge.syncterm_transfer_reset();
        // Drain stale data before starting the send
        NativeBridge.syncterm_push_zmodem_buffer();

        StatusText = "Sending...";
        IsTransferring = true;
        StartPolling();

        // Run blocking native call on background thread so the UI stays responsive
        Task.Run(() =>
        {
            try
            {
                int result = NativeBridge.syncterm_zmodem_send(filePath);
                if (result < 0)
                {
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        if (IsTransferring)
                        {
                            StatusText = "Failed to start send";
                            IsTransferring = false;
                            _pollCts?.Cancel();
                            TransferFailed?.Invoke("Failed to start ZMODEM send");
                        }
                    });
                }
            }
            finally
            {
                _connectionManager?.SetTransferInProgress(false);
            }
        });
    }

    private void StartPolling()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;
        Task.Run(() => PollTransferProgress(token), token);
    }

    private async Task PollTransferProgress(CancellationToken ct)
    {
        var progressBuf = new long[2];
        var fileNameBuf = new byte[512];

        while (!ct.IsCancellationRequested)
        {
            try
            {
                int state = NativeBridge.syncterm_get_transfer_state();

                // Get file name
                int nameLen = NativeBridge.syncterm_get_transfer_filename(fileNameBuf, fileNameBuf.Length);
                string currentFileName = nameLen > 0
                    ? NativeBridge.GetNativeString(fileNameBuf, nameLen)
                    : FileName;

                // Get progress
                NativeBridge.syncterm_get_transfer_progress(progressBuf);
                long current = progressBuf[0];
                long total = progressBuf[1];

                double pct = total > 0 ? (double)current / total * 100.0 : 0;
                string pctText = total > 0
                    ? $"{FormatBytes(current)} / {FormatBytes(total)}"
                    : FormatBytes(current);

                Application.Current?.Dispatcher.Invoke(() =>
                {
                    FileName = currentFileName;
                    Progress = pct;
                    ProgressText = pctText;
                });

                var transferStatus = (TransferStatus)state;
                switch (transferStatus)
                {
                    case TransferStatus.Complete:
                        Application.Current?.Dispatcher.Invoke(() =>
                        {
                            StatusText = "Transfer complete";
                            Progress = 100;
                            IsTransferring = false;
                            TransferCompleted?.Invoke();
                        });
                        return;

                    case TransferStatus.Error:
                        var errorBuf = new byte[1024];
                        int errLen = NativeBridge.syncterm_get_transfer_error(errorBuf, errorBuf.Length);
                        string errorMsg = errLen > 0
                            ? NativeBridge.GetNativeString(errorBuf, errLen)
                            : "Transfer error";
                        Application.Current?.Dispatcher.Invoke(() =>
                        {
                            StatusText = errorMsg;
                            IsTransferring = false;
                            TransferFailed?.Invoke(errorMsg);
                        });
                        return;

                    case TransferStatus.Cancelled:
                        Application.Current?.Dispatcher.Invoke(() =>
                        {
                            StatusText = "Cancelled";
                            IsTransferring = false;
                        });
                        return;

                    default:
                        // Still in progress
                        Application.Current?.Dispatcher.Invoke(() =>
                        {
                            StatusText = transferStatus == TransferStatus.Receiving
                                ? "Receiving..."
                                : "Sending...";
                        });
                        break;
                }

                await Task.Delay(200, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Don't crash on transient poll errors
            }
        }
    }

    public void Dispose()
    {
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1048576 => $"{bytes / 1024.0:F1} KB",
        < 1073741824 => $"{bytes / 1048576.0:F1} MB",
        _ => $"{bytes / 1073741824.0:F2} GB"
    };
}
