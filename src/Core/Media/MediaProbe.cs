using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Probes media files for duration, streams, codecs, and keyframe positions, and snaps
/// arbitrary times to the nearest keyframe (so a cut lands on a copyable boundary).
/// Built on the T-002 <see cref="IFfprobeRunner"/>.
/// </summary>
public interface IMediaProbe
{
    /// <summary>
    /// Probe <paramref name="path"/> for its container, duration, and streams. A corrupt or
    /// non-media file returns <see cref="ProbeResult.ProbeFailed"/> — never throws for a bad
    /// file. Cancellation still surfaces as <see cref="OperationCanceledException"/>. A successful
    /// result is cached keyed by (path, file mtime, file length), like the keyframes, so a repeat
    /// call on an unchanged file runs no second ffprobe (T-193); failures are never cached.
    /// </summary>
    Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Return the video keyframe timestamps of <paramref name="path"/>, sorted ascending and
    /// distinct. The result is cached keyed by (path, file mtime, file length) so repeat calls
    /// on an unchanged file are cheap.
    /// </summary>
    Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// The keyframes of <see cref="GetKeyframesAsync"/> with, from the same scan, the time a stream copy of the video starts at (T-340):
    /// the first presentation time in the FILE from its first keyframe on. That is the list's first, unless the clock drops below it later
    /// in the file (two recordings joined byte for byte) or the first keyframe has no time. Null when the probe cannot say.
    /// </summary>
    async Task<(IReadOnlyList<TimeSpan> Keyframes, TimeSpan? CopyStart)> GetKeyframesAndCopyStartAsync(string path, CancellationToken ct = default) =>
        (await GetKeyframesAsync(path, ct).ConfigureAwait(false), null);

    /// <summary>
    /// <see cref="GetKeyframesAsync"/> for a caller that must also know when the file is no longer being read (T-198): a cancel ends
    /// the caller's own wait at once, while the scan behind it takes a moment to stop, or goes on for another caller.
    /// </summary>
    KeyframeScanCall StartKeyframeScan(string path, CancellationToken ct = default)
    {
        var keyframes = GetKeyframesAsync(path, ct);
        return new KeyframeScanCall(keyframes, keyframes);
    }

    /// <summary>
    /// Snap <paramref name="requested"/> to the nearest entry in <paramref name="keyframes"/>.
    /// Ties resolve to the EARLIER keyframe. A request past the last keyframe clamps to the
    /// last; before the first clamps to the first.
    /// </summary>
    KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested);

    /// <summary>
    /// Average spacing between consecutive keyframes (the mean GOP length). Useful for warning
    /// the user when snapping will be coarse. Returns <see cref="TimeSpan.Zero"/> for fewer
    /// than two keyframes.
    /// </summary>
    TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes);
}

/// <summary>
/// A keyframe scan a caller asked for (T-198): its <paramref name="Keyframes"/>, and <paramref name="Ended"/>, which completes once
/// nothing reads the file for it any more. How <paramref name="Ended"/> completes says nothing: it can be cancelled or failed.
/// </summary>
public sealed record KeyframeScanCall(Task<IReadOnlyList<TimeSpan>> Keyframes, Task Ended);

/// <inheritdoc cref="IMediaProbe" />
public sealed class MediaProbe : IMediaProbe, IReadLengthProbe, IVideoFrameProbe, ISeekLandingProbe, IHeadKeyframeProbe, IClipHeadProbe, ISoundPacketProbe, IKeyframePacketProbe, IHiddenEdgesProbe, ICutKeyframeProbe, IOpeningKeyframeProbe, IEditPiecesProbe, IRepeatedKeyframeProbe, IClipEndProbe, IClipContentProbe, ISoundSpanProbe, IClipClockProbe
{
    /// <summary>
    /// The picture, for every read of its packets: the first video stream that is not a cover picture (ffmpeg's <c>V</c>). ffprobe's
    /// <c>v:0</c> is the cover in a file that stores one ahead of its video, and a cover's one packet has no time (T-343).
    /// </summary>
    private const string PictureStream = "V:0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>How many files' keyframe scans and probes are held (T-200): past it the least recently used goes.</summary>
    internal const int ScanCacheCapacity = 512;

    /// <inheritdoc cref="ScanCacheCapacity"/>
    internal const int ProbeCacheCapacity = 2048;

    /// <summary>
    /// The most sound packets one damaged time takes with it (T-449): a transport stream packs several sound frames behind one
    /// time, and the frames after the first are counted on from it.
    /// </summary>
    private const int LongestDamagedSound = 32;

    /// <summary>How many files' sound times are held (T-449): a long recording has hundreds of thousands.</summary>
    private const int SoundCacheCapacity = 2;

    /// <summary>How far the last keyframe and the stated end may disagree, past the longest gap, for a list to be kept on disk.</summary>
    private static readonly TimeSpan StoredEndAllowance = TimeSpan.FromSeconds(2);

    /// <summary>The most one gap between keyframes may excuse at the end: a long still stretch says nothing about the last one.</summary>
    private static readonly TimeSpan StoredEndLongestGap = TimeSpan.FromSeconds(30);

    private readonly IFfprobeRunner _ffprobe;
    private readonly KeyframeDiskStore? _store;
    private readonly KeyframeScanLog? _scanLog;

    // One entry per file version holds the keyframes and (T-311) their two times, which only the packet scan has, so the
    // bound (T-200) can never drop one and keep the other.
    private readonly LruCache<KeyframeScan> _keyframeCache;

    // T-193: successful metadata probes, keyed exactly like _keyframeCache (BuildCacheKey: full path | mtime ticks |
    // length), so Join, Split and Bulk Cut stop re-running ffprobe for a file they already probed. Success only: a
    // ProbeFailed or a cancellation is never stored, so a retry probes again. No in-flight dedup (none of the callers
    // probes one file twice at once; two simultaneous calls would each run ffprobe and store equal results). The
    // MediaInfo record is immutable (IReadOnlyList streams), so callers can share the cached instance.
    private readonly LruCache<ProbeResult.ProbeSucceeded> _probeCache;

    // T-449: the sound's decoding times, keyed the same way. A split of a transport or program stream reads them all, and asks
    // again for its clock: one read serves both. Only the last files are held, since a long recording has many packets.
    private readonly LruCache<SoundTimes> _soundCache = new(SoundCacheCapacity);

    // T-451: the picture and sound packets together, in the order stored, read only where the clock may move a sound track.
    private readonly LruCache<IReadOnlyList<StoredPacket>> _storedCache = new(SoundCacheCapacity);

    /// <summary>
    /// The sound of a file: each track's decoding times in the order stored, and each single damaged one left out of them (T-449).
    /// </summary>
    private sealed record SoundTimes(IReadOnlyList<List<TimeSpan>> Tracks, IReadOnlyList<DecodingStep> Damaged);

    // T-093: in-flight dedup. A keyframe scan for a given file (keyed exactly like _keyframeCache)
    // registers itself here so a SECOND concurrent caller for the same key awaits the
    // SAME scan instead of launching a duplicate ffprobe pass. The shared scan runs on its OWN
    // token (not any one caller's CT), so a caller that cancels its own await can never
    // cancel the shared scan for the other awaiters (cancellation-safety); T-198: the LAST one to cancel
    // does (SharedScan). T-239: the entry is stored BEFORE the scan starts (JoinOrStartSharedScan: TryAdd) and
    // removed by INSTANCE before the shared task settles (RunSharedScanAsync) or before it is stopped (LeaveSharedScan);
    // only SUCCESSFUL results are promoted to _keyframeCache. So a settled scan is never left registered, a
    // failed/cancelled shared scan is never served to a later call, and a later retry re-scans cleanly.
    private readonly ConcurrentDictionary<string, SharedScan> _inFlightScans = new();

    /// <summary>
    /// The one scan of a file its callers share, and how many of them still wait for it (T-198). Once the last one has cancelled it is
    /// abandoned for good: nobody can join it any more, and its token stops whatever step it is in.
    /// </summary>
    private sealed class SharedScan
    {
        // Never disposed: a caller's cancel can meet the scan's own end, and a source with no timer holds nothing to release.
        private readonly CancellationTokenSource _abandon = new();
        private readonly object _lock = new();
        private int _waiting = 1; // the caller that starts it

        public TaskCompletionSource<KeyframeScan> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Abandoned => _abandon.Token;

        /// <summary>Count one more caller in; false when the scan has been abandoned.</summary>
        public bool TryJoin()
        {
            lock (_lock)
            {
                if (_waiting == 0)
                {
                    return false;
                }

                _waiting++;
                return true;
            }
        }

        /// <summary>Count a caller that cancelled out; true when it was the last, and the scan is now abandoned.</summary>
        public bool Leave()
        {
            lock (_lock)
            {
                return --_waiting == 0;
            }
        }

        /// <summary>Stop the scan, off the caller's thread: that is the UI thread, and a process tree may be killed.</summary>
        public void Stop() => _ = _abandon.CancelAsync();
    }

    /// <summary>
    /// Test-only seam (T-239): called with the shared scan's Task right after the scan has been started and before
    /// the registering call returns, so a test can hold that call until the scan has finished.
    /// </summary>
    internal Action<Task>? AfterScanStartedForTest { get; set; }

    /// <summary>
    /// Which scan path the LAST <see cref="GetKeyframesAsync"/> call actually used. Internal —
    /// exposed only so tests can assert the sample-table path ran, then the fast packet path (and
    /// that each fallback fires when the one before it yields nothing). Not part of the public
    /// contract; not reset by cache hits.
    /// </summary>
    internal KeyframeScanPath LastScanPath { get; private set; }

    /// <summary>
    /// T-205: what makes the whole-file scans of one spinning disk run one after another; null (the default) lets them all run. A file
    /// whose own index answers never waits for a turn.
    /// </summary>
    public DiskTurns? WholeFileTurns { get; init; }

    /// <summary>
    /// Test seam (T-194): opens the file for the sample-table reader. The default is read-only and shares the file with writers and
    /// deleters (<c>FileShare.ReadWrite | Delete</c>), so the read can never block a Replace-originals swap, a rename, a delete or
    /// a file still being written.
    /// </summary>
    internal Func<string, Stream> OpenKeyframeSource { get; set; } = OpenForKeyframeIndex;

    /// <summary>
    /// Test seam (T-194): the reader of the container's own index. The default is <see cref="ReadKeyframeIndex"/>: the Matroska
    /// Cues reader (T-369) for a file that starts as one, else the sample-table reader.
    /// A test substitutes one that returns a list the file does not hold, to see the anchor refuse it.
    /// </summary>
    internal Func<Func<Stream>, CancellationToken, SampleTableAnswer> KeyframeIndexReader { get; set; } = ReadKeyframeIndex;

    /// <summary>
    /// The keyframes from the container's own index, by the file's first bytes and never its name: a Matroska or WebM file's from its
    /// <c>Cues</c> (<see cref="MatroskaKeyframeIndex"/>), every other file's from an ISO base media sample table
    /// (<see cref="IsoBmffKeyframeIndex"/>). The file is opened once.
    /// </summary>
    private static SampleTableAnswer ReadKeyframeIndex(Func<Stream> open, CancellationToken ct)
    {
        Stream? stream = null;
        try
        {
            var opened = stream = open();
            if (MatroskaKeyframeIndex.Starts(opened))
            {
                var cues = MatroskaKeyframeIndex.TryRead(() => opened, out var whyNot, ct);
                return new SampleTableAnswer(cues, whyNot);
            }

            var table = IsoBmffKeyframeIndex.TryRead(() => opened, out var declined, ct);
            return new SampleTableAnswer(table, declined);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ObjectDisposedException or ArgumentException)
        {
            // A file that cannot be opened or started on: the kind of the error only, as the readers say it (T-367).
            return new SampleTableAnswer(null, ex.GetType().Name);
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>
    /// Create a probe over an existing ffprobe runner. With a <paramref name="store"/> the keyframe scans are also kept
    /// between runs (T-200), and with a <paramref name="scanLog"/> each MP4/MOV scan that did not end on the sample table
    /// leaves a line saying why (T-367); without either, nothing is written to disk.
    /// </summary>
    public MediaProbe(IFfprobeRunner ffprobe, KeyframeDiskStore? store = null, KeyframeScanLog? scanLog = null)
        : this(ffprobe, store, ScanCacheCapacity, ProbeCacheCapacity)
    {
        _scanLog = scanLog;
    }

    internal MediaProbe(IFfprobeRunner ffprobe, KeyframeDiskStore? store, int scanCapacity, int probeCapacity)
    {
        _ffprobe = ffprobe ?? throw new ArgumentNullException(nameof(ffprobe));
        _store = store;
        _keyframeCache = new LruCache<KeyframeScan>(scanCapacity);
        _probeCache = new LruCache<ProbeResult.ProbeSucceeded>(probeCapacity);
    }

    /// <inheritdoc />
    public async Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return ProbeResult.Failure("Path is empty.");
        }

        if (!File.Exists(path))
        {
            return ProbeResult.Failure($"File does not exist: '{path}'.");
        }

        // T-193: the lookup comes after both guards, so an empty path or a missing file is answered without the cache
        // (a cached entry never masks a deleted file). The key is read before ffprobe runs, so a file that changes
        // during the probe is cached under its old version and the next call probes again. A file that vanishes
        // between the guard and the key read has no key: it is probed uncached, as before the cache existed.
        // A cancelled token still throws on a cache hit, as it did when every call reached ffprobe (I8), so the
        // only change the cache makes is the ffprobe process it saves.
        var hasKey = TryBuildCacheKey(path, out var cacheKey);
        if (hasKey && _probeCache.TryGetValue(cacheKey, out var cached))
        {
            ct.ThrowIfCancellationRequested();
            return cached;
        }

        var args = FfmpegArgs.ForFfprobe()
            .Raw("-show_streams", "-show_format", "-print_format", "json")
            .Input(path);

        string json;
        try
        {
            json = await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false);
        }
        catch (FfprobeException ex)
        {
            // A non-media / corrupt file makes ffprobe exit non-zero — convert to a typed failure.
            return ProbeResult.Failure($"ffprobe could not read '{path}': {ex.Message}");
        }

        FfprobeShowRoot? root;
        try
        {
            root = JsonDeserialize<FfprobeShowRoot>(json);
        }
        catch (JsonException ex)
        {
            return ProbeResult.Failure($"ffprobe output for '{path}' was not valid JSON: {ex.Message}");
        }

        if (root?.Streams is null || root.Streams.Count == 0)
        {
            return ProbeResult.Failure($"No media streams found in '{path}'.");
        }

        var video = new List<StreamInfo>();
        var audio = new List<StreamInfo>();
        var streamDurations = new List<TimeSpan>();
        var extraStreams = 0;
        var unreadable = new List<StreamInfo>();
        var others = new List<StreamInfo>();

        foreach (var s in root.Streams)
        {
            var info = MapStream(s);
            if (info.IsVideo)
            {
                video.Add(info);
                if (info.IsCoverPicture)
                {
                    extraStreams++; // a cover picture is a video stream that is not the picture
                }
            }
            else if (info.IsAudio)
            {
                audio.Add(info);
            }
            else
            {
                extraStreams++; // subtitle, data, attachment (T-224)
                if (info.CodecName == "unknown")
                {
                    unreadable.Add(info); // T-353
                }

                others.Add(info); // T-343
            }

            if (TryParseSeconds(s.Duration, out var sd))
            {
                streamDurations.Add(sd);
            }
        }

        // The pictures first and the cover pictures after them, each group as the file stores it: whoever takes the first video stream
        // takes the picture, not a cover stored ahead of it (T-343).
        video = video.OrderBy(v => v.IsCoverPicture).ToList();

        var duration = ResolveDuration(root.Format?.Duration, streamDurations);
        var container = root.Format?.FormatName ?? "unknown";

        // T-219: the time base of ffmpeg's input -ss (an offset from format.start_time); zero when absent or unparsable.
        var startTime = TryParseSeconds(root.Format?.StartTime, out var st) ? st : TimeSpan.Zero;

        // T-380: an AVI that was never finished states no length, or a wrong one; one that states none at all is read the same way.
        var lengthFromPackets = container == "avi" && (duration <= TimeSpan.Zero || AviHeader.NeverFinished(path));
        if (lengthFromPackets)
        {
            if (await ReadLengthFromPacketsAsync(path, startTime, ct).ConfigureAwait(false) is not { } read)
            {
                return ProbeResult.Failure(
                    $"'{path}' is a recording that was never finished, and its length could not be read from it.");
            }

            duration = read;
        }

        var info2 = new MediaInfo(
            duration, container, video.AsReadOnly(), audio.AsReadOnly(), startTime, extraStreams, unreadable.AsReadOnly(), others.AsReadOnly(),
            LengthFromPackets: lengthFromPackets);
        var success = new ProbeResult.ProbeSucceeded(info2);
        if (hasKey)
        {
            _probeCache.Set(cacheKey, success); // success only — every failure path above returned before this line
        }

