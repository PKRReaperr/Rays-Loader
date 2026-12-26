using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

public sealed class SettingsViewModelTests
{
    [Fact]
    public async Task CancelCommandCancelsActiveMetadataCheckAndPreventsOverlap()
    {
        var updates = new BlockingUpdateService(blockCheck: true, blockDownload: false);
        using var viewModel = CreateViewModel(updates);

        var operation = viewModel.CheckForUpdatesCommand.ExecuteAsync(null);
        await updates.OperationStarted.Task;

        Assert.True(viewModel.IsUpdateBusy);
        Assert.True(viewModel.CancelUpdateCommand.CanExecute(null));
        Assert.False(viewModel.CheckForUpdatesCommand.CanExecute(null));
        viewModel.CancelUpdateCommand.Execute(null);
        await operation;

        Assert.False(viewModel.IsUpdateBusy);
        Assert.Equal("Update check cancelled.", viewModel.UpdateStatus);
    }

    [Fact]
    public async Task DisposeCancelsActiveInstallerDownload()
    {
        var updates = new BlockingUpdateService(blockCheck: false, blockDownload: true);
        var viewModel = CreateViewModel(updates);

        var operation = viewModel.DownloadAndInstallCommand.ExecuteAsync(null);
        await updates.OperationStarted.Task;
        viewModel.Dispose();
        await operation;

        Assert.False(viewModel.InstallerLaunched);
        Assert.Equal("Update cancelled. The current installation was not changed.", viewModel.UpdateStatus);
    }

