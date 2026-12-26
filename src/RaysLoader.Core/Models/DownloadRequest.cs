namespace RaysLoader.Models;

public enum DownloadMode
{
    Video,
    VideoOnly,
    AudioOnly,
}

public enum ClipDownloadMethod
{
    DownloadThenTrim,
    PartialDownload,
    FastPartialDownload,
}

public sealed record TrimRange(
    bool Enabled = false,
    double StartSeconds = 0,
    double EndSeconds = 0,
    bool ExactBoundaries = false,
    ClipDownloadMethod Method = ClipDownloadMethod.DownloadThenTrim);

/// <summary>Which backend runs a request. Every request that does not say so belongs to yt-dlp.</summary>
public enum DownloadProvider
{
    YtDlp,
    Bunkr,
}

/// <summary>
/// One original Bunkr file, to be saved as it is. It holds the stable page and never the link of
/// the original, because that link is signed and expires. Every attempt resolves the page again.
/// </summary>
public sealed record BunkrOriginalFile
{
    /// <summary>The page of this one file, never of an album.</summary>
    public required Uri Page { get; init; }

    /// <summary>The identity that the page must still have when the file is downloaded. Null when the listing gave none.</summary>
    public required Guid? Uuid { get; init; }

    /// <summary>
    /// The site's own ID of the file, never of an album. Without a <see cref="Uuid"/> the page must
    /// still have this one instead. With a UUID it only helps to recognize a file that was added already.
    /// </summary>
    public string ProviderId { get; init; } = string.Empty;

    /// <summary>With the extension. It is made safe for Windows when the file is saved.</summary>
    public required string Name { get; init; }

    public required BunkrMediaKind Kind { get; init; }

    /// <summary>Null when the listing gave no size.</summary>
    public long? SizeBytes { get; init; }

    /// <summary>Leaves out the name and link, which are private.</summary>
    public override string ToString() => $"Bunkr original ({Kind})";
}

public sealed record DownloadRequest
{
    public required string Url { get; init; }
    public required string OutputDirectory { get; init; }
    public DownloadProvider Provider { get; init; }

    /// <summary>Set for <see cref="DownloadProvider.Bunkr"/> only. The media options below do not apply to it.</summary>
    public BunkrOriginalFile? BunkrFile { get; init; }

    public DownloadMode Mode { get; init; } = DownloadMode.Video;
    public string VideoQuality { get; init; } = "best";
    public string VideoFormatId { get; init; } = string.Empty;
    public string AudioFormatId { get; init; } = string.Empty;
    public string Container { get; init; } = "mp4";
    public string AudioFormat { get; init; } = "mp3";
    public string AudioBitrate { get; init; } = "192K";
    public bool WriteSubtitles { get; init; }
    public string SubtitleLanguages { get; init; } = "all,-live_chat";
    public bool EmbedMetadata { get; init; }
    public bool WriteThumbnail { get; init; }
    public bool DownloadPlaylist { get; init; } = true;
    public string CookiesFile { get; init; } = string.Empty;
    public string BrowserCookies { get; init; } = string.Empty;
    public string AdditionalArguments { get; init; } = string.Empty;
    public string FilenameTemplate { get; init; } = "%(title).200B [%(id)s].%(ext)s";
    public TrimRange Trim { get; init; } = new();
}

public sealed record MediaFormat(
    string Id,
    string Extension,
    string Resolution,
    string VideoCodec,
    string AudioCodec,
    double? Bitrate,
    long? FileSize);

public sealed record MediaMetadata(
    string Url,
    string Title,
    string ThumbnailUrl,
    double? DurationSeconds,
    bool IsPlaylist,
    bool IsLive,
    IReadOnlyList<MediaFormat> Formats,
    string ExtractorName = "");
