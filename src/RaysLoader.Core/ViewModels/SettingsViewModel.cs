using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaysLoader.Models;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISettingsService settingsService;
    private readonly IUpdateService updateService;
    private readonly IToolMaintenanceService toolMaintenanceService;
    private readonly UpdateInstallCoordinator updateInstall;
    private readonly bool developmentMode;
    [ObservableProperty] private string statusMessage = string.Empty;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string updateStatus;
    [ObservableProperty] private double updateProgress;
    [ObservableProperty] private bool isUpdateBusy;
    [ObservableProperty] private bool hasAvailableUpdate;
    [ObservableProperty] private AuthenticationMethodOption selectedAuthenticationMethod;
    [ObservableProperty] private BrowserCookieOption selectedBrowser;
    [ObservableProperty] private string ytDlpVersionText;
    [ObservableProperty] private string ytDlpSourceText;
    [ObservableProperty] private string ffmpegVersionText;
    [ObservableProperty] private string javaScriptRuntimeText;
    [ObservableProperty] private string toolStatus;
    [ObservableProperty] private bool isToolBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolUpdateActionText))]
    private bool isYtDlpUpdateBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolDetailsActionText))]
    private bool isToolDetailsBusy;
    private CancellationTokenSource? updateCancellation;
    private CancellationTokenSource? toolCancellation;
    private const string LocalBuildUpdateStatus = "This copy of Ray's Loader DEV is a local development build, so in-app updates are off. Copies installed with the DEV installer update themselves.";

    public SettingsViewModel(
        ISettingsService settingsService,
        IUpdateService updateService,
        IToolMaintenanceService toolMaintenanceService,
        UpdateInstallCoordinator updateInstall,
        bool developmentMode = false,
        bool? applicationUpdates = null)
    {
        this.settingsService = settingsService;
        this.updateService = updateService;
        this.toolMaintenanceService = toolMaintenanceService;
        this.updateInstall = updateInstall;
        this.developmentMode = developmentMode;
        ApplicationUpdatesEnabled = applicationUpdates ?? !developmentMode;
        updateStatus = !ApplicationUpdatesEnabled ? LocalBuildUpdateStatus
            : updateInstall.IsPending ? updateInstall.StatusMessage
            : CreateInitialUpdateStatus(updateService);
        hasAvailableUpdate = ApplicationUpdatesEnabled && updateService.AvailableUpdate is not null;
        selectedAuthenticationMethod = AuthenticationOptions.FindMethod(settingsService.Current.AuthenticationMode);
        selectedBrowser = AuthenticationOptions.FindBrowser(settingsService.Current.BrowserCookies);
        var snapshot = toolMaintenanceService.LastSnapshot;
        ytDlpVersionText = FormatYtDlpVersion(snapshot);
        ytDlpSourceText = FormatYtDlpSource(snapshot);
        ffmpegVersionText = FormatFfmpegVersion(snapshot);
        javaScriptRuntimeText = FormatJavaScriptRuntime(snapshot);
        toolStatus = developmentMode ? CreateDevelopmentToolStatus(toolMaintenanceService) : toolMaintenanceService.LastMessage;
        // The coordinator outlives this view model, so Dispose must unsubscribe.
        updateInstall.PropertyChanged += OnUpdateInstallChanged;
    }

    public string CurrentVersionText => $"Current version: {updateService.CurrentVersion}";
    public bool IsDevelopmentMode => developmentMode;
    /// <summary>
    /// The public app always updates itself. DEV does so only when it was installed
    /// from a DEV installer, which carries the build version updates are compared with.
    /// </summary>
    public bool ApplicationUpdatesEnabled { get; }
    public string ProductName => developmentMode ? "Ray's Loader DEV" : "Ray's Loader";
    /// <summary>An update is being checked, downloaded, or installed, or is waiting for downloads to finish.</summary>
    public bool IsUpdateActive => IsUpdateBusy || updateInstall.IsPending;
    public bool CanDownloadUpdate => ApplicationUpdatesEnabled && HasAvailableUpdate && !IsUpdateActive;
    public string ToolUpdateActionText => IsYtDlpUpdateBusy ? "Checking and updating…" : "Check and update yt-dlp";
    public string ToolDetailsActionText => IsToolDetailsBusy ? "Refreshing…" : "Refresh tool details";
    public bool InstallerLaunched { get; private set; }

    public AppSettings Settings => settingsService.Current;
    public IReadOnlyList<AppTheme> Themes { get; } = Enum.GetValues<AppTheme>();
    public IReadOnlyList<AppAccent> AccentColors { get; } = Enum.GetValues<AppAccent>();
    public IReadOnlyList<AuthenticationMethodOption> AuthenticationMethods { get; } = AuthenticationOptions.Methods;
    public IReadOnlyList<BrowserCookieOption> Browsers { get; } = AuthenticationOptions.Browsers;
    public IReadOnlyList<YtDlpUpdateChannel> YtDlpUpdateChannels { get; } = Enum.GetValues<YtDlpUpdateChannel>();
    public bool UsesBrowserAuthentication => SelectedAuthenticationMethod.Mode is AuthenticationMode.Browser;
    public bool UsesCookiesFile => SelectedAuthenticationMethod.Mode is AuthenticationMode.CookiesFile;

    partial void OnSelectedAuthenticationMethodChanged(AuthenticationMethodOption value)
    {
        Settings.AuthenticationMode = value.Mode;
        OnPropertyChanged(nameof(UsesBrowserAuthentication));
        OnPropertyChanged(nameof(UsesCookiesFile));
    }

    partial void OnSelectedBrowserChanged(BrowserCookieOption value) => Settings.BrowserCookies = value.Value;

    [RelayCommand]
    private async Task SaveAsync()
    {
        IsBusy = true;
        try
        {
            await settingsService.SaveAsync(Settings);
            StatusMessage = "Settings saved.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException)
        {
            StatusMessage = $"Settings could not be saved: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartToolOperation))]
    private async Task CheckToolStatusAsync()
    {
        if (!TryBeginToolOperation(isUpdate: false, out var cancellation)) return;
        ToolStatus = developmentMode ? "Reading installed tool details…" : "Checking the download engine...";
        try
        {
            ApplyToolSnapshot(await toolMaintenanceService.CheckStatusAsync(cancellation.Token));
            ToolStatus = developmentMode
                ? $"{toolMaintenanceService.LastMessage} Tool details refreshed; this does not check for yt-dlp updates."
                : toolMaintenanceService.LastMessage;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ToolStatus = developmentMode ? "Tool details refresh cancelled." : "Backend status check cancelled.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ProcessLaunchException)
        {
            ToolStatus = developmentMode
                ? $"Tool details could not be refreshed: {exception.Message}"
                : $"Backend status check failed: {exception.Message}";
        }
        finally
        {
            EndToolOperation(cancellation);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartToolOperation))]
    private async Task UpdateYtDlpAsync()
    {
        if (!TryBeginToolOperation(isUpdate: true, out var cancellation)) return;
        ToolStatus = developmentMode
            ? $"Checking the {Settings.YtDlpUpdateChannel.ToString().ToLowerInvariant()} channel and installing a newer yt-dlp version if available…"
            : $"Checking the {Settings.YtDlpUpdateChannel.ToString().ToLowerInvariant()} yt-dlp channel...";
        try
        {
            var result = await toolMaintenanceService.CheckAndUpdateYtDlpAsync(
                Settings.YtDlpUpdateChannel,
                cancellation.Token);
            ApplyToolSnapshot(result.Snapshot);
            ToolStatus = result.Message;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ToolStatus = developmentMode
                ? "yt-dlp update check cancelled. You can check again at any time."
                : toolMaintenanceService.LastMessage;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or YtDlpException or MissingToolException or ProcessLaunchException)
        {
            ToolStatus = developmentMode
                ? $"yt-dlp could not be checked or updated: {exception.Message}"
                : toolMaintenanceService.LastMessage.Length > 0
                ? toolMaintenanceService.LastMessage
                : $"yt-dlp update failed: {exception.Message}";
        }
        finally
        {
            EndToolOperation(cancellation);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelToolOperation))]
    private void CancelToolOperation()
    {
        ToolStatus = developmentMode ? "Cancelling…" : "Cancelling backend operation...";
        toolCancellation?.Cancel();
    }

    [RelayCommand(CanExecute = nameof(CanStartUpdateOperation))]
    private async Task CheckForUpdatesAsync()
    {
        if (!TryBeginUpdateOperation(out var cancellation)) return;
        UpdateProgress = 0;
        UpdateStatus = "Checking GitHub for updates...";
        try
        {
            var update = await updateService.CheckForUpdateAsync(cancellation.Token);
            HasAvailableUpdate = update is not null;
            UpdateStatus = update is null
                ? $"{ProductName} is up to date."
                : $"Version {update.Version} is available.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            UpdateStatus = "Update check cancelled.";
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or TaskCanceledException or System.Text.Json.JsonException)
        {
            HasAvailableUpdate = false;
            UpdateStatus = $"Update check failed: {exception.Message}";
        }
        finally
        {
            EndUpdateOperation(cancellation);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartDownloadOperation))]
    private async Task DownloadAndInstallAsync()
    {
        var update = updateService.AvailableUpdate;
        if (update is null || !TryBeginUpdateOperation(out var cancellation)) return;

        InstallerLaunched = false;
        UpdateProgress = 0;
        UpdateStatus = $"Downloading version {update.Version}...";
        try
        {
            var progress = new Progress<double>(value => UpdateProgress = value);
            var installer = await updateService.DownloadInstallerAsync(update, progress, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            await updateInstall.InstallAsync(update, installer);
            InstallerLaunched = updateInstall.State is UpdateInstallState.Launched;
            UpdateStatus = updateInstall.StatusMessage;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            UpdateStatus = "Update cancelled. The current installation was not changed.";
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or TaskCanceledException)
        {
            UpdateStatus = $"Update failed: {exception.Message}";
        }
        finally
        {
            EndUpdateOperation(cancellation);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelUpdate))]
    private void CancelUpdate()
    {
        UpdateStatus = "Cancelling update...";
        updateCancellation?.Cancel();
        updateInstall.Cancel();
    }

    [RelayCommand]
    private async Task ResetAsync()
    {
        await settingsService.ResetAsync();
        OnPropertyChanged(nameof(Settings));
        SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(Settings.AuthenticationMode);
        SelectedBrowser = AuthenticationOptions.FindBrowser(Settings.BrowserCookies);
        StatusMessage = "Settings reset to defaults.";
    }

    public async Task ResetForSetupAsync()
    {
        settingsService.Current.HasCompletedOnboarding = false;
        await settingsService.ResetAsync();
        OnPropertyChanged(nameof(Settings));
        if (developmentMode)
        {
            SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(Settings.AuthenticationMode);
            SelectedBrowser = AuthenticationOptions.FindBrowser(Settings.BrowserCookies);
        }
        StatusMessage = "Settings reset. The setup walkthrough will open the next time Ray's Loader starts.";
    }

    public void CancelActiveUpdate() => updateCancellation?.Cancel();

    public void CancelActiveToolOperation() => toolCancellation?.Cancel();

    public void Dispose()
    {
        updateInstall.PropertyChanged -= OnUpdateInstallChanged;
        var cancellation = Interlocked.Exchange(ref updateCancellation, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
        var toolOperation = Interlocked.Exchange(ref toolCancellation, null);
        toolOperation?.Cancel();
        toolOperation?.Dispose();
    }

    private void OnUpdateInstallChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(UpdateInstallCoordinator.StatusMessage)) UpdateStatus = updateInstall.StatusMessage;
        else if (args.PropertyName is nameof(UpdateInstallCoordinator.IsPending)) NotifyUpdateActivityChanged();
    }

    partial void OnIsUpdateBusyChanged(bool value) => NotifyUpdateActivityChanged();

    private void NotifyUpdateActivityChanged()
    {
        OnPropertyChanged(nameof(IsUpdateActive));
        OnPropertyChanged(nameof(CanDownloadUpdate));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
        DownloadAndInstallCommand.NotifyCanExecuteChanged();
        CancelUpdateCommand.NotifyCanExecuteChanged();
    }

    partial void OnHasAvailableUpdateChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownloadUpdate));
        DownloadAndInstallCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsToolBusyChanged(bool value)
    {
        CheckToolStatusCommand.NotifyCanExecuteChanged();
        UpdateYtDlpCommand.NotifyCanExecuteChanged();
        CancelToolOperationCommand.NotifyCanExecuteChanged();
    }

    private bool CanStartUpdateOperation() => ApplicationUpdatesEnabled && !IsUpdateActive;
    private bool CanStartDownloadOperation() => CanDownloadUpdate;
    private bool CanCancelUpdate() => updateInstall.IsPending || (IsUpdateBusy && updateCancellation is not null);
    private bool CanStartToolOperation() => !IsToolBusy;
    private bool CanCancelToolOperation() => IsToolBusy && toolCancellation is not null;

    private bool TryBeginUpdateOperation(out CancellationTokenSource cancellation)
    {
        cancellation = new CancellationTokenSource();
        if (!ApplicationUpdatesEnabled || updateInstall.IsPending)
        {
            cancellation.Dispose();
            return false;
        }
        if (Interlocked.CompareExchange(ref updateCancellation, cancellation, null) is not null)
        {
            cancellation.Dispose();
            return false;
        }
        IsUpdateBusy = true;
        return true;
    }

    private void EndUpdateOperation(CancellationTokenSource cancellation)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref updateCancellation, null, cancellation), cancellation))
            cancellation.Dispose();
        IsUpdateBusy = false;
    }

    private bool TryBeginToolOperation(bool isUpdate, out CancellationTokenSource cancellation)
    {
        cancellation = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref toolCancellation, cancellation, null) is not null)
        {
            cancellation.Dispose();
            return false;
        }
        IsYtDlpUpdateBusy = isUpdate;
        IsToolDetailsBusy = !isUpdate;
        IsToolBusy = true;
        return true;
    }

    private void EndToolOperation(CancellationTokenSource cancellation)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref toolCancellation, null, cancellation), cancellation))
            cancellation.Dispose();
        IsYtDlpUpdateBusy = false;
        IsToolDetailsBusy = false;
        IsToolBusy = false;
    }

    private void ApplyToolSnapshot(ToolHealthSnapshot snapshot)
    {
        YtDlpVersionText = FormatYtDlpVersion(snapshot);
        YtDlpSourceText = FormatYtDlpSource(snapshot);
        FfmpegVersionText = FormatFfmpegVersion(snapshot);
        JavaScriptRuntimeText = FormatJavaScriptRuntime(snapshot);
    }

    private static string CreateInitialUpdateStatus(IUpdateService service)
    {
        var messages = new List<string>();
        if (service.AvailableUpdate is { } available) messages.Add($"Version {available.Version} is available.");
        if (!service.LastCleanupReport.Succeeded)
            messages.Add($"Updater cleanup needs attention: {string.Join("; ", service.LastCleanupReport.Failures.Select(failure => $"{failure.FileName}: {failure.Message}"))}");
        return string.Join(" ", messages);
    }

    private static string CreateDevelopmentToolStatus(IToolMaintenanceService service) =>
        service.LastSnapshot is null
            ? "Update availability has not been checked. Check and update yt-dlp to install a newer version if available."
            : $"{service.LastMessage} Use Check and update yt-dlp to check the selected channel for a newer version.";

    private static string FormatYtDlpVersion(ToolHealthSnapshot? snapshot) =>
        $"yt-dlp: {snapshot?.YtDlpVersion ?? "Not checked"}";

    private static string FormatYtDlpSource(ToolHealthSnapshot? snapshot) => snapshot is null
        ? "Source: Not checked"
        : $"Source: {snapshot.YtDlpSource} | {snapshot.YtDlpPath}";

    private static string FormatFfmpegVersion(ToolHealthSnapshot? snapshot) => snapshot is null
        ? "FFmpeg / ffprobe: Not checked"
        : $"FFmpeg: {snapshot.FfmpegVersion} | ffprobe: {snapshot.FfprobeVersion}";

    private static string FormatJavaScriptRuntime(ToolHealthSnapshot? snapshot) =>
        $"JavaScript runtime: {snapshot?.JavaScriptRuntime ?? "Not checked"}";
}
