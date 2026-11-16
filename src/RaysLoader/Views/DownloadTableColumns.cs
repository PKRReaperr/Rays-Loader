using System.ComponentModel;
using Microsoft.UI.Xaml;

namespace RaysLoader.Views;

/// <summary>
/// Column widths shared by the downloads table header and every row, so the
/// compact layout can drop and narrow columns in one place.
/// </summary>
public sealed class DownloadTableColumns : INotifyPropertyChanged
{
    public DownloadTableColumns() => Apply(compact: false);

    public event PropertyChangedEventHandler? PropertyChanged;

    public GridLength Thumbnail { get; private set; }
    public GridLength Status { get; private set; }
    public GridLength Progress { get; private set; }
    public GridLength Format { get; private set; }

    /// <summary>The narrowest the table gets before it scrolls sideways.</summary>
    public double MinimumTableWidth { get; private set; }

    /// <summary>The compact table drops the thumbnail and format columns.</summary>
    public void Apply(bool compact)
    {
        Thumbnail = new GridLength(compact ? 0 : 64);
        Status = new GridLength(compact ? 108 : 124);
        Progress = new GridLength(compact ? 130 : 230);
        Format = new GridLength(compact ? 0 : 96);
        MinimumTableWidth = compact ? 620 : 880;
        // An empty name tells bindings that every property changed.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
