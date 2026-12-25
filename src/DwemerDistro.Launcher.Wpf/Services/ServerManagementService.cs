using System.Net;
using System.Text.Json;
using DwemerDistro.Launcher.Wpf.Models;

namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>
/// Typed front end for <c>/usr/local/bin/ddistro_server</c>.
///
/// Every command is assembled from an allowlist: the product and branch tokens come from
/// <see cref="ServerProduct"/> and <see cref="ServerBranchChannel"/> switch expressions, never from
    /// user text, and the arguments go to <see cref="WslService.RunDistroAsUserAsync"/> as a real
/// argument vector rather than a bash string. That keeps a hostile branch name or product key from
/// reaching a shell. Progress is streamed line by line so long installs stay legible in the console.
/// </summary>
public sealed class ServerManagementService(WslService wsl)
{
    /// <summary>The only status schema this launcher build understands.</summary>
    public const int SupportedSchemaVersion = 1;

    internal const string ManagerCommand = "/usr/local/bin/ddistro_server";

    // Update-only exit codes. Each comes with one stdout line carrying the bounded file list.
    internal const int UpdateBlockedByTrackedEditsExitCode = 79;
    internal const int UpdateBlockedByUntrackedFilesExitCode = 80;
    internal const string UpdateBlockedMarker = "DDISTRO_UPDATE_BLOCKED ";
    internal const int UpdateBlockedFileLimit = 20;
    private const int UpdateBlockedPathLimit = 200;

    // The distro emits snake_case field names (schema_version, repository_state, database_present,
    // production_branch, development_branch), so the naming policy has to match or every one of them
    // silently reads back as its default.
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public async Task<ServerStatusResult> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        Models.CommandResult result;
        try
        {
            result = await wsl.RunDistroAsUserAsync(
                    LauncherConstants.DistroUser,
                    BuildStatusArguments(),
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ServerStatusResult.Failed(ex.Message);
        }

        if (!result.Succeeded)
        {
            return ServerStatusResult.Failed(DescribeFailure(result));
        }

        return TryParseStatus(result.StandardOutput, out var snapshot, out var error)
            ? ServerStatusResult.Succeeded(snapshot!)
            : ServerStatusResult.Failed(error!);
    }

    public Task<Models.CommandResult> InstallAsync(
        ServerProduct product,
        ServerBranchChannel branch,
        Action<string>? output = null,
        CancellationToken cancellationToken = default)
    {
        return RunManagerAsync(BuildInstallArguments(product, branch), output, cancellationToken);
    }

    /// <summary>
    /// Updates an existing install. The manager never installs a missing product, and callers must
    /// still gate on <see cref="ServerStatus.IsUsable"/> so a not-installed product is never asked.
    /// </summary>
    /// <param name="forceGitUpdates">
    /// Passes <c>--force</c>, which lets the manager update over a dirty worktree by discarding
    /// manual edits to tracked files. Only the launcher's confirmed Force Updates setting turns
    /// this on, and only for update: install and repair never force.
    /// </param>
    public Task<Models.CommandResult> UpdateAsync(
        ServerProduct product,
        ServerBranchChannel branch,
        bool forceGitUpdates = false,
        Action<string>? output = null,
        CancellationToken cancellationToken = default,
        IPAddress? gitHost = null)
    {
        return RunManagerAsync(BuildUpdateArguments(product, branch, forceGitUpdates, gitHost), output, cancellationToken);
    }

    public Task<Models.CommandResult> RepairAsync(
        ServerProduct product,
        ServerBranchChannel branch,
        Action<string>? output = null,
        CancellationToken cancellationToken = default)
    {
        return RunManagerAsync(BuildRepairArguments(product, branch), output, cancellationToken);
    }

    public Task<Models.CommandResult> UninstallAsync(
        ServerProduct product,
        Action<string>? output = null,
        CancellationToken cancellationToken = default)
    {
        return RunManagerAsync(BuildUninstallArguments(product), output, cancellationToken);
    }

    private async Task<Models.CommandResult> RunManagerAsync(
        IReadOnlyList<string> arguments,
        Action<string>? output,
        CancellationToken cancellationToken)
    {
        // Lifecycle mutations own system files, Apache configuration, and PostgreSQL databases.
        // WSL's explicit root user avoids interactive sudo prompts and keeps credentials out of
        // launcher input while the read-only status probe continues under the application account.
        var operation = string.Join(" ", arguments);
        LauncherLogService.Operation($"START {operation}");
        try
        {
            var result = await wsl.RunDistroAsUserAsync("root", arguments, line =>
            {
                LauncherLogService.Operation(line);
                // The blocker line is for the launcher; Git's own message already names the files.
                if (!line.StartsWith(UpdateBlockedMarker, StringComparison.Ordinal))
                {
                    output?.Invoke(line);
                }
            }, cancellationToken).ConfigureAwait(false);
            LauncherLogService.Operation($"END {operation}; exit code {result.ExitCode}");
            return result;
        }
        catch (Exception ex)
        {
            LauncherLogService.Operation($"END {operation}; no exit code: {ex.GetType().Name}");
            throw;
        }
    }

