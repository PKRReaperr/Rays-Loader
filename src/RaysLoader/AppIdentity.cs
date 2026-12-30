using System.Reflection;
using RaysLoader.Services;

namespace RaysLoader;

internal static class AppIdentity
{
#if RAYSLOADER_DEV
    public static bool IsDevelopment => true;

    /// <summary>
    /// The build version a DEV installer carries, stamped by scripts\build-dev-installer.ps1.
    /// Null for a local build, which has no version to compare an update with.
    /// </summary>
    public static ReleaseVersion? DevBuildVersion { get; } = ReadDevBuildVersion();
#if RAYSLOADER_TEST
    /// <summary>The invented update to show, when TEST was started with one. It never contacts GitHub and installs nothing.</summary>
    public static Preview.UpdatePreviewScenario? UpdatePreview { get; } = Preview.UpdatePreviewService.ReadScenario(
        Environment.GetCommandLineArgs(), Environment.GetEnvironmentVariable(Preview.UpdatePreviewService.EnvironmentVariable));
    public static bool IsUpdatePreview => UpdatePreview is not null;
    public static bool ApplicationUpdatesEnabled => IsUpdatePreview;
    public const string UpdateChannelName = "Preview";
    // A DEV build with a folder of its own, so that it can run beside an installed DEV app.
    public const string DataDirectoryName = "RaysLoaderTest";
    public const string DisplayName = "Ray's Loader TEST";
    public const string DevelopmentLabel = "TEST";
#else
    public static bool IsUpdatePreview => false;
    public static bool ApplicationUpdatesEnabled => DevBuildVersion is not null;
    public const string UpdateChannelName = "DEV";
    public const string DataDirectoryName = "RaysLoaderDev";
    public const string DisplayName = "Ray's Loader DEV";
    public const string DevelopmentLabel = "DEV";
#endif
    public const string LogoAssetPath = "Assets/RaysLoader.Dev.png";
    public const string IconFileName = "RaysLoader.Dev.ico";
#else
    public static bool IsDevelopment => false;
    public static ReleaseVersion? DevBuildVersion => null;
    public static bool IsUpdatePreview => false;
    public static bool ApplicationUpdatesEnabled => true;
    public const string UpdateChannelName = "Stable";
    public const string DataDirectoryName = "RaysLoader";
    public const string DisplayName = "Ray's Loader";
    public const string DevelopmentLabel = "";
    public const string LogoAssetPath = "Assets/RaysLoader.png";
    public const string IconFileName = "RaysLoader.ico";
#endif

    public static string LogoUri => $"ms-appx:///{LogoAssetPath}";
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataDirectoryName);

#if RAYSLOADER_DEV
    private static ReleaseVersion? ReadDevBuildVersion()
    {
        var value = typeof(AppIdentity).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key.Equals("DevBuildVersion", StringComparison.Ordinal))?.Value;
        return ReleaseVersion.TryParseTag(value, out var version) ? version : null;
    }
#endif
}
