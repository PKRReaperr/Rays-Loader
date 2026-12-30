using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

/// <summary>An album that waits in the queue to be read, and then becomes its files. The listings are invented.</summary>
public sealed class BunkrAlbumQueueTests : IAsyncDisposable
{
    private const string Folder = @"C:\Media";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private readonly PumpedDispatcher _ui = new();
    private readonly FakeBunkrInspections _inspections = new();
    private readonly HeldExecutor _files = new();
    private readonly StubSettings _settings = new();
    private readonly DownloadQueueService _queue;

    public BunkrAlbumQueueTests() => _queue = new DownloadQueueService(
        new DownloadExecutorRouter(_files, _files, new BunkrAlbumExecutor(_inspections, _ui)), _settings, _ui);

    [Fact]
    public async Task AnAlbumIsReadInTheListAndThenReplacedByItsFiles()
    {
        var album = Add();
        await UntilAsync(() => album.State is DownloadState.Analyzing && _inspections.Calls.Count == 1);
        Assert.True(album.ShowsIndeterminateProgress);
        Assert.True(album.CanStop);
        Assert.Contains("Reading the file list", album.CurrentOperation);
        Assert.Equal("BUNKR ALBUM", album.FormatSummary);
        Assert.Equal(1, _queue.UnfinishedCount);
        Assert.False(_queue.TryHoldForInstall());

        Finish(Album(3, 1, 2));
        await UntilAsync(() => _queue.Downloads.Count == 3);

        Assert.Equal([3, 1, 2], Numbers());
        Assert.All(_queue.Downloads, file =>
        {
            Assert.Equal((DownloadProvider.Bunkr, Folder), (file.Request.Provider, file.Request.OutputDirectory));
            Assert.Equal(file.Request.BunkrFile!.Name, file.Title);
        });
        await UntilAsync(() => _files.Started.Count == 1);
        Assert.Same(_queue.Downloads[0], Assert.Single(_files.Started));
        Assert.False(Assert.Single(_inspections.Calls).Refresh);
    }

    [Fact]
    public async Task ReadingTakesNoSlotAndDoesNotWaitBehindQueuedFiles()
    {
        var running = _queue.Enqueue(BunkrFixtures.BunkrRequest(Folder));
        var waiting = _queue.Enqueue(new DownloadRequest { Url = "https://example.test/video", OutputDirectory = Folder });
        await UntilAsync(() => _files.Started.Contains(running));

        Add();
        Add("https://bunkr.si/a/OtherAlbum");
        await UntilAsync(() => _inspections.Calls.Count == 2);

        Assert.DoesNotContain(waiting, _files.Started);
        // The slots are still counted right after a read has ended.
        Finish(Album(5));
        await UntilAsync(() => Numbers().Contains(5) && _queue.ActiveCount == 2);
        Assert.Same(running, Assert.Single(_files.Started));
        _files.Release();
        await UntilAsync(() => _files.Started.Count == 3);
        Assert.Equal(1, _files.MostAtOnce);
    }

    [Fact]
    public async Task StoppingAReadAddsNothingAndRetryReadsAgain()
    {
        var album = Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);

        _queue.Stop(album);
        Assert.True(_inspections.Calls[0].Token.IsCancellationRequested);
        // The answer was already on its way.
        Finish(Album(1, 2));
        await UntilAsync(() => album.State is DownloadState.Cancelled && _queue.ActiveCount == 0);
        Assert.Same(album, Assert.Single(_queue.Downloads));

