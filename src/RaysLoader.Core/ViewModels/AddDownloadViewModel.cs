using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.ViewModels;

public sealed partial class AddDownloadViewModel(IYtDlpService ytDlpService, ISettingsService settingsService) : ObservableObject, IDisposable
{
    [ObservableProperty] private string urls = string.Empty;
    [ObservableProperty] private string outputDirectory = settingsService.Current.DefaultOutputDirectory;
    [ObservableProperty] private bool rememberOutputDirectory = settingsService.Current.RememberOutputDirectory;
    [ObservableProperty] private DownloadMode mode = DownloadMode.Video;
    [ObservableProperty] private string videoQuality = NormalizeVideoQuality(settingsService.Current.DefaultVideoQuality);
    [ObservableProperty] private string container = settingsService.Current.DefaultContainer;
    [ObservableProperty] private string audioFormat = settingsService.Current.DefaultAudioFormat;
    [ObservableProperty] private string audioBitrate = settingsService.Current.DefaultAudioBitrate;
    [ObservableProperty] private bool writeSubtitles = settingsService.Current.WriteSubtitles;
    [ObservableProperty] private bool embedMetadata = settingsService.Current.EmbedMetadata;
    [ObservableProperty] private bool writeThumbnail = settingsService.Current.WriteThumbnail;
    [ObservableProperty] private bool downloadPlaylist = settingsService.Current.DownloadPlaylists;
    [ObservableProperty] private AuthenticationMethodOption selectedAuthenticationMethod = AuthenticationOptions.FindMethod(AuthenticationMode.None);
    [ObservableProperty] private BrowserCookieOption selectedBrowser = AuthenticationOptions.FindBrowser(settingsService.Current.BrowserCookies);
    [ObservableProperty] private string cookiesFile = settingsService.Current.CookiesFile;
    [ObservableProperty] private string additionalArguments = string.Empty;
    [ObservableProperty] private MediaFormat? selectedFormat;
    [ObservableProperty] private bool trimEnabled;
    [ObservableProperty] private double trimStartSeconds;
    [ObservableProperty] private double trimEndSeconds;
    [ObservableProperty] private double mediaDurationSeconds;
    [ObservableProperty] private bool canSelectClip;
    [ObservableProperty] private bool exactBoundaries;
    [ObservableProperty] private ClipDownloadMethodOption selectedClipMethod = ClipMethodOptions[0];
    [ObservableProperty] private string errorMessage = string.Empty;
    [ObservableProperty] private string authenticationMessage = string.Empty;
    [ObservableProperty] private bool isAuthenticationExpanded;
    [ObservableProperty] private bool isBusy;
    private MediaMetadata? analyzedMetadata;
    private bool normalizingTrimRange;
    private CancellationTokenSource? analysisCancellation;
    private string analyzedUrlFingerprint = string.Empty;
    // The proxy used by the latest analysis, including one that is still waiting to start.
    private string? analyzedProxy;
    private bool disposed;

