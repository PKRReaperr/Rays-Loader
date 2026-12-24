using RaysLoader.Models;
using RaysLoader.ProcessManagement;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.Tests;

public sealed class YtDlpServiceTests : IDisposable
{
    private readonly string _tool = Path.GetTempFileName();

    [Fact]
    public async Task AnalyzeAcceptsNullNumericFieldsInProbeJson()
    {
        const string json = """
            {
              "title": "Test media",
              "duration": 12.5,
              "thumbnail": "https://example.test/thumb.jpg",
              "extractor_key": "ExampleSite",
              "is_live": false,
              "formats": [
                { "format_id": "storyboard", "ext": "mhtml", "vcodec": "none", "acodec": "none", "tbr": null, "filesize": null },
                { "format_id": "18", "ext": "mp4", "resolution": "640x360", "vcodec": "h264", "acodec": "aac", "tbr": 500.25, "filesize_approx": 1234 }
              ]
            }
            """;
        var settings = new StubSettingsService();
        var service = new YtDlpService(
            new ProbeProcessRunner(json),
            new YtDlpArgumentBuilder(),
            new ProgressParserService(),
            new StubToolLocator(_tool),
            new StubToolMaintenanceService(),
            settings,
            new ImmediateUiDispatcher());

        var metadata = await service.AnalyzeAsync(new DownloadRequest
        {
            Url = "https://example.test/media",
            OutputDirectory = Path.GetTempPath(),
        });

        Assert.Equal("Test media", metadata.Title);
        Assert.Equal(12.5, metadata.DurationSeconds);
        Assert.Equal(2, metadata.Formats.Count);
        Assert.Null(metadata.Formats[0].Bitrate);
        Assert.Equal(1234, metadata.Formats[1].FileSize);
        Assert.Equal("ExampleSite", metadata.ExtractorName);
    }

    [Fact]
    public void FlickrStillPhotoErrorExplainsExtractorLimitation()
    {
        var request = new DownloadRequest
        {
            Url = "https://www.flickr.com/photos/example/123456789",
            OutputDirectory = Path.GetTempPath(),
            BrowserCookies = "firefox",
        };

        var message = YtDlpService.ClassifyError("ERROR: [Flickr] 123456789: not a video", request);

        Assert.Contains("still photo", message);
        Assert.Contains("only downloads videos", message);
        Assert.Contains("authentication cannot", message);
    }