    // --- Command construction -------------------------------------------------------------
    // stdbuf keeps the manager's progress line-buffered through the redirected pipe; without it a
    // long install would arrive in one block at the end.

    internal static string[] BuildStatusArguments()
    {
        return [ManagerCommand, "status", "all", "--json"];
    }

    internal static string[] BuildInstallArguments(ServerProduct product, ServerBranchChannel branch)
    {
        return BuildBranchOperationArguments("install", product, branch);
    }

    /// <summary>
    /// <c>--force</c> is appended last and only for update, so the manager's argument order stays the
    /// same as every other operation and a default update can never carry the destructive flag.
    /// </summary>
    internal static string[] BuildUpdateArguments(
        ServerProduct product,
        ServerBranchChannel branch,
        bool forceGitUpdates = false,
        IPAddress? gitHost = null)
    {
        var arguments = BuildBranchOperationArguments("update", product, branch);
        if (gitHost is not null)
        {
            arguments = ["env", "GIT_CONFIG_COUNT=1", "GIT_CONFIG_KEY_0=http.curloptResolve",
                $"GIT_CONFIG_VALUE_0=github.com:443:{gitHost}", .. arguments];
        }
        return forceGitUpdates ? [.. arguments, "--force"] : arguments;
    }

    internal static string[] BuildRepairArguments(ServerProduct product, ServerBranchChannel branch)
    {
        return BuildBranchOperationArguments("repair", product, branch);
    }

    internal static string[] BuildUninstallArguments(ServerProduct product)
    {
        return
        [
            "stdbuf", "-oL", "-eL",
            ManagerCommand, "uninstall", ToProductToken(product), "--confirm", GetPurgeToken(product)
        ];
    }

    private static string[] BuildBranchOperationArguments(
        string verb,
        ServerProduct product,
        ServerBranchChannel branch)
    {
        return
        [
            "stdbuf", "-oL", "-eL",
            ManagerCommand, verb, ToProductToken(product), "--branch", ToBranchToken(branch)
        ];
    }

    /// <summary>Allowlisted product token. An out-of-range enum value throws instead of forwarding.</summary>
    public static string ToProductToken(ServerProduct product)
    {
        return product switch
        {
            ServerProduct.Herika => "herika",
            ServerProduct.Stobe => "stobe",
            ServerProduct.Dialectic => "dialectic",
            ServerProduct.Reign => "reign",
            ServerProduct.Lorkhan => "lorkhan",
            ServerProduct.Chim => "chim",
            _ => throw new ArgumentOutOfRangeException(nameof(product), product, "Unknown server product.")
        };
    }

    /// <summary>Allowlisted branch token. Only the manager's two channels are representable.</summary>
    public static string ToBranchToken(ServerBranchChannel branch)
    {
        return branch switch
        {
            ServerBranchChannel.Main => "main",
            ServerBranchChannel.Dev => "dev",
            ServerBranchChannel.Reign => "reign",
            ServerBranchChannel.Unstable => "unstable",
            _ => throw new ArgumentOutOfRangeException(nameof(branch), branch, "Unknown branch channel.")
        };
    }

    /// <summary>
    /// The exact token the uninstall dialog makes the user type, and the only value ever passed to
    /// <c>--confirm</c>.
    /// </summary>
    public static string GetPurgeToken(ServerProduct product)
    {
        return product switch
        {
            ServerProduct.Herika => "PURGE-HERIKA",
            ServerProduct.Stobe => "PURGE-STOBE",
            ServerProduct.Dialectic => "PURGE-DIALECTIC",
            ServerProduct.Reign => "PURGE-REIGN",
            ServerProduct.Lorkhan => "PURGE-LORKHAN",
            ServerProduct.Chim => "PURGE-CHIM",
            _ => throw new ArgumentOutOfRangeException(nameof(product), product, "Unknown server product.")
        };
    }

    /// <summary>Maps a launcher branch choice ("Main"/"Dev") onto the manager's channel.</summary>
    public static ServerBranchChannel ParseBranchChannel(string? choice)
    {
        return choice?.Trim().ToLowerInvariant() switch
        {
            "dev" => ServerBranchChannel.Dev,
            "reign" => ServerBranchChannel.Reign,
            "unstable" => ServerBranchChannel.Dev,
            _ => ServerBranchChannel.Main
        };
    }

