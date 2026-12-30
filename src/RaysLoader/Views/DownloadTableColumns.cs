using System.ComponentModel;
using Microsoft.UI.Xaml;

namespace RaysLoader.Views;

/// <summary>
/// Column widths shared by the downloads table header and every row, so the
/// compact layout can drop and narrow columns in one place. Every width includes
/// the 16 pixel gutter on its right, so a dropped column leaves no gap.
/// </summary>
public sealed class DownloadTableColumns : INotifyPropertyChanged
{
    public DownloadTableColumns() => Apply(compact: false);

    public event PropertyChangedEventHandler? PropertyChanged;

    public GridLength Thumbnail { get; private set; }
    public GridLength Status { get; private set; }

    /// <summary>Three 36 pixel row buttons and the gaps between them, the same in every layout.</summary>
    public GridLength Actions { get; } = new(116);

    /// <summary>Also hides the dropped thumbnail from screen readers.</summary>
    public Visibility ThumbnailVisibility { get; private set; }

    /// <summary>The narrowest the table gets before it scrolls sideways.</summary>
    public double MinimumTableWidth { get; private set; }

    /// <summary>The compact table drops the thumbnail and narrows the status.</summary>
    public void Apply(bool compact)
    {
        Thumbnail = new GridLength(compact ? 0 : 96);
        ThumbnailVisibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Status = new GridLength(compact ? 216 : 272);
        MinimumTableWidth = compact ? 520 : 720;
        // An empty name tells bindings that every property changed.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
