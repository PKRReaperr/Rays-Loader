using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RaysLoader.Models;

namespace RaysLoader.Services;

/// <summary>Turns the output of gallery-dl --dump-json into a result. Every value in it is untrusted.</summary>
internal static partial class BunkrListingParser
{
    // Message types in the dump. An error entry is added when extraction stops early, even with exit code 0.
    private const int DirectoryMessage = 2;
    private const int FileMessage = 3;
    private const int ErrorMessage = -1;

    private const int MaximumNameLength = 200;
    internal const string UnsafeNameCharacters = "<>:\"/\\|?*";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.Ordinal)
    {
        "mp4", "m4v", "mov", "mkv", "webm", "avi", "wmv", "flv", "mpg", "mpeg", "ts", "mts", "m2ts", "3gp", "ogv",
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.Ordinal)
    {
        "jpg", "jpeg", "jfif", "png", "gif", "webp", "bmp", "tif", "tiff", "avif", "heic", "heif",
    };

    public static BunkrInspectionResult Read(BunkrSource source, string json, GalleryDlDiagnostics diagnostics, int exitCode)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind is JsonValueKind.Array) return Read(source, document.RootElement, diagnostics, exitCode);
        }
        catch (JsonException)
        {
            // The exception is dropped because its text can quote the output.
        }

        return Fail(source, diagnostics, exitCode, BunkrInspectionProblem.MalformedOutput);
    }

    private static BunkrInspectionProblem ToolProblem(GalleryDlDiagnostics diagnostics, int exitCode) =>
        !diagnostics.HasErrors && exitCode == 0 ? BunkrInspectionProblem.None
        : diagnostics.Problem is BunkrInspectionProblem.None ? BunkrInspectionProblem.ToolError
        : diagnostics.Problem;

    /// <summary>An error that the tool reported explains a failure better than what is wrong with its output.</summary>
    private static BunkrInspectionResult Fail(BunkrSource source, GalleryDlDiagnostics diagnostics, int exitCode, BunkrInspectionProblem otherwise) =>
        BunkrInspectionResult.Failed(
            source,
            ToolProblem(diagnostics, exitCode) is var problem and not BunkrInspectionProblem.None ? problem : otherwise,
            diagnostics.RetryAfter);

    private static BunkrInspectionResult Read(BunkrSource source, JsonElement messages, GalleryDlDiagnostics diagnostics, int exitCode)
    {
        BunkrAlbum? album = null;
        long? minimumSize = null;
        var listed = new List<BunkrMediaItem>();
        var fileCount = 0;
        long? totalSize = 0;
        var issues = BunkrListingIssues.None;

        foreach (var message in messages.EnumerateArray())
        {
            switch (ReadMessageType(message))
            {
                case DirectoryMessage when message.GetArrayLength() >= 2 && message[1].ValueKind is JsonValueKind.Object:
                    album ??= ReadAlbum(source, message[1], out minimumSize);
                    break;

                case FileMessage when message.GetArrayLength() >= 3 && message[2].ValueKind is JsonValueKind.Object:
                    album ??= ReadAlbum(source, message[2], out minimumSize);
                    var item = ReadItem(source, message[2], ReadText(message[1]), ++fileCount);
                    totalSize = item.SizeBytes is { } size && totalSize <= long.MaxValue - size ? totalSize + size : null;
                    listed.Add(item);
                    break;

                case ErrorMessage when message.GetArrayLength() >= 2 && message[1].ValueKind is JsonValueKind.Object:
                    diagnostics.AddError($"{ReadString(message[1], "error")}: {ReadString(message[1], "message")}");
                    break;

                default:
                    issues |= BunkrListingIssues.UnreadableEntries;
                    break;
            }
        }

        var problem = ToolProblem(diagnostics, exitCode);
        if (problem is not BunkrInspectionProblem.None) issues |= BunkrListingIssues.ToolErrors;

        if (fileCount == 0)
        {
            // Only the album can say that it is empty. No files for any other reason is a failure.
            var reportsEmpty = source.Kind is BunkrSourceKind.Album && issues is BunkrListingIssues.None &&
                album is { ReportedCount: 0, ReportedSizeBytes: null or 0 };
            return reportsEmpty
                ? new BunkrInspectionResult { Source = source, Status = BunkrListingStatus.Empty, Album = album }
                : Fail(source, diagnostics, exitCode, BunkrInspectionProblem.NothingListed);
        }

        var items = DropDuplicates(listed);
        if (source.Kind is BunkrSourceKind.File)
        {
            if (items.Count != 1 || items[0].Slug != source.Id)
                return BunkrInspectionResult.Failed(source, BunkrInspectionProblem.UnexpectedContent, diagnostics.RetryAfter);
        }
        else
        {
            if (album?.ReportedCount > fileCount) issues |= BunkrListingIssues.FewerFilesThanCounted;
            if (album?.ReportedCount < fileCount) issues |= BunkrListingIssues.MoreFilesThanCounted;
            if (totalSize < minimumSize) issues |= BunkrListingIssues.SmallerThanAlbumSize;
        }

        const BunkrListingIssues MissingFiles = BunkrListingIssues.FewerFilesThanCounted | BunkrListingIssues.SmallerThanAlbumSize |
            BunkrListingIssues.UnreadableEntries | BunkrListingIssues.ToolErrors;
        var status = source.Kind is BunkrSourceKind.File
            ? issues is BunkrListingIssues.None ? BunkrListingStatus.Complete : BunkrListingStatus.Uncertain
            : (issues & MissingFiles) != 0 ? BunkrListingStatus.Partial : BunkrListingStatus.Uncertain;

        return new BunkrInspectionResult
        {
            Source = source,
            Status = status,
            Problem = problem,
            Issues = issues,
            Album = album,
            Items = items.ToArray(),
            DuplicateCount = fileCount - items.Count,
            MissingCount = issues.HasFlag(BunkrListingIssues.FewerFilesThanCounted) ? album!.ReportedCount - fileCount : null,
            RetryAfter = diagnostics.RetryAfter,
        };
    }

    /// <summary>
    /// Keeps the first entry of every file. A file without a UUID is one that only its provider ID and
    /// page name, so it is refused when another entry has one of the two with something else.
    /// </summary>
    private static List<BunkrMediaItem> DropDuplicates(List<BunkrMediaItem> listed)
    {
        var claims = listed.Select(BunkrFileIdentity.Of).ToArray();
        var sharedIds = FindShared(claims.Where(claim => claim.Page is not null), claim => claim.ProviderId, claim => claim.Slug);
        // Here an entry with a UUID and no provider ID contradicts too, because nothing shows that it is the same file.
        var sharedSlugs = FindShared(claims.Where(claim => claim is { IsUsable: true, Slug.Length: > 0 }), claim => claim.Slug, claim => claim.ProviderId);
        var pagesWithUuid = claims.Where(claim => claim.Uuid is not null).Select(claim => claim.Page).ToHashSet();

        var items = new List<BunkrMediaItem>();
        var uuids = new HashSet<Guid>();
        var pages = new HashSet<(string, string)>();
        foreach (var item in listed)
        {
            if (item.Uuid is { } uuid)
            {
                if (uuids.Add(uuid)) items.Add(item);
            }
            else if (BunkrFileIdentity.Of(item).Page is not { } page)
            {
                // Not a repetition of anything, as far as the listing says.
                items.Add(item);
            }
            else if (sharedIds.Contains(item.ProviderId) || sharedSlugs.Contains(item.Slug))
            {
                items.Add(item.IsEligible ? item with { SkipReason = BunkrSkipReason.AmbiguousIdentity } : item);
            }
            else if (!pagesWithUuid.Contains(page) && pages.Add(page))
            {
                items.Add(item);
            }
        }

        return items;
    }

    /// <summary>The keys whose entries do not all have the same other half, or have more than one UUID.</summary>
    private static HashSet<string> FindShared(IEnumerable<BunkrFileIdentity> claims, Func<BunkrFileIdentity, string> key, Func<BunkrFileIdentity, string> other) => claims
        .GroupBy(key, StringComparer.Ordinal)
        .Where(group => group.Select(other).Distinct(StringComparer.Ordinal).Skip(1).Any() ||
            group.Where(claim => claim.Uuid is not null).Select(claim => claim.Uuid).Distinct().Skip(1).Any())
        .Select(group => group.Key)
        .ToHashSet(StringComparer.Ordinal);

    private static int? ReadMessageType(JsonElement message) =>
        message.ValueKind is JsonValueKind.Array && message.GetArrayLength() > 0 &&
        message[0].ValueKind is JsonValueKind.Number && message[0].TryGetInt32(out var type) ? type : null;

    private static BunkrAlbum? ReadAlbum(BunkrSource source, JsonElement fields, out long? minimumSize)
    {
        var size = ReadAlbumSize(ReadString(fields, "album_size"), out minimumSize);
        var id = source.Kind is BunkrSourceKind.Album ? source.Id : CleanText(ReadString(fields, "album_id"));
        if (id.Length == 0) return null;
        return new BunkrAlbum(
            id,
            CleanText(ReadString(fields, "album_name")),
            ReadCount(fields),
            size);
    }

    private static BunkrMediaItem ReadItem(BunkrSource source, JsonElement fields, string link, int position)
    {
        Guid? uuid = Guid.TryParseExact(ReadString(fields, "uuid"), "D", out var parsed) && parsed != Guid.Empty ? parsed : null;
        // The tool gives it as text. A number would not pass the check before the transfer either.
        var providerId = ReadString(fields, "id_url") is var id && BunkrFileIdentity.IsProviderId(id) ? id : string.Empty;
        var slug = ReadString(fields, "slug");
        Uri? page;
        if (source.Kind is BunkrSourceKind.File)
        {
            // Keep the page that just gave this file. Another form of it is not known to work.
            slug = slug.Length == 0 ? source.Id : Uri.UnescapeDataString(slug);
            page = source.Page;
        }
        else
        {
            page = source.TryCreateFilePage(slug);
            if (page is null) slug = string.Empty;
        }

        var name = CleanText(ReadString(fields, "name"));
        var extension = ReadExtension(ReadString(fields, "extension"));
        if (extension.Length == 0 && name.LastIndexOf('.') is var dot and >= 0) extension = ReadExtension(name[(dot + 1)..]);
        var mimeType = ReadMimeType(fields);
        var kind = Classify(mimeType, extension);
        var availability = HasOriginal(link) ? BunkrAvailability.Unknown : BunkrAvailability.Unavailable;

        return new BunkrMediaItem
        {
            Position = position,
            Uuid = uuid,
            Slug = slug,
            ProviderId = providerId,
            Page = page,
            DisplayName = CreateDisplayName(name, slug, extension, position),
            Extension = extension,
            Kind = kind,
            MimeType = mimeType,
            // The extractor writes 0 when the page gives no size.
            SizeBytes = ReadNumber(fields, "size") is > 0 and <= long.MaxValue and var size ? (long)size : null,
            Duration = ReadNumber(fields, "duration") is > 0 and <= 31_536_000 and var seconds ? TimeSpan.FromSeconds((double)seconds) : null,
            Width = ReadPixels(fields, "width"),
            Height = ReadPixels(fields, "height"),
            Date = DateTime.TryParseExact(ReadString(fields, "date"), ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
            Thumbnail = ReadThumbnail(ReadString(fields, "thumbnail"), uuid),
            Availability = availability,
            SkipReason = uuid is null && providerId.Length == 0 ? BunkrSkipReason.MissingIdentity
                : page is null ? BunkrSkipReason.MissingPage
                : kind is BunkrMediaKind.Unsupported ? BunkrSkipReason.UnsupportedType
                : availability is BunkrAvailability.Unavailable ? BunkrSkipReason.Unavailable
                : BunkrSkipReason.None,
        };
    }

    private static BunkrMediaKind Classify(string? mimeType, string extension)
    {
        // A generic binary type says nothing about the content.
        if (mimeType is not (null or "application/octet-stream" or "binary/octet-stream"))
        {
            return mimeType.StartsWith("video/", StringComparison.Ordinal) ? BunkrMediaKind.Video
                : mimeType.StartsWith("image/", StringComparison.Ordinal) ? BunkrMediaKind.Image
                : BunkrMediaKind.Unsupported;
        }

        return ClassifyExtension(extension);
    }

    internal static BunkrMediaKind ClassifyExtension(string extension) =>
        VideoExtensions.Contains(extension) ? BunkrMediaKind.Video
        : ImageExtensions.Contains(extension) ? BunkrMediaKind.Image
        : BunkrMediaKind.Unsupported;

    /// <summary>The link is only looked at here. It is signed, so it does not go into the item.</summary>
    private static bool HasOriginal(string link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        !uri.AbsolutePath.EndsWith("/maint.mp4", StringComparison.OrdinalIgnoreCase) &&
        !uri.AbsolutePath.EndsWith("/maintenance-vid.mp4", StringComparison.OrdinalIgnoreCase);

    private static Uri? ReadThumbnail(string text, Guid? uuid) =>
        uuid is { } id && Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
        uri is { Scheme: "https", IsDefaultPort: true, HostNameType: UriHostNameType.Dns, UserInfo: "", Query: "", Fragment: "" } &&
        uri.Host.Contains('.') &&
        uri.Segments[^1].Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase)
            ? uri
            : null;

    private static string? ReadMimeType(JsonElement fields)
    {
        foreach (var field in (string[])["mime_type", "mime", "content_type"])
        {
            var value = ReadString(fields, field).Split(';')[0].Trim().ToLowerInvariant();
            if (MimeTypeRegex().IsMatch(value)) return value;
        }

        return null;
    }

    private static string ReadExtension(string value) => ExtensionRegex().IsMatch(value) ? value.ToLowerInvariant() : string.Empty;

    private static string CreateDisplayName(string name, string slug, string extension, int position)
    {
        var suffix = extension.Length == 0 ? string.Empty : "." + extension;
        // The slug is as untrusted as the name. It only has to stay exact in the page.
        var text = name.Length > 0 ? name : CleanText(slug);
        var stem = text.Length > 0
            ? string.Concat(text.Select(character => UnsafeNameCharacters.Contains(character) ? '_' : character))
            : $"File {position}";
        if (suffix.Length > 0 && stem.Length > suffix.Length && stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            // The name already has its extension. Keep the way it is written.
            suffix = stem[^suffix.Length..];
            stem = stem[..^suffix.Length];
        }

        return Shorten(stem, MaximumNameLength - suffix.Length) + suffix;
    }

    /// <summary>Drops characters that are invisible or reorder the text around them.</summary>
    private static string CleanText(string text)
    {
        var clean = new StringBuilder(Math.Min(text.Length, MaximumNameLength * 2));
        foreach (var rune in text.EnumerateRunes())
        {
            if (clean.Length >= MaximumNameLength * 2) break;
            if (IsHidden(rune)) continue;
            clean.Append(rune);
        }

        return Shorten(clean.ToString().Trim(), MaximumNameLength);
    }

    internal static bool IsHidden(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned;

    internal static string Shorten(string text, int length)
    {
        if (text.Length <= length) return text;
        return text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }

    /// <summary>Reads text such as "1.25 GB", and the smallest size that could be shown that way.</summary>
    private static long? ReadAlbumSize(string text, out long? minimum)
    {
        minimum = null;
        var match = AlbumSizeRegex().Match(text);
        if (!match.Success) return null;
        var digits = match.Groups["number"].Value;
        var number = decimal.Parse(digits, CultureInfo.InvariantCulture);
        var unit = 1L << (10 * "BKMGT".IndexOf(char.ToUpperInvariant(match.Groups["unit"].Value[0])));
        var decimals = digits.IndexOf('.') is var dot and >= 0 ? digits.Length - dot - 1 : 0;
        // Bytes are exact. A larger unit may have been rounded or cut at its last digit.
        var step = unit == 1 ? 0 : new decimal(1, 0, 0, false, (byte)decimals);
        minimum = (long)Math.Ceiling(Math.Max(0, number - step) * unit);
        return (long)(number * unit);
    }

    private static string ReadString(JsonElement fields, string name) =>
        fields.TryGetProperty(name, out var value) ? ReadText(value) : string.Empty;

    private static string ReadText(JsonElement value)
    {
        if (value.ValueKind is not JsonValueKind.String) return string.Empty;
        try
        {
            return value.GetString()!;
        }
        catch (InvalidOperationException)
        {
            // JSON can escape half of a surrogate pair, which is not valid text.
            return string.Empty;
        }
    }

    /// <summary>Only a whole number is a count. Going through a decimal could turn a fraction into zero, which means empty.</summary>
    private static int? ReadCount(JsonElement fields)
    {
        if (!fields.TryGetProperty("count", out var value)) return null;
        var isWhole = value.ValueKind is JsonValueKind.Number
            ? value.TryGetInt32(out var count)
            : int.TryParse(ReadText(value), NumberStyles.None, CultureInfo.InvariantCulture, out count);
        return isWhole && count >= 0 ? count : null;
    }

    private static int? ReadPixels(JsonElement fields, string name) =>
        ReadNumber(fields, name) is >= 1 and <= 1_000_000 and var pixels ? (int)pixels : null;

    private static decimal? ReadNumber(JsonElement fields, string name)
    {
        if (!fields.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind is JsonValueKind.Number) return value.TryGetDecimal(out var number) ? number : null;
        return decimal.TryParse(ReadText(value), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9]{1,10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionRegex();

    [GeneratedRegex(@"\A[a-z]{1,20}/[a-z0-9][a-z0-9.+-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MimeTypeRegex();

    [GeneratedRegex(@"\A\s*(?<number>[0-9]{1,6}(?:\.[0-9]{1,3})?)\s*(?<unit>B|[KMGT]i?B)\s*\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AlbumSizeRegex();
}
