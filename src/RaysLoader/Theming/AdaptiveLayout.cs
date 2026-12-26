using Microsoft.UI.Xaml;

namespace RaysLoader.Theming;

/// <summary>
/// The single breakpoint between the wide and compact layouts. Widths are in
/// effective pixels, so a scaled display reaches the compact layout sooner.
/// </summary>
public static class AdaptiveLayout
{
    /// <summary>The narrowest window that fits the full rail and the table with thumbnails.</summary>
    public const double WideMinimumWidth = 1180;

    public static bool IsCompact(double windowWidth) => windowWidth < WideMinimumWidth;

    public static bool IsCompact(XamlRoot? root) => root is not null && IsCompact(root.Size.Width);
}
