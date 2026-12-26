using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using RaysLoader.Services;
using RaysLoader.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace RaysLoader.Views;

public sealed partial class AddDownloadDialog : ContentDialog
{
    private const double PreferredContentWidth = 840;
    private const double MinimumContentWidth = 520;
    private const double PreferredScrollHeight = 620;
    private const double MinimumScrollHeight = 160;
    private const double PreferredPickerHeight = 420;
    // The window draws its content under the title bar, and a dialog is centred in the whole window.
    // The tall caption buttons are 48 pixels high, so the dialog keeps that band free at the top and,
    // because it is centred, at the bottom too.
    private const double CaptionClearance = 48;
    // The title, the dialog padding, the button row and the queue summary around what scrolls.
    private const double DialogChrome = 236;
    // An error above what scrolls, with the spacing of the layout.
    private const double ErrorReserve = 76;
    private const double OptionWidth = 200;
    private const int VisibleFormatOptions = 3;
    // Below this, four toggles in one row would cut off their labels.
    private const double SingleRowContentWidth = 680;
    private readonly IDownloadQueueService _queue;
    private readonly Dictionary<UIElement, BunkrSourceViewModel> _shownSources = [];
    private string _announcedSummary = string.Empty;
    private XamlRoot? _observedXamlRoot;

    public AddDownloadDialog(AddDownloadViewModel viewModel, IDownloadQueueService queue)
    {
        InitializeComponent();
        ViewModel = viewModel;
        _queue = queue;
        DataContext = viewModel;
        // The view model belongs to this dialog, so it does not keep it alive.
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    public AddDownloadViewModel ViewModel { get; }

    private void ContentPanel_Loaded(object sender, RoutedEventArgs e)
    {
        if (_observedXamlRoot != XamlRoot)
        {
            if (_observedXamlRoot is not null) _observedXamlRoot.Changed -= XamlRoot_Changed;
            _observedXamlRoot = XamlRoot;
            if (_observedXamlRoot is not null) _observedXamlRoot.Changed += XamlRoot_Changed;
        }
        UpdateResponsiveSize();
    }

    private void ContentPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_observedXamlRoot is not null) _observedXamlRoot.Changed -= XamlRoot_Changed;
        _observedXamlRoot = null;
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateResponsiveSize();

    private void UpdateResponsiveSize()
    {
        if (XamlRoot is null) return;
        var viewport = XamlRoot.Size;
        // Leaves room for the dialog's own padding and a margin to the window edge.
        ContentPanel.Width = Math.Clamp(viewport.Width - 140, MinimumContentWidth, PreferredContentWidth);
        Layout.Width = ContentPanel.Width;
        // What is left between the caption bands for the scrolling part, so the buttons stay on screen.
        var available = viewport.Height - 2 * CaptionClearance - DialogChrome;
        var error = string.IsNullOrEmpty(ViewModel.ErrorMessage) ? 0 : ErrorReserve;
        var scrollHeight = Math.Clamp(available - error, MinimumScrollHeight, PreferredScrollHeight);
        OptionsScrollViewer.MaxHeight = scrollHeight;
        // While choosing files, the album header replaces the dialog title.
        var pickerHeight = Math.Min(PreferredScrollHeight, scrollHeight + 40);
        PickerHost.MaxHeight = pickerHeight;
        // Keeps the dialog from changing its height with every filter. It always fits, also with an error above it.
        PickerHost.MinHeight = Math.Min(pickerHeight, Math.Clamp(available - ErrorReserve, MinimumScrollHeight, PreferredPickerHeight));
        FitOptions(ContentPanel.Width);
    }

    /// <summary>Keeps every format and output option inside a narrow dialog, which never scrolls sideways.</summary>
    private void FitOptions(double contentWidth)
    {
        var available = contentWidth - ContentPanel.Padding.Left - ContentPanel.Padding.Right;
        var optionWidth = Math.Min(OptionWidth, Math.Floor((available - FormatOptions.Spacing * (VisibleFormatOptions - 1)) / VisibleFormatOptions));
        foreach (var option in FormatOptions.Children.OfType<FrameworkElement>()) option.Width = optionWidth;

        var gridColumns = IncludeOptions.ColumnDefinitions.Count;
        var perRow = contentWidth < SingleRowContentWidth ? gridColumns / 2 : gridColumns;
        var span = gridColumns / perRow;
        IncludeOptions.RowSpacing = perRow < gridColumns ? IncludeOptions.ColumnSpacing : 0;
        var index = 0;
        foreach (var option in IncludeOptions.Children.OfType<FrameworkElement>())
        {
            Grid.SetRow(option, index / perRow);
            Grid.SetColumn(option, index % perRow * span);
            Grid.SetColumnSpan(option, span);
            index++;
        }
    }

