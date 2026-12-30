using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

// Uses only what both versions of Core have. Nothing here starts a process or uses the network.
const int Runs = 5;
Console.WriteLine($"{"Workload",-34}{"Median ms",12}{"Notifications",15}");
Queue(200); // Warms up the JIT compiler.
foreach (var size in new[] { 1000, 5000 })
{
    var results = Enumerable.Range(0, Runs).Select(_ => Queue(size)).ToArray();
    foreach (var phase in results[0].Select(result => result.Name))
    {
        var all = results.Select(result => result.Single(item => item.Name == phase)).ToArray();
        Console.WriteLine($"{$"{size} downloads: {phase}",-34}{Median(all.Select(item => item.Milliseconds)),12:0.0}{all[0].Notifications,15}");
    }
}

foreach (var (name, limit, sites) in new[] { ("limit 1, 4 sites", 1, 4), ("limit 2, 4 sites", 2, 4), ("limit 4, 4 sites", 4, 4), ("limit 4, 1 site", 4, 1) })
{
    var results = new List<(double First, double Added, int Peak, int Calls)>();
    for (var run = 0; run < 3; run++) results.Add(await AnalyzeAsync(limit, sites));
    Console.WriteLine($"{$"12 links, {name}",-34}{Median(results.Select(result => result.First)),12:0.0}   peak {results.Max(result => result.Peak)}");
    // Includes the 550 ms that the dialog waits for more typing.
    Console.WriteLine($"{"  then 1 link more",-34}{Median(results.Select(result => result.Added)),12:0.0}   reads {results[0].Calls - 12}");
}

static double Median(IEnumerable<double> values) => values.Order().ToArray() is var sorted ? sorted[sorted.Length / 2] : 0;

static List<(string Name, double Milliseconds, int Notifications)> Queue(int size)
{
    var ui = new PumpedUi();
    var settings = new Settings();
    var services = new ServiceCollection();
    services.AddSingleton<ISettingsService>(settings);
    services.AddSingleton<IUiDispatcher>(ui);
    services.AddSingleton<IDownloadExecutor, NoExecutor>();
    services.AddSingleton<IDownloadQueueService, DownloadQueueService>();
    services.AddSingleton<MainViewModel>();
    using var provider = services.BuildServiceProvider().CreateAsyncScope();
    var queue = provider.ServiceProvider.GetRequiredService<IDownloadQueueService>();
    var viewModel = provider.ServiceProvider.GetRequiredService<MainViewModel>();
    var notifications = 0;
    long read = 0;
    // The sidebar reads every count that is announced.
    viewModel.PropertyChanged += (_, args) =>
    {
        notifications++;
        read += args.PropertyName switch
        {
            nameof(MainViewModel.AllCount) => viewModel.AllCount,
            nameof(MainViewModel.RunningCount) => viewModel.RunningCount,
            nameof(MainViewModel.QueuedCount) => viewModel.QueuedCount,
            nameof(MainViewModel.CompletedCount) => viewModel.CompletedCount,
            nameof(MainViewModel.FailedCount) => viewModel.FailedCount,
            _ => 0,
        };
    };
    var phases = new List<(string, double, int)>();

    // One UI update, like the files of an album.
    Measure("add", () =>
    {
        for (var index = 0; index < size; index++) queue.Enqueue(new DownloadRequest { Url = $"https://example.test/{index}", OutputDirectory = "C:\\Media" }, startImmediately: false);
    });
    Check(queued: size, completed: 0, failed: 0);
    // One UI update for every change, so that nothing can be combined.
    Measure("3 state changes each", () =>
    {
        for (var index = 0; index < size; index++)
        {
            var task = queue.Downloads[index];
            foreach (var state in new[] { DownloadState.Preparing, DownloadState.Downloading, index % 10 == 0 ? DownloadState.Failed : DownloadState.Completed })
            {
                task.State = state;
                ui.Run();
            }
        }
    });
    Check(queued: 0, completed: size - size / 10, failed: size / 10);
    Measure("clear completed", queue.ClearCompleted);
    Check(queued: 0, completed: 0, failed: size / 10);
    GC.KeepAlive(read);
    return phases;

    void Measure(string name, Action action)
    {
        GC.Collect();
        notifications = 0;
        var watch = Stopwatch.StartNew();
        action();
        ui.Run();
        phases.Add((name, watch.Elapsed.TotalMilliseconds, notifications));
    }

    void Check(int queued, int completed, int failed)
    {
        if ((viewModel.QueuedCount, viewModel.CompletedCount, viewModel.FailedCount, viewModel.RunningCount) != (queued, completed, failed, 0) ||
            viewModel.AllCount != queue.Downloads.Count || viewModel.VisibleDownloads.Count != queue.Downloads.Count)
            throw new InvalidOperationException("The counts are wrong.");
    }
}

