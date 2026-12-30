using System.ComponentModel;
using RaysLoader.Models;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

public sealed class BunkrPickerViewModelTests
{
    private const long Megabyte = 1024 * 1024;
    private readonly FakeBunkrPreviews _previews = new();

    [Fact]
    public void AnAlbumStartsInItsOwnOrderWithNothingSelected()
    {
        var picker = Create(Video(1), Image(2), Other(3));

        Assert.Equal([1, 2, 3], Shown(picker));
        Assert.Equal(0, picker.SelectedCount);
        Assert.Equal(1, picker.SkippedCount);
        Assert.Equal("Showing 3 of 3 files", picker.VisibleSummary);
        Assert.Empty(_previews.Requests);
    }

    [Fact]
    public void AFileThatCannotBeDownloadedSaysWhyAndCannotBeSelected()
    {
        var picker = Create(
            Video(1),
            Other(2),
            Video(3) with { SkipReason = BunkrSkipReason.Unavailable },
            Video(4) with { SkipReason = BunkrSkipReason.MissingPage, Page = null },
            Video(5) with { SkipReason = BunkrSkipReason.MissingIdentity, Uuid = null },
            // The download would refuse this name, because Windows would not open it as a video.
            Video(6) with { DisplayName = "take.exe", Extension = "exe", MimeType = "video/mp4" });

        foreach (var item in picker.Items) item.IsSelected = true;
        picker.SelectMatchingCommand.Execute(null);

        Assert.Equal([1], Selected(picker));
        Assert.All(picker.Items.Skip(1), item =>
        {
            Assert.False(item.CanSelect);
            Assert.False(item.IsSelected);
            Assert.NotEmpty(item.Problem);
            Assert.Contains(item.Problem, item.AccessibleName);
        });
        Assert.Empty(picker.Items[0].Problem);
    }

    [Fact]
    public void ATileIsDescribedInWords()
    {
        var picker = Create(Video(1) with { SizeBytes = 124 * Megabyte, Duration = new TimeSpan(0, 2, 14) }, Image(2) with { SizeBytes = null });

        Assert.Equal("MP4  /  124 MB", picker.Items[0].Detail);
        Assert.Equal("2:14", picker.Items[0].DurationText);
        Assert.Equal("take-1.mp4, Video, 124 MB, 2:14, not selected", picker.Items[0].AccessibleName);
        Assert.Equal("JPG  /  Unknown size", picker.Items[1].Detail);
        Assert.Empty(picker.Items[1].DurationText);
        var changed = Changes(picker.Items[1]);
        picker.Items[1].IsSelected = true;
        Assert.EndsWith(", selected", picker.Items[1].AccessibleName);
        Assert.Equal([nameof(BunkrItemViewModel.IsSelected), nameof(BunkrItemViewModel.AccessibleName)], changed);
    }

    [Fact]
    public void FiltersCombineAcrossFieldsAndChoicesWithinOne()
    {
        var picker = Create(
            Video(1) with { SizeBytes = 10 * Megabyte },
            Video(2, "webm") with { SizeBytes = 20 * Megabyte },
            Video(3, "mov") with { SizeBytes = 30 * Megabyte },
            Image(4) with { SizeBytes = 20 * Megabyte },
            Video(5, "webm") with { SizeBytes = 90 * Megabyte });

        Choose(picker.Extensions, "webm");
        Choose(picker.Extensions, "mov");
        Assert.Equal([2, 3, 5], Shown(picker));

        Size(picker).Minimum = 20;
        Size(picker).Maximum = 30;
        Assert.Equal([2, 3], Shown(picker));

        picker.Name.Text = " TAKE-3 ";
        Assert.Equal([3], Shown(picker));
        Assert.Equal(3, picker.ActiveFilterCount);

        picker.ResetFiltersCommand.Execute(null);
        Assert.Equal([1, 2, 3, 4, 5], Shown(picker));
        Assert.Equal(0, picker.ActiveFilterCount);
        Assert.False(picker.ResetFiltersCommand.CanExecute(null));
    }

    [Fact]
    public void TypesCanBeCombined()
    {
        var picker = Create(Video(1), Image(2), Other(3));

        Choose(picker.Kinds, nameof(BunkrMediaKind.Image));
        Assert.Equal([2], Shown(picker));
        Choose(picker.Kinds, nameof(BunkrMediaKind.Video));
        Assert.Equal([1, 2], Shown(picker));
        Assert.Equal(["IMAGES (1)", "OTHER (1)", "VIDEO (1)"], picker.Kinds.Choices.Select(choice => choice.Text));
    }

