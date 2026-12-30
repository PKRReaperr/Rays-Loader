using RaysLoader.Services;

namespace RaysLoader.Preview;

public enum UpdatePreviewScenario
{
    /// <summary>An update that downloads and verifies.</summary>
    Available,
    /// <summary>An update without release notes.</summary>
    NoNotes,
    /// <summary>No update.</summary>
    Current,
    /// <summary>The first check fails.</summary>
    CheckError,
    /// <summary>The first download fails.</summary>
    DownloadError,
}

/// <summary>
/// An invented update for looking at the update window in Ray's Loader TEST. It makes no request,
/// writes no file and starts no installer. The project file leaves it out of every other edition.
/// </summary>
public sealed class UpdatePreviewService(UpdatePreviewScenario scenario, TimeSpan? stepDelay = null) : IUpdateService, IDisposable
{
    public const string EnvironmentVariable = "RAYSLOADER_UPDATE_PREVIEW";
    public const string Argument = "--update-preview";
    public const string InstallMessage = "This is a preview, so nothing was installed.";
    private const int Steps = 100;
    private const long InstallerSize = 68_400_000;
    private readonly TimeSpan _stepDelay = stepDelay ?? TimeSpan.FromMilliseconds(80);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _failed;

    public ReleaseVersion CurrentVersion { get; } = ReleaseVersion.FromAssemblyVersion(
        typeof(IUpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0));
    public AppUpdate? AvailableUpdate { get; private set; }
    public UpdateCleanupReport LastCleanupReport => UpdateCleanupReport.Empty;

    /// <summary>
    /// Reads the scenario from "--update-preview", "--update-preview=name", or the environment
    /// variable. The argument wins. Returns null when neither names a scenario.
    /// </summary>
    public static UpdatePreviewScenario? ReadScenario(IEnumerable<string> arguments, string? environmentValue)
    {
        foreach (var argument in arguments)
        {
            if (argument.Equals(Argument, StringComparison.OrdinalIgnoreCase)) return UpdatePreviewScenario.Available;
            if (argument.StartsWith(Argument + "=", StringComparison.OrdinalIgnoreCase)) return Parse(argument[(Argument.Length + 1)..]);
        }
        return Parse(environmentValue);
    }

    public async Task<AppUpdate?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        await PauseAsync(15, cancellationToken).ConfigureAwait(false);
        if (scenario is UpdatePreviewScenario.CheckError && !_failed)
        {
            _failed = true;
            throw new HttpRequestException("Preview: GitHub could not be reached.");
        }
        return AvailableUpdate = scenario is UpdatePreviewScenario.Current ? null : CreateUpdate();
    }

    public async Task<string> DownloadInstallerAsync(AppUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        for (var step = 1; step <= Steps; step++)
        {
            await PauseAsync(1, cancellationToken).ConfigureAwait(false);
            progress?.Report(step * 100d / Steps);
            if (step != Steps * 2 / 5 || scenario is not UpdatePreviewScenario.DownloadError || _failed) continue;
            _failed = true;
            throw new IOException("Preview: the connection was closed before the download finished.");
        }
        // Long enough to see that the installer is being verified.
        await PauseAsync(25, cancellationToken).ConfigureAwait(false);
        return update.InstallerName;
    }

    /// <summary>Always fails, so that the app stays open and the window shows the error.</summary>
    public Task LaunchInstallerAsync(AppUpdate update, string installerPath, CancellationToken cancellationToken = default) =>
        Task.FromException(new InvalidOperationException(InstallMessage));

    public UpdateCleanupReport CleanupManagedArtifacts() => UpdateCleanupReport.Empty;
    public void CancelActiveOperations() => _shutdown.Cancel();
    public void Dispose() => _shutdown.Dispose();

    private static UpdatePreviewScenario? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" or "available" => UpdatePreviewScenario.Available,
        "no-notes" => UpdatePreviewScenario.NoNotes,
        "current" => UpdatePreviewScenario.Current,
        "check-error" => UpdatePreviewScenario.CheckError,
        "download-error" => UpdatePreviewScenario.DownloadError,
        _ => null,
    };

    private async Task PauseAsync(int steps, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await Task.Delay(_stepDelay * steps, linked.Token).ConfigureAwait(false);
    }

    private AppUpdate CreateUpdate()
    {
        var version = CurrentVersion with { Minor = CurrentVersion.Minor + 1, Patch = 0 };
        return new AppUpdate(
            version,
            "preview",
            $"Ray's Loader {version} (preview)",
            new Uri("https://github.com/PKRReaperr/Rays-Loader/releases"),
            // A reserved name that never resolves.
            new Uri("https://preview.invalid/installer.exe"),
            $"RaysLoaderPreview-{version}.exe",
            InstallerSize,
            new string('0', 64),
            scenario is UpdatePreviewScenario.NoNotes ? string.Empty : Notes);
    }

    private const string Notes = """
        <!-- Invented text for the preview. This comment must not show. -->
        This release makes long queues **easier to follow**, and finishes the work on *album downloads* that started in the last version. It is invented text for a preview.

        ## Highlights

        - **A calmer queue.** Rows keep their place while downloads finish, so the list no longer jumps under the pointer.
        - **Album downloads in the background.** Add an album and keep working while its files are listed.
          - Files that are already on disk are skipped.
          - Files that fail can be retried *without* listing the album again.
        - **Release notes in the app.** You are reading them.

        ## Downloads

        - Clips keep their audio in sync when the start is not on a key frame.
        - Subtitles that a site offers only as `vtt` are converted with `--convert-subs srt`.
        - A playlist with more than 5,000 entries opens about twice as fast.
        - Paused downloads continue after the computer wakes up.
        - File names such as `my_long_file_name.mp4` are shown as they are, and so is yt_dlp_config.

        ### Formats and quality

        1. Choose a quality for all links at once.
        2. Change it for a single item where that matters.
        3. Add everything to the queue.

        > The default quality in Settings still applies to every new link.

        ## Interface

        - The table follows the text size that is set in Windows, up to 225%.
        - Keyboard focus is visible on every control in the light and the dark theme.
        - The tray icon shows how many downloads are left.
        - Very long words such as Donaudampfschifffahrtselektrizitätenhauptbetriebswerkbauunterbeamtengesellschaft wrap instead of widening the window.

        ![Screenshot of the new queue](https://preview.invalid/queue.png)

        ## Fixes

        - Fixed an error when the download folder was on a drive that had been removed.
        - Fixed a progress bar that stayed at 99% while the file was being merged.
        - Fixed cookies from Firefox when its profile folder had a space in its name.
        - Fixed the *Open folder* action for file names with a comma.
        - Fixed a window that opened off screen after a monitor was unplugged.
        - Fixed a rare case in which cancelling a clip left a temporary file behind.
        - Fixed thumbnails with transparency in the dark theme.

        ```
        Tested with
          yt-dlp    nightly
          FFmpeg    7.1
        ```

        ---

        <b>HTML tags</b> are dropped and [links that are not https](file:///C:/Windows) are plain text. Read the [project page](https://github.com/PKRReaperr/Rays-Loader) for more.

        **Full list of changes:** https://github.com/PKRReaperr/Rays-Loader/releases
        """;
}
