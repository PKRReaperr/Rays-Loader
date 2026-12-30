using System.Globalization;
using System.Text.RegularExpressions;
using RaysLoader.Models;

namespace RaysLoader.Services;

/// <summary>
/// Reduces gallery-dl's messages to a category and a waiting time. The text itself can
/// contain private and signed links, so none of it is kept.
/// </summary>
internal sealed partial class GalleryDlDiagnostics
{
    private BunkrInspectionProblem _problem;
    private bool _serviceFailed;
    private bool _albumDeleted;

    public bool HasErrors { get; private set; }

    /// <summary>
    /// gallery-dl says "Album deleted" when Bunkr's API answers 400, whatever the reason was. It only
    /// counts when no request to that API failed, in either order because two streams are read.
    /// </summary>
    public BunkrInspectionProblem Problem =>
        _albumDeleted && !_serviceFailed ? Worse(_problem, BunkrInspectionProblem.NotFound) : _problem;

    public TimeSpan? RetryAfter { get; private set; }

    /// <summary>Reads one line of standard error, such as "[bunkr][error] HttpError: ...".</summary>
    public void Observe(string line)
    {
        var match = LogLineRegex().Match(line);
        var level = match.Groups["level"];
        ReadRetryAfter(line);
        // A line in another form, such as a crash report, only matters if the run fails.
        if (!level.Success) Note(line);
        else if (level.ValueSpan is "error" or "critical") AddError(line);
        // Says why a transfer failed. The error that follows only says that it did.
        else if (level.ValueSpan is "warning" && match.Groups["source"].ValueSpan.StartsWith("downloader.")) Note(line);
    }

    public void AddError(string text)
    {
        HasErrors = true;
        ReadRetryAfter(text);
        Note(text);
    }

    private void Note(string text)
    {
        var isService = ServiceRequestRegex().IsMatch(text);
        _serviceFailed |= isService;
        if (AlbumDeletedRegex().IsMatch(text)) _albumDeleted = true;
        else _problem = Worse(_problem, Categorize(text, isService));
    }

    // One failed run can print several errors. The one that says how to proceed wins.
    private static BunkrInspectionProblem Worse(BunkrInspectionProblem current, BunkrInspectionProblem problem) =>
        current is BunkrInspectionProblem.None || Rank(problem) < Rank(current) ? problem : current;

    private static int Rank(BunkrInspectionProblem problem) => problem switch
    {
        BunkrInspectionProblem.RateLimited => 0,
        BunkrInspectionProblem.AccessDenied => 1,
        BunkrInspectionProblem.NotFound => 2,
        BunkrInspectionProblem.Network => 3,
        BunkrInspectionProblem.ServiceError => 4,
        _ => 5,
    };

    private void ReadRetryAfter(string text)
    {
        if (RetryAfterRegex().Match(text) is not { Success: true } match) return;
        var delay = TimeSpan.FromSeconds(int.Parse(match.Groups["seconds"].ValueSpan, CultureInfo.InvariantCulture));
        // One run asks several servers. A shorter delay from one does not end the wait for another.
        if (RetryAfter is not { } longest || delay > longest) RetryAfter = delay;
    }

    private static BunkrInspectionProblem Categorize(string text, bool isService)
    {
        // gallery-dl quotes the status, as in '404 Not Found', which keeps digits in a link from matching.
        if (HttpStatusRegex().Match(text) is { Success: true } match)
        {
            return int.Parse(match.Groups["status"].ValueSpan, CultureInfo.InvariantCulture) switch
            {
                429 => BunkrInspectionProblem.RateLimited,
                401 or 403 => BunkrInspectionProblem.AccessDenied,
                408 or >= 500 => BunkrInspectionProblem.Network,
                _ when isService => BunkrInspectionProblem.ServiceError,
                404 or 410 => BunkrInspectionProblem.NotFound,
                _ => BunkrInspectionProblem.ToolError,
            };
        }

        if (ChallengeRegex().IsMatch(text)) return BunkrInspectionProblem.AccessDenied;
        if (NotFoundRegex().IsMatch(text)) return BunkrInspectionProblem.NotFound;
        return ConnectionRegex().IsMatch(text) ? BunkrInspectionProblem.Network : BunkrInspectionProblem.ToolError;
    }

    [GeneratedRegex(@"\A\[(?<source>[^\]]*)\]\[(?<level>[a-z]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex LogLineRegex();

    [GeneratedRegex(@"'(?<status>[1-5][0-9]{2}) [A-Za-z]", RegexOptions.CultureInvariant)]
    private static partial Regex HttpStatusRegex();

    [GeneratedRegex(@"\bretry-after\b[\s:='""]{1,4}(?<seconds>[0-9]{1,9})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RetryAfterRegex();

    [GeneratedRegex(@"\bChallengeError\b|\bCF challenge\b", RegexOptions.CultureInvariant)]
    private static partial Regex ChallengeRegex();

    // A failed request to the API or to the service that signs links, neither of which is a page of an album or
    // file. Only the path counts: after a 403 gallery-dl repeats the same path on another Bunkr domain, which
    // has no such service and answers 404.
    [GeneratedRegex(@"'[1-5][0-9]{2} [^']*' for 'https?://[^/?#'\s]+/(?:api/|sign(?:[?#']|\z))", RegexOptions.CultureInvariant)]
    private static partial Regex ServiceRequestRegex();

    [GeneratedRegex(@"\bAlbum deleted\b", RegexOptions.CultureInvariant)]
    private static partial Regex AlbumDeletedRegex();

    [GeneratedRegex(@"\bNotFoundError\b", RegexOptions.CultureInvariant)]
    private static partial Regex NotFoundRegex();

    [GeneratedRegex(@"\b(?:ConnectionPool|ConnectionError|ConnectTimeout|ReadTimeout|ProxyError|SSLError|timed out)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionRegex();
}
