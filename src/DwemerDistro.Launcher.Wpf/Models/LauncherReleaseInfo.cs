namespace DwemerDistro.Launcher.Wpf.Models;

public sealed class LauncherReleaseInfo
{
    public required Version Version { get; init; }
    public required string TagName { get; init; }
    public required string PackageUrl { get; init; }
    public required string PackageName { get; init; }
    /// <summary>Lower-case hex SHA-256 that GitHub publishes for the release asset.</summary>
    public required string PackageSha256 { get; init; }
    public required long PackageSize { get; init; }
    public string ReleasePageUrl { get; init; } = string.Empty;
}
