using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RaysLoader.Models;
using RaysLoader.ProcessManagement;
using RaysLoader.Settings;

namespace RaysLoader.Services;

/// <summary>Analyzes links and runs downloads; the queue runs downloads through <see cref="IDownloadExecutor"/>.</summary>
public interface IYtDlpService : IDownloadExecutor
{
    Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default);
}

public sealed partial class YtDlpService(
    IProcessRunnerService processRunner,
    IYtDlpArgumentBuilder argumentBuilder,
    IProgressParserService progressParser,
    IToolLocatorService toolLocator,
    IToolMaintenanceService toolMaintenanceService,
    ISettingsService settingsService,
    IUiDispatcher dispatcher) : IYtDlpService
{
    // Kept per task so that Retry can resume a stopped full-quality clip. Locked while a run
    // claims one and while DiscardAllAsync decides which are free, so that both never get it.
    private readonly ConcurrentDictionary<Guid, ClipWorkspace> _clipWorkspaces = new();
    // Given up by their downloads, but not deleted yet. Only folders that were created here
    // are ever in these two, so nothing is deleted because of its name.
    private readonly ConcurrentDictionary<ClipWorkspace, byte> _discardedWorkspaces = new();

    public async Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        await toolMaintenanceService.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
        var settings = settingsService.Current;
        var tools = toolLocator.Locate(settings);
        EnsureToolExists(tools.YtDlp, "yt-dlp");
        var standardOutput = new StringBuilder();
        var errors = new StringBuilder();
        var result = await processRunner.RunAsync(
            new ProcessRequest(
                tools.YtDlp,
                argumentBuilder.BuildProbeArguments(request.Url, request, tools.JavaScriptRuntime, settings),
                Environment: YtDlpProcessEnvironment.Create(tools)),
            line =>
            {
                (line.IsError ? errors : standardOutput).AppendLine(line.Text);
                return ValueTask.CompletedTask;
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.WasCancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var output = standardOutput.ToString();
        // yt-dlp also exits with an error when only a playlist entry is unavailable.
        // It still prints the playlist then, and its other entries can be downloaded.
        if (result.ExitCode != 0 && !IsPlaylistOutput(output))
        {
            throw new YtDlpException(ClassifyError(CreateRedactor(settings, request).Redact(errors.ToString()), request));
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            return ParseMetadata(request.Url, document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new YtDlpException("yt-dlp returned metadata that Ray's Loader could not read.", exception);
        }
    }

    public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => ExecuteAsync(task, dispatcher, cancellationToken);

    public async Task ExecuteAsync(DownloadTask task, IUiDispatcher updates, CancellationToken cancellationToken)
    {
        await toolMaintenanceService.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
        // The app may have closed, and its folders been cleaned up, while this was waiting.
        cancellationToken.ThrowIfCancellationRequested();
        var settings = settingsService.Current;
        var tools = toolLocator.Locate(settings);
        EnsureToolExists(tools.YtDlp, "yt-dlp");
        if ((task.Request.Mode is not DownloadMode.VideoOnly || task.Request.Trim.Enabled) && !File.Exists(tools.Ffmpeg))
        {
            throw new MissingToolException("FFmpeg was not found. Open Settings and validate or select FFmpeg.");
        }

        if (!task.Request.Trim.Enabled)
        {
            await DownloadAsync(task, updates, settings, tools, plan: null, workspace: null, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Rejects an output that cannot be kept safe before anything is created or started.
        var plan = ClipOutputPlan.Create(task.Request, settings);
        var workspace = await ClaimWorkspaceAsync(task, plan, settings.PreserveTemporaryFiles, cancellationToken).ConfigureAwait(false);
        var completed = false;
        try
        {
            workspace.Prepare(settings.PreserveTemporaryFiles);
            completed = await DownloadAsync(task, updates, settings, tools, plan, workspace, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            workspace.EndUse();
            // A stopped or failed full-quality download continues from its partial source on
            // Retry. FFmpeg cannot continue a partial section, so that is never worth keeping.
            var resumable = !completed && task.Request.Trim.Method is ClipDownloadMethod.DownloadThenTrim && !workspace.IsEmpty;
            if (!resumable) await DiscardAsync(task).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The folder of the earlier attempt when it was meant to write the same files, so that
    /// this one can continue them, and otherwise a new folder in place of it. It belongs to
    /// the run until <see cref="ClipWorkspace.EndUse"/>.
    /// </summary>
    private async Task<ClipWorkspace> ClaimWorkspaceAsync(DownloadTask task, ClipOutputPlan plan, bool keepSource, CancellationToken cancellationToken)
    {
        if (_clipWorkspaces.TryGetValue(task.Id, out var earlier) && !earlier.CanContinueWith(plan))
        {
            task.AppendLog("The output settings have changed since the last attempt, so this download starts from the beginning.");
            await DiscardAsync(task, keepSource).ConfigureAwait(false);
        }
        lock (_clipWorkspaces)
        {
            // Closing the app cancels every run before it deletes the folders.
            cancellationToken.ThrowIfCancellationRequested();
            var workspace = _clipWorkspaces.GetOrAdd(task.Id, _ => ClipWorkspace.Create(plan));
            workspace.BeginUse();
            return workspace;
        }
    }

    /// <summary>Deletes the working files kept for a retry, once the download can no longer be retried.</summary>
    public Task DiscardAsync(DownloadTask task) => DiscardAsync(task, keepSource: null);

    private async Task DiscardAsync(DownloadTask task, bool? keepSource)
    {
        if (!_clipWorkspaces.TryGetValue(task.Id, out var workspace) || workspace.IsInUse) return;
        // In this order, so that DiscardAllAsync always finds it in one of the two.
        _discardedWorkspaces[workspace] = 0;
        _clipWorkspaces.TryRemove(task.Id, out _);
        if (!await DeleteAsync(workspace, keepSource).ConfigureAwait(false))
            task.AppendLog($"WARNING: Some temporary clip files are still in use. Ray's Loader will try to delete them again when it closes: {workspace.Root}");
    }

    /// <summary>
    /// Deletes the working files of every clip, because the app is about to close and could
    /// not find them again. A clip that is retried after this starts from the beginning.
    /// The files of a run that has not ended are left alone: it still needs them, whether or
    /// not Windows would let them be deleted. Returns every folder that is left.
    /// </summary>
    public async Task<IReadOnlyList<string>> DiscardAllAsync()
    {
        var inUse = new List<ClipWorkspace>();
        lock (_clipWorkspaces)
        {
            foreach (var (id, workspace) in _clipWorkspaces)
            {
                if (workspace.IsInUse)
                {
                    inUse.Add(workspace);
                    continue;
                }
                _discardedWorkspaces[workspace] = 0;
                _clipWorkspaces.TryRemove(id, out _);
            }
        }
        var workspaces = _discardedWorkspaces.Keys.ToArray();
        var deleted = await Task.WhenAll(workspaces.Select(workspace => DeleteAsync(workspace))).ConfigureAwait(false);
        return inUse.Where(workspace => Directory.Exists(workspace.Root))
            .Concat(workspaces.Where((_, index) => !deleted[index]))
            .Select(workspace => workspace.Root).ToArray();
    }

    private async Task<bool> DeleteAsync(ClipWorkspace workspace, bool? keepSource = null)
    {
        var deleted = await workspace.DeleteAsync(keepSource).ConfigureAwait(false);
        if (deleted) _discardedWorkspaces.TryRemove(workspace, out _);
        return deleted;
    }

    /// <summary>
    /// Runs yt-dlp and finishes the clip when there is one. Clips are built in
    /// <paramref name="workspace"/> and moved from there as <paramref name="plan"/> says.
    /// Returns false when the download was cancelled.
    /// </summary>
    private async Task<bool> DownloadAsync(DownloadTask task, IUiDispatcher updates, AppSettings settings, ToolPaths tools, ClipOutputPlan? plan, ClipWorkspace? workspace, CancellationToken cancellationToken)
    {
        updates.Enqueue(() =>
        {
            task.State = DownloadState.Preparing;
            task.StatusText = "Preparing";
            task.CurrentOperation = "Starting yt-dlp...";
            task.StartedAt = DateTimeOffset.UtcNow;
        });
        // Log lines are added where they happen instead of through the UI thread. A download
        // can print thousands, and this also keeps them in the order they were printed.
        task.AppendLog("Starting yt-dlp and resolving the selected media streams.");

        var redactor = CreateRedactor(settings, task.Request);
        var lastProgressUpdate = DateTimeOffset.MinValue;
        // yt-dlp leaves out what it does not know. Each update has the last known values instead, because
        // the one before it may never be shown.
        var shown = new ProgressSnapshot();
        using var activityCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var seekTimeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var downloadThenTrim = task.Request.Trim.Enabled && task.Request.Trim.Method is ClipDownloadMethod.DownloadThenTrim;
        var enforceSeekTimeout = task.Request.Trim.Enabled && !downloadThenTrim;
        if (enforceSeekTimeout)
        {
            seekTimeoutCancellation.CancelAfter(TimeSpan.FromMinutes(2));
        }
        // Set from yt-dlp's output once the media is resolved; the clip monitor
        // uses it to count only this download's partial files.
        string? mediaId = null;
        string? outputFile = null;
        var activityTask = workspace is not null
            ? MonitorTrimActivityAsync(task, workspace.Root, task.Request.SubfolderByTitle || plan is { HasCustomTemplate: true }, () => Volatile.Read(ref mediaId), updates, seekTimeoutCancellation, downloadThenTrim, activityCancellation.Token)
            : Task.CompletedTask;
        ProcessRunResult result;
        try
        {
            result = await processRunner.RunAsync(
                new ProcessRequest(
                    tools.YtDlp,
                    argumentBuilder.BuildDownloadArguments(task.Request, settings, tools.FfmpegDirectory, tools.JavaScriptRuntime, workspace is null ? null : plan?.BuildArguments(workspace.Root)),
                    Environment: YtDlpProcessEnvironment.Create(tools)),
                line =>
                {
                    if (workspace is not null && line.Text.StartsWith(AnnouncedMedia.Prefix, StringComparison.Ordinal))
                    {
                        // Only for Ray's Loader, so it is not logged.
                        if (AnnouncedMedia.Parse(line.Text[AnnouncedMedia.Prefix.Length..]) is { } announced) workspace.MediaAnnounced(announced);
                        return ValueTask.CompletedTask;
                    }
                    task.AppendLog(redactor.Redact(line.Text), line.IsError, line.Timestamp);
                    if (workspace is not null && !line.IsError && MediaFileRegex().Match(line.Text) is { Success: true } media) workspace.MediaNamed(media.Groups["file"].Value);
                    if (line.Text.StartsWith("rays-title:", StringComparison.Ordinal))
                    {
                        updates.Enqueue(() =>
                        {
                            task.Title = line.Text["rays-title:".Length..].Trim();
                            task.State = DownloadState.Downloading;
                            task.StatusText = downloadThenTrim ? "Downloading source" : task.Request.Trim.Enabled ? "Downloading clip" : "Downloading";
                            task.CurrentOperation = downloadThenTrim
                                ? "Downloading the full-quality source before trimming..."
                                : task.Request.Trim.Enabled ? "FFmpeg is seeking to the clip start..." : "Starting media transfer...";
                        });
                        if (task.Request.Trim.Enabled)
                        {
                            if (downloadThenTrim)
                            {
                                task.AppendLog($"Full-quality clip mode is downloading the selected source streams first. FFmpeg will then keep {FormatDuration(task.Request.Trim.StartSeconds)} through {FormatDuration(task.Request.Trim.EndSeconds)} and {(settings.PreserveTemporaryFiles ? "keep the full source beside the clip" : "discard the temporary source files")}.");
                            }
                            else
                            {
                                task.AppendLog($"FFmpeg is seeking to {FormatDuration(task.Request.Trim.StartSeconds)} and will download {FormatDuration(task.Request.Trim.EndSeconds - task.Request.Trim.StartSeconds)}. Seeking in very long remote files can take several minutes.");
                                if (task.Request.Trim.Method is ClipDownloadMethod.FastPartialDownload)
                                {
                                    task.AppendLog("Fast partial mode is enabled. A lower-resolution combined stream may be used when it can seek more reliably.");
                                }
                            }
                        }
                    }
                    else if (line.Text.StartsWith(YtDlpArgumentBuilder.MediaIdPrefix, StringComparison.Ordinal))
                    {
                        Volatile.Write(ref mediaId, line.Text[YtDlpArgumentBuilder.MediaIdPrefix.Length..].Trim());
                    }
                    else if (line.Text.StartsWith("rays-file:", StringComparison.Ordinal))
                    {
                        var path = line.Text["rays-file:".Length..].Trim();
                        Volatile.Write(ref outputFile, path);
                        // A clip's file is still in its workspace here; its final path is set once it is published.
                        if (workspace is null) updates.Enqueue(() => task.OutputFilename = path);
                        else if (downloadThenTrim && path.Length > 0) workspace.MediaReported(path);
                    }
                    else if (progressParser.TryParse(line.Text, out var progress))
                    {
                        seekTimeoutCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                        var now = DateTimeOffset.UtcNow;
                        if (now - lastProgressUpdate >= TimeSpan.FromMilliseconds(100) || progress.Percent >= 100 || progress.Operation != "Downloading")
                        {
                            lastProgressUpdate = now;
                            shown = progress = progress with
                            {
                                Percent = progress.Percent ?? shown.Percent,
                                Speed = progress.Speed.Length > 0 ? progress.Speed : shown.Speed,
                                Eta = progress.Eta.Length > 0 ? progress.Eta : shown.Eta,
                            };
                            var snapshot = progress;
                            if (snapshot.Operation == "Downloading") updates.EnqueueProgress(() => ApplyProgress(task, snapshot));
                            else updates.Enqueue(() => ApplyProgress(task, snapshot));
                        }
                    }

                    return ValueTask.CompletedTask;
                },
                processId => updates.Enqueue(() => task.ProcessId = processId),
                seekTimeoutCancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            activityCancellation.Cancel();
            try { await activityTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (activityCancellation.IsCancellationRequested) { }
            workspace?.ProcessEnded();
        }

        if (result.WasCancelled)
        {
            if (enforceSeekTimeout && seekTimeoutCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new YtDlpException("The source could not seek to the clip within 2 minutes. Retry with 'Fast partial download' or use 'Full quality, then trim'.");
            }

            updates.Enqueue(() =>
            {
                task.StatusText = "Cancelled";
                task.ProcessId = null;
                // Last, because the user can retry as soon as it shows.
                task.State = DownloadState.Cancelled;
            });
            return false;
        }

        if (result.ExitCode != 0)
        {
            throw new YtDlpException($"yt-dlp exited with code {result.ExitCode}. Open the task log for details.");
        }

        if (workspace is not null)
        {
            var file = Volatile.Read(ref outputFile);
            var download = string.IsNullOrEmpty(file) ? null : Path.GetFullPath(file, workspace.Root);
            // The clip's folder is the only place where a file is certain to be this download's own.
            if (download is not null && !workspace.Contains(download))
                throw new YtDlpException($"yt-dlp saved this clip outside its temporary folder, so Ray's Loader left it alone: {download}. Remove options that change the output from the advanced arguments and retry.");
            var clip = downloadThenTrim
                ? await TrimDownloadedFileAsync(task, updates, tools, workspace, download, cancellationToken).ConfigureAwait(false)
                : PublishPartialClip(task, workspace, download);
            if (clip is not null) updates.Enqueue(() => task.OutputFilename = clip);
        }

        updates.Enqueue(() =>
        {
            task.ProgressPercent = 100;
            task.State = DownloadState.Completed;
            task.StatusText = "Completed";
            task.CurrentOperation = string.Empty;
            task.ProcessId = null;
            task.CompletedAt = DateTimeOffset.UtcNow;
        });
        return true;
    }

    /// <summary>
    /// Cuts the full-quality source into the clip, publishes it, and keeps the source
    /// beside it when temporary files are preserved. Returns the clip path.
    /// </summary>
    private async Task<string> TrimDownloadedFileAsync(DownloadTask task, IUiDispatcher updates, ToolPaths tools, ClipWorkspace workspace, string? source, CancellationToken cancellationToken)
    {
        if (source is null)
        {
            throw new YtDlpException("yt-dlp did not report the downloaded file, so the clip could not be trimmed.");
        }
        if (!File.Exists(source))
        {
            throw new YtDlpException("The downloaded file could not be found, so the clip could not be trimmed.");
        }

        workspace.SourceCompleted(source);
        // Stopped just as the source finished: do not start another process.
        cancellationToken.ThrowIfCancellationRequested();
        var clipName = Path.GetFileName(ClipPathFor(source));
        // FFmpeg picks the container from the extension.
        var trimmed = workspace.NewTrimFile(Path.GetExtension(source));
        updates.Enqueue(() =>
        {
            task.State = DownloadState.Processing;
            task.StatusText = "Trimming";
            task.CurrentOperation = "Trimming the clip with FFmpeg...";
        });
        task.AppendLog($"Trimming the download to {FormatDuration(task.Request.Trim.StartSeconds)} through {FormatDuration(task.Request.Trim.EndSeconds)}.");

        string clip;
        try
        {
            var result = await processRunner.RunAsync(
                new ProcessRequest(tools.Ffmpeg, argumentBuilder.BuildTrimArguments(task.Request.Trim, source, trimmed),
                    Environment: YtDlpProcessEnvironment.Create(tools)),
                line =>
                {
                    task.AppendLog(line.Text, line.IsError, line.Timestamp);
                    return ValueTask.CompletedTask;
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.WasCancelled) throw new OperationCanceledException(cancellationToken);
            if (result.ExitCode != 0 || !File.Exists(trimmed))
            {
                throw new YtDlpException($"FFmpeg could not trim the clip (exit code {result.ExitCode}). Open the task log for details.");
            }

            clip = workspace.PublishClip(trimmed, source, clipName);
        }
        finally
        {
            TryDelete(trimmed);
        }

        PublishRemainingFiles(task, workspace, clip, Path.GetFileNameWithoutExtension(clipName));
        return clip;
    }

    /// <summary>Publishes a clip that yt-dlp cut itself. Returns null when advanced arguments made it write only other files, such as subtitles.</summary>
    private string? PublishPartialClip(DownloadTask task, ClipWorkspace workspace, string? download)
    {
        if (download is not null && !File.Exists(download))
        {
            throw new YtDlpException("yt-dlp finished, but the clip file could not be found. Open the task log for details.");
        }

        string? clip;
        try
        {
            clip = download is null ? null : workspace.PublishClip(download, download, Path.GetFileName(download));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A partial clip cannot be continued by a retry, so deleting it would lose a complete one.
            _clipWorkspaces.TryRemove(task.Id, out _);
            throw new YtDlpException($"The clip is complete, but could not be moved to its folder. It was left here: {download}. {exception.Message}", exception);
        }
        var others = PublishRemainingFiles(task, workspace, clip, Path.GetFileNameWithoutExtension(download) ?? string.Empty);
        if (clip is null && others == 0) throw new YtDlpException("yt-dlp finished without saving a clip. Open the task log for details.");
        return clip;
    }

    // The clip is already in place, so a problem with an extra file must not fail the download.
    private int PublishRemainingFiles(DownloadTask task, ClipWorkspace workspace, string? clip, string downloadStem)
    {
        try
        {
            return workspace.PublishRemaining(clip, downloadStem);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Forgetting the workspace leaves the files where they are instead of deleting them.
            _clipWorkspaces.TryRemove(task.Id, out _);
            task.AppendLog($"WARNING: Some files that belong to the clip could not be moved and were left in {workspace.Root}: {exception.Message}");
            return 1;
        }
    }

    /// <summary>The clip file name: the source name without the full-source marker.</summary>
    internal static string ClipPathFor(string source)
    {
        var name = Path.GetFileNameWithoutExtension(source);
        if (name.EndsWith(YtDlpArgumentBuilder.FullSourceMarker, StringComparison.Ordinal))
            name = name[..^YtDlpArgumentBuilder.FullSourceMarker.Length];
        else
            name += ".clip";
        return Path.Combine(Path.GetDirectoryName(source)!, name + Path.GetExtension(source));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // It is inside the clip's workspace, which is deleted or reused as a whole.
        }
    }

    private static void ApplyProgress(DownloadTask task, ProgressSnapshot progress)
    {
        if (progress.Percent is { } percent)
        {
            task.ProgressPercent = percent;
        }

        if (progress.Speed.Length > 0)
        {
            task.DownloadSpeed = progress.Speed;
        }

        if (progress.Eta.Length > 0)
        {
            task.Eta = progress.Eta;
        }

        if (progress.Operation.Length > 0)
        {
            task.CurrentOperation = progress.Operation;
            task.State = progress.Operation == "Downloading" ? DownloadState.Downloading : DownloadState.Processing;
            task.StatusText = progress.Operation;
        }
    }

    private static async Task MonitorTrimActivityAsync(
        DownloadTask task,
        string directory,
        bool anyName,
        Func<string?> mediaId,
        IUiDispatcher updates,
        CancellationTokenSource seekTimeoutCancellation,
        bool downloadThenTrim,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var nextLogAt = TimeSpan.FromSeconds(30);
        var announcedOutput = false;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            var elapsed = DateTimeOffset.UtcNow - started;
            var receivedBytes = FindClipPartialBytes(directory, task.Request.Trim, mediaId(), started.UtcDateTime, anyName);
            if (receivedBytes > 0)
            {
                seekTimeoutCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            updates.Enqueue(() =>
            {
                if (task.State is DownloadState.Processing or DownloadState.Completed or DownloadState.Failed or DownloadState.Cancelled) return;
                task.State = DownloadState.Downloading;
                task.StatusText = downloadThenTrim ? "Downloading source" : "Downloading clip";
                task.CurrentOperation = downloadThenTrim
                    ? receivedBytes > 0
                        ? $"Downloading full-quality source - {FormatBytes(receivedBytes)} received"
                        : $"Preparing full-quality source download - {elapsed:mm\\:ss} elapsed"
                    : receivedBytes > 0
                        ? $"Downloading selected section - {FormatBytes(receivedBytes)} received"
                        : $"FFmpeg is seeking to the clip start - {elapsed:mm\\:ss} elapsed";
                if (receivedBytes > 0 && !announcedOutput)
                {
                    announcedOutput = true;
                    task.AppendLog(downloadThenTrim
                        ? $"The full-quality source download started ({FormatBytes(receivedBytes)} received)."
                        : $"FFmpeg started writing the selected section ({FormatBytes(receivedBytes)} received).");
                }
                else if (elapsed >= nextLogAt)
                {
                    task.AppendLog(receivedBytes > 0
                        ? $"{(downloadThenTrim ? "Source" : "Clip")} transfer is active: {FormatBytes(receivedBytes)} received."
                        : downloadThenTrim
                            ? $"The full-quality source download is still preparing ({elapsed:mm\\:ss} elapsed)."
                            : $"FFmpeg is still seeking in the remote source ({elapsed:mm\\:ss} elapsed).");
                    nextLogAt += TimeSpan.FromSeconds(30);
                }
            });
        }
    }

    /// <summary>
    /// Sums the partial files that belong to this clip. Other downloads can share the
    /// output folder, so a file must carry this clip's range tag and the media id that
    /// the clip file name template includes. An id with characters yt-dlp would replace
    /// in a file name is matched on the range tag alone, so the seek timeout never fires
    /// on a transfer that is actually running. With <paramref name="anyName"/>, for a
    /// custom file name in a folder that holds nothing else, every partial file counts.
    /// </summary>
    internal static long FindClipPartialBytes(string outputDirectory, TrimRange trim, string? mediaId, DateTime startedUtc, bool anyName = false)
    {
        if (string.IsNullOrEmpty(mediaId)) return 0;
        var rangeTag = YtDlpArgumentBuilder.ClipRangeTag(trim);
        var idTag = mediaId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 ? $"[{mediaId}]" : string.Empty;
        try
        {
            if (!Directory.Exists(outputDirectory)) return 0;
            return Directory.EnumerateFiles(outputDirectory, "*.part", anyName ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .Where(file => (anyName || (file.Name.Contains(rangeTag, StringComparison.Ordinal) && file.Name.Contains(idTag, StringComparison.Ordinal)))
                    && file.LastWriteTimeUtc >= startedUtc.AddSeconds(-2))
                .Sum(file => file.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return 0;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private static string FormatDuration(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"hh\:mm\:ss\.fff");

    private static MediaMetadata ParseMetadata(string url, JsonElement root)
    {
        var isPlaylist = TryGetEntries(root, out _);
        var media = FindFirstMedia(root);
        var formats = new List<MediaFormat>();
        if (media.TryGetProperty("formats", out var formatElements) && formatElements.ValueKind is JsonValueKind.Array)
        {
            foreach (var format in formatElements.EnumerateArray())
            {
                formats.Add(new MediaFormat(
                    ReadString(format, "format_id"),
                    ReadString(format, "ext"),
                    ReadString(format, "resolution"),
                    ReadString(format, "vcodec"),
                    ReadString(format, "acodec"),
                    ReadDouble(format, "tbr"),
                    ReadLong(format, "filesize") ?? ReadLong(format, "filesize_approx")));
            }
        }

        var liveStatus = ReadString(media, "live_status");
        var isLive = ReadBoolean(media, "is_live") || liveStatus is "is_live" or "is_upcoming";
        return new MediaMetadata(
            url,
            ReadString(root, "title").Length > 0 ? ReadString(root, "title") : ReadString(media, "title"),
            ReadString(media, "thumbnail").Length > 0 ? ReadString(media, "thumbnail") : ReadString(root, "thumbnail"),
            ReadDouble(media, "duration"),
            isPlaylist,
            isLive,
            formats,
            ReadString(media, "extractor_key").Length > 0
                ? ReadString(media, "extractor_key")
                : ReadString(root, "extractor_key"));
    }

    private static bool IsPlaylistOutput(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            return TryGetEntries(document.RootElement, out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetEntries(JsonElement element, out JsonElement entries)
    {
        entries = default;
        return element.ValueKind is JsonValueKind.Object && element.TryGetProperty("entries", out entries) && entries.ValueKind is JsonValueKind.Array;
    }

    /// <summary>
    /// The first available media, also inside nested playlists such as a channel's tabs.
    /// Unavailable entries are null; a playlist without a usable entry describes itself.
    /// </summary>
    private static JsonElement FindFirstMedia(JsonElement element)
    {
        while (TryGetEntries(element, out var entries))
        {
            var first = entries.EnumerateArray().FirstOrDefault(entry => entry.ValueKind is JsonValueKind.Object);
            if (first.ValueKind is not JsonValueKind.Object) break;
            element = first;
        }
        return element;
    }

    private static CredentialRedactor CreateRedactor(AppSettings settings, DownloadRequest request) =>
        new([settings.Proxy, .. AdvancedArguments.Read(settings, request, ignoreUnreadable: true).Values(AdvancedArguments.Proxy)]);

    internal static string ClassifyError(string error, DownloadRequest? request = null)
    {
        var normalized = error.ToLowerInvariant();
        if (IsFlickrUrl(request?.Url) && normalized.Contains("not a video"))
            return "This Flickr URL is a still photo. yt-dlp's Flickr extractor only downloads videos, so browser authentication cannot download this item.";
        if (normalized.Contains("unsupported url")) return "This website or URL is not supported by the installed yt-dlp version.";
        if (normalized.Contains("http error 401") || normalized.Contains("unauthorized"))
            return HasAuthentication(request)
                ? "The website rejected the supplied sign-in cookies (HTTP 401). Refresh the media page in the selected browser, confirm you can view it, and analyze again."
                : "The website requires authentication (HTTP 401). Open Authentication, sign in through your browser, and analyze again.";
        if (normalized.Contains("http error 403") || normalized.Contains("forbidden"))
            return HasAuthentication(request)
                ? "The website refused the authenticated request (HTTP 403). The browser cookies were supplied but were not accepted; refresh the media page and retry, or use a cookies.txt file."
                : "The website refused access (HTTP 403). Authentication, region restrictions, or anti-bot protection may be required.";
        if (normalized.Contains("sign in") || normalized.Contains("log in") || normalized.Contains("login") || normalized.Contains("cookies"))
            return "This media requires authentication. Open Authentication, sign in through your browser, and analyze again.";
        // Match whole phrases: a bare "age" also matches "webpage", "page", "image", and "message".
        if (AgeRestrictionRegex().IsMatch(normalized)) return "This media appears to be age restricted. Authentication cookies may be required.";
        if (GeoRestrictionRegex().IsMatch(normalized)) return "This media is not available in the current region.";
        if (normalized.Contains("unable to download") || normalized.Contains("network")) return "The media website could not be reached. Check the network connection and try again.";
        return string.IsNullOrWhiteSpace(error) ? "yt-dlp could not analyze this URL." : error.Trim();
    }

    private static bool HasAuthentication(DownloadRequest? request) =>
        !string.IsNullOrWhiteSpace(request?.BrowserCookies) || !string.IsNullOrWhiteSpace(request?.CookiesFile);

    private static bool IsFlickrUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("flickr.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".flickr.com", StringComparison.OrdinalIgnoreCase));

    private static void EnsureToolExists(string path, string displayName)
    {
        if (!File.Exists(path))
        {
            throw new MissingToolException($"{displayName} was not found. Open Settings to select or install it.");
        }
    }

    private static string ReadString(JsonElement element, string name) => element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    private static bool ReadBoolean(JsonElement element, string name) => element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True;
    private static double? ReadDouble(JsonElement element, string name) => element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number && value.TryGetDouble(out var result) ? result : null;
    private static long? ReadLong(JsonElement element, string name) => element.ValueKind is JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Number && value.TryGetInt64(out var result) ? result : null;

    /// <summary>
    /// How yt-dlp mentions a media file it downloads, merges or converts, and subtitles. This adds
    /// files that are not announced beforehand, such as separate chapters.
    /// </summary>
    [GeneratedRegex("""^\[\w+\] (?:(?:[^:]*; )?Destination: (?<file>.+)|Merging formats into "(?<file>.+)"|(?<file>.+) has already been downloaded)$""")]
    private static partial Regex MediaFileRegex();

    [GeneratedRegex(@"\bage[- ]?(restrict|gate|verif|limit)|\bconfirm (your|you are of) age\b|inappropriate for some users")]
    private static partial Regex AgeRestrictionRegex();

    [GeneratedRegex(@"\bgeo[- ]?(restrict|block|fenc)|\bnot (made )?available in your (country|region)\b|\bin your country\b")]
    private static partial Regex GeoRestrictionRegex();
}

public sealed class YtDlpException(string message, Exception? innerException = null) : Exception(message, innerException);
public sealed class MissingToolException(string message) : Exception(message);
