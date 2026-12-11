using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>
/// Echoes release channels, as for the other Dwemer servers: Main is the production branch
/// (mirthwood-echoes, tag vX.Y.Z) and Beta is dev (a prerelease tagged vX.Y.Z-beta.N).
/// </summary>
public enum EchoesChannel { Main, Beta }

/// <summary>
/// An installed Windows companion generation whose distro.txt names this launcher's distro.
/// Release is its product version: X.Y.Z, X.Y.Z-beta.N, or null when unreadable.
/// </summary>
public sealed record EchoesCompanion(string Directory, string Executable, string? Release)
{
    public EchoesChannel? Channel => Release is null ? null : MirthwoodEchoesService.ChannelOfRelease(Release);
}

/// <summary>Result of scanning the companion folder. OtherDistro is set only when no generation matches.</summary>
public sealed record EchoesCompanionScan(EchoesCompanion? Match, string? OtherDistro);

/// <summary>
/// A validated Mirthwood: Echoes server package folder (the one Update-Server.ps1 installs from).
/// Version is the numeric module version; Release adds the Beta label (X.Y.Z-beta.N).
/// Kind is "full" or "server-only" for packages that install without the game or systemd, and null for
/// older full packages, which need both.
/// </summary>
public sealed record EchoesPackage(string Root, string Version, EchoesChannel Channel, string Release, string? Kind = null)
{
    public bool GameOptional => Kind is not null;
    public bool ServerOnly => Kind == "server-only";
}

/// <summary>Optional Steam discovery: Directory is set only for exactly one installation; Ambiguous when several qualify.</summary>
public sealed record EchoesGameSearch(string? Directory, bool Ambiguous);

/// <summary>Distro probe result. Systemd is false when PID 1 is another init; the Echoes runtime helper then supervises.</summary>
/// <summary>NeedsDotNet: the only fix for the .NET item in Missing is the launcher's .NET 10 Runtime component.</summary>
public sealed record EchoesLinuxCheck(IReadOnlyList<string> Missing, bool Systemd, bool NeedsDotNet = false);

/// <summary>
/// How the installed release runs, from its own capability report (contract v1). Browser: DwemerDistro starts
/// the page and it opens in the default browser. Systemd and Companion (a pre-browser release) still run
/// from the Windows companion window. The version number alone never decides this.
/// </summary>
public enum EchoesRuntimeKind { Browser, Systemd, Companion, NotInstalled, Unchecked }

public sealed record EchoesRuntimeCapability(EchoesRuntimeKind Kind, string Detail);

public enum EchoesWebStartOutcome { Ready, Systemd, CompanionSession, Failed }

public sealed record EchoesWebStartResult(EchoesWebStartOutcome Outcome, string Detail);

/// <summary>A published (never draft) GitHub release of one channel carrying its server package asset.</summary>
public sealed record EchoesRelease(EchoesChannel Channel, string Tag, string Version, string Release, string AssetName, string DownloadUrl, long Size, string? Sha256);

