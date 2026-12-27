<p align="center">
  <a href="assets/video/rays-loader-nightly.mp4"><img src="assets/screenshots/ray-loader-hero.png" alt="Ray’s Loader Nightly, with an illustrated download queue. Open the 28-second video tour." width="100%"></a>
</p>

# Ray’s Loader · Nightly

**A major UI overhaul for Windows 11.** Paste a link, pick the files you want and keep track of your downloads in one window. Ray’s Loader supports video, audio, playlists and clips through yt-dlp, plus original Bunkr images and videos through gallery-dl.

[Watch the tour · 28s](assets/video/rays-loader-nightly.mp4)　/　[Watch the vertical demo · 16s](assets/video/choose-your-files.mp4)　/　[Read all changes](NIGHTLY.md)

## Try the new interface

[**Download Ray’s Loader Nightly**](https://github.com/PKRReaperr/Rays-Loader/releases/tag/nightly-latest) to try the redesigned app alongside your stable installation. Already on Nightly? Choose **Help → Check for updates**.

Prefer the stable version? [Get the latest stable installer](https://github.com/PKRReaperr/Rays-Loader/releases/latest). The stable and Nightly apps have separate settings and update channels. The installers are unsigned, so Windows may show a SmartScreen prompt.

## Follow the queue

Use the sidebar to switch between running, queued, completed and failed downloads. Each row shows its own progress or error. Open the log for details, retry a failed item or use **File → Open download folder**.

![Dark theme showing previews, two downloads in progress, two queued and two completed](assets/screenshots/manage-downloads.png)

## Choose what to save

Press **Ctrl+N** to add a download or **Ctrl+V** to paste links. Enter one URL per line. For supported yt-dlp links, choose video or audio, set the quality and container, trim a clip, or include subtitles, metadata and thumbnails.

![Add download dialog with format, quality, container and destination controls](assets/screenshots/add-downloads.png)

### A whole Bunkr album or just a few files

**Quick download album** reads the listing in the background and queues the original videos and images. **Choose files** opens a preview grid instead. Search by name or use the available metadata to filter and sort. Selections survive filter changes, and you can see how many selected files are hidden.

![Bunkr album picker with three files selected and a combined size of 52 MB](assets/screenshots/choose-files.png)

Audio and archives are skipped in mixed Bunkr albums. If a listing is incomplete or a supported file cannot be identified safely, the album stays in the queue with an explanation. **Retry** reads it again and adds only new files.

## Choose a theme and keep downloading

Open **Settings → Appearance** to switch between system, light and dark themes and choose an accent. Changes save automatically.

Turn on **Keep running in the system tray when closed** to let the queue continue after the window closes. Hover over the icon for progress, click to reopen, or right-click and choose **Exit** to quit.

![Light appearance settings with the navy accent and close-to-tray enabled](assets/screenshots/customize-settings.png)

<sub>Captured in the Windows app with sample links, illustrated thumbnails and simulated progress. The videos use the same interface with animated camera moves and click highlights.</sub>



## Quick start

```powershell
dotnet restore RaysLoader.sln -p:Platform=x64
dotnet run --project src\RaysLoader\RaysLoader.csproj -c Debug -p:Platform=x64 -p:NightlyBuild=true
```

The desktop app uses C#, .NET 8 and WinUI 3. The command above runs the local Nightly configuration with in-app updates disabled. See [BUILDING.md](BUILDING.md) for the tool layout, troubleshooting, portable archive and installer builds. The public build target for this source is `RaysLoader-Setup-1.4.2.exe`.

Bunkr links use [gallery-dl](https://codeberg.org/mikf/gallery-dl), which is not part of the installer. Ray's Loader downloads the latest stable Windows release from the official Codeberg project when it starts, or when the first Bunkr link needs it, and verifies its SHA-256 checksum and version before using it. Turn off **Keep gallery-dl updated when Ray's Loader starts** in the download engine settings to update it only by hand. A missing copy is then installed only when a Bunkr link needs it. The managed copy is in the `tools` folder of the app data. A gallery-dl that you installed yourself, for example with Scoop, is used while there is no managed copy, or while a failed update of it cannot be repaired, and is never changed.

Stable settings are stored in `%LOCALAPPDATA%\RaysLoader` and Nightly settings in `%LOCALAPPDATA%\RaysLoaderNightly`. Portable builds deliberately use the same per-user location so they also work from read-only folders.

## Reset or uninstall

Open **Settings > Advanced > App data and maintenance** to reset settings, managed yt-dlp/gallery-dl/FFmpeg tools, updater files, diagnostics, or legacy app data. Ray's Loader never removes downloaded media, user-selected external tools, or cookie files.

To uninstall, use **Uninstall Ray's Loader** in the same place or Windows Installed apps. The uninstaller asks whether to keep app data for a normal reinstall or remove settings, managed tools, updater files, and logs for a clean reinstall. Silent uninstalls preserve per-user app data by default.

## Feedback and support

- [Report a bug](https://github.com/PKRReaperr/Rays-Loader/issues/new?template=1-bug-report.yml)
- [Suggest a feature](https://github.com/PKRReaperr/Rays-Loader/issues/new?template=2-feature-request.yml)
- [Browse existing feedback](https://github.com/PKRReaperr/Rays-Loader/issues)

Please search existing issues before submitting feedback. Remove passwords, browser cookies, authentication tokens, private URLs, and other sensitive information from reports and logs. Security vulnerabilities must be reported privately according to the [security policy](SECURITY.md).

Ray's Loader is not affiliated with YouTube or any supported media website. Users are responsible for complying with applicable laws, website terms, and content rights.

## License

Ray's Loader is released under the [MIT License](LICENSE). Dependency licensing and attribution are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