    [Fact]
    public async Task ResetForSetupRestoresFirstRunWalkthrough()
    {
        var settings = new StubSettingsService();
        settings.Current.HasCompletedOnboarding = true;
        using var viewModel = new SettingsViewModel(
            settings,
            new BlockingUpdateService(blockCheck: false, blockDownload: false),
            new StubToolMaintenanceService(),
            new FakeGalleryDl(() => string.Empty),
            TestUpdateInstall.Create(new BlockingUpdateService(blockCheck: false, blockDownload: false)),
            new ImmediateUiDispatcher());

        await viewModel.ResetForSetupAsync();

        Assert.False(settings.Current.HasCompletedOnboarding);
        Assert.Equal(1, settings.ResetCount);
        Assert.Contains("setup walkthrough", viewModel.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ToolStatusCheckDisplaysBackendVersions()
    {
        var tools = new StubToolMaintenanceService();
        using var viewModel = CreateViewModel(
            new BlockingUpdateService(blockCheck: false, blockDownload: false),
            tools);

        await viewModel.CheckToolStatusCommand.ExecuteAsync(null);

        Assert.Equal("yt-dlp: 2026.08.11.232958", viewModel.YtDlpVersionText);
        Assert.Contains("FFmpeg: 8.0", viewModel.FfmpegVersionText);
        Assert.Contains("node 22.14.0", viewModel.JavaScriptRuntimeText);
        Assert.StartsWith("The download engine is ready.", viewModel.ToolStatus);
    }

    [Fact]
    public async Task CancelToolCommandCancelsActiveBackendCheck()
    {
        var tools = new StubToolMaintenanceService(block: true);
        using var viewModel = CreateViewModel(
            new BlockingUpdateService(blockCheck: false, blockDownload: false),
            tools);

        var operation = viewModel.CheckToolStatusCommand.ExecuteAsync(null);
        await tools.OperationStarted.Task;
        Assert.True(viewModel.IsToolBusy);
        viewModel.CancelToolOperationCommand.Execute(null);
        await operation;

        Assert.False(viewModel.IsToolBusy);
        Assert.Equal("Tool details refresh cancelled.", viewModel.ToolStatus);
    }

    [Fact]
    public void GalleryDlShowsWhatIsAlreadyKnown()
    {
        using var unknown = CreateGalleryDlViewModel(new FakeGalleryDl(() => string.Empty));
        using var known = CreateGalleryDlViewModel(new FakeGalleryDl(() => string.Empty) { LastSnapshot = GalleryDl("1.32.9"), LastMessage = "Known message" });

        Assert.Equal("gallery-dl: Not checked", unknown.GalleryDlVersionText);
        Assert.Equal("gallery-dl: 1.32.9", known.GalleryDlVersionText);
        Assert.Contains("Managed by Ray's Loader", known.GalleryDlSourceText);
        Assert.Equal("Known message", known.GalleryDlStatus);
    }

    [Fact]
    public async Task GalleryDlCanBeCheckedAndUpdated()
    {
        var galleryDl = new FakeGalleryDl(() => string.Empty) { LastMessage = "Checked message" };
        galleryDl.Check = _ => Task.FromResult(GalleryDl("1.32.9"));
        galleryDl.Update = _ => Task.FromResult(new GalleryDlMaintenanceResult(GalleryDl("1.32.23"), true, "Updated message"));
        using var viewModel = CreateGalleryDlViewModel(galleryDl);

        await viewModel.CheckGalleryDlStatusCommand.ExecuteAsync(null);
        Assert.Equal(("gallery-dl: 1.32.9", "Checked message"), (viewModel.GalleryDlVersionText, viewModel.GalleryDlStatus));

        await viewModel.UpdateGalleryDlCommand.ExecuteAsync(null);
        Assert.Equal(("gallery-dl: 1.32.23", "Updated message"), (viewModel.GalleryDlVersionText, viewModel.GalleryDlStatus));
        Assert.False(viewModel.IsGalleryDlBusy);
    }

    [Fact]
    public async Task AFailedGalleryDlUpdateSaysWhyAndCanBeRepeated()
    {
        var galleryDl = new FakeGalleryDl(() => string.Empty) { LastSnapshot = GalleryDl("1.32.9") };
        galleryDl.Update = _ => throw new GalleryDlException("Reason and what to do");
        using var viewModel = CreateGalleryDlViewModel(galleryDl);

        await viewModel.UpdateGalleryDlCommand.ExecuteAsync(null);

        Assert.Equal("Reason and what to do", viewModel.GalleryDlStatus);
        Assert.Equal("gallery-dl: 1.32.9", viewModel.GalleryDlVersionText);
        Assert.True(viewModel.UpdateGalleryDlCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGalleryDlUpdateCanBeCancelledAndDoesNotBlockYtDlp(bool byLeaving)
    {
        var galleryDl = new FakeGalleryDl(() => string.Empty);
        galleryDl.Update = async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Not reached.");
        };
        using var viewModel = CreateGalleryDlViewModel(galleryDl);
        var update = viewModel.UpdateGalleryDlCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsGalleryDlBusy);
        Assert.False(viewModel.CheckGalleryDlStatusCommand.CanExecute(null));
        Assert.False(viewModel.IsToolBusy);
        await viewModel.UpdateYtDlpCommand.ExecuteAsync(null);
        Assert.Equal("yt-dlp: 2026.08.11.232958", viewModel.YtDlpVersionText);
        if (byLeaving) viewModel.Dispose();
        else viewModel.CancelGalleryDlOperationCommand.Execute(null);

        await update.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(viewModel.IsGalleryDlBusy);
        Assert.Contains("cancelled", viewModel.GalleryDlStatus);
    }

    [Fact]
    public async Task ToolsAreAtRestBeforeTheirFolderIsRemoved()
    {
        var galleryDl = new FakeGalleryDl(() => string.Empty);
        using var viewModel = CreateGalleryDlViewModel(galleryDl);

        using (await viewModel.PauseGalleryDlAsync()) Assert.Equal(1, galleryDl.ActivePauses);

        Assert.Equal(0, galleryDl.ActivePauses);
    }

    [Fact]
    public void AGalleryDlUpdateFromElsewhereShowsOnTheUiThread()
    {
        var ui = new HeldUi();
        var galleryDl = new FakeGalleryDl(() => string.Empty) { LastSnapshot = GalleryDl("1.32.9"), LastMessage = "Checking" };
        using var viewModel = CreateGalleryDlViewModel(galleryDl, ui);
        var changed = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        galleryDl.Publish(GalleryDl("1.32.23"), "Installed");

        Assert.Empty(changed);
        ui.RunPending();
        Assert.Equal(("gallery-dl: 1.32.23", "Installed"), (viewModel.GalleryDlVersionText, viewModel.GalleryDlStatus));
        Assert.Contains(nameof(SettingsViewModel.GalleryDlStatus), changed);
        Assert.Contains(nameof(SettingsViewModel.GalleryDlVersionText), changed);
    }

    [Fact]
    public void AGalleryDlUpdateThatEndsWhileTheSettingsOpenIsNotMissed()
    {
        var ui = new HeldUi();
        var galleryDl = new FakeGalleryDl(() => string.Empty) { LastSnapshot = GalleryDl("1.32.9"), LastMessage = "Checking" };
        galleryDl.ChangingAfterRead = () => galleryDl.Publish(GalleryDl("1.32.23"), "Installed");

        using var viewModel = CreateGalleryDlViewModel(galleryDl, ui);
        ui.RunPending();

        Assert.Equal(("gallery-dl: 1.32.23", "Installed"), (viewModel.GalleryDlVersionText, viewModel.GalleryDlStatus));
    }

    [Fact]
    public async Task AGalleryDlUpdateFromElsewhereLeavesAManualCheckAlone()
    {
        var ui = new HeldUi();
        var answer = new TaskCompletionSource<GalleryDlSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var galleryDl = new FakeGalleryDl(() => string.Empty) { Check = _ => answer.Task };
        using var viewModel = CreateGalleryDlViewModel(galleryDl, ui);
        var check = viewModel.CheckGalleryDlStatusCommand.ExecuteAsync(null);
        var started = viewModel.GalleryDlStatus;

        galleryDl.Publish(GalleryDl("1.32.9"), "Checking");
        ui.RunPending();

        Assert.True(viewModel.IsGalleryDlBusy);
        Assert.Equal(started, viewModel.GalleryDlStatus);

        // The check shows the latest state itself, and later changes show again.
        galleryDl.LastMessage = "Ready";
        answer.SetResult(GalleryDl("1.32.9"));
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(("gallery-dl: 1.32.9", "Ready"), (viewModel.GalleryDlVersionText, viewModel.GalleryDlStatus));

        galleryDl.Publish(GalleryDl("1.32.23"), "Installed");
        ui.RunPending();
        Assert.Equal(("gallery-dl: 1.32.23", "Installed"), (viewModel.GalleryDlVersionText, viewModel.GalleryDlStatus));
    }

    [Fact]
    public void ClosedSettingsIgnoreGalleryDlUpdates()
    {
        var ui = new HeldUi();
        var galleryDl = new FakeGalleryDl(() => string.Empty) { LastMessage = "Checking" };
        var viewModel = CreateGalleryDlViewModel(galleryDl, ui);
        Assert.True(galleryDl.IsObserved);
        // Already on its way to the UI thread when the page closes.
        galleryDl.Publish(GalleryDl("1.32.23"), "Installed");

        viewModel.Dispose();
        ui.RunPending();

        Assert.False(galleryDl.IsObserved);
        Assert.Equal("Checking", viewModel.GalleryDlStatus);
    }

    [Fact]
    public void AGalleryDlUpdateSurvivesAUiThatHasStopped()
    {
        var galleryDl = new FakeGalleryDl(() => string.Empty);
        using var viewModel = CreateGalleryDlViewModel(galleryDl, new HeldUi { IsShutDown = true });
        Assert.True(galleryDl.IsObserved);

        galleryDl.Publish(GalleryDl("1.32.23"), "Installed");
    }

    private static GalleryDlSnapshot GalleryDl(string version) => new(version, @"C:\tools\gallery-dl.exe", "Managed by Ray's Loader", IsManaged: true);

    private static SettingsViewModel CreateGalleryDlViewModel(FakeGalleryDl galleryDl, IUiDispatcher? ui = null) =>
        CreateViewModel(new BlockingUpdateService(blockCheck: false, blockDownload: false), galleryDl: galleryDl, ui: ui);

    private static SettingsViewModel CreateViewModel(IUpdateService updates, IToolMaintenanceService? tools = null, FakeGalleryDl? galleryDl = null, IUiDispatcher? ui = null) =>
        new(new StubSettingsService(), updates, tools ?? new StubToolMaintenanceService(), galleryDl ?? new FakeGalleryDl(() => string.Empty), TestUpdateInstall.Create(updates), ui ?? new ImmediateUiDispatcher());

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public int ResetCount { get; private set; }
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default)
        {
            ResetCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingUpdateService(bool blockCheck, bool blockDownload) : IUpdateService
    {
        private static readonly ReleaseVersion UpdateVersion = new(1, 1, 0);
        public TaskCompletionSource OperationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReleaseVersion CurrentVersion { get; } = new(1, 0, 0);
        public AppUpdate? AvailableUpdate { get; } = CreateUpdate();
        public UpdateCleanupReport LastCleanupReport { get; } = UpdateCleanupReport.Empty;

        public async Task<AppUpdate?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            OperationStarted.TrySetResult();
            if (blockCheck) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return AvailableUpdate;
        }

        public async Task<string> DownloadInstallerAsync(AppUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            OperationStarted.TrySetResult();
            if (blockDownload) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Path.Combine(Path.GetTempPath(), update.InstallerName);
        }

        public Task LaunchInstallerAsync(AppUpdate update, string installerPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public UpdateCleanupReport CleanupManagedArtifacts() => UpdateCleanupReport.Empty;
        public void CancelActiveOperations() { }

        private static AppUpdate CreateUpdate() => new(
            UpdateVersion,
            "v1.1.0",
            "Ray's Loader 1.1.0",
            new Uri("https://github.com/PKRReaperr/Rays-Loader/releases/tag/v1.1.0"),
            new Uri("https://github.com/PKRReaperr/Rays-Loader/releases/download/v1.1.0/RaysLoader-Setup-1.1.0.exe"),
            UpdateVersion.InstallerFileName,
            1,
            new string('A', 64),
            string.Empty);
    }

    private sealed class StubToolMaintenanceService(bool block = false) : IToolMaintenanceService
    {
        public TaskCompletionSource OperationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ToolHealthSnapshot? LastSnapshot { get; private set; }
        public string LastMessage { get; private set; } = "Backend status has not been checked yet.";

        public async Task<ToolHealthSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default)
        {
            OperationStarted.TrySetResult();
            if (block) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            LastSnapshot = CreateSnapshot();
            LastMessage = "The download engine is ready.";
            return LastSnapshot;
        }

        public async Task<YtDlpMaintenanceResult> CheckAndUpdateYtDlpAsync(
            YtDlpUpdateChannel channel,
            CancellationToken cancellationToken = default)
        {
            var snapshot = await CheckStatusAsync(cancellationToken);
            return new YtDlpMaintenanceResult(snapshot, false, $"yt-dlp {snapshot.YtDlpVersion} is current.");
        }

        public Task WaitForIdleAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        private static ToolHealthSnapshot CreateSnapshot() => new(
            "2026.08.11.232958",
            "C:\\tools\\yt-dlp.exe",
            "Managed by Ray's Loader",
            "8.0",
            "8.0",
            "node 22.14.0",
            true,
            true,
            true,
            true);
    }
}
