using System.Reflection;
using RaysLoader.Services;

namespace RaysLoader;

internal static class AppIdentity
{
#if RAYSLOADER_NIGHTLY
    public static UpdateChannel Channel => UpdateChannel.Nightly;
    public const string DataDirectoryName = "RaysLoaderNightly";
    public const string DisplayName = "Ray's Loader Nightly";
    public const string EditionLabel = "Nightly";
    public const string LogoAssetPath = "Assets/RaysLoader.png";
    public const string IconFileName = "RaysLoader.ico";
    public static ReleaseVersion? BuildVersion { get; } = ReadBuildVersion("NightlyBuildVersion");
#elif RAYSLOADER_DEV
    public static UpdateChannel Channel => UpdateChannel.Development;

    /// <summary>
    /// The build version a DEV installer carries, stamped by scripts\build-dev-installer.ps1.
    /// Null for a local build, which has no version to compare an update with.
    /// </summary>
    public static ReleaseVersion? BuildVersion { get; } = ReadBuildVersion("DevBuildVersion");
#if RAYSLOADER_TEST
    // A DEV build with a folder of its own, so that it can run beside an installed DEV app.
    public const string DataDirectoryName = "RaysLoaderTest";
    public const string DisplayName = "Ray's Loader TEST";
    public const string EditionLabel = "TEST";
#else
    public const string DataDirectoryName = "RaysLoaderDev";
    public const string DisplayName = "Ray's Loader DEV";
    public const string EditionLabel = "DEV";
#endif
    public const string LogoAssetPath = "Assets/RaysLoader.Dev.png";
    public const string IconFileName = "RaysLoader.Dev.ico";
#else
    public static UpdateChannel Channel => UpdateChannel.Stable;
    public static ReleaseVersion? BuildVersion => null;
    public const string DataDirectoryName = "RaysLoader";
    public const string DisplayName = "Ray's Loader";
    public const string EditionLabel = "";
    public const string LogoAssetPath = "Assets/RaysLoader.png";
    public const string IconFileName = "RaysLoader.ico";
#endif

    public static bool IsPreview => Channel.RollingTag is not null;
    public static bool ApplicationUpdatesEnabled => !IsPreview || BuildVersion is not null;
    public static string LogoUri => $"ms-appx:///{LogoAssetPath}";
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataDirectoryName);

#if RAYSLOADER_DEV || RAYSLOADER_NIGHTLY
    private static ReleaseVersion? ReadBuildVersion(string key)
    {
        var value = typeof(AppIdentity).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key.Equals(key, StringComparison.Ordinal))?.Value;
        return ReleaseVersion.TryParseTag(value, out var version) ? version : null;
    }
#endif
}
