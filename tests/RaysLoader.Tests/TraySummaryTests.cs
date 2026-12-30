using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.Tests;

public sealed class TraySummaryTests
{
    [Theory]
    [InlineData("", "No downloads")]
    [InlineData("Q", "0 of 1 download complete (0%)")]
    [InlineData("C", "1 of 1 download complete (100%)")]
    // A cancelled download is not expected any more, and a failed one still is.
    [InlineData("CCCQDDXX", "3 of 6 downloads complete (50%)")]
    [InlineData("CCF", "2 of 3 downloads complete (66%)")]
    [InlineData("XX", "No downloads")]
    // An album is not a file, and one that failed is not being read.
    [InlineData("a", "Reading 1 Bunkr album")]
    [InlineData("aqCD", "1 of 2 downloads complete (50%)\nReading 2 Bunkr albums")]
    [InlineData("fxC", "1 of 1 download complete (100%)")]
    public void SaysHowManyFilesAreFinished(string states, string expected) =>
        Assert.Equal($"App\n{expected}", TraySummary.Create("App", states.Select(Download)));

    [Fact]
    public void AlmostFinishedIsNotShownAsFinished()
    {
        var downloads = Enumerable.Repeat('C', 999).Append('D').Select(Download);
        Assert.Contains("999 of 1000 downloads complete (99%)", TraySummary.Create("App", downloads));
    }

    [Fact]
    public void FitsIntoWhatWindowsShows()
    {
        var downloads = Enumerable.Repeat('C', 12345).Concat("aaaaaaaaaaaa").Select(Download).ToArray();
        var text = TraySummary.Create("Ray's Loader TEST", downloads);
        Assert.True(text.Length <= TraySummary.MaximumLength);
        Assert.EndsWith("Reading 12 Bunkr albums", text);
        Assert.Equal(TraySummary.MaximumLength, TraySummary.Create(new string('x', 500), downloads).Length);
    }

    private static DownloadTask Download(char state) => new(char.IsLower(state)
        ? DownloadRequest.ForBunkrAlbum(BunkrFixtures.Album.Page, @"C:\Media")
        : new DownloadRequest { Url = "https://example.test/video", OutputDirectory = @"C:\Media" })
    {
        State = char.ToUpperInvariant(state) switch
        {
            'Q' => DownloadState.Queued,
            'A' => DownloadState.Analyzing,
            'D' => DownloadState.Downloading,
            'C' => DownloadState.Completed,
            'F' => DownloadState.Failed,
            _ => DownloadState.Cancelled,
        },
    };
}