    // The picker takes the place of the scrolling page, so its tiles are the only thing that scrolls.
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AddDownloadViewModel.QueueSummary) && ViewModel.QueueSummary is var summary && summary != _announcedSummary)
        {
            _announcedSummary = summary;
            FrameworkElementAutomationPeer.FromElement(QueueSummaryText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        // An error takes height above what scrolls, which then gives it back.
        if (e.PropertyName is nameof(AddDownloadViewModel.ErrorMessage))
        {
            UpdateResponsiveSize();
            return;
        }

        if (e.PropertyName is not nameof(AddDownloadViewModel.OpenAlbum)) return;
        PickerHost.Content = ViewModel.OpenAlbum is { Picker: { } files } album ? new BunkrPicker(album, files, ViewModel.CloseAlbumCommand) : null;
        if (PickerHost.Content is null) UrlBox.Focus(FocusState.Programmatic);
    }

    // Escape would close the dialog and lose what was selected.
    private void Dialog_PreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key is not Windows.System.VirtualKey.Escape || !ViewModel.IsChoosingFiles) return;
        e.Handled = true;
        ViewModel.CloseAlbumCommand.Execute(null);
    }

    // Only a row on screen shows the preview of its file.
    private void BunkrSources_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        var source = ViewModel.BunkrSources[args.Index];
        _shownSources[args.Element] = source;
        source.Show();
    }

    private void BunkrSources_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (_shownSources.Remove(args.Element, out var source)) source.Hide();
    }

    private void QuickDownload_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BunkrSourceViewModel album) return;
        if (!ViewModel.QuickDownload(album, _queue)) return;
        _ = SaveOutputPreferenceAsync();
        // The downloads list reads the album. Other links that are not added yet would be lost.
        if (!ViewModel.HasOtherWork) Hide();
    }

    private void ChooseFiles_Click(object sender, RoutedEventArgs e) => ViewModel.ChooseFilesCommand.Execute((sender as FrameworkElement)?.Tag as BunkrSourceViewModel);

    private void RemoveSource_Click(object sender, RoutedEventArgs e) => ViewModel.RemoveSourceCommand.Execute((sender as FrameworkElement)?.Tag as BunkrSourceViewModel);

    private async void RetryPreview_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.RetryPreviewsCommand.ExecuteAsync(null);
    }

    // Primary (accent, Enter) adds and starts; secondary only queues.
    private void PrimaryButton_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        => AddRequests(args, startQueue: true);

    private void SecondaryButton_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        => AddRequests(args, startQueue: false);

    // DefaultButton is None because in the picker, Enter belongs to the search box and the
    // tiles. Everywhere else it adds and starts, like the primary button.
    private void Dialog_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key is not Windows.System.VirtualKey.Enter || !ViewModel.CanQueue || ViewModel.IsChoosingFiles) return;
        if (e.OriginalSource is TextBox { AcceptsReturn: true } or ComboBox or Microsoft.UI.Xaml.Controls.Primitives.ButtonBase) return;
        e.Handled = true;
        if (TryAddRequests(startQueue: true)) Hide();
    }

    private void AddRequests(ContentDialogButtonClickEventArgs args, bool startQueue)
    {
        if (!TryAddRequests(startQueue)) args.Cancel = true;
    }

    private bool TryAddRequests(bool startQueue)
    {
        if (!ViewModel.TryAddToQueue(_queue, startQueue)) return false;
        _ = SaveOutputPreferenceAsync();
        return true;
    }

    // The downloads are already queued, so a failed preference save must not undo them.
    private async Task SaveOutputPreferenceAsync()
    {
        try
        {
            await ViewModel.SaveOutputPreferenceAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Couldn't save the output folder preference: {exception.Message}");
        }
    }

    private async void Paste_Click(object sender, RoutedEventArgs e)
    {
        var content = Clipboard.GetContent();
        if (content.Contains(StandardDataFormats.Text)) ViewModel.Urls = await content.GetTextAsync();
    }

    private async void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        InitializePicker(picker);
        if (await picker.PickSingleFolderAsync() is { } folder) ViewModel.OutputDirectory = folder.Path;
    }

    private async void BrowseCookies_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(".txt");
        InitializePicker(picker);
        if (await picker.PickSingleFileAsync() is { } file) ViewModel.CookiesFile = file.Path;
    }

    private async void OpenSourceWebsite_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(ViewModel.GetSourceWebsiteUri());
        }
        catch (FormatException exception)
        {
            ViewModel.ErrorMessage = exception.Message;
        }
    }

    private static void InitializePicker(object picker)
    {
        var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);
    }
}
