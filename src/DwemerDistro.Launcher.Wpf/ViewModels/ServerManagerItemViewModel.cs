using System.Collections.ObjectModel;
using DwemerDistro.Launcher.Wpf.Models;
using DwemerDistro.Launcher.Wpf.Services;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

/// <summary>
/// One optional application server as the Mods page sees it. Three of these live for the lifetime
/// of the window - they hold only scalars plus the two-item branch list, so keeping them resident
/// costs nothing and needs no extra views or subscriptions.
///
/// The Mods page shows one of three mutually exclusive control sets, driven by
/// <see cref="ShowNotInstalledActions"/>, <see cref="ShowInstalledActions"/> and
/// <see cref="ShowRepairActions"/>. Status text is one fixed-height line whose colour carries the
/// state, so a busy or failed operation never changes a button's size.
/// </summary>
public sealed class ServerManagerItemViewModel : ObservableObject
{
    internal const string NotInstalledColor = "#C8C8C8";
    internal const string CheckingColor = "White";
    internal const string NeedsRepairColor = "#FF9F40";
    internal const string BusyColor = "#F4D8A6";
    internal const string ErrorColor = "#FF8A80";

    private readonly Func<ServerManagerItemViewModel, Task> _install;
    private readonly Func<ServerManagerItemViewModel, Task> _update;
    private readonly Func<ServerManagerItemViewModel, Task> _repair;
    private readonly Func<ServerManagerItemViewModel, Task> _uninstall;
    private readonly Func<ServerManagerItemViewModel, ServerBranchChannel, Task>? _switchRelease;

    private ServerInstallState _state = ServerInstallState.Unknown;
    private ServerRepositoryState _repositoryState = ServerRepositoryState.Unknown;
    private bool? _databasePresent;
    private string? _root;
    private string? _database;
    private string? _branch;
    private string? _productionBranch;
    private string? _developmentBranch;
    private string? _version;
    private int? _port;
    private string _versionStatusText = "Checking...";
    private string _versionStatusColor = CheckingColor;
    private bool _isVersionUpdateAvailable;
    private string _selectedBranch = "Main";
    private bool _hasExplicitBranchSelection;
    private bool _isBusy;
    private bool _isConflictingOperationRunning;
    private string? _busyText;
    private string? _errorText;

    public ServerManagerItemViewModel(
        ServerProduct product,
        string gameKey,
        Func<ServerManagerItemViewModel, Task> install,
        Func<ServerManagerItemViewModel, Task> update,
        Func<ServerManagerItemViewModel, Task> repair,
        Func<ServerManagerItemViewModel, Task> uninstall,
        Func<ServerManagerItemViewModel, ServerBranchChannel, Task>? switchRelease = null,
        Action<ServerManagerItemViewModel>? showChangelog = null)
    {
        Product = product;
        GameKey = gameKey;
        DisplayName = ServerManagementService.GetDisplayName(product);
        PurgeToken = ServerManagementService.GetPurgeToken(product);
        RailProductName = BuildRailProductName(product);
        UpdateActionName = BuildUpdateActionName(product);
        Branches = new ObservableCollection<string>(product switch
        {
            // Reign's production branch is "reign" (shown as Main); Dev is its beta.
            ServerProduct.Reign => new[] { "Reign", "Dev" },
            // LORKHAN and the new CHIM ship only their beta, so Dev ("Beta") is their one release.
            ServerProduct.Lorkhan or ServerProduct.Chim => new[] { "Dev" },
            _ => new[] { "Main", "Dev" }
        });
        _selectedBranch = Branches[0];
        _install = install;
        _update = update;
        _repair = repair;
        _uninstall = uninstall;
        _switchRelease = switchRelease;

        InstallCommand = new AsyncRelayCommand(() => _install(this), () => CanInstall);
        UpdateCommand = new AsyncRelayCommand(() => _update(this), () => CanUpdateInstalledRelease);
        RepairCommand = new AsyncRelayCommand(() => _repair(this), () => CanRepair);
        UninstallCommand = new AsyncRelayCommand(() => _uninstall(this), () => CanUninstall);
        ChangelogCommand = new RelayCommand(() => showChangelog?.Invoke(this));

        // Only Main/Beta products get release switch buttons; Reign uses its branch list and Dev-only Lorkhan and CHIM get none.
        ReleaseOptions = HasReleaseSwitch
            ? [new ReleaseOptionViewModel(this, ServerBranchChannel.Main), new ReleaseOptionViewModel(this, ServerBranchChannel.Dev)]
            : [];
    }

