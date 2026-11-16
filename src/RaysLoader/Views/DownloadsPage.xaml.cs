using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using RaysLoader.Theming;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.ViewModels;

namespace RaysLoader.Views;

public sealed partial class DownloadsPage : Page
{
    private readonly IDownloadQueueService _queue;
    private readonly ISettingsService _settings;
    private XamlRoot? _observedXamlRoot;
    private bool? _compact;

    public DownloadsPage(MainViewModel viewModel, IDownloadQueueService queue, ISettingsService settings)
    {
        InitializeComponent();
        ViewModel = viewModel;
        _queue = queue;
        _settings = settings;
        DataContext = viewModel;
        viewModel.AddDownloadRequested += AddDownloadRequested;
        viewModel.LogRequested += LogRequested;
        Loaded += DownloadsPage_Loaded;
        Unloaded += DownloadsPage_Unloaded;
    }

    public MainViewModel ViewModel { get; }

    public async Task ShowAddDialogAsync(string? initialUrl = null)
    {
        var dialogViewModel = App.Services.GetRequiredService<AddDownloadViewModel>();
        if (!string.IsNullOrWhiteSpace(initialUrl)) dialogViewModel.Urls = initialUrl;
        var dialog = new AddDownloadDialog(dialogViewModel, _queue) { XamlRoot = XamlRoot };
        await dialog.ShowThemedAsync();
    }

    private async void AddDownloadRequested(object? sender, EventArgs e) => await ShowAddDialogAsync();
    private async void LogRequested(object? sender, DownloadTask task) => await new LogDialog(task) { XamlRoot = XamlRoot }.ShowThemedAsync();
    private void Stop_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is DownloadTask task) ViewModel.StopCommand.Execute(task); }
    private void Retry_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is DownloadTask task) ViewModel.RetryCommand.Execute(task); }
    private void ViewTerminal_Click(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is DownloadTask task) ViewModel.ShowLogCommand.Execute(task); }

    // Keeps the table as wide as the viewport so star columns fill it and long titles trim.
    private void TableScroller_SizeChanged(object sender, SizeChangedEventArgs e) => FitTableToViewport();

    private void FitTableToViewport() => TableGrid.Width = Math.Max(TableGrid.MinWidth, TableScroller.ActualWidth);

    private void DownloadsPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_observedXamlRoot != XamlRoot)
        {
            if (_observedXamlRoot is not null) _observedXamlRoot.Changed -= XamlRoot_Changed;
            _observedXamlRoot = XamlRoot;
            if (_observedXamlRoot is not null) _observedXamlRoot.Changed += XamlRoot_Changed;
        }
        ApplyLayout();
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => ApplyLayout();

    /// <summary>
    /// Switches between the wide and compact layouts. The compact layout gives the
    /// table the room: tighter padding, no counters (the rail shows the same counts),
    /// and no thumbnail or format column.
    /// </summary>
    private void ApplyLayout()
    {
        var compact = AdaptiveLayout.IsCompact(XamlRoot);
        if (_compact == compact) return;
        _compact = compact;
        ContentGrid.Padding = compact ? new Thickness(24, 24, 24, 22) : new Thickness(36, 30, 36, 28);
        Counters.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ((DownloadTableColumns)Resources["TableColumns"]).Apply(compact);
        FitTableToViewport();
    }

    private async void StopAll_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.Current.ConfirmBeforeStoppingAll)
        {
            var confirmation = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Stop all downloads?",
                Content = "Active downloads will be cancelled and queued downloads will not start.",
                PrimaryButtonText = "Stop all",
                CloseButtonText = "Keep downloading",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirmation.ShowThemedAsync() != ContentDialogResult.Primary) return;
        }

        ViewModel.StopAllCommand.Execute(null);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.Text) || e.DataView.Contains(StandardDataFormats.WebLink))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        string? value = null;
        if (e.DataView.Contains(StandardDataFormats.WebLink)) value = (await e.DataView.GetWebLinkAsync()).ToString();
        else if (e.DataView.Contains(StandardDataFormats.Text)) value = await e.DataView.GetTextAsync();
        if (!string.IsNullOrWhiteSpace(value)) await ShowAddDialogAsync(value.Trim());
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not DownloadTask task) return;
        var menu = new MenuFlyout();
        AddMenuItem(menu, "View log", "\uE8A5", () => ViewModel.ShowLogCommand.Execute(task));
        if (task.CanOpenFile) AddMenuItem(menu, "Open file", "\uE8E5", () => ViewModel.OpenFileCommand.Execute(task));
        AddMenuItem(menu, "Open containing folder", "\uE8B7", () => ViewModel.OpenFolderCommand.Execute(task));
        menu.Items.Add(new MenuFlyoutSeparator());
        AddMenuItem(menu, "Remove", "\uE74D", () => ViewModel.RemoveCommand.Execute(task));
        menu.ShowAt(button);
    }

    private static void AddMenuItem(MenuFlyout menu, string text, string glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void DownloadsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.AddDownloadRequested -= AddDownloadRequested;
        ViewModel.LogRequested -= LogRequested;
        if (_observedXamlRoot is not null) _observedXamlRoot.Changed -= XamlRoot_Changed;
        _observedXamlRoot = null;
    }
}