    public ObservableCollection<MediaFormat> Formats { get; } = [];
    public ObservableCollection<MediaPreviewItem> Previews { get; } = [];
    public IReadOnlyList<DownloadMode> Modes { get; } = Enum.GetValues<DownloadMode>();
    public IReadOnlyList<string> VideoQualities { get; } = ["best", "2160p", "1440p", "1080p", "720p", "480p", "360p"];
    public IReadOnlyList<string> Containers { get; } = ["mp4", "mkv", "webm"];
    public IReadOnlyList<string> AudioFormats { get; } = ["mp3", "m4a", "opus", "wav"];
    public IReadOnlyList<string> AudioBitrates { get; } = ["320K", "256K", "192K", "128K", "96K"];
    public IReadOnlyList<AuthenticationMethodOption> AuthenticationMethods { get; } = AuthenticationOptions.Methods;
    public IReadOnlyList<BrowserCookieOption> Browsers { get; } = AuthenticationOptions.Browsers;
    // The selection must be one of these instances: a value-equal copy shows as blank in the dropdown.
    private static readonly ClipDownloadMethodOption[] ClipMethodOptions =
    [
        new("Full quality, then trim (reliable)", ClipDownloadMethod.DownloadThenTrim),
        new("Partial download (source-dependent)", ClipDownloadMethod.PartialDownload),
        new("Fast partial download (may lower quality)", ClipDownloadMethod.FastPartialDownload),
    ];
    public IReadOnlyList<ClipDownloadMethodOption> ClipMethods => ClipMethodOptions;
    public string TrimStartDisplay => FormatTimelineTime(TrimStartSeconds);
    public string TrimEndDisplay => FormatTimelineTime(TrimEndSeconds);
    public string TrimLengthDisplay => FormatTimelineTime(Math.Max(0, TrimEndSeconds - TrimStartSeconds));
    public string MediaDurationDisplay => FormatTimelineTime(MediaDurationSeconds);
    public bool UsesBrowserAuthentication => SelectedAuthenticationMethod.Mode is AuthenticationMode.Browser;
    public bool UsesCookiesFile => SelectedAuthenticationMethod.Mode is AuthenticationMode.CookiesFile;
    /// <summary>
    /// A format ID belongs to one video, so an exact format can only be chosen for a
    /// single link that is not a playlist.
    /// </summary>
    public bool CanSelectExactFormat => Previews.Count == 1 && analyzedMetadata is { IsPlaylist: false };
    public string ExactFormatHint => Previews.Count > 1
        ? "Exact formats are only available for a single link. The options above apply to every link."
        : analyzedMetadata is { IsPlaylist: true }
            ? "Exact formats are only available for a single video. The options above apply to the whole playlist."
            : string.Empty;
    public bool HasExactFormatHint => ExactFormatHint.Length > 0;
    public bool CanQueue => !IsBusy && Previews.Count > 0 && Previews.All(preview => preview.IsReady) &&
                            analyzedUrlFingerprint.Equals(CreateUrlFingerprint(Urls), StringComparison.Ordinal);
    public string PreviewStatus => IsBusy
        ? Previews.Count > 1 ? $"Reading {Previews.Count} media links..." : "Reading media details..."
        : Previews.Count == 0 ? "Paste a media link to begin." :
        Previews.All(preview => preview.IsReady) ?
            (Previews.Count == 1 ? "Preview ready" : $"{Previews.Count} previews ready") :
            "Some links could not be identified";
    public string UrlInputSummary
    {
        get
        {
            var (valid, invalid, _) = UrlInputParser.Classify(Urls);
            if (valid.Count == 0 && invalid == 0) return "Enter one URL per line.";
            var ready = valid.Count == 1 ? "1 URL ready to queue" : $"{valid.Count} URLs ready to queue";
            return invalid == 0 ? ready : $"{ready} | {invalid} invalid line{(invalid == 1 ? string.Empty : "s")}";
        }
    }

    partial void OnUrlsChanged(string value)
    {
        OnPropertyChanged(nameof(UrlInputSummary));
        ScheduleAutomaticAnalysis();
    }

    // Mode is shown as a segmented choice, one bindable flag per option.
    public bool IsVideoMode
    {
        get => Mode is DownloadMode.Video;
        set { if (value) Mode = DownloadMode.Video; }
    }

    public bool IsVideoOnlyMode
    {
        get => Mode is DownloadMode.VideoOnly;
        set { if (value) Mode = DownloadMode.VideoOnly; }
    }

    public bool IsAudioOnlyMode
    {
        get => Mode is DownloadMode.AudioOnly;
        set { if (value) Mode = DownloadMode.AudioOnly; }
    }

    // Only the options yt-dlp uses for the selected mode are shown.
    public bool ShowsVideoQuality => Mode is not DownloadMode.AudioOnly;
    public bool ShowsContainer => Mode is DownloadMode.Video;
    public bool ShowsAudioOptions => Mode is DownloadMode.AudioOnly;

    partial void OnModeChanged(DownloadMode value)
    {
        OnPropertyChanged(nameof(IsVideoMode));
        OnPropertyChanged(nameof(IsVideoOnlyMode));
        OnPropertyChanged(nameof(IsAudioOnlyMode));
        OnPropertyChanged(nameof(ShowsVideoQuality));
        OnPropertyChanged(nameof(ShowsContainer));
        OnPropertyChanged(nameof(ShowsAudioOptions));
        RefreshFormats();
    }