    public static string ToBranchChoice(ServerBranchChannel branch)
    {
        return branch.ToString();
    }

    /// <summary>
    /// The label the release selector shows for a branch choice. Display only: the "Dev" choice
    /// reads as "Beta" but still selects <see cref="ServerBranchChannel.Dev"/> and sends "dev".
    /// </summary>
    public static string ToBranchDisplayName(string? choice)
    {
        if (string.Equals(choice?.Trim(), "Reign", StringComparison.OrdinalIgnoreCase))
        {
            return "Main";
        }

        return string.Equals(choice?.Trim(), "Dev", StringComparison.OrdinalIgnoreCase)
            ? "Beta"
            : choice ?? string.Empty;
    }

    /// <summary>The display name used in the Mods page, the console, and the uninstall dialog.</summary>
    public static string GetDisplayName(ServerProduct product)
    {
        return product switch
        {
            ServerProduct.Herika => "HerikaServer",
            ServerProduct.Stobe => "StobeServer",
            ServerProduct.Dialectic => "DialecticServer",
            ServerProduct.Reign => "ReignServer",
            ServerProduct.Lorkhan => "LorkhanServer",
            ServerProduct.Chim => "CHIM Server",
            _ => throw new ArgumentOutOfRangeException(nameof(product), product, "Unknown server product.")
        };
    }

    /// <summary>Maps a rail/game key ("CHIM", "STOBE", "DIALECTIC") onto a product.</summary>
    public static ServerProduct? TryParseGameKey(string? gameKey)
    {
        return gameKey?.Trim().ToUpperInvariant() switch
        {
            "CHIM" => ServerProduct.Herika,
            "STOBE" => ServerProduct.Stobe,
            "DIALECTIC" => ServerProduct.Dialectic,
            "REIGN" => ServerProduct.Reign,
            "LORKHAN" => ServerProduct.Lorkhan,
            "CHIM4" => ServerProduct.Chim,
            _ => null
        };
    }

    // --- Status parsing -------------------------------------------------------------------

    /// <summary>
    /// Parses the versioned status document. An unexpected schema version is a hard failure: a
    /// newer distro may rename states, and guessing would show the wrong install state.
    /// </summary>
    internal static bool TryParseStatus(
        string? json,
        out ServerStatusSnapshot? snapshot,
        out string? error)
    {
        snapshot = null;
        error = null;

        var payload = ExtractJsonObject(json);
        if (payload is null)
        {
            error = "The server manager did not return a status document.";
            return false;
        }

        StatusDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<StatusDocument>(payload, JsonOptions);
        }
        catch (JsonException ex)
        {
            error = $"The server manager status could not be read: {ex.Message}";
            return false;
        }

        if (document is null)
        {
            error = "The server manager returned an empty status document.";
            return false;
        }

        if (document.SchemaVersion != SupportedSchemaVersion)
        {
            error = $"Unsupported server status schema version {document.SchemaVersion}. " +
                    $"This launcher understands version {SupportedSchemaVersion}. Update the launcher.";
            return false;
        }

        var servers = new List<ServerStatus>();
        foreach (var entry in document.Servers ?? [])
        {
            var product = ParseProduct(entry.Product);
            if (product is null)
            {
                // A product this build does not know is ignored rather than fatal, so an older
                // launcher keeps managing the three products it does understand.
                continue;
            }

            servers.Add(new ServerStatus(
                product.Value,
                ParseInstallState(entry.State),
                ParseRepositoryState(entry.RepositoryState),
                entry.DatabasePresent,
                NullIfBlank(entry.Root),
                NullIfBlank(entry.Database),
                NullIfBlank(entry.Branch),
                NullIfBlank(entry.Version),
                NullIfBlank(entry.ProductionBranch),
                NullIfBlank(entry.DevelopmentBranch),
                entry.Port));
        }

