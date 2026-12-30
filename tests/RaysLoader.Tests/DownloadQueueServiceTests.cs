using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.Tests;

public sealed class DownloadQueueServiceTests
{
    [Fact]
    public async Task EnforcesConfiguredConcurrencyAndPreventsDuplicateStarts()
    {
        var executor = new BlockingExecutor();
        var settings = new StubSettingsService(2);
        await using var queue = new DownloadQueueService(executor, settings, new ImmediateUiDispatcher());
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media" };

        var first = queue.Enqueue(request with { Url = "https://example.test/1" });
        queue.Enqueue(request with { Url = "https://example.test/2" });
        queue.Enqueue(request with { Url = "https://example.test/3" });
        await executor.WaitForStartsAsync(2);

        Assert.Equal(2, executor.MaximumConcurrent);
        Assert.Equal(1, executor.StartCounts[first.Id]);
        executor.ReleaseAll();
        await executor.WaitForStartsAsync(3);
    }

    [Fact]
    public async Task RetriesFailedTask()
    {
        var executor = new FailOnceExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var task = queue.Enqueue(new DownloadRequest { Url = "https://example.test/fail", OutputDirectory = "C:\\Media" });
        await WaitUntilAsync(() => task.State is DownloadState.Failed);

        queue.Retry(task);
        await WaitUntilAsync(() => task.State is DownloadState.Completed);

        Assert.Equal(2, executor.Attempts);
    }

    [Fact]
    public async Task DeferredDownloadsWaitUntilQueueIsStarted()
    {
        var executor = new BlockingExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(2), new ImmediateUiDispatcher());
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media" };
        var first = queue.Enqueue(request with { Url = "https://example.test/1" }, startImmediately: false);
        var second = queue.Enqueue(request with { Url = "https://example.test/2" }, startImmediately: false);

        await Task.Delay(100);
        Assert.Equal(DownloadState.Queued, first.State);
        Assert.Equal(DownloadState.Queued, second.State);
        Assert.Empty(executor.StartCounts);

