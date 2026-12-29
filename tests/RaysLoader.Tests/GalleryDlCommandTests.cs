using System.Text.Json.Nodes;
using RaysLoader.Services;
using Xunit;

namespace RaysLoader.Tests;

public sealed class GalleryDlCommandTests : IDisposable
{
    private const string Option = "extractor.module-sources=";

    // With characters that the JSON or a command line has to escape.
    private readonly string _app = Path.Combine(Path.GetTempPath(), "RaysLoaderTests", Guid.NewGuid().ToString("N"), "Ray's App é");

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_app)!, recursive: true);

    public GalleryDlCommandTests() => Directory.CreateDirectory(Path.Combine(_app, "GalleryDl"));

    [Fact]
    public void NamesOnlyTheModuleInTheAppFolderAndKeepsTheOtherExtractors()
    {
        AddModule();

        var arguments = GalleryDlCommand.ExtractorArguments(isEnabled: true, _app);

        Assert.Equal(2, arguments.Count);
        Assert.Equal("-o", arguments[0]);
        Assert.StartsWith(Option, arguments[1], StringComparison.Ordinal);
        var sources = JsonNode.Parse(arguments[1][Option.Length..])!.AsArray();
        Assert.Equal(2, sources.Count);
        Assert.Equal(["from", "import"], sources[0]!.AsObject().Select(property => property.Key));
        Assert.Equal(Path.Combine(_app, "GalleryDl"), (string?)sources[0]!["from"]);
        Assert.Equal("raysbunkr", (string?)Assert.Single(sources[0]!["import"]!.AsArray()));
        Assert.Null(sources[1]);
    }

    [Fact]
    public void AddsNothingWithoutTheFileOrInAnotherEdition()
    {
        Assert.Empty(GalleryDlCommand.ExtractorArguments(isEnabled: true, _app));
        AddModule();
        Assert.Empty(GalleryDlCommand.ExtractorArguments(isEnabled: false, _app));
    }

    [Fact]
    public void OnlyNightlyUsesTheModuleThatIsShippedWithIt()
    {
        var arguments = GalleryDlCommand.Create("gallery-dl.exe", proxy: null, 100, ["https://bunkr.si/a/FakeAlbum"]).Arguments;

#if RAYSLOADER_NIGHTLY
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "GalleryDl", "raysbunkr.py")));
        Assert.Single(arguments, argument => argument.StartsWith(Option, StringComparison.Ordinal));
#else
        Assert.DoesNotContain(arguments, argument => argument.StartsWith(Option, StringComparison.Ordinal));
#endif
        Assert.Equal("https://bunkr.si/a/FakeAlbum", arguments[^1]);
    }

#if RAYSLOADER_NIGHTLY
    /// <summary>A later gallery-dl can bring another address, which must then win.</summary>
    [Fact]
    public void TheModuleReplacesOnlyTheOldSigningAddress()
    {
        var module = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "GalleryDl", "raysbunkr.py"));

        Assert.Contains("_REFUSED = \"https://glb-apisign.cdn.cr\"", module, StringComparison.Ordinal);
        Assert.Contains("_CURRENT = \"https://sign-1sze5u7f.cdn.cr\"", module, StringComparison.Ordinal);
        Assert.Contains("return _CURRENT if root == _REFUSED else root", module, StringComparison.Ordinal);
        Assert.Contains("class BunkrAlbumExtractor(bunkr.BunkrAlbumExtractor):", module, StringComparison.Ordinal);
        Assert.Contains("class BunkrMediaExtractor(bunkr.BunkrMediaExtractor):", module, StringComparison.Ordinal);
    }
#endif

    private void AddModule() => File.WriteAllText(Path.Combine(_app, "GalleryDl", "raysbunkr.py"), string.Empty);
}