        snapshot = new ServerStatusSnapshot(document.SchemaVersion, servers);
        return true;
    }

    /// <summary>
    /// The manager may print progress before the JSON payload, so take the outermost object rather
    /// than assuming stdout is pure JSON.
    /// </summary>
    private static string? ExtractJsonObject(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        return start >= 0 && end > start ? output[start..(end + 1)] : null;
    }

    /// <summary>
    /// Reads the manager's blocked-update signal. It needs both the dedicated exit code and a
    /// matching blocker line, so an older manager's generic exit 1 never looks like a blocker.
    /// </summary>
    internal static ServerUpdateBlocker? TryParseUpdateBlocker(Models.CommandResult result)
    {
        var expectedReason = result.ExitCode switch
        {
            UpdateBlockedByTrackedEditsExitCode => "tracked-changes",
            UpdateBlockedByUntrackedFilesExitCode => "untracked-files",
            _ => null
        };
        if (expectedReason is null)
        {
            return null;
        }

        var line = (result.StandardOutput ?? string.Empty)
            .Split('\n')
            .Select(text => text.TrimEnd('\r'))
            .LastOrDefault(text => text.StartsWith(UpdateBlockedMarker, StringComparison.Ordinal));
        if (line is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line[UpdateBlockedMarker.Length..]);
            var payload = document.RootElement;
            if (payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("schema_version", out var schema) || !schema.TryGetInt32(out var version) || version != 1 ||
                !payload.TryGetProperty("reason", out var reason) || reason.GetString() != expectedReason ||
                !payload.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var paths = files.EnumerateArray()
                // A blank name cannot tell the user which file is at stake.
                .Where(file => file.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(file.GetString()))
                .Select(file => ShortenBlockedPath(file.GetString()!))
                .Take(UpdateBlockedFileLimit)
                .ToArray();
            var total = payload.TryGetProperty("total", out var count) && count.TryGetInt32(out var value)
                ? Math.Max(value, paths.Length)
                : paths.Length;
            return new ServerUpdateBlocker(
                result.ExitCode == UpdateBlockedByTrackedEditsExitCode,
                paths,
                total);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // Control characters would break the dialog layout, and a very long path would push the buttons away.
    private static string ShortenBlockedPath(string path)
    {
        var visible = new string(path.Select(character => char.IsControl(character) ? '?' : character).ToArray());
        return visible.Length <= UpdateBlockedPathLimit ? visible : "..." + visible[^(UpdateBlockedPathLimit - 3)..];
    }

    internal static ServerProduct? ParseProduct(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "herika" => ServerProduct.Herika,
            "stobe" => ServerProduct.Stobe,
            "dialectic" => ServerProduct.Dialectic,
            "reign" => ServerProduct.Reign,
            "lorkhan" => ServerProduct.Lorkhan,
            // Core 1.0.43 names the product "chim" and still accepts "chim4" for one release.
            "chim" or "chim4" => ServerProduct.Chim,
            _ => null
        };
    }

    internal static ServerInstallState ParseInstallState(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "not-installed" => ServerInstallState.NotInstalled,
            "installed" => ServerInstallState.Installed,
            "needs-repair" => ServerInstallState.NeedsRepair,
            _ => ServerInstallState.Unknown
        };
    }

    internal static ServerRepositoryState ParseRepositoryState(string? value)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            "absent" => ServerRepositoryState.Absent,
            "legacy" => ServerRepositoryState.Legacy,
            "managed" => ServerRepositoryState.Managed,
            _ => ServerRepositoryState.Unknown
        };
    }

    private static string? NullIfBlank(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string DescribeFailure(Models.CommandResult result)
    {
        var text = (result.StandardError + result.StandardOutput).Trim();
        if (text.Contains("command not found", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase))
        {
            return "The distro does not provide ddistro_server yet. Run Update Distro in Settings > First-Time Setup to install the server manager.";
        }

        return string.IsNullOrWhiteSpace(text) ? $"Exit code {result.ExitCode}." : text;
    }

    private sealed class StatusDocument
    {
        public int SchemaVersion { get; set; }

        public List<StatusEntry>? Servers { get; set; }
    }

    private sealed class StatusEntry
    {
        public string? Product { get; set; }

        public string? State { get; set; }

        public string? RepositoryState { get; set; }

        public bool? DatabasePresent { get; set; }

        public string? Root { get; set; }

        public string? Database { get; set; }

        public string? Branch { get; set; }

        public string? Version { get; set; }

        public string? ProductionBranch { get; set; }

        public string? DevelopmentBranch { get; set; }

        public int? Port { get; set; }
    }
}

/// <summary>
/// Local files stopped an update before the server checkout changed. Only tracked edits can be
/// discarded by a forced retry; untracked files have to be moved by the user.
/// </summary>
public sealed record ServerUpdateBlocker(bool IsTrackedEdits, IReadOnlyList<string> Files, int TotalFiles);

/// <summary>Status probe outcome. A failure keeps the previous UI state instead of clearing it.</summary>
public sealed record ServerStatusResult(ServerStatusSnapshot? Snapshot, string? Error)
{
    public bool IsSuccess => Snapshot is not null;

    public static ServerStatusResult Succeeded(ServerStatusSnapshot snapshot)
    {
        return new ServerStatusResult(snapshot, null);
    }

    public static ServerStatusResult Failed(string error)
    {
        return new ServerStatusResult(null, error);
    }
}
