using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using RaysLoader.Services;

namespace RaysLoader.ViewModels;

public enum UpdateDialogState
{
    /// <summary>Nothing was checked yet, or the check was cancelled.</summary>
    Idle,
    Checking,
    Current,
    Available,
    Downloading,
    Verifying,
    Ready,
    Failed,
}

/// <summary>
/// The app update as the update window shows it. It lives as long as the app, so that closing
/// the window loses neither a found update nor a verified installer. The update service does all
/// checks of the release and of the installer, and the coordinator protects unfinished downloads.
/// Use it from the UI thread.
/// </summary>
public sealed partial class UpdateDialogViewModel(
    IUpdateService updateService,
    UpdateInstallCoordinator updateInstall,
    ISettingsService settingsService,
    string productName,
    string channelName,
    TimeProvider? timeProvider = null) : ObservableObject
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    // An operation that is not the current one any more must not change what is shown.
    private CancellationTokenSource? _operation;
    private string? _installerPath;
    private bool _checkFailed;
    private ReleaseNotes? _notes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(Title), nameof(Message), nameof(PrimaryButtonText), nameof(CloseButtonText), nameof(ShowsUpdate))]
    private UpdateDialogState state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    private double progress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReleaseNotes), nameof(ShowsUpdate))]
    private AppUpdate? update;

    partial void OnUpdateChanging(AppUpdate? value) => _notes = null;

    /// <summary>Why the last operation failed.</summary>
    [ObservableProperty] private string errorMessage = string.Empty;

    public string ProductName => productName;
    public string ChannelName => channelName;
    public string CurrentVersionText => updateService.CurrentVersion.ToString();
    public string AvailableVersionText => Update?.Version.ToString() ?? string.Empty;
    public string SizeText => Update is null ? string.Empty : ByteSize.Format(Update.InstallerSize);
    public ReleaseNotes ReleaseNotes => _notes ??= ReleaseNotes.Parse(Update?.ReleaseNotes);

    public bool IsBusy => State is UpdateDialogState.Checking or UpdateDialogState.Downloading or UpdateDialogState.Verifying;

    /// <summary>Whether the versions and the release notes belong on screen. A known update stays there during a new check.</summary>
    public bool ShowsUpdate => Update is not null && State switch
    {
        UpdateDialogState.Idle or UpdateDialogState.Current => false,
        UpdateDialogState.Failed => !_checkFailed,
        _ => true,
    };

    public string Title => State switch
    {
        UpdateDialogState.Current => "You're up to date",
        UpdateDialogState.Available => "Update available",
        UpdateDialogState.Downloading => "Downloading update",
        UpdateDialogState.Verifying => "Verifying update",
        UpdateDialogState.Ready => "Ready to install",
        UpdateDialogState.Failed => _checkFailed ? "Could not check for updates" : "The update was not installed",
        _ => "Checking for updates",
    };

    public string Message => State switch
    {
        UpdateDialogState.Current => $"{productName} {CurrentVersionText} is the newest version.",
        UpdateDialogState.Available => $"A new version of {productName} is ready to download.",
        UpdateDialogState.Downloading => "You can keep reading. Nothing is installed until you choose to restart.",
        UpdateDialogState.Verifying => "Checking that the installer is complete and unchanged.",
        UpdateDialogState.Ready => $"The installer was verified. {productName} closes to install it.",
        UpdateDialogState.Failed => _checkFailed ? "Check your connection and try again." : $"{productName} {CurrentVersionText} is unchanged.",
        _ => "Looking for a newer version on GitHub.",
    };

    public string ProgressText => Update is null
        ? string.Empty
        : string.Create(CultureInfo.CurrentCulture, $"{ByteSize.Format((long)(Update.InstallerSize * (Progress / 100)))} of {SizeText} ({Math.Floor(Progress):0}%)");

    /// <summary>Empty when the state has no primary action.</summary>
    public string PrimaryButtonText => State switch
    {
        UpdateDialogState.Available => "Update now",
        UpdateDialogState.Ready => "Restart and install",
        UpdateDialogState.Failed => "Try again",
        _ => string.Empty,
    };

    public string CloseButtonText => State switch
    {
        UpdateDialogState.Available => "Remind me later",
        UpdateDialogState.Ready => "Install later",
        UpdateDialogState.Checking or UpdateDialogState.Downloading or UpdateDialogState.Verifying => "Cancel",
        _ => "Close",
    };

    /// <summary>Whether the update window may open without being asked for.</summary>
    public bool ShouldPrompt => State is UpdateDialogState.Available && !updateInstall.IsPending &&
        Update is { } found && !UpdateReminder.IsSnoozed(settingsService.Current, found.Version, _time.GetUtcNow());

    /// <summary>Checks now, whether or not the user wanted to be reminded later. A check or download that is running continues.</summary>
    public async Task CheckAsync()
    {
        if (IsBusy) return;
        var operation = Begin(UpdateDialogState.Checking);
        try
        {
            var found = await updateService.CheckForUpdateAsync(operation.Token);
            if (!TryEnd(operation)) return;
            if (found != Update) _installerPath = null;
            Update = found;
            State = RestingState();
        }
        catch (Exception exception)
        {
            Fail(operation, exception, duringCheck: true);
        }
        finally
        {
            operation.Dispose();
        }
    }

    /// <summary>Downloads and verifies the installer. It does not start it.</summary>
    public async Task DownloadAsync()
    {
        if (IsBusy || updateInstall.IsPending || Update is not { } target) return;
        Progress = 0;
        var operation = Begin(UpdateDialogState.Downloading);
        var reports = new Progress<double>(value =>
        {
            // Reports can arrive late, after the operation has ended.
            if (!ReferenceEquals(_operation, operation)) return;
            Progress = Math.Clamp(value, 0, 100);
            // The service verifies the installer once it has every byte.
            if (Progress >= 100) State = UpdateDialogState.Verifying;
        });
        try
        {
            var path = await updateService.DownloadInstallerAsync(target, reports, operation.Token);
            if (!TryEnd(operation)) return;
            _installerPath = path;
            State = UpdateDialogState.Ready;
        }
        catch (Exception exception)
        {
            Fail(operation, exception, duringCheck: false);
        }
        finally
        {
            operation.Dispose();
        }
    }

    /// <summary>
    /// Repeats what failed. A download starts with a new check, because a rolling release
    /// replaces its installer and the one that was found may be gone.
    /// </summary>
    public async Task RetryAsync()
    {
        if (State is not UpdateDialogState.Failed) return;
        var failed = _checkFailed ? null : Update;
        await CheckAsync();
        if (failed is not null && State is UpdateDialogState.Available && Update == failed) await DownloadAsync();
    }

    /// <summary>
    /// Hands the verified installer to the coordinator, which asks about unfinished downloads.
    /// Close the window first, because only one dialog can be open.
    /// </summary>
    public async Task InstallAsync()
    {
        if (State is not UpdateDialogState.Ready || updateInstall.IsPending || Update is not { } target || _installerPath is not { } path) return;
        await updateInstall.InstallAsync(target, path);
        if (updateInstall.State is not UpdateInstallState.Failed) return;
        _installerPath = null;
        _checkFailed = false;
        ErrorMessage = updateInstall.StatusMessage;
        State = UpdateDialogState.Failed;
    }

    /// <summary>Stops a check or a download. What was known before it stays.</summary>
    public void Cancel()
    {
        if (_operation is not { } operation) return;
        _operation = null;
        State = RestingState(wasChecking: State is UpdateDialogState.Checking);
        operation.Cancel();
    }

    /// <summary>The user closed the window without installing.</summary>
    public void Dismiss()
    {
        if (IsBusy) Cancel();
        else if (State is UpdateDialogState.Available or UpdateDialogState.Ready && Update is { } found)
            UpdateReminder.Snooze(settingsService.Current, found.Version, _time.GetUtcNow());
    }

    /// <summary>Goes back to the known update, for a window that opens again without a new check.</summary>
    public void Resume()
    {
        if (IsBusy) return;
        // The settings page checks with the same service.
        if (updateService.AvailableUpdate is { } latest && latest != Update)
        {
            _installerPath = null;
            Update = latest;
        }
        if (Update is not null) State = RestingState();
    }

    private UpdateDialogState RestingState(bool wasChecking = false) =>
        Update is null ? wasChecking ? UpdateDialogState.Idle : UpdateDialogState.Current
        : _installerPath is null ? UpdateDialogState.Available : UpdateDialogState.Ready;

    private CancellationTokenSource Begin(UpdateDialogState started)
    {
        var operation = _operation = new CancellationTokenSource();
        ErrorMessage = string.Empty;
        State = started;
        return operation;
    }

    private bool TryEnd(CancellationTokenSource operation)
    {
        if (!ReferenceEquals(_operation, operation)) return false;
        _operation = null;
        return true;
    }

    private void Fail(CancellationTokenSource operation, Exception exception, bool duringCheck)
    {
        if (!TryEnd(operation)) return;
        // The app is closing. A timeout is a cancellation as well, but has a cause.
        if (exception is OperationCanceledException { InnerException: not TimeoutException })
        {
            State = RestingState(wasChecking: duringCheck);
            return;
        }

        _checkFailed = duringCheck;
        ErrorMessage = exception is OperationCanceledException ? "GitHub did not answer in time." : exception.Message;
        State = UpdateDialogState.Failed;
    }
}
