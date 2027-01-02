# AGENTS.md — VideoSplitJoiner

A .NET 10 WPF app that splits and joins video **without re-encoding**. See [README](README.md),
[docs/architect/ARCHITECTURE.md](docs/architect/ARCHITECTURE.md), and [docs/product/guide/USER_GUIDE.md](docs/product/guide/USER_GUIDE.md). **`docs/` is a separate nested git repo** (`project-video-spliter-joiner-documentation`, ignored by this one): after a fresh clone run `git clone https://github.com/MrParkerZ7/project-video-spliter-joiner-documentation.git docs` from the repo root (or `soft-migrate-docs`, which attaches it) — the `docs/` links here and the spec-index tests need it, and docs changes are committed in `docs/`, not in this repo.

## Layout

- `src/Core/` — `VideoSplitJoiner.Core`, UI-free media logic (Ffmpeg, Media, Split, Join, Bulk, Errors,
  Io, Profiles, Thumbnails, Waveform).
- `src/App/` — `VideoSplitJoiner.App`, WPF UI + hand-rolled MVVM view models.
- `tests/Core.Tests/`, `tests/App.Tests/` — xUnit + FluentAssertions.
- `bench/` — `VideoSplitJoiner.Bench`, the dev-only performance bench (T-188): synthetic fixtures only, never
  packaged. See [bench/README.md](bench/README.md).
- `packaging/package.ps1` — single-file self-contained win-x64 publish + bundled ffmpeg + zip.
- `docs/todo/` — the task board, in the nested docs repo (its own git repo, ignored by this one). **Do not touch it** during code/doc work: only the `task` / `todo-*` commands and `develop-docs-engine.py` write it, and they commit it in the docs repo.

## Conventions (keep these true)

- **Core stays UI-free.** No WPF references (`PresentationFramework`/`PresentationCore`/`WindowsBase`)
  in `VideoSplitJoiner.Core`. The `CoreIsUiFreeTests` guard enforces this — keep it green.
- **UI colors come from the design tokens — never hardcode.** The theme lives in `src/App/Themes/`
  `Tokens.xaml` (brushes/radii/type) + `Controls.xaml` (control templates), merged in `App.xaml`. Views
  reference token brushes (`AccentBrush` gold, `SurfaceBrush`, `TextPrimaryBrush`, …) as `StaticResource`
  — do not add hardcoded hex/`Colors.*` in a view (a code-behind converter that can't use `StaticResource`
  is the only exception, and it uses the same token color values). Gold `AccentBrush` = primary actions /
  timeline pins / playhead / focus. The redesign reference is `docs/architect/design/references/`.
- **Typography is IBM Plex, bundled — not system fonts (G-019).** `IBM Plex Mono` (primary/mono readouts,
  `MonoFontFamily`) + `IBM Plex Sans` (`SansFontFamily`) ship as `Resource` TTFs in `src/App/Fonts/`
  (SIL OFL-1.1 — see `THIRD-PARTY-NOTICES.md`) and are referenced via pack URI with system fallbacks
  (`…#IBM Plex Mono, Consolas, Cascadia Mono`). Reference the font tokens, don't name a face directly.
- **Split and Join are two-column: visual left / tools right (G-019).** Both host their two regions in
  `Views/OrientedSplitPanel` with a draggable splitter between them — LEFT is the preview + timeline
  (Split) / clip list (Join), RIGHT is the tool panel — scrollable in Join; in Split a bounded Grid whose
  Cut-markers / Parts lists scroll internally (D-003 / T-090) (Load/Clear live on the shared tab-strip
  line, T-088). The split is a persisted per-axis ratio (the first region's fraction — defaults 0.7
  horizontal / 0.62 vertical), not a fixed width; neither region shrinks below 80px. Bulk Cut uses the
  same panel for its preview pane + row list, with its own ratio pair (defaults 0.4 / 0.5). Match the
  sample's structure — header + "lossless · no re-encode" tagline, gold format badge, file-info card,
  section headers, mono DIR/NAME fields, Join "Estimated result" panel.
  Formatting/estimate helpers are pure and unit-tested in `Core/Media/MediaFormat.cs`.
