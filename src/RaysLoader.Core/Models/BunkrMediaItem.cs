namespace RaysLoader.Models;

public enum BunkrMediaKind
{
    Unsupported,
    Video,
    Image,
}

public enum BunkrAvailability
{
    /// <summary>The listing does not say. Only a download attempt can tell.</summary>
    Unknown,
    /// <summary>The listing has no original for this file, or names a maintenance placeholder.</summary>
    Unavailable,
}

public enum BunkrSkipReason
{
    None,
    /// <summary>The file has neither a usable UUID nor a usable provider ID, so it could not be told apart from another one later.</summary>
    MissingIdentity,
    /// <summary>The file has no UUID, and another entry contradicts its provider ID or page.</summary>
    AmbiguousIdentity,
    /// <summary>The file has no usable slug, so there is no page to download it from.</summary>
    MissingPage,
    /// <summary>Neither a video nor an image, or of an unknown type.</summary>
    UnsupportedType,
    Unavailable,
}

/// <summary>
/// One file of a listing. Null and empty values are unknown, not zero. It never holds the
/// link of the original, because that link is signed and expires.
/// </summary>
public sealed record BunkrMediaItem
{
    /// <summary>The place in the listing, from 1. It orders files and must not be used to identify one.</summary>
    public required int Position { get; init; }

    public Guid? Uuid { get; init; }
    public string Slug { get; init; } = string.Empty;

    /// <summary>The site's own ID of the file, or an empty text. It identifies the file on its page when there is no UUID.</summary>
    public string ProviderId { get; init; } = string.Empty;

    /// <summary>The stable page of this one file, to be resolved again for each download.</summary>
    public Uri? Page { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Lowercase, without a dot.</summary>
    public string Extension { get; init; } = string.Empty;

    public BunkrMediaKind Kind { get; init; }
    public string? MimeType { get; init; }
    public long? SizeBytes { get; init; }
    public TimeSpan? Duration { get; init; }

    /// <summary>In pixels. The listings seen so far do not have it.</summary>
    public int? Width { get; init; }
    public int? Height { get; init; }

    /// <summary>The date as the site shows it. It names no time zone, so it must not be converted to one.</summary>
    public DateTime? Date { get; init; }

    /// <summary>The preview from the listing. Its host still has to be checked before anything is requested from it.</summary>
    public Uri? Thumbnail { get; init; }

    public BunkrAvailability Availability { get; init; }
    public BunkrSkipReason SkipReason { get; init; }
    public bool IsEligible => SkipReason is BunkrSkipReason.None;

    /// <summary>Leaves out names and links, which are private.</summary>
    public override string ToString() => $"Bunkr file {Position} ({Kind}, {SkipReason})";
}
