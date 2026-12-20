using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

/// <summary>One choice in the component window's setup: a run mode, a model or a data option.</summary>
internal sealed class ComponentJobOption(string id, string title, string detail, bool recommended) : ObservableObject
{
    private bool _isSelected;

    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public bool HasDetail => Detail.Length > 0;
    public bool Recommended { get; } = recommended;

    // The themed ComboBox template shows the selected item's text, which is ToString, not DisplayMemberPath.
    public override string ToString() => Title;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

/// <summary>A button in the configure window that acts at once, such as Start, Stop or Run doctor.</summary>
internal sealed class ComponentJobAction(string title, Func<Task> run) : ObservableObject
{
    private bool _isBusy;

    public string Title { get; } = title;
    internal Func<Task> Run { get; } = run;
    public bool IsBusy { get => _isBusy; set => SetProperty(ref _isBusy, value); }
}

/// <summary>
/// Everything a component install or uninstall window shows: the setup choices, the steps, live output and the result.
/// It outlives the window, so a hidden window reopens where the job is. Update it on the UI thread only.
/// </summary>
internal sealed class ComponentJobProgress : ObservableObject
{
    // The details box keeps the newest lines only; the full log stays in the distro.
    private const int MaxLogLines = 400;
    private static readonly Brush PillNeutral = Frozen("#404040");
    private static readonly Brush PillBusy = Frozen("#7A5A1E");
    private static readonly Brush PillSuccess = Frozen("#2F6B36");
    private static readonly Brush PillError = Frozen("#7A2828");

    private readonly TaskCompletionSource<bool> _confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<(CompactDistroStep Step, string[] Triggers)> _triggers = [];
    private readonly Queue<string> _logLines = new();
    // The installer's last lines, kept for the result when it fails without Core's ERROR line.
    private readonly Queue<string> _installerTail = new();
    private bool _installerFailed;
    private DateTime? _startedUtc;
    private DateTime? _finishedUtc;
    private bool _isSetup = true;
    private bool _isRunning;
    private bool _isFinished;
    private bool _stopRequested;
    private bool _canStop = true;
    private string _statusText = "Ready";
    private Brush _statusBrush = PillNeutral;
    private string _setupError = string.Empty;
    private string _liveText = string.Empty;
    private string _logText = string.Empty;
    private string _resultTitle = string.Empty;
    private string _resultText = string.Empty;
    private Brush _resultBrush = CompactDistroProgress.Success;
    private string _newToken = string.Empty;
    private bool _startWithDistro = true;
    private ComponentJobOption? _selectedChoice;
    private string _actionMessage = string.Empty;

    internal ComponentJobProgress(string componentTitle, string windowTitle, string summary, string startButtonText)
    {
        ComponentTitle = componentTitle;
        WindowTitle = windowTitle;
        Summary = summary;
        StartButtonText = startButtonText;
    }

    public string ComponentTitle { get; }
    public string WindowTitle { get; }
    public string Summary { get; }
    public string StartButtonText { get; }

    public string OptionsLabel { get; private set; } = string.Empty;
    public ObservableCollection<ComponentJobOption> Options { get; } = [];
    public bool HasOptions => Options.Count > 0;
    public string Notice { get; private set; } = string.Empty;
    public bool HasNotice => Notice.Length > 0;

    /// <summary>True when no Hugging Face token is saved and this component downloads a gated model.</summary>
    public bool NeedsToken { get; private set; }
    public string NewToken { get => _newToken; set => SetProperty(ref _newToken, value); }
    public bool ShowsStartOption { get; private set; }
    public string StartOptionText { get; private set; } = "Start with DwemerDistro";
    public string ChoiceLabel { get; private set; } = string.Empty;
    public ObservableCollection<ComponentJobOption> Choices { get; } = [];
    public bool HasChoices => Choices.Count > 0;
    public ComponentJobOption? SelectedChoice { get => _selectedChoice; set => SetProperty(ref _selectedChoice, value); }
    public ObservableCollection<ComponentJobAction> Actions { get; } = [];
    public bool HasActions => Actions.Count > 0;
    public string ActionMessage
    {
        get => _actionMessage;
        internal set
        {
            if (SetProperty(ref _actionMessage, value)) OnPropertyChanged(nameof(HasActionMessage));
        }
    }
    public bool HasActionMessage => ActionMessage.Length > 0;
    public bool ShowsDetails => ShowsSteps || LogText.Length > 0;
    public bool StartWithDistro { get => _startWithDistro; set => SetProperty(ref _startWithDistro, value); }
    public string SetupError
    {
        get => _setupError;
        private set
        {
            if (SetProperty(ref _setupError, value)) OnPropertyChanged(nameof(HasSetupError));
        }
    }
    public bool HasSetupError => SetupError.Length > 0;

