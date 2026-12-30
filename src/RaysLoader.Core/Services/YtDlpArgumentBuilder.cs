using System.Globalization;
using RaysLoader.Models;
using RaysLoader.Settings;

namespace RaysLoader.Services;

public interface IYtDlpArgumentBuilder
{
    IReadOnlyList<string> BuildProbeArguments(string url, DownloadRequest? request = null, string? javaScriptRuntime = null, AppSettings? settings = null);

    /// <param name="request">The download.</param>
    /// <param name="settings">Defaults that apply to every download.</param>
    /// <param name="ffmpegDirectory">Where FFmpeg is, or null to let yt-dlp find it.</param>
    /// <param name="javaScriptRuntime">The runtime some extractors need.</param>
    /// <param name="outputOptions">Decides where files go in place of the request and of any -P or -o in the advanced arguments.</param>
    IReadOnlyList<string> BuildDownloadArguments(DownloadRequest request, AppSettings settings, string? ffmpegDirectory, string? javaScriptRuntime = null, IReadOnlyList<string>? outputOptions = null);
    IReadOnlyList<string> BuildTrimArguments(TrimRange trim, string inputPath, string outputPath);
}

public sealed class YtDlpArgumentBuilder : IYtDlpArgumentBuilder
{
    public const string ProgressPrefix = "rays-progress:";
    public const string MediaIdPrefix = "rays-id:";

    /// <summary>Marks the full source that a full-quality clip is trimmed from.</summary>
    public const string FullSourceMarker = ".full-source";
    public const string ProgressTemplate = ProgressPrefix + "%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.fragment_index)s|%(progress.fragment_count)s|%(playlist_index)s|%(playlist_count)s";

    public IReadOnlyList<string> BuildProbeArguments(string url, DownloadRequest? request = null, string? javaScriptRuntime = null, AppSettings? settings = null)
    {
        var arguments = new List<string>
        {
            "--dump-single-json", "--no-warnings", "--skip-download",
            // The preview shows a playlist's own title and one thumbnail, so reading every
            // entry would only make long playlists slow. Single videos ignore this.
            "--playlist-items", "1",
        };
        AddExtractionArguments(arguments, request, javaScriptRuntime);
        // Advanced arguments are not used for previews, except for the proxy: a preview
        // must reach the website the same way the download will. A mistake in the others is
        // reported when the download is built.
        AddProxy(arguments, settings, AdvancedArguments.Read(settings, request, ignoreUnreadable: true));
        arguments.Add(url);
        return arguments;
    }

