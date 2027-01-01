# Third-Party Notices

VideoSplitJoiner bundles third-party software. This file records attribution and license
obligations for the components shipped inside a packaged distribution.

## FFME (Unosquare.FFME.Windows)

This product bundles **FFME** (`FFME.Windows`, version `7.0.361-beta.1`) — the WPF media
element used for the in-app **video preview**. FFME P/Invoke-loads the bundled ffmpeg
**shared** libraries (see the FFmpeg entry below) from the `ffmpeg/` folder at runtime.

- Project: https://github.com/unosquare/ffmediaelement
- Package: `FFME.Windows` (NuGet), which binds to `FFmpeg.AutoGen 7.0.0` (the ffmpeg 7.x ABI; see the
  FFmpeg.AutoGen entry below).
- License: **Ms-PL** (Microsoft Public License), per the package. FFME itself is a managed
  library; the accompanying native decoding is provided by FFmpeg (below).
- FFME's package `LICENSE` also covers third-party code carried in FFME: files derived from the
  **NAudio** library (Ms-PL) and the **SoundTouch** audio-processing wrapper (`SoundTouch.cs`,
  Copyright (c) Olli Parviainen, **LGPL-2.1**). The full texts are in the `LICENSE` file inside the `FFME.Windows` NuGet
  package; that file is not copied into the distributable.

## FFmpeg.AutoGen

This product bundles **FFmpeg.AutoGen** (version `7.0.0`) — the managed FFmpeg bindings FFME is built on.
It is a NuGet dependency of `FFME.Windows`, so it ships inside the published application.

- Project: https://github.com/Ruslan-B/FFmpeg.AutoGen
- License: **LGPL-3.0** (GNU Lesser General Public License, version 3), per the package's `LICENSE.txt`.
  Copyright © Ruslan Balanukhin.

## .NET 10 runtime (self-contained publish)

The packaged distributable is published **single-file and self-contained** (`packaging/package.ps1`;
`SelfContained` is set for single-file publishes in `src/App/VideoSplitJoiner.App.csproj`), so it embeds
the Microsoft **.NET 10 runtime** and the **Windows Desktop runtime** (WPF).

- Project: https://dot.net/
- License: **MIT**, per the runtime packages (`Microsoft.NETCore.App.Runtime.win-x64`,
  `Microsoft.WindowsDesktop.App.Runtime.win-x64`). Copyright (c) .NET Foundation and Contributors. The
  .NET runtime's own third-party notices are in the `Microsoft.NETCore.App.Runtime.win-x64` NuGet package
  (`THIRD-PARTY-NOTICES.TXT`); they are not copied into the distributable.

## FFmpeg

This product bundles the **FFmpeg SHARED build** in the `ffmpeg/` folder next to the
application executable. The folder contains BOTH:

- the shared libraries (`avcodec-61.dll`, `avformat-61.dll`, `avutil-59.dll`,
  `avfilter-10.dll`, `avdevice-61.dll`, `swscale-8.dll`, `swresample-5.dll`,
  `postproc-58.dll`) — P/Invoke-loaded by **FFME** for the preview, and
- the tools (`ffmpeg.exe`, `ffprobe.exe`) — shelled out to by the split/join **engine**.

One `ffmpeg/` folder therefore serves both the preview and the engine.

- Project: https://ffmpeg.org
- Bundled build: **BtbN `win64-gpl-shared` build, FFmpeg n7.1.5-12-g1fdbca85aa** (win64).
  - Source of binaries: `ffmpeg-n7.1.5-12-g1fdbca85aa-win64-gpl-shared-7.1.zip` from the dated release
    `autobuild-2026-07-31-14-10` of https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases
    (formerly `BtbN/FFmpeg-Builds`).
  - SHA-256 of that file: `3e61e96b44bce30f0fad9fc31955be7fe4d6690d6a5a2b65c62494e262f8369e`.
  - `packaging/ffmpeg-pin.txt` names it, and `packaging/fetch-ffmpeg-shared.ps1` / `.sh` refuse any other
    file. `ffmpeg/ffmpeg-build.txt` beside the binaries records the build a package carries.
- The full FFmpeg license text (when shipped by the build) is included alongside the
  application as `LICENSE`, copied from the ffmpeg build at package time.

FFmpeg is free software. The copyright and license notices of FFmpeg and its dependencies are
retained in the accompanying `LICENSE` file (where present) and in this notice.

> **Packaged size note:** switching from the prior exe-only bundle to the shared build adds
> the shared `*.dll` set (~+40 MB) to the distributable, because the DLLs the FFME preview
> P/Invokes now ship alongside the tool exes.

## IBM Plex (fonts)

This product bundles the **IBM Plex Mono** and **IBM Plex Sans** typefaces (the `.ttf`
files under `src/App/Fonts/`, embedded as WPF Resources) — used for the application UI
(mono readouts/labels + sans headings). The fonts are referenced via pack URI from
`src/App/Themes/Tokens.xaml`.

- Project: https://github.com/IBM/plex
- License: **SIL Open Font License, Version 1.1** (OFL-1.1).
  - Copyright © 2017 IBM Corp. with Reserved Font Name "Plex".
  - Full license text: https://github.com/IBM/plex/blob/master/LICENSE.txt
- The OFL permits bundling and redistribution of the fonts (including embedded in an
  application) provided the copyright/license notice is retained (this notice) and the
  fonts are not sold by themselves. The Reserved Font Name "Plex" must not be used on any
  derivative/modified version of the fonts. VideoSplitJoiner ships the fonts unmodified.

## Licensing

> **IMPORTANT — read before public distribution.**

The bundled BtbN **`win64-gpl-shared` build is licensed under the GNU General Public
License (GPL), version 3.** It is compiled with GPL-only components enabled and is therefore a
**GPL** distribution, not LGPL.

What this means for VideoSplitJoiner:

- **Bundling this GPL build makes the combined, distributed product subject to the GPL.** For
  personal / internal / development use this is fine. For **public redistribution**, the GPL's
  obligations (including making corresponding source available and licensing the combined work
  under GPL-compatible terms) apply.
- **To distribute under permissive terms**, fetch an **LGPL** FFmpeg **shared** build instead
  (e.g. a BtbN `win64-lgpl-shared` release — pass its URL and SHA-256 to `fetch-ffmpeg-shared.ps1` via
  `-Url` and `-Sha256`, with a `-Dest` of its own) and point `packaging/package.ps1`'s `-FfmpegSource` at that folder. The
  shared libraries are dynamically loaded (FFME P/Invoke) and the tool exes are invoked as
  external processes, which keeps the coupling loose and LGPL-friendly. Update this notice
  accordingly when you switch builds.

**Decision required before public release:** ship the GPL `win64-gpl-shared` build as-is (and
comply with the GPL), **or** switch to an LGPL FFmpeg shared build. This packaging bundles the
GPL shared build for the developer/personal distributable; the choice above is deferred to the
maintainer.
