using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.Tests;

/// <summary>Answers inspections from invented listings. A source without one waits until the test gives it an answer.</summary>
internal sealed class FakeBunkrInspections : IBunkrInspectionService
{
    private readonly Dictionary<BunkrSource, BunkrInspectionResult> _answers = [];

    // Two albums can reach the fake concurrently while the test polls their calls.
    private readonly ConcurrentQueue<Call> _calls = new();
    public IReadOnlyList<Call> Calls => _calls.ToArray();

    public void Answer(BunkrInspectionResult result) => _answers[result.Source] = result;
    public void Forget(BunkrSource source) => _answers.Remove(source);

    public Task<BunkrInspectionResult> InspectAsync(BunkrSource source, bool refresh = false, CancellationToken cancellationToken = default)
    {
        var call = new Call(source, refresh, cancellationToken);
        _calls.Enqueue(call);
        if (_answers.TryGetValue(source, out var answer)) call.Completion.SetResult(answer);
        return call.Completion.Task;
    }

    public List<BunkrSource> HandedOver { get; } = [];
    public void HandOver(BunkrSource source) => HandedOver.Add(source);

    /// <summary>It does not end by itself when it is cancelled, like an answer that is already on its way.</summary>
    internal sealed record Call(BunkrSource Source, bool Refresh, CancellationToken Token)
    {
        // Continues at once, so that a test sees the result as soon as it has given it.
        public TaskCompletionSource<BunkrInspectionResult> Completion { get; } = new();
    }
}

internal sealed class FakeBunkrPreviews : IBunkrPreviewService
{
    private readonly Dictionary<Guid, byte[]> _loaded = [];

    public List<BunkrMediaItem> Requests { get; } = [];
    public Func<BunkrMediaItem, CancellationToken, Task<byte[]?>> Load { get; set; } = (item, _) => Task.FromResult<byte[]?>([(byte)item.Position]);

    public async Task<byte[]?> LoadAsync(BunkrMediaItem item, CancellationToken cancellationToken)
    {
        Requests.Add(item);
        var image = await Load(item, cancellationToken);
        if (image is not null) _loaded[item.Uuid!.Value] = image;
        return image;
    }

    public byte[]? FindLoaded(Guid uuid) => _loaded.GetValueOrDefault(uuid);
}

/// <summary>Records what the dialog does with the queue, in order.</summary>
internal sealed class RecordingQueue : IDownloadQueueService
{
    private readonly ObservableCollection<DownloadTask> _downloads = [];

    public RecordingQueue() => Downloads = new ReadOnlyObservableCollection<DownloadTask>(_downloads);

    public List<string> Log { get; } = [];
    public int? FailAfter { get; set; }
    public ReadOnlyObservableCollection<DownloadTask> Downloads { get; }
    public IEnumerable<DownloadRequest> Requests => Downloads.Select(task => task.Request);

    public DownloadTask Enqueue(DownloadRequest request, string? title = null, bool startImmediately = true)
    {
        if (_downloads.Count >= FailAfter) throw new InvalidOperationException("Synthetic closing queue");
        var task = new DownloadTask(request, title);
        _downloads.Add(task);
        Log.Add(startImmediately ? "add+start" : "add");
        return task;
    }

    public void StartQueued() => Log.Add("start");

    public int UnfinishedCount => 0;
    public int ActiveCount => 0;
    public Task NextActivity => Task.CompletedTask;
    public void Stop(DownloadTask task) => throw new NotSupportedException();
    public void StopAll() => throw new NotSupportedException();
    public Task StopAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public bool TryHoldForInstall() => throw new NotSupportedException();
    public void ReleaseHold() => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> DiscardRetryFilesAsync() => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> ShutDownAsync() => throw new NotSupportedException();
    public void Retry(DownloadTask task) => throw new NotSupportedException();
    public void RetryAllFailed() => throw new NotSupportedException();
    public void Remove(DownloadTask task) => throw new NotSupportedException();
    public void ClearCompleted() => throw new NotSupportedException();
    public void ClearFailed() => throw new NotSupportedException();
}
