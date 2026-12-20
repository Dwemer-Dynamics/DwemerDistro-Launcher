using System.Text.Json;
using System.Windows;
using MessageBox = System.Windows.MessageBox;
using DwemerDistro.Launcher.Wpf.Services;
using DwemerDistro.Launcher.Wpf.Views;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

/// <summary>
/// Component installs and uninstalls in their own window instead of a terminal: choose, watch the steps, read the
/// result. Managed components and Core's installers ask nothing once the window has the choices; the old terminal flow
/// stays for distros whose Core cannot list modes and for the remaining interactive install scripts.
/// </summary>
public sealed partial class MainWindowViewModel
{
    // Core's own installers: they take their choices as arguments and never prompt.
    private static readonly HashSet<string> CoreInstallerComponents = ["cuda", "dotnet", "audiocpp", "higgs", "comfyui", "lmstudio"];
    // Gated Hugging Face models these components download.
    private static readonly HashSet<string> TokenComponents = ["chatterbox", "pockettts", "audiocpp"];
    private const string VerifyMarker = "=====MARKER:STAGE:verify=====";
    private const string CleanupMarker = "=====MARKER:STAGE:cleanup=====";

    private ComponentJobProgress? _componentJob;
    private ComponentJobWindow? _componentJobWindow;

    /// <summary>What <c>ddistro_component modes</c> reports for one managed component.</summary>
    internal sealed record ComponentModes(
        string Root, bool Installed, string? Recommended, string? Current, bool Enabled, IReadOnlyList<ComponentModeInfo> Modes);

    internal sealed record ComponentModeInfo(string Id, bool Fits, bool Gpu);

