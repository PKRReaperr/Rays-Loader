using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using RaysLoader.ProcessManagement;
using RaysLoader.Settings;

namespace RaysLoader.Services;

public sealed record ToolHealthSnapshot(
    string YtDlpVersion,
    string YtDlpPath,
    string YtDlpSource,
    string FfmpegVersion,
    string FfprobeVersion,
    string JavaScriptRuntime,
    bool HasYtDlp,
    bool HasFfmpeg,
    bool HasFfprobe,
    bool HasJavaScriptRuntime);

public sealed record YtDlpMaintenanceResult(ToolHealthSnapshot Snapshot, bool WasUpdated, string Message);

public interface IToolMaintenanceService
{
    ToolHealthSnapshot? LastSnapshot { get; }
    string LastMessage { get; }
    Task<ToolHealthSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default);
    Task<YtDlpMaintenanceResult> CheckAndUpdateYtDlpAsync(
        YtDlpUpdateChannel channel,
        CancellationToken cancellationToken = default);
    Task WaitForIdleAsync(CancellationToken cancellationToken = default);
}

public sealed partial class ToolMaintenanceService : IToolMaintenanceService
{
    private const string YtDlpFileName = "yt-dlp.exe";
    private const string RollbackFileName = "yt-dlp.rollback.exe";
    private const int RestoreAttempts = 5;
    private readonly IProcessRunnerService processRunner;
    private readonly IToolLocatorService toolLocator;
    private readonly ISettingsService settingsService;
    private readonly string managedToolsDirectory;
    private readonly string bundledToolsDirectory;
    private readonly SemaphoreSlim operationGate = new(1, 1);

    public ToolMaintenanceService(
        IProcessRunnerService processRunner,
        IToolLocatorService toolLocator,
        ISettingsService settingsService)
        : this(
            processRunner,
            toolLocator,
            settingsService,
            Path.Combine(settingsService.SettingsDirectory, "tools"),
            Path.Combine(AppContext.BaseDirectory, "tools"))
    {
    }

    internal ToolMaintenanceService(
        IProcessRunnerService processRunner,
        IToolLocatorService toolLocator,
        ISettingsService settingsService,
        string managedToolsDirectory,
        string? bundledToolsDirectory = null)
    {
        this.processRunner = processRunner;
        this.toolLocator = toolLocator;
        this.settingsService = settingsService;
        this.managedToolsDirectory = Path.GetFullPath(managedToolsDirectory);
        this.bundledToolsDirectory = Path.GetFullPath(bundledToolsDirectory ?? Path.Combine(AppContext.BaseDirectory, "tools"));
    }

    public ToolHealthSnapshot? LastSnapshot { get; private set; }
    public string LastMessage { get; private set; } = "Backend status has not been checked yet.";