- **The Split timeline shows an audio waveform (G-033 / D-002).** A Core `IWaveformService` /
  `FfmpegWaveformService` extracts a normalized peak array (ffmpeg → downsampled **mono PCM to a temp file** —
  the `FfmpegRunner` reads stdout as text, so PCM can't be piped — → max-abs buckets, LRU-cached, best-effort
  `null` on no-audio/failure). `SplitViewModel` runs it in the **background on load, after the keyframe scan, stale-guarded** like
  it (never blocks). `TimelineView` draws a themed vector waveform band **above the `Track`, sharing
  its `0..duration` x-axis**, with the playhead + marker ticks + click-to-seek **fused across both** (one aligned
  unit — it stacks together in vertical mode). No-audio → band hidden. Mirrors the `IThumbnailService` pattern.
- **Layout has a horizontal ⇄ vertical mode toggle (G-032 / D-001).** `MainViewModel.IsVertical` (backed by
  `AppSettings.LayoutMode`, persisted) drives a title-bar toggle; Split, Join and Bulk Cut each host their two regions in a
  reusable `Views/OrientedSplitPanel` (a `Grid` subclass that flips its RowDefinitions↔ColumnDefinitions + child
  placement + the `GridSplitter` orientation on `IsVertical`) — **one instance of each region, no duplicated markup**.
  Split ratios are remembered **per-axis** (`HorizontalSplitRatio`/`VerticalSplitRatio`). Don't re-duplicate region
  markup per mode or tie layout to a hardcoded axis; put new content inside the panel's two regions, or nest another
  `OrientedSplitPanel` (as Split's Cut-markers ‖ Parts pair does, T-091). See `docs/architect/design/D-001-vertical-monitor-mode.md`.
- **Scrollbars are themed app-wide (G-027).** An implicit `ScrollBar` style (no `x:Key`) lives in
  `Themes/Controls.xaml` — thin, dark track, rounded `BorderStrong` thumb that goes `AccentBrush` gold on
  hover/drag, both orientations. Don't reintroduce the default light Windows scrollbar or per-view overrides.
- **The operation lifecycle has four distinct surfaces (G-027).** Running / Completed / Cancelled / Failed
  each render distinctly and mutually-exclusively, driven by `OperationViewModel` (`IsRunning`,
  `IsCompleted`, `IsCancelled`, `Error`) + `ResultSummary`. Completed shows ✓ + summary + Open folder;
  Cancelled is muted (not red); Failed is the red error block. `BeginRun`/`Reset` clear `Error` +
  `ResultSummary` so a new run/load/Clear never shows a stale "done". Don't tie the whole progress block to
  `IsRunning` alone (that hid completion).
- **Progress is reported on three additive channels — don't collapse them (G-025).** `IProgress<double>`
  (overall 0..1), `IProgress<OperationStatus>` (staged text), and `IProgress<PartProgress>` (per-part).
  Per-part row state (Pending/Writing/Done) rides the last one. **The fast single-pass segment-muxer path
  stays single-pass** — per-part for it is DERIVED from ffmpeg time via the pure `PartMapping.PartAt(time,
  boundaries)` function (unit-tested); do NOT switch that path to per-segment just to report parts. The
  taskbar button (`TaskbarItemInfo` → `Operation.TaskbarProgressState`/`Progress`) + the window-title ETA
  (`MainViewModel.WindowTitle`, caption kept separate via `CaptionTitle`) surface the overall progress.
- **The window uses a custom `WindowChrome` title bar** (`MainWindow.xaml` caption row + caption-button
  styles in `Themes/Controls.xaml` + `WindowStateConverters.cs`), not the native chrome. Keep the
  `WM_GETMINMAXINFO` work-area clamp + the maximized content margin — they stop a maximized window from
  covering the taskbar / clipping content. Caption buttons drive `WindowState`; close hovers `DangerBrush`.
- **All FFmpeg/ffprobe execution goes through `FfmpegRunner` / `FfprobeRunner`.** Never spawn
  `ffmpeg`/`ffprobe` directly and never build commands by string concatenation — use the typed
  `FfmpegArgs` (`ArgumentList`-based) builder.
- **Child-process std streams are decoded as UTF-8.** Both runners set
  `StandardOutputEncoding`/`StandardErrorEncoding = Encoding.UTF8` on the `ProcessStartInfo`. ffmpeg/
  ffprobe emit UTF-8 regardless of the console codepage; this is what keeps **non-ASCII (unicode)
  paths** intact through the probe JSON and the stderr tail (and it's what resolved the `.ts`/mpegts
  split failure — the exit `-28` was a mangled-path symptom). Don't remove the encoding overrides.
- **Exit `-28` / `ENOSPC` maps to `DiskFull`; disk space is pre-flighted.** `FfmpegErrorMapper` keys
  the disk-full category on the exit code (`-28` == `AVERROR(ENOSPC)`) as well as the stderr phrase,
  because an out-of-space write often leaves only a benign mpegts warning in the tail. `SplitEngine`
  runs a best-effort `DriveInfo` free-space pre-flight (`EnsureEnoughFreeSpace`) that fails early with
  the friendly message, and `JoinEngine` asks the same of the output's drive (SPEC-003 I60); keep them. Don't surface a
  raw stderr warning as the headline.
- **Errors are copyable and a full log is saved.** `UserFacingError` carries `FullText` + `LogFilePath`
  (with computed `CopyText`/`DetailText`); `ErrorLogWriter` writes the complete stderr + command +
  exit + UTC timestamp to `%LOCALAPPDATA%/VideoSplitJoiner/logs/<op>-<timestamp>.log`, best-effort
  (a logging failure never crashes the run). The `App` layer's `ErrorActions` copies to the clipboard
  and reveals the log in Explorer (Copy error / Open log file buttons on Split + Join). Keep log
  writing best-effort and the copy text unit-testable on `UserFacingError`.
- **Last input folder persists via `AppSettings`.** `LastInputDir`/`LastOutputDir` are saved to
  `%APPDATA%/VideoSplitJoiner/settings.json` (temp-then-rename, robust to missing/corrupt/unwritable —
  never throws). The file picker opens at the last input folder. Keep settings failures non-fatal
  (in-memory fallback).
- **The split output dir defaults to the loaded file's folder and re-anchors on every load (G-020).**
  `SplitViewModel.LoadAsync` sets `OutputDir = Path.GetDirectoryName(path)` unconditionally on each load
  (drag or picker), so exports default next to the source. It stays user-editable, but a new load
  discards the previous manual value and re-anchors to the new file's folder. Do **not** reinstate the
  old "default to remembered `LastOutputDir`" behavior — the file's folder wins.
- **The `-c copy` no-re-encode invariant is sacred (split + join).** Split and join must never emit
  an encoder flag. The args-builders forbid encoder tokens and require a bare `copy`; the invariant
  is re-asserted at runtime before launch and by unit tests on the token list. Lossless is the
  default everywhere. The one re-encode path is the opt-in frame-exact cut (Bulk Cut's Exact cut,
  `CutPrecision.Exact`, ADR 0018), and it lives in the separate `SmartCutEngine`, not in `SplitEngine`/
  `JoinEngine`: it re-encodes the picture of at most one GOP — the head fragment (requested start → next keyframe), or the
  whole range if it lies inside one GOP (no keyframe between start and end) — and stream-copies the rest; sound is never
  re-encoded (T-331): every track is the source's own packets of the kept range, the concat giving only the picture; a
  start already on a keyframe, a source whose codecs it cannot reproduce (MPEG-2, MPEG-4 Part 2, VP8), a file whose name and contents disagree
  about Matroska, or a source other than Matroska/WebM whose timestamps do not start at zero (MPEG-TS), falls back to the lossless cut; every `-ss` counts from
  the format start (`MediaInfo.ToSeekOffset`), and on Matroska/WebM each seek is first asked of the demuxer, since a late seek
  index hands it pictures from before a keyframe (T-352), and a Matroska joint's copied part is compared with the source
  before the file is kept (`CopiedPartMatchesAsync`: its first decoded pictures and its last second); the kept part is read from the source by the concat
  itself (two ffmpeg runs), but HEVC's is written once more on its own, since its packets need the source's parameter sets (three runs, T-201: never put
  `hevc_mp4toannexb` on the join, which spoils the head), and the cut starts on the first video frame at or after the requested time (T-190). The head
  seeks to its keyframe BEFORE it decodes (`-ss` before `-i`, T-191), and each run reports into its own slice of the row's
  fraction (`SmartCutCost`, the one cost function the Bulk Cut batch weight shares): never add the seek back after `-i`. The head is checked against the source (frame count and first frame) and a mismatch falls back
  to the lossless cut: the input seek loses the leading pictures of an MPEG-4 key frame. The keyframe the head ends on must be an
  IDR (`IVideoFrameProbe.IsIdrKeyframeAsync`, one ffprobe packet read, asked per `HeadEnd`): behind a non-IDR keyframe (an open-GOP
  H.264 file) the copied part is not self-contained, so the cut falls back before anything is written, and the Bulk row asks the
  same question before Run (T-223). Never treat the packet scan's `K` flag as "safe to cut here" for H.264.
  A start on a keyframe with the end inside a GOP is not handed to the lossless cut (it would snap the end): it is an end
  trim, one stream-copy run of the source from the keyframe to the end, with no head and no frame question (T-224) - a
  concat, or one input seek on MP4/MOV (T-280) and on Matroska (T-352).
  Do not add a re-encode branch to `SplitEngine`/`JoinEngine` or another re-encode path.
- **No auto-detect.** The black/white/scene auto-detect feature was removed (no `Core/Detect`,
  no `SplitPointDetector`, no candidate UI). Do not reintroduce a detect layer or candidate ticks;
  cuts are placed manually (typed marker, "set cut at playhead", or timeline click).
- **One bundled ffmpeg SHARED build serves preview + engine.** A single app-local `ffmpeg/` folder
  holds BOTH the shared `*.dll` (avcodec-*/avformat-*/… — P/Invoke-loaded by FFME for the preview)
  AND `ffmpeg.exe` / `ffprobe.exe` (shelled out to by the split/join engine). Don't split these into
  two bundles. Fetch it with `packaging/fetch-ffmpeg-shared.ps1`; `package.ps1` bundles the whole
  shared build. Binaries are not committed.
- **`Library.FFmpegDirectory` is set at startup.** `App.OnStartup` points
  `Unosquare.FFME.Library.FFmpegDirectory` at the ffmpeg shared DLLs **before any FFME control
  loads**, best-effort (no shared build → preview unavailable, never a crash). Keep that ordering.
- **The preview is downscaled + hardware-accelerated — never the cut.** The FFME preview enables
  HW decode and installs a `scale=W:H` downscale filter (`PreviewScale`, capped ~1080p) for smooth
  4K playback. This is preview-only: the split stays `-c copy` and is never decoded, so the cut is
  always full source resolution. Keep 4K/decode changes on the preview side of the seam.
- **Keyframe-snap is intentional (and the default).** Cuts snap to the nearest keyframe (ties → earlier,
  clamps at ends). This is a design guarantee of the lossless path, not a bug — surface deltas/warnings,
  don't try to make the lossless path frame-exact. Frame-exact is opt-in only (Bulk Cut's Exact cut →
  `SmartCutEngine`, see the `-c copy` bullet); keep `CutPrecision.Lossless` the default.
