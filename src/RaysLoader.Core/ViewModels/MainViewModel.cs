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
    private bool _confirmingStopAll;

    [ObservableProperty]
    private DownloadFilter selectedFilter;

    public MainViewModel(IDownloadQueueService queue, ISettingsService settings)
    {
        _queue = queue;
        _settings = settings;
        _readOnlyVisibleDownloads = new ReadOnlyObservableCollection<DownloadTask>(_visibleDownloads);
        ((INotifyCollectionChanged)_queue.Downloads).CollectionChanged += DownloadsCollectionChanged;
        foreach (var task in _queue.Downloads) task.PropertyChanged += TaskPropertyChanged;
        Refresh();
    }

    public ReadOnlyObservableCollection<DownloadTask> VisibleDownloads => _readOnlyVisibleDownloads;
    public int AllCount => _queue.Downloads.Count;
    public int RunningCount => _queue.Downloads.Count(IsRunning);
    public int QueuedCount => _queue.Downloads.Count(task => task.State is DownloadState.Queued);
    public int CompletedCount => _queue.Downloads.Count(task => task.State is DownloadState.Completed);
    public int FailedCount => _queue.Downloads.Count(task => task.State is DownloadState.Failed);
    public bool HasVisibleDownloads => _visibleDownloads.Count > 0;
    public string EmptyTitle => SelectedFilter is DownloadFilter.All ? "No downloads yet" : $"No {SelectedFilter.ToString().ToLowerInvariant()} downloads";
    public string EmptyDescription => SelectedFilter is DownloadFilter.All ? "Add a link to start downloading." : "Downloads in this state will appear here.";

    /// <summary>Asks whether to stop every download. The window sets it, so it works from any page.</summary>
    public Func<Task<bool>>? ConfirmStopAllAsync { get; set; }

    public event EventHandler? AddDownloadRequested;
    public event EventHandler<DownloadTask>? LogRequested;

    partial void OnSelectedFilterChanged(DownloadFilter value) => Refresh();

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
    /// The one way a user stops every download, from the menu or the toolbar. It asks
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
            Refresh();
            return;
        }
        if (eventArgs.OldItems is not null)
        {
            foreach (DownloadTask task in eventArgs.OldItems)
            {
                task.PropertyChanged -= TaskPropertyChanged;
                _visibleDownloads.Remove(task);
            }
        }
        if (eventArgs.NewItems is not null)
        {
            foreach (DownloadTask task in eventArgs.NewItems)
            {
                task.PropertyChanged += TaskPropertyChanged;
                UpdateVisibility(task);
            }
        }
        NotifyCountsChanged();
    }

    private void TaskPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is not nameof(DownloadTask.State) || sender is not DownloadTask task) return;
        UpdateVisibility(task);
        NotifyCountsChanged();
    }

    /// <summary>Rebuilds the visible list, for a filter change.</summary>
    private void Refresh()
    {
        var matching = _queue.Downloads.Where(MatchesFilter).OrderByDescending(task => task.CreatedAt).ToArray();
        _visibleDownloads.Clear();
        foreach (var task in matching) _visibleDownloads.Add(task);
        NotifyCountsChanged();
    }

    /// <summary>
    /// Adds or removes one task so the list keeps its scroll position and focus,
    /// instead of rebuilding every row whenever any download changes state.
    /// </summary>
    private void UpdateVisibility(DownloadTask task)
    {
        var index = _visibleDownloads.IndexOf(task);
        var matches = MatchesFilter(task);
        if (matches && index < 0)
        {
            // Newest first, matching the order Refresh produces.
            var position = 0;
            while (position < _visibleDownloads.Count && _visibleDownloads[position].CreatedAt >= task.CreatedAt) position++;
            _visibleDownloads.Insert(position, task);
        }
        else if (!matches && index >= 0)
        {
            _visibleDownloads.RemoveAt(index);
        }
    }

    private void NotifyCountsChanged()
    {
        OnPropertyChanged(nameof(AllCount));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(CompletedCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(HasVisibleDownloads));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDescription));
        StartQueueCommand.NotifyCanExecuteChanged();
    }

    private bool MatchesFilter(DownloadTask task) => SelectedFilter switch
    {
        DownloadFilter.All => true,
        DownloadFilter.Running => IsRunning(task),
        DownloadFilter.Queued => task.State is DownloadState.Queued,
        DownloadFilter.Completed => task.State is DownloadState.Completed,
        DownloadFilter.Failed => task.State is DownloadState.Failed,
        _ => true,
    };

    private static bool IsRunning(DownloadTask task) => task.State is DownloadState.Preparing or DownloadState.Analyzing or DownloadState.Downloading or DownloadState.Processing;
}
