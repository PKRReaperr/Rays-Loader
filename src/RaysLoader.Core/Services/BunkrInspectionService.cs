using System.Security.Cryptography;
using System.Text;
using RaysLoader.Models;
using RaysLoader.ProcessManagement;

namespace RaysLoader.Services;

public interface IBunkrInspectionService
{
    /// <summary>
    /// Lists the files behind a Bunkr link without downloading any. Problems with the tool, the
    /// site or the listing come back as a result; only cancellation throws. Equivalent calls share
    /// one inspection, and its listing is reused until a call asks for a refresh.
    /// </summary>
    Task<BunkrInspectionResult> InspectAsync(BunkrSource source, bool refresh = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps an inspection that is running for the next caller, so that the current one can leave
    /// without ending it. It ends as usual when nobody asks for it soon.
    /// </summary>
    void HandOver(BunkrSource source);
}

internal sealed record BunkrInspectionLimits
{
    /// <summary>For one run. The extractor asks the site about every file, so a large album takes minutes.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    public int MaximumAttempts { get; init; } = 2;
    public int MaximumLineLength { get; init; } = 64 * 1024;

    /// <summary>In characters. One file takes about a thousand.</summary>
    public int MaximumOutputLength { get; init; } = 16 * 1024 * 1024;

    public TimeSpan NetworkPause { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan DefaultCooldown { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan MaximumCooldown { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>A longer cooldown fails the inspection at once instead of keeping the user waiting.</summary>
    public TimeSpan MaximumWait { get; init; } = TimeSpan.FromSeconds(90);

    public int MaximumKeptListings { get; init; } = 16;

    /// <summary>How long an inspection that was handed over goes on without a caller.</summary>
    public TimeSpan HandOverTime { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Runs gallery-dl, tested with version 1.32.22, for one Bunkr link at a time.</summary>
public sealed class BunkrInspectionService : IBunkrInspectionService
{
    private readonly IProcessRunnerService _processRunner;
    private readonly IGalleryDlMaintenanceService _galleryDl;
    private readonly ISettingsService _settingsService;
    private readonly BunkrInspectionLimits _limits;
    private readonly BunkrRequestGate _gate;

    // Guards the running and kept inspections.
    private readonly object _sync = new();
    private readonly Dictionary<InspectionKey, SharedInspection> _running = [];
    private readonly List<KeyValuePair<InspectionKey, BunkrInspectionResult>> _kept = [];

    public BunkrInspectionService(IProcessRunnerService processRunner, IGalleryDlMaintenanceService galleryDl, ISettingsService settingsService, BunkrRequestGate gate)
        : this(processRunner, galleryDl, settingsService, new BunkrInspectionLimits(), gate) { }

    internal BunkrInspectionService(
        IProcessRunnerService processRunner,
        IGalleryDlMaintenanceService galleryDl,
        ISettingsService settingsService,
        BunkrInspectionLimits limits,
        BunkrRequestGate gate)
    {
        _processRunner = processRunner;
        _galleryDl = galleryDl;
        _settingsService = settingsService;
        _limits = limits;
        _gate = gate;
    }

    public async Task<BunkrInspectionResult> InspectAsync(BunkrSource source, bool refresh = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        // Before the turn at the gate, because installing the tool needs one itself.
        var tool = await _galleryDl.EnsureAvailableAsync(cancellationToken).ConfigureAwait(false);
        if (tool.Length == 0) return BunkrInspectionResult.Failed(source, BunkrInspectionProblem.MissingTool);

        var proxy = YtDlpArgumentBuilder.EffectiveProxy(_settingsService.Current, request: null);
        var key = new InspectionKey(source, tool, Fingerprint(proxy));
        SharedInspection? inspection;
        lock (_sync)
        {
            // An inspection that is still running is as fresh as a new one would be.
            if (!_running.TryGetValue(key, out inspection))
            {
                var kept = _kept.FindIndex(entry => entry.Key == key);
                if (kept >= 0 && !refresh) return _kept[kept].Value;
                if (kept >= 0) _kept.RemoveAt(kept);

                inspection = new SharedInspection();
                _running.Add(key, inspection);
                var started = inspection;
                inspection.Task = Task.Run(() => RunSharedAsync(key, started, proxy), CancellationToken.None);
            }

            // The place that was kept for this call already counts as a caller.
            if (inspection.Reservation is null) inspection.Callers++;
            inspection.Reservation = null;
        }

        try
        {
            return await inspection.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Leave(key, inspection);
        }
    }

    public void HandOver(BunkrSource source)
    {
        lock (_sync)
        {
            foreach (var (key, inspection) in _running)
            {
                if (key.Source != source || inspection.Reservation is not null) continue;
                inspection.Callers++;
                _ = ExpireAsync(key, inspection, inspection.Reservation = new object());
            }
        }
    }

    private async Task ExpireAsync(InspectionKey key, SharedInspection inspection, object reservation)
    {
        await Task.Delay(_limits.HandOverTime).ConfigureAwait(false);
        lock (_sync)
        {
            if (!ReferenceEquals(inspection.Reservation, reservation)) return;
            inspection.Reservation = null;
        }
        Leave(key, inspection);
    }

    private void Leave(InspectionKey key, SharedInspection inspection)
    {
        lock (_sync)
        {
            if (--inspection.Callers > 0 || !Forget(key, inspection)) return;
        }

        // Nobody waits for it any more. Outside the lock, because this can run other code at once.
        inspection.Cancellation.Cancel();
    }

    /// <summary>Returns false when the inspection has already finished.</summary>
    private bool Forget(InspectionKey key, SharedInspection inspection) =>
        _running.TryGetValue(key, out var current) && ReferenceEquals(current, inspection) && _running.Remove(key);

    private async Task<BunkrInspectionResult> RunSharedAsync(InspectionKey key, SharedInspection inspection, string? proxy)
    {
        BunkrInspectionResult? result = null;
        try
        {
            return result = await RunInTurnAsync(key, proxy, inspection.Cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (Forget(key, inspection) && result is { Status: not BunkrListingStatus.Failed })
                {
                    _kept.Add(new(key, result));
                    if (_kept.Count > _limits.MaximumKeptListings) _kept.RemoveAt(0);
                }
            }
        }
    }

    private async Task<BunkrInspectionResult> RunInTurnAsync(InspectionKey key, string? proxy, CancellationToken cancellationToken)
    {
        await _gate.EnterAsync(cancellationToken).ConfigureAwait(false);
        // The tool that answered, so that the settings can show it without a check by hand.
        string? answered = null;
        try
        {
            // It can have been replaced while this was waiting, but not during the turn.
            var tool = _galleryDl.Locate();
            if (tool.Length == 0) return BunkrInspectionResult.Failed(key.Source, BunkrInspectionProblem.MissingTool);

            var pause = TimeSpan.Zero;
            for (var attempt = 1; ; attempt++)
            {
                if (_gate.ExcessiveCooldown is { } wait) return BunkrInspectionResult.Failed(key.Source, BunkrInspectionProblem.RateLimited, wait);
                await _gate.WaitAsync(pause, cancellationToken).ConfigureAwait(false);

                var diagnostics = new GalleryDlDiagnostics();
                BunkrInspectionResult? result = null;
                try
                {
                    result = await RunToolAsync(tool, key, proxy, diagnostics, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    // A cancelled run has no result.
                    _gate.RunEnded(diagnostics, recovered: result is { Problem: BunkrInspectionProblem.None });
                }

                if (result.Problem is not BunkrInspectionProblem.LaunchFailed) answered = tool;

                // Another run asks about every file again, so it only happens when this one gave nothing.
                var mayRecover = result is { Status: BunkrListingStatus.Failed, Problem: BunkrInspectionProblem.RateLimited or BunkrInspectionProblem.Network };
                if (!mayRecover || attempt >= _limits.MaximumAttempts || _gate.ExcessiveCooldown is not null) return result;
                pause = result.Problem is BunkrInspectionProblem.Network ? _limits.NetworkPause : TimeSpan.Zero;
            }
        }
        finally
        {
            _gate.Leave();
            // After the turn, because reading the version must not keep the next link waiting.
            if (answered is not null) _galleryDl.ObserveUse(answered);
        }
    }

    private async Task<BunkrInspectionResult> RunToolAsync(
        string tool, InspectionKey key, string? proxy, GalleryDlDiagnostics diagnostics, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var output = new StringBuilder();
        var tooLarge = false;

        // The runner reads both streams at once.
        ValueTask ReadLine(ProcessOutputLine line)
        {
            lock (diagnostics)
            {
                if (line.IsError)
                {
                    diagnostics.Observe(line.Text);
                    return ValueTask.CompletedTask;
                }

                if (tooLarge) return ValueTask.CompletedTask;
                if (!line.IsTruncated && output.Length + line.Text.Length < _limits.MaximumOutputLength)
                {
                    output.Append(line.Text).Append('\n');
                    return ValueTask.CompletedTask;
                }

                tooLarge = true;
                output.Clear();
            }

            stop.Cancel();
            return ValueTask.CompletedTask;
        }

        stop.CancelAfter(_limits.Timeout);
        ProcessRunResult run;
        try
        {
            run = await _processRunner.RunAsync(CreateRequest(tool, key, proxy), ReadLine, cancellationToken: stop.Token).ConfigureAwait(false);
        }
        catch (ProcessLaunchException)
        {
            return BunkrInspectionResult.Failed(key.Source, BunkrInspectionProblem.LaunchFailed);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (tooLarge) return BunkrInspectionResult.Failed(key.Source, BunkrInspectionProblem.OutputTooLarge, diagnostics.RetryAfter);
        if (run.WasCancelled) return BunkrInspectionResult.Failed(key.Source, BunkrInspectionProblem.TimedOut, diagnostics.RetryAfter);
        return BunkrListingParser.Read(key.Source, output.ToString(), diagnostics, run.ExitCode);
    }

    // Prints what it finds and downloads nothing.
    private ProcessRequest CreateRequest(string tool, InspectionKey key, string? proxy) =>
        GalleryDlCommand.Create(tool, proxy, _limits.MaximumLineLength, ["--dump-json", key.Source.Page.AbsoluteUri]);

    // The proxy can contain a password, which must not outlive the inspection in a kept key.
    private static string Fingerprint(string? proxy) =>
        proxy is null ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(proxy)));

    private sealed record InspectionKey(BunkrSource Source, string Tool, string Proxy);

    private sealed class SharedInspection
    {
        public Task<BunkrInspectionResult> Task { get; set; } = null!;

        /// <summary>Not disposed: it has no timer, and a late caller may still cancel it.</summary>
        public CancellationTokenSource Cancellation { get; } = new();

        public int Callers { get; set; }

        /// <summary>Set while one of the callers is only a place that is kept for the next one.</summary>
        public object? Reservation { get; set; }
    }
}