    public ServerProduct Product { get; }

    /// <summary>Rail key ("CHIM", "STOBE", "DIALECTIC") this product backs.</summary>
    public string GameKey { get; }

    public string DisplayName { get; }

    /// <summary>
    /// Rail-facing name ("CHIM", "STOBE", "Dialectic"). The uninstall confirmation uses it so the
    /// dialog names the product with the same word the rail shows.
    /// </summary>
    public string RailProductName { get; }

    public string PurgeToken { get; }

    /// <summary>
    /// Label for the single-product update action ("Update CHIM"). It names the rail product the
    /// mod page is showing rather than the server binary, so it never reads as a second copy of the
    /// system-first mod update.
    /// </summary>
    public string UpdateActionName { get; }

    public ObservableCollection<string> Branches { get; }

    /// <summary>True for products with a Main and a Beta release (CHIM, STOBE, DIALECTIC).</summary>
    /// <remarks>Reign picks its release from its own branch list instead of the switch buttons.</remarks>
    public bool HasReleaseSwitch => Branches.Count > 1 && Product is not ServerProduct.Reign;

    /// <summary>
    /// The installed Update row's release buttons. Each one only asks to switch; nothing changes
    /// until the user confirms, and a status refresh never activates one.
    /// </summary>
    public IReadOnlyList<ReleaseOptionViewModel> ReleaseOptions { get; }

    /// <summary>
    /// The release the manager reports as checked out, or null for a custom or unreported branch or
    /// a product that is not installed. Only status sets this, never a user choice.
    /// </summary>
    public ServerBranchChannel? InstalledChannel =>
        HasReleaseSwitch && _state == ServerInstallState.Installed
            ? MapInstalledBranchToChannel(_branch, _productionBranch, _developmentBranch) switch
            {
                ServerBranchChannel.Main => ServerBranchChannel.Main,
                ServerBranchChannel.Dev => ServerBranchChannel.Dev,
                _ => null
            }
            : null;

    /// <summary>"Main", "Beta", "custom branch 'x'" or "an unknown release", for copy and logs.</summary>
    public string InstalledReleaseText
    {
        get
        {
            if (InstalledChannel is { } channel)
            {
                return ToReleaseName(channel);
            }

            return _state == ServerInstallState.Installed && !string.IsNullOrWhiteSpace(_branch)
                ? $"custom branch '{_branch!.Trim()}'"
                : "an unknown release";
        }
    }

    /// <summary>Release row label. It names a custom or unknown branch, because then no button is current.</summary>
    public string ReleaseRowLabel =>
        !HasReleaseSwitch || InstalledChannel is not null || _state != ServerInstallState.Installed
            ? "Release"
            : string.IsNullOrWhiteSpace(_branch) ? "Release: unknown" : $"Release: {_branch!.Trim()}";

    public string ReleaseGroupHelpText =>
        $"Installed: {InstalledReleaseText}. Choosing a release switches {RailProductName} after you confirm.";

    /// <summary>The channel the Update action keeps: the installed release, never a guessed default.</summary>
    public ServerBranchChannel? UpdateTargetChannel => HasReleaseSwitch ? InstalledChannel : SelectedBranchChannel;

    internal static string ToReleaseName(ServerBranchChannel channel) =>
        ServerManagementService.ToBranchDisplayName(ServerManagementService.ToBranchChoice(channel));

    internal Task RequestReleaseSwitchAsync(ServerBranchChannel target) =>
        _switchRelease is null ? Task.CompletedTask : _switchRelease(this, target);

    public AsyncRelayCommand InstallCommand { get; }

    /// <summary>Updates the shared system first, then this product on its selected branch.</summary>
    public AsyncRelayCommand UpdateCommand { get; }

    public AsyncRelayCommand RepairCommand { get; }

    public AsyncRelayCommand UninstallCommand { get; }

    /// <summary>Opens the changelog of the release Update keeps: the newest beta on Dev, otherwise the newest release.</summary>
    public RelayCommand ChangelogCommand { get; }

    public ServerInstallState State => _state;