/// <summary>
/// Installs Mirthwood: Echoes through its own package installer and opens it. A browser-capable release
/// (contract v1) runs as an ordinary DwemerDistro web page: the launcher asks its root helper for an idempotent
/// <c>web start</c> and opens the page in the default browser. Systemd distros and pre-browser releases keep
/// the Windows companion, which owns the services while its window is open. Nothing here ever starts or stops
/// <c>mirthwood-echoes.service</c> or the backend itself.
/// Release discovery reads only the public, unauthenticated release list, which never includes drafts;
/// drafts are filtered again anyway and no credentials are involved.
/// </summary>
public sealed class MirthwoodEchoesService(ProcessRunner processRunner, WslService wsl)
{
    public const string ProductName = "Mirthwood: Echoes";
    public const string ModId = "mirthwood-echoes";
    public const int SteamAppId = 2272900;
    internal const string GameExecutable = "Mirthwood.exe";
    internal const string CompanionExecutable = "Mirthwood.Echoes.Play.exe";
    internal const string CompanionProcessName = "Mirthwood.Echoes.Play";
    internal const string ReleasesApiUrl = "https://api.github.com/repos/Dwemer-Dynamics/mirthwood-echoes/releases?per_page=100";
    internal const string ReleaseDownloadPrefix = "https://github.com/Dwemer-Dynamics/mirthwood-echoes/releases/download/";
    internal const string DotNetDownloadUrl = "https://dotnet.microsoft.com/download/dotnet/10.0";
    internal const string WebView2DownloadUrl = "https://developer.microsoft.com/microsoft-edge/webview2/";
    internal const string InstalledRoot = "/opt/mirthwood-echoes/current";
    public const string WebUiUrl = "http://127.0.0.1:17841/";
    internal const string WebRuntimeUrl = WebUiUrl + "api/control/runtime";
    private const long DownloadLimit = 2L * 1024 * 1024 * 1024;
    private const long ExtractLimit = 6L * 1024 * 1024 * 1024;
    private const int EntryLimit = 50000;
    private const int MetadataLimit = 4 * 1024 * 1024;
    private const string WebView2ClientKey = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    private static readonly Regex GenerationPattern = new("^[0-9A-F]{24}$", RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new(@"^[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex MainTagPattern = new(@"^v([0-9]+)\.([0-9]+)\.([0-9]+)\z", RegexOptions.CultureInvariant);
    private static readonly Regex BetaTagPattern = new(@"^v([0-9]+)\.([0-9]+)\.([0-9]+)-beta\.([1-9][0-9]*)\z", RegexOptions.CultureInvariant);
    private static readonly Regex ReleasePattern = new(@"^[0-9]+\.[0-9]+\.[0-9]+(-beta\.[1-9][0-9]*)?\z", RegexOptions.CultureInvariant);
    private static readonly Regex ReservedName = new("^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Files Update-Server.ps1 and install-service.sh require, relative to the package root.</summary>
    internal static readonly string[] RequiredPackageFiles =
    [
        "Update-Server.ps1",
        "install-service.sh",
        "upgrade-identity.py",
        "app/Mirthwood.Echoes.Server.dll",
        "app/web-control.py",
        "app/bundle/manifest.json",
        "launcher/" + CompanionExecutable,
        "launcher/mirthwood-echoes.ico"
    ];

    // Read-only: reports what install-service.sh would refuse, plus the runtime it needs, and changes nothing.
    // A raw literal keeps the source file's line endings; a CRLF checkout (core.autocrlf) would hand
    // /bin/sh "do\r" and the probe would never reach its sentinel, so the script is normalised to LF.
    internal static readonly string LinuxPrerequisiteScript = """
        if [ -d /run/systemd/system ]; then echo "SUPERVISOR systemd"; supervisor=systemd-run; else echo "SUPERVISOR direct"; supervisor=start-stop-daemon; fi
        for tool in dotnet psql curl python3 flock sudo visudo "$supervisor" runuser useradd sha256sum; do
            command -v "$tool" >/dev/null 2>&1 || echo "MISSING $tool"
        done
        if [ -x /usr/bin/dotnet ]; then
            env DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 /usr/bin/dotnet --list-runtimes 2>/dev/null | grep -q '^Microsoft\.AspNetCore\.App 10\.' || echo "MISSING aspnetcore-10"
        else
            echo "MISSING usr-bin-dotnet"
        fi
        if [ -d /run/systemd/system ]; then
            systemctl cat postgresql.service >/dev/null 2>&1 || echo "MISSING postgresql-service"
        elif command -v psql >/dev/null 2>&1; then
            runuser -u postgres -- psql -Atqc 'SELECT 1' >/dev/null 2>&1 || echo "MISSING postgresql-running"
        fi
        echo "ECHOES_PREREQUISITES_CHECKED"
        """.ReplaceLineEndings("\n");

    /// <summary>A cold distro start can take a while; a hung one must not hold the panel busy forever.</summary>
    internal static readonly TimeSpan LinuxPrerequisiteTimeout = TimeSpan.FromMinutes(2);
    private const int DiagnosticLimit = 300;

    public static string DefaultPlayRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MirthwoodEchoes", "Play");

    public static string StagingRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DwemerDistro", "MirthwoodEchoes");

    // --- Companion -------------------------------------------------------------------------

    /// <summary>
    /// Finds the newest installer-created generation for <paramref name="distro"/>. Each install rewrites
    /// distro.txt, so its timestamp marks the generation the desktop shortcut was last pointed at.
    /// </summary>
    internal static EchoesCompanionScan ScanCompanions(string distro, string playRoot)
    {
        if (!Directory.Exists(playRoot) || IsReparsePoint(playRoot))
        {
            return new EchoesCompanionScan(null, null);
        }

        EchoesCompanion? best = null;
        var bestStamp = DateTime.MinValue;
        string? other = null;
        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(playRoot).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new EchoesCompanionScan(null, null);
        }

        foreach (var directory in directories)
        {
            var executable = Path.Combine(directory, CompanionExecutable);
            var marker = Path.Combine(directory, "distro.txt");
            try
            {
                if (!GenerationPattern.IsMatch(Path.GetFileName(directory)) || IsReparsePoint(directory) ||
                    !File.Exists(executable) || !File.Exists(marker) || new FileInfo(marker).Length > 256)
                {
                    continue;
                }

                var owner = File.ReadAllText(marker).Trim();
                if (!string.Equals(owner, distro, StringComparison.OrdinalIgnoreCase))
                {
                    other ??= DisplayName(owner);
                    continue;
                }

                var stamp = File.GetLastWriteTimeUtc(marker);
                if (best is null || stamp > bestStamp)
                {
                    best = new EchoesCompanion(directory, executable, ReadVersion(executable));
                    bestStamp = stamp;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return new EchoesCompanionScan(best, best is null ? other : null);
    }

    public EchoesCompanionScan ScanCompanions() => ScanCompanions(wsl.DistroName, DefaultPlayRoot);

    public static bool IsCompanionRunning() => RunningCompanionDistros().Count > 0;

    /// <summary>
    /// The distro each open companion serves, read from the distro.txt beside its executable; null when
    /// that cannot be read. The companion is single-instance, so an open window for another distro
    /// would swallow a new start.
    /// </summary>
    public static IReadOnlyList<string?> RunningCompanionDistros()
    {
        var distros = new List<string?>();
        foreach (var process in Process.GetProcessesByName(CompanionProcessName))
        {
            using (process)
            {
                try
                {
                    var executable = process.MainModule?.FileName;
                    var marker = executable is null ? null : Path.Combine(Path.GetDirectoryName(executable)!, "distro.txt");
                    distros.Add(marker is not null && File.Exists(marker) && new FileInfo(marker).Length <= 256
                        ? File.ReadAllText(marker).Trim()
                        : null);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    distros.Add(null);
                }
            }
        }

        return distros;
    }

    /// <summary>
    /// Starts the companion. It is single-instance: a second start only brings the open window forward,
    /// so the services it owns are never started twice.
    /// </summary>
    public static void LaunchCompanion(EchoesCompanion companion)
    {
        var startInfo = new ProcessStartInfo(companion.Executable)
        {
            UseShellExecute = false,
            WorkingDirectory = companion.Directory
        };
        using var _ = Process.Start(startInfo) ?? throw new InvalidOperationException("Windows did not start the Mirthwood: Echoes companion.");
    }

    // --- Browser runtime (contract v1) ------------------------------------------------------

    /// <summary>
    /// Probes the installed release as root, reading nothing but its files and its own capability report.
    /// A raw literal keeps the source's line endings, so it is normalised to LF as for the prerequisite probe.
    /// </summary>
    internal static readonly string RuntimeCapabilityScript = $"""
        root={InstalledRoot}
        if [ ! -f "$root/echoes-runtime.py" ] || ! grep -Eq '"id"[[:space:]]*:[[:space:]]*"{ModId}"' "$root/bundle/manifest.json" 2>/dev/null; then echo ECHOES_NOT_INSTALLED; exit 0; fi
        if caps=$(/usr/bin/python3 -I -B "$root/echoes-runtime.py" capabilities 2>/dev/null); then printf 'ECHOES_CAPABILITIES %s\n' "$caps"; else echo ECHOES_NO_WEB; fi
        """.ReplaceLineEndings("\n");

    /// <summary>
    /// The helper waits up to 45 seconds for the page; a cold distro start comes on top, and a hung
    /// distro must not hold the panel busy forever.
    /// </summary>
    internal static readonly TimeSpan WebStartTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Reads the installed release and its capability report; never starts anything.</summary>
    public async Task<EchoesRuntimeCapability> GetRuntimeCapabilityAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LinuxPrerequisiteTimeout);
        try
        {
            var result = await wsl.RunWslAsync(
                    ["-d", wsl.DistroName, "-u", "root", "--exec", "/bin/sh", "-c", RuntimeCapabilityScript], null, timeout.Token)
                .ConfigureAwait(false);
            return ParseRuntimeCapability(result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new EchoesRuntimeCapability(EchoesRuntimeKind.Unchecked,
                $"The {wsl.DistroName} distro did not answer within {LinuxPrerequisiteTimeout.TotalMinutes:0} minutes.");
        }
    }

    /// <summary>
    /// Browser runtime only when the helper's capability line matches contract 1 exactly. A pre-browser
    /// helper, or any report that disagrees, counts as the companion runtime; an unreadable probe is Unchecked.
    /// </summary>
    internal static EchoesRuntimeCapability ParseRuntimeCapability(Models.CommandResult result)
    {
        var lines = (result.StandardOutput ?? string.Empty).Split('\n').Select(line => line.Trim()).ToArray();
        if (!result.Succeeded)
        {
            return new EchoesRuntimeCapability(EchoesRuntimeKind.Unchecked, DescribeProbeFailure(result.StandardError + "\n" + result.StandardOutput));
        }

        if (lines.Contains("ECHOES_NOT_INSTALLED"))
        {
            return new EchoesRuntimeCapability(EchoesRuntimeKind.NotInstalled, string.Empty);
        }

        if (lines.Contains("ECHOES_NO_WEB"))
        {
            return new EchoesRuntimeCapability(EchoesRuntimeKind.Companion, string.Empty);
        }

        const string prefix = "ECHOES_CAPABILITIES ";
        if (lines.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal)) is not { } line)
        {
            return new EchoesRuntimeCapability(EchoesRuntimeKind.Unchecked, DescribeProbeFailure(result.StandardOutput));
        }

        try
        {
            using var capabilities = JsonDocument.Parse(line[prefix.Length..]);
            var root = capabilities.RootElement;
            var current = root.ValueKind == JsonValueKind.Object
                          && ReadString(root, "application") == ModId
                          && root.TryGetProperty("contract", out var contract) && contract.ValueKind == JsonValueKind.Number
                          && contract.TryGetInt32(out var version) && version == 1;
            if (!current)
            {
                return new EchoesRuntimeCapability(EchoesRuntimeKind.Companion, string.Empty);
            }

            // On systemd the helper reports web:false, systemd:true; the release is current, the service owns the page.
            if (root.TryGetProperty("systemd", out var systemd) && systemd.ValueKind == JsonValueKind.True)
            {
                return new EchoesRuntimeCapability(EchoesRuntimeKind.Systemd, string.Empty);
            }

            return root.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.True
                   && systemd.ValueKind == JsonValueKind.False
                ? new EchoesRuntimeCapability(EchoesRuntimeKind.Browser, string.Empty)
                : new EchoesRuntimeCapability(EchoesRuntimeKind.Companion, string.Empty);
        }
        catch (JsonException)
        {
            return new EchoesRuntimeCapability(EchoesRuntimeKind.Companion, string.Empty);
        }
    }

    /// <summary>Idempotent <c>web start</c> as root; the helper itself waits until the page reports browser mode.</summary>
    public async Task<EchoesWebStartResult> StartWebRuntimeAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WebStartTimeout);
        try
        {
            var result = await wsl.RunWslAsync(
                    ["-d", wsl.DistroName, "-u", "root", "--exec", "/usr/bin/python3", "-I", "-B", InstalledRoot + "/echoes-runtime.py", "web", "start"],
                    null,
                    timeout.Token)
                .ConfigureAwait(false);
            return ParseWebStart(result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new EchoesWebStartResult(EchoesWebStartOutcome.Failed,
                $"The {wsl.DistroName} distro did not finish starting the page within {WebStartTimeout.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>Contract exit codes: 0 ready, 2 systemd, 4 a desktop companion session holds the runtime, anything else failed.</summary>
    internal static EchoesWebStartResult ParseWebStart(Models.CommandResult result) => result.ExitCode switch
    {
        0 => new EchoesWebStartResult(EchoesWebStartOutcome.Ready, string.Empty),
        2 => new EchoesWebStartResult(EchoesWebStartOutcome.Systemd, string.Empty),
        4 => new EchoesWebStartResult(EchoesWebStartOutcome.CompanionSession, string.Empty),
        _ => new EchoesWebStartResult(EchoesWebStartOutcome.Failed, DescribeProbeFailure(result.StandardError + "\n" + result.StandardOutput))
    };

    /// <summary>
    /// The page serves this distro's browser runtime: <c>/api/control/runtime</c> names Echoes in browser mode.
    /// A desktop-mode or pre-contract console is not opened in a browser.
    /// </summary>
    public static async Task<bool> IsWebRuntimeReadyAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, WebRuntimeUrl);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MetadataLimit)
            {
                return false;
            }

            return IsBrowserRuntimeReport(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool IsBrowserRuntimeReport(byte[] json)
    {
        try
        {
            using var report = JsonDocument.Parse(json);
            return ReadString(report.RootElement, "application") == ModId && ReadString(report.RootElement, "mode") == "browser";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The companion's product version: X.Y.Z for Main, X.Y.Z-beta.N for Beta (build metadata dropped).</summary>
    private static string? ReadVersion(string executable) =>
        NormalizeRelease(FileVersionInfo.GetVersionInfo(executable).ProductVersion);

    internal static string? NormalizeRelease(string? productVersion)
    {
        var release = productVersion?.Split('+')[0].Trim();
        return release is not null && ReleasePattern.IsMatch(release) ? release : null;
    }

    /// <summary>Beta labels carry "-beta.N"; every other valid release is Main.</summary>
    internal static EchoesChannel ChannelOfRelease(string release) =>
        release.Contains("-beta.", StringComparison.Ordinal) ? EchoesChannel.Beta : EchoesChannel.Main;

    /// <summary>"Main" or "Beta", as the other Dwemer servers name their releases.</summary>
    public static string ChannelLabel(EchoesChannel channel) => channel == EchoesChannel.Beta ? "Beta" : "Main";

    // --- Windows prerequisites --------------------------------------------------------------

    /// <summary>Single Steam library folder that holds Mirthwood, or null when none or several qualify.</summary>
    public static string? FindGameDirectory() => FindGame().Directory;

    /// <summary>Optional Steam discovery. Echoes does not need the game, and several installations are never auto-chosen.</summary>
    public static EchoesGameSearch FindGame()
    {
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is not string steam ||
            string.IsNullOrWhiteSpace(steam))
        {
            return new EchoesGameSearch(null, false);
        }

        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(steam) };
        var folders = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        try
        {
            if (File.Exists(folders) && new FileInfo(folders).Length < MetadataLimit)
            {
                foreach (Match match in Regex.Matches(File.ReadAllText(folders), "\"path\"\\s+\"([^\"]+)\""))
                {
                    libraries.Add(Path.GetFullPath(match.Groups[1].Value.Replace("\\\\", "\\")));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraries)
        {
            try
            {
                var installDirectory = "Mirthwood";
                var manifest = Path.Combine(library, "steamapps", $"appmanifest_{SteamAppId}.acf");
                if (File.Exists(manifest) && new FileInfo(manifest).Length < MetadataLimit)
                {
                    var match = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s+\"([^\"\\\\/]+)\"");
                    if (match.Success)
                    {
                        installDirectory = match.Groups[1].Value;
                    }
                }

                var candidate = Path.Combine(library, "steamapps", "common", installDirectory);
                if (IsValidGameDirectory(candidate))
                {
                    found.Add(Path.GetFullPath(candidate));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }

        return new EchoesGameSearch(found.Count == 1 ? found.First() : null, found.Count > 1);
    }

    /// <summary>The installer converts paths to /mnt/&lt;drive&gt;, so only local drive-letter folders qualify.</summary>
    internal static bool IsLocalDrivePath(string path) =>
        Regex.IsMatch(path, @"^[A-Za-z]:\\", RegexOptions.CultureInvariant) && Path.IsPathFullyQualified(path);

    internal static bool IsValidGameDirectory(string? path) =>
        !string.IsNullOrWhiteSpace(path) && IsLocalDrivePath(path) && File.Exists(Path.Combine(path, GameExecutable));

    /// <summary>Missing Windows runtimes the companion needs. Each entry is a complete, actionable sentence.</summary>
    public static IReadOnlyList<string> CheckWindowsPrerequisites()
    {
        var missing = new List<string>();
        if (!HasWindowsDesktopRuntime10())
        {
            missing.Add($"The .NET 10 Desktop Runtime (x64) is not installed on Windows. Install it from {DotNetDownloadUrl}.");
        }

        if (!HasWebView2Runtime())
        {
            missing.Add($"The Microsoft Edge WebView2 Runtime is not installed. Install the Evergreen runtime from {WebView2DownloadUrl}.");
        }

        return missing;
    }

    private static bool HasWindowsDesktopRuntime10()
    {
        var root = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\dotnet\Setup\InstalledVersions\x64", "InstallLocation", null) as string;
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        }

        try
        {
            var framework = Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App");
            return Directory.Exists(framework) &&
                   Directory.EnumerateDirectories(framework, "10.*").Any(path => File.Exists(Path.Combine(path, "Microsoft.WindowsDesktop.App.deps.json")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool HasWebView2Runtime()
    {
        foreach (var key in new[]
                 {
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\" + WebView2ClientKey,
                     @"HKEY_LOCAL_MACHINE\SOFTWARE\" + WebView2ClientKey,
                     @"HKEY_CURRENT_USER\Software\" + WebView2ClientKey
                 })
        {
            if (Registry.GetValue(key, "pv", null) is string version && !string.IsNullOrWhiteSpace(version) && version != "0.0.0.0")
            {
                return true;
            }
        }

        return false;
    }

    // --- Distro prerequisites ---------------------------------------------------------------

    /// <summary>Runs the read-only distro probe. The probe runs as root because the installer does.</summary>
    public async Task<EchoesLinuxCheck> CheckLinuxPrerequisitesAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LinuxPrerequisiteTimeout);
        Models.CommandResult result;
        try
        {
            result = await wsl.RunWslAsync(
                    ["-d", wsl.DistroName, "-u", "root", "--exec", "/bin/sh", "-c", LinuxPrerequisiteScript],
                    null,
                    timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new EchoesLinuxCheck([$"The {wsl.DistroName} distro did not answer the prerequisite check within {LinuxPrerequisiteTimeout.TotalMinutes:0} minutes. " +
                    "Make sure DwemerDistro starts, then check again."], false);
        }

        return new EchoesLinuxCheck(ParseLinuxPrerequisites(result, wsl.DistroName), UsesSystemd(result.StandardOutput),
            result.Succeeded && MissingDotNet(result.StandardOutput));
    }

    /// <summary>The probe completed and reported the .NET 10 ASP.NET Core Runtime as missing.</summary>
    internal static bool MissingDotNet(string? output)
    {
        var lines = (output ?? string.Empty).Split('\n').Select(line => line.Trim()).ToArray();
        return lines.Contains("ECHOES_PREREQUISITES_CHECKED")
               && lines.Any(line => line is "MISSING dotnet" or "MISSING usr-bin-dotnet" or "MISSING aspnetcore-10");
    }

    internal static bool UsesSystemd(string? output) =>
        (output ?? string.Empty).Split('\n').Any(line => line.Trim() == "SUPERVISOR systemd");

    /// <summary>
    /// A failed probe never passes, even when its sentinel was printed: the exit code decides first. The
    /// probe prints only tool names, so its output carries no secrets; the excerpt is still bounded.
    /// </summary>
    internal static IReadOnlyList<string> ParseLinuxPrerequisites(Models.CommandResult result, string distro)
    {
        if (!result.Succeeded)
        {
            var detail = DescribeProbeFailure(result.StandardError + "\n" + result.StandardOutput);
            return [$"The {distro} distro could not be checked (exit code {result.ExitCode}{(detail.Length == 0 ? string.Empty : ": " + detail)}). " +
                    "Make sure DwemerDistro is installed and starts, then check again."];
        }

        return ParseLinuxPrerequisites(result.StandardOutput, distro);
    }

    /// <summary>The last few meaningful output lines on one line, without NUL or control characters, bounded.</summary>
    internal static string DescribeProbeFailure(string? output)
    {
        var lines = (output ?? string.Empty)
            .Split('\n')
            .Select(line => new string(line.Where(character => !char.IsControl(character)).ToArray()).Trim())
            .Where(line => line.Length > 0 && line != "ECHOES_PREREQUISITES_CHECKED")
            .TakeLast(3);
        var text = string.Join(" | ", lines);
        return text.Length <= DiagnosticLimit ? text : text[..DiagnosticLimit] + "…";
    }

    internal static IReadOnlyList<string> ParseLinuxPrerequisites(string? output, string distro)
    {
        var lines = (output ?? string.Empty).Split('\n').Select(line => line.Trim()).ToArray();
        if (!lines.Contains("ECHOES_PREREQUISITES_CHECKED"))
        {
            return [$"The {distro} distro could not be checked. Make sure DwemerDistro is installed and starts, then check again."];
        }

        var missing = lines
            .Where(line => line.StartsWith("MISSING ", StringComparison.Ordinal))
            .Select(line => line["MISSING ".Length..])
            .ToHashSet(StringComparer.Ordinal);
        var messages = new List<string>();
        if (missing.Contains("systemd"))
        {
            messages.Add($"systemd is not running in {distro}. Mirthwood: Echoes runs its server as a systemd service.");
        }

        if (missing.Contains("start-stop-daemon"))
        {
            messages.Add($"{distro} does not run systemd and is missing 'start-stop-daemon', which Mirthwood: Echoes uses instead. Run Update Distro in Settings, then check again.");
        }

        if (missing.Contains("postgresql-running"))
        {
            messages.Add($"PostgreSQL is not running in {distro}. Start DwemerDistro so its database is online, then check again.");
        }

        if (missing.Contains("dotnet") || missing.Contains("usr-bin-dotnet") || missing.Contains("aspnetcore-10"))
        {
            messages.Add($"The .NET 10 ASP.NET Core Runtime is not installed at /usr/bin/dotnet in {distro}. " +
                         "Install .NET 10 Runtime from the Components tab, then check again.");
        }

        if (missing.Contains("psql") || missing.Contains("postgresql-service"))
        {
            messages.Add($"PostgreSQL is not available in {distro}. Run Update Distro in Settings, then check again.");
        }

        foreach (var tool in missing.Where(token => token is not ("systemd" or "start-stop-daemon" or "postgresql-running" or "dotnet" or "usr-bin-dotnet" or "aspnetcore-10" or "psql" or "postgresql-service")).Order(StringComparer.Ordinal))
        {
            messages.Add($"{distro} is missing the installer tool '{DisplayName(tool)}'. Run Update Distro in Settings, then check again.");
        }

        return messages;
    }

    // --- Published release ------------------------------------------------------------------

    /// <summary>
    /// The newest published release of <paramref name="channel"/>, or null when that channel has none.
    /// The public release list never includes drafts; a channel never falls back to the other one.
    /// </summary>
    public static async Task<EchoesRelease?> GetReleaseAsync(HttpClient http, EchoesChannel channel, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
        request.Headers.UserAgent.ParseAdd("DwemerDistro-Launcher/" + LauncherConstants.LauncherVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            throw new HttpRequestException("GitHub is limiting requests. Try again later.");
        }

        response.EnsureSuccessStatusCode();
        return SelectRelease(await ReadReleaseListAsync(response.Content, cancellationToken).ConfigureAwait(false), channel);
    }

    /// <summary>
    /// Reads the release list without ever holding more than the 4 MiB limit, whether or not the
    /// response states its length, and whatever length it states.
    /// </summary>
    internal static async Task<byte[]> ReadReleaseListAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MetadataLimit)
        {
            throw new InvalidDataException("The release list is too large.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > MetadataLimit)
            {
                throw new InvalidDataException("The release list is too large.");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    /// <summary>
    /// Picks the highest version of the channel from a release list. Main takes published, non-prerelease
    /// vX.Y.Z tags; Beta takes published prereleases tagged vX.Y.Z-beta.N. Drafts, other tags and
    /// releases whose prerelease flag disagrees with their tag are ignored. The chosen release must carry
    /// Mirthwood-Echoes-Server-&lt;release&gt;.zip; it is never swapped for an older one that does.
    /// </summary>
    internal static EchoesRelease? SelectRelease(byte[] json, EchoesChannel channel)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("GitHub returned an unexpected release list.");
        }

        JsonElement? best = null;
        (int, int, int, int) bestOrder = default;
        foreach (var candidate in document.RootElement.EnumerateArray())
        {
            if (candidate.ValueKind != JsonValueKind.Object ||
                !candidate.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !candidate.TryGetProperty("prerelease", out var prerelease) ||
                prerelease.ValueKind != (channel == EchoesChannel.Beta ? JsonValueKind.True : JsonValueKind.False) ||
                ReadString(candidate, "tag_name") is not { } tag ||
                ParseTag(tag, channel) is not { } order)
            {
                continue;
            }

            if (best is null || order.CompareTo(bestOrder) > 0)
            {
                best = candidate;
                bestOrder = order;
            }
        }

        return best is { } release ? ReadRelease(release, channel) : null;
    }

    /// <summary>The numeric sort key of a channel tag (Main uses 0 for the Beta number), or null.</summary>
    internal static (int, int, int, int)? ParseTag(string tag, EchoesChannel channel)
    {
        var match = (channel == EchoesChannel.Beta ? BetaTagPattern : MainTagPattern).Match(tag);
        if (!match.Success)
        {
            return null;
        }

        var parts = new int[4];
        for (var index = 1; index < match.Groups.Count; index++)
        {
            if (!int.TryParse(match.Groups[index].Value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out parts[index - 1]))
            {
                return null;
            }
        }

        return (parts[0], parts[1], parts[2], parts[3]);
    }

    private static EchoesRelease ReadRelease(JsonElement root, EchoesChannel channel)
    {
        var tag = ReadString(root, "tag_name")!;
        var release = tag[1..];
        var version = channel == EchoesChannel.Beta ? release[..release.IndexOf('-')] : release;
        var label = ChannelLabel(channel);
        var expectedName = $"Mirthwood-Echoes-Server-{release}.zip";
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (ReadString(asset, "name") != expectedName)
                {
                    continue;
                }

                var url = ReadString(asset, "browser_download_url");
                if (url != ReleaseDownloadPrefix + tag + "/" + expectedName)
                {
                    throw new InvalidDataException($"The Mirthwood: Echoes {label} release asset has an unexpected download address.");
                }

                var size = asset.TryGetProperty("size", out var sizeValue) && sizeValue.TryGetInt64(out var parsedSize) ? parsedSize : 0;
                if (size <= 0 || size > DownloadLimit)
                {
                    throw new InvalidDataException($"The Mirthwood: Echoes {label} release asset has an invalid size.");
                }

                string? sha256 = null;
                if (ReadString(asset, "digest") is { } digestText && digestText.StartsWith("sha256:", StringComparison.Ordinal))
                {
                    sha256 = digestText["sha256:".Length..].ToLowerInvariant();
                    if (!Regex.IsMatch(sha256, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant))
                    {
                        throw new InvalidDataException($"The Mirthwood: Echoes {label} release asset has an invalid checksum.");
                    }
                }

                return new EchoesRelease(channel, tag, version, release, expectedName, url, size, sha256);
            }
        }

        throw new InvalidDataException($"The newest {label} release, {tag}, has no {expectedName} package yet. Try again later.");
    }

    /// <summary>Downloads the release asset from GitHub hosts only, checking its size and published digest.</summary>
    public static async Task<string> DownloadReleaseAsync(HttpClient http, EchoesRelease release, string directory, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(directory, release.AssetName);
        var address = release.DownloadUrl;
        for (var redirect = 0; redirect < 6; redirect++)
        {
            var uri = new Uri(address);
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Host is not ("github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com"))
            {
                throw new InvalidDataException("The Mirthwood: Echoes package must download from GitHub.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("DwemerDistro-Launcher/" + LauncherConstants.LauncherVersion);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                address = new Uri(uri, location).AbsoluteUri;
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != release.Size)
            {
                throw new InvalidDataException("The Mirthwood: Echoes package size differs from its release.");
            }

            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            {
                var buffer = new byte[65536];
                long total = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
                {
                    total += read;
                    if (total > release.Size)
                    {
                        throw new InvalidDataException("The Mirthwood: Echoes package is larger than its release.");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                if (total != release.Size)
                {
                    throw new InvalidDataException("The Mirthwood: Echoes package download was incomplete.");
                }
            }

            if (release.Sha256 is not null)
            {
                await using var verify = File.OpenRead(path);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(verify, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
                if (hash != release.Sha256)
                {
                    throw new InvalidDataException("The Mirthwood: Echoes package failed its SHA-256 check.");
                }
            }

            return path;
        }

        throw new HttpRequestException("Too many GitHub redirects.");
    }

    // --- Package validation -----------------------------------------------------------------

    /// <summary>Creates a fresh, empty staging folder owned by this operation.</summary>
    public static string CreateStagingDirectory()
    {
        var path = Path.Combine(StagingRoot, "stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Removes only a staging folder this service created; never follows a link.</summary>
    public static void DeleteStagingDirectory(string? path)
    {
        if (path is null || !Directory.Exists(path) || IsReparsePoint(path) ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(StagingRoot), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(path).StartsWith("stage-", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LauncherLogService.Operation($"Mirthwood: Echoes staging folder was left for later cleanup: {ex.Message}");
        }
    }

    /// <summary>
    /// Extracts a package ZIP into an empty folder, refusing absolute, parent, device, link and duplicate
    /// entries, then validates the extracted layout and product identity.
    /// </summary>
    public static EchoesPackage ExtractPackage(string zipPath, string destination, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destination);
        if (Directory.EnumerateFileSystemEntries(destination).Any())
        {
            throw new IOException("The package staging folder is not empty.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count is 0 or > EntryLimit)
        {
            throw new InvalidDataException("The file is not a Mirthwood: Echoes server package.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        var buffer = new byte[65536];
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (!IsSafeEntryName(name) || !seen.Add(name.TrimEnd('/')))
            {
                throw new InvalidDataException("The package contains an unsafe or duplicate path and was not installed.");
            }

            var fileType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (fileType is not (0 or 0x8000 or 0x4000))
            {
                throw new InvalidDataException("The package contains a link or special file and was not installed.");
            }

            var target = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The package contains a path outside its folder and was not installed.");
            }

            if (name.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            total += entry.Length;
            if (total > ExtractLimit)
            {
                throw new InvalidDataException("The package is larger than expected and was not installed.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var data = entry.Open();
            long written = 0;
            int read;
            while ((read = data.Read(buffer, 0, buffer.Length)) != 0)
            {
                written += read;
                if (written > entry.Length)
                {
                    throw new InvalidDataException("A package file is larger than its archive entry.");
                }

                output.Write(buffer, 0, read);
            }

            if (written != entry.Length)
            {
                throw new InvalidDataException("A package file is truncated.");
            }
        }

        return ValidatePackage(ResolvePackageRoot(destination));
    }

    /// <summary>The package may sit at the archive root or inside one top-level folder.</summary>
    internal static string ResolvePackageRoot(string extracted)
    {
        if (File.Exists(Path.Combine(extracted, "app", "bundle", "manifest.json")))
        {
            return extracted;
        }

        var directories = Directory.GetDirectories(extracted);
        if (directories.Length == 1 && Directory.GetFiles(extracted).Length == 0 &&
            File.Exists(Path.Combine(directories[0], "app", "bundle", "manifest.json")))
        {
            return directories[0];
        }

        throw new InvalidDataException("The file does not have the Mirthwood: Echoes server package layout.");
    }

    internal static bool IsSafeEntryName(string name)
    {
        if (name.Length is 0 or > 400 || name.StartsWith('/') || name.Contains('\\') || name.Contains(':') ||
            name.Any(char.IsControl))
        {
            return false;
        }

        var segments = name.EndsWith('/') ? name[..^1].Split('/') : name.Split('/');
        return segments.All(segment =>
            segment.Length is > 0 and <= 200 &&
            segment is not ("." or "..") &&
            !segment.EndsWith('.') && !segment.EndsWith(' ') &&
            segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) < 0 &&
            !ReservedName.IsMatch(segment));
    }

    /// <summary>Checks the files the installer requires and the manifest's exact product identity.</summary>
    public static EchoesPackage ValidatePackage(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!IsLocalDrivePath(root + Path.DirectorySeparatorChar))
        {
            throw new InvalidDataException("Choose a Mirthwood: Echoes package on a local drive (for example C:\\).");
        }

        if (!Directory.Exists(root) || IsReparsePoint(root))
        {
            throw new InvalidDataException("The Mirthwood: Echoes package folder was not found.");
        }

        foreach (var relative in RequiredPackageFiles)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path) || IsReparsePoint(path))
            {
                throw new InvalidDataException($"The Mirthwood: Echoes package is incomplete: {relative} is missing.");
            }
        }

        var manifestPath = Path.Combine(root, "app", "bundle", "manifest.json");
        if (new FileInfo(manifestPath).Length > MetadataLimit)
        {
            throw new InvalidDataException("The Mirthwood: Echoes package manifest is too large.");
        }

        using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        var id = ReadString(manifest.RootElement, "id");
        var name = ReadString(manifest.RootElement, "name");
        var version = ReadString(manifest.RootElement, "version");
        if (id != ModId || name != ProductName)
        {
            throw new InvalidDataException("This package does not identify itself as Mirthwood: Echoes.");
        }

        if (version is null || !VersionPattern.IsMatch(version))
        {
            throw new InvalidDataException("The Mirthwood: Echoes package has an invalid version.");
        }

        var channel = ParsePackageChannel(manifest.RootElement, version)
            ?? throw new InvalidDataException("The Mirthwood: Echoes package has an invalid release channel or label.");
        // A package that declares its kind installs without the game or systemd and carries the runtime helper.
        string? kind = null;
        if (manifest.RootElement.TryGetProperty("package", out var kindValue))
        {
            kind = kindValue.ValueKind == JsonValueKind.String ? kindValue.GetString() : null;
            if (kind is not ("full" or "server-only"))
            {
                throw new InvalidDataException("The Mirthwood: Echoes package declares an unknown package kind.");
            }

            var helper = Path.Combine(root, "app", "echoes-runtime.py");
            if (!File.Exists(helper) || IsReparsePoint(helper))
            {
                throw new InvalidDataException("The Mirthwood: Echoes package is incomplete: app/echoes-runtime.py is missing.");
            }
        }

        return new EchoesPackage(root, version, channel.Channel, channel.Release, kind);
    }

    /// <summary>
    /// The manifest's channel and release label, matching Update-Server.ps1 and the Echoes validator.
    /// Packages from before release channels (0.9.0) carry neither and are Main releases of their
    /// version. A field that is present must be a string; anything inconsistent is null.
    /// </summary>
    internal static (EchoesChannel Channel, string Release)? ParsePackageChannel(JsonElement manifest, string version)
    {
        string? Field(string name) => manifest.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : "\0"
            : null;

        var channel = Field("channel") ?? "main";
        var release = Field("release") ?? version;
        return channel switch
        {
            "main" when release == version => (EchoesChannel.Main, release),
            "beta" when release.StartsWith(version + "-beta.", StringComparison.Ordinal) &&
                        BetaTagPattern.IsMatch("v" + release) => (EchoesChannel.Beta, release),
            _ => null
        };
    }

    /// <summary>A downloaded package must be exactly the selected release: same version, channel and label.</summary>
    internal static void CheckPackageMatchesRelease(EchoesPackage package, EchoesRelease release)
    {
        if (package.Channel != release.Channel)
        {
            throw new InvalidDataException(
                $"The downloaded package is a {ChannelLabel(package.Channel)} build, but the {ChannelLabel(release.Channel)} release {release.Tag} was selected. Nothing was installed.");
        }

        if (package.Version != release.Version || package.Release != release.Release)
        {
            throw new InvalidDataException($"The downloaded package version {package.Release} differs from its release {release.Tag}. Nothing was installed.");
        }
    }

    // --- Installer --------------------------------------------------------------------------

    /// <summary>
    /// The package's own updater, always with this launcher's distro (its default names another distro)
    /// and the Steam folder chosen here, or -NoGame when there is none. Saves keep the updater's default location.
    /// </summary>
    internal static string[] BuildInstallerArguments(EchoesPackage package, string distro, string? gameDirectory) =>
    [
        "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
        "-File", Path.Combine(package.Root, "Update-Server.ps1"),
        "-Package", package.Root,
        "-Distro", distro,
        .. gameDirectory is null ? ["-NoGame"] : new[] { "-GameDir", gameDirectory }
    ];

    public Task<Models.CommandResult> RunInstallerAsync(
        EchoesPackage package,
        string? gameDirectory,
        Action<string>? output = null,
        CancellationToken cancellationToken = default)
    {
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return processRunner.RunHiddenAsync(powershell, BuildInstallerArguments(package, wsl.DistroName, gameDirectory), output, cancellationToken);
    }

    /// <summary>
    /// Root-owned app service descriptor: Core's start_env starts and stops the installed runtime from it at
    /// distro start and shutdown. On a Core without that folder reader the file is unused. Written atomically
    /// with the same bytes as Core's update.sh compatibility step, and only when the runtime helper exists.
    /// </summary>
    internal static readonly string AppServiceScript = $$"""
        [ -f {{InstalledRoot}}/echoes-runtime.py ] || exit 0
        umask 022
        install -d -o root -g root -m 755 /etc/dwemerdistro/app-services.d || exit 1
        tmp=$(mktemp /etc/dwemerdistro/app-services.d/.{{ModId}}.XXXXXX) || exit 1
        printf '%s\n' '{"schema_version": 1, "id": "{{ModId}}", "name": "{{ProductName}}", "user": "root", "runner": "/usr/bin/python3", "runner_args": ["-I", "-B"], "script": "{{InstalledRoot}}/echoes-runtime.py", "probe_args": ["capabilities"], "start_args": ["web", "start"], "stop_args": ["web", "stop"]}' > "$tmp" \
            && chmod 644 "$tmp" && mv -f "$tmp" /etc/dwemerdistro/app-services.d/{{ModId}}.json || { rm -f "$tmp"; exit 1; }
        """.ReplaceLineEndings("\n");

    /// <summary>Writes the app service descriptor as root after an install; true when it is in place or not needed.</summary>
    public async Task<bool> WriteAppServiceDescriptorAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LinuxPrerequisiteTimeout);
        try
        {
            var result = await wsl.RunWslAsync(
                    ["-d", wsl.DistroName, "-u", "root", "--exec", "/bin/sh", "-c", AppServiceScript], null, timeout.Token)
                .ConfigureAwait(false);
            return result.Succeeded;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    // --- Helpers ----------------------------------------------------------------------------

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static string DisplayName(string value)
    {
        var visible = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return visible.Length <= 64 ? visible : visible[..64];
    }
}