        _queue.Retry(album);
        await UntilAsync(() => _inspections.Calls.Count == 2);
        Finish(Album(1), call: 1);
        await UntilAsync(() => Numbers().SequenceEqual([1]));
    }

    /// <summary>The read has ended, but the UI thread has yet to add the files.</summary>
    [Theory]
    [InlineData("stop")]
    [InlineData("stop all")]
    [InlineData("remove")]
    public async Task StoppingBeforeTheFilesAreAddedStillAddsNothing(string action)
    {
        var album = Add();
        await UntilAsync(() => album.State is DownloadState.Analyzing && _inspections.Calls.Count == 1);
        Finish(Album(1, 2));
        await WaitAsync(() => _ui.HasPending);
        Assert.False(_queue.TryHoldForInstall());

        if (action == "stop") _queue.Stop(album);
        else if (action == "stop all") _queue.StopAll();
        else _queue.Remove(album);
        await UntilAsync(() => _queue.ActiveCount == 0);

        Assert.Empty(Numbers());
        Assert.Equal(action == "remove" ? 0 : 1, _queue.Downloads.Count);
    }

    [Fact]
    public async Task ClosingDoesNotWaitForTheUiThreadToAddFiles()
    {
        var album = Add();
        await UntilAsync(() => album.State is DownloadState.Analyzing && _inspections.Calls.Count == 1);
        Finish(Album(1));
        await WaitAsync(() => _ui.HasPending);

        await _queue.ShutDownAsync().WaitAsync(Patience);
        _ui.RunPending();

        Assert.Empty(Numbers());
        Assert.Equal(0, _queue.ActiveCount);
    }

    [Fact]
    public async Task AFileThatIsInTheListAlreadyIsLeftOut()
    {
        Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);
        Finish(Album(1, 2));
        await UntilAsync(() => Numbers().SequenceEqual([1, 2]));

        Add("https://bunkr.si/a/OtherAlbum");
        await UntilAsync(() => _inspections.Calls.Count == 2);
        // The listing of the other album has no UUID for the shared file.
        Finish(Listing(Other, [BunkrFixtures.FileWithoutUuid(2), BunkrFixtures.File(3)]), call: 1);
        await UntilAsync(() => Numbers().Contains(3));
        Assert.Equal([1, 2, 3], Numbers());

        // Another folder is another download, and a stopped file is asked for again.
        _queue.Stop(_queue.Downloads[1]);
        Add(folder: @"C:\Elsewhere");
        Add();
        await UntilAsync(() => _inspections.Calls.Count == 4);
        for (var call = 2; call < 4; call++) Finish(Album(1, 2), call);
        await UntilAsync(() => _queue.Downloads.Count == 6 && Numbers().Length == 6);
        Assert.Equal(2, _queue.Downloads.Count(file => file.OutputDirectory == @"C:\Elsewhere"));
    }

    [Fact]
    public async Task AnAlbumWithNothingNewSaysSo()
    {
        var first = Add();
        await UntilAsync(() => first.State is DownloadState.Analyzing && _inspections.Calls.Count == 1);
        Finish(Album(1));
        await UntilAsync(() => Numbers().SequenceEqual([1]));

        var again = Add();
        await UntilAsync(() => _inspections.Calls.Count == 2);
        Finish(Album(1), call: 1);
        await UntilAsync(() => again.State is DownloadState.Failed);

        Assert.Equal("Every file of this album is already in the list.", again.ErrorMessage);
        Assert.Equal([1], Numbers());
    }

    [Fact]
    public async Task APartialAlbumAddsWhatIsListedAndRetryAddsTheRest()
    {
        var album = Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);
        Finish(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1), BunkrFixtures.File(3)], count: 5));
        await UntilAsync(() => album.State is DownloadState.Failed);

        Assert.Equal([1, 3], Numbers());
        Assert.Equal("Invented album", album.Title);
        Assert.Contains("At least 3 of them could not be listed", album.ErrorMessage);
        await UntilAsync(() => _queue.UnfinishedCount == 2);

        _queue.Retry(album);
        await UntilAsync(() => _inspections.Calls.Count == 2);
        // The partial listing is kept by the inspection service, so it has to be asked for a new one.
        Assert.True(_inspections.Calls[1].Refresh);
        Finish(Album(1, 2, 3), call: 1);
        await UntilAsync(() => Numbers().Length == 3);
        Assert.Equal([1, 3, 2], Numbers());
        Assert.DoesNotContain(album, _queue.Downloads);
    }

    [Fact]
    public async Task FilesThatCannotBeDownloadedAreCountedAndNotHidden()
    {
        var album = Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);
        // A video that cannot be told apart from another one is a real problem, unlike the archive next to it.
        Finish(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1), BunkrFixtures.FileWithoutUuid(2).With("id_url", "").Without("thumbnail"), BunkrFixtures.File(3, "zip")]));
        await UntilAsync(() => album.State is DownloadState.Failed);

        Assert.Equal([1], Numbers());
        Assert.StartsWith("1 file was left out", album.ErrorMessage);
        Assert.Contains("1 file was also skipped", album.ErrorMessage);
        Assert.True(album.CanRetry);
    }

    [Fact]
    public async Task AudioAndArchivesAreSkippedWithoutFailingTheAlbum()
    {
        var album = Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);
        Finish(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1), BunkrFixtures.File(2, "mp3"), BunkrFixtures.File(3, "jpg"), BunkrFixtures.File(4, "zip")]));
        await UntilAsync(() => album.State is DownloadState.Completed);

        Assert.Equal([1, 3], Numbers());
        Assert.Empty(album.ErrorMessage);
        Assert.Equal("2 files added. 2 files were skipped, because they are not videos or images.", album.StatusText);
        Assert.Contains("2 files are not a video or image", album.LogText);
        Assert.False(album.CanRetry);
        Assert.False(album.ShowsIndeterminateProgress);
        await UntilAsync(() => _queue.UnfinishedCount == 2);
    }

    [Fact]
    public async Task AnAlbumWithOnlyAudioOrArchivesStillFails()
    {
        var album = Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);
        Finish(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1, "mp3"), BunkrFixtures.File(2, "zip")]));
        await UntilAsync(() => album.State is DownloadState.Failed);

        Assert.Empty(Numbers());
        Assert.StartsWith("This album has no video or image to download. 2 files were skipped", album.ErrorMessage);
    }

    [Fact]
    public async Task APartialAlbumWithSkippedFilesStillFails()
    {
        var album = Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);
        Finish(Listing(BunkrFixtures.Album, [BunkrFixtures.File(1), BunkrFixtures.File(2, "zip")], count: 5));
        await UntilAsync(() => album.State is DownloadState.Failed);

        Assert.Equal([1], Numbers());
        Assert.Contains("could not be listed", album.ErrorMessage);
        Assert.Contains("1 file was also skipped", album.ErrorMessage);
        Assert.DoesNotContain("left out", album.ErrorMessage);
    }

    [Fact]
    public async Task AFailedReadStaysInTheListWithItsReason()
    {
        var album = Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);
        Finish(BunkrInspectionResult.Failed(BunkrFixtures.Album, BunkrInspectionProblem.RateLimited, TimeSpan.FromMinutes(4)));
        await UntilAsync(() => album.State is DownloadState.Failed);

        Assert.Equal("Bunkr is limiting requests. Try again later. Try again in about 4 minutes.", album.ErrorMessage);
        Assert.True(album.CanRetry);
        Assert.Same(album, Assert.Single(_queue.Downloads));
    }

    [Fact]
    public async Task AnUnexpectedErrorDoesNotShowItsText()
    {
        var album = Add();
        await UntilAsync(() => _inspections.Calls.Count == 1);
        _inspections.Calls[0].Completion.SetException(new InvalidOperationException("private https://bunkr.si/a/FakeAlbum"));
        await UntilAsync(() => album.State is DownloadState.Failed);

        Assert.DoesNotContain("private", album.ErrorMessage + album.LogText);
    }

    [Theory]
    [InlineData("https://bunkr.si/f/fakeslug00001")]
    [InlineData("https://example.test/a/FakeAlbum")]
    public async Task OnlyAnAlbumPageIsRead(string url)
    {
        var album = Add(url);
        await UntilAsync(() => album.State is DownloadState.Failed);
        Assert.Empty(_inspections.Calls);
    }

    public ValueTask DisposeAsync()
    {
        _files.Release();
        return _queue.DisposeAsync();
    }

    [Fact]
    public async Task TheFilesOfAnAlbumShareAFolderNamedAfterIt()
    {
        // The same file in the output folder itself is another download.
        _queue.Enqueue(BunkrFixtures.BunkrRequest(Folder));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _queue.Enqueue(DownloadRequest.ForBunkrAlbum(BunkrFixtures.Album.Page, Folder) with { SubfolderByTitle = true }, "Bunkr album");
            await UntilAsync(() => _inspections.Calls.Count == attempt + 1);
            Finish(Album(1, 2), attempt);
            await UntilAsync(() => _queue.Downloads.Count == 3 + attempt && _queue.Downloads.All(task => task.State is not DownloadState.Analyzing));
        }

        var added = _queue.Downloads.Where(task => task.Request.SubfolderByTitle && task.Request.BunkrFile is not null).ToArray();
        Assert.Equal(2, added.Length);
        Assert.All(added, task => Assert.Equal((Folder, "Invented album"), (task.Request.OutputDirectory, task.Request.SubfolderTitle)));
        // The second time, every file was in that folder's downloads already.
        Assert.Contains("already in the list", _queue.Downloads[^1].ErrorMessage);
    }

    private static BunkrSource Other { get; } = BunkrFixtures.Source("https://bunkr.si/a/OtherAlbum");

    private DownloadTask Add(string url = "https://bunkr.si/a/FakeAlbum", string folder = Folder) =>
        _queue.Enqueue(DownloadRequest.ForBunkrAlbum(new Uri(url), folder), "Bunkr album");

    private void Finish(BunkrInspectionResult result, int call = 0) => _inspections.Calls[call].Completion.SetResult(result);

    /// <summary>The invented numbers of the files in the list, without albums.</summary>
    private int[] Numbers() => _queue.Downloads.Where(task => task.Request.BunkrFile is not null).Select(task => int.Parse(task.Request.BunkrFile!.Page.AbsolutePath[^5..])).ToArray();

    private static BunkrInspectionResult Album(params int[] numbers) => Listing(BunkrFixtures.Album, numbers.Select(number => BunkrFixtures.File(number)));

    private static BunkrInspectionResult Listing(BunkrSource source, IEnumerable<JsonObject> files, int? count = null) =>
        BunkrListingParser.Read(source, BunkrFixtures.Listing(files, count), new GalleryDlDiagnostics(), exitCode: 0);

    /// <summary>Runs the updates of the UI thread on this one while it waits.</summary>
    private Task UntilAsync(Func<bool> condition) => WaitAsync(() =>
    {
        _ui.RunPending();
        return condition();
    });

    private static async Task WaitAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private sealed class PumpedDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _pending = new();
        public bool HasPending => !_pending.IsEmpty;
        public void Enqueue(Action action) => _pending.Enqueue(action);

        public void RunPending()
        {
            while (_pending.TryDequeue(out var action)) action();
        }
    }

    /// <summary>Stands for both tools. Every download runs until the test lets them end.</summary>
    private sealed class HeldExecutor : IDownloadExecutor
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;

        public ConcurrentQueue<DownloadTask> Started { get; } = new();
        public int MostAtOnce { get; private set; }
        public void Release() => _released.TrySetResult();

        public async Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken)
        {
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
            Started.Enqueue(task);
            try { await _released.Task.WaitAsync(cancellationToken); }
            finally { Interlocked.Decrement(ref _running); }
        }
    }

    private sealed class StubSettings : ISettingsService
    {
        public AppSettings Current { get; } = new() { MaximumSimultaneousDownloads = 1 };
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
