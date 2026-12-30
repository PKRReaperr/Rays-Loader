using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using RaysLoader.Models;
using RaysLoader.ProcessManagement;
using RaysLoader.Settings;

namespace RaysLoader.Services;

internal sealed record BunkrDownloadLimits
{
    /// <summary>Without any output. It has to outlast gallery-dl's own waits of about a minute before the transfer.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>For one run, however active it is, because nothing else can use Bunkr meanwhile.</summary>
    public TimeSpan MaximumRunTime { get; init; } = TimeSpan.FromHours(12);

    public int MaximumLineLength { get; init; } = 8 * 1024;
}

/// <summary>
/// Saves one original Bunkr file with gallery-dl, tested with version 1.32.22. Every attempt reads
/// the file's page again, and the same process checks the identity of the file before it transfers
/// anything. An attempt never continues an earlier one, and what the tool prints is never shown,
/// logged or put in an error, because it can contain private and signed links.
/// </summary>
public sealed partial class BunkrDownloadExecutor : IDownloadExecutor
{
    private const string ProgressPrefix = "rays-progress:";

    // On standard output, for a file that this process downloaded. Not for one that it skipped.
    private const string SavedMarker = "rays-saved";

    // The tool prints no file names, and its progress in a form that is easy to recognize.
    private const string OutputMode = "output.mode={\"start\":\"\",\"skip\":\"\",\"success\":\"" + SavedMarker + "\\n\"," +
        "\"progress\":\"" + ProgressPrefix + "{0}|{1}|\\n\",\"progress-total\":\"" + ProgressPrefix + "{0}|{1}|{3}\\n\"}";

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    private readonly IProcessRunnerService _processRunner;
    private readonly IGalleryDlMaintenanceService _galleryDl;
    private readonly ISettingsService _settingsService;
    private readonly IUiDispatcher _dispatcher;
    private readonly BunkrRequestGate _gate;
    private readonly BunkrDownloadLimits _limits;

    // Only folders that were created here are ever in this, so nothing is deleted because of its name.
    private readonly ConcurrentDictionary<BunkrStaging, byte> _stagings = new();

    public BunkrDownloadExecutor(
        IProcessRunnerService processRunner, IGalleryDlMaintenanceService galleryDl, ISettingsService settingsService, IUiDispatcher dispatcher, BunkrRequestGate gate)
        : this(processRunner, galleryDl, settingsService, dispatcher, gate, new BunkrDownloadLimits()) { }

    internal BunkrDownloadExecutor(
        IProcessRunnerService processRunner,
        IGalleryDlMaintenanceService galleryDl,
        ISettingsService settingsService,
        IUiDispatcher dispatcher,
        BunkrRequestGate gate,
        BunkrDownloadLimits limits)
    {
        _processRunner = processRunner;
        _galleryDl = galleryDl;
        _settingsService = settingsService;
        _dispatcher = dispatcher;
        _gate = gate;
        _limits = limits;
    }

    internal BunkrStagingProbe? StagingProbe { get; init; }

    public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => ExecuteAsync(task, _dispatcher, cancellationToken);

