using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using DwemerDistro.Launcher.Wpf.Services;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

/// <summary>
/// The Mirthwood: Echoes panel. Echoes ships its own package installer. A browser-capable release runs as an
/// ordinary DwemerDistro web page, which this panel starts through the release's root helper and opens in the
/// default browser, as for the other mods. Systemd distros and older releases keep the Windows companion.
/// The generic server controls never start or stop the Echoes backend.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const string EchoesTitle = MirthwoodEchoesService.ProductName;

    private MirthwoodEchoesService _echoesService = null!;
    private EchoesCompanion? _echoesCompanion;
    private bool _isEchoesBusy;
    private string _echoesStatusText = "Checking...";
    private string _echoesStatusColor = ServerManagerItemViewModel.CheckingColor;
    private string _selectedEchoesBranch = "Main";
    private bool _echoesBranchChosen;

    public AsyncRelayCommand OpenEchoesCommand { get; private set; } = null!;
    public RelayCommand ShowEchoesChangelogCommand { get; private set; } = null!;
    public AsyncRelayCommand InstallEchoesReleaseCommand { get; private set; } = null!;
    public AsyncRelayCommand InstallEchoesPackageCommand { get; private set; } = null!;
    public AsyncRelayCommand CheckEchoesPrerequisitesCommand { get; private set; } = null!;

    public string EchoesStatusText
    {
        get => _echoesStatusText;
        private set => SetProperty(ref _echoesStatusText, value);
    }

    public string EchoesStatusColor
    {
        get => _echoesStatusColor;
        private set => SetProperty(ref _echoesStatusColor, value);
    }

    public bool IsEchoesBusy
    {
        get => _isEchoesBusy;
        private set
        {
            if (SetProperty(ref _isEchoesBusy, value))
            {
                OnPropertyChanged(nameof(CanChooseEchoesRelease));
                RaiseEchoesCommandStates();
            }
        }
    }

    /// <summary>The release choice is locked while an Echoes operation runs, so its channel cannot change mid-install.</summary>
    public bool CanChooseEchoesRelease => !IsEchoesBusy;

    /// <summary>The release choices, as for the other Main/Beta servers: "Dev" is shown and announced as "Beta".</summary>
    public IReadOnlyList<string> EchoesBranches { get; } = ["Main", "Dev"];

    /// <summary>
    /// The channel the release install and update use. It starts at the installed companion's channel
    /// (Main when none or unknown) and then stays as chosen; it never changes on its own to find a release.
    /// </summary>
    public string SelectedEchoesBranch
    {
        get => _selectedEchoesBranch;
        set
        {
            // A binding echoing the current value is not a choice; only a real change stops following the install.
            if (SetProperty(ref _selectedEchoesBranch, value == "Dev" ? "Dev" : "Main"))
            {
                _echoesBranchChosen = true;
                RaiseEchoesReleaseText();
            }
        }
    }

    internal EchoesChannel SelectedEchoesChannel => ToEchoesChannel(_selectedEchoesBranch);

    internal static EchoesChannel ToEchoesChannel(string? branch) => branch == "Dev" ? EchoesChannel.Beta : EchoesChannel.Main;

    internal static string ToEchoesBranch(EchoesChannel channel) => channel == EchoesChannel.Beta ? "Dev" : "Main";

    /// <summary>The installed panel's release action, naming the selected channel.</summary>
    public string EchoesReleaseActionText => $"Update ECHOES to latest {MirthwoodEchoesService.ChannelLabel(SelectedEchoesChannel)}";

    public string EchoesReleaseHelpText => SelectedEchoesChannel == EchoesChannel.Beta
        ? "Download the newest published Beta prerelease of Mirthwood: Echoes and install it. Main releases are not used. Saves, settings and other mods are kept."
        : "Download the newest published Main release of Mirthwood: Echoes and install it. Beta prereleases are not used. Saves, settings and other mods are kept.";

    public bool IsEchoesInstalled => _echoesCompanion is not null;

    public bool ShowEchoesInstallActions => !IsEchoesInstalled;

    public bool ShowEchoesInstalledActions => IsEchoesInstalled;

    private void InitializeMirthwoodEchoes()
    {
        _echoesService = new MirthwoodEchoesService(_processRunner, _wsl);
        OpenEchoesCommand = new AsyncRelayCommand(OpenEchoesAsync, CanOpenEchoes);
        InstallEchoesReleaseCommand = new AsyncRelayCommand(() => InstallEchoesAsync(fromRelease: true), CanStartEchoesOperation);
        InstallEchoesPackageCommand = new AsyncRelayCommand(() => InstallEchoesAsync(fromRelease: false), CanStartEchoesOperation);
        CheckEchoesPrerequisitesCommand = new AsyncRelayCommand(CheckEchoesPrerequisitesAsync, CanStartEchoesOperation);
        ShowEchoesChangelogCommand = new RelayCommand(() => ShowModChangelog("ECHOES", SelectedEchoesChannel == EchoesChannel.Beta));
        RefreshEchoesCompanion(updateStatus: true);
    }

    /// <summary>
    /// The full distro write gate: no upgrade, distro update, component or server install, custom mod or
    /// assistant file change, and no exclusive maintenance. Opening counts too, because it starts the Echoes
    /// web runtime (or the companion starts its service) inside the distro.
    /// </summary>
    private bool IsEchoesDistroGateOpen() => IsComponentInteractionEnabled && !IsLiveFileMutationInProgress;

    private bool CanStartEchoesOperation() => !IsEchoesBusy && IsEchoesDistroGateOpen();

    private bool CanOpenEchoes() => !IsEchoesBusy && IsEchoesInstalled && IsEchoesDistroGateOpen();

    /// <summary>Selecting the Echoes panel rescans the companion folder, so installs or removals made elsewhere show.</summary>
    private void OnEchoesSelected()
    {
        if (_echoesService is null || IsEchoesBusy)
        {
            return;
        }

        RefreshEchoesCompanion(updateStatus: true);
    }

    private void RaiseEchoesCommandStates()
    {
        OpenEchoesCommand?.RaiseCanExecuteChanged();
        InstallEchoesReleaseCommand?.RaiseCanExecuteChanged();
        InstallEchoesPackageCommand?.RaiseCanExecuteChanged();
        CheckEchoesPrerequisitesCommand?.RaiseCanExecuteChanged();
    }

    private void SetEchoesStatus(string text, string color)
    {
        RunOnUi(() =>
        {
            EchoesStatusText = text;
            EchoesStatusColor = color;
        });
    }

    /// <summary>Reads the companion folder only; never starts WSL.</summary>
    private void RefreshEchoesCompanion(bool updateStatus)
    {
        var scan = _echoesService.ScanCompanions();
        _echoesCompanion = scan.Match;
        OnPropertyChanged(nameof(IsEchoesInstalled));
        OnPropertyChanged(nameof(ShowEchoesInstallActions));
        OnPropertyChanged(nameof(ShowEchoesInstalledActions));
        RaiseEchoesCommandStates();
        if (!updateStatus)
        {
            return;
        }

        if (scan.Match is { } companion)
        {
            if (!_echoesBranchChosen && companion.Channel is { } installedChannel)
            {
                SetInstalledEchoesBranch(installedChannel);
            }

            SetEchoesStatus(DescribeInstalledEchoes(companion), "LimeGreen");
        }
        else if (scan.OtherDistro is { } other)
        {
            SetEchoesStatus($"Installed for {other} only. Install here to use it with {_wsl.DistroName}.",
                ServerManagerItemViewModel.NeedsRepairColor);
        }
        else
        {
            SetEchoesStatus("Not installed", ServerManagerItemViewModel.NotInstalledColor);
        }
    }

    /// <summary>"Installed 0.9.0 (Main)", "Installed 0.9.0-beta.2 (Beta)", or "Installed" when the version is unreadable.</summary>
    internal static string DescribeInstalledEchoes(EchoesCompanion companion) =>
        DescribeEchoesRelease(companion) is { } release ? $"Installed {release}" : "Installed";

    /// <summary>"0.9.0 (Main)" or "0.9.0-beta.2 (Beta)"; null when the companion's version is unreadable.</summary>
    internal static string? DescribeEchoesRelease(EchoesCompanion companion) =>
        companion is { Release: { } release, Channel: { } channel }
            ? $"{release} ({MirthwoodEchoesService.ChannelLabel(channel)})"
            : null;

    /// <summary>Follows the installed channel without counting as the user's own choice.</summary>
    private void SetInstalledEchoesBranch(EchoesChannel channel)
    {
        if (SetProperty(ref _selectedEchoesBranch, ToEchoesBranch(channel), nameof(SelectedEchoesBranch)))
        {
            RaiseEchoesReleaseText();
        }
    }

    private void RaiseEchoesReleaseText()
    {
        OnPropertyChanged(nameof(EchoesReleaseActionText));
        OnPropertyChanged(nameof(EchoesReleaseHelpText));
    }

    internal static string DescribeMissingEchoesRelease(EchoesChannel channel) => channel == EchoesChannel.Beta
        ? "No published Beta release of Mirthwood: Echoes is available yet. Choose Main, or use Install from package… with a package you were given."
        : "No published Main release of Mirthwood: Echoes is available yet. Choose Beta, or use Install from package… with a package you were given.";

    private bool BeginEchoesOperation()
    {
        if (!CanStartEchoesOperation())
        {
            return false;
        }

        IsEchoesBusy = true;
        // Echoes changes the shared distro (system user, database, systemd unit), so it holds the same
        // gate as a component install: updates, server operations and exclusive maintenance wait for it.
        SetComponentsOperationInProgress(true);
        return true;
    }

    private void EndEchoesOperation()
    {
        SetComponentsOperationInProgress(false);
        IsEchoesBusy = false;
    }

    /// <summary>
    /// Opens the Echoes webpage in the default browser, as Open CHIM does for its server. A browser-capable
    /// release is started through its root helper (idempotent <c>web start</c>); DwemerDistro must be running,
    /// as for the other mods. Only a systemd distro or a pre-browser release falls back to the companion window,
    /// and only after the user agrees.
    /// </summary>
    private async Task OpenEchoesAsync()
    {
        if (!CanOpenEchoes())
        {
            return;
        }

        RefreshEchoesCompanion(updateStatus: false);
        if (_echoesCompanion is not { } companion)
        {
            RefreshEchoesCompanion(updateStatus: true);
            MessageBox.Show($"{EchoesTitle} is not installed for {_wsl.DistroName}. Install it first.", EchoesTitle,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Probe the page itself first, so a running page opens without touching the distro.
        if (await IsEchoesWebReadyAsync().ConfigureAwait(true))
        {
            OpenEchoesWebPage(companion);
            return;
        }

        if (!await EnsureDistroServerForEchoesAsync().ConfigureAwait(true))
        {
            return;
        }

        if (!BeginEchoesOperation())
        {
            return;
        }

        EchoesRuntimeCapability capability;
        EchoesWebStartResult? start = null;
        try
        {
            SetEchoesStatus("Starting the ECHOES webpage...", ServerManagerItemViewModel.BusyColor);
            capability = await _echoesService.GetRuntimeCapabilityAsync(_shutdownCts.Token).ConfigureAwait(true);
            if (capability.Kind == EchoesRuntimeKind.Browser)
            {
                start = await _echoesService.StartWebRuntimeAsync(_shutdownCts.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            LauncherLogService.Operation("Mirthwood: Echoes webpage start cancelled by launcher shutdown");
            return;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            capability = new EchoesRuntimeCapability(EchoesRuntimeKind.Unchecked, ex.Message);
        }
        finally
        {
            EndEchoesOperation();
            RefreshEchoesCompanion(updateStatus: true);
        }

        switch (capability.Kind)
        {
            case EchoesRuntimeKind.NotInstalled:
                ReportEchoesOpenProblem($"{EchoesTitle} is not installed inside {_wsl.DistroName}. Install or update ECHOES here, then open it again.");
                return;
            case EchoesRuntimeKind.Unchecked:
                ReportEchoesOpenProblem($"The {_wsl.DistroName} distro could not be checked for {EchoesTitle}" +
                                        (capability.Detail.Length == 0 ? "." : $": {capability.Detail}"));
                return;
            case EchoesRuntimeKind.Companion:
            case EchoesRuntimeKind.Systemd:
                OfferEchoesCompanion(companion, capability.Kind == EchoesRuntimeKind.Systemd);
                return;
        }

        switch (start!.Outcome)
        {
            case EchoesWebStartOutcome.Ready:
                break;
            case EchoesWebStartOutcome.Systemd:
                OfferEchoesCompanion(companion, systemd: true);
                return;
            case EchoesWebStartOutcome.CompanionSession:
                ReportEchoesOpenProblem($"A {EchoesTitle} companion window is running ECHOES. Close it, then open ECHOES again to use your browser.");
                return;
            default:
                ReportEchoesOpenProblem($"The {EchoesTitle} webpage could not be started" + (start.Detail.Length == 0 ? "." : $": {start.Detail}"));
                return;
        }

        // The helper waited for the page inside the distro; give Windows' loopback forwarding a moment as well.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (await IsEchoesWebReadyAsync().ConfigureAwait(true))
            {
                OpenEchoesWebPage(companion);
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        }

        ReportEchoesOpenProblem($"{EchoesTitle} started inside {_wsl.DistroName}, but {MirthwoodEchoesService.WebUiUrl} is not responding on Windows. Wait a few moments and try again.");
    }

    private async Task<bool> IsEchoesWebReadyAsync()
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        probe.CancelAfter(ServerWebPageProbeTimeout);
        return await MirthwoodEchoesService.IsWebRuntimeReadyAsync(_httpClient, probe.Token).ConfigureAwait(true);
    }

    private void OpenEchoesWebPage(EchoesCompanion companion)
    {
        try
        {
            _processRunner.OpenExternalUrl(MirthwoodEchoesService.WebUiUrl);
            SetEchoesStatus(DescribeInstalledEchoes(companion), "LimeGreen");
            AppendLog($"Opened the {EchoesTitle} webpage in your browser.{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ReportEchoesOpenProblem($"Windows could not open {MirthwoodEchoesService.WebUiUrl} in your browser: {ex.Message}");
        }
    }

    private void ReportEchoesOpenProblem(string message)
    {
        SetEchoesStatus("ECHOES could not be opened. See the console for details.", ServerManagerItemViewModel.NeedsRepairColor);
        AppendLog(message + Environment.NewLine, "yellow");
        MessageBox.Show(message, $"{EchoesTitle} Webpage", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// As for the other mods' webpages: DwemerDistro must be running. Offers to start it when it is stopped and
    /// waits, bounded, until it runs. Returns false when the user declines or the server does not come up.
    /// </summary>
    private async Task<bool> EnsureDistroServerForEchoesAsync()
    {
        if (IsServerRunning && !IsServerStarting)
        {
            return true;
        }

        var title = $"{EchoesTitle} Webpage";
        if (!ShouldOfferServerStart(IsServerRunning, IsServerStarting, StartServerCommand.CanExecute(null)))
        {
            MessageBox.Show("The Dwemer Distro server is starting. Wait a few moments, then open ECHOES again.",
                title, MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (MessageBox.Show(
                "The Dwemer Distro server is not running, so the ECHOES Webpage is unavailable.\n\nStart the server now?",
                title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return false;
        }

        StartServerCommand.Execute(null);
        AppendLog($"Waiting up to {ServerWebPageStartupTimeout.TotalSeconds:0} seconds for the Dwemer Distro server.{Environment.NewLine}");
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < ServerWebPageStartupTimeout)
        {
            await Task.Delay(ServerWebPageStartupPollInterval).ConfigureAwait(true);
            if (IsServerRunning && !IsServerStarting)
            {
                return true;
            }

            if (!IsServerStarting && !IsServerRunning)
            {
                break;
            }
        }

        AppendLog($"The Dwemer Distro server did not start, so the ECHOES Webpage was not opened.{Environment.NewLine}", "yellow");
        MessageBox.Show("The Dwemer Distro server did not start in time, so the ECHOES Webpage is unavailable.\n\nTry opening it again in a few minutes.",
            title, MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    /// <summary>
    /// Systemd distros and releases from before the browser page still run from the Windows companion window.
    /// The launcher opens it only when asked, and says how to get the browser page instead.
    /// </summary>
    private void OfferEchoesCompanion(EchoesCompanion companion, bool systemd)
    {
        var reason = systemd
            ? $"{_wsl.DistroName} runs systemd, so {EchoesTitle} runs from its Windows companion window there, not in your browser."
            : $"The installed {EchoesTitle} release opens only in its Windows companion window. Update ECHOES to open it in your browser.";
        SetEchoesStatus(DescribeInstalledEchoes(companion), "LimeGreen");
        AppendLog(reason + Environment.NewLine, "yellow");
        if (MessageBox.Show(reason + "\n\nOpen the companion window now?", EchoesTitle, MessageBoxButton.YesNo, MessageBoxImage.Question)
            == MessageBoxResult.Yes)
        {
            LaunchEchoesCompanion(companion);
        }
    }

    private void LaunchEchoesCompanion(EchoesCompanion companion)
    {
        var missing = MirthwoodEchoesService.CheckWindowsPrerequisites();
        if (missing.Count > 0)
        {
            ReportEchoesPrerequisites(missing, updateStatus: false);
            return;
        }

        try
        {
            var open = MirthwoodEchoesService.RunningCompanionDistros();
            // The companion is single-instance, so a start would only raise a window that may serve another
            // distro. Any owner that cannot be read, or differs, blocks the launch.
            if (FindEchoesOwnerConflict(open, _wsl.DistroName) is { } conflict)
            {
                var message = conflict == EchoesOwnerConflict.Unknown
                    ? $"A {EchoesTitle} window is already open, but the launcher could not tell which WSL distro it serves. " +
                      $"Close that window, then open {EchoesTitle} again."
                    : $"A {EchoesTitle} window for another WSL distro is already open. Close it, then open {EchoesTitle} again.";
                SetEchoesStatus("Another companion window is open. Close it, then try again.", ServerManagerItemViewModel.NeedsRepairColor);
                AppendLog(message + Environment.NewLine, "yellow");
                MessageBox.Show(message, EchoesTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var alreadyOpen = open.Count > 0;
            MirthwoodEchoesService.LaunchCompanion(companion);
            // Started is not ready: the companion still has to start its server.
            SetEchoesStatus(alreadyOpen ? "Bringing the companion window forward..." : "Opening the companion window...",
                ServerManagerItemViewModel.CheckingColor);
            AppendLog(alreadyOpen
                ? $"{EchoesTitle} is already open; bringing its window forward.{Environment.NewLine}"
                : $"Opening {EchoesTitle}. Its window starts and stops the Echoes server.{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            AppendLog($"{EchoesTitle} could not be opened: {ex.Message}{Environment.NewLine}", "red");
            MessageBox.Show($"{EchoesTitle} could not be opened.\n\n{ex.Message}", EchoesTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal enum EchoesOwnerConflict { OtherDistro, Unknown }

    /// <summary>Fails closed: an unreadable or blank owner counts as a conflict, as does another distro.</summary>
    internal static EchoesOwnerConflict? FindEchoesOwnerConflict(IReadOnlyList<string?> runningOwners, string distro)
    {
        if (runningOwners.Any(string.IsNullOrWhiteSpace))
        {
            return EchoesOwnerConflict.Unknown;
        }

        return runningOwners.Any(owner => !string.Equals(owner, distro, StringComparison.OrdinalIgnoreCase))
            ? EchoesOwnerConflict.OtherDistro
            : null;
    }

    private async Task CheckEchoesPrerequisitesAsync()
    {
        if (!BeginEchoesOperation())
        {
            return;
        }

        try
        {
            var result = await CheckEchoesInstallPrerequisitesAsync().ConfigureAwait(true);
            if (result is not null)
            {
                RefreshEchoesCompanion(updateStatus: true);
                AppendLog($"{EchoesTitle} server prerequisites are ready. {result.GameNote}{Environment.NewLine}", "green");
                MessageBox.Show($"Everything the {EchoesTitle} server needs is ready.\n\n{result.GameNote}", EchoesTitle,
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            // The launcher is closing and cancelled the check on purpose; that is not a failure to report.
            LauncherLogService.Operation("Mirthwood: Echoes prerequisite check cancelled by launcher shutdown");
        }
        finally
        {
            EndEchoesOperation();
        }
    }

    /// <summary>Server prerequisites and the optional game folder (null when absent or ambiguous).</summary>
    private sealed record EchoesReadiness(string? GameDirectory, bool Ambiguous, bool Systemd)
    {
        public string GameNote => GameDirectory is not null
            ? $"Mirthwood: {GameDirectory}"
            : Ambiguous
                ? "Several Mirthwood installations were found, so none was chosen. Echoes installs without the game; install it from one Steam library to play."
                : "Mirthwood is not installed. Echoes installs and opens without it, but you cannot play until the game is installed and Echoes is reinstalled.";
    }

    /// <summary>
    /// Returns readiness when every server prerequisite is met; otherwise reports what is missing.
    /// The game is optional and never blocks the server.
    /// </summary>
    private async Task<EchoesReadiness?> CheckEchoesInstallPrerequisitesAsync()
    {
        SetEchoesStatus("Checking prerequisites...", ServerManagerItemViewModel.BusyColor);
        var missing = new List<string>();
        var game = MirthwoodEchoesService.FindGame();
        var systemd = false;

        try
        {
            if (!await _wsl.DistroExistsAsync(_shutdownCts.Token).ConfigureAwait(true))
            {
                missing.Add($"The {_wsl.DistroName} distro is not installed. Run DwemerDistroInstaller.exe first.");
            }
            else
            {
                var linux = await _echoesService.CheckLinuxPrerequisitesAsync(_shutdownCts.Token).ConfigureAwait(true);
                if (linux.NeedsDotNet && await OfferEchoesDotNetInstallAsync().ConfigureAwait(true))
                {
                    SetEchoesStatus("Checking prerequisites...", ServerManagerItemViewModel.BusyColor);
                    linux = await _echoesService.CheckLinuxPrerequisitesAsync(_shutdownCts.Token).ConfigureAwait(true);
                }

                missing.AddRange(linux.Missing);
                systemd = linux.Systemd;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            missing.Add($"The {_wsl.DistroName} distro could not be checked: {ex.Message}");
        }

        if (missing.Count == 0)
        {
            return new EchoesReadiness(game.Directory, game.Ambiguous, systemd);
        }

        ReportEchoesPrerequisites(missing);
        return null;
    }

    /// <summary>
    /// Offers the .NET 10 Runtime component when it is the missing prerequisite. True when it was installed,
    /// so the caller checks again; false when declined or the installer failed (the check then reports it).
    /// </summary>
    private async Task<bool> OfferEchoesDotNetInstallAsync()
    {
        if (MessageBox.Show(
                $"{EchoesTitle} needs the .NET 10 ASP.NET Core Runtime in {_wsl.DistroName}.\n\nInstall the .NET 10 Runtime component now?",
                EchoesTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return false;
        }

        SetEchoesStatus("Installing the .NET 10 Runtime...", ServerManagerItemViewModel.BusyColor);
        return await InstallComponentInWindowAsync("dotnet").ConfigureAwait(true);
    }

    private void ReportEchoesPrerequisites(IReadOnlyList<string> missing, bool updateStatus = true)
    {
        if (updateStatus)
        {
            SetEchoesStatus("Missing prerequisites. See the console for details.", ServerManagerItemViewModel.ErrorColor);
        }

        AppendLog($"{EchoesTitle} needs:{Environment.NewLine}", "yellow");
        foreach (var item in missing)
        {
            AppendLog($"  - {item}{Environment.NewLine}", "yellow");
        }

        RunOnUi(() => MessageBox.Show(
            $"{EchoesTitle} cannot be installed or opened yet:\n\n• " + string.Join("\n• ", missing),
            EchoesTitle,
            MessageBoxButton.OK,
            MessageBoxImage.Warning));
    }

    private static string? PickEchoesPackage()
    {
        var dialog = new OpenFileDialog
        {
            Title = $"Choose a {EchoesTitle} server package",
            Filter = "Mirthwood: Echoes package (*.zip;Update-Server.ps1)|*.zip;Update-Server.ps1",
            CheckFileExists = true,
            Multiselect = false
        };

        return dialog.ShowDialog() == true ? Path.GetFullPath(dialog.FileName) : null;
    }

    /// <summary>Older full packages need both the game and systemd; say so instead of starting an install that fails.</summary>
    private static string? EchoesPackageUnsupported(EchoesPackage package, EchoesReadiness readiness) =>
        package.GameOptional ? null
        : readiness.GameDirectory is null ? "This Echoes package needs Mirthwood installed. Choose a newer package to install the server without the game."
        : !readiness.Systemd ? "This Echoes package needs systemd. Choose a newer package to install it in DwemerDistro."
        : null;

    private bool ConfirmEchoesInstall(EchoesChannel channel, string release, EchoesReadiness readiness, bool serverOnly)
    {
        var verb = IsEchoesInstalled ? "update" : "install";
        var version = $"{release} ({MirthwoodEchoesService.ChannelLabel(channel)})";
        var runningNote = MirthwoodEchoesService.IsCompanionRunning()
            ? "\n\nA companion window is open. Finish your session first, then use Open ECHOES after the companion closes."
            : string.Empty;
        var installedNote = _echoesCompanion is { } installed
            ? $"Installed now: {DescribeEchoesRelease(installed) ?? "unknown version"}.\n\n"
            : string.Empty;
        return MessageBox.Show(
            installedNote +
            $"This will {verb} {EchoesTitle} {version} using its own installer:\n\n" +
            $"• the Echoes server and its PostgreSQL database inside {_wsl.DistroName}" +
            (readiness.Systemd ? ", with its systemd service\n" : ", started by DwemerDistro (no systemd needed)\n") +
            "• the Mirthwood: Echoes desktop shortcut\n" +
            (readiness.GameDirectory is null ? $"• no game files. {readiness.GameNote}\n\n"
             : serverOnly ? $"• no game module: this server-only package cannot be played. Install the full package to play.\n\n"
             : $"• the game module in {readiness.GameDirectory} (managed by the Echoes server)\n\n") +
            "Saves, provider settings and other mods are kept." + runningNote + "\n\nContinue?",
            EchoesTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private async Task InstallEchoesAsync(bool fromRelease)
    {
        string? selected = null;
        if (!fromRelease)
        {
            selected = PickEchoesPackage();
            if (selected is null)
            {
                return;
            }
        }

        if (!BeginEchoesOperation())
        {
            return;
        }

        string? staging = null;
        var reported = false;
        try
        {
            var readiness = await CheckEchoesInstallPrerequisitesAsync().ConfigureAwait(true);
            if (readiness is null)
            {
                reported = true;
                return;
            }

            EchoesPackage package;
            if (fromRelease)
            {
                // The channel is fixed when the operation starts; a missing release never falls back to the other one.
                var channel = SelectedEchoesChannel;
                var label = MirthwoodEchoesService.ChannelLabel(channel);
                SetEchoesStatus($"Looking for a published {label} release...", ServerManagerItemViewModel.BusyColor);
                var release = await MirthwoodEchoesService.GetReleaseAsync(_httpClient, channel, _shutdownCts.Token).ConfigureAwait(true);
                if (release is null)
                {
                    var missing = DescribeMissingEchoesRelease(channel);
                    SetEchoesStatus($"No published {label} release yet.", ServerManagerItemViewModel.NotInstalledColor);
                    AppendLog(missing + Environment.NewLine, "yellow");
                    MessageBox.Show(missing, EchoesTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                    reported = true;
                    return;
                }

                if (!ConfirmEchoesInstall(release.Channel, release.Release, readiness, serverOnly: false))
                {
                    return;
                }

                staging = MirthwoodEchoesService.CreateStagingDirectory();
                SetEchoesStatus($"Downloading {release.Release} ({label})...", ServerManagerItemViewModel.BusyColor);
                AppendLog($"Downloading {release.AssetName}...{Environment.NewLine}");
                // The release download can take minutes; the shared 15-second client would cut it off.
                using var downloadClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(30) };
                var archive = await MirthwoodEchoesService.DownloadReleaseAsync(downloadClient, release, staging, _shutdownCts.Token).ConfigureAwait(true);
                SetEchoesStatus("Checking the package...", ServerManagerItemViewModel.BusyColor);
                var stagingFolder = Path.Combine(staging, "package");
                package = await Task.Run(() => MirthwoodEchoesService.ExtractPackage(archive, stagingFolder, _shutdownCts.Token)).ConfigureAwait(true);
                MirthwoodEchoesService.CheckPackageMatchesRelease(package, release);
            }
            else
            {
                SetEchoesStatus("Checking the package...", ServerManagerItemViewModel.BusyColor);
                if (selected!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    staging = MirthwoodEchoesService.CreateStagingDirectory();
                    var stagingFolder = Path.Combine(staging, "package");
                    package = await Task.Run(() => MirthwoodEchoesService.ExtractPackage(selected, stagingFolder, _shutdownCts.Token)).ConfigureAwait(true);
                }
                else
                {
                    package = MirthwoodEchoesService.ValidatePackage(Path.GetDirectoryName(selected)!);
                }

                if (EchoesPackageUnsupported(package, readiness) is { } unsupported)
                {
                    throw new InvalidDataException(unsupported);
                }

                if (!ConfirmEchoesInstall(package.Channel, package.Release, readiness, package.ServerOnly))
                {
                    return;
                }
            }

            var packageLabel = $"{package.Release} ({MirthwoodEchoesService.ChannelLabel(package.Channel)})";
            SetEchoesStatus($"Installing {packageLabel}...", ServerManagerItemViewModel.BusyColor);
            RequestConsole();
            AppendLog($"Installing {EchoesTitle} {packageLabel} into {_wsl.DistroName}...{Environment.NewLine}");
            LauncherLogService.Operation($"START Mirthwood: Echoes installer {packageLabel}; distro {_wsl.DistroName}");
            if (EchoesPackageUnsupported(package, readiness) is { } unsupportedPackage)
            {
                throw new InvalidDataException(unsupportedPackage);
            }

            var result = await _echoesService.RunInstallerAsync(package, readiness.GameDirectory, line => AppendLog(line), _shutdownCts.Token)
                .ConfigureAwait(true);
            LauncherLogService.Operation($"END Mirthwood: Echoes installer; exit code {result.ExitCode}");
            if (!result.Succeeded)
            {
                throw new IOException(DescribeEchoesInstallerFailure(result));
            }

            RefreshEchoesCompanion(updateStatus: true);
            if (!IsEchoesInstalled)
            {
                throw new IOException($"The installer finished, but no companion for {_wsl.DistroName} was found.");
            }

            SetInstalledEchoesBranch(package.Channel);
            // The distro starts the page with itself from this descriptor; a failure leaves Open ECHOES working.
            if (!await _echoesService.WriteAppServiceDescriptorAsync(_shutdownCts.Token).ConfigureAwait(true))
            {
                AppendLog($"{EchoesTitle} may not start with the distro until the next Core update: its start entry was not written.{Environment.NewLine}", "yellow");
            }

            reported = true;
            AppendLog($"{EchoesTitle} {packageLabel} is installed. Open ECHOES here or use the desktop shortcut.{Environment.NewLine}", "green");
            if (readiness.GameDirectory is null || package.ServerOnly)
            {
                AppendLog((package.ServerOnly && readiness.GameDirectory is not null
                    ? "This server-only package has no game module, so Start Game stays unavailable. Install the full package to play."
                    : readiness.GameNote) + Environment.NewLine, "yellow");
            }
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            // The launcher is closing and cancelled the check, download or extraction on purpose: no failure dialog.
            reported = true;
            LauncherLogService.Operation("Mirthwood: Echoes install cancelled by launcher shutdown");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or JsonException
                                       or UnauthorizedAccessException or InvalidOperationException or Win32Exception
                                       or TaskCanceledException)
        {
            reported = true;
            var message = ex is TaskCanceledException ? "The operation timed out or was cancelled." : ex.Message;
            SetEchoesStatus("Install failed. See the console for details.", ServerManagerItemViewModel.ErrorColor);
            AppendLog($"{EchoesTitle} install failed: {message}{Environment.NewLine}", "red");
            MessageBox.Show($"{EchoesTitle} was not installed.\n\n{message}", EchoesTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            MirthwoodEchoesService.DeleteStagingDirectory(staging);
            EndEchoesOperation();
            if (!reported)
            {
                RefreshEchoesCompanion(updateStatus: true);
            }
        }
    }

    internal static string DescribeEchoesInstallerFailure(Models.CommandResult result)
    {
        var lines = (result.StandardError + "\n" + result.StandardOutput)
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        var detail = lines.FirstOrDefault(line => line.StartsWith("Missing WSL prerequisite", StringComparison.Ordinal)
                                                  || line.StartsWith("Expected .NET runtime", StringComparison.Ordinal))
                     ?? lines.LastOrDefault();
        return detail is null
            ? $"The Echoes installer exited with code {result.ExitCode}."
            : $"The Echoes installer exited with code {result.ExitCode}: {detail}";
    }
}
