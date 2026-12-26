using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.Theming;
using RaysLoader.Tray;
using RaysLoader.ViewModels;
using RaysLoader.Views;
using Windows.Graphics;

namespace RaysLoader;

public sealed partial class MainWindow : Window
{
    private readonly ISettingsService _settingsService;
    private readonly IUpdateService _updateService;
    private readonly IToolMaintenanceService _toolMaintenanceService;
    private readonly IGalleryDlMaintenanceService _galleryDlMaintenanceService;
    private readonly IDownloadQueueService _downloadQueue;
    private readonly UpdateInstallCoordinator _updateInstall;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly TrayIcon _tray;
    private AppSettings _observedSettings;
    private bool _trayUpdatePending;
    private bool _startupFlowStarted;
    private bool _readyToClose;
    private bool _closeInProgress;
    private bool _shortcutRunning;
    // Tells the settings page which section the info bar's button should open.
    private bool _infoBarOffersAppUpdate;
    private double _minimumSizeScale;
    // Owns the page on screen and its view model.
    private IDisposable? _currentPage;

    public MainWindow(
        MainViewModel viewModel,
        ISettingsService settingsService,
        IUpdateService updateService,
        IToolMaintenanceService toolMaintenanceService,
        IGalleryDlMaintenanceService galleryDlMaintenanceService,
        IDownloadQueueService downloadQueue,
        UpdateInstallCoordinator updateInstall)
    {
        InitializeComponent();
        ViewModel = viewModel;
        _settingsService = settingsService;
        _updateService = updateService;
        _toolMaintenanceService = toolMaintenanceService;
        _galleryDlMaintenanceService = galleryDlMaintenanceService;
        _downloadQueue = downloadQueue;
        _updateInstall = updateInstall;
        viewModel.ConfirmStopAllAsync = ConfirmStopAllAsync;
        updateInstall.ChooseAsync = unfinished => UpdateInstallPrompt.ShowAsync(RootGrid.XamlRoot, unfinished);
        updateInstall.ReportLeftBehindAsync = folders => ReportLeftBehindAsync(folders, "Continue");
        updateInstall.PropertyChanged += (_, _) => RefreshInstallInfoBar();
        // The installer replaces the running app, so close once it has started.
        updateInstall.InstallerLaunched += async (_, _) => await ExitAsync();
        RootGrid.DataContext = viewModel;
        Title = AppIdentity.DisplayName;
        AppLogo.Source = new BitmapImage(new Uri(AppIdentity.LogoUri));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        // The tallest caption buttons, which come closest to the height of the title bar.
        if (AppWindowTitleBar.IsCustomizationSupported()) AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppNameText.Text = AppIdentity.DisplayName;
        VersionText.Text = VersionLabel();
        ApplyTheme(settingsService.Current.Theme);
        AccentPalette.Apply(settingsService.Current.AccentColor);
        ApplyCaptionButtonColors();
        if (AppIdentity.IsDevelopment)
        {
            DevelopmentBadge.Visibility = Visibility.Visible;
            DevelopmentBadgeText.Text = $"{AppIdentity.DevelopmentLabel} PREVIEW";
        }
        // A local DEV build has no app updates to check for.
        if (!AppIdentity.ApplicationUpdatesEnabled)
            AppUpdatesSeparator.Visibility = AppUpdatesMenuItem.Visibility = Visibility.Collapsed;

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", AppIdentity.IconFileName));
        RestoreWindowPlacement(settingsService.Current);
        ApplyMinimumWindowSize();
        RootGrid.SizeChanged += RootGrid_SizeChanged;
        AppWindow.Closing += AppWindow_Closing;
        _tray = new TrayIcon(
            WinRT.Interop.WindowNative.GetWindowHandle(this),
            Path.Combine(AppContext.BaseDirectory, "Assets", AppIdentity.IconFileName),
            AppIdentity.DisplayName);
        _tray.OpenRequested += () => DispatcherQueue.TryEnqueue(BringToFront);
        _tray.ExitRequested += () => DispatcherQueue.TryEnqueue(async () => await ExitAsync());
        _tray.Lost += () => DispatcherQueue.TryEnqueue(BringToFront);
        _observedSettings = settingsService.Current;
        _observedSettings.PropertyChanged += Settings_PropertyChanged;
        if (settingsService is ISettingsChangeNotifier notifier) notifier.CurrentChanged += (_, _) => DispatcherQueue.TryEnqueue(ObserveCurrentSettings);
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        ApplyTraySetting();
        AllItem.IsChecked = true;
        ShowDownloads();
        RootGrid.Loaded += RootGrid_Loaded;
    }

