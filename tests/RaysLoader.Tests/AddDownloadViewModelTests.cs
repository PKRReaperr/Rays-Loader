using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;
using RaysLoader.ViewModels;

namespace RaysLoader.Tests;

public sealed class AddDownloadViewModelTests
{
    [Fact]
    public void EmptySavedVideoQualityDefaultsToBest()
    {
        var settings = new StubSettingsService();
        settings.Current.DefaultVideoQuality = string.Empty;

        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            settings, new FakeBunkrInspections(), new FakeBunkrPreviews());

        Assert.Equal("best", viewModel.VideoQuality);
        Assert.Contains(viewModel.VideoQuality, viewModel.VideoQualities);
    }

    [Theory]
    [InlineData(DownloadMode.Video, true, true, false)]
    [InlineData(DownloadMode.VideoOnly, true, false, false)]
    [InlineData(DownloadMode.AudioOnly, false, false, true)]
    public void ModeSelectionShowsOnlyRelevantOptions(DownloadMode mode, bool videoQuality, bool container, bool audio)
    {
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews());
        var changed = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        switch (mode)
        {
            case DownloadMode.Video: viewModel.IsAudioOnlyMode = true; viewModel.IsVideoMode = true; break;
            case DownloadMode.VideoOnly: viewModel.IsVideoOnlyMode = true; break;
            case DownloadMode.AudioOnly: viewModel.IsAudioOnlyMode = true; break;
        }

        Assert.Equal(mode, viewModel.Mode);
        Assert.Equal(mode is DownloadMode.Video, viewModel.IsVideoMode);
        Assert.Equal(mode is DownloadMode.VideoOnly, viewModel.IsVideoOnlyMode);
        Assert.Equal(mode is DownloadMode.AudioOnly, viewModel.IsAudioOnlyMode);
        Assert.Equal(videoQuality, viewModel.ShowsVideoQuality);
        Assert.Equal(container, viewModel.ShowsContainer);
        Assert.Equal(audio, viewModel.ShowsAudioOptions);
        Assert.Contains(nameof(AddDownloadViewModel.ShowsAudioOptions), changed);
    }

    [Fact]
    public async Task RememberedFolderBecomesTheDefault()
    {
        var settings = new StubSettingsService();
        var folder = Path.Combine(Path.GetTempPath(), "RaysLoaderRememberTest");
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            settings, new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            OutputDirectory = folder,
            RememberOutputDirectory = true,
        };

        await viewModel.SaveOutputPreferenceAsync();

        Assert.True(settings.Current.RememberOutputDirectory);
        Assert.Equal(AppPaths.ResolveOutputDirectory(folder), settings.Current.DefaultOutputDirectory);
        Assert.Equal(1, settings.SaveCount);

        var next = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            settings, new FakeBunkrInspections(), new FakeBunkrPreviews());
        Assert.True(next.RememberOutputDirectory);
        Assert.Equal(settings.Current.DefaultOutputDirectory, next.OutputDirectory);
    }

    [Fact]
    public async Task FolderIsNotSavedWhenRememberIsOff()
    {
        var settings = new StubSettingsService();
        var original = settings.Current.DefaultOutputDirectory;
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            settings, new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            OutputDirectory = Path.Combine(Path.GetTempPath(), "RaysLoaderOneOff"),
        };

        await viewModel.SaveOutputPreferenceAsync();

        Assert.Equal(original, settings.Current.DefaultOutputDirectory);
        Assert.False(settings.Current.RememberOutputDirectory);
        Assert.Equal(0, settings.SaveCount);
    }

    [Fact]
    public async Task TurningRememberOffKeepsTheLastDefault()
    {
        var settings = new StubSettingsService();
        settings.Current.RememberOutputDirectory = true;
        var saved = settings.Current.DefaultOutputDirectory;
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            settings, new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            OutputDirectory = Path.Combine(Path.GetTempPath(), "RaysLoaderOneOff"),
            RememberOutputDirectory = false,
        };

        await viewModel.SaveOutputPreferenceAsync();

        Assert.False(settings.Current.RememberOutputDirectory);
        Assert.Equal(saved, settings.Current.DefaultOutputDirectory);
        Assert.Equal(1, settings.SaveCount);
    }

    [Fact]
    public void DefaultClipMethodIsAnItemOfTheList()
    {
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews());

        Assert.Same(viewModel.ClipMethods[0], viewModel.SelectedClipMethod);
        Assert.Equal(ClipDownloadMethod.DownloadThenTrim, viewModel.SelectedClipMethod.Method);
    }

    [Fact]
    public void ClearingAModeFlagKeepsTheCurrentMode()
    {
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews());

        viewModel.IsVideoMode = false;

        Assert.Equal(DownloadMode.Video, viewModel.Mode);
    }

    [Fact]
    public async Task UrlSummaryCountsValidUniqueLines()
    {
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://example.test/one\nhttps://example.test/two\nhttps://example.test/one",
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.Equal("2 URLs ready to queue", viewModel.UrlInputSummary);
        Assert.Equal(2, viewModel.CreateRequests().Count);
    }

    [Fact]
    public async Task PortableDownloadsPathResolvesForQueuedRequest()
    {
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://example.test/video",
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        var request = Assert.Single(viewModel.CreateRequests());

        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            request.OutputDirectory);
    }

    [Fact]
    public async Task BlankFolderDefaultsToCurrentUsersDownloads()
    {
        var settings = new StubSettingsService();
        settings.Current.DefaultOutputDirectory = string.Empty;
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            settings, new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://example.test/video",
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        var request = Assert.Single(viewModel.CreateRequests());

        Assert.Equal(AppPaths.DefaultOutputDirectory, request.OutputDirectory);
    }

    [Fact]
    public async Task AnalysisInitializesTimelineToFullMediaDuration()
    {
        var metadata = new MediaMetadata(
            "https://example.test/video",
            "Timeline test",
            string.Empty,
            3723.5,
            false,
            false,
            [],
            "ExampleSite");
        var viewModel = new AddDownloadViewModel(new StubYtDlpService(metadata), new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = metadata.Url,
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.True(viewModel.CanSelectClip);
        Assert.Equal(0, viewModel.TrimStartSeconds);
        Assert.Equal(3723.5, viewModel.TrimEndSeconds);
        Assert.Equal("0:00", viewModel.TrimStartDisplay);
        Assert.Equal("1:02:03", viewModel.TrimEndDisplay);
        Assert.Equal("1:02:03", viewModel.TrimLengthDisplay);
        Assert.Equal("1:02:03", viewModel.MediaDurationDisplay);
        Assert.Equal("ExampleSite", Assert.Single(viewModel.Previews).Source);
    }

    [Fact]
    public async Task FineTuneValuesStayInsideTimelineAndDoNotCross()
    {
        var metadata = new MediaMetadata("https://example.test/video", "Test", string.Empty, 120, false, false, []);
        var viewModel = new AddDownloadViewModel(new StubYtDlpService(metadata), new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = metadata.Url,
        };
        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        viewModel.TrimStartSeconds = 30;
        viewModel.TrimEndSeconds = 90;
        viewModel.TrimStartSeconds = 100;
        viewModel.TrimEndSeconds = -10;

        Assert.Equal(90, viewModel.TrimStartSeconds);
        Assert.Equal(90, viewModel.TrimEndSeconds);
        Assert.Equal("0:00", viewModel.TrimLengthDisplay);
    }

    [Fact]
    public async Task BrowserAuthenticationIsAddedToQueuedRequest()
    {
        var settings = new StubSettingsService();
        settings.Current.AuthenticationMode = AuthenticationMode.Browser;
        settings.Current.BrowserCookies = "edge";
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            settings, new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://www.flickr.com/photos/example/123",
            SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(AuthenticationMode.Browser),
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        var request = Assert.Single(viewModel.CreateRequests());

        Assert.Equal("edge", request.BrowserCookies);
        Assert.Empty(request.CookiesFile);
    }

    [Fact]
    public async Task SavedAuthenticationPreferenceIsNotAppliedToOrdinaryDownloads()
    {
        var settings = new StubSettingsService();
        settings.Current.AuthenticationMode = AuthenticationMode.Browser;
        settings.Current.BrowserCookies = "firefox";
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            settings, new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://www.youtube.com/watch?v=jNQXAC9IVRw",
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        var request = Assert.Single(viewModel.CreateRequests());

        Assert.False(viewModel.UsesBrowserAuthentication);
        Assert.Empty(request.BrowserCookies);
        Assert.Empty(request.CookiesFile);
    }

    [Fact]
    public async Task AuthenticationFailureOpensGuidedBrowserFlow()
    {
        var viewModel = new AddDownloadViewModel(new AuthenticationFailureService(), new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://www.flickr.com/photos/example/123",
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsAuthenticationExpanded);
        Assert.True(viewModel.UsesBrowserAuthentication);
        Assert.Contains("Sign in", viewModel.AuthenticationMessage);
    }

    [Fact]
    public async Task AutomaticAnalysisBuildsPreviewAndUnlocksQueueActions()
    {
        var metadata = new MediaMetadata(
            "https://example.test/video",
            "Automatic preview",
            "https://example.test/thumbnail.jpg",
            42,
            false,
            false,
            [],
            "ExampleSite");
        var service = new SignalingYtDlpService(metadata);
        using var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = metadata.Url,
        };

        await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(viewModel.IsBusy);
        Assert.False(viewModel.CanQueue);

        service.Release.TrySetResult();
        await WaitUntilAsync(() => !viewModel.IsBusy);

        var preview = Assert.Single(viewModel.Previews);
        Assert.Equal("Automatic preview", preview.Title);
        Assert.Equal("https://example.test/thumbnail.jpg", preview.ThumbnailUrl);
        Assert.Equal("ExampleSite", preview.Source);
        Assert.True(viewModel.CanQueue);
    }

    [Fact]
    public async Task MultipleUrlsProduceSeparateMediaPreviews()
    {
        using var viewModel = new AddDownloadViewModel(new PerUrlYtDlpService(), new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://example.test/one\nhttps://example.test/two",
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.Collection(
            viewModel.Previews,
            preview =>
            {
                Assert.Equal("Media one", preview.Title);
                Assert.Equal("https://example.test/one.jpg", preview.ThumbnailUrl);
            },
            preview =>
            {
                Assert.Equal("Media two", preview.Title);
                Assert.Equal("https://example.test/two.jpg", preview.ThumbnailUrl);
            });
        Assert.True(viewModel.CanQueue);
        Assert.Equal(2, viewModel.CreateRequests().Count);
    }

    [Fact]
    public async Task ChangingUrlsInvalidatesCompletedPreviewUntilReplacementFinishes()
    {
        var service = new SignalingYtDlpService(new MediaMetadata(
            "https://example.test/one", "First", string.Empty, null, false, false, []));
        using var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://example.test/one",
        };
        var firstAnalysis = viewModel.AnalyzeCommand.ExecuteAsync(null);
        await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        service.Release.TrySetResult();
        await firstAnalysis;
        Assert.True(viewModel.CanQueue);

        viewModel.Urls = "https://example.test/two";

        Assert.False(viewModel.CanQueue);
        Assert.Empty(viewModel.Previews);
        Assert.True(viewModel.IsBusy);
    }

    [Fact]
    public async Task FailedPreviewKeepsQueueActionsDisabled()
    {
        using var viewModel = new AddDownloadViewModel(new AuthenticationFailureService(), new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://example.test/private",
        };

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.True(Assert.Single(viewModel.Previews).HasFailed);
        Assert.False(viewModel.CanQueue);
        Assert.Throws<FormatException>(() => viewModel.CreateRequests());
    }

    [Fact]
    public void CookiesFileAuthenticationRequiresAnExistingFile()
    {
        var viewModel = new AddDownloadViewModel(
            new StubYtDlpService(new MediaMetadata(string.Empty, string.Empty, string.Empty, null, false, false, [])),
            new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://example.test/private",
            SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(AuthenticationMode.CookiesFile),
            CookiesFile = "C:\\missing\\cookies.txt",
        };

        var error = Assert.Throws<FormatException>(() => viewModel.CreateRequests());

        Assert.Contains("could not be found", error.Message);
    }

    [Fact]
    public async Task ChangingThePlaylistPreferenceAnalyzesAgainWithTheNewPreference()
    {
        var service = new RecordingYtDlpService(request => Single(request.Url) with { IsPlaylist = request.DownloadPlaylist });
        var settings = new StubSettingsService();
        settings.Current.DownloadPlaylists = true;
        using var viewModel = new AddDownloadViewModel(service, settings, new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = "https://example.test/watch?v=one&list=two" };
        await viewModel.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal("Playlist", Assert.Single(viewModel.Previews).Message);
        Assert.False(viewModel.CanSelectClip);

        viewModel.DownloadPlaylist = false;

        Assert.False(viewModel.CanQueue);
        await WaitUntilAsync(() => viewModel.CanQueue);
        Assert.False(service.Requests[^1].DownloadPlaylist);
        Assert.True(viewModel.CanSelectClip);
        Assert.True(viewModel.CanSelectExactFormat);
        Assert.False(Assert.Single(viewModel.CreateRequests()).DownloadPlaylist);
    }

    [Theory]
    [InlineData("", "", "--proxy http://request:1")]
    [InlineData("http://setting:1", "", "--proxy=")]
    [InlineData("http://setting:1", "--proxy http://global:2", "--proxy \"\"")]
    // Asking for a direct connection is not the same as asking for nothing.
    [InlineData("", "", "--proxy=")]
    public async Task ChangingTheProxyAnalyzesAgain(string setting, string global, string request)
    {
        var service = new RecordingYtDlpService(item => Single(item.Url));
        var settings = new StubSettingsService();
        settings.Current.Proxy = setting;
        settings.Current.AdditionalArguments = global;
        using var viewModel = new AddDownloadViewModel(service, settings, new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = "https://example.test/watch" };
        await viewModel.AnalyzeCommand.ExecuteAsync(null);
        Assert.True(viewModel.CanQueue);

        viewModel.AdditionalArguments = request;

        Assert.False(viewModel.CanQueue);
        Assert.Empty(viewModel.Previews);
        Assert.Throws<FormatException>(() => viewModel.CreateRequests());
        await WaitUntilAsync(() => viewModel.CanQueue);
        Assert.Equal(2, service.Requests.Count);
        Assert.Equal(request, service.Requests[^1].AdditionalArguments);

        viewModel.AdditionalArguments = string.Empty;
        Assert.False(viewModel.CanQueue);
    }

    [Theory]
    [InlineData("--no-mtime")]
    [InlineData("--retries 3 -o \"%(title)s.%(ext)s\"")]
    // The proxy that applies already.
    [InlineData("--proxy http://setting:1")]
    // Not readable yet, as while typing. The proxy that applies has not changed.
    [InlineData("--user-agent \"unfinished")]
    public async Task OtherAdvancedArgumentsKeepThePreview(string request)
    {
        var service = new RecordingYtDlpService(item => Single(item.Url));
        var settings = new StubSettingsService();
        settings.Current.Proxy = "http://setting:1";
        using var viewModel = new AddDownloadViewModel(service, settings, new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = "https://example.test/watch" };
        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        viewModel.AdditionalArguments = request;

        Assert.False(viewModel.IsBusy);
        Assert.True(viewModel.CanQueue);
        Assert.Single(viewModel.Previews);
        Assert.Single(service.Requests);
    }

    [Fact]
    public async Task AnAnalysisThroughTheOldProxyCannotReplaceTheNewOne()
    {
        var slow = new TaskCompletionSource<MediaMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Ignores cancellation, like a result that was already on its way back.
        var service = new RecordingYtDlpService(item => Single(item.Url) with { Title = "New" }, first: slow.Task);
        using var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = "https://example.test/watch" };
        var superseded = viewModel.AnalyzeCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => service.Requests.Count == 1);

        viewModel.AdditionalArguments = "--proxy=";
        await WaitUntilAsync(() => viewModel.CanQueue);
        slow.SetResult(Single("https://example.test/old") with { Title = "Old" });
        await superseded;

        Assert.Equal("New", Assert.Single(viewModel.Previews).Title);
        Assert.True(viewModel.CanQueue);
    }

    [Fact]
    public void ChangingTheProxyWithoutALinkDoesNothing()
    {
        var service = new RecordingYtDlpService(item => Single(item.Url));
        using var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews());

        viewModel.AdditionalArguments = "--proxy=";

        Assert.False(viewModel.IsBusy);
        Assert.Empty(service.Requests);
    }

    [Fact]
    public void ChangingThePlaylistPreferenceWithoutALinkDoesNothing()
    {
        var service = new RecordingYtDlpService(request => Single(request.Url));
        using var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews());

        viewModel.DownloadPlaylist = !viewModel.DownloadPlaylist;

        Assert.False(viewModel.IsBusy);
        Assert.Empty(service.Requests);
    }

    [Fact]
    public async Task ASupersededAnalysisCannotReplaceANewerOne()
    {
        var slow = new TaskCompletionSource<MediaMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new RecordingYtDlpService(
            request => Single(request.Url) with { Title = "New" },
            // Ignores cancellation, like a result that was already on its way back.
            first: slow.Task);
        using var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = "https://example.test/watch?v=one&list=two" };
        var superseded = viewModel.AnalyzeCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => service.Requests.Count == 1);

        viewModel.DownloadPlaylist = !viewModel.DownloadPlaylist;
        await WaitUntilAsync(() => viewModel.CanQueue);
        slow.SetResult(Single("https://example.test/old") with { Title = "Old", IsPlaylist = true });
        await superseded;

        Assert.Equal("New", Assert.Single(viewModel.Previews).Title);
        Assert.True(viewModel.CanQueue);
        Assert.True(viewModel.CanSelectClip);
    }

    [Fact]
    public async Task AutomaticAndManualAnalysisSendTheSameRequest()
    {
        var service = new RecordingYtDlpService(request => Single(request.Url));
        using var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = "https://example.test/video" };
        await WaitUntilAsync(() => viewModel.CanQueue);

        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        Assert.Equal(2, service.Requests.Count);
        Assert.Equal(service.Requests[0], service.Requests[1]);
    }

    [Fact]
    public async Task AnExactFormatAppliesToASingleItem()
    {
        using var viewModel = await AnalyzedAsync("https://example.test/one");

        viewModel.SelectedFormat = VideoFormat;
        Assert.True(viewModel.CanSelectExactFormat);
        Assert.Equal("137", Assert.Single(viewModel.CreateRequests()).VideoFormatId);

        viewModel.SelectedFormat = AudioFormat;
        Assert.Equal("140", Assert.Single(viewModel.CreateRequests()).AudioFormatId);
    }

    [Fact]
    public async Task SeveralLinksNeverInheritAnExactFormat()
    {
        using var viewModel = await AnalyzedAsync("https://example.test/one\nhttps://example.test/two");
        viewModel.VideoQuality = "720p";
        viewModel.Container = "mkv";

        Assert.False(viewModel.CanSelectExactFormat);
        Assert.Contains("single", viewModel.ExactFormatHint);
        Assert.Empty(viewModel.Formats);
        // Even a selection that did not come from the list must not reach the requests.
        viewModel.SelectedFormat = VideoFormat;

        Assert.All(viewModel.CreateRequests(), request =>
        {
            Assert.Empty(request.VideoFormatId);
            Assert.Empty(request.AudioFormatId);
            Assert.Equal("720p", request.VideoQuality);
            Assert.Equal("mkv", request.Container);
        });
    }

    [Fact]
    public async Task PlaylistsNeverInheritAnExactFormat()
    {
        var service = new RecordingYtDlpService(request => Single(request.Url) with { IsPlaylist = true });
        using var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = "https://example.test/playlist" };
        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        viewModel.SelectedFormat = VideoFormat;

        Assert.False(viewModel.CanSelectExactFormat);
        Assert.Empty(viewModel.Formats);
        Assert.Empty(Assert.Single(viewModel.CreateRequests()).VideoFormatId);
    }

    [Fact]
    public async Task AddingASecondLinkClearsTheFormatAndRemovingItAllowsOneAgain()
    {
        using var viewModel = await AnalyzedAsync("https://example.test/one");
        viewModel.SelectedFormat = VideoFormat;

        viewModel.Urls = "https://example.test/one\nhttps://example.test/two";
        Assert.Null(viewModel.SelectedFormat);
        await viewModel.AnalyzeCommand.ExecuteAsync(null);
        Assert.False(viewModel.CanSelectExactFormat);

        viewModel.Urls = "https://example.test/one";
        await viewModel.AnalyzeCommand.ExecuteAsync(null);
        Assert.True(viewModel.CanSelectExactFormat);
        Assert.Empty(viewModel.ExactFormatHint);
        viewModel.SelectedFormat = VideoFormat;
        Assert.Equal("137", Assert.Single(viewModel.CreateRequests()).VideoFormatId);
    }

    [Fact]
    public async Task ChangingModeKeepsOnlyAFormatTheModeCanUse()
    {
        using var viewModel = await AnalyzedAsync("https://example.test/one");
        viewModel.SelectedFormat = VideoFormat;

        viewModel.Mode = DownloadMode.VideoOnly;
        Assert.Equal(VideoFormat, viewModel.SelectedFormat);

        viewModel.Mode = DownloadMode.AudioOnly;
        Assert.Null(viewModel.SelectedFormat);
        Assert.Equal(new[] { AudioFormat }, viewModel.Formats);
        var request = Assert.Single(viewModel.CreateRequests());
        Assert.Empty(request.VideoFormatId);
        Assert.Empty(request.AudioFormatId);

        viewModel.Mode = DownloadMode.Video;
        Assert.Null(viewModel.SelectedFormat);
        Assert.Equal(new[] { VideoFormat, AudioFormat }, viewModel.Formats);
    }

    [Fact]
    public async Task ClosingDuringAnalysisCancelsItAndIgnoresLaterInput()
    {
        var service = new SignalingYtDlpService(Single("https://example.test/one"));
        var viewModel = new AddDownloadViewModel(service, new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = "https://example.test/one" };
        var analysis = viewModel.AnalyzeCommand.ExecuteAsync(null);
        await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        viewModel.Dispose();
        viewModel.Dispose();

        await analysis.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(service.WasCancelled);
        viewModel.Urls = "https://example.test/two";
        viewModel.DownloadPlaylist = !viewModel.DownloadPlaylist;
        await viewModel.AnalyzeCommand.ExecuteAsync(null);
        Assert.Equal(1, service.Calls);
    }

    [Fact]
    public async Task OnlyAPlaylistGivesItsTitleToTheSubfolderAndRememberingKeepsTheBase()
    {
        var settings = new StubSettingsService();
        var service = new RecordingYtDlpService(request => Single(request.Url) with { Title = "Some title", IsPlaylist = request.Url.EndsWith("list", StringComparison.Ordinal) });
        var viewModel = new AddDownloadViewModel(service, settings, new FakeBunkrInspections(), new FakeBunkrPreviews())
        {
            Urls = "https://example.test/video\nhttps://example.test/list",
            OutputDirectory = @"C:\Media",
            RememberOutputDirectory = true,
            SubfolderByTitle = true,
        };
        await viewModel.AnalyzeCommand.ExecuteAsync(null);

        var requests = viewModel.CreateRequests();
        await viewModel.SaveOutputPreferenceAsync();

        Assert.Equal([(true, ""), (true, "Some title")], requests.Select(request => (request.SubfolderByTitle, request.SubfolderTitle)));
        Assert.All(requests, request => Assert.Equal(@"C:\Media", request.OutputDirectory));
        Assert.Equal(@"C:\Media", settings.Current.DefaultOutputDirectory);
    }

    [Theory]
    [InlineData("https://example.test/video", false)]
    [InlineData("https://bunkr.si/a/FakeAlbum", true)]
    public async Task TheSubfolderChoiceIsRememberedAcrossDialogsAndLaunchesWithoutTheFolder(string url, bool quickDownload)
    {
        var directory = Path.Combine(Path.GetTempPath(), "RaysLoader.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new SettingsService(directory, importLegacySettings: false);
            var folder = (await settings.LoadAsync()).DefaultOutputDirectory;

            foreach (var choice in new[] { true, false })
            {
                using (var cancelled = Create(settings))
                {
                    Assert.Equal(!choice, cancelled.SubfolderByTitle);
                    cancelled.SubfolderByTitle = choice;
                }

                using (var confirmed = Create(settings))
                {
                    Assert.Equal(!choice, confirmed.SubfolderByTitle);
                    confirmed.Urls = url;
                    confirmed.OutputDirectory = Path.Combine(directory, "OneOff");
                    confirmed.SubfolderByTitle = choice;
                    if (!quickDownload) await confirmed.AnalyzeCommand.ExecuteAsync(null);
                    var queue = new RecordingQueue();
                    Assert.True(quickDownload ? confirmed.QuickDownload(confirmed.BunkrSources[0], queue) : confirmed.TryAddToQueue(queue, startQueue: false));
                    Assert.Equal(choice, Assert.Single(queue.Requests).SubfolderByTitle);
                    await confirmed.SaveOutputPreferenceAsync();
                }

                using (var next = Create(settings)) Assert.Equal(choice, next.SubfolderByTitle);

                settings = new SettingsService(directory, importLegacySettings: false);
                await settings.LoadAsync();
                using var relaunched = Create(settings);
                Assert.Equal(choice, relaunched.SubfolderByTitle);
                Assert.False(relaunched.RememberOutputDirectory);
                Assert.Equal(folder, relaunched.OutputDirectory);
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        static AddDownloadViewModel Create(ISettingsService settings) =>
            new(new RecordingYtDlpService(request => Single(request.Url)), settings, new FakeBunkrInspections(), new FakeBunkrPreviews());
    }

    private static readonly MediaFormat VideoFormat = new("137", "mp4", "1920x1080", "avc1", "none", 4000, 1000);
    private static readonly MediaFormat AudioFormat = new("140", "m4a", "audio only", "none", "mp4a", 128, 100);

    private static MediaMetadata Single(string url) =>
        new(url, "Media", string.Empty, 60, false, false, [VideoFormat, AudioFormat, new("sb0", "mhtml", "48x27", "none", "none", null, null)], "ExampleSite");

    private static async Task<AddDownloadViewModel> AnalyzedAsync(string urls)
    {
        var viewModel = new AddDownloadViewModel(new RecordingYtDlpService(request => Single(request.Url)), new StubSettingsService(), new FakeBunkrInspections(), new FakeBunkrPreviews()) { Urls = urls };
        await viewModel.AnalyzeCommand.ExecuteAsync(null);
        return viewModel;
    }

    private sealed class RecordingYtDlpService(Func<DownloadRequest, MediaMetadata> analyze, Task<MediaMetadata>? first = null) : IYtDlpService
    {
        public List<DownloadRequest> Requests { get; } = [];

        public Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return first is not null && Requests.Count == 1 ? first : Task.FromResult(analyze(request));
        }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubYtDlpService(MediaMetadata metadata) : IYtDlpService
    {
        public Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default) => Task.FromResult(metadata);
        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class AuthenticationFailureService : IYtDlpService
    {
        public Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default) =>
            Task.FromException<MediaMetadata>(new YtDlpException("This media requires authentication. Open Authentication, sign in through your browser, and analyze again."));

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class PerUrlYtDlpService : IYtDlpService
    {
        public Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            var id = new Uri(request.Url).Segments.Last().Trim('/');
            return Task.FromResult(new MediaMetadata(
                request.Url,
                $"Media {id}",
                $"https://example.test/{id}.jpg",
                60,
                false,
                false,
                [],
                "ExampleSite"));
        }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class SignalingYtDlpService(MediaMetadata metadata) : IYtDlpService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public bool WasCancelled { get; private set; }

        public async Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            Started.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }
            return metadata with { Url = request.Url };
        }

        public Task ExecuteAsync(DownloadTask task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class StubSettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new() { DefaultOutputDirectory = AppPaths.UserDownloadsDirectory };
        public string SettingsDirectory => Path.GetTempPath();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public int SaveCount { get; private set; }
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            SaveCount++;
            return Task.CompletedTask;
        }
        public Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