        return success;
    }

    /// <summary>
    /// T-380: how long the file is by its packets: the last moment a packet of any stream reaches (its presentation time, else its
    /// decoding time, plus its length), counted from <paramref name="startTime"/>. A demux-level read of the whole file, since such a
    /// file has no index to seek by. Null when ffprobe cannot read it or no packet ends after the start.
    /// </summary>
    private async Task<TimeSpan?> ReadLengthFromPacketsAsync(string path, TimeSpan startTime, CancellationToken ct)
    {
        var args = FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-show_entries", "packet=pts_time,dts_time,duration_time", "-print_format", "json=compact=1")
            .Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }

        var end = TimeSpan.Zero;
        foreach (var packet in root?.Packets ?? new List<FfprobePacket>())
        {
            if (!TryParseSeconds(packet.PtsTime, out var reaches) && !TryParseSeconds(packet.DtsTime, out reaches))
            {
                continue;
            }

            if (TryParseSeconds(packet.DurationTime, out var lasts) && lasts > TimeSpan.Zero)
            {
                reaches += lasts;
            }

            if (reaches > end)
            {
                end = reaches;
            }
        }

        return end > startTime ? end - startTime : null;
    }

    /// <inheritdoc />
    public async Task<TimeSpan?> GetReadLengthAsync(string path, CancellationToken ct = default)
    {
        // Off the caller's thread: the player asks from the UI thread. Only an AVI can be one, and its probe is cached.
        if (!await Task.Run(() => AviHeader.Is(path), ct).ConfigureAwait(false))
        {
            return null;
        }

        return await ProbeAsync(path, ct).ConfigureAwait(false) is ProbeResult.ProbeSucceeded { Info: { LengthFromPackets: true } info }
            ? info.Duration
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
        (await GetKeyframesAndCopyStartAsync(path, ct).ConfigureAwait(false)).Keyframes;

    /// <inheritdoc />
    public async Task<(IReadOnlyList<TimeSpan> Keyframes, TimeSpan? CopyStart)> GetKeyframesAndCopyStartAsync(string path, CancellationToken ct = default)
    {
        var scan = await ScanAsync(path, ct).ConfigureAwait(false);
        return (scan.Keyframes, scan.CopyStart);
    }

    /// <inheritdoc />
    public KeyframeScanCall StartKeyframeScan(string path, CancellationToken ct = default)
    {
        var ended = Task.CompletedTask; // a cached list, or a call that fails before it reads anything
        var keyframes = KeyframesAsync(); // joins its scan before its first wait, so `ended` is that scan by the next line
        return new KeyframeScanCall(keyframes, ended);

        async Task<IReadOnlyList<TimeSpan>> KeyframesAsync() =>
            (await ScanAsync(path, ct, scan => ended = scan).ConfigureAwait(false)).Keyframes;
    }

    /// <summary>
    /// This file version's scan: the one in memory, else the one shared scan in flight or started now, which
    /// <paramref name="joined"/> is given before the first wait.
    /// </summary>
    private async Task<KeyframeScan> ScanAsync(string path, CancellationToken ct, Action<Task>? joined = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path is empty.", nameof(path));
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Cannot read keyframes; file does not exist.", path);
        }

        var cacheKey = BuildCacheKey(path);
        if (_keyframeCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        ct.ThrowIfCancellationRequested(); // a caller that has already cancelled starts no scan

        // T-093: in-flight dedup. Join (or start) the ONE shared scan for this key. It runs on its OWN
        // token so no single caller's CT can tear it down for the others; this caller then awaits it through
        // its OWN CT via WaitAsync, so cancelling here throws for THIS caller only, at once.
        var scan = JoinOrStartSharedScan(path, cacheKey);
        joined?.Invoke(scan.Completion.Task);

        try
        {
            return await scan.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LeaveSharedScan(cacheKey, scan);
            throw;
        }
    }

    /// <summary>
    /// Returns the ONE shared scan for this key with this caller counted in, starting it when none is registered (T-093, T-239).
    /// The entry is stored BEFORE the scan starts, so the scan's own removal can never run ahead of the registration: whoever
    /// wins <c>TryAdd</c> owns the scan, and a removal only ever removes that very entry.
    /// </summary>
    private SharedScan JoinOrStartSharedScan(string path, string cacheKey)
    {
        while (true)
        {
            if (_inFlightScans.TryGetValue(cacheKey, out var existing))
            {
                if (existing.TryJoin())
                {
                    return existing;
                }

                Unregister(cacheKey, existing); // T-198: abandoned a moment ago, and never joined again
                continue;
            }

            var scan = new SharedScan();
            if (!_inFlightScans.TryAdd(cacheKey, scan))
            {
                continue; // another caller registered first (or the entry just settled): look again
            }

            _ = RunSharedScanAsync(path, cacheKey, scan);
            AfterScanStartedForTest?.Invoke(scan.Completion.Task);
            return scan;
        }
    }

    /// <summary>
    /// A caller stopped waiting (T-198). While another still waits nothing happens to the scan; the last one to leave stops it, since
    /// ffprobe would otherwise read a file nobody asks about to its end.
    /// </summary>
    private void LeaveSharedScan(string cacheKey, SharedScan scan)
    {
        if (scan.Leave())
        {
            Unregister(cacheKey, scan);
            scan.Stop();
        }
    }

    /// <summary>Takes out <paramref name="scan"/>'s own entry (compared by instance, T-239), never a newer scan's.</summary>
    private void Unregister(string cacheKey, SharedScan scan) =>
        _inFlightScans.TryRemove(new KeyValuePair<string, SharedScan>(cacheKey, scan));

    /// <summary>
    /// The single shared keyframe scan for one cache key (T-093). Runs on its OWN token
    /// (<see cref="SharedScan.Abandoned"/>) so it is not tied to any individual caller's
    /// cancellation, promotes a SUCCESSFUL result into <see cref="_keyframeCache"/>, and removes ITS OWN
    /// <see cref="_inFlightScans"/> entry (compared by instance, T-239) BEFORE it completes the shared task — so a
    /// failed/cancelled scan caches nothing, is never served to a later call, and a later call re-scans from scratch.
    /// </summary>
    private async Task RunSharedScanAsync(string path, string cacheKey, SharedScan scan)
    {
        KeyframeScan? scanned = null;
        Exception? failure = null;
        try
        {
            scanned = await ScanSharedAsync(path, cacheKey, scan.Abandoned).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // Drop the entry first (only if it is still this scan's task), then settle: a caller that sees the result
        // can never find the settled entry still registered. On success the result already lives in _keyframeCache.
        Unregister(cacheKey, scan);
        if (failure is null)
        {
            scan.Completion.SetResult(scanned!);
        }
        else if (scan.Abandoned.IsCancellationRequested)
        {
            // T-198: whatever ended it, nobody waits for it: as a failure it would reach the app's unobserved-error log.
            scan.Completion.SetCanceled(scan.Abandoned);
        }
        else
        {
            scan.Completion.SetException(failure);
        }
    }

    private async Task<KeyframeScan> ScanSharedAsync(string path, string cacheKey, CancellationToken abandoned)
    {
        // Run the scan body off the caller's synchronous stretch.
        await Task.Yield();

        // T-200: a scan an earlier run kept answers with no ffprobe at all. Off the caller's context: it is file I/O,
        // and Split and Bulk Cut start the scan from the UI thread.
        if (_store is not null && await Task.Run(() => _store.TryLoad(cacheKey)).ConfigureAwait(false) is { } stored)
        {
            LastScanPath = KeyframeScanPath.Stored;
            _keyframeCache.Set(cacheKey, stored);
            return stored;
        }

        // First (T-194, T-369): an MP4/MOV file lists its keyframes in its own sample table, and a Matroska or WebM file in its
        // Cues, which are read in a few milliseconds without touching the media data; two short ffprobe packet windows at the
        // ends of the file then check the list against the demuxer. Anything the reader cannot prove, and any disagreement,
        // leaves this null and the whole-file scan below runs exactly as it always did.
        var started = Stopwatch.GetTimestamp();
        var (indexed, whyNot) = await TryKeyframesFromIndexAsync(path, abandoned).ConfigureAwait(false);
        var result = indexed?.Keyframes;
        if (indexed is not null)
        {
            LastScanPath = indexed.FromCues ? KeyframeScanPath.Cues : KeyframeScanPath.Index;
        }

        IReadOnlyList<KeyframeSeekPoint> seekPoints = Array.Empty<KeyframeSeekPoint>();
        TimeSpan? copyStart = null; // only packets tell: a sample table is read for a file of one edit, whose times only go up
        IReadOnlyList<DecodingStep>? longSteps = null; // only packets tell: asked of transport and program streams, which have no sample table
        ScanClock? clock = null; // only packets tell: asked of transport and program streams, which have no sample table
        var packetQueryFailed = false;

        // Then (T-031): read keyframe PACKETS at the demux level — no frame decoding, so the
        // scan is fast even on 4K clips. Fall back to the frame-decode scan if the packet query
        // fails or yields zero keyframes, so correctness never regresses. The shared scan is not
        // bound to a caller CT, only to its own — see the dedup note on _inFlightScans.
        var answeredBy = "packets"; // what the scan log calls the path that answered, when the table did not
        SemaphoreSlim? turn = null;
        try
        {
            if (result is null && WholeFileTurns is { } turns)
            {
                var asked = Stopwatch.GetTimestamp();
                turn = await turns.EnterAsync(path, abandoned).ConfigureAwait(false);
                started += Stopwatch.GetTimestamp() - asked; // the scan log says what the scan took, not the wait
            }

            if (result is null)
            {
                try
                {
                    var packets = await ScanKeyframesFromPacketsAsync(path, abandoned).ConfigureAwait(false);
                    // T-445, T-447: kept where no keyframe has a time and the frame scan lists them.
                    clock = packets.Clock;
                    longSteps = packets.LongSteps;
                    if (packets.Keyframes.Count > 0)
                    {
                        LastScanPath = KeyframeScanPath.Packets;
                        result = packets.Keyframes;
                        seekPoints = packets.SeekPoints;
                        copyStart = packets.CopyStart;
                    }
                }
                catch (FfprobeException)
                {
                    // Packet query failed outright — fall through to the frame scan below.
                    packetQueryFailed = true;
                }
            }

            if (result is null)
            {
                result = await ScanKeyframesFromFramesAsync(path, abandoned).ConfigureAwait(false);
                LastScanPath = KeyframeScanPath.Frames;
                answeredBy = "frames";
            }
        }
        catch (Exception) when (whyNot is not null)
        {
            var ended = abandoned.IsCancellationRequested ? "stopped" : "failed";
            await RecordScanAsync(path, ended, whyNot, started).ConfigureAwait(false);
            throw;
        }
        finally
        {
            turn?.Release(); // the runner returns only once ffprobe has ended, killed or not
        }

        // Started here and awaited last: nothing may wait between the scan's end and the keeping of its list, or a file that
        // leaves the screen meanwhile would lose a finished read.
        var written = whyNot is null
            ? Task.CompletedTask
            : RecordScanAsync(path, abandoned.IsCancellationRequested ? "stopped" : answeredBy, whyNot, started);
        if (abandoned.IsCancellationRequested)
        {
            await written.ConfigureAwait(false); // nobody waits for this scan any more, so its line delays no one
        }

        abandoned.ThrowIfCancellationRequested(); // T-198: an abandoned scan leaves no list, in memory or on disk

        // Success only: promote to the durable cache so repeat calls are cheap.
        var scan = new KeyframeScan(result, seekPoints, copyStart, longSteps, clock);
        _keyframeCache.Set(cacheKey, scan);

        // T-200: keep it for the next run, when it is worth keeping. A list from the container's index already costs
        // milliseconds. A packet query that failed may work next time, with its seek points. And a list that cannot be shown to
        // reach the end (a read error can end a scan early with no error) stays in memory.
        if (_store is not null
            && indexed is null
            && !packetQueryFailed
            && _probeCache.TryGetValue(cacheKey, out var probed)
            && ReachesTheEnd(result, probed.Info.Duration, FileStartOf(probed.Info)))
        {
            await Task.Run(() => _store.Save(cacheKey, scan)).ConfigureAwait(false);
        }

        await written.ConfigureAwait(false);
        return scan;
    }

    /// <summary>Writes the scan's line (T-367), off the caller's context: it is file I/O, and Split and Bulk Cut scan from the UI thread.</summary>
    private Task RecordScanAsync(string path, string used, string reason, long started)
    {
        if (_scanLog is not { } log || !KeyframeScanLog.Covers(path))
        {
            return Task.CompletedTask;
        }

        var took = Stopwatch.GetElapsedTime(started);
        return Task.Run(() => log.Record(path, used, reason, took));
    }

    /// <summary>
    /// What the probed duration is counted from (T-200): zero for Matroska, whose header states the END time; the format's
    /// start time for every other container, negative on a transport stream whose timestamps wrap. Some of those (ASF, NUT,
    /// some fragmented MP4s) state an end time too: one that starts late then looks to run past its end and is not kept,
    /// which costs a rescan and nothing else.
    /// </summary>
    private static TimeSpan FileStartOf(MediaInfo info) =>
        info.Container.Contains("matroska", StringComparison.Ordinal) ? TimeSpan.Zero : info.StartTime;

    /// <summary>
    /// True when the list's last keyframe is where the file ends (T-200): no further before it than the longest gap between
    /// keyframes (30 s at most) plus 2 s, and no more than 2 s past it, which would mean the two are not on one timeline.
    /// <paramref name="fileStart"/> is what <paramref name="duration"/> is counted from.
    /// </summary>
    internal static bool ReachesTheEnd(IReadOnlyList<TimeSpan> keyframes, TimeSpan duration, TimeSpan fileStart)
    {
        if (keyframes.Count == 0 || duration <= TimeSpan.Zero)
        {
            return false;
        }

        var longestGap = TimeSpan.Zero;
        for (var i = 1; i < keyframes.Count; i++)
        {
            var gap = keyframes[i] - keyframes[i - 1];
            if (gap > longestGap)
            {
                longestGap = gap;
            }
        }

        if (longestGap > StoredEndLongestGap)
        {
            longestGap = StoredEndLongestGap;
        }

        var left = duration - (keyframes[^1] - fileStart);
        return left >= -StoredEndAllowance && left <= longestGap + StoredEndAllowance;
    }

    /// <summary>
    /// Test-only: run ONLY the fast packet path (no fallback, no cache). Used by parity/perf tests.
    /// </summary>
    internal async Task<IReadOnlyList<TimeSpan>> ScanKeyframesFromPacketsForTestAsync(string path, CancellationToken ct = default) =>
        (await ScanKeyframesFromPacketsAsync(path, ct).ConfigureAwait(false)).Keyframes;

    /// <summary>
    /// Test-only: run ONLY the decode-based frame path (no fallback, no cache). Used by parity/perf tests.
    /// </summary>
    internal Task<IReadOnlyList<TimeSpan>> ScanKeyframesFromFramesForTestAsync(string path, CancellationToken ct = default) =>
        ScanKeyframesFromFramesAsync(path, ct);

    /// <summary>
    /// Fast path: demux-level keyframe scan via <c>-show_packets</c>. Keeps packets whose flags
    /// contain the <c>K</c> keyframe marker; timestamp = <c>pts_time</c> (falling back to
    /// <c>dts_time</c>). Returns sorted-distinct times. Packets arrive in DTS order, so sorting
    /// is required. A program stream's packets are asked for with their missing times worked out (<see cref="ProgramStream"/>).
    /// </summary>
    private async Task<KeyframeScan> ScanKeyframesFromPacketsAsync(string path, CancellationToken ct)
    {
        var root = await ReadAllPacketsAsync(path, ct).ConfigureAwait(false);
        var damaged = new List<DecodingStep>();
        var times = DecodingTimes(root, damaged);
        return new KeyframeScan(
            KeyframeTimes(root).ToList().AsReadOnly(), SeekPoints(root), CopyStart(root), LongSteps(times),
            Clock(root, times, damaged));
    }

    /// <summary>
    /// Every packet of the picture (T-212): ffprobe's CSV, a line at a time, so no copy of its output is held. A run that skipped
    /// the stream probing and listed nothing is run again with it: a file can begin with <c>ftyp</c> and still be read as a
    /// program stream (a <c>moov</c> whose handler says <c>MPEG</c>), which lists no packet without it and exits 0.
    /// </summary>
    private async Task<FfprobePacketsRoot> ReadAllPacketsAsync(string path, CancellationToken ct)
    {
        var packets = new List<FfprobePacket>();
        void Add(string line)
        {
            if (FfprobePacketCsv.Parse(line) is { } packet)
            {
                packets.Add(packet);
            }
        }

        var args = PacketScanArgs(path);
        await _ffprobe.RunLinesAsync(args, Add, ct).ConfigureAwait(false);
        if (packets.Count == 0 && args.ToList().Contains(StreamInfoSkip.Flag))
        {
            await _ffprobe.RunLinesAsync(PacketScanArgs(path, findStreamInfo: true), Add, ct).ConfigureAwait(false);
        }

        return new FfprobePacketsRoot { Packets = packets };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>?> GetKeyframePacketNumbersAsync(
        string path, IReadOnlyList<TimeSpan> keyframes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        FfprobePacketsRoot root;
        try
        {
            root = await ReadAllPacketsAsync(path, ct).ConfigureAwait(false);
        }
        catch (FfprobeException)
        {
            return null;
        }

        var numbers = new int[keyframes.Count];
        Array.Fill(numbers, -1);
        var number = -1;
        foreach (var p in root.Packets!)
        {
            var key = IsKeyframeFlag(p.Flags);
            if (number < 0 && !key)
            {
                continue;
            }

            number++;
            if (!key || (!TryParseSeconds(p.PtsTime, out var time) && !TryParseSeconds(p.DtsTime, out time)))
            {
                continue;
            }

            for (var i = 0; i < keyframes.Count; i++)
            {
                if (numbers[i] < 0 && keyframes[i] == time)
                {
                    numbers[i] = number;
                }
            }
        }

        return numbers.All(n => n > 0) ? numbers : null;
    }

    /// <inheritdoc />
    public async Task<TimeSpan?> GetLongestStillAsync(string path, bool withSound, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var scan = await ScanAsync(path, ct).ConfigureAwait(false);
            var steps = scan.LongSteps?.OrderByDescending(d => d.Length).ToList() ?? new List<DecodingStep>();
            if (!withSound)
            {
                return steps.Count > 0 ? steps[0].Length : TimeSpan.Zero;
            }

            // T-449: the sound is read with no long step of the picture too, since a sound can pause where the picture runs on.
            var tracks = (await SoundAsync(path, ct).ConfigureAwait(false)).Tracks;
            var allowed = LongestAllowed(tracks, steps);
            return MayMoveSound(scan.Clock, tracks)
                ? await KeptInStepAsync(path, allowed, tracks, steps, ct).ConfigureAwait(false)
                : allowed;
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException or IOException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<ClockJump?> GetClockJumpAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var steps = (await ScanAsync(path, ct).ConfigureAwait(false)).LongSteps;
            if (steps is null || steps.Count == 0)
            {
                return null; // the sound is read only where the picture has a long step
            }

            var sound = await SoundDecodingTimesAsync(path, ct).ConfigureAwait(false);
            var jumps = steps.Where(step => SoundJumps(sound, step)).ToList();
            return jumps.Count == 0 ? null : new ClockJump(jumps[0].From, jumps[0].Length, jumps.Min(step => step.Length));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// T-451: true where what <see cref="LongestAllowed"/> reads, the gaps ahead of up to an hour, does not tell the whole of
    /// the sound: the picture's clock starts again or jumps over an hour, or a track's does or pauses for over an hour.
    /// </summary>
    private static bool MayMoveSound(ScanClock? clock, IReadOnlyList<List<TimeSpan>> tracks) =>
        tracks.Count > 0
        && (clock is { Breaks.Count: > 0 }
            || tracks.Any(track => track.Zip(track.Skip(1)).Any(p => p.Second - p.First > LongestStill || p.First - p.Second > ClockBack)));

    /// <summary>
    /// T-451: <paramref name="allowed"/>, or a longer step that does less harm where ffmpeg would move a sound track at it: a
    /// sound that stops before the clock starts again, or comes back after it, leaves a gap no look ahead sees. The rule is
    /// followed over the packets at <paramref name="allowed"/>, then at each step it takes out, the shortest first. The harm
    /// of a limit is the sound it moves, the time it leaves pictures standing that the file does not, and the jumps it keeps:
    /// a longer limit can save a second of sound and freeze half a minute. <paramref name="allowed"/> where the packets cannot
    /// be read.
    /// </summary>
    private async Task<TimeSpan> KeptInStepAsync(
        string path, TimeSpan allowed, IReadOnlyList<List<TimeSpan>> tracks, IReadOnlyList<DecodingStep> longSteps,
        CancellationToken ct)
    {
        IReadOnlyList<StoredPacket> packets;
        try
        {
            packets = await StoredPacketsAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FfprobeException or IOException)
        {
            return allowed;
        }

        var stretches = PictureStretches(packets);
        var sound = Merged(tracks);
        var jumps = longSteps.Where(step => SoundJumps(sound, step)).ToList();
        var limit = allowed > ShortStep ? allowed + TimeSpan.FromSeconds(1) : ShortStep; // what a split then passes
        var (harm, moved, steps) = Harm(limit);
        var best = allowed;
        // A step the harm counts, a little under the limit too, is one to try; what is returned must raise ffmpeg's own limit.
        var longer = steps
            .Select(s => s.Duration())
            .Where(s => s > limit - LimitEdge && s <= LongestStill)
            .Select(s => TimeSpan.FromSeconds(Math.Max(Math.Ceiling(s.TotalSeconds), (ShortStep + LimitEdge).TotalSeconds)))
            .Distinct()
            .Order()
            .Take(MostLimitsTried);
        foreach (var step in longer)
        {
            if (moved == 0)
            {
                break;
            }

            var tried = Harm(step + TimeSpan.FromSeconds(1));
            if (tried.Harm < harm)
            {
                (harm, moved, best) = (tried.Harm, tried.Moved, step);
            }
        }

        return best;

        (TimeSpan Harm, int Moved, IReadOnlyList<TimeSpan> Steps) Harm(TimeSpan at)
        {
            var (offsets, taken) = ClockMending.Follow(packets, at - LimitEdge);
            var shifts = ClockMending.Shifts(packets, offsets, stretches, at);
            var ticks = shifts.Sum(s => s.Length.Ticks) + jumps.Where(j => j.Length <= at).Sum(j => j.Length.Ticks);
            return (TimeSpan.FromTicks(ticks) + ClockMending.Standing(packets, offsets), shifts.Count, taken);
        }
    }

    /// <summary>The most longer limits a file's packets are followed at.</summary>
    private const int MostLimitsTried = 8;

    /// <summary>
    /// Moved sound is looked for this much under a limit (T-451): ffmpeg times its next packet by its own reckoning, and a
    /// step under the limit by the file's durations can be over it by that one (measured: 9.97 s read, 10.06 s mended).
    /// </summary>
    private static readonly TimeSpan LimitEdge = TimeSpan.FromMilliseconds(250);

    /// <summary>The stretch each picture packet is stored in, in the order of the first picture track's packets (T-451).</summary>
    private static int[] PictureStretches(IReadOnlyList<StoredPacket> packets)
    {
        var video = ClockMending.FirstPictureTrack(packets);
        return StretchesOf(packets.Where(p => !p.Sound && p.Track == video).Select(p => p.Time).ToList());
    }

    /// <summary>
    /// Every picture and sound packet with a decoding time, as ffmpeg hands them out. Read as CSV: a long recording has
    /// millions of them.
    /// </summary>
    private async Task<IReadOnlyList<StoredPacket>> StoredPacketsAsync(string path, CancellationToken ct)
    {
        var hasKey = TryBuildCacheKey(path, out var key);
        if (hasKey && _storedCache.TryGetValue(key, out var known))
        {
            return known;
        }

        var args = FfmpegArgs.ForFfprobe()
            .Raw("-show_entries", StoredPacketFields, "-of", "csv=p=0")
            .WithPresentationTimes(path)
            .Input(path);
        var packets = StoredPackets(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        if (hasKey)
        {
            _storedCache.Set(key, packets);
        }

        return packets;
    }

    private const string StoredPacketFields = "packet=codec_type,stream_index,dts_time,duration_time,pos";

    /// <summary>
    /// The packets of ffprobe's CSV lines, a line a packet: its kind, stream, decoding time, duration and place in the file, in
    /// ffprobe's own order, with anything after them left out.
    /// </summary>
    private static List<StoredPacket> StoredPackets(string csv)
    {
        var packets = new List<StoredPacket>();
        Span<Range> fields = stackalloc Range[6];
        foreach (var line in csv.AsSpan().EnumerateLines())
        {
            var count = line.Split(fields, ',');
            if (count < 5)
            {
                continue;
            }

            var kind = line[fields[0]];
            if (!(kind.SequenceEqual("video") || kind.SequenceEqual("audio"))
                || !int.TryParse(line[fields[1]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index)
                || Seconds(line[fields[2]]) is not { } time)
            {
                continue;
            }

            var place = long.TryParse(line[fields[4]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var at) ? at : -1;
            packets.Add(new StoredPacket(kind.SequenceEqual("audio"), index, time, Seconds(line[fields[3]]) ?? TimeSpan.Zero, place));
        }

        return packets;

        static TimeSpan? Seconds(ReadOnlySpan<char> text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && Math.Abs(seconds) < TimeSpan.MaxValue.TotalSeconds / 2
                ? TimeSpan.FromSeconds(seconds)
                : null;
    }

    /// <summary>
    /// The decoding times of the packets of every sound track, in order (T-447): a track that ends early leaves another to run
    /// on through a still picture.
    /// </summary>
    private async Task<List<TimeSpan>> SoundDecodingTimesAsync(string path, CancellationToken ct) =>
        Merged((await SoundAsync(path, ct).ConfigureAwait(false)).Tracks);

    /// <summary>The file's length by the probe held for it; zero where none is.</summary>
    private TimeSpan Duration(string path) =>
        TryBuildCacheKey(path, out var key) && _probeCache.TryGetValue(key, out var probed) ? probed.Info.Duration : TimeSpan.Zero;

    /// <summary>False only where the file's probe is held and found no sound: there is then nothing to read.</summary>
    private bool HasSound(string path) =>
        !TryBuildCacheKey(path, out var key) || !_probeCache.TryGetValue(key, out var probed) || probed.Info.AudioStreams.Count > 0;

    /// <summary>The tracks' times as one, in order.</summary>
    private static List<TimeSpan> Merged(IReadOnlyList<List<TimeSpan>> tracks)
    {
        var sound = tracks.SelectMany(t => t).ToList();
        sound.Sort();
        return sound;
    }

    /// <summary>
    /// The decoding times of each sound track's packets, in the order stored, but for a single damaged one (T-449). ffmpeg
    /// follows each stream's clock on its own, and in the order stored: sorted, the two stretches of a restarted clock would
    /// read as a pause that no track has.
    /// </summary>
    private async Task<SoundTimes> SoundAsync(string path, CancellationToken ct)
    {
        var hasKey = TryBuildCacheKey(path, out var key);
        if (hasKey && _soundCache.TryGetValue(key, out var known))
        {
            return known;
        }

        var args = FfmpegArgs.ForFfprobe()
            .Raw("-select_streams", "a", "-show_entries", "packet=stream_index,dts_time", "-print_format", "json")
            .Input(path);
        var root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        var tracks = new SortedDictionary<int, List<TimeSpan>>();
        foreach (var p in root?.Packets ?? Enumerable.Empty<FfprobePacket>())
        {
            if (!TryParseSeconds(p.DtsTime, out var time))
            {
                continue;
            }

            var index = p.StreamIndex ?? 0;
            if (!tracks.TryGetValue(index, out var track))
            {
                tracks[index] = track = new List<TimeSpan>();
            }

            track.Add(time);
        }

        var damaged = new List<DecodingStep>();
        var sound = new SoundTimes(tracks.Values.Select(t => Undamaged(t, damaged, LongestDamagedSound)).ToList(), damaged);
        if (hasKey)
        {
            _soundCache.Set(key, sound);
        }

        return sound;
    }

    /// <summary>A sound packet lies a second or more inside <paramref name="step"/>, still a second or more short of its end.</summary>
    private static bool SoundInside(List<TimeSpan> sound, DecodingStep step)
    {
        var i = sound.BinarySearch(step.From + SoundMargin);
        i = i < 0 ? ~i : i;
        return i < sound.Count && sound[i] <= step.From + step.Length - SoundMargin;
    }

    /// <summary>
    /// T-447, T-448: the longest gap ffmpeg must allow for a split to keep picture and sound together over the picture's long
    /// <paramref name="steps"/> and the sound's own pauses; zero where its own limit does. One limit serves both: a gap at or
    /// under it is kept as the file has it, and one over it is mended, each on its own. So a step is either kept, picture and
    /// sound (a picture that stands still, and one with too little sound inside to tell it from a jump), or mended as a jump:
    /// no track with sound inside it. ffmpeg follows each stream's clock, so every gap of every track counts (T-449): one with
    /// no mended step in it is kept whole, and one with jumps in it either mends with them, differing from their sum by at or
    /// under the limit (a sound that comes back after its picture, or a stretch with no sound between two jumps), or raises it.
    /// </summary>
    private static TimeSpan LongestAllowed(IReadOnlyList<List<TimeSpan>> tracks, IReadOnlyList<DecodingStep> steps)
    {
        var allowed = TimeSpan.Zero;
        var sound = Merged(tracks);
        var jumps = new List<DecodingStep>();
        foreach (var step in steps)
        {
            if (SoundJumps(sound, step))
            {
                jumps.Add(step);
            }
            else if (SoundInside(sound, step) || SoundAround(sound, step))
            {
                // Kept: the picture's step, and a sound gap across it that is longer still.
                var across = LongestGapAcross(sound, step);
                Allow(across > step.Length ? across : step.Length);
            }
        }

        var gaps = tracks.SelectMany(Gaps).ToList();

        // A longer limit can take in a jump that the shorter one mended, so this goes round until it stands.
        bool raised;
        do
        {
            raised = false;
            var limit = allowed > ShortStep ? allowed + TimeSpan.FromSeconds(1) : ShortStep; // what a split then passes
            foreach (var gap in gaps)
            {
                var inside = jumps.Where(jump => MostlyIn(jump, gap)).Select(jump => jump.Length).ToList();
                if (inside.Count == 0)
                {
                    raised |= Allow(gap.Length); // a pause of this track alone: mended, what follows would move
                    continue;
                }

                var mended = TimeSpan.FromTicks(inside.Where(s => s > limit).Sum(s => s.Ticks));
                var together = gap.Length <= limit
                    ? inside.All(s => s <= limit)
                    : (gap.Length - mended).Duration() <= limit - TimeSpan.FromSeconds(0.5);
                if (together)
                {
                    continue;
                }

                raised |= Allow(NeededFor(inside, gap.Length));
            }
        }
        while (raised);

        return allowed;

        // Mend as many of the picture's steps as one limit can, the longest ones, keeping the shorter: the limit then covers what
        // is kept and what the sound's gap differs from the mended steps by. Where no limit does, keep everything.
        TimeSpan NeededFor(List<TimeSpan> inside, TimeSpan gap)
        {
            var ordered = inside.OrderBy(s => s).ToList();
            for (var keep = 0; keep < ordered.Count; keep++)
            {
                var apart = (gap - TimeSpan.FromTicks(ordered.Skip(keep).Sum(s => s.Ticks))).Duration();
                var needed = keep > 0 && ordered[keep - 1] > apart ? ordered[keep - 1] : apart;
                var shortest = ordered[keep] < gap ? ordered[keep] : gap;
                if (needed > allowed && needed + SoundMargin < shortest)
                {
                    return needed;
                }
            }

            return ordered[^1] > gap ? ordered[^1] : gap;
        }

        bool Allow(TimeSpan gap)
        {
            if (gap <= allowed || gap > LongestStill)
            {
                return false;
            }

            allowed = gap;
            return true;
        }
    }

    /// <summary>The steps ahead over <see cref="ShortStep"/> from one packet of a track to the next one stored (T-449).</summary>
    private static IEnumerable<DecodingStep> Gaps(List<TimeSpan> track)
    {
        for (var i = 1; i < track.Count; i++)
        {
            if (track[i] - track[i - 1] > ShortStep)
            {
                yield return new DecodingStep(track[i - 1], track[i] - track[i - 1]);
            }
        }
    }

    /// <summary>True when over half of <paramref name="step"/> lies in <paramref name="gap"/>: the gap is the track's own at that step.</summary>
    private static bool MostlyIn(DecodingStep step, DecodingStep gap)
    {
        var from = step.From > gap.From ? step.From : gap.From;
        var to = step.From + step.Length < gap.From + gap.Length ? step.From + step.Length : gap.From + gap.Length;
        return to - from + (to - from) > step.Length;
    }

    /// <summary>The sound has packets from before <paramref name="step"/> to after it: its gaps there are all it misses (T-448).</summary>
    private static bool SoundAround(List<TimeSpan> sound, DecodingStep step) =>
        sound.Count > 0 && sound[0] <= step.From + SoundMargin && sound[^1] >= step.From + step.Length - SoundMargin;

    /// <summary>The longest gap, from one sound packet to the next, that reaches into <paramref name="step"/> (T-448).</summary>
    private static TimeSpan LongestGapAcross(List<TimeSpan> sound, DecodingStep step)
    {
        var longest = TimeSpan.Zero;
        for (var next = 1; next < sound.Count && sound[next - 1] < step.From + step.Length; next++)
        {
            if (sound[next] > step.From && sound[next] - sound[next - 1] > longest)
            {
                longest = sound[next] - sound[next - 1];
            }
        }

        return longest;
    }

    /// <summary>
    /// True where the sound has a gap, from one of its packets to the next, that ffmpeg mends with the picture's
    /// <paramref name="step"/> (T-447): over its clock limit (<see cref="JumpedSound"/>), with no more of the step left with
    /// sound than that limit (<see cref="SoundLeft"/>). Measured: a step mended otherwise puts picture and sound out of step.
    /// The sound of a still picture runs on, and a track that ends before the step, or starts after it, leaves no such gap;
    /// one that runs on a little past the picture, or ahead of it, as a recording's tracks can, still leaves one.
    /// </summary>
    private static bool SoundJumps(List<TimeSpan> sound, DecodingStep step)
    {
        var end = step.From + step.Length;
        var i = sound.BinarySearch(step.From);
        i = i < 0 ? ~i : i;
        for (var next = Math.Max(i, 1); next < sound.Count && sound[next - 1] < end; next++)
        {
            var from = sound[next - 1] > step.From ? sound[next - 1] : step.From;
            var to = sound[next] < end ? sound[next] : end;
            if (to - from >= JumpedSound && step.Length - (to - from) <= SoundLeft)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<KeyframeSeekPoint>?> GetKeyframeSeekPointsAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            // From the scan's own result, not a second lookup: another file's scan may have evicted this one meanwhile.
            var points = (await ScanAsync(path, ct).ConfigureAwait(false)).SeekPoints;
            return points.Count > 0 ? points : null;
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// The keyframe packets that give both times, in presentation order (T-311). One missing either gives no point: a seek
    /// then starts from the keyframe before it.
    /// </summary>
    private static IReadOnlyList<KeyframeSeekPoint> SeekPoints(FfprobePacketsRoot? root)
    {
        var points = new SortedDictionary<TimeSpan, TimeSpan>();
        foreach (var p in root?.Packets ?? Enumerable.Empty<FfprobePacket>())
        {
            if (IsKeyframeFlag(p.Flags) && TryParseSeconds(p.PtsTime, out var shown) && TryParseSeconds(p.DtsTime, out var decoded))
            {
                points.TryAdd(shown, decoded);
            }
        }

        return points.Select(p => new KeyframeSeekPoint(p.Key, p.Value)).ToList().AsReadOnly();
    }

    /// <summary>A shorter step than this is within what ffmpeg takes for a running clock (T-376).</summary>
    private static readonly TimeSpan ShortStep = TimeSpan.FromSeconds(10);

    /// <summary>A longer step than this is a broken clock, not a still picture (T-376).</summary>
    private static readonly TimeSpan LongestStill = TimeSpan.FromHours(1);

    /// <summary>How far inside a step the sound is looked for: sound is stored a little apart from the picture of its time.</summary>
    private static readonly TimeSpan SoundMargin = TimeSpan.FromSeconds(1);

    /// <summary>The shortest gap in the sound that is a clock jumping (T-447): over ffmpeg's clock limit, with a little to spare.</summary>
    private static readonly TimeSpan JumpedSound = ShortStep + TimeSpan.FromSeconds(0.5);

    /// <summary>The most of a jumped step that may still hold sound (T-447): under that limit, with a little to spare.</summary>
    private static readonly TimeSpan SoundLeft = ShortStep - TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// The pictures' decoding times, in the order stored, but for a single damaged one (T-448): where the next goes on from the
    /// one before at the clock's own pace (no more than twice the step before), a time between them in the file that is not
    /// between them on the clock is no clock's.
    /// </summary>
    private static List<TimeSpan> DecodingTimes(FfprobePacketsRoot? root, List<DecodingStep> damaged)
    {
        var times = new List<TimeSpan>();
        foreach (var p in root?.Packets ?? Enumerable.Empty<FfprobePacket>())
        {
            if (TryParseSeconds(p.DtsTime, out var decoded))
            {
                times.Add(decoded);
            }
        }

        return Undamaged(times, damaged);
    }

    /// <summary>
    /// <paramref name="times"/> without each damaged one: a run of at most <paramref name="longestRun"/> times after which the
    /// clock goes on at the pace from before, none of them between the times around the run. Each run left out goes to
    /// <paramref name="damaged"/> (T-449), as the time before it and how far its first is from where that pace puts it.
    /// </summary>
    private static List<TimeSpan> Undamaged(List<TimeSpan> times, List<DecodingStep>? damaged, int longestRun = 1)
    {
        var kept = new List<TimeSpan>(times.Count);
        var found = new List<(int At, DecodingStep Step)>(); // each damaged one, and where in the kept times it was
        for (var i = 0; i < times.Count; i++)
        {
            if (kept.Count > 1 && GoesOnAt(i) is { } next)
            {
                found.Add((kept.Count - 1, new DecodingStep(kept[^1], times[i] - (kept[^1] + (kept[^1] - kept[^2])))));
                i = next - 1;
                continue;
            }

            kept.Add(times[i]);
        }

        if (damaged is not null && found.Count > 0)
        {
            var stretches = StretchesOf(kept);
            damaged.AddRange(found.Select(f => f.Step with { Stretch = stretches[f.At] }));
        }

        return kept;

        // Where the clock goes on as before, when the times from i to there are damaged ones; null when they are not.
        int? GoesOnAt(int i)
        {
            var last = kept[^1];
            var pace = last - kept[^2];
            var (lowest, highest) = (TimeSpan.MaxValue, TimeSpan.MinValue); // of the run's times that are not behind the clock
            for (var next = i + 1; next <= i + longestRun && next < times.Count; next++)
            {
                if (times[next - 1] >= last - ClockBack)
                {
                    lowest = times[next - 1] < lowest ? times[next - 1] : lowest;
                    highest = times[next - 1] > highest ? times[next - 1] : highest;
                }

                if (times[next] > last && times[next] - last <= pace * (next - i + 1) + TimeSpan.FromMilliseconds(10)
                    && (highest == TimeSpan.MinValue || lowest > times[next] + ClockBack))
                {
                    return next;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// The stretch each time is stored in (T-449): how often the clock has started again before it, counted as
    /// <see cref="Clock"/> counts it.
    /// </summary>
    private static int[] StretchesOf(IReadOnlyList<TimeSpan> times)
    {
        var stretches = new int[times.Count];
        TimeSpan? last = null;
        var off = -1; // the first time that did not run on, while the one before this did not
        var count = 0;
        for (var i = 0; i < times.Count; i++)
        {
            if (last is { } previous && (previous - times[i] > ClockBack || times[i] - previous > LongestStill))
            {
                if (off < 0)
                {
                    off = i;
                    stretches[i] = count;
                    continue;
                }

                stretches[off] = ++count;
            }

            off = -1;
            last = times[i];
            stretches[i] = count;
        }

        return stretches;
    }

    /// <summary>
    /// The steps forward from one picture packet's decoding time to the next one's that are over <see cref="ShortStep"/> (T-376), those
    /// over <see cref="LongestStill"/> left out: a clock that goes back reads as a step of about 26 hours, the 33-bit clock wrapped round.
    /// </summary>
    private static IReadOnlyList<DecodingStep> LongSteps(IReadOnlyList<TimeSpan> times)
    {
        var stretches = StretchesOf(times);
        var steps = new List<DecodingStep>();
        for (var i = 1; i < times.Count; i++)
        {
            var step = times[i] - times[i - 1];
            if (step > ShortStep && step <= LongestStill)
            {
                steps.Add(new DecodingStep(times[i - 1], step, stretches[i - 1]));
            }
        }

        return steps;
    }

    /// <summary>A decoding time that goes back by more than this is a clock that started again: a running one never goes back (T-445).</summary>
    private static readonly TimeSpan ClockBack = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// T-445, T-447: every place the picture's decoding time stops running on, and whether any picture has no presentation time.
    /// libavformat takes a clock that goes back far below the file's start for the 33-bit one wrapped round, so such a restart
    /// reads as a step of about 26 hours forward: one over <see cref="LongestStill"/> counts too. The next time must go on from
    /// the new one: a single damaged time, after which the old clock runs on, is no break.
    /// </summary>
    private static ScanClock Clock(FfprobePacketsRoot? root, IReadOnlyList<TimeSpan> times, IReadOnlyList<DecodingStep> damaged)
    {
        var untimed = (root?.Packets ?? Enumerable.Empty<FfprobePacket>()).Any(p => !TryParseSeconds(p.PtsTime, out _));
        TimeSpan? last = null;
        var breaks = new List<DecodingStep>();
        TimeSpan? off = null; // the first time that did not run on from the last that did, while the one before this did not
        foreach (var decoded in times)
        {
            if (last is { } previous && (previous - decoded > ClockBack || decoded - previous > LongestStill))
            {
                if (off is not { } moved)
                {
                    off = decoded;
                    continue;
                }

                breaks.Add(new DecodingStep(previous, moved - previous));
            }

            off = null;
            last = decoded;
        }

        return new ScanClock(times.Count > 0 ? times[0] : TimeSpan.Zero, breaks, untimed, damaged);
    }

    /// <inheritdoc />
    public async Task<ClipClock?> GetClipClockAsync(string path, CancellationToken ct = default)
    {
        if ((await ScanAsync(path, ct).ConfigureAwait(false)).Clock is not { } clock)
        {
            return null;
        }

        var breaks = await BreaksAsync(path, clock, ct).ConfigureAwait(false);
        var back = breaks.Where(b => b.Length < TimeSpan.Zero).Select(b => b.Length.Duration()).ToList();
        return new ClipClock(
            breaks.Count > 0 ? breaks[0].From - clock.First : null,
            clock.UntimedPictures,
            back.Count > 0 ? back.Min() : null);
    }

    /// <summary>
    /// The places a scan's clock breaks (T-445), but for a step ahead the sound runs through: that is a picture that stands
    /// still for over an hour (T-447).
    /// </summary>
    private async Task<IReadOnlyList<DecodingStep>> BreaksAsync(string path, ScanClock clock, CancellationToken ct)
    {
        var breaks = clock.Breaks;
        if (!breaks.Any(b => b.Length > TimeSpan.Zero))
        {
            return breaks;
        }

        var sound = new List<TimeSpan>();
        try
        {
            sound = await SoundDecodingTimesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException or IOException)
        {
            // Nothing tells: the step stays a break.
        }

        return breaks.Where(b => b.Length < TimeSpan.Zero || !SoundInside(sound, b) || SoundJumps(sound, b)).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClockStep>> GetClockStepsAsync(string path, TimeSpan limit, CancellationToken ct = default)
    {
        try
        {
            var scan = await ScanAsync(path, ct).ConfigureAwait(false);
            var breaks = scan.Clock is { } clock ? await BreaksAsync(path, clock, ct).ConfigureAwait(false) : Array.Empty<DecodingStep>();
            bool Short(DecodingStep b) => b.Length < TimeSpan.Zero && -b.Length <= limit;
            var overlap = breaks.Any(Short) && await PictureStandsAsync(path, limit, ct).ConfigureAwait(false);
            var steps = breaks
                .Select(b => new ClockStep(b.From, b.Length, overlap && Short(b) ? ClockStepKind.RestartMovedTwice : ClockStepKind.Restart))
                .ToList();

            var ahead = scan.LongSteps ?? Array.Empty<DecodingStep>();
            int? Stored(DecodingStep s) => breaks.Count > 0 ? s.Stretch : null; // T-449: told only where the clock starts again
            steps.AddRange(ahead.Where(s => s.Length > limit).Select(s => new ClockStep(s.From, s.Length, ClockStepKind.Jump, Stored(s))));
            if (ahead.Any(s => s.Length <= limit))
            {
                var sound = await SoundDecodingTimesAsync(path, ct).ConfigureAwait(false);
                foreach (var s in ahead.Where(s => s.Length <= limit))
                {
                    if (SoundJumps(sound, s))
                    {
                        steps.Add(new ClockStep(s.From, s.Length, ClockStepKind.KeptJump, Stored(s)));
                    }
                    else if (!SoundInside(sound, s) && !SoundAround(sound, s) && !IsUsual(s, ahead, Duration(path)))
                    {
                        // T-451: nothing tells a still picture from a jumped clock here, so it is told.
                        steps.Add(new ClockStep(s.From, s.Length, ClockStepKind.UntoldStep, Stored(s)));
                    }
                }
            }

            // T-449: a damaged time further out than the limit is mended there and back, and moves nothing after it.
            steps.AddRange((scan.Clock?.Damaged ?? Array.Empty<DecodingStep>())
                .Where(d => d.Length.Duration() <= limit)
                .Select(d => new ClockStep(d.From, d.Length, ClockStepKind.Damaged, Stored(d))));
            if (HasSound(path))
            {
                try
                {
                    var sound = await SoundAsync(path, ct).ConfigureAwait(false);
                    steps.AddRange(sound.Damaged
                        .Where(d => d.Length.Duration() <= limit)
                        .Select(d => new ClockStep(d.From, d.Length, ClockStepKind.DamagedSound, Stored(d))));
                    if (MayMoveSound(scan.Clock, sound.Tracks) || ahead.Any(s => s.Length > limit))
                    {
                        var packets = await StoredPacketsAsync(path, ct).ConfigureAwait(false);
                        steps.AddRange(LaidSound(packets, limit, breaks.Count > 0));
                        steps.AddRange(MovedSound(packets, limit, breaks.Count > 0));
                        steps.AddRange(StoppedSound(packets, limit, ahead, breaks.Count > 0));
                    }
                    else
                    {
                        // One clock through the file: only a step over the limit can hand a part later sound.
                        steps.AddRange(sound.Tracks
                            .SelectMany(t => t.Zip(t.Skip(1), (from, next) => new DecodingStep(from, next - from)))
                            .Where(s => s.Length > limit && !ahead.Any(p => (p.From - s.From).Duration() <= SoundEndsShort))
                            .Select(s => new ClockStep(s.From, s.Length, ClockStepKind.SoundPauses)));
                    }
                }
                catch (Exception ex) when (ex is FfprobeException or JsonException or IOException)
                {
                    // No damaged or moved sound can be told: every other step is kept all the same.
                }
            }

            return steps;
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException or IOException)
        {
            return Array.Empty<ClockStep>();
        }
    }

    /// <summary>
    /// T-451: each place from which ffmpeg, mending the clock at <paramref name="limit"/>, moves a sound track against its
    /// picture. Two tracks moved alike from one place are one.
    /// </summary>
    private static IEnumerable<ClockStep> MovedSound(IReadOnlyList<StoredPacket> packets, TimeSpan limit, bool restarted)
    {
        var offsets = ClockMending.Follow(packets, limit - LimitEdge).Offsets;
        return ClockMending.Shifts(packets, offsets, PictureStretches(packets), limit)
            .DistinctBy(s => (s.Stretch, Math.Round(s.From.TotalSeconds), Math.Round(s.By.TotalSeconds)))
            .Select(s => new ClockStep(s.From, s.By, ClockStepKind.SoundMoved, restarted ? s.Stretch : null, s.Since));
    }

    /// <summary>
    /// T-451: each place from which ffmpeg lays sound from past a restart or a jump among the pictures before it
    /// (<see cref="ClockMending.Laid"/>). Its length is how much of it.
    /// </summary>
    private static IEnumerable<ClockStep> LaidSound(IReadOnlyList<StoredPacket> packets, TimeSpan limit, bool restarted)
    {
        var offsets = ClockMending.Follow(packets, limit).Offsets;
        return ClockMending.Laid(packets, offsets, PictureStretches(packets), limit)
            .DistinctBy(s => (s.Stretch, Math.Round(s.From.TotalSeconds)))
            .Select(s => new ClockStep(s.From, s.Length, ClockStepKind.SoundTaken, restarted ? s.Stretch : null, s.Before));
    }

    /// <summary>
    /// T-451: each place a sound track stops before its picture does, where what it holds next is a later stretch's or goes
    /// back (a stop), or is over <paramref name="limit"/> ahead (a pause). One that stops with the picture, at its stretch's end
    /// or at one of its <paramref name="longSteps"/>, is none.
    /// </summary>
    private static IEnumerable<ClockStep> StoppedSound(
        IReadOnlyList<StoredPacket> packets, TimeSpan limit, IReadOnlyList<DecodingStep> longSteps, bool restarted)
    {
        var pictures = PictureStretches(packets);
        var stretches = ClockMending.Stretches(packets, pictures);
        var video = ClockMending.FirstPictureTrack(packets);
        var ends = new Dictionary<int, TimeSpan>(); // where each stretch's picture ends
        var places = ClockMending.Places(packets);
        var pictured = Enumerable.Range(0, packets.Count).Where(i => !packets[i].Sound && packets[i].Track == video)
            .OrderBy(i => places[i]).ToList(); // the pictures by their place
        var stored = pictured.Select(i => places[i]).ToArray();
        var tracks = new SortedDictionary<int, List<(TimeSpan Time, int Stretch, TimeSpan Seen)>>();
        for (var i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            if (packet.Sound)
            {
                if (!tracks.TryGetValue(packet.Track, out var track))
                {
                    tracks[packet.Track] = track = new List<(TimeSpan, int, TimeSpan)>();
                }

                // The last picture stored before it: ffmpeg's .ts writer stores a track's last packet at the recording's end.
                var at = Array.BinarySearch(stored, places[i]);
                at = at < 0 ? ~at - 1 : at;
                track.Add((packet.Time, stretches[i], at < 0 ? TimeSpan.MinValue : packets[pictured[at]].Time));
            }
            else if (packet.Track == video && (!ends.TryGetValue(stretches[i], out var end) || packet.Time > end))
            {
                ends[stretches[i]] = packet.Time;
            }
        }

        var stops = new List<ClockStep>();
        foreach (var track in tracks.Values)
        {
            // A damaged time is no stop, as it is no gap.
            var times = Undamaged(track.Select(p => p.Time).ToList(), null, LongestDamagedSound);
            var kept = new List<(TimeSpan Time, int Stretch, TimeSpan Seen)>(times.Count);
            foreach (var packet in track)
            {
                if (kept.Count < times.Count && packet.Time == times[kept.Count])
                {
                    kept.Add(packet);
                }
            }

            foreach (var ((from, stretch, seen), (next, later, _)) in kept.Zip(kept.Skip(1)))
            {
                var runsOn = next - from >= -ClockBack && next - from <= SoundEndsShort;
                var stopped = later > stretch || from - next > ClockBack;
                if (!runsOn && (stopped || next - from > limit)
                    && ends.TryGetValue(stretch, out var end) && end - from > SoundEndsShort
                    && !longSteps.Any(s => s.Stretch == stretch && (s.From - from).Duration() <= SoundEndsShort))
                {
                    var kind = stopped ? ClockStepKind.SoundStops : ClockStepKind.SoundPauses;
                    stops.Add(new ClockStep(from, next - from, kind, restarted ? stretch : null, seen));
                }
            }
        }

        return stops;
    }

    /// <summary>Sound that stops no more than this before its picture stops with it.</summary>
    private static readonly TimeSpan SoundEndsShort = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// T-451: a long step that is the file's own pace, as a time-lapse has them: up to a minute, with four or more others
    /// within a tenth of its length, and the like of it the greater part of the file's length.
    /// </summary>
    private static bool IsUsual(DecodingStep step, IReadOnlyList<DecodingStep> steps, TimeSpan length)
    {
        var alike = steps.Where(s => (s.Length - step.Length).Duration() <= step.Length / 10).ToList();
        return step.Length <= TimeSpan.FromMinutes(1) && alike.Count >= 5
            && TimeSpan.FromTicks(alike.Sum(s => s.Length.Ticks)) * 2 >= length;
    }

    /// <summary>
    /// T-448: true where ffmpeg, mending the clock at <paramref name="limit"/>, leaves a picture standing longer than the file
    /// does. Its rule (<see cref="ClockMending"/>) is followed over every picture and sound packet in the order stored, which
    /// the file is read once more for. A packet of an earlier stretch stored after one of a later is mended wrongly, and the
    /// step back is then taken twice (measured).
    /// </summary>
    private async Task<bool> PictureStandsAsync(string path, TimeSpan limit, CancellationToken ct)
    {
        var packets = await StoredPacketsAsync(path, ct).ConfigureAwait(false);
        return ClockMending.Standing(packets, ClockMending.Follow(packets, limit).Offsets) > TimeSpan.Zero;
    }

    /// <summary>
    /// The first presentation time in the file from its first keyframe packet on (T-340): what ffmpeg's segment muxer counts from. A stream
    /// copy drops the packets before that keyframe, and the muxer takes the first time it is given, the next packet's when the keyframe
    /// has none (a damaged program stream).
    /// </summary>
    private static TimeSpan? CopyStart(FfprobePacketsRoot? root)
    {
        foreach (var p in (root?.Packets ?? Enumerable.Empty<FfprobePacket>()).SkipWhile(p => !IsKeyframeFlag(p.Flags)))
        {
            if (TryParseSeconds(p.PtsTime, out var t))
            {
                return t;
            }
        }

        return null;
    }

    /// <summary>
    /// The args of the packet query: the first video stream's packets with the time and flags the keyframe scan keeps. The whole-file
    /// scan asks for CSV, which is read a line at a time, and adds <c>-nofind_stream_info</c> only where the file's bytes say
    /// MP4/MOV (T-212, <see cref="StreamInfoSkip.StartsWithFtyp"/>). Every read of a <paramref name="readInterval"/> asks for JSON;
    /// the sample-table check (T-194) also skips the stream probing, because a window of one GOP needs none of it.
    /// <paramref name="findStreamInfo"/> keeps the probing on either.
    /// </summary>
    private static FfmpegArgs PacketScanArgs(string path, string? readInterval = null, bool findStreamInfo = false)
    {
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-select_streams", PictureStream,
                "-show_packets",
                "-show_entries", "packet=pts_time,dts_time,flags",
                "-print_format", readInterval is null ? "csv" : "json");
        if (readInterval is not null)
        {
            args.Raw("-read_intervals", readInterval);
        }

        if (!findStreamInfo && (readInterval is not null || StreamInfoSkip.StartsWithFtyp(path)))
        {
            args.Raw(StreamInfoSkip.Flag);
        }

        return args.WithPresentationTimes(path).Input(path);
    }

    /// <summary>
    /// The sorted, distinct times of the packets flagged as keyframes: <c>pts_time</c>, <c>dts_time</c> when a packet has no pts.
    /// </summary>
    private static SortedSet<TimeSpan> KeyframeTimes(FfprobePacketsRoot? root)
    {
        var times = new SortedSet<TimeSpan>();
        if (root?.Packets is not null)
        {
            foreach (var p in root.Packets)
            {
                if (!IsKeyframeFlag(p.Flags))
                {
                    continue;
                }

                var raw = p.PtsTime ?? p.DtsTime;
                if (TryParseSeconds(raw, out var t))
                {
                    times.Add(t);
                }
            }
        }

        return times;
    }

    // ---- The container's index (T-194, T-369) ---------------------------------------------------------------------------

    /// <summary>How far past a keyframe the anchor windows reach: a window must hold the packet of the keyframe itself.</summary>
    private static readonly TimeSpan AnchorMargin = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// The end of the tail window, in seconds: far past any file. An interval with a start and no end (<c>9.001%</c>) is not
    /// deterministic in ffprobe (the bundled n7.1.5 listed no packet at all in 14-23 of 100 runs on one unchanged file, and in
    /// none of 100 with an end; its debug log was the same in both cases, as if the unset end were read as garbage), so the
    /// window states its end and still reads to the end of the file.
    /// </summary>
    private const string TailWindowEnd = "1000000000";

    private static Stream OpenForKeyframeIndex(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);

    /// <summary>
    /// The keyframes of a file from its own index (an MP4/MOV sample table, a Matroska file's Cues), or why not (T-367) when the
    /// reader declines the file or ffprobe disagrees with the index at either end. Inside the one shared scan of the file, so there is
    /// still one scan per file per key (T-093): the reader runs here, then two short ffprobe packet windows — one from the start of
    /// the file to just past the second keyframe, one from just past the last keyframe to the end (for AV1 from just past the one
    /// before it, so the last is read in sequence, T-368) — and the list is used only when both windows list exactly the keyframes
    /// the index puts there (<see cref="AnchorAgrees"/>). They cost about a GOP each, AV1's tail two: bounded by the GOP, not by
    /// the file.
    /// A failing window (a non-zero exit, output that is not JSON) is a disagreement; a cancellation or a missing ffprobe is
    /// not, and escapes as it does from the packet scan.
    /// </summary>
    private async Task<(SampleTableKeyframes? Read, string? WhyNot)> TryKeyframesFromIndexAsync(string path, CancellationToken ct)
    {
        // On the thread pool: the shared scan's continuation after `Task.Yield` returns to the caller's context, which is the
        // UI thread for Split and Bulk Cut, and the reader is blocking file I/O (a network share, a cold disk).
        var (read, declined) = await Task.Run(() => KeyframeIndexReader(() => OpenKeyframeSource(path), ct), ct).ConfigureAwait(false);
        if (read is null || read.Keyframes.Count < 2)
        {
            return (null, declined ?? "fewer than two keyframes");
        }

        var index = read.Keyframes;
        var headEnd = index[1] + AnchorMargin;
        var tailStart = index[^1] + AnchorMargin;
        if (tailStart <= TimeSpan.Zero)
        {
            return (null, "the last keyframe is not after zero"); // -read_intervals cannot start before zero
        }

        // T-368: a seek onto an AV1 frame can leave the table's own flag on it, so the window starts one keyframe earlier and
        // reads the last one in sequence. With two keyframes the head window reads both in sequence already.
        if (read.JudgeLastInSequence && index.Count > 2)
        {
            tailStart = index[^2] + AnchorMargin;
        }

        // Both windows run at once: each is mostly the start of an ffprobe process.
        var head = ReadPacketWindowAsync(path, "%" + FormatInterval(headEnd), ct);
        var tail = ReadPacketWindowAsync(path, FormatInterval(tailStart) + "%" + TailWindowEnd, ct);
        try
        {
            await Task.WhenAll(head, tail).ConfigureAwait(false);
        }
        catch
        {
            // Each task is looked at on its own below, so that a failure of one window does not hide the other's.
        }

        var headWindow = await SettleAsync(head).ConfigureAwait(false);
        var tailWindow = await SettleAsync(tail).ConfigureAwait(false);
        return headWindow is not null && tailWindow is not null && AnchorAgrees(index, headWindow, tailWindow)
            ? (read, null)
            : (null, "the end windows disagree");
    }

    private static string FormatInterval(TimeSpan time) =>
        time.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>What an anchor window listed: the time of its first packet, and the keyframes among its packets.</summary>
    internal sealed record PacketWindow(TimeSpan? FirstTime, IReadOnlyList<TimeSpan> Keyframes);

    private async Task<PacketWindow> ReadPacketWindowAsync(string path, string interval, CancellationToken ct)
    {
        var json = await _ffprobe.RunJsonAsync(PacketScanArgs(path, interval), ct).ConfigureAwait(false);
        var root = JsonDeserialize<FfprobePacketsRoot>(json);
        TimeSpan? first = null;
        if (root?.Packets is { Count: > 0 } packets && TryParseSeconds(packets[0].PtsTime ?? packets[0].DtsTime, out var firstTime))
        {
            first = firstTime;
        }

        return new PacketWindow(first, KeyframeTimes(root).ToList().AsReadOnly());
    }

    private static async Task<PacketWindow?> SettleAsync(Task<PacketWindow> window)
    {
        try
        {
            return await window.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when ffprobe's two windows list exactly the keyframes the sample table puts there, TimeSpan for TimeSpan (T-194).
    /// <list type="bullet">
    /// <item>The HEAD window starts at the beginning of the file and ends just past the second keyframe: it must list every
    /// keyframe of the table before that end, and no other. There is no lower bound, so a keyframe the table has and ffprobe
    /// does not list (one before an edit list's start, say) is a disagreement.</item>
    /// <item>The TAIL window starts just past the last keyframe (AV1 with three or more: the one before it): ffprobe seeks back
    /// to the keyframe at or before the start and
    /// lists every packet from there, so it must list every keyframe of the table from its FIRST packet on, and no other. A last
    /// "keyframe" that is not one makes the seek land on the one before it, and the table then has an entry the window lacks.</item>
    /// <item>Each window must list at least one keyframe.</item>
    /// </list>
    /// What the windows cannot see is an error in the middle of the table that leaves both ends right.
    /// </summary>
    internal static bool AnchorAgrees(IReadOnlyList<TimeSpan> index, PacketWindow head, PacketWindow tail)
    {
        if (index.Count < 2 || head.Keyframes.Count == 0 || tail.Keyframes.Count == 0 || tail.FirstTime is not { } tailFirst)
        {
            return false;
        }

        var headEnd = index[1] + AnchorMargin;
        return head.Keyframes.SequenceEqual(index.Where(k => k < headEnd))
               && tail.Keyframes.SequenceEqual(index.Where(k => k >= tailFirst));
    }

    /// <summary>
    /// Fallback path: decode-level keyframe scan via <c>-skip_frame nokey</c> (the pre-T-031
    /// behaviour). Slower on high-resolution clips but always correct; used when the packet query
    /// fails or returns no keyframes.
    /// </summary>
    private async Task<IReadOnlyList<TimeSpan>> ScanKeyframesFromFramesAsync(string path, CancellationToken ct)
    {
        // Read only keyframes of the first video stream: -skip_frame nokey drops non-keyframes.
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-select_streams", PictureStream,
                "-skip_frame", "nokey",
                "-show_entries", "frame=pts_time,best_effort_timestamp_time,key_frame,media_type",
                "-print_format", "json")
            .Input(path);

        var json = await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false);
        var root = JsonDeserialize<FfprobeFramesRoot>(json);

        var times = new SortedSet<TimeSpan>();
        if (root?.Frames is not null)
        {
            foreach (var f in root.Frames)
            {
                // With -skip_frame nokey every returned frame is a keyframe, but be defensive.
                if (f.KeyFrame is 0)
                {
                    continue;
                }

                var raw = f.PtsTime ?? f.PktPtsTime ?? f.BestEffortTimestampTime;
                if (TryParseSeconds(raw, out var t))
                {
                    times.Add(t);
                }
            }
        }

        return times.ToList().AsReadOnly();
    }

    /// <summary>
    /// How far past the end of a requested interval the frame reads go: for a frame at or after the request
    /// (<see cref="FirstVideoFrameAtOrAfterAsync"/>), and past the end of a window (<see cref="GetVideoFrameTimesAsync"/>), where it
    /// is what puts the packets of an OPEN GOP in the read - the key frame that ends the window is decoded BEFORE the leading
    /// B-frames that are displayed before it, so a read that stops at the key frame misses frames the window holds.
    /// </summary>
    private static readonly TimeSpan FrameSearchWindow = TimeSpan.FromSeconds(2);

    /// <summary>A frame this close before the requested time counts as at it (a timestamp is printed to six decimals).</summary>
    internal static readonly TimeSpan FrameTimeTolerance = TimeSpan.FromMilliseconds(1);

    /// <inheritdoc />
    public async Task<TimeSpan?> FirstVideoFrameAtOrAfterAsync(string path, TimeSpan time, CancellationToken ct = default)
    {
        var times = await ReadFrameTimesAsync(path, time, time + FrameSearchWindow, ct).ConfigureAwait(false);
        if (times is null)
        {
            return null;
        }

        TimeSpan? first = null;
        foreach (var t in times)
        {
            if (t >= time - FrameTimeTolerance && (first is null || t < first))
            {
                first = t;
            }
        }

        return first;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TimeSpan>?> GetVideoFrameTimesAsync(
        string path, TimeSpan from, TimeSpan to, CancellationToken ct = default)
    {
        // The read runs FrameSearchWindow past `to`: the frames BEFORE `to` can sit after it in decode order (see above).
        var times = await ReadFrameTimesAsync(path, from, to + FrameSearchWindow, ct).ConfigureAwait(false);
        if (times is null)
        {
            return null;
        }

        var inWindow = times.Where(t => t >= from - FrameTimeTolerance && t < to - FrameTimeTolerance).ToList();
        inWindow.Sort();
        return inWindow.AsReadOnly();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TimeSpan>?> GetSoundPacketTimesAsync(
        string path, int streamIndex, TimeSpan from, TimeSpan to, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || from < TimeSpan.Zero || streamIndex < 0)
        {
            return null;
        }

        var interval = string.Create(CultureInfo.InvariantCulture, $"{from.TotalSeconds:0.######}%{to.TotalSeconds:0.######}");
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", streamIndex.ToString(CultureInfo.InvariantCulture),
                "-read_intervals", interval,
                "-show_entries", "packet=pts_time",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }

        var times = new List<TimeSpan>();
        foreach (var packet in root?.Packets ?? new List<FfprobePacket>())
        {
            if (!TryParseSeconds(packet.PtsTime, out var time))
            {
                return null;
            }

            if (time >= from - FrameTimeTolerance && time < to)
            {
                times.Add(time);
            }
        }

        times.Sort();
        return times.AsReadOnly();
    }

    /// <summary>
    /// Hidden sound no longer than this is an encoder's priming, not footage (T-348): AAC at 22.05 kHz primes 0.046 s. The priming of a
    /// lower rate is longer (0.128 s at 8 kHz), and keeping that hidden too is as right.
    /// </summary>
    internal static readonly TimeSpan HiddenPriming = TimeSpan.FromSeconds(0.05);

    /// <inheritdoc />
    public async Task<HiddenEdges?> GetHiddenEdgesAsync(string path, TimeSpan end, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        // The first packets of every sound track: what an edit list hides before the start is stored there, flagged D (discard).
        var sound = await ReadFlaggedPacketsAsync(path, "a", "%+#64", ct).ConfigureAwait(false);
        var lastSecond = end - TimeSpan.FromSeconds(1);
        var video = await ReadFlaggedPacketsAsync(
            path,
            PictureStream,
            string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, lastSecond.TotalSeconds):0.######}%{TailWindowEnd}"),
            ct).ConfigureAwait(false);
        // A video that ends well before the sound leaves nothing shown in that last second: read it whole.
        if (video is not null && !video.Any(p => !p.Hidden))
        {
            video = await ReadFlaggedPacketsAsync(path, PictureStream, null, ct).ConfigureAwait(false);
        }

        if (sound is null || video is null)
        {
            return null;
        }

        var shown = video.Where(p => !p.Hidden).Select(p => p.Time).DefaultIfEmpty(TimeSpan.MaxValue).Max();
        var tail = video.Where(p => p.Hidden && p.Time > shown).Select(p => p.Time).ToList();
        TimeSpan? from = tail.Count > 0 ? tail.Min() : null;
        if (video.Any(p => !p.Hidden && p.Decoded >= from))
        {
            from = null;
        }

        return new HiddenEdges(sound.Any(p => p.Hidden && p.Time < -HiddenPriming), from);
    }

    /// <summary>
    /// How far before a clip's stated end its last packets are read from (T-394): past the second a demuxer can let one track run
    /// behind another in the order it hands them out, so nothing read before this can be past the cut.
    /// </summary>
    private static readonly TimeSpan ClipEndReach = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How far before the first left-out picture's decoding time a clip is cut (T-394): more than the rounding of a printed time,
    /// far less than the step between two pictures.
    /// </summary>
    private static readonly TimeSpan ClipEndRounding = TimeSpan.FromTicks(50);

    /// <summary>How near a packet's decoding time the cut may not stand (T-394): the rounding of a printed time.</summary>
    private static readonly TimeSpan ClipEndTie = TimeSpan.FromTicks(20);

    /// <summary>
    /// One packet at the end of a file, as <see cref="ClipEndOf"/> reads it: <paramref name="Decoded"/> is its decoding time and
    /// <paramref name="Hidden"/> says the edit list does not show it.
    /// </summary>
    internal readonly record struct EndPacket(
        int Track, bool Sound, TimeSpan Time, TimeSpan Decoded, TimeSpan Duration, bool Hidden, long Position);

    /// <inheritdoc />
    public async Task<ClipEnd?> GetClipEndAsync(string path, int videoStreamIndex, TimeSpan end, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var from = end - ClipEndReach;
        // Asked to start at zero, ffprobe starts at the next keyframe, not the one at or before it: a clip that short is read whole.
        var packets = from <= TimeSpan.Zero
            ? await ReadEndPacketsAsync(path, null, ct).ConfigureAwait(false)
            : await ReadEndPacketsAsync(
                path,
                string.Create(CultureInfo.InvariantCulture, $"{from.TotalSeconds:0.######}%{TailWindowEnd}"),
                ct).ConfigureAwait(false);
        // A seek lands on the keyframe at or before the window; where there is none it lands past it, and what it skipped is not
        // known. A picture that ends well before the sound has none shown in the window. Either way the file is read whole.
        if (from > TimeSpan.Zero && packets is not null
            && (!packets.Any(p => p.Track == videoStreamIndex && !p.Hidden)
                || !packets.Any(p => p.Track == videoStreamIndex && p.Decoded <= from)))
        {
            packets = await ReadEndPacketsAsync(path, null, ct).ConfigureAwait(false);
        }

        return packets is null ? null : ClipEndOf(packets, videoStreamIndex);
    }

    /// <summary>
    /// Where the copy of a file ends, from its last packets in the order the demuxer hands them out. Where the file hides pictures at
    /// its end, the copy stops after the last shown picture in decoding order: nothing shown is built from a picture decoded later.
    /// Hidden ones decoded before it stay, since shown pictures can be built from them. A concat stops reading a file at the first
    /// packet, of any track, decoded at its cut or later, so the cut is later where shown pictures or sound are handed out behind
    /// packets decoded after that; the hidden pictures read before it are then named, to be left out.
    /// </summary>
    internal static ClipEnd? ClipEndOf(IReadOnlyList<EndPacket> packets, int videoStreamIndex)
    {
        var picture = packets.Where(p => p.Track == videoStreamIndex).ToList();
        if (picture.Count == 0)
        {
            return null;
        }

        var whole = new ClipEnd(picture.Max(p => p.Time + p.Duration), null, Array.Empty<HiddenPicture>());
        var shown = picture.Where(p => !p.Hidden).ToList();
        if (shown.Count == 0)
        {
            return whole;
        }

        var lastShown = shown.Max(p => p.Time);
        var lastDecoded = shown.Max(p => p.Decoded);
        var after = picture.Where(p => p.Decoded > lastDecoded).Select(p => p.Decoded).ToList();
        if (after.Count == 0 || !picture.Any(p => p.Hidden && p.Time > lastShown))
        {
            return whole;
        }

        var first = after.Min(); // the first picture left out
        var last = -1; // the last packet the copy has to reach: a picture it keeps, or any sound
        for (var i = 0; i < packets.Count; i++)
        {
            if (packets[i].Sound || (packets[i].Track == videoStreamIndex && packets[i].Decoded < first))
            {
                last = i;
            }
        }

        var cut = first - ClipEndRounding;
        for (var i = 0; i <= last; i++)
        {
            if (packets[i].Decoded >= cut)
            {
                cut = packets[i].Decoded + TimeSpan.FromMilliseconds(1);
            }
        }

        // A time printed to the microsecond stands a hair either side of the demuxer's own. The cut keeps clear of every packet's,
        // so that what is read here is what the join reads: a picture read and not named would show.
        while (packets.Any(p => (p.Decoded - cut).Duration() <= ClipEndTie))
        {
            cut += ClipEndRounding;
        }

        var read = packets.TakeWhile(p => p.Decoded < cut).Where(p => p.Track == videoStreamIndex).ToList();
        var dropped = read.Where(p => p.Decoded >= first && p.Position >= 0).Select(p => new HiddenPicture(p.Position, p.Time)).ToList();
        return new ClipEnd(read.Where(p => p.Decoded < first).Max(p => p.Time + p.Duration), cut, dropped);
    }

    /// <summary>Every packet of <paramref name="interval"/>, or of the whole file when it is null, in the demuxer's order.</summary>
    private async Task<IReadOnlyList<EndPacket>?> ReadEndPacketsAsync(string path, string? interval, CancellationToken ct)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error");
        if (interval is not null)
        {
            args.Raw("-read_intervals", interval);
        }

        args.Raw("-show_entries", "packet=codec_type,stream_index,pts_time,dts_time,duration_time,flags,pos", "-print_format", "json")
            .Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }

        var packets = new List<EndPacket>();
        foreach (var packet in root?.Packets ?? new List<FfprobePacket>())
        {
            if (!TryParseSeconds(packet.PtsTime, out var time) && !TryParseSeconds(packet.DtsTime, out time))
            {
                continue;
            }

            packets.Add(new EndPacket(
                packet.StreamIndex ?? -1,
                packet.CodecType == "audio",
                time,
                TryParseSeconds(packet.DtsTime, out var decoded) ? decoded : time,
                TryParseSeconds(packet.DurationTime, out var duration) ? duration : TimeSpan.Zero,
                packet.Flags?.Contains('D') == true,
                long.TryParse(packet.Pos, NumberStyles.None, CultureInfo.InvariantCulture, out var position) ? position : -1));
        }

        return packets;
    }

    /// <summary>
    /// How near a clip's stated end a packet has to reach for the file to hold what it states (T-415): past the rounding of a
    /// header and the last frame of a sound track.
    /// </summary>
    internal static readonly TimeSpan ContentNear = TimeSpan.FromMilliseconds(250);

    /// <inheritdoc />
    public async Task<TimeSpan?> GetContentEndAsync(string path, TimeSpan stated, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var from = stated - ClipEndReach;
        if (from > TimeSpan.Zero)
        {
            var interval = string.Create(CultureInfo.InvariantCulture, $"{from.TotalSeconds:0.######}%{TailWindowEnd}");
            var tail = await ReadContentEndAsync(path, interval, ct).ConfigureAwait(false);
            if (tail.PictureOrSound is { } reached && reached >= stated - ContentNear)
            {
                return tail.End;
            }
        }

        // No picture or sound near the end: read whole, since a seek can fail or land past what is there.
        return (await ReadContentEndAsync(path, null, ct).ConfigureAwait(false)).End;
    }

    /// <summary>
    /// The last moment the packets of <paramref name="interval"/> reach, or of the whole file: of picture and sound, and of all
    /// that is shown, a subtitle counted where it starts no earlier than the picture and sound end. One on screen as they end
    /// states a time past them that the file may no longer hold.
    /// </summary>
    private async Task<(TimeSpan? PictureOrSound, TimeSpan? End)> ReadContentEndAsync(
        string path, string? interval, CancellationToken ct)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error");
        if (interval is not null)
        {
            args.Raw("-read_intervals", interval);
        }

        args.Raw("-show_entries", "packet=codec_type,pts_time,dts_time,duration_time", "-print_format", "json=compact=1").Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return (null, null);
        }

        TimeSpan? shown = null;
        var subtitles = new List<(TimeSpan From, TimeSpan To)>();
        foreach (var packet in root?.Packets ?? new List<FfprobePacket>())
        {
            // A data track (a timecode) can state the whole length in one packet at the start of the file.
            if (packet.CodecType is not ("video" or "audio" or "subtitle")
                || (!TryParseSeconds(packet.PtsTime, out var from) && !TryParseSeconds(packet.DtsTime, out from)))
            {
                continue;
            }

            var to = TryParseSeconds(packet.DurationTime, out var lasts) && lasts > TimeSpan.Zero ? from + lasts : from;
            if (packet.CodecType == "subtitle")
            {
                subtitles.Add((from, to));
            }
            else if (shown is null || to > shown)
            {
                shown = to;
            }
        }

        var end = shown;
        foreach (var (from, to) in subtitles)
        {
            if ((shown is null || from >= shown - ContentNear) && (end is null || to > end))
            {
                end = to;
            }
        }

        return (shown, end);
    }

    /// <summary>
    /// How many sound packets from a file's start are read for where its sound starts (T-411): some 10 s of one track, 1 s of
    /// eight.
    /// </summary>
    private const int SoundHeadPackets = 512;

    /// <summary>
    /// How much two neighbouring sound packets have to overlap to count (T-411): more than the rounding of a file that keeps its
    /// times in milliseconds.
    /// </summary>
    private static readonly TimeSpan SoundOverlapRounding = TimeSpan.FromMilliseconds(2);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, TimeSpan>?> GetSoundStartsAsync(
        string path, TimeSpan? from, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var interval = string.Create(CultureInfo.InvariantCulture, $"%+#{SoundHeadPackets}");
        if (await ReadSoundPacketsAsync(path, interval, ct).ConfigureAwait(false) is not { } packets)
        {
            return null;
        }

        var starts = new Dictionary<int, TimeSpan>();
        foreach (var track in packets.Where(p => from is not { } at || p.From >= at - FrameTimeTolerance).GroupBy(p => p.Stream))
        {
            var ordered = track.OrderBy(p => p.From).ToList();
            var overlap = TimeSpan.Zero;
            for (var i = 1; i < ordered.Count; i++)
            {
                var over = ordered[i - 1].To - ordered[i].From;
                if (over > SoundOverlapRounding)
                {
                    overlap += over;
                }
            }

            starts[track.Key] = ordered[0].From - overlap;
        }

        return starts;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, TimeSpan>?> GetSoundEndsAsync(
        string path, IReadOnlyCollection<int> streams, TimeSpan stated, TimeSpan? until, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(streams);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        Dictionary<int, TimeSpan>? Ends(IReadOnlyList<(int Stream, TimeSpan From, TimeSpan To)>? packets) =>
            packets?.Where(p => until is not { } stop || p.From < stop)
                .GroupBy(p => p.Stream)
                .ToDictionary(track => track.Key, track => track.Max(p => p.To));

        var from = (until is { } cut && cut < stated ? cut : stated) - ClipEndReach;
        if (from > TimeSpan.Zero)
        {
            var interval = string.Create(CultureInfo.InvariantCulture, $"{from.TotalSeconds:0.######}%{TailWindowEnd}");
            var tail = Ends(await ReadSoundPacketsAsync(path, interval, ct).ConfigureAwait(false));
            if (tail is not null && streams.All(tail.ContainsKey))
            {
                return tail;
            }
        }

        // A track with no packet near the end (it ended early), or a seek that found none: the file is read whole.
        return Ends(await ReadSoundPacketsAsync(path, null, ct).ConfigureAwait(false));
    }

    /// <summary>The sound packets of <paramref name="interval"/>, or of the whole file when it is null.</summary>
    private async Task<IReadOnlyList<(int Stream, TimeSpan From, TimeSpan To)>?> ReadSoundPacketsAsync(
        string path, string? interval, CancellationToken ct)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error", "-select_streams", "a");
        if (interval is not null)
        {
            args.Raw("-read_intervals", interval);
        }

        args.Raw("-show_entries", "packet=stream_index,pts_time,dts_time,duration_time", "-print_format", "json=compact=1")
            .WithPresentationTimes(path)
            .Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }

        var packets = new List<(int Stream, TimeSpan From, TimeSpan To)>();
        foreach (var packet in root?.Packets ?? new List<FfprobePacket>())
        {
            if (packet.StreamIndex is not { } stream
                || (!TryParseSeconds(packet.PtsTime, out var from) && !TryParseSeconds(packet.DtsTime, out from)))
            {
                continue;
            }

            var lasts = TryParseSeconds(packet.DurationTime, out var length) && length > TimeSpan.Zero ? length : TimeSpan.Zero;
            packets.Add((stream, from, from + lasts));
        }

        return packets;
    }

    /// <inheritdoc />
    public bool IsShorterThanItsHeader(string path) => AviHeader.CutShort(path) || MatroskaHeader.CutShort(path);

    /// <inheritdoc />
    public bool StatesItsSize(string path) => MatroskaHeader.StatesItsSize(path);

    /// <inheritdoc />
    public bool HasSeveralPieces(string path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path) && IsoBmffKeyframeIndex.HasSeveralPieces(() => OpenForKeyframeIndex(path));

    /// <inheritdoc />
    public async Task<EditPieces?> GetEditPiecesAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var packets = await ReadFlaggedPacketsAsync(path, PictureStream, null, ct).ConfigureAwait(false);
        return packets is { Count: > 0 } ? EditPieces.From(packets.Select(p => (p.Time, p.Hidden, p.Keyframe)).ToList()) : null;
    }

    /// <summary>
    /// The packets of <paramref name="interval"/>, or the whole file when it is null. An interval must have an end
    /// (<see cref="TailWindowEnd"/>): with an open one ffprobe now and then prints no packet and exits 0 (T-349: 1 run in 30).
    /// </summary>
    private async Task<IReadOnlyList<(TimeSpan Time, TimeSpan Decoded, bool Hidden, bool Keyframe)>?> ReadFlaggedPacketsAsync(
        string path, string streams, string? interval, CancellationToken ct)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error", "-select_streams", streams);
        if (interval is not null)
        {
            args.Raw("-read_intervals", interval);
        }

        args.Raw("-show_entries", "packet=pts_time,dts_time,flags", "-print_format", "json").Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }

        var packets = new List<(TimeSpan, TimeSpan, bool, bool)>();
        foreach (var packet in root?.Packets ?? new List<FfprobePacket>())
        {
            if (TryParseSeconds(packet.PtsTime, out var time))
            {
                var decoded = TryParseSeconds(packet.DtsTime, out var dts) ? dts : time;
                packets.Add((time, decoded, packet.Flags?.Contains('D') == true, IsKeyframeFlag(packet.Flags)));
            }
        }

        return packets;
    }

    /// <summary>How many leading bytes of a keyframe packet are read for its NAL units (parameter sets and SEI come before the slice).</summary>
    private const int KeyframeBytesRead = 16 * 1024;

    /// <inheritdoc />
    public async Task<bool?> IsIdrKeyframeAsync(string path, TimeSpan keyframeTime, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || keyframeTime < TimeSpan.Zero)
        {
            return null;
        }

        // -read_intervals START%+#1: ffprobe seeks back to the keyframe at or before START and prints that one packet. START is a
        // millisecond past the keyframe so the seek lands on it whichever way its printed time rounded, and the packet's own time is
        // checked: a keyframe that is not at the time asked (the list was wrong) is no answer.
        if (await ReadKeyframeBytesAsync(path, keyframeTime + FrameTimeTolerance, 1, keyframeTime, ct, firstOnly: true).ConfigureAwait(false)
                is not { } packet)
        {
            return null;
        }

        // Only an H.264 stream says how its units are framed; an HEVC one is read again, with its codec and its extradata.
        if (packet.NalLengthSize is not { } nalLengthSize)
        {
            return await StartsCleanHevcAsync(path, keyframeTime, ct).ConfigureAwait(false);
        }

        var kind = H264Packet.FirstPictureKind(packet.Data, nalLengthSize, packet.Size);
        return kind switch
        {
            H264PictureKind.Idr => true,
            H264PictureKind.NonIdr => false,
            _ => null,
        };
    }

    /// <summary>
    /// The answer of <see cref="IsIdrKeyframeAsync"/> for an HEVC stream (T-201, <see cref="HevcPacket.StartsClean"/>), from the
    /// keyframe and the packet stored behind it; null for another codec and for anything that cannot be read.
    /// </summary>
    private async Task<bool?> StartsCleanHevcAsync(string path, TimeSpan keyframe, CancellationToken ct)
    {
        var from = (keyframe + FrameTimeTolerance).TotalSeconds;
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", PictureStream,
                "-read_intervals", string.Create(CultureInfo.InvariantCulture, $"{from:0.######}%+#2"),
                "-show_entries", "packet=pts_time,flags,data:stream=codec_name,extradata",
                "-show_data",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }

        return root?.Packets is { Count: > 0 } packets
            && root.Streams is { Count: > 0 } streams
            && string.Equals(streams[0].CodecName, "hevc", StringComparison.OrdinalIgnoreCase)
            && IsKeyframeFlag(packets[0].Flags)
            && TryParseSeconds(packets[0].PtsTime, out var time)
            && (time - keyframe).Duration() <= IdrKeyframeTimeTolerance
            && HevcLengthSize(root) is { } framing
                ? HevcPacket.StartsClean(PacketBytes(packets[0]), PacketBytes(packets.ElementAtOrDefault(1)), framing)
                : null;
    }

    /// <inheritdoc />
    public async Task<CutKeyframe?> GetCutKeyframeAsync(string path, string codec, TimeSpan keyframe, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || keyframe < TimeSpan.Zero || !CutKeyframes.Reads(codec)
            || await ReadCutPacketAsync(path, keyframe, ct).ConfigureAwait(false) is not { } packet)
        {
            return null;
        }

        return KindOf(codec, packet);
    }

    /// <summary>What a keyframe packet of <paramref name="codec"/> is by its bytes and the packet stored after it; null when it cannot be said.</summary>
    private static CutKeyframe? KindOf(string codec, (byte[] Data, int? NalLengthSize, long Size, byte[] Next) packet)
    {
        if (!string.Equals(codec, "h264", StringComparison.OrdinalIgnoreCase))
        {
            var open = string.Equals(codec, "hevc", StringComparison.OrdinalIgnoreCase)
                ? HevcPacket.IsOpen(packet.Data, packet.Next, packet.NalLengthSize ?? 0)
                : MpegGroupHeader.IsOpen(packet.Data, packet.Next, codec);
            return open switch
            {
                true => CutKeyframe.Open,
                false => CutKeyframe.Clean,
                null => null,
            };
        }

        if (packet.NalLengthSize is not { } framing)
        {
            return null;
        }

        return H264Packet.FirstPictureKind(packet.Data, framing, packet.Size) switch
        {
            H264PictureKind.Idr => CutKeyframe.Clean,
            H264PictureKind.NonIdr => H264Packet.RecoveryFrameCount(packet.Data, framing, packet.Size) > 0
                ? CutKeyframe.Recovery
                : CutKeyframe.Open,
            _ => null,
        };
    }

    /// <inheritdoc />
    public async Task<bool?> OpensMidGroupAsync(string path, int videoStreamIndex, string codec, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || videoStreamIndex < 0 || !CutKeyframes.Reads(codec))
        {
            return null;
        }

        // The first two packets of the picture, with no seek: what the file opens on and the picture stored after it.
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", videoStreamIndex.ToString(CultureInfo.InvariantCulture),
                "-read_intervals", "%+#2",
                "-show_entries", "packet=pts_time,dts_time,flags,size,data:stream=is_avc,nal_length_size,extradata",
                "-show_data",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }

        if (root?.Packets is not { Count: > 0 } packets
            || !long.TryParse(packets[0].Size, NumberStyles.None, CultureInfo.InvariantCulture, out var size))
        {
            return null;
        }

        var next = packets.Count > 1 ? packets[1] : null;
        var hevc = string.Equals(codec, "hevc", StringComparison.OrdinalIgnoreCase);
        var h264 = string.Equals(codec, "h264", StringComparison.OrdinalIgnoreCase);
        var framing = hevc ? HevcLengthSize(root) : NalLengthSize(root);
        var first = PacketBytes(packets[0]);

        if (!IsKeyframeFlag(packets[0].Flags))
        {
            // A file that starts between keyframes (the tail of a capture): a picture coded from others has none of them here.
            var coding = h264
                ? framing is { } lengths ? H264Packet.FirstSliceCoding(first, lengths, size) : null
                : hevc ? HevcPacket.Coding(first, framing ?? 0) : MpegGroupHeader.Coding(first, codec);
            return coding is null ? null : coding != PictureCoding.Intra;
        }

        var following = PacketBytes(next);
        var kind = KindOf(codec, (first, framing, size, following));
        var mpeg12 = string.Equals(codec, "mpeg1video", StringComparison.OrdinalIgnoreCase)
            || string.Equals(codec, "mpeg2video", StringComparison.OrdinalIgnoreCase);
        if (mpeg12 && kind != CutKeyframe.Clean)
        {
            // MPEG-1 and MPEG-2's group header is optional, and a B picture stored right behind an I picture is shown before it.
            var behind = MpegGroupHeader.Coding(following, codec);
            return behind is null && kind is null ? null : behind == PictureCoding.Bidirectional;
        }

        if (kind != CutKeyframe.Open)
        {
            return kind is null ? null : kind == CutKeyframe.Recovery;
        }

        // An open group costs something only where a picture shown before the keyframe is in the file: the app's own MP4 and
        // Matroska parts hold none (T-372). HEVC's and MPEG-4's reading has already seen one stored next.
        return !h264 || (next is not null && IsLeading(packets[0], next, following, framing));
    }

    /// <summary>
    /// Whether the H.264 picture stored after a keyframe is shown before it. Its time says so where it is the earlier one. Where
    /// the times cannot tell the order shown (none, no decoding time beside them, or each one its decoding time, as an AVI copied
    /// into an MP4 or Matroska file holds them), a B picture stored next is taken for a leading one.
    /// </summary>
    private static bool IsLeading(FfprobePacket keyframe, FfprobePacket next, byte[] bytes, int? framing)
    {
        var timed = TryParseSeconds(keyframe.PtsTime, out var opening) & TryParseSeconds(next.PtsTime, out var after);
        if (timed && after <= opening)
        {
            return true;
        }

        var ordered = timed
            && TryParseSeconds(keyframe.DtsTime, out var decoded)
            && TryParseSeconds(next.DtsTime, out var decodedNext)
            && !(decoded == opening && decodedNext == after);
        return !ordered
            && framing is { } lengths
            && long.TryParse(next.Size, NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            && H264Packet.FirstSliceCoding(bytes, lengths, size) == PictureCoding.Bidirectional;
    }

    /// <summary>The leading bytes of a packet read with <c>-show_data</c>; empty when there is none.</summary>
    private static byte[] PacketBytes(FfprobePacket? packet) =>
        H264Packet.BytesFromHexDump(packet?.Data, KeyframeBytesRead) ?? Array.Empty<byte>();

    /// <summary>An H.264 stream's framing by <c>is_avc</c> and <c>nal_length_size</c>: the bytes of a unit's length, 0 for start codes, null when not said.</summary>
    private static int? NalLengthSize(FfprobePacketsRoot root)
    {
        if (root.Streams is not { Count: > 0 } streams)
        {
            return null;
        }

        var framing = streams[0];
        if (framing.IsAvc == "false")
        {
            return 0;
        }

        return framing.IsAvc == "true"
            && int.TryParse(framing.NalLengthSize, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            && n is >= 1 and <= 4
                ? n
                : null;
    }

    /// <summary>
    /// An HEVC stream's framing by its extradata (T-354): an hvcC record (version 1) says how many bytes each unit's length takes;
    /// anything else starts with start codes (0). Null when there is no extradata to say.
    /// </summary>
    private static int? HevcLengthSize(FfprobePacketsRoot root)
    {
        const int lengthSizeAt = 21;
        if (root.Streams is not { Count: > 0 } streams
            || H264Packet.BytesFromHexDump(streams[0].Extradata, lengthSizeAt + 1) is not { } extradata)
        {
            return null;
        }

        if (extradata[0] != 1)
        {
            return 0;
        }

        return extradata.Length > lengthSizeAt ? (extradata[lengthSizeAt] & 3) + 1 : null;
    }

    /// <summary>The most packets read for the keyframe of a file whose packets carry no time to walk by.</summary>
    private const int TimelessKeyframePackets = 300;

    /// <summary>How far past a keyframe an ASF seek is aimed to land on it: it is sought a little before the time asked.</summary>
    private static readonly TimeSpan[] PastTheKeyframe =
    {
        TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
    };

    /// <summary>
    /// The keyframe packet at <paramref name="keyframe"/> wherever a seek lands (T-378): first at its own time; then at its decoding time
    /// (a transport stream is sought by it); then walking up to it; then, for packets with no time to walk by (ASF), with a seek aimed
    /// past it, and forward from the earlier keyframe a seek at its own time lands on.
    /// </summary>
    private async Task<(byte[] Data, int? NalLengthSize, long Size, byte[] Next)?> ReadCutPacketAsync(
        string path, TimeSpan keyframe, CancellationToken ct)
    {
        // One packet more than the keyframe: the one stored next says whether a picture crosses the cut.
        var at = keyframe + FrameTimeTolerance;
        if (await ReadKeyframeBytesAsync(path, at, 2, keyframe, ct).ConfigureAwait(false) is { } direct)
        {
            return direct;
        }

        var points = await GetKeyframeSeekPointsAsync(path, ct).ConfigureAwait(false);
        foreach (var point in points ?? Array.Empty<KeyframeSeekPoint>())
        {
            if ((point.Presentation - keyframe).Duration() <= IdrKeyframeTimeTolerance && point.Decoding >= TimeSpan.Zero
                && await ReadKeyframeBytesAsync(path, point.Decoding, 2, keyframe, ct).ConfigureAwait(false) is { } decoded)
            {
                return decoded;
            }
        }

        if (await FindKeyframePacketAsync(path, keyframe, ct).ConfigureAwait(false) is { } found
            && await ReadKeyframeBytesAsync(path, found.From, found.Index + 2, keyframe, ct).ConfigureAwait(false) is { } walked)
        {
            return walked;
        }

        foreach (var past in PastTheKeyframe)
        {
            if (await ReadKeyframeBytesAsync(path, keyframe + past, 2, keyframe, ct).ConfigureAwait(false) is { } aimed)
            {
                return aimed;
            }
        }

        // A short group's keyframe is within the first few packets; the whole read of a high bit rate file is hundreds of megabytes.
        return await ReadKeyframeBytesAsync(path, at, EdgeFirstPackets, keyframe, ct).ConfigureAwait(false)
            ?? await ReadKeyframeBytesAsync(path, at, TimelessKeyframePackets, keyframe, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The leading bytes of the first video stream's packet that is the keyframe at <paramref name="keyframeTime"/>, among the
    /// <paramref name="count"/> packets read from <paramref name="from"/> (<paramref name="firstOnly"/>: the first of them alone), with
    /// its framing and size; null when it is not among them or cannot be read (T-223, T-378).
    /// </summary>
    private async Task<(byte[] Data, int? NalLengthSize, long Size, byte[] Next)?> ReadKeyframeBytesAsync(
        string path, TimeSpan from, int count, TimeSpan keyframeTime, CancellationToken ct, bool firstOnly = false)
    {
        var interval = string.Create(CultureInfo.InvariantCulture, $"{from.TotalSeconds:0.######}%+#{count}");
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", PictureStream,
                "-read_intervals", interval,
                "-show_entries", "packet=pts_time,dts_time,flags,size,data:stream=is_avc,nal_length_size",
                "-show_data",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        string json;
        try
        {
            json = await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false);
        }
        catch (FfprobeException)
        {
            return null;
        }

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(json);
        }
        catch (JsonException)
        {
            return null;
        }

        var index = root?.Packets?.FindIndex(p => IsKeyframeFlag(p.Flags)
            && TryParseSeconds(p.PtsTime ?? p.DtsTime, out var time)
            && (time - keyframeTime).Duration() <= IdrKeyframeTimeTolerance) ?? -1;
        if (root?.Packets is null || index < 0 || (firstOnly && index > 0))
        {
            return null;
        }

        var packet = root.Packets[index];
        var next = PacketBytes(index + 1 < root.Packets.Count ? root.Packets[index + 1] : null);

        // The packet's framing comes from the stream (is_avc, nal_length_size) and its size from the packet: the bytes are read in
        // that one framing only, with every length held against the size (H264Packet). A stream that says neither is no answer.
        if (!long.TryParse(packet.Size, NumberStyles.None, CultureInfo.InvariantCulture, out var packetSize))
        {
            return null;
        }

        return (PacketBytes(packet), NalLengthSize(root), packetSize, next);
    }

    // T-305: most files have their second keyframe within a few seconds, and 30 s of a 4K file is hundreds of megabytes.
    private static readonly int[] HeadWindowSeconds = { 5, 30 };

    /// <inheritdoc />
    public async Task<TimeSpan?> GetSecondKeyframeAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        foreach (var seconds in HeadWindowSeconds)
        {
            SortedSet<TimeSpan> keyframes;
            try
            {
                var interval = string.Create(CultureInfo.InvariantCulture, $"%+{seconds}");
                // With the stream info: without it ffprobe lists no packet of a program stream (.mpg, .vob).
                var args = PacketScanArgs(path, interval, findStreamInfo: true);
                var json = await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false);
                keyframes = KeyframeTimes(JsonDeserialize<FfprobePacketsRoot>(json));
            }
            catch (Exception ex) when (ex is FfprobeException or JsonException)
            {
                return null;
            }

            if (keyframes.Count == 0)
            {
                return null;
            }

            if (keyframes.Count > 1)
            {
                return keyframes.ElementAt(1);
            }
        }

        return TimeSpan.MaxValue;
    }

    /// <summary>
    /// How many packets a clip's head read takes (T-347), all streams together as the file interleaves them: far past the first
    /// keyframe of the picture and the sound that begins beside it.
    /// </summary>
    private const int ClipHeadPackets = 200;

    /// <summary>
    /// How far before the picture's first packet a sound packet may be and still be where the clip begins (T-347). A trim's sound
    /// leads its picture by a fraction of a second (0.07 s on ffmpeg's own trims).
    /// </summary>
    private static readonly TimeSpan ClipHeadSoundLead = TimeSpan.FromSeconds(1);

    /// <summary>How much later than a clip's earliest packet a sound track may begin and still be playing from it (T-347).</summary>
    private static readonly TimeSpan ClipHeadSoundGap = TimeSpan.FromMilliseconds(100);

    /// <inheritdoc />
    public async Task<ClipHead?> GetClipHeadAsync(
        string path, int videoStreamIndex, IReadOnlyCollection<int> soundTracks, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(soundTracks);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-read_intervals", string.Create(CultureInfo.InvariantCulture, $"%+#{ClipHeadPackets}"),
                "-show_entries", "packet=codec_type,stream_index,pts_time,dts_time,flags",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }

        TimeSpan? picture = null;
        TimeSpan? opening = null;
        var betweenKeyframes = false;
        var pictureTracks = new HashSet<int?>();
        var sound = new List<(int? Track, TimeSpan Time)>();
        foreach (var packet in root?.Packets ?? new List<FfprobePacket>())
        {
            // Any picture track, not only the main one: the seek an inpoint makes goes by ffmpeg's default stream (T-412).
            if (packet.CodecType == "video" && pictureTracks.Add(packet.StreamIndex))
            {
                betweenKeyframes |= packet.Flags is not null && !IsKeyframeFlag(packet.Flags);
            }

            // The picture and the sound only: a hidden packet of a chapter, subtitle, data or second picture track (chapter
            // thumbnails) can sit minutes before them, and a Join that started the clip there held the picture still for all of it.
            var isPicture = packet.StreamIndex == videoStreamIndex;
            if ((!isPicture && packet.CodecType != "audio")
                || (!TryParseSeconds(packet.PtsTime, out var time) && !TryParseSeconds(packet.DtsTime, out time)))
            {
                continue;
            }

            if (!isPicture)
            {
                sound.Add((packet.StreamIndex, time));
                continue;
            }

            opening ??= time;
            if (picture is null || time < picture)
            {
                picture = time;
            }
        }

        if (picture is not { } video || opening is not { } keyframe)
        {
            return null;
        }

        // Sound counts only where it leads the picture by a little, and only from a track that is still playing when the picture
        // starts. A track that ended or paused before the cut keeps its last packet far back, and that held the picture still
        // the same way.
        var playing = sound.Where(s => s.Time >= video).Select(s => s.Track).ToHashSet();
        var earliest = sound
            .Where(s => playing.Contains(s.Track) && s.Time >= video - ClipHeadSoundLead && s.Time < video)
            .Select(s => s.Time)
            .DefaultIfEmpty(video)
            .Min();

        var leavesAGap = soundTracks.Any(track =>
            !playing.Contains(track) || !sound.Any(s => s.Track == track && s.Time <= earliest + ClipHeadSoundGap));

        return new ClipHead(
            earliest, video, keyframe, leavesAGap, soundTracks.Any(track => !playing.Contains(track)), betweenKeyframes);
    }

    /// <inheritdoc />
    public async Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || aim < TimeSpan.Zero)
        {
            return null;
        }

        // -read_intervals AIM%+#1: ffprobe seeks the way ffmpeg's input -ss and the concat demuxer's inpoint do (avformat_seek_file to the
        // aim, landing on the last keyframe whose index time is not after it) and prints the first video packet it reads there.
        var interval = string.Create(CultureInfo.InvariantCulture, $"{aim.TotalSeconds:0.######}%+#1");
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", PictureStream,
                "-read_intervals", interval,
                "-show_entries", "packet=pts_time,dts_time,flags",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        string json;
        try
        {
            json = await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false);
        }
        catch (FfprobeException)
        {
            return null;
        }

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root?.Packets is not { Count: > 0 } packets)
        {
            return null;
        }

        var packet = packets[0];
        return IsKeyframeFlag(packet.Flags) && TryParseSeconds(packet.PtsTime ?? packet.DtsTime, out var time) ? time : null;
    }

    /// <summary>
    /// How far the keyframe a bound read lands on may be from the time asked (T-280): <c>SeekAim.LandingTolerance</c>, the tolerance the
    /// seek's own aim is checked with (the keyframe list's times are rounded to a microsecond). Pinned equal to it by a test.
    /// </summary>
    internal static readonly TimeSpan EndTrimLandingTolerance = TimeSpan.FromMilliseconds(2);

    /// <summary>The most video packets a bound read takes from the last keyframe before the end (T-280): about 9 minutes at 30 fps.</summary>
    internal const int EndTrimMaxPackets = 16_384;

    /// <summary>The first bound read when the GOP's length or the frame rate is not known (T-280).</summary>
    internal const int EndTrimPacketsWhenUnknown = 512;

    /// <summary>
    /// Packets added to the estimate of one GOP (T-280): 16, the deepest reordering H.264 allows (its <c>has_b_frames</c> is at most 16,
    /// and the probe does not keep the stream's own), and 16 more for the estimate's error. A read that falls short is read again.
    /// </summary>
    internal const int EndTrimPacketMargin = 32;

    /// <summary>The stop's decoding time must be more than this above the last kept packet's, or the 6-decimal latch could not split them (T-280).</summary>
    internal static readonly TimeSpan EndTrimMinStopGap = TimeSpan.FromTicks(20); // 2 µs

    /// <inheritdoc />
    public async Task<EndTrimBound?> GetEndTrimBoundAsync(
        string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || keyframe < TimeSpan.Zero || lastKeyframe < keyframe || end <= lastKeyframe)
        {
            return null;
        }

        // (a) Where a seek aimed at the keyframe lands, read as GetSeekLandingAsync reads it: it must be the keyframe, at its time. Its
        // decoding time is the first copied packet's, which the latch counts from (startdts).
        var landed = await ReadBoundPacketsAsync(path, keyframe, 1, ct).ConfigureAwait(false);
        if (landed is not { Count: > 0 } || !landed[0].Key || (landed[0].Pts - keyframe).Duration() > EndTrimLandingTolerance)
        {
            return null;
        }

        var keyframeDts = landed[0].Dts;

        // (b) From the last keyframe before the end, in decoding order, to the stop. A seek to it may land on an earlier keyframe of the
        // cut (the T-237 file class): no stop comes before the last keyframe anyway, so the walk goes on from there. A read that ends at
        // its count before the stop is read again with twice the count, up to the cap; one that ends before its count is the end of the file.
        for (var count = EstimateGopPackets(path, lastKeyframe); ; count = Math.Min(count * 2, EndTrimMaxPackets))
        {
            var packets = await ReadBoundPacketsAsync(path, lastKeyframe, count, ct).ConfigureAwait(false);
            if (packets is not { Count: > 0 }
                || !packets[0].Key
                || packets[0].Pts < keyframe - EndTrimLandingTolerance
                || packets[0].Pts > lastKeyframe + EndTrimLandingTolerance)
            {
                return null;
            }

            for (var i = 0; i < packets.Count; i++)
            {
                var p = packets[i];
                if (p.Dts < end && !(p.Key && p.Pts >= end))
                {
                    continue;
                }

                // The stop. Never the first packet: it is a keyframe shown, and so decoded, before the end.
                if (i == 0 || p.Dts - packets[i - 1].Dts <= EndTrimMinStopGap)
                {
                    return null;
                }

                var lastKept = packets[i - 1].Dts;
                var midpoint = TimeSpan.FromTicks(lastKept.Ticks + ((p.Dts.Ticks - lastKept.Ticks) / 2));
                return new EndTrimBound(midpoint - keyframeDts);
            }

            if (packets.Count < count)
            {
                return new EndTrimBound(null); // the file ends before any stop: nothing to drop
            }

            if (count >= EndTrimMaxPackets)
            {
                return null;
            }
        }
    }

    /// <summary>The first read of a keyframe's edge (T-371): never a whole GOP first.</summary>
    internal const int EdgeFirstPackets = 32;

    /// <summary>The most packets (of every stream) a sound question reads (T-371).</summary>
    internal const int SoundMaxPackets = 3_000;


    /// <inheritdoc />
    public async Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || keyframe < TimeSpan.Zero
            || await FindKeyframePacketAsync(path, keyframe, ct).ConfigureAwait(false) is not { } found)
        {
            return null;
        }

        var (from, at, packets, ended, count) = found;
        var key = packets[at];
        var leading = false;
        while (true)
        {
            for (var i = at + 1; i < packets.Count; i++)
            {
                if (packets[i].Pts > key.Pts)
                {
                    return new KeyframeEdge(key.Pts - key.Dts, leading);
                }

                leading = true;
            }

            if (ended)
            {
                return new KeyframeEdge(key.Pts - key.Dts, leading);
            }

            if (count >= EndTrimMaxPackets)
            {
                return null;
            }

            count = Math.Min(count * 2, EndTrimMaxPackets);
            if (await ReadBoundPacketsAsync(path, from, count, ct).ConfigureAwait(false) is not { Count: > 0 } more
                || more.Count <= at)
            {
                return null;
            }

            ended = more.Count < count;
            (packets, leading) = (more, false);
        }
    }

    /// <summary>
    /// The packets a read must hold before a keyframe for ffprobe's decoding time of it to be the whole file's: a Matroska file
    /// stores none, and ffmpeg works one out from up to 16 pictures of reorder delay before it (T-369).
    /// </summary>
    internal const int LagPacketsBefore = 17;

    /// <inheritdoc />
    public async Task<TimeSpan?> GetKeyframeLagAsync(string path, TimeSpan keyframe, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        IReadOnlyList<TimeSpan> keyframes;
        try
        {
            keyframes = await GetKeyframesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException or IOException)
        {
            return null;
        }

        var at = 0;
        while (at < keyframes.Count && (keyframes[at] - keyframe).Duration() > EndTrimLandingTolerance)
        {
            at++;
        }

        if (at >= keyframes.Count)
        {
            return null;
        }

        // One read from the keyframe before it to just past it, and from further back while that holds too few packets before
        // this one. With no start the read begins at the file's.
        var end = "%" + FormatInterval(keyframes[at] + AnchorMargin);
        for (var back = 1; ; back *= 4)
        {
            var first = Math.Max(0, at - back);
            var interval = first == 0 ? end : FormatInterval(keyframes[first]) + end;
            if (await ReadBoundPacketsAsync(path, interval, ct).ConfigureAwait(false) is not { } packets)
            {
                return null;
            }

            var index = packets.FindIndex(p => p.Key && (p.Pts - keyframe).Duration() <= EndTrimLandingTolerance);
            if (index < 0)
            {
                return null;
            }

            if (first == 0 || index >= LagPacketsBefore)
            {
                return packets[index].HasDts ? packets[index].Pts - packets[index].Dts : null;
            }
        }
    }

    /// <summary>
    /// Where the packet that is the keyframe at <paramref name="keyframe"/> stands in a read of the first video stream (T-371, T-378):
    /// read from where a seek to the keyframe lands (from earlier when that is later than the keyframe) until it is met. Null when it
    /// cannot be said, or it is not met within 16,384 packets.
    /// </summary>
    private async Task<(TimeSpan From, int Index, List<BoundPacket> Packets, bool Ended, int Count)?> FindKeyframePacketAsync(
        string path, TimeSpan keyframe, CancellationToken ct)
    {
        // A seek to the keyframe's own time may land before it (the walk goes on to it) or, on some index, after it: then start earlier.
        var from = keyframe;
        foreach (var back in new[] { 1, 5, 30 })
        {
            var first = await ReadBoundPacketsAsync(path, from, 1, ct).ConfigureAwait(false);
            if (first is not { Count: > 0 })
            {
                return null;
            }

            if (first[0].Pts <= keyframe + EndTrimLandingTolerance || from == TimeSpan.Zero)
            {
                break;
            }

            from = keyframe > TimeSpan.FromSeconds(back) ? keyframe - TimeSpan.FromSeconds(back) : TimeSpan.Zero;
        }

        for (var count = EdgeFirstPackets; ; count = Math.Min(count * 2, EndTrimMaxPackets))
        {
            var packets = await ReadBoundPacketsAsync(path, from, count, ct).ConfigureAwait(false);
            if (packets is not { Count: > 0 })
            {
                return null;
            }

            var ended = packets.Count < count;
            var at = packets.FindIndex(p => p.Key && (p.Pts - keyframe).Duration() <= EndTrimLandingTolerance);
            if (at >= 0)
            {
                return (from, at, packets, ended, count);
            }

            if (ended || count >= EndTrimMaxPackets)
            {
                return null;
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || aim < TimeSpan.Zero)
        {
            return null;
        }

        // Every sound track has to reach back: one stored far ahead of the picture loses its packets while another does not (T-377).
        var tracks = await ProbeAsync(path, ct).ConfigureAwait(false) is ProbeResult.ProbeSucceeded probed
            ? probed.Info.AudioStreams.Count
            : 0;

        for (var count = 64; ; count = Math.Min(count * 2, SoundMaxPackets))
        {
            // Every stream: with -select_streams a, ffprobe seeks by the sound's own index, not as ffmpeg's -ss does.
            var interval = string.Create(CultureInfo.InvariantCulture, $"{aim.TotalSeconds:0.######}%+#{count}");
            var args = FfmpegArgs.ForFfprobe()
                .Raw(
                    "-v", "error",
                    "-read_intervals", interval,
                    "-show_entries", "packet=codec_type,stream_index,pts_time,dts_time",
                    "-print_format", "json")
                .WithPresentationTimes(path)
                .Input(path);

            FfprobePacketsRoot? root;
            try
            {
                root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is FfprobeException or JsonException)
            {
                return null;
            }

            if (root?.Packets is not { Count: > 0 } packets)
            {
                return null;
            }

            var firsts = packets.Where(p => string.Equals(p.CodecType, "audio", StringComparison.Ordinal))
                .GroupBy(p => p.StreamIndex)
                .Select(g => g.First())
                .ToList();
            foreach (var sound in firsts)
            {
                if (!TryParseSeconds(sound.PtsTime ?? sound.DtsTime, out var shown))
                {
                    return null;
                }

                // A track that starts later than the time has lost nothing: this packet is its very first.
                if (shown > time && !await IsFirstPacketAsync(path, sound.StreamIndex, shown, ct).ConfigureAwait(false))
                {
                    return false;
                }
            }

            // No packet of a track within the whole read: it has nothing in this stretch (it ended, or starts much later).
            if ((firsts.Count > 0 && firsts.Count >= tracks) || packets.Count < count || count >= SoundMaxPackets)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// True when <paramref name="shown"/> is the time of the first packet of the stream <paramref name="streamIndex"/> in the file. Read
    /// from the file's start: a Matroska track's own <c>start_time</c> says nothing (a track that starts at 40 s reports the file's start).
    /// </summary>
    private async Task<bool> IsFirstPacketAsync(string path, int? streamIndex, TimeSpan shown, CancellationToken ct)
    {
        if (streamIndex is not { } index)
        {
            return false;
        }

        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", index.ToString(CultureInfo.InvariantCulture),
                "-read_intervals", "%+#1",
                "-show_entries", "packet=pts_time,dts_time",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        try
        {
            var root = JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false));
            return root?.Packets is [var first, ..]
                && TryParseSeconds(first.PtsTime ?? first.DtsTime, out var start)
                && shown <= start + TimeSpan.FromMilliseconds(1);
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return false;
        }
    }

    /// <summary>A video packet of a bound read: its presentation and decoding time (each standing in for the other when absent) and its key flag.</summary>
    private readonly record struct BoundPacket(TimeSpan Pts, TimeSpan Dts, bool Key, bool HasDts);

    /// <summary>
    /// The first <paramref name="count"/> video packets ffprobe reads after a seek aimed at <paramref name="from"/> (<c>-read_intervals
    /// FROM%+#COUNT</c>, the seek of <see cref="GetSeekLandingAsync"/>), in decoding order. Null when the read fails, its output is not
    /// JSON, or a packet has no time at all.
    /// </summary>
    private Task<List<BoundPacket>?> ReadBoundPacketsAsync(string path, TimeSpan from, int count, CancellationToken ct) =>
        ReadBoundPacketsAsync(path, string.Create(CultureInfo.InvariantCulture, $"{from.TotalSeconds:0.######}%+#{count}"), ct);

    /// <summary>The packets of one <c>-read_intervals</c> interval of the picture, with both times and the keyframe flag.</summary>
    private async Task<List<BoundPacket>?> ReadBoundPacketsAsync(string path, string interval, CancellationToken ct)
    {
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", PictureStream,
                "-read_intervals", interval,
                "-show_entries", "packet=pts_time,dts_time,flags",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        string json;
        try
        {
            json = await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false);
        }
        catch (FfprobeException)
        {
            return null;
        }

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(json);
        }
        catch (JsonException)
        {
            return null;
        }

        var packets = new List<BoundPacket>();
        foreach (var p in root?.Packets ?? new List<FfprobePacket>())
        {
            var hasPts = TryParseSeconds(p.PtsTime, out var pts);
            var hasDts = TryParseSeconds(p.DtsTime, out var dts);
            if (!hasPts && !hasDts)
            {
                return null;
            }

            packets.Add(new BoundPacket(hasPts ? pts : dts, hasDts ? dts : pts, IsKeyframeFlag(p.Flags), hasDts));
        }

        return packets;
    }

    /// <summary>
    /// The first count of a bound read (T-280): the packets of the GOP that starts at <paramref name="lastKeyframe"/>, from the keyframe
    /// list and the first video stream's average frame rate this probe already holds for the file, plus <see cref="EndTrimPacketMargin"/>;
    /// <see cref="EndTrimPacketsWhenUnknown"/> when it holds neither (nothing is read to find them).
    /// </summary>
    private int EstimateGopPackets(string path, TimeSpan lastKeyframe)
    {
        if (!TryBuildCacheKey(path, out var key)
            || !_keyframeCache.TryGetValue(key, out var scan)
            || !_probeCache.TryGetValue(key, out var probed)
            || probed.Info.VideoStreams.Count == 0
            || probed.Info.VideoStreams[0].FrameRate is not { } fps
            || !double.IsFinite(fps)
            || fps <= 0)
        {
            return EndTrimPacketsWhenUnknown;
        }

        var after = lastKeyframe + FrameTimeTolerance;
        var next = scan.Keyframes.FirstOrDefault(k => k > after);
        var gopEnd = next > after ? next : probed.Info.StartTime + probed.Info.Duration;
        var gop = Math.Max(0d, (gopEnd - lastKeyframe).TotalSeconds);
        var estimate = Math.Ceiling(gop * fps) + EndTrimPacketMargin;
        return (int)Math.Clamp(estimate, EndTrimPacketMargin, EndTrimMaxPackets);
    }

    /// <summary>How far the packet <see cref="IsIdrKeyframeAsync"/> reads may be from the keyframe time it was asked about.</summary>
    private static readonly TimeSpan IdrKeyframeTimeTolerance = TimeSpan.FromMilliseconds(2);

    /// <summary>
    /// The frame time of every video packet ffprobe lists when it reads <c>[from, readTo)</c> of <paramref name="path"/> (it seeks
    /// back to the key frame before <paramref name="from"/>, so earlier packets are listed too, in decode order), or null when
    /// the answer cannot be given. A demux-level read, packet times only, no decoding.
    /// </summary>
    private async Task<List<TimeSpan>?> ReadFrameTimesAsync(string path, TimeSpan from, TimeSpan readTo, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || from < TimeSpan.Zero)
        {
            return null;
        }

        // -read_intervals START%END (both absolute: a "+" END would count from the first packet read, which is the keyframe
        // BEFORE START). ffprobe seeks back to that keyframe, so packets before START are listed too; the callers drop them.
        // Packet times only, no decoding: the cost is the GOP before START plus the window, not the file.
        var interval = string.Create(
            CultureInfo.InvariantCulture, $"{from.TotalSeconds:0.######}%{readTo.TotalSeconds:0.######}");
        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", PictureStream,
                "-read_intervals", interval,
                "-show_entries", "packet=pts_time,dts_time",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        string json;
        try
        {
            json = await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false);
        }
        catch (FfprobeException)
        {
            return null;
        }

        FfprobePacketsRoot? root;
        try
        {
            root = JsonDeserialize<FfprobePacketsRoot>(json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is null)
        {
            return null;
        }

        // A packet's frame time is its pts; one without a pts (an AVI with B-frames lists about a third of its video packets so)
        // takes its dts, as the keyframe scan does - but only while the stream shows no re-ordering. A packet that carries both
        // times and they differ is that evidence: a dts is then a decode time, not a display time, and a packet without a pts
        // has no frame time to give. A packet with neither has none either. Both make the answer null (no snap, no check), never
        // a guess. No packets at all (a file without a video stream) is an empty list: no frames.
        var times = new List<TimeSpan>();
        var withoutPts = false;
        var reordered = false;
        foreach (var p in root.Packets ?? new List<FfprobePacket>())
        {
            var hasPts = TryParseSeconds(p.PtsTime, out var pts);
            var hasDts = TryParseSeconds(p.DtsTime, out var dts);
            if (hasPts)
            {
                times.Add(pts);
                reordered |= hasDts && (pts - dts).Duration() > FrameTimeTolerance;
            }
            else if (hasDts)
            {
                withoutPts = true;
                times.Add(dts);
            }
            else
            {
                return null;
            }
        }

        return withoutPts && reordered ? null : times;
    }

    /// <summary>
    /// The most packets read from a file's last keyframe to its end (T-393). Only the pictures shown before that keyframe may follow
    /// it where it is one a split repeated, and a decoder holds no more than 16 such frames (32 fields): a read that fills this many
    /// is of something else.
    /// </summary>
    internal const int JointTailPackets = 64;

    /// <inheritdoc />
    public async Task<RepeatedKeyframe?> FindRepeatedKeyframeAsync(
        string before, int beforeStream, TimeSpan beforeEnd, string path, int stream, CancellationToken ct = default)
    {
        // What the next file opens on, and the picture stored after it, with no seek.
        var head = await JointPacketsAsync(path, stream, "%+#2", ct).ConfigureAwait(false);
        if (head is not { Count: > 0 } || !IsKeyframeFlag(head[0].Flags) || string.IsNullOrEmpty(head[0].DataHash)
            || !TryParseSeconds(head[0].PtsTime, out var time)
            || !long.TryParse(head[0].Pos, NumberStyles.None, CultureInfo.InvariantCulture, out var position))
        {
            return null;
        }

        // A file that holds pictures shown before its keyframe repeats those too, and is not left without the keyframe alone.
        if (head.Count > 1 && (!TryParseSeconds(head[1].PtsTime, out var second) || second < time))
        {
            return null;
        }

        // A read that starts at the file's end lands on its last keyframe.
        var interval = string.Create(CultureInfo.InvariantCulture, $"{beforeEnd.TotalSeconds:0.######}%+#{JointTailPackets}");
        var tail = await JointPacketsAsync(before, beforeStream, interval, ct).ConfigureAwait(false);
        if (tail is null || tail.Count >= JointTailPackets)
        {
            return null;
        }

        var at = tail.FindLastIndex(p => IsKeyframeFlag(p.Flags));
        if (at < 0 || at == tail.Count - 1
            || !string.Equals(tail[at].DataHash, head[0].DataHash, StringComparison.Ordinal)
            || !TryParseSeconds(tail[at].PtsTime, out var timeBefore))
        {
            return null;
        }

        // Only pictures shown before it follow it there; anything shown after it means the two files overlap in another way.
        if (!tail.Skip(at + 1).All(p => TryParseSeconds(p.PtsTime, out var shown) && shown < timeBefore))
        {
            return null;
        }

        // The join names the copy it leaves out by its position: the one it keeps must not sit at the same one.
        return long.TryParse(tail[at].Pos, NumberStyles.None, CultureInfo.InvariantCulture, out var kept) && kept != position
            ? new RepeatedKeyframe(position, timeBefore, time)
            : null;
    }

    /// <inheritdoc />
    public async Task<TimeSpan?> FirstKeyframeTimeAsync(string path, int stream, CancellationToken ct = default)
    {
        // The first packet, as a rule. A clip that starts between keyframes is read further, since a copy leaves out what comes
        // before its first one (T-394): a minute of it, then all of it.
        foreach (var interval in new[] { "%+#1", "%+60", "%+" + TailWindowEnd })
        {
            var head = await JointPacketsAsync(path, stream, interval, ct).ConfigureAwait(false);
            if (head is not { Count: > 0 })
            {
                return null;
            }

            if (head.FirstOrDefault(p => IsKeyframeFlag(p.Flags)) is { } keyframe)
            {
                return TryParseSeconds(keyframe.PtsTime, out var time) ? time : null;
            }
        }

        return null;
    }

    /// <summary>The packets of one stream over one read interval, each with its position and a hash of its bytes; null when unreadable.</summary>
    private async Task<List<FfprobePacket>?> JointPacketsAsync(string path, int stream, string interval, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || stream < 0)
        {
            return null;
        }

        var args = FfmpegArgs.ForFfprobe()
            .Raw(
                "-v", "error",
                "-select_streams", stream.ToString(CultureInfo.InvariantCulture),
                "-read_intervals", interval,
                "-show_entries", "packet=pts_time,flags,pos,data_hash",
                "-show_data_hash", "md5",
                "-print_format", "json")
            .WithPresentationTimes(path)
            .Input(path);

        try
        {
            return JsonDeserialize<FfprobePacketsRoot>(await _ffprobe.RunJsonAsync(args, ct).ConfigureAwait(false))?.Packets;
        }
        catch (Exception ex) when (ex is FfprobeException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when an ffprobe packet <c>flags</c> string marks a keyframe — i.e. it contains the
    /// <c>K</c> marker (e.g. <c>"K__"</c>, <c>"K_"</c>). <c>"___"</c>/<c>"__"</c>/null → false.
    /// Pure function; unit-testable.
    /// </summary>
    internal static bool IsKeyframeFlag(string? flags) =>
        !string.IsNullOrEmpty(flags) && flags.Contains('K', StringComparison.Ordinal);

    /// <inheritdoc />
    public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        if (keyframes.Count == 0)
        {
            throw new ArgumentException("Keyframe list is empty; nothing to snap to.", nameof(keyframes));
        }

        // Keyframes are expected sorted (GetKeyframesAsync returns sorted distinct), but do not
        // trust the caller — evaluate every candidate and keep the nearest, ties → earlier.
        var best = keyframes[0];
        var bestDist = Abs(best - requested);

        for (var i = 1; i < keyframes.Count; i++)
        {
            var candidate = keyframes[i];
            var dist = Abs(candidate - requested);

            // Strictly-less keeps the earliest candidate on a tie (we iterate ascending, but
            // guard against unsorted input by also preferring the earlier time on exact ties).
            if (dist < bestDist || (dist == bestDist && candidate < best))
            {
                best = candidate;
                bestDist = dist;
            }
        }

        return new KeyframeSnap(best, best - requested);
    }

    /// <inheritdoc />
    public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        if (keyframes.Count < 2)
        {
            return TimeSpan.Zero;
        }

        // Sort defensively so an unsorted caller still gets a sensible span-based average.
        var ordered = keyframes.OrderBy(k => k).ToList();
        var totalTicks = ordered[^1].Ticks - ordered[0].Ticks;
        var gaps = ordered.Count - 1;
        return TimeSpan.FromTicks(totalTicks / gaps);
    }

    private static StreamInfo MapStream(FfprobeStream s)
    {
        int? sampleRate = TryParseInt(s.SampleRate, out var sr) ? sr : null;
        TimeSpan? startTime = TryParseSeconds(s.StartTime, out var st) ? st : null;
        return new StreamInfo(
            Index: s.Index,
            CodecName: s.CodecName ?? "unknown",
            Type: s.CodecType ?? "unknown",
            Width: s.Width,
            Height: s.Height,
            PixFmt: s.PixFmt,
            SampleRate: sampleRate,
            Channels: s.Channels,
            TimeBase: s.TimeBase,
            AvgFrameRate: ParseFrameRate(s.AvgFrameRate),
            RFrameRate: ParseFrameRate(s.RFrameRate),
            StartTime: startTime,
            VideoDelay: s.HasBFrames,
            IsCoverPicture: s.Disposition is { AttachedPic: 1 },
            HasDolbyVision: s.SideData?.Any(d => d.Type?.StartsWith("DOVI", StringComparison.OrdinalIgnoreCase) == true) == true,
            HasAlpha: s.Tags?.Any(t => string.Equals(t.Key, "alpha_mode", StringComparison.OrdinalIgnoreCase) && t.Value == "1") == true,
            Profile: s.Profile,
            CodecTag: s.CodecTagString,
            Duration: TryParseSeconds(s.Duration, out var lasts) ? lasts : null);
    }

    /// <summary>
    /// Parse an ffprobe frame-rate rational (<c>"30000/1001"</c> → 29.97003, <c>"30/1"</c> → 30, a bare <c>"25"</c> →
    /// 25) to frames per second (T-219). Null when absent, <c>N/A</c>, unparsable, not finite, or with a zero or
    /// negative part — <c>"0/0"</c> is what ffprobe prints for an audio stream or an unknown rate.
    /// </summary>
    internal static double? ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "N/A")
        {
            return null;
        }

        double fps;
        var slash = raw.IndexOf('/');
        if (slash < 0)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out fps))
            {
                return null;
            }
        }
        else
        {
            if (!double.TryParse(raw.AsSpan(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
                || !double.TryParse(raw.AsSpan(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var den)
                || num <= 0
                || den <= 0)
            {
                return null;
            }

            fps = num / den;
        }

        return double.IsFinite(fps) && fps > 0 ? fps : null;
    }

    private static TimeSpan ResolveDuration(string? formatDuration, IReadOnlyList<TimeSpan> streamDurations)
    {
        if (TryParseSeconds(formatDuration, out var fmt))
        {
            return fmt;
        }

        // Fall back to the longest stream duration when the container lacks a format-level one.
        var longest = TimeSpan.Zero;
        foreach (var d in streamDurations)
        {
            if (d > longest)
            {
                longest = d;
            }
        }

        return longest;
    }

    private static string BuildCacheKey(string path)
    {
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        var mtime = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;
        return string.Create(CultureInfo.InvariantCulture, $"{full}|{mtime}|{length}");
    }

    /// <summary>
    /// <see cref="BuildCacheKey"/> that never throws (T-193): false when the file's metadata cannot be read — it was
    /// deleted after the caller's <see cref="File.Exists(string)"/> check, or the path cannot be resolved — so
    /// <see cref="ProbeAsync"/> keeps its never-throws-for-a-bad-file contract and probes uncached instead.
    /// </summary>
    internal static bool TryBuildCacheKey(string path, out string key)
    {
        try
        {
            key = BuildCacheKey(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            key = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// A time printed in seconds (<c>pts_time</c>: a decimal with six places) as a TimeSpan; false for absent, N/A, not a finite
    /// number, or an absurd time (T-350: a damaged file can state 1e30, and the probe must not throw for it). The limit is half
    /// of what a TimeSpan holds, so that two accepted times still add, such as a start and a duration.
    /// </summary>
    internal static bool TryParseSeconds(string? raw, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw) || raw == "N/A")
        {
            return false;
        }

        // The one comparison also turns NaN and the infinities away.
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && Math.Abs(seconds) < TimeSpan.MaxValue.TotalSeconds / 2)
        {
            value = TimeSpan.FromSeconds(seconds);
            return true;
        }

        return false;
    }

    private static bool TryParseInt(string? raw, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw) || raw == "N/A")
        {
            return false;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static TimeSpan Abs(TimeSpan t) => t < TimeSpan.Zero ? t.Negate() : t;

    private static T? JsonDeserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions);
}

/// <summary>Which internal scan path <see cref="MediaProbe.GetKeyframesAsync"/> used (T-031, T-194).</summary>
internal enum KeyframeScanPath
{
    /// <summary>No scan performed yet this instance.</summary>
    None = 0,

    /// <summary>
    /// The MP4/MOV sample table read by <see cref="IsoBmffKeyframeIndex"/> and checked by two short ffprobe packet windows (T-194).
    /// </summary>
    Index,

    /// <summary>Demux-level packet-flag scan of the whole file (the T-031 path; the fallback of the sample table).</summary>
    Packets,

    /// <summary>Decode-level <c>-skip_frame nokey</c> fallback.</summary>
    Frames,

    /// <summary>Read from the store of an earlier run (T-200): no ffprobe ran.</summary>
    Stored,

    /// <summary>
    /// The Matroska Cues read by <see cref="MatroskaKeyframeIndex"/> and checked by the same two ffprobe packet windows (T-369).
    /// </summary>
    Cues,
}
