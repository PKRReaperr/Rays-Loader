using Microsoft.UI.Xaml;
using RaysLoader.Models;
using RaysLoader.ViewModels;

namespace RaysLoader.Views;

/// <summary>
/// What the downloads page says about its tasks and when. The page binds to these functions,
/// so the wording stays in one place and follows every value it is built from.
/// </summary>
public static class DownloadRowText
{
    /// <summary>What a screen reader announces for the whole row.</summary>
    public static string RowName(string title, DownloadState state) => $"{title}, {state}";

    /// <summary>The format and the site, such as "MP4 1080p from youtube.com".</summary>
    public static string Origin(string format, string host) => string.IsNullOrEmpty(host) ? format : $"{format} from {host}";

    /// <summary>The whole percentage, rounded down so that 99.9% does not read as done.</summary>
    public static string Percent(DownloadState state, bool indeterminate, double percent) =>
        state is DownloadState.Downloading or DownloadState.Processing && !indeterminate ? $"{Math.Floor(percent):0}%" : string.Empty;

    /// <summary>
    /// A queued or running download explains itself. A finished one needs no more than its status,
    /// unless it has more to say, such as an album that skipped files that are not videos or images.
    /// </summary>
    public static Visibility ShowsDetail(DownloadState state, string statusText) => VisibleWhen(state is DownloadState.Queued || IsRunning(state) ||
        (state is DownloadState.Completed && !string.IsNullOrWhiteSpace(statusText) && !statusText.Trim().Equals(state.ToString(), StringComparison.OrdinalIgnoreCase)));

    /// <summary>How fast the download is, how long is left, and what it is doing.</summary>
    public static string Detail(DownloadState state, string operation, string statusText, string speed, string eta)
    {
        if (state is DownloadState.Queued) return "Waiting to start";

        var parts = new List<string>();
        // The task keeps its last speed and time while it merges or converts, where they mean nothing.
        // They come first, because a narrow column cuts off the end.
        if (state is DownloadState.Downloading)
        {
            if (!string.IsNullOrWhiteSpace(speed)) parts.Add(speed.Trim());
            if (!string.IsNullOrWhiteSpace(eta)) parts.Add($"{eta.Trim()} left");
        }

        var activity = string.IsNullOrWhiteSpace(operation) ? statusText.Trim() : operation.Trim();
        // The status above already says a plain "Downloading".
        if (!activity.Equals(state.ToString(), StringComparison.OrdinalIgnoreCase)) parts.Add(activity);
        return string.Join(", ", parts);
    }

    /// <summary>Why the download failed, without line breaks. The log has the rest.</summary>
    public static string Error(string message) => string.IsNullOrWhiteSpace(message)
        ? "Open the log to see what went wrong."
        : string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The icon behind a thumbnail that is missing or still loading.</summary>
    public static string MediaGlyph(DownloadRequest request) => request switch
    {
        { Provider: DownloadProvider.BunkrAlbum } => "\uE8B7",
        { BunkrFile.Kind: BunkrMediaKind.Image } => "\uE8B9",
        { BunkrFile.Kind: not BunkrMediaKind.Video } => "\uE7C3",
        { BunkrFile: null, Mode: DownloadMode.AudioOnly } => "\uE8D6",
        _ => "\uE714",
    };

    public static bool HasAny(int count) => count > 0;

    public static bool HasUnfinished(int running, int queued) => running + queued > 0;

    /// <summary>The ways to add a link are only worth explaining when no filter hides the downloads.</summary>
    public static Visibility ShowsAddHint(DownloadFilter filter) => VisibleWhen(filter is DownloadFilter.All);

    private static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static bool IsRunning(DownloadState state) =>
        state is DownloadState.Preparing or DownloadState.Analyzing or DownloadState.Downloading or DownloadState.Processing;
}
