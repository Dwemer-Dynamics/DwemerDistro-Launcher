using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>
/// Finds the user's own signed-in <c>agy.exe</c> (Google's Antigravity CLI) and checks it can run a DwemerDistro turn. It
/// only runs <c>--version</c>, <c>acp --help</c> and <c>login --status</c>; it never opens Antigravity's settings or
/// credential files. The result reuses <see cref="ClaudeCodeStatus"/>, so the assistant treats both local CLIs alike.
/// </summary>
public sealed class AntigravityCliLocator
{
    /// <summary>The release whose <c>acp</c> flags DwemerDistro was built against; older ones read as too old.</summary>
    internal static readonly Version MinimumVersion = new(1, 5, 32);

    /// <summary>Every <c>acp</c> flag <see cref="AntigravityTurnProcess"/> passes. A CLI whose help lacks one is too old.</summary>
    internal static readonly string[] RequiredAcpFlags = ["--disable-telemetry", "--include-default-customizations"];

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);
    private const int MaxOutputChars = 64 * 1024;

    private readonly ProcessRunner _runner;
    private readonly string? _localAppData;

    public AntigravityCliLocator(ProcessRunner runner, string? localAppDataDirectory = null)
    {
        _runner = runner;
        _localAppData = localAppDataDirectory;
    }

    public async Task<ClaudeCodeStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var path = Locate(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetEnvironmentVariable("PATH"));
        if (path is null) return new ClaudeCodeStatus(ClaudeCodeState.NotFound);

        string workDirectory;
        try
        {
            workDirectory = AntigravityTurnProcess.EnsureWorkDirectory(_localAppData);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LauncherLogService.Operation("Antigravity CLI check could not prepare its working folder.");
            return new ClaudeCodeStatus(ClaudeCodeState.Unavailable, path);
        }

        var versionRun = await RunBoundedAsync(path, ["--version"], workDirectory, cancellationToken).ConfigureAwait(false);
        if (versionRun is not { ExitCode: 0 } versionOutput) return new ClaudeCodeStatus(ClaudeCodeState.Unavailable, path);
        var version = ClaudeCodeLocator.ParseVersion(versionOutput.Output);
        if (version is null) return new ClaudeCodeStatus(ClaudeCodeState.Unavailable, path);
        if (version < MinimumVersion) return new ClaudeCodeStatus(ClaudeCodeState.TooOld, path, version);

        // The CLI prints subcommand help and exits 0; the flags are what matters.
        var help = await RunBoundedAsync(path, ["acp", "--help"], workDirectory, cancellationToken).ConfigureAwait(false);
        if (help is null) return new ClaudeCodeStatus(ClaudeCodeState.Unavailable, path, version);
        if (!SupportsRequiredFlags(help.Value.Output)) return new ClaudeCodeStatus(ClaudeCodeState.TooOld, path, version);

        // login --status exits 0 when signed in and 1 when not; its text is never read or kept.
        var login = await RunBoundedAsync(path, ["login", "--status"], workDirectory, cancellationToken).ConfigureAwait(false);
        return login switch
        {
            { ExitCode: 0 } => new ClaudeCodeStatus(ClaudeCodeState.Ready, path, version, "google"),
            { ExitCode: 1 } => new ClaudeCodeStatus(ClaudeCodeState.SignedOut, path, version),
            _ => new ClaudeCodeStatus(ClaudeCodeState.Unavailable, path, version)
        };
    }

    /// <summary>
    /// <c>%LOCALAPPDATA%\agy\bin\agy.exe</c> (Google's installer), then the first <c>agy.exe</c> in an absolute PATH entry.
    /// A candidate under a junction or symlink is skipped. Script shims are never used, because running one needs a shell.
    /// </summary>
    internal static string? Locate(string? localAppData, string? pathVariable)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(localAppData) && Path.IsPathFullyQualified(localAppData))
            candidates.Add(Path.Combine(localAppData, "agy", "bin", "agy.exe"));
        foreach (var raw in (pathVariable ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = raw.Trim().Trim('"');
            if (entry.Length == 0 || !Path.IsPathFullyQualified(entry)) continue;
            candidates.Add(Path.Combine(entry, "agy.exe"));
        }

        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full) && !ClaudeCodeLocator.HasReparsePoint(full)) return full;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
        return null;
    }

    internal static bool SupportsRequiredFlags(string help) =>
        RequiredAcpFlags.All(flag => Regex.IsMatch(help, @"(^|[\s,])" + Regex.Escape(flag) + @"([\s,=]|$)", RegexOptions.Multiline));

    /// <summary>
    /// Runs one short CLI check in a kill-on-close job with the sanitized environment, and returns its exit code and stdout
    /// (capped), or null on timeout, start failure or oversize. Stderr is drained and dropped.
    /// </summary>
    private async Task<(int ExitCode, string Output)?> RunBoundedAsync(string path, string[] arguments, string workDirectory,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        using var job = WindowsJobObject.TryCreate();
        using var process = new Process { StartInfo = AntigravityTurnProcess.CreateStartInfo(path, arguments, workDirectory, redirectInput: false) };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LauncherLogService.Operation("Antigravity CLI check could not start.");
            return null;
        }
        job?.TryAssign(process);

        try
        {
            var stdout = ReadCappedAsync(process.StandardOutput, timeout.Token);
            var stderr = ReadCappedAsync(process.StandardError, timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var text = await stdout.ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            if (text is null)
            {
                LauncherLogService.Operation("Antigravity CLI check failed.");
                return null;
            }
            return (process.ExitCode, text);
        }
        catch (OperationCanceledException)
        {
            job?.Terminate();
            _runner.TryKill(process);
            if (cancellationToken.IsCancellationRequested) throw;
            LauncherLogService.Operation("Antigravity CLI check timed out.");
            return null;
        }
    }

    private static async Task<string?> ReadCappedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[8192];
        var text = new StringBuilder();
        var oversize = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (text.Length + read > MaxOutputChars) oversize = true;
            else text.Append(buffer, 0, read);
        }
        return oversize ? null : text.ToString();
    }
}