    public async Task<ToolHealthSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            LastSnapshot = await CheckStatusCoreAsync(cancellationToken).ConfigureAwait(false);
            LastMessage = CreateHealthMessage(LastSnapshot);
            return LastSnapshot;
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<YtDlpMaintenanceResult> CheckAndUpdateYtDlpAsync(
        YtDlpUpdateChannel channel,
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RecoverFailedRestoreAsync(cancellationToken).ConfigureAwait(false);
            var before = await CheckStatusCoreAsync(cancellationToken).ConfigureAwait(false);
            LastSnapshot = before;
            if (!before.HasYtDlp)
            {
                throw new MissingToolException("yt-dlp was not found. Reinstall Ray's Loader or choose a trusted yt-dlp.exe in Settings.");
            }

            var tools = toolLocator.Locate(settingsService.Current);
            if (UsesConfiguredYtDlp(tools.YtDlp))
            {
                LastMessage = "The selected custom yt-dlp is externally managed. Ray's Loader checked its version but did not replace it.";
                return new YtDlpMaintenanceResult(before, false, LastMessage);
            }

            var managedYtDlp = PrepareManagedCopy(tools.YtDlp);
            var rollbackPath = GetManagedChildPath(RollbackFileName);
            File.Copy(managedYtDlp, rollbackPath, overwrite: true);
            string version;
            try
            {
                var update = await RunToolAsync(
                    managedYtDlp,
                    ["--ignore-config", "--update-to", $"{channel.ToString().ToLowerInvariant()}@latest"],
                    tools,
                    cancellationToken).ConfigureAwait(false);
                if (update.Result.WasCancelled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                if (update.Result.ExitCode != 0)
                {
                    var detail = FirstNonEmptyLine(update.StandardError, update.StandardOutput);
                    throw new YtDlpException(detail.Length > 0
                        ? $"yt-dlp could not update: {detail}"
                        : $"yt-dlp could not update (exit code {update.Result.ExitCode}).");
                }

                if (!PathTrust.TryGetTrustedExecutable(managedYtDlp, out _))
                {
                    throw new InvalidDataException("The updated yt-dlp executable failed path validation.");
                }

                // The previous version stays available until the new one has proved that it runs.
                version = await ReadYtDlpVersionAsync(managedYtDlp, tools, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await RestoreRollbackAsync(rollbackPath, managedYtDlp, exception).ConfigureAwait(false);
                throw;
            }

            TryDeleteManagedFile(rollbackPath);
            // Only yt-dlp changed, so a problem with another tool cannot turn this into a failure.
            LastSnapshot = before with
            {
                YtDlpVersion = version,
                YtDlpPath = managedYtDlp,
                YtDlpSource = GetToolSource(managedYtDlp),
            };
            var wasUpdated = !LastSnapshot.YtDlpVersion.Equals(before.YtDlpVersion, StringComparison.OrdinalIgnoreCase);
            LastMessage = wasUpdated
                ? $"yt-dlp updated from {before.YtDlpVersion} to {LastSnapshot.YtDlpVersion}."
                : $"yt-dlp {LastSnapshot.YtDlpVersion} is current on the {channel.ToString().ToLowerInvariant()} channel.";
            return new YtDlpMaintenanceResult(LastSnapshot, wasUpdated, LastMessage);
        }
        catch (OperationCanceledException)
        {
            LastMessage = "yt-dlp update cancelled. The previous version is still in use.";
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or YtDlpException or MissingToolException or ProcessLaunchException)
        {
            LastMessage = $"yt-dlp update failed: {exception.Message}";
            throw;
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        operationGate.Release();
    }

    private async Task<ToolHealthSnapshot> CheckStatusCoreAsync(CancellationToken cancellationToken)
    {
        var tools = toolLocator.Locate(settingsService.Current);
        var hasYtDlp = File.Exists(tools.YtDlp);
        var hasFfmpeg = File.Exists(tools.Ffmpeg);
        var hasFfprobe = File.Exists(tools.Ffprobe);
        var ytDlpVersion = hasYtDlp
            ? await ReadVersionAsync(tools.YtDlp, ["--ignore-config", "--version"], tools, cancellationToken).ConfigureAwait(false)
            : "Not found";
        var ffmpegVersion = hasFfmpeg
            ? await ReadOptionalVersionAsync(tools.Ffmpeg, ["-version"], tools, cancellationToken).ConfigureAwait(false)
            : "Not found";
        var ffprobeVersion = hasFfprobe
            ? await ReadOptionalVersionAsync(tools.Ffprobe, ["-version"], tools, cancellationToken).ConfigureAwait(false)
            : "Not found";
        var javaScriptRuntime = await ReadJavaScriptRuntimeAsync(tools, cancellationToken).ConfigureAwait(false);

        return new ToolHealthSnapshot(
            NormalizeVersion(ytDlpVersion),
            tools.YtDlp,
            GetToolSource(tools.YtDlp),
            NormalizeVersion(ffmpegVersion),
            NormalizeVersion(ffprobeVersion),
            javaScriptRuntime,
            hasYtDlp,
            hasFfmpeg,
            hasFfprobe,
            tools.JavaScriptRuntime.Length > 0);
    }

    private async Task<string> ReadJavaScriptRuntimeAsync(ToolPaths tools, CancellationToken cancellationToken)
    {
        var separator = tools.JavaScriptRuntime.IndexOf(':');
        if (separator <= 0 || separator == tools.JavaScriptRuntime.Length - 1)
        {
            return "Not found";
        }

        var name = tools.JavaScriptRuntime[..separator];
        var path = tools.JavaScriptRuntime[(separator + 1)..];
        if (!File.Exists(path)) return "Not found";
        var version = await ReadOptionalVersionAsync(path, ["--version"], tools, cancellationToken).ConfigureAwait(false);
        return $"{name} {NormalizeVersion(version)}";
    }

    private async Task<string> ReadVersionAsync(
        string executable,
        IReadOnlyList<string> arguments,
        ToolPaths tools,
        CancellationToken cancellationToken)
    {
        var output = await RunToolAsync(executable, arguments, tools, cancellationToken).ConfigureAwait(false);
        if (output.Result.WasCancelled) throw new OperationCanceledException(cancellationToken);
        if (output.Result.ExitCode != 0) return "Unavailable";
        return FirstNonEmptyLine(output.StandardOutput, output.StandardError) is { Length: > 0 } line
            ? line
            : "Unknown";
    }

    /// <summary>A tool that cannot start is reported as unavailable instead of blocking yt-dlp maintenance.</summary>
    private async Task<string> ReadOptionalVersionAsync(
        string executable,
        IReadOnlyList<string> arguments,
        ToolPaths tools,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadVersionAsync(executable, arguments, tools, cancellationToken).ConfigureAwait(false);
        }
        catch (ProcessLaunchException)
        {
            return "Unavailable";
        }
    }

    /// <summary>Runs this exact yt-dlp and returns its version. Anything but a real version is an error.</summary>
    private async Task<string> ReadYtDlpVersionAsync(string executable, ToolPaths tools, CancellationToken cancellationToken)
    {
        var output = await RunToolAsync(executable, ["--ignore-config", "--version"], tools, cancellationToken).ConfigureAwait(false);
        if (output.Result.WasCancelled) throw new OperationCanceledException(cancellationToken);
        if (output.Result.ExitCode != 0)
            throw new YtDlpException($"The updated yt-dlp did not run (exit code {output.Result.ExitCode}).");
        var version = FirstNonEmptyLine(output.StandardOutput);
        if (!YtDlpVersionRegex().IsMatch(version))
            throw new YtDlpException("The updated yt-dlp did not report a valid version.");
        return version;
    }

    private async Task<ToolOutput> RunToolAsync(
        string executable,
        IReadOnlyList<string> arguments,
        ToolPaths tools,
        CancellationToken cancellationToken)
    {
        var standardOutput = new ConcurrentQueue<string>();
        var standardError = new ConcurrentQueue<string>();
        var result = await processRunner.RunAsync(
            new ProcessRequest(executable, arguments, Environment: YtDlpProcessEnvironment.Create(tools)),
            line =>
            {
                (line.IsError ? standardError : standardOutput).Enqueue(line.Text);
                return ValueTask.CompletedTask;
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ToolOutput(result, standardOutput.ToArray(), standardError.ToArray());
    }

    private string PrepareManagedCopy(string sourcePath)
    {
        Directory.CreateDirectory(managedToolsDirectory);
        if (!PathTrust.TryGetTrustedDirectory(managedToolsDirectory, out _))
        {
            throw new InvalidDataException("The managed tools directory failed path validation.");
        }

        var targetPath = GetManagedChildPath(YtDlpFileName);
        if (Path.GetFullPath(sourcePath).Equals(targetPath, StringComparison.OrdinalIgnoreCase)) return targetPath;

        var stagingPath = GetManagedChildPath("yt-dlp.seed.download");
        DeleteManagedFile(stagingPath);
        File.Copy(sourcePath, stagingPath, overwrite: false);
        File.Move(stagingPath, targetPath, overwrite: true);
        if (!PathTrust.TryGetTrustedExecutable(targetPath, out var trustedTarget))
        {
            throw new InvalidDataException("The managed yt-dlp copy failed path validation.");
        }
        return trustedTarget;
    }

    private string GetManagedChildPath(string fileName)
    {
        if (!PathTrust.TryGetSafeChildPath(managedToolsDirectory, fileName, out var path))
        {
            throw new InvalidDataException($"The managed tool filename '{fileName}' is invalid.");
        }
        return path;
    }

    private bool UsesConfiguredYtDlp(string locatedPath) =>
        PathTrust.TryGetTrustedExecutable(settingsService.Current.YtDlpPath, out var configuredPath) &&
        configuredPath.Equals(locatedPath, StringComparison.OrdinalIgnoreCase);

    private string GetToolSource(string path)
    {
        if (path.Length == 0) return "Missing";
        var fullPath = Path.GetFullPath(path);
        if (Path.GetDirectoryName(fullPath)!.Equals(managedToolsDirectory, StringComparison.OrdinalIgnoreCase)) return "Managed by Ray's Loader";
        if (Path.GetDirectoryName(fullPath)!.Equals(bundledToolsDirectory, StringComparison.OrdinalIgnoreCase)) return "Bundled with Ray's Loader";
        if (UsesConfiguredYtDlp(fullPath)) return "Custom selection";
        return "System or legacy tool";
    }

    /// <summary>
    /// Puts the previous yt-dlp back and removes the rollback copy only once the restored
    /// file is identical to it. If that is not possible, the copy is kept for the next update.
    /// </summary>
    private static async Task RestoreRollbackAsync(string rollbackPath, string targetPath, Exception cause)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(rollbackPath, targetPath, overwrite: true);
                if (!HaveSameContent(rollbackPath, targetPath)) throw new IOException("The restored file is incomplete.");
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == RestoreAttempts)
                {
                    throw new IOException(
                        $"{cause.Message} The previous yt-dlp could not be restored: {exception.Message} A recovery copy was kept at {rollbackPath}. Check for updates again to restore it.",
                        cause);
                }
                // Windows can keep the executable locked for a moment after its process ends.
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt)).ConfigureAwait(false);
            }
        }

        TryDeleteManagedFile(rollbackPath);
    }

    /// <summary>
    /// A rollback copy that is still there means an earlier restore failed or the app closed
    /// during an update. It is used only when the managed yt-dlp does not work and the copy does.
    /// </summary>
    private async Task RecoverFailedRestoreAsync(CancellationToken cancellationToken)
    {
        var tools = toolLocator.Locate(settingsService.Current);
        if (UsesConfiguredYtDlp(tools.YtDlp)) return;
        var rollbackPath = GetManagedChildPath(RollbackFileName);
        if (!PathTrust.TryGetTrustedExecutable(rollbackPath, out _)) return;
        var managedPath = GetManagedChildPath(YtDlpFileName);
        if (await RunsAsync(managedPath, tools, cancellationToken).ConfigureAwait(false) ||
            !await RunsAsync(rollbackPath, tools, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await RestoreRollbackAsync(rollbackPath, managedPath, new YtDlpException("The managed yt-dlp does not run.")).ConfigureAwait(false);
    }

    private async Task<bool> RunsAsync(string executable, ToolPaths tools, CancellationToken cancellationToken)
    {
        if (!PathTrust.TryGetTrustedExecutable(executable, out _)) return false;
        try
        {
            await ReadYtDlpVersionAsync(executable, tools, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is YtDlpException or ProcessLaunchException)
        {
            return false;
        }
    }

    private static bool HaveSameContent(string first, string second)
    {
        using var firstStream = File.OpenRead(first);
        using var secondStream = File.OpenRead(second);
        return firstStream.Length == secondStream.Length && SHA256.HashData(firstStream).AsSpan().SequenceEqual(SHA256.HashData(secondStream));
    }

    private static void DeleteManagedFile(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    // A leftover copy is harmless: the next update replaces it when the managed yt-dlp works.
    private static void TryDeleteManagedFile(string path)
    {
        try
        {
            DeleteManagedFile(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }

    // Stable versions are dates. Nightly and master builds add a time, and some builds a suffix.
    [GeneratedRegex(@"^\d{4}\.\d{1,2}\.\d{1,2}(\.\d+)?([-+@.][0-9A-Za-z._-]+)?$")]
    private static partial Regex YtDlpVersionRegex();

    private static string CreateHealthMessage(ToolHealthSnapshot snapshot)
    {
        if (!snapshot.HasYtDlp) return "yt-dlp is missing.";
        if (!snapshot.HasFfmpeg || !snapshot.HasFfprobe) return "yt-dlp is available, but FFmpeg or ffprobe is missing.";
        if (!snapshot.HasJavaScriptRuntime) return "Core tools are available. Install Deno 2.3+ or Node 22+ for reliable YouTube extraction.";
        return "The download engine is ready.";
    }

    private static string NormalizeVersion(string value)
    {
        var trimmed = value.Trim();
        foreach (var prefix in new[] { "ffmpeg version ", "ffprobe version ", "v" })
        {
            if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            trimmed = trimmed[prefix.Length..];
            break;
        }
        var separator = trimmed.IndexOf(' ');
        return separator > 0 ? trimmed[..separator] : trimmed;
    }

    private static string FirstNonEmptyLine(params IReadOnlyList<string>[] sources) =>
        sources.SelectMany(source => source).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim() ?? string.Empty;

    private sealed record ToolOutput(ProcessRunResult Result, IReadOnlyList<string> StandardOutput, IReadOnlyList<string> StandardError);
}
