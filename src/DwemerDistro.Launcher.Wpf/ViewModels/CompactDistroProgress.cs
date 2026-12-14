using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

internal enum CompactStepState
{
    Pending,
    Running,
    Done,
    Failed,
    Skipped
}

/// <summary>One line of the Compact Distro checklist.</summary>
internal sealed class CompactDistroStep(string title) : ObservableObject
{
    private CompactStepState _state;
    private string _detail = string.Empty;

    public string Title { get; } = title;

    public CompactStepState State
    {
        get => _state;
        set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(Glyph));
            OnPropertyChanged(nameof(GlyphBrush));
            OnPropertyChanged(nameof(TitleBrush));
            OnPropertyChanged(nameof(IsRunning));
        }
    }

    /// <summary>A short note under the step: how much it freed, which program restarted WSL, why it stopped.</summary>
    public string Detail
    {
        get => _detail;
        set
        {
            if (SetProperty(ref _detail, value)) OnPropertyChanged(nameof(HasDetail));
        }
    }

    public bool HasDetail => Detail.Length > 0;
    public bool IsRunning => State == CompactStepState.Running;

    // Segoe MDL2 Assets: empty circle, progress ring, check, error, dash.
    public string Glyph => State switch
    {
        CompactStepState.Running => "",
        CompactStepState.Done => "",
        CompactStepState.Failed => "",
        CompactStepState.Skipped => "",
        _ => ""
    };

    public Brush GlyphBrush => State switch
    {
        CompactStepState.Running => CompactDistroProgress.Busy,
        CompactStepState.Done => CompactDistroProgress.Success,
        CompactStepState.Failed => CompactDistroProgress.Error,
        _ => CompactDistroProgress.Muted
    };

    public Brush TitleBrush => State is CompactStepState.Pending or CompactStepState.Skipped
        ? CompactDistroProgress.Muted
        : Brushes.White;
}

/// <summary>
/// Everything the Compact Distro window shows, for the whole run: the confirmation, the four steps, live activity and
/// the result. It outlives the window, so a hidden window reopens where the run is. Update it on the UI thread only.
/// </summary>
internal sealed class CompactDistroProgress : ObservableObject
{
    internal static readonly Brush Busy = Frozen("#F4D8A6");
    internal static readonly Brush Success = Frozen("#8FD694");
    internal static readonly Brush Warning = Frozen("#FFB641");
    internal static readonly Brush Error = Frozen("#FF8A80");
    internal static readonly Brush Muted = Frozen("#8A8A8A");
    private static readonly Brush PillNeutral = Frozen("#404040");
    private static readonly Brush PillBusy = Frozen("#7A5A1E");
    private static readonly Brush PillSuccess = Frozen("#2F6B36");
    private static readonly Brush PillWarning = Frozen("#7A5A1E");
    private static readonly Brush PillError = Frozen("#7A2828");

    // The confirm panel's three lines: what is kept, what stops, and what to close first.
    internal const string KeptText =
        "Keeps your mods, installed servers and components, models, voices, databases, settings, logs and Hugging Face sign-in.";
    internal const string StoppedText =
        "Stops the server and every other running WSL distribution, and asks for an administrator prompt. " +
        "The server stays stopped afterwards.";
    internal const string CloseFirstText =
        "Close WSL terminals, editors and \\\\wsl.localhost windows first.";

    private readonly TaskCompletionSource<bool> _confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> _wslClientsSeen = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _startedUtc;
    private DateTime? _finishedUtc;
    private bool _isConfirming;
    private bool _isRunning;
    private bool _isFinished;
    private string _statusText = "Ready";
    private Brush _statusBrush = PillNeutral;
    private string _diskSizeText = "Checking...";
    private string? _estimate;
    private bool _estimateDone;
    private string _activityText = string.Empty;
    private string _heartbeatText = string.Empty;
    private string _wslClientsText = string.Empty;
    private string _resultTitle = string.Empty;
    private string _resultText = string.Empty;
    private Brush _resultBrush = Success;