    public ServerRepositoryState RepositoryState => _repositoryState;

    public string? Root => _root;

    public string? Database => _database;

    public int? Port => _port;

    public bool? DatabasePresent => _databasePresent;

    public string? InstalledBranch => _branch;

    public string? InstalledVersion => _version;

    public bool IsStatusKnown => _state != ServerInstallState.Unknown;

    public bool IsInstalled => _state == ServerInstallState.Installed;

    public bool IsNotInstalled => _state == ServerInstallState.NotInstalled;

    public bool NeedsRepair => _state == ServerInstallState.NeedsRepair;

    /// <summary>Install branch picker plus the Install Server action.</summary>
    public bool ShowNotInstalledActions => _state == ServerInstallState.NotInstalled;

    /// <summary>Branch picker, webpage, rollback and Uninstall Server.</summary>
    public bool ShowInstalledActions => _state == ServerInstallState.Installed;

    /// <summary>Repair Installation plus Uninstall Server.</summary>
    public bool ShowRepairActions => _state == ServerInstallState.NeedsRepair;

    public bool CanInstall => _state == ServerInstallState.NotInstalled && !_isBusy && !_isConflictingOperationRunning;

    public bool CanRepair => _state == ServerInstallState.NeedsRepair && !_isBusy && !_isConflictingOperationRunning;

    /// <summary>
    /// The single-product update needs a confirmed install - the manager never installs a missing or
    /// broken product - and must stay out of reach while a system update or another product's
    /// operation is already driving the manager. Nothing else gates it.
    /// </summary>
    public bool CanUpdate =>
        _state == ServerInstallState.Installed
        && !_isBusy
        && !_isConflictingOperationRunning;

    /// <summary>
    /// Update keeps the installed release, so it needs that release to be Main or Beta. A custom or
    /// unreported branch is left for an explicit release switch instead of being moved to Main.
    /// </summary>
    public bool CanUpdateInstalledRelease => CanUpdate && UpdateTargetChannel is not null;

    /// <summary>
    /// True only when the last version check compared the installed version against the selected
    /// branch and found the branch ahead. It is never inferred from the status colour, because the
    /// same yellow also covers an unknown or missing version. Every other state - checking,
    /// current, unknown, missing, needs repair, busy, failed - leaves this false, so the update
    /// button keeps its per-mod brand colour and green stays a confirmed signal.
    /// </summary>
    public bool IsUpdateAvailable =>
        _isVersionUpdateAvailable
        && CanUpdateInstalledRelease
        && string.IsNullOrWhiteSpace(_errorText);

    /// <summary>A product with anything on disk can be purged; a clean absence cannot.</summary>
    public bool CanUninstall =>
        (_state == ServerInstallState.Installed || _state == ServerInstallState.NeedsRepair)
        && !_isBusy && !_isConflictingOperationRunning;

