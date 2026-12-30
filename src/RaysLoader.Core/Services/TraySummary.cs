using RaysLoader.Models;

namespace RaysLoader.Services;

/// <summary>What the icon in the system tray says about the downloads list.</summary>
public static class TraySummary
{
    /// <summary>Windows cuts off a longer text.</summary>
    public const int MaximumLength = 127;

    /// <summary>
    /// The percentage counts files that are finished, not the part of a running one. Cancelled
    /// downloads are not part of the total. An album is not either, because it only stands for
    /// files that are not in the list yet.
    /// </summary>
    public static string Create(string appName, IEnumerable<DownloadTask> downloads)
    {
        int total = 0, completed = 0, reading = 0;
        foreach (var task in downloads)
        {
            if (task.Request.Provider is DownloadProvider.BunkrAlbum)
            {
                if (task.State is DownloadState.Queued or DownloadState.Analyzing) reading++;
                continue;
            }

            if (task.State is DownloadState.Cancelled) continue;
            total++;
            if (task.State is DownloadState.Completed) completed++;
        }

        var lines = new List<string> { appName };
        // Rounded down by the division, so that 100% means every file.
        if (total > 0) lines.Add($"{completed} of {total} {(total == 1 ? "download" : "downloads")} complete ({completed * 100L / total}%)");
        else if (reading == 0) lines.Add("No downloads");
        if (reading > 0) lines.Add($"Reading {reading} Bunkr {(reading == 1 ? "album" : "albums")}");

        var text = string.Join('\n', lines);
        return text.Length <= MaximumLength ? text : text[..MaximumLength];
    }
}
