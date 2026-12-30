using RaysLoader.Services;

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
    /// <summary>One original file.</summary>
    Bunkr,
    /// <summary>The page of an album. The queue reads its list and puts the files in its place.</summary>
    BunkrAlbum,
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

    /// <summary>The file of a listing, or null when it cannot be downloaded or told apart from others.</summary>
    internal static BunkrOriginalFile? TryCreate(BunkrMediaItem item) =>
        // The download refuses a name that does not fit the kind of file, so it is not offered either.
        item is { IsEligible: true, Page: { } page } && BunkrFileIdentity.Of(item).IsUsable && BunkrFileName.Create(item.DisplayName, item.Kind) is { } name
            ? new()
            {
                Page = page,
                Uuid = item.Uuid,
                ProviderId = item.ProviderId,
                Name = name,
                Kind = item.Kind,
                SizeBytes = item.SizeBytes,
            }
            : null;

    /// <summary>Leaves out the name and link, which are private.</summary>
    public override string ToString() => $"Bunkr original ({Kind})";
}

/// <summary>What the queue adds in the place of an album.</summary>
/// <param name="Problem">Why the files are not everything in the album. Empty when nothing is known to be missing.</param>
/// <param name="Skipped">How many files were left out on purpose, because only videos and images are downloaded. They are not a problem.</param>
internal sealed record BunkrAlbumFiles(IReadOnlyList<DownloadRequest> Files, string Problem, int Skipped = 0)
{
    /// <summary>What the album says when it was added without a problem but left out files on purpose.</summary>
    /// <param name="added">How many files the queue added, which leaves out those already in it.</param>
    internal string SkippedText(int added) => Skipped switch
    {
        <= 0 => string.Empty,
        1 => $"{added} {(added == 1 ? "file" : "files")} added. 1 file was skipped, because it is not a video or image.",
        _ => $"{added} {(added == 1 ? "file" : "files")} added. {Skipped} files were skipped, because they are not videos or images.",
    };
}

public sealed record DownloadRequest
{
    public required string Url { get; init; }
    public required string OutputDirectory { get; init; }
    public DownloadProvider Provider { get; init; }

    /// <summary>
    /// Save into a folder named after what is downloaded, inside <see cref="OutputDirectory"/>. That one
    /// always stays the folder that the user chose.
    /// </summary>
    public bool SubfolderByTitle { get; init; }

    /// <summary>
    /// The title for that folder, as the site gave it. It is made safe when the folder is used. For yt-dlp it
    /// is only set for a playlist that was analyzed. While it is empty, the provider finds the title itself.
    /// </summary>
    public string SubfolderTitle { get; init; } = string.Empty;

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

    /// <summary>Nothing but the output folder applies to a Bunkr file.</summary>
    internal static DownloadRequest ForBunkrFile(BunkrOriginalFile file, string outputDirectory) => new()
    {
        Url = file.Page.AbsoluteUri,
        OutputDirectory = outputDirectory,
        Provider = DownloadProvider.Bunkr,
        BunkrFile = file,
    };

    internal static DownloadRequest ForBunkrAlbum(Uri page, string outputDirectory) => new()
    {
        Url = page.AbsoluteUri,
        OutputDirectory = outputDirectory,
        Provider = DownloadProvider.BunkrAlbum,
    };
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
