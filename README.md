<p align="center">
  <img src="assets/screenshots/ray-loader-hero.png" alt="Ray's Loader" width="100%">
</p>

# Ray's Loader

Ray's Loader is a modern Windows 11 media downloader powered by yt-dlp.

## Download

[Download the latest Windows installer](https://github.com/PKRReaperr/Rays-Loader/releases/latest/download/RaysLoader-Setup-2.0.0.exe)

Run the downloaded `.exe` and follow the installer. Windows may show a SmartScreen warning because the installer is not currently code-signed.

The primary application is a native C#/.NET 8 WinUI 3 desktop app. It provides a Fluent, resizable download queue; asynchronous media analysis; video, audio, playlist, subtitle, metadata, thumbnail, and clip downloads; per-item progress and live terminal logs; cancellation and retry; persistent settings; verified in-app updates; and selectable bundled or external yt-dlp/FFmpeg tools. Ray's Loader automatically enables a bundled Deno runtime or a compatible Node installation for modern YouTube extraction.

## Features

### Manage downloads

Track queued, running, completed, and failed items in one clean view.

<p align="center">
  <img src="assets/screenshots/manage-downloads.png" alt="Manage downloads in Ray's Loader" width="760">
</p>

### Add downloads instantly

Paste links, choose formats, set quality, and send everything straight to the queue.

<p align="center">
  <img src="assets/screenshots/add-downloads.png" alt="Add a download in Ray's Loader" width="760">
</p>

Bunkr albums and single files work too. Open an album to choose files with previews, filters, and sorting, or take all of it at once. **Create a subfolder by title** puts an album or a video in its own folder, and Ray's Loader remembers your choice when you add a download.

**Quick download album** reads a Bunkr album in the background and starts its videos and images. You can keep adding links while it reads. If the album also contains audio, archives, or other unsupported files, the album summary shows how many were skipped. Each video and image has its own download status.

If the listing is incomplete or a video or image cannot be identified safely, the album stays in the list with an explanation. **Retry** reads it again and adds only new files.

### Customize your setup

Choose your theme, accent color, output folder, and download preferences.

<p align="center">
  <img src="assets/screenshots/customize-settings.png" alt="Customize Ray's Loader settings" width="760">
</p>

<sub>Screenshots show Blender Foundation open movies (<a href="https://studio.blender.org/films/">studio.blender.org</a>), licensed CC BY.</sub>

### Keep downloading in the background

Turn on **Settings > Appearance > Keep running in the system tray when closed** to let downloads go on after you close the window. Point at the tray icon to see how many downloads are complete, and click it to open the window again. To quit, use **File > Exit** or right-click the icon. Starting Ray's Loader a second time shows the window that is already running.

## Quick start

```powershell
dotnet restore RaysLoader.sln -p:Platform=x64
dotnet run --project src\RaysLoader\RaysLoader.csproj -c Debug -p:Platform=x64
```

For release builds, the installer, portable archive, tool layout, and troubleshooting, see [BUILDING.md](BUILDING.md).

Bunkr links use [gallery-dl](https://codeberg.org/mikf/gallery-dl), which is not part of the installer. Ray's Loader downloads the latest stable Windows release from the official Codeberg project when it starts, or when the first Bunkr link needs it, and verifies its SHA-256 checksum and version before using it. Turn off **Keep gallery-dl updated when Ray's Loader starts** in the download engine settings to update it only by hand. A missing copy is then installed only when a Bunkr link needs it. The managed copy is in the `tools` folder of the app data. A gallery-dl that you installed yourself, for example with Scoop, is used while there is no managed copy, or while a failed update of it cannot be repaired, and is never changed.

Settings are stored in `%LOCALAPPDATA%\RaysLoader`. Portable builds deliberately use the same per-user location so they also work from read-only folders.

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
