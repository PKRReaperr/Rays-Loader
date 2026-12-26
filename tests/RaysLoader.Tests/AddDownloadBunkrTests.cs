using System.Text.Json.Nodes;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

/// <summary>Bunkr links in the Add download dialog, from pasting to the queue. The listings are invented and nothing is requested.</summary>
public sealed class AddDownloadBunkrTests : IDisposable
{
    private const string AlbumLink = "https://bunkr.si/a/FakeAlbum";
    private const string OtherAlbumLink = "https://bunkr.si/a/OtherAlbum";
    private const string FileLink = "https://bunkr.si/f/fakeslug00001";
    private const string OrdinaryLink = "https://example.test/video";

    private readonly FakeBunkrInspections _inspections = new();
    private readonly FakeBunkrPreviews _previews = new();
    private readonly StubYtDlp _ytDlp = new();
    private readonly StubSettings _settings = new();
    private readonly RecordingQueue _queue = new();
    private readonly AddDownloadViewModel _viewModel;

    public AddDownloadBunkrTests() => _viewModel = new AddDownloadViewModel(_ytDlp, _settings, _inspections, _previews);

    public void Dispose() => _viewModel.Dispose();

    // Routing

    [Fact]
    public async Task EveryLinkGoesToItsOwnBackend()
    {
        _inspections.Answer(Album(1, 2));

        await AnalyzeAsync(OrdinaryLink, AlbumLink);

        Assert.Equal([OrdinaryLink], _ytDlp.Requests.Select(request => request.Url));
        Assert.Equal([BunkrFixtures.Album], _inspections.Calls.Select(call => call.Source));
        Assert.Single(_viewModel.Previews);
        Assert.Equal("Invented album", Assert.Single(_viewModel.BunkrSources).Title);
        Assert.Equal("2 links, 1 from Bunkr", _viewModel.UrlInputSummary);
    }

    [Fact]
    public void ALinkIsShownAtOnceButOnlyReadAfterTheDelay()
    {
        _viewModel.Urls = AlbumLink;

        var album = Assert.Single(_viewModel.BunkrSources);
        Assert.Equal(BunkrSourceState.Waiting, album.State);
        Assert.Equal("bunkr.si/a/FakeAlbum", album.Address);
        Assert.Empty(_inspections.Calls);
        Assert.False(_viewModel.CanQueue);
    }

    [Fact]
    public async Task PastingReadsTheAlbumAfterTheDelayAndQueuesNothing()
    {
        _inspections.Answer(Album(1, 2));

        _viewModel.Urls = AlbumLink;
        await WaitUntilAsync(() => Source.IsReady);

        Assert.False(Assert.Single(_inspections.Calls).Refresh);
        Assert.Equal(0, Source.Picker!.SelectedCount);
        Assert.False(_viewModel.CanQueue);
        Assert.Empty(_queue.Downloads);
        Assert.Empty(_previews.Requests);
    }

    [Theory]
    [InlineData("https://bunkr.example/a/FakeAlbum", "not one of its known sites")]
    [InlineData("https://name:FAKE-PASSWORD@bunkr.si/a/FakeAlbum", "user name or password")]
    [InlineData("https://bunkr.si:8443/a/FakeAlbum", "port")]
    [InlineData("https://bunkr.si/search?q=fake", "one Bunkr album or file")]
    public async Task AnInvalidLinkReachesNoToolAndIsNotRepeated(string link, string reason)
    {
        await AnalyzeAsync(OrdinaryLink, link);

        Assert.Empty(_inspections.Calls);
        Assert.Equal([OrdinaryLink], _ytDlp.Requests.Select(request => request.Url));
        Assert.Equal(BunkrSourceState.Invalid, Source.State);
        Assert.Contains(reason, Source.Message);
        Assert.DoesNotContain("FAKE-PASSWORD", Source.Message + Source.Title + Source.Address + _viewModel.ErrorMessage + _viewModel.QueueSummary);
        Assert.False(_viewModel.CanQueue);

        _viewModel.RemoveSourceCommand.Execute(Source);
        await _viewModel.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(OrdinaryLink, _viewModel.Urls);
        Assert.True(_viewModel.CanQueue);
    }

    [Fact]
    public async Task EquivalentLinksShareOneInspectionAndOneSection()
    {
        _inspections.Answer(Album(1, 2));

        await AnalyzeAsync(AlbumLink, "http://bunkr.si/a/FakeAlbum/", AlbumLink + "?page=2");

        Assert.Single(_inspections.Calls);
        Assert.Single(_viewModel.BunkrSources);
        Source.Picker!.SelectMatchingCommand.Execute(null);
        Assert.Equal(2, _viewModel.CreateRequests().Count);

        _viewModel.RemoveSourceCommand.Execute(Source);
        Assert.Empty(_viewModel.Urls);
        Assert.Empty(_viewModel.BunkrSources);
    }

    [Fact]
    public async Task OrdinaryOptionsDoNotApplyToBunkrFiles()
    {
        _inspections.Answer(File(1));
        await AnalyzeAsync(FileLink);
        Assert.False(_viewModel.ShowsMediaOptions);

        // None of this is valid for yt-dlp, and none of it matters here.
        _viewModel.SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(AuthenticationMode.CookiesFile);
        _viewModel.CookiesFile = string.Empty;
        _viewModel.Mode = DownloadMode.AudioOnly;
        _viewModel.WriteSubtitles = true;
        _viewModel.AdditionalArguments = "--no-mtime";

        var request = Assert.Single(_viewModel.CreateRequests());
        Assert.Equal(
            new DownloadRequest
            {
                Url = FileLink,
                OutputDirectory = AppPaths.ResolveOutputDirectory(AppPaths.UserDownloadsDirectory),
                Provider = DownloadProvider.Bunkr,
                BunkrFile = new BunkrOriginalFile { Page = new Uri(FileLink), Uuid = BunkrFixtures.Uuid(1), ProviderId = "1001", Name = "take-01.mp4", Kind = BunkrMediaKind.Video, SizeBytes = 1024 },
            },
            request);
    }

