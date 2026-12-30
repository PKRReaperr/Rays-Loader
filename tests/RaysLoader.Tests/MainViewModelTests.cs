using System.Collections.ObjectModel;
using System.Collections.Specialized;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

public sealed class MainViewModelTests
{
    [Fact]
    public void StateChangeMovesOnlyTheAffectedRow()
    {
        var queue = new FakeQueue();
        var older = queue.Add("https://example.test/older");
        var newer = queue.Add("https://example.test/newer");
        var viewModel = new MainViewModel(queue, new StubSettingsService()) { SelectedFilter = DownloadFilter.Queued };
        var changes = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)viewModel.VisibleDownloads).CollectionChanged += (_, args) => changes.Add(args.Action);

        older.State = DownloadState.Downloading;

        Assert.Equal(new[] { newer }, viewModel.VisibleDownloads);
        Assert.Equal([NotifyCollectionChangedAction.Remove], changes);

        older.State = DownloadState.Queued;

        Assert.Equal(new[] { newer, older }, viewModel.VisibleDownloads);
        Assert.Equal([NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add], changes);
    }

    [Fact]
    public void AddedAndRemovedTasksKeepNewestFirstOrder()
    {
        var queue = new FakeQueue();
        var oldest = queue.Add("https://example.test/oldest");
        var middle = queue.Add("https://example.test/middle");
        var viewModel = new MainViewModel(queue, new StubSettingsService());

        var newest = queue.Add("https://example.test/newest");

        Assert.Equal(new[] { newest, middle, oldest }, viewModel.VisibleDownloads);
        Assert.Equal(3, viewModel.AllCount);

        queue.Remove(middle);

        Assert.Equal(new[] { newest, oldest }, viewModel.VisibleDownloads);
        Assert.Equal(2, viewModel.QueuedCount);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task StopAllFollowsTheAnswerWhenConfirmationIsOn(bool approved, int stops)
    {
        var queue = new FakeQueue();
        queue.Add("https://example.test/one");
        var prompts = 0;
        var viewModel = CreateConfirming(queue, confirm: true, () => { prompts++; return Task.FromResult(approved); });

        await viewModel.StopAllCommand.ExecuteAsync(null);

        Assert.Equal(1, prompts);
        Assert.Equal(stops, queue.StopAllCount);
        Assert.Equal(DownloadState.Queued, Assert.Single(queue.Downloads).State);
    }

    [Fact]
    public async Task StopAllDoesNotAskWhenConfirmationIsOff()
    {
        var queue = new FakeQueue();
        var viewModel = CreateConfirming(queue, confirm: false, () => throw new InvalidOperationException("Asked anyway."));

        await viewModel.StopAllCommand.ExecuteAsync(null);

        Assert.Equal(1, queue.StopAllCount);
    }

    [Fact]
    public async Task StopAllStopsNothingWhenItCannotAsk()
    {
        var queue = new FakeQueue();
        var viewModel = CreateConfirming(queue, confirm: true, ask: null);

        await viewModel.StopAllCommand.ExecuteAsync(null);

        Assert.Equal(0, queue.StopAllCount);
    }

    [Fact]
    public async Task RepeatedStopAllAsksOnce()
    {
        var queue = new FakeQueue();
        var answer = new TaskCompletionSource<bool>();
        var prompts = 0;
        var viewModel = CreateConfirming(queue, confirm: true, () => { prompts++; return answer.Task; });

        // The menu and the toolbar both run this command, whatever page is open.
        var first = viewModel.StopAllCommand.ExecuteAsync(null);
        viewModel.StopAllCommand.Execute(null);
        viewModel.StopAllCommand.Execute(null);
        answer.SetResult(true);
        await first;

        Assert.Equal(1, prompts);
        Assert.Equal(1, queue.StopAllCount);

        await viewModel.StopAllCommand.ExecuteAsync(null);
        Assert.Equal(2, prompts);
    }

    private static MainViewModel CreateConfirming(FakeQueue queue, bool confirm, Func<Task<bool>>? ask)
    {
        var settings = new StubSettingsService();
        settings.Current.ConfirmBeforeStoppingAll = confirm;
        return new MainViewModel(queue, settings) { ConfirmStopAllAsync = ask };
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeQueue : IDownloadQueueService
    {
        private readonly ObservableCollection<DownloadTask> _downloads = [];

        public FakeQueue() => Downloads = new ReadOnlyObservableCollection<DownloadTask>(_downloads);

        public ReadOnlyObservableCollection<DownloadTask> Downloads { get; }

        // CreatedAt orders the list, so space creations apart to keep the order unambiguous.
        public DownloadTask Add(string url)
        {
            Thread.Sleep(20);
            var task = new DownloadTask(new DownloadRequest { Url = url, OutputDirectory = "C:\\Media" });
            _downloads.Add(task);
            return task;
        }

        public void Remove(DownloadTask task) => _downloads.Remove(task);
        public DownloadTask Enqueue(DownloadRequest request, string? title = null, bool startImmediately = true) => throw new NotSupportedException();
        public void StartQueued() { }
        public void Stop(DownloadTask task) { }
        public int StopAllCount { get; private set; }
        public void StopAll() => StopAllCount++;
        public Task StopAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int UnfinishedCount => 0;
        public int ActiveCount => 0;
        public Task NextActivity => Task.CompletedTask;
        public bool TryHoldForInstall() => true;
        public void ReleaseHold() { }
        public Task<IReadOnlyList<string>> DiscardRetryFilesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> ShutDownAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public void Retry(DownloadTask task) { }
        public void RetryAllFailed() { }
        public void ClearCompleted() { }
        public void ClearFailed() { }
    }
}
