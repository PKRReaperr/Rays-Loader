using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

public sealed class ToolMaintenanceServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "RaysLoader.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task StatusIncludesYtDlpFfmpegAndJavaScriptRuntimeVersions()
    {
        var fixture = CreateFixture();

        var status = await fixture.Service.CheckStatusAsync();

        Assert.Equal("2026.06.09", status.YtDlpVersion);
        Assert.Equal("Bundled with Ray's Loader", status.YtDlpSource);
        Assert.Equal("8.0", status.FfmpegVersion);
        Assert.Equal("8.0", status.FfprobeVersion);
        Assert.Equal("node 22.14.0", status.JavaScriptRuntime);
        Assert.True(status.HasJavaScriptRuntime);
    }

    [Fact]
    public async Task UpdateSeedsManagedCopyAndMakesItTheActiveBackend()
    {
        var fixture = CreateFixture();

        var result = await fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly);

        Assert.True(result.WasUpdated);
        Assert.Equal("2026.08.11.232958", result.Snapshot.YtDlpVersion);
        Assert.Equal("Managed by Ray's Loader", result.Snapshot.YtDlpSource);
        Assert.True(File.Exists(Path.Combine(fixture.ManagedDirectory, "yt-dlp.exe")));
        Assert.Contains("nightly@latest", fixture.Runner.LastUpdateArguments);
    }

    [Fact]
    public async Task CustomYtDlpIsCheckedButNeverReplaced()
    {
        var fixture = CreateFixture(useCustomYtDlp: true);

        var result = await fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly);

        Assert.False(result.WasUpdated);
        Assert.False(fixture.Runner.UpdateWasRun);
        Assert.Contains("externally managed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(fixture.ManagedDirectory, "yt-dlp.exe")));
    }

    [Fact]
    public async Task CancellationRestoresKnownGoodManagedExecutable()
    {
        var fixture = CreateFixture(blockUpdate: true);
        var original = File.ReadAllBytes(fixture.BundledYtDlp);
        using var cancellation = new CancellationTokenSource();

        var operation = fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly, cancellation.Token);
        await fixture.Runner.UpdateStarted.Task;
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => operation);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(fixture.ManagedDirectory, "yt-dlp.exe")));
        Assert.False(File.Exists(Path.Combine(fixture.ManagedDirectory, "yt-dlp.rollback.exe")));
    }

    [Fact]
    public async Task RollbackIsKeptUntilTheNewVersionHasAnswered()
    {
        var fixture = CreateFixture();
        var rollback = Path.Combine(fixture.ManagedDirectory, "yt-dlp.rollback.exe");
        var keptDuringCheck = false;
        fixture.Runner.OnVersionAfterUpdate = () => keptDuringCheck = File.Exists(rollback);

        await fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly);

        Assert.True(keptDuringCheck);
        Assert.False(File.Exists(rollback));
    }

    [Fact]
    public async Task AnUnchangedVersionIsReportedAsCurrent()
    {
        var fixture = CreateFixture();
        fixture.Runner.UpdatedVersion = "2026.06.09";

        var result = await fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Stable);

        Assert.False(result.WasUpdated);
        Assert.Contains("is current", result.Message);
    }

    [Theory]
    [InlineData("2026.06.10")]
    [InlineData("2026.11.15.232800")]
    [InlineData("2026.11.15.232800-abc123")]
    public async Task VersionFormatsOfEveryChannelAreAccepted(string version)
    {
        var fixture = CreateFixture();
        fixture.Runner.UpdatedVersion = version;

        var result = await fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly);

        Assert.True(result.WasUpdated);
        Assert.Equal(version, result.Snapshot.YtDlpVersion);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("   ", 0)]
    [InlineData("Unavailable", 0)]
    [InlineData("Traceback (most recent call last):", 0)]
    [InlineData("2026.11.15", 1)]
    public async Task AnUpdateThatCannotReportItsVersionIsRolledBack(string output, int exitCode)
    {
        var fixture = CreateFixture();
        fixture.Runner.UpdatedVersion = output;
        fixture.Runner.UpdatedVersionExitCode = exitCode;

        await Assert.ThrowsAsync<YtDlpException>(() => fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly));

        AssertRestored(fixture);
        Assert.Contains("failed", fixture.Service.LastMessage);
        Assert.DoesNotContain("updated from", fixture.Service.LastMessage);
        Assert.Equal("2026.06.09", (await fixture.Service.CheckStatusAsync()).YtDlpVersion);
    }

    [Fact]
    public async Task AnUpdateThatCannotStartIsRolledBack()
    {
        var fixture = CreateFixture();
        fixture.Runner.OnVersionAfterUpdate = () => throw new ProcessLaunchException("Not a valid application.", new InvalidOperationException());

        await Assert.ThrowsAsync<ProcessLaunchException>(() => fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly));

        AssertRestored(fixture);
    }

    [Fact]
    public async Task AMissingReplacementIsRolledBack()
    {
        var fixture = CreateFixture();
        fixture.Runner.OnUpdated = File.Delete;

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly));

        AssertRestored(fixture);
    }

    [Fact]
    public async Task CancellingTheVersionCheckRestoresThePreviousVersion()
    {
        var fixture = CreateFixture();
        using var cancellation = new CancellationTokenSource();
        fixture.Runner.OnVersionAfterUpdate = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly, cancellation.Token));

        AssertRestored(fixture);
        Assert.Contains("cancelled", fixture.Service.LastMessage);
    }

    [Fact]
    public async Task AFailedRestoreKeepsTheRecoveryCopyAndSaysSo()
    {
        var fixture = CreateFixture();
        var managed = Path.Combine(fixture.ManagedDirectory, "yt-dlp.exe");
        var rollback = Path.Combine(fixture.ManagedDirectory, "yt-dlp.rollback.exe");
        FileStream? locked = null;
        fixture.Runner.UpdatedVersion = string.Empty;
        fixture.Runner.OnVersionAfterUpdate = () => locked ??= new FileStream(managed, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var error = await Assert.ThrowsAsync<IOException>(() => fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly));

            Assert.Contains("yt-dlp.rollback.exe", error.Message);
            Assert.Contains("yt-dlp.rollback.exe", fixture.Service.LastMessage);
            Assert.Equal(File.ReadAllBytes(fixture.BundledYtDlp), File.ReadAllBytes(rollback));
        }
        finally
        {
            locked?.Dispose();
        }

        // The next update must use the recovery copy, not replace it with the broken file.
        fixture.Runner.OnVersionAfterUpdate = null;
        await Assert.ThrowsAsync<YtDlpException>(() => fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly));
        AssertRestored(fixture);
    }

    [Fact]
    public async Task ABrokenOptionalToolDoesNotFailTheUpdate()
    {
        var fixture = CreateFixture();
        fixture.Runner.OptionalToolError = new ProcessLaunchException("ffmpeg could not start.", new InvalidOperationException());

        var result = await fixture.Service.CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel.Nightly);

        Assert.True(result.WasUpdated);
        Assert.Equal("Unavailable", result.Snapshot.FfmpegVersion);
        Assert.False(File.Exists(Path.Combine(fixture.ManagedDirectory, "yt-dlp.rollback.exe")));
    }

    private static void AssertRestored(Fixture fixture)
    {
        Assert.Equal(File.ReadAllBytes(fixture.BundledYtDlp), File.ReadAllBytes(Path.Combine(fixture.ManagedDirectory, "yt-dlp.exe")));
        Assert.False(File.Exists(Path.Combine(fixture.ManagedDirectory, "yt-dlp.rollback.exe")));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private Fixture CreateFixture(bool useCustomYtDlp = false, bool blockUpdate = false)
    {
        var bundledDirectory = Path.Combine(root, "app", "tools");
        var managedDirectory = Path.Combine(root, "settings", "tools");
        var bundledYtDlp = CreateExecutable(bundledDirectory, "yt-dlp.exe", [0x4D, 0x5A, 0x01]);
        var ffmpeg = CreateExecutable(bundledDirectory, "ffmpeg.exe", [0x4D, 0x5A, 0x02]);
        var ffprobe = CreateExecutable(bundledDirectory, "ffprobe.exe", [0x4D, 0x5A, 0x03]);
        var node = CreateExecutable(Path.Combine(root, "node"), "node.exe", [0x4D, 0x5A, 0x04]);
        var custom = useCustomYtDlp
            ? CreateExecutable(Path.Combine(root, "custom"), "custom-yt-dlp.exe", [0x4D, 0x5A, 0x05])
            : string.Empty;
        var settings = new StubSettingsService(Path.Combine(root, "settings"));
        settings.Current.YtDlpPath = custom;
        var locator = new DynamicToolLocator(bundledYtDlp, managedDirectory, ffmpeg, ffprobe, node, custom);
        var runner = new StubProcessRunner(blockUpdate);
        var service = new ToolMaintenanceService(runner, locator, settings, managedDirectory, bundledDirectory);
        return new Fixture(service, runner, managedDirectory, bundledYtDlp);
    }

    private static string CreateExecutable(string directory, string name, byte[] content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, content);
        return Path.GetFullPath(path);
    }

    private sealed record Fixture(
        ToolMaintenanceService Service,
        StubProcessRunner Runner,
        string ManagedDirectory,
        string BundledYtDlp);

    private sealed class DynamicToolLocator(
        string bundledYtDlp,
        string managedDirectory,
        string ffmpeg,
        string ffprobe,
        string node,
        string customYtDlp) : IToolLocatorService
    {
        public ToolPaths Locate(AppSettings settings)
        {
            var managed = Path.Combine(managedDirectory, "yt-dlp.exe");
            var ytDlp = customYtDlp.Length > 0
                ? customYtDlp
                : File.Exists(managed) ? managed : bundledYtDlp;
            return new ToolPaths(ytDlp, ffmpeg, ffprobe, $"node:{node}");
        }
    }

    private sealed class StubProcessRunner(bool blockUpdate) : IProcessRunnerService
    {
        private const string ytDlpVersion = "2026.06.09";
        public TaskCompletionSource UpdateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool UpdateWasRun { get; private set; }
        public string LastUpdateArguments { get; private set; } = string.Empty;
        public string UpdatedVersion { get; set; } = "2026.08.11.232958";
        public int UpdatedVersionExitCode { get; set; }
        public Action<string>? OnUpdated { get; set; }
        public Action? OnVersionAfterUpdate { get; set; }
        public Exception? OptionalToolError { get; set; }

        public async Task<ProcessRunResult> RunAsync(
            ProcessRequest request,
            Func<ProcessOutputLine, ValueTask> onOutput,
            Action<int>? onStarted = null,
            CancellationToken cancellationToken = default)
        {
            if (request.Arguments.Contains("--update-to"))
            {
                UpdateWasRun = true;
                LastUpdateArguments = string.Join(' ', request.Arguments);
                UpdateStarted.TrySetResult();
                File.WriteAllBytes(request.FileName, [0x4D, 0x5A, 0x99]);
                if (blockUpdate)
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return new ProcessRunResult(-1, true);
                    }
                }
                OnUpdated?.Invoke(request.FileName);
                await onOutput(new ProcessOutputLine("Updated yt-dlp", false, DateTimeOffset.Now));
                return new ProcessRunResult(0, false);
            }

            var fileName = Path.GetFileName(request.FileName);
            // The answer depends on the bytes on disk, so a restored file reports its old version.
            if (fileName.Equals("yt-dlp.exe", StringComparison.OrdinalIgnoreCase) && File.ReadAllBytes(request.FileName)[^1] == 0x99)
            {
                OnVersionAfterUpdate?.Invoke();
                if (cancellationToken.IsCancellationRequested) return new ProcessRunResult(-1, true);
                await onOutput(new ProcessOutputLine(UpdatedVersion, false, DateTimeOffset.Now));
                return new ProcessRunResult(UpdatedVersionExitCode, false);
            }
            if (OptionalToolError is not null && fileName.StartsWith("ff", StringComparison.OrdinalIgnoreCase)) throw OptionalToolError;
            var output = fileName.StartsWith("yt-dlp", StringComparison.OrdinalIgnoreCase) ||
                         fileName.Equals("custom-yt-dlp.exe", StringComparison.OrdinalIgnoreCase)
                ? ytDlpVersion
                : fileName.Equals("node.exe", StringComparison.OrdinalIgnoreCase)
                    ? "v22.14.0"
                    : fileName.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase)
                        ? "ffprobe version 8.0 Copyright"
                        : "ffmpeg version 8.0 Copyright";
            await onOutput(new ProcessOutputLine(output, fileName.StartsWith("ff", StringComparison.OrdinalIgnoreCase), DateTimeOffset.Now));
            return new ProcessRunResult(0, false);
        }
    }

    private sealed class StubSettingsService(string settingsDirectory) : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory { get; } = settingsDirectory;
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