    internal CompactDistroProgress(string? diskPath, bool confirmed)
    {
        DiskPath = diskPath;
        CleanCaches = new CompactDistroStep("Delete installer caches");
        FreeSpace = new CompactDistroStep("Free unused space");
        StopWsl = new CompactDistroStep("Stop the server and WSL");
        Compact = new CompactDistroStep("Shrink the disk file (approve the admin prompt)");
        Steps = [CleanCaches, FreeSpace, StopWsl, Compact];
        if (confirmed) Start();
        else
        {
            IsConfirming = true;
            SetStatus("Waiting for you", PillNeutral);
        }
        RefreshDiskSize();
    }

    public ObservableCollection<CompactDistroStep> Steps { get; }
    public CompactDistroStep CleanCaches { get; }
    public CompactDistroStep FreeSpace { get; }
    public CompactDistroStep StopWsl { get; }
    public CompactDistroStep Compact { get; }
    public string? DiskPath { get; }
    public string Kept => KeptText;
    public string Stopped => StoppedText;
    public string CloseFirst => CloseFirstText;
    public string DiskPathText => DiskPath ?? "Not found";

    /// <summary>Completes with the player's answer in the confirm panel; true when the run was started without one.</summary>
    internal Task<bool> Confirmation => _confirmation.Task;

