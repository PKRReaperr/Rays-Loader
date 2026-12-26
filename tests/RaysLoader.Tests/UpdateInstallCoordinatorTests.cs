using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

/// <summary>Covers starting an app update while the real download queue has work in it.</summary>
public sealed class UpdateInstallCoordinatorTests : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly ControlledExecutor _executor = new();
    private readonly RecordingUpdateService _updates = new();
    private readonly DownloadQueueService _queue;
    private readonly UpdateInstallCoordinator _coordinator;
    private readonly List<int> _prompts = [];
    private UpdateInstallChoice _choice = UpdateInstallChoice.Cancel;
    private string? _prepareError;
    private int _launchedEvents;

    public UpdateInstallCoordinatorTests()
    {
        _queue = new DownloadQueueService(_executor, new StubSettingsService(), new ImmediateUiDispatcher());
        _coordinator = new UpdateInstallCoordinator(_updates, _queue, _ => Task.FromResult(_prepareError))
        {
            ChooseAsync = unfinished =>
            {
                _prompts.Add(unfinished);
                return Task.FromResult(_choice);
            },
        };
        _coordinator.InstallerLaunched += (_, _) => _launchedEvents++;
    }

    [Fact]
    public async Task AnEmptyQueueInstallsWithoutAsking()
    {
        await InstallAsync();

        Assert.Equal(UpdateInstallState.Launched, _coordinator.State);
        Assert.Equal(1, _updates.LaunchCount);
        Assert.Equal(1, _launchedEvents);
        Assert.Empty(_prompts);
    }

    [Fact]
    public async Task FinishedDownloadsDoNotBlockTheInstallation()
    {
        foreach (var state in new[] { DownloadState.Completed, DownloadState.Failed, DownloadState.Cancelled })
            _queue.Enqueue(Request(state.ToString()), startImmediately: false).State = state;

        await InstallAsync();

        Assert.Equal(1, _updates.LaunchCount);
        Assert.Empty(_prompts);
    }

    [Theory]
    [InlineData(DownloadState.Queued)]
    [InlineData(DownloadState.Preparing)]
    [InlineData(DownloadState.Analyzing)]
    [InlineData(DownloadState.Downloading)]
    [InlineData(DownloadState.Processing)]
    [InlineData(DownloadState.Paused)]
    public async Task UnfinishedWorkIsNeverInterruptedWithoutAChoice(DownloadState state)
    {
        var task = _queue.Enqueue(Request("one"), startImmediately: false);
        task.State = state;

        await InstallAsync();

        Assert.Equal(new[] { 1 }, _prompts);
        Assert.Equal(0, _updates.LaunchCount);
        Assert.Equal(state, task.State);
        Assert.Equal(UpdateInstallState.Idle, _coordinator.State);
        Assert.Equal(1, _queue.UnfinishedCount);
    }

    [Fact]
    public async Task CancellingTheInstallationLeavesARunningDownloadRunning()
    {
        var task = await StartAsync("running");

        await InstallAsync();

        Assert.False(_executor.WasCancelled(task));
        _executor.Finish(task);
        await WaitUntilAsync(() => task.State is DownloadState.Completed);
        Assert.Equal(0, _updates.LaunchCount);
        _queue.Enqueue(Request("still accepted"), startImmediately: false);
    }

    [Fact]
    public async Task WithoutAPromptTheInstallationWaitsInsteadOfStoppingDownloads()
    {
        _coordinator.ChooseAsync = null;
        var task = await StartAsync("running");

        await InstallAsync();

        Assert.Equal(UpdateInstallState.Waiting, _coordinator.State);
        Assert.False(_executor.WasCancelled(task));
    }

    [Fact]
    public async Task ADeferredInstallationWaitsForEveryDownloadIncludingNewOnes()
    {
        _choice = UpdateInstallChoice.AfterDownloads;
        var first = await StartAsync("first");
        await InstallAsync();
        Assert.True(_coordinator.IsPending);
        Assert.Contains("1 download", _coordinator.StatusMessage);

        var second = await StartAsync("second");
        _executor.Finish(first);
        await WaitUntilAsync(() => first.State is DownloadState.Completed && _queue.UnfinishedCount == 1);
        Assert.Equal(0, _updates.LaunchCount);
        Assert.False(_executor.WasCancelled(second));

        _executor.Finish(second);
        await WaitUntilAsync(() => _coordinator.State is UpdateInstallState.Launched);
        Assert.Equal(1, _updates.LaunchCount);
        Assert.Single(_prompts);
        Assert.Equal(DownloadState.Completed, second.State);
    }

    [Fact]
    public async Task ADeferredInstallationNeitherStartsNorDropsManuallyQueuedDownloads()
    {
        _choice = UpdateInstallChoice.AfterDownloads;
        var running = await StartAsync("running");
        var queued = _queue.Enqueue(Request("queued"), startImmediately: false);
        await InstallAsync();

        _executor.Finish(running);
        await WaitUntilAsync(() => _coordinator.StatusMessage.Contains("not started"));

        Assert.Equal(DownloadState.Queued, queued.State);
        Assert.Equal(1, _executor.StartCount);
        Assert.Equal(0, _updates.LaunchCount);

        _queue.Remove(queued);
        await WaitUntilAsync(() => _updates.LaunchCount == 1);
    }

    [Fact]
    public async Task ADeferredInstallationCanBeCancelledAndRequestedAgain()
    {
        _choice = UpdateInstallChoice.AfterDownloads;
        var running = await StartAsync("running");
        await InstallAsync();

        _coordinator.Cancel();
        await WaitUntilAsync(() => _coordinator.State is UpdateInstallState.Idle);
        _executor.Finish(running);
        await WaitUntilAsync(() => _queue.UnfinishedCount == 0);
        await Task.Delay(50);
        Assert.Equal(0, _updates.LaunchCount);

        await InstallAsync();
        Assert.Equal(1, _updates.LaunchCount);
    }

    [Fact]
    public async Task StopAndInstallWaitsUntilProcessesHaveEnded()
    {
        _choice = UpdateInstallChoice.StopDownloads;
        _executor.HoldCancellation = true;
        var running = await StartAsync("running");
        // Post-processing is unfinished work like any other.
        running.State = DownloadState.Processing;

        var install = InstallAsync();
        await WaitUntilAsync(() => _executor.WasCancelled(running));
        Assert.Equal(UpdateInstallState.Stopping, _coordinator.State);
        Assert.Equal(0, _updates.LaunchCount);

        _executor.ReleaseCancellation();
        await install.WaitAsync(Timeout);
        Assert.Equal(DownloadState.Cancelled, running.State);
        Assert.Equal(1, _updates.LaunchCount);
        Assert.Equal(0, _updates.UnfinishedAtLaunch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FoldersThatCouldNotBeDeletedAreReportedBeforeTheInstallerStarts(bool cancelledMeanwhile)
    {
        _executor.LeftBehind = ["C:\\Media\\.rays-clip-1"];
        var reports = new List<IReadOnlyList<string>>();
        _coordinator.ReportLeftBehindAsync = folders =>
        {
            Assert.Equal(0, _updates.LaunchCount);
            reports.Add(folders);
            if (cancelledMeanwhile) _coordinator.Cancel();
            return Task.CompletedTask;
        };

        await InstallAsync();

        Assert.Equal(_executor.LeftBehind, Assert.Single(reports));
        Assert.Equal(cancelledMeanwhile ? 0 : 1, _updates.LaunchCount);
        Assert.Equal(cancelledMeanwhile ? UpdateInstallState.Idle : UpdateInstallState.Launched, _coordinator.State);
    }

    [Fact]
    public async Task NothingIsReportedWhenEveryFolderIsGone()
    {
        _coordinator.ReportLeftBehindAsync = _ => throw new InvalidOperationException("There is nothing to report.");

        await InstallAsync();

        Assert.Equal(UpdateInstallState.Launched, _coordinator.State);
    }

    /// <summary>Closing the app gives up on a process after a while. That must never count as the process having ended.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInstallerIsNeverStartedWhileAProcessIsStillEnding(bool cancelled)
    {
        _choice = UpdateInstallChoice.StopDownloads;
        _executor.HoldCancellation = true;
        await using var queue = new DownloadQueueService(_executor, new StubSettingsService(), new ImmediateUiDispatcher()) { ShutdownTimeout = TimeSpan.FromMilliseconds(50) };
        var coordinator = new UpdateInstallCoordinator(_updates, queue) { ChooseAsync = _ => Task.FromResult(_choice) };
        var running = queue.Enqueue(Request("running"));
        await WaitUntilAsync(() => running.State is DownloadState.Downloading);
        var install = coordinator.InstallAsync(RecordingUpdateService.Update, "installer.exe");
        await WaitUntilAsync(() => _executor.WasCancelled(running));

        if (cancelled) coordinator.Cancel();
        else await queue.ShutDownAsync().WaitAsync(Timeout);
        Assert.Equal(1, queue.ActiveCount);
        Assert.Equal(0, _updates.LaunchCount);

        _choice = UpdateInstallChoice.Cancel;
        _executor.ReleaseCancellation();
        await install.WaitAsync(Timeout);
        Assert.Equal(UpdateInstallState.Idle, coordinator.State);
        Assert.Equal(0, _updates.LaunchCount);
    }

    [Fact]
    public async Task StopAndInstallDeletesRetryFilesAfterTheProcessesAndBeforeTheLaunch()
    {
        _choice = UpdateInstallChoice.StopDownloads;
        _executor.HoldCancellation = true;
        var running = await StartAsync("running");
        _updates.OnLaunch = () => Assert.Equal(1, _executor.DiscardAllCount);

        var install = InstallAsync();
        await WaitUntilAsync(() => _executor.WasCancelled(running));
        Assert.Equal(0, _executor.DiscardAllCount);
        _executor.ReleaseCancellation();
        await install.WaitAsync(Timeout);

        Assert.Equal(UpdateInstallState.Launched, _coordinator.State);
        Assert.Equal(1, _executor.DiscardAllCount);
        Assert.Equal(0, _executor.RunningAtDiscard);
    }

    [Fact]
    public async Task RetryFilesAreKeptWhileTheInstallationIsDeferredOrCancelled()
    {
        var stopped = _queue.Enqueue(Request("stopped"), startImmediately: false);
        _queue.Stop(stopped);
        var running = await StartAsync("running");

        await InstallAsync();
        Assert.Equal(UpdateInstallState.Idle, _coordinator.State);
        Assert.Equal(0, _executor.DiscardAllCount);

        _choice = UpdateInstallChoice.AfterDownloads;
        await InstallAsync();
        Assert.Equal(UpdateInstallState.Waiting, _coordinator.State);
        Assert.Equal(0, _executor.DiscardAllCount);
        _coordinator.Cancel();
        await WaitUntilAsync(() => _coordinator.State is UpdateInstallState.Idle);
        Assert.Equal(0, _executor.DiscardAllCount);

        await InstallAsync();
        _executor.Finish(running);
        await WaitUntilAsync(() => _coordinator.State is UpdateInstallState.Launched);
        Assert.Equal(1, _executor.DiscardAllCount);
    }

    [Fact]
    public async Task RetryFilesAreKeptWhenPreparingFails()
    {
        _prepareError = "The disk is full.";

        await InstallAsync();

        Assert.Equal(UpdateInstallState.Failed, _coordinator.State);
        Assert.Equal(0, _executor.DiscardAllCount);
    }

    [Fact]
    public async Task ADownloadCanStillBeRetriedWhenTheInstallerDoesNotStart()
    {
        var stopped = _queue.Enqueue(Request("stopped"), startImmediately: false);
        _queue.Stop(stopped);
        _updates.LaunchError = new System.ComponentModel.Win32Exception(1223, "The operation was canceled by the user.");

        await InstallAsync();
        Assert.Equal(UpdateInstallState.Failed, _coordinator.State);
        _queue.Retry(stopped);

        await WaitUntilAsync(() => stopped.State is DownloadState.Downloading);
        _executor.Finish(stopped);
    }

    [Fact]
    public async Task ADownloadAddedWhileStoppingIsAskedAboutInsteadOfStopped()
    {
        _choice = UpdateInstallChoice.StopDownloads;
        _executor.HoldCancellation = true;
        var running = await StartAsync("running");
        var install = InstallAsync();
        await WaitUntilAsync(() => _executor.WasCancelled(running));

        var added = _queue.Enqueue(Request("added"), startImmediately: false);
        _choice = UpdateInstallChoice.Cancel;
        _executor.ReleaseCancellation();
        await install.WaitAsync(Timeout);

        Assert.Equal(new[] { 1, 1 }, _prompts);
        Assert.Equal(DownloadState.Queued, added.State);
        Assert.Equal(0, _updates.LaunchCount);
    }

    [Fact]
    public async Task DownloadsCannotSlipInWhileTheInstallerIsVerifiedAndLaunched()
    {
        _updates.LaunchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var install = InstallAsync();
        await _updates.LaunchStarted.Task.WaitAsync(Timeout);

        Assert.Throws<InvalidOperationException>(() => _queue.Enqueue(Request("late")));

        _updates.LaunchGate.SetResult();
        await install.WaitAsync(Timeout);
        Assert.Empty(_queue.Downloads);
    }

    [Fact]
    public async Task RepeatedRequestsLaunchTheInstallerOnce()
    {
        _updates.LaunchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = InstallAsync();
        var second = InstallAsync();
        await second.WaitAsync(Timeout);
        _updates.LaunchGate.SetResult();
        await first.WaitAsync(Timeout);
        await InstallAsync();

        Assert.Equal(1, _updates.LaunchCount);
        Assert.Equal(1, _launchedEvents);
    }

    [Fact]
    public async Task AFailedVerificationReportsTheErrorAndReopensTheQueue()
    {
        _updates.LaunchError = new InvalidDataException("The installer checksum does not match.");

        await InstallAsync();

        Assert.Equal(UpdateInstallState.Failed, _coordinator.State);
        Assert.Contains("checksum", _coordinator.StatusMessage);
        Assert.Equal(0, _launchedEvents);
        _queue.Enqueue(Request("accepted again"), startImmediately: false);
    }

    [Fact]
    public async Task ADeferredInstallationAlsoReportsAFailedVerification()
    {
        _choice = UpdateInstallChoice.AfterDownloads;
        _updates.LaunchError = new InvalidDataException("The installer checksum does not match.");
        var running = await StartAsync("running");
        await InstallAsync();

        _executor.Finish(running);
        await WaitUntilAsync(() => _coordinator.State is UpdateInstallState.Failed);

        Assert.Contains("checksum", _coordinator.StatusMessage);
        Assert.Equal(0, _launchedEvents);
    }

    [Fact]
    public async Task UnsavedSettingsPreventTheLaunch()
    {
        _prepareError = "The disk is full.";

        await InstallAsync();

        Assert.Equal(0, _updates.LaunchCount);
        Assert.Equal(UpdateInstallState.Failed, _coordinator.State);
        Assert.Contains("The disk is full.", _coordinator.StatusMessage);
        Assert.True(_queue.TryHoldForInstall());
    }

    public enum Ending { Launched, PreparationFailed, LaunchFailed, Cancelled }

    /// <summary>Everything that could start gallery-dl's maintenance again tries to, while the settings are saved and while the installer starts.</summary>
    [Theory]
    [InlineData(Ending.Launched)]
    [InlineData(Ending.PreparationFailed)]
    [InlineData(Ending.LaunchFailed)]
    [InlineData(Ending.Cancelled)]
    public async Task ToolMaintenanceRestsUntilTheInstallerHasStartedOrFailed(Ending ending)
    {
        var root = Path.Combine(Path.GetTempPath(), "RaysLoader.Tests", Guid.NewGuid().ToString("N"));
        var tool = Path.Combine(root, "tools", "gallery-dl.exe");
        var codeberg = new FakeCodeberg();
        var processes = new FakeGalleryDlProcesses();
        var settings = new StubSettingsService { SettingsDirectory = root };
        var galleryDl = new GalleryDlMaintenanceService(
            processes, new ToolLocatorService([Path.GetDirectoryName(tool)!], () => null), settings, new BunkrRequestGate(),
            new GalleryDlReleaseSource(codeberg, new GalleryDlDownloadLimits(), (_, _) => Task.CompletedTask), Timeout, Timeout);
        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new UpdateInstallCoordinator(_updates, _queue, token =>
        {
            preparing.SetResult();
            return prepared.Task.WaitAsync(token);
        }, galleryDl.PauseAsync);
        _updates.LaunchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ending is Ending.LaunchFailed) _updates.LaunchError = new InvalidDataException("The installer checksum does not match.");
        try
        {
            // One is running already.
            var (asked, allow) = codeberg.Hold(codeberg.ExeUrl);
            var startup = galleryDl.UpdateAtStartupAsync();
            await asked.WaitAsync(Timeout);
            var install = coordinator.InstallAsync(RecordingUpdateService.Update, "installer.exe");
            await preparing.Task.WaitAsync(Timeout);
            allow.SetResult();
            await Assert.ThrowsAsync<GalleryDlException>(() => startup);
            var requests = codeberg.Requests.Count;

            await AssertRestingAsync();
            if (ending is Ending.PreparationFailed) prepared.SetResult("The disk is full.");
            else
            {
                prepared.SetResult(null);
                await _updates.LaunchStarted.Task.WaitAsync(Timeout);
                await AssertRestingAsync();
                if (ending is Ending.Cancelled) coordinator.Cancel();
                else _updates.LaunchGate.SetResult();
            }

            await install.WaitAsync(Timeout);
            Assert.Equal(ending is Ending.Launched, coordinator.State is UpdateInstallState.Launched);
            if (ending is Ending.Launched)
            {
                await AssertRestingAsync();
                await galleryDl.ShutDownAsync().WaitAsync(Timeout);
                await AssertRestingAsync();
            }
            else
            {
                Assert.Equal(tool, await galleryDl.EnsureAvailableAsync().WaitAsync(Timeout));
                Assert.Equal("1.32.23", (await galleryDl.CheckStatusAsync().WaitAsync(Timeout)).Version);
            }

            async Task AssertRestingAsync()
            {
                await Assert.ThrowsAsync<GalleryDlException>(() => galleryDl.CheckAndUpdateAsync());
                await Assert.ThrowsAsync<GalleryDlException>(() => galleryDl.CheckStatusAsync());
                Assert.Equal(string.Empty, await galleryDl.EnsureAvailableAsync());
                Assert.Equal(requests, codeberg.Requests.Count);
                Assert.Empty(processes.Requests);
                Assert.Empty(Directory.GetFileSystemEntries(Path.GetDirectoryName(tool)!));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WaitingForDownloadsDoesNotPauseTools()
    {
        var pauses = 0;
        var coordinator = new UpdateInstallCoordinator(_updates, _queue, pauseToolsAsync: _ =>
        {
            pauses++;
            return Task.FromResult<IDisposable>(new MemoryStream());
        });
        var running = await StartAsync("running");

        await coordinator.InstallAsync(RecordingUpdateService.Update, "installer.exe");
        Assert.Equal(UpdateInstallState.Waiting, coordinator.State);
        Assert.Equal(0, pauses);

        _executor.Finish(running);
        await WaitUntilAsync(() => coordinator.State is UpdateInstallState.Launched);
        Assert.Equal(1, pauses);
    }

    [Fact]
    public async Task ADeferredInstallationSurvivesLeavingTheSettingsPage()
    {
        _choice = UpdateInstallChoice.AfterDownloads;
        var running = await StartAsync("running");
        var viewModel = CreateSettings();
        await viewModel.DownloadAndInstallCommand.ExecuteAsync(null);
        Assert.False(viewModel.InstallerLaunched);
        Assert.False(viewModel.CanDownloadUpdate);
        Assert.True(viewModel.IsUpdateActive);
        Assert.Equal(_coordinator.StatusMessage, viewModel.UpdateStatus);

        viewModel.Dispose();
        using var reopened = CreateSettings();
        Assert.Equal(_coordinator.StatusMessage, reopened.UpdateStatus);
        Assert.True(reopened.CancelUpdateCommand.CanExecute(null));

        _executor.Finish(running);
        await WaitUntilAsync(() => _updates.LaunchCount == 1);
    }

    [Fact]
    public async Task TheSettingsPageCanCancelADeferredInstallation()
    {
        _choice = UpdateInstallChoice.AfterDownloads;
        await StartAsync("running");
        using var viewModel = CreateSettings();
        await viewModel.DownloadAndInstallCommand.ExecuteAsync(null);

        viewModel.CancelUpdateCommand.Execute(null);

        await WaitUntilAsync(() => !viewModel.IsUpdateActive);
        Assert.True(viewModel.CanDownloadUpdate);
        Assert.Equal("Update cancelled. The current installation was not changed.", viewModel.UpdateStatus);
    }

    public async ValueTask DisposeAsync()
    {
        _executor.ReleaseCancellation();
        await _queue.DisposeAsync();
    }

    private Task InstallAsync()
    {
        _updates.Queue = _queue;
        return _coordinator.InstallAsync(RecordingUpdateService.Update, "installer.exe");
    }

    private SettingsViewModel CreateSettings() => new(new StubSettingsService(), _updates, new StubToolMaintenanceService(), new FakeGalleryDl(() => string.Empty), _coordinator, new ImmediateUiDispatcher());

    private async Task<DownloadTask> StartAsync(string name)
    {
        var task = _queue.Enqueue(Request(name));
        await WaitUntilAsync(() => task.State is DownloadState.Downloading);
        return task;
    }

    private static DownloadRequest Request(string name) => new() { Url = $"https://example.test/{name}", OutputDirectory = "C:\\Media" };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private sealed class ControlledExecutor : IDownloadExecutor
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (TaskCompletionSource Finish, CancellationToken Token)> _runs = new();
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldCancellation { get; set; }
        public IReadOnlyList<string> LeftBehind { get; set; } = [];
        public int StartCount => _runs.Count;
        public int DiscardAllCount { get; private set; }
        public int RunningAtDiscard { get; private set; }
        private int _running;

        public Task<IReadOnlyList<string>> DiscardAllAsync()
        {
            DiscardAllCount++;
            RunningAtDiscard = Volatile.Read(ref _running);
            return Task.FromResult(LeftBehind);
        }

        public async Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken)
        {
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _runs[task.Id] = (finish, cancellationToken);
            Interlocked.Increment(ref _running);
            task.State = DownloadState.Downloading;
            try
            {
                await finish.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (HoldCancellation)
            {
                await _release.Task;
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
            task.State = DownloadState.Completed;
        }

        public void Finish(DownloadTask task) => _runs[task.Id].Finish.TrySetResult();
        public bool WasCancelled(DownloadTask task) => _runs[task.Id].Token.IsCancellationRequested;
        public void ReleaseCancellation() => _release.TrySetResult();
    }

    private sealed class RecordingUpdateService : IUpdateService
    {
        public static AppUpdate Update { get; } = new(
            new ReleaseVersion(1, 1, 0), "v1.1.0", "Ray's Loader 1.1.0",
            new Uri("https://example.com/releases/v1.1.0"), new Uri("https://example.com/installer.exe"),
            "RaysLoader-Setup-1.1.0.exe", 1, new string('A', 64), string.Empty);

        public DownloadQueueService? Queue { get; set; }
        public int LaunchCount { get; private set; }
        public int UnfinishedAtLaunch { get; private set; }
        public Exception? LaunchError { get; set; }
        public Action? OnLaunch { get; set; }
        public TaskCompletionSource? LaunchGate { get; set; }
        public TaskCompletionSource LaunchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReleaseVersion CurrentVersion { get; } = new(1, 0, 0);
        public AppUpdate? AvailableUpdate => Update;
        public UpdateCleanupReport LastCleanupReport => UpdateCleanupReport.Empty;
        public Task<AppUpdate?> CheckForUpdateAsync(CancellationToken cancellationToken = default) => Task.FromResult(AvailableUpdate);
        public Task<string> DownloadInstallerAsync(AppUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult("installer.exe");

        public async Task LaunchInstallerAsync(AppUpdate update, string installerPath, CancellationToken cancellationToken = default)
        {
            OnLaunch?.Invoke();
            LaunchStarted.TrySetResult();
            if (LaunchGate is not null) await LaunchGate.Task.WaitAsync(cancellationToken);
            if (LaunchError is not null) throw LaunchError;
            UnfinishedAtLaunch = Queue?.UnfinishedCount ?? 0;
            LaunchCount++;
        }

        public UpdateCleanupReport CleanupManagedArtifacts() => UpdateCleanupReport.Empty;
        public void CancelActiveOperations() { }
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new() { MaximumSimultaneousDownloads = 4 };
        public string SettingsDirectory { get; init; } = Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubToolMaintenanceService : IToolMaintenanceService
    {
        public ToolHealthSnapshot? LastSnapshot => null;
        public string LastMessage => string.Empty;
        public Task<ToolHealthSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<YtDlpMaintenanceResult> CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel channel, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WaitForIdleAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
