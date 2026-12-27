namespace RaysLoader.Services;

/// <summary>
/// Where one edition of the app finds its installer on GitHub. All channels read
/// the same public repository and go through the same download and verification.
/// </summary>
public sealed class UpdateChannel
{
    private UpdateChannel(string productName, string releaseUrl, string installerPrefix, string? rollingTag)
    {
        ProductName = productName;
        ReleaseUrl = releaseUrl;
        InstallerPrefix = installerPrefix;
        RollingTag = rollingTag;
    }

    /// <summary>The public app: the latest full release, tagged <c>v&lt;version&gt;</c>.</summary>
    public static UpdateChannel Stable { get; } = new(
        "Ray's Loader",
        GitHubUpdateService.LatestReleaseUrl,
        "RaysLoader-Setup-",
        rollingTag: null);

    /// <summary>
    /// Ray's Loader DEV: one pre-release whose single installer is replaced by each
    /// build. GitHub's latest-release endpoint never returns a pre-release, so the
    /// stable channel cannot pick up a DEV build.
    /// </summary>
    public static UpdateChannel Development { get; } = new(
        "Ray's Loader DEV",
        "https://api.github.com/repos/PKRReaperr/Rays-Loader/releases/tags/dev-latest",
        "RaysLoaderDev-Setup-",
        rollingTag: "dev-latest");

    public static UpdateChannel Nightly { get; } = new(
        "Ray's Loader Nightly",
        "https://api.github.com/repos/PKRReaperr/Rays-Loader/releases/tags/nightly-latest",
        "RaysLoaderNightly-Setup-",
        rollingTag: "nightly-latest");

    public string ProductName { get; }
    public string ReleaseUrl { get; }
    public string InstallerPrefix { get; }

    /// <summary>
    /// The fixed tag of a rolling release, whose version comes from the installer
    /// name. Null when each release has its own version tag.
    /// </summary>
    public string? RollingTag { get; }

    public string InstallerFileName(ReleaseVersion version) => $"{InstallerPrefix}{version}.exe";

    /// <summary>Reads the version from an installer name that is exactly this channel's form.</summary>
    public bool TryParseInstallerName(string? name, out ReleaseVersion version)
    {
        version = default;
        const string Extension = ".exe";
        if (name is null || name.Length <= InstallerPrefix.Length + Extension.Length ||
            !name.StartsWith(InstallerPrefix, StringComparison.Ordinal) ||
            !name.EndsWith(Extension, StringComparison.Ordinal))
        {
            return false;
        }

        return ReleaseVersion.TryParseTag(name[InstallerPrefix.Length..^Extension.Length], out version) &&
            string.Equals(InstallerFileName(version), name, StringComparison.Ordinal);
    }
}