    /// <summary>Webpage and rollback are only meaningful for a real install.</summary>
    public bool CanUseInstalledFeatures => _state == ServerInstallState.Installed && !_isBusy && !_isConflictingOperationRunning;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseDerivedState();
            }
        }
    }

    /// <summary>
    /// Set by the window while a server, component or system operation is in flight. Lifecycle
    /// actions must not compete with the system stage or another mod's database changes.
    /// </summary>
    public bool IsConflictingOperationRunning
    {
        get => _isConflictingOperationRunning;
        set
        {
            if (SetProperty(ref _isConflictingOperationRunning, value))
            {
                RaiseDerivedState();
            }
        }
    }

    public string SelectedBranch
    {
        get => _selectedBranch;
        set
        {
            // LORKHAN and CHIM are Dev-only; Reign accepts only its listed branches and otherwise falls back to Main.
            var branch = value;
            if (Product is ServerProduct.Lorkhan or ServerProduct.Chim || (Product is ServerProduct.Reign && !Branches.Contains(value)))
            {
                branch = Branches[0];
            }

            if (SetProperty(ref _selectedBranch, branch))
            {
                _hasExplicitBranchSelection = true;
                OnPropertyChanged(nameof(UpdateActionHelpText));
            }
        }
    }

    public ServerBranchChannel SelectedBranchChannel =>
        ServerManagementService.ParseBranchChannel(_selectedBranch);

    /// <summary>
    /// The single status line. Busy and error states take priority, then the manager state, then the
    /// existing green/yellow version semantics for an installed product.
    /// </summary>
    public string StatusText
    {
        get
        {
            if (_isBusy && !string.IsNullOrWhiteSpace(_busyText))
            {
                return _busyText!;
            }

            if (!string.IsNullOrWhiteSpace(_errorText))
            {
                return _errorText!;
            }

            return _state switch
            {
                ServerInstallState.NotInstalled => "Not installed",
                ServerInstallState.NeedsRepair => "Needs repair",
                ServerInstallState.Installed => _versionStatusText,
                _ => _versionStatusText
            };
        }
    }

    public string StatusColor
    {
        get
        {
            if (_isBusy && !string.IsNullOrWhiteSpace(_busyText))
            {
                return BusyColor;
            }

            if (!string.IsNullOrWhiteSpace(_errorText))
            {
                return ErrorColor;
            }

            return _state switch
            {
                ServerInstallState.NotInstalled => NotInstalledColor,
                ServerInstallState.NeedsRepair => NeedsRepairColor,
                ServerInstallState.Installed => _versionStatusColor,
                _ => CheckingColor
            };
        }
    }

    /// <summary>Root, database and port for the uninstall dialog and the status tooltip.</summary>
    public string LocationSummary
    {
        get
        {
            var parts = new List<string>
            {
                $"Files: {_root ?? "unknown"}",
                $"Database: {_database ?? "unknown"}" + (_databasePresent == false ? " (missing)" : string.Empty)
            };

            if (_port is not null)
            {
                parts.Add($"Port: {_port}");
            }

            return string.Join(" | ", parts);
        }
    }

    public string AccessibleStatusHelpText =>
        $"{DisplayName}: {StatusText}. {LocationSummary}";

    /// <summary>
    /// Says what the single-product update will do and, when it is unavailable, why - so a screen
    /// reader landing on the disabled button hears a reason instead of only "dimmed".
    /// </summary>
    public string UpdateActionHelpText
    {
        get
        {
            if (_isBusy)
            {
                return $"{UpdateActionName} is unavailable while {DisplayName} is busy.";
            }

            if (_isConflictingOperationRunning)
            {
                return $"{UpdateActionName} is unavailable while another server, component, or system operation is running.";
            }

            if (_state != ServerInstallState.Installed)
            {
                return $"{UpdateActionName} is unavailable until {RailProductName} is installed.";
            }

            if (UpdateTargetChannel is not { } target)
            {
                return $"{UpdateActionName} is unavailable because {RailProductName} is on {InstalledReleaseText}. " +
                       "Choose Main or Beta to switch releases.";
            }

            var release = ToReleaseName(target);
            var lead = IsUpdateAvailable
                ? $"Update Available for {RailProductName} on the installed {release} release. "
                : string.Empty;

            return lead +
                   $"Update DwemerDistro and shared components first, then {DisplayName} on the installed {release} release. " +
                   "Other mods are left unchanged.";
        }
    }

    /// <summary>Rail-facing label for the per-product update action.</summary>
    internal static string BuildUpdateActionName(ServerProduct product)
    {
        return $"Update {BuildRailProductName(product)}";
    }

    /// <summary>The name the rail uses for this product.</summary>
    internal static string BuildRailProductName(ServerProduct product)
    {
        return product switch
        {
            ServerProduct.Herika => "CHIM (Legacy)",
            ServerProduct.Stobe => "STOBE",
            ServerProduct.Dialectic => "Dialectic",
            ServerProduct.Reign => "Reign",
            ServerProduct.Lorkhan => "LORKHAN",
            ServerProduct.Chim => "CHIM (4)",
            _ => throw new ArgumentOutOfRangeException(nameof(product), product, "Unknown server product.")
        };
    }

    /// <summary>Applies a fresh status entry. A null entry means the probe did not list the product.</summary>
    public void ApplyStatus(ServerStatus? status)
    {
        _state = status?.State ?? ServerInstallState.Unknown;
        _repositoryState = status?.RepositoryState ?? ServerRepositoryState.Unknown;
        _databasePresent = status?.DatabasePresent;
        _root = status?.Root;
        _database = status?.Database;
        _branch = status?.Branch;
        _productionBranch = status?.ProductionBranch;
        _developmentBranch = status?.DevelopmentBranch;
        _version = status?.Version;
        _port = status?.Port;
        _errorText = null;
        if (Product is ServerProduct.Reign or ServerProduct.Lorkhan or ServerProduct.Chim)
        {
            _versionStatusText = status?.Version ?? "Version unavailable";
            _versionStatusColor = string.IsNullOrWhiteSpace(status?.Version) ? "Yellow" : "LimeGreen";
            _isVersionUpdateAvailable = false;
        }

        // Follow the installed branch until the user stages a different update target.
        if (Product is not (ServerProduct.Lorkhan or ServerProduct.Chim) && !_hasExplicitBranchSelection && status?.Branch is not null)
        {
            var channel = MapBranchToChannel(status.Branch, status.ProductionBranch, status.DevelopmentBranch);
            // A Reign checkout on a branch it does not list (such as main) keeps the current choice.
            if (channel is not null
                && (Product is not ServerProduct.Reign || Branches.Contains(ServerManagementService.ToBranchChoice(channel.Value))))
            {
                if (SetProperty(ref _selectedBranch, ServerManagementService.ToBranchChoice(channel.Value), nameof(SelectedBranch)))
                {
                    OnPropertyChanged(nameof(UpdateActionHelpText));
                }
            }
        }

        RaiseDerivedState();
    }

    /// <summary>Records a status-probe failure without discarding what the UI already showed.</summary>
    public void ApplyStatusError(string error)
    {
        _errorText = error;
        RaiseDerivedState();
    }

    /// <summary>
    /// Feeds the existing per-product version check into the installed status line.
    /// <paramref name="updateAvailable"/> is the version comparison's own answer, passed in rather
    /// than read back out of <paramref name="color"/>.
    /// </summary>
    public void ApplyVersionStatus(string text, string color, bool updateAvailable)
    {
        _versionStatusText = text;
        _versionStatusColor = color;
        _isVersionUpdateAvailable = updateAvailable;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusColor));
        OnPropertyChanged(nameof(AccessibleStatusHelpText));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(UpdateActionHelpText));
    }

    public void BeginOperation(string busyText)
    {
        _busyText = busyText;
        _errorText = null;
        IsBusy = true;
    }

    public void UpdateOperationText(string busyText)
    {
        _busyText = busyText;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(AccessibleStatusHelpText));
    }

    public void EndOperation(string? error = null)
    {
        _busyText = null;
        _errorText = error;

        var wasBusy = _isBusy;
        _isBusy = false;
        if (wasBusy)
        {
            OnPropertyChanged(nameof(IsBusy));
        }

        // Setting or clearing the error moves the status line and the confirmed-update signal even
        // when nothing was in flight, so the derived state is republished either way.
        RaiseDerivedState();
    }

    /// <summary>
    /// Strict mapping for the installed release (current button and switch verification). When the
    /// manager reports either branch name, only an exact match counts, so a legacy alias such as
    /// "unstable" or a stale "main" never verifies against conflicting authoritative metadata.
    /// Without any reported name it falls back to the legacy aliases.
    /// </summary>
    internal static ServerBranchChannel? MapInstalledBranchToChannel(
        string? branch,
        string? productionBranch,
        string? developmentBranch)
    {
        if (string.IsNullOrWhiteSpace(productionBranch) && string.IsNullOrWhiteSpace(developmentBranch))
        {
            return MapBranchToChannel(branch, null, null);
        }

        var normalized = branch?.Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(productionBranch) &&
            string.Equals(normalized, productionBranch.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(productionBranch.Trim(), "reign", StringComparison.OrdinalIgnoreCase)
                ? ServerBranchChannel.Reign : ServerBranchChannel.Main;
        }

        return !string.IsNullOrWhiteSpace(developmentBranch) &&
               string.Equals(normalized, developmentBranch.Trim(), StringComparison.OrdinalIgnoreCase)
            ? ServerBranchChannel.Dev
            : null;
    }

    /// <summary>
    /// Chooses the visible branch entry from the checked-out branch, preferring the exact
    /// production/development names the manager reported for this product.
    /// </summary>
    internal static ServerBranchChannel? MapBranchToChannel(
        string? branch,
        string? productionBranch,
        string? developmentBranch)
    {
        var normalized = branch?.Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(productionBranch) &&
            string.Equals(normalized, productionBranch.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(productionBranch, "reign", StringComparison.OrdinalIgnoreCase)
                ? ServerBranchChannel.Reign : ServerBranchChannel.Main;
        }

        if (!string.IsNullOrWhiteSpace(developmentBranch) &&
            string.Equals(normalized, developmentBranch.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return ServerBranchChannel.Dev;
        }

        return normalized.ToLowerInvariant() switch
        {
            "main" or "master" or "aiagent" or "stobe" or "dialectic" => ServerBranchChannel.Main,
            "dev" => ServerBranchChannel.Dev,
            "reign" => ServerBranchChannel.Reign,
            "unstable" => ServerBranchChannel.Dev,
            _ => null
        };
    }

    private void RaiseDerivedState()
    {
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(RepositoryState));
        OnPropertyChanged(nameof(Root));
        OnPropertyChanged(nameof(Database));
        OnPropertyChanged(nameof(Port));
        OnPropertyChanged(nameof(DatabasePresent));
        OnPropertyChanged(nameof(InstalledBranch));
        OnPropertyChanged(nameof(InstalledVersion));
        OnPropertyChanged(nameof(IsStatusKnown));
        OnPropertyChanged(nameof(IsInstalled));
        OnPropertyChanged(nameof(IsNotInstalled));
        OnPropertyChanged(nameof(NeedsRepair));
        OnPropertyChanged(nameof(ShowNotInstalledActions));
        OnPropertyChanged(nameof(ShowInstalledActions));
        OnPropertyChanged(nameof(ShowRepairActions));
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanRepair));
        OnPropertyChanged(nameof(CanUpdate));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(CanUninstall));
        OnPropertyChanged(nameof(CanUseInstalledFeatures));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusColor));
        OnPropertyChanged(nameof(LocationSummary));
        OnPropertyChanged(nameof(AccessibleStatusHelpText));
        OnPropertyChanged(nameof(UpdateActionHelpText));
        OnPropertyChanged(nameof(CanUpdateInstalledRelease));
        OnPropertyChanged(nameof(InstalledChannel));
        OnPropertyChanged(nameof(InstalledReleaseText));
        OnPropertyChanged(nameof(ReleaseRowLabel));
        OnPropertyChanged(nameof(ReleaseGroupHelpText));
        foreach (var option in ReleaseOptions)
        {
            option.Refresh();
        }

        InstallCommand.RaiseCanExecuteChanged();
        UpdateCommand.RaiseCanExecuteChanged();
        RepairCommand.RaiseCanExecuteChanged();
        UninstallCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>
