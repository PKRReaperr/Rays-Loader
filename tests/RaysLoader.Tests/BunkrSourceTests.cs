using RaysLoader.Models;
using RaysLoader.Services;

namespace RaysLoader.Tests;

public sealed class BunkrSourceTests
{
    [Theory]
    [InlineData("https://bunkr.si/a/AbC123", BunkrSourceKind.Album, "AbC123", "https://bunkr.si/a/AbC123")]
    [InlineData("https://bunkr.cr/f/sampleSlug001", BunkrSourceKind.File, "sampleSlug001", "https://bunkr.cr/f/sampleSlug001")]
    [InlineData("https://bunkr.ws/v/sampleSlug001", BunkrSourceKind.File, "sampleSlug001", "https://bunkr.ws/v/sampleSlug001")]
    [InlineData("https://bunkr.ph/i/sampleSlug001", BunkrSourceKind.File, "sampleSlug001", "https://bunkr.ph/i/sampleSlug001")]
    [InlineData("https://bunkr.black/d/sampleSlug001", BunkrSourceKind.File, "sampleSlug001", "https://bunkr.black/d/sampleSlug001")]
    [InlineData("https://bunkrr.su/f/clip-one.mp4", BunkrSourceKind.File, "clip-one.mp4", "https://bunkrr.su/f/clip-one.mp4")]
    public void AcceptsEvidencedHostsAndPaths(string url, BunkrSourceKind kind, string id, string page)
    {
        var link = Classify(url);

        Assert.Equal(BunkrLinkStatus.Supported, link.Status);
        Assert.Equal(BunkrLinkProblem.None, link.Problem);
        Assert.Equal(kind, link.Source!.Kind);
        Assert.Equal(id, link.Source.Id);
        Assert.Equal(page, link.Source.Page.AbsoluteUri);
    }

    [Theory]
    [InlineData("HTTPS://BUNKR.SI/a/AbC123")]
    [InlineData("http://bunkr.si/a/AbC123")]
    [InlineData("https://bunkr.si:443/a/AbC123")]
    [InlineData("https://bunkr.si./a/AbC123")]
    [InlineData("https://bunkr.si/a/AbC123/")]
    [InlineData("https://bunkr.si/a/AbC123?advanced=1#top")]
    [InlineData(@"https://bunkr.si/a/AbC123?from=/x/../y\z")]
    [InlineData(@"https://bunkr.si/a/AbC123#/x/%2e%2e/y\z")]
    public void NormalizesEquivalentAlbumLinks(string url) =>
        Assert.Equal(Classify("https://bunkr.si/a/AbC123").Source, Classify(url).Source);

    [Fact]
    public void KeepsCaseSensitiveIdsApart() =>
        Assert.NotEqual(Classify("https://bunkr.si/a/abc").Source, Classify("https://bunkr.si/a/ABC").Source);

