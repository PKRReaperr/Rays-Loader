using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.ViewModels;

public enum DownloadFilter
{
    All,
    Running,
    Queued,
    Completed,
    Failed,
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IDownloadQueueService _queue;
    private readonly ISettingsService _settings;
    private readonly ObservableCollection<DownloadTask> _visibleDownloads = [];
    private readonly ReadOnlyObservableCollection<DownloadTask> _readOnlyVisibleDownloads;
    private readonly IUiDispatcher? _dispatcher;
    // The state each download was counted with, so that a change moves it from one count to another.
    private readonly Dictionary<DownloadTask, DownloadState> _counted = [];
    private readonly HashSet<DownloadTask> _visible = [];
    private int _runningCount;
    private int _queuedCount;
    private int _completedCount;
    private int _failedCount;
    private Counts _announced;
    private bool _announcementPending;
    private bool _confirmingStopAll;

    [ObservableProperty]
    private DownloadFilter selectedFilter;

    /// <param name="queue">The downloads.</param>
    /// <param name="settings">Whether to ask before stopping everything.</param>
    /// <param name="dispatcher">
    /// Announces the changes of one UI update together, such as the files of an album. Without it,
    /// every change is announced at once. The counts themselves are always up to date.
    /// </param>
    public MainViewModel(IDownloadQueueService queue, ISettingsService settings, IUiDispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher;
        _queue = queue;
        _settings = settings;
        _readOnlyVisibleDownloads = new ReadOnlyObservableCollection<DownloadTask>(_visibleDownloads);
        ((INotifyCollectionChanged)_queue.Downloads).CollectionChanged += DownloadsCollectionChanged;
        foreach (var task in _queue.Downloads) Track(task);
        Refresh();
    }

    public ReadOnlyObservableCollection<DownloadTask> VisibleDownloads => _readOnlyVisibleDownloads;
    public int AllCount => _queue.Downloads.Count;
    public int RunningCount => _runningCount;
    public int QueuedCount => _queuedCount;
    public int CompletedCount => _completedCount;
    public int FailedCount => _failedCount;
    public bool HasVisibleDownloads => _visibleDownloads.Count > 0;
    public string EmptyTitle => SelectedFilter is DownloadFilter.All ? "No downloads yet" : $"No {SelectedFilter.ToString().ToLowerInvariant()} downloads";
    public string EmptyDescription => SelectedFilter is DownloadFilter.All ? "Add a link to start downloading." : "Downloads in this state will appear here.";

    /// <summary>Asks whether to stop every download. The window sets it, so it works from any page.</summary>
    public Func<Task<bool>>? ConfirmStopAllAsync { get; set; }

    public event EventHandler? AddDownloadRequested;
    public event EventHandler<DownloadTask>? LogRequested;