/// One Main or Beta button on an installed product's Update row. It is current only when status
/// reports that release checked out, so a target is never shown as installed before it is.
/// </summary>
public sealed class ReleaseOptionViewModel : ObservableObject
{
    private readonly ServerManagerItemViewModel _owner;

    internal ReleaseOptionViewModel(ServerManagerItemViewModel owner, ServerBranchChannel channel)
    {
        _owner = owner;
        Channel = channel;
        DisplayName = ServerManagerItemViewModel.ToReleaseName(channel);
        SwitchCommand = new AsyncRelayCommand(() => _owner.RequestReleaseSwitchAsync(Channel), () => CanSwitch);
    }

    public ServerBranchChannel Channel { get; }

    /// <summary>"Main" or "Beta".</summary>
    public string DisplayName { get; }

    public bool IsCurrent => _owner.InstalledChannel == Channel;

    public bool CanSwitch => _owner.CanUpdate && !IsCurrent;

    /// <summary>Switches the installed release after one confirmation. Inert for the current release.</summary>
    public AsyncRelayCommand SwitchCommand { get; }

    public string AccessibleName => $"{DisplayName} release";

    public string HelpText
    {
        get
        {
            if (IsCurrent)
            {
                return $"Current release. {_owner.RailProductName} is on {DisplayName}.";
            }

            return _owner.CanUpdate
                ? $"Switch {_owner.RailProductName} to {DisplayName}. Asks for confirmation first."
                : $"Switching to {DisplayName} is unavailable until {_owner.RailProductName} is installed and no other operation is running.";
        }
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(IsCurrent));
        OnPropertyChanged(nameof(CanSwitch));
        OnPropertyChanged(nameof(HelpText));
        SwitchCommand.RaiseCanExecuteChanged();
    }
}