    // The preference decides whether a link is one video or a whole playlist, so the
    // details already read for it, and the clip and format choices, no longer apply.
    partial void OnDownloadPlaylistChanged(bool value)
    {
        if (!string.IsNullOrWhiteSpace(Urls)) ScheduleAutomaticAnalysis();
    }

    // A preview has to reach the website the way the download will. Every other advanced
    // argument only affects the download, so it leaves the preview alone.
    partial void OnAdditionalArgumentsChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(Urls) && CurrentProxy != analyzedProxy) ScheduleAutomaticAnalysis();
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanQueue));
        OnPropertyChanged(nameof(PreviewStatus));
    }

    partial void OnSelectedAuthenticationMethodChanged(AuthenticationMethodOption value)
    {
        OnPropertyChanged(nameof(UsesBrowserAuthentication));
        OnPropertyChanged(nameof(UsesCookiesFile));
        AuthenticationMessage = string.Empty;
    }

    partial void OnTrimStartSecondsChanged(double value)
    {
        if (!normalizingTrimRange)
        {
            var maximum = Math.Max(0, MediaDurationSeconds);
            var clamped = Math.Clamp(value, 0, maximum);
            if (TrimEndSeconds > 0) clamped = Math.Min(clamped, TrimEndSeconds);
            if (!clamped.Equals(value))
            {
                normalizingTrimRange = true;
                TrimStartSeconds = clamped;
                normalizingTrimRange = false;
            }
        }
        OnPropertyChanged(nameof(TrimStartDisplay));
        OnPropertyChanged(nameof(TrimLengthDisplay));
    }

    partial void OnTrimEndSecondsChanged(double value)
    {
        if (!normalizingTrimRange)
        {
            var clamped = Math.Clamp(value, TrimStartSeconds, Math.Max(TrimStartSeconds, MediaDurationSeconds));
            if (!clamped.Equals(value))
            {
                normalizingTrimRange = true;
                TrimEndSeconds = clamped;
                normalizingTrimRange = false;
            }
        }
        OnPropertyChanged(nameof(TrimEndDisplay));
        OnPropertyChanged(nameof(TrimLengthDisplay));
    }

    partial void OnMediaDurationSecondsChanged(double value)
    {
        if (TrimStartSeconds > value) TrimStartSeconds = value;
        if (TrimEndSeconds > value) TrimEndSeconds = value;
        OnPropertyChanged(nameof(MediaDurationDisplay));
    }

    [RelayCommand]
    private Task AnalyzeAsync() => StartAnalysisAsync(debounce: false);

    private async Task StartAnalysisAsync(bool debounce)
    {
        if (disposed) return;
        analyzedProxy = CurrentProxy;
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref analysisCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();
        if (debounce)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(550), cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return;
            }
            // The delay can end just before a newer analysis replaces this one.
            if (!ReferenceEquals(analysisCancellation, cancellation)) return;
        }

        await AnalyzeUrlsAsync(cancellation);
    }

    private async Task AnalyzeUrlsAsync(CancellationTokenSource operation)
    {
        ErrorMessage = string.Empty;
        analyzedUrlFingerprint = string.Empty;
        Previews.Clear();
        OnPropertyChanged(nameof(CanQueue));
        OnPropertyChanged(nameof(PreviewStatus));
        IsBusy = true;
        try
        {
            var uris = UrlInputParser.Parse(Urls);
            ValidateAuthentication();
            foreach (var uri in uris) Previews.Add(new MediaPreviewItem(uri.AbsoluteUri));
            OnPropertyChanged(nameof(PreviewStatus));

            MediaMetadata? firstMetadata = null;
            foreach (var preview in Previews.ToArray())
            {
                operation.Token.ThrowIfCancellationRequested();
                try
                {
                    var metadata = await ytDlpService.AnalyzeAsync(
                        BuildProbeRequest(preview.Url),
                        operation.Token);
                    if (!ReferenceEquals(analysisCancellation, operation)) return;
                    firstMetadata ??= metadata;
                    preview.Title = metadata.Title;
                    preview.ThumbnailUrl = metadata.ThumbnailUrl;
                    preview.Source = metadata.ExtractorName.Length > 0 ? metadata.ExtractorName : "Detected media";
                    preview.Message = metadata.IsPlaylist ? "Playlist" : FormatDuration(metadata.DurationSeconds);
                    preview.State = MediaPreviewState.Ready;
                }
                catch (OperationCanceledException) when (operation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    if (!ReferenceEquals(analysisCancellation, operation)) return;
                    preview.Title = "Preview unavailable";
                    preview.Source = GetSourceName(preview.Url);
                    preview.Message = string.IsNullOrWhiteSpace(exception.Message)
                        ? "Ray's Loader could not identify this link."
                        : exception.Message;
                    preview.State = MediaPreviewState.Failed;
                    HandleAuthenticationError(exception.Message);
                }
            }

            if (firstMetadata is not null) ApplyPrimaryMetadata(firstMetadata);
            else ResetTimeline();
            if (Previews.Any(preview => preview.HasFailed))
            {
                ErrorMessage = Previews.Count == 1
                    ? Previews[0].Message
                    : $"{Previews.Count(preview => preview.HasFailed)} of {Previews.Count} links could not be identified. Review the previews below.";
            }
            else
            {
                analyzedUrlFingerprint = CreateUrlFingerprint(Urls);
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (ReferenceEquals(analysisCancellation, operation))
            {
                Previews.Clear();
                ResetTimeline();
            }
        }
        catch (Exception exception)
        {
            if (!ReferenceEquals(analysisCancellation, operation)) return;
            ErrorMessage = string.IsNullOrWhiteSpace(exception.Message)
                ? "Ray's Loader could not analyze this URL."
                : exception.Message;
            ResetTimeline();
            HandleAuthenticationError(exception.Message);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref analysisCancellation, null, operation), operation))
            {
                operation.Dispose();
                IsBusy = false;
                OnPropertyChanged(nameof(CanQueue));
                OnPropertyChanged(nameof(PreviewStatus));
            }
        }
    }

    public IReadOnlyList<DownloadRequest> CreateRequests()
    {
        ErrorMessage = string.Empty;
        ValidateAuthentication();
        var parsedUrls = UrlInputParser.Parse(Urls);
        if (!CanQueue) throw new FormatException("Wait for every media preview to finish before adding these links to the queue.");
        if (TrimEnabled && parsedUrls.Count != 1) throw new FormatException("Clip trimming supports one URL at a time.");
        if (TrimEnabled && (TrimStartSeconds < 0 || TrimEndSeconds <= TrimStartSeconds)) throw new FormatException("The clip end must be later than the nonnegative start.");
        if (TrimEnabled && analyzedMetadata is null) throw new FormatException("Analyze the URL before enabling clip selection.");
        if (TrimEnabled && analyzedMetadata?.IsPlaylist is true) throw new FormatException("Clip trimming is not available for playlists.");
        if (TrimEnabled && analyzedMetadata?.IsLive is true) throw new FormatException("Clip trimming is not available for live streams.");
        if (TrimEnabled && analyzedMetadata?.DurationSeconds is { } duration && TrimEndSeconds > duration) throw new FormatException("The clip end cannot exceed the media duration.");
        if (TrimEnabled && SelectedClipMethod.Method is ClipDownloadMethod.DownloadThenTrim && Mode is DownloadMode.VideoOnly) throw new FormatException("Full-quality download-then-trim requires Video or Audio Only mode. Choose Partial Download for Video Only mode.");
        if (TrimEnabled && SelectedClipMethod.Method is ClipDownloadMethod.DownloadThenTrim && ExactBoundaries) throw new FormatException("Precise cuts require a partial-download clip method. Turn off Precise cuts or choose Partial Download.");
        return parsedUrls.Select(uri => BuildRequest(uri.AbsoluteUri)).ToArray();
    }

    public MediaPreviewItem? FindPreview(string url) =>
        Previews.FirstOrDefault(preview => preview.Url.Equals(url, StringComparison.Ordinal));

    public void Dispose()
    {
        disposed = true;
        var cancellation = Interlocked.Exchange(ref analysisCancellation, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
    }

    /// <summary>
    /// Saves the remember-folder choice. When it is on, the folder used for this
    /// download becomes the default for the next one. Call after the requests are queued.
    /// </summary>
    public async Task SaveOutputPreferenceAsync(CancellationToken cancellationToken = default)
    {
        var settings = settingsService.Current;
        var folder = RememberOutputDirectory ? AppPaths.ResolveOutputDirectory(OutputDirectory) : settings.DefaultOutputDirectory;
        if (settings.RememberOutputDirectory == RememberOutputDirectory &&
            string.Equals(settings.DefaultOutputDirectory, folder, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        settings.RememberOutputDirectory = RememberOutputDirectory;
        settings.DefaultOutputDirectory = folder;
        await settingsService.SaveAsync(settings, cancellationToken);
    }

    /// <summary>A preview does not depend on the format or clip, which are chosen from its result.</summary>
    private DownloadRequest BuildProbeRequest(string url) => BuildRequest(url) with
    {
        VideoFormatId = string.Empty,
        AudioFormatId = string.Empty,
        Trim = new TrimRange(),
    };

    // Checked here as well as in the dialog, so that no other path can queue a batch or a
    // playlist with the format ID of a single video.
    private MediaFormat? ExactFormat => CanSelectExactFormat && SelectedFormat is { } format && IsUsable(format, Mode) ? format : null;

    private DownloadRequest BuildRequest(string url) => new()
    {
        Url = url,
        OutputDirectory = AppPaths.ResolveOutputDirectory(OutputDirectory),
        Mode = Mode,
        VideoQuality = VideoQuality.Equals("Best", StringComparison.OrdinalIgnoreCase) ? "best" : VideoQuality,
        Container = Container,
        AudioFormat = AudioFormat,
        AudioBitrate = AudioBitrate,
        WriteSubtitles = WriteSubtitles,
        EmbedMetadata = EmbedMetadata,
        WriteThumbnail = WriteThumbnail,
        DownloadPlaylist = DownloadPlaylist,
        CookiesFile = UsesCookiesFile ? CookiesFile : string.Empty,
        BrowserCookies = UsesBrowserAuthentication ? SelectedBrowser.Value : string.Empty,
        AdditionalArguments = AdditionalArguments,
        FilenameTemplate = settingsService.Current.FilenameTemplate,
        VideoFormatId = ExactFormat is { } video && HasCodec(video.VideoCodec) ? video.Id : string.Empty,
        AudioFormatId = ExactFormat is { } audio && !HasCodec(audio.VideoCodec) ? audio.Id : string.Empty,
        Trim = new TrimRange(TrimEnabled, TrimStartSeconds, TrimEndSeconds, ExactBoundaries, SelectedClipMethod.Method),
    };

    private string? CurrentProxy => YtDlpArgumentBuilder.EffectiveProxy(
        settingsService.Current,
        new DownloadRequest { Url = string.Empty, OutputDirectory = string.Empty, AdditionalArguments = AdditionalArguments });

    private void ResetTimeline()
    {
        analyzedMetadata = null;
        SelectedFormat = null;
        RefreshFormats();
        MediaDurationSeconds = 0;
        TrimStartSeconds = 0;
        TrimEndSeconds = 0;
        CanSelectClip = false;
        TrimEnabled = false;
    }

    /// <summary>
    /// Lists the formats the current mode can use. The selection is kept only when it is
    /// still in the list, so a format from another mode or link never stays behind.
    /// </summary>
    private void RefreshFormats()
    {
        var selected = SelectedFormat;
        Formats.Clear();
        if (CanSelectExactFormat)
        {
            foreach (var format in analyzedMetadata!.Formats.Where(format => IsUsable(format, Mode))) Formats.Add(format);
        }
        SelectedFormat = selected is not null && Formats.Contains(selected) ? selected : null;
        OnPropertyChanged(nameof(CanSelectExactFormat));
        OnPropertyChanged(nameof(ExactFormatHint));
        OnPropertyChanged(nameof(HasExactFormatHint));
    }

    private static bool IsUsable(MediaFormat format, DownloadMode mode) => mode switch
    {
        DownloadMode.VideoOnly => HasCodec(format.VideoCodec),
        DownloadMode.AudioOnly => HasCodec(format.AudioCodec) && !HasCodec(format.VideoCodec),
        _ => HasCodec(format.VideoCodec) || HasCodec(format.AudioCodec),
    };

    private static bool HasCodec(string codec) => codec.Length > 0 && codec != "none";

    private void ScheduleAutomaticAnalysis()
    {
        if (disposed) return;
        analyzedUrlFingerprint = string.Empty;
        ErrorMessage = string.Empty;
        Previews.Clear();
        ResetTimeline();
        OnPropertyChanged(nameof(CanQueue));
        OnPropertyChanged(nameof(PreviewStatus));
        if (string.IsNullOrWhiteSpace(Urls))
        {
            var previous = Interlocked.Exchange(ref analysisCancellation, null);
            previous?.Cancel();
            previous?.Dispose();
            IsBusy = false;
            return;
        }
        IsBusy = true;
        _ = StartAnalysisAsync(debounce: true);
    }

    private void ApplyPrimaryMetadata(MediaMetadata metadata)
    {
        analyzedMetadata = metadata;
        MediaDurationSeconds = Math.Max(0, metadata.DurationSeconds ?? 0);
        TrimStartSeconds = 0;
        TrimEndSeconds = MediaDurationSeconds;
        CanSelectClip = Previews.Count == 1 && MediaDurationSeconds > 0 && !metadata.IsPlaylist && !metadata.IsLive;
        if (!CanSelectClip) TrimEnabled = false;
        RefreshFormats();
    }

    private void HandleAuthenticationError(string message)
    {
        if (!IsAuthenticationError(message)) return;
        IsAuthenticationExpanded = true;
        if (SelectedAuthenticationMethod.Mode is AuthenticationMode.None)
        {
            var preferredMode = settingsService.Current.AuthenticationMode is AuthenticationMode.None
                ? AuthenticationMode.Browser
                : settingsService.Current.AuthenticationMode;
            SelectedAuthenticationMethod = AuthenticationOptions.FindMethod(preferredMode);
        }
        AuthenticationMessage = "Sign in to this website with the selected browser, then retry the preview.";
    }

    public Uri GetSourceWebsiteUri()
    {
        var uri = UrlInputParser.Parse(Urls).First();
        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }

    private void ValidateAuthentication()
    {
        if (UsesCookiesFile)
        {
            if (string.IsNullOrWhiteSpace(CookiesFile))
                throw new FormatException("Choose a cookies.txt file before using cookie-file authentication.");
            if (!File.Exists(CookiesFile))
                throw new FormatException("The selected cookies file could not be found.");
        }
    }

    private static bool IsAuthenticationError(string message) =>
        message.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("sign in", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("log in", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("login", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("cookies", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("age restricted", StringComparison.OrdinalIgnoreCase);

    private static string CreateUrlFingerprint(string value)
    {
        try
        {
            return string.Join('\n', UrlInputParser.Parse(value).Select(uri => uri.AbsoluteUri));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    private static string GetSourceName(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host.Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase) : "Unknown source";

    private static string FormatDuration(double? seconds)
    {
        if (seconds is null or <= 0) return "Media ready";
        var duration = TimeSpan.FromSeconds(seconds.Value);
        return duration.TotalHours >= 1 ? duration.ToString(@"h\:mm\:ss") : duration.ToString(@"m\:ss");
    }

    private static string FormatTimelineTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss")
            : time.ToString(@"m\:ss");
    }

    private static string NormalizeVideoQuality(string? quality)
    {
        string[] choices = ["best", "2160p", "1440p", "1080p", "720p", "480p", "360p"];
        return choices.FirstOrDefault(choice => choice.Equals(quality, StringComparison.OrdinalIgnoreCase)) ?? "best";
    }
}

public sealed record ClipDownloadMethodOption(string Label, ClipDownloadMethod Method);
