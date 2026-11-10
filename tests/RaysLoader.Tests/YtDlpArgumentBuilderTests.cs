using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

public sealed class YtDlpArgumentBuilderTests
{
    private readonly YtDlpArgumentBuilder _builder = new();

    [Fact]
    public void BuildsStructuredVideoArgumentsWithPathsContainingSpaces()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/watch?v=one&list=two",
            OutputDirectory = @"C:\Media Files\Ray's Loader",
            VideoQuality = "1080p",
            Container = "mkv",
            WriteSubtitles = true,
            EmbedMetadata = true,
        };

        var arguments = _builder.BuildDownloadArguments(request, new AppSettings(), @"C:\Program Files\RaysLoader\tools");

        Assert.Contains(@"C:\Media Files\Ray's Loader", arguments);
        Assert.Contains("--no-quiet", arguments);
        Assert.DoesNotContain("--progress-template", arguments);
        Assert.Contains("bestvideo[height<=1080]+bestaudio/best", arguments);
        Assert.Equal("mkv", arguments[arguments.IndexOf("--merge-output-format") + 1]);
        Assert.Contains("--write-subs", arguments);
        Assert.Contains("--embed-metadata", arguments);
        Assert.Equal(request.Url, arguments[^1]);
    }

    [Fact]
    public void BuildsTrimAndExactBoundaryArguments()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/long",
            OutputDirectory = "C:\\Media",
            Trim = new TrimRange(true, 3723.25, 3731.25, true, ClipDownloadMethod.PartialDownload),
        };

        var arguments = _builder.BuildDownloadArguments(request, new AppSettings(), "C:\\Tools");

        Assert.Equal("*3723.25-3731.25", arguments[arguments.IndexOf("--download-sections") + 1]);
        Assert.Contains("--force-keyframes-at-cuts", arguments);
        Assert.Contains("[3723.25-3731.25]", arguments[arguments.IndexOf("-o") + 1]);
        Assert.Equal("bestvideo+bestaudio/best", arguments[arguments.IndexOf("-f") + 1]);
    }

    [Fact]
    public void TrimPrefersCombinedMediaAtTheSelectedQuality()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/long",
            OutputDirectory = "C:\\Media",
            VideoQuality = "1080p",
            Trim = new TrimRange(true, 10, 18, false, ClipDownloadMethod.FastPartialDownload),
        };

        var arguments = _builder.BuildDownloadArguments(request, new AppSettings(), "C:\\Tools");

        Assert.Equal("best[height<=1080]/bestvideo[height<=1080]+bestaudio/best", arguments[arguments.IndexOf("-f") + 1]);
    }

    [Fact]
    public void TrimRespectsSelectedQualityByDefault()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/long",
            OutputDirectory = "C:\\Media",
            VideoQuality = "2160p",
            Trim = new TrimRange(true, 10, 18, false),
        };

        var arguments = _builder.BuildDownloadArguments(request, new AppSettings(), "C:\\Tools");

        Assert.Equal("bestvideo[height<=2160]+bestaudio/best", arguments[arguments.IndexOf("-f") + 1]);
        Assert.DoesNotContain("--download-sections", arguments);
        Assert.DoesNotContain("--postprocessor-args", arguments);
    }

    [Fact]
    public void DownloadThenTrimTargetsTheAudioExtractorForAudioOnlyMode()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/long",
            OutputDirectory = "C:\\Media",
            Mode = DownloadMode.AudioOnly,
            Trim = new TrimRange(true, 20, 25),
        };

        var arguments = _builder.BuildDownloadArguments(request, new AppSettings(), "C:\\Tools");

        Assert.DoesNotContain("--postprocessor-args", arguments);
        Assert.DoesNotContain("--download-sections", arguments);
    }

    [Fact]
    public void FullQualityClipsDownloadTheSourceUnderItsOwnName()
    {
        var request = new DownloadRequest { Url = "https://example.test/v", OutputDirectory = "C:\\Media", Trim = new TrimRange(true, 5, 10) };
        var partial = request with { Trim = request.Trim with { Method = ClipDownloadMethod.PartialDownload } };

        var fullTemplate = _builder.BuildDownloadArguments(request, new AppSettings(), "C:\\Tools");
        var partialTemplate = _builder.BuildDownloadArguments(partial, new AppSettings(), "C:\\Tools");

        Assert.Equal("%(title).200B [%(id)s] [5-10].full-source.%(ext)s", fullTemplate[fullTemplate.IndexOf("-o") + 1]);
        Assert.Equal("%(title).200B [%(id)s] [5-10].%(ext)s", partialTemplate[partialTemplate.IndexOf("-o") + 1]);
        Assert.Equal("utf-8", fullTemplate[fullTemplate.IndexOf("--encoding") + 1]);
    }

    [Fact]
    public void TrimArgumentsCopyTheClipRangeIntoTheOutput()
    {
        var arguments = _builder.BuildTrimArguments(new TrimRange(true, 20, 25.5), @"C:\Media\in.mp4", @"C:\Media\in.trimming.mp4");

        Assert.Equal("20", arguments[arguments.IndexOf("-ss") + 1]);
        Assert.Equal("5.5", arguments[arguments.IndexOf("-t") + 1]);
        Assert.True(arguments.IndexOf("-ss") < arguments.IndexOf("-i"));
        Assert.Equal(@"C:\Media\in.mp4", arguments[arguments.IndexOf("-i") + 1]);
        Assert.Equal("copy", arguments[arguments.IndexOf("-c") + 1]);
        Assert.Equal(@"C:\Media\in.trimming.mp4", arguments[^1]);
    }

    [Fact]
    public void FullDownloadKeepsTheExistingDirectFormatSelector()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/long",
            OutputDirectory = "C:\\Media",
            VideoQuality = "1080p",
        };

        var arguments = _builder.BuildDownloadArguments(request, new AppSettings(), "C:\\Tools");

        Assert.Equal("bestvideo[height<=1080]+bestaudio/best", arguments[arguments.IndexOf("-f") + 1]);
    }

    [Fact]
    public void KeepsAdvancedArgumentsSeparated()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/video",
            OutputDirectory = "C:\\Media",
            AdditionalArguments = "--user-agent \"Ray Loader Test\" --no-mtime",
        };

        var arguments = _builder.BuildDownloadArguments(request, new AppSettings(), null);

        Assert.Equal("Ray Loader Test", arguments[arguments.IndexOf("--user-agent") + 1]);
        Assert.Contains("--no-mtime", arguments);
    }

    [Fact]
    public void AddsDetectedJavaScriptRuntimeToProbeAndDownload()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/video",
            OutputDirectory = "C:\\Media",
        };
        const string runtime = @"node:C:\Program Files\nodejs\node.exe";

        var probe = _builder.BuildProbeArguments(request.Url, request, runtime);
        var download = _builder.BuildDownloadArguments(request, new AppSettings(), "C:\\Tools", runtime);

        Assert.Equal(runtime, probe[probe.IndexOf("--js-runtimes") + 1]);
        Assert.Equal(runtime, download[download.IndexOf("--js-runtimes") + 1]);
    }

    [Fact]
    public void AddsBrowserCookiesToProbeAndDownload()
    {
        var request = new DownloadRequest
        {
            Url = "https://www.flickr.com/photos/example/123",
            OutputDirectory = "C:\\Media",
            BrowserCookies = "firefox",
        };

        var probe = _builder.BuildProbeArguments(request.Url, request);
        var download = _builder.BuildDownloadArguments(request, new AppSettings(), null);

        Assert.Equal("firefox", probe[probe.IndexOf("--cookies-from-browser") + 1]);
        Assert.Equal("firefox", download[download.IndexOf("--cookies-from-browser") + 1]);
        Assert.DoesNotContain("--cookies", probe);
    }

    [Fact]
    public void CookiesFileTakesPrecedenceWhenBothSourcesArePresent()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/private",
            OutputDirectory = "C:\\Media",
            CookiesFile = "C:\\Secrets\\cookies.txt",
            BrowserCookies = "firefox",
        };

        var arguments = _builder.BuildProbeArguments(request.Url, request);

        Assert.Equal(request.CookiesFile, arguments[arguments.IndexOf("--cookies") + 1]);
        Assert.DoesNotContain("--cookies-from-browser", arguments);
    }
}

internal static class ListExtensions
{
    public static int IndexOf(this IReadOnlyList<string> values, string value)
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (values[index] == value) return index;
        }

        return -1;
    }
}
