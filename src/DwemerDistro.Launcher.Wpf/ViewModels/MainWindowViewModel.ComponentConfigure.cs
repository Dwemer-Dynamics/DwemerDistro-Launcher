using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DwemerDistro.Launcher.Wpf.Services;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

/// <summary>How a configure window ended, so Components knows whether to fall back, refresh or report.</summary>
internal enum ComponentConfigureOutcome
{
    NotSupported,
    Cancelled,
    Terminal,
    Applied,
    Failed
}

/// <summary>
/// Component configuration in a window instead of a conf.sh terminal menu: the run mode or model, startup, and the
/// OmniVoice language, plus quick actions. Components it does not cover keep their terminal menu.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const string OmniVoiceRoot = "/home/dwemer/omnivoice-tts";
    private const string HiggsRoot = "/home/dwemer/higgs-tts";
    private const string ModeMarker = "=====MARKER:STAGE:mode=====";
    private const string ModelMarker = "=====MARKER:STAGE:model=====";
    private const string LanguageMarker = "=====MARKER:STAGE:language=====";
    private const string StartupMarker = "=====MARKER:STAGE:startup=====";

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,15}\z")]
    private static partial Regex LanguageIdRegex();

    /// <summary>The start scripts or config files a component folder offers, and the one its switch link points at.</summary>
    internal sealed record LinkedScripts(string Root, string Link, IReadOnlyList<string> Files, string? Current);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
    private static partial Regex LinkedFileRegex();

    /// <summary>
    /// Configures a component in its window; NotSupported means the caller opens its terminal menu. Managed
    /// components use Core's modes; other installs whose switch is a start-*.sh or config-*.yaml link use those files.
    /// </summary>
    internal async Task<ComponentConfigureOutcome> ConfigureComponentInWindowAsync(
        string componentKey, string title, string basePath, string kind)
    {
        if (ActivateRunningComponentJob()) return ComponentConfigureOutcome.Cancelled;
        ComponentModes? modes = null;
        LinkedScripts? linked = null;
        if (componentKey is not ("audiocpp" or "higgs" or "comfyui"))
        {
            modes = await ReadComponentModesAsync(componentKey).ConfigureAwait(true);
            if (modes is not { Installed: true })
            {
                if (componentKey == "minimev2") return ComponentConfigureOutcome.NotSupported;
                // A managed install whose modes could not be read (offline, older Core) needs Core to switch its
                // environment, so it keeps the terminal menu rather than a bare relink.
                if (modes is null && await IsManagedComponentAsync(componentKey).ConfigureAwait(true))
                    return ComponentConfigureOutcome.NotSupported;
                modes = null;
                linked = await ReadLinkedScriptsAsync(basePath, kind).ConfigureAwait(true);
                if (linked is null) return ComponentConfigureOutcome.NotSupported;
            }
        }

        var progress = new ComponentJobProgress(title, $"Configure {title}",
            "Changes apply now. Turning startup off also stops it and frees its memory.", "Apply");
        if (componentKey is not ("minimev2" or "comfyui")) progress.OfferTerminal();
        bool enabled;
        if (modes is not null)
        {
            enabled = modes.Enabled;
            var fitting = modes.Modes.Where(mode => mode.Fits || mode.Id == modes.Current).ToList();
            if (fitting.Count > 1)
            {
                progress.SetOptions(componentKey == "localwhisper" ? "Model and language" : "Run on", fitting.Select(mode =>
                    new ComponentJobOption(mode.Id, DescribeComponentMode(mode.Id),
                        mode.Gpu ? "Uses your NVIDIA GPU." : "No GPU needed.", mode.Id == modes.Recommended)), modes.Current);
            }
        }
        else if (linked is not null)
        {
            enabled = linked.Current is not null;
            if (linked.Files.Count > 1)
            {
                progress.SetOptions(linked.Link == "config.yaml" ? "Model and language" : "Run on",
                    linked.Files.Select(file => new ComponentJobOption(file, DescribeLinkedFile(file), string.Empty, false)),
                    linked.Current ?? linked.Files[0]);
            }
        }
        else
        {
            var marker = componentKey == "comfyui" ? "/home/dwemer/ComfyUI/.enabled" : componentKey == "higgs" ? $"{HiggsRoot}/.enabled" : "/home/dwemer/audio.cpp/start.sh";
            enabled = (await _wsl.RunDistroAsUserAsync(LauncherConstants.DistroUser, ["test", "-e", marker]).ConfigureAwait(true))
                .Succeeded;
        }
        progress.OfferStartOption(enabled);

        string? activeLanguage = null;
        switch (componentKey)
        {
            case "comfyui":
                await SetComfyOptionsAsync(progress, true, configure: true);
                foreach (var verb in new[] { "Start", "Stop", "Restart" })
                {
                    progress.AddAction(verb, async () =>
                    {
                        var result = await _wsl.RunDistroAsUserAsync(LauncherConstants.DistroUser,
                            ["/usr/local/bin/ddistro_comfyui", verb.ToLowerInvariant()],
                            line => RunOnUi(() => progress.ReportLine(line)));
                        progress.ActionMessage = result.Succeeded ? $"{verb} completed." : $"{verb} failed. See Show details.";
                    });
                }
                progress.AddAction("Open Web UI", () =>
                {
                    _processRunner.OpenExternalUrl("http://127.0.0.1:8188/");
                    return Task.CompletedTask;
                });
                break;
            case "higgs":
                progress.SetOptions("Model", [
                    new ComponentJobOption("keep", "Keep the current model", string.Empty, false),
                    new ComponentJobOption("full", "Higgs — Full", "Best quality. Needs more VRAM.", false),
                    new ComponentJobOption("q8", "Higgs — Compact (Q8)", "About 5.1 GB download. Uses less VRAM.", false)
                ], "keep");
                progress.AddAction("Start", () => RunHiggsServiceAsync(progress, "start", "Higgs is running."));
                progress.AddAction("Stop and free GPU memory", () => RunHiggsServiceAsync(progress, "stop", "Higgs is stopped."));
                break;
            case "omnivoice":
                activeLanguage = await LoadOmniVoiceLanguagesAsync(progress).ConfigureAwait(true);
                progress.AddAction("Open voice tools", () => OpenOmniVoicePanelAsync(progress));
                progress.AddAction("Run doctor", () => RunOmniVoiceDoctorAsync(progress));
                break;
            case "pipertts":
                progress.AddAction("Open voice folder", () =>
                {
                    OpenPiperVoicesFolderCommand.Execute(null);
                    return Task.CompletedTask;
                });
                break;
            case "minime":
                progress.SetNotice("Also turn on MINIME_T5 in the CHIM configuration wizard.");
                break;
        }

        ShowComponentJob(progress);
        if (!await progress.Confirmation.ConfigureAwait(true))
        {
            return progress.TerminalChosen ? ComponentConfigureOutcome.Terminal : ComponentConfigureOutcome.Cancelled;
        }

        if (componentKey == "comfyui" && progress.NeedsToken)
        {
            var saved = await new HuggingFaceTokenService(_wsl).SaveTokenAsync(progress.NewToken.Trim());
            if (!saved.Succeeded)
            {
                progress.Finish(false, "The Hugging Face token was not saved", HuggingFaceTokenService.BuildErrorText(saved));
                return ComponentConfigureOutcome.Failed;
            }
        }
        var script = linked is null
            ? BuildConfigureScript(componentKey, progress, modes, enabled, activeLanguage)
            : BuildLinkedConfigureScript(progress, linked);
        if (script.Length == 0)
        {
            progress.Finish(true, "Nothing changed", "The settings were already as chosen.");
            return ComponentConfigureOutcome.Applied;
        }
        if (!await _componentInstallGate.WaitAsync(0).ConfigureAwait(true))
        {
            progress.Finish(false, "Another component job is running", "Wait for it to finish, then try again.");
            return ComponentConfigureOutcome.Failed;
        }

        try
        {
            LauncherLogService.Operation($"START component configure (window): {title}");
            var result = await RunComponentJobAsync(progress, script).ConfigureAwait(true);
            var succeeded = result?.ExitCode == 0;
            LauncherLogService.Operation(
                $"END component configure (window): {title}; exit code {result?.ExitCode.ToString() ?? "stopped"}");
            AppendLog($"{title} configuration {(succeeded ? "applied" : "did not finish")}.{Environment.NewLine}",
                succeeded ? "green" : "red");
            if (succeeded)
            {
                progress.Finish(true, "Saved", progress.ShowsStartOption && !progress.StartWithDistro && enabled
                    ? $"{title} is stopped and does not start with DwemerDistro."
                    : $"{title} uses the new settings.");
            }
            else
            {
                progress.Finish(false, progress.StopRequested ? "Stopped" : "The changes did not finish",
                    FailureReason(result, progress));
            }
            ShowComponentJob(progress);
            return succeeded ? ComponentConfigureOutcome.Applied : ComponentConfigureOutcome.Failed;
        }
        finally
        {
            _componentInstallGate.Release();
        }
    }

    /// <summary>
    /// The root script for the changed settings only, each part behind a marker that begins its step; empty when
    /// nothing changed. Mode changes go through ddistro_component, which relinks without rebuilding when it can.
    /// </summary>
    private static string BuildConfigureScript(
        string componentKey, ComponentJobProgress progress, ComponentModes? modes, bool enabled, string? activeLanguage)
    {
        var script = new StringBuilder("set -e\n");
        var changed = false;
        var mode = progress.SelectedOptionId;
        if (modes is not null && mode is not null && mode != modes.Current)
        {
            progress.AddStep("Switch to " + DescribeComponentMode(mode), ModeMarker);
            script.Append($"echo '{ModeMarker}'\n/usr/local/bin/ddistro_component update {componentKey} --mode {mode}\n");
            changed = true;
        }
        if (componentKey == "comfyui" && mode == "klein")
        {
            progress.AddStep("Download and verify FLUX.2 Klein", ModelMarker);
            script.Append($"echo '{ModelMarker}'\nrunuser -u dwemer -- /usr/local/bin/ddistro_comfyui models\n");
            changed = true;
        }
        if (componentKey == "higgs" && mode is "full" or "q8")
        {
            progress.AddStep("Download and build the new model", ModelMarker);
            script.Append($"echo '{ModelMarker}'\n{HiggsRoot}/service.sh stop || true\n/usr/local/bin/install_higgs_tts auto {mode}\n");
            changed = true;
        }
        if (componentKey == "omnivoice" && progress.SelectedChoice?.Id is { } language && language != activeLanguage
            && LanguageIdRegex().IsMatch(language))
        {
            progress.AddStep("Set the language to " + progress.SelectedChoice.Title, LanguageMarker);
            script.Append($"echo '{LanguageMarker}'\nrunuser -u dwemer -- bash -c 'cd {OmniVoiceRoot} && " +
                $"venv/bin/python omnivoice_cli.py set-language \"$1\" --live-if-running' _ {language}\n");
            changed = true;
        }
        if (progress.StartWithDistro != enabled)
        {
            progress.AddStep(progress.StartWithDistro ? "Start with DwemerDistro" : "Stop and turn startup off", StartupMarker);
            script.Append($"echo '{StartupMarker}'\n");
            script.Append((componentKey, progress.StartWithDistro) switch
            {
                ("comfyui", true) => "runuser -u dwemer -- /usr/local/bin/ddistro_comfyui enable\n",
                ("comfyui", false) => "runuser -u dwemer -- /usr/local/bin/ddistro_comfyui disable\n",
                ("higgs", true) => $"runuser -u dwemer -- {HiggsRoot}/service.sh enable\n",
                ("higgs", false) => $"{HiggsRoot}/service.sh disable\n",
                ("audiocpp", true) => "ln -sfn /home/dwemer/audio.cpp/start-audiocpp-pockettts.sh /home/dwemer/audio.cpp/start.sh\n" +
                                      "chown -h dwemer:dwemer /home/dwemer/audio.cpp/start.sh\nrm -f /home/dwemer/pocket-tts/start.sh\n",
                ("audiocpp", false) => "rm -f /home/dwemer/audio.cpp/start.sh\npkill -u dwemer -f /home/dwemer/audio.cpp/ || true\n",
                (_, true) => $"/usr/local/bin/ddistro_component enable {componentKey}\n",
                _ => $"/usr/local/bin/ddistro_component disable {componentKey}\n"
            });
            changed = true;
        }
        // Only one Pocket-TTS runtime starts; an enabled Python Pocket-TTS turns audio.cpp off, as its install does.
        if (changed && componentKey == "pockettts" && progress.StartWithDistro)
        {
            script.Append("rm -f /home/dwemer/audio.cpp/start.sh\n");
        }
        return changed ? script.ToString() : string.Empty;
    }

    /// <summary>
    /// The script for a start-*.sh or config-*.yaml switch: link the chosen file, or remove the link, stop the
    /// component and write .disabled so a later install keeps it off. Empty when nothing changed.
    /// </summary>
    private static string BuildLinkedConfigureScript(ComponentJobProgress progress, LinkedScripts linked)
    {
        var file = progress.SelectedOptionId ?? linked.Current ?? linked.Files[0];
        var link = $"{linked.Root}/{linked.Link}";
        if (progress.StartWithDistro && file != linked.Current)
        {
            progress.AddStep(linked.Current is null ? "Start with DwemerDistro" : "Switch to " + DescribeLinkedFile(file),
                StartupMarker);
            // A running component restarts on the new file; one that was off starts at the next DwemerDistro start.
            return $"set -e\necho '{StartupMarker}'\nrunuser -u dwemer -- ln -sfn {linked.Root}/{file} {link}\n" +
                $"rm -f {linked.Root}/.disabled\n" +
                $"if pkill -u dwemer -f '{linked.Root}/'; then sleep 2; " +
                $"if [ -e {linked.Root}/start.sh ]; then runuser -u dwemer -- bash -c '{linked.Root}/start.sh' </dev/null; fi; fi\n";
        }
        if (progress.StartWithDistro || linked.Current is null) return string.Empty;
        progress.AddStep("Stop and turn startup off", StartupMarker);
        return $"set -e\necho '{StartupMarker}'\nrm -f {link}\nrunuser -u dwemer -- touch {linked.Root}/.disabled\n" +
            $"pkill -u dwemer -f '{linked.Root}/' || true\n";
    }

    /// <summary>A player-facing name for a switch file, such as start-piper-gpu.sh: "GPU / CUDA".</summary>
    internal static string DescribeLinkedFile(string file)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(file);
        var words = stem.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.ToLowerInvariant())
            .Where(word => word is not ("start" or "config" or "piper" or "audiocpp" or "pockettts"))
            .ToList();
        return words.Count == 0 ? "Enabled" : DescribeComponentMode(string.Join('_', words));
    }

    /// <summary>The folder's switch files, or null when it has none or is not a start-script or config-file component.</summary>
    private async Task<LinkedScripts?> ReadLinkedScriptsAsync(string basePath, string kind)
    {
        var (link, pattern) = kind switch
        {
            "whisper" => ("config.yaml", "config-*.yaml"),
            "start" or "omnivoice" => ("start.sh", "start-*.sh"),
            _ => ((string?)null, (string?)null)
        };
        if (link is null || !basePath.StartsWith("/home/dwemer/", StringComparison.Ordinal)) return null;
        var script = $$"""
            python3 - <<'PY'
            import json, os, pathlib
            base = pathlib.Path('{{basePath}}')
            files = sorted(p.name for p in base.glob('{{pattern}}') if p.is_file() and not p.is_symlink())
            link = base / '{{link}}'
            current = os.path.basename(os.path.realpath(link)) if link.is_symlink() and link.exists() else None
            print(json.dumps({'files': files, 'current': current}))
            PY
            """;
        var result = await _wsl.RunBashAsync(script, user: LauncherConstants.DistroUser, loginShell: false).ConfigureAwait(true);
        if (!result.Succeeded) return null;
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var files = document.RootElement.GetProperty("files").EnumerateArray()
                .Select(file => file.GetString()!)
                .Where(file => LinkedFileRegex().IsMatch(file))
                .ToList();
            var current = document.RootElement.GetProperty("current").GetString();
            if (files.Count == 0) return null;
            return new LinkedScripts(basePath, link, files, current is not null && files.Contains(current) ? current : null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Fills the OmniVoice language list from its language profiles; returns the active language id.</summary>
    private async Task<string?> LoadOmniVoiceLanguagesAsync(ComponentJobProgress progress)
    {
        const string Script = """
            python3 - <<'PY'
            import json, pathlib
            base = pathlib.Path('/home/dwemer/omnivoice-tts')
            try:
                active = json.loads((base / 'config.json').read_text(encoding='utf-8')).get('active_language', '')
            except Exception:
                active = ''
            languages = []
            for path in sorted((base / 'languages').glob('*.json')):
                try:
                    data = json.loads(path.read_text(encoding='utf-8'))
                except Exception:
                    continue
                languages.append([str(data.get('id') or path.stem), str(data.get('display_name') or path.stem)])
            print(json.dumps({'active': active, 'languages': languages}))
            PY
            """;
        var result = await _wsl.RunBashAsync(Script, user: LauncherConstants.DistroUser, loginShell: false).ConfigureAwait(true);
        if (!result.Succeeded) return null;
        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var active = document.RootElement.GetProperty("active").GetString();
            var languages = document.RootElement.GetProperty("languages").EnumerateArray()
                .Select(item => (Id: item[0].GetString()!, Name: item[1].GetString()!))
                .Where(item => LanguageIdRegex().IsMatch(item.Id))
                .Select(item => new ComponentJobOption(item.Id, $"{item.Name} ({item.Id})", string.Empty, false));
            progress.SetChoices("Active language", languages, active);
            return active;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    private async Task SetComfyOptionsAsync(ComponentJobProgress progress, bool installed, bool configure)
    {
        var klein = new ComponentJobOption("klein", "FLUX.2 Klein 9B (FP8)",
            "18.4 GB of models. Requires Hugging Face access and acceptance of the non-commercial license.", true);
        var options = new List<ComponentJobOption> { klein };
        if (!configure) options.Add(new("base", "ComfyUI only", "Skip model downloads.", false));
        if (installed) options.Add(new("keep", "Keep current models", "Skip model downloads and preserve existing files.", false));
        progress.SetOptions("Models", options, installed ? "keep" : "klein");
        if (!await HasHuggingFaceTokenAsync()) progress.RequireTokenFor(klein);
        progress.AddAction("Review model license", () =>
        {
            _processRunner.OpenExternalUrl("https://huggingface.co/black-forest-labs/FLUX.2-klein-9b-fp8");
            return Task.CompletedTask;
        });
    }

    private async Task RunHiggsServiceAsync(ComponentJobProgress progress, string verb, string done)
    {
        progress.ActionMessage = verb == "start" ? "Starting Higgs..." : "Stopping Higgs...";
        var result = await _wsl.RunDistroAsUserAsync("root", [$"{HiggsRoot}/service.sh", verb],
            line => RunOnUi(() => progress.ReportLine(line))).ConfigureAwait(true);
        progress.ActionMessage = result.Succeeded ? done : $"Higgs did not {verb}; see Show details.";
    }

    private async Task OpenOmniVoicePanelAsync(ComponentJobProgress progress)
    {
        var ip = await _wsl.GetWslIpAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(ip))
        {
            progress.ActionMessage = "Could not find the WSL address.";
            return;
        }
        _processRunner.OpenExternalUrl($"http://{ip}:8081/OmniVoice/");
        progress.ActionMessage = "Opened the OmniVoice voice tools in your browser.";
    }

    private async Task RunOmniVoiceDoctorAsync(ComponentJobProgress progress)
    {
        progress.ActionMessage = "Running the OmniVoice doctor...";
        var result = await _wsl.RunBashAsync($"cd {OmniVoiceRoot} && venv/bin/python omnivoice_cli.py doctor",
            text => RunOnUi(() => progress.ReportLine(text)), user: LauncherConstants.DistroUser, loginShell: false)
            .ConfigureAwait(true);
        progress.ActionMessage = result.Succeeded
            ? "Doctor finished; its report is in Show details."
            : "Doctor found problems; see Show details.";
    }
}
