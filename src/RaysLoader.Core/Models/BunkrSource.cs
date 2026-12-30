using System.Text.RegularExpressions;

namespace RaysLoader.Models;

public enum BunkrSourceKind
{
    Album,
    File,
}

public enum BunkrLinkStatus
{
    /// <summary>Not a Bunkr link. It belongs to the ordinary yt-dlp path.</summary>
    Unrelated,
    /// <summary>Points at Bunkr, or claims to, but must not be passed to any tool.</summary>
    Invalid,
    Supported,
}

public enum BunkrLinkProblem
{
    None,
    Host,
    Credentials,
    Port,
    Path,
}

/// <summary><see cref="Source"/> is set only for a supported link.</summary>
public sealed record BunkrLink(BunkrLinkStatus Status, BunkrSource? Source, BunkrLinkProblem Problem);

/// <summary>
/// A validated, normalized Bunkr album or file page. <see cref="Classify"/> is the only way to
/// get one, so code that takes a source never sees an unchecked link.
/// </summary>
public sealed partial record BunkrSource
{
    private const int MaximumFileIdLength = 255;

    // The exact domains listed by the Bunkr extractor of gallery-dl 1.32.22, current and legacy.
    // Its looser URL pattern also matches domains that it has no other knowledge of; those stay out.
    private static readonly HashSet<string> Hosts = new(StringComparer.Ordinal)
    {
        "bunkr.ac", "bunkr.by", "bunkr.ci", "bunkr.cr", "bunkr.cx", "bunkr.fi", "bunkr.lv", "bunkr.ph", "bunkr.pk",
        "bunkr.ps", "bunkr.si", "bunkr.sk", "bunkr.sx", "bunkr.ws", "bunkr.black", "bunkr.red", "bunkr.media", "bunkr.site",
        "bunkr.ax", "bunkr.la", "bunkr.su", "bunkr.ru", "bunkr.to", "bunkr.is", "bunkr.cat", "bunkrr.ru", "bunkrr.su",
    };

    private BunkrSource(BunkrSourceKind kind, string id, Uri page)
    {
        Kind = kind;
        Id = id;
        Page = page;
    }

    public BunkrSourceKind Kind { get; }

    /// <summary>The album ID or file slug from the path, unescaped.</summary>
    public string Id { get; }

    /// <summary>The page on HTTPS, without a query or fragment. Equivalent links share it.</summary>
    public Uri Page { get; }

    /// <summary>Leaves out the link, which is private, so that a source can appear in diagnostics.</summary>
    public override string ToString() => Kind is BunkrSourceKind.Album ? "Bunkr album" : "Bunkr file";

    public static BunkrLink Classify(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https")) return new(BunkrLinkStatus.Unrelated, null, BunkrLinkProblem.None);

        var host = uri.IdnHost.ToLowerInvariant();
        if (host.EndsWith('.')) host = host[..^1];
        if (!Hosts.Contains(host))
        {
            return host.Split('.').Any(label => ProviderLabelRegex().IsMatch(label))
                ? Invalid(BunkrLinkProblem.Host)
                : new(BunkrLinkStatus.Unrelated, null, BunkrLinkProblem.None);
        }

        if (uri.UserInfo.Length > 0) return Invalid(BunkrLinkProblem.Credentials);
        if (!uri.IsDefaultPort) return Invalid(BunkrLinkProblem.Port);
        if (IsRewritten(uri.OriginalString)) return Invalid(BunkrLinkProblem.Path);

        // A leading slash gives an empty first part, and one trailing slash is harmless.
        var parts = uri.AbsolutePath.Split('/');
        if (parts.Length is not (3 or 4) || (parts.Length == 4 && parts[3].Length > 0)) return Invalid(BunkrLinkProblem.Path);

        var id = Uri.UnescapeDataString(parts[2]);
        BunkrSourceKind? kind = parts[1] switch
        {
            "a" when AlbumIdRegex().IsMatch(id) => BunkrSourceKind.Album,
            "f" or "v" or "i" or "d" when IsFileId(id) => BunkrSourceKind.File,
            _ => null,
        };
        return kind is { } known
            ? new(BunkrLinkStatus.Supported, new BunkrSource(known, id, CreatePage(host, parts[1], id)), BunkrLinkProblem.None)
            : Invalid(BunkrLinkProblem.Path);
    }

    /// <summary>The page of one file in this album, on the album's own host.</summary>
    internal Uri? TryCreateFilePage(string slug) => IsFileId(slug) ? CreatePage(Page.Host, "f", slug) : null;

    private static Uri CreatePage(string host, string type, string id) => new($"https://{host}/{type}/{Uri.EscapeDataString(id)}");

    /// <summary>
    /// Whether <see cref="Uri"/> turned the path into another one, by resolving dot segments or
    /// reading backslashes as slashes. The query and fragment stay as they are.
    /// </summary>
    private static bool IsRewritten(string link)
    {
        var end = link.IndexOfAny(['?', '#']);
        var beforeQuery = end < 0 ? link : link[..end];
        return beforeQuery.Contains('\\') ||
            beforeQuery.Split('/').Any(part => part.Replace("%2e", ".", StringComparison.OrdinalIgnoreCase) is "." or "..");
    }

    // The ID becomes one path segment, so nothing in it may change what the link points to.
    private static bool IsFileId(string id) =>
        id.Length is > 0 and <= MaximumFileIdLength &&
        id.Any(char.IsLetterOrDigit) &&
        !id.Any(character => char.IsControl(character) || character is '/' or '\\' or '%' or '?' or '#' or '"' or '<' or '>' or '|' or '\uFFFD');

    private static BunkrLink Invalid(BunkrLinkProblem problem) => new(BunkrLinkStatus.Invalid, null, problem);

    [GeneratedRegex(@"\Abunkr+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderLabelRegex();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AlbumIdRegex();
}
