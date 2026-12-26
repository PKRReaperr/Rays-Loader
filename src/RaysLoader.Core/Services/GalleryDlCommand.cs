using RaysLoader.ProcessManagement;

namespace RaysLoader.Services;

/// <summary>What every run of gallery-dl has in common, so that inspections and downloads see the same site.</summary>
internal static class GalleryDlCommand
{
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
