using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.ViewModels;

/// <summary>
/// The files of one listing with their selection. Filters and sorting only decide what is shown:
/// they never ask the site again and never change what is selected.
/// </summary>
public sealed partial class BunkrPickerViewModel : ObservableObject, IDisposable
{
    private const double Megabyte = 1024 * 1024;

    // With what identifies each file, which can include a UUID that only an earlier listing had.
    private readonly Dictionary<BunkrItemViewModel, BunkrFileIdentity> _selected;
    private readonly BunkrFilter[] _filters;
    private HashSet<BunkrItemViewModel> _matching = [];
    private bool _updating;

    [ObservableProperty] private IReadOnlyList<BunkrItemViewModel> visibleItems = [];
    [ObservableProperty] private BunkrSortOption selectedSort;
    [ObservableProperty] private bool isDescending;

    /// <summary>Shows every selected file, whatever the filters say.</summary>
    [ObservableProperty] private bool showsSelectedOnly;

    [ObservableProperty] private bool isFilterPanelOpen;

    /// <param name="selected">What to select. Files that are not in the listing, or cannot be downloaded, are left out.</param>
    internal BunkrPickerViewModel(IReadOnlyList<BunkrMediaItem> items, IBunkrPreviewService previews, BunkrSelection selected)
    {
        Previews = previews;
        Items = items.OrderBy(item => item.Position).Select(item => new BunkrItemViewModel(item, this)).ToArray();
        EligibleItems = Items.Where(item => item.CanSelect).ToArray();
        _selected = Restore(selected);

        Name = new BunkrTextFilter("File name", items, item => item.DisplayName);
        Kinds = new BunkrChoiceFilter("Type", items, item => item.Kind.ToString(), kind => kind switch
        {
            nameof(BunkrMediaKind.Video) => "VIDEO",
            nameof(BunkrMediaKind.Image) => "IMAGES",
            _ => "OTHER",
        });
        Extensions = new BunkrChoiceFilter("Extension", items, item => item.Extension, extension => extension.ToUpperInvariant());
        MimeTypes = new BunkrChoiceFilter("MIME type", items, item => item.MimeType ?? string.Empty);
        Dates = new BunkrDateFilter("Date on Bunkr", items);
        Ranges =
        [
            new BunkrRangeFilter("Size (MB)", items, item => item.SizeBytes / Megabyte),
            new BunkrRangeFilter("Album position", items, item => item.Position),
        ];
        // Only what the listing has. A field that is unknown for every file would filter nothing.
        MoreRanges = new[]
        {
            new BunkrRangeFilter("Duration (seconds)", items, item => item.Duration?.TotalSeconds),
            new BunkrRangeFilter("Width (pixels)", items, item => item.Width),
            new BunkrRangeFilter("Height (pixels)", items, item => item.Height),
        }.Where(filter => filter.UnknownCount < items.Count).ToArray();
        MoreTexts =
        [
            new BunkrTextFilter("Slug", items, item => item.Slug),
            new BunkrTextFilter("UUID", items, item => item.Uuid?.ToString("D") ?? string.Empty),
            new BunkrTextFilter("Provider ID", items, item => item.ProviderId),
        ];
        _filters = [Name, Kinds, Extensions, MimeTypes, Dates, .. Ranges, .. MoreRanges, .. MoreTexts];
        foreach (var filter in _filters) filter.Changed += (_, _) => OnFilterChanged();

        BunkrSortOption[] sorts =
        [
            new("Album order", item => item.Position),
            new("File name", item => item.DisplayName),
            new("Type", item => item.Kind is BunkrMediaKind.Unsupported ? null : item.Kind.ToString()),
            new("Extension", item => TextOrNull(item.Extension)),
            new("Size", item => item.SizeBytes),
            new("Date on Bunkr", item => item.Date),
            new("Duration", item => item.Duration),
            new("Width", item => item.Width),
            new("Height", item => item.Height),
            new("MIME type", item => TextOrNull(item.MimeType)),
            new("Slug", item => TextOrNull(item.Slug)),
            new("UUID", item => item.Uuid?.ToString("D")),
            // Up to 20 digits, which are a number and not text.
            new("Provider ID", item => decimal.TryParse(item.ProviderId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null),
        ];
        SortOptions = sorts.Where(sort => sort == sorts[0] || items.Any(item => sort.Value(item) is not null)).ToArray();
        selectedSort = SortOptions[0];
        Refresh();
    }

    internal IBunkrPreviewService? Previews { get; private set; }

    /// <summary>In the order of the listing, including those that cannot be selected.</summary>
    public IReadOnlyList<BunkrItemViewModel> Items { get; }
    public IReadOnlyList<BunkrItemViewModel> EligibleItems { get; }
    public int SkippedCount => Items.Count - EligibleItems.Count;

    public BunkrTextFilter Name { get; }
    public BunkrChoiceFilter Kinds { get; }
    public BunkrChoiceFilter Extensions { get; }
    public BunkrChoiceFilter MimeTypes { get; }
    public BunkrDateFilter Dates { get; }
    public IReadOnlyList<BunkrRangeFilter> Ranges { get; }
    public IReadOnlyList<BunkrRangeFilter> MoreRanges { get; }
    public IReadOnlyList<BunkrTextFilter> MoreTexts { get; }
    public IReadOnlyList<BunkrSortOption> SortOptions { get; }

    /// <summary>Raised once for every change of the selection, however many files it covers.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>In the order of the listing, whatever is shown.</summary>
    public IEnumerable<BunkrItemViewModel> SelectedItems => EligibleItems.Where(IsSelected);
    public int SelectedCount => _selected.Count;

    /// <summary>Selected files that the filters do not match.</summary>
    public int HiddenSelectedCount => SelectedItems.Count(item => !_matching.Contains(item));

    public int ActiveFilterCount => _filters.Count(filter => filter.IsActive);
    public string FiltersText => ActiveFilterCount == 0 ? "FILTERS" : $"FILTERS ({ActiveFilterCount})";
    public string AllText => $"ALL ({Items.Count})";
    public string SortDirectionText => IsDescending ? "Descending" : "Ascending";
    public string SortDirectionName => $"Sort direction: {SortDirectionText.ToLowerInvariant()}";

    public string VisibleSummary => ShowsSelectedOnly
        ? $"Showing {Count(SelectedCount, "selected file")}{(VisibleItems.Count > SelectedCount ? $" and {VisibleItems.Count - SelectedCount} deselected" : string.Empty)}"
        : $"Showing {VisibleItems.Count} of {Count(Items.Count, "file")}";

    public bool HasNoVisibleItems => VisibleItems.Count == 0;
    public string NoVisibleItemsText => ShowsSelectedOnly ? "Nothing is selected." : "No file matches these filters.";

    public string SelectMatchingText => $"SELECT ALL {MatchingEligible.Count()}";
    public string SelectionSummary
    {
        get
        {
            var parts = new List<string> { $"{SelectedCount} selected" };
            if (SelectedCount > 0) parts.Add(SizeSummary(SelectedItems));
            if (HiddenSelectedCount is > 0 and var hidden) parts.Add($"{hidden} outside the filters");
            return string.Join("  /  ", parts);
        }
    }

    private IEnumerable<BunkrItemViewModel> MatchingEligible => EligibleItems.Where(_matching.Contains);

    // While only the selection is shown, "all" would not mean what is on screen.
    private bool CanSelectMatching => !ShowsSelectedOnly && MatchingEligible.Any(item => !IsSelected(item));
    private bool CanDeselectMatching => !ShowsSelectedOnly && MatchingEligible.Any(IsSelected);
    private bool HasSelection => SelectedCount > 0;
    private bool HasActiveFilter => ActiveFilterCount > 0;

    /// <summary>Selects every file that the filters match, on and off screen. Nothing else changes.</summary>
    [RelayCommand(CanExecute = nameof(CanSelectMatching))]
    private void SelectMatching() => ChangeSelection(MatchingEligible, isSelected: true);

    [RelayCommand(CanExecute = nameof(CanDeselectMatching))]
    private void DeselectMatching() => ChangeSelection(MatchingEligible, isSelected: false);

    /// <summary>Clears the whole selection of this album, including files that are not shown.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ClearSelection()
    {
        ChangeSelection(EligibleItems, isSelected: false);
        if (ShowsSelectedOnly) ShowsSelectedOnly = false;
    }

    [RelayCommand(CanExecute = nameof(HasActiveFilter))]
    private void ResetFilters()
    {
        _updating = true;
        foreach (var filter in _filters) filter.Reset();
        _updating = false;
        OnFilterChanged();
    }

    public void Dispose()
    {
        Previews = null;
        foreach (var item in Items) item.ReleasePreview();
    }

    internal bool IsSelected(BunkrItemViewModel item) => _selected.ContainsKey(item);

    internal void SetSelected(BunkrItemViewModel item, bool isSelected)
    {
        if (item.CanSelect && IsSelected(item) != isSelected) ChangeSelection([item], isSelected);
    }

    internal BunkrSelection RememberSelection()
    {
        // Files with different UUIDs can share a page. It could then mean any of them in the next listing.
        var pages = Items.ToLookup(item => item.Identity.Page);
        var files = SelectedItems.Select(item => pages[item.Identity.Page].Skip(1).Any()
            ? _selected[item] with { ProviderId = string.Empty, Slug = string.Empty }
            : _selected[item]);
        return new(files.ToArray(), Items.Select(item => item.Identity.Uuid).OfType<Guid>().ToHashSet());
    }

    /// <summary>
    /// Every selected file stands for one file here at most. Its UUID decides if it is listed, and only
    /// otherwise its page. Files that cannot be selected count too, so that nothing takes their place.
    /// </summary>
    private Dictionary<BunkrItemViewModel, BunkrFileIdentity> Restore(BunkrSelection selection)
    {
        var uuids = Items.ToLookup(item => item.Identity.Uuid);
        var pages = Items.ToLookup(item => item.Identity.Page);
        var restored = new Dictionary<BunkrItemViewModel, BunkrFileIdentity>();
        foreach (var file in selection.Files)
        {
            var match = file.Uuid is null ? null : uuids[file.Uuid].FirstOrDefault();
            if (match is null && file.Page is not null && pages[file.Page].ToArray() is [var only] && selection.CanMatchByPage(file, only.Identity)) match = only;
            if (match is { CanSelect: true }) restored.TryAdd(match, match.Identity.Uuid is null ? file : match.Identity);
        }

        return restored;
    }

    /// <summary>Known sizes only, with how many are missing from the sum, so that it never looks complete by mistake.</summary>
    internal static string SizeSummary(IEnumerable<BunkrItemViewModel> items)
    {
        long known = 0;
        var knownCount = 0;
        var unknownCount = 0;
        foreach (var item in items)
        {
            if (item.Item.SizeBytes is { } size)
            {
                known = known > long.MaxValue - size ? long.MaxValue : known + size;
                knownCount++;
            }
            else
            {
                unknownCount++;
            }
        }

        if (unknownCount == 0) return ByteSize.Format(known);
        return knownCount == 0 ? "size unknown" : $"{ByteSize.Format(known)} + {unknownCount} of unknown size";
    }

    internal static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? string.Empty : "s")}";

    private void ChangeSelection(IEnumerable<BunkrItemViewModel> items, bool isSelected)
    {
        var changed = items.Where(item => isSelected ? _selected.TryAdd(item, item.Identity) : _selected.Remove(item)).ToArray();
        if (changed.Length == 0) return;
        foreach (var item in changed) item.NotifySelectionChanged();
        // A file that was just deselected stays in the list of selected files until that is opened
        // again, because the next one must not move under the pointer. The summary counts it apart.
        NotifySummary();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnFilterChanged()
    {
        if (_updating) return;
        // Whoever changes a filter wants to see what it matches.
        if (ShowsSelectedOnly) ShowsSelectedOnly = false;
        else Refresh();
    }

    partial void OnSelectedSortChanged(BunkrSortOption value) => Refresh();
    partial void OnShowsSelectedOnlyChanged(bool value) => Refresh();

    partial void OnIsDescendingChanged(bool value)
    {
        OnPropertyChanged(nameof(SortDirectionText));
        OnPropertyChanged(nameof(SortDirectionName));
        Refresh();
    }

    private void Refresh()
    {
        _matching = Items.Where(item => Array.TrueForAll(_filters, filter => filter.Matches(item.Item))).ToHashSet();
        // A dropdown can hold nothing for a moment while its list changes.
        var sort = SelectedSort ?? SortOptions[0];
        VisibleItems = sort.Sort(ShowsSelectedOnly ? SelectedItems : Items.Where(_matching.Contains), item => item.Item, IsDescending).ToArray();
        NotifySummary();
    }

    private void NotifySummary()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HiddenSelectedCount));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(SelectMatchingText));
        OnPropertyChanged(nameof(VisibleSummary));
        OnPropertyChanged(nameof(HasNoVisibleItems));
        OnPropertyChanged(nameof(NoVisibleItemsText));
        OnPropertyChanged(nameof(ActiveFilterCount));
        OnPropertyChanged(nameof(FiltersText));
        SelectMatchingCommand.NotifyCanExecuteChanged();
        DeselectMatchingCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
        ResetFiltersCommand.NotifyCanExecuteChanged();
    }

    private static string? TextOrNull(string? text) => string.IsNullOrEmpty(text) ? null : text;
}
