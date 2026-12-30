namespace RaysLoader.ViewModels;

/// <summary>The size of the tiles in the Bunkr picker, each with the margin around it.</summary>
public readonly record struct TileFit(int Columns, int Rows, double Width, double Height);

/// <summary>
/// How the Add download dialog and its Bunkr picker share the height of the window. All sizes are in
/// effective pixels. This is apart from the views so that it can be tested without a window.
/// </summary>
public static class AddDownloadLayout
{
    // The window draws its content under the title bar, and a dialog is centred in the whole window.
    // The tall caption buttons are 48 pixels high, so the dialog keeps that band free at the top and,
    // because it is centred, at the bottom too.
    private const double CaptionClearance = 48;
    // The title, the dialog padding, the button row and the queue summary around what scrolls.
    private const double DialogChrome = 236;
    // The picker has its own heading, so the line of the dialog title is empty then. Its margin stays.
    private const double DialogTitleLine = 28;
    // An error above what scrolls, with the spacing of the layout.
    private const double ErrorReserve = 76;

    /// <summary>The least that scrolls, however low the window is.</summary>
    public const double MinimumContentHeight = 160;
    private const double PreferredOptionsHeight = 620;

    // Five rows of controls and the gaps between them. FitTiles goes by the height that is really left.
    private const double PickerControlsHeight = 228;

    /// <summary>Below this the picker scrolls as a whole, so that its tiles keep a complete row.</summary>
    public const double MinimumPickerHeight = 384;

    private const int MaximumColumns = 4;
    private const int MaximumRows = 3;
    private const double MinimumTileWidth = 180;
    // The least one still has a usable picture above the name and the size.
    private const double MinimumTileHeight = 120;
    // For more than one row, where a lower picture is worth it.
    private const double MinimumStackedTileHeight = 108;
    private const double PreferredTileHeight = 188;
    // Layout rounds every tile to whole pixels, up to half a unit larger. Without room for that,
    // the last column wraps and the last row is cut off.
    private const double RoundingSlack = 1;

    /// <summary>More would only show a part of a fourth row.</summary>
    public const double MaximumPickerHeight = PickerControlsHeight + MaximumRows * (PreferredTileHeight + RoundingSlack);

    /// <summary>The most that the scrolling options can take, so that the buttons of the dialog stay on screen.</summary>
    public static double OptionsHeight(double windowHeight, bool hasError) =>
        Math.Clamp(Available(windowHeight, hasError), MinimumContentHeight, PreferredOptionsHeight);

    /// <summary>The height of the picker. It does not depend on the files, so the dialog keeps its size while they are filtered.</summary>
    public static double PickerHeight(double windowHeight, bool hasError) =>
        Math.Clamp(Math.Floor(Available(windowHeight, hasError) + DialogTitleLine), MinimumContentHeight, MaximumPickerHeight);

    /// <summary>
    /// Four columns of three complete rows where there is room for them, and otherwise as many as fit.
    /// </summary>
    /// <param name="width">What the tiles can use, without padding.</param>
    /// <param name="height">What the layout offers for the tiles, which can be infinite before the first layout.</param>
    public static TileFit FitTiles(double width, double height)
    {
        var columns = (int)Math.Clamp(width / MinimumTileWidth, 1, MaximumColumns);
        var rows = (int)Math.Clamp(height / (MinimumStackedTileHeight + RoundingSlack), 1, MaximumRows);
        var tileHeight = rows == 1
            ? Math.Clamp(Math.Floor(height), MinimumTileHeight, PreferredTileHeight)
            : Math.Min(Math.Floor(height / rows - RoundingSlack), PreferredTileHeight);
        return new TileFit(columns, rows, Math.Max(0, Math.Floor(width / columns - RoundingSlack)), tileHeight);
    }

    private static double Available(double windowHeight, bool hasError) =>
        windowHeight - 2 * CaptionClearance - DialogChrome - (hasError ? ErrorReserve : 0);
}
