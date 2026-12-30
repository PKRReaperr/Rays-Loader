using RaysLoader.Models;
using RaysLoader.Services;
using static RaysLoader.Tests.BunkrFixtures;

namespace RaysLoader.Tests;

public sealed class DownloadExecutorRouterTests
{
    private readonly RecordingExecutor _ytDlp = new("yt-dlp folder");
    private readonly RecordingExecutor _bunkr = new("Bunkr folder");
    private readonly RecordingExecutor _albums = new("unused");
    private readonly DownloadExecutorRouter _router;

    public DownloadExecutorRouterTests() => _router = new DownloadExecutorRouter(_ytDlp, _bunkr, _albums);

    [Fact]
    public void ARequestBelongsToYtDlpUnlessItSaysOtherwise()
    {
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = @"C:\Media" };

        Assert.Equal(DownloadProvider.YtDlp, request.Provider);
        Assert.Null(request.BunkrFile);
    }

    [Fact]
    public void ABunkrFileIsDescribedWithoutItsNameOrLink()
    {
        var text = BunkrRequest(@"C:\Media").BunkrFile!.ToString();

        Assert.DoesNotContain("take-01", text, StringComparison.Ordinal);
        Assert.DoesNotContain("fakeslug", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DownloadProvider.YtDlp)]
    [InlineData(DownloadProvider.Bunkr)]
    public async Task BothOverloadsReachTheOwnerWithTheSameArguments(DownloadProvider provider)
    {
        var task = CreateTask(provider);
        var (owner, other) = provider is DownloadProvider.Bunkr ? (_bunkr, _ytDlp) : (_ytDlp, _bunkr);
        using var cancellation = new CancellationTokenSource();
        var updates = new ImmediateUiDispatcher();

        await _router.ExecuteAsync(task, cancellation.Token);
        await ((IDownloadExecutor)_router).ExecuteAsync(task, updates, cancellation.Token);

        Assert.Equal([(task, null, cancellation.Token), (task, updates, cancellation.Token)], owner.Runs);
        Assert.Empty(other.Runs);
    }

    [Fact]
    public async Task AnAlbumIsOnlyRead()
    {
        var task = new DownloadTask(DownloadRequest.ForBunkrAlbum(Album.Page, @"C:\Media"));

        await _router.ExecuteAsync(task, CancellationToken.None);

        Assert.Same(task, Assert.Single(_albums.Runs).Task);
        Assert.Empty(_ytDlp.Runs);
        Assert.Empty(_bunkr.Runs);
    }

    [Fact]
    public async Task AnUnknownProviderIsRejectedWithoutTryingAnother()
    {
        var task = CreateTask((DownloadProvider)7);

        var first = await Assert.ThrowsAsync<NotSupportedException>(() => _router.ExecuteAsync(task, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(() => ((IDownloadExecutor)_router).ExecuteAsync(task, new ImmediateUiDispatcher(), CancellationToken.None));
        await ((IDownloadExecutor)_router).DiscardAsync(task);

        Assert.DoesNotContain("example.test", first.Message, StringComparison.Ordinal);
        Assert.Empty(_ytDlp.Runs);
        Assert.Empty(_bunkr.Runs);
        Assert.Empty(_ytDlp.Discarded);
        Assert.Empty(_bunkr.Discarded);
    }

    [Fact]
    public async Task ABunkrFileWithoutItsProviderNeverReachesYtDlp()
    {
        var task = new DownloadTask(BunkrRequest(@"C:\Media") with { Provider = DownloadProvider.YtDlp });

        await Assert.ThrowsAsync<NotSupportedException>(() => _router.ExecuteAsync(task, CancellationToken.None));

        Assert.Empty(_ytDlp.Runs);
        Assert.Empty(_bunkr.Runs);
    }

    [Theory]
    [InlineData(DownloadProvider.YtDlp)]
    [InlineData(DownloadProvider.Bunkr)]
    public async Task OnlyTheOwnerDiscardsADownload(DownloadProvider provider)
    {
        var task = CreateTask(provider);
        var (owner, other) = provider is DownloadProvider.Bunkr ? (_bunkr, _ytDlp) : (_ytDlp, _bunkr);

        await ((IDownloadExecutor)_router).DiscardAsync(task);

        Assert.Equal([task], owner.Discarded);
        Assert.Empty(other.Discarded);
    }

    [Fact]
    public async Task DiscardingEverythingReportsTheFoldersOfBoth()
    {
        Assert.Equal(["yt-dlp folder", "Bunkr folder"], await ((IDownloadExecutor)_router).DiscardAllAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureInOneStillDiscardsTheOther(bool ytDlpFails)
    {
        var (failing, other) = ytDlpFails ? (_ytDlp, _bunkr) : (_bunkr, _ytDlp);
        failing.DiscardAllFails = true;

        await Assert.ThrowsAsync<IOException>(() => ((IDownloadExecutor)_router).DiscardAllAsync());

        Assert.True(other.HasDiscardedAll);
    }

    private static DownloadTask CreateTask(DownloadProvider provider) => new(provider is DownloadProvider.Bunkr
        ? BunkrRequest(@"C:\Media")
        : new DownloadRequest { Url = "https://example.test/video", OutputDirectory = @"C:\Media", Provider = provider });

    private sealed class RecordingExecutor(string leftFolder) : IDownloadExecutor
    {
        public List<(DownloadTask Task, IUiDispatcher? Updates, CancellationToken Token)> Runs { get; } = [];
        public List<DownloadTask> Discarded { get; } = [];
        public bool DiscardAllFails { get; set; }
        public bool HasDiscardedAll { get; private set; }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken)
        {
            Runs.Add((task, null, cancellationToken));
            return Task.CompletedTask;
        }

        public Task ExecuteAsync(DownloadTask task, IUiDispatcher updates, CancellationToken cancellationToken)
        {
            Runs.Add((task, updates, cancellationToken));
            return Task.CompletedTask;
        }

        public Task DiscardAsync(DownloadTask task)
        {
            Discarded.Add(task);
            return Task.CompletedTask;
        }

        // Fails before it returns a task, which must not keep the other from being asked.
        public Task<IReadOnlyList<string>> DiscardAllAsync()
        {
            if (DiscardAllFails) throw new IOException("Invented failure.");
            HasDiscardedAll = true;
            return Task.FromResult<IReadOnlyList<string>>([leftFolder]);
        }
    }
}