    public async Task ExecuteAsync(DownloadTask task, IUiDispatcher updates, CancellationToken cancellationToken)
    {
        var original = Validate(task.Request);
        var directory = ResolveDirectory(task.Request);
        cancellationToken.ThrowIfCancellationRequested();
        if (_galleryDl.Locate().Length == 0)
        {
            updates.Enqueue(() =>
            {
                task.StatusText = "Preparing";
                task.IsProgressIndeterminate = true;
                task.CurrentOperation = "Installing gallery-dl...";
                task.State = DownloadState.Preparing;
            });
        }

        // Before the turn at the gate, because installing it or repairing it needs one itself.
        if ((await _galleryDl.EnsureAvailableAsync(cancellationToken).ConfigureAwait(false)).Length == 0) throw MissingTool();

        // The same as for the inspection. The other options of a request are for yt-dlp.
        var proxy = YtDlpArgumentBuilder.EffectiveProxy(_settingsService.Current, request: null);

        updates.Enqueue(() =>
        {
            task.StatusText = "Preparing";
            // Until the tool reports a total.
            task.IsProgressIndeterminate = true;
            task.ProgressPercent = 0;
            task.CurrentOperation = "Waiting for other Bunkr requests...";
            task.StartedAt = DateTimeOffset.UtcNow;
            task.State = DownloadState.Preparing;
        });

        string saved;
        BunkrStaging? staging = null;
        try
        {
            await _gate.EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_gate.ExcessiveCooldown is { } wait)
                    throw new BunkrDownloadException($"Bunkr is limiting requests. Try again in about {Math.Ceiling(wait.TotalMinutes):0} minutes.");
                await _gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
                // The app may have closed, and its folders been cleaned up, while this was waiting.
                cancellationToken.ThrowIfCancellationRequested();
                // The tool can have been replaced in the meantime, but not during the turn.
                var tool = _galleryDl.Locate();
                if (tool.Length == 0) throw MissingTool();

                try
                {
                    staging = BunkrStaging.Create(task.Id, directory, StagingProbe);
                    _stagings[staging] = 0;
                    staging.BeginUse();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw new BunkrDownloadException("The output folder could not be used. Check that it exists and can be written to.");
                }

                var diagnostics = new GalleryDlDiagnostics();
                var isSaved = false;
                try
                {
                    await TransferAsync(task, updates, CreateProcess(tool, proxy, original, staging), diagnostics, cancellationToken).ConfigureAwait(false);
                    saved = Save(staging, directory, task.Request, original);
                    isSaved = true;
                }
                finally
                {
                    // The tool can end well without the file, for example after the site limited it. Only
                    // the file itself shows that the transfer recovered, so the turn lasts until it is checked.
                    _gate.RunEnded(diagnostics, recovered: isSaved);
                }
            }
            finally
            {
                _gate.Leave();
            }
        }
        finally
        {
            if (staging is not null)
            {
                staging.EndUse();
                await DeleteAsync(staging, task).ConfigureAwait(false);
            }
        }

        task.AppendLog("The original file was saved.");
        updates.Enqueue(() =>
        {
            task.OutputFilename = saved;
            task.ProgressPercent = 100;
            task.IsProgressIndeterminate = false;
            task.CurrentOperation = string.Empty;
            task.CompletedAt = DateTimeOffset.UtcNow;
            task.StatusText = "Completed";
            // Last, because it is what the rest of the app waits for.
            task.State = DownloadState.Completed;
        });
    }

    /// <summary>Tries again to delete a folder that was still locked when its attempt ended.</summary>
    public async Task DiscardAsync(DownloadTask task)
    {
        foreach (var staging in _stagings.Keys.Where(staging => staging.Owner == task.Id && !staging.IsInUse)) await DeleteAsync(staging, task).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> DiscardAllAsync()
    {
        await Task.WhenAll(_stagings.Keys.Where(staging => !staging.IsInUse).Select(staging => DeleteAsync(staging))).ConfigureAwait(false);
        return _stagings.Keys.Select(staging => staging.Root).Where(Directory.Exists).ToArray();
    }

    private static MissingToolException MissingTool() => new(BunkrInspectionResult.MissingToolMessage);

    /// <summary>The request is data like any other, so nothing in it is used before it has been checked here.</summary>
    private static Original Validate(DownloadRequest request)
    {
        if (request is { Provider: DownloadProvider.Bunkr, BunkrFile: { Uuid: null, ProviderId: null or "" } })
            throw new BunkrDownloadException("This download has no file ID that can be checked, so nothing was requested. Remove it, read the Bunkr link again and add the file again.");

        if (request is { Provider: DownloadProvider.Bunkr, BunkrFile: { Kind: BunkrMediaKind.Video or BunkrMediaKind.Image } file } &&
            CreateFilter(file) is { } filter && file.SizeBytes is null or > 0 &&
            BunkrSource.Classify(file.Page).Source is { Kind: BunkrSourceKind.File } source &&
            // The app shows this link, so it has to be the one that is used.
            Uri.TryCreate(request.Url, UriKind.Absolute, out var url) && BunkrSource.Classify(url).Source == source &&
            BunkrFileName.Create(file.Name, file.Kind) is { } name)
        {
            return new Original(source.Page, filter, name, file.SizeBytes);
        }

        throw new BunkrDownloadException("This download does not describe one original Bunkr file. Remove it and add the file again.");
    }

    /// <summary>
    /// The expression that only the expected file passes, or null without a usable identity. A provider
    /// ID never replaces a UUID. Only hexadecimal or decimal digits get between the quotes.
    /// </summary>
    private static string? CreateFilter(BunkrOriginalFile file) => file.Uuid is { } uuid
        ? uuid == Guid.Empty ? null : $"uuid.lower() == '{uuid:D}'"
        : BunkrFileIdentity.IsProviderId(file.ProviderId) ? $"id_url == '{file.ProviderId}'" : null;

    private static string ResolveDirectory(DownloadRequest request)
    {
        try
        {
            return AppPaths.ResolveOutputDirectory(request.OutputDirectory);
        }
        catch (FormatException)
        {
            // Dropped, because its text contains the path.
            throw new BunkrDownloadException("The output folder is not valid. Remove this download and add it again with another folder.");
        }
    }

    private ProcessRequest CreateProcess(string tool, string? proxy, Original original, BunkrStaging staging) => GalleryDlCommand.Create(
        tool,
        proxy,
        _limits.MaximumLineLength,
        [
            "--no-mtime",
            // It would rename a file whose extension does not match its content.
            "-o", "downloader.adjust-extensions=false",
            "-o", OutputMode,
            // Relative to the working folder, because the tool expands variables in a path.
            "-D", ".",
            "-f", BunkrStaging.OriginalName,
            // Decides before the transfer. A page without an identity does not pass either.
            "--filter", original.Filter,
            original.Page.AbsoluteUri,
        ],
        staging.Root);

    /// <summary>Runs the tool to its end. Returns only if it reported that it downloaded one file.</summary>
    private async Task TransferAsync(DownloadTask task, IUiDispatcher updates, ProcessRequest request, GalleryDlDiagnostics diagnostics, CancellationToken cancellationToken)
    {
        task.AppendLog("Asking Bunkr for the original file with gallery-dl.");
        updates.Enqueue(() => task.CurrentOperation = "Getting the original file from Bunkr...");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        limit.CancelAfter(_limits.MaximumRunTime);
        idle.CancelAfter(_limits.IdleTimeout);

        var lastProgress = DateTimeOffset.MinValue;

        var savedFiles = 0;

        // One reader reads standard output, and another one everything else that matters.
        ValueTask ReadLine(ProcessOutputLine line)
        {
            if (!line.IsError)
            {
                if (line.Text == SavedMarker) Interlocked.Increment(ref savedFiles);
                return ValueTask.CompletedTask;
            }

            idle.CancelAfter(_limits.IdleTimeout);
            if (!line.Text.StartsWith(ProgressPrefix, StringComparison.Ordinal))
            {
                diagnostics.Observe(line.Text);
                return ValueTask.CompletedTask;
            }

            // The tool reports every few kilobytes.
            var now = DateTimeOffset.UtcNow;
            if (now - lastProgress >= ProgressInterval && ProgressRegex().Match(line.Text) is { Success: true } progress)
            {
                lastProgress = now;
                updates.EnqueueProgress(() => ShowProgress(task, progress));
            }
            return ValueTask.CompletedTask;
        }

        bool succeeded;
        try
        {
            var run = await _processRunner.RunAsync(request, ReadLine, processId => updates.Enqueue(() => task.ProcessId = processId), idle.Token).ConfigureAwait(false);
            // Also when it was stopped just as the transfer ended.
            cancellationToken.ThrowIfCancellationRequested();
            if (run.WasCancelled) throw new BunkrDownloadException("gallery-dl stopped responding or took too long, so the download was stopped.");
            // The tool can report an error and still end with 0.
            succeeded = run.ExitCode == 0 && !diagnostics.HasErrors;
        }
        catch (ProcessLaunchException)
        {
            // Dropped, because its text contains the path of the tool.
            throw new BunkrDownloadException("gallery-dl could not be started.");
        }
        finally
        {
            updates.Enqueue(() => task.ProcessId = null);
        }

        if (succeeded && savedFiles == 1) return;
        // It also ends well when its filter did not accept the file on the page, or when it skipped it.
        throw new BunkrDownloadException(succeeded && diagnostics.Problem is BunkrInspectionProblem.None
            ? "The Bunkr page no longer gives the expected file, so nothing was saved. Remove this download, read the Bunkr link again and add the file again."
            : Explain(diagnostics.Problem));
    }

    private static void ShowProgress(DownloadTask task, Match progress)
    {
        // Without a total there is no percentage to show, only that something arrives.
        var hasTotal = int.TryParse(progress.Groups["percent"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var percent);
        if (!hasTotal) task.IsProgressIndeterminate = true;
        task.ProgressPercent = hasTotal ? percent : 0;
        // After the percentage, so that an older one is never shown.
        if (hasTotal) task.IsProgressIndeterminate = false;
        task.DownloadSpeed = $"{progress.Groups["speed"].Value}B/s";
        task.CurrentOperation = hasTotal ? "Downloading" : $"Downloading - {progress.Groups["received"].Value}B received";
        task.StatusText = "Downloading";
        task.State = DownloadState.Downloading;
    }

    private static string Explain(BunkrInspectionProblem problem) => problem switch
    {
        BunkrInspectionProblem.RateLimited => "Bunkr is limiting requests. Try again later.",
        BunkrInspectionProblem.AccessDenied => "Bunkr refused the request. If the link had expired, Retry asks for a new one.",
        BunkrInspectionProblem.NotFound => "The file no longer exists on Bunkr.",
        BunkrInspectionProblem.Network => "Bunkr could not be reached.",
        BunkrInspectionProblem.ServiceError => "Bunkr's file service rejected the request. This does not show whether the file still exists. Try again later.",
        _ => "gallery-dl could not download this file.",
    };

    /// <summary>Checks the finished file and gives it the first free name. Nothing that is there is replaced.</summary>
    private static string Save(BunkrStaging staging, string directory, DownloadRequest request, Original original)
    {
        try
        {
            // Only now, so that a download that fails leaves no empty folder.
            using var folder = request.SubfolderByTitle ? TitleFolder.Open(directory, request) : null;
            return staging.Publish(original.SizeBytes, folder?.Path ?? directory, original.Name);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Dropped, because its text can contain the name.
            throw new BunkrDownloadException("The downloaded file could not be moved to the output folder.");
        }
    }

    private async Task DeleteAsync(BunkrStaging staging, DownloadTask? task = null)
    {
        // Without the path, which is private.
        var result = await staging.DeleteAsync().ConfigureAwait(false);
        if (result is BunkrStaging.DeleteResult.InUse)
        {
            task?.AppendLog("WARNING: A temporary folder is still in use. Ray's Loader will try to delete it again when it closes.");
            return;
        }

        if (_stagings.TryRemove(staging, out _) && result is BunkrStaging.DeleteResult.Replaced)
            task?.AppendLog("WARNING: Something else took the place of a temporary folder, so it was left alone.");
    }

    /// <summary>A request that has been checked. The name is safe to use in the output folder.</summary>
    private sealed record Original(Uri Page, string Filter, string Name, long? SizeBytes);

    [GeneratedRegex(@"\Arays-progress:(?<received>[0-9]{1,3}(?:\.[0-9]{2})?[kMGTP]?)\|(?<speed>[0-9]{1,3}(?:\.[0-9]{2})?[kMGTP]?)\|(?<percent>[0-9]{0,3})\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProgressRegex();
}

/// <summary>Its text is always fixed, so it can be shown and logged.</summary>
public sealed class BunkrDownloadException(string message) : Exception(message);