    public MainViewModel ViewModel { get; }

    public void ShowDownloads()
    {
        if (ContentFrame.Content is not DownloadsPage) ShowPage<DownloadsPage>();
    }

    /// <summary>Shows a new page and releases the previous one together with its view model.</summary>
    private T ShowPage<T>() where T : Page
    {
        var page = OwnedService<T>.Create(App.Services);
        ContentFrame.Content = page.Value;
        var previous = _currentPage;
        _currentPage = page;
        previous?.Dispose();
        return page.Value;
    }

    public async Task ShowAddDownloadAsync(string? initialUrl = null)
    {
        // From another page, the sidebar has to follow.
        if (ContentFrame.Content is not DownloadsPage) AllItem.IsChecked = true;
        ShowDownloads();
        if (ContentFrame.Content is DownloadsPage page) await page.ShowAddDialogAsync(initialUrl);
    }

    public void RefreshTheme()
    {
        ApplyTheme(_settingsService.Current.Theme);
        AccentPalette.Apply(_settingsService.Current.AccentColor);
    }

    public void ShowSupportedSites()
    {
        if (ContentFrame.Content is not SupportedSitesPage)
            ShowPage<SupportedSitesPage>();
        SupportedSitesItem.IsChecked = true;
    }

    private void Rail_Checked(object sender, RoutedEventArgs e)
    {
        if ((sender as RadioButton)?.CommandParameter is not string route) return;
        if (Enum.TryParse<DownloadFilter>(route, out var filter))
        {
            ViewModel.SelectedFilter = filter;
            ShowDownloads();
        }
        else if (route == "Settings") ShowSettings();
        else if (route == "About") ShowAbout();
        else if (route == "SupportedSites") ShowSupportedSites();
    }

    private void ShowAbout()
    {
        if (ContentFrame.Content is not AboutPage) ShowPage<AboutPage>();
        AboutItem.IsChecked = true;
    }

    private async void AddDownload_Click(object sender, RoutedEventArgs e) => await ShowAddDownloadAsync();
    private async void PasteAndAdd_Click(object sender, RoutedEventArgs e) => await ShowAddDownloadAsync(await ClipboardTextAsync());

