using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

/// <summary>Reading several links at once, reusing what was read, and the warning about free space.</summary>
public sealed class AddDownloadPerformanceTests
{
    private readonly HeldYtDlp _ytDlp = new();
    private readonly StubSettings _settings = new();
    private readonly FakeBunkrInspections _inspections = new();

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 2)]
    [InlineData(3, 3, 2)]
    [InlineData(8, 4, 2)]
    public async Task ReadsWithinTheUserLimitAndTwoPerSite(int setting, int total, int perSite)
    {
        _settings.Current.MaximumSimultaneousDownloads = setting;
        using var viewModel = Create(string.Join('\n', Enumerable.Range(0, 12).Select(index => $"https://www.site{index / 4}.test/{index}")));

        var analysis = viewModel.AnalyzeCommand.ExecuteAsync(null);
        while (!analysis.IsCompleted)
        {
            // The last one first, so that the order of the answers is not the order of the links.
            if (_ytDlp.Held.LastOrDefault() is { } call) _ytDlp.Answer(call);
            await Task.Delay(1);
        }

        Assert.Equal((total, perSite), (_ytDlp.Most, _ytDlp.MostPerSite));
        Assert.Equal(Enumerable.Range(0, 12).Select(index => $"/{index}"), viewModel.Previews.Select(preview => preview.Title));
        Assert.True(viewModel.CanQueue);
        Assert.Equal(viewModel.Previews.Select(preview => preview.Url), viewModel.CreateRequests().Select(request => request.Url));
    }

    [Fact]
    public async Task TheFirstLinkDecidesWhateverIsReadFirst()
    {
        using var viewModel = Create("https://a.test/60\nhttps://b.test/90");
        var analysis = viewModel.AnalyzeCommand.ExecuteAsync(null);

        _ytDlp.Answer(_ytDlp.Held[1]);
        await UntilAsync(() => viewModel.Previews[1].IsReady);
        Assert.True(viewModel.Previews[0].IsLoading);
        Assert.False(viewModel.CanQueue);
        _ytDlp.Answer(_ytDlp.Held[0]);
        await analysis;

        Assert.Equal(60, viewModel.MediaDurationSeconds);
    }

    [Fact]
    public async Task AFailureLeavesTheOtherLinksAndTheirSignInAlone()
    {
        _settings.Current.MaximumSimultaneousDownloads = 1;
        using var viewModel = Create("https://a.test/1\nhttps://b.test/2");
        var analysis = viewModel.AnalyzeCommand.ExecuteAsync(null);

        _ytDlp.Fail(_ytDlp.Held[0], "Open Authentication and sign in.");
        await UntilAsync(() => _ytDlp.Held.Count == 1);
        // The first failure selects a browser, which the user has not agreed to for this batch.
        Assert.Empty(_ytDlp.Held[0].Request.BrowserCookies);
        _ytDlp.Answer(_ytDlp.Held[0]);
        await analysis;

        Assert.Equal([MediaPreviewState.Failed, MediaPreviewState.Ready], viewModel.Previews.Select(preview => preview.State));
        Assert.True(viewModel.IsAuthenticationExpanded);
        Assert.False(viewModel.CanQueue);
    }

    [Fact]
    public async Task ACookiesFileIsUsedByOneProcessAtATime()
    {
        var file = Path.GetTempFileName();
        try
        {
            _settings.Current.MaximumSimultaneousDownloads = 4;
            using var viewModel = Create("https://a.test/1\nhttps://b.test/2");
            viewModel.SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(AuthenticationMode.CookiesFile);
            viewModel.CookiesFile = file;
            await FinishAsync(viewModel.AnalyzeCommand.ExecuteAsync(null));
            Assert.Equal(1, _ytDlp.Most);

            // A sign-in can change without a trace, so nothing that was read with one is used again.
            viewModel.Urls += "\nhttps://c.test/3";
            await FinishAsync(UntilAsync(() => viewModel.CanQueue));
            Assert.Equal(5, _ytDlp.Calls);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ANewerListEndsWhatIsReadAndKeepsWhatWasRead()
    {
        using var viewModel = Create("https://a.test/1\nhttps://b.test/2");
        var superseded = viewModel.AnalyzeCommand.ExecuteAsync(null);
        var old = _ytDlp.Held.ToArray();
        _ytDlp.Answer(old[0]);
        await UntilAsync(() => viewModel.Previews[0].IsReady);

        viewModel.Urls = "https://c.test/3\nhttps://a.test/1";
        await UntilAsync(() => old[1].Token.IsCancellationRequested);
        // An answer that was on its way already.
        _ytDlp.Answer(old[1]);
        await superseded;
        await UntilAsync(() => _ytDlp.Held.Count == 1);

        Assert.Equal("https://c.test/3", _ytDlp.Held[0].Request.Url);
        Assert.Equal([MediaPreviewState.Loading, MediaPreviewState.Ready], viewModel.Previews.Select(preview => preview.State));
        _ytDlp.Answer(_ytDlp.Held[0]);
        await UntilAsync(() => viewModel.CanQueue);
        Assert.Equal(["/3", "/1"], viewModel.Previews.Select(preview => preview.Title));
        Assert.Equal(3, _ytDlp.Calls);
    }

    [Theory]
    [InlineData("nothing", 2)]
    [InlineData("refresh", 3)]
    [InlineData("playlist", 3)]
    [InlineData("proxy", 3)]
    [InlineData("tool", 3)]
    [InlineData("browser", 3)]
    [InlineData("age", 3)]
    [InlineData("live", 3)]
    public async Task OnlyAnUnchangedPreviewIsUsedAgain(string change, int calls)
    {
        var time = new ManualTime();
        _ytDlp.IsLive = change == "live";
        using var viewModel = new AddDownloadViewModel(_ytDlp, _settings, _inspections, new FakeBunkrPreviews()) { Time = time, Urls = "https://a.test/1" };
        await FinishAsync(viewModel.AnalyzeCommand.ExecuteAsync(null));

        if (change == "tool") _settings.Current.YtDlpPath = "C:\\Tools\\other.exe";
        if (change == "browser") viewModel.SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(AuthenticationMode.Browser);
        if (change == "age") time.Advance(TimeSpan.FromMinutes(5));
        viewModel.Urls += "\nhttps://b.test/2";
        if (change == "playlist") viewModel.DownloadPlaylist = !viewModel.DownloadPlaylist;
        if (change == "proxy") viewModel.AdditionalArguments = "--proxy http://other:1";
        await FinishAsync(change == "refresh" ? viewModel.AnalyzeCommand.ExecuteAsync(null) : UntilAsync(() => viewModel.CanQueue));

        Assert.Equal(calls, _ytDlp.Calls);
        Assert.Equal(["/1", "/2"], viewModel.Previews.Select(preview => preview.Title));
    }

    [Fact]
    public async Task KnownBunkrSizesAreComparedWithTheFreeSpace()
    {
        var space = new FakeSpace { Answer = _ => 2048 };
        using var viewModel = await AlbumAsync(space, BunkrFixtures.File(1), BunkrFixtures.File(2), BunkrFixtures.File(3).With("size", null));
        Assert.Empty(space.Asked);
        var picker = viewModel.BunkrSources[0].Picker!;

        picker.EligibleItems[1].IsSelected = true;
        await UntilAsync(() => space.Asked.Count == 1);
        Assert.False(viewModel.HasSpaceWarning);

        picker.SelectMatchingCommand.Execute(null);
        await UntilAsync(() => viewModel.HasSpaceWarning);
        Assert.Contains("3 KB", viewModel.SpaceWarning);
        Assert.Contains("1 file of unknown size", viewModel.SpaceWarning);
        Assert.True(viewModel.CanQueue);
        Assert.Equal(3, viewModel.CreateRequests().Count);

        picker.ClearSelectionCommand.Execute(null);
        Assert.False(viewModel.HasSpaceWarning);
    }

    [Fact]
    public async Task UnknownSizesAskAndWarnNothing()
    {
        var space = new FakeSpace { Answer = _ => 0 };
        using var viewModel = await AlbumAsync(space, BunkrFixtures.File(1).With("size", null));

        viewModel.BunkrSources[0].Picker!.SelectMatchingCommand.Execute(null);

        Assert.Empty(space.Asked);
        Assert.False(viewModel.HasSpaceWarning);
    }

    [Fact]
    public async Task ALateAnswerSaysNothingAboutAnotherFolder()
    {
        using var held = new ManualResetEventSlim();
        var space = new FakeSpace { Answer = directory => { if (directory == @"C:\Slow") { held.Wait(TimeSpan.FromSeconds(10)); return 1; } return directory == @"C:\Full" ? 1 : long.MaxValue; } };
        using var viewModel = await AlbumAsync(space, BunkrFixtures.File(1));
        viewModel.OutputDirectory = @"C:\Slow";
        // Does not wait for the folder that does not answer.
        viewModel.BunkrSources[0].Picker!.SelectMatchingCommand.Execute(null);
        await UntilAsync(() => space.Asked.Count == 1);
        Assert.True(viewModel.CanQueue);

        viewModel.OutputDirectory = @"C:\Big";
        held.Set();
        await UntilAsync(() => space.Asked.Contains(@"C:\Big"));
        Assert.False(viewModel.HasSpaceWarning);

        viewModel.OutputDirectory = @"C:\Full";
        await UntilAsync(() => viewModel.HasSpaceWarning);
        viewModel.OutputDirectory = "not/absolute";
        Assert.False(viewModel.HasSpaceWarning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderThatCannotBeCheckedWarnsNothing(bool throws)
    {
        var space = new FakeSpace { Answer = _ => throws ? throw new IOException("Synthetic") : null };
        using var viewModel = await AlbumAsync(space, BunkrFixtures.File(1));

        viewModel.BunkrSources[0].Picker!.SelectMatchingCommand.Execute(null);
        await UntilAsync(() => space.Asked.Count == 1);
        await Task.Delay(20);

        Assert.False(viewModel.HasSpaceWarning);
        Assert.True(viewModel.CanQueue);
    }

    [Fact]
    public async Task AnExactFormatCountsUnlessItIsAClip()
    {
        using var viewModel = Create("https://a.test/60", new FakeSpace { Answer = _ => 10 });
        await FinishAsync(viewModel.AnalyzeCommand.ExecuteAsync(null));
        Assert.False(viewModel.HasSpaceWarning);

        viewModel.SelectedFormat = viewModel.Formats[0];
        await UntilAsync(() => viewModel.HasSpaceWarning);
        viewModel.TrimEnabled = true;
        Assert.False(viewModel.HasSpaceWarning);
    }

    [Fact]
    public void FreeSpaceIsReadForAFolderThatDoesNotExistYet()
    {
        var service = new FreeSpaceService();

        Assert.True(service.GetAvailableBytes(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "new")) > 0);
        Assert.Null(service.GetAvailableBytes(string.Empty));
        var missing = Enumerable.Range('D', 23).Select(letter => $"{(char)letter}:\\").FirstOrDefault(drive => !Directory.Exists(drive));
        if (missing is not null) Assert.Null(service.GetAvailableBytes(missing + "folder"));
    }

    private AddDownloadViewModel Create(string urls, IFreeSpaceService? space = null) =>
        new(_ytDlp, _settings, _inspections, new FakeBunkrPreviews(), space) { Urls = urls };

    private async Task<AddDownloadViewModel> AlbumAsync(IFreeSpaceService space, params System.Text.Json.Nodes.JsonObject[] files)
    {
        _inspections.Answer(BunkrListingParser.Read(BunkrFixtures.Album, BunkrFixtures.Listing(files, null), new GalleryDlDiagnostics(), exitCode: 0));
        var viewModel = Create("https://bunkr.si/a/FakeAlbum", space);
        await viewModel.AnalyzeCommand.ExecuteAsync(null);
        return viewModel;
    }

    private async Task FinishAsync(Task task)
    {
        while (!task.IsCompleted)
        {
            if (_ytDlp.Held.FirstOrDefault() is { } call) _ytDlp.Answer(call);
            await Task.Delay(1);
        }
        await task;
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private sealed record Call(DownloadRequest Request, CancellationToken Token, TaskCompletionSource<MediaMetadata> Completion);

    /// <summary>Every analysis waits for the test. It ignores being cancelled, like an answer that is on its way.</summary>
    private sealed class HeldYtDlp : IYtDlpService
    {
        private readonly List<Call> _held = [];
        public IReadOnlyList<Call> Held { get { lock (_held) return _held.ToArray(); } }
        public int Calls { get; private set; }
        public int Most { get; private set; }
        public int MostPerSite { get; private set; }
        public bool IsLive { get; set; }

        public Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            var call = new Call(request, cancellationToken, new(TaskCreationOptions.RunContinuationsAsynchronously));
            lock (_held)
            {
                Calls++;
                _held.Add(call);
                Most = Math.Max(Most, _held.Count);
                MostPerSite = Math.Max(MostPerSite, _held.GroupBy(other => new Uri(other.Request.Url).Host).Max(site => site.Count()));
            }
            return call.Completion.Task;
        }

        public void Answer(Call call)
        {
            lock (_held) _held.Remove(call);
            var path = new Uri(call.Request.Url).AbsolutePath;
            call.Completion.SetResult(new(call.Request.Url, path, string.Empty, double.Parse(path[1..]), false, IsLive, [new("137", "mp4", "1920x1080", "avc1", "none", 4000, 1000)]));
        }

        public void Fail(Call call, string message)
        {
            lock (_held) _held.Remove(call);
            call.Completion.SetException(new YtDlpException(message));
        }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeSpace : IFreeSpaceService
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _asked = new();
        public IReadOnlyCollection<string> Asked => _asked;
        public required Func<string, long?> Answer { get; init; }

        public long? GetAvailableBytes(string directory)
        {
            _asked.Enqueue(directory);
            return Answer(directory);
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan time) => _ticks += time.Ticks;
    }

    private sealed class StubSettings : ISettingsService
    {
        public AppSettings Current { get; } = new() { DefaultOutputDirectory = AppPaths.UserDownloadsDirectory };
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
