using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TERMinator.Windows.Models;
using TERMinator.Windows.Services;

namespace TERMinator.Windows.ViewModels;

public partial class HomeViewModel : ObservableObject
{
    private readonly PhonebookService _phonebook;
    private readonly SettingsService _settings;

    [ObservableProperty] private SavedConnection? _quickConnect1;
    [ObservableProperty] private SavedConnection? _quickConnect2;

    public event Action<SavedConnection>? ConnectRequested;
    public event Action? PhonebookRequested;
    public event Action? SettingsRequested;
    public event Action<int>? PickQuickConnectRequested;

    public bool HasQuickConnect1 => QuickConnect1 != null;
    public bool HasQuickConnect2 => QuickConnect2 != null;
    public bool HasNoQuickConnect1 => QuickConnect1 == null;
    public bool HasNoQuickConnect2 => QuickConnect2 == null;
    public string QuickConnect1Label => QuickConnect1?.Name ?? "(empty)";
    public string QuickConnect2Label => QuickConnect2?.Name ?? "(empty)";
    public string QuickConnect1Image => QuickConnect1?.SnapshotImagePath ?? "/Assets/snapshots/no_snapshot.png";
    public string QuickConnect2Image => QuickConnect2?.SnapshotImagePath ?? "/Assets/snapshots/no_snapshot.png";

    public HomeViewModel(PhonebookService phonebook, SettingsService settings)
    {
        _phonebook = phonebook;
        _settings = settings;
        LoadQuickConnects();
    }

    partial void OnQuickConnect1Changed(SavedConnection? value)
    {
        OnPropertyChanged(nameof(HasQuickConnect1));
        OnPropertyChanged(nameof(HasNoQuickConnect1));
        OnPropertyChanged(nameof(QuickConnect1Label));
        OnPropertyChanged(nameof(QuickConnect1Image));
    }

    partial void OnQuickConnect2Changed(SavedConnection? value)
    {
        OnPropertyChanged(nameof(HasQuickConnect2));
        OnPropertyChanged(nameof(HasNoQuickConnect2));
        OnPropertyChanged(nameof(QuickConnect2Label));
        OnPropertyChanged(nameof(QuickConnect2Image));
    }

    [RelayCommand]
    private void PickQuickConnect1() => PickQuickConnectRequested?.Invoke(1);

    [RelayCommand]
    private void PickQuickConnect2() => PickQuickConnectRequested?.Invoke(2);

    [RelayCommand]
    private void ConnectQuick1()
    {
        if (QuickConnect1 != null)
            ConnectRequested?.Invoke(QuickConnect1);
    }

    [RelayCommand]
    private void ConnectQuick2()
    {
        if (QuickConnect2 != null)
            ConnectRequested?.Invoke(QuickConnect2);
    }

    [RelayCommand]
    private void OpenPhonebook() => PhonebookRequested?.Invoke();

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke();

    public void SetQuickConnect(int slot, SavedConnection conn)
    {
        if (slot == 1)
        {
            QuickConnect1 = conn;
            _settings.Settings.QuickConnect1Id = conn.Id;
        }
        else
        {
            QuickConnect2 = conn;
            _settings.Settings.QuickConnect2Id = conn.Id;
        }
        _settings.Save();
    }

    public void ClearQuickConnect(int slot)
    {
        if (slot == 1)
        {
            QuickConnect1 = null;
            _settings.Settings.QuickConnect1Id = null;
        }
        else
        {
            QuickConnect2 = null;
            _settings.Settings.QuickConnect2Id = null;
        }
        _settings.Save();
    }

    public void LoadQuickConnects()
    {
        var id1 = _settings.Settings.QuickConnect1Id;
        var id2 = _settings.Settings.QuickConnect2Id;

        QuickConnect1 = id1 != null ? _phonebook.GetById(id1) : null;
        QuickConnect2 = id2 != null ? _phonebook.GetById(id2) : null;
    }
}
