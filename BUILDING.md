# Building Ray's Loader locally

## Requirements

- Windows 10 1809 or newer; Windows 11 is recommended.
- .NET 8 SDK.
- Inno Setup 6 only when creating `RaysLoader-Setup-2.0.0.exe`.
- Optional distributable `yt-dlp.exe`, `ffmpeg.exe`, and `ffprobe.exe` in `%LOCALAPPDATA%\RaysLoader\tools` or supplied with `-ToolsDirectory`.
- For complete YouTube extraction, place Deno 2.3+ as `deno.exe` beside the bundled tools or install Node 22+. Ray's Loader detects Deno first and then Node and passes its full path to yt-dlp.

All commands below run from the repository root in PowerShell. No remote repository, Docker, or CI service is required.

## Restore, build, run, and test

```powershell
dotnet restore RaysLoader.sln -p:Platform=x64
dotnet build RaysLoader.sln -c Debug -p:Platform=x64 --no-restore
dotnet run --project src\RaysLoader\RaysLoader.csproj -c Debug -p:Platform=x64 --no-restore
dotnet build RaysLoader.sln -c Release -p:Platform=x64 --no-restore
dotnet test tests\RaysLoader.Tests\RaysLoader.Tests.csproj -c Release -p:Platform=x64 --no-restore
```

These commands build the DEV edition. Add `-p:PublicRelease=true` to every one of them to check the public edition.

## Publish self-contained x64

### DEV preview (separate from the installed app)

```powershell
.\scripts\publish-dev.ps1 -ToolsDirectory 'C:\path\to\verified-tools'
& '.\artifacts\dev\win-x64\RaysLoader.exe'
```

DEV builds use `%LOCALAPPDATA%\RaysLoaderDev` for settings, managed tools, updater files, and crash logs. They do not import live or legacy settings. The existing **Ray's Loader DEV** shortcut continues to target `artifacts\dev\win-x64\RaysLoader.exe`. Close DEV before republishing it.

`.\scripts\publish-dev.ps1 -Test` publishes **Ray's Loader TEST** to `artifacts\test\win-x64`. It is a DEV build with its own app data in `%LOCALAPPDATA%\RaysLoaderTest`, so it can run beside a DEV app that is in use. It is never installed or updated. Both apps cannot coordinate their requests to Bunkr, so do not use Bunkr links in both at the same time.

TEST can show the update window with an invented update. Start it with `--update-preview`, or set the environment variable `RAYSLOADER_UPDATE_PREVIEW` to `available`. Use `--update-preview=<name>` or the same variable for another case: `available`, `no-notes`, `current`, `check-error`, or `download-error`. The window opens at startup and from **Help > Check for updates**. The preview contacts nothing, writes no installer, starts no installer, and skips the yt-dlp and gallery-dl updates at startup. **Restart and install** ends with an error that says so. DEV and public builds do not contain it.

DEV and public builds have the same features and the same settings page. Only the identity, the app data, the update channel, and a few texts differ. **Check and update yt-dlp** checks the selected channel and installs only when needed; **Refresh tool details** reads installed versions. Custom yt-dlp paths remain externally managed. DEV never installs public Ray's Loader updates. A local DEV build is updated with the DEV publish script; a copy installed with the DEV installer updates itself (see **Build DEV installer**).

`-ToolsDirectory` is optional and copies existing tools into the DEV output without changing the source. DEV UI work does not require an installer or a public release publish.

### Public release

```powershell
.\scripts\publish-windows.ps1
```

The app is published to `artifacts\publish\win-x64`. The script stages tools when all three executables are present. Use `-SkipTools` for an app-only build, or:

```powershell
.\scripts\publish-windows.ps1 -ToolsDirectory 'C:\path\to\verified-tools'
```

Only redistribute tool binaries obtained from official sources and comply with their licenses. The release scripts do not download executables.

gallery-dl is never bundled, and the scripts do not copy it from a tools directory. The app installs and updates its own copy at runtime from the latest stable release of `mikf/gallery-dl` on Codeberg: `%LOCALAPPDATA%\RaysLoader\tools\gallery-dl.exe` for public builds and `%LOCALAPPDATA%\RaysLoaderDev\tools\gallery-dl.exe` for DEV builds. The names `gallery-dl.download`, `gallery-dl.candidate.exe`, and `gallery-dl.rollback.exe` in that folder are reserved for updates. App windows that share the folder take turns changing it. The tests use invented releases and never contact Codeberg.

## Build installer

Install Inno Setup 6, then run:

```powershell
.\scripts\build-installer.ps1
```

Override the compiler location with `-IsccPath` if needed. Output: `artifacts\RaysLoader-Setup-2.0.0.exe`.

## Build DEV installer

The DEV installer puts **Ray's Loader DEV** on another device for testing. It installs side by side with the public app, with its own install folder (`Program Files\RaysLoaderDev`), shortcuts, and app data.

```powershell
.\scripts\build-dev-installer.ps1 -ToolsDirectory 'C:\path\to\verified-tools'
```

Output: `artifacts\RaysLoaderDev-Setup-<build version>.exe`. The build version defaults to the current UTC time as `<year>.<month and day>.<hour and minute>`, for example `2026.1116.1830`, so a later build always compares higher. It is stamped into the app and is independent of the release version in `Directory.Build.props`.

An installed DEV build checks the `dev-latest` pre-release of the public repository and offers a newer DEV installer through the same download, SHA-256, and signature checks as the public updater. That release holds exactly one `RaysLoaderDev-Setup-<build version>.exe`. The public app only reads the latest full release, so it never sees DEV builds. The script builds the installer only; uploading it to the release is a separate, manual step.

## Build portable ZIP

```powershell
.\scripts\build-portable.ps1
```

Output: `artifacts\RaysLoader-Portable-win-x64.zip`.

## Troubleshooting

- If tools are not bundled, choose their paths on Settings > Engine > Tool details and custom paths. The app also checks `%LOCALAPPDATA%\RaysLoader\tools`, the legacy `%LOCALAPPDATA%\YtDlpGui\tools`, and `PATH`.
- Clip downloads and post-processing require FFmpeg.
- If Bunkr links report that gallery-dl could not be installed, the download engine settings show the reason and can try again. Without access to `codeberg.org`, put a `gallery-dl.exe` in a folder on `PATH`.
- Delete or rename a corrupt `%LOCALAPPDATA%\RaysLoader\settings.json`; the app also backs up malformed settings automatically.