    partial void OnSelectedFilterChanged(DownloadFilter value)
    {
        Refresh();
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDescription));
    }

    [RelayCommand]
    private void AddDownload() => AddDownloadRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void Stop(DownloadTask task) => _queue.Stop(task);

    [RelayCommand]
    private void Retry(DownloadTask task) => _queue.Retry(task);

    [RelayCommand]
    private void RetryAllFailed() => _queue.RetryAllFailed();

    [RelayCommand(CanExecute = nameof(CanStartQueue))]
    private void StartQueue() => _queue.StartQueued();

    private bool CanStartQueue() => QueuedCount > 0;

    /// <summary>
    /// The one way a user stops every download. It asks
    /// first when that setting is on, and only once however often it is activated. App
    /// code that has its own reason to stop downloads uses the queue directly.
    /// </summary>
    [RelayCommand]
    private async Task StopAllAsync()
    {
        if (_confirmingStopAll) return;
        if (_settings.Current.ConfirmBeforeStoppingAll)
        {
            _confirmingStopAll = true;
            try
            {
                if (ConfirmStopAllAsync is null || !await ConfirmStopAllAsync()) return;
            }
            finally
            {
                _confirmingStopAll = false;
            }
        }

        _queue.StopAll();
    }

    [RelayCommand]
    private void ClearCompleted() => _queue.ClearCompleted();

    [RelayCommand]
    private void ClearFailed() => _queue.ClearFailed();

    [RelayCommand]
    private void Remove(DownloadTask task) => _queue.Remove(task);

    [RelayCommand]
    private void ShowLog(DownloadTask task) => LogRequested?.Invoke(this, task);

    [RelayCommand]
    private static void OpenFile(DownloadTask task)
    {
        if (!task.CanOpenFile) return;
        var outputFilename = ResolveOutputFilename(task);
        if (!File.Exists(outputFilename)) return;
        Process.Start(new ProcessStartInfo(outputFilename) { UseShellExecute = true });
    }

    [RelayCommand]
    private static void OpenFolder(DownloadTask task)
    {
        var outputFilename = ResolveOutputFilename(task);
        if (File.Exists(outputFilename))
        {
            // Explorer's /select switch requires its legacy comma-and-quoted-path syntax.
            Process.Start(new ProcessStartInfo("explorer.exe")
            {
                Arguments = $"/select,\"{outputFilename}\"",
                UseShellExecute = true,
            });
            return;
        }

        var outputDirectory = Path.GetFullPath(task.OutputDirectory);
        if (Directory.Exists(outputDirectory))
        {
            Process.Start(new ProcessStartInfo(outputDirectory) { UseShellExecute = true });
        }
    }

    private static string ResolveOutputFilename(DownloadTask task)
    {
        if (string.IsNullOrWhiteSpace(task.OutputFilename)) return string.Empty;
        var outputDirectory = Path.GetFullPath(task.OutputDirectory);
        return Path.IsPathFullyQualified(task.OutputFilename)
            ? Path.GetFullPath(task.OutputFilename)
            : Path.GetFullPath(task.OutputFilename, outputDirectory);
    }

    private void DownloadsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
    {
        if (eventArgs.Action is NotifyCollectionChangedAction.Reset)
        {
            foreach (var task in _counted.Keys.ToArray()) Untrack(task);
            foreach (var task in _queue.Downloads) Track(task);
            Refresh();
            return;
        }
        if (eventArgs.OldItems is not null)
        {
            foreach (DownloadTask task in eventArgs.OldItems)
            {
                Untrack(task);
                Hide(task);
            }
        }
        if (eventArgs.NewItems is not null)
        {
            foreach (DownloadTask task in eventArgs.NewItems)
            {
                Track(task);
                UpdateVisibility(task);
            }
        }
        AnnounceCounts();
    }

    private void TaskPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is not nameof(DownloadTask.State) || sender is not DownloadTask task || !_counted.TryGetValue(task, out var counted)) return;
        Count(counted, -1);
        Count(_counted[task] = task.State, 1);
        UpdateVisibility(task);
        AnnounceCounts();
    }

    private void Track(DownloadTask task)
    {
        if (!_counted.TryAdd(task, task.State)) return;
        Count(task.State, 1);
        task.PropertyChanged += TaskPropertyChanged;
    }

    private void Untrack(DownloadTask task)
    {
        if (!_counted.Remove(task, out var counted)) return;
        Count(counted, -1);
        task.PropertyChanged -= TaskPropertyChanged;
    }

    private void Count(DownloadState state, int change)
    {
        if (IsRunning(state)) _runningCount += change;
        else if (state is DownloadState.Queued) _queuedCount += change;
        else if (state is DownloadState.Completed) _completedCount += change;
        else if (state is DownloadState.Failed) _failedCount += change;
    }

    /// <summary>Rebuilds the visible list, for a filter change.</summary>
    private void Refresh()
    {
        var matching = _queue.Downloads.Where(MatchesFilter).OrderByDescending(task => task.CreatedAt).ToArray();
        _visibleDownloads.Clear();
        _visible.Clear();
        foreach (var task in matching)
        {
            _visible.Add(task);
            _visibleDownloads.Add(task);
        }
        // The page changes with the filter, so this does not wait.
        NotifyCountsChanged();
    }

    /// <summary>
    /// Adds or removes one task so the list keeps its scroll position and focus,
    /// instead of rebuilding every row whenever any download changes state.
    /// </summary>
    private void UpdateVisibility(DownloadTask task)
    {
        if (!MatchesFilter(task)) Hide(task);
        // Newest first, matching the order Refresh produces.
        else if (_visible.Add(task)) _visibleDownloads.Insert(FirstPosition(visible => visible.CreatedAt < task.CreatedAt), task);
    }

    private void Hide(DownloadTask task)
    {
        if (!_visible.Remove(task)) return;
        // Downloads can share a creation time, so the position is only where they start.
        var index = FirstPosition(visible => visible.CreatedAt <= task.CreatedAt);
        while (!ReferenceEquals(_visibleDownloads[index], task)) index++;
        _visibleDownloads.RemoveAt(index);
    }

    /// <summary>Searches the visible list, which is sorted by creation time. The condition holds for everything after the first match.</summary>
    private int FirstPosition(Predicate<DownloadTask> matches)
    {
        int low = 0, high = _visibleDownloads.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (matches(_visibleDownloads[middle])) high = middle;
            else low = middle + 1;
        }
        return low;
    }

    private void AnnounceCounts()
    {
        if (_dispatcher is null)
        {
            NotifyCountsChanged();
            return;
        }
        if (_announcementPending) return;
        _announcementPending = true;
        try
        {
            _dispatcher.Post(() =>
            {
                _announcementPending = false;
                NotifyCountsChanged();
            });
        }
        catch (UiDispatcherShutdownException)
        {
            // The window is gone, so nothing shows the counts any more.
        }
    }

    private void NotifyCountsChanged()
    {
        var previous = _announced;
        var current = _announced = new Counts(RunningCount, QueuedCount, CompletedCount, FailedCount, HasVisibleDownloads);
        // Always, because the tray icon follows every change of the list or of a state with it.
        OnPropertyChanged(nameof(AllCount));
        if (current.Running != previous.Running) OnPropertyChanged(nameof(RunningCount));
        if (current.Queued != previous.Queued) OnPropertyChanged(nameof(QueuedCount));
        if (current.Completed != previous.Completed) OnPropertyChanged(nameof(CompletedCount));
        if (current.Failed != previous.Failed) OnPropertyChanged(nameof(FailedCount));
        if (current.HasVisible != previous.HasVisible) OnPropertyChanged(nameof(HasVisibleDownloads));
        if (current.Queued > 0 != previous.Queued > 0) StartQueueCommand.NotifyCanExecuteChanged();
    }

    private bool MatchesFilter(DownloadTask task) => SelectedFilter switch
    {
        DownloadFilter.All => true,
        DownloadFilter.Running => IsRunning(task.State),
        DownloadFilter.Queued => task.State is DownloadState.Queued,
        DownloadFilter.Completed => task.State is DownloadState.Completed,
        DownloadFilter.Failed => task.State is DownloadState.Failed,
        _ => true,
    };

    private static bool IsRunning(DownloadState state) => state is DownloadState.Preparing or DownloadState.Analyzing or DownloadState.Downloading or DownloadState.Processing;

    private readonly record struct Counts(int Running, int Queued, int Completed, int Failed, bool HasVisible);
}