        queue.StartQueued();
        await executor.WaitForStartsAsync(2);
        Assert.Equal(1, executor.StartCounts[first.Id]);
        Assert.Equal(1, executor.StartCounts[second.Id]);
        executor.ReleaseAll();
    }

    [Fact]
    public async Task StoppingTaskThatIsWaitingForSlotDoesNotStartIt()
    {
        var executor = new BlockingExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media" };
        var first = queue.Enqueue(request with { Url = "https://example.test/1" });
        var second = queue.Enqueue(request with { Url = "https://example.test/2" });
        await executor.WaitForStartsAsync(1);
        await Task.Delay(150); // Let the dispatcher take the second task and wait for the slot.

        queue.Stop(second);
        executor.ReleaseAll();
        await WaitUntilAsync(() => first.State is DownloadState.Completed);
        await Task.Delay(150);

        Assert.Equal(DownloadState.Cancelled, second.State);
        Assert.False(executor.StartCounts.ContainsKey(second.Id));
    }

    [Fact]
    public async Task StopAllDoesNotStartTaskThatWasWaitingForSlot()
    {
        var executor = new BlockingExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media" };
        var first = queue.Enqueue(request with { Url = "https://example.test/1" });
        var second = queue.Enqueue(request with { Url = "https://example.test/2" });
        var third = queue.Enqueue(request with { Url = "https://example.test/3" });
        await executor.WaitForStartsAsync(1);
        await Task.Delay(150);

        queue.StopAll();
        await WaitUntilAsync(() => first.State is DownloadState.Cancelled);
        await Task.Delay(200);

        Assert.Single(executor.StartCounts);
        Assert.Equal(DownloadState.Cancelled, second.State);
        Assert.Equal(DownloadState.Cancelled, third.State);
    }

    [Fact]
    public async Task RaisingConcurrencySettingStartsWaitingDownloadsWithoutRestart()
    {
        var executor = new BlockingExecutor();
        var settings = new StubSettingsService(1);
        await using var queue = new DownloadQueueService(executor, settings, new ImmediateUiDispatcher());
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media" };
        queue.Enqueue(request with { Url = "https://example.test/1" });
        queue.Enqueue(request with { Url = "https://example.test/2" });
        queue.Enqueue(request with { Url = "https://example.test/3" });
        await executor.WaitForStartsAsync(1);

        settings.Current.MaximumSimultaneousDownloads = 3;
        await executor.WaitForStartsAsync(3);

        Assert.Equal(3, queue.ConcurrencyLimit);
        Assert.Equal(3, executor.MaximumConcurrent);
        executor.ReleaseAll();
    }

    [Fact]
    public async Task ConcurrencyFollowsReplacedSettingsAfterReset()
    {
        var directory = Path.Combine(Path.GetTempPath(), "RaysLoaderTests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(directory, importLegacySettings: false);
            await settings.LoadAsync();
            await using var queue = new DownloadQueueService(new BlockingExecutor(), settings, new ImmediateUiDispatcher());

            settings.Current.MaximumSimultaneousDownloads = 5;
            Assert.Equal(5, queue.ConcurrencyLimit);

            await settings.ResetAsync();
            Assert.Equal(2, queue.ConcurrencyLimit);

            settings.Current.MaximumSimultaneousDownloads = 4;
            Assert.Equal(4, queue.ConcurrencyLimit);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LeavingTheQueueDiscardsFilesKeptForRetry()
    {
        var executor = new BlockingExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var running = queue.Enqueue(Request("running"));
        var stopped = queue.Enqueue(Request("stopped"), startImmediately: false);
        await executor.WaitForStartsAsync(1);
        queue.Stop(stopped);

        queue.ClearCompleted();
        Assert.Equal(new[] { stopped.Id }, executor.Discarded);

        // A running download still owns its files, so they are discarded only after it ends.
        executor.HoldCancellation = true;
        queue.Remove(running);
        await executor.CancellationRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { stopped.Id }, executor.Discarded);
        executor.FinishCancellation.TrySetResult();
        await WaitUntilAsync(() => executor.Discarded.Count == 2);
        Assert.Equal(new[] { stopped.Id, running.Id }, executor.Discarded);
    }

    [Fact]
    public async Task RetryBeforeTheFailedRunHasClosedStillRuns()
    {
        var executor = new FailOnceExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var task = queue.Enqueue(Request("fail"), startImmediately: false);
        task.PropertyChanged += (_, args) =>
        {
            // Raised inside the failing run, before the queue has finished with it.
            if (args.PropertyName is nameof(DownloadTask.State) && task.State is DownloadState.Failed) queue.Retry(task);
        };

        queue.StartQueued();

        await WaitUntilAsync(() => task.State is DownloadState.Completed);
        Assert.Equal(2, executor.Attempts);
    }

    /// <summary>From the independent review: a failure the UI has not shown yet must not start the download again.</summary>
    [Fact]
    public async Task AuditNoImplicitRetry()
    {
        var ui = new DelayedUi();
        var executor = new FailOnceExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), ui);
        var task = queue.Enqueue(Request("fail"));
        await WaitUntilAsync(() => !ui.Pending.IsEmpty);

        // With one slot, downloads run in the order they were scheduled. The first of these can
        // only start once the failed run has closed, and the second only after anything that
        // closing it scheduled, so an implicit retry would have run by then.
        for (var index = 0; index < 2; index++)
        {
            var next = queue.Enqueue(Request($"next{index}"));
            await WaitUntilAsync(() => executor.AttemptsFor(next) == 1);
        }

        Assert.Equal(DownloadState.Queued, task.State);
        Assert.Equal(1, executor.AttemptsFor(task));
    }

    [Fact]
    public async Task RetryingDoesNotDiscardFilesKeptForIt()
    {
        var executor = new FailOnceExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var task = queue.Enqueue(Request("fail"));
        await WaitUntilAsync(() => task.State is DownloadState.Failed);

        queue.Retry(task);
        await WaitUntilAsync(() => task.State is DownloadState.Completed);

        Assert.Equal(0, executor.Discards);
    }

    [Theory]
    [InlineData(DownloadState.Queued, 1)]
    [InlineData(DownloadState.Preparing, 1)]
    [InlineData(DownloadState.Analyzing, 1)]
    [InlineData(DownloadState.Downloading, 1)]
    [InlineData(DownloadState.Processing, 1)]
    [InlineData(DownloadState.Paused, 1)]
    [InlineData(DownloadState.Completed, 0)]
    [InlineData(DownloadState.Failed, 0)]
    [InlineData(DownloadState.Cancelled, 0)]
    public async Task UnfinishedWorkIsCountedByState(DownloadState state, int expected)
    {
        await using var queue = new DownloadQueueService(new BlockingExecutor(), new StubSettingsService(1), new ImmediateUiDispatcher());
        queue.Enqueue(Request("one"), startImmediately: false).State = state;

        Assert.Equal(expected, queue.UnfinishedCount);
        Assert.Equal(expected == 0, queue.TryHoldForInstall());
    }

    [Fact]
    public async Task StopAllAsyncWaitsUntilTheProcessesHaveEnded()
    {
        var executor = new BlockingExecutor { HoldCancellation = true };
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var running = queue.Enqueue(Request("running"));
        var waiting = queue.Enqueue(Request("waiting"));
        await executor.WaitForStartsAsync(1);

        var stopping = queue.StopAllAsync();
        await executor.CancellationRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(stopping.IsCompleted);
        Assert.False(queue.TryHoldForInstall());
        executor.FinishCancellation.TrySetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DownloadState.Cancelled, running.State);
        Assert.Equal(DownloadState.Cancelled, waiting.State);
        Assert.Single(executor.StartCounts);
        Assert.True(queue.TryHoldForInstall());
    }

    [Fact]
    public async Task ARemovedDownloadCountsUntilItsProcessEnds()
    {
        var executor = new BlockingExecutor { HoldCancellation = true };
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var running = queue.Enqueue(Request("running"));
        await executor.WaitForStartsAsync(1);

        queue.Remove(running);

        Assert.Empty(queue.Downloads);
        Assert.Equal(1, queue.UnfinishedCount);
        executor.FinishCancellation.TrySetResult();
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
    }

    [Fact]
    public async Task AHeldQueueRefusesNewWorkUntilReleased()
    {
        var executor = new FailOnceExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        var failed = queue.Enqueue(Request("fail"));
        await WaitUntilAsync(() => queue.UnfinishedCount == 0);
        Assert.True(queue.TryHoldForInstall());

        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(Request("late")));
        queue.Retry(failed);
        Assert.Single(queue.Downloads);
        Assert.Equal(DownloadState.Failed, failed.State);

        queue.ReleaseHold();
        queue.Retry(failed);
        await WaitUntilAsync(() => failed.State is DownloadState.Completed);
    }

    [Fact]
    public async Task ActivityIsSignalledWhenADownloadEnds()
    {
        var executor = new BlockingExecutor();
        await using var queue = new DownloadQueueService(executor, new StubSettingsService(1), new ImmediateUiDispatcher());
        queue.Enqueue(Request("running"));
        await executor.WaitForStartsAsync(1);

        executor.ReleaseAll();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var activity = queue.NextActivity;
            if (queue.UnfinishedCount == 0) break;
            await activity.WaitAsync(timeout.Token);
        }
    }

    private static DownloadRequest Request(string name) => new() { Url = $"https://example.test/{name}", OutputDirectory = "C:\\Media" };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class BlockingExecutor : IDownloadExecutor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _started;
        public int MaximumConcurrent { get; private set; }
        public Dictionary<Guid, int> StartCounts { get; } = [];
        public List<Guid> Discarded { get; } = [];

        /// <summary>Keeps a cancelled download running until <see cref="FinishCancellation"/>, like a process that is closing.</summary>
        public bool HoldCancellation { get; set; }
        public TaskCompletionSource CancellationRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishCancellation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken)
        {
            lock (StartCounts)
            {
                StartCounts[task.Id] = StartCounts.GetValueOrDefault(task.Id) + 1;
                _started++;
                _active++;
                MaximumConcurrent = Math.Max(MaximumConcurrent, _active);
            }

            try
            {
                await _release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (HoldCancellation)
            {
                CancellationRequested.TrySetResult();
                await FinishCancellation.Task;
                throw;
            }
            task.State = DownloadState.Completed;
            lock (StartCounts) _active--;
        }

        public Task DiscardAsync(DownloadTask task)
        {
            Discarded.Add(task.Id);
            return Task.CompletedTask;
        }

        public async Task WaitForStartsAsync(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Volatile.Read(ref _started) < count) await Task.Delay(10, timeout.Token);
        }

        public void ReleaseAll() => _release.TrySetResult();
    }

    private sealed class FailOnceExecutor : IDownloadExecutor
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _attempts = new();
        public int Attempts { get; private set; }
        public int AttemptsFor(DownloadTask task) => _attempts.GetValueOrDefault(task.Id);
        public int Discards { get; private set; }
        public Task DiscardAsync(DownloadTask task)
        {
            Discards++;
            return Task.CompletedTask;
        }
        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken)
        {
            Attempts++;
            _attempts.AddOrUpdate(task.Id, 1, (_, attempts) => attempts + 1);
            if (Attempts == 1) throw new InvalidOperationException("Synthetic failure");
            task.State = DownloadState.Completed;
            return Task.CompletedTask;
        }
    }

    private sealed class StubSettingsService(int concurrency) : ISettingsService
    {
        public RaysLoader.Settings.AppSettings Current { get; } = new() { MaximumSimultaneousDownloads = concurrency };
        public string SettingsDirectory => Path.GetTempPath();
        public Task<RaysLoader.Settings.AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(RaysLoader.Settings.AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DelayedUi : IUiDispatcher
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<Action> Pending = new();
        public void Enqueue(Action a) => Pending.Enqueue(a);
    }
}
