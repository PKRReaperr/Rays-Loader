# Third-party notices

Ray's Loader is an independent application by Rayware Inc.

## yt-dlp

Ray's Loader launches yt-dlp as an independent executable. The yt-dlp source project is released under The Unlicense; a copy is included at `LICENSES/yt-dlp-UNLICENSE.txt`. Official PyInstaller-built executables include GPLv3+ components, so those combined executables are distributed under GPLv3+. A copy of GPLv3 is included at `LICENSES/GPL-3.0.txt`. The corresponding source and third-party license information for each yt-dlp release are available from https://github.com/yt-dlp/yt-dlp/releases and https://github.com/yt-dlp/yt-dlp/blob/master/THIRD_PARTY_LICENSES.txt.

## gallery-dl

Ray's Loader launches gallery-dl as an independent executable for Bunkr links. It is not included in Ray's Loader packages: the app downloads the official, unmodified Windows executable from the project's releases to the user's app data. A small extractor module that comes with Ray's Loader (`GalleryDl\raysbunkr.py`) tells it the current address of a Bunkr service. gallery-dl is released under the GNU General Public License, version 2. Its license, corresponding source, and releases are available from https://codeberg.org/mikf/gallery-dl.

## FFmpeg

Ray's Loader release packages include an FFmpeg build configured with GPL and version 3 components. A copy of GPLv3 is included at `LICENSES/GPL-3.0.txt`. Distributors must retain the license and exact corresponding-source offer or instructions supplied by the chosen FFmpeg build. Project and legal information: https://ffmpeg.org/legal.html

## Fonts

Ray's Loader bundles the Archivo typeface (Copyright 2020 The Archivo Project Authors, https://github.com/Omnibus-Type/Archivo) and the IBM Plex Mono typeface (Copyright © 2017 IBM Corp., with Reserved Font Name "Plex"). Both are licensed under the SIL Open Font License, Version 1.1; copies are included at `LICENSES/Archivo-OFL-1.1.txt` and `LICENSES/IBM-Plex-Mono-OFL-1.1.txt`. The font files are distributed unmodified, as obtained from https://github.com/google/fonts.

## Microsoft and .NET components

The application uses .NET, Windows App SDK/WinUI 3, Microsoft.Extensions.DependencyInjection, and CommunityToolkit.Mvvm under their respective Microsoft open-source licenses. Package license metadata is available through NuGet and the corresponding Microsoft repositories.

The names yt-dlp, gallery-dl, FFmpeg, Microsoft, Windows, YouTube, and supported websites belong to their respective owners. Inclusion or interoperability does not imply endorsement or affiliation.
