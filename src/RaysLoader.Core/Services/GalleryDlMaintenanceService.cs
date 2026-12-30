using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RaysLoader.ProcessManagement;
using RaysLoader.Settings;

namespace RaysLoader.Services;

/// <param name="Path">Empty when gallery-dl is not installed.</param>
/// <param name="IsManaged">It is the copy that Ray's Loader installs and updates, and not somebody else's.</param>
public sealed record GalleryDlSnapshot(string Version, string Path, string Source, bool IsManaged)
{
    public bool IsInstalled => Path.Length > 0;
}

public sealed record GalleryDlMaintenanceResult(GalleryDlSnapshot Snapshot, bool WasUpdated, string Message);

/// <summary>Its text is always fixed, so it can be shown and logged.</summary>
public sealed class GalleryDlException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>
/// Installs and updates the gallery-dl that Bunkr links need, apart from everything that has to do
/// with yt-dlp. Updates that are asked for at the same time are one update, which ends early only
/// when nobody waits for it any more.
/// </summary>
public interface IGalleryDlMaintenanceService
{
    GalleryDlSnapshot? LastSnapshot { get; }
    string LastMessage { get; }

    /// <summary>
    /// <see cref="LastSnapshot"/> or <see cref="LastMessage"/> changed, also because of an update that
    /// started with the app or with a Bunkr link. Raised on any thread, so a handler must not wait or throw.
    /// </summary>
    event EventHandler? StateChanged;

    /// <summary>
    /// The trusted gallery-dl to run now, or an empty string. The managed copy is only replaced during
    /// a turn at the <see cref="BunkrRequestGate"/>, and skipped while a failed replacement of it is not repaired.
    /// </summary>
    string Locate();

    /// <summary>
    /// Returns what <see cref="Locate"/> finds, after repairing the managed copy if a replacement of
    /// it failed, and after installing gallery-dl if there is nothing. Do not call this during a
    /// turn at the gate, because both need one themselves.
    /// </summary>
    Task<string> EnsureAvailableAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads the version that is in use, without asking for a newer one.</summary>
    Task<GalleryDlSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells that this gallery-dl was just run for a Bunkr link. When <see cref="LastSnapshot"/> does not
    /// describe an installed copy yet, the version in use is read in the background, so that the settings show what is
    /// installed without a check by hand. Nothing is downloaded, installed or updated. Returns at once.
    /// </summary>
    void ObserveUse(string tool) { }

    /// <summary>Installs the latest stable release unless the managed copy is at least as new.</summary>
    /// <exception cref="GalleryDlException">It did not work. What was installed before still is.</exception>
    Task<GalleryDlMaintenanceResult> CheckAndUpdateAsync(CancellationToken cancellationToken = default);

    /// <summary>The same, unless the user turned it off. Then it does nothing and returns null.</summary>
    Task<GalleryDlMaintenanceResult?> UpdateAtStartupAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels everything that is running, and waits until the managed files are at rest. Nothing
    /// starts again until the result is disposed: until then, updates and status checks fail.
    /// </summary>
    Task<IDisposable> PauseAsync(CancellationToken cancellationToken = default);

    /// <summary>The same for good, because the app closes.</summary>
    Task ShutDownAsync();
}

public sealed partial class GalleryDlMaintenanceService : IGalleryDlMaintenanceService
{
    // Everything that this service ever writes or deletes has one of these names.
    private const string ToolName = "gallery-dl.exe";
    private const string RollbackName = "gallery-dl.rollback.exe";
    private const string CandidateName = "gallery-dl.candidate.exe";
    // Not executable, because nothing has checked it yet.
    private const string DownloadName = "gallery-dl.download";

    private const string Unavailable = "Unavailable";
    private const int FileAttempts = 5;
    // Few, because each of them can last as long as the probe timeout while a Bunkr link waits.
    private const int RecoveryProbeAttempts = 2;
    private const int ErrorBadExeFormat = 193;
    private const int ErrorMachineTypeMismatch = 216;
    private static readonly TimeSpan MaintenancePoll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RecoveryProbeDelay = TimeSpan.FromMilliseconds(500);

