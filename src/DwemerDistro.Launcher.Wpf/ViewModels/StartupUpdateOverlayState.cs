namespace DwemerDistro.Launcher.Wpf.ViewModels;

public enum StartupUpdateOverlayKind
{
    Updating,
    WaitingForGame,
    Done
}

/// <summary>
/// The greyed overlay over the launcher while the automatic startup distro update runs: what it is doing, how long it has
/// taken, and, while the database step waits for a game, a way to stop waiting. A failure closes it and the startup
/// update notice explains. Update it on the UI thread only.
/// </summary>
public sealed class StartupUpdateOverlayState : ObservableObject
{
    private bool _isVisible;
    private StartupUpdateOverlayKind _kind;
    private string _title = string.Empty;
    private string _line = string.Empty;
    private DateTime _startedUtc;

    public bool IsVisible { get => _isVisible; private set => SetProperty(ref _isVisible, value); }

    public StartupUpdateOverlayKind Kind
    {
        get => _kind;
        private set
        {
            if (!SetProperty(ref _kind, value)) return;
            OnPropertyChanged(nameof(IsUpdating));
            OnPropertyChanged(nameof(IsWaitingForGame));
            OnPropertyChanged(nameof(IsDone));
        }
    }

    public bool IsUpdating => Kind == StartupUpdateOverlayKind.Updating;
    public bool IsWaitingForGame => Kind == StartupUpdateOverlayKind.WaitingForGame;
    public bool IsDone => Kind == StartupUpdateOverlayKind.Done;
    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public string Line { get => _line; private set => SetProperty(ref _line, value); }

    /// <summary>Minutes and seconds since the update started, for the clock under the line.</summary>
    public string ElapsedText
    {
        get
        {
            var elapsed = DateTime.UtcNow - _startedUtc;
            return elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"m\:ss");
        }
    }

    internal void Show(string line)
    {
        _startedUtc = DateTime.UtcNow;
        Kind = StartupUpdateOverlayKind.Updating;
        Title = "Updating DwemerDistro";
        Line = line;
        IsVisible = true;
    }

    /// <summary>The current step; ignored while it waits for a game, which says what it is waiting for.</summary>
    internal void SetStep(string line)
    {
        if (!IsVisible || Kind != StartupUpdateOverlayKind.Updating) return;
        Line = line;
    }

    /// <summary>Games the database step waits for; an empty list goes back to updating.</summary>
    internal void SetWaitingForGames(IReadOnlyList<string> games, string resumeLine)
    {
        if (!IsVisible || Kind == StartupUpdateOverlayKind.Done) return;
        if (games.Count == 0)
        {
            Kind = StartupUpdateOverlayKind.Updating;
            Title = "Updating DwemerDistro";
            Line = resumeLine;
            return;
        }
        Kind = StartupUpdateOverlayKind.WaitingForGame;
        Title = $"Close {string.Join(", ", games)} to continue";
        Line = "The update carries on by itself when the game closes.";
    }

    internal void ShowDone()
    {
        if (!IsVisible) return;
        Kind = StartupUpdateOverlayKind.Done;
        Title = "DwemerDistro is up to date";
        Line = string.Empty;
    }

    internal void Hide() => IsVisible = false;
}