    public bool IsConfirming { get => _isConfirming; private set => SetProperty(ref _isConfirming, value); }
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value)) OnPropertyChanged(nameof(ShowsSteps));
        }
    }
    public bool IsFinished
    {
        get => _isFinished;
        private set
        {
            if (SetProperty(ref _isFinished, value)) OnPropertyChanged(nameof(ShowsSteps));
        }
    }
    public bool ShowsSteps => IsRunning || IsFinished;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public Brush StatusBrush { get => _statusBrush; private set => SetProperty(ref _statusBrush, value); }
    public string DiskSizeText
    {
        get => _diskSizeText;
        private set
        {
            if (SetProperty(ref _diskSizeText, value)) OnPropertyChanged(nameof(ReclaimSummary));
        }
    }

    /// <summary>The confirm panel's headline: the estimate once it is in, the disk size until then.</summary>
    public string ReclaimSummary => _estimateDone switch
    {
        false => $"The disk file is {DiskSizeText}. Checking how much can be freed...",
        true when _estimate is null => $"The disk file is {DiskSizeText}. How much is freed shows when it finishes.",
        _ => $"Frees about {_estimate} of the {DiskSizeText} disk file."
    };

    /// <summary>The startup offer's estimate, formatted, or null when it could not be read.</summary>
    internal void SetEstimate(string? size)
    {
        _estimate = size;
        _estimateDone = true;
        OnPropertyChanged(nameof(ReclaimSummary));
    }
    public string ActivityText
    {
        get => _activityText;
        private set
        {
            if (SetProperty(ref _activityText, value)) OnPropertyChanged(nameof(LiveText));
        }
    }
    public string HeartbeatText
    {
        get => _heartbeatText;
        private set
        {
            if (SetProperty(ref _heartbeatText, value)) OnPropertyChanged(nameof(LiveText));
        }
    }

    /// <summary>The one live line under the bar: the disk heartbeat while Windows compacts, else the latest output.</summary>
    public string LiveText => HeartbeatText.Length > 0 ? HeartbeatText : ActivityText;
    public string WslClientsText
    {
        get => _wslClientsText;
        private set
        {
            if (SetProperty(ref _wslClientsText, value)) OnPropertyChanged(nameof(HasWslClients));
        }
    }
    public bool HasWslClients => WslClientsText.Length > 0;
    public string ResultTitle { get => _resultTitle; private set => SetProperty(ref _resultTitle, value); }
    public string ResultText { get => _resultText; private set => SetProperty(ref _resultText, value); }
    public Brush ResultBrush { get => _resultBrush; private set => SetProperty(ref _resultBrush, value); }

    public string ElapsedText
    {
        get
        {
            if (_startedUtc is not { } started) return string.Empty;
            var elapsed = (_finishedUtc ?? DateTime.UtcNow) - started;
            var clock = elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"m\:ss");
            return IsFinished ? $"Took {clock}" : $"Running for {clock}";
        }
    }

    internal void Confirm()
    {
        Start();
        _confirmation.TrySetResult(true);
    }

    internal void Decline()
    {
        IsConfirming = false;
        _confirmation.TrySetResult(false);
    }

    private void Start()
    {
        IsConfirming = false;
        IsRunning = true;
        _startedUtc = DateTime.UtcNow;
        SetStatus("Running", PillBusy);
        _confirmation.TrySetResult(true);
    }

    /// <summary>Marks one step running; the steps before it are done.</summary>
    internal void Begin(CompactDistroStep step)
    {
        var index = Steps.IndexOf(step);
        for (var i = 0; i < Steps.Count; i++)
        {
            if (i < index && Steps[i].State is CompactStepState.Pending or CompactStepState.Running)
                Steps[i].State = CompactStepState.Done;
        }
        step.State = CompactStepState.Running;
        ActivityText = string.Empty;
        HeartbeatText = string.Empty;
    }

    /// <summary>The latest line the running step printed.</summary>
    internal void ReportActivity(string text)
    {
        if (!IsRunning) return;
        var line = text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();
        if (string.IsNullOrEmpty(line)) return;
        ActivityText = line.Length > 200 ? line[..200] + "..." : line;
    }

    /// <summary>Records which programs started wsl.exe, so a "kept starting again" failure can name them.</summary>
    internal void ReportWslClients(IEnumerable<string> programs)
    {
        var current = programs.ToList();
        if (IsConfirming)
        {
            WslClientsText = string.Join(Environment.NewLine, current);
            return;
        }
        foreach (var program in current) _wslClientsSeen.Add(program);
        if (_wslClientsSeen.Count > 0) WslClientsText = string.Join(Environment.NewLine, _wslClientsSeen);
    }

    internal IReadOnlyCollection<string> WslClientsSeen => _wslClientsSeen;

    /// <summary>
    /// The disk file's size and last write while Windows compacts it. DiskPart reports no progress, so a recent
    /// write is the only sign the step is still working.
    /// </summary>
    internal void RefreshHeartbeat()
    {
        if (Compact.State != CompactStepState.Running || DiskPath is null) return;
        try
        {
            var file = new FileInfo(DiskPath);
            if (!file.Exists) return;
            var quiet = DateTime.UtcNow - file.LastWriteTimeUtc;
            var written = quiet.TotalSeconds < 5 ? "being written now" : $"last written {FormatQuiet(quiet)} ago";
            HeartbeatText = $"Disk file {FormatBytes(file.Length)}, {written}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is locked or briefly unavailable while DiskPart has it; the next tick tries again.
        }
    }

    internal void RefreshDiskSize()
    {
        if (DiskPath is null)
        {
            DiskSizeText = "Not found";
            return;
        }
        try
        {
            var file = new FileInfo(DiskPath);
            DiskSizeText = file.Exists ? FormatBytes(file.Length) : "Not found";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiskSizeText = "Unknown";
        }
    }

    /// <summary>The run ended; the running step failed unless it succeeded, and later steps were skipped.</summary>
    internal void Finish(bool succeeded, bool warning, string title, string text)
    {
        foreach (var step in Steps)
        {
            if (step.State == CompactStepState.Running)
                step.State = succeeded ? CompactStepState.Done : CompactStepState.Failed;
            else if (step.State == CompactStepState.Pending)
                step.State = succeeded ? CompactStepState.Done : CompactStepState.Skipped;
        }
        _finishedUtc = DateTime.UtcNow;
        IsRunning = false;
        IsFinished = true;
        IsConfirming = false;
        HeartbeatText = string.Empty;
        RefreshDiskSize();
        ResultTitle = title;
        ResultText = text;
        if (succeeded)
        {
            ResultBrush = Success;
            SetStatus("Finished", PillSuccess);
        }
        else if (warning)
        {
            ResultBrush = Warning;
            SetStatus("Stopped", PillWarning);
        }
        else
        {
            ResultBrush = Error;
            SetStatus("Failed", PillError);
        }
        _confirmation.TrySetResult(true);
    }

    private void SetStatus(string text, Brush brush)
    {
        StatusText = text;
        StatusBrush = brush;
    }

    private static string FormatQuiet(TimeSpan quiet) =>
        quiet.TotalMinutes >= 1 ? $"{(int)quiet.TotalMinutes} min {quiet.Seconds} s" : $"{(int)quiet.TotalSeconds} s";

    private static string FormatBytes(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    private static Brush Frozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