    [Fact]
    public void UnknownValuesOnlyMatchWhenAskedFor()
    {
        var picker = Create(Video(1) with { SizeBytes = 5 * Megabyte }, Video(2) with { SizeBytes = null }, Video(3) with { SizeBytes = 50 * Megabyte });
        var size = Size(picker);

        size.Maximum = 10;
        Assert.Equal([1], Shown(picker));
        size.IncludesUnknown = true;
        Assert.Equal([1, 2], Shown(picker));
        size.Maximum = double.NaN;
        Assert.Equal([2], Shown(picker));
        Assert.Equal(1, size.UnknownCount);

        var mime = Create(Video(1) with { MimeType = "video/mp4" }, Video(2));
        Choose(mime.MimeTypes, string.Empty);
        Assert.Equal([2], Shown(mime));
    }

    [Fact]
    public void DatesAreComparedAsTheSiteShowsThem()
    {
        var picker = Create(
            Video(1) with { Date = new DateTime(2024, 3, 5, 0, 0, 0) },
            Video(2) with { Date = new DateTime(2024, 3, 5, 23, 59, 59) },
            Video(3) with { Date = new DateTime(2024, 3, 6, 0, 0, 0) },
            Video(4));

        // Whatever offset the date picker uses, the day is what counts.
        foreach (var offset in new[] { -11, 0, 13 })
        {
            picker.Dates.From = picker.Dates.To = new DateTimeOffset(2024, 3, 5, 12, 0, 0, TimeSpan.FromHours(offset));
            Assert.Equal([1, 2], Shown(picker));
        }

        picker.Dates.To = null;
        Assert.Equal([1, 2, 3], Shown(picker));
        picker.Dates.IncludesUnknown = true;
        Assert.Equal([1, 2, 3, 4], Shown(picker));
    }

    [Fact]
    public void MoreFieldsAreOfferedWhenTheListingHasThem()
    {
        var plain = Create(Video(1), Video(2));
        Assert.Empty(plain.MoreRanges);
        Assert.DoesNotContain(plain.SortOptions, sort => sort.Label is "Duration" or "Width" or "MIME type");

        var rich = Create(
            Video(1) with { Duration = TimeSpan.FromSeconds(30), Width = 640, ProviderId = "1001" },
            Video(2) with { Duration = TimeSpan.FromSeconds(90), Width = 1920, ProviderId = "992" },
            Video(3));
        Assert.Equal(["Duration (seconds)", "Width (pixels)"], rich.MoreRanges.Select(filter => filter.Label));
        rich.MoreRanges[0].Minimum = 60;
        Assert.Equal([2], Shown(rich));
        rich.ResetFiltersCommand.Execute(null);

        Text(rich, "Slug").Text = "slug00001";
        Assert.Equal([1], Shown(rich));
        rich.ResetFiltersCommand.Execute(null);
        Text(rich, "UUID").Text = BunkrFixtures.Uuid(3).ToString()[^4..];
        Assert.Equal([3], Shown(rich));
        rich.ResetFiltersCommand.Execute(null);
        Text(rich, "Provider ID").IncludesUnknown = true;
        Assert.Equal([3], Shown(rich));
        rich.ResetFiltersCommand.Execute(null);

        // A number, so 992 comes before 1001.
        Sort(rich, "Provider ID");
        Assert.Equal([2, 1, 3], Shown(rich));
        rich.Ranges.Single(filter => filter.Label == "Album position").Minimum = 2;
        Assert.Equal([2, 3], Shown(rich));
    }

    [Fact]
    public void MissingValuesSortLastAndTiesKeepAlbumOrderBothWays()
    {
        var picker = Create(
            Video(1) with { SizeBytes = null }, Video(2) with { SizeBytes = 20 }, Video(3) with { SizeBytes = 10 },
            Video(4) with { SizeBytes = 20 }, Video(5) with { SizeBytes = null }, Video(6) with { SizeBytes = 30 });

        Sort(picker, "Size");
        Assert.Equal([3, 2, 4, 6, 1, 5], Shown(picker));
        picker.IsDescending = true;
        Assert.Equal([6, 2, 4, 3, 1, 5], Shown(picker));
        Sort(picker, "Album order");
        Assert.Equal([6, 5, 4, 3, 2, 1], Shown(picker));
    }