    [Fact]
    public async Task OrdinaryLinksKeepTheirOptionsAndChecksInAMixedBatch()
    {
        _inspections.Answer(File(1));
        await AnalyzeAsync(OrdinaryLink, FileLink);
        Assert.True(_viewModel.ShowsMediaOptions);
        Assert.True(_viewModel.ShowsMixedHint);
        _viewModel.Container = "mkv";
        _viewModel.WriteSubtitles = true;
        // One ordinary link, so a clip is still possible.
        _viewModel.TrimEnabled = true;
        _viewModel.TrimEndSeconds = 10;

        var requests = _viewModel.CreateRequests();

        Assert.Equal((DownloadProvider.YtDlp, "mkv", true, true), (requests[0].Provider, requests[0].Container, requests[0].WriteSubtitles, requests[0].Trim.Enabled));
        Assert.Null(requests[0].BunkrFile);
        Assert.Equal((DownloadProvider.Bunkr, "mp4", false, false), (requests[1].Provider, requests[1].Container, requests[1].WriteSubtitles, requests[1].Trim.Enabled));

        _viewModel.SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(AuthenticationMode.CookiesFile);
        _viewModel.CookiesFile = string.Empty;
        Assert.Throws<FormatException>(() => _viewModel.CreateRequests());
    }

    [Fact]
    public async Task ABrokenLineKeepsTheBatchBackButNotTheAlbum()
    {
        _inspections.Answer(Album(1));

        await AnalyzeAsync(AlbumLink, "not a link");
        Source.Picker!.SelectMatchingCommand.Execute(null);

        Assert.True(Source.IsReady);
        Assert.False(_viewModel.CanQueue);
        Assert.Contains("not a link", _viewModel.ErrorMessage);
        Assert.True(await QuickAsync());
        Assert.True(_viewModel.HasOtherWork);
    }

    // The batch

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothActionsAddEverythingFirstInPasteAndAlbumOrder(bool start)
    {
        _inspections.Answer(Album(4, 3, 2));
        _inspections.Answer(File(1));
        await AnalyzeAsync(FileLink, OrdinaryLink, AlbumLink, "https://example.test/last");
        var picker = At(1).Picker!;
        // Neither the order of the clicks nor the sorting matters.
        picker.Items[2].IsSelected = true;
        picker.Items[0].IsSelected = true;
        picker.SelectedSort = picker.SortOptions.Single(sort => sort.Label == "Size");

        Assert.True(_viewModel.TryAddToQueue(_queue, start));

        Assert.Equal([FileLink, OrdinaryLink, Page(4), Page(2), "https://example.test/last"], _queue.Requests.Select(request => request.Url));
        Assert.Equal(["add", "add", "add", "add", "add", .. start ? new[] { "start" } : []], _queue.Log);
        Assert.Equal(["take-01.mp4", "Media", "take-04.mp4", "take-02.mp4", "Media"], _queue.Downloads.Select(task => task.Title));
        Assert.DoesNotContain(_ytDlp.Requests, request => request.Url.Contains("bunkr"));
    }

