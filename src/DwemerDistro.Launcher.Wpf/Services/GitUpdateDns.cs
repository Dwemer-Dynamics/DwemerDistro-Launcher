using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using DwemerDistro.Launcher.Wpf.Models;

namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>Git uses a temporary host mapping. Changing distro DNS requires a separate opt-in.</summary>
internal static class GitUpdateDns
{
    internal static IPAddress? ParseServer(string? text)
    {
        var value = text?.Trim();
        // Reject abbreviated, octal and numeric IPv4 forms, scoped addresses and non-address input.
        if (!IPAddress.TryParse(value, out var address) || value.Contains('%') ||
            (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != value) ||
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
            return null;

        return address;
    }

    internal static async Task<bool> ApplyToDistroAsync(WslService wsl, IPAddress server)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await wsl.RunDistroAsUserWithInputAsync("root", ["/usr/bin/python3", "-I", "-", server.ToString()],
            DistroDnsScript, cancellationToken: timeout.Token).ConfigureAwait(false);
        return result.Succeeded && result.StandardOutput.Trim() == "DNS_APPLIED";
    }

    // Replace the distro's symlink itself, never the WSL host's resolver file. Keep unrelated settings
    // and restore both originals if the selected provider cannot resolve the update host inside Linux.
    private const string DistroDnsScript = """
        import os, re, stat, subprocess, sys, tempfile
        from pathlib import Path

        server = sys.argv[1]
        if server not in ('1.1.1.1', '8.8.8.8'):
            sys.exit(1)
        conf, resolv = Path('/etc/wsl.conf'), Path('/etc/resolv.conf')
        originals = {}
        for path in (conf, resolv):
            if path == resolv and path.is_symlink():
                originals[path] = os.readlink(path)
            elif not os.path.lexists(path):
                originals[path] = None
            else:
                info = path.lstat()
                if not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o022:
                    sys.exit(1)
                originals[path] = path.read_bytes()

        text = (originals[conf] or b'').decode('utf-8')
        lines = text.splitlines(keepends=True)
        network = key = None
        section = ''
        for i, line in enumerate(lines):
            if line.lstrip().startswith('['):
                section = line.strip().split(']', 1)[0][1:].strip().lower()
                if section == 'network':
                    if network is not None:
                        sys.exit(1)
                    network = i
            elif section == 'network' and re.match(r'(?i)^\s*generateResolvConf\s*=', line):
                if key is not None:
                    sys.exit(1)
                key = i
        setting = 'generateResolvConf = false\n'
        if key is not None:
            lines[key] = setting
        elif network is not None:
            lines[network] = lines[network].rstrip('\r\n') + '\n' + setting
        else:
            lines.append(('\n' if text else '') + '[network]\n' + setting)

        old = originals[resolv]
        extra = b'' if not isinstance(old, bytes) else b''.join(
            line for line in old.splitlines(keepends=True) if not re.match(rb'^\s*nameserver\s', line))
        updates = {conf: ''.join(lines).encode(), resolv: ('nameserver ' + server + '\n').encode() + extra}
        with tempfile.TemporaryDirectory(dir=conf.parent) as tmp:
            changed = []
            try:
                for path, data in updates.items():
                    staged = Path(tmp) / path.name
                    staged.write_bytes(data)
                    if isinstance(originals[path], bytes):
                        info = path.stat()
                        os.chown(staged, info.st_uid, info.st_gid)
                        staged.chmod(info.st_mode & 0o777)
                    else:
                        staged.chmod(0o644)
                    if originals[path] is not None:
                        os.link(path, staged.with_suffix('.old'), follow_symlinks=False)
                    os.replace(staged, path)
                    changed.append(path)
                subprocess.run(['/usr/bin/getent', '-s', 'dns', 'ahostsv4', 'github.com'],
                               stdout=subprocess.DEVNULL, timeout=8, check=True)
            except BaseException:
                for path in reversed(changed):
                    if originals[path] is None:
                        path.unlink()
                    else:
                        os.replace(Path(tmp) / path.with_suffix('.old').name, path)
                raise
        print('DNS_APPLIED')
        """;