    [Fact]
    public void TextSortsWithoutRegardToCase()
    {
        var picker = Create(
            Video(1) with { DisplayName = "b.mp4" }, Video(2) with { DisplayName = "C.mp4" },
            Video(3) with { DisplayName = "a.mp4" }, Video(4) with { DisplayName = "B.mp4" });

        Sort(picker, "File name");

        Assert.Equal([3, 1, 4, 2], Shown(picker));
    }

    [Fact]
    public void BulkActionsReachMatchesOffScreenAndKeepHiddenSelections()
    {
        // Far more than any screen shows. No tile is ever created for them.
        var picker = Create(Enumerable.Range(1, 5000).Select(number => number % 5 == 0 ? Image(number) : Video(number)).ToArray());
        var changes = 0;
        picker.SelectionChanged += (_, _) => changes++;
        picker.Items[4].IsSelected = true;

        Choose(picker.Kinds, nameof(BunkrMediaKind.Video));
        Assert.Equal("SELECT ALL 4000", picker.SelectMatchingText);
        picker.SelectMatchingCommand.Execute(null);

        Assert.Equal(4001, picker.SelectedCount);
        Assert.Equal(1, picker.HiddenSelectedCount);
        Assert.Contains("1 outside the filters", picker.SelectionSummary);
        Assert.Equal(2, changes);
        Assert.False(picker.SelectMatchingCommand.CanExecute(null));

        picker.DeselectMatchingCommand.Execute(null);
        Assert.Equal([5], Selected(picker));
        Assert.Empty(_previews.Requests);
    }

    [Fact]
    public void ShowingTheSelectionIgnoresFiltersAndResettingThemKeepsIt()
    {
        var picker = Create(Video(1), Image(2), Video(3), Image(4));
        picker.Items[0].IsSelected = picker.Items[3].IsSelected = true;
        Choose(picker.Kinds, nameof(BunkrMediaKind.Image));

        picker.ShowsSelectedOnly = true;
        Assert.Equal([1, 4], Shown(picker));
        Assert.Equal("Showing 2 selected files", picker.VisibleSummary);
        Assert.False(picker.DeselectMatchingCommand.CanExecute(null));

        // The tile stays, so that the next one does not move under the pointer.
        picker.Items[0].IsSelected = false;
        Assert.Equal([1, 4], Shown(picker));
        Assert.Equal([4], Selected(picker));
        Assert.Equal("Showing 1 selected file and 1 deselected", picker.VisibleSummary);
        Assert.StartsWith("1 selected", picker.SelectionSummary);

        var changed = Changes(picker);
        picker.Items[3].IsSelected = false;
        Assert.Equal([1, 4], Shown(picker));
        Assert.Contains(nameof(BunkrPickerViewModel.VisibleSummary), changed);
        Assert.Equal("Showing 0 selected files and 2 deselected", picker.VisibleSummary);
        Assert.Equal("0 selected", picker.SelectionSummary);

        // A mistake can be undone in place.
        picker.Items[3].IsSelected = true;
        Assert.Equal("Showing 1 selected file and 1 deselected", picker.VisibleSummary);

        picker.ResetFiltersCommand.Execute(null);
        Assert.False(picker.ShowsSelectedOnly);
        Assert.Equal([1, 2, 3, 4], Shown(picker));
        Assert.Equal([4], Selected(picker));

        Choose(picker.Kinds, nameof(BunkrMediaKind.Video));
        picker.ClearSelectionCommand.Execute(null);
        Assert.Empty(Selected(picker));
        Assert.Equal([1, 3], Shown(picker));

        picker.ShowsSelectedOnly = true;
        Assert.True(picker.HasNoVisibleItems);
        Assert.Equal("Nothing is selected.", picker.NoVisibleItemsText);
    }

    [Fact]
    public void ATotalNeverHidesUnknownSizes()
    {
        var picker = Create(Video(1) with { SizeBytes = 100 * Megabyte }, Video(2) with { SizeBytes = null }, Video(3) with { SizeBytes = 24 * Megabyte });

        picker.Items[0].IsSelected = picker.Items[2].IsSelected = true;
        Assert.Equal("2 selected  /  124 MB", picker.SelectionSummary);
        picker.Items[1].IsSelected = true;
        Assert.Equal("3 selected  /  124 MB + 1 of unknown size", picker.SelectionSummary);
        picker.Items[0].IsSelected = picker.Items[2].IsSelected = false;
        Assert.Equal("1 selected  /  size unknown", picker.SelectionSummary);
    }

