namespace RaysLoader.Settings;

/// <summary>A rectangle in physical screen pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

/// <summary>
/// Converts the saved window size, which is stored in effective pixels (the units
/// the layout uses), into physical pixels for the display the window opens on.
/// Windows sizes windows in physical pixels, so a size that is not scaled gives a
/// window too small for its content on a display set to 125% or more.
/// </summary>
public static class WindowPlacement
{
    /// <summary>The smallest effective width the layout is designed for.</summary>
    public const int MinimumWidth = 880;

    /// <summary>The smallest effective height the layout is designed for.</summary>
    public const int MinimumHeight = 560;

    public static int ToPixels(int effective, double scale) => (int)Math.Round(effective * Sanitize(scale));

    public static int ToEffective(int pixels, double scale) => (int)Math.Round(pixels / Sanitize(scale));

    /// <summary>
    /// The minimum window size in physical pixels. A display smaller than the
    /// designed minimum gets its whole work area as the minimum instead.
    /// </summary>
    public static (int Width, int Height) MinimumSize(double scale, PixelRect workArea) =>
    (
        Math.Min(ToPixels(MinimumWidth, scale), workArea.Width),
        Math.Min(ToPixels(MinimumHeight, scale), workArea.Height)
    );

    /// <summary>
    /// Returns the physical rectangle for a window of the given effective size. The
    /// window never exceeds the work area. It keeps the saved position when one is
    /// given, moved only as far as needed to stay on the display, and is centred
    /// otherwise.
    /// </summary>
    public static PixelRect Fit(int effectiveWidth, int effectiveHeight, double scale, PixelRect workArea, int? x = null, int? y = null)
    {
        var (minimumWidth, minimumHeight) = MinimumSize(scale, workArea);
        var width = Math.Clamp(ToPixels(effectiveWidth, scale), minimumWidth, Math.Max(minimumWidth, workArea.Width));
        var height = Math.Clamp(ToPixels(effectiveHeight, scale), minimumHeight, Math.Max(minimumHeight, workArea.Height));
        if (x is null || y is null)
        {
            return new PixelRect(
                workArea.X + ((workArea.Width - width) / 2),
                workArea.Y + ((workArea.Height - height) / 2),
                width,
                height);
        }

        // A window snapped to a screen edge sits a few pixels outside the work area
        // because of its invisible resize border; leave that position alone.
        var slack = ToPixels(8, scale);
        return new PixelRect(
            Math.Clamp(x.Value, workArea.X - slack, Math.Max(workArea.X - slack, workArea.X + workArea.Width - width + slack)),
            Math.Clamp(y.Value, workArea.Y, Math.Max(workArea.Y, workArea.Y + workArea.Height - height + slack)),
            width,
            height);
    }

    private static double Sanitize(double scale) => double.IsFinite(scale) && scale > 0 ? scale : 1;
}