    /// <summary>Shows a link that runs the old terminal installer instead, for support and debugging.</summary>
    public bool OffersTerminal { get; private set; }
    internal bool TerminalChosen { get; private set; }

    public ObservableCollection<CompactDistroStep> Steps { get; } = [];
    public bool IsSetup
    {
        get => _isSetup;
        private set
        {
            if (SetProperty(ref _isSetup, value)) OnPropertyChanged(nameof(ShowsTerminalLink));
        }
    }

    /// <summary>The Advanced terminal link belongs to setup only; it means nothing once the job has started.</summary>
    public bool ShowsTerminalLink => OffersTerminal && IsSetup;
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!SetProperty(ref _isRunning, value)) return;
            OnPropertyChanged(nameof(ShowsSteps));
            OnPropertyChanged(nameof(ShowsDetails));
            OnPropertyChanged(nameof(ShowsStop));
        }
    }
    public bool IsFinished
    {
        get => _isFinished;
        private set
        {
            if (!SetProperty(ref _isFinished, value)) return;
            OnPropertyChanged(nameof(ShowsSteps));
            OnPropertyChanged(nameof(ShowsDetails));
        }
    }
    public bool ShowsSteps => IsRunning || IsFinished;
    public bool StopRequested { get => _stopRequested; private set => SetProperty(ref _stopRequested, value); }

    /// <summary>Stop shows while a job runs, except for one that must not be interrupted, such as an uninstall.</summary>
    public bool ShowsStop => IsRunning && _canStop;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public Brush StatusBrush { get => _statusBrush; private set => SetProperty(ref _statusBrush, value); }
    public string LiveText { get => _liveText; private set => SetProperty(ref _liveText, value); }
    public string LogText
    {
        get => _logText;
        private set
        {
            if (SetProperty(ref _logText, value)) OnPropertyChanged(nameof(ShowsDetails));
        }
    }
    public string ResultTitle { get => _resultTitle; private set => SetProperty(ref _resultTitle, value); }
    public string ResultText { get => _resultText; private set => SetProperty(ref _resultText, value); }
    public Brush ResultBrush { get => _resultBrush; private set => SetProperty(ref _resultBrush, value); }

    /// <summary>Cancelled by Stop; the job's process group in the distro is stopped with it.</summary>
    internal CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Completes true when the player starts the job, false when they cancel or close the window.</summary>
    internal Task<bool> Confirmation => _confirmation.Task;

    internal string? SelectedOptionId => Options.FirstOrDefault(option => option.IsSelected)?.Id;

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

    internal void SetOptions(string label, IEnumerable<ComponentJobOption> options, string? selectedId)
    {
        OptionsLabel = label;
        foreach (var option in options) Options.Add(option);
        var selected = Options.FirstOrDefault(option => option.Id == selectedId) ?? Options.FirstOrDefault();
        if (selected is not null) selected.IsSelected = true;
        OnPropertyChanged(nameof(OptionsLabel));
        OnPropertyChanged(nameof(HasOptions));
    }

    internal void SetNotice(string notice)
    {
        Notice = notice;
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    // The base application and existing models need no Hugging Face credentials.
    internal void RequireTokenFor(ComponentJobOption model)
    {
        NeedsToken = model.IsSelected;
        model.PropertyChanged += (_, _) =>
        {
            NeedsToken = model.IsSelected;
            OnPropertyChanged(nameof(NeedsToken));
        };
    }

    internal void RequireToken()
    {
        NeedsToken = true;
        OnPropertyChanged(nameof(NeedsToken));
    }

    internal void OfferStartOption(bool startWithDistro, string? text = null)
    {
        ShowsStartOption = true;
        if (text is not null) StartOptionText = text;
        StartWithDistro = startWithDistro;
        OnPropertyChanged(nameof(ShowsStartOption));
    }

    internal void HideStop() => _canStop = false;

    internal void SetChoices(string label, IEnumerable<ComponentJobOption> choices, string? selectedId)
    {
        ChoiceLabel = label;
        foreach (var choice in choices) Choices.Add(choice);
        SelectedChoice = Choices.FirstOrDefault(choice => choice.Id == selectedId) ?? Choices.FirstOrDefault();
        OnPropertyChanged(nameof(ChoiceLabel));
        OnPropertyChanged(nameof(HasChoices));
    }

    internal void AddAction(string title, Func<Task> run)
    {
        Actions.Add(new ComponentJobAction(title, run));
        OnPropertyChanged(nameof(HasActions));
    }

    internal void OfferTerminal()
    {
        OffersTerminal = true;
        OnPropertyChanged(nameof(OffersTerminal));
        OnPropertyChanged(nameof(ShowsTerminalLink));
    }

    /// <summary>Adds a step; it begins when an output line contains one of its triggers.</summary>
    internal CompactDistroStep AddStep(string title, params string[] triggers)
    {
        var step = new CompactDistroStep(title);
        Steps.Add(step);
        _triggers.Add((step, triggers));
        return step;
    }

    internal void Confirm()
    {
        if (NeedsToken && NewToken.Trim().Length == 0)
        {
            SetupError = "Enter a Hugging Face token to download the model.";
            return;
        }
        SetupError = string.Empty;
        Start();
        _confirmation.TrySetResult(true);
    }

    internal void ChooseTerminal()
    {
        TerminalChosen = true;
        Decline();
    }

    internal void Decline()
    {
        IsSetup = false;
        _confirmation.TrySetResult(false);
    }

    internal void RequestStop()
    {
        if (!IsRunning || StopRequested) return;
        StopRequested = true;
        SetStatus("Stopping", PillBusy);
        Cancellation.Cancel();
    }

    private void Start()
    {
        IsSetup = false;
        IsRunning = true;
        _startedUtc = DateTime.UtcNow;
        SetStatus("Running", PillBusy);
        if (Steps.Count > 0) Begin(Steps[0]);
    }

    /// <summary>Marks one step running; the steps before it are done.</summary>
    internal void Begin(CompactDistroStep step)
    {
        var index = Steps.IndexOf(step);
        if (index < 0 || step.State != CompactStepState.Pending) return;
        for (var i = 0; i < index; i++)
        {
            if (Steps[i].State is CompactStepState.Pending or CompactStepState.Running) Steps[i].State = CompactStepState.Done;
        }
        step.State = CompactStepState.Running;
    }

    /// <summary>One output line: it may begin a step, then becomes the live line and part of the details.</summary>
    internal void ReportLine(string text)
    {
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = MainWindowViewModel.RemoveAnsiEscapeSequences(raw);
            if (line.Length == 0) continue;
            if (line == InstallerFailedMarker)
            {
                FailInstallerStep();
                continue;
            }
            if (!_installerFailed)
            {
                foreach (var (step, triggers) in _triggers)
                {
                    if (triggers.Any(trigger => line.Contains(trigger, StringComparison.Ordinal))) Begin(step);
                }
            }
            if (line.StartsWith("=====MARKER:", StringComparison.Ordinal)) continue;
            if (!_installerFailed)
            {
                _installerTail.Enqueue(line);
                while (_installerTail.Count > 2) _installerTail.Dequeue();
            }
            _logLines.Enqueue(line);
            while (_logLines.Count > MaxLogLines) _logLines.Dequeue();
            if (IsRunning) LiveText = line.Length > 200 ? line[..200] + "..." : line;
        }
        var builder = new StringBuilder();
        foreach (var line in _logLines) builder.AppendLine(line);
        LogText = builder.ToString();
    }

    internal const string InstallerFailedMarker = "=====MARKER:INSTALLER:FAILED=====";

    /// <summary>What the installer printed last before it failed; empty unless it failed.</summary>
    internal string InstallerFailureText => _installerFailed ? string.Join(" ", _installerTail) : string.Empty;

    /// <summary>
    /// The installer failed: its running step fails and the later ones are skipped, so verify and cleanup, which the
    /// wrapper still runs, do not show as the step that went wrong.
    /// </summary>
    private void FailInstallerStep()
    {
        _installerFailed = true;
        foreach (var step in Steps)
        {
            if (step.State == CompactStepState.Running) step.State = CompactStepState.Failed;
            else if (step.State == CompactStepState.Pending) step.State = CompactStepState.Skipped;
        }
    }

    /// <summary>The job ended: the running step failed unless it succeeded, and later steps were skipped.</summary>
    internal void Finish(bool succeeded, string title, string text)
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
        LiveText = string.Empty;
        ResultTitle = title;
        ResultText = text;
        ResultBrush = succeeded ? CompactDistroProgress.Success : CompactDistroProgress.Error;
        SetStatus(succeeded ? "Finished" : StopRequested ? "Stopped" : "Failed", succeeded ? PillSuccess : PillError);
        _confirmation.TrySetResult(false);
    }

    private void SetStatus(string text, Brush brush)
    {
        StatusText = text;
        StatusBrush = brush;
    }

    private static Brush Frozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