    public IReadOnlyList<string> BuildDownloadArguments(DownloadRequest request, AppSettings settings, string? ffmpegDirectory, string? javaScriptRuntime = null, IReadOnlyList<string>? outputOptions = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var advanced = AdvancedArguments.Read(settings, request);
        var arguments = new List<string>
        {
            "--newline",
            // yt-dlp otherwise prints in the Windows ANSI code page, which turns characters
            // such as the full-width colon it puts in file names into "?". Ray's Loader
            // reads the output as UTF-8 and opens the printed file path.
            "--encoding",
            "utf-8",
            "--continue",
            "--part",
            // --print implicitly enables quiet mode in yt-dlp. Restore normal
            // command-line output so progress and extractor details are visible.
            "--no-quiet",
            "--print",
            "before_dl:rays-title:%(title)s",
            "--print",
            "before_dl:" + MediaIdPrefix + "%(id)s",
            "--print",
            "after_move:rays-file:%(filepath)s",
        };
        var titleFolder = TitleFolder.For(request, advanced);
        if (outputOptions is null)
        {
            var template = request.Trim.Enabled ? ClipTemplate(request.Trim) : request.FilenameTemplate;
            arguments.AddRange(["-P", request.OutputDirectory, .. titleFolder?.BuildOutputOptions(template) ?? ["-o", template]]);
        }
        else
            arguments.AddRange(["--print", AnnouncedMedia.Template]);
        arguments.AddRange(["-f", BuildFormatSelector(request)]);

        if (!string.IsNullOrWhiteSpace(ffmpegDirectory))
        {
            arguments.AddRange(["--ffmpeg-location", ffmpegDirectory]);
        }

        AddExtractionArguments(arguments, request, javaScriptRuntime);

        if (request.Trim.Enabled)
        {
            if (request.Trim.StartSeconds < 0 || request.Trim.EndSeconds <= request.Trim.StartSeconds)
            {
                throw new ArgumentException("The trim end must be later than the nonnegative trim start.", nameof(request));
            }

            if (request.Trim.Method is ClipDownloadMethod.DownloadThenTrim)
            {
                if (request.Mode is DownloadMode.VideoOnly)
                {
                    throw new ArgumentException("Full-quality download-then-trim requires Video or Audio Only mode.", nameof(request));
                }
                if (request.Trim.ExactBoundaries)
                {
                    throw new ArgumentException("Precise cuts require a partial-download clip method.", nameof(request));
                }
                // yt-dlp downloads the whole source here; YtDlpService trims the finished
                // file with BuildTrimArguments. Postprocessor arguments are not used because
                // the Merger and ExtractAudio steps are skipped for single-file sources.
            }
            else
            {
                arguments.AddRange([
                    "--download-sections",
                    $"*{FormatNumber(request.Trim.StartSeconds)}-{FormatNumber(request.Trim.EndSeconds)}",
                ]);
                if (request.Trim.ExactBoundaries)
                {
                    arguments.Add("--force-keyframes-at-cuts");
                }
            }
        }

        if (request.Mode is DownloadMode.AudioOnly)
        {
            arguments.AddRange(["-x", "--audio-format", request.AudioFormat, "--audio-quality", request.AudioBitrate]);
        }
        else if (request.Mode is DownloadMode.Video)
        {
            arguments.AddRange(["--merge-output-format", request.Container]);
        }

        if (request.WriteSubtitles)
        {
            arguments.AddRange(["--write-subs", "--write-auto-subs", "--sub-langs", request.SubtitleLanguages]);
        }

        if (request.WriteThumbnail)
        {
            arguments.Add("--write-thumbnail");
        }

        if (request.EmbedMetadata)
        {
            arguments.Add("--embed-metadata");
        }

        AddProxy(arguments, settings, advanced);

        if (!string.IsNullOrWhiteSpace(settings.RateLimit))
        {
            arguments.AddRange(["--limit-rate", settings.RateLimit]);
        }

        if (settings.ConcurrentFragments > 1)
        {
            arguments.AddRange(["--concurrent-fragments", settings.ConcurrentFragments.ToString(CultureInfo.InvariantCulture)]);
        }

        if (settings.PreserveTemporaryFiles)
        {
            arguments.Add("--keep-video");
        }

        if (settings.VerboseLogging)
        {
            arguments.Add("--verbose");
        }

        if (outputOptions is null)
        {
            arguments.AddRange(advanced.Without(AdvancedArguments.Proxy));
        }
        else
        {
            arguments.AddRange(advanced.Without(AdvancedArguments.Proxy, AdvancedArguments.Paths, AdvancedArguments.Output));
            arguments.AddRange(outputOptions);
        }
        if (titleFolder is not null) arguments.AddRange(titleFolder.MetadataArguments);
        arguments.AddRange(advanced.Trailing);
        arguments.Add(request.Url);
        return arguments;
    }

    private static string BuildFormatSelector(DownloadRequest request)
    {
        if (request.Mode is DownloadMode.VideoOnly)
        {
            return request.VideoFormatId.Length > 0 ? request.VideoFormatId : VideoQualitySelector(request.VideoQuality);
        }

        if (request.Mode is DownloadMode.AudioOnly)
        {
            if (request.AudioFormatId.Length > 0) return request.AudioFormatId;
            return request.Trim.Method is ClipDownloadMethod.FastPartialDownload ? "bestaudio[protocol^=m3u8]/bestaudio" : "bestaudio";
        }

        if (request.VideoFormatId.Length > 0 && request.AudioFormatId.Length > 0)
        {
            return $"{request.VideoFormatId}+{request.AudioFormatId}";
        }

        if (request.VideoFormatId.Length > 0)
        {
            return $"{request.VideoFormatId}+bestaudio/best";
        }

        if (request.AudioFormatId.Length > 0)
        {
            return $"{VideoQualitySelector(request.VideoQuality)}+{request.AudioFormatId}/best";
        }

        var regularSelector = $"{VideoQualitySelector(request.VideoQuality)}+bestaudio/best";
        if (!request.Trim.Enabled || request.Trim.Method is not ClipDownloadMethod.FastPartialDownload)
        {
            return regularSelector;
        }

        // A combined audio/video stream can seek directly using its media index.
        // Separate high-resolution streams on very long sources may otherwise
        // make FFmpeg scan many gigabytes before the selected range begins.
        var combinedSelector = request.VideoQuality.EndsWith('p') && int.TryParse(request.VideoQuality[..^1], out var height)
            ? $"best[height<={height}]"
            : "best";
        return $"{combinedSelector}/{regularSelector}";
    }