    internal static async Task<IPAddress?> ResolveAsync(WslService wsl, IPAddress? server, CancellationToken token)
    {
        if (server is null) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var queryingDns = false;
        try
        {
            var options = await wsl.RunDistroAsUserAsync(LauncherConstants.DistroUser, ["git", "help", "--config"],
                cancellationToken: timeout.Token).ConfigureAwait(false);
            if (!options.Succeeded || !options.StandardOutput.Contains("http.curloptResolve", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("This distro cannot use a custom Git Update DNS. Choose System default in Settings.");

            // Only the parsed numeric server reaches the command. Keep the hostname for certificate verification.
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var query = $"Resolve-DnsName github.com -Type A -DnsOnly -NoHostsFile -QuickTimeout -Server '{server}' " +
                        "-ErrorAction Stop | Where-Object Type -eq A | Select-Object -ExpandProperty IPAddress";
            queryingDns = true;
            var result = await new ProcessRunner().RunHiddenAsync(shell,
                ["-NoProfile", "-NonInteractive", "-Command", query], cancellationToken: timeout.Token).ConfigureAwait(false);
            if (result.Succeeded)
            {
                foreach (var line in result.StandardOutput.Split('\n'))
                {
                    if (ParseServer(line) is { AddressFamily: AddressFamily.InterNetwork } answer)
                        return answer;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (!queryingDns) throw new InvalidOperationException("Timed out checking Git support in DwemerDistro.");
        }

        throw new GitDnsLookupException();
    }
}

internal sealed class GitDnsLookupException() : InvalidOperationException(
    "Git Update DNS could not resolve github.com. Check the server or choose System default in Settings.") { }

internal sealed record GitDnsChoice(IPAddress Server, bool ApplyToDistro);

/// <summary>One prompt per update batch. Keep the choice provisional through every remaining stage.</summary>
internal sealed class GitDnsRetry(
    IPAddress? savedServer,
    Func<IPAddress?, CancellationToken, Task<IPAddress?>> resolve,
    Func<CancellationToken, GitDnsChoice?> prompt)
{
    private bool _prompted;
    public GitDnsChoice? Choice { get; private set; }
    public CommandResult? DeclinedFailure { get; private set; }

    // Require Git's own HTTPS failure for this host. A DNS error from a package installer is unrelated.
    internal static bool IsLookupFailure(CommandResult result)
    {
        const string pattern = @"^fatal: unable to access 'https://github\.com/[^'\r\n]*': Could not resolve host: github\.com[ \t]*\r?$";
        const RegexOptions options = RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        return !result.Succeeded && (Regex.IsMatch(result.StandardError, pattern, options) ||
                                     Regex.IsMatch(result.StandardOutput, pattern, options));
    }

    public async Task<CommandResult> RunAsync(Func<IPAddress?, Task<CommandResult>> run, CancellationToken token,
        Func<bool>? canRetry = null)
    {
        token.ThrowIfCancellationRequested();
        CommandResult failed;
        try
        {
            var host = await resolve(Choice?.Server ?? savedServer, token).ConfigureAwait(false);
            failed = await run(host).ConfigureAwait(false);
            if (_prompted || !IsLookupFailure(failed) || canRetry?.Invoke() == false) return failed;
        }
        catch (GitDnsLookupException ex) when (!_prompted)
        {
            failed = new CommandResult(1, "", ex.Message);
        }

        token.ThrowIfCancellationRequested();
        _prompted = true;
        Choice = prompt(token);
        token.ThrowIfCancellationRequested();
        if (Choice is null)
        {
            DeclinedFailure = failed;
            return failed;
        }

        var retryHost = await resolve(Choice.Server, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await run(retryHost).ConfigureAwait(false);
    }
}