    /// <summary>The example from the plan: a filtered selection, a hidden one, and the same file pasted directly.</summary>
    [Fact]
    public async Task OnlyTheImageIsQueuedAndOnlyOnce()
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1), BunkrFixtures.File(2), BunkrFixtures.File(3, "jpg"), BunkrFixtures.File(4)]));
        var direct = BunkrFixtures.Source("https://bunkr.si/v/fakeslug00003");
        _inspections.Answer(Listing(direct, [BunkrFixtures.File(3, "jpg")]));
        await AnalyzeAsync(AlbumLink, direct.Page.AbsoluteUri);
        var picker = At(0).Picker!;
        foreach (var index in new[] { 0, 1, 2 }) picker.Items[index].IsSelected = true;

        picker.Kinds.Choices.Single(choice => choice.Label == "VIDEO").IsSelected = true;
        Assert.Equal(1, picker.HiddenSelectedCount);
        picker.DeselectMatchingCommand.Execute(null);

        Assert.Contains("1 Bunkr file to add (3 KB)", _viewModel.QueueSummary);
        Assert.Contains("1 duplicate left out", _viewModel.QueueSummary);
        Assert.True(_viewModel.TryAddToQueue(_queue, startQueue: true));
        var request = Assert.Single(_queue.Requests);
        Assert.Equal((BunkrFixtures.Uuid(3), BunkrMediaKind.Image, Page(3)), (request.BunkrFile!.Uuid, request.BunkrFile.Kind, request.Url));
        Assert.Equal(2, _inspections.Calls.Count);
    }

    [Fact]
    public async Task EveryRequestIsAcceptedByTheDownload()
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1).With("name", "CON"), BunkrFixtures.File(2).With("name", "a/b:c"), BunkrFixtures.File(3, "png")]));
        await AnalyzeAsync(AlbumLink);
        Source.Picker!.SelectMatchingCommand.Execute(null);

        Assert.All(_viewModel.CreateRequests(), request =>
        {
            var file = request.BunkrFile!;
            Assert.Equal(BunkrSourceKind.File, BunkrSource.Classify(new Uri(request.Url)).Source!.Kind);
            Assert.Equal(request.Url, file.Page.AbsoluteUri);
            Assert.Equal(file.Name, BunkrFileName.Create(file.Name, file.Kind));
            Assert.DoesNotContain("token", request.ToString() + file.Page);
        });
        Assert.Equal(["_CON.mp4", "a_b_c.mp4", "take-03.png"], _viewModel.CreateRequests().Select(request => request.BunkrFile!.Name));
    }

    [Fact]
    public async Task OnlyPreviewsInMemoryReachTheQueueAndNeverTheirLinks()
    {
        _inspections.Answer(Album(1, 2));
        await AnalyzeAsync(AlbumLink);
        await Source.Picker!.Items[1].LoadPreviewAsync();
        Source.Picker.SelectMatchingCommand.Execute(null);

        Assert.True(_viewModel.TryAddToQueue(_queue, startQueue: false));

        Assert.Single(_previews.Requests);
        Assert.Null(_queue.Downloads[0].ThumbnailImage);
        Assert.Equal(new byte[] { 2 }, _queue.Downloads[1].ThumbnailImage);
        Assert.All(_queue.Downloads, task => Assert.Empty(task.ThumbnailUrl));
    }

    [Fact]
    public async Task NothingSelectedMeansNothingToQueue()
    {
        _inspections.Answer(Album(1, 2));
        await AnalyzeAsync(AlbumLink);

        Assert.False(_viewModel.CanQueue);
        Assert.Contains("Nothing to add yet", _viewModel.QueueSummary);
        Assert.False(_viewModel.TryAddToQueue(_queue, startQueue: true));
        Assert.NotEmpty(_viewModel.ErrorMessage);
        Assert.Empty(_queue.Log);

        Source.Picker!.Items[0].IsSelected = true;
        Assert.True(_viewModel.CanQueue);
    }

    [Fact]
    public async Task EmptyAndUnselectedAlbumsAreSkippedOutLoud()
    {
        _inspections.Answer(new BunkrInspectionResult { Source = BunkrFixtures.Album, Status = BunkrListingStatus.Empty });
        _inspections.Answer(Listing(BunkrFixtures.Source(OtherAlbumLink), [BunkrFixtures.File(5)]));
        var unsupported = BunkrFixtures.Source("https://bunkr.si/a/Archives");
        _inspections.Answer(Listing(unsupported, [BunkrFixtures.File(6, "zip")]));
        await AnalyzeAsync(AlbumLink, OtherAlbumLink, unsupported.Page.AbsoluteUri, OrdinaryLink);

        Assert.Equal(BunkrSourceState.Empty, At(0).State);
        Assert.False(At(0).CanQuickDownload);
        Assert.False(At(2).CanQuickDownload);
        Assert.Contains("0 files available  /  1 skipped", At(2).Summary);
        Assert.Equal("1 other link to add  /  2 links without usable files skipped  /  1 link without a selection skipped", _viewModel.QueueSummary);
        Assert.True(_viewModel.TryAddToQueue(_queue, startQueue: false));
        Assert.Equal([OrdinaryLink], _queue.Requests.Select(request => request.Url));
    }

    [Fact]
    public async Task ABatchThatFailedHalfwayDoesNotAddItsFilesTwice()
    {
        _inspections.Answer(Album(1, 2, 3));
        await AnalyzeAsync(AlbumLink);
        Source.Picker!.SelectMatchingCommand.Execute(null);
        _queue.FailAfter = 2;
        Assert.False(_viewModel.TryAddToQueue(_queue, startQueue: true));
        Assert.Equal("Synthetic closing queue", _viewModel.ErrorMessage);
        Assert.Equal(["add", "add"], _queue.Log);

        _queue.FailAfter = null;
        Assert.True(_viewModel.TryAddToQueue(_queue, startQueue: true));

        Assert.Equal([Page(1), Page(2), Page(3)], _queue.Requests.Select(request => request.Url));
    }

    [Fact]
    public async Task ABadOutputFolderAddsNothing()
    {
        _inspections.Answer(Album(1, 2));
        await AnalyzeAsync(AlbumLink);
        Source.Picker!.SelectMatchingCommand.Execute(null);
        _viewModel.OutputDirectory = "relative\\folder";

        Assert.False(_viewModel.TryAddToQueue(_queue, startQueue: true));
        Assert.False(await QuickAsync());

        Assert.Empty(_queue.Log);
        Assert.NotEmpty(_viewModel.ErrorMessage);
        Assert.False(Source.IsQueued);
    }

    // Quick download

    [Fact]
    public async Task QuickDownloadTakesTheWholeAlbumWhateverIsFilteredOrSelected()
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, [BunkrFixtures.File(3), BunkrFixtures.File(9, "zip"), BunkrFixtures.File(1, "jpg"), BunkrFixtures.File(2)]));
        await AnalyzeAsync(AlbumLink, OrdinaryLink);
        var picker = Source.Picker!;
        picker.Items[3].IsSelected = true;
        picker.Name.Text = "take-01";
        picker.IsDescending = true;
        Assert.Contains("3 files available  /  1 skipped", Source.Summary);
        Assert.Equal("QUICK DOWNLOAD ALBUM (3)", Source.QuickText);

        Assert.True(await QuickAsync());

        Assert.Equal([Page(3), Page(1), Page(2)], _queue.Requests.Select(request => request.Url));
        // Started one by one, so that nothing else in the queue starts with them.
        Assert.Equal(["add+start", "add+start", "add+start"], _queue.Log);
        Assert.Equal("3 files added and started. 1 skipped.", Source.Notice);
        Assert.Empty(_previews.Requests);
        Assert.Single(_inspections.Calls);

        // The rest of the batch does not add them again.
        Assert.True(_viewModel.HasOtherWork);
        Assert.False(Source.CanQuickDownload);
        Assert.True(_viewModel.TryAddToQueue(_queue, startQueue: false));
        Assert.Equal(OrdinaryLink, _queue.Requests.Last().Url);
        Assert.Equal(4, _queue.Downloads.Count);
    }

    [Fact]
    public async Task QuickDownloadWhileReadingWaitsForTheSameListing()
    {
        var analysis = StartAnalysis(AlbumLink);
        Assert.Equal(BunkrSourceState.Loading, Source.State);

        var quick = QuickAsync();
        Assert.False(await QuickAsync());
        Assert.False(quick.IsCompleted);
        Assert.True(Source.IsQuickPending);
        Assert.False(_viewModel.CanQueue);
        _inspections.Calls[0].Completion.SetResult(Album(1, 2));

        Assert.True(await quick);
        await analysis;
        Assert.Equal([Page(1), Page(2)], _queue.Requests.Select(request => request.Url));
        Assert.Single(_inspections.Calls);
        Assert.Empty(_previews.Requests);
        Assert.False(_viewModel.HasOtherWork);
    }

    [Fact]
    public async Task QuickDownloadDuringTheDelayStartsTheOneInspection()
    {
        _viewModel.Urls = AlbumLink;
        var quick = QuickAsync();
        Assert.Single(_inspections.Calls);

        // The delay ends while the album is still being read.
        await WaitUntilAsync(() => !_viewModel.IsBusy);
        _inspections.Calls[0].Completion.SetResult(Album(1));

        Assert.True(await quick);
        Assert.Single(_inspections.Calls);
        Assert.Single(_queue.Requests);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("remove")]
    [InlineData("replace")]
    [InlineData("proxy")]
    [InlineData("proxy argument")]
    [InlineData("other settings")]
    [InlineData("close")]
    public async Task ADeferredQuickDownloadIsDroppedWithItsInspection(string reason)
    {
        _ = StartAnalysis(AlbumLink);
        var album = Source;
        var quick = QuickAsync();

        switch (reason)
        {
            case "cancel": album.CancelCommand.Execute(null); break;
            case "remove": _viewModel.RemoveSourceCommand.Execute(album); break;
            case "replace": _viewModel.Urls = OtherAlbumLink; break;
            case "proxy": _settings.Current.Proxy = "http://127.0.0.1:1"; break;
            case "proxy argument": _settings.Current.AdditionalArguments = "--proxy http://127.0.0.1:1"; break;
            case "other settings": _settings.Replace(new AppSettings { Proxy = "http://127.0.0.1:1" }); break;
            case "close": _viewModel.Dispose(); break;
        }

        Assert.True(_inspections.Calls[0].Token.IsCancellationRequested);
        // The answer was already on its way.
        _inspections.Calls[0].Completion.SetResult(Album(1, 2));
        Assert.False(await quick);
        Assert.Empty(_queue.Log);
        Assert.Null(album.Picker);
        Assert.False(album.IsQuickPending);
    }

    [Fact]
    public async Task AnOldQuickDownloadDoesNotJoinANewOne()
    {
        _ = StartAnalysis(AlbumLink);
        var first = QuickAsync();
        Source.CancelCommand.Execute(null);
        var retry = Source.RetryCommand.ExecuteAsync(null);
        var second = QuickAsync();

        _inspections.Calls[0].Completion.SetResult(Album(1, 2, 3));
        Assert.False(await first);
        Assert.Equal(BunkrSourceState.Loading, Source.State);
        _inspections.Calls[1].Completion.SetResult(Album(1));

        Assert.True(await second);
        await retry;
        Assert.Single(_queue.Requests);
    }

    /// <summary>The user cancelled it and has not asked again, so the newer listing must not be queued for it.</summary>
    [Fact]
    public async Task ACancelledQuickDownloadStaysCancelledWhenTheAlbumIsReadAgain()
    {
        _ = StartAnalysis(AlbumLink);
        var quick = QuickAsync();
        Source.CancelCommand.Execute(null);
        var retry = Source.RetryCommand.ExecuteAsync(null);
        _inspections.Calls[1].Completion.SetResult(Album(1, 2));
        await retry;
        Assert.True(Source.IsReady);

        _inspections.Calls[0].Completion.SetResult(Album(1, 2));

        Assert.False(await quick);
        Assert.Empty(_queue.Log);
        Assert.False(Source.IsQueued);
    }

    [Fact]
    public async Task TwoAlbumsWithTheSameFileAddItOnce()
    {
        _inspections.Answer(Album(1, 2));
        _inspections.Answer(Listing(BunkrFixtures.Source(OtherAlbumLink), [BunkrFixtures.File(2), BunkrFixtures.File(3)]));
        await AnalyzeAsync(AlbumLink, OtherAlbumLink);

        Assert.True(await _viewModel.QuickDownloadAsync(At(0), _queue));
        Assert.True(await _viewModel.QuickDownloadAsync(At(1), _queue));

        Assert.Equal([1, 2, 3], _queue.Requests.Select(request => (int)request.BunkrFile!.SizeBytes! / 1024));
        Assert.False(_viewModel.HasOtherWork);
    }

    // Files without a UUID

    [Fact]
    public async Task ADirectFileWithoutAUuidIsQueuedByItsProviderIdWithoutAPreview()
    {
        _inspections.Answer(Listing(BunkrFixtures.Source(FileLink), [BunkrFixtures.FileWithoutUuid(1).Without("size")]));
        await AnalyzeAsync(FileLink);
        Source.Show();

        Assert.True(Source.File!.IsSelected);
        Assert.Equal("The file was found.", Source.Message);
        Assert.True(_viewModel.TryAddToQueue(_queue, startQueue: true));

        var task = Assert.Single(_queue.Downloads);
        Assert.True(task.Request.BunkrFile is { Uuid: null, ProviderId: "1001", SizeBytes: null });
        Assert.Equal(FileLink, task.Request.Url);
        Assert.Null(task.ThumbnailImage);
        Assert.Empty(task.ThumbnailUrl);
        Assert.Empty(_previews.Requests);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task TheSameFileIsAddedOnceWhicheverListingHasItsUuid(bool firstHasUuid, bool secondHasUuid, bool quick)
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, [Entry(firstHasUuid, 1), Entry(firstHasUuid, 2)]));
        // Another host of the same site.
        _inspections.Answer(Listing(BunkrFixtures.Source("https://bunkr.cr/a/OtherAlbum"), [Entry(secondHasUuid, 2), Entry(secondHasUuid, 3)]));
        await AnalyzeAsync(AlbumLink, "https://bunkr.cr/a/OtherAlbum");

        if (quick)
        {
            Assert.True(await _viewModel.QuickDownloadAsync(At(0), _queue));
            Assert.True(await _viewModel.QuickDownloadAsync(At(1), _queue));
        }
        else
        {
            foreach (var source in _viewModel.BunkrSources) source.Picker!.SelectMatchingCommand.Execute(null);
            Assert.Contains("1 duplicate left out", _viewModel.QueueSummary);
            Assert.True(_viewModel.TryAddToQueue(_queue, startQueue: true));
        }

        Assert.Equal([1, 2, 3], _queue.Requests.Select(request => (int)request.BunkrFile!.SizeBytes! / 1024));
    }

    [Fact]
    public async Task FilesThatOnlyShareAPageOrProviderIdAreNotDuplicates()
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, [BunkrFixtures.FileWithoutUuid(1), BunkrFixtures.FileWithoutUuid(2)]));
        _inspections.Answer(Listing(BunkrFixtures.Source(OtherAlbumLink),
            [BunkrFixtures.FileWithoutUuid(1).With("id_url", "1009"), BunkrFixtures.FileWithoutUuid(2).With("slug", "anotherslug1")]));
        await AnalyzeAsync(AlbumLink, OtherAlbumLink);
        foreach (var source in _viewModel.BunkrSources) source.Picker!.SelectMatchingCommand.Execute(null);

        Assert.Equal(4, _viewModel.CreateRequests().Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReadingAgainKeepsTheSelectionWhetherOrNotTheUuidIsThere(bool before, bool after)
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, [Entry(before, 1), Entry(before, 2), Entry(before, 3)]));
        await AnalyzeAsync(AlbumLink);
        Source.Picker!.Items[0].IsSelected = Source.Picker.Items[1].IsSelected = true;

        // The second file has moved, and the page of the first one now has another file.
        _inspections.Answer(Listing(BunkrFixtures.Album,
            [Entry(after, 3), Entry(after, 2), BunkrFixtures.File(4).With("uuid", after ? BunkrFixtures.Uuid(4).ToString() : "").With("slug", "fakeslug00001")]));
        await _viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.Equal([Page(2)], _viewModel.CreateRequests().Select(request => request.Url));
    }

    [Fact]
    public async Task ReadingAgainSelectsNothingWhenSeveralFilesCouldBeMeant()
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, [BunkrFixtures.FileWithoutUuid(1)]));
        await AnalyzeAsync(AlbumLink);
        Source.Picker!.Items[0].IsSelected = true;

        _inspections.Answer(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1), BunkrFixtures.File(1).With("uuid", BunkrFixtures.Uuid(9).ToString())]));
        await _viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.Equal(2, Source.Picker!.EligibleItems.Count);
        Assert.Equal(0, Source.Picker.SelectedCount);
    }

    /// <summary>A UUID that is still listed decides alone, so what is now on its old page is another file.</summary>
    [Theory]
    [InlineData("mp4", new[] { 1 })]
    // The file itself cannot be selected any more, and nothing takes its place.
    [InlineData("zip", new int[0])]
    public async Task ReadingAgainFollowsAUuidAndNotItsOldPage(string extension, int[] selected)
    {
        await SelectAsync([BunkrFixtures.File(1)], 1);

        await ReadAgainAsync(At(BunkrFixtures.File(1, extension), 2), At(BunkrFixtures.FileWithoutUuid(5), 1));

        Assert.Equal(2, Source.Picker!.Items.Count);
        Assert.Equal(selected, SelectedPositions());
    }

    [Theory]
    [InlineData("mp4", false)]
    [InlineData("mp4", true)]
    // It shares the page all the same, although it cannot be selected.
    [InlineData("zip", false)]
    public async Task ReadingAgainDoesNotForgetThatFilesSharedAPage(string otherExtension, bool failsInBetween)
    {
        await SelectAsync([BunkrFixtures.File(1), At(BunkrFixtures.File(2, otherExtension), 1)], 1);

        if (failsInBetween)
        {
            _inspections.Answer(BunkrInspectionResult.Failed(BunkrFixtures.Album, BunkrInspectionProblem.Network));
            await Source.RetryCommand.ExecuteAsync(null);
        }

        await ReadAgainAsync(BunkrFixtures.FileWithoutUuid(1));

        Assert.Single(Source.Picker!.EligibleItems);
        Assert.Empty(SelectedPositions());
    }

    [Fact]
    public async Task ReadingAgainKeepsFilesThatShareAPageApartByTheirUuids()
    {
        await SelectAsync([BunkrFixtures.File(1), At(BunkrFixtures.File(2), 1)], 2);

        await ReadAgainAsync(BunkrFixtures.File(1), At(BunkrFixtures.File(2), 1));

        Assert.Equal([2], SelectedPositions());
    }

    [Fact]
    public async Task ReadingAgainSelectsNothingWhenAFileThatCannotBeSelectedSharesThePage()
    {
        await SelectAsync([BunkrFixtures.FileWithoutUuid(1)], 1);

        await ReadAgainAsync(BunkrFixtures.File(1), At(BunkrFixtures.File(2, "zip"), 1));

        Assert.Single(Source.Picker!.EligibleItems);
        Assert.Empty(SelectedPositions());
    }

    [Fact]
    public async Task ReadingAgainDoesNotSelectAnotherKnownFileThatMovedToThePage()
    {
        await SelectAsync([BunkrFixtures.FileWithoutUuid(1), BunkrFixtures.File(2)], 1);

        await ReadAgainAsync(At(BunkrFixtures.File(2), 1));

        Assert.Empty(SelectedPositions());
    }

    [Theory]
    [InlineData(1, 1, new[] { 1 })]
    [InlineData(1, 3, new[] { 1 })]
    [InlineData(2, 1, new int[0])]
    public async Task ASelectionRemembersItsUuidWhileTheListingLeavesItOut(int uuid, int page, int[] selected)
    {
        await SelectAsync([BunkrFixtures.File(1)], 1);
        await ReadAgainAsync(BunkrFixtures.FileWithoutUuid(1));
        Assert.Equal([1], SelectedPositions());

        await ReadAgainAsync(At(BunkrFixtures.File(uuid), page));

        Assert.Equal(selected, SelectedPositions());
    }

    [Fact]
    public async Task QuickDownloadLeavesOutWhatCannotBeIdentified()
    {
        _inspections.Answer(Listing(BunkrFixtures.Album,
            [
                BunkrFixtures.FileWithoutUuid(1), BunkrFixtures.FileWithoutUuid(2).Without("id_url"), BunkrFixtures.FileWithoutUuid(3),
                BunkrFixtures.FileWithoutUuid(3).With("id_url", "1009"), BunkrFixtures.File(4),
            ]));
        await AnalyzeAsync(AlbumLink);

        Assert.Contains("3 files cannot be selected", Source.Message);
        Assert.Contains("file ID", Source.Message);
        Assert.All(Source.Picker!.Items.Where(item => !item.CanSelect), item => Assert.Contains("file ID", item.Problem));
        Assert.True(await QuickAsync());
        Assert.Equal([Page(1), Page(4)], _queue.Requests.Select(request => request.Url));
        Assert.Contains("3 skipped", Source.Notice);
    }

    [Fact]
    public async Task ADirectFileThatCannotBeIdentifiedSaysWhyAndIsNotQueued()
    {
        _inspections.Answer(Listing(BunkrFixtures.Source(FileLink), [BunkrFixtures.FileWithoutUuid(1).Without("id_url")]));

        await AnalyzeAsync(FileLink);

        Assert.False(Source.File!.CanSelect);
        Assert.Contains("no file ID", Source.Message);
        Assert.Contains("again", Source.Message);
        Assert.False(_viewModel.CanQueue);

        // Nobody deselected it, so it is included once it can be.
        _inspections.Answer(Listing(BunkrFixtures.Source(FileLink), [BunkrFixtures.FileWithoutUuid(1)]));
        await _viewModel.AnalyzeCommand.ExecuteAsync(null);
        Assert.True(Source.File!.IsSelected);
    }

    // States

    [Fact]
    public async Task AMissingToolOnlyConcernsBunkrAndCanBeRetried()
    {
        _inspections.Answer(BunkrInspectionResult.Failed(BunkrFixtures.Album, BunkrInspectionProblem.MissingTool));
        await AnalyzeAsync(OrdinaryLink, AlbumLink);

        Assert.True(_viewModel.Previews[0].IsReady);
        Assert.Equal(BunkrSourceState.Failed, Source.State);
        Assert.Contains("gallery-dl was not found", Source.Message);
        Assert.Contains("Retry or remove", _viewModel.QueueSummary);
        Assert.False(_viewModel.CanQueue);
        Assert.False(Source.CanQuickDownload);

        _inspections.Answer(Album(1));
        await Source.RetryCommand.ExecuteAsync(null);
        Assert.True(Source.IsReady);
        Assert.True(_inspections.Calls[^1].Refresh);
        Assert.True(_viewModel.CanQueue);
        // Retrying an album does not read the other links again.
        Assert.Single(_ytDlp.Requests);
    }

    [Fact]
    public async Task ARateLimitSaysWhenToTryAgain()
    {
        _inspections.Answer(BunkrInspectionResult.Failed(BunkrFixtures.Album, BunkrInspectionProblem.RateLimited, TimeSpan.FromSeconds(100)));

        await AnalyzeAsync(AlbumLink);

        Assert.EndsWith("Try again in about 2 minutes.", Source.Message);
    }

    [Fact]
    public async Task AnUnexpectedErrorIsNotRepeated()
    {
        var analysis = StartAnalysis(AlbumLink);
        _inspections.Calls[0].Completion.SetException(new InvalidOperationException(AlbumLink));
        await analysis;

        Assert.Equal(BunkrSourceState.Failed, Source.State);
        Assert.DoesNotContain("FakeAlbum", Source.Message);
    }

    [Fact]
    public async Task APartialAlbumNeedsARetryOrConsent()
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1), BunkrFixtures.File(2)], count: 5));
        await AnalyzeAsync(AlbumLink, OrdinaryLink);

        Assert.True(Source.IsPartial);
        Assert.Contains("At least 3 of them", Source.Message);
        Assert.False(Source.CanQuickDownload);
        // It does not get in the way of the other links until something in it is selected.
        Assert.True(_viewModel.CanQueue);
        Source.Picker!.Items[0].IsSelected = true;
        Assert.False(_viewModel.CanQueue);
        Assert.Contains("accept the files that are listed", _viewModel.QueueSummary);
        Assert.False(await QuickAsync());
        Assert.Empty(_queue.Log);

        Source.AcceptPartialCommand.Execute(null);
        Assert.True(_viewModel.CanQueue);
        Assert.Equal("QUICK DOWNLOAD LISTED FILES (2)", Source.QuickText);
        Assert.True(await QuickAsync());
        Assert.Equal(2, _queue.Downloads.Count);
    }

    [Fact]
    public async Task AQuickDownloadThatTurnsOutPartialStopsAndConsentEndsWithTheListing()
    {
        var partial = Listing(BunkrFixtures.Album, [BunkrFixtures.File(1)], count: 2);
        var analysis = StartAnalysis(AlbumLink);
        var quick = QuickAsync();
        _inspections.Calls[0].Completion.SetResult(partial);

        Assert.False(await quick);
        await analysis;
        Assert.Contains("Nothing was added yet", Source.Notice);
        Assert.Empty(_queue.Log);

        Source.AcceptPartialCommand.Execute(null);
        Assert.False(Source.NeedsConsent);
        _inspections.Answer(partial);
        await Source.RetryCommand.ExecuteAsync(null);
        Assert.True(Source.NeedsConsent);
    }

    [Fact]
    public async Task AnAlbumIsNeverCalledComplete()
    {
        _inspections.Answer(Album(1, 2));

        await AnalyzeAsync(AlbumLink);

        Assert.Equal(BunkrListingStatus.Uncertain, Source.Result!.Status);
        Assert.Contains("may not be complete", Source.Message);
        Assert.False(Source.NeedsConsent);
    }

    [Fact]
    public async Task CancellingKeepsTheLinkAndOffersARetry()
    {
        var analysis = StartAnalysis(AlbumLink);
        Assert.True(Source.CanCancel);

        Source.CancelCommand.Execute(null);
        _inspections.Calls[0].Completion.SetCanceled(_inspections.Calls[0].Token);
        await analysis;

        Assert.Equal(BunkrSourceState.Cancelled, Source.State);
        Assert.True(Source.CanRetry);
        Assert.Equal(AlbumLink, _viewModel.Urls);
        Assert.False(_viewModel.CanQueue);
    }

    // Selection and changes

    [Fact]
    public async Task ADirectFileIsSelectedAndAnAlbumIsNot()
    {
        _inspections.Answer(File(1));
        _inspections.Answer(Listing(BunkrFixtures.Album, [BunkrFixtures.File(2)]));
        await AnalyzeAsync(FileLink, AlbumLink);

        Assert.True(At(0).File!.IsSelected);
        Assert.Equal("take-01.mp4", At(0).Title);
        Assert.False(At(0).CanChooseFiles || At(0).CanQuickDownload);
        Assert.False(At(1).Picker!.Items[0].IsSelected);
        Assert.Empty(_previews.Requests);

        At(0).Show();
        Assert.Single(_previews.Requests);
        At(0).File!.IsSelected = false;
        Assert.False(_viewModel.CanQueue);
    }

    [Fact]
    public async Task ChoosingFilesAndGoingBackKeepsTheSelection()
    {
        _inspections.Answer(Album(1, 2));
        await AnalyzeAsync(AlbumLink);

        _viewModel.ChooseFilesCommand.Execute(Source);
        Assert.True(_viewModel.IsChoosingFiles);
        _viewModel.OpenAlbum!.Picker!.Items[1].IsSelected = true;
        _viewModel.CloseAlbumCommand.Execute(null);
        Assert.False(_viewModel.IsChoosingFiles);
        _viewModel.ChooseFilesCommand.Execute(Source);

        Assert.Equal(1, _viewModel.OpenAlbum!.Picker!.SelectedCount);
        Assert.Single(_inspections.Calls);

        _viewModel.RemoveSourceCommand.Execute(Source);
        Assert.False(_viewModel.IsChoosingFiles);
    }

    [Fact]
    public async Task EditingAnotherLinkKeepsTheListingAndSelection()
    {
        _inspections.Answer(Album(1, 2));
        await AnalyzeAsync(AlbumLink);
        Source.Picker!.Items[1].IsSelected = true;
        var album = Source;

        _viewModel.Urls = $"{OrdinaryLink}\r{AlbumLink}";
        await WaitUntilAsync(() => _viewModel.CanQueue);
        _viewModel.DownloadPlaylist = !_viewModel.DownloadPlaylist;
        await WaitUntilAsync(() => _viewModel.CanQueue);
        await _viewModel.RetryPreviewsCommand.ExecuteAsync(null);

        Assert.Same(album, Source);
        Assert.Single(_inspections.Calls);
        Assert.Equal([OrdinaryLink, Page(2)], _viewModel.CreateRequests().Select(request => request.Url));
    }

    [Fact]
    public async Task AnalyzingAgainAsksTheSiteAndKeepsWhatIsStillThere()
    {
        _inspections.Answer(Album(1, 2, 3));
        await AnalyzeAsync(AlbumLink);
        Source.Picker!.Items[0].IsSelected = Source.Picker.Items[1].IsSelected = true;

        _inspections.Answer(Album(2, 3));
        await _viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.Equal([false, true], _inspections.Calls.Select(call => call.Refresh));
        Assert.Equal([Page(2)], _viewModel.CreateRequests().Select(request => request.Url));
    }

    [Fact]
    public async Task AnotherProxyReadsTheAlbumAgainAndIgnoresTheOldAnswer()
    {
        _ = StartAnalysis(AlbumLink);

        _settings.Current.Proxy = "http://127.0.0.1:1";
        Assert.Equal(BunkrSourceState.Waiting, Source.State);
        await WaitUntilAsync(() => _inspections.Calls.Count == 2);
        _inspections.Calls[0].Completion.SetResult(Album(1, 2, 3));
        Assert.Equal(BunkrSourceState.Loading, Source.State);
        _inspections.Calls[1].Completion.SetResult(Album(4));

        await WaitUntilAsync(() => Source.IsReady);
        Assert.Single(Source.Picker!.Items);
    }

    /// <summary>The dialog's own arguments are for yt-dlp only. A Bunkr link is read and downloaded with the settings.</summary>
    [Fact]
    public async Task TheProxyOfTheDialogDoesNotConcernBunkr()
    {
        _inspections.Answer(Album(1, 2));
        await AnalyzeAsync(OrdinaryLink, AlbumLink);
        Source.Picker!.Items[1].IsSelected = true;
        var picker = Source.Picker;

        _viewModel.AdditionalArguments = "--proxy http://127.0.0.1:1";
        await WaitUntilAsync(() => _viewModel.CanQueue);
        Assert.Equal(2, _ytDlp.Requests.Count);
        Assert.Same(picker, Source.Picker);
        Assert.Single(_inspections.Calls);

        // The dialog's proxy still applies to the ordinary link, but no longer hides this change from Bunkr.
        _settings.Current.Proxy = "http://127.0.0.1:2";
        await WaitUntilAsync(() => _inspections.Calls.Count == 2 && _viewModel.CanQueue);
        Assert.NotSame(picker, Source.Picker);
        Assert.Equal([OrdinaryLink, Page(2)], _viewModel.CreateRequests().Select(request => request.Url));
    }

    [Fact]
    public async Task AnotherProxySettingEndsPreviewsAndTheOpenPicker()
    {
        _inspections.Answer(Album(1));
        await AnalyzeAsync(AlbumLink);
        _viewModel.ChooseFilesCommand.Execute(Source);
        var token = CancellationToken.None;
        _previews.Load = (_, cancellation) =>
        {
            token = cancellation;
            return new TaskCompletionSource<byte[]?>().Task;
        };
        _ = Source.Picker!.Items[0].LoadPreviewAsync();

        _settings.Current.RateLimit = "1M";
        Assert.False(token.IsCancellationRequested);
        Assert.True(_viewModel.IsChoosingFiles);

        _settings.Current.Proxy = "http://127.0.0.1:1";

        Assert.True(token.IsCancellationRequested);
        Assert.False(_viewModel.IsChoosingFiles);
        Assert.Null(Source.Picker);
    }

    /// <summary>With the real preview service, whose connections are answered in memory.</summary>
    [Fact]
    public async Task ANewPreviewUsesTheNewProxyAfterTheAlbumWasReadAgain()
    {
        var connections = new List<(string? Proxy, List<Uri> Requests)>();
        using var previews = new BunkrPreviewService(
            new BunkrPreviewLimits(),
            () => YtDlpArgumentBuilder.EffectiveProxy(_settings.Current, request: null),
            proxy =>
            {
                connections.Add((proxy, []));
                return new NotFoundHandler(connections[^1].Requests);
            });
        using var viewModel = new AddDownloadViewModel(_ytDlp, _settings, _inspections, previews) { Urls = FileLink };
        var preview = $"https://{BunkrPreviewService.PreviewHost}/{BunkrFixtures.PreviewFolder}/thumbs/{BunkrFixtures.Uuid(1)}.png";
        _inspections.Answer(Listing(BunkrFixtures.Source(FileLink), [BunkrFixtures.File(1).With("thumbnail", preview)]));
        await viewModel.AnalyzeCommand.ExecuteAsync(null);
        viewModel.BunkrSources[0].Show();
        await WaitUntilAsync(() => connections.Count == 1 && connections[0].Requests.Count == 1);

        _settings.Current.Proxy = "http://127.0.0.1:1";
        // The row is still on screen, so its preview loads again by itself.
        await WaitUntilAsync(() => connections.Count == 2 && connections[1].Requests.Count == 1);

        Assert.Equal([null, "http://127.0.0.1:1"], connections.Select(connection => connection.Proxy));
        Assert.Single(connections[0].Requests);
        Assert.Equal(2, _inspections.Calls.Count);
    }

    /// <summary>Settings can be replaced on another thread, so the dialog may be used before it hears of it.</summary>
    [Theory]
    [InlineData("quick")]
    [InlineData("deferred quick")]
    [InlineData("batch")]
    public async Task AListingOfTheOldProxyIsNotQueuedBeforeTheChangeIsAnnounced(string action)
    {
        if (action != "deferred quick") _inspections.Answer(Album(1));
        var analysis = StartAnalysis(AlbumLink);
        if (action == "batch") Source.Picker!.SelectMatchingCommand.Execute(null);
        var quick = action == "deferred quick" ? QuickAsync() : null;
        _inspections.Forget(BunkrFixtures.Album);
        _settings.Replace(new AppSettings { Proxy = "http://127.0.0.1:1" }, announce: false);

        if (action == "batch") Assert.False(_viewModel.TryAddToQueue(_queue, startQueue: true));
        else if (action == "quick") quick = QuickAsync();
        else _inspections.Calls[0].Completion.SetResult(Album(1));
        if (action == "deferred quick") Assert.False(await quick!);

        Assert.Empty(_queue.Log);
        Assert.Null(Source.Picker);

        await WaitUntilAsync(() => _inspections.Calls.Count == 2);
        _inspections.Calls[1].Completion.SetResult(Album(2));
        await analysis;
        await WaitUntilAsync(() => Source.IsReady || Source.IsQueued);
        // A quick download asked for after the change is for the new listing.
        if (action == "quick") Assert.True(await quick!);
        Assert.Equal(action == "quick" ? [Page(2)] : Array.Empty<string>(), _queue.Requests.Select(request => request.Url));
    }

    [Fact]
    public async Task ClosingStopsFollowingTheSettings()
    {
        _inspections.Answer(Album(1));
        await AnalyzeAsync(AlbumLink);
        var first = _settings.Current;
        Assert.True(_settings.IsFollowed);
        _settings.Replace(new AppSettings());
        Assert.True(_settings.IsFollowed);

        _viewModel.Dispose();
        Assert.False(_settings.IsFollowed);
        first.Proxy = _settings.Current.Proxy = "http://127.0.0.1:1";
        _viewModel.Urls = OtherAlbumLink;

        Assert.False(_settings.IsFollowed);
        Assert.Single(_inspections.Calls);
        Assert.False(_viewModel.IsBusy);
    }

    [Fact]
    public async Task AnotherProxySettingReadsOrdinaryLinksAgain()
    {
        await AnalyzeAsync(OrdinaryLink);

        _settings.Current.Proxy = "http://127.0.0.1:1";

        Assert.False(_viewModel.CanQueue);
        await WaitUntilAsync(() => _viewModel.CanQueue);
        Assert.Equal(2, _ytDlp.Requests.Count);
    }

    [Fact]
    public async Task ClosingStopsEveryInspectionAndPreview()
    {
        _inspections.Answer(Album(1));
        _ = StartAnalysis(AlbumLink, OtherAlbumLink);
        await WaitUntilAsync(() => At(0).IsReady);
        var preview = new TaskCompletionSource<byte[]?>();
        var token = CancellationToken.None;
        _previews.Load = (_, cancellation) =>
        {
            token = cancellation;
            return preview.Task;
        };
        _ = At(0).Picker!.Items[0].LoadPreviewAsync();
        var album = At(1);

        _viewModel.Dispose();

        Assert.True(_inspections.Calls[1].Token.IsCancellationRequested);
        Assert.True(token.IsCancellationRequested);
        _inspections.Calls[1].Completion.SetResult(Listing(BunkrFixtures.Source(OtherAlbumLink), [BunkrFixtures.File(1)]));
        await album.RetryCommand.ExecuteAsync(null);
        Assert.Null(album.Picker);
        Assert.Equal(2, _inspections.Calls.Count);
    }

    [Fact]
    public async Task FilteringSortingAndSelectingNeverAskTheSite()
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, Enumerable.Range(1, 800).Select(number => BunkrFixtures.File(number, number % 2 == 0 ? "jpg" : "mp4"))));
        await AnalyzeAsync(AlbumLink);
        var picker = Source.Picker!;

        picker.Kinds.Choices.Single(choice => choice.Label == "IMAGES").IsSelected = true;
        picker.SelectedSort = picker.SortOptions.Single(sort => sort.Label == "File name");
        picker.IsDescending = true;
        picker.SelectMatchingCommand.Execute(null);

        Assert.Equal(Enumerable.Range(1, 400).Select(number => Page(number * 2)), _viewModel.CreateRequests().Select(request => request.Url));
        Assert.Single(_inspections.Calls);
        Assert.Empty(_previews.Requests);
    }

    // The queue row

    [Fact]
    public void AnUnknownAmountLeftShowsNoPercentageAndEndsWithTheDownload()
    {
        var task = new DownloadTask(BunkrFixtures.BunkrRequest("C:\\Media")) { IsProgressIndeterminate = true };
        Assert.False(task.ShowsIndeterminateProgress);
        Assert.Equal("MP4 ORIGINAL", task.FormatSummary);

        var changed = new List<string?>();
        task.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        task.State = DownloadState.Downloading;
        Assert.True(task.ShowsIndeterminateProgress);
        Assert.Contains(nameof(DownloadTask.ShowsIndeterminateProgress), changed);
        task.State = DownloadState.Failed;
        Assert.False(task.ShowsIndeterminateProgress);
    }

    private BunkrSourceViewModel Source => Assert.Single(_viewModel.BunkrSources);

    private BunkrSourceViewModel At(int index) => _viewModel.BunkrSources[index];

    private Task<bool> QuickAsync() => _viewModel.QuickDownloadAsync(_viewModel.BunkrSources[0], _queue);

    private Task AnalyzeAsync(params string[] links) => StartAnalysis(links);

    private Task StartAnalysis(params string[] links)
    {
        _viewModel.Urls = string.Join('\n', links);
        return _viewModel.AnalyzeCommand.ExecuteAsync(null);
    }

    private static string Page(int number) => $"https://bunkr.si/f/fakeslug{number:D5}";
    private static JsonObject Entry(bool hasUuid, int number) => hasUuid ? BunkrFixtures.File(number) : BunkrFixtures.FileWithoutUuid(number);
    /// <summary>Puts a file on the page, and under the provider ID, of another one.</summary>
    private static JsonObject At(JsonObject file, int number) => file.With("slug", $"fakeslug{number:D5}").With("id_url", (1000 + number).ToString());

    private async Task SelectAsync(JsonObject[] files, int position)
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, files));
        await AnalyzeAsync(AlbumLink);
        Source.Picker!.Items[position - 1].IsSelected = true;
    }

    private async Task ReadAgainAsync(params JsonObject[] files)
    {
        _inspections.Answer(Listing(BunkrFixtures.Album, files));
        await Source.RetryCommand.ExecuteAsync(null);
    }

    private IEnumerable<int> SelectedPositions() => Source.Picker!.SelectedItems.Select(item => item.Item.Position);

    private static BunkrInspectionResult Album(params int[] numbers) => Listing(BunkrFixtures.Album, numbers.Select(number => BunkrFixtures.File(number)));
    private static BunkrInspectionResult File(int number) => Listing(BunkrFixtures.Source(Page(number)), [BunkrFixtures.File(number)]);

    private static BunkrInspectionResult Listing(BunkrSource source, IEnumerable<JsonObject> files, int? count = null) =>
        BunkrListingParser.Read(source, BunkrFixtures.Listing(files, count), new GalleryDlDiagnostics(), exitCode: 0);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class StubYtDlp : IYtDlpService
    {
        public List<DownloadRequest> Requests { get; } = [];

        public Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new MediaMetadata(request.Url, "Media", string.Empty, 60, false, false, [], "ExampleSite"));
        }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NotFoundHandler(List<Uri> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    private sealed class StubSettings : ISettingsService, ISettingsChangeNotifier
    {
        public event EventHandler? CurrentChanged;
        public AppSettings Current { get; private set; } = new() { DefaultOutputDirectory = AppPaths.UserDownloadsDirectory };
        public bool IsFollowed => CurrentChanged is not null;

        public void Replace(AppSettings settings, bool announce = true)
        {
            Current = settings;
            if (announce) CurrentChanged?.Invoke(this, EventArgs.Empty);
        }

        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