    [Fact]
    public async Task PreviewsLoadOnlyForTilesOnScreen()
    {
        var picker = Create(Video(1), Video(2), Video(3) with { Thumbnail = null });

        await picker.Items[1].LoadPreviewAsync();
        await picker.Items[1].LoadPreviewAsync();
        await picker.Items[2].LoadPreviewAsync();

        Assert.Equal([2], _previews.Requests.Select(item => item.Position));
        Assert.Equal(new byte[] { 2 }, picker.Items[1].Image);
        picker.Items[1].ReleasePreview();
        Assert.Null(picker.Items[1].Image);
    }

    [Fact]
    public async Task AFileWithoutAPreviewStaysSelectableAndIsAskedForOnce()
    {
        _previews.Load = (_, _) => Task.FromResult<byte[]?>(null);
        var picker = Create(Video(1));

        await picker.Items[0].LoadPreviewAsync();
        picker.Items[0].ReleasePreview();
        await picker.Items[0].LoadPreviewAsync();

        Assert.Single(_previews.Requests);
        Assert.Null(picker.Items[0].Image);
        Assert.True(picker.Items[0].CanSelect);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATileThatLeavesTheScreenCancelsItsPreview(bool byClosing)
    {
        // Ignores cancellation, like an answer that is already on its way.
        var late = new TaskCompletionSource<byte[]?>();
        var token = CancellationToken.None;
        _previews.Load = (_, cancellation) =>
        {
            token = cancellation;
            return late.Task;
        };
        var picker = Create(Video(1));
        var load = picker.Items[0].LoadPreviewAsync();

        if (byClosing) picker.Dispose();
        else picker.Items[0].ReleasePreview();

        Assert.True(token.IsCancellationRequested);
        late.SetResult([1]);
        await load;
        Assert.Null(picker.Items[0].Image);
        await picker.Items[0].LoadPreviewAsync();
        Assert.Equal(byClosing ? 1 : 2, _previews.Requests.Count);
    }

    private BunkrPickerViewModel Create(params BunkrMediaItem[] items) => new(items, _previews, BunkrSelection.None);

    private static BunkrMediaItem Video(int number, string extension = "mp4") => new()
    {
        Position = number,
        Uuid = BunkrFixtures.Uuid(number),
        Slug = $"fakeslug{number:D5}",
        Page = new Uri($"https://bunkr.si/f/fakeslug{number:D5}"),
        DisplayName = $"take-{number}.{extension}",
        Extension = extension,
        Kind = BunkrMediaKind.Video,
        SizeBytes = number,
        Thumbnail = new Uri($"https://previews.example.test/{BunkrFixtures.Uuid(number)}.png"),
    };

    private static BunkrMediaItem Image(int number) => Video(number, "jpg") with { Kind = BunkrMediaKind.Image };
    private static BunkrMediaItem Other(int number) => Video(number, "zip") with { Kind = BunkrMediaKind.Unsupported, SkipReason = BunkrSkipReason.UnsupportedType };

    private static IEnumerable<int> Shown(BunkrPickerViewModel picker) => picker.VisibleItems.Select(item => item.Item.Position);
    private static IEnumerable<int> Selected(BunkrPickerViewModel picker) => picker.SelectedItems.Select(item => item.Item.Position);
    private static BunkrRangeFilter Size(BunkrPickerViewModel picker) => picker.Ranges.Single(filter => filter.Label == "Size (MB)");
    private static BunkrTextFilter Text(BunkrPickerViewModel picker, string label) => picker.MoreTexts.Single(filter => filter.Label == label);
    private static void Choose(BunkrChoiceFilter filter, string value) => filter.Choices.Single(choice => choice.Value == value).IsSelected = true;
    private static void Sort(BunkrPickerViewModel picker, string label) => picker.SelectedSort = picker.SortOptions.Single(sort => sort.Label == label);

    private static List<string?> Changes(INotifyPropertyChanged source)
    {
        var changes = new List<string?>();
        source.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        return changes;
    }
}