    [Fact]
    public void AuthenticatedForbiddenErrorIsNotReportedAsNetworkFailure()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/private",
            OutputDirectory = Path.GetTempPath(),
            BrowserCookies = "firefox",
        };

        var message = YtDlpService.ClassifyError("Unable to download webpage: HTTP Error 403: Forbidden", request);

        Assert.Contains("cookies were supplied", message);
        Assert.Contains("HTTP 403", message);
        Assert.DoesNotContain("network connection", message);
    }

    [Fact]
    public void UnauthorizedErrorDirectsUnauthenticatedUserToAuthentication()
    {
        var request = new DownloadRequest
        {
            Url = "https://example.test/private",
            OutputDirectory = Path.GetTempPath(),
        };

        var message = YtDlpService.ClassifyError("HTTP Error 401: Unauthorized", request);

        Assert.Contains("requires authentication", message);
        Assert.Contains("HTTP 401", message);
    }

    [Fact]
    public void ClipByteCountIgnoresOtherDownloadsInTheSameFolder()
    {
        var directory = Directory.CreateTempSubdirectory("RaysLoaderClip").FullName;
        try
        {
            var trim = new TrimRange(Enabled: true, StartSeconds: 10, EndSeconds: 20.5);
            var started = DateTime.UtcNow.AddSeconds(-1);
            File.WriteAllBytes(Path.Combine(directory, "Clip [abc123] [10-20.5].f137.mp4.part"), new byte[300]);
            File.WriteAllBytes(Path.Combine(directory, "Other [xyz789] [10-20.5].mp4.part"), new byte[5000]);
            File.WriteAllBytes(Path.Combine(directory, "Whole video [abc123].mp4.part"), new byte[7000]);

            Assert.Equal(0, YtDlpService.FindClipPartialBytes(directory, trim, null, started));
            Assert.Equal(300, YtDlpService.FindClipPartialBytes(directory, trim, "abc123", started));
            // An id yt-dlp would rewrite in a file name falls back to the range tag alone.
            Assert.Equal(5300, YtDlpService.FindClipPartialBytes(directory, trim, "a/b", started));
            // A custom file name need not carry the tags, and can add folders.
            var folder = Directory.CreateDirectory(Path.Combine(directory, "Uploader")).FullName;
            File.WriteAllBytes(Path.Combine(folder, "Custom.mp4.part"), new byte[40]);
            Assert.Equal(12340, YtDlpService.FindClipPartialBytes(directory, trim, "abc123", started, anyName: true));
            Assert.Equal(300, YtDlpService.FindClipPartialBytes(directory, trim, "abc123", started));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"C:\Media\Clip [id] [5-10].full-source.mp4", @"C:\Media\Clip [id] [5-10].mp4")]
    [InlineData(@"C:\Media\Clip [id] [5-10].mp4", @"C:\Media\Clip [id] [5-10].clip.mp4")]
    public void ClipPathDropsTheFullSourceMarker(string source, string expected)
    {
        Assert.Equal(expected, YtDlpService.ClipPathFor(source));
    }

    [Fact]
    public async Task AnalysisUsesTheConfiguredProxyAndPlaylistPreference()
    {
        var runner = new ProbeProcessRunner("""{ "title": "Test media", "duration": 12.5 }""");
        var settings = new StubSettingsService();
        settings.Current.Proxy = "http://127.0.0.1:8080";

        var metadata = await CreateService(runner, settings).AnalyzeAsync(new DownloadRequest
        {
            Url = "https://example.test/watch?v=one&list=two",
            OutputDirectory = Path.GetTempPath(),
            DownloadPlaylist = false,
        });

        var arguments = runner.Requests.Single().Arguments;
        Assert.Equal("http://127.0.0.1:8080", arguments[arguments.IndexOf("--proxy") + 1]);
        Assert.Contains("--no-playlist", arguments);
        Assert.False(metadata.IsPlaylist);
    }

    [Fact]
    public async Task AFailingProxyIsReportedWithoutItsCredentialsAndWithoutADirectRetry()
    {
        var runner = new ProbeProcessRunner(string.Empty)
        {
            ExitCode = 1,
            Error = "ERROR: cannot use proxy http://ray:s3cret@proxy.test:8080 (user ray, password s3cret)",
        };
        var settings = new StubSettingsService();
        settings.Current.Proxy = "http://ray:s3cret@proxy.test:8080";

        var error = await Assert.ThrowsAsync<YtDlpException>(() => CreateService(runner, settings).AnalyzeAsync(new DownloadRequest
        {
            Url = "https://example.test/video",
            OutputDirectory = Path.GetTempPath(),
        }));

        Assert.DoesNotContain("s3cret", error.ToString());
        Assert.Contains("proxy.test:8080", error.Message);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task DownloadLogHidesProxyCredentials()
    {
        var runner = new ProbeProcessRunner("[debug] Proxy map: {'all': 'http://ray:p%40ss@proxy.test:8080'}");
        var settings = new StubSettingsService();
        settings.Current.Proxy = "http://ray:p%40ss@proxy.test:8080";
        var task = new DownloadTask(new DownloadRequest { Url = "https://example.test/video", OutputDirectory = Path.GetTempPath() });

        await CreateService(runner, settings).ExecuteAsync(task, CancellationToken.None);

        Assert.Contains("Proxy map", task.LogText);
        Assert.Contains("proxy.test:8080", task.LogText);
        Assert.DoesNotContain("p%40ss", task.LogText);
        Assert.DoesNotContain("p@ss", task.LogText);
    }

    [Fact]
    public async Task CredentialsOfEveryAdvancedProxyAreHidden()
    {
        var runner = new ProbeProcessRunner(string.Empty)
        {
            ExitCode = 1,
            Error = "ERROR: first http://ann:hunter22@a.test:1 second http://bob:swordfish@b.test:2 (hunter22, swordfish)",
        };
        var settings = new StubSettingsService();
        settings.Current.AdditionalArguments = "--proxy http://ann:hunter22@a.test:1";
        var request = new DownloadRequest { Url = "https://example.test/video", OutputDirectory = Path.GetTempPath(), AdditionalArguments = "--proxy=http://bob:swordfish@b.test:2" };

        var error = await Assert.ThrowsAsync<YtDlpException>(() => CreateService(runner, settings).AnalyzeAsync(request));

        Assert.Contains("a.test:1", error.Message);
        Assert.DoesNotContain("hunter22", error.Message);
        Assert.DoesNotContain("swordfish", error.Message);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(-1, true)]
    public async Task FinalOutputIsInTheLogBeforeTheUiCatchesUp(int exitCode, bool cancelled)
    {
        var runner = new ProbeProcessRunner("[download] the last line") { ExitCode = exitCode, Cancelled = cancelled, Error = "ERROR: the last error" };
        var ui = new PendingUiDispatcher();
        var task = new DownloadTask(new DownloadRequest { Url = "https://example.test/video", OutputDirectory = Path.GetTempPath() });

        var failure = await Record.ExceptionAsync(() => CreateService(runner, new StubSettingsService(), ui).ExecuteAsync(task, CancellationToken.None));

        Assert.Equal(exitCode == 1, failure is YtDlpException);
        Assert.Equal(DownloadState.Queued, task.State);
        var lines = task.LogText.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("Starting yt-dlp", lines[0]);
        Assert.EndsWith("the last line", lines[1]);
        if (exitCode != 0) Assert.EndsWith("the last error", lines[2]);
        ui.Drain();
        Assert.Equal(exitCode switch { 0 => DownloadState.Completed, 1 => DownloadState.Downloading, _ => DownloadState.Cancelled }, task.State);
    }

    [Theory]
    [InlineData("""{ "title": "Mix", "entries": [] }""", "Mix", "")]
    [InlineData("""{ "title": "Mix", "entries": [null] }""", "Mix", "")]
    [InlineData("""{ "title": "Mix", "entries": [null, { "title": "Two", "thumbnail": "https://example.test/2.jpg" }] }""", "Mix", "https://example.test/2.jpg")]
    [InlineData("""{ "entries": [{ "title": "One" }] }""", "One", "")]
    [InlineData("""{ "title": "Channel", "entries": [{ "title": "Videos", "entries": [{ "title": "One", "thumbnail": "https://example.test/1.jpg" }] }] }""", "Channel", "https://example.test/1.jpg")]
    public async Task PlaylistsWithMissingEntriesStillAnalyze(string json, string title, string thumbnail)
    {
        // yt-dlp exits with an error when an entry is unavailable but still prints the playlist.
        var runner = new ProbeProcessRunner(json) { ExitCode = json.Contains("null") ? 1 : 0, Error = "ERROR: [example] Private video" };

        var metadata = await CreateService(runner, new StubSettingsService()).AnalyzeAsync(new DownloadRequest
        {
            Url = "https://example.test/playlist",
            OutputDirectory = Path.GetTempPath(),
        });

        Assert.True(metadata.IsPlaylist);
        Assert.Equal(title, metadata.Title);
        Assert.Equal(thumbnail, metadata.ThumbnailUrl);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("""{ "title": "Single video" }""")]
    public async Task AFailedProbeWithoutAPlaylistIsStillAnError(string output)
    {
        var runner = new ProbeProcessRunner(output) { ExitCode = 1, Error = "ERROR: Unsupported URL: https://example.test/x" };

        var error = await Assert.ThrowsAsync<YtDlpException>(() => CreateService(runner, new StubSettingsService()).AnalyzeAsync(new DownloadRequest
        {
            Url = "https://example.test/x",
            OutputDirectory = Path.GetTempPath(),
        }));

        Assert.Contains("not supported", error.Message);
    }

    public void Dispose() => File.Delete(_tool);

    private YtDlpService CreateService(IProcessRunnerService runner, ISettingsService settings, IUiDispatcher? dispatcher = null) => new(
        runner,
        new YtDlpArgumentBuilder(),
        new ProgressParserService(),
        new StubToolLocator(_tool),
        new StubToolMaintenanceService(),
        settings,
        dispatcher ?? new ImmediateUiDispatcher());

    /// <summary>Holds UI work back, like a busy UI thread.</summary>
    private sealed class PendingUiDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _actions = new();
        public void Enqueue(Action action) => _actions.Enqueue(action);
        public void Drain() { while (_actions.TryDequeue(out var action)) action(); }
    }

    private sealed class ProbeProcessRunner(string json) : IProcessRunnerService
    {
        public List<ProcessRequest> Requests { get; } = [];
        public int ExitCode { get; init; }
        public bool Cancelled { get; init; }
        public string Error { get; init; } = string.Empty;

        public async Task<ProcessRunResult> RunAsync(ProcessRequest request, Func<ProcessOutputLine, ValueTask> onOutput, Action<int>? onStarted = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            await onOutput(new ProcessOutputLine(json, false, DateTimeOffset.Now));
            if (ExitCode != 0) await onOutput(new ProcessOutputLine(Error, true, DateTimeOffset.Now));
            return new ProcessRunResult(ExitCode, Cancelled);
        }
    }

    private sealed class StubToolLocator(string tool) : IToolLocatorService
    {
        public ToolPaths Locate(AppSettings settings) => new(tool, tool, tool);
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubToolMaintenanceService : IToolMaintenanceService
    {
        public ToolHealthSnapshot? LastSnapshot => null;
        public string LastMessage => string.Empty;
        public Task<ToolHealthSnapshot> CheckStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<YtDlpMaintenanceResult> CheckAndUpdateYtDlpAsync(YtDlpUpdateChannel channel, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WaitForIdleAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
