using System.Collections.ObjectModel;
using System.ComponentModel;
using RaysLoader.Models;
using RaysLoader.Settings;

namespace RaysLoader.Services;

public interface IDownloadExecutor
{
    Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken);

    /// <summary>
    /// Runs a download for the queue. Changes to the task go through <paramref name="updates"/>,
    /// which drops them once a retry has replaced this run.
    /// </summary>
    Task ExecuteAsync(DownloadTask task, IUiDispatcher updates, CancellationToken cancellationToken) => ExecuteAsync(task, cancellationToken);

    /// <summary>Called when a download leaves the queue, so files kept only for a retry can be deleted.</summary>
    Task DiscardAsync(DownloadTask task) => Task.CompletedTask;

    /// <summary>
    /// Deletes everything that is kept for a retry, when the app is about to close. The files
    /// of a run that has not ended must be left alone; <see cref="DiscardAsync"/> is called
    /// for it when it ends. Returns the folders that are left.
    /// </summary>
    Task<IReadOnlyList<string>> DiscardAllAsync() => Task.FromResult<IReadOnlyList<string>>([]);
}

public interface IDownloadQueueService
{
    ReadOnlyObservableCollection<DownloadTask> Downloads { get; }

    /// <summary>
    /// Downloads that are waiting, running, or paused, plus any whose process is still
    /// closing after it was stopped or removed. A download that has ended is not counted,
    /// even when the UI thread has yet to show how it ended.
    /// </summary>
    int UnfinishedCount { get; }

    /// <summary>Downloads that are running or whose process is still closing.</summary>
    int ActiveCount { get; }

    /// <summary>
    /// Completes the next time a download is added, removed, or changes state. Read it
    /// before checking the queue, then await it, so that no change is missed.
    /// </summary>
    Task NextActivity { get; }

    DownloadTask Enqueue(DownloadRequest request, string? title = null, bool startImmediately = true);
    void StartQueued();
    void Stop(DownloadTask task);
    void StopAll();

    /// <summary>Stops every download and waits until their processes have ended.</summary>
    Task StopAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the queue from accepting work so an app update can start. Returns false,
    /// and changes nothing, while any download is unfinished.
    /// </summary>
    bool TryHoldForInstall();

    /// <summary>Accepts downloads again after <see cref="TryHoldForInstall"/>.</summary>
    void ReleaseHold();

    /// <summary>
    /// Deletes files that are kept only so that a stopped or failed download can continue.
    /// Those downloads can still be retried, but start from the beginning. Needs a hold from
    /// <see cref="TryHoldForInstall"/>, which guarantees that nothing is using the files.
    /// Returns the folders that could not be deleted.
    /// </summary>
    Task<IReadOnlyList<string>> DiscardRetryFilesAsync();

    /// <summary>
    /// Closes the queue for good: accepts nothing more, stops every download, waits until
    /// their processes have ended, and deletes the files kept for a retry. It gives up on a
    /// process that does not end in time and leaves its files alone; they are deleted when it
    /// ends after all. Calling it again returns the same shutdown. Returns the folders that
    /// are left.
    /// </summary>
    Task<IReadOnlyList<string>> ShutDownAsync();

    void Retry(DownloadTask task);
    void RetryAllFailed();
    void Remove(DownloadTask task);
    void ClearCompleted();
    void ClearFailed();
}

/// <summary>
/// Schedules downloads. What may run is decided only by <see cref="Entry"/>, which this
/// class owns. <see cref="DownloadTask.State"/> is what the user sees: it is updated
/// through the UI thread, so it can be older than what the queue has already done.
/// </summary>
public sealed class DownloadQueueService : IDownloadQueueService, IAsyncDisposable
{
    private readonly ObservableCollection<DownloadTask> _downloads = [];
    // Guards the entries, every field of an entry, _waiting, _runningBunkr, _work, _held, and _shutdown.
    private readonly object _sync = new();
    // Scheduled downloads that have not started, in the order in which they were authorized.
    private readonly List<Entry> _waiting = [];
    private readonly Dictionary<Guid, Entry> _entries = [];
    // Includes the runs of removed downloads until their processes have ended.
    private readonly HashSet<Run> _running = [];
    // Bunkr runs one download at a time. The next one waits here, where it takes no slot from others.
    private Run? _runningBunkr;
    private readonly ConcurrencyGate _slots;
    private readonly IDownloadExecutor _executor;
    private readonly IUiDispatcher _dispatcher;
    private readonly ISettingsService _settingsService;
    private readonly WindowVisibility? _window;
    private readonly object _settingsSync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _dispatcherTask;
    private AppSettings _observedSettings;
    private TaskCompletionSource _activity = NewSignal();
    // Completes when the dispatcher may find something to do.
    private TaskCompletionSource _work = NewSignal();
    private bool _held;
    private Task<IReadOnlyList<string>>? _shutdown;

