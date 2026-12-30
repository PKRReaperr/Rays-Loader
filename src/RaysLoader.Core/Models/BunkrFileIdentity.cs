using System.Text.RegularExpressions;

namespace RaysLoader.Models;

/// <summary>
/// What tells one Bunkr file from another. A UUID decides alone. The site does not give one for every
/// file, and then only its own ID of the file together with the page of the file does. Names,
/// positions and signed links are never part of it.
/// </summary>
internal readonly partial record struct BunkrFileIdentity(Guid? Uuid, string ProviderId, string Slug)
{
    /// <summary>Null when one of the two is missing, because neither is enough without the other.</summary>
    public (string ProviderId, string Slug)? Page => ProviderId.Length > 0 && Slug.Length > 0 ? (ProviderId, Slug) : null;

    public bool IsUsable => Uuid is not null || Page is not null;

    public static BunkrFileIdentity Of(BunkrMediaItem item) => new(item.Uuid, item.ProviderId, item.Slug);

    /// <summary>The slug comes from the page, so the same file on another host of the site has the same identity.</summary>
    public static BunkrFileIdentity Of(BunkrOriginalFile file) => new(
        file.Uuid,
        file.ProviderId,
        BunkrSource.Classify(file.Page).Source is { Kind: BunkrSourceKind.File } page ? page.Id : string.Empty);

    /// <summary>Plain digits in their only spelling, so that equal IDs are equal texts and one can be part of a filter.</summary>
    public static bool IsProviderId(string? text) => text is not null && ProviderIdRegex().IsMatch(text);

    /// <summary>Leaves out the IDs, which are private.</summary>
    public override string ToString() => "Bunkr file identity";

    [GeneratedRegex(@"\A[1-9][0-9]{0,19}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderIdRegex();
}

/// <summary>What was selected in one listing, kept to find the same files in the next one.</summary>
/// <param name="Files">Without their page when another file of that listing had the same one.</param>
/// <param name="ListedUuids">Of every file in that listing, selected or not.</param>
internal sealed record BunkrSelection(IReadOnlyList<BunkrFileIdentity> Files, IReadOnlySet<Guid> ListedUuids)
{
    public static BunkrSelection None { get; } = new([], new HashSet<Guid>());

    /// <summary>
    /// Whether a page that both have, and no other file in either listing, is enough to take
    /// <paramref name="listed"/> for <paramref name="selected"/>. It is not when a UUID says otherwise.
    /// </summary>
    public bool CanMatchByPage(BunkrFileIdentity selected, BunkrFileIdentity listed) =>
        listed.Uuid is not { } uuid || (selected.Uuid is null && !ListedUuids.Contains(uuid));
}

/// <summary>
/// Files that are known already. Two UUIDs are compared with each other. A file without one is
/// recognized by its provider ID and page, also when the other listing did have its UUID.
/// </summary>
internal sealed class BunkrFileSet
{
    private readonly HashSet<Guid> _uuids;
    private readonly HashSet<(string, string)> _pages;
    private readonly HashSet<(string, string)> _pagesWithoutUuid;

    public BunkrFileSet() => (_uuids, _pages, _pagesWithoutUuid) = ([], [], []);

    public BunkrFileSet(BunkrFileSet other) => (_uuids, _pages, _pagesWithoutUuid) = ([.. other._uuids], [.. other._pages], [.. other._pagesWithoutUuid]);

    private bool ContainsUuid(BunkrFileIdentity file) => file.Uuid is { } uuid && _uuids.Contains(uuid);

    public bool Contains(BunkrFileIdentity file) => ContainsUuid(file) ||
        (file.Page is { } page && (file.Uuid is null ? _pages : _pagesWithoutUuid).Contains(page));

    /// <summary>Returns false when the file is known already.</summary>
    public bool Add(BunkrFileIdentity file)
    {
        if (Contains(file)) return false;
        if (file.Uuid is { } uuid) _uuids.Add(uuid);
        if (file.Page is not { } page) return true;
        _pages.Add(page);
        if (file.Uuid is null) _pagesWithoutUuid.Add(page);
        return true;
    }
}
