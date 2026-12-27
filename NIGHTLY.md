# Ray’s Loader 1.4.2 Nightly · Major UI overhaul

This preview brings the redesigned Windows interface, Bunkr albums and tray downloads together. [Download Ray’s Loader Nightly](https://github.com/PKRReaperr/Rays-Loader/releases/tag/nightly-latest) for Windows x64. It installs alongside the stable app and receives only Nightly updates.

[Watch the 28-second tour](assets/video/rays-loader-nightly.mp4) · [Watch the vertical album demo](assets/video/choose-your-files.mp4)

## What changed since the previous Nightly

Ray’s Loader Nightly now has its own Windows installer, app data directory and update feed. Install it once, then use **Help → Check for updates** for future Nightly builds.

### A single Settings page

- Both editions now use the same **Appearance**, **Downloads**, **Engine**, **Authentication** and **Advanced** sections. Appearance changes show immediately. Settings save automatically and the page reports save errors. On exit, you can keep editing if a save fails.
- Reset and uninstall moved to **Advanced → App data and maintenance**. Resetting settings also resets the authentication choice. Installed Nightly builds have their own uninstall action.
- Engine messages are consistent across editions. After an album inspection, Settings can report the gallery-dl version and source with startup updates disabled. The background version check does not request an update.

### Albums that run in the queue

- **Quick download album** can start while Ray’s Loader is still reading a link. The queue takes over the listing so you can close the dialog or keep adding other links. It ignores picker filters and selections and leaves unrelated waiting downloads alone.
- Reading an album uses no media download slot. Bunkr requests still take turns. Stopping or removing an album before its files are added prevents them from starting.
- Videos and images become individual downloads. The queue checks for duplicates in the same destination. A partial listing keeps its reason and supports retry without adding the same successful files again.
- For mixed albums, unsupported audio and archives count as skips. The album summary reports how many files were added and skipped. Each file has its own progress. If no supported files are available, the listing is incomplete, or a video or image cannot be identified safely, the queue explains the problem.
- The Add download dialog leaves space for Windows caption buttons. The album picker scrolls on short windows so you can reach thumbnails, filters and selection controls.

### Close to tray

- Enable **Settings → Appearance → Keep running in the system tray when closed**. Closing the window then keeps the queue running. The option is off by default.
- Hover over the tray icon for completed files, the total, the percentage and albums being read. Cancelled items and album summaries stay out of the file total. Failed files still count toward the total.
- Click the icon or start the same edition again to restore its window and queue. Right-click for **Open** and **Exit**. **File → Exit** also quits.
- If Windows cannot add the icon, the app follows the normal close path. If the icon is lost and cannot be restored after Explorer restarts, the app brings its window back.

## Full overhaul since stable 1.4.1

The changes above build on the previous Nightly preview. Together they cover the following areas.

### Navigation and appearance

- Redesigned the title bar, sidebar, Downloads, Add download, Settings, Getting started, Supported sites, About and log views. The interface uses Windows typography, consistent spacing, fewer decorative surfaces and shared high-contrast styles.
- Kept the bracket-and-arrow logo, system/light/dark themes and selectable red, yellow, neon green and navy accents.
- Added a compact layout for narrow windows and scaling for high-DPI displays. Window size and placement adapt to the available work area and monitor scale.
- The sidebar filters all, running, queued, completed and failed tasks. Empty counters stay hidden. Individual rows update without rebuilding the list, helping preserve scroll position and keyboard focus.
- File and Help contain the main menu actions, including **Open download folder**. **Ctrl+N** opens Add download and **Ctrl+V** accepts links while preserving normal paste inside text fields. Clip range handles support keyboard access.
- Failures show a reason in the download row. Opening Add download from another page and handling errors while copying or saving logs no longer close the app.

### Bunkr support

- Paste album or single-file links in the existing URL field, including alongside ordinary links. Ray’s Loader routes Bunkr media to gallery-dl and other supported links to yt-dlp.
- **Choose files** shows previews, filenames, types and sizes. Search, filter, sort in either direction, select matching files or show just the selection. Changes to filters preserve selections and report hidden picks.
- Available metadata can include album order, filename, type, extension, size, date, duration, dimensions, MIME type, slug, UUID and provider ID. Fields depend on the listing.
- Download original videos and images. If the UUID is missing, Ray’s Loader can use consistent provider metadata to verify a file. Ambiguous entries stay blocked. A partial listing or an unknown total is identified in the dialog.
- Shared inspections, limited preview loading, request pacing and cooldowns reduce repeat requests. Bunkr can still impose rate limits.

### Queue, clips and file handling

- Improved scheduling, retries, cancellation, shutdown and cleanup. **Stop all** cancels waiting tasks before a freed slot can start one. The button and confirmation reflect queue state.
- Corrected format choices for batches and applied proxy and playlist preferences during analysis.
- Full-quality clips use FFmpeg after the source finishes downloading. Isolated workspaces and numbered outputs protect existing files. Repeat clips avoid trimming a previous result.
- Clip monitoring counts only the current clip’s partial files. Other files in the destination no longer distort progress or seek timeouts.
- Improved tracking of interrupted downloads, quiet-mode output, changing containers and redirected destinations. Preserve requested sources, subtitles, metadata and thumbnails.
- UTF-8 output keeps special characters in paths when opening files. Logging uses fewer allocations, and page and dialog resources are released when no longer needed.

### Tools, installation and updates

- Ray’s Loader can install and update its own gallery-dl from the official Codeberg project. It checks the download checksum and version, preserves working copies on failure and leaves external installations alone. Automatic checks and manual installation are independent of yt-dlp.
- Managed yt-dlp replacements are verified before rollback copies are removed. App updates coordinate with unfinished downloads and tool operations.
- Ray’s Loader Nightly has its own installer, shortcuts, settings, tools and update checks. The Nightly updater follows the `nightly-latest` prerelease. The stable app continues to follow full releases.
- Expanded automated coverage to **1,635 passing tests** for this preview. All 18 album queue tests also passed ten consecutive runs. BGDesk checks covered compact and wide layouts, album selection, engine status and restoring the tray window. The mixed-format demonstration used simulated transfers.

[Compare the complete stable-to-Nightly diff](https://github.com/PKRReaperr/Rays-Loader/compare/v1.4.1...nightly) · [Back to the overview](README.md)
