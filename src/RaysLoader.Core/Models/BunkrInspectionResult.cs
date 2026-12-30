namespace RaysLoader.Models;

public enum BunkrListingStatus
{
    /// <summary>Nothing usable was read. <see cref="BunkrInspectionResult.Problem"/> says why.</summary>
    Failed,
    /// <summary>The album itself reports that it has no files.</summary>
    Empty,
    /// <summary>Files are known to be missing, or the tool reported errors while it listed them.</summary>
    Partial,
    /// <summary>Nothing points to missing files, but nothing proves that the listing is complete either.</summary>
    Uncertain,
    /// <summary>A single-file page gave its one file. An album never gets this status.</summary>
    Complete,
}

[Flags]
public enum BunkrListingIssues
{
    None = 0,
    FewerFilesThanCounted = 1,
    MoreFilesThanCounted = 2,
    SmallerThanAlbumSize = 4,
    UnreadableEntries = 8,
    ToolErrors = 16,
}

public enum BunkrInspectionProblem
{
    None,
    MissingTool,
    LaunchFailed,
    TimedOut,
    OutputTooLarge,
    MalformedOutput,
    NothingListed,
    UnexpectedContent,
    RateLimited,
    AccessDenied,
    NotFound,
    Network,
    /// <summary>Bunkr's own API rejected a request. It does not tell whether the album or file still exists.</summary>
    ServiceError,
    ToolError,
}

/// <summary>
/// <see cref="ReportedCount"/> is the length of the extractor's own list, so a match with the
/// files proves nothing. <see cref="ReportedSizeBytes"/> is rounded text from the album page.
/// </summary>
public sealed record BunkrAlbum(string Id, string Title, int? ReportedCount, long? ReportedSizeBytes)
{
    /// <summary>Leaves out the ID and title, which are private.</summary>
    public override string ToString() => "Bunkr album";
}

/// <summary>What one inspection found. It holds no tool output, signed links or request headers.</summary>
public sealed record BunkrInspectionResult
{
    public required BunkrSource Source { get; init; }

    /// <summary>What a folder for the files of this album is named after. Albums without a title stay apart.</summary>
    internal string FolderTitle => Album?.Title is { Length: > 0 } title ? title : $"Bunkr album {Source.Id}";
    public required BunkrListingStatus Status { get; init; }

    /// <summary>Why the inspection failed, or what interrupted a partial or uncertain listing.</summary>
    public BunkrInspectionProblem Problem { get; init; }

    public BunkrListingIssues Issues { get; init; }

    /// <summary>The album that was listed, or the one that a single file says it belongs to.</summary>
    public BunkrAlbum? Album { get; init; }

    /// <summary>Every distinct file in listing order, including the ones to skip with their reason.</summary>
    public IReadOnlyList<BunkrMediaItem> Items { get; init; } = [];

    public IEnumerable<BunkrMediaItem> EligibleItems => Items.Where(item => item.IsEligible);

    /// <summary>How many entries repeated a file that is in the list already.</summary>
    public int DuplicateCount { get; init; }

    /// <summary>How many files the extractor counted but did not list, when it is known.</summary>
    public int? MissingCount { get; init; }

    /// <summary>How long the site asked to wait, when the tool exposed it, or the rest of the current cooldown.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>For when gallery-dl is not there, although it should have been installed by now.</summary>
    internal const string MissingToolMessage =
        "gallery-dl was not found and could not be installed. It is needed for Bunkr links only. Check your internet connection and try again, or open the download engine in Settings.";

    /// <summary>A fixed text for the status and problem. It never repeats what the tool printed.</summary>
    public string Message => Status switch
    {
        BunkrListingStatus.Complete => "The file was found.",
        BunkrListingStatus.Empty => "This Bunkr album reports no files.",
        BunkrListingStatus.Uncertain when Source.Kind is BunkrSourceKind.File => "The file was found, but gallery-dl reported a problem.",
        BunkrListingStatus.Uncertain => "The listing may not be complete. Bunkr gives no reliable file count.",
        BunkrListingStatus.Partial => Problem is BunkrInspectionProblem.RateLimited
            ? "Some files are missing from the listing because Bunkr limited the requests."
            : "Some files are missing from the listing.",
        _ => Problem switch
        {
            BunkrInspectionProblem.MissingTool => MissingToolMessage,
            BunkrInspectionProblem.LaunchFailed => "gallery-dl could not be started.",
            BunkrInspectionProblem.TimedOut => "Bunkr took too long to answer.",
            BunkrInspectionProblem.OutputTooLarge => "The listing is too large to read.",
            BunkrInspectionProblem.MalformedOutput => "gallery-dl returned a listing that could not be read.",
            BunkrInspectionProblem.NothingListed => "No files could be listed.",
            BunkrInspectionProblem.UnexpectedContent => "The page did not give the one file that it should.",
            BunkrInspectionProblem.RateLimited => "Bunkr is limiting requests. Try again later.",
            BunkrInspectionProblem.AccessDenied => "Bunkr refused the request.",
            BunkrInspectionProblem.NotFound => "The album or file no longer exists.",
            BunkrInspectionProblem.Network => "Bunkr could not be reached.",
            BunkrInspectionProblem.ServiceError => "Bunkr's file service rejected the request. This does not show whether the album or file still exists. Try again later.",
            _ => "gallery-dl could not read this link.",
        },
    };

    /// <summary>Follows <see cref="Message"/>. Empty when it is not known how many files are missing.</summary>
    internal string MissingText => MissingCount is > 0 and var missing ? $" At least {missing} of them could not be listed." : string.Empty;

    /// <summary>Follows <see cref="Message"/>. Empty when the site did not ask to wait.</summary>
    internal string RetryAfterText => Status is BunkrListingStatus.Failed or BunkrListingStatus.Partial && RetryAfter is { } wait && wait > TimeSpan.Zero
        ? (int)Math.Ceiling(wait.TotalMinutes) is var minutes && minutes == 1 ? " Try again in about 1 minute." : $" Try again in about {minutes} minutes."
        : string.Empty;

    /// <summary>Leaves out names and links, which are private.</summary>
    public override string ToString() => $"{Source}: {Status}, {Problem}, {Issues}, {Items.Count} listed";

    internal static BunkrInspectionResult Failed(BunkrSource source, BunkrInspectionProblem problem, TimeSpan? retryAfter = null) =>
        new() { Source = source, Status = BunkrListingStatus.Failed, Problem = problem, RetryAfter = retryAfter };
}
