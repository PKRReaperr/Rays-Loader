using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

/// <summary>An update coordinator over an empty queue, for tests that are not about downloads.</summary>
internal static class TestUpdateInstall
{
    public static UpdateInstallCoordinator Create(IUpdateService updates) =>
        new(updates, new DownloadQueueService(new IdleExecutor(), new StubSettingsService(), new ImmediateUiDispatcher()));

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
}
