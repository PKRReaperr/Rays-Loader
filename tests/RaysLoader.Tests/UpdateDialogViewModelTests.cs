using RaysLoader.Models;
using RaysLoader.Preview;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

/// <summary>Covers the states of the update window over the real install coordinator and download queue.</summary>
public sealed class UpdateDialogViewModelTests
{
    private readonly FakeUpdateService _updates = new();
    private readonly StubSettingsService _settings = new();
    private readonly FakeTime _time = new();
    private readonly DownloadQueueService _queue;
    private readonly UpdateInstallCoordinator _install;
    private readonly UpdateDialogViewModel _viewModel;
    private readonly List<UpdateDialogState> _states = [];

    public UpdateDialogViewModelTests()
    {
        // Reports progress in order and at once, as the UI thread does between two steps.
        SynchronizationContext.SetSynchronizationContext(new InlineContext());
        _queue = new DownloadQueueService(new IdleExecutor(), _settings, new ImmediateUiDispatcher());
        _install = new UpdateInstallCoordinator(_updates, _queue);
        _viewModel = Create();
        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(UpdateDialogViewModel.State)) _states.Add(_viewModel.State);
        };
    }

    private UpdateDialogViewModel Create() => new(_updates, _install, _settings, "Ray's Loader DEV", "DEV", _time);

    [Fact]
    public async Task ShowsTheVersionsTheSizeAndTheNotesOfAnUpdate()
    {
        _updates.Next = Update(2, "## New\n- Thing");

        await _viewModel.CheckAsync();

        Assert.Equal([UpdateDialogState.Checking, UpdateDialogState.Available], _states);
        Assert.True(_viewModel.ShowsUpdate);
        Assert.Equal(("1.0.0", "1.2.0", "DEV", "2 KB"), (_viewModel.CurrentVersionText, _viewModel.AvailableVersionText, _viewModel.ChannelName, _viewModel.SizeText));
        Assert.Equal(("Update now", "Remind me later"), (_viewModel.PrimaryButtonText, _viewModel.CloseButtonText));
        Assert.Equal(2, _viewModel.ReleaseNotes.Blocks.Count);
        Assert.Equal(0, _updates.Downloads);

        // The notes follow a newer update.
        _updates.Next = Update(3, "Other");
        await _viewModel.CheckAsync();
        Assert.Single(_viewModel.ReleaseNotes.Blocks);
    }

    [Fact]
    public async Task SaysWhenTheAppIsCurrent()
    {
        await _viewModel.CheckAsync();

        Assert.Equal(UpdateDialogState.Current, _viewModel.State);
        Assert.False(_viewModel.ShowsUpdate);
        Assert.False(_viewModel.ShouldPrompt);
        Assert.Equal((string.Empty, "Close"), (_viewModel.PrimaryButtonText, _viewModel.CloseButtonText));
    }

    [Fact]
    public async Task AFailedCheckCanBeRepeated()
    {
        _updates.CheckError = new HttpRequestException("offline");
        await _viewModel.CheckAsync();
        Assert.Equal((UpdateDialogState.Failed, "offline", "Try again"), (_viewModel.State, _viewModel.ErrorMessage, _viewModel.PrimaryButtonText));
        Assert.False(_viewModel.ShowsUpdate);

        _updates.CheckError = null;
        _updates.Next = Update(2);
        await _viewModel.RetryAsync();

        Assert.Equal((UpdateDialogState.Available, string.Empty), (_viewModel.State, _viewModel.ErrorMessage));
        Assert.Equal(0, _updates.Downloads);
    }

    [Fact]
    public async Task ATimeoutIsAFailureAndNotACancellation()
    {
        _updates.CheckError = new TaskCanceledException("late", new TimeoutException());
        await _viewModel.CheckAsync();
        Assert.Equal(UpdateDialogState.Failed, _viewModel.State);

        // The service stops its own work when the app closes.
        _updates.CheckError = new OperationCanceledException();
        await _viewModel.CheckAsync();
        Assert.Equal(UpdateDialogState.Idle, _viewModel.State);
    }

    [Fact]
    public async Task ASecondCheckJoinsTheFirst()
    {
        _updates.Next = Update(2);
        _updates.Gate = new TaskCompletionSource();
        var first = _viewModel.CheckAsync();
        await _viewModel.CheckAsync();
        Assert.Equal(UpdateDialogState.Checking, _viewModel.State);

        _updates.Gate.SetResult();
        await first;

        Assert.Equal(1, _updates.Checks);
        Assert.Equal(UpdateDialogState.Available, _viewModel.State);
    }

    [Fact]
    public async Task ACancelledCheckDoesNotReportItsLateResult()
    {
        _updates.Next = Update(2);
        _updates.Gate = new TaskCompletionSource();
        _updates.IgnoresCancellation = true;
        var check = _viewModel.CheckAsync();

        _viewModel.Dismiss();
        Assert.Equal(UpdateDialogState.Idle, _viewModel.State);
        _updates.Gate.SetResult();
        await check;

        Assert.Equal(UpdateDialogState.Idle, _viewModel.State);
        Assert.Null(_viewModel.Update);
        Assert.Null(_settings.Current.SnoozedUpdateUntil);
    }

    [Fact]
    public async Task DownloadsShowBytesThenVerificationAndThenWaitForTheUser()
    {
        await FindAsync();
        _updates.Gate = new TaskCompletionSource();
        var download = _viewModel.DownloadAsync();
        Assert.Equal((UpdateDialogState.Downloading, "Cancel"), (_viewModel.State, _viewModel.CloseButtonText));

        _updates.Progress!.Report(50);
        Assert.Equal("1 KB of 2 KB (50%)", _viewModel.ProgressText);
        _updates.Progress.Report(100);
        Assert.Equal(UpdateDialogState.Verifying, _viewModel.State);

        _updates.Gate.SetResult();
        await download;
        Assert.Equal(("Restart and install", "Install later"), (_viewModel.PrimaryButtonText, _viewModel.CloseButtonText));
        Assert.Equal(0, _updates.Launches);

        // A report that arrives late changes nothing.
        _updates.Progress.Report(100);
        Assert.Equal(UpdateDialogState.Ready, _viewModel.State);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(100)]
    public async Task CancellingADownloadOffersTheUpdateAgain(double progress)
    {
        await FindAsync();
        _updates.Gate = new TaskCompletionSource();
        var download = _viewModel.DownloadAsync();
        _updates.Progress!.Report(progress);

        _viewModel.Dismiss();
        await download;

        Assert.True(_updates.LastToken.IsCancellationRequested);
        Assert.Equal(UpdateDialogState.Available, _viewModel.State);
        Assert.Null(_settings.Current.SnoozedUpdateUntil);

        _updates.Gate = null;
        await _viewModel.DownloadAsync();
        Assert.Equal(UpdateDialogState.Ready, _viewModel.State);
    }

    [Fact]
    public async Task RetryingADownloadChecksTheReleaseFirst()
    {
        await FindAsync();
        _updates.DownloadError = new InvalidDataException("The installer failed SHA-256 verification.");
        await _viewModel.DownloadAsync();
        Assert.Equal(UpdateDialogState.Failed, _viewModel.State);
        Assert.True(_viewModel.ShowsUpdate);
        Assert.Contains("SHA-256", _viewModel.ErrorMessage);

        // The same release continues, and one that was replaced is shown before anything is downloaded.
        await _viewModel.RetryAsync();
        Assert.Equal((2, 2, UpdateDialogState.Failed), (_updates.Checks, _updates.Downloads, _viewModel.State));
        _updates.DownloadError = null;
        _updates.Next = Update(3);
        await _viewModel.RetryAsync();
        Assert.Equal((3, 2, UpdateDialogState.Available, "1.3.0"), (_updates.Checks, _updates.Downloads, _viewModel.State, _viewModel.AvailableVersionText));
    }

    [Fact]
    public async Task InstallsOnlyTheVerifiedInstallerWhenAsked()
    {
        await FindAsync();
        await _viewModel.InstallAsync();
        Assert.Equal(0, _updates.Launches);

        await _viewModel.DownloadAsync();
        await _viewModel.InstallAsync();

        Assert.Equal(1, _updates.Launches);
        Assert.Equal((_updates.Next, "verified.exe"), _updates.Launched);
        Assert.Equal(UpdateInstallState.Launched, _install.State);
    }

    [Fact]
    public async Task UnfinishedDownloadsAreAskedAboutAndCancellingKeepsTheInstaller()
    {
        var task = _queue.Enqueue(new DownloadRequest { Url = "https://example.com/one", OutputDirectory = Path.GetTempPath() }, startImmediately: false);
        var asked = 0;
        _install.ChooseAsync = unfinished =>
        {
            asked = unfinished;
            return Task.FromResult(UpdateInstallChoice.Cancel);
        };
        await FindAsync();
        await _viewModel.DownloadAsync();

        await _viewModel.InstallAsync();

        Assert.Equal((1, 0, DownloadState.Queued), (asked, _updates.Launches, task.State));
        Assert.Equal(UpdateDialogState.Ready, _viewModel.State);
    }

    [Fact]
    public async Task AWaitingInstallationIsNotStartedTwiceOrPrompted()
    {
        _queue.Enqueue(new DownloadRequest { Url = "https://example.com/one", OutputDirectory = Path.GetTempPath() }, startImmediately: false);
        await FindAsync();
        Assert.True(_viewModel.ShouldPrompt);
        await _viewModel.DownloadAsync();
        await _viewModel.InstallAsync();
        Assert.Equal(UpdateInstallState.Waiting, _install.State);

        await _viewModel.InstallAsync();
        await _viewModel.DownloadAsync();

        Assert.False(_viewModel.ShouldPrompt);
        Assert.Equal((1, 0), (_updates.Downloads, _updates.Launches));
        _install.Cancel();
    }

    [Fact]
    public async Task AnInstallerThatDoesNotStartIsDownloadedAndVerifiedAgain()
    {
        await FindAsync();
        await _viewModel.DownloadAsync();
        _updates.LaunchError = new InvalidDataException("changed");
        await _viewModel.InstallAsync();
        Assert.Equal(UpdateDialogState.Failed, _viewModel.State);
        Assert.Contains("changed", _viewModel.ErrorMessage);

        await _viewModel.RetryAsync();
        Assert.Equal((UpdateDialogState.Ready, 2), (_viewModel.State, _updates.Downloads));
    }

    [Fact]
    public async Task RemindMeLaterIsForOneVersionAndOneDay()
    {
        await FindAsync();
        Assert.True(_viewModel.ShouldPrompt);

        _viewModel.Dismiss();

        Assert.False(_viewModel.ShouldPrompt);
        _time.Now += TimeSpan.FromHours(23.9);
        // Also for the next start of the app.
        var restarted = Create();
        await restarted.CheckAsync();
        Assert.False(restarted.ShouldPrompt);
        _time.Now += TimeSpan.FromHours(0.2);
        Assert.True(restarted.ShouldPrompt);

        restarted.Dismiss();
        _updates.Next = Update(3);
        await restarted.CheckAsync();
        Assert.True(restarted.ShouldPrompt);
    }

    [Fact]
    public async Task AReminderDoesNotHideTheUpdateFromACheckOrTheInfoBar()
    {
        await FindAsync();
        _viewModel.Dismiss();

        _viewModel.Resume();
        Assert.Equal(UpdateDialogState.Available, _viewModel.State);
        await _viewModel.CheckAsync();
        Assert.Equal(UpdateDialogState.Available, _viewModel.State);
    }

    [Fact]
    public async Task InstallLaterKeepsTheInstallerForThisRun()
    {
        await FindAsync();
        await _viewModel.DownloadAsync();
        _viewModel.Dismiss();

        _viewModel.Resume();
        Assert.Equal(UpdateDialogState.Ready, _viewModel.State);
        await _viewModel.CheckAsync();
        Assert.Equal(UpdateDialogState.Ready, _viewModel.State);

        // A newer version needs its own installer.
        _updates.Next = Update(3);
        await _viewModel.CheckAsync();
        Assert.Equal(UpdateDialogState.Available, _viewModel.State);
    }

    [Fact]
    public async Task ResumeTakesOverWhatTheSettingsPageFound()
    {
        await FindAsync();
        _updates.Next = Update(3);
        await _updates.CheckForUpdateAsync();

        _viewModel.Resume();

        Assert.Equal("1.3.0", _viewModel.AvailableVersionText);
    }

    [Fact]
    public void AReminderFromAWrongClockIsIgnored()
    {
        var settings = new AppSettings();
        var version = new ReleaseVersion(1, 2, 0);
        UpdateReminder.Snooze(settings, version, _time.Now + TimeSpan.FromDays(400));
        Assert.False(UpdateReminder.IsSnoozed(settings, version, _time.Now));
    }

    [Fact]
    public async Task TheReminderIsSaved()
    {
        var directory = Path.Combine(Path.GetTempPath(), "RaysLoader.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var version = new ReleaseVersion(2026, 1116, 1830);
            var service = new SettingsService(directory, importLegacySettings: false);
            await service.LoadAsync();
            UpdateReminder.Snooze(service.Current, version, _time.Now);
            await service.SaveAsync(service.Current);

            var reloaded = await new SettingsService(directory, importLegacySettings: false).LoadAsync();

            Assert.True(UpdateReminder.IsSnoozed(reloaded, version, _time.Now + TimeSpan.FromHours(23)));
            Assert.False(UpdateReminder.IsSnoozed(reloaded, version, _time.Now + TimeSpan.FromHours(24)));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TheSettingsPageShowsWhatTheWindowFound()
    {
        using var settingsPage = new SettingsViewModel(_settings, _updates, new IdleTools(), new FakeGalleryDl(() => string.Empty), _install, new ImmediateUiDispatcher());
        Assert.False(settingsPage.CanDownloadUpdate);

        await FindAsync();
        settingsPage.RefreshAvailableUpdate();

        Assert.True(settingsPage.CanDownloadUpdate);
        Assert.Contains("1.2.0", settingsPage.UpdateStatus);
    }

    [Theory]
    [InlineData("--update-preview", null, UpdatePreviewScenario.Available)]
    [InlineData("--update-preview=download-error", "current", UpdatePreviewScenario.DownloadError)]
    [InlineData("--update-preview=other", null, null)]
    [InlineData("app.exe", "check-error", UpdatePreviewScenario.CheckError)]
    [InlineData("app.exe", "1", UpdatePreviewScenario.Available)]
    [InlineData("app.exe", "0", null)]
    [InlineData("app.exe", null, null)]
    public void ThePreviewHasToBeAskedFor(string argument, string? environment, UpdatePreviewScenario? expected) =>
        Assert.Equal(expected, UpdatePreviewService.ReadScenario([argument], environment));

    [Fact]
    public async Task ThePreviewGoesThroughEveryStepAndInstallsNothing()
    {
        using var preview = new UpdatePreviewService(UpdatePreviewScenario.DownloadError, TimeSpan.Zero);
        var install = new UpdateInstallCoordinator(preview, _queue);
        var viewModel = new UpdateDialogViewModel(preview, install, _settings, "Ray's Loader TEST", "Preview", _time);

        await viewModel.CheckAsync();
        Assert.False(viewModel.ReleaseNotes.IsTruncated);
        Assert.True(viewModel.ReleaseNotes.Blocks.Count > 30);
        await viewModel.DownloadAsync();
        Assert.Equal(UpdateDialogState.Failed, viewModel.State);
        await viewModel.RetryAsync();
        Assert.Equal(UpdateDialogState.Ready, viewModel.State);
        await viewModel.InstallAsync();

        Assert.Equal((UpdateDialogState.Failed, UpdateInstallState.Failed), (viewModel.State, install.State));
        Assert.Contains(UpdatePreviewService.InstallMessage, viewModel.ErrorMessage);
    }

    private async Task FindAsync()
    {
        _updates.Next = Update(2);
        await _viewModel.CheckAsync();
    }

    private static AppUpdate Update(int minor, string notes = "") => new(
        new ReleaseVersion(1, minor, 0), $"v1.{minor}.0", $"Ray's Loader 1.{minor}.0",
        new Uri("https://example.com/release"), new Uri("https://example.com/installer.exe"),
        $"RaysLoader-Setup-1.{minor}.0.exe", 2048, new string('A', 64), notes);

    private sealed class FakeUpdateService : IUpdateService
    {
        public AppUpdate? Next { get; set; }
        public Exception? CheckError { get; set; }
        public Exception? DownloadError { get; set; }
        public Exception? LaunchError { get; set; }
        public TaskCompletionSource? Gate { get; set; }
        public bool IgnoresCancellation { get; set; }
        public int Checks { get; private set; }
        public int Downloads { get; private set; }
        public int Launches { get; private set; }
        public (AppUpdate?, string) Launched { get; private set; }
        public IProgress<double>? Progress { get; private set; }
        public CancellationToken LastToken { get; private set; }
        public ReleaseVersion CurrentVersion { get; } = new(1, 0, 0);
        public AppUpdate? AvailableUpdate { get; private set; }
        public UpdateCleanupReport LastCleanupReport => UpdateCleanupReport.Empty;

        public async Task<AppUpdate?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            Checks++;
            await WaitAsync(cancellationToken);
            if (CheckError is not null) throw CheckError;
            return AvailableUpdate = Next;
        }

        public async Task<string> DownloadInstallerAsync(AppUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Downloads++;
            Progress = progress;
            await WaitAsync(cancellationToken);
            return DownloadError is null ? "verified.exe" : throw DownloadError;
        }

        public Task LaunchInstallerAsync(AppUpdate update, string installerPath, CancellationToken cancellationToken = default)
        {
            if (LaunchError is not null) throw LaunchError;
            Launches++;
            Launched = (update, installerPath);
            return Task.CompletedTask;
        }

        public UpdateCleanupReport CleanupManagedArtifacts() => UpdateCleanupReport.Empty;
        public void CancelActiveOperations() { }

        private async Task WaitAsync(CancellationToken cancellationToken)
        {
            LastToken = cancellationToken;
            if (Gate is not null) await Gate.Task.WaitAsync(IgnoresCancellation ? CancellationToken.None : cancellationToken);
        }
    }

    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => callback(state);
        public override SynchronizationContext CreateCopy() => this;
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class IdleExecutor : IDownloadExecutor
    {
        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class IdleTools : IToolMaintenanceService
    {
        public ToolHealthSnapshot? LastSnapshot => null;
        public string LastMessage => string.Empty;
        public Task<ToolHealthSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<YtDlpMaintenanceResult> CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel channel, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WaitForIdleAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
