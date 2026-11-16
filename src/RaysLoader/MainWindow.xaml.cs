using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.Theming;
using RaysLoader.ViewModels;
using RaysLoader.Views;
using Windows.Graphics;
#if RAYSLOADER_DEV
using SettingsView = RaysLoader.Views.DevSettingsPage;
#else
using SettingsView = RaysLoader.Views.SettingsPage;
#endif

namespace RaysLoader;

public sealed partial class MainWindow : Window
{
    private readonly ISettingsService _settingsService;
    private readonly IUpdateService _updateService;
    private readonly IToolMaintenanceService _toolMaintenanceService;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private bool _startupFlowStarted;
    private bool _closeAfterSave;
    private bool _closeInProgress;
#if RAYSLOADER_DEV
    // Tells the DEV settings page which section the info bar's button should open.
    private bool _infoBarOffersAppUpdate;
#endif
    private double _minimumSizeScale;

    public MainWindow(
        MainViewModel viewModel,
        ISettingsService settingsService,
        IUpdateService updateService,
        IToolMaintenanceService toolMaintenanceService)
    {
        InitializeComponent();
        ViewModel = viewModel;
        _settingsService = settingsService;
        _updateService = updateService;
        _toolMaintenanceService = toolMaintenanceService;
        RootGrid.DataContext = viewModel;
        Title = AppIdentity.DisplayName;
        AppLogo.Source = new BitmapImage(new Uri(AppIdentity.LogoUri));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        AppNameText.Text = AppIdentity.DisplayName.ToUpperInvariant();
        VersionText.Text = VersionLabel();
        ApplyTheme(settingsService.Current.Theme);
        AccentPalette.Apply(settingsService.Current.AccentColor);
        ApplyCaptionButtonColors();
        if (AppIdentity.IsDevelopment)
        {
            DevelopmentBadge.Visibility = Visibility.Visible;
            if (!AppIdentity.ApplicationUpdatesEnabled) AppUpdatesMenuItem.Text = "Download engine updates";
        }

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", AppIdentity.IconFileName));
        RestoreWindowPlacement(settingsService.Current);
        ApplyMinimumWindowSize();
        RootGrid.SizeChanged += RootGrid_SizeChanged;
        AppWindow.Closing += AppWindow_Closing;
        AllItem.IsChecked = true;
        ShowDownloads();
        RootGrid.Loaded += RootGrid_Loaded;
    }

    public MainViewModel ViewModel { get; }

    public void ShowDownloads()
    {
        if (ContentFrame.Content is not DownloadsPage) ContentFrame.Content = App.Services.GetRequiredService<DownloadsPage>();
    }

    public async Task ShowAddDownloadAsync(string? initialUrl = null)
    {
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
            ContentFrame.Content = App.Services.GetRequiredService<SupportedSitesPage>();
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
        if (ContentFrame.Content is not AboutPage) ContentFrame.Content = App.Services.GetRequiredService<AboutPage>();
        AboutItem.IsChecked = true;
    }

    private async void AddDownload_Click(object sender, RoutedEventArgs e) => await ShowAddDownloadAsync();
    private async void PasteAndAdd_Click(object sender, RoutedEventArgs e) => await ShowAddDownloadAsync(await ClipboardTextAsync());
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
    private void ShowDownloads_Click(object sender, RoutedEventArgs e) { AllItem.IsChecked = true; ShowDownloads(); }
    private void ShowSettings_Click(object sender, RoutedEventArgs e) => ShowSettings();
    private void ShowAbout_Click(object sender, RoutedEventArgs e) => ShowAbout();
    private void ShowSupportedSites_Click(object sender, RoutedEventArgs e) => ShowSupportedSites();
    private async void GettingStarted_Click(object sender, RoutedEventArgs e) => await ShowOnboardingAsync();
    private async void ReportBug_Click(object sender, RoutedEventArgs e) => await OpenWebLinkAsync(AppLinks.BugReport);
    private async void SuggestFeature_Click(object sender, RoutedEventArgs e) => await OpenWebLinkAsync(AppLinks.FeatureRequest);
    private async void ViewFeedback_Click(object sender, RoutedEventArgs e) => await OpenWebLinkAsync(AppLinks.Issues);
    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        var page = ShowSettings();
        if (!AppIdentity.ApplicationUpdatesEnabled)
        {
#if RAYSLOADER_DEV
            // A local DEV build has no app updates; the menu item opens the engine instead.
            page.ShowDownloadEngine();
#endif
            return;
        }
#if RAYSLOADER_DEV
        page.ShowAppUpdates();
#endif
        await page.ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
    }
    private void OpenUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdateInfoBar.IsOpen = false;
        var page = ShowSettings();
#if RAYSLOADER_DEV
        if (_infoBarOffersAppUpdate) page.ShowAppUpdates();
        else page.ShowDownloadEngine();
