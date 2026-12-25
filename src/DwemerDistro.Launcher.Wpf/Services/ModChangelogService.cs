using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>One published mod release's notes. <see cref="IsBetaFallback"/> marks a normal release shown because the mod has no beta yet.</summary>
internal sealed record ModChangelog(string Title, string Body, string Url, bool IsBetaFallback);

/// <summary>
/// Reads a mod's changelog from the body of its public GitHub release. Only the unauthenticated release list is
/// read; nothing is downloaded or installed.
/// </summary>
internal static class ModChangelogService
{
    /// <summary>The GitHub repository whose releases carry the mod's changelog, or null for a mod without releases.</summary>
    internal static string? RepositoryFor(string modKey) => modKey switch
    {
        "CHIM" => "Dwemer-Dynamics/CHIM-Legacy",
        "STOBE" => "Dwemer-Dynamics/STOBE",
        "DIALECTIC" => "Dwemer-Dynamics/Dialectic",
        "REIGN" => "Dwemer-Dynamics/Reign",
        // The new CHIM ships only its beta, so its changelog always reads a pre-release.
        "CHIM4" => "Dwemer-Dynamics/CHIM",
        "C3" => "Dwemer-Dynamics/mechwarrior-c3-standalone",
        "ECHOES" => "Dwemer-Dynamics/mirthwood-echoes",
        _ => null
    };

    /// <summary>
    /// The release tag a server version maps to ("v3.5.1", or "v3.5.1-beta" on Beta), or null when the version is
    /// not a plain version number. Parsing keeps the WSL-reported text out of the URL.
    /// </summary>
    internal static string? ReleaseTagFor(string? version, bool beta) =>
        Version.TryParse(version?.Trim(), out var parsed) ? $"v{parsed}{(beta ? "-beta" : string.Empty)}" : null;

    /// <summary>
    /// The newest normal release, or for <paramref name="beta"/> the newest pre-release. A beta channel without any
    /// pre-release shows the newest normal release instead. Null when the repository has no published release.
    /// </summary>
    internal static async Task<ModChangelog?> GetAsync(HttpClient http, string repository, bool beta, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases?per_page=30");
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
        return SelectChangelog(await MirthwoodEchoesService.ReadReleaseListAsync(response.Content, cancellationToken).ConfigureAwait(false), beta);
    }

    /// <summary>Picks the release from GitHub's list, which is newest first. Drafts are skipped.</summary>
    internal static ModChangelog? SelectChangelog(byte[] json, bool beta)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("GitHub returned an unexpected release list.");
        }

        JsonElement? latest = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object ||
                !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("prerelease", out var prerelease))
            {
                continue;
            }

            var isPrerelease = prerelease.ValueKind == JsonValueKind.True;
            if (beta && isPrerelease)
            {
                return ToChangelog(release, isBetaFallback: false);
            }

            if (!isPrerelease)
            {
                latest ??= release;
                if (!beta)
                {
                    break;
                }
            }
        }

        return latest is { } normal ? ToChangelog(normal, isBetaFallback: beta) : null;
    }

    private static ModChangelog ToChangelog(JsonElement release, bool isBetaFallback)
    {
        static string Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;

        var title = Text(release, "name");
        var body = Text(release, "body");
        return new ModChangelog(
            title.Length > 0 ? title : Text(release, "tag_name"),
            body.Length > 0 ? body : "This release has no changelog.",
            Text(release, "html_url"),
            isBetaFallback);
    }
}