    /// <param name="executor">Runs one download.</param>
    /// <param name="settingsService">The concurrency limit.</param>
    /// <param name="dispatcher">The UI thread.</param>
    /// <param name="window">Progress waits while it is hidden. Without it, progress is always shown.</param>
    public DownloadQueueService(IDownloadExecutor executor, ISettingsService settingsService, IUiDispatcher dispatcher, WindowVisibility? window = null)
    {
        _window = window;
        if (window is not null) window.Shown += OnWindowShown;
        _executor = executor;
        _dispatcher = dispatcher;
        _settingsService = settingsService;
        _observedSettings = settingsService.Current;
        _slots = new ConcurrencyGate(ClampConcurrency(_observedSettings.MaximumSimultaneousDownloads));
        // The concurrency limit follows the live settings object, so changes from
        // onboarding or Settings apply to the next download without a restart.
        _observedSettings.PropertyChanged += OnSettingsPropertyChanged;
        if (settingsService is ISettingsChangeNotifier notifier) notifier.CurrentChanged += OnSettingsReplaced;
        Downloads = new ReadOnlyObservableCollection<DownloadTask>(_downloads);
        _dispatcherTask = DispatchAsync(_lifetime.Token);
    }

    public ReadOnlyObservableCollection<DownloadTask> Downloads { get; }
    internal int ConcurrencyLimit => _slots.Limit;

    /// <summary>How long closing waits for a process that does not end. Windows ends it together with the app.</summary>
    internal TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public int UnfinishedCount { get { lock (_sync) return CountUnfinished(); } }
    public int ActiveCount { get { lock (_sync) return _running.Count; } }
    public Task NextActivity => Volatile.Read(ref _activity).Task;

    public DownloadTask Enqueue(DownloadRequest request, string? title = null, bool startImmediately = true)
    {
        var task = new DownloadTask(request, title);
        var entry = new Entry(task);
        lock (_sync)
        {
            if (_shutdown is not null) throw new InvalidOperationException("Ray's Loader is closing.");
            if (_held) throw new InvalidOperationException("Ray's Loader is about to install an update. Add this download again after it restarts.");
            _entries[task.Id] = entry;
        }
        task.PropertyChanged += OnTaskPropertyChanged;
        _downloads.Add(task);
        SignalActivity();
        if (startImmediately) lock (_sync) Authorize(entry);
        return task;
    }

    public void StartQueued()
    {
        lock (_sync)
        {
            if (!AcceptsWork) return;
            // In the order of the list, which is the order the user sees.
            foreach (var task in _downloads)
            {
                if (task.State is DownloadState.Queued && _entries.TryGetValue(task.Id, out var entry) && entry.Intent is Intent.Wait) Authorize(entry);
            }
        }
    }

    public void Stop(DownloadTask task)
    {
        Run? run;
        lock (_sync)
        {
            if (!_entries.TryGetValue(task.Id, out var entry)) return;
            run = Withdraw(entry);
        }
        run?.Cancel();
    }

