---
project: develop
domain: solution
---
# VideoSplitJoiner

A fast Windows desktop app for **splitting** and **joining** video files **without re-encoding**.
Because every operation is a lossless stream copy (`ffmpeg -c copy`), splits and joins finish in
seconds instead of minutes and never lose a frame of quality — the deliberate trade-off is that
cuts land on the nearest **keyframe**, not on an exact frame.

Built as a .NET 10 WPF app with a UI-free Core library that shells out to a bundled FFmpeg. The
in-app preview decodes through the **same bundled FFmpeg** (via FFME), so it plays exactly what the
split/join engine can cut. **Loading is snappy** — the preview opens as soon as the file is probed
and its keyframe index builds in the background (read from the file's own index for an MP4/MOV, otherwise by a fast demux-level scan), so you're never
staring at a spinner before you can start.

The app wears a **premium dark + gold theme** with a custom title bar and a **two-column layout** —
a left visual column (preview player + timeline) beside a right tool panel (load, file info, cut
markers, parts, output, Run) — laid out with the bundled **IBM Plex** typeface. Long operations
report progress on the **Windows taskbar button** and in the window title, so a running split is
never a silent window.

## Features

- **Split** a video at one or more cut points. Each cut snaps to the nearest keyframe (so the
  copy is clean), and the app shows you exactly how far each cut moved: `requested → snapped (±delta)`.
  Cuts drop **instantly** (a brief "snapping…" hint resolves to the keyframe once the background index
  arrives — no waiting).
- **Export only the parts you want** — after setting cuts, the Split screen lists the resulting parts
  (`Part 2 · 05:00–10:00 · 5:00`) with checkboxes and All / None. Only the checked parts are written,
  so skipping parts of a long recording costs no time or disk, and the export stays lossless. The Run
  button reflects the selection ("Split 2 of 3 parts").
- **Two-column layout with an IBM Plex look** — both screens split into a **left visual column** (the
  preview player + timeline/scrubber) and a **right tool panel** (Load / Clear, file info, cut markers,
  parts-to-export, output, Run) behind a **draggable column splitter**. The app ships the **IBM Plex
  Mono / Sans** fonts and a token-driven **dark + gold** palette: an app header with a
  "lossless · no re-encode" tagline, a gold **format badge** (`HEVC · MATROSKA`), a Split **file-info
  card** (`container · duration · size`), and a Join **"Estimated result"** panel (total duration +
  approximate size).
- **Cut markers are ordered by time** — placing cuts out of order (a cut at 5:00, then one at 2:00)
  still reads the "Cut markers" list top-to-bottom in time order. A marker placed while the keyframe
  scan is still running settles into its correct time slot once its snap resolves.
- **Clear / Clear all** — reset the Split screen (unload the file, blank the preview) or empty the
  Join clip list with one button. Both are disabled while an operation is running so you can't wipe the
  workspace mid-op.
- **In-app video preview player + visual cut selection** — the loaded file plays right on the Split
  screen (play / pause / stop / **scrub**). Park the playhead and click **"Set cut point at
  playhead"**, or **click the timeline strip** under the player, to drop a cut visually; clicking a
  marker tick seeks the player there. Every visually placed cut keyframe-snaps like any other.
  The preview **decodes through FFmpeg** (via FFME), so it plays what the app can cut — including
  **HEVC, MKV, and other exotic containers/codecs** that Windows' built-in codecs cannot. A file
  that still fails to preview shows a "preview unavailable, cut still works" banner and stays fully
  cuttable, but with FFmpeg decoding that banner is now rare.
- **Hover-thumbnail scrubbing** — hover the player's scrub bar to see a small **frame preview at that
  time**, following the cursor with an `mm:ss` label, so you can find a split point by sight without
  moving the main playhead. Thumbnails are grabbed by a separate ffmpeg process and cached; a failed
  grab simply shows nothing and never blocks.
- **Audio waveform on the Split timeline** — the loaded file's audio is drawn as a waveform band on
  the timeline. It is extracted in the background by a separate ffmpeg pass, so it never holds up the
  preview; a file with no audio simply has no band.
- **Full player controls** to land the exact split point — **skip** ±1s / ±5s / ±10s / ±20s / ±1m /
  ±5m / ±10m / ±20m, **frame-step** ±1 frame, **jump to start / end**, a **volume slider + mute**, and
  a **playback-speed** selector (0.25×–2×). The ±10m / ±20m skips make traversing long clips quick;
  nudge the playhead onto the precise frame, then "Set cut at playhead".
- **Resizable video pane** — drag the splitter under the preview to grow or shrink the video area
  against the timeline below it.
- **Horizontal ⇄ vertical layout** — a title-bar button flips every screen between the side-by-side
  layout and a stacked one (on Split: video + timeline on top, tools below). Each layout keeps its own splitter position, and
  the app reopens in the layout you last used.
- **4K support** — the preview uses hardware-accelerated decoding and a downscaled preview surface so
  large 4K sources play back smoothly, while the cut itself stays resolution-independent (`-c copy`
  is never decoded).
- **Join** compatible clips head-to-tail. A compatibility pre-flight compares codec, resolution,
  pixel format, time base, audio layout, and where each file stores its tracks; an incompatible set is **refused with a named reason**
  rather than producing a broken file. v1 never re-encodes to force a fit.
- **Bulk Cut — trim the same intro (and optional outro) off many videos in one run.** A third screen
  beside Split and Join: add or drop a batch of files, mark where the intro ends on each one (and, if
  you want, where the outro starts), then one Run trims them all, keeping only the middle of each file.
  It is the same lossless stream copy — each result lands beside its source with a `_trimmed` suffix,
  originals are kept, and an existing output is not overwritten by default (the name gains `_2`, `_3`,
  … instead). Files are cut one at a time and a failure stays on its own row: the rest of the batch
  still runs, the failures are listed with their errors and a **Retry failed** button, and cancelling
  keeps everything already finished. A batch that clearly will not fit on the output drive is stopped
  before the first file is written.
- **One shared preview for the whole batch** — click a row and it opens in the Bulk Cut screen's own
  player (the same transport, scrubbing, skips and hover-thumbnails as Split); four buttons then write a cut
  from the playhead — **"Set intro-end → this video"** and **"Set outro-start → this video"** change the previewed row
  only, and **"Set intro-end → all ticked"** and **"Set outro-start → all ticked"** write that one part on every
  ticked row too (the outro measured from the end of each file) and leave the other part of each row as it was. Each row shows the time
  you asked for plus a small `→ 00:04.0 (−1.0s)` note saying where the cut actually landed on the
  keyframe grid — your typed time is never rewritten to the snapped one — and reads `→ snapping…`
  while that file's keyframe scan is still running. Rows also carry a frame preview at each cut point,
  and the scans run a few files at a time in the background so a long list stays usable.
- **Select all / Select none, and rows that explain themselves** — tick the videos you want in the
  batch; ticking records your intention and sticks even before you have set a cut on that file. A
  ticked video the app cannot include yet stays ticked, dims, and says why on the row ("nothing to
  trim yet — set an intro or outro", "intro and outro are too close", "can't read this file") instead
  of quietly dropping out of the run. Ticked rows are also what **Apply to all** and **Apply profile**
  write to, so selecting everything widens what those overwrite as well.
- **Copy one cut across the batch, or save it as a reusable profile** — the ⧉ **all** button on a row
  copies its intro/outro to every ticked row and reports how many rows it applied to and how many that
  left invalid. A cut worth keeping can be **saved as a named profile** with a picture (grabbed from
  the intro-end frame on save, or choose your own with **Thumbnail…**) and applied later to one row or
  to every ticked row. A profile's outro is measured **from the end of the file**, so "drop the last 12
  seconds of credits" lands correctly on a 22-minute and a 24-minute episode alike. Profiles persist in
  `settings.json`; their pictures live in `%LOCALAPPDATA%/VideoSplitJoiner/profile-thumbs/`. Hover a
  profile to see its picture in a larger (320 px) preview card. **⭳ Back up…** saves every profile,
  pictures included, to one file you can keep or move to another PC, and **⭱ Restore…** reads one back;
  a profile that already exists is only overwritten if you say so.
- **Exact cut (optional)** — a bulk cut normally snaps to the nearest keyframe like everything else in
  the app. Tick **Exact cut** and each cut lands exactly where you set it instead: only the short
  fragment between your cut point and the next keyframe is re-encoded (roughly a second of video), and
  the rest of the file is still copied untouched, read straight from the source in one pass so the joint stays in time.
  The re-encode starts at the keyframe before your cut, wherever in the file that is, and the row bar, the batch bar, the
  taskbar button and the time left move while it runs. The re-encoded start is checked against the video (it must hold the same
  frames); a video whose keyframes have leading pictures, cut a frame or two before one, falls back to the nearest keyframe.
  The cut starts on the first video frame at or after the point you set (at most one frame later: 33 ms at
  30 fps). A source whose codecs cannot be reproduced, HEVC, a `.mkv` / `.webm` file, a `.ts` / `.m2ts` / `.mts` file
  and any other file whose timestamps do not start at zero fall back to the ordinary lossless cut and say so on the
  row rather than guessing. It is verified by integration
  tests that run the real ffmpeg on a generated H.264/AAC clip, not only by unit tests. Lossless stream copy remains the default and the
  point of the app.
- **Replace originals (optional, destructive)** — off by default. Turn it on and each trimmed result is
  written over its source file instead of beside it, with the replaced original sent to the **Recycle
  Bin** so it stays recoverable. The path there is deliberately careful: the trim is produced to a
  temporary file first, every produced part is verified before a single original is touched, and the
  swap keeps a backup throughout so your video never exists nowhere. You are asked to confirm with the
  exact number of files at stake, and that prompt defaults to No. A run that fails or is cancelled
  leaves every original exactly as it was.
- **Delete originals to reclaim space (optional)** — after a split, **✕ Delete original** sends the
  source to the **Recycle Bin**, offered only once every part the split produced is on disk and
  non-empty. On Bulk Cut, **✕ Delete originals** does the same for every video that trimmed
  successfully and whose trimmed file is still on disk and non-empty (never under Replace originals,
  where the original already went to the Recycle Bin). Both show the space they free and ask first
  (defaulting to No). **Auto-delete source** (Split) and **Auto-delete originals** (Bulk Cut) do this
  automatically after a successful split or a batch with no failures; both are off by default and are
  set separately per screen.
- **⚠ and empty bin (optional, permanent)** — beside each auto-delete box, this also empties the
  Recycle Bin afterwards so the space is actually freed. That makes the deletion **permanent and
  unrecoverable**, and it empties the **whole** Recycle Bin, including files other programs put there.
  It can only be turned on while auto-delete is on, and turning it on asks you to confirm first.
- **Drag and drop** — drag video files from Explorer onto the **Split** screen to load (the first
  file), onto the **Join** screen to add them all in drop order, or onto **Bulk Cut** to add them to
  the batch, and **drag Join clips to reorder** them (same effect as the Up/Down buttons). Anything a
  drop could not take — non-video files, folders, the same file twice in one drop, a file already in the
  Bulk Cut list, or the extra videos on Split (which opens one file at a time) — is named in a one-line note on
  that screen. A drag with no video in it at all shows a no-entry cursor.
- Live **progress** with a **stage label** (Preparing → Splitting → Finalizing → Done for a split;
  Checking compatibility → Joining → Finalizing → Done for a join) and an **estimated time remaining**
  ("~1m 20s left") — the bar animates as a busy indicator until real progress arrives, so a run never
  looks silent or stuck.
- **Per-part split progress** — splitting into N parts advances each row in "Parts to export"
  **Pending → Writing (live %) → Done (✓)** as it's written, not just one overall bar (the active row
  shows a gold live-fill, completed rows a green ✓).
- **Taskbar-button progress + ETA in the title** — a running split/join shows a live progress fill on
  the **Windows taskbar button** (green while running, indeterminate while preparing, red on failure,
  clearing when done), and the **ETA + %** ride in the window title
  (`"Splitting 45% · ~1m 20s — Video Split / Join"`), visible on taskbar hover / alt-tab.
- **Clear operation outcomes** — the operation lifecycle now has four distinct surfaces so a finished
  run is never invisible: **Running** (gold bar + status + ETA + Cancel), **Completed** (green ✓ + a
  result line — "Split into 3 parts" / "Joined 4 clips → joined.mkv" — plus an **Open folder** button),
  **Cancelled** (a muted note, not red), and **Failed** (the red error block). Exactly one shows at a
  time and it resets on the next run / load / Clear.
- Friendly **error** messages plus **cancel**. Errors are **selectable** with a **Copy error** button
  and an **Open log file** button; the full FFmpeg output (command, exit code, timestamp, and complete
  stderr) is also saved to a per-run log under `%LOCALAPPDATA%/VideoSplitJoiner/logs/`. A failed write
  for lack of space reports a clear "not enough space" message rather than a cryptic FFmpeg warning.
- **Crash safety net** — an unexpected error no longer makes the window vanish silently. A recoverable
  UI-thread error shows a **friendly copyable dialog** (naming the saved log path, with the full detail
  copied to your clipboard) and the app **stays open**; background and last-ditch crashes are logged to
  `%LOCALAPPDATA%/VideoSplitJoiner/logs/` either way, so there is always a log to attach to a report.
- **Unicode paths and `.ts` files** — files with non-ASCII paths (e.g. Japanese) and `.ts` (mpegts)
  sources split and join correctly; process output is decoded as UTF-8 so paths and error text never
  garble.
- **Output lands next to the source** — the split output directory **defaults to the loaded file's
  folder** and **re-anchors on every new load** (drag or picker), so exports land beside the source by
  default. It stays fully editable for the one-off case; a manual change is discarded the next time you
  load a file.
- **Remembers your last input folder** — the input file picker reopens at your last-used input folder,
  persisted to `%APPDATA%/VideoSplitJoiner/settings.json`. The app also reopens on the screen (Split,
  Join or Bulk Cut) you last used.

## Install & run (packaged release)

Each release, published on the [installer repo's Releases](https://github.com/MrParkerZ7/installer-video-spliter-joiner/releases), ships an installer and a portable zip.

**Installer:** download `VideoSplitJoiner-v<version>-setup.exe` from a release and run it. It installs
per-user (no admin rights needed), and uninstalling leaves your settings and profiles under
`%APPDATA%` / `%LOCALAPPDATA%` in place.

**Portable zip:**

1. Download `VideoSplitJoiner-v<version>-win-x64.zip` from a release.
2. Unzip it anywhere.
3. Run `VideoSplitJoiner.App.exe`.

FFmpeg is **bundled** — a single ffmpeg **shared build** ships inside an `ffmpeg/` folder next to the
executable, so there is nothing else to install. That one folder serves **both** the preview (the
shared `avcodec-*` / `avformat-*` / … DLLs that FFME P/Invoke-loads) **and** the split/join engine
(`ffmpeg.exe` / `ffprobe.exe`). The app resolves the DLLs (via `Library.FFmpegDirectory`) and the
exes (via `FfmpegBinaryLocator`) from that folder automatically; see
[Architecture → binary resolution](docs/architect/ARCHITECTURE.md#binary-resolution).

> The bundled FFmpeg in the developer distributable is a **GPL** build. See
> [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) before redistributing publicly — an LGPL build
> can be swapped in at package time.

## Build from source

The .NET 10 SDK in this environment lives at `D:\_env_storeage\dotnet` and is **not on PATH**, so
invoke it by full path (or add it to PATH yourself). `global.json` asks for a .NET 10 SDK, so a newer major version alone is
not enough:

```powershell
# Dev setup: clone the documentation repo into docs/ (a separate, nested repo - see Documentation below).
# The spec-index tests read docs/product/specs/ and fail without it.
git clone https://github.com/MrParkerZ7/project-video-spliter-joiner-documentation.git docs

# Dev setup: fetch the ffmpeg SHARED build (shared DLLs for the preview + ffmpeg/ffprobe exes for
# the engine) into ffmpeg-shared/. Needed to run the app with a working preview and to package.
# It is the one build packaging/ffmpeg-pin.txt names, and its SHA-256 is checked before it is unpacked.
powershell -File packaging/fetch-ffmpeg-shared.ps1

# Build
D:\_env_storeage\dotnet\dotnet.exe build VideoSplitJoiner.sln -c Release

# Test (integration tests self-skip when FFmpeg binaries are absent)
D:\_env_storeage\dotnet\dotnet.exe test VideoSplitJoiner.sln

# Produce the distributable zip (single-file self-contained win-x64 + bundled ffmpeg)
powershell -File packaging/package.ps1
```

`packaging/package.ps1` publishes a single-file, self-contained win-x64 build, copies the ffmpeg
**shared build** (shared `*.dll` + `ffmpeg.exe` / `ffprobe.exe`) into an app-local `ffmpeg/` folder,
bundles the license notices, and zips the result into `dist/`. It defaults to the `ffmpeg-shared/`
folder populated by `fetch-ffmpeg-shared.ps1`, and refuses that folder unless it holds the pinned build; point it at
an alternate build with `-FfmpegSource <path>`. Each package says which build it carries, in
`ffmpeg/ffmpeg-build.txt`.

Running the app itself needs the ffmpeg shared build present — either bundled (as in the packaged
zip), placed in an `ffmpeg/` folder next to the built exe, or (in a dev tree) discoverable via the
repo-local `ffmpeg-shared/` folder. Without it the split/join engine cannot run and the preview
falls back to the "preview unavailable" banner.

## How it works / limitations

- **Keyframe-snap is intentional.** Stream-copy can only cut on a keyframe, so a requested cut is
  moved to the nearest keyframe before extraction. On a source with a coarse GOP (keyframes far
  apart) a cut can move by **seconds** — the app surfaces this both as a per-file warning after
  load and as the per-marker `±delta` so nothing is hidden. This is the price of zero re-encode and
  near-instant operation; it is not frame-exact editing.
- **Join refuses incompatible sets.** v1 will not re-encode to reconcile mismatched clips. If the
  clips differ in codec, resolution, pixel format, time base, audio layout, or track order, the join is refused
  with the exact reason so you can fix the offending clip rather than getting a silently broken file.

## Documentation

The documentation lives in its **own repository**,
[`project-video-spliter-joiner-documentation`](https://github.com/MrParkerZ7/project-video-spliter-joiner-documentation)
(private), **nested at `docs/`** and ignored by this repo (`/docs/` in `.gitignore`). A fresh clone of this repo
has no `docs/`, so the links below do not resolve until the docs repo is cloned into it:

```bash
# from the root of this repo, right after cloning it
git clone https://github.com/MrParkerZ7/project-video-spliter-joiner-documentation.git docs
```

`docs/` keeps its own git history: commit and push documentation changes inside it, not from this repo, and
keep it up to date with `git -C docs pull`. Do not run `git clean -ffdx` or `git reset --hard` from this repo's
root without first checking `docs/` for work that is not pushed.

- **[Docs portal](docs/product/OVERVIEW.md)** — the full documentation index (guides · architecture · ADRs · designs · specs · standards).
- [User Guide](docs/product/guide/USER_GUIDE.md) — step-by-step for Split, the preview player, hover-thumbnail
  scrubbing, per-part / taskbar progress, operation outcomes, Join, and Bulk Cut.
- [Architecture](docs/architect/ARCHITECTURE.md) — layering, engine contracts, binary resolution, MVVM shape,
  and the theming / two-column-layout / progress subsystems.
- [Architecture decisions (ADRs)](docs/architect/adr/) — the "why" behind key choices (e.g.
  [FFME over MediaElement](docs/architect/adr/0004-ffme-over-mediaelement.md)).
- [Feature specs](docs/product/specs/_index.md) — the living-spec layer (numbered invariants, `serves-spec:` test traceability).
- [Developer guide](docs/operations/DEV.md) — build · test · conventions. [Glossary](docs/product/GLOSSARY.md) — domain terms.
  [Roadmap](docs/product/ROADMAP.md) — shipped + future.
- [Dev setup / build from source](#build-from-source) — the .NET 10 SDK path, the
  `packaging/fetch-ffmpeg-shared.ps1` bootstrap, and `packaging/package.ps1` for the distributable.
- [Changelog](CHANGELOG.md) — release history.
- [Third-party notices](THIRD-PARTY-NOTICES.md) — FFmpeg attribution + licensing caveat.

## FFmpeg attribution

This product uses **FFmpeg** (https://ffmpeg.org), bundled as external `ffmpeg.exe` / `ffprobe.exe`
processes. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the full attribution and the
GPL/LGPL licensing note.

## Docs

Docs layout v2 (the prompt master's shared/project-types/DOCS_LAYOUT.md) - written by develop-docs-engine.py, never by hand.

| Field | Value |
|-------|-------|
| Layout | 2 |
| Repo | project-video-spliter-joiner-documentation |
| Remote | https://github.com/MrParkerZ7/project-video-spliter-joiner-documentation.git |
| Branch | main |
| Path | docs |