    /// <summary>The component's modes, or null when Core is too old to list them or could not read them.</summary>
    internal async Task<ComponentModes?> ReadComponentModesAsync(string componentKey)
    {
        try
        {
            var result = await _wsl.RunDistroAsUserAsync(LauncherConstants.DistroUser,
                ["/usr/local/bin/ddistro_component", "modes", componentKey]).ConfigureAwait(true);
            if (!result.Succeeded) return null;
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            if (!root.TryGetProperty("managed", out var managed) || !managed.GetBoolean()) return null;
            var modes = root.GetProperty("modes").EnumerateArray()
                .Select(mode => new ComponentModeInfo(mode.GetProperty("id").GetString()!, mode.GetProperty("fits").GetBoolean(),
                    mode.GetProperty("gpu").GetBoolean()))
                .ToList();
            return new ComponentModes(root.GetProperty("root").GetString()!, root.GetProperty("installed").GetBoolean(),
                root.GetProperty("recommended").GetString(), root.GetProperty("current").GetString(),
                root.GetProperty("enabled").GetBoolean(), modes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            LauncherLogService.Operation($"Component modes for {componentKey} could not be read: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>A player-facing name for a manifest mode id, such as small_gpu_en: "Small · English · GPU".</summary>
    internal static string DescribeComponentMode(string modeId)
    {
        var words = modeId.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(word => word switch
        {
            "gpu" => "GPU / CUDA",
            "cpu" => "CPU",
            "en" => "English",
            "es" => "Spanish",
            "lowvram" => "Low VRAM",
            "deepspeed" => "DeepSpeed",
            "skyrim" => "Skyrim-tuned",
            _ => char.ToUpperInvariant(word[0]) + word[1..]
        });
        return string.Join(" · ", words);
    }

    /// <summary>True when the job window can run this component's install without a terminal.</summary>
    private static bool UsesComponentWindow(string componentKey, bool managed) =>
        managed || CoreInstallerComponents.Contains(componentKey);

    /// <summary>
    /// Installs or reinstalls a component in its own window. Returns true when it finished and verified. Falls back
    /// to the terminal installer on an older Core and for the remaining interactive install scripts.
    /// </summary>
    public async Task<bool> InstallComponentInWindowAsync(string componentKey)
    {
        if (ActivateRunningComponentJob()) return false;
        var definition = GetComponentInstallDefinition(componentKey);
        var route = await DistroSetupService.GetComponentInstallRouteAsync(_wsl, componentKey).ConfigureAwait(true);
        if (route == DistroSetupService.ComponentInstallRoute.Unknown)
        {
            MessageBox.Show(
                $"Could not check how to install {definition.DisplayName}: the distro did not answer. Start DwemerDistro and try again.",
                "Install Component", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var managed = route == DistroSetupService.ComponentInstallRoute.Managed;
        var modes = managed ? await ReadComponentModesAsync(componentKey).ConfigureAwait(true) : null;
        if (!UsesComponentWindow(componentKey, managed) || managed && modes is null)
        {
            return await InstallComponentAsync(componentKey).ConfigureAwait(true);
        }

        var installed = modes?.Installed ?? await IsComponentInstalledAsync(definition).ConfigureAwait(true);
        var progress = new ComponentJobProgress(
            definition.DisplayName,
            $"{(installed ? "Reinstall" : "Install")} {definition.DisplayName}",
            managed
                ? "Installs a tested, pinned version. Your voices, models and settings are kept."
                : "Runs DwemerDistro's installer for this component.",
            installed ? "Reinstall" : "Install");
        if (componentKey != "comfyui") progress.OfferTerminal();
        if (modes is not null)
        {
            var label = componentKey == "localwhisper" ? "Model and language" : "Run on";
            var selected = modes.Installed ? modes.Current ?? modes.Recommended : modes.Recommended;
            progress.SetOptions(label, modes.Modes.Where(mode => mode.Fits).Select(mode =>
                new ComponentJobOption(mode.Id, DescribeComponentMode(mode.Id),
                    mode.Gpu ? "Uses your NVIDIA GPU." : "No GPU needed.", mode.Id == modes.Recommended)), selected);
            progress.OfferStartOption(!modes.Installed || modes.Enabled);
        }
        else if (componentKey == "comfyui")
        {
            await SetComfyOptionsAsync(progress, installed, configure: false);
            progress.OfferStartOption(installed && (await _wsl.RunDistroAsUserAsync(LauncherConstants.DistroUser,
                ["test", "-f", "/home/dwemer/ComfyUI/.enabled"])).Succeeded);
        }
        else if (componentKey == "higgs")
        {
            List<ComponentJobOption> models =
            [
                new("full", "Higgs — Full", "Best quality. Needs more VRAM.", false),
                new("q8", "Higgs — Compact (Q8)", "About 5.1 GB download. Uses less VRAM.", true)
            ];
            if (installed) models.Add(new("keep", "Keep the current model", "Rebuilds the service only.", false));
            progress.SetOptions("Model", models, installed ? "keep" : "q8");
            progress.OfferStartOption(false);
        }
        else if (componentKey == "audiocpp")
        {
            progress.OfferStartOption(true);
        }
        if (TokenComponents.Contains(componentKey) && !await HasHuggingFaceTokenAsync().ConfigureAwait(true))
        {
            progress.RequireToken();
        }
        if (componentKey == "minime") progress.SetNotice("Also turn on MINIME_T5 in the CHIM configuration wizard.");
        if (componentKey is "audiocpp" or "higgs")
            progress.SetNotice("Needs CUDA. Install CUDA from Components first if it is missing.");

        ShowComponentJob(progress);
        if (!await progress.Confirmation.ConfigureAwait(true))
        {
            return progress.TerminalChosen && await InstallComponentAsync(componentKey).ConfigureAwait(true);
        }
        if (!await _componentInstallGate.WaitAsync(0).ConfigureAwait(true))
        {
            progress.Finish(false, "Another component job is running", "Wait for it to finish, then try again.");
            return false;
        }

        try
        {
            if (progress.NeedsToken)
            {
                var saved = await new HuggingFaceTokenService(_wsl).SaveTokenAsync(progress.NewToken.Trim()).ConfigureAwait(true);
                if (!saved.Succeeded)
                {
                    progress.Finish(false, "The Hugging Face token was not saved", HuggingFaceTokenService.BuildErrorText(saved));
                    return false;
                }
            }

            var job = managed
                ? ManagedWindowDefinition(componentKey, definition.DisplayName, progress.SelectedOptionId!, progress.StartWithDistro,
                    modes!.Root, wasOff: modes.Installed && !modes.Enabled)
                : CoreInstallerWindowDefinition(definition, progress.SelectedOptionId, progress.StartWithDistro);
            AddInstallSteps(progress, managed, componentKey);
            // The steps exist only once the setup is confirmed, so the first one starts here, not in Confirm.
            progress.Begin(progress.Steps[0]);
            LauncherLogService.Operation($"START component installer (window): {definition.DisplayName}; log {definition.LogPath}");
            AppendLog($"Installing {definition.DisplayName}. Log: {definition.LogPath}{Environment.NewLine}");
            var script = "export DWEMER_COMPONENT_INSTALL_NO_PAUSE=1\n" + BuildComponentInstallWrapper(job);
            var result = await RunComponentJobAsync(progress, script).ConfigureAwait(true);
            var succeeded = result?.ExitCode == 0;
            LauncherLogService.Operation(
                $"END component installer (window): {definition.DisplayName}; exit code {result?.ExitCode.ToString() ?? "stopped"}");
            AppendLog($"{definition.DisplayName} install {(succeeded ? "finished" : "did not finish")}.{Environment.NewLine}",
                succeeded ? "green" : "red");
            if (succeeded)
            {
                progress.Finish(true, $"{definition.DisplayName} is installed",
                    progress.ShowsStartOption
                        ? progress.StartWithDistro ? "It starts with DwemerDistro." : "It does not start with DwemerDistro."
                        : "Ready to use.");
            }
            else
            {
                progress.Finish(false, progress.StopRequested ? "The install was stopped" : "The install did not finish",
                    (managed && installed ? "Your previous version still works; nothing was replaced. " : string.Empty) +
                    $"{FailureReason(result, progress)}Full log: {definition.LogPath}");
            }
            ShowComponentJob(progress);
            return succeeded;
        }
        finally
        {
            _componentInstallGate.Release();
        }
    }

    /// <summary>Uninstalls a component in its own window, asking there whether to keep its data.</summary>
    public async Task<bool> UninstallComponentInWindowAsync(string componentKey)
    {
        if (ActivateRunningComponentJob()) return false;
        var displayName = GetComponentInstallDefinition(componentKey).DisplayName;
        var managed = await IsManagedComponentAsync(componentKey).ConfigureAwait(true);
        if (!managed && !await CoreUninstallsAsync(componentKey).ConfigureAwait(true))
        {
            MessageBox.Show($"Update DwemerDistro to uninstall {displayName} cleanly.", "Uninstall Component",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        var summary = componentKey switch
        {
            "cuda" => "Removes the CUDA toolkit. Uninstall Pocket-TTS (GPU / audio.cpp), Higgs TTS 3 and llama.cpp first; " +
                      "the other components bring their own CUDA libraries.",
            "dotnet" => ".NET mod servers such as Mirthwood: Echoes stop working until it is installed again.",
            "comfyui" => "Stops ComfyUI and removes its application and Python environment.",
            _ when managed => "Removes its Python environment, downloaded models and service files.",
            _ => "Removes its program files and downloaded models."
        };
        var progress = new ComponentJobProgress(displayName, $"Uninstall {displayName}", summary, "Uninstall");
        var keeps = managed
            ? await ManagedUninstallKeepsAsync(componentKey).ConfigureAwait(true)
            : await CoreUninstallKeepsAsync(componentKey).ConfigureAwait(true);
        if (keeps.Length > 0)
        {
            progress.SetOptions("Your data", [
                new ComponentJobOption("keep", "Keep my data", $"Keeps {keeps} for a later install.", false),
                new ComponentJobOption("remove", "Remove everything", $"Also deletes {keeps}.", false)
            ], "keep");
        }
        progress.HideStop();

        ShowComponentJob(progress);
        if (!await progress.Confirmation.ConfigureAwait(true)) return false;
        if (!await _componentInstallGate.WaitAsync(0).ConfigureAwait(true))
        {
            progress.Finish(false, "Another component job is running", "Wait for it to finish, then try again.");
            return false;
        }

        try
        {
            var keepData = keeps.Length > 0 && progress.SelectedOptionId == "keep";
            List<string> arguments = managed
                ? ["/usr/local/bin/ddistro_component", "uninstall", componentKey]
                : [CoreUninstallPath, componentKey];
            // Without a question Core keeps its default (the component's data folders), so nothing is lost unasked.
            if (managed && keeps.Length > 0 && !keepData) arguments.Add("--remove-data");
            else if (!managed && keepData) arguments.Add("--keep-data");
            progress.AddStep("Stop the service");
            progress.AddStep("Remove the program", "Removed", "Kept", "is uninstalled", "Removing");
            progress.Begin(progress.Steps[0]);
            LauncherLogService.Operation($"START component uninstall (window): {displayName}; keep data {keepData}");
            var result = await _wsl.RunDistroAsUserAsync("root", arguments, line => RunOnUi(() => progress.ReportLine(line)))
                .ConfigureAwait(true);
            LauncherLogService.Operation($"END component uninstall (window): {displayName}; exit code {result.ExitCode}");
            AppendLog($"{displayName} uninstall exited with code {result.ExitCode}.{Environment.NewLine}",
                result.ExitCode == 0 ? "green" : "red");
            if (result.ExitCode == 0)
                progress.Finish(true, $"{displayName} is uninstalled", keepData ? $"Kept {keeps}." : "Its files were removed.");
            else
                progress.Finish(false, $"{displayName} was not uninstalled", FailureReason(result, progress));
            ShowComponentJob(progress);
            return result.ExitCode == 0;
        }
        finally
        {
            _componentInstallGate.Release();
        }
    }

    /// <summary>Brings a running job's window back instead of starting a second job; true when one is running.</summary>
    private bool ActivateRunningComponentJob()
    {
        var open = _componentJob is { IsRunning: true } ||
                   _componentJob is { IsSetup: true } && _componentJobWindow is { IsClosed: false };
        if (!open) return false;
        ShowComponentJob(_componentJob!);
        return true;
    }

    private void ShowComponentJob(ComponentJobProgress progress)
    {
        if (_componentJob == progress && _componentJobWindow is { IsClosed: false } window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            return;
        }
        _componentJob = progress;
        _componentJobWindow = ComponentJobWindow.Open(progress);
    }

    /// <summary>Runs the job hidden as root; Stop cancels it and its processes. Null when it was stopped.</summary>
    private async Task<Models.CommandResult?> RunComponentJobAsync(ComponentJobProgress progress, string script)
    {
        try
        {
            return await DistroUpdateRunner.RunRootJobAsync(_wsl, script, text => RunOnUi(() => progress.ReportLine(text)),
                progress.Cancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<bool> HasHuggingFaceTokenAsync()
    {
        var result = await _wsl.RunDistroAsUserAsync(LauncherConstants.DistroUser,
            ["test", "-s", HuggingFaceTokenService.TokenPath]).ConfigureAwait(true);
        return result.Succeeded;
    }

    private async Task<bool> IsComponentInstalledAsync(ComponentInstallDefinition definition)
    {
        var result = await _wsl.RunBashAsync(definition.VerificationScript, user: "root", loginShell: false).ConfigureAwait(true);
        return result.Succeeded;
    }

    /// <summary>Core's ERROR line when there is one, else the exit code; always ends with a space.</summary>
    private static string FailureReason(Models.CommandResult? result, ComponentJobProgress progress)
    {
        if (result is null) return string.Empty;
        var error = (result.StandardError + "\n" + result.StandardOutput)
            .Split('\n')
            .Select(line => line.Trim())
            .LastOrDefault(line => line.Contains("] ERROR: ", StringComparison.Ordinal));
        if (error is not null) return error[(error.IndexOf("] ERROR: ", StringComparison.Ordinal) + 9)..] + " ";
        if (progress.InstallerFailureText.Length > 0) return progress.InstallerFailureText + " ";
        return $"It stopped with exit code {result.ExitCode}; see Show details. ";
    }

    private static void AddInstallSteps(ComponentJobProgress progress, bool managed, string componentKey)
    {
        if (componentKey == "comfyui")
        {
            progress.AddStep("Get the pinned ComfyUI version", "Preparing ComfyUI");
            progress.AddStep("Install Python dependencies", "Installing Python dependencies");
            progress.AddStep("Check NVIDIA GPU", "Checking NVIDIA GPU");
            if (progress.SelectedOptionId == "klein")
                progress.AddStep("Download and verify models", "Downloading diffusion_models/", "Downloading text_encoders/", "Downloading vae/", "Verifying ");
        }
        else if (managed)
        {
            progress.AddStep("Get the pinned version", "Fetching", "Cloning", "Reusing the data");
            progress.AddStep("Install system packages", "Installing system packages");
            progress.AddStep("Download models", "Downloading");
            progress.AddStep("Build the Python environment", "Preparing Python", "Building the", "own package");
            progress.AddStep("Run the smoke test", "Running the smoke test", "post-install step");
            progress.AddStep("Finish", "is installed", "is up to date", "Switching", "stays disabled",
                "starts with DwemerDistro", "does not start with DwemerDistro");
        }
        else
        {
            progress.AddStep("Run the installer");
        }
        progress.AddStep("Verify the install", VerifyMarker);
        progress.AddStep("Clean up downloads", CleanupMarker);
    }

    /// <summary>
    /// A managed install or update at the chosen mode, then the chosen startup: an install that was off is switched on
    /// only when the player asks, so it never starts a service they turned off.
    /// </summary>
    private static ComponentInstallDefinition ManagedWindowDefinition(
        string componentKey, string displayName, string mode, bool startWithDistro, string root, bool wasOff)
    {
        var managed = ManagedComponentInstallDefinition(componentKey, displayName);
        // An install that was off stays off through the update, however it was turned off; switch it on when asked.
        var enableTest = wasOff ? "true" : $"[ -e {root}/.disabled ]";
        var startup = startWithDistro
            ? $"if {enableTest}; then /usr/local/bin/ddistro_component enable {componentKey} || status=$?; fi"
            : $"/usr/local/bin/ddistro_component disable {componentKey} || status=$?";
        var script = NormalizeNewlines(managed.InstallScript)
            .Replace($"/usr/local/bin/ddistro_component update {componentKey}\n",
                $"/usr/local/bin/ddistro_component update {componentKey} --mode {mode}\n", StringComparison.Ordinal)
            .Replace($"/usr/local/bin/ddistro_component install {componentKey}\n",
                $"/usr/local/bin/ddistro_component install {componentKey} --mode {mode}\n", StringComparison.Ordinal)
            .Replace("status=$?\n", $"status=$?\nif [ \"$status\" -eq 0 ]; then\n    {startup}\nfi\n", StringComparison.Ordinal);
        return managed with { InstallScript = script };
    }

    // Raw string literals carry the source file's CRLF on a Windows checkout; the edits above match LF only.
    private static string NormalizeNewlines(string script) => script.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>Core's installer with the window's choices: the Higgs model, and whether it starts with the distro.</summary>
    private static ComponentInstallDefinition CoreInstallerWindowDefinition(
        ComponentInstallDefinition definition, string? option, bool startWithDistro)
    {
        return definition.Key switch
        {
            "comfyui" => definition with
            {
                InstallScript = definition.InstallScript.Replace("install base keep",
                    $"install {option ?? "keep"} {(startWithDistro ? "enable" : "disable")}", StringComparison.Ordinal)
            },
            "higgs" => definition with
            {
                InstallScript = NormalizeNewlines(definition.InstallScript).Replace("install_higgs_tts auto ask",
                    $"install_higgs_tts auto {option ?? "keep"}", StringComparison.Ordinal) +
                    (startWithDistro ? "\nrunuser -u dwemer -- /home/dwemer/higgs-tts/service.sh enable" : string.Empty)
            },
            "audiocpp" => definition with
            {
                InstallScript = AudioCppInstallScript(startWithDistro),
                VerificationScript = "[ -x /home/dwemer/audio.cpp/build/bin/audiocpp_server ]" +
                    (startWithDistro ? " && [ -e /home/dwemer/audio.cpp/start.sh ]" : string.Empty)
            },
            _ => definition
        };
    }
}