    [Fact]
    public void KeepsAnEscapedFileNameInThePage()
    {
        var source = Classify("https://bunkr.si/v/My%20clip-01.mp4").Source!;

        Assert.Equal("My clip-01.mp4", source.Id);
        Assert.Equal("https://bunkr.si/v/My%20clip-01.mp4", source.Page.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://example.test/a/AbC123")]
    [InlineData("https://notbunkr.si/a/AbC123")]
    [InlineData("https://bunkr-si.example/a/AbC123")]
    [InlineData("https://xbunkr.com/a/AbC123")]
    [InlineData("https://example.test/https://bunkr.si/a/AbC123")]
    [InlineData("https://bunkr.si@example.test/a/AbC123")]
    [InlineData("ftp://bunkr.si/a/AbC123")]
    public void LeavesUnrelatedLinksToTheOrdinaryPath(string url)
    {
        var link = Classify(url);

        Assert.Equal(BunkrLinkStatus.Unrelated, link.Status);
        Assert.Null(link.Source);
    }

    public static TheoryData<string, BunkrLinkProblem> InvalidLinks => new()
    {
        { "https://bunkr.si.example.test/a/AbC123", BunkrLinkProblem.Host },
        { "https://www.bunkr.si/a/AbC123", BunkrLinkProblem.Host },
        { "https://cdn123.bunkr.ru/sample.mp4", BunkrLinkProblem.Host },
        { "https://bunkr.example/a/AbC123", BunkrLinkProblem.Host },
        { "https://bunkr.org/a/AbC123", BunkrLinkProblem.Host },
        { "https://bunkrrr.si/a/AbC123", BunkrLinkProblem.Host },
        { "https://user@bunkr.si/a/AbC123", BunkrLinkProblem.Credentials },
        { "https://user:word@bunkr.si/a/AbC123", BunkrLinkProblem.Credentials },
        { "https://bunkr.si:8443/a/AbC123", BunkrLinkProblem.Port },
        { "http://bunkr.si:443/a/AbC123", BunkrLinkProblem.Port },
        { "https://bunkr.si/", BunkrLinkProblem.Path },
        { "https://bunkr.si/a", BunkrLinkProblem.Path },
        { "https://bunkr.si/a/", BunkrLinkProblem.Path },
        { "https://bunkr.si/A/AbC123", BunkrLinkProblem.Path },
        { "https://bunkr.si/x/AbC123", BunkrLinkProblem.Path },
        { "https://bunkr.si//a/AbC123", BunkrLinkProblem.Path },
        { "https://bunkr.si/a/AbC123/extra", BunkrLinkProblem.Path },
        { "https://bunkr.si/a/AbC123//", BunkrLinkProblem.Path },
        { "https://bunkr.si/a/AbC%20123", BunkrLinkProblem.Path },
        { "https://bunkr.si/a/clip.mp4", BunkrLinkProblem.Path },
        { "https://bunkr.si/f/one%2Ftwo", BunkrLinkProblem.Path },
        { "https://bunkr.si/f/one%5Ctwo", BunkrLinkProblem.Path },
        { "https://bunkr.si/f/one%00two", BunkrLinkProblem.Path },
        { "https://bunkr.si/f/one%0Atwo", BunkrLinkProblem.Path },
        { "https://bunkr.si/f/one%252Ftwo", BunkrLinkProblem.Path },
        { "https://bunkr.si/f/%zz", BunkrLinkProblem.Path },
        { "https://bunkr.si/f/...", BunkrLinkProblem.Path },
        // Uri rewrites all of these to a supported path, so only the original text shows what is wrong.
        { "https://bunkr.si/extra/../a/abc", BunkrLinkProblem.Path },
        { "https://bunkr.si/extra/%2e%2e/a/abc", BunkrLinkProblem.Path },
        { "https://bunkr.si/extra/.%2E/a/abc", BunkrLinkProblem.Path },
        { "https://bunkr.si/./a/abc", BunkrLinkProblem.Path },
        { "https://bunkr.si/a/%2e/abc", BunkrLinkProblem.Path },
        { "https://bunkr.si/a/abc/.", BunkrLinkProblem.Path },
        { "https://bunkr.si/a/abc/extra/..?x=1", BunkrLinkProblem.Path },
        { @"https://bunkr.si/a\abc", BunkrLinkProblem.Path },
        { @"https://bunkr.si/extra\..\a/abc", BunkrLinkProblem.Path },
        { @"https://bunkr.si/f/abc\", BunkrLinkProblem.Path },
        { "https://bunkr.si/f/" + new string('a', 256), BunkrLinkProblem.Path },
    };

    [Theory]
    [MemberData(nameof(InvalidLinks))]
    public void RejectsInvalidProviderLinks(string url, BunkrLinkProblem problem)
    {
        var link = Classify(url);

        Assert.Equal(BunkrLinkStatus.Invalid, link.Status);
        Assert.Equal(problem, link.Problem);
        Assert.Null(link.Source);
    }

    [Fact]
    public void RejectsARelativeLinkAsUnrelated() =>
        Assert.Equal(BunkrLinkStatus.Unrelated, BunkrSource.Classify(new Uri("/a/AbC123", UriKind.Relative)).Status);

    [Fact]
    public void DescribesASourceWithoutItsLink() =>
        Assert.Equal("Bunkr album", Classify("https://bunkr.si/a/AbC123").Source!.ToString());

    [Fact]
    public void UrlParsingIsUnchangedForBunkrAndOrdinaryLinks()
    {
        var input = "https://bunkr.si/a/AbC123?x=1\nhttps://example.test/Watch?v=1\nhttps://bunkr.si:8443/nope\nnot a url";

        var result = UrlInputParser.Classify(input);

        Assert.Equal(
            ["https://bunkr.si/a/AbC123?x=1", "https://example.test/Watch?v=1", "https://bunkr.si:8443/nope"],
            result.Valid.Select(uri => uri.AbsoluteUri));
        Assert.Equal(1, result.InvalidCount);
    }

    private static BunkrLink Classify(string url) => BunkrSource.Classify(new Uri(url));
}
