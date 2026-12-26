using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

/// <summary>Uses the same registrations as the app: singleton services and scoped view models.</summary>
public sealed class OwnedServiceTests : IDisposable
{
    private readonly BlockingYtDlpService _ytDlp = new();
    private readonly BlockingSupportedSitesService _sites = new();
    private readonly ServiceProvider _services;

    public OwnedServiceTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISettingsService, StubSettingsService>();
        services.AddSingleton<IYtDlpService>(_ytDlp);
        services.AddSingleton<IUpdateService, StubUpdateService>();
        services.AddSingleton<IToolMaintenanceService, StubToolMaintenanceService>();
        services.AddSingleton<IGalleryDlMaintenanceService>(new FakeGalleryDl(() => string.Empty));
        services.AddSingleton(provider => TestUpdateInstall.Create(provider.GetRequiredService<IUpdateService>()));
        services.AddSingleton<ISupportedSitesService>(_sites);
        services.AddSingleton<IBunkrInspectionService, FakeBunkrInspections>();
        services.AddScoped<IBunkrPreviewService, BunkrPreviewService>();
        services.AddScoped<AddDownloadViewModel>();
        services.AddScoped<SupportedSitesViewModel>();
        services.AddScoped(provider => new SettingsViewModel(
            provider.GetRequiredService<ISettingsService>(),
            provider.GetRequiredService<IUpdateService>(),
            provider.GetRequiredService<IToolMaintenanceService>(),
            provider.GetRequiredService<IGalleryDlMaintenanceService>(),
            provider.GetRequiredService<UpdateInstallCoordinator>(),
            new ImmediateUiDispatcher()));
        services.AddTransient<FailingView>();
        services.AddScoped<TrackedDisposable>();
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task ClosingADialogDuringAnalysisCancelsIt()
    {
        var owned = OwnedService<AddDownloadViewModel>.Create(_services);
        owned.Value.Urls = "https://example.test/video";
        var analysis = owned.Value.AnalyzeCommand.ExecuteAsync(null);
        await _ytDlp.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        owned.Dispose();
        owned.Dispose();

        await analysis.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(_ytDlp.WasCancelled);
    }

    [Fact]
    public async Task LeavingTheSupportedSitesPageCancelsItsLoading()
    {
        var owned = OwnedService<SupportedSitesViewModel>.Create(_services);
        var loading = owned.Value.LoadAsync();

        owned.Dispose();

        await loading.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(_sites.WasCancelled);
    }

    [Fact]
    public void ReopeningADialogStartsFresh()
    {
        using (var first = OwnedService<AddDownloadViewModel>.Create(_services))
        {
            first.Value.VideoQuality = "480p";
            first.Value.AdditionalArguments = "--no-mtime";
        }

        using var second = OwnedService<AddDownloadViewModel>.Create(_services);

        Assert.Equal("best", second.Value.VideoQuality);
        Assert.Empty(second.Value.AdditionalArguments);
    }

    [Fact]
    public void ClosedDialogsAndPagesAreNotKeptAlive()
    {
        // The coordinator and the gallery-dl service outlive every settings page, so this also proves they unsubscribe.
        _ = _services.GetRequiredService<UpdateInstallCoordinator>();
        var closed = Enumerable.Range(0, 20).SelectMany(_ => new[] { OpenAndClose<AddDownloadViewModel>(), OpenAndClose<SettingsViewModel>(), OpenAndClose<SupportedSitesViewModel>() }).ToArray();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.All(closed, reference => Assert.False(reference.IsAlive));
    }

    [Fact]
    public void SingletonsOutliveTheOwnerAndAreShared()
    {
        ISettingsService shared;
        using (OwnedService<AddDownloadViewModel>.Create(_services)) shared = _services.GetRequiredService<ISettingsService>();

        using var owned = OwnedService<SettingsViewModel>.Create(_services);

        Assert.Same(shared.Current, owned.Value.Settings);
    }

    [Fact]
    public void AFailedCreationReleasesWhatItAlreadyCreated()
    {
        TrackedDisposable.Disposed = 0;

        Assert.Throws<InvalidOperationException>(() => OwnedService<FailingView>.Create(_services));

        Assert.Equal(1, TrackedDisposable.Disposed);
    }

    [Fact]
    public void ViewModelsCannotBeResolvedFromTheRootProvider()
    {
        Assert.Throws<InvalidOperationException>(() => _services.GetRequiredService<AddDownloadViewModel>());
        Assert.Throws<InvalidOperationException>(() => _services.GetRequiredService<SettingsViewModel>());
    }

    public void Dispose() => _services.Dispose();

    // Not inlined, so that no local keeps the instance alive for the caller.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference OpenAndClose<T>() where T : notnull
    {
        using var owned = OwnedService<T>.Create(_services);
        return new WeakReference(owned.Value);
    }

    private sealed class TrackedDisposable : IDisposable
    {
        public static int Disposed { get; set; }
        public void Dispose() => Disposed++;
    }

    private sealed class FailingView
    {
        public FailingView(TrackedDisposable dependency) => throw new InvalidOperationException($"The view needs more than {dependency}.");
    }

    private sealed class BlockingYtDlpService : IYtDlpService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WasCancelled { get; private set; }

        public async Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }
            throw new InvalidOperationException("Not reached.");
        }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class BlockingSupportedSitesService : ISupportedSitesService
    {
        public bool WasCancelled { get; private set; }

        public async Task<SupportedSitesCatalog> GetSupportedSitesAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }
            throw new InvalidOperationException("Not reached.");
        }
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubUpdateService : IUpdateService
    {
        public ReleaseVersion CurrentVersion { get; } = new(1, 0, 0);
        public AppUpdate? AvailableUpdate => null;
        public UpdateCleanupReport LastCleanupReport => UpdateCleanupReport.Empty;
        public Task<AppUpdate?> CheckForUpdateAsync(CancellationToken cancellationToken = default) => Task.FromResult<AppUpdate?>(null);
        public Task<string> DownloadInstallerAsync(AppUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LaunchInstallerAsync(AppUpdate update, string installerPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public UpdateCleanupReport CleanupManagedArtifacts() => UpdateCleanupReport.Empty;
        public void CancelActiveOperations() { }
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
