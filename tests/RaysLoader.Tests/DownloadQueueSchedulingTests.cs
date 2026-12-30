using System.Collections.Concurrent;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

/// <summary>
/// Runs the queue with a UI thread that falls behind. What the user sees is then older than
/// what the queue has done, and must never decide what runs.
/// </summary>
public sealed class DownloadQueueSchedulingTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly ManualUiDispatcher _ui = new();
    private readonly ScriptedExecutor _executor = new();
    private readonly StubSettingsService _settings = new();
    private readonly DownloadQueueService _queue;

    public DownloadQueueSchedulingTests() => _queue = new DownloadQueueService(_executor, _settings, _ui);

    [Fact]
    public async Task APersistentFailureRunsOnceUntilTheUserRetries()
    {
        _executor.Run = _ => throw new InvalidOperationException("Synthetic failure");

        var task = _queue.Enqueue(Request("fail"));
        await DrainAsync();
        Assert.Equal(1, _executor.Starts(task));
        _ui.RunPending();
        Assert.Equal(DownloadState.Failed, task.State);
        await DrainAsync();
        Assert.Equal(1, _executor.Starts(task));

        _queue.Retry(task);
        await DrainAsync();
        Assert.Equal(2, _executor.Starts(task));
    }

    [Fact]
    public async Task ASuccessfulDownloadRunsOnceBeforeTheUiShowsIt()
    {
        _executor.Run = run =>
        {
            run.Updates.Enqueue(() => run.Task.State = DownloadState.Completed);
            return Task.CompletedTask;
        };

        var download = _queue.Enqueue(Request("ok"));
        await DrainAsync();

        Assert.Equal(1, _executor.Starts(download));
        _ui.RunPending();
        Assert.Equal(DownloadState.Completed, download.State);
    }

    [Fact]
    public async Task ACancelledDownloadRunsOnceBeforeTheUiShowsIt()
    {
        _executor.Run = run => IsMarker(run.Task) ? Task.CompletedTask : Task.Delay(System.Threading.Timeout.Infinite, run.Token);
        var download = _queue.Enqueue(Request("cancel"));
        await _executor.WaitForStartAsync(download);

        _queue.Stop(download);
        await DrainAsync();

        Assert.Equal(1, _executor.Starts(download));
        _ui.RunPending();
        Assert.Equal(DownloadState.Cancelled, download.State);
    }

    [Fact]
    public async Task RepeatedRetriesWhileTheOldRunIsClosingStartOneNewRun()
    {
        var closed = NewSignal();
        _executor.Run = async run =>
        {
            if (IsMarker(run.Task) || run.Attempt > 1) return;
            await WaitForCancellationAsync(run.Token);
            run.Updates.Enqueue(() => run.Task.State = DownloadState.Cancelled);
            await closed.Task;
        };
        var download = _queue.Enqueue(Request("closing"));
        await _executor.WaitForStartAsync(download);
        _queue.Stop(download);
        await WaitUntilAsync(() => _ui.HasPending);
        _ui.RunPending();

        for (var i = 0; i < 3; i++) _queue.Retry(download);
        Assert.Equal(DownloadState.Queued, download.State);
        Assert.Equal(1, _executor.Starts(download));

        closed.SetResult();
        await _executor.WaitForStartAsync(download, 2);
        await DrainAsync();
        Assert.Equal(2, _executor.Starts(download));
        Assert.Equal(1, _executor.MostAtOnce(download));
    }

    [Fact]
    public async Task StoppingWithdrawsARetryThatIsWaitingForTheOldRun()
    {
        var closed = NewSignal();
        _executor.Run = async run =>
        {
            if (IsMarker(run.Task)) return;
            await WaitForCancellationAsync(run.Token);
            run.Updates.Enqueue(() => run.Task.State = DownloadState.Cancelled);
            await closed.Task;
        };
        var download = _queue.Enqueue(Request("closing"));
        await _executor.WaitForStartAsync(download);
        _queue.Stop(download);
        await WaitUntilAsync(() => _ui.HasPending);
        _ui.RunPending();
        _queue.Retry(download);

        _queue.Stop(download);
        Assert.Equal(DownloadState.Cancelled, download.State);
        closed.SetResult();
        await DrainAsync();

        Assert.Equal(1, _executor.Starts(download));
        _ui.RunPending();
        Assert.Equal(DownloadState.Cancelled, download.State);
    }

    [Fact]
    public async Task LateUpdatesFromAnEarlierRunCannotChangeANewerOne()
    {
        var finishSecond = NewSignal();
        _executor.Run = run =>
        {
            if (IsMarker(run.Task)) return Task.CompletedTask;
            return run.Attempt == 1 ? throw new InvalidOperationException("The first run failed") : finishSecond.Task;
        };
        var download = _queue.Enqueue(Request("late"));
        await WaitUntilAsync(() => _ui.HasPending && _queue.ActiveCount == 0);
        // The failure is not shown yet, so the download still looks queued and can be stopped.
        _queue.StopAll();
        _queue.Retry(download);
        await _executor.WaitForStartAsync(download, 2);

        _ui.RunPending();

        Assert.Equal(DownloadState.Queued, download.State);
        Assert.Equal("Queued", download.StatusText);
        Assert.Empty(download.ErrorMessage);
        finishSecond.SetResult();
        await DrainAsync();
        Assert.Equal(2, _executor.Starts(download));
    }

    [Fact]
    public async Task ARetryMadeAsTheFailureIsShownKeepsItsOwnStatus()
    {
        var finishSecond = NewSignal();
        _executor.Run = run => run.Attempt == 1 ? throw new InvalidOperationException("The first run failed") : finishSecond.Task;
        var download = _queue.Enqueue(Request("reentrant"));
        download.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(DownloadTask.State) && download.State is DownloadState.Failed) _queue.Retry(download);
        };
        await WaitUntilAsync(() => _ui.HasPending);

        _ui.RunPending();

        Assert.Equal(DownloadState.Queued, download.State);
        Assert.Equal("Queued", download.StatusText);
        Assert.Empty(download.ErrorMessage);
        await _executor.WaitForStartAsync(download, 2);
        finishSecond.SetResult();
    }

    [Fact]
    public async Task StopAllAndStartWhileUpdatesArePendingDoNotRunAnythingAgain()
    {
        _executor.Run = run => IsMarker(run.Task) ? Task.CompletedTask : throw new InvalidOperationException("Synthetic failure");
        var downloads = Enumerable.Range(0, 3).Select(index => _queue.Enqueue(Request($"fail{index}"))).ToArray();
        await DrainAsync();

        // Every download has failed, but the UI still shows them as queued.
        Assert.All(downloads, download => Assert.Equal(DownloadState.Queued, download.State));
        _queue.StartQueued();
        await DrainAsync();
        _queue.StopAll();
        _queue.StartQueued();
        await DrainAsync();

        Assert.All(downloads, download => Assert.Equal(1, _executor.Starts(download)));
        await _queue.StopAllAsync().WaitAsync(Timeout);
        Assert.Equal(0, _queue.UnfinishedCount);
    }

    [Fact]
    public async Task ConcurrencyIsLimitedWhileUpdatesArePending()
    {
        _settings.Current.MaximumSimultaneousDownloads = 2;
        var release = NewSignal();
        _executor.Run = async run =>
        {
            if (!IsMarker(run.Task)) await release.Task;
            throw new InvalidOperationException("Synthetic failure");
        };
        var downloads = Enumerable.Range(0, 6).Select(index => _queue.Enqueue(Request($"limited{index}"))).ToArray();
        await _executor.WaitForStartAsync(downloads[1]);

        release.SetResult();
        await DrainAsync();

        Assert.All(downloads, download => Assert.Equal(1, _executor.Starts(download)));
        Assert.Equal(2, _executor.MaximumConcurrent);
    }

    [Fact]
    public async Task ManuallyQueuedDownloadsStartOnceAndOnlyWhenAsked()
    {
        var download = _queue.Enqueue(Request("manual"), startImmediately: false);
        await DrainAsync();
        Assert.Equal(0, _executor.Starts(download));

        _queue.StartQueued();
        _queue.StartQueued();
        await DrainAsync();
        _queue.StartQueued();
        await DrainAsync();

        Assert.Equal(1, _executor.Starts(download));
    }

    [Fact]
    public async Task ARemovedDownloadCannotBeStartedAgain()
    {
        _executor.Run = run => IsMarker(run.Task) ? Task.CompletedTask : throw new InvalidOperationException("Synthetic failure");
        var download = _queue.Enqueue(Request("removed"));
        await DrainAsync();
        _ui.RunPending();

        _queue.Remove(download);
        _queue.Retry(download);
        _queue.StartQueued();
        await DrainAsync();

        Assert.Equal(1, _executor.Starts(download));
        Assert.Equal(DownloadState.Failed, download.State);
    }

    [Fact]
    public async Task AnInstallHoldStartsNothing()
    {
        _executor.Run = _ => throw new InvalidOperationException("Synthetic failure");
        var download = _queue.Enqueue(Request("held"));
        await WaitUntilAsync(() => _ui.HasPending && _queue.UnfinishedCount == 0);
        _ui.RunPending();
        Assert.True(_queue.TryHoldForInstall());

        _queue.Retry(download);
        _queue.RetryAllFailed();
        _queue.StartQueued();
        Assert.Throws<InvalidOperationException>(() => _queue.Enqueue(Request("late")));
        Assert.Equal(DownloadState.Failed, download.State);

        _queue.ReleaseHold();
        await DrainAsync();
        Assert.Equal(1, _executor.Starts(download));
    }

    [Fact]
    public async Task AClosedUiThreadDoesNotKeepTheQueueFromFinishing()
    {
        _executor.Run = run => IsMarker(run.Task) ? Task.CompletedTask : throw new InvalidOperationException("Synthetic failure");
        _ui.IsShutDown = true;

        var download = _queue.Enqueue(Request("closed"));
        await DrainAsync();

        Assert.Equal(1, _executor.Starts(download));
        Assert.Equal(0, _queue.UnfinishedCount);
    }

    [Fact]
    public async Task ClosingStopsWhatRunsAndStartsNothingElse()
    {
        var mayEnd = NewSignal();
        _executor.Run = async run =>
        {
            await WaitForCancellationAsync(run.Token);
            run.Updates.Enqueue(() => run.Task.State = DownloadState.Cancelled);
            await mayEnd.Task;
        };
        var running = _queue.Enqueue(Request("running"));
        var waiting = _queue.Enqueue(Request("waiting"));
        var manual = _queue.Enqueue(Request("manual"), startImmediately: false);
        await _executor.WaitForStartAsync(running);

        var closing = _queue.ShutDownAsync();
        await WaitUntilAsync(() => _ui.HasPending);
        _ui.RunPending();
        Assert.False(closing.IsCompleted);
        Assert.False(_executor.HasDiscardedAll);
        Assert.Throws<InvalidOperationException>(() => _queue.Enqueue(Request("late")));
        _queue.Retry(running);
        _queue.StartQueued();
        Assert.False(_queue.TryHoldForInstall());

        mayEnd.SetResult();
        Assert.Same(closing, _queue.ShutDownAsync());
        await closing.WaitAsync(Timeout);
        Assert.True(_executor.HasDiscardedAll);
        Assert.Equal(1, _executor.Starts(running));
        Assert.Equal(0, _executor.Starts(waiting) + _executor.Starts(manual));
        Assert.Equal(DownloadState.Cancelled, running.State);
    }

    [Fact]
    public async Task AProcessThatDoesNotEndCannotKeepTheAppOpen()
    {
        var never = NewSignal();
        _executor.Run = _ => never.Task;
        await using var queue = new DownloadQueueService(_executor, _settings, _ui) { ShutdownTimeout = TimeSpan.FromMilliseconds(50) };
        var stuck = queue.Enqueue(Request("stuck"));
        await _executor.WaitForStartAsync(stuck);

        await queue.ShutDownAsync().WaitAsync(Timeout);

        Assert.True(_executor.HasDiscardedAll);
        Assert.Equal(1, queue.ActiveCount);
        // Its files are deleted when it ends after all, and not before.
        Assert.Empty(_executor.Discarded);
        never.SetResult();
        await WaitUntilAsync(() => queue.ActiveCount == 0);
        Assert.Equal(new[] { stuck.Id }, _executor.Discarded);
    }

    /// <summary>The limit has to cover everything closing waits for, not only processes that were asked to end.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NothingADownloadDoesCanKeepTheAppOpen(bool whileCancelling)
    {
        using var release = new ManualResetEventSlim();
        _executor.Run = run =>
        {
            // Either the thread that starts downloads or the one that cancels them is stuck,
            // for example on a network folder that no longer answers.
            if (!whileCancelling) release.Wait();
            else run.Token.Register(release.Wait);
            return whileCancelling ? WaitForCancellationAsync(run.Token) : Task.CompletedTask;
        };
        await using var queue = new DownloadQueueService(_executor, _settings, _ui) { ShutdownTimeout = TimeSpan.FromMilliseconds(50) };
        var stuck = queue.Enqueue(Request("stuck"));
        var waiting = queue.Enqueue(Request("waiting"));
        try
        {
            await _executor.WaitForStartAsync(stuck);
            await queue.ShutDownAsync().WaitAsync(Timeout);
        }
        finally
        {
            release.Set();
        }

        await WaitUntilAsync(() => queue.ActiveCount == 0);
        Assert.Equal(0, _executor.Starts(waiting));
        await queue.DisposeAsync();
    }

    /// <summary>
    /// Bunkr runs one file at a time, so a second one could only wait. It must do that without a
    /// slot, or an album would keep every other download from starting.
    /// </summary>
    [Fact]
    public async Task BunkrDownloadsThatWaitLeaveTheSpareSlotToOthers()
    {
        _settings.Current.MaximumSimultaneousDownloads = 2;
        var release = NewSignal();
        var order = new ConcurrentQueue<DownloadTask>();
        _executor.Run = run =>
        {
            order.Enqueue(run.Task);
            return IsBunkr(run.Task) ? release.Task : Task.CompletedTask;
        };
        var album = Enumerable.Range(1, 4).Select(index => _queue.Enqueue(BunkrRequest(index), startImmediately: false)).ToArray();
        var ordinary = _queue.Enqueue(Request("ordinary"), startImmediately: false);

        _queue.StartQueued();
        await _executor.WaitForStartAsync(ordinary);
        await DrainAsync(leaveRunning: 1);

        Assert.Equal(1, _executor.Starts(album[0]));
        Assert.All(album[1..], waiting => Assert.Equal(0, _executor.Starts(waiting)));
        Assert.Equal(1, _queue.ActiveCount);

        release.SetResult();
        await WaitUntilAsync(() => _queue.UnfinishedCount == 0);
        Assert.Equal(1, _executor.MaximumConcurrentBunkr);
        Assert.Equal(album, order.Where(IsBunkr));
        Assert.Equal(2, _executor.MaximumConcurrent);
    }

    [Fact]
    public async Task WithOneSlotBothProvidersKeepTheOrderOfTheList()
    {
        var order = new ConcurrentQueue<DownloadTask>();
        _executor.Run = run =>
        {
            order.Enqueue(run.Task);
            return Task.CompletedTask;
        };
        DownloadTask[] downloads =
        [
            _queue.Enqueue(Request("a"), startImmediately: false), _queue.Enqueue(BunkrRequest(1), startImmediately: false),
            _queue.Enqueue(BunkrRequest(2), startImmediately: false), _queue.Enqueue(Request("b"), startImmediately: false),
            _queue.Enqueue(BunkrRequest(3), startImmediately: false),
        ];

        _queue.StartQueued();
        await WaitUntilAsync(() => _queue.UnfinishedCount == 0);

        Assert.Equal(downloads, order);
        Assert.Equal(1, _executor.MaximumConcurrent);
    }

    [Fact]
    public async Task AStoppedOrRemovedBunkrDownloadIsSkippedAndTheNextOneStarts()
    {
        _settings.Current.MaximumSimultaneousDownloads = 2;
        _executor.Run = run => run.Task.Url == BunkrRequest(1).Url ? WaitForCancellationAsync(run.Token) : Task.CompletedTask;
        var album = Enumerable.Range(1, 4).Select(index => _queue.Enqueue(BunkrRequest(index))).ToArray();
        await _executor.WaitForStartAsync(album[0]);

        _queue.Stop(album[1]);
        _queue.Remove(album[2]);
        _queue.Stop(album[0]);
        await _executor.WaitForStartAsync(album[3]);
        await DrainAsync();

        Assert.Equal(0, _executor.Starts(album[1]) + _executor.Starts(album[2]));
        _queue.Retry(album[1]);
        await _executor.WaitForStartAsync(album[1]);
        Assert.Equal(1, _executor.MaximumConcurrentBunkr);
    }

    [Fact]
    public async Task ARetriedBunkrDownloadWaitsForItsOldProcessWhileOthersStart()
    {
        _settings.Current.MaximumSimultaneousDownloads = 2;
        var mayEnd = NewSignal();
        _executor.Run = async run =>
        {
            if (!IsBunkr(run.Task) || run.Attempt > 1) return;
            await WaitForCancellationAsync(run.Token);
            run.Updates.Enqueue(() => run.Task.State = DownloadState.Cancelled);
            await mayEnd.Task;
        };
        var download = _queue.Enqueue(BunkrRequest(1));
        await _executor.WaitForStartAsync(download);
        _queue.Stop(download);
        await WaitUntilAsync(() => _ui.HasPending);
        _ui.RunPending();

        _queue.Retry(download);
        await _executor.WaitForStartAsync(_queue.Enqueue(Request("ordinary")));
        Assert.Equal(1, _executor.Starts(download));

        mayEnd.SetResult();
        await _executor.WaitForStartAsync(download, 2);
        Assert.Equal(1, _executor.MaximumConcurrentBunkr);
    }

    [Fact]
    public async Task ClosingStartsNoneOfTheBunkrDownloadsThatWait()
    {
        _settings.Current.MaximumSimultaneousDownloads = 2;
        _executor.Run = run => WaitForCancellationAsync(run.Token);
        var album = Enumerable.Range(1, 3).Select(index => _queue.Enqueue(BunkrRequest(index))).ToArray();
        await _executor.WaitForStartAsync(album[0]);

        await _queue.ShutDownAsync().WaitAsync(Timeout);

        Assert.All(album[1..], waiting => Assert.Equal(0, _executor.Starts(waiting)));
        Assert.Equal(0, _queue.ActiveCount);
    }

    public ValueTask DisposeAsync() => _queue.DisposeAsync();

    /// <summary>
    /// Returns when everything scheduled so far has been handled. The queue starts downloads
    /// in order, so a second marker can only run after anything the queue scheduled before
    /// the first one got its slot. This proves that nothing else runs without waiting a
    /// fixed time for it.
    /// </summary>
    /// <param name="leaveRunning">How many downloads the test itself keeps running, each in its own slot.</param>
    private async Task DrainAsync(int leaveRunning = 0)
    {
        for (var index = 0; index < 2; index++)
        {
            foreach (var marker in Enumerable.Range(0, _settings.Current.MaximumSimultaneousDownloads).Select(_ => _queue.Enqueue(Request(MarkerName))).ToArray())
                await _executor.WaitForStartAsync(marker);
        }
        await WaitUntilAsync(() => _queue.ActiveCount == leaveRunning);
    }

    private const string MarkerName = "marker";
    private static bool IsBunkr(DownloadTask task) => task.Request.Provider is DownloadProvider.Bunkr;
    private static DownloadRequest BunkrRequest(int number) => BunkrFixtures.BunkrRequest("C:\\Media") with { Url = $"https://bunkr.si/f/fakeslug{number:D5}" };
    private static bool IsMarker(DownloadTask task) => task.Url.EndsWith(MarkerName, StringComparison.Ordinal);
    private static DownloadRequest Request(string name) => new() { Url = $"https://example.test/{name}", OutputDirectory = "C:\\Media" };
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        try { await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken); }
        catch (OperationCanceledException) { }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    /// <summary>Holds every UI update until the test runs it, like a busy UI thread.</summary>
    private sealed class ManualUiDispatcher : IUiDispatcher
    {
        private readonly ConcurrentQueue<Action> _pending = new();
        public bool HasPending => !_pending.IsEmpty;
        public bool IsShutDown { get; set; }

        public void Enqueue(Action action)
        {
            if (IsShutDown) throw new UiDispatcherShutdownException();
            _pending.Enqueue(action);
        }

        public void RunPending()
        {
            while (_pending.TryDequeue(out var action)) action();
        }
    }

    /// <summary>What a scripted run can use. Like the real service, it changes the task only through <paramref name="Updates"/>.</summary>
    private sealed record RunContext(DownloadTask Task, int Attempt, IUiDispatcher Updates, CancellationToken Token);

    private sealed class ScriptedExecutor : IDownloadExecutor
    {
        private readonly object _sync = new();
        private readonly Dictionary<Guid, (int Starts, int Running, int MostAtOnce)> _runs = [];
        private int _running;
        private int _runningBunkr;

        public int MaximumConcurrentBunkr { get; private set; }
        public Func<RunContext, Task> Run { get; set; } = _ => Task.CompletedTask;
        public int MaximumConcurrent { get; private set; }
        public bool HasDiscardedAll { get; private set; }
        public int Starts(DownloadTask task) { lock (_sync) return _runs.GetValueOrDefault(task.Id).Starts; }
        public int MostAtOnce(DownloadTask task) { lock (_sync) return _runs.GetValueOrDefault(task.Id).MostAtOnce; }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task ExecuteAsync(DownloadTask task, IUiDispatcher updates, CancellationToken cancellationToken)
        {
            int attempt;
            lock (_sync)
            {
                var run = _runs.GetValueOrDefault(task.Id);
                attempt = run.Starts + 1;
                _runs[task.Id] = (attempt, run.Running + 1, Math.Max(run.MostAtOnce, run.Running + 1));
                MaximumConcurrent = Math.Max(MaximumConcurrent, ++_running);
                if (IsBunkr(task)) MaximumConcurrentBunkr = Math.Max(MaximumConcurrentBunkr, ++_runningBunkr);
            }
            try
            {
                await Run(new RunContext(task, attempt, updates, cancellationToken));
            }
            finally
            {
                lock (_sync)
                {
                    _running--;
                    if (IsBunkr(task)) _runningBunkr--;
                    _runs[task.Id] = _runs[task.Id] with { Running = _runs[task.Id].Running - 1 };
                }
            }
        }

        public ConcurrentQueue<Guid> Discarded { get; } = new();

        public Task DiscardAsync(DownloadTask task)
        {
            Discarded.Enqueue(task.Id);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> DiscardAllAsync()
        {
            HasDiscardedAll = true;
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task WaitForStartAsync(DownloadTask task, int count = 1) => WaitUntilAsync(() => Starts(task) >= count);
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new() { MaximumSimultaneousDownloads = 1 };
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
