using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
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
            var settings = new SettingsService(AppIdentity.DataDirectory, importLegacySettings: !AppIdentity.IsDevelopment);
            await settings.LoadAsync();
            // Before any XAML loads, so every control resolves the accent brushes.
            AccentPalette.Apply(settings.Current.AccentColor);

            var services = new ServiceCollection();
            services.AddSingleton<ISettingsService>(settings);
            services.AddSingleton<IUiDispatcher>(new DispatcherQueueService(DispatcherQueue.GetForCurrentThread()));
            services.AddSingleton<IProcessRunnerService, ProcessRunnerService>();
            services.AddSingleton<IYtDlpArgumentBuilder, YtDlpArgumentBuilder>();
            services.AddSingleton<IProgressParserService, ProgressParserService>();
            services.AddSingleton<IToolLocatorService>(AppIdentity.IsDevelopment
                ? new ToolLocatorService(settings.SettingsDirectory)
                : new ToolLocatorService());
            services.AddSingleton<IToolMaintenanceService, ToolMaintenanceService>();
            services.AddSingleton<IYtDlpService, YtDlpService>();
            services.AddSingleton<IDownloadExecutor>(provider => provider.GetRequiredService<IYtDlpService>());
            services.AddSingleton<ISupportedSitesService, SupportedSitesService>();
            // An installed DEV build updates from the DEV channel and compares build versions.
            var updatesDirectory = Path.Combine(settings.SettingsDirectory, "updates");
            services.AddSingleton<IUpdateService>(AppIdentity.DevBuildVersion is { } devBuildVersion
                ? new GitHubUpdateService(new HttpClient(), updatesDirectory, devBuildVersion, channel: UpdateChannel.Development)
                : new GitHubUpdateService(new HttpClient(), updatesDirectory));
            services.AddSingleton<IAppDataCleanupService, AppDataCleanupService>();
            services.AddSingleton<IDownloadQueueService, DownloadQueueService>();
            services.AddSingleton<MainViewModel>();
            services.AddTransient<AddDownloadViewModel>();
            services.AddTransient(provider => new SettingsViewModel(
                settings, provider.GetRequiredService<IUpdateService>(),
                provider.GetRequiredService<IToolMaintenanceService>(), developmentMode: AppIdentity.IsDevelopment,
                applicationUpdates: AppIdentity.ApplicationUpdatesEnabled));
            if (AppIdentity.IsDevelopment)
                services.AddSingleton(new SettingsAutoSaveService(settings));
            services.AddTransient<SupportedSitesViewModel>();
            services.AddTransient<DownloadsPage>();
            services.AddTransient<SettingsPage>();
#if RAYSLOADER_DEV
            services.AddTransient<DevSettingsPage>();
#endif
            services.AddTransient<AboutPage>();
            services.AddTransient<SupportedSitesPage>();
            services.AddSingleton<MainWindow>();

            Services = services.BuildServiceProvider();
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
