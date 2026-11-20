using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TERMinator.Windows.Services;

namespace TERMinator.Windows.Views;

/// <summary>
/// Help → Check for Updates: checking, then up to date / an error / the new version's notes with
/// Download &amp; Install, then the download progress. Once the installer is running it calls
/// <see cref="_installerStarted"/>, which closes TERMinator so the installer can replace it.
/// </summary>
public sealed class UpdateWindow : Window
{
    private readonly StackPanel _panel = new() { Margin = new Thickness(36, 30, 36, 26), Width = 560 };
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<string?> _hangUpWarning;
    private readonly Action _installerStarted;

    /// <param name="hangUpWarning">What installing would interrupt (calls, BBS windows), or null.</param>
    /// <param name="installerStarted">Closes TERMinator; called once the installer is running.</param>
    public UpdateWindow(Window owner, Func<string?> hangUpWarning, Action installerStarted)
    {
        _hangUpWarning = hangUpWarning;
        _installerStarted = installerStarted;
        Title = "Check for Updates";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = owner;
        Style = (Style)FindResource("RetroWindow");
        FontSize = 16;   // the notes; the heading, lines and buttons set their own
        Content = _panel;
        Closed += (_, _) => _cts.Cancel();
        Loaded += async (_, _) => await CheckAsync();
    }

    private Brush Res(string key) => (Brush)FindResource(key);

    private void Show(string heading, string? text, Brush? headingBrush = null)
    {
        _panel.Children.Clear();
        _panel.Children.Add(new TextBlock
        {
            Text = heading,
            Foreground = headingBrush ?? Res("AccentAmberBrush"),
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        });
        if (text != null)
            _panel.Children.Add(new TextBlock
            {
                Text = text,
                Foreground = Res("TextSecondaryBrush"),
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            });
    }

    private void AddButtons(params Button[] buttons)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 18, 0, 0)
        };
        for (int i = 0; i < buttons.Length; i++)
        {
            buttons[i].FontSize = 15;   // the button style's own 13 is small next to this box's text
            buttons[i].Padding = new Thickness(24, 10, 24, 10);
            if (i < buttons.Length - 1)
                buttons[i].Margin = new Thickness(0, 0, 10, 0);
            row.Children.Add(buttons[i]);
        }
        _panel.Children.Add(row);
    }

    private Button CloseButton(string label = "CLOSE")
    {
        var b = new Button { Content = label, IsCancel = true, IsDefault = true };
        b.Click += (_, _) => Close();
        return b;
    }

    private async Task CheckAsync()
    {
        Show("Checking for updates...", $"You have version {UpdateService.CurrentVersion.ToString(3)}.");
        UpdateInfo info;
        try
        {
            info = await UpdateService.CheckAsync(_cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Show("Couldn't check for updates", Reason(ex), Res("AccentRedBrush"));
            AddButtons(CloseButton());
            return;
        }

        if (info.Version <= UpdateService.CurrentVersion)
        {
            Show("You're up to date", $"Version {UpdateService.CurrentVersion.ToString(3)} is the latest.", Res("AccentGreenBrush"));
            AddButtons(CloseButton("OK"));
            return;
        }

        Show($"Version {info.Version.ToString(3)} is available",
            $"You have {UpdateService.CurrentVersion.ToString(3)}. Download size {info.Size / 1048576.0:0.0} MB.");
        if (info.Notes.Count > 0)
        {
            var notes = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) };
            notes.Inlines.Add(new System.Windows.Documents.Run("─── What's New ───\n")
                { Foreground = Res("AccentAmberBrush"), FontWeight = FontWeights.Bold });
            var green = new SolidColorBrush(Color.FromRgb(0x55, 0xDD, 0x55));
            foreach (var line in info.Notes)
            {
                notes.Inlines.Add(new System.Windows.Documents.Run("• ") { Foreground = Res("AccentAmberBrush") });
                notes.Inlines.Add(new System.Windows.Documents.Run(line + "\n") { Foreground = green });
            }
            _panel.Children.Add(new ScrollViewer
            {
                Content = notes,
                MaxHeight = 300,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            });
        }
        if (_hangUpWarning() is { } warning)
            _panel.Children.Add(new TextBlock
            {
                Text = warning,
                Foreground = Res("AccentRedBrush"),
                FontSize = 16,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 12, 0, 0)
            });

        var install = new Button { Content = "DOWNLOAD & INSTALL", Style = (Style)FindResource("AmberButton"), IsDefault = true };
        install.Click += async (_, _) => await DownloadAndInstallAsync(info);
        var later = new Button { Content = "LATER", IsCancel = true };
        later.Click += (_, _) => Close();
        AddButtons(install, later);
    }

    private async Task DownloadAndInstallAsync(UpdateInfo info)
    {
        Show($"Downloading {info.Version.ToString(3)}...", null);
        var bar = new ProgressBar { Height = 22, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 14, 0, 0) };
        var pct = new TextBlock
        {
            Foreground = Res("TextSecondaryBrush"),
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0)
        };
        _panel.Children.Add(bar);
        _panel.Children.Add(pct);
        var cancel = new Button { Content = "CANCEL", IsCancel = true };
        cancel.Click += (_, _) => Close();
        AddButtons(cancel);

        string path;
        try
        {
            path = await UpdateService.DownloadAsync(info, new Progress<double>(p =>
            {
                bar.Value = p;
                pct.Text = $"{p * 100:0}%  ({p * info.Size / 1048576.0:0.0} of {info.Size / 1048576.0:0.0} MB)";
            }), _cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Show("The download failed", Reason(ex), Res("AccentRedBrush"));
            AddButtons(CloseButton());
            return;
        }

        Show("Installing...", "Say Yes to the Windows prompt. TERMinator closes, updates and starts again.");
        if (!UpdateService.RunInstaller(path))
        {
            Show("Update cancelled", "The installer needs administrator permission to update TERMinator.", Res("AccentRedBrush"));
            AddButtons(CloseButton());
            return;
        }
        Close();
        _installerStarted();
    }

    private static string Reason(Exception ex) => ex switch
    {
        System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } =>
            "The TERMinator website has no update information yet.",
        System.Net.Http.HttpRequestException => "Couldn't reach the TERMinator website. Check your internet connection.",
        OperationCanceledException or TimeoutException => "The TERMinator website took too long to answer.",
        _ => ex.Message
    };
}
