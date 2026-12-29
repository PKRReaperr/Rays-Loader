using System.Text.Json;
using RaysLoader.ProcessManagement;

namespace RaysLoader.Services;

/// <summary>What every run of gallery-dl has in common, so that inspections and downloads see the same site.</summary>
internal static class GalleryDlCommand
{
    private const string ModuleName = "raysbunkr";

#if RAYSLOADER_NIGHTLY
    internal const bool UsesOwnExtractors = true;
#else
    internal const bool UsesOwnExtractors = false;
#endif

    /// <summary>
    /// Puts the Bunkr extractors that come with the app before the ones of gallery-dl. They are only ever
    /// read from the app's own folder, and only that one module of it. Without it, gallery-dl uses its own.
    /// </summary>
    internal static IReadOnlyList<string> ExtractorArguments(bool isEnabled, string appDirectory)
    {
        var folder = Path.Combine(appDirectory, "GalleryDl");
        if (!isEnabled || !File.Exists(Path.Combine(folder, ModuleName + ".py"))) return [];

        // The null stands for the extractors of gallery-dl itself.
        var sources = new object?[] { new { from = folder, import = new[] { ModuleName } }, null };
        return ["-o", "extractor.module-sources=" + JsonSerializer.Serialize(sources)];
    }

    /// <param name="proxy">As <see cref="YtDlpArgumentBuilder.EffectiveProxy(Settings.AppSettings?, Models.DownloadRequest?)"/> gives it.</param>
    /// <param name="arguments">What this run does, ending with its link.</param>
    public static ProcessRequest Create(string tool, string? proxy, int maximumLineLength, IEnumerable<string> arguments, string? workingDirectory = null)
    {
        List<string> all =
        [
            "--config-ignore",
            "--no-input",
            "--no-colors",
            "--no-postprocessors",
            // Keeps the cache in memory, so it neither reads nor adds to the user's saved sessions.
            "-o", "cache.file=null",
            // Per request. The default of 4 would multiply with the attempts made by Ray's Loader.
            "--retries", "1",
            "--http-timeout", "30",
        ];
        all.AddRange(ExtractorArguments(UsesOwnExtractors, AppContext.BaseDirectory));
        if (!string.IsNullOrEmpty(proxy)) all.AddRange(["--proxy", proxy]);
        all.AddRange(arguments);

        return new ProcessRequest(
            tool,
            all,
            workingDirectory,
            // An empty proxy asks for a direct connection. gallery-dl would take the one from Windows instead.
            proxy is "" ? new Dictionary<string, string?> { ["NO_PROXY"] = "*" } : null)
        {
            MaximumLineLength = maximumLineLength,
        };
    }
}