- **Keyframe indexing is background + non-blocking.** `SplitViewModel.LoadAsync` gates only on the
  fast metadata probe and **opens the preview before the keyframe scan runs**; the scan indexes in a
  cancellable background task (`IsIndexingKeyframes` / `KeyframesReady`), a new load cancels the prior
  index (stale-guard), and a cut placed mid-index awaits the same in-flight scan (snap-before-ready).
  Don't re-block the load on the full scan or add a second keyframe scan pass.
- **Keyframe scans are kept on disk, and the probe's caches are bounded (T-200, ADR 0028).** Only `MainViewModel` gives
  `MediaProbe` a `KeyframeDiskStore` (`%LOCALAPPDATA%/VideoSplitJoiner/keyframes`); never give one to a test or the bench
  (the App suite redirects the default folder, the T-140 lesson). An entry's name hashes Core's module version id, so a
  changed scan rule needs no version bump. Keep the store best-effort (a failure is a scan, never an error), keep the
  "reaches the end of the file" rule before saving, and anything new the scan yields goes into the one `KeyframeScan`
  entry, on disk too, or a restart silently loses it.
- **The keyframe scan reads the container's own index first (T-194, T-369).** `MediaProbe.GetKeyframesAsync` reads an
  MP4/MOV file's `moov` sample table (`IsoBmffKeyframeIndex`: the `moov` and some box headers, never the media
  data; H.264 whose table skips samples only with two or more reference pictures, T-431) or a Matroska/WebM file's `Cues` (`MatroskaKeyframeIndex`: never a cluster; only for a measured writer,
  ffmpeg's or mkvmerge's, and H.264 only with two or more reference pictures), chosen by the file's first bytes and checked against two short ffprobe packet
  windows at the ends of the file (the read runs on the thread pool: the scan starts from the UI thread); then the demux
  packet-flag scan (`-show_packets`, keeping `K`-flag packets), when the reader declines the file or a window disagrees; then
  the decode-based `-skip_frame nokey` frame scan, only when the packet query is empty or throws. Keep all three
  producing the same sorted-distinct output; don't drop the fallbacks. A reader declines anything it was not
  checked against (a new shape or writer needs its real-file row in its `…KeyframeIndexParityTests` first, ADR 0025), and a
  `-read_intervals` with a start always carries an end (ffprobe's open-ended `start%` is not deterministic). The Cues hold
  no decoding times: what needs a Matroska keyframe's lag asks `GetKeyframeLagAsync`, never a second whole-file scan.
- **The keyframe scan is shared, and stops when its last caller cancels (T-198).** Every wait for it (`GetKeyframesAsync`,
  `GetKeyframeSeekPointsAsync`, `StartKeyframeScan`) passes a token that is cancelled when its file leaves the screen: one wait
  without a token keeps ffprobe reading a large MKV or TS to its end.
- **What the app reads on its own yields to a run (T-205, ADR 0030).** Every best-effort reader of a video on a screen with a run (hover
  and cut-point pictures, the waveform, the picture re-take) goes through that screen's `ReaderHold.ReadAsync`: the run's lease
  cancels it, and it is made again when the run ends, never from a file the run replaced. Put a new background reader behind it; what the user asks for by
  hand is not. The waveform starts only once the keyframe index has ended. `FfmpegArgs.BestEffort()` marks the picture and waveform
  commands, which the runners start below normal priority: processor time only, it does not help the disk. Never mark an export,
  a probe or a keyframe scan (a run waits for them). Bulk Cut's whole-file scans take turns on a spinning disk (`DiskTurns`).
- **Compatibility is refused, not fixed.** An incompatible join reports named mismatches and writes
  no output. Do not silently re-encode to reconcile mismatched clips.
- **The preview player is behind `IMediaPlayer` (FFME impl).** The Split-screen preview transport
  goes through the `IMediaPlayer` abstraction (`App/Media/`). View models (`PlayerViewModel`,
  `TimelineViewModel`) stay **WPF-free** and are tested against a fake player; the only WPF-bound
  impl, `FfmeMediaPlayer` (over an FFME `Unosquare.FFME.MediaElement`, which decodes through
  ffmpeg), is thin plumbing that just has to compile — its **live playback is verified only via
  `app-run`**, never in the unit suite. `NullMediaPlayer` is the no-op default so non-UI
  constructions/tests keep working. Don't leak WPF types into the player/timeline VMs; keep new
  transport (skip/frame-step/jump/volume/mute/speed) behind `IMediaPlayer` too. The jog row's skip
  buttons pass signed-seconds `CommandParameter`s to one `SkipCommand` (±1/±5/±10/±20/±60/±300/±600/
  ±1200 — the ±10m/±20m being ±600/±1200); add new skips as buttons, not new commands.
- **The preview's sound goes out through WinMM, never FFME's DirectSound (T-291, ADR 0029).** FFME leaves its DirectSound objects to
  the garbage collector, which can release the device before its buffers and end the process (0xC0000005, no managed exception).
  `PreviewSoundOutput.Choose` sets `RendererOptions.UseLegacyAudioOut` at every `MediaOpening`; with no sound device it stays off,
  since FFME's WinMM output then fails the open. Don't drop it on an FFME upgrade without the crash probe's loop.
- **Scrub-bar hover thumbnails come from Core `IThumbnailService` (G-030).** Hovering the timeline shows
  a frame preview at the hovered time. Frames are extracted by a **separate ffmpeg CLI process** (Core
  `FfmpegThumbnailService`: `-ss <t>` fast-seek → `-frames:v 1 -vf scale=W:-1` → a temp jpg, returning
  a **PATH**, best-effort/never-throws, bucket-cached LRU for the hover; a cut-point or profile picture is an exact-time request, `GetExactThumbnailAsync`, with its own
  `x<µs>_w<width>` key, at a keyframe time minus `MediaInfo.StartTime` (T-196)) — deliberately kept **apart from the FFME
  preview** so the two don't fight. The App side stays WPF-free in the VM: `ThumbnailPreviewViewModel`
  (owned by `PlayerViewModel` as `Thumbnail`) **debounces** hover (~60ms) then **coalesces latest-wins**
  (each hover cancels the prior request's CTS; a superseded grab never clobbers a newer one), awaits off
  the UI thread, and marshals the result back via `Progress<T>`. The view (`PlayerView`) feeds hover
  samples from the slider's **passive** `MouseMove` (never `Handled` — click-seek/drag are untouched) and
  binds a `Popup` above the bar (cursor-following, clamped on-screen at the ends) showing the frame + an
  `mm:ss` label; the path is loaded into a **frozen** `BitmapImage` (`OnLoad` cache option so the temp
  file isn't locked). The temp cache is swept on new load / clear (`SetInput`/`Clear` → `IThumbnailService.Clear`).
  Keep frame extraction on the Core (CLI) side of the seam and the hover state WPF-free.
- **All cuts funnel through `AddCutAt` — one snap path.** Every way of placing a cut (manual add,
  "set cut at playhead", clicking the timeline strip) routes through `SplitViewModel.AddCutAt`, which
  keyframe-snaps and dedupes. Do not add a second snap/dedupe implementation for a new cut-entry
  surface — wire it through `AddCutAt`.
- **Cuts appear instantly — optimistic markers (`IsSnapPending`).** A cut placed while the background
  keyframe index is still running is added immediately at the requested time with `snapPending: true`
  (shows "snapping…"), then resolves in place to its nearest keyframe once the same in-flight scan
  finishes (`ResolveSnap`, re-dedupe on the final snapped time, stale-file guard). Don't re-block cut
  placement on keyframes; the keyframes-ready path stays synchronous.
- **The cut-markers list is time-ordered (T-071).** New markers are inserted into `Markers` at their
  time-sorted index (`InsertMarkerSorted`, key = `Snapped`, provisionally `Requested` while pending),
  and a pending marker re-settles into its slot when its snap resolves — so the list reads chronologically
  regardless of add order. The split plan and the "Parts to export" segments were already time-ordered
  (both sort independently); keep marker display order == chronological, and don't rely on a marker's
  list index meaning "Nth part".
- **Operations are never silent — visible progress + stage + ETA.** A running split/join must always
  show a progress bar and a status line. `OperationViewModel.IsIndeterminate` drives a busy bar until a
  real fraction (>0) arrives (ffmpeg `time=` is sparse); the engines report an `IProgress<OperationStatus>`
  stage channel (split: Preparing → Splitting (N parts) → Finalizing → Done; join: Checking
  compatibility → Joining → Finalizing → Done) synced to real work, not a timer; and `EtaEstimator`
  turns elapsed-vs-fraction into a friendly "~Ns left". Keep `OperationStatus` distinct from the numeric
  bar and keep `EtaEstimator` WPF/wall-clock-free (unit-tested).
- **Selectable parts route by selection (`SelectedSegmentIndices`).** After cuts are set, the Split
  screen projects selectable `SplitSegmentViewModel` rows; only checked parts are written. A full
  selection passes `null` and keeps the fast segment-muxer path; a strict subset passes the selected
  **original** 1-based indices and the engine uses the per-segment `-ss/-to -c copy` path (final part
  omits `-to`). Preserve original part indices in filenames; keep it lossless (no re-encode on either
  path); an empty non-null selection is an invalid request.
- **Clear / Clear all reset the screen (`IMediaPlayer.Unload`).** Split's **Clear** unloads the file,
  blanks the preview via `IMediaPlayer.Unload()`, cancels the background keyframe index, and clears
  markers/segments/results; Join's **Clear all** empties the clip list. Both are guarded off while an
  operation is running. Keep `Unload` on the player seam (blank surface + reset duration/playing state).
- **Drag/drop plumbing is code-behind that routes to existing VM entry points.** Drop and drag handlers
  live in the view code-behind (`SplitView`/`JoinView`/`BulkCutView`) and add **no** load/add/reorder
  logic — a file drop hands the **raw, unfiltered** paths to the screen VM's `AddDroppedFilesAsync`
  (T-154; the file pickers use the same door since T-158), which loads the first video (Split) / adds every
  video (Join) / adds every video not already in the list (Bulk Cut), counts what it could not take via the pure `DropRefusal`, and publishes that sentence
  as `DropSummary`. Don't filter in the view before the VM call — the VM can only report refusals it was
  handed. Drag-overs and drops are traced, best-effort, by `DropDiagnostics`
  (`%LOCALAPPDATA%/VideoSplitJoiner/logs/dragdrop.log`, capped; consecutive identical drag-over lines are
  collapsed, a drop always writes). A clip-row drag routes to `JoinViewModel.Move`
  → the same `MoveAsync` the Up/Down buttons use (one reorder path). The **accept-filter is a pure, tested helper** (`VideoFileFilter.AcceptVideoFiles` /
  `HasAnyVideo`, which `OnDragOver` uses to refuse a drag holding no video) — keep it WPF-free and
  unit-tested; don't inline extension checks in code-behind.
  **Internal vs external drags are distinguished by payload type** (`typeof(JoinItemViewModel)` =
  reorder, `DataFormats.FileDrop` = external add; on Bulk Cut's profile bar `typeof(CutProfile)` = profile reorder), never by
  guessing — preserve that when touching the Join or Bulk Cut drop handlers. Do not add new drop-side business logic; wire it through the existing VM entry points.
  A screen root that answers drags on `PreviewDragOver` must stay out of an internal drag over its own list
  (`ProfileDragMath.RootAnswer`) and answer `PreviewDragEnter` too: a handled preview silently kills the list's drop, which is
  why Join's row drag never worked (T-317). Test a drag through WPF's drop target (`tests/App.Tests/OleDrag.cs`), not only the VM.

## Rebuild before reporting a UI fix done

A green test suite is **not** evidence the user can see a change. G-041 was committed, pushed and
966-tests-green while the app binary the user actually clicked was over an hour older than the fix —
so the reported bug looked untouched and had to be reported twice.

**Rule:** any change that affects the running app (view, view-model, engine behaviour) is not "done"
until the app has been **rebuilt and relaunched**, and the change observed:

```
# 1. close the running app: it locks dist/publish, and package.ps1 refuses to run while anything runs from there
powershell -File packaging/package.ps1     # 2. rebuild what the user runs
# 3. launch dist/publish/VideoSplitJoiner.App.exe
```

Tests prove the logic; only a rebuild proves the user can reach it.

## Build / test / package

The .NET 10 SDK lives at `D:\_env_storeage\dotnet` and is **not on PATH** — invoke by full path. `global.json` holds the
build to a .NET 10 SDK, here and in the workflows (a CI runner also carries newer ones):

```powershell
D:\_env_storeage\dotnet\dotnet.exe build VideoSplitJoiner.sln -c Release
D:\_env_storeage\dotnet\dotnet.exe test  VideoSplitJoiner.sln
powershell -File packaging/package.ps1        # produces dist/VideoSplitJoiner-v<Version>-win-x64.zip
```

- **Tests use synthetic, FFmpeg-generated fixtures** and **guard-skip when the binary is absent**
  (see `FfmpegTestBinaries.SkipIfMissing`), so a machine without FFmpeg still runs green. FFmpeg
  binaries are **not committed** — the test path references them as an override; packaging copies
  them in from `-FfmpegSource`.
- `Directory.Build.props` holds `<Version>` (currently `1.3.0`; `1.0.0` shipped 2026-08-26, `1.1.0` 2026-08-29, `1.3.0` 2026-12-23; `1.2.0` was prepared but never published, and `1.3.0` carries it).
- **Performance timings go in a ticket's Build log via `bench/`, never into a test assertion (T-137); the bench
  only ever opens files it generated.** `bench fixtures` builds its synthetic matrix under its own fixture root
  (default `%TEMP%\vsj-bench-fixtures`), and every scenario's input passes the root's guard, which refuses any
  path, `..` escape or link that leads outside it, and any file the root's `fixtures.json` does not list (the
  bench's own `work\` files aside). `--root` takes only a new or empty folder or an existing bench root (its
  `.vsj-bench-root` marker). The bench builds with the solution (a Core API change breaks it), is not a test
  project, and `package.ps1` never publishes it. Never point it at a user's video. A copy-stage comparison between two builds is
  never read from one session of each (the order of the sessions moved one build's numbers 1.5 to 3 times): run one throwaway
  session, then alternate the builds A B A B on the same root and read them with `bench compare` (T-225, `bench/README.md`).

## Quality Standards

The pipeline quality tier is **Basic**. Its two security gates run on every push and pull request; its format, build,
test and pre-commit gates do not run there yet. The score, every gate and what is missing:
[docs/quality/QUALITY.md § Pipeline quality tier](docs/quality/QUALITY.md#pipeline-quality-tier). Keep that record in step
with any change to `.github/workflows/`.

## Git

- **Commit with explicit pathspecs** (`git commit -m … -- <paths>`), not `git add -A` — build output must not be
  swept into unrelated commits, and no `docs/` path belongs in a commit of this repo (it is ignored here).
- Do not edit `docs/todo/` by hand as part of code/doc changes: it is the docs repo's board, written by the `task` / `todo-*` commands and committed there by `develop-docs-engine.py commit`.
