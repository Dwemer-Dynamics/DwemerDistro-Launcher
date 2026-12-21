using System.IO;
using System.Net;
using System.Net.Sockets;

namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>Resolve only the update host. Neither the resolver nor the answer is installed in the distro.</summary>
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

    internal static async Task<IPAddress?> ResolveAsync(WslService wsl, IPAddress? server, CancellationToken token)
    {
        if (server is null) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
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
            // A DNS timeout is a failed lookup, not a user cancellation.
        }

        throw new InvalidOperationException("Git Update DNS could not resolve github.com. Check the server or choose System default in Settings.");
    }
}