    public void StopAll() => StopEverything();

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        // A download that is only waiting has no process, and Withdraw keeps it from starting.
        await Task.WhenAll(StopEverything().Select(run => run.Ended)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public bool TryHoldForInstall()
    {
        lock (_sync)
        {
            if (!AcceptsWork || CountUnfinished() > 0) return false;
            _held = true;
            return true;
        }
    }

    public void ReleaseHold()
    {
        lock (_sync) _held = false;
    }

    public Task<IReadOnlyList<string>> DiscardRetryFilesAsync()
    {
        lock (_sync)
        {
            if (!_held) throw new InvalidOperationException("Files kept for a retry can only be deleted while the queue is held.");
        }
        return _executor.DiscardAllAsync();
    }

    public Task<IReadOnlyList<string>> ShutDownAsync()
    {
        // Ending process trees takes a moment, so it does not happen on the caller's UI thread.
        lock (_sync) return _shutdown ??= Task.Run(ShutDownCoreAsync);
    }

    public void Retry(DownloadTask task)
    {
        lock (_sync)
        {
            if (!AcceptsWork || task.State is not (DownloadState.Failed or DownloadState.Cancelled) || !_entries.TryGetValue(task.Id, out var entry)) return;

            // The earlier run can still be closing, or have updates on their way to the UI thread.
            entry.Latest?.Supersede();
            task.ErrorMessage = string.Empty;
            task.ProgressPercent = 0;
            task.IsProgressIndeterminate = false;
            task.DownloadSpeed = string.Empty;
            task.Eta = string.Empty;
            task.CurrentOperation = string.Empty;
            task.StatusText = "Queued";
            task.State = DownloadState.Queued;
            // Last, because the new run can start at once and report its own progress.
            Authorize(entry);
        }
    }

    public void RetryAllFailed()
    {
        foreach (var task in _downloads.Where(item => item.State is DownloadState.Failed).ToArray())
        {
            Retry(task);
        }
    }

    public void Remove(DownloadTask task) => Forget(task);

    public void ClearCompleted()
    {
        foreach (var task in _downloads.Where(item => item.State is DownloadState.Completed or DownloadState.Cancelled).ToArray())
        {
            Forget(task);
        }
    }

    public void ClearFailed()
    {
        foreach (var task in _downloads.Where(item => item.State is DownloadState.Failed).ToArray())
        {
            Forget(task);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_settingsSync) _observedSettings.PropertyChanged -= OnSettingsPropertyChanged;
        if (_settingsService is ISettingsChangeNotifier notifier) notifier.CurrentChanged -= OnSettingsReplaced;
        if (_window is not null) _window.Shown -= OnWindowShown;
        await ShutDownAsync().ConfigureAwait(false);
    }

    private void OnWindowShown(object? sender, EventArgs args)
    {
        Run[] runs;
        lock (_sync) runs = _running.ToArray();
        foreach (var run in runs) run.ShowKeptProgress();
    }

    private async Task<IReadOnlyList<string>> ShutDownCoreAsync()
    {
        // Nothing can start from here on, because ShutDownAsync closed the queue.
        Task[] runs;
        lock (_sync) runs = _running.Select(run => run.Ended).ToArray();
        try
        {
            // One limit for everything: a download can also block the thread that cancels it,
            // or the dispatcher that started it. Cancelling this cancels every run, because
            // their tokens are linked to it. What the user sees is left alone here: it
            // belongs to the UI thread, and the window is closing.
            await Task.WhenAll([_lifetime.CancelAsync(), IgnoreCancellationAsync(_dispatcherTask), .. runs]).WaitAsync(ShutdownTimeout).ConfigureAwait(false);
            _lifetime.Dispose();
        }
        catch (TimeoutException)
        {
            // Some run has not ended, so its files are not touched. RunAsync discards them
            // when it does. The rest is deleted now.
        }
        return await _executor.DiscardAllAsync().ConfigureAwait(false);
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Takes a download out of the queue, stopping it first when it is running.</summary>
    private void Forget(DownloadTask task)
    {
        Run? run = null;
        var active = false;
        lock (_sync)
        {
            if (_entries.TryGetValue(task.Id, out var entry))
            {
                run = Withdraw(entry);
                active = entry.Active is not null;
                _entries.Remove(task.Id);
            }
        }
        run?.Cancel();
        task.PropertyChanged -= OnTaskPropertyChanged;
        _downloads.Remove(task);
        // A download that is still closing is discarded by RunAsync when it ends.
        if (!active) _ = _executor.DiscardAsync(task);
        SignalActivity();
    }

    private Run[] StopEverything()
    {
        Run[] runs;
        lock (_sync)
        {
            // Withdraw everything before cancelling anything: cancelling a run frees its
            // slot, and the dispatcher may hand it to a waiting download at once.
            foreach (var entry in _entries.Values.ToArray()) Withdraw(entry);
            runs = _running.ToArray();
        }
        foreach (var run in runs) run.Cancel();
        return runs;
    }

    /// <summary>
    /// Takes back the permission to start and returns the run to cancel, if there is one.
    /// A run shows how it ended itself. A download without one is shown as cancelled here.
    /// </summary>
    private static Run? Withdraw(Entry entry)
    {
        entry.Intent = Intent.None;
        if (entry.Task.State is DownloadState.Queued && entry.Active is not { IsSuperseded: false })
        {
            entry.Task.StatusText = "Cancelled";
            entry.Task.State = DownloadState.Cancelled;
        }
        return entry.Active;
    }

    /// <summary>
    /// Allows one run. Only a new download that starts at once, Start, and Retry do this.
    /// While an earlier run is still closing, <see cref="Release"/> schedules it afterwards.
    /// Reading an album transfers no media, so it takes no slot and starts at once. The tool
    /// that it runs still waits for its turn with other Bunkr requests.
    /// </summary>
    private void Authorize(Entry entry)
    {
        entry.Intent = Intent.Start;
        if (entry.IsScheduled) return;
        entry.IsScheduled = true;
        if (entry.Task.Request.Provider is DownloadProvider.BunkrAlbum)
        {
            var run = Begin(entry, _lifetime.Token, hasSlot: false);
            _ = Task.Run(() => RunAsync(entry, run));
            return;
        }
        _waiting.Add(entry);
        _work.TrySetResult();
    }

    /// <summary>A run of this entry has ended. It is scheduled again only if a start was authorized meanwhile.</summary>
    private void Release(Entry entry)
    {
        entry.IsScheduled = false;
        if (entry.Intent is Intent.Start && _shutdown is null) Authorize(entry);
    }

    private bool AcceptsWork => !_held && _shutdown is null;

    private int CountUnfinished()
    {
        var closing = _running.Count(run => !_entries.ContainsKey(run.Task.Id));
        return closing + _entries.Values.Count(entry => entry.Active is not null || entry.Intent is Intent.Start ||
            (entry.Intent is Intent.Wait && entry.Task.State is not (DownloadState.Completed or DownloadState.Failed or DownloadState.Cancelled)));
    }

    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(DownloadTask.State)) SignalActivity();
    }

