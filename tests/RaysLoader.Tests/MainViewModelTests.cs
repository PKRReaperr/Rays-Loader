using System.Collections.ObjectModel;
using System.Collections.Specialized;
using RaysLoader.Models;
using RaysLoader.Services;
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
        var viewModel = new MainViewModel(queue) { SelectedFilter = DownloadFilter.Queued };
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
        var viewModel = new MainViewModel(queue);

        var newest = queue.Add("https://example.test/newest");

        Assert.Equal(new[] { newest, middle, oldest }, viewModel.VisibleDownloads);
        Assert.Equal(3, viewModel.AllCount);

        queue.Remove(middle);

        Assert.Equal(new[] { newest, oldest }, viewModel.VisibleDownloads);
        Assert.Equal(2, viewModel.QueuedCount);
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
        public void StopAll() { }
        public void Retry(DownloadTask task) { }
        public void RetryAllFailed() { }
        public void ClearCompleted() { }
        public void ClearFailed() { }
    }
}