    private readonly IProcessRunnerService _processRunner;
    private readonly IToolLocatorService _toolLocator;
    private readonly ISettingsService _settingsService;
    private readonly BunkrRequestGate _gate;
    private readonly GalleryDlReleaseSource _releases;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _maintenanceWait;
    // Shorter, because a Bunkr link waits for it.
    private readonly TimeSpan _repairWait;
    private readonly string _toolsDirectory;
    private readonly string _maintenanceName;

    // Keeps a status check from running the managed copy while it is replaced. Always taken after the gate.
    private readonly SemaphoreSlim _files = new(1, 1);

    // What the last attempt to repair or replace the managed copy showed.
    private volatile Verdict? _verdict;

    // Guards the fields below.
    private readonly object _sync = new();
    private SharedUpdate? _running;
    // The latest update, which can still be cleaning up when nobody waits for it any more.
    private Task _latest = Task.CompletedTask;
    private bool _isClosing;
    private int _pauses;
    // Cancelled by a pause, and replaced after it.
    private CancellationTokenSource _session = new();
    // Updates, repairs and status checks that have not ended yet.
    private int _active;
    private TaskCompletionSource? _atRest;
    // Set while a read that ObserveUse started has not ended.
    private int _observing;

    public GalleryDlMaintenanceService(IProcessRunnerService processRunner, IToolLocatorService toolLocator, ISettingsService settingsService, BunkrRequestGate gate)
        : this(processRunner, toolLocator, settingsService, gate, new GalleryDlReleaseSource(), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(15)) { }

