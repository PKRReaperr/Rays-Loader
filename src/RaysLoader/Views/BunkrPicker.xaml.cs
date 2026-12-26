using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using RaysLoader.ViewModels;
using Windows.Foundation;
using Windows.System;

namespace RaysLoader.Views;

/// <summary>Chooses files of one album. The view model holds the selection, so a tile that is not on screen keeps its state.</summary>
public sealed partial class BunkrPicker : UserControl
{
    private const double MinimumTileWidth = 180;
    private const int MaximumColumns = 4;
    private const double ColumnSlack = 1;
    // Of a cell, with the margin around its tile. The least one still has a usable picture above the name and the size.
    private const double MinimumTileHeight = 120;
    private const double PreferredTileHeight = 188;
    // Five control rows, their gaps and a complete row of tiles, even in a short dialog.
    private const double MinimumPickerHeight = 384;
    // Keeps the controls clear of the scroll bar of the picker, which lies over the content.
    private const double ScrollBarReserve = 12;

    // The tiles that are on screen. Only they may load a preview.
    private readonly Dictionary<SelectorItem, BunkrItemViewModel> _shown = [];

    public BunkrPicker(BunkrSourceViewModel album, BunkrPickerViewModel files, ICommand back)
    {
        Album = album;
        Files = files;
        BackCommand = back;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public BunkrSourceViewModel Album { get; }
    public BunkrPickerViewModel Files { get; }
    public ICommand BackCommand { get; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Files.PropertyChanged += Files_PropertyChanged;
        ShowItems();
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Files.PropertyChanged -= Files_PropertyChanged;
        ReleasePreviews();
    }

    private void Files_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BunkrPickerViewModel.VisibleItems)) ShowItems();
        else if (e.PropertyName is nameof(BunkrPickerViewModel.SelectionSummary))
            FrameworkElementAutomationPeer.FromElement(SelectionSummaryText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    // Not a binding, so that the previews of the old tiles always end before the new tiles appear.
    private void ShowItems()
    {
        ReleasePreviews();
        Tiles.ItemsSource = Files.VisibleItems;
    }

    private void ReleasePreviews()
    {
        var items = _shown.Values.ToArray();
        _shown.Clear();
        foreach (var item in items) item.ReleasePreview();
    }

    private void Tiles_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        // The container is reused for another tile, whether or not it was announced as recycled.
        if (_shown.Remove(args.ItemContainer, out var previous) && !_shown.ContainsValue(previous) && !ReferenceEquals(previous, args.InRecycleQueue ? null : args.Item))
            previous.ReleasePreview();
        if (args.InRecycleQueue || args.Item is not BunkrItemViewModel item) return;

        _shown[args.ItemContainer] = item;
        args.ItemContainer.IsEnabled = item.CanSelect;
        args.ItemContainer.SetBinding(AutomationProperties.NameProperty, new Binding { Source = item, Path = new PropertyPath(nameof(item.AccessibleName)), Mode = BindingMode.OneWay });
        _ = item.LoadPreviewAsync();
    }

    // Only the grid measures its children. Give it a finite height so the inner GridView
    // remains virtualized even while the outer ScrollViewer offers unlimited space.
    private void PickerScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var height = Math.Max(MinimumPickerHeight, Math.Floor(e.NewSize.Height));
        var right = e.NewSize.Height < MinimumPickerHeight ? ScrollBarReserve : 0;
        if (PickerRoot.Height != height) PickerRoot.Height = height;
        if (PickerRoot.Margin.Right != right) PickerRoot.Margin = new Thickness(0, 0, right, 0);
    }

    private void Tiles_SizeChanged(object sender, SizeChangedEventArgs e) => FitTiles();
    private void Tiles_Loaded(object sender, RoutedEventArgs e) => FitTiles();
    private void TilesArea_OfferedHeightChanged(object? sender, EventArgs e) => FitTiles();

    /// <summary>Four columns at the full width of the dialog, and fewer when it is narrow. In a low window, tiles that are low enough to show one whole row.</summary>
    /// <remarks>
    /// The scroll bar lies over the content, so the viewport is as wide as the control, and the padding keeps the tiles clear of the bar.
    /// Layout rounds every tile to whole pixels, up to half a DIP wider. Without room for that, the last column wraps.
    /// The height comes from what the layout offers and not from the height of the control, which with few files is the height of the tiles themselves.
    /// </remarks>
    private void FitTiles()
    {
        if (Tiles.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        var height = TilesArea.OfferedHeight - Tiles.Padding.Top - Tiles.Padding.Bottom;
        panel.ItemHeight = Math.Clamp(Math.Floor(height), MinimumTileHeight, PreferredTileHeight);

        var width = Tiles.ActualWidth - Tiles.Padding.Left - Tiles.Padding.Right;
        if (width <= 0) return;
        var columns = Math.Clamp((int)(width / MinimumTileWidth), 1, MaximumColumns);
        panel.MaximumRowsOrColumns = columns;
        panel.ItemWidth = Math.Floor(width / columns - ColumnSlack);
    }

    private void Tiles_ItemClick(object sender, ItemClickEventArgs e) => Toggle(e.ClickedItem as BunkrItemViewModel);

    // Handled here, so that both keys toggle once and Enter never reaches the dialog, which would add the batch.
    private void Tiles_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Space or VirtualKey.Enter) || e.OriginalSource is not SelectorItem container || !_shown.TryGetValue(container, out var item)) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) Toggle(item);
    }

    private static void Toggle(BunkrItemViewModel? item)
    {
        if (item is not null) item.IsSelected = !item.IsSelected;
    }

    private void SortDirection_Click(object sender, RoutedEventArgs e) => Files.IsDescending = !Files.IsDescending;
    private void AllKinds_Click(object sender, RoutedEventArgs e) => Files.Kinds.Reset();
}

/// <summary>A grid that tells how much height its parent offers, whatever its content then takes.</summary>
public sealed partial class OfferedHeightGrid : Grid
{
    /// <summary>Raised before the content is measured, so that the content can still adapt in the same layout pass.</summary>
    public event EventHandler? OfferedHeightChanged;

    /// <summary>Infinite until the first layout, and where the parent sets no limit.</summary>
    public double OfferedHeight { get; private set; } = double.PositiveInfinity;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (availableSize.Height != OfferedHeight)
        {
            OfferedHeight = availableSize.Height;
            OfferedHeightChanged?.Invoke(this, EventArgs.Empty);
        }

        return base.MeasureOverride(availableSize);
    }
}

/// <summary>Shows a fixed capital label of the view models, such as "SELECT ALL 12", in sentence case.</summary>
public sealed class SentenceCaseConverter : IValueConverter
{
    /// <summary>Only text that starts with this changes, so that names and values from a listing stay as they are.</summary>
    public string Prefix { get; set; } = string.Empty;

    // The labels are English, whatever the language of Windows is.
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var text = value?.ToString() ?? string.Empty;
        return text.Length == 0 || !text.StartsWith(Prefix, StringComparison.Ordinal)
            ? text
            : text[..1].ToUpper(CultureInfo.InvariantCulture) + text[1..].ToLower(CultureInfo.InvariantCulture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
