using CommunityToolkit.Mvvm.ComponentModel;

namespace RaysLoader.Services;

public enum UpdateInstallChoice
{
    Cancel,
    AfterDownloads,
    StopDownloads,
}

public enum UpdateInstallState
{
    Idle,
    Choosing,
    Waiting,
    Stopping,
    Launching,
    Launched,
    Failed,
}

/// <summary>
/// Starts a downloaded app update without interrupting downloads by surprise. The app
/// closes for the installer, so unfinished downloads need the user's choice first.
/// It lives as long as the app, so a deferred installation keeps waiting when the user
/// leaves the settings page. Use it from the UI thread.
/// </summary>
/// <param name="prepareAsync">Work to finish before the app closes, such as saving settings. Returns an error message to stop the installation, or null.</param>
/// <param name="pauseToolsAsync">Stops work that must not start again before the app closes. It stays stopped unless the installer does not start, and disposing the result ends the pause.</param>
public sealed partial class UpdateInstallCoordinator(
    IUpdateService updateService,
    IDownloadQueueService queue,
    Func<CancellationToken, Task<string?>>? prepareAsync = null,
    Func<CancellationToken, Task<IDisposable>>? pauseToolsAsync = null) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    private UpdateInstallState state;
    [ObservableProperty] private string statusMessage = string.Empty;
    private CancellationTokenSource? cancellation;

    public bool IsPending => State is not (UpdateInstallState.Idle or UpdateInstallState.Launched or UpdateInstallState.Failed);

    /// <summary>
    /// Asks what to do about the given number of unfinished downloads. Without it the
    /// installation waits for them, which never loses anything.
    /// </summary>
    public Func<int, Task<UpdateInstallChoice>>? ChooseAsync { get; set; }

    /// <summary>
    /// Tells the user about temporary folders that could not be deleted. The app closes for
    /// the installer right afterwards, so this is the last moment to do it.
    /// </summary>
    public Func<IReadOnlyList<string>, Task>? ReportLeftBehindAsync { get; set; }

    /// <summary>Raised once, after the installer has started. The app should close.</summary>
    public event EventHandler? InstallerLaunched;

    /// <summary>
    /// Installs now, or as the user chooses when downloads are unfinished. Returns when the
    /// installer has started, the installation was cancelled or failed, or it is waiting
    /// for downloads; <see cref="State"/> tells which.
    /// </summary>
    public async Task InstallAsync(AppUpdate update, string installerPath)
    {
        if (IsPending || State is UpdateInstallState.Launched) return;
        var operation = cancellation = new CancellationTokenSource();
        StatusMessage = $"Version {update.Version} is ready to install.";
        State = UpdateInstallState.Choosing;
        await RunAsync(operation, async () =>
        {
            while (!await TryLaunchAsync(update, installerPath, operation.Token))
            {
                State = UpdateInstallState.Choosing;
                var choice = ChooseAsync is null ? UpdateInstallChoice.AfterDownloads : await ChooseAsync(queue.UnfinishedCount);
                operation.Token.ThrowIfCancellationRequested();
                if (choice is UpdateInstallChoice.AfterDownloads)
                {
                    DescribeWaiting(update);
                    _ = RunAsync(operation, () => LaunchAfterDownloadsAsync(update, installerPath, operation.Token));
                    return false;
                }
                if (choice is not UpdateInstallChoice.StopDownloads) throw new OperationCanceledException();

                StatusMessage = $"Stopping downloads before installing version {update.Version}...";
                State = UpdateInstallState.Stopping;
                await queue.StopAllAsync(operation.Token);
                // Anything added in the meantime was not part of the choice, so ask again.
            }
            return true;
        });
    }

    /// <summary>Cancels an installation that has not started yet. Downloads are not affected.</summary>
    public void Cancel() => cancellation?.Cancel();

    private async Task<bool> LaunchAfterDownloadsAsync(AppUpdate update, string installerPath, CancellationToken cancellationToken)
    {
        while (true)
        {
            var activity = queue.NextActivity;
            if (await TryLaunchAsync(update, installerPath, cancellationToken)) return true;
            DescribeWaiting(update);
            await activity.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Launches the installer if nothing is unfinished. The queue stays closed from that
    /// check until the installer has started, so no download can be added in between.
    /// </summary>
    private async Task<bool> TryLaunchAsync(AppUpdate update, string installerPath, CancellationToken cancellationToken)
    {
        if (!queue.TryHoldForInstall()) return false;
        IDisposable? pause = null;
        try
        {
            StatusMessage = "Installer verified. Starting the upgrade...";
            State = UpdateInstallState.Launching;
            if (pauseToolsAsync is not null) pause = await pauseToolsAsync(cancellationToken);
            if (prepareAsync is not null && await prepareAsync(cancellationToken) is { } error) throw new IOException(error);
            // The app cannot find these files again after it closes. They go last, so that a
            // cancelled or failed preparation leaves stopped downloads able to continue.
            cancellationToken.ThrowIfCancellationRequested();
            var leftBehind = await queue.DiscardRetryFilesAsync();
            if (leftBehind.Count > 0 && ReportLeftBehindAsync is not null)
            {
                await ReportLeftBehindAsync(leftBehind);
                cancellationToken.ThrowIfCancellationRequested();
            }
            await updateService.LaunchInstallerAsync(update, installerPath, cancellationToken);
            return true;
        }
        catch
        {
            pause?.Dispose();
            queue.ReleaseHold();
            throw;
        }
    }

    /// <summary>Runs one part of the installation. It returns true when the installer started and false when it is now waiting.</summary>
    private async Task RunAsync(CancellationTokenSource operation, Func<Task<bool>> action)
    {
        try
        {
            if (!await action()) return;
            State = UpdateInstallState.Launched;
            InstallerLaunched?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Update cancelled. The current installation was not changed.";
            State = UpdateInstallState.Idle;
        }
        catch (Exception exception)
        {
            StatusMessage = $"Update failed: {exception.Message}";
            State = UpdateInstallState.Failed;
        }

        cancellation = null;
        operation.Dispose();
    }

    private void DescribeWaiting(AppUpdate update)
    {
        var unfinished = queue.UnfinishedCount;
        var downloads = unfinished == 1 ? "1 download" : $"{unfinished} downloads";
        StatusMessage = queue.ActiveCount > 0
            ? $"Version {update.Version} will be installed after {downloads} finish{(unfinished == 1 ? "es" : string.Empty)}."
            : $"Version {update.Version} is waiting for {downloads} that {(unfinished == 1 ? "has" : "have")} not started. Start or remove {(unfinished == 1 ? "it" : "them")} to continue.";
        State = UpdateInstallState.Waiting;
    }
}
