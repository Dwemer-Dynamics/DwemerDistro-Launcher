using System.Net.Http;
using System.Windows;
using DwemerDistro.Launcher.Wpf.Models;
using DwemerDistro.Launcher.Wpf.Services;
using DwemerDistro.Launcher.Wpf.Views;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

/// <summary>
/// Optional application-server management for the Mods page: status, install, repair and the guarded
/// uninstall. All of it goes through <see cref="ServerManagementService"/>, so no product or branch
/// string reaches a shell.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>Separates the distro core update from the shared components update in the console.</summary>
    private const string SharedComponentsMarker = "=====MARKER:BEGIN_SHARED_COMPONENTS=====";
    private const string UpdateStageMarkerPrefix = "=====MARKER:STAGE:";
    internal const string UpdateStagePreparing = "preparing";
    internal const string UpdateStageDownload = "download";
    internal const string UpdateStageCore = "core";
    internal const string UpdateStageShared = "shared";
    internal const string UpdateStageDatabase = "database";
    internal const string UpdateStageRelease = "release";
    internal const string UpdateStageOperatingSystem = "os";
    private const int UpdateFailureEvidenceLimit = 240;

    // Set by the last failed shared distro update: " <stage> (exit N): <evidence>. Full output: ..." or null.
    private string? _systemUpdateFailure;
    // The marked stage that failed alongside _systemUpdateFailure, or null.
    private string? _systemUpdateFailureStage;
    // The last failed update stopped only because CoreLocalChangesGuard kept local changes: nothing was changed.
    private bool _systemUpdateKeptLocalChanges;
    // The Debian Trixie step that left the last failed update's writes blocked, read for the startup notice.
    private TrixieMaintenanceResult? _systemUpgradeFailureResult;

    private ServerManagementService? _serverManagement;

    public ServerManagerItemViewModel HerikaManager { get; private set; } = null!;

    public ServerManagerItemViewModel StobeManager { get; private set; } = null!;

    public ServerManagerItemViewModel DialecticManager { get; private set; } = null!;

    public ServerManagerItemViewModel LorkhanManager { get; private set; } = null!;

    public ServerManagerItemViewModel ChimManager { get; private set; } = null!;

    public ServerManagerItemViewModel ReignManager { get; private set; } = null!;

    /// <summary>The three products in rail order. Backs status refresh and every mod update.</summary>
    public IReadOnlyList<ServerManagerItemViewModel> ServerManagers { get; private set; } = [];

    private void InitializeServerManagement()
    {
        _serverManagement = new ServerManagementService(_wsl);

        HerikaManager = CreateServerManagerItem(ServerProduct.Herika, "CHIM");
        StobeManager = CreateServerManagerItem(ServerProduct.Stobe, "STOBE");
        DialecticManager = CreateServerManagerItem(ServerProduct.Dialectic, "DIALECTIC");
        ReignManager = CreateServerManagerItem(ServerProduct.Reign, "REIGN");
        LorkhanManager = CreateServerManagerItem(ServerProduct.Lorkhan, "LORKHAN");
        ChimManager = CreateServerManagerItem(ServerProduct.Chim, "CHIM4");
        ServerManagers = [ChimManager, HerikaManager, LorkhanManager, DialecticManager, StobeManager, ReignManager];

        // The three items live for the window's lifetime, so watching each one's busy flag needs no
        // detach: it is how one product's running operation disables the others' single-product
        // update without any item having to know about its siblings.
        foreach (var manager in ServerManagers)
        {
            manager.PropertyChanged += OnServerManagerPropertyChanged;
        }
    }

    private void OnServerManagerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, ReignManager) && e.PropertyName == nameof(ServerManagerItemViewModel.SelectedBranch))
        {
            QueueBackgroundTask("Reign version check", CheckReignServerUpdatesAsync, StartupVersionCheckTimeout);
        }
        if (e.PropertyName == nameof(ServerManagerItemViewModel.IsBusy))
        {
            RefreshServerUpdateConflictState();
            RaiseUpdateCommandStates();
            OnPropertyChanged(nameof(IsComponentInteractionEnabled));
        }

        if (e.PropertyName == nameof(ServerManagerItemViewModel.CanUseInstalledFeatures))
        {
            OpenChimCommand?.RaiseCanExecuteChanged();
            OpenStobeCommand?.RaiseCanExecuteChanged();
            OpenDialecticCommand?.RaiseCanExecuteChanged();
            OpenReignCommand?.RaiseCanExecuteChanged();
            OpenLorkhanCommand?.RaiseCanExecuteChanged();
            OpenChimBetaCommand?.RaiseCanExecuteChanged();
            OpenHerikaRollbackCommand?.RaiseCanExecuteChanged();
            OpenStobeRollbackCommand?.RaiseCanExecuteChanged();
            OpenDialecticRollbackCommand?.RaiseCanExecuteChanged();
            OpenReignRollbackCommand?.RaiseCanExecuteChanged();
            OpenLorkhanRollbackCommand?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// Keeps server actions out of the way while any server, component or system operation runs.
    /// </summary>
    internal void RefreshServerUpdateConflictState()
    {
        var busy = IsDistroUpdateInProgress ||
                   _isComponentsOperationInProgress ||
                   IsCriticalMaintenanceInProgress ||
                   IsLiveFileMutationInProgress ||
                   ServerManagers.Any(manager => manager.IsBusy);
        foreach (var manager in ServerManagers)
        {
            manager.IsConflictingOperationRunning = busy;
        }
    }

    private ServerManagerItemViewModel CreateServerManagerItem(ServerProduct product, string gameKey)
    {
        return new ServerManagerItemViewModel(
            product,
            gameKey,
            InstallServerAsync,
            UpdateServerAsync,
            RepairServerAsync,
            UninstallServerAsync,
            SwitchReleaseAsync,
            item => ShowModChangelog(item.GameKey, item.UpdateTargetChannel == ServerBranchChannel.Dev));
    }

    public ServerManagerItemViewModel? FindServerManager(string? gameKey)
    {
        var product = ServerManagementService.TryParseGameKey(gameKey);
        return product is null
            ? null
            : ServerManagers.FirstOrDefault(manager => manager.Product == product.Value);
    }

    /// <summary>
    /// Looks a product up by its manager token ("herika", "stobe", "dialectic"), which is also the
    /// rollback config key. Matching on the token rather than a display string keeps diagnostics
    /// working if a display name is ever reworded.
    /// </summary>
    private ServerManagerItemViewModel? FindServerManagerByKey(string? productKey)
    {
        var product = ServerManagementService.ParseProduct(productKey);
        return product is null
            ? null
            : ServerManagers.FirstOrDefault(manager => manager.Product == product.Value);
    }

    /// <summary>
    /// Re-reads <c>status all --json</c> and pushes it into the three items. A failed probe marks each
    /// item as unavailable, rather than claiming everything is missing. Returns true only when a
    /// fresh status document was applied.
    /// </summary>
    private async Task<bool> RefreshServerManagementAsync(CancellationToken cancellationToken = default)
    {
        var service = _serverManagement;
        if (service is null)
        {
            return false;
        }

        ServerStatusResult result;
        try
        {
            result = await service.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A timed-out or cancelled probe must not leave the items stuck on "Checking".
            RunOnUi(MarkServerStatusUnavailable);
            throw;
        }

        RunOnUi(() =>
        {
            if (!result.IsSuccess)
            {
                MarkServerStatusUnavailable();
                return;
            }

            foreach (var manager in ServerManagers)
            {
                manager.ApplyStatus(result.Snapshot!.Find(manager.Product));
            }

            RaiseServerManagerDependentStates();
        });
        if (result.IsSuccess && ReignManager.IsInstalled)
            QueueBackgroundTask("Reign version check", CheckReignServerUpdatesAsync, StartupVersionCheckTimeout);
        if (result.IsSuccess && LorkhanManager.IsInstalled)
            QueueBackgroundTask("Lorkhan version details", RefreshLorkhanVersionDetailsAsync, StartupVersionCheckTimeout);
        if (result.IsSuccess && ChimManager.IsInstalled)
            QueueBackgroundTask("CHIM version check", CheckChimServerUpdatesAsync, StartupVersionCheckTimeout);
        return result.IsSuccess;
    }

    private void MarkServerStatusUnavailable()
    {
        foreach (var manager in ServerManagers)
        {
            manager.ApplyStatusError("Server status unavailable");
        }

        RaiseServerManagerDependentStates();
    }

    // Lorkhan keeps a semantic version file; its installed Git revision supplies the build date.
    private async Task RefreshLorkhanVersionDetailsAsync(CancellationToken cancellationToken = default)
    {
        var branch = LorkhanManager.InstalledBranch;
        var installed = LorkhanManager.InstalledVersion;
        if (!LorkhanManager.IsInstalled) return;

        var dateResult = await _wsl.RunBashAsync(
            "git -c safe.directory=/opt/dwemerdistro/sources/LorkhanServer " +
            "-C /opt/dwemerdistro/sources/LorkhanServer log -1 --format=%cd --date=format:%Y%m%d",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var date = dateResult.Succeeded ? dateResult.StandardOutput.Trim() : null;
        if (date is not { Length: 8 } || !date.All(char.IsAsciiDigit)) date = null;
        RunOnUi(() =>
        {
            if (!LorkhanManager.IsInstalled || LorkhanManager.InstalledBranch != branch || LorkhanManager.InstalledVersion != installed) return;
            LorkhanManager.ApplyVersionStatus(
                BuildServerVersionStatusText("lorkhan", branch, FormatDateVersion(date), installed),
                string.IsNullOrWhiteSpace(installed) || date is null ? "Yellow" : "LimeGreen", false);
        });
    }

    private const string ChimSourceGit = "git -c safe.directory=/opt/dwemerdistro/sources/CHIM -C /opt/dwemerdistro/sources/CHIM";

    // The new CHIM is a Git checkout: its commit gives the build date, and an origin branch head the
    // checkout does not already contain means an update is waiting. Nothing is fetched or changed.
    private async Task CheckChimServerUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var branch = ChimManager.InstalledBranch;
        var installed = ChimManager.InstalledVersion;
        if (!ChimManager.IsInstalled) return;

        var dateResult = await _wsl.RunBashAsync(
            ChimSourceGit + " log -1 --format=%cd --date=format:%Y%m%d",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var date = dateResult.Succeeded ? dateResult.StandardOutput.Trim() : null;
        if (date is not { Length: 8 } || !date.All(char.IsAsciiDigit)) date = null;
        void Apply(bool updateAvailable) => RunOnUi(() =>
        {
            if (!ChimManager.IsInstalled || ChimManager.InstalledBranch != branch || ChimManager.InstalledVersion != installed) return;
            ChimManager.ApplyVersionStatus(
                BuildServerVersionStatusText("chim", branch, FormatDateVersion(date), installed, updateAvailable),
                updateAvailable || string.IsNullOrWhiteSpace(installed) || date is null ? "Yellow" : "LimeGreen", updateAvailable);
        });
        Apply(false);

        if (branch is null || !System.Text.RegularExpressions.Regex.IsMatch(branch, "^[A-Za-z0-9][A-Za-z0-9._/-]*$")) return;
        var checkResult = await _wsl.RunBashAsync(
            "remote=$(GIT_TERMINAL_PROMPT=0 timeout 20 " + ChimSourceGit + " ls-remote origin refs/heads/" + branch + " | cut -f1); " +
            "[ -n \"$remote\" ] || exit 2; " +
            "if " + ChimSourceGit + " cat-file -e \"$remote^{commit}\" 2>/dev/null && " +
            ChimSourceGit + " merge-base --is-ancestor \"$remote\" HEAD; then echo current; else echo behind; fi",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (checkResult.Succeeded && checkResult.StandardOutput.Trim() == "behind") Apply(true);
    }

    // Read the activated artifact so rollback and failed builds cannot report uninstalled source metadata.
    private async Task CheckReignServerUpdatesAsync(CancellationToken cancellationToken = default)
    {
        string branch = ServerManagementService.ToBranchToken(ReignManager.SelectedBranchChannel);
        string? installed = ReignManager.InstalledVersion;
        if (!ReignManager.IsInstalled) return;

        var dateVersion = await ReadWslFileFirstLineAsync("/var/www/html/ReignServer/runtime/current/.version.txt", cancellationToken).ConfigureAwait(false);
        var semanticVersion = await ReadWslFileFirstLineAsync("/var/www/html/ReignServer/runtime/current/.version_number.txt", cancellationToken).ConfigureAwait(false) ?? installed;
        RunOnUi(() =>
        {
            if (!ReignManager.IsInstalled || ReignManager.InstalledVersion != installed || ServerManagementService.ToBranchToken(ReignManager.SelectedBranchChannel) != branch) return;
            ReignManager.ApplyVersionStatus(
                BuildServerVersionStatusText("reign", branch, FormatDateVersion(dateVersion), semanticVersion),
                string.IsNullOrWhiteSpace(semanticVersion) && string.IsNullOrWhiteSpace(dateVersion) ? "Yellow" : "LimeGreen", false);
        });

        var remoteDate = await GetTextOrNullAsync($"https://raw.githubusercontent.com/Dwemer-Dynamics/ReignServer/{branch}/.version.txt", cancellationToken).ConfigureAwait(false);
        var remoteVersion = await GetTextOrNullAsync($"https://raw.githubusercontent.com/Dwemer-Dynamics/ReignServer/{branch}/.version_number.txt", cancellationToken).ConfigureAwait(false);
        bool updateAvailable = IsReignUpdateAvailable(dateVersion, semanticVersion, remoteDate, remoteVersion);
        RunOnUi(() =>
        {
            if (!ReignManager.IsInstalled || ReignManager.InstalledVersion != installed || ServerManagementService.ToBranchToken(ReignManager.SelectedBranchChannel) != branch) return;
            ReignManager.ApplyVersionStatus(
                BuildServerVersionStatusText("reign", branch, FormatDateVersion(dateVersion), semanticVersion, updateAvailable),
                updateAvailable || (string.IsNullOrWhiteSpace(semanticVersion) && string.IsNullOrWhiteSpace(dateVersion)) ? "Yellow" : "LimeGreen", updateAvailable);
        });
    }

    // A newer dated build on the same version is an update, but an older release is never an upgrade.
    internal static bool IsReignUpdateAvailable(string? installedDate, string? installedVersion, string? remoteDate, string? remoteVersion)
    {
        if (!Version.TryParse(installedVersion?.Trim(), out var current) || !Version.TryParse(remoteVersion?.Trim(), out var available)) return false;
        if (available != current) return available > current;
        return long.TryParse(installedDate, out var currentStamp) && long.TryParse(remoteDate, out var availableStamp) && availableStamp > currentStamp;
    }

    private void RaiseServerManagerDependentStates()
    {
        OnPropertyChanged(nameof(IsComponentInteractionEnabled));
        RaiseUpdateCommandStates();
        RefreshServerUpdateConflictState();
        OpenChimCommand.RaiseCanExecuteChanged();
        OpenStobeCommand.RaiseCanExecuteChanged();
        OpenDialecticCommand.RaiseCanExecuteChanged();
        OpenReignCommand.RaiseCanExecuteChanged();
        OpenHerikaRollbackCommand.RaiseCanExecuteChanged();
        OpenStobeRollbackCommand.RaiseCanExecuteChanged();
        OpenDialecticRollbackCommand.RaiseCanExecuteChanged();
        OpenReignRollbackCommand.RaiseCanExecuteChanged();
        OpenLorkhanRollbackCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Feeds the existing version status into the matching product's status line.</summary>
    private void ApplyVersionStatusToManager(
        ServerProduct product,
        string text,
        string color,
        bool updateAvailable)
    {
        var manager = ServerManagers.FirstOrDefault(item => item.Product == product);
        manager?.ApplyVersionStatus(text, color, updateAvailable);
    }

    private async Task InstallServerAsync(ServerManagerItemViewModel item)
    {
        if (!item.CanInstall)
        {
            return;
        }

        await RunServerOperationAsync(
                item,
                ServerOperation.Install,
                item.SelectedBranchChannel)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Updates the shared system first, then this product on its installed release. Other products
    /// are left alone. A custom or unreported branch is never moved to Main here; that takes an
    /// explicit release switch.
    /// </summary>
    private async Task UpdateServerAsync(ServerManagerItemViewModel item)
    {
        if (!item.CanUpdateInstalledRelease || item.UpdateTargetChannel is not { } installedBranch)
        {
            return;
        }

        IReadOnlyList<(ServerManagerItemViewModel Product, ServerBranchChannel Branch)> updates =
            ShouldUpdateProduct(item.State) ? [(item, installedBranch)] : [];
        // Capture the destructive setting with the branch selection shown in this confirmation.
        // A user may change Settings while the system stage runs, but that must affect only the
        // next update rather than changing what this already-confirmed operation will do.
        var forceGitUpdates = ForceGitUpdatesEnabled;
        if (MessageBox.Show(
                BuildModsUpdateConfirmation(updates, forceGitUpdates),
                item.UpdateActionName,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            AppendLog("Mod update canceled." + Environment.NewLine);
            return;
        }

        await RunModUpdatesAsync(updates, forceGitUpdates).ConfigureAwait(true);
    }

    // --- Release switch --------------------------------------------------------------------

    /// <summary>
    /// Switches an installed product to Main or Beta after one confirmation. It reuses the
    /// system-first mod update, so progress, the tracked-edits prompt and Force Updates behave as in
    /// Update, and then reads status again: only the branch the manager reports counts as switched.
    /// </summary>
    private async Task SwitchReleaseAsync(ServerManagerItemViewModel item, ServerBranchChannel target)
    {
        if (!item.CanUpdate || item.InstalledChannel == target)
        {
            return;
        }

        var title = BuildReleaseSwitchTitle(item.RailProductName, target);
        if (IsServerStarting || !CanRunUpdateOperation())
        {
            var reason = _systemUpgradeBlocksWrites
                ? SystemUpgradeBlockedMessage
                : (IsServerStarting ? "The server is starting." : ExclusiveDistroOperationBusyMessage) +
                  " Wait for it to finish, then try again.";
            AppendLog($"{item.RailProductName} was not switched. {reason}{Environment.NewLine}", "yellow");
            MessageBox.Show(reason, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Captured with the target shown in the warning; a Settings change during the run applies next time.
        var forceGitUpdates = ForceGitUpdatesEnabled;
        var result = await SwitchInstalledReleaseAsync(
                item,
                target,
                forceGitUpdates,
                ShowOwnedServerDialog,
                RunModUpdatesAsync,
                RefreshServerStatusForReleaseCheckAsync)
            .ConfigureAwait(true);
        ReportReleaseSwitchResult(item, target, title, result);
    }

    /// <summary>
    /// The release switch sequence without any UI of its own, so it can be tested: confirm, run the
    /// system-first update for exactly this product and target, then verify against fresh status.
    /// </summary>
    internal static async Task<ReleaseSwitchResult> SwitchInstalledReleaseAsync(
        ServerManagerItemViewModel item,
        ServerBranchChannel target,
        bool forceGitUpdates,
        Func<ServerUpdateDialogContent, bool> confirm,
        Func<IReadOnlyList<(ServerManagerItemViewModel Product, ServerBranchChannel Branch)>, bool, Task<bool?>> runUpdates,
        Func<Task<bool>> refreshStatus)
    {
        if (!confirm(BuildReleaseSwitchContent(item.RailProductName, target, forceGitUpdates)))
        {
            return ReleaseSwitchResult.Canceled;
        }

        // The warning pumps the dispatcher, so status or another operation may have changed meanwhile.
        if (!item.CanUpdate)
        {
            return ReleaseSwitchResult.NotStarted;
        }

        var ran = await runUpdates([(item, target)], forceGitUpdates).ConfigureAwait(true);
        if (ran is null)
        {
            return ReleaseSwitchResult.NotStarted;
        }

        var statusKnown = await refreshStatus().ConfigureAwait(true) && item.IsStatusKnown;
        return EvaluateReleaseSwitch(ran.Value, statusKnown, item.InstalledChannel, target);
    }

    /// <summary>A switch is verified only by the installed branch, never by an exit code alone.</summary>
    internal static ReleaseSwitchResult EvaluateReleaseSwitch(
        bool updateSucceeded,
        bool statusKnown,
        ServerBranchChannel? installedAfter,
        ServerBranchChannel target)
    {
        if (!statusKnown)
        {
            return ReleaseSwitchResult.Unconfirmed;
        }

        if (installedAfter != target)
        {
            return ReleaseSwitchResult.NotApplied;
        }

        return updateSucceeded ? ReleaseSwitchResult.Verified : ReleaseSwitchResult.SwitchedWithErrors;
    }

    internal static string BuildReleaseSwitchTitle(string productName, ServerBranchChannel target) =>
        $"Switch {productName} to {ServerManagerItemViewModel.ToReleaseName(target)}?";

    /// <summary>The single release switch warning: Cancel is the default and every close path.</summary>
    internal static ServerUpdateDialogContent BuildReleaseSwitchContent(
        string productName,
        ServerBranchChannel target,
        bool forceGitUpdates)
    {
        var release = ServerManagerItemViewModel.ToReleaseName(target);
        var title = BuildReleaseSwitchTitle(productName, target);
        return new ServerUpdateDialogContent(
            Title: title,
            Heading: title,
            // The title already names the product and release, so the body only says what runs and what to do.
            Intro: $"This updates {productName} and shared components. Keep the launcher open until it finishes." +
                   (forceGitUpdates ? "\n\n" + ForceGitUpdatesUpdateWarning : string.Empty),
            DetailsLabel: string.Empty,
            Details: string.Empty,
            YesChoice: null,
            NoChoice: null,
            Footnote: string.Empty,
            // Force Updates discards tracked edits, so only then does the warning read as destructive:
            // red heading and confirm button, as in the discard-local-edits confirmation. A plain
            // switch gets a neutral heading and a green confirm button (see ServerUpdateDialog).
            IsWarning: !forceGitUpdates,
            ConfirmButtonText: $"Switch to {release}",
            IsDestructiveAction: forceGitUpdates);
    }

    private async Task<bool> RefreshServerStatusForReleaseCheckAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(StartupVersionCheckTimeout);
            return await RefreshServerManagementAsync(timeout.Token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppendLog($"Server status check after the release switch failed: {ex.Message}{Environment.NewLine}", "yellow");
            return false;
        }
    }

    private void ReportReleaseSwitchResult(
        ServerManagerItemViewModel item,
        ServerBranchChannel target,
        string title,
        ReleaseSwitchResult result)
    {
        var product = item.RailProductName;
        var release = ServerManagerItemViewModel.ToReleaseName(target);
        switch (result)
        {
            case ReleaseSwitchResult.Canceled:
                AppendLog("Release switch canceled." + Environment.NewLine);
                break;
            case ReleaseSwitchResult.NotStarted:
                var notStarted = $"{product} was not switched to {release}. Another operation started or its status changed, so nothing was changed.";
                AppendLog(notStarted + Environment.NewLine, "yellow");
                MessageBox.Show(notStarted, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                break;
            case ReleaseSwitchResult.Verified:
                AppendLog($"{product} is now on {release}.{Environment.NewLine}", "green");
                break;
            case ReleaseSwitchResult.SwitchedWithErrors:
                item.ApplyStatusError($"On {release}, but the update reported errors");
                AppendLog($"{product} is now on {release}, but the update reported errors. Check the log above.{Environment.NewLine}", "yellow");
                break;
            case ReleaseSwitchResult.NotApplied:
                item.ApplyStatusError($"Not switched to {release}. Installed: {item.InstalledReleaseText}");
                AppendLog($"{product} was not switched to {release}. It is on {item.InstalledReleaseText}.{Environment.NewLine}", "red");
                break;
            default:
                item.ApplyStatusError("Couldn't confirm the release. Check status.");
                AppendLog($"Couldn't confirm which {product} release is installed after the switch to {release}. Check status.{Environment.NewLine}", "yellow");
                break;
        }
    }

    internal enum ReleaseSwitchResult
    {
        Canceled,
        NotStarted,
        Verified,
        SwitchedWithErrors,
        NotApplied,
        Unconfirmed
    }

    private async Task RepairServerAsync(ServerManagerItemViewModel item)
    {
        if (!item.CanRepair)
        {
            return;
        }

        await RunServerOperationAsync(
                item,
                ServerOperation.Repair,
                item.SelectedBranchChannel)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// Runs install, update or repair for one product, streaming manager output to the console and always
    /// refreshing status afterwards so a partial failure cannot leave a stale "Installed" label.
    /// </summary>
    private async Task<ServerOperationOutcome> RunServerOperationAsync(
        ServerManagerItemViewModel item,
        ServerOperation operation,
        ServerBranchChannel branch,
        bool forceGitUpdates = false,
        CancellationToken cancellationToken = default,
        GitDnsRetry? dnsRetry = null)
    {
        var service = _serverManagement;
        if (service is null)
        {
            return ServerOperationOutcome.Failed;
        }

        var (progressVerb, pastVerb, failureVerb) = DescribeOperation(operation);
        var branchChoice = ServerManagementService.ToBranchChoice(branch);
        // Main/Beta products, and the Beta-only LORKHAN and new CHIM, name the release as their picker
        // does ("Beta", not "Dev"); Reign picks from a branch list and keeps the branch name.
        var namesRelease = item.HasReleaseSwitch || item.Product is ServerProduct.Lorkhan or ServerProduct.Chim;
        var branchLabel = namesRelease ? ServerManagerItemViewModel.ToReleaseName(branch) : branchChoice;

        RunOnUi(() => item.BeginOperation($"{progressVerb} ({branchLabel})..."));
        RequestConsole();
        AppendLog(
            $"{Environment.NewLine}{progressVerb} {item.DisplayName} on the {branchLabel} {(namesRelease ? "release" : "branch")}...{Environment.NewLine}",
            "green");

        var outcome = ServerOperationOutcome.Failed;
        try
        {
            if (operation == ServerOperation.Update)
            {
                // Only update can force: the setting exists so a dirty worktree stops blocking an
                // update, and install and repair have no confirmed edits to discard.
                dnsRetry ??= CreateGitDnsRetry();
                outcome = await UpdateWithOneTimeConsentAsync(
                        forceGitUpdates,
                        force =>
                        {
                            if (force && !forceGitUpdates)
                            {
                                AppendLog($"Discarding local edits and retrying the {item.DisplayName} update once...{Environment.NewLine}");
                            }

                            return dnsRetry.RunAsync(host => service.UpdateAsync(item.Product, branch, force,
                                AppendOperationOutput, cancellationToken, host), cancellationToken);
                        },
                        blocker => ConfirmDiscardTrackedEdits(item.DisplayName, blocker),
                        blocker =>
                        {
                            AppendLog($"{item.DisplayName} update failed: untracked files are in the way.{Environment.NewLine}", "red");
                            ShowUntrackedUpdateBlocker(item.DisplayName, blocker);
                        },
                        failed =>
                        {
                            var error = GetCommandError(failed);
                            AppendLog($"{item.DisplayName} update failed: {error}{Environment.NewLine}", "red");
                            if (!ReferenceEquals(failed, dnsRetry.DeclinedFailure))
                                ShowServerUpdateFailure(item.DisplayName, error);
                        })
                    .ConfigureAwait(false);
                if (outcome == ServerOperationOutcome.Succeeded)
                {
                    AppendLog($"{item.DisplayName} {pastVerb}.{Environment.NewLine}", "green");
                }
                else if (outcome == ServerOperationOutcome.Skipped)
                {
                    AppendLog($"{item.DisplayName} update skipped. Local edits were kept.{Environment.NewLine}");
                }
            }
            else
            {
                var result = operation == ServerOperation.Install
                    ? await service
                        .InstallAsync(item.Product, branch, AppendOperationOutput, cancellationToken)
                        .ConfigureAwait(false)
                    : await service
                        .RepairAsync(item.Product, branch, AppendOperationOutput, cancellationToken)
                        .ConfigureAwait(false);

                outcome = result.Succeeded ? ServerOperationOutcome.Succeeded : ServerOperationOutcome.Failed;
                AppendLog(
                    result.Succeeded
                        ? $"{item.DisplayName} {pastVerb}.{Environment.NewLine}"
                        : $"{item.DisplayName} {failureVerb} failed: {GetCommandError(result)}{Environment.NewLine}",
                    result.Succeeded ? "green" : "red");
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog($"{item.DisplayName} {failureVerb} canceled.{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            AppendLog($"{item.DisplayName} {failureVerb} failed: {ex.Message}{Environment.NewLine}", "red");
            if (operation == ServerOperation.Update)
            {
                ShowServerUpdateFailure(item.DisplayName, ex.Message);
            }
        }
        finally
        {
            var status = outcome switch
            {
                ServerOperationOutcome.Succeeded => null,
                ServerOperationOutcome.Skipped => "Update skipped: local edits kept",
                _ => $"Last {failureVerb} failed"
            };
            RunOnUi(() => item.EndOperation(status));
            await RefreshServerManagementSafeAsync().ConfigureAwait(false);
            QueueServerVersionRefresh(item.Product);
        }

        return outcome;
    }

    /// <summary>
    /// Runs one mod update. Only when the manager reports tracked edits as the blocker and Force
    /// Updates was off does it ask, once, whether to discard them, and then retries this mod once
    /// with --force. Consent comes only from that answer; cancellation propagates with no retry.
    /// </summary>
    internal static async Task<ServerOperationOutcome> UpdateWithOneTimeConsentAsync(
        bool forceGitUpdates,
        Func<bool, Task<CommandResult>> runUpdate,
        Func<ServerUpdateBlocker, bool> confirmDiscard,
        Action<ServerUpdateBlocker> reportUntrackedBlocker,
        Action<CommandResult> reportFailure)
    {
        var result = await runUpdate(forceGitUpdates).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return ServerOperationOutcome.Succeeded;
        }

        var blocker = ServerManagementService.TryParseUpdateBlocker(result);
        // Consent needs named files: a tracked blocker without any is reported as a plain failure.
        if (blocker is null || forceGitUpdates || !blocker.IsTrackedEdits || blocker.Files.Count == 0)
        {
            return ReportUpdateFailure(result, blocker);
        }

        if (!confirmDiscard(blocker))
        {
            return ServerOperationOutcome.Skipped;
        }

        // A failed retry is final: it is reported, never followed by another discard prompt.
        var retry = await runUpdate(true).ConfigureAwait(false);
        return retry.Succeeded
            ? ServerOperationOutcome.Succeeded
            : ReportUpdateFailure(retry, ServerManagementService.TryParseUpdateBlocker(retry));

        ServerOperationOutcome ReportUpdateFailure(CommandResult failed, ServerUpdateBlocker? failedBlocker)
        {
            if (failedBlocker is { IsTrackedEdits: false })
            {
                reportUntrackedBlocker(failedBlocker);
            }
            else
            {
                reportFailure(failed);
            }

            return ServerOperationOutcome.Failed;
        }
    }

    internal static ServerUpdateDialogContent BuildTrackedEditsBlockedContent(string displayName, ServerUpdateBlocker blocker)
    {
        return new ServerUpdateDialogContent(
            Title: $"{displayName} update blocked",
            Heading: $"Local edits are blocking the {displayName} update.",
            Intro: null,
            DetailsLabel: "Edited files",
            Details: FormatBlockedFiles(blocker),
            YesChoice: $"discard your local edits to tracked {displayName} files and retry this update once. " +
                       "Git may also replace conflicting untracked or ignored files. This cannot be undone, " +
                       "so back up custom files first.",
            NoChoice: "keep your edits and skip this mod update.",
            Footnote: "DwemerDistro and shared components were already updated.",
            IsWarning: false);
    }

    internal static ServerUpdateDialogContent BuildUntrackedFilesBlockedContent(string displayName, ServerUpdateBlocker blocker)
    {
        return new ServerUpdateDialogContent(
            Title: $"{displayName} update blocked",
            Heading: $"{displayName} was not updated.",
            Intro: "These files are not part of the server, but new server files need their place.",
            DetailsLabel: "Files in the way",
            Details: FormatBlockedFiles(blocker),
            YesChoice: null,
            NoChoice: null,
            Footnote: "Move or rename them, then update again.",
            IsWarning: true);
    }

    internal static ServerUpdateDialogContent BuildServerUpdateFailureContent(string displayName, string details)
    {
        // The console keeps the full output; the dialog only needs the tail that explains it.
        const int maxLines = 12;
        const int maxCharacters = 1200;
        var lines = details.Trim().Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var tail = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - maxLines)));
        if (tail.Length > maxCharacters)
        {
            tail = "..." + tail[^maxCharacters..];
        }

        return new ServerUpdateDialogContent(
            Title: $"{displayName} update failed",
            Heading: $"{displayName} update failed.",
            Intro: null,
            DetailsLabel: "Last output",
            Details: tail.Length > 0 ? tail : "(no error output)",
            YesChoice: null,
            NoChoice: null,
            Footnote: "The console has the full output.",
            IsWarning: false);
    }

    internal static string BuildTrackedEditsBlockedMessage(string displayName, ServerUpdateBlocker blocker) =>
        BuildTrackedEditsBlockedContent(displayName, blocker).ToPlainText();

    internal static string BuildUntrackedFilesBlockedMessage(string displayName, ServerUpdateBlocker blocker) =>
        BuildUntrackedFilesBlockedContent(displayName, blocker).ToPlainText();

    internal static string BuildServerUpdateFailureMessage(string displayName, string details) =>
        BuildServerUpdateFailureContent(displayName, details).ToPlainText();

    // The list is capped in both directions so the warning and buttons stay in view without
    // scrolling on a small laptop. The console has Git's complete list.
    internal const int BlockedFilesShownLimit = 6;
    internal const int BlockedFileShownLength = 100;

    private static string FormatBlockedFiles(ServerUpdateBlocker blocker)
    {
        var lines = blocker.Files
            .Take(BlockedFilesShownLimit)
            .Select(file => "  " + (file.Length <= BlockedFileShownLength
                ? file
                : "..." + file[^(BlockedFileShownLength - 3)..]))
            .ToList();
        if (lines.Count == 0)
        {
            return "  (see the console for the file list)";
        }

        var hidden = Math.Max(blocker.TotalFiles, blocker.Files.Count) - lines.Count;
        if (hidden > 0)
        {
            lines.Add($"  ...and {hidden} more");
        }

        return string.Join("\n", lines);
    }

    internal static bool ConfirmDiscardTrackedEdits(string displayName, ServerUpdateBlocker blocker)
    {
        return ShowOwnedServerDialog(BuildTrackedEditsBlockedContent(displayName, blocker));
    }

    internal static void ShowUntrackedUpdateBlocker(string displayName, ServerUpdateBlocker blocker)
    {
        ShowOwnedServerDialog(BuildUntrackedFilesBlockedContent(displayName, blocker));
    }

    internal static void ShowServerUpdateFailure(string displayName, string details)
    {
        ShowOwnedServerDialog(BuildServerUpdateFailureContent(displayName, details));
    }

    /// <summary>Changelogs already loaded this session, by mod and channel, so reopening one asks GitHub nothing.</summary>
    private readonly Dictionary<(string Mod, bool Beta), ModChangelog> _modChangelogs = new();

    /// <summary>Opens the changelog window for a mod's normal or beta release, loading it on first use.</summary>
    private void ShowModChangelog(string modKey, bool beta)
    {
        if (ModChangelogService.RepositoryFor(modKey) is not { } repository)
        {
            return;
        }

        var window = new ModChangelogWindow(modKey == "CHIM4" ? "CHIM (4)" : modKey, async cancellationToken =>
        {
            if (_modChangelogs.TryGetValue((modKey, beta), out var cached))
            {
                return cached;
            }

            var changelog = await ModChangelogService.GetAsync(_httpClient, repository, beta, cancellationToken).ConfigureAwait(true);
            if (changelog is not null)
            {
                _modChangelogs[(modKey, beta)] = changelog;
            }

            return changelog;
        });
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            window.Owner = owner;
        }

        window.Show();
    }

    /// <summary>
    /// Opens the GitHub release that matches a server just updated to a new version or release: the exact
    /// version tag, else the newest release on that channel, else the release list. Failures only log.
    /// </summary>
    private async Task OpenUpdatedReleasePageAsync(string modKey, string? version, bool beta, CancellationToken cancellationToken)
    {
        if (ModChangelogService.RepositoryFor(modKey) is not { } repository)
        {
            return;
        }

        string? url = null;
        if (ModChangelogService.ReleaseTagFor(version, beta) is { } tag)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/tags/{tag}");
            request.Headers.UserAgent.ParseAdd("DwemerDistro-Launcher/" + LauncherConstants.LauncherVersion);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                url = $"https://github.com/{repository}/releases/tag/{tag}";
            }
        }

        if (url is null)
        {
            try
            {
                url = (await ModChangelogService.GetAsync(_httpClient, repository, beta, cancellationToken).ConfigureAwait(false))?.Url;
            }
            catch (HttpRequestException)
            {
                // GitHub limiting requests is not worth a warning; the release list below still opens.
            }
        }

        if (url is null || !url.StartsWith("https://github.com/", StringComparison.Ordinal))
        {
            url = $"https://github.com/{repository}/releases";
        }

        AppendLog($"Opening the {modKey} release notes: {url}{Environment.NewLine}");
        try
        {
            _processRunner.OpenExternalUrl(url);
        }
        catch (Exception ex)
        {
            AppendLog($"Could not open the {modKey} release notes: {ex.Message}{Environment.NewLine}", "yellow");
        }
    }

    /// <summary>
    /// Shows the themed dialog modal to the main window on the UI thread and returns true only for
    /// Yes. Without a running application it shows nothing and returns false, so no answer is ever
    /// invented as consent.
    /// </summary>
    private static bool ShowOwnedServerDialog(ServerUpdateDialogContent content)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return false;
        }

        return dispatcher.Invoke(() => ShowOwnedDialog(new ServerUpdateDialog(content)));
    }

    private GitDnsRetry CreateGitDnsRetry() => new(GitDns.SavedServer,
        (server, token) => GitUpdateDns.ResolveAsync(_wsl, server, token),
        token => _dispatcher.Invoke(() =>
        {
            if (token.IsCancellationRequested || _shutdownCts.IsCancellationRequested) return null;
            var dialog = new ServerUpdateDialog();
            using var registration = token.Register(() => _dispatcher.BeginInvoke(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            }));
            if (!ShowOwnedDialog(dialog)) return null;
            AppendLog("Retrying the update with the selected DNS server..." + Environment.NewLine);
            return dialog.DnsChoice;
        }));

    // Only the completed batch can commit a trial resolver. A settings error must not replay an update.
    private async Task RememberGitDnsAsync(GitDnsChoice? choice)
    {
        if (choice is null || _shutdownCts.IsCancellationRequested) return;
        if (!_dispatcher.Invoke(() => GitDns.TrySave(choice.Server)))
            AppendLog("Update succeeded, but Git Update DNS could not be saved." + Environment.NewLine, "yellow");
        else
            AppendLog("Saved Git Update DNS for future updates." + Environment.NewLine, "green");

        if (!choice.ApplyToDistro) return;
        try
        {
            if (await GitUpdateDns.ApplyToDistroAsync(_wsl, choice.Server).ConfigureAwait(false))
            {
                AppendLog("DwemerDistro now uses the selected DNS server." + Environment.NewLine, "green");
                return;
            }
        }
        catch (Exception ex)
        {
            LauncherLogService.Operation($"Distro DNS change failed: {ex.GetType().Name}");
        }
        AppendLog("Update succeeded, but the distro DNS change could not be verified. Check DNS in DwemerDistro." +
                  Environment.NewLine, "yellow");
    }

    private static bool ShowOwnedDialog(ServerUpdateDialog dialog)
    {
        var owner = Application.Current?.MainWindow;
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.ShowInTaskbar = true;
        }

        return dialog.ShowDialog() == true;
    }

    /// <summary>
    /// Destructive purge. Refuses while the distro is running or starting, requires the typed PURGE
    /// token, and refreshes status on both success and failure.
    /// </summary>
    private async Task UninstallServerAsync(ServerManagerItemViewModel item)
    {
        var service = _serverManagement;
        if (service is null || !item.CanUninstall)
        {
            return;
        }

        if (IsServerBusyForUninstall(item))
        {
            return;
        }

        if (!await ConfirmUninstallAsync(item).ConfigureAwait(true))
        {
            AppendLog($"{item.DisplayName} uninstall canceled.{Environment.NewLine}");
            return;
        }

        if (!item.CanUninstall || IsServerBusyForUninstall(item))
        {
            return;
        }

        RunOnUi(() => item.BeginOperation("Uninstalling..."));
        RequestConsole();
        AppendLog($"{Environment.NewLine}Uninstalling {item.DisplayName}...{Environment.NewLine}", "green");

        var succeeded = false;
        try
        {
            var result = await service.UninstallAsync(item.Product, AppendOperationOutput).ConfigureAwait(false);
            succeeded = result.Succeeded;
            AppendLog(
                succeeded
                    ? $"{item.DisplayName} was uninstalled.{Environment.NewLine}"
                    : $"{item.DisplayName} uninstall failed: {GetCommandError(result)}{Environment.NewLine}",
                succeeded ? "green" : "red");
        }
        catch (Exception ex)
        {
            AppendLog($"{item.DisplayName} uninstall failed: {ex.Message}{Environment.NewLine}", "red");
        }
        finally
        {
            RunOnUi(() => item.EndOperation(succeeded ? null : "Last uninstall failed"));
            await RefreshServerManagementSafeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// True when the uninstall must not proceed. Offers the existing Stop Server flow instead of
    /// stopping anything on its own.
    /// </summary>
    private bool IsServerBusyForUninstall(ServerManagerItemViewModel item)
    {
        // WSL itself must be running for ddistro_server to perform the uninstall. Only the managed
        // application-server session is a conflict; an idle distro is the expected command host.
        if (!IsServerRunning && !IsServerStarting)
        {
            return false;
        }

        AppendLog(
            $"{item.DisplayName} uninstall blocked: DwemerDistro is running or starting.{Environment.NewLine}",
            "yellow");

        var stopNow = MessageBox.Show(
            $"DwemerDistro is running or starting, so {item.DisplayName} cannot be uninstalled yet.\n\n" +
            "Stop the server now? Uninstall stays available once it has stopped.",
            $"Uninstall {item.DisplayName}",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (stopNow == MessageBoxResult.Yes && StopServerCommand.CanExecute(null))
        {
            StopServerCommand.Execute(null);
        }

        return true;
    }

    private async Task<bool> ConfirmUninstallAsync(ServerManagerItemViewModel item)
    {
        var confirmation = await _dispatcher.InvokeAsync(() =>
        {
            var window = new ServerUninstallWindow(item.Product, item.RailProductName)
            {
                Owner = Application.Current?.MainWindow
            };
            return window.ShowDialog() == true;
        }).Task.ConfigureAwait(true);

        return confirmation;
    }

    private async Task RefreshServerManagementSafeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(StartupVersionCheckTimeout);
            await RefreshServerManagementAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            AppendLog("Server status refresh timed out. It will retry shortly." + Environment.NewLine, "yellow");
        }
        catch (Exception ex)
        {
            AppendLog($"Server status refresh failed: {ex.Message}{Environment.NewLine}", "yellow");
        }
    }

    private void QueueServerVersionRefresh(ServerProduct product)
    {
        switch (product)
        {
            case ServerProduct.Herika:
                QueueBackgroundTask("Herika version check", CheckForUpdatesAsync, StartupVersionCheckTimeout);
                break;
            case ServerProduct.Stobe:
                QueueBackgroundTask("Stobe version check", CheckStobeServerUpdatesAsync, StartupVersionCheckTimeout);
                break;
            case ServerProduct.Dialectic:
                QueueBackgroundTask("Dialectic version check", CheckDialecticServerUpdatesAsync, StartupVersionCheckTimeout);
                break;
        }
    }

    // --- Mod updates -----------------------------------------------------------------------

    /// <summary>
    /// A product is updated only when it is really installed. Update must never install a missing
    /// or broken product, so a not-installed, needs-repair or unknown state is always excluded.
    /// This is the single guard every mod update path funnels through.
    /// </summary>
    internal static bool ShouldUpdateProduct(ServerInstallState state)
    {
        return state == ServerInstallState.Installed;
    }

    internal static string BuildUpdateStageMarker(string stage)
    {
        return $"echo '{UpdateStageMarkerLine(stage)}' && ";
    }

    /// <summary>The marker line itself, for a stage the launcher runs rather than the update script.</summary>
    internal static string UpdateStageMarkerLine(string stage) => $"{UpdateStageMarkerPrefix}{stage}=====";

    /// <summary>Returns the stage named by an explicit update marker line, or null for ordinary output.</summary>
    internal static string? ParseUpdateStageMarker(string line)
    {
        var trimmed = line.Trim();
        if (string.Equals(trimmed, SharedComponentsMarker, StringComparison.Ordinal))
        {
            return UpdateStageShared;
        }

        if (!trimmed.StartsWith(UpdateStageMarkerPrefix, StringComparison.Ordinal)
            || !trimmed.EndsWith("=====", StringComparison.Ordinal)
            || trimmed.Length <= UpdateStageMarkerPrefix.Length + 5)
        {
            return null;
        }

        return trimmed[UpdateStageMarkerPrefix.Length..^5];
    }

    /// <summary>Git download chatter stays in the operations log; core and shared steps are console-worthy.</summary>
    internal static bool ShowUpdateStageOutput(string stage)
    {
        return stage is UpdateStageCore or UpdateStageShared;
    }

    /// <summary>
    /// Keeps the latest explicit error line of the current stage (fatal:, error:, E:, [ERROR], Permission denied),
    /// otherwise the latest non-empty line. Color codes are dropped first, so the core update's own colored
    /// [ERROR] summary, printed last, wins over an earlier error line it tolerated. This only picks evidence; it
    /// never decides the stage.
    /// </summary>
    internal static string? SelectUpdateFailureEvidence(string? current, string line)
    {
        var trimmed = RemoveAnsiEscapeSequences(line).Trim();
        if (trimmed.Length == 0)
        {
            return current;
        }

        var isError = trimmed.StartsWith("fatal:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("error:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("E:", StringComparison.Ordinal)
            || trimmed.StartsWith("[ERROR]", StringComparison.Ordinal)
            || trimmed.Contains("Permission denied", StringComparison.OrdinalIgnoreCase);
        if (isError)
        {
            return ErrorEvidencePrefix + trimmed;
        }

        return current is not null && current.StartsWith(ErrorEvidencePrefix, StringComparison.Ordinal)
            ? current
            : trimmed;
    }

    private const string ErrorEvidencePrefix = "\u0001";

    /// <summary>
    /// Core's update.sh also exits 75 while the Debian 13 fence stands, a refusal no lock wait ends; its own [ERROR]
    /// line tells it apart from another update holding the lock.
    /// </summary>
    internal static bool IsTrixieFenceRefusal(int exitCode, string? evidence) =>
        exitCode == DistroUpdateRunner.OtherUpdateRunningExitCode && evidence is not null
        && evidence.Contains("[ERROR] A Debian 13 upgrade is in progress", StringComparison.Ordinal);

    internal static string DescribeSystemUpdateFailure(string stage, int exitCode, string? evidence)
    {
        var stageText = stage switch
        {
            UpdateStageDownload => "while updating the distro checkout",
            UpdateStageCore => "during the core update",
            UpdateStageShared => "during the shared components update",
            UpdateStageDatabase => "during the PostgreSQL 17 database upgrade",
            UpdateStageOperatingSystem => "during the Debian Trixie system upgrade",
            UpdateStageRelease => "while recording the system release",
            _ => "while preparing the update"
        };
        string? reason = exitCode switch
        {
            75 when !IsTrixieFenceRefusal(exitCode, evidence) => "another distro update is already running",
            124 or 137 => "the update timed out",
            _ => evidence is null
                ? null
                : DiagnosticEvidenceService.Sanitize(evidence.TrimStart(ErrorEvidencePrefix[0]))
        };
        if (reason is { Length: > UpdateFailureEvidenceLimit })
        {
            reason = reason[..UpdateFailureEvidenceLimit] + "...";
        }

        var text = $" {stageText} (exit {exitCode})";
        text += reason is null ? "." : $": {reason.TrimEnd('.')}.";
        return text + " Full output: Logs\\launcher-operations.log.";
    }

    /// <summary>Core's opt-in, read by update.sh and update_gws, to keep local changes during the Trixie migration.</summary>
    internal const string CorePreserveLocalChanges = "DDISTRO_PRESERVE_LOCAL_CHANGES=1";

    /// <summary>
    /// The shared distro/components update always skips all three application servers: the server
    /// manager owns their repositories now, so update_gws only refreshes shared services. With
    /// <paramref name="preserveLocalChanges"/>, Core's <c>DDISTRO_PRESERVE_LOCAL_CHANGES=1</c> asks update_gws to keep
    /// local edits in the component repositories instead of resetting them. The update runs as dwemer through
    /// <c>runuser</c>, with no sudo between here and update_gws, so the assignment reaches it as a plain prefix.
    /// </summary>
    internal static string BuildSharedComponentsUpdateCommand(bool preserveLocalChanges = false)
    {
        return (preserveLocalChanges ? CorePreserveLocalChanges + " " : string.Empty) +
               "/usr/local/bin/update_gws --skip-herika --skip-stobe --skip-dialectic --skip-reign --skip-lorkhan";
    }

    /// <summary>
    /// Captures the exact branches displayed by the confirmation, before its modal dispatcher runs.
    /// </summary>
    internal static IReadOnlyList<(ServerManagerItemViewModel Product, ServerBranchChannel Branch)> SnapshotModUpdates(
        IReadOnlyList<ServerManagerItemViewModel> products)
    {
        return products
            .Where(product => ShouldUpdateProduct(product.State))
            .Select(product => (Product: product, Branch: product.SelectedBranchChannel))
            .ToArray();
    }

    /// <summary>
    /// Rechecks eligibility without changing the confirmed branches. The shared system update always
    /// runs first - so a distro whose mods are missing or whose status is unreadable still gets its
    /// core and shared components repaired - and its failure stops the batch, while an individual mod
    /// failure still allows the remaining mods. An empty eligible selection is a successful
    /// system-only update, never an error.
    /// </summary>
    /// <param name="refreshUpdates">
    /// Optional re-read of server status after the system stage. Recovery is the reason it exists: a
    /// mod that only became visible once the system update restored <c>ddistro_server</c> is still
    /// updated, on the branch the user confirmed when it was already known.
    /// </param>
    internal static async Task<bool> UpdateInstalledServersAsync(
        IReadOnlyList<(ServerManagerItemViewModel Product, ServerBranchChannel Branch)> confirmedUpdates,
        Func<Task<bool>> updateSystem,
        Func<ServerManagerItemViewModel, ServerBranchChannel, Task<bool>> updateMod,
        Func<Task<IReadOnlyList<(ServerManagerItemViewModel Product, ServerBranchChannel Branch)>>>? refreshUpdates = null)
    {
        if (!await updateSystem().ConfigureAwait(true))
        {
            return false;
        }

        var candidates = refreshUpdates is null
            ? confirmedUpdates
            : MergeConfirmedBranches(confirmedUpdates, await refreshUpdates().ConfigureAwait(true));

        var updates = candidates
            .Where(update => ShouldUpdateProduct(update.Product.State))
            .ToArray();

        var allSucceeded = true;
        foreach (var update in updates)
        {
            var succeeded = await updateMod(update.Product, update.Branch).ConfigureAwait(true);
            allSucceeded &= succeeded;
        }

        return allSucceeded;
    }

    /// <summary>
    /// Keeps the branch the user already approved for every product that was part of the
    /// confirmation, and accepts the currently selected branch only for products the post-system
    /// refresh discovered, which the confirmation could not have named.
    /// </summary>
    internal static IReadOnlyList<(ServerManagerItemViewModel Product, ServerBranchChannel Branch)> MergeConfirmedBranches(
        IReadOnlyList<(ServerManagerItemViewModel Product, ServerBranchChannel Branch)> confirmedUpdates,
        IReadOnlyList<(ServerManagerItemViewModel Product, ServerBranchChannel Branch)> refreshedUpdates)
    {
        return refreshedUpdates
            .Select(refreshed =>
            {
                var confirmed = confirmedUpdates.FirstOrDefault(update => update.Product == refreshed.Product);
                return confirmed.Product is null ? refreshed : confirmed;
            })
            .ToArray();
    }

    private static (string Progress, string Past, string Failure) DescribeOperation(ServerOperation operation)
    {
        return operation switch
        {
            ServerOperation.Install => ("Installing", "was installed", "install"),
            ServerOperation.Repair => ("Repairing", "was repaired", "repair"),
            _ => ("Updating", "was updated", "update")
        };
    }

    private enum ServerOperation
    {
        Install,
        Update,
        Repair
    }

    /// <summary>Skipped means the user chose to keep local edits, which is not a failure.</summary>
    internal enum ServerOperationOutcome
    {
        Succeeded,
        Skipped,
        Failed
    }
}
