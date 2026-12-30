using System.Collections.ObjectModel;
using System.ComponentModel;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

/// <summary>What the list, the sidebar and the scheduler do with many downloads or a hidden window.</summary>
public sealed class QueuePerformanceTests
{
    private const string Folder = "C:\\Media";
    private readonly ManualUi _ui = new();
    private readonly WindowVisibility _window = new();
    private readonly StubSettings _settings = new();
    private readonly ScriptedExecutor _executor = new();

    [Fact]
    public async Task CountsAndRowsStayExactThroughRandomChanges()
    {
        await using var queue = new DownloadQueueService(_executor, _settings, _ui);
        var viewModel = new MainViewModel(queue, _settings, _ui);
        var random = new Random(82);
        var states = Enum.GetValues<DownloadState>();
        for (var step = 0; step < 3000; step++)
        {
            var downloads = queue.Downloads;
            switch (random.Next(10))
            {
                case < 3 or _ when downloads.Count == 0:
                    queue.Enqueue(Request($"https://example.test/{step}"), startImmediately: false);
                    break;
                case < 8:
                    downloads[random.Next(downloads.Count)].State = states[random.Next(states.Length)];
                    break;
                case 8:
                    queue.Remove(downloads[random.Next(downloads.Count)]);
                    break;
                default:
                    if (random.Next(20) == 0) queue.ClearCompleted();
                    if (random.Next(20) == 0) queue.ClearFailed();
                    viewModel.SelectedFilter = (DownloadFilter)random.Next(5);
                    break;
            }

            // Without running the pending announcement: only that waits, never the counts.
            AssertExact(viewModel, queue);
            if (step % 7 == 0) _ui.RunPending();
        }
    }

    [Fact]
    public async Task ALargeAlbumIsAnnouncedOnceAndEveryFileIsCounted()
    {
        const int Files = 5000;
        await using var queue = new DownloadQueueService(_executor, _settings, _ui);
        var viewModel = new MainViewModel(queue, _settings, _ui);
        var album = queue.Enqueue(DownloadRequest.ForBunkrAlbum(BunkrFixtures.Album.Page, Folder), startImmediately: false);
        _ui.RunPending();
        var announced = Record(viewModel);

        for (var index = 0; index < Files; index++) queue.Enqueue(Request($"https://example.test/{index}"), startImmediately: false);
        queue.Remove(album);

        AssertExact(viewModel, queue);
        Assert.Empty(announced);
        _ui.RunPending();
        Assert.Equal([nameof(MainViewModel.AllCount), nameof(MainViewModel.QueuedCount)], announced);
        Assert.Equal(Files, viewModel.QueuedCount);
        // Later changes are announced again.
        queue.Downloads[0].State = DownloadState.Failed;
        _ui.RunPending();
        Assert.Contains(nameof(MainViewModel.FailedCount), announced);
        Assert.Equal(1, viewModel.FailedCount);
    }

    /// <summary>The tray follows AllCount, also for a change that leaves every number as it was.</summary>
    [Fact]
    public async Task EveryStateChangeIsAnnouncedToTheTray()
    {
        await using var queue = new DownloadQueueService(_executor, _settings, _ui);
        var viewModel = new MainViewModel(queue, _settings, _ui);
        var task = queue.Enqueue(Request("https://example.test/1"), startImmediately: false);
        task.State = DownloadState.Paused;
        _ui.RunPending();
        var announced = Record(viewModel);

        task.State = DownloadState.Cancelled;
        _ui.RunPending();

        Assert.Equal([nameof(MainViewModel.AllCount)], announced);
    }

