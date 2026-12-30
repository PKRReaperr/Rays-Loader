using RaysLoader.Settings;

namespace RaysLoader.Services;

/// <summary>
/// The highlights of 2.0.0, shown once to someone who updated the public app to it. They come with
/// the app, so nothing is fetched. Other versions have only the release notes of the update window.
/// </summary>
public static class WhatsNew
{
    public static ReleaseVersion Version { get; } = new(2, 0, 0);

    /// <summary>
    /// Settings without the mark were written by an earlier version. New settings get it at once, see
    /// <see cref="SettingsService.LoadAsync"/>, and someone who still has to set up the app is new to it.
    /// </summary>
    public static bool IsDue(AppSettings settings, ReleaseVersion current, bool isPublicEdition) =>
        isPublicEdition && current == Version && settings.HasCompletedOnboarding && settings.WhatsNewVersion != Version.ToString();

    public static void MarkSeen(AppSettings settings) => settings.WhatsNewVersion = Version.ToString();

    public static ReleaseNotes Highlights { get; } = ReleaseNotes.Parse("""
        ## Bunkr albums and files

        - **Whole albums or single files.** Paste a Bunkr link to download its videos and images. Pick files with previews, filters and sorting, or use **Quick download album** to read the album in the background.
        - **gallery-dl is set up for you.** Ray's Loader downloads the tool that Bunkr links need, verifies it and keeps it updated.

        ## A new look

        - **Redesigned pages.** Downloads, Add download and Settings are clearer and fit narrow windows and scaled displays.
        - **Settings save by themselves.** Changes apply as you make them.

        ## Downloads

        - **Subfolders by title.** Add download can give an album or a video its own folder.
        - **Several links are read at once**, and downloads from different sites take turns.
        - **A warning when files may not fit on the disk**, if their size is known.
        - **More reliable clips.** A clip never overwrites another one, and cancelling and retrying work better.

        ## In the background

        - **Keep running in the system tray.** Turn it on in **Settings > Appearance** to let downloads go on after you close the window.
        - **Updates with release notes.** Read what changed, then install now or later. Ray's Loader asks before it stops unfinished downloads.
        """);
}
