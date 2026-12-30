using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RaysLoader.Models;
using RaysLoader.Services;
using RaysLoader.Settings;

namespace RaysLoader.ViewModels;

public sealed partial class AddDownloadViewModel(
    IYtDlpService ytDlpService,
    ISettingsService settingsService,
    IBunkrInspectionService bunkrInspectionService,
    IBunkrPreviewService bunkrPreviewService,
    IFreeSpaceService? freeSpaceService = null) : ObservableObject, IDisposable
{
    [ObservableProperty] private string urls = string.Empty;
    [ObservableProperty] private string outputDirectory = settingsService.Current.DefaultOutputDirectory;
    [ObservableProperty] private bool rememberOutputDirectory = settingsService.Current.RememberOutputDirectory;

    /// <summary>Starts as last confirmed. Remembering the folder never includes the subfolder.</summary>
    [ObservableProperty] private bool subfolderByTitle = settingsService.Current.SubfolderByTitle;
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

    /// <summary>Says that the known sizes do not fit in the output folder. It never keeps anything from being queued.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSpaceWarning))]
    private string spaceWarning = string.Empty;

    /// <summary>The album whose files are being chosen. The dialog shows its picker instead of everything else.</summary>
    [ObservableProperty] private BunkrSourceViewModel? openAlbum;
    private MediaMetadata? analyzedMetadata;
    private bool normalizingTrimRange;
    private CancellationTokenSource? analysisCancellation;
    private string analyzedUrlFingerprint = string.Empty;
    // The proxy used by the latest analysis, including one that is still waiting to start.
    private string? analyzedProxy;
    // The proxy that the Bunkr listings were read with. It comes from the settings alone, because the
    // arguments of this dialog are for yt-dlp only.
    private string? bunkrProxy;
    // Null until the first link, because before that no proxy matters.
    private AppSettings? observedSettings;
    private SynchronizationContext? settingsContext;
    private bool disposed;
    // The valid lines of the text box, in their order. Only these decide what is queued.
    private IReadOnlyList<PastedLink> links = [];
    private BunkrTotals totals = BunkrTotals.None;
    // Files that this dialog has added already, before adding a batch failed.
    private readonly BunkrFileSet queuedFiles = new();
    // What each source stands for. See PastedLink.Key.
    private readonly Dictionary<BunkrSourceViewModel, object> bunkrKeys = [];

    private const int MaximumAnalyses = 4;
    // Previews name pictures and formats that a site can change or let expire.
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(5);
    private readonly Dictionary<PreviewKey, (MediaMetadata Metadata, long ReadAt)> readPreviews = [];
    // The folder that was asked for its free space last, and the answer.
    private (string Directory, long? Bytes)? freeSpace;
    private bool isCheckingSpace;
    private bool spaceCheckRequested;

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    public ObservableCollection<MediaFormat> Formats { get; } = [];
    /// <summary>One for every link that yt-dlp reads. Bunkr links are in <see cref="BunkrSources"/> instead.</summary>
    public ObservableCollection<MediaPreviewItem> Previews { get; } = [];
    public ObservableCollection<BunkrSourceViewModel> BunkrSources { get; } = [];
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
    public bool CanQueue => !IsBusy && Previews.Count + totals.Files > 0 && Previews.All(preview => preview.IsReady) &&
                            BunkrSources.All(source => source.AllowsBatch) && analyzedUrlFingerprint.Length > 0 &&
                            analyzedUrlFingerprint.Equals(CreateUrlFingerprint(Urls), StringComparison.Ordinal);
    public bool HasSpaceWarning => SpaceWarning.Length > 0;
    public bool HasBunkrLinks => BunkrSources.Count > 0;
    private bool HasOrdinaryLinks => links.Any(link => link.IsOrdinary);

    /// <summary>The format, clip, sign-in and argument options are for yt-dlp only. They stay hidden when every link is from Bunkr.</summary>
    public bool ShowsMediaOptions => HasOrdinaryLinks || !HasBunkrLinks;
    public bool ShowsMixedHint => HasOrdinaryLinks && HasBunkrLinks;
    public string OutputSectionNumber => ShowsMediaOptions ? "03" : "02";
    public bool IsChoosingFiles => OpenAlbum is not null;

    /// <summary>What adding the batch would do. Empty without Bunkr links, where the previews already say it.</summary>
    public string QueueSummary
    {
        get
        {
            if (!HasBunkrLinks) return string.Empty;
            var pending = BunkrSources.Count(source => source.IsPending);
            if (pending > 0) return $"Reading {BunkrPickerViewModel.Count(pending, "Bunkr link")}. The queue buttons wait for {(pending == 1 ? "it" : "them")}.";
            if (BunkrSources.Any(source => source.HasFailed)) return "Retry or remove the Bunkr links that could not be read.";
            if (BunkrSources.Any(source => !source.AllowsBatch)) return "Files are missing from an album. Retry it, or accept the files that are listed.";

            var parts = new List<string>();
            if (totals.Files > 0) parts.Add($"{BunkrPickerViewModel.Count(totals.Files, "Bunkr file")} to add ({totals.Size})");
            if (Previews.Count > 0) parts.Add($"{BunkrPickerViewModel.Count(Previews.Count, "other link")} to add");
            if (parts.Count == 0) parts.Add("Nothing to add yet. Choose files, or use quick download");
            if (totals.Duplicates > 0) parts.Add($"{BunkrPickerViewModel.Count(totals.Duplicates, "duplicate")} left out");
            if (totals.WithoutFiles > 0) parts.Add($"{BunkrPickerViewModel.Count(totals.WithoutFiles, "link")} without usable files skipped");
            if (totals.WithoutSelection > 0) parts.Add($"{BunkrPickerViewModel.Count(totals.WithoutSelection, "link")} without a selection skipped");
            return string.Join("  /  ", parts);
        }
    }

    public string PreviewStatus => HasBunkrLinks && !HasOrdinaryLinks
        ? BunkrSources.Any(source => source.IsPending) ? "Reading Bunkr links..."
            : BunkrSources.Any(source => source.HasFailed || source.NeedsConsent) ? "A Bunkr link needs attention"
            : "Bunkr links ready"
        : IsBusy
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
            var bunkr = links.Count(link => !link.IsOrdinary);
            var ready = bunkr > 0 ? $"{BunkrPickerViewModel.Count(valid.Count, "link")}, {bunkr} from Bunkr"
                : valid.Count == 1 ? "1 URL ready to queue" : $"{valid.Count} URLs ready to queue";
            return invalid == 0 ? ready : $"{ready} | {invalid} invalid line{(invalid == 1 ? string.Empty : "s")}";
        }
    }

    partial void OnUrlsChanged(string value)
    {
        ObserveSettings();
        RecognizeLinks();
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

    partial void OnOutputDirectoryChanged(string value) => CheckSpace();
    partial void OnSelectedFormatChanged(MediaFormat? value) => CheckSpace();
    partial void OnTrimEnabledChanged(bool value) => CheckSpace();

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanQueue));
        OnPropertyChanged(nameof(PreviewStatus));
        OnPropertyChanged(nameof(QueueSummary));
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

    partial void OnOpenAlbumChanged(BunkrSourceViewModel? value) => OnPropertyChanged(nameof(IsChoosingFiles));

    /// <summary>Reads every link again, including Bunkr links that were already read.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task AnalyzeAsync() => StartAnalysisAsync(debounce: false, refreshBunkr: true);

    /// <summary>For a sign-in, which only yt-dlp uses. Reading an album again would take long and change nothing.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RetryPreviewsAsync() => StartAnalysisAsync(debounce: false);

    private async Task StartAnalysisAsync(bool debounce, bool refreshBunkr = false)
    {
        if (disposed) return;
        DropStaleListings();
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

        // Each Bunkr link has its own cancellation, so that a change to another link does not make a
        // slow listing start over. A broken line elsewhere does not keep them from being read either.
        var bunkr = Task.WhenAll(BunkrSources.ToArray().Select(source => source.InspectAsync(refreshBunkr)));
        // Whoever asks for the details wants to have them read again.
        await AnalyzeUrlsAsync(cancellation, reuse: debounce);
        await bunkr;
    }

    private async Task AnalyzeUrlsAsync(CancellationTokenSource operation, bool reuse)
    {
        // Taken now, because a newer analysis disposes of this operation.
        var cancellation = operation.Token;
        ErrorMessage = string.Empty;
        analyzedUrlFingerprint = string.Empty;
        Previews.Clear();
        OnPropertyChanged(nameof(CanQueue));
        OnPropertyChanged(nameof(PreviewStatus));
        IsBusy = true;
        try
        {
            var uris = UrlInputParser.Parse(Urls).Where(uri => new PastedLink(uri).IsOrdinary).ToArray();
            if (uris.Length > 0) ValidateAuthentication();
            foreach (var uri in uris) Previews.Add(new MediaPreviewItem(uri.AbsoluteUri));
            OnPropertyChanged(nameof(PreviewStatus));

            var results = await ReadPreviewsAsync(operation, cancellation, reuse);
            if (results is null) return;
            // The first link decides, and not the one that was read first.
            var firstMetadata = results.FirstOrDefault(metadata => metadata is not null);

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

    /// <summary>
    /// Reads the previews, several at once, and shows each as soon as it is there. Returns the details in
    /// the order of the links, with null for those that failed, or null when a newer analysis took over.
    /// </summary>
    private async Task<MediaMetadata?[]?> ReadPreviewsAsync(CancellationTokenSource operation, CancellationToken cancellation, bool reuse)
    {
        var results = new MediaMetadata?[Previews.Count];
        var waiting = new List<PreviewRead>();
        // The sign-in can change when a link asks for one. That must not depend on which link is faster,
        // so every request is made before the first one runs.
        for (var index = 0; index < results.Length; index++)
        {
            var preview = Previews[index];
            try
            {
                var request = BuildProbeRequest(preview.Url);
                var key = CreatePreviewKey(request);
                if (reuse && FindRead(key) is { } known) ShowDetails(preview, results[index] = known);
                else waiting.Add(new(index, preview, request, key, MediaSite.KeyOf(preview.Url)));
            }
            catch (Exception exception)
            {
                ShowFailure(preview, exception);
            }
        }

        // yt-dlp writes its cookies back to the file when it ends, so only one can use it at a time.
        var limit = UsesCookiesFile ? 1 : Math.Clamp(settingsService.Current.MaximumSimultaneousDownloads, 1, MaximumAnalyses);
        var running = new List<(PreviewRead Read, Task<MediaMetadata> Result)>();
        try
        {
            while (waiting.Count + running.Count > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                while (running.Count < limit &&
                    waiting.Find(read => running.Count(other => other.Read.Site == read.Site) < MediaSite.PreferredConcurrency) is { } next)
                {
                    waiting.Remove(next);
                    running.Add((next, AnalyzeAsync(next.Request, cancellation)));
                }

                await Task.WhenAny(running.Select(item => item.Result));
                if (!ReferenceEquals(analysisCancellation, operation)) return null;
                foreach (var ended in running.Where(item => item.Result.IsCompleted).ToArray())
                {
                    running.Remove(ended);
                    try
                    {
                        var metadata = await ended.Result;
                        results[ended.Read.Index] = metadata;
                        Remember(ended.Read.Key, metadata);
                        ShowDetails(ended.Read.Preview, metadata);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        ShowFailure(ended.Read.Preview, exception);
                    }
                }
            }
        }
        finally
        {
            // Those that are left were cancelled, and nobody waits for how they end.
            foreach (var (_, result) in running) _ = result.ContinueWith(static task => task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        return results;
    }

    /// <summary>A service that fails before it waits for anything fails only its own link.</summary>
    private async Task<MediaMetadata> AnalyzeAsync(DownloadRequest request, CancellationToken cancellation) =>
        await ytDlpService.AnalyzeAsync(request, cancellation);

    private static void ShowDetails(MediaPreviewItem preview, MediaMetadata metadata)
    {
        preview.Title = metadata.Title;
        preview.PlaylistTitle = metadata.IsPlaylist ? metadata.Title : string.Empty;
        preview.ThumbnailUrl = metadata.ThumbnailUrl;
        preview.Source = metadata.ExtractorName.Length > 0 ? metadata.ExtractorName : "Detected media";
        preview.Message = metadata.IsPlaylist ? "Playlist" : FormatDuration(metadata.DurationSeconds);
        preview.State = MediaPreviewState.Ready;
    }

    private void ShowFailure(MediaPreviewItem preview, Exception exception)
    {
        preview.Title = "Preview unavailable";
        preview.Source = GetSourceName(preview.Url);
        preview.Message = string.IsNullOrWhiteSpace(exception.Message)
            ? "Ray's Loader could not identify this link."
            : exception.Message;
        preview.State = MediaPreviewState.Failed;
        HandleAuthenticationError(exception.Message);
    }

    /// <summary>Everything that decides what a preview shows. Null with a sign-in, because that can end or change without a trace here.</summary>
    private PreviewKey? CreatePreviewKey(DownloadRequest request) => request.CookiesFile.Length > 0 || request.BrowserCookies.Length > 0
        ? null
        : new PreviewKey(request.Url, request.DownloadPlaylist, CurrentProxy, settingsService.Current.YtDlpPath);

    private MediaMetadata? FindRead(PreviewKey? key) =>
        key is not null && readPreviews.TryGetValue(key, out var read) && Time.GetElapsedTime(read.ReadAt) < PreviewLifetime ? read.Metadata : null;

    private void Remember(PreviewKey? key, MediaMetadata metadata)
    {
        // A live stream can end at any moment.
        if (key is null || metadata.IsLive) return;
        foreach (var old in readPreviews.Where(read => Time.GetElapsedTime(read.Value.ReadAt) >= PreviewLifetime).ToArray()) readPreviews.Remove(old.Key);
        readPreviews[key] = (metadata, Time.GetTimestamp());
    }

    public IReadOnlyList<DownloadRequest> CreateRequests()
    {
        ApplySettingsProxy();
        ErrorMessage = string.Empty;
        var pasted = UrlInputParser.Parse(Urls).Select(uri => new PastedLink(uri)).ToArray();
        // The options below belong to yt-dlp, so they cannot be wrong for a Bunkr file.
        var ordinaryCount = pasted.Count(link => link.IsOrdinary);
        if (ordinaryCount > 0) ValidateAuthentication();
        if (!CanQueue) throw new FormatException("Wait for every media preview to finish before adding these links to the queue.");
        if (ordinaryCount > 0) ValidateClip(ordinaryCount);

        var requests = new List<DownloadRequest>();
        var files = new BunkrFileSet(queuedFiles);
        foreach (var link in pasted)
        {
            if (link.IsOrdinary) requests.Add(BuildRequest(link.Uri.AbsoluteUri));
            else if (FindSource(link) is { } source) requests.AddRange(BuildRequests(source, files));
        }

        return requests;
    }

    private void ValidateClip(int linkCount)
    {
        if (TrimEnabled && linkCount != 1) throw new FormatException("Clip trimming supports one URL at a time.");
        if (TrimEnabled && (TrimStartSeconds < 0 || TrimEndSeconds <= TrimStartSeconds)) throw new FormatException("The clip end must be later than the nonnegative start.");
        if (TrimEnabled && analyzedMetadata is null) throw new FormatException("Analyze the URL before enabling clip selection.");
        if (TrimEnabled && analyzedMetadata?.IsPlaylist is true) throw new FormatException("Clip trimming is not available for playlists.");
        if (TrimEnabled && analyzedMetadata?.IsLive is true) throw new FormatException("Clip trimming is not available for live streams.");
        if (TrimEnabled && analyzedMetadata?.DurationSeconds is { } duration && TrimEndSeconds > duration) throw new FormatException("The clip end cannot exceed the media duration.");
        if (TrimEnabled && SelectedClipMethod.Method is ClipDownloadMethod.DownloadThenTrim && Mode is DownloadMode.VideoOnly) throw new FormatException("Full-quality download-then-trim requires Video or Audio Only mode. Choose Partial Download for Video Only mode.");
        if (TrimEnabled && SelectedClipMethod.Method is ClipDownloadMethod.DownloadThenTrim && ExactBoundaries) throw new FormatException("Precise cuts require a partial-download clip method. Turn off Precise cuts or choose Partial Download.");
    }

    public MediaPreviewItem? FindPreview(string url) =>
        Previews.FirstOrDefault(preview => preview.Url.Equals(url, StringComparison.Ordinal));

    /// <summary>
    /// What the queue shows for a request. A Bunkr file gets a preview only if one is in memory
    /// already, and never its link, because the queue would request that itself.
    /// </summary>
    public MediaPreviewItem? FindPreview(DownloadRequest request) => request.BunkrFile is not { } original
        ? FindPreview(request.Url)
        : new MediaPreviewItem(request.Url)
        {
            Title = original.Name,
            Source = "Bunkr",
            ThumbnailImage = original.Uuid is { } uuid ? bunkrPreviewService.FindLoaded(uuid) : null,
            State = MediaPreviewState.Ready,
        };

    /// <summary>
    /// Adds the whole batch to the queue, and then starts the queue if asked to. Returns false and
    /// sets <see cref="ErrorMessage"/> when that is not possible.
    /// </summary>
    public bool TryAddToQueue(IDownloadQueueService queue, bool startQueue) => TryQueue(() =>
    {
        foreach (var request in CreateRequests()) Enqueue(queue, request, startImmediately: false);
        if (startQueue) queue.StartQueued();
    });

    /// <summary>
    /// Adds a whole album to the downloads list, which reads its file list and starts every file that
    /// can be downloaded. It does not wait for the listing, so the dialog can close at once. Selections,
    /// filters and the other links do not matter, and downloads that wait in the queue already are not
    /// started. Returns whether it added the album.
    /// </summary>
    public bool QuickDownload(BunkrSourceViewModel album, IDownloadQueueService queue)
    {
        if (disposed || !BunkrSources.Contains(album)) return false;
        // Ends what is read through an old proxy, because the list would not go on with that.
        ApplySettingsProxy();
        if (!album.CanQuickDownload) return false;
        return TryQueue(() =>
        {
            var request = DownloadRequest.ForBunkrAlbum(album.Source!.Page, AppPaths.ResolveOutputDirectory(OutputDirectory)) with { SubfolderByTitle = SubfolderByTitle };
            album.HandOver();
            queue.Enqueue(request, album.Title);
            album.MarkQueued();
            if (ReferenceEquals(OpenAlbum, album)) OpenAlbum = null;
        });
    }

    /// <summary>Whether the dialog still has something to do after a quick download.</summary>
    public bool HasOtherWork => HasOrdinaryLinks || UrlInputParser.Classify(Urls).InvalidCount > 0 ||
        BunkrSources.Any(source => !source.IsQueued && source.State is not BunkrSourceState.Empty);

    [RelayCommand]
    private void ChooseFiles(BunkrSourceViewModel? album)
    {
        if (album is { CanChooseFiles: true } && BunkrSources.Contains(album)) OpenAlbum = album;
    }

    /// <summary>Goes back to the links. The selection belongs to the album, so it stays.</summary>
    [RelayCommand]
    private void CloseAlbum() => OpenAlbum = null;

    /// <summary>Takes the lines of a Bunkr link out of the text box, which removes everything that belongs to it.</summary>
    [RelayCommand]
    private void RemoveSource(BunkrSourceViewModel? source)
    {
        if (source is null || !BunkrSources.Contains(source)) return;
        // The text box separates lines with a carriage return.
        Urls = string.Join('\r', Urls
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !(UrlInputParser.Classify(line).Valid is [var uri] && new PastedLink(uri) is { IsOrdinary: false } link && ReferenceEquals(FindSource(link), source))));
    }

    public void Dispose()
    {
        disposed = true;
        if (settingsService is ISettingsChangeNotifier notifier) notifier.CurrentChanged -= OnSettingsReplaced;
        if (observedSettings is not null) observedSettings.PropertyChanged -= OnSettingChanged;
        observedSettings = null;
        var cancellation = Interlocked.Exchange(ref analysisCancellation, null);
        cancellation?.Cancel();
        cancellation?.Dispose();
        foreach (var source in BunkrSources)
        {
            source.Changed -= OnBunkrSourceChanged;
            source.Dispose();
        }
    }

    /// <summary>
    /// Saves the subfolder and remember-folder choices. When remembering is on, the folder used for
    /// this download becomes the default for the next one. Call after the requests are queued.
    /// </summary>
    public async Task SaveOutputPreferenceAsync(CancellationToken cancellationToken = default)
    {
        var settings = settingsService.Current;
        var folder = RememberOutputDirectory ? AppPaths.ResolveOutputDirectory(OutputDirectory) : settings.DefaultOutputDirectory;
        if (settings.SubfolderByTitle == SubfolderByTitle &&
            settings.RememberOutputDirectory == RememberOutputDirectory &&
            string.Equals(settings.DefaultOutputDirectory, folder, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        settings.SubfolderByTitle = SubfolderByTitle;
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
        SubfolderByTitle = SubfolderByTitle,
        // The files about a playlist need its title before yt-dlp could make it safe.
        SubfolderTitle = SubfolderByTitle ? FindPreview(url)?.PlaylistTitle ?? string.Empty : string.Empty,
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

    /// <summary>One request per selected file that is not in <paramref name="known"/> yet.</summary>
    private IEnumerable<DownloadRequest> BuildRequests(BunkrSourceViewModel source, BunkrFileSet known)
    {
        var directory = AppPaths.ResolveOutputDirectory(OutputDirectory);
        return source.SelectedItems.Where(file => known.Add(file.Identity)).Select(file => DownloadRequest.ForBunkrFile(file.Original!, directory) with
        {
            SubfolderByTitle = SubfolderByTitle,
            SubfolderTitle = !SubfolderByTitle ? string.Empty
                : source.IsAlbum ? source.Result!.FolderTitle
                : Path.GetFileNameWithoutExtension(file.Original!.Name),
        });
    }

    private void Enqueue(IDownloadQueueService queue, DownloadRequest request, bool startImmediately)
    {
        var preview = FindPreview(request);
        var task = queue.Enqueue(request, preview?.Title ?? request.BunkrFile?.Name, startImmediately);
        if (request.BunkrFile is { } original) queuedFiles.Add(BunkrFileIdentity.Of(original));
        if (preview is null) return;
        task.ThumbnailUrl = preview.ThumbnailUrl;
        task.ThumbnailImage = preview.ThumbnailImage;
    }

    private bool TryQueue(Action add)
    {
        try
        {
            add();
            return true;
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ErrorMessage = exception.Message;
            return false;
        }
        finally
        {
            UpdateBunkrTotals();
        }
    }

    /// <summary>
    /// Shows Bunkr links as soon as they are pasted. Links that were there before keep their listing
    /// and selection. Links that are gone stop being read.
    /// </summary>
    private void RecognizeLinks()
    {
        if (disposed) return;
        links = UrlInputParser.Classify(Urls).Valid.Select(uri => new PastedLink(uri)).ToArray();
        var sources = new List<BunkrSourceViewModel>();
        foreach (var link in links.Where(link => !link.IsOrdinary).DistinctBy(link => link.Key))
        {
            var source = FindSource(link);
            if (source is null)
            {
                source = new BunkrSourceViewModel(link, bunkrInspectionService, bunkrPreviewService);
                source.Changed += OnBunkrSourceChanged;
                bunkrKeys.Add(source, link.Key);
            }

            sources.Add(source);
        }

        foreach (var removed in BunkrSources.Except(sources).ToArray())
        {
            removed.Changed -= OnBunkrSourceChanged;
            if (ReferenceEquals(OpenAlbum, removed)) OpenAlbum = null;
            BunkrSources.Remove(removed);
            bunkrKeys.Remove(removed);
            removed.Dispose();
        }

        for (var index = 0; index < sources.Count; index++)
        {
            var current = BunkrSources.IndexOf(sources[index]);
            if (current < 0) BunkrSources.Insert(index, sources[index]);
            else if (current != index) BunkrSources.Move(current, index);
        }

        UpdateBunkrTotals();
    }

    private BunkrSourceViewModel? FindSource(PastedLink link) => BunkrSources.FirstOrDefault(source => bunkrKeys[source].Equals(link.Key));

    private void OnBunkrSourceChanged(object? sender, EventArgs e)
    {
        if (OpenAlbum is { CanChooseFiles: false }) OpenAlbum = null;
        UpdateBunkrTotals();
    }

    /// <summary>Counts what <see cref="CreateRequests"/> would add for the Bunkr links, with every file only once.</summary>
    private void UpdateBunkrTotals()
    {
        var known = new BunkrFileSet(queuedFiles);
        var files = new List<BunkrItemViewModel>();
        int duplicates = 0, withoutFiles = 0, withoutSelection = 0;
        foreach (var source in BunkrSources.Where(source => !source.IsPending && !source.HasFailed && !source.IsQueued))
        {
            var selected = source.SelectedItems;
            var added = selected.Where(file => known.Add(file.Identity)).ToArray();
            files.AddRange(added);
            duplicates += selected.Count - added.Length;
            if (source.Picker is not { EligibleItems.Count: > 0 }) withoutFiles++;
            else if (selected.Count == 0) withoutSelection++;
        }

        totals = new BunkrTotals(files.Count, BunkrPickerViewModel.SizeSummary(files), duplicates, withoutFiles, withoutSelection,
            files.Aggregate(0L, (sum, file) => AddSizes(sum, file.Item.SizeBytes ?? 0)), files.Count(file => file.Item.SizeBytes is null));
        CheckSpace();
        OnPropertyChanged(nameof(HasBunkrLinks));
        OnPropertyChanged(nameof(ShowsMediaOptions));
        OnPropertyChanged(nameof(ShowsMixedHint));
        OnPropertyChanged(nameof(OutputSectionNumber));
        OnPropertyChanged(nameof(CanQueue));
        OnPropertyChanged(nameof(PreviewStatus));
        OnPropertyChanged(nameof(QueueSummary));
    }

    private static long AddSizes(long left, long right) => left > long.MaxValue - right ? long.MaxValue : left + right;

    /// <summary>What is sure to be written: the selected Bunkr files, and a format that was chosen exactly.</summary>
    private long KnownBytes => AddSizes(totals.KnownBytes, !TrimEnabled && ExactFormat?.FileSize is > 0 and var size ? size : 0);

    /// <summary>
    /// Updates the warning with the last answer for this folder, and asks for a new one in the background.
    /// Only one question is open at a time, because a network folder can take long to answer.
    /// </summary>
    private void CheckSpace()
    {
        if (disposed || freeSpaceService is null) return;
        var directory = SpaceDirectory();
        UpdateSpaceWarning(directory);
        if (directory is null || KnownBytes == 0) return;
        spaceCheckRequested = true;
        if (!isCheckingSpace) _ = AskForSpaceAsync(freeSpaceService);
    }

    private async Task AskForSpaceAsync(IFreeSpaceService service)
    {
        isCheckingSpace = true;
        try
        {
            while (spaceCheckRequested && !disposed && SpaceDirectory() is { } directory)
            {
                spaceCheckRequested = false;
                long? available;
                try
                {
                    available = await Task.Run(() => service.GetAvailableBytes(directory));
                }
                catch (Exception)
                {
                    // It is only a hint. The download reports what is wrong with the folder.
                    available = null;
                }

                if (disposed) return;
                freeSpace = (directory, available);
                // The folder can be another one by now, which this answer says nothing about.
                UpdateSpaceWarning(SpaceDirectory());
            }
        }
        finally
        {
            isCheckingSpace = false;
        }
    }

    /// <summary>Null for a folder that is not valid. Queuing explains that.</summary>
    private string? SpaceDirectory()
    {
        try
        {
            return AppPaths.ResolveOutputDirectory(OutputDirectory);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void UpdateSpaceWarning(string? directory)
    {
        var needed = KnownBytes;
        SpaceWarning = directory is not null && freeSpace is { Bytes: { } available } answer && needed > available &&
            answer.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase)
            ? $"This may not fit. It needs about {ByteSize.Format(needed)}{(totals.UnknownSizes > 0 ? $", without {BunkrPickerViewModel.Count(totals.UnknownSizes, "file")} of unknown size" : string.Empty)}, and the output folder has {ByteSize.Format(available)} free."
            : string.Empty;
    }

    private string? CurrentProxy => YtDlpArgumentBuilder.EffectiveProxy(
        settingsService.Current,
        new DownloadRequest { Url = string.Empty, OutputDirectory = string.Empty, AdditionalArguments = AdditionalArguments });

    private string? SettingsProxy => YtDlpArgumentBuilder.EffectiveProxy(settingsService.Current, request: null);

    private void ObserveSettings()
    {
        if (disposed || observedSettings is not null) return;
        settingsContext = SynchronizationContext.Current;
        bunkrProxy = SettingsProxy;
        if (settingsService is ISettingsChangeNotifier notifier) notifier.CurrentChanged += OnSettingsReplaced;
        observedSettings = settingsService.Current;
        observedSettings.PropertyChanged += OnSettingChanged;
    }

    private void OnSettingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => OnSettingsContext(ApplySettingsProxy);

    private void OnSettingsReplaced(object? sender, EventArgs e) => OnSettingsContext(() =>
    {
        if (disposed || observedSettings is null) return;
        observedSettings.PropertyChanged -= OnSettingChanged;
        observedSettings = settingsService.Current;
        observedSettings.PropertyChanged += OnSettingChanged;
        ApplySettingsProxy();
    });

    // Settings can be loaded or saved on another thread.
    private void OnSettingsContext(Action action)
    {
        if (settingsContext is null || ReferenceEquals(settingsContext, SynchronizationContext.Current)) action();
        else settingsContext.Post(_ => action(), null);
    }

    /// <summary>
    /// Reads the links again if the settings have another proxy now. Also called before anything is
    /// queued, because the notification of a change may still be on its way.
    /// </summary>
    private void ApplySettingsProxy()
    {
        if (disposed || observedSettings is null) return;
        var hasStaleListings = DropStaleListings() && HasBunkrLinks;
        if (!string.IsNullOrWhiteSpace(Urls) && (hasStaleListings || CurrentProxy != analyzedProxy)) ScheduleAutomaticAnalysis();
    }

    /// <summary>What was read through another proxy does not count any more. This also ends previews.</summary>
    private bool DropStaleListings()
    {
        var proxy = SettingsProxy;
        if (proxy == bunkrProxy) return false;
        bunkrProxy = proxy;
        foreach (var source in BunkrSources.ToArray()) source.Invalidate();
        return true;
    }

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
        var uri = UrlInputParser.Parse(Urls).FirstOrDefault(uri => new PastedLink(uri).IsOrdinary)
            ?? throw new FormatException("Bunkr links do not use a sign-in.");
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

/// <summary>A valid line of the text box. Bunkr links never reach yt-dlp, not even the ones that are not supported.</summary>
internal sealed class PastedLink(Uri uri)
{
    public Uri Uri { get; } = uri;
    public BunkrLink Bunkr { get; } = BunkrSource.Classify(uri);
    public bool IsOrdinary => Bunkr.Status is BunkrLinkStatus.Unrelated;

    /// <summary>Equal for links to the same page, however they are written.</summary>
    public object Key => Bunkr.Source is { } source ? source : Uri.AbsoluteUri;
}

/// <param name="WithoutFiles">Links whose listing has nothing that can be downloaded.</param>
internal sealed record BunkrTotals(int Files, string Size, int Duplicates, int WithoutFiles, int WithoutSelection, long KnownBytes, int UnknownSizes)
{
    public static BunkrTotals None { get; } = new(0, string.Empty, 0, 0, 0, 0, 0);
}

internal sealed record PreviewKey(string Url, bool DownloadPlaylist, string? Proxy, string YtDlpPath);

internal sealed record PreviewRead(int Index, MediaPreviewItem Preview, DownloadRequest Request, PreviewKey? Key, string Site);

public sealed record ClipDownloadMethodOption(string Label, ClipDownloadMethod Method);