static async Task<(double First, double Added, int Peak, int Calls)> AnalyzeAsync(int limit, int sites)
{
    var ytDlp = new SlowYtDlp();
    var services = new ServiceCollection();
    services.AddSingleton<ISettingsService>(new Settings { Current = { MaximumSimultaneousDownloads = limit } });
    services.AddSingleton<IYtDlpService>(ytDlp);
    services.AddSingleton<IBunkrInspectionService, NoBunkr>();
    services.AddSingleton<IBunkrPreviewService, NoBunkr>();
    services.AddSingleton<AddDownloadViewModel>();
    await using var provider = services.BuildServiceProvider();
    var viewModel = provider.GetRequiredService<AddDownloadViewModel>();
    viewModel.Urls = string.Join('\n', Enumerable.Range(0, 12).Select(index => $"https://site{index % sites}.test/{index}"));
    var watch = Stopwatch.StartNew();
    await viewModel.AnalyzeCommand.ExecuteAsync(null);
    var first = watch.Elapsed.TotalMilliseconds;
    CheckOrder(12);

    watch.Restart();
    viewModel.Urls += "\nhttps://site0.test/12";
    while (!viewModel.CanQueue) await Task.Delay(1);
    var added = watch.Elapsed.TotalMilliseconds;
    CheckOrder(13);
    return (first, added, ytDlp.Peak, ytDlp.Calls);

    void CheckOrder(int count)
    {
        if (!viewModel.CanQueue || !viewModel.Previews.Select(preview => preview.Title).SequenceEqual(Enumerable.Range(0, count).Select(index => $"/{index}")))
            throw new InvalidOperationException("The previews are wrong.");
    }
}

/// <summary>A UI thread that runs what is waiting only when it is told to.</summary>
internal sealed class PumpedUi : IUiDispatcher
{
    private readonly Queue<Action> _waiting = new();
    public void Enqueue(Action action) => action();
    // The older version does not know this one and never calls it.
    public void Post(Action action) => _waiting.Enqueue(action);
    public void Run() { while (_waiting.TryDequeue(out var action)) action(); }
}

internal sealed class NoExecutor : IDownloadExecutor
{
    public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class SlowYtDlp : IYtDlpService
{
    private int _running;
    public int Peak { get; private set; }
    public int Calls { get; private set; }

    public async Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        lock (this) { Calls++; Peak = Math.Max(Peak, ++_running); }
        try { await Task.Delay(200, cancellationToken); }
        finally { lock (this) _running--; }
        return new(request.Url, new Uri(request.Url).AbsolutePath, string.Empty, 60, false, false, []);
    }

    public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class NoBunkr : IBunkrInspectionService, IBunkrPreviewService
{
    public Task<BunkrInspectionResult> InspectAsync(BunkrSource source, bool refresh = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public void HandOver(BunkrSource source) => throw new NotSupportedException();
    public Task<byte[]?> LoadAsync(BunkrMediaItem item, CancellationToken cancellationToken) => throw new NotSupportedException();
    public byte[]? FindLoaded(Guid uuid) => null;
}

internal sealed class Settings : ISettingsService
{
    public AppSettings Current { get; } = new();
    public string SettingsDirectory => Path.GetTempPath();
    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
