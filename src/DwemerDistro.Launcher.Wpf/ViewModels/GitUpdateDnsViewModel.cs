using System.Net;
using DwemerDistro.Launcher.Wpf.Services;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

public sealed class GitUpdateDnsViewModel : ObservableObject
{
    private readonly UpdatePreferencesService _preferences;
    private int _selectedIndex;
    private string _customServer = "";
    private string _status = "";

    internal GitUpdateDnsViewModel(UpdatePreferencesService preferences)
    {
        _preferences = preferences;
        SavedServer = GitUpdateDns.ParseServer(preferences.GetGitUpdateDns());
        _selectedIndex = SavedServer?.ToString() switch
        {
            null => 0,
            "1.1.1.1" => 1,
            "8.8.8.8" => 2,
            _ => 3
        };
        if (IsCustom) _customServer = SavedServer!.ToString();
        SaveCommand = new RelayCommand(Save);
    }

    internal IPAddress? SavedServer { get; private set; }
    public RelayCommand SaveCommand { get; }
    public bool IsCustom => SelectedIndex == 3;

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            if (value is < 0 or > 3 || !SetProperty(ref _selectedIndex, value)) return;
            OnPropertyChanged(nameof(IsCustom));
            Status = "Save to apply this change.";
        }
    }

    public string CustomServer
    {
        get => _customServer;
        set
        {
            if (SetProperty(ref _customServer, value)) Status = "Save to apply this change.";
        }
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    private void Save()
    {
        var server = SelectedIndex switch
        {
            1 => IPAddress.Parse("1.1.1.1"),
            2 => IPAddress.Parse("8.8.8.8"),
            3 => GitUpdateDns.ParseServer(CustomServer),
            _ => null
        };
        if (IsCustom && server is null)
        {
            Status = "Enter a DNS server IP address. Your saved setting is unchanged.";
            return;
        }

        if (!_preferences.TrySetGitUpdateDns(server?.ToString(), out _))
        {
            Status = "Could not save. Your previous setting is still active.";
            return;
        }

        SavedServer = server;
        Status = "Saved for future updates.";
    }
}