#endif
    }
    private void RetryAll_Click(object sender, RoutedEventArgs e) => ViewModel.RetryAllFailedCommand.Execute(null);
    private void StopAll_Click(object sender, RoutedEventArgs e) => ViewModel.StopAllCommand.Execute(null);

    private async void RootGrid_Loaded(object sender, RoutedEventArgs args)
    {
        if (_startupFlowStarted) return;
        _startupFlowStarted = true;
        RootGrid.Loaded -= RootGrid_Loaded;
        RootGrid.XamlRoot.Changed += XamlRoot_Changed;
        if (!_settingsService.Current.HasCompletedOnboarding) await ShowOnboardingAsync();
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
#if RAYSLOADER_DEV
            _infoBarOffersAppUpdate = true;
#endif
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

    public async Task ShowOnboardingAsync()
    {
        var dialog = new OnboardingDialog(_settingsService) { XamlRoot = RootGrid.XamlRoot };
        await dialog.ShowThemedAsync();
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (AppIdentity.IsDevelopment)
        {
            if (_closeAfterSave) return;
            // WinUI does not await async Closing handlers. Keep the window alive
            // until the final edits reach disk, including edits made just before X.
            args.Cancel = true;
            if (_closeInProgress) return;
            _closeInProgress = true;
            // Commit NumberBox text before disabling the editor. Keep settings
            // stable while cancelled tool processes finish restoring their files.
            SettingsNavigationItem.Focus(FocusState.Programmatic);
            Rail.IsHitTestVisible = false;
            RootGrid.IsHitTestVisible = false;
            var autoSave = App.Services.GetRequiredService<SettingsAutoSaveService>();
            CaptureWindowPlacement(sender, _settingsService.Current);
            var saved = await autoSave.FlushAsync();
            if (!saved)
            {
                Rail.IsHitTestVisible = true;
                RootGrid.IsHitTestVisible = true;
                var dialog = new ContentDialog
                {
                    Title = "Settings could not be saved",
                    Content = new TextBlock { Text = autoSave.StatusMessage, TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = "Keep editing",
                    SecondaryButtonText = "Exit without saving",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = RootGrid.XamlRoot,
                };
                ContentDialogResult choice;
                try { choice = await dialog.ShowThemedAsync(); }
                catch (Exception exception) when (exception is InvalidOperationException or COMException)
                {
                    // Another dialog can already be open when the title-bar X
                    // is clicked. Keep the editor usable and the edits in memory.
                    _closeInProgress = false;
                    UpdateInfoBar.Title = "Settings could not be saved";
                    UpdateInfoBar.Message = "Close the open dialog and correct the settings error before exiting.";
                    UpdateInfoBar.Severity = InfoBarSeverity.Error;
                    UpdateInfoBar.IsOpen = true;
                    return;
                }
                if (choice != ContentDialogResult.Secondary)
                {
                    _closeInProgress = false;
                    return;
                }
                Rail.IsHitTestVisible = false;
                RootGrid.IsHitTestVisible = false;
            }
            _lifetimeCancellation.Cancel();
            _updateService.CancelActiveOperations();
            if (ContentFrame.Content is SettingsView devSettingsPage)
            {
                devSettingsPage.ViewModel.CancelActiveToolOperation();
                devSettingsPage.ViewModel.CancelActiveUpdate();
            }
            await _toolMaintenanceService.WaitForIdleAsync();
            autoSave.Dispose();
            _closeAfterSave = true;
            Close();
            return;
        }
        _lifetimeCancellation.Cancel();
        _updateService.CancelActiveOperations();
        if (ContentFrame.Content is SettingsView settingsPage)
        {
            settingsPage.ViewModel.CancelActiveUpdate();
            settingsPage.ViewModel.CancelActiveToolOperation();
        }
        CaptureWindowPlacement(sender, _settingsService.Current);
        try { await _settingsService.SaveAsync(_settingsService.Current); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(exception); }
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
        RailColumn.Width = new GridLength(compact ? 184 : 220);
        // The rail shows the same counts, and the title bar has no room for both.
        QueueStatusText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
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
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private void ApplyTheme(AppTheme theme) => RootGrid.RequestedTheme = theme switch
    {
        AppTheme.Light => ElementTheme.Light,
        AppTheme.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    private SettingsView ShowSettings()
    {
        if (ContentFrame.Content is SettingsView existing) return existing;
        var page = App.Services.GetRequiredService<SettingsView>();
        ContentFrame.Content = page;
        SettingsNavigationItem.IsChecked = true;
        return page;
    }

    private static string VersionLabel()
    {
        // An installed DEV build is identified by its build version, not the release it branched from.
        if (AppIdentity.DevBuildVersion is { } devBuildVersion) return $"DEV {devBuildVersion}";
        var version = typeof(MainWindow).Assembly.GetName().Version;
        return version is null ? string.Empty : $"V{version.Major}.{version.Minor}.{version.Build}";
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
        var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
        return content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)
            ? await content.GetTextAsync()
            : null;
    }

    private static async Task OpenWebLinkAsync(string url) =>
        await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
}
