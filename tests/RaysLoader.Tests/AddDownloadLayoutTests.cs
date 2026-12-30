using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

/// <summary>What fits in the Bunkr picker. The heights of the controls are an estimate that only the view can confirm.</summary>
public sealed class AddDownloadLayoutTests
{
    // The picker at its full width, without the padding beside the scroll bar.
    private const double TileSpace = 828;
    private const double Controls = 228;

    [Theory]
    [InlineData(1400, 4, 3)]
    // A maximized window on a 1080p display.
    [InlineData(1032, 4, 3)]
    [InlineData(880, 4, 3)]
    // The default window.
    [InlineData(760, 4, 2)]
    // The smallest window. The picker then scrolls as a whole.
    [InlineData(560, 4, 1)]
    public void AsManyWholeRowsAsTheWindowAllows(double window, int columns, int rows)
    {
        var picker = AddDownloadLayout.PickerHeight(window, hasError: false);
        var offered = Math.Max(AddDownloadLayout.MinimumPickerHeight, picker) - Controls;

        var tiles = AddDownloadLayout.FitTiles(TileSpace, offered);

        Assert.Equal((columns, rows), (tiles.Columns, tiles.Rows));
        Assert.True(tiles.Rows * tiles.Height <= offered);
        Assert.True(tiles.Columns * tiles.Width <= TileSpace);
        Assert.InRange(tiles.Height, 108, 188);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void RoundingToWholePixelsCutsNothingOff(double scale)
    {
        for (var height = 328.0; height < 600; height++)
        {
            var tiles = AddDownloadLayout.FitTiles(TileSpace, height);
            Assert.True(Math.Round(tiles.Height * scale, MidpointRounding.AwayFromZero) / scale * tiles.Rows <= height);
            Assert.True(Math.Round(tiles.Width * scale, MidpointRounding.AwayFromZero) / scale * tiles.Columns <= TileSpace);
        }
    }

    [Theory]
    [InlineData(0, 120)]
    [InlineData(156, 156)]
    [InlineData(200, 188)]
    [InlineData(double.PositiveInfinity, 188)]
    public void TilesStayUsableWhateverTheLayoutOffers(double offered, double height) =>
        Assert.Equal(height, AddDownloadLayout.FitTiles(TileSpace, offered).Height);

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(300, 1)]
    [InlineData(500, 2)]
    [InlineData(728, 4)]
    public void ANarrowPickerHasFewerColumns(double width, int columns) =>
        Assert.Equal(columns, AddDownloadLayout.FitTiles(width, 500).Columns);

    [Fact]
    public void TheDialogStaysBetweenTheCaptionBands()
    {
        // Its padding, buttons and queue summary, without the title line that is empty while choosing files.
        const double around = 2 * 48 + 236 - 28;
        for (var window = 560.0; window <= 2000; window += 10)
        {
            var picker = AddDownloadLayout.PickerHeight(window, hasError: false);
            Assert.True(picker + around <= window);
            Assert.True(AddDownloadLayout.OptionsHeight(window, hasError: false) + 2 * 48 + 236 <= window);
            var withError = AddDownloadLayout.PickerHeight(window, hasError: true);
            Assert.True(withError <= picker && withError >= AddDownloadLayout.MinimumContentHeight);
            if (withError > AddDownloadLayout.MinimumContentHeight) Assert.True(withError + around + 76 <= window);
        }
        Assert.Equal(AddDownloadLayout.MaximumPickerHeight, AddDownloadLayout.PickerHeight(2000, hasError: false));
    }
}
