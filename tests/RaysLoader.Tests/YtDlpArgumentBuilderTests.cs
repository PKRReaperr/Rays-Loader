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

    /// <summary>Clips need the names of their files in every mode, and must not change how quiet the user made yt-dlp.</summary>
    [Theory]
    [InlineData("--quiet", "", "--quiet")]
    [InlineData("", "-q", "-q")]
    [InlineData("-q", "--no-quiet", "--no-quiet")]
    [InlineData("", "", "--no-quiet")]
    public void OnlyClipsAskForTheNamesOfTheirMediaAndQuietModeStaysTheUsersChoice(string inSettings, string inRequest, string effective)
    {
        var settings = new AppSettings { AdditionalArguments = inSettings };
        var request = new DownloadRequest { Url = "https://example.test/watch", OutputDirectory = @"C:\Media", AdditionalArguments = inRequest };
        var clip = request with { Trim = new TrimRange(true, 10, 30) };

        var clipArguments = _builder.BuildDownloadArguments(clip, settings, null, null, ClipOutputPlan.Create(clip, settings).BuildArguments(@"C:\Media\.rays-clip-1"));

        Assert.Equal("--print", clipArguments[clipArguments.IndexOf(AnnouncedMedia.Template) - 1]);
        Assert.Equal(effective, clipArguments.Last(argument => argument is "-q" or "--quiet" or "--no-quiet"));
        Assert.DoesNotContain(AnnouncedMedia.Template, _builder.BuildDownloadArguments(request, settings, null));
    }

    [Theory]
    [InlineData("", "", false)]
    [InlineData("-k", "", true)]
    [InlineData("", "-xkq", true)]
    [InlineData("--keep-video", "--no-keep-video", false)]
    [InlineData("--no-keep-video", "-kf 22", true)]
    [InlineData("--keep-vid", "", true)]
    [InlineData("--keep-fragments", "", false)]
    [InlineData("--ppa -k", "-fk", false)]
    public void ReadsWhetherStreamsAreKeptLikeYtDlp(string inSettings, string inRequest, bool expected)
    {
        var request = new DownloadRequest { Url = "https://example.test/watch", OutputDirectory = @"C:\Media", AdditionalArguments = inRequest, Trim = new TrimRange(true, 10, 30) };

        Assert.Equal(expected, ClipOutputPlan.Create(request, new AppSettings { AdditionalArguments = inSettings }).KeepsStreams);
    }

    [Fact]
    public void ReadsTheNamesOfTheMedia()
    {
        // As printed by yt-dlp 2026.11.15.
        var media = AnnouncedMedia.Parse("""{"file":"C:\\clip\\D\u00e9j\u00e0.mp4","formats":[{"format_id": "137", "ext": "mp4"}, {"format_id": "140", "ext": "m4a"}],"thumbnails":["C:\\clip\\D\u00e9j\u00e0.jpg"],"subtitles":[]}""");

        Assert.NotNull(media);
        Assert.Equal(@"C:\clip\Déjà.mp4", media.File);
        Assert.Equal([@"C:\clip\Déjà.f137.mp4", @"C:\clip\Déjà.f140.m4a"], media.Streams);
        Assert.Equal([@"C:\clip\Déjà.jpg"], media.Sidecars);
    }

    [Fact]
    public void MissingPartsOfTheNamesAreSkipped()
    {
        var media = AnnouncedMedia.Parse("""{"file":"a.mp4","formats":[null,{"format_id":"137","ext":"mp4"}],"thumbnails":[null],"subtitles":null}""");

        Assert.NotNull(media);
        Assert.Equal(["a.f137.mp4"], media.Streams);
        Assert.Empty(media.Sidecars);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"file":"","formats":[]}""")]
    [InlineData("""{"file":"C:\\clip\\a.mp4","formats":NA}""")]
    [InlineData("""{"file":"C:\\clip\\a.m""")]
    public void NamesThatCannotBeReadAreIgnored(string json) => Assert.Null(AnnouncedMedia.Parse(json));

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

    [Fact]
    public void ProxyAppliesToProbeAndDownloadAlongsideAuthentication()
    {
        var request = new DownloadRequest { Url = "https://example.test/private", OutputDirectory = "C:\\Media", BrowserCookies = "firefox" };
        var settings = new AppSettings { Proxy = "socks5://127.0.0.1:1080" };

        var probe = _builder.BuildProbeArguments(request.Url, request, settings: settings);
        var download = _builder.BuildDownloadArguments(request, settings, null);

        foreach (var arguments in new[] { probe, download })
        {
            Assert.Equal(settings.Proxy, arguments[arguments.IndexOf("--proxy") + 1]);
            Assert.Equal("firefox", arguments[arguments.IndexOf("--cookies-from-browser") + 1]);
            Assert.Single(arguments, "--proxy");
        }
        Assert.Equal(request.Url, probe[^1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void NoProxyArgumentWithoutAProxy(string proxy)
    {
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media" };
        var settings = new AppSettings { Proxy = proxy };

        Assert.DoesNotContain("--proxy", _builder.BuildProbeArguments(request.Url, request, settings: settings));
        Assert.DoesNotContain("--proxy", _builder.BuildDownloadArguments(request, settings, null));
    }

    [Theory]
    [InlineData("--proxy http://advanced:8080", "")]
    [InlineData("--proxy=http://advanced:8080", "")]
    [InlineData("--proxy http://settings-args:1", "--proxy http://advanced:8080")]
    public void AnAdvancedProxyReplacesTheSettingEverywhere(string settingsArguments, string requestArguments)
    {
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media", AdditionalArguments = requestArguments };
        var settings = new AppSettings { Proxy = "http://setting:3128", AdditionalArguments = settingsArguments };

        var probe = _builder.BuildProbeArguments(request.Url, request, settings: settings);
        var download = _builder.BuildDownloadArguments(request, settings, null);

        Assert.Equal("http://advanced:8080", probe[probe.IndexOf("--proxy") + 1]);
        Assert.Single(probe, "--proxy");
        Assert.DoesNotContain("http://setting:3128", probe);
        Assert.DoesNotContain("http://setting:3128", download);
    }

    /// <summary>From the independent review: "--proxy=" asks for a direct connection, also for the preview.</summary>
    [Fact]
    public void AuditDirectOverride()
    {
        var request = new DownloadRequest { Url = "https://example.test/watch", OutputDirectory = "C:\\Media", AdditionalArguments = "--proxy=" };
        var settings = new AppSettings { Proxy = "http://example.test:1234" };

        AssertProxy(string.Empty, _builder.BuildProbeArguments(request.Url, request, settings: settings));
        AssertProxy(string.Empty, _builder.BuildDownloadArguments(request, settings, null));
    }

    [Theory]
    // No proxy anywhere: yt-dlp keeps its own defaults.
    [InlineData("", "", "", null)]
    [InlineData("   ", "", "", null)]
    [InlineData("http://setting:1", "", "", "http://setting:1")]
    // An explicitly empty proxy means a direct connection, whatever the setting says.
    [InlineData("http://setting:1", "", "--proxy=", "")]
    [InlineData("http://setting:1", "", "--proxy \"\"", "")]
    [InlineData("http://setting:1", "", "--proxy=\"\"", "")]
    [InlineData("http://setting:1", "--proxy=", "", "")]
    [InlineData("", "", "--proxy=", "")]
    [InlineData("", "--proxy \"\"", "", "")]
    // A download's own arguments come after the ones in Settings, and the last one wins.
    [InlineData("http://setting:1", "", "--proxy=http://request:3", "http://request:3")]
    [InlineData("http://setting:1", "", "--proxy http://request:3", "http://request:3")]
    [InlineData("http://setting:1", "--proxy http://global:2", "", "http://global:2")]
    [InlineData("http://setting:1", "--proxy http://global:2", "--proxy http://request:3", "http://request:3")]
    [InlineData("http://setting:1", "--proxy http://global:2", "--proxy=", "")]
    [InlineData("http://setting:1", "--proxy=", "--proxy http://request:3", "http://request:3")]
    [InlineData("", "", "--proxy http://a:1 --proxy= --proxy http://b:2", "http://b:2")]
    [InlineData("", "", "--proxy http://a:1 --no-mtime --proxy=", "")]
    // yt-dlp accepts a long option shortened as far as it stays unambiguous.
    [InlineData("http://setting:1", "", "--prox=", "")]
    // The value of another option is not an option.
    [InlineData("http://setting:1", "", "--postprocessor-args --proxy=http://no:1", "http://setting:1")]
    public void PreviewAndDownloadUseTheSameProxy(string setting, string global, string request, string? expected)
    {
        var download = new DownloadRequest { Url = "https://example.test/watch", OutputDirectory = "C:\\Media", AdditionalArguments = request, BrowserCookies = "firefox" };
        var settings = new AppSettings { Proxy = setting, AdditionalArguments = global };

        foreach (var arguments in new[] { _builder.BuildProbeArguments(download.Url, download, "deno", settings), _builder.BuildDownloadArguments(download, settings, null, "deno") })
        {
            AssertProxy(expected, arguments);
            Assert.Equal("firefox", arguments[arguments.IndexOf("--cookies-from-browser") + 1]);
            Assert.Equal("deno", arguments[arguments.IndexOf("--js-runtimes") + 1]);
            Assert.Equal(download.Url, arguments[^1]);
        }
    }

    [Fact]
    public void OtherAdvancedArgumentsAreNotChanged()
    {
        var request = new DownloadRequest { Url = "https://example.test/watch", OutputDirectory = "C:\\Media", AdditionalArguments = "--user-agent \"My Agent\" --proxy= --no-mtime" };
        var settings = new AppSettings { AdditionalArguments = "--retries 3 --geo-verification-proxy http://geo:1" };

        var arguments = _builder.BuildDownloadArguments(request, settings, null);

        Assert.Equal(
            new[] { "--retries", "3", "--geo-verification-proxy", "http://geo:1", "--user-agent", "My Agent", "--no-mtime" },
            arguments.Skip(arguments.IndexOf("--retries")).Take(7));
    }

    /// <summary>Exactly one proxy option with this value, or none at all when it is null.</summary>
    private static void AssertProxy(string? expected, IReadOnlyList<string> arguments)
    {
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("--prox", StringComparison.Ordinal) && argument != "--proxy" && !argument.Contains("//no:"));
        if (expected is null)
        {
            Assert.DoesNotContain("--proxy", arguments);
            return;
        }
        Assert.Single(arguments, "--proxy");
        Assert.Equal(expected, arguments[arguments.IndexOf("--proxy") + 1]);
    }

    [Fact]
    public void ProbeLeavesOutArgumentsThatOnlyApplyToDownloads()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/video",
            OutputDirectory = "C:\\Media",
            VideoFormatId = "137",
            WriteSubtitles = true,
            WriteThumbnail = true,
            EmbedMetadata = true,
            AdditionalArguments = "--no-mtime",
            Trim = new TrimRange(true, 1, 2, Method: ClipDownloadMethod.PartialDownload),
        };
        var settings = new AppSettings
        {
            Proxy = "http://proxy:3128",
            RateLimit = "1M",
            ConcurrentFragments = 4,
            PreserveTemporaryFiles = true,
            VerboseLogging = true,
            AdditionalArguments = "--write-info-json",
        };

        var probe = _builder.BuildProbeArguments(request.Url, request, "deno:C:\\deno.exe", settings);

        Assert.Equal(
            new[] { "--dump-single-json", "--no-warnings", "--skip-download", "--playlist-items", "1", "--js-runtimes", "deno:C:\\deno.exe", "--proxy", "http://proxy:3128", request.Url },
            probe);
    }

    [Fact]
    public void UnreadableAdvancedArgumentsDoNotBlockAnalysis()
    {
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = "C:\\Media" };
        var settings = new AppSettings { Proxy = "http://proxy:3128", AdditionalArguments = "--user-agent \"unfinished" };

        var probe = _builder.BuildProbeArguments(request.Url, request, settings: settings);

        Assert.Equal("http://proxy:3128", probe[probe.IndexOf("--proxy") + 1]);
        Assert.Throws<FormatException>(() => _builder.BuildDownloadArguments(request, settings, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlaylistPreferenceIsTheSameForProbeAndDownload(bool downloadPlaylist)
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/watch?v=one&list=two",
            OutputDirectory = "C:\\Media",
            DownloadPlaylist = downloadPlaylist,
        };

        var probe = _builder.BuildProbeArguments(request.Url, request);
        var download = _builder.BuildDownloadArguments(request, new AppSettings(), null);

        Assert.Equal(!downloadPlaylist, probe.Contains("--no-playlist"));
        Assert.Equal(!downloadPlaylist, download.Contains("--no-playlist"));
        // The preview reads one entry; the download must still take the whole playlist.
        Assert.Equal("1", probe[probe.IndexOf("--playlist-items") + 1]);
        Assert.DoesNotContain("--playlist-items", download);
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
