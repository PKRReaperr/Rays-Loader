using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using System.Runtime.InteropServices;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Theming;
using RaysLoader.ViewModels;
using RaysLoader.Views;

namespace RaysLoader;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.Handled = false;
        };
    }

    public static IServiceProvider Services { get; private set; } = null!;
    public static MainWindow MainWindow { get; private set; } = null!;

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // Before anything is read, because the running app owns the settings and the downloads.
            if (await ShowRunningAppAsync()) Environment.Exit(0);

            var settings = new SettingsService(AppIdentity.DataDirectory, importLegacySettings: !AppIdentity.IsDevelopment);
            await settings.LoadAsync();
            // Before any XAML loads, so every control resolves the accent brushes.
            AccentPalette.Apply(settings.Current.AccentColor);

            var services = new ServiceCollection();
            services.AddSingleton<ISettingsService>(settings);
            services.AddSingleton<IUiDispatcher>(new DispatcherQueueService(DispatcherQueue.GetForCurrentThread()));
            services.AddSingleton<WindowVisibility>();
            services.AddSingleton<IFreeSpaceService, FreeSpaceService>();
            services.AddSingleton<IProcessRunnerService, ProcessRunnerService>();
            services.AddSingleton<IYtDlpArgumentBuilder, YtDlpArgumentBuilder>();
            services.AddSingleton<IProgressParserService, ProgressParserService>();
            services.AddSingleton<IToolLocatorService>(AppIdentity.IsDevelopment
                ? new ToolLocatorService(settings.SettingsDirectory)
                : new ToolLocatorService());
            services.AddSingleton<IToolMaintenanceService, ToolMaintenanceService>();
            services.AddSingleton<IYtDlpService, YtDlpService>();
            // Inspections and downloads share the gate, because the site counts their requests together.
            services.AddSingleton<BunkrRequestGate>();
            // Takes a turn at the gate only to replace the tool that the two services below run.
            services.AddSingleton<IGalleryDlMaintenanceService, GalleryDlMaintenanceService>();
            services.AddSingleton<IBunkrInspectionService, BunkrInspectionService>();
            services.AddSingleton<BunkrDownloadExecutor>();
            services.AddSingleton<IDownloadExecutor>(provider => new DownloadExecutorRouter(
                provider.GetRequiredService<IYtDlpService>(),
                provider.GetRequiredService<BunkrDownloadExecutor>(),
                new BunkrAlbumExecutor(provider.GetRequiredService<IBunkrInspectionService>(), provider.GetRequiredService<IUiDispatcher>())));
            services.AddSingleton<ISupportedSitesService, SupportedSitesService>();
            // An installed DEV build updates from the DEV channel and compares build versions.
            var updatesDirectory = Path.Combine(settings.SettingsDirectory, "updates");
#if RAYSLOADER_TEST
            if (AppIdentity.UpdatePreview is { } preview) services.AddSingleton<IUpdateService>(new Preview.UpdatePreviewService(preview));
            else
#endif
            services.AddSingleton<IUpdateService>(AppIdentity.DevBuildVersion is { } devBuildVersion
                ? new GitHubUpdateService(new HttpClient(), updatesDirectory, devBuildVersion, channel: UpdateChannel.Development)
                : new GitHubUpdateService(new HttpClient(), updatesDirectory));
            services.AddSingleton<IAppDataCleanupService, AppDataCleanupService>();
            services.AddSingleton<IDownloadQueueService, DownloadQueueService>();
            services.AddSingleton(provider => new UpdateInstallCoordinator(
                provider.GetRequiredService<IUpdateService>(),
                provider.GetRequiredService<IDownloadQueueService>(),
                cancellationToken => PrepareForInstallAsync(provider, cancellationToken),
                // Not waited for like yt-dlp: it could be a long download, and it starts again with the next start of the app.
                provider.GetRequiredService<IGalleryDlMaintenanceService>().PauseAsync));
            services.AddSingleton(provider => new UpdateDialogViewModel(
                provider.GetRequiredService<IUpdateService>(),
                provider.GetRequiredService<UpdateInstallCoordinator>(),
                settings, AppIdentity.DisplayName, AppIdentity.UpdateChannelName));
            services.AddSingleton<MainViewModel>();
            // View models that belong to one dialog or page are scoped, and are created with
            // OwnedService so that closing their owner releases them.
            services.AddScoped<IBunkrPreviewService, BunkrPreviewService>();
            services.AddScoped<AddDownloadViewModel>();
            services.AddScoped(provider => new SettingsViewModel(
                settings, provider.GetRequiredService<IUpdateService>(),
                provider.GetRequiredService<IToolMaintenanceService>(),
                provider.GetRequiredService<IGalleryDlMaintenanceService>(),
                provider.GetRequiredService<UpdateInstallCoordinator>(),
                provider.GetRequiredService<IUiDispatcher>(), developmentMode: AppIdentity.IsDevelopment,
                applicationUpdates: AppIdentity.ApplicationUpdatesEnabled));
            services.AddSingleton(new SettingsAutoSaveService(settings));
            services.AddScoped<SupportedSitesViewModel>();
            services.AddTransient<DownloadsPage>();
            services.AddTransient<SettingsPage>();
            services.AddTransient<AboutPage>();
            services.AddTransient<SupportedSitesPage>();
            services.AddSingleton<MainWindow>();

            Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            MainWindow = Services.GetRequiredService<MainWindow>();
            MainWindow.Activate();
            MainWindow.ApplyStartupWindowState();
        }
        catch (Exception exception)
        {
            WriteCrashLog(exception);
            throw;
        }
    }

    /// <summary>
    /// Allows one running copy of each edition. The first one can be in the system tray, where a
    /// second one would be mistaken for it, with another list of downloads. Returns whether there
    /// is a first one, which then shows its window.
    /// </summary>
    private static async Task<bool> ShowRunningAppAsync()
    {
        try
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            var first = AppInstance.FindOrRegisterForKey(AppIdentity.DataDirectoryName);
            if (first.IsCurrent)
            {
                first.Activated += (_, _) => dispatcher.TryEnqueue(() => MainWindow?.BringToFront());
                return false;
            }

            AllowSetForegroundWindow(first.ProcessId);
            await first.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            return true;
        }
        catch (Exception exception)
        {
            // The first one may have just closed. A second window is better than none.
            System.Diagnostics.Debug.WriteLine(exception);
            return false;
        }
    }

    /// <summary>The app is closing, so one that is started from now on is a new one.</summary>
    internal static void ReleaseSingleInstance()
    {
        try
        {
            AppInstance.GetCurrent().UnregisterKey();
        }
        catch (Exception exception)
        {
            // It ends with the process anyway, and must not keep the downloads from being stopped.
            System.Diagnostics.Debug.WriteLine(exception);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    /// <summary>
    /// Finishes what the installer would interrupt: a yt-dlp update that is replacing files, and
    /// the latest settings. Returns an error message when settings cannot be saved.
    /// </summary>
    private static async Task<string?> PrepareForInstallAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<IToolMaintenanceService>().WaitForIdleAsync(cancellationToken);
        var autoSave = services.GetRequiredService<SettingsAutoSaveService>();
        return await autoSave.FlushAsync(cancellationToken) ? null : autoSave.StatusMessage;
    }

    private static void WriteCrashLog(Exception exception)
    {
        try
        {
            var directory = AppIdentity.DataDirectory;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "crash.log"), $"{DateTimeOffset.Now:O}{Environment.NewLine}{exception}");
        }
        catch (Exception loggingException) when (loggingException is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(loggingException);
        }
    }
}