    private async void AddDownload_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!CanUseShortcut()) return;
        args.Handled = true;
        await RunShortcutAsync(() => ShowAddDownloadAsync());
    }

    private async void PasteAndAdd_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // A text field keeps its own paste.
        if (!CanUseShortcut() || FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox or PasswordBox or RichEditBox) return;
        args.Handled = true;
        await RunShortcutAsync(async () => await ShowAddDownloadAsync(await ClipboardTextAsync()));
    }

    /// <summary>Only one dialog can be open, and a shortcut also works where an open dialog blocks the mouse.</summary>
    private bool CanUseShortcut() =>
        !_shortcutRunning && !_closeInProgress && RootGrid.XamlRoot is { } root
        && !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.Child is ContentDialog);

    // A key that is held down repeats before the dialog is open.
    private async Task RunShortcutAsync(Func<Task> action)
    {
        _shortcutRunning = true;
        try { await action(); }
        finally { _shortcutRunning = false; }
    }

    private async void Exit_Click(object sender, RoutedEventArgs e) => await ExitAsync();

    /// <summary>Opens the folder that new downloads go to, and creates it first, as a download would.</summary>
    private async void OpenDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Directory.CreateDirectory(AppPaths.ResolveOutputDirectory(_settingsService.Current.DefaultOutputDirectory));
            Process.Start(new ProcessStartInfo(folder.FullName) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or Win32Exception)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "The download folder could not be opened",
                Content = new TextBlock { Text = $"{exception.Message}\n\nYou can choose another folder in Settings.", TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close,
            };
            await dialog.ShowThemedAsync();
        }
    }

    private async void GettingStarted_Click(object sender, RoutedEventArgs e) => await ShowOnboardingAsync();
    private async void ReportBug_Click(object sender, RoutedEventArgs e) => await OpenWebLinkAsync(AppLinks.BugReport);
    private async void SuggestFeature_Click(object sender, RoutedEventArgs e) => await OpenWebLinkAsync(AppLinks.FeatureRequest);
    private async void ViewFeedback_Click(object sender, RoutedEventArgs e) => await OpenWebLinkAsync(AppLinks.Issues);
    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        var page = ShowSettings();
        page.ShowAppUpdates();
        await page.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
    }
    private void OpenUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdateInfoBar.IsOpen = false;
        var page = ShowSettings();
        if (_infoBarOffersAppUpdate) page.ShowAppUpdates();
        else page.ShowDownloadEngine();
    }

    private async Task<bool> ConfirmStopAllAsync()
    {
        var confirmation = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "Stop all downloads?",
            Content = "Active downloads will be cancelled and queued downloads will not start.",
            PrimaryButtonText = "Stop all",
            CloseButtonText = "Keep downloading",
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            return await confirmation.ShowThemedAsync() is ContentDialogResult.Primary;
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException)
        {
            // Another dialog is already open, so nothing was confirmed.
            return false;
        }
    }

    private void CancelInstall_Click(object sender, RoutedEventArgs e) => _updateInstall.Cancel();

    /// <summary>
    /// Keeps a deferred installation visible, and cancellable, on every page. The settings
    /// page shows the same status, but the user is likely to be watching the downloads.
    /// </summary>
    private void RefreshInstallInfoBar()
    {
        var waiting = _updateInstall.State is UpdateInstallState.Waiting or UpdateInstallState.Stopping;
        // A failure is reported here only when the installation was waiting here.
        var failed = _updateInstall.State is UpdateInstallState.Failed && InstallInfoBar.IsOpen;
        InstallInfoBar.Title = failed ? "The update was not installed" : "An update is ready to install";
        InstallInfoBar.Message = _updateInstall.StatusMessage;
        InstallInfoBar.Severity = failed ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        InstallInfoBar.IsClosable = failed;
        CancelInstallButton.Visibility = failed ? Visibility.Collapsed : Visibility.Visible;
        InstallInfoBar.IsOpen = waiting || failed || (_updateInstall.State is UpdateInstallState.Launching && InstallInfoBar.IsOpen);
    }

    private async void RootGrid_Loaded(object sender, RoutedEventArgs args)
    {
        if (_startupFlowStarted) return;
        _startupFlowStarted = true;
        RootGrid.Loaded -= RootGrid_Loaded;
        RootGrid.XamlRoot.Changed += XamlRoot_Changed;
        if (!_settingsService.Current.HasCompletedOnboarding) await ShowOnboardingAsync();
        // Not awaited, so that yt-dlp and the app update check never wait for it.
        _ = UpdateGalleryDlAsync();
        if (_settingsService.Current.AutomaticallyUpdateYtDlp)
        {
            try
            {
                await _toolMaintenanceService.CheckAndUpdateYtDlpAsync(
                    _settingsService.Current.YtDlpUpdateChannel,
                    _lifetimeCancellation.Token);
            }
            catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or YtDlpException or MissingToolException or ProcessLaunchException)
            {
                System.Diagnostics.Debug.WriteLine(exception);
                UpdateInfoBar.Title = "The yt-dlp backend needs attention";
                UpdateInfoBar.Message = _toolMaintenanceService.LastMessage;
                UpdateInfoBar.Severity = InfoBarSeverity.Warning;
                UpdateInfoBar.IsOpen = true;
            }
        }
        if (!AppIdentity.ApplicationUpdatesEnabled || !_settingsService.Current.AutomaticallyCheckForUpdates) return;
        try
        {
            var update = await _updateService.CheckForUpdateAsync(_lifetimeCancellation.Token);
            if (update is null || RootGrid.XamlRoot is null) return;
            UpdateInfoBar.Title = $"{AppIdentity.DisplayName} {update.Version} is available";
            UpdateInfoBar.Message = "Open Settings to download, verify, and install the update.";
            UpdateInfoBar.Severity = InfoBarSeverity.Informational;
            _infoBarOffersAppUpdate = true;
            UpdateInfoBar.IsOpen = true;
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or TaskCanceledException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
        catch (Exception exception)
        {
            // A background update check must never take down the main window.
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }

    /// <summary>Installs or updates gallery-dl in the background. A problem shows in the settings and with the next Bunkr link, because nothing else needs it.</summary>
    private async Task UpdateGalleryDlAsync()
    {
        try
        {
            await _galleryDlMaintenanceService.UpdateAtStartupAsync(_lifetimeCancellation.Token);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // A background update must never take down the main window.
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }

    public async Task ShowOnboardingAsync()
    {
        var dialog = new OnboardingDialog(_settingsService) { XamlRoot = RootGrid.XamlRoot };
        await dialog.ShowThemedAsync();
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_readyToClose) return;
        // WinUI does not await async Closing handlers. Keep the window alive until
        // ExitAsync has finished; it closes the window itself.
        args.Cancel = true;
        if (TryHideToTray()) return;
        await ExitAsync();
    }

    private void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettings.KeepRunningInTray)) DispatcherQueue.TryEnqueue(ApplyTraySetting);
    }

    // A reset replaces the settings object.
    private void ObserveCurrentSettings()
    {
        if (ReferenceEquals(_observedSettings, _settingsService.Current)) return;
        _observedSettings.PropertyChanged -= Settings_PropertyChanged;
        _observedSettings = _settingsService.Current;
        _observedSettings.PropertyChanged += Settings_PropertyChanged;
        ApplyTraySetting();
    }

    private void ApplyTraySetting()
    {
        if (_settingsService.Current.KeepRunningInTray) _tray.Show(TrayText());
        else _tray.Hide();
    }

    private string TrayText() => TraySummary.Create(AppIdentity.DisplayName, _downloadQueue.Downloads);

    // Every change of the list or of a state announces the counts. An album adds many files at once.
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(MainViewModel.AllCount) || !_tray.IsVisible || _trayUpdatePending) return;
        _trayUpdatePending = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _trayUpdatePending = false;
            _tray.Update(TrayText());
        });
    }

    /// <summary>
    /// Hides the window if the user wants that. Returns false when the app has to close instead,
    /// which includes an icon that Windows did not accept: nothing could bring the window back.
    /// </summary>
    private bool TryHideToTray()
    {
        if (_closeInProgress || !_settingsService.Current.KeepRunningInTray || _tray.IsSessionEnding ||
            _updateInstall.State is UpdateInstallState.Launching or UpdateInstallState.Launched) return false;
        // Adds an icon that Windows refused before, for example while Explorer was starting.
        _tray.Show(TrayText());
        if (!_tray.IsVisible) return false;
        // Commits the text of a NumberBox. An invalid setting stays in the editor until the app exits.
        SettingsNavigationItem.Focus(FocusState.Programmatic);
        CaptureWindowPlacement(AppWindow, _settingsService.Current);
        AppWindow.Hide();
        _ = App.Services.GetRequiredService<SettingsAutoSaveService>().FlushAsync();
        return true;
    }

    /// <summary>Shows the window, also from the system tray or the taskbar.</summary>
    public void BringToFront()
    {
        if (_readyToClose) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    /// <summary>
    /// Closes the app once the final edits have reached disk, every download has ended, and
    /// its temporary files are gone. Window.Close() does not raise AppWindow.Closing, so
    /// everything that closes the app has to come through here instead of calling it.
    /// </summary>
    private async Task ExitAsync()
    {
        if (_closeInProgress) return;
        _closeInProgress = true;
        if (!await TrySaveBeforeExitAsync())
        {
            _closeInProgress = false;
            return;
        }

        // From here on the app is closing: the user can no longer keep it open.
        SetInputEnabled(false);
        App.ReleaseSingleInstance();
        try
        {
            _lifetimeCancellation.Cancel();
            _updateInstall.Cancel();
            _updateService.CancelActiveOperations();
            if (ContentFrame.Content is SettingsPage settingsPage)
            {
                settingsPage.ViewModel.CancelActiveToolOperation();
                settingsPage.ViewModel.CancelActiveUpdate();
            }
            // Started before the downloads end, because one of them can be waiting for it.
            var galleryDlAtRest = _galleryDlMaintenanceService.ShutDownAsync();
            var leftBehind = await _downloadQueue.ShutDownAsync();
            await galleryDlAtRest;
            await _toolMaintenanceService.WaitForIdleAsync();
            App.Services.GetRequiredService<SettingsAutoSaveService>().Dispose();
            // An installer that is already running waits for the app to close. The user was
            // told about these folders before it started.
            if (leftBehind.Count > 0 && _updateInstall.State is not UpdateInstallState.Launched) await ReportLeftBehindAsync(leftBehind, "Exit");
        }
        catch (Exception exception)
        {
            // Whatever went wrong, the user asked to close the app.
            System.Diagnostics.Debug.WriteLine(exception);
        }
        _tray.Dispose();
        _readyToClose = true;
        Close();
    }

    private void SetInputEnabled(bool enabled)
    {
        Rail.IsHitTestVisible = enabled;
        RootGrid.IsHitTestVisible = enabled;
    }

    /// <summary>
    /// Saves the last edits of the auto-saving settings. Returns false, with the app
    /// usable again, when that fails and the user chooses to keep editing.
    /// </summary>
    private async Task<bool> TrySaveBeforeExitAsync()
    {
        // Commit NumberBox text before disabling the editor. Keep settings
        // stable while cancelled tool processes finish restoring their files.
        SettingsNavigationItem.Focus(FocusState.Programmatic);
        SetInputEnabled(false);
        var autoSave = App.Services.GetRequiredService<SettingsAutoSaveService>();
        CaptureWindowPlacement(AppWindow, _settingsService.Current);
        if (await autoSave.FlushAsync()) return true;
        // Settings were saved before the installer started, and it is waiting for the app to close.
        if (_updateInstall.State is UpdateInstallState.Launched) return true;

        SetInputEnabled(true);
        BringToFront();
        var dialog = new ContentDialog
        {
            Title = "Settings could not be saved",
            Content = new TextBlock { Text = autoSave.StatusMessage, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Keep editing",
            SecondaryButtonText = "Exit without saving",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        try
        {
            return await dialog.ShowThemedAsync() is ContentDialogResult.Secondary;
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException)
        {
            // Another dialog can already be open when the title-bar X
            // is clicked. Keep the editor usable and the edits in memory.
            UpdateInfoBar.Title = "Settings could not be saved";
            UpdateInfoBar.Message = "Close the open dialog and correct the settings error before exiting.";
            UpdateInfoBar.Severity = InfoBarSeverity.Error;
            UpdateInfoBar.IsOpen = true;
            return false;
        }
    }

    /// <summary>Names temporary folders that are still in use, which can be large and would otherwise go unnoticed.</summary>
    private async Task ReportLeftBehindAsync(IReadOnlyList<string> folders, string buttonText)
    {
        BringToFront();
        var dialog = new ContentDialog
        {
            Title = "Some temporary files could not be deleted",
            Content = new TextBlock
            {
                Text = $"Another program, or a download that has not stopped yet, is using them. You can delete {(folders.Count == 1 ? "this folder" : "these folders")} yourself later:\n\n{string.Join('\n', folders)}",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            },
            CloseButtonText = buttonText,
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
        };
        try
        {
            // Nobody may be there to answer, and the app must not stay open because of that.
            await Task.WhenAny(dialog.ShowThemedAsync().AsTask(), Task.Delay(TimeSpan.FromSeconds(30)));
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }

    /// <summary>Minimizes the window when the user enabled Start minimized and setup is complete.</summary>
    public void ApplyStartupWindowState()
    {
        var settings = _settingsService.Current;
        if (settings.StartMinimized && settings.HasCompletedOnboarding && AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Minimize();
    }

    /// <summary>
    /// Opens the window at its saved size. The size is stored in effective pixels and
    /// scaled for the target display, so the layout gets the same room at any
    /// display scale, and the window never opens larger than the screen.
    /// </summary>
    private void RestoreWindowPlacement(AppSettings settings)
    {
        var saved = settings.RememberWindowPlacement ? settings : new AppSettings();
        DisplayArea? area = null;
        int? x = null;
        int? y = null;
        if (saved.WindowX is { } savedX && saved.WindowY is { } savedY)
        {
            // Only restore a position that is still on a connected display.
            area = DisplayArea.GetFromRect(new RectInt32(savedX, savedY, saved.WindowWidth, saved.WindowHeight), DisplayAreaFallback.None);
            if (area is not null)
            {
                x = savedX;
                y = savedY;
            }
        }

        area ??= DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var placement = WindowPlacement.Fit(saved.WindowWidth, saved.WindowHeight, DisplayScale(area), ToPixelRect(area.WorkArea), x, y);
        AppWindow.MoveAndResize(new RectInt32(placement.X, placement.Y, placement.Width, placement.Height));
        // Moving onto a display with a different scale can make Windows rescale the window.
        if (AppWindow.Size.Width != placement.Width || AppWindow.Size.Height != placement.Height)
            AppWindow.Resize(new SizeInt32(placement.Width, placement.Height));
    }

    private static void CaptureWindowPlacement(AppWindow window, AppSettings settings)
    {
        if (!settings.RememberWindowPlacement) return;
        // A minimized or maximized window reports bounds that make a poor restore
        // size, so keep the last placement recorded in the normal state.
        if (window.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored }) return;
        var scale = WindowScale(window);
        settings.WindowWidth = WindowPlacement.ToEffective(window.Size.Width, scale);
        settings.WindowHeight = WindowPlacement.ToEffective(window.Size.Height, scale);
        settings.WindowX = window.Position.X;
        settings.WindowY = window.Position.Y;
    }

    /// <summary>Stops the window from being resized below what the layout is designed for.</summary>
    private void ApplyMinimumWindowSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var scale = WindowScale(AppWindow);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var (width, height) = WindowPlacement.MinimumSize(scale, ToPixelRect(area.WorkArea));
        presenter.PreferredMinimumWidth = width;
        presenter.PreferredMinimumHeight = height;
        _minimumSizeScale = scale;
    }

    // The minimum is set in physical pixels, so it follows the window to a display with a different scale.
    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (WindowScale(AppWindow) != _minimumSizeScale) ApplyMinimumWindowSize();
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = AdaptiveLayout.IsCompact(e.NewSize.Width);
        var railWidth = compact ? 192 : 240;
        RailColumn.Width = new GridLength(railWidth);
        // The menu starts where the page does.
        BrandColumn.MinWidth = railWidth;
    }

    private static PixelRect ToPixelRect(RectInt32 rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    private static double WindowScale(AppWindow window)
    {
        var dpi = GetDpiForWindow(Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.Id));
        return dpi == 0 ? 1 : dpi / 96.0;
    }

    private static double DisplayScale(DisplayArea area)
    {
        const int EffectiveDpi = 0;
        var monitor = Microsoft.UI.Win32Interop.GetMonitorFromDisplayId(area.DisplayId);
        return GetDpiForMonitor(monitor, EffectiveDpi, out var dpi, out _) == 0 && dpi != 0 ? dpi / 96.0 : 1;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private void ApplyTheme(AppTheme theme) => RootGrid.RequestedTheme = theme switch
    {
        AppTheme.Light => ElementTheme.Light,
        AppTheme.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    private SettingsPage ShowSettings()
    {
        if (ContentFrame.Content is SettingsPage existing) return existing;
        var page = ShowPage<SettingsPage>();
        SettingsNavigationItem.IsChecked = true;
        return page;
    }

    private static string VersionLabel()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        var release = version is null ? string.Empty : $"{version.Major}.{version.Minor}.{version.Build}";
        // Several DEV builds share a release number, so an installed one also shows its build version.
        if (AppIdentity.DevBuildVersion is { } devBuildVersion) return $"{AppIdentity.DevelopmentLabel} {release}\n{devBuildVersion}";
        if (AppIdentity.IsDevelopment) return $"{AppIdentity.DevelopmentLabel} {release}";
        return version is null ? string.Empty : $"Version {release}";
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args) => ApplyCaptionButtonColors();

    /// <summary>Keeps the system caption buttons readable on the flat title bar in both themes.</summary>
    private void ApplyCaptionButtonColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var titleBar = AppWindow.TitleBar;
        var light = RootGrid.ActualTheme == ElementTheme.Light;
        var foreground = light ? Windows.UI.Color.FromArgb(255, 11, 11, 11) : Windows.UI.Color.FromArgb(255, 237, 237, 237);
        var hover = light ? Windows.UI.Color.FromArgb(255, 223, 222, 215) : Windows.UI.Color.FromArgb(255, 27, 27, 27);
        titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonPressedBackgroundColor = hover;
        titleBar.ButtonInactiveForegroundColor = light ? Windows.UI.Color.FromArgb(255, 92, 92, 92) : Windows.UI.Color.FromArgb(255, 140, 140, 140);
    }

    private static async Task<string?> ClipboardTextAsync()
    {
        try
        {
            var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            return content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)
                ? await content.GetTextAsync()
                : null;
        }
        catch (Exception exception)
        {
            // Another program can hold the clipboard. The link can still be pasted into the dialog.
            System.Diagnostics.Debug.WriteLine(exception);
            return null;
        }
    }

    private static async Task OpenWebLinkAsync(string url) =>
        await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
}