    [Fact]
    public async Task StartQueueFollowsTheQueuedCount()
    {
        await using var queue = new DownloadQueueService(_executor, _settings, _ui);
        var viewModel = new MainViewModel(queue, _settings, _ui);
        var changes = new List<bool>();
        viewModel.StartQueueCommand.CanExecuteChanged += (_, _) => changes.Add(viewModel.StartQueueCommand.CanExecute(null));

        var task = queue.Enqueue(Request("https://example.test/1"), startImmediately: false);
        _ui.RunPending();
        queue.Remove(task);
        _ui.RunPending();

        Assert.Equal([true, false], changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHiddenWindowGetsNoProgressButTheEndAtOnce(bool fails)
    {
        var step = NewSignal();
        var end = NewSignal();
        _executor.Run = async (task, updates, _) =>
        {
            updates.Enqueue(() => task.State = DownloadState.Downloading);
            for (var percent = 1; percent <= 50; percent++) Report(task, updates, percent);
            step.SetResult();
            await end.Task;
            if (fails) throw new InvalidOperationException("Synthetic failure");
            updates.Enqueue(() => { task.ProgressPercent = 100; task.State = DownloadState.Completed; });
        };
        await using var queue = new DownloadQueueService(_executor, _settings, _ui, _window);
        _window.Set(false);
        var task = queue.Enqueue(Request("https://example.test/1"));
        await step.Task;
        var changes = 0;
        task.PropertyChanged += (_, args) => { if (args.PropertyName is nameof(DownloadTask.ProgressPercent)) changes++; };

        _ui.RunPending();
        Assert.Equal(DownloadState.Downloading, task.State);
        Assert.Equal((0, 0), (task.ProgressPercent, changes));

        end.SetResult();
        await UntilAsync(() => queue.ActiveCount == 0);
        _ui.RunPending();
        Assert.Equal(fails ? DownloadState.Failed : DownloadState.Completed, task.State);

        // What was kept must not come back after the end.
        _window.Set(true);
        _ui.RunPending();
        Assert.Equal(fails ? DownloadState.Failed : DownloadState.Completed, task.State);
        Assert.Equal(fails ? 50 : 100, task.ProgressPercent);
    }

    [Fact]
    public async Task ShowingTheWindowShowsTheLatestProgressAndGoesOn()
    {
        var step = NewSignal();
        IUiDispatcher? run = null;
        _executor.Run = async (task, updates, token) =>
        {
            run = updates;
            for (var percent = 1; percent <= 40; percent++) Report(task, updates, percent);
            step.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        await using var queue = new DownloadQueueService(_executor, _settings, _ui, _window);
        _window.Set(false);
        var task = queue.Enqueue(Request("https://example.test/1"));
        await step.Task;
        Assert.False(_ui.HasPending);

        _window.Set(true);
        Assert.Equal(1, _ui.RunPending());
        Assert.Equal(40, task.ProgressPercent);

        // While the UI thread is busy, only the latest one is shown.
        Report(task, run!, 41);
        Report(task, run!, 42);
        Assert.Equal(1, _ui.RunPending());
        Assert.Equal(42, task.ProgressPercent);
        Report(task, run!, 43);
        _ui.RunPending();
        Assert.Equal(43, task.ProgressPercent);
    }

    [Fact]
    public async Task ProgressStaysInOrderWithOtherUpdatesAndIsDroppedByARetry()
    {
        var step = NewSignal();
        var order = new List<string>();
        _executor.Run = async (task, updates, token) =>
        {
            if (task.ErrorMessage.Length == 0 && order.Count == 0 && !step.Task.IsCompleted)
            {
                updates.EnqueueProgress(() => order.Add("first"));
                updates.Enqueue(() => order.Add("merging"));
                updates.EnqueueProgress(() => order.Add("second"));
                step.SetResult();
            }
            await Task.Delay(Timeout.Infinite, token);
        };
        await using var queue = new DownloadQueueService(_executor, _settings, _ui, _window);
        var task = queue.Enqueue(Request("https://example.test/1"));
        await step.Task;
        _ui.RunPending();
        Assert.Equal(["first", "merging", "second"], order);

        queue.Stop(task);
        await UntilAsync(() => queue.ActiveCount == 0);
        _ui.RunPending();
        Assert.Equal(DownloadState.Cancelled, task.State);
    }

    [Fact]
    public async Task HiddenYtDlpProgressLosesNoValueThatALaterLineLeavesOut()
    {
        var tool = Path.GetTempFileName();
        try
        {
            // The last line knows only the speed. Lines within 100 ms of each other are skipped.
            var runner = new LineRunner(["rays-progress:25.0%|1MiB/s|00:10|1|4|||NA|NA", "rays-progress:NA|2MiB/s|NA|2|NA|||NA|NA"]);
            var service = new YtDlpService(runner, new YtDlpArgumentBuilder(), new ProgressParserService(), new StubLocator(tool), new IdleMaintenance(), _settings, _ui);
            await using var queue = new DownloadQueueService(service, _settings, _ui, _window);
            _window.Set(false);
            var task = queue.Enqueue(Request("https://example.test/1"));
            await runner.Printed.Task;

            _ui.RunPending();
            Assert.Equal((DownloadState.Preparing, 0), (task.State, task.ProgressPercent));
            _window.Set(true);
            _ui.RunPending();

            Assert.Equal((DownloadState.Downloading, 25, "2MiB/s", "00:10"), (task.State, task.ProgressPercent, task.DownloadSpeed, task.Eta));
            runner.End.SetResult();
            await UntilAsync(() => queue.ActiveCount == 0);
            _ui.RunPending();
            Assert.Equal(DownloadState.Completed, task.State);
        }
        finally
        {
            File.Delete(tool);
        }
    }

    [Fact]
    public async Task ABusySiteLetsOthersGoFirstButNeverLeavesASlotEmpty()
    {
        _settings.Current.MaximumSimultaneousDownloads = 4;
        var ends = new Dictionary<DownloadTask, TaskCompletionSource>();
        var started = new List<DownloadTask>();
        _executor.Run = (task, _, _) =>
        {
            var end = NewSignal();
            lock (started) { started.Add(task); ends[task] = end; }
            return end.Task;
        };
        await using var queue = new DownloadQueueService(_executor, _settings, _ui);
        var a = Enumerable.Range(0, 6).Select(index => queue.Enqueue(Request($"https://www.site-a.test/{index}"), startImmediately: false)).ToArray();
        var b = queue.Enqueue(Request("https://site-b.test/1"), startImmediately: false);

        queue.StartQueued();
        await UntilAsync(() => Started() == 4);

        // Two of A, then B, and then A again, because nothing else needs the last slot.
        Assert.Equal([a[0], a[1], b, a[2]], started);
        ends[b].SetResult();
        await UntilAsync(() => Started() == 5);
        Assert.Equal(a[3], started[^1]);
        Assert.Equal(4, queue.ActiveCount);
        while (Started() < 7) { lock (started) foreach (var end in ends.Values) end.TrySetResult(); await Task.Delay(5); }
        lock (started) foreach (var end in ends.Values) end.TrySetResult();
        Assert.Equal(a, started.Where(task => task != b));
        int Started() { lock (started) return started.Count; }
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=1", "youtube.com")]
    [InlineData("https://m.youtube.com/watch?v=1", "youtube.com")]
    [InlineData("https://youtu.be/1", "youtube.com")]
    [InlineData("https://a.example.co.uk/1", "example.co.uk")]
    [InlineData("https://EXAMPLE.test:8443/1", "example.test")]
    [InlineData("http://192.168.1.20/1", "192.168.1.20")]
    [InlineData("http://localhost/1", "localhost")]
    [InlineData("not a link", "")]
    public void LinksOfOneSiteShareAKey(string url, string key) => Assert.Equal(key, MediaSite.KeyOf(url));

    private static void AssertExact(MainViewModel viewModel, IDownloadQueueService queue)
    {
        static bool Running(DownloadTask task) => task.State is DownloadState.Preparing or DownloadState.Analyzing or DownloadState.Downloading or DownloadState.Processing;
        var all = queue.Downloads;
        Assert.Equal(
            (all.Count, all.Count(Running), all.Count(task => task.State is DownloadState.Queued), all.Count(task => task.State is DownloadState.Completed), all.Count(task => task.State is DownloadState.Failed)),
            (viewModel.AllCount, viewModel.RunningCount, viewModel.QueuedCount, viewModel.CompletedCount, viewModel.FailedCount));
        var expected = all.Where(task => viewModel.SelectedFilter switch
        {
            DownloadFilter.Running => Running(task),
            DownloadFilter.Queued => task.State is DownloadState.Queued,
            DownloadFilter.Completed => task.State is DownloadState.Completed,
            DownloadFilter.Failed => task.State is DownloadState.Failed,
            _ => true,
        }).ToHashSet();
        Assert.Equal(expected.Count, viewModel.VisibleDownloads.Count);
        Assert.True(expected.SetEquals(viewModel.VisibleDownloads));
        for (var index = 1; index < viewModel.VisibleDownloads.Count; index++)
            Assert.True(viewModel.VisibleDownloads[index - 1].CreatedAt >= viewModel.VisibleDownloads[index].CreatedAt);
    }

    private static List<string?> Record(INotifyPropertyChanged source)
    {
        var names = new List<string?>();
        source.PropertyChanged += (_, args) => names.Add(args.PropertyName);
        return names;
    }

    private static void Report(DownloadTask task, IUiDispatcher updates, int percent) => updates.EnqueueProgress(() =>
    {
        task.ProgressPercent = percent;
        task.State = DownloadState.Downloading;
    });

    private static DownloadRequest Request(string url) => new() { Url = url, OutputDirectory = Folder };
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private sealed class ManualUi : IUiDispatcher
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _pending = new();
        public bool HasPending => !_pending.IsEmpty;
        public void Enqueue(Action action) => _pending.Enqueue(action);

        public int RunPending()
        {
            var count = 0;
            for (; _pending.TryDequeue(out var action); count++) action();
            return count;
        }
    }

    private sealed class ScriptedExecutor : IDownloadExecutor
    {
        public Func<DownloadTask, IUiDispatcher, CancellationToken, Task> Run { get; set; } = (_, _, _) => Task.CompletedTask;
        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(DownloadTask task, IUiDispatcher updates, CancellationToken cancellationToken) => Run(task, updates, cancellationToken);
    }

    private sealed class LineRunner(string[] lines) : ProcessManagement.IProcessRunnerService
    {
        public TaskCompletionSource Printed { get; } = NewSignal();
        public TaskCompletionSource End { get; } = NewSignal();

        public async Task<ProcessManagement.ProcessRunResult> RunAsync(ProcessManagement.ProcessRequest request, Func<ProcessManagement.ProcessOutputLine, ValueTask> onOutput, Action<int>? onStarted = null, CancellationToken cancellationToken = default)
        {
            foreach (var line in lines)
            {
                await onOutput(new(line, false, DateTimeOffset.Now));
                await Task.Delay(150, cancellationToken);
            }
            Printed.SetResult();
            await End.Task.WaitAsync(cancellationToken);
            return new(0, false);
        }
    }

    private sealed class StubLocator(string tool) : IToolLocatorService
    {
        public ToolPaths Locate(AppSettings settings) => new(tool, tool, tool);
    }

    private sealed class IdleMaintenance : IToolMaintenanceService
    {
        public ToolHealthSnapshot? LastSnapshot => null;
        public string LastMessage => string.Empty;
        public Task<ToolHealthSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<YtDlpMaintenanceResult> CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel channel, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WaitForIdleAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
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
