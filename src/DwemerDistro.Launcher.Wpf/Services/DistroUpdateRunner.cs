namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>Owns the Linux update process group so cancellation also stops privileged descendants.</summary>
internal static class DistroUpdateRunner
{
    /// <summary>Held by whichever launcher's update is running, including one left behind by a launcher that closed.</summary>
    internal const string LockPath = "/home/dwemer/.dwemerdistro-launcher-update.lock";

    /// <summary>The exit code when another update holds <see cref="LockPath"/>; nothing was changed.</summary>
    internal const int OtherUpdateRunningExitCode = 75;

    /// <summary>
    /// Waits, as dwemer, until no update holds the lock, bounded by the update's own 30 minute limit. It only reads
    /// the lock, holding it shared only while <c>true</c> runs, and a missing lock file means no update ever ran.
    /// </summary>
    internal static string BuildWaitForOtherUpdateCommand() =>
        $"[ -e {LockPath} ] || exit 0; exec timeout 1840 flock -s -w 1830 {LockPath} true";

    /// <summary>
    /// Runs a root command under the same update lock, so database maintenance never overlaps core provisioning,
    /// including an update or <c>auto</c> left running in the distro by a launcher that closed. The lock is closed
    /// before exec so a database server the command starts does not inherit it.
    /// </summary>
    internal static string[] BuildLockedRootArguments(IEnumerable<string> arguments) =>
        ["flock", "-n", "-E", OtherUpdateRunningExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--close", LockPath, .. arguments];

    /// <summary>
    /// The root supervisor script fed to <c>bash -s</c>. Commands built from raw string literals carry the source file's
    /// CRLF line endings on a Windows checkout, and bash reads a CR as part of a word, so every CRLF and lone CR becomes
    /// LF before quoting.
    /// </summary>
    internal static string BuildScript(string command, string pidFile)
    {
        // Only the process supervisor runs as root. Git, pip and checkout ownership stay with dwemer.
        return $"umask 077\nprintf '%s\\n' \"$$\" > {pidFile} || exit 1\n" +
            "exec timeout --kill-after=10s 30m runuser -u dwemer -- " +
            $"flock -n -E {OtherUpdateRunningExitCode} --close {LockPath} " +
            $"bash -c {QuoteCommand(command)} </dev/null\n";
    }

    /// <summary>
    /// The root supervisor script for a component install or uninstall: the command runs as root (it drops to dwemer
    /// itself), outside the update lock, for at most three hours.
    /// </summary>
    internal static string BuildRootJobScript(string command, string pidFile) =>
        $"umask 022\nprintf '%s\\n' \"$$\" > {pidFile} || exit 1\n" +
        $"exec timeout --kill-after=10s 3h bash -c {QuoteCommand(command)} </dev/null\n";

    private static string QuoteCommand(string command)
    {
        var normalized = command.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return "'" + normalized.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }

    internal static async Task<Models.CommandResult> RunAsync(
        WslService wsl, string command, Action<string> output, CancellationToken cancellationToken)
    {
        var result = await RunSupervisedAsync(wsl, pidFile => BuildScript(command, pidFile), output,
            stopLeftovers: true, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode == OtherUpdateRunningExitCode) output("Another distro update is already running.\n");
        return result;
    }

    /// <summary>
    /// Runs a root component job that Stop can cancel, including the processes it started in the distro. A job that
    /// finishes keeps what it started, since a component's start script leaves its server running in the background.
    /// </summary>
    internal static Task<Models.CommandResult> RunRootJobAsync(
        WslService wsl, string command, Action<string> output, CancellationToken cancellationToken) =>
        RunSupervisedAsync(wsl, pidFile => BuildRootJobScript(command, pidFile), output, stopLeftovers: false,
            cancellationToken);

    private static async Task<Models.CommandResult> RunSupervisedAsync(
        WslService wsl, Func<string, string> buildScript, Action<string> output, bool stopLeftovers,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pidFile = "/run/dwemerdistro-update-" + Guid.NewGuid().ToString("N") + ".pid";
        try
        {
            return await wsl.RunDistroAsUserWithInputAsync("root", ["setsid", "--wait", "bash", "-s"],
                buildScript(pidFile), output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // wsl.exe termination alone does not reliably terminate processes inside the distro.
            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var cleanup = $"rm -f {pidFile}";
            if (stopLeftovers || cancellationToken.IsCancellationRequested)
            {
                cleanup = (cancellationToken.IsCancellationRequested
                    ? $"for attempt in 1 2 3 4 5; do [ -s {pidFile} ] && break; sleep 0.2; done; " : "") +
                    $"if [ -s {pidFile} ]; then " +
                    $"read -r pid < {pidFile}; " +
                    "case \"$pid\" in ''|*[!0-9]*) exit 1;; esac; " +
                    "if kill -0 -- -\"$pid\" 2>/dev/null; then " +
                    // Up to 10 s after SIGTERM, so an install can put its previous receipt back before SIGKILL.
                    "kill -TERM -- -\"$pid\" 2>/dev/null; " +
                    "for wait in 1 2 3 4 5 6 7 8 9 10; do kill -0 -- -\"$pid\" 2>/dev/null || break; sleep 1; done; " +
                    "kill -KILL -- -\"$pid\" 2>/dev/null || true; fi; " +
                    $"rm -f {pidFile}; fi";
            }
            var cleanupResult = await wsl.RunBashAsync(cleanup, user: "root", loginShell: false,
                cancellationToken: cleanupTimeout.Token).ConfigureAwait(false);
            if (!cleanupResult.Succeeded)
                throw new InvalidOperationException("Could not stop the distro update process group.");
        }
    }
}