    private static string VideoQualitySelector(string quality)
    {
        if (quality.EndsWith('p') && int.TryParse(quality[..^1], out var height))
        {
            return $"bestvideo[height<={height}]";
        }

        return "bestvideo";
    }

    /// <summary>Arguments that decide what yt-dlp finds at a link, shared by previews and downloads so both see the same media.</summary>
    private static void AddExtractionArguments(List<string> arguments, DownloadRequest? request, string? javaScriptRuntime)
    {
        AddJavaScriptRuntime(arguments, javaScriptRuntime);
        if (request is { DownloadPlaylist: false }) arguments.Add("--no-playlist");
        AddAuthentication(arguments, request);
    }

    /// <summary>
    /// The proxy for a preview and its download. Null means that none was chosen, so yt-dlp
    /// keeps its defaults. An empty value asks for a direct connection. As in yt-dlp, the
    /// last --proxy wins, and any in the advanced arguments replaces the proxy setting.
    /// </summary>
    internal static string? EffectiveProxy(AppSettings? settings, DownloadRequest? request) =>
        EffectiveProxy(settings, AdvancedArguments.Read(settings, request, ignoreUnreadable: true));

    private static string? EffectiveProxy(AppSettings? settings, AdvancedArguments advanced) =>
        advanced.Values(AdvancedArguments.Proxy).LastOrDefault()?.Trim()
        ?? (string.IsNullOrWhiteSpace(settings?.Proxy) ? null : settings.Proxy);

    /// <summary>Adds at most one --proxy, so that previews and downloads cannot resolve it differently.</summary>
    private static void AddProxy(List<string> arguments, AppSettings? settings, AdvancedArguments advanced)
    {
        if (EffectiveProxy(settings, advanced) is { } proxy) arguments.AddRange([AdvancedArguments.Proxy, proxy]);
    }

    private static void AddAuthentication(List<string> arguments, DownloadRequest? request)
    {
        if (!string.IsNullOrWhiteSpace(request?.CookiesFile))
        {
            arguments.AddRange(["--cookies", request.CookiesFile]);
        }
        else if (!string.IsNullOrWhiteSpace(request?.BrowserCookies))
        {
            arguments.AddRange(["--cookies-from-browser", request.BrowserCookies]);
        }
    }

    private static void AddJavaScriptRuntime(List<string> arguments, string? javaScriptRuntime)
    {
        if (!string.IsNullOrWhiteSpace(javaScriptRuntime))
        {
            arguments.AddRange(["--js-runtimes", javaScriptRuntime]);
        }
    }

    /// <summary>
    /// FFmpeg arguments that cut a finished full-quality download to the clip range.
    /// Streams are copied, so the clip starts at the keyframe nearest the start time.
    /// </summary>
    public IReadOnlyList<string> BuildTrimArguments(TrimRange trim, string inputPath, string outputPath) =>
    [
        "-hide_banner", "-nostdin", "-y",
        "-ss", FormatNumber(trim.StartSeconds),
        "-t", FormatNumber(trim.EndSeconds - trim.StartSeconds),
        "-i", inputPath,
        "-map", "0",
        "-c", "copy",
        outputPath,
    ];

    /// <summary>The file name of a clip, or of the full source that a full-quality clip is trimmed from.</summary>
    internal static string ClipTemplate(TrimRange trim) =>
        $"%(title).200B [%(id)s] {ClipRangeTag(trim)}{(trim.Method is ClipDownloadMethod.DownloadThenTrim ? FullSourceMarker : string.Empty)}.%(ext)s";

    /// <summary>The "[start-end]" part of a clip's file name, which identifies its files on disk.</summary>
    internal static string ClipRangeTag(TrimRange trim) => $"[{FormatNumber(trim.StartSeconds)}-{FormatNumber(trim.EndSeconds)}]";

    private static string FormatNumber(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