    private void SignalActivity() => Interlocked.Exchange(ref _activity, NewSignal()).TrySetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task DispatchAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            // A slot is only asked for when something can use it.
            await WaitForWorkAsync(cancellationToken).ConfigureAwait(false);
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            // Waiting for a slot can take as long as another download, so a Stop, Remove, or
            // Stop All issued meanwhile is honoured instead of starting a cancelled download.
            if (TryBegin(cancellationToken) is { } run) _ = RunAsync(run.Entry, run);
            else _slots.Release();
        }
    }

    private async Task WaitForWorkAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task work;
            bool skipped, found;
            lock (_sync)
            {
                skipped = SkipWithdrawn();
                found = FindNext() is not null;
                if (_work.Task.IsCompleted) _work = NewSignal();
                work = _work.Task;
            }
            if (skipped) SignalActivity();
            if (found) return;
            await work.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Drops downloads that were stopped or removed while they waited.</summary>
    private bool SkipWithdrawn()
    {
        if (_waiting.TrueForAll(entry => entry.Intent is Intent.Start)) return false;
        foreach (var entry in _waiting.Where(entry => entry.Intent is not Intent.Start)) entry.IsScheduled = false;
        _waiting.RemoveAll(entry => !entry.IsScheduled);
        return true;
    }

    /// <summary>
    /// The first download that can start now. A Bunkr download is passed over while another one runs.
    /// One from a site that has <see cref="MediaSite.PreferredConcurrency"/> downloads running lets those
    /// from other sites go first, but it never leaves a slot empty: the user decides how many run. The
    /// downloads of each site always start in their own order.
    /// </summary>
    private Entry? FindNext()
    {
        if (_shutdown is not null) return null;
        var busy = _running.Where(run => run.HasSlot && run.Entry.Site.Length > 0).GroupBy(run => run.Entry.Site)
            .Where(site => site.Count() >= MediaSite.PreferredConcurrency).Select(site => site.Key).ToArray();
        Entry? next = null;
        foreach (var entry in _waiting)
        {
            if (entry.Intent is not Intent.Start || (_runningBunkr is not null && IsBunkr(entry))) continue;
            if (!busy.Contains(entry.Site)) return entry;
            next ??= entry;
        }
        return next;
    }

    private static bool IsBunkr(Entry entry) => entry.Task.Request.Provider is DownloadProvider.Bunkr;

    /// <summary>Uses up the permission to start, so that nothing but a new one can run the download again.</summary>
    private Run? TryBegin(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (FindNext() is not { } entry) return null;
            _waiting.Remove(entry);
            var run = Begin(entry, cancellationToken, hasSlot: true);
            if (IsBunkr(entry)) _runningBunkr = run;
            return run;
        }
    }

    private Run Begin(Entry entry, CancellationToken cancellationToken, bool hasSlot)
    {
        entry.Intent = Intent.None;
        var run = new Run(entry, _dispatcher, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken), hasSlot, _window);
        entry.Active = entry.Latest = run;
        _running.Add(run);
        return run;
    }

    private async Task RunAsync(Entry entry, Run run)
    {
        var task = entry.Task;
        try
        {
            await _executor.ExecuteAsync(task, run, run.Token).ConfigureAwait(false);
            if (task.Listing is { } listing)
            {
                task.Listing = null;
                // Part of the run, so that the queue never looks finished before the files are in it.
                var added = NewSignal();
                run.Enqueue(() => ReplaceAlbum(run, listing, added));
                await added.Task.WaitAsync(run.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
        {
            // The state comes last in both updates: the user can retry as soon as it shows.
            run.Enqueue(() =>
            {
                task.StatusText = "Cancelled";
                task.State = DownloadState.Cancelled;
            });
        }
        catch (Exception exception)
        {
            task.AppendLog(exception.Message, isError: true);
            run.Enqueue(() =>
            {
                task.StatusText = "Failed";
                task.ErrorMessage = exception.Message;
                task.State = DownloadState.Failed;
            });
        }
        finally
        {
            bool discard;
            lock (_sync)
            {
                entry.Active = null;
                if (ReferenceEquals(_runningBunkr, run))
                {
                    _runningBunkr = null;
                    _work.TrySetResult();
                }
                // Nobody can retry it any more once it is removed or the app is closing.
                discard = !_entries.ContainsKey(task.Id) || _shutdown is not null;
                // It still counts as unfinished until its files are gone.
                if (!discard) _running.Remove(run);
                Release(entry);
            }
            if (run.HasSlot) _slots.Release();
            try
            {
                if (discard) await _executor.DiscardAsync(task).ConfigureAwait(false);
            }
            finally
            {
                lock (_sync) _running.Remove(run);
                run.End();
                SignalActivity();
            }
        }
    }

    /// <summary>
    /// Puts the files of an album in its place and starts them. The album only stays when there is
    /// something to say about it. Runs on the UI thread, like everything that stops a download.
    /// </summary>
    private void ReplaceAlbum(Run run, BunkrAlbumFiles listing, TaskCompletionSource added)
    {
        // It was stopped or removed after its list was read. The run shows that itself.
        if (run.Token.IsCancellationRequested) return;
        try
        {
            var album = run.Task;
            var known = new BunkrFileSet();
            // The same for every file of the album. A file that goes to another folder is another download.
            var folder = listing.Files.Count > 0 ? TitleFolder.NameOf(listing.Files[0]) : null;
            foreach (var task in _downloads)
            {
                if (task.State is not (DownloadState.Failed or DownloadState.Cancelled) && task.Request.BunkrFile is { } file &&
                    task.OutputDirectory.Equals(album.OutputDirectory, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(TitleFolder.NameOf(task.Request), folder, StringComparison.OrdinalIgnoreCase)) known.Add(BunkrFileIdentity.Of(file));
            }

            var files = listing.Files.Where(request => known.Add(BunkrFileIdentity.Of(request.BunkrFile!))).ToArray();
            foreach (var request in files) Enqueue(request, request.BunkrFile!.Name);

            var problem = listing.Problem.Length == 0 && files.Length == 0 ? "Every file of this album is already in the list." : listing.Problem;
            if (problem.Length > 0)
            {
                album.StatusText = "Failed";
                album.ErrorMessage = problem;
                album.State = DownloadState.Failed;
            }
            else if (listing.Skipped > 0)
            {
                // The album stays to say what it left out on purpose. That is not a failure, so nothing is to retry.
                album.CurrentOperation = string.Empty;
                album.IsProgressIndeterminate = false;
                album.ProgressPercent = 100;
                album.ErrorMessage = string.Empty;
                album.StatusText = listing.SkippedText(files.Length);
                album.AppendLog(album.StatusText);
                album.CompletedAt = DateTimeOffset.UtcNow;
                album.State = DownloadState.Completed;
            }
            else
            {
                // Not with Forget, which would cancel the run that is doing this.
                lock (_sync) _entries.Remove(album.Id);
                album.PropertyChanged -= OnTaskPropertyChanged;
                _downloads.Remove(album);
                SignalActivity();
            }
            added.TrySetResult();
        }
        catch (Exception exception)
        {
            added.TrySetException(exception);
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(AppSettings.MaximumSimultaneousDownloads) && sender is AppSettings settings)
            _slots.SetLimit(ClampConcurrency(settings.MaximumSimultaneousDownloads));
    }

    private void OnSettingsReplaced(object? sender, EventArgs args)
    {
        AppSettings current;
        lock (_settingsSync)
        {
            current = _settingsService.Current;
            if (ReferenceEquals(current, _observedSettings)) return;
            _observedSettings.PropertyChanged -= OnSettingsPropertyChanged;
            _observedSettings = current;
            _observedSettings.PropertyChanged += OnSettingsPropertyChanged;
        }
        _slots.SetLimit(ClampConcurrency(current.MaximumSimultaneousDownloads));
    }

    private static int ClampConcurrency(int value) => Math.Clamp(value, 1, 8);

    private enum Intent
    {
        /// <summary>Nothing to start: the download has started, ended, or was stopped.</summary>
        None,
        /// <summary>Queued by hand. It starts when the user starts the queue.</summary>
        Wait,
        /// <summary>One run is authorized and has not started yet.</summary>
        Start,
    }

    private sealed class Entry(DownloadTask task)
    {
        public DownloadTask Task { get; } = task;
        /// <summary>Empty for Bunkr, which has its own rule.</summary>
        public string Site { get; } = task.Request.Provider is DownloadProvider.YtDlp ? MediaSite.KeyOf(task.Url) : string.Empty;
        public Intent Intent { get; set; } = Intent.Wait;
        /// <summary>Waiting to start, or running. Keeps a download from being scheduled twice.</summary>
        public bool IsScheduled { get; set; }
        /// <summary>The run whose process has not ended yet.</summary>
        public Run? Active { get; set; }
        /// <summary>The most recent run, whose updates may still be on their way to the UI thread.</summary>
        public Run? Latest { get; set; }
    }

    /// <summary>One execution of a download. Its updates are dropped once a retry replaces it.</summary>
    private sealed class Run(Entry entry, IUiDispatcher dispatcher, CancellationTokenSource cancellation, bool hasSlot, WindowVisibility? window) : IUiDispatcher
    {
        // Guards _progress, and keeps updates in order while one is handed to the UI thread.
        private readonly object _progressSync = new();
        // The latest progress until it is shown. Newer progress takes its place.
        private Progress? _progress;
        private readonly TaskCompletionSource _ended = NewSignal();
        private volatile bool _superseded;

        public Entry Entry { get; } = entry;
        public DownloadTask Task => Entry.Task;
        public CancellationToken Token { get; } = cancellation.Token;
        public bool HasSlot { get; } = hasSlot;
        public bool IsSuperseded => _superseded;
        /// <summary>Completes when the process has ended and the queue has finished with the run. It never fails.</summary>
        public Task Ended => _ended.Task;

        public void Supersede() => _superseded = true;

        public void Enqueue(Action action)
        {
            lock (_progressSync)
            {
                // Progress that was kept belongs before this, or it could undo how the download ended.
                var kept = _progress is { IsPosted: false } progress ? progress.Update : null;
                _progress = null;
                Send(() =>
                {
                    if (!_superseded) kept?.Invoke();
                    if (!_superseded) action();
                });
            }
        }

        public void Post(Action action) => dispatcher.Post(action);

        public void EnqueueProgress(Action update)
        {
            lock (_progressSync)
            {
                if (_progress is null) _progress = new Progress(update);
                else _progress.Update = update;
                PostProgress();
            }
        }

        /// <summary>Shows what was kept while the window was hidden.</summary>
        public void ShowKeptProgress()
        {
            lock (_progressSync) PostProgress();
        }

        private void PostProgress()
        {
            if (_progress is not { IsPosted: false } progress || window is { IsVisible: false }) return;
            progress.IsPosted = true;
            Send(() =>
            {
                Action update;
                lock (_progressSync)
                {
                    if (ReferenceEquals(_progress, progress)) _progress = null;
                    update = progress.Update;
                }
                if (!_superseded) update();
            });
        }

        private void Send(Action action)
        {
            try
            {
                // Never at once on the UI thread, because the caller holds a lock.
                dispatcher.Post(action);
            }
            catch (UiDispatcherShutdownException)
            {
                // The window is gone, so there is nothing left to show the update on.
            }
        }

        public void Cancel()
        {
            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run ended between taking it from the queue and cancelling it.
            }
        }

        public void End()
        {
            cancellation.Dispose();
            _ended.TrySetResult();
        }

        private sealed class Progress(Action update)
        {
            public Action Update { get; set; } = update;
            public bool IsPosted { get; set; }
        }
    }
}
