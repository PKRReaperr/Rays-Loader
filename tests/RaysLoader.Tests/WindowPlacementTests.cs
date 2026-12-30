using RaysLoader.Settings;

namespace RaysLoader.Tests;

public sealed class WindowPlacementTests
{
    [Fact]
    public void UnscaledDisplayKeepsTheSavedSizeAndPosition()
    {
        var workArea = new PixelRect(0, 0, 1920, 1032);

        var placement = WindowPlacement.Fit(1280, 760, 1.0, workArea, 251, 113);

        Assert.Equal(new PixelRect(251, 113, 1280, 760), placement);
    }

    [Fact]
    public void ScaledDisplayGetsMorePhysicalPixelsAndStaysInsideTheWorkArea()
    {
        // A 1920x1080 laptop at 150% has 1280 effective pixels of width.
        var workArea = new PixelRect(0, 0, 1920, 1008);

        var placement = WindowPlacement.Fit(1280, 760, 1.5, workArea);

        Assert.Equal(new PixelRect(0, 0, 1920, 1008), placement);
    }

    [Fact]
    public void WindowWithoutSavedPositionIsCentred()
    {
        var workArea = new PixelRect(100, 50, 2560, 1400);

        var placement = WindowPlacement.Fit(1280, 760, 1.25, workArea);

        Assert.Equal(1600, placement.Width);
        Assert.Equal(950, placement.Height);
        Assert.Equal(100 + ((2560 - 1600) / 2), placement.X);
        Assert.Equal(50 + ((1400 - 950) / 2), placement.Y);
    }

    [Fact]
    public void SavedPositionIsPulledBackOntoTheDisplay()
    {
        var workArea = new PixelRect(0, 0, 1920, 1032);

        var placement = WindowPlacement.Fit(1280, 760, 1.0, workArea, 1500, 900);

        Assert.Equal(1920 - 1280 + 8, placement.X);
        Assert.Equal(1032 - 760 + 8, placement.Y);
    }

    [Fact]
    public void SnappedWindowKeepsItsPositionJustOutsideTheWorkArea()
    {
        var workArea = new PixelRect(0, 0, 1920, 1032);

        var placement = WindowPlacement.Fit(960, 1032, 1.0, workArea, -7, 0);

        Assert.Equal(-7, placement.X);
        Assert.Equal(0, placement.Y);
    }

    [Fact]
    public void SavedSizeBelowTheMinimumIsRaisedToIt()
    {
        var workArea = new PixelRect(0, 0, 1920, 1032);

        var placement = WindowPlacement.Fit(400, 300, 1.0, workArea, 10, 10);

        Assert.Equal(WindowPlacement.MinimumWidth, placement.Width);
        Assert.Equal(WindowPlacement.MinimumHeight, placement.Height);
    }

    [Theory]
    [InlineData(1.0, 880, 560)]
    [InlineData(1.5, 1320, 840)]
    [InlineData(2.0, 1760, 1120)]
    public void MinimumSizeScalesWithTheDisplay(double scale, int width, int height)
    {
        var workArea = new PixelRect(0, 0, 3840, 2100);

        Assert.Equal((width, height), WindowPlacement.MinimumSize(scale, workArea));
    }

    [Fact]
    public void MinimumSizeNeverExceedsASmallDisplay()
    {
        // 1366x768 at 150% has only 911 effective pixels of width and 480 of height.
        var workArea = new PixelRect(0, 0, 1366, 720);

        Assert.Equal((1320, 720), WindowPlacement.MinimumSize(1.5, workArea));
        Assert.Equal(new PixelRect(0, 0, 1366, 720), WindowPlacement.Fit(1280, 760, 1.5, workArea));
    }

    [Theory]
    [InlineData(1920, 1.5, 1280)]
    [InlineData(1280, 1.0, 1280)]
    [InlineData(1601, 1.25, 1281)]
    public void CapturedSizeIsStoredInEffectivePixels(int pixels, double scale, int effective)
    {
        Assert.Equal(effective, WindowPlacement.ToEffective(pixels, scale));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void InvalidScaleIsTreatedAsUnscaled(double scale)
    {
        Assert.Equal(1280, WindowPlacement.ToPixels(1280, scale));
        Assert.Equal(1280, WindowPlacement.ToEffective(1280, scale));
    }
}