    /// <param name="probeTimeout">For asking one executable for its version. The first run can wait for a virus scan.</param>
    /// <param name="maintenanceWait">For another window that is changing the same files, which can include a download.</param>
    internal GalleryDlMaintenanceService(
        IProcessRunnerService processRunner,
        IToolLocatorService toolLocator,
        ISettingsService settingsService,
        BunkrRequestGate gate,
        GalleryDlReleaseSource releases,
        TimeSpan probeTimeout,
        TimeSpan maintenanceWait)
    {
        _processRunner = processRunner;
        _toolLocator = toolLocator;
        _settingsService = settingsService;
        _gate = gate;
        _releases = releases;
        _probeTimeout = probeTimeout;
        _maintenanceWait = maintenanceWait;
        _repairWait = maintenanceWait < TimeSpan.FromSeconds(30) ? maintenanceWait : TimeSpan.FromSeconds(30);
        _toolsDirectory = Path.GetFullPath(Path.Combine(settingsService.SettingsDirectory, "tools"));
        // Global, because the same user can be signed in twice.
        _maintenanceName = @"Global\RaysLoader.GalleryDl." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_toolsDirectory.ToUpperInvariant())));
    }

    /// <summary>For tests. Runs when a file was not held for a moment and is about to be verified.</summary>
    internal Action<string>? Opening { get; init; }

    public GalleryDlSnapshot? LastSnapshot { get; private set; }
    public string LastMessage { get; private set; } = "gallery-dl has not been checked yet.";
    public event EventHandler? StateChanged;

    public string Locate()
    {
        var tools = _toolLocator.Locate(_settingsService.Current);
        return IsManagedPath(tools.GalleryDl) && IsManagedCopyUnusable() ? tools.GalleryDlFallback : tools.GalleryDl;
    }

    public async Task<string> EnsureAvailableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (NeedsRepair())
        {
            try
            {
                await RepairAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is GalleryDlException or IOException or UnauthorizedAccessException)
            {
                // Another copy is used instead, or a new one is installed.
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }

        if (Locate() is { Length: > 0 } tool) return tool;
        try
        {
            await CheckAndUpdateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (GalleryDlException)
        {
            // The caller finds out below, and the settings show the reason.
        }

        return Locate();
    }

    public Task<GalleryDlSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default) => RunTrackedAsync(async token =>
    {
        await _files.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var snapshot = await ReadSnapshotAsync(token).ConfigureAwait(false);
            LastSnapshot = snapshot;
            Report(snapshot switch
            {
                { IsInstalled: false } => "gallery-dl is not installed. Ray's Loader installs it when a Bunkr link needs it, or when you update it here.",
                { Version: Unavailable } => "gallery-dl was found, but it does not run. Update it to install a working copy.",
                { IsManaged: false } => "gallery-dl is ready. This copy belongs to another installation, which Ray's Loader never changes.",
                _ => "gallery-dl is ready.",
            });
            return snapshot;
        }
        finally
        {
            _files.Release();
        }
    }, cancellationToken);

    public void ObserveUse(string tool)
    {
        // Only when nothing is known yet: an update or a check already describes what it found.
        if (string.IsNullOrEmpty(tool) || LastSnapshot is { IsInstalled: true }) return;
        // One read at a time is enough; the next use asks again if it did not describe this tool.
        if (Interlocked.Exchange(ref _observing, 1) == 1) return;
        _ = ReadAfterUseAsync();
    }

    /// <summary>For tests. The latest read that <see cref="ObserveUse"/> started.</summary>
    internal Task ObservedRead { get; private set; } = Task.CompletedTask;

    private Task ReadAfterUseAsync() => ObservedRead = Task.Run(async () =>
    {
        try
        {
            await CheckStatusAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is GalleryDlException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            // A pause or the app closing. The settings can still be checked by hand.
            System.Diagnostics.Debug.WriteLine(exception.GetType().Name);
        }
        finally
        {
            Volatile.Write(ref _observing, 0);
        }
    });

    public async Task<GalleryDlMaintenanceResult?> UpdateAtStartupAsync(CancellationToken cancellationToken = default) =>
        _settingsService.Current.AutomaticallyUpdateGalleryDl ? await CheckAndUpdateAsync(cancellationToken).ConfigureAwait(false) : null;

    public async Task<GalleryDlMaintenanceResult> CheckAndUpdateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SharedUpdate update;
        lock (_sync)
        {
            ThrowIfPaused();
            if (_running is null)
            {
                var started = _running = new SharedUpdate(_session.Token);
                _active++;
                var previous = _latest;
                _latest = started.Task = Task.Run(() => RunAsync(started, previous), CancellationToken.None);
            }

            update = _running;
            update.Callers++;
        }

        try
        {
            return await update.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GalleryDlException("The gallery-dl update was stopped. Nothing was changed.", exception);
        }
        finally
        {
            bool isAbandoned;
            lock (_sync) isAbandoned = --update.Callers == 0 && Forget(update);
            // Outside the lock, because this can run other code at once.
            if (isAbandoned) update.Cancellation.Cancel();
        }
    }

    public async Task<IDisposable> PauseAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource session;
        Task atRest;
        lock (_sync)
        {
            _pauses++;
            _running = null;
            session = _session;
            atRest = _active == 0 ? Task.CompletedTask : (_atRest ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        var pause = new Pause(this);
        try
        {
            // Outside the lock, because this can run other code at once.
            session.Cancel();
            await atRest.WaitAsync(cancellationToken).ConfigureAwait(false);
            return pause;
        }
        catch
        {
            pause.Dispose();
            throw;
        }
    }

    public Task ShutDownAsync()
    {
        lock (_sync) _isClosing = true;
        // Never ended.
        return PauseAsync();
    }

    private void Resume()
    {
        lock (_sync)
        {
            if (--_pauses == 0) _session = new CancellationTokenSource();
        }
    }

    /// <summary>Only while holding <see cref="_sync"/>.</summary>
    private void ThrowIfPaused()
    {
        if (_isClosing) throw new GalleryDlException("Ray's Loader is closing.");
        if (_pauses > 0) throw new GalleryDlException("gallery-dl cannot be checked or updated while Ray's Loader installs an update or removes its tools. Try again afterwards.");
    }

    /// <summary>Only while holding <see cref="_sync"/>.</summary>
    private void End()
    {
        if (--_active > 0) return;
        _atRest?.TrySetResult();
        _atRest = null;
    }

    /// <summary>Runs something that a pause has to end or prevent.</summary>
    private async Task<T> RunTrackedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancellationToken session;
        lock (_sync)
        {
            ThrowIfPaused();
            _active++;
            session = _session.Token;
        }

        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session);
            return await action(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GalleryDlException("The gallery-dl check was stopped. Try again later.", exception);
        }
        finally
        {
            lock (_sync) End();
        }
    }

    /// <summary>Call this after setting <see cref="LastSnapshot"/>, so that both are new when somebody reads them.</summary>
    private void Report(string message)
    {
        LastMessage = message;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Returns false when it has already ended or was stopped.</summary>
    private bool Forget(SharedUpdate update)
    {
        if (!ReferenceEquals(_running, update)) return false;
        _running = null;
        return true;
    }

    private async Task<GalleryDlMaintenanceResult> RunAsync(SharedUpdate update, Task previous)
    {
        // One that was cancelled can still be putting files back.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            Report("Checking for the latest stable gallery-dl and installing it if needed...");
            var result = await UpdateAsync(update.Cancellation.Token).ConfigureAwait(false);
            LastSnapshot = result.Snapshot;
            Report(result.Message);
            return result;
        }
        catch (OperationCanceledException)
        {
            Report("gallery-dl update cancelled. Nothing was changed.");
            throw;
        }
        catch (Exception exception) when (exception is GalleryDlException or IOException or UnauthorizedAccessException)
        {
            var reason = exception is GalleryDlException
                ? exception.Message
                // Dropped, because its text contains paths.
                : "The managed tools folder could not be changed. Close other programs that use gallery-dl, check the free space, and try again.";
            Report(Locate().Length > 0
                ? $"gallery-dl could not be updated, so the installed version is still used. {reason}"
                : $"gallery-dl could not be installed. {reason}");
            throw new GalleryDlException(LastMessage, exception);
        }
        finally
        {
            lock (_sync)
            {
                Forget(update);
                End();
            }
        }
    }

    private async Task<GalleryDlMaintenanceResult> UpdateAsync(CancellationToken cancellationToken)
    {
        GalleryDlSnapshot before;
        FileState seen;
        using (await EnterMaintenanceAsync(_maintenanceWait, cancellationToken).ConfigureAwait(false))
        {
            PrepareToolsDirectory();
            DeleteStaging();
            try
            {
                await RecoverAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (GalleryDlException)
            {
                LastSnapshot = await ReadUnverifiedSnapshotAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }

            seen = ReadManagedState();
            var target = ManagedPath(ToolName);
            var managed = await ProbeAsync(target, cancellationToken).ConfigureAwait(false);
            var isThere = Path.Exists(target);
            // If this update fails, another copy is better than one that does not run.
            if (isThere) _verdict = new Verdict(seen, managed.Version is not null, managed.IsDamaged);
            before = managed.Version is { } version ? CreateSnapshot(target, version) : await ReadUnverifiedSnapshotAsync(cancellationToken).ConfigureAwait(false);
            LastSnapshot = before;
            if (isThere && managed is { Version: null, IsDamaged: false }) throw UncertainVersion();
        }

        // Not in a turn at the gate, because Bunkr links can go on with the version that is there.
        var release = await _releases.GetLatestAsync(cancellationToken).ConfigureAwait(false);
        if (before.IsManaged && ReasonToKeep(before.Version, release) is { } current) return new GalleryDlMaintenanceResult(before, false, current);

        var hash = await _releases.GetExecutableHashAsync(release, cancellationToken).ConfigureAwait(false);
        using (await EnterMaintenanceAsync(_maintenanceWait, cancellationToken).ConfigureAwait(false))
        {
            PrepareToolsDirectory();
            DeleteStaging();
            // Another window can have installed it in the meantime. Then there is nothing to download.
            var installed = ReadManagedState() == seen ? null : await ReadInstalledVersionAsync(cancellationToken).ConfigureAwait(false);
            if (ReasonToKeep(installed, release) is null) installed = await InstallAsync(release, hash, cancellationToken).ConfigureAwait(false);
            if (ReasonToKeep(installed, release) is { } kept)
                return new GalleryDlMaintenanceResult(CreateSnapshot(ManagedPath(ToolName), installed!), false, kept);
        }

        return new GalleryDlMaintenanceResult(
            CreateSnapshot(ManagedPath(ToolName), release.Version.ToString()),
            true,
            before.IsManaged && before.Version != Unavailable ? $"gallery-dl was updated from {before.Version} to {release.Version}." : $"gallery-dl {release.Version} was installed.");
    }

    /// <summary>Returns null when the release should take the place of this version.</summary>
    private static string? ReasonToKeep(string? installed, GalleryDlRelease release)
    {
        if (installed is null || VersionRegex().Match(installed) is not { Success: true } match ||
            !ReleaseVersion.TryParseTag(match.Groups["release"].Value, out var version)) return null;
        if (version > release.Version) return $"gallery-dl {installed} is newer than the latest stable release, {release.Version}, so it was kept.";
        // A development version comes before the release with the same number.
        return version == release.Version && match.Length == match.Groups["release"].Length ? $"gallery-dl {installed} is current." : null;
    }

    /// <summary>
    /// Returns null when nothing is there, or only a damaged copy that was already found damaged
    /// when the update began. Anything else can be a working or newer version, so it must stay.
    /// </summary>
    /// <exception cref="GalleryDlException">A file is there, but this check does not show which version it is.</exception>
    private async Task<string?> ReadInstalledVersionAsync(CancellationToken cancellationToken)
    {
        var target = ManagedPath(ToolName);
        var managed = await ProbeAsync(target, cancellationToken).ConfigureAwait(false);
        if (managed.Version is not null || !Path.Exists(target)) return managed.Version;
        if (managed.IsDamaged && _verdict is { IsDamaged: true } verdict && verdict.State == ReadManagedState()) return null;
        throw UncertainVersion();
    }

    /// <summary>
    /// Every step checks the hash of the file that it has open and that nobody else can change or
    /// replace meanwhile. A path alone could lead to another file by the time that it is used.
    /// </summary>
    /// <returns>The version that was kept because it is not older, or null when the release was installed.</returns>
    private async Task<string?> InstallAsync(GalleryDlRelease release, string hash, CancellationToken cancellationToken)
    {
        var download = ManagedPath(DownloadName);
        var candidate = ManagedPath(CandidateName);
        try
        {
            await using (var output = new FileStream(download, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await _releases.DownloadExecutableAsync(release, output, cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            await MoveVerifiedAsync(download, candidate, hash, cancellationToken).ConfigureAwait(false);
            using var verified = await OpenVerifiedAsync(candidate, hash, movable: false, cancellationToken).ConfigureAwait(false);
            if (await ReadVersionAsync(candidate, cancellationToken).ConfigureAwait(false) != release.Version.ToString())
                throw new GalleryDlException("The downloaded gallery-dl did not start and report the version of its release, so it was discarded.");

            string? kept = null;
            await InTurnAsync(async () => kept = await ReplaceAsync(candidate, verified, hash, release, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            return kept;
        }
        finally
        {
            TryDelete(download);
            TryDelete(candidate);
        }
    }

    /// <summary>Runs while no Bunkr link and no status check uses the managed copy.</summary>
    private async Task InTurnAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _gate.EnterAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _files.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await action().ConfigureAwait(false);
            }
            finally
            {
                _files.Release();
            }
        }
        finally
        {
            _gate.Leave();
        }
    }

    /// <param name="verified">Keeps the candidate as it is until it moves.</param>
    /// <returns>The same as <see cref="InstallAsync"/>.</returns>
    private async Task<string?> ReplaceAsync(string candidate, HeldFile verified, string hash, GalleryDlRelease release, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Waiting for the turn can take long, and something newer can be there by now.
        PrepareToolsDirectory();
        var target = ManagedPath(ToolName);
        var rollback = ManagedPath(RollbackName);
        var installed = await ReadInstalledVersionAsync(cancellationToken).ConfigureAwait(false);
        if (ReasonToKeep(installed, release) is not null) return installed;

        // A copy that does not run must not take the place of an earlier one that perhaps does.
        var keepsRollback = installed is null && new FileInfo(rollback) is { Exists: true, Length: > 0 };
        var isPromoted = false;
        try
        {
            if (!keepsRollback)
            {
                File.Delete(rollback);
                // Also when it is damaged, because a replacement that does not run is no reason to delete it.
                if (Path.Exists(target)) File.Copy(target, rollback);
                // Empty, which says that there was no file before.
                else await new FileStream(rollback, FileMode.CreateNew, FileAccess.Write).DisposeAsync().ConfigureAwait(false);
            }

            using var previous = await WhenFreeAsync(() => HeldFile.OpenToRead(rollback, movable: true), cancellationToken).ConfigureAwait(false);
            try
            {
                // Nobody can move a file that is held like this, not even this service.
                verified.Dispose();
                await MoveVerifiedAsync(candidate, target, hash, cancellationToken).ConfigureAwait(false);
                isPromoted = true;
                // The previous version stays available until the new one has proved that it runs in its place.
                using var promoted = await OpenVerifiedAsync(target, hash, movable: false, cancellationToken).ConfigureAwait(false);
                if (await ReadVersionAsync(target, cancellationToken).ConfigureAwait(false) != release.Version.ToString())
                    throw new GalleryDlException("The new gallery-dl did not start in the managed tools folder.");
                Remember(runs: true);
                keepsRollback = false;
            }
            catch when (isPromoted)
            {
                keepsRollback = true;
                await RestoreAsync(previous, target).ConfigureAwait(false);
                Remember(runs: installed is not null);
                keepsRollback = false;
                throw;
            }
        }
        finally
        {
            if (!keepsRollback) TryDelete(rollback);
        }

        return null;
    }

    /// <summary>Puts the previous version back, or removes the new one if there was none. Not cancellable, because a cancelled update ends with it.</summary>
    private static async Task RestoreAsync(HeldFile previous, string target)
    {
        try
        {
            await WhenFreeAsync(() =>
            {
                if (previous.Length > 0) previous.MoveOver(target);
                else File.Delete(target);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new GalleryDlException(
                "The previous version could not be put back. If there was one, a recovery copy was kept in the managed tools folder. Check for updates again to repair it.", exception);
        }
    }

    /// <summary>Repairs the managed copy before a Bunkr link uses it. This needs no network, so it does not depend on the choice about updates.</summary>
    private Task RepairAsync(CancellationToken cancellationToken) => RunTrackedAsync(async token =>
    {
        using var maintenance = await EnterMaintenanceAsync(_repairWait, token).ConfigureAwait(false);
        // Somebody else can have done it during the wait.
        if (!NeedsRepair()) return true;
        PrepareToolsDirectory();
        await RecoverAsync(token).ConfigureAwait(false);
        return true;
    }, cancellationToken);

    /// <summary>
    /// A rollback copy that is still there means that the app closed during a replacement, or that
    /// a restore failed. It is used only when the managed copy is missing or damaged and this one runs.
    /// </summary>
    /// <exception cref="GalleryDlException">The managed copy can be a working one, so both were kept.</exception>
    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        var rollback = ManagedPath(RollbackName);
        if (!File.Exists(rollback)) return;
        var target = ManagedPath(ToolName);
        var seen = ReadManagedState();
        try
        {
            if (await KeepsManagedCopyAsync(seen, cancellationToken).ConfigureAwait(false)) return;
            Remember(runs: false);
            string hash;
            using (var held = await WhenFreeAsync(() => HeldFile.OpenToRead(rollback, movable: false), cancellationToken).ConfigureAwait(false))
            {
                if (held.Length == 0 || (await ProbeForRecoveryAsync(rollback, cancellationToken).ConfigureAwait(false)).Version is null) return;
                hash = held.ComputeHash(cancellationToken);
            }

            var isKept = false;
            await InTurnAsync(async () =>
            {
                // Waiting for the turn can take long, and a working copy can be there by now.
                PrepareToolsDirectory();
                isKept = await KeepsManagedCopyAsync(seen, cancellationToken).ConfigureAwait(false);
                if (!isKept) await MoveVerifiedAsync(rollback, target, hash, cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            if (!isKept) Remember(runs: (await ProbeForRecoveryAsync(target, cancellationToken).ConfigureAwait(false)).Version is not null);
        }
        catch (OperationCanceledException)
        {
            // It was not tried to the end, so the next Bunkr link tries again.
            _verdict = null;
            throw;
        }
    }

    /// <summary>
    /// Returns true when the managed copy runs, which makes the rollback copy superfluous, and false
    /// when it is missing or still the same damaged file.
    /// </summary>
    /// <param name="seen">What was there when the recovery began. One failed run of a file that appeared since is not enough to replace it.</param>
    /// <exception cref="GalleryDlException">A file is there, but this check does not show whether it works.</exception>
    private async Task<bool> KeepsManagedCopyAsync(FileState seen, CancellationToken cancellationToken)
    {
        var target = ManagedPath(ToolName);
        var managed = await ProbeForRecoveryAsync(target, cancellationToken).ConfigureAwait(false);
        if (managed.Version is not null)
        {
            Remember(runs: true);
            TryDelete(ManagedPath(RollbackName));
            return true;
        }

        if (!Path.Exists(target)) return false;
        var isSame = ReadManagedState() == seen;
        if (managed.IsDamaged && isSame) return false;
        // Another file than before stays unknown, so that the next Bunkr link checks it.
        if (isSame) Remember(runs: false);
        throw UncertainVersion();
    }

    /// <summary>Asks again when nothing is known about a file that is there, because the reason can pass.</summary>
    private async Task<Probe> ProbeForRecoveryAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var probe = await ProbeAsync(path, cancellationToken).ConfigureAwait(false);
            if (probe.Version is not null || probe.IsDamaged || attempt == RecoveryProbeAttempts || !Path.Exists(path)) return probe;
            await Task.Delay(RecoveryProbeDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Replaces the target in one step, so that there is always a complete file, and only with the file that has this hash.</summary>
    private async Task MoveVerifiedAsync(string source, string target, string hash, CancellationToken cancellationToken)
    {
        using var held = await OpenVerifiedAsync(source, hash, movable: true, cancellationToken).ConfigureAwait(false);
        await WhenFreeAsync(() =>
        {
            held.MoveOver(target);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Until the result is disposed, this path leads to the file with this hash.</summary>
    private async Task<HeldFile> OpenVerifiedAsync(string path, string hash, bool movable, CancellationToken cancellationToken)
    {
        Opening?.Invoke(path);
        var held = await WhenFreeAsync(() => HeldFile.OpenToRead(path, movable), cancellationToken).ConfigureAwait(false);
        try
        {
            if (held.IsRegularFile && held.ComputeHash(cancellationToken).Equals(hash, StringComparison.OrdinalIgnoreCase)) return held;
            throw new GalleryDlException("A file failed SHA-256 verification and was not used.");
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    private static async Task<T> WhenFreeAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception exception) when (attempt < FileAttempts && exception is IOException or UnauthorizedAccessException)
            {
                // Windows can keep an executable locked for a moment after its process ends, and so can a virus scan.
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Lets one window at a time, of all that use the same folder, change its files. So whatever has
    /// the name of a staging file then belongs to this one, or to one that ended without cleaning up.
    /// Always taken before the gate, which every window has for itself.
    /// </summary>
    private async Task<IDisposable> EnterMaintenanceAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Only its existence counts, and Windows ends that with the process that created it.
                var mutex = new Mutex(false, _maintenanceName, out var isFirst);
                if (isFirst) return mutex;
                mutex.Dispose();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
            {
                // It belongs to another user of this computer.
            }

            if (waited.Elapsed >= limit) throw new GalleryDlException("Another Ray's Loader window is still working on gallery-dl. Try again when it is done.");
            await Task.Delay(MaintenancePoll, cancellationToken).ConfigureAwait(false);
        }
    }

    private void DeleteStaging()
    {
        File.Delete(ManagedPath(DownloadName));
        File.Delete(ManagedPath(CandidateName));
    }

    /// <summary>A replacement of the managed copy was not completed, and nobody has tried to repair it as it is now.</summary>
    private bool NeedsRepair() => HasRollback() && _verdict?.State != ReadManagedState();

    /// <summary>It is known not to run, or its replacement was not completed and it has not been tried since.</summary>
    private bool IsManagedCopyUnusable() => _verdict is { } verdict && verdict.State == ReadManagedState() ? !verdict.Runs : HasRollback();

    private bool HasRollback() => PathTrust.TryGetSafeChildPath(_toolsDirectory, RollbackName, out var rollback) && File.Exists(rollback);

    private void Remember(bool runs) => _verdict = new Verdict(ReadManagedState(), runs, IsDamaged: false);

    private FileState ReadManagedState()
    {
        var file = new FileInfo(Path.Combine(_toolsDirectory, ToolName));
        return file.Exists ? new FileState(file.Length, file.LastWriteTimeUtc) : default;
    }

    private async Task<GalleryDlSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken)
    {
        var tool = Locate();
        return tool.Length == 0
            ? new GalleryDlSnapshot("Not installed", string.Empty, "Missing", IsManaged: false)
            : CreateSnapshot(tool, await ReadVersionAsync(tool, cancellationToken).ConfigureAwait(false) ?? Unavailable);
    }

    /// <summary>What is left to use when the managed copy does not report a version, or that copy itself if there is nothing else.</summary>
    private async Task<GalleryDlSnapshot> ReadUnverifiedSnapshotAsync(CancellationToken cancellationToken)
    {
        var snapshot = await ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var target = ManagedPath(ToolName);
        return snapshot.IsInstalled || !Path.Exists(target) ? snapshot : CreateSnapshot(target, Unavailable);
    }

    private GalleryDlSnapshot CreateSnapshot(string path, string version)
    {
        var isManaged = IsManagedPath(path);
        return new GalleryDlSnapshot(version, path, isManaged ? "Managed by Ray's Loader" : "Another installation", isManaged);
    }

    private bool IsManagedPath(string path) => path.Equals(Path.Combine(_toolsDirectory, ToolName), StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns null unless it is trusted, starts, ends in time and reports a version.</summary>
    private async Task<string?> ReadVersionAsync(string path, CancellationToken cancellationToken) =>
        (await ProbeAsync(path, cancellationToken).ConfigureAwait(false)).Version;

    /// <summary>Runs exactly this file.</summary>
    private async Task<Probe> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        if (!PathTrust.TryGetTrustedExecutable(path, out var executable)) return new Probe(null, IsDamaged: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_probeTimeout);
        string? answer = null;
        ProcessRunResult run;
        try
        {
            run = await _processRunner.RunAsync(
                new ProcessRequest(executable, ["--config-ignore", "--version"]) { MaximumLineLength = 256 },
                line =>
                {
                    if (!line.IsError && !string.IsNullOrWhiteSpace(line.Text)) answer ??= line.Text.Trim();
                    return ValueTask.CompletedTask;
                },
                cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (ProcessLaunchException exception)
        {
            // Other reasons, such as a virus scan or too little memory, can pass.
            return new Probe(null, exception.InnerException is Win32Exception { NativeErrorCode: ErrorBadExeFormat or ErrorMachineTypeMismatch });
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (run.WasCancelled) return new Probe(null, IsDamaged: false);
        return run.ExitCode == 0 && answer is not null && VersionRegex().IsMatch(answer) ? new Probe(answer, IsDamaged: false) : new Probe(null, IsDamaged: true);
    }

    private void PrepareToolsDirectory()
    {
        // Checked before it is created too, because a link above it would lead that elsewhere.
        var target = ManagedPath(ToolName);
        Directory.CreateDirectory(_toolsDirectory);
        if (!PathTrust.TryGetTrustedDirectory(_toolsDirectory, out _) || (Path.Exists(target) && !PathTrust.TryGetTrustedExecutable(target, out _)))
            throw UnsafePath();
    }

    private string ManagedPath(string name) => PathTrust.TryGetSafeChildPath(_toolsDirectory, name, out var path) ? path : throw UnsafePath();

    private static GalleryDlException UnsafePath() =>
        new("The managed tools folder, or gallery-dl.exe in it, is a link or something else that Ray's Loader did not create. Remove it and try again.");

    private static GalleryDlException UncertainVersion() =>
        new("The gallery-dl.exe in the managed tools folder could not be checked, so it was kept. Try again later. If this happens every time, reset the managed tools in the settings.");

    // What stays is deleted at the start of the next update.
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }

    [GeneratedRegex(@"\A(?<release>[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9})(?:[-+.:][0-9A-Za-z.+:_-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    /// <summary>Recognizes the managed copy as long as nobody replaces it. The default stands for a missing one.</summary>
    private readonly record struct FileState(long Length, DateTime Written);

    /// <param name="IsDamaged">See <see cref="Probe"/>.</param>
    private sealed record Verdict(FileState State, bool Runs, bool IsDamaged);

    /// <param name="Version">Null when the file did not report one.</param>
    /// <param name="IsDamaged">
    /// It is not a program, or it ran and failed. False without a version means that nothing is known,
    /// because the file is missing, was not allowed to start or did not end in time.
    /// </param>
    private readonly record struct Probe(string? Version, bool IsDamaged);

    private sealed class Pause(GalleryDlMaintenanceService service) : IDisposable
    {
        private GalleryDlMaintenanceService? _service = service;

        public void Dispose() => Interlocked.Exchange(ref _service, null)?.Resume();
    }

    /// <summary>One update that everybody waits for who asked for it in the meantime.</summary>
    private sealed class SharedUpdate(CancellationToken session)
    {
        public Task<GalleryDlMaintenanceResult> Task { get; set; } = null!;

        /// <summary>Not disposed: it has no timer, and a late caller may still cancel it.</summary>
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(session);

        public int Callers { get; set; }
    }
}
