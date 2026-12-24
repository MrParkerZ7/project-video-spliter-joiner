using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Profiles;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Thumbnails;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// Real-snap fake probe for the Bulk Cut VM tests (T-096). Snapping/GOP use the REAL nearest-keyframe
/// math (copied minimal) so validity/snap assertions exercise real logic. Duration + keyframes are
/// per-path scriptable; <see cref="GatedPaths"/> + <see cref="ScanGate"/> let a test hold keyframe
/// scans open to observe the bounded-scan throttle and the KeyframesReady run-gate.
/// </summary>
internal sealed class BulkFakeProbe : IMediaProbe
{
    private readonly object _lock = new();

    /// <summary>Per-path (duration, keyframes). Missing path ⇒ <see cref="DefaultDuration"/> / <see cref="DefaultKeyframes"/>.</summary>
    public Dictionary<string, (TimeSpan Duration, IReadOnlyList<TimeSpan> Keyframes)> ByPath { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Paths whose <see cref="ProbeAsync"/> returns a failure (⇒ LoadFailed row).</summary>
    public HashSet<string> FailProbePaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan DefaultDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The streams a successful probe reports (T-189). A Bulk row in Exact mode now reads its source's codecs to decide
    /// whether Exact can cut it (<c>SmartCutArgsBuilder.TryResolveEncoders</c>), so the fake reports what a real probe
    /// of a typical phone or camera MP4 reports — one H.264 video and one AAC audio stream — instead of no stream at
    /// all, which the real <c>MediaProbe</c> never returns (it fails a file with no stream). Per-path overrides go in
    /// <see cref="StreamsByPath"/> (<see cref="SetCodecs"/>).
    /// </summary>
    public static readonly IReadOnlyList<StreamInfo> DefaultVideoStreams =
        new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30") };

    /// <inheritdoc cref="DefaultVideoStreams"/>
    public static readonly IReadOnlyList<StreamInfo> DefaultAudioStreams =
        new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") };

    /// <summary>Per-path probed streams (T-189). Missing path ⇒ <see cref="DefaultVideoStreams"/> + <see cref="DefaultAudioStreams"/>.</summary>
    public Dictionary<string, (IReadOnlyList<StreamInfo> Video, IReadOnlyList<StreamInfo> Audio)> StreamsByPath { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Report <paramref name="videoCodec"/> (null = no video) and <paramref name="audioCodec"/> (null = no audio) for <paramref name="path"/>.</summary>
    public void SetCodecs(string path, string? videoCodec, string? audioCodec = "aac") =>
        StreamsByPath[path] = (
            videoCodec is null
                ? Array.Empty<StreamInfo>()
                : new[] { new StreamInfo(0, videoCodec, "video", 1920, 1080, "yuv420p", null, null, "1/30") },
            audioCodec is null
                ? Array.Empty<StreamInfo>()
                : new[] { new StreamInfo(1, audioCodec, "audio", null, null, null, 48000, 2, "1/48000") });

    /// <summary>Per-path format <c>start_time</c> (T-190). Missing path ⇒ zero, like an ordinary MP4.</summary>
    public Dictionary<string, TimeSpan> StartTimeByPath { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Report <paramref name="startTime"/> as the format <c>start_time</c> of <paramref name="path"/> (an MPEG-TS starts near 1.4 s).</summary>
    public void SetStartTime(string path, TimeSpan startTime) => StartTimeByPath[path] = startTime;

    /// <summary>Per-path container (ffprobe <c>format_name</c>, T-302). Missing path ⇒ <c>mp4</c>.</summary>
    public Dictionary<string, string> ContainerByPath { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Report <paramref name="container"/> as the container of <paramref name="path"/> (<c>mpegts</c> for a .ts).</summary>
    public void SetContainer(string path, string container) => ContainerByPath[path] = container;

    /// <summary>Per-path count of subtitle, data and cover-picture streams (T-238). Missing path ⇒ zero, like a plain video.</summary>
    public Dictionary<string, int> ExtraStreamsByPath { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Report <paramref name="count"/> streams besides picture and sound for <paramref name="path"/> (<c>MediaInfo.ExtraStreams</c>).</summary>
    public void SetExtraStreams(string path, int count) => ExtraStreamsByPath[path] = count;

    public IReadOnlyList<TimeSpan> DefaultKeyframes { get; set; } = Array.Empty<TimeSpan>();

    /// <summary>When a scan enters for a gated path it awaits this gate — set to hold scans open.</summary>
    public TaskCompletionSource ScanGate { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Paths whose keyframe scan blocks on <see cref="ScanGate"/> (empty ⇒ every scan is immediate).</summary>
    public HashSet<string> GatedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gate ALL paths (convenience for the concurrency test).</summary>
    public bool GateEverything { get; set; }

    public int CurrentScans { get; private set; }

    public int PeakScans { get; private set; }

    /// <summary>Cumulative count of <see cref="GetKeyframesAsync"/> calls (I26). Unlike
    /// <see cref="CurrentScans"/>/<see cref="PeakScans"/> — which track only LIVE concurrency (high-water)
    /// and fall back to 0 once a scan finishes — this monotonic counter detects a SERIAL re-scan fired
    /// after the keyframes are already loaded, so a drag can be proven to trigger zero additional scans.</summary>
    public int GetKeyframesCallCount { get; private set; }

    /// <summary>Register keyframes for a path spaced every <paramref name="stepSeconds"/> across <paramref name="duration"/>.</summary>
    public void SetUniform(string path, TimeSpan duration, double stepSeconds)
    {
        var kf = new List<TimeSpan>();
        for (var t = 0.0; t <= duration.TotalSeconds + 1e-6; t += stepSeconds)
        {
            kf.Add(TimeSpan.FromSeconds(Math.Round(t, 3)));
        }

        ByPath[path] = (duration, kf);
    }

    public void ReleaseScans() => ScanGate.TrySetResult();

    // T-253: per-path scan gates, so a test releases (or fails) ONE row's scan while the others stay open. A per-path gate
    // wins over GatedPaths / GateEverything for its path; everything else keeps working as before.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<TimeSpan>?>> _pathGates =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>T-253: hold the keyframe scan of <paramref name="path"/> (only) until <see cref="ReleaseScan"/> or <see cref="FailScan"/>.</summary>
    public void GateOnly(string path) =>
        _pathGates[path] = new TaskCompletionSource<IReadOnlyList<TimeSpan>?>(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>T-253: let the scan of <paramref name="path"/> land with its scripted keyframes.</summary>
    public void ReleaseScan(string path) => _pathGates[path].TrySetResult(null);

    /// <summary>T-253: make the scan of <paramref name="path"/> fail with <paramref name="ex"/> (the row falls back on identity snaps).</summary>
    public void FailScan(string path, Exception ex) => _pathGates[path].TrySetException(ex);

    public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (FailProbePaths.Contains(path))
        {
            return Task.FromResult(ProbeResult.Failure($"scripted probe failure for '{path}'"));
        }

        var duration = ByPath.TryGetValue(path, out var entry) ? entry.Duration : DefaultDuration;
        var (video, audio) = StreamsByPath.TryGetValue(path, out var streams)
            ? streams
            : (DefaultVideoStreams, DefaultAudioStreams);
        var format = ContainerByPath.TryGetValue(path, out var container) ? container : "mp4";
        if (format.Contains("matroska", StringComparison.OrdinalIgnoreCase))
        {
            video = video.Select(v => v with { TimeBase = "1/1000" }).ToList(); // a Matroska file counts in milliseconds
        }

        var info = new MediaInfo(duration, format, video, audio, StartTimeByPath.TryGetValue(path, out var startTime) ? startTime : TimeSpan.Zero,
            ExtraStreamsByPath.TryGetValue(path, out var extraStreams) ? extraStreams : 0);
        return Task.FromResult(ProbeResult.Success(info));
    }

    public async Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default)
    {
        lock (_lock)
        {
            GetKeyframesCallCount++;
            CurrentScans++;
            if (CurrentScans > PeakScans)
            {
                PeakScans = CurrentScans;
            }
        }

        try
        {
            if (_pathGates.TryGetValue(path, out var pathGate))
            {
                await pathGate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            else if (GateEverything || GatedPaths.Contains(path))
            {
                await ScanGate.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            return ByPath.TryGetValue(path, out var entry) ? entry.Keyframes : DefaultKeyframes;
        }
        finally
        {
            lock (_lock)
            {
                CurrentScans--;
            }
        }
    }

    public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested)
    {
        if (keyframes.Count == 0)
        {
            throw new ArgumentException("empty keyframes", nameof(keyframes));
        }

        var best = keyframes[0];
        var bestDist = Abs(best - requested);
        for (var i = 1; i < keyframes.Count; i++)
        {
            var dist = Abs(keyframes[i] - requested);
            if (dist < bestDist || (dist == bestDist && keyframes[i] < best))
            {
                best = keyframes[i];
                bestDist = dist;
            }
        }

        return new KeyframeSnap(best, best - requested);
    }

    public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes)
    {
        if (keyframes.Count < 2)
        {
            return TimeSpan.Zero;
        }

        var ordered = keyframes.OrderBy(k => k).ToList();
        return TimeSpan.FromTicks((ordered[^1].Ticks - ordered[0].Ticks) / (ordered.Count - 1));
    }

    private static TimeSpan Abs(TimeSpan t) => t < TimeSpan.Zero ? t.Negate() : t;
}

/// <summary>
/// Records the <c>items</c>/<c>options</c> it was handed, replays a scripted <see cref="BulkTrimProgress"/>
/// sequence, and returns a scripted <see cref="BatchResult"/> — the seam that proves
/// <see cref="BulkCutViewModel.RunBatchAsync"/> DELEGATES to <see cref="IBulkTrimEngine.RunAsync"/>.
/// </summary>
internal sealed class FakeBulkTrimEngine : IBulkTrimEngine
{
    public int CallCount { get; private set; }

    public IReadOnlyList<BulkTrimItem>? ReceivedItems { get; private set; }

    public BulkTrimOptions? ReceivedOptions { get; private set; }

    public IReadOnlyList<BulkTrimProgress> ProgressScript { get; set; } = Array.Empty<BulkTrimProgress>();

    /// <summary>Invoked at the start of a run (before the result is built) — a test uses it to cancel mid-run.</summary>
    public Action? BeforeReturn { get; set; }

    /// <summary>Builds the returned ledger; default = one <see cref="ItemOutcome.Done"/> per item.</summary>
    public Func<IReadOnlyList<BulkTrimItem>, CancellationToken, BatchResult>? ResultFactory { get; set; }

    /// <summary>
    /// T-253: when set, the run parks on it after the progress script and <see cref="BeforeReturn"/>, before the result —
    /// so a test can let posted progress apply while the batch is still running. Null keeps the synchronous return.
    /// </summary>
    public TaskCompletionSource? RunGate { get; set; }

    public Task<BatchResult> RunAsync(
        IReadOnlyList<BulkTrimItem> items,
        BulkTrimOptions options,
        IProgress<BulkTrimProgress>? progress = null,
        CancellationToken ct = default)
    {
        CallCount++;
        ReceivedItems = items;
        ReceivedOptions = options;

        foreach (var sample in ProgressScript)
        {
            progress?.Report(sample);
        }

        BeforeReturn?.Invoke();

        if (RunGate is { } gate)
        {
            return ResultAfterGateAsync(gate, items, ct);
        }

        var result = ResultFactory?.Invoke(items, ct) ?? AllDone(items);
        return Task.FromResult(result);
    }

    private async Task<BatchResult> ResultAfterGateAsync(TaskCompletionSource gate, IReadOnlyList<BulkTrimItem> items, CancellationToken ct)
    {
        await gate.Task.ConfigureAwait(false);
        return ResultFactory?.Invoke(items, ct) ?? AllDone(items);
    }

    /// <summary>Default all-Done ledger: output = each item's desired path, no error, no warnings.</summary>
    public static BatchResult AllDone(IReadOnlyList<BulkTrimItem> items)
    {
        var rows = items
            .Select(i => new BulkTrimItemResult(i, ItemOutcome.Done, i.DesiredOutputPath, null, Array.Empty<string>()))
            .ToList();
        return new BatchResult(BatchOutcome.Completed, rows);
    }
}

/// <summary>
/// An <see cref="ISplitEngine"/> that must NEVER be called: <see cref="RunBatchAsync"/> delegates the whole
/// batch to <see cref="IBulkTrimEngine"/>, so a direct <see cref="SplitAsync"/> here means the VM
/// re-implemented the loop. Records the fact (asserted false) and throws to make the misuse loud.
/// </summary>
internal sealed class ThrowingFakeSplitEngine : ISplitEngine
{
    public bool WasCalled { get; private set; }

    public Task<SplitResult> SplitAsync(
        SplitRequest req,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<OperationStatus>? status = null,
        IProgress<PartProgress>? partProgress = null)
    {
        WasCalled = true;
        throw new InvalidOperationException(
            "ISplitEngine.SplitAsync must not be called from the App VM — RunBatchAsync must delegate to IBulkTrimEngine.RunAsync.");
    }
}

/// <summary>
/// No-op-by-default thumbnail service (the per-row hover preview is a T-097 view concern). T-107 tests set
/// <see cref="ThumbnailFactory"/> to a func returning a REAL temp frame path so the auto-default capture can
/// be exercised; leaving it null keeps the original "returns null" behavior the T-096/T-097/T-103 tests rely on.
///
/// <para>T-108 additions (all opt-in, so existing tests are untouched): <see cref="Requests"/> records the
/// (path,time,width) of every grab so a test can assert WHICH snapped time was grabbed and how many times;
/// <see cref="Gate"/>, when set, makes each grab park until released so a test can observe how many grabs run
/// CONCURRENTLY (<see cref="PeakConcurrent"/>) to prove the batch concurrency bound.</para>
/// </summary>
internal sealed class FakeThumbnailService : IThumbnailService
{
    private readonly object _lock = new();

    /// <summary>Scriptable result for <see cref="GetThumbnailAsync"/> (inputPath, time, width) → path or null. Null func ⇒ always null.</summary>
    public Func<string, TimeSpan, int, string?>? ThumbnailFactory { get; set; }

    /// <summary>Number of <see cref="GetThumbnailAsync"/> calls — lets a test assert the auto-default grab actually fired.</summary>
    public int GetThumbnailCallCount { get; private set; }

    /// <summary>
    /// Every grab's (inputPath, time, width), in call order (T-108 — assert the snapped grab time). Since T-196 it holds BOTH kinds
    /// (bucketed and exact), so the counts and times the older tests assert are unchanged; <see cref="ExactRequests"/> and
    /// <see cref="BucketedRequests"/> say which method each came through (a fake must not hide the behaviour under test, T-179).
    /// </summary>
    public List<(string InputPath, TimeSpan Time, int Width)> Requests { get; } = new();

    /// <summary>The grabs that came through <see cref="GetExactThumbnailAsync"/> (T-196: chips, Save, Use current frame, the re-take).</summary>
    public List<(string InputPath, TimeSpan Time, int Width)> ExactRequests { get; } = new();

    /// <summary>The grabs that came through <see cref="GetThumbnailAsync"/> (the hover).</summary>
    public List<(string InputPath, TimeSpan Time, int Width)> BucketedRequests { get; } = new();

    /// <summary>When set, each grab awaits this gate before returning — hold it to observe concurrency, release to let grabs finish (T-108).</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Live count of in-flight grabs (T-108).</summary>
    public int CurrentConcurrent { get; private set; }

    /// <summary>High-water mark of concurrent grabs — asserts the batch concurrency bound (T-108).</summary>
    public int PeakConcurrent { get; private set; }

    private TaskCompletionSource? _reached;
    private int _reachedTarget;

    /// <summary>
    /// Completes once <paramref name="count"/> grabs are concurrently parked in this fake (T-159).
    ///
    /// <para>Replaces spinning on <see cref="CurrentConcurrent"/> against a wall-clock deadline. That
    /// pattern is a race, not a wait: on a loaded machine — a CI runner, or a local run right after a
    /// full build — the grabs simply had not arrived within the window yet, and the test failed for
    /// being early rather than for the bound being wrong. Signalled from inside the same lock that
    /// increments the counter, so there is no window between reaching the count and observing it.</para>
    /// </summary>
    public Task WhenConcurrentReaches(int count)
    {
        lock (_lock)
        {
            if (CurrentConcurrent >= count)
            {
                return Task.CompletedTask;
            }

            _reachedTarget = count;
            _reached ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _reached.Task;
        }
    }

    private TaskCompletionSource? _called;
    private int _calledTarget;

    /// <summary>
    /// Completes once <paramref name="count"/> grabs have been STARTED in total (T-159) — the drain-side
    /// counterpart to <see cref="WhenConcurrentReaches"/>, signalled from the same lock that increments
    /// <see cref="GetThumbnailCallCount"/>. Replaces a 2-second spin, which is the wait that was
    /// actually flaking: releasing a gate and giving eight queued grabs two wall-clock seconds to all
    /// arrive is a race against machine load, not an assertion about the code.
    /// </summary>
    public Task WhenCallCountReaches(int count)
    {
        lock (_lock)
        {
            if (GetThumbnailCallCount >= count)
            {
                return Task.CompletedTask;
            }

            _calledTarget = count;
            _called ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _called.Task;
        }
    }

    public Task<string?> GetThumbnailAsync(string inputPath, TimeSpan time, int width, CancellationToken ct) =>
        RecordAsync(inputPath, time, width, exact: false, ct);

    public Task<string?> GetExactThumbnailAsync(string inputPath, TimeSpan time, int width, CancellationToken ct) =>
        RecordAsync(inputPath, time, width, exact: true, ct);

    private async Task<string?> RecordAsync(string inputPath, TimeSpan time, int width, bool exact, CancellationToken ct)
    {
        TaskCompletionSource? gate;
        lock (_lock)
        {
            GetThumbnailCallCount++;
            Requests.Add((inputPath, time, width));
            (exact ? ExactRequests : BucketedRequests).Add((inputPath, time, width));
            CurrentConcurrent++;
            if (CurrentConcurrent > PeakConcurrent)
            {
                PeakConcurrent = CurrentConcurrent;
            }

            if (_reached is not null && CurrentConcurrent >= _reachedTarget)
            {
                _reached.TrySetResult();
            }

            if (_called is not null && GetThumbnailCallCount >= _calledTarget)
            {
                _called.TrySetResult();
            }

            gate = Gate;
        }

        try
        {
            if (gate is not null)
            {
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            return ThumbnailFactory?.Invoke(inputPath, time, width);
        }
        finally
        {
            lock (_lock)
            {
                CurrentConcurrent--;
            }
        }
    }

    public void Clear(string inputPath)
    {
    }

    public void ClearAll()
    {
    }
}

/// <summary>In-memory settings (no disk I/O) for the VM tests.</summary>
internal sealed class FakeSettings : IAppSettings
{
    private readonly List<CutProfile> _cutProfiles = new();

    public string? LastInputDir { get; set; }

    public string? LastOutputDir { get; set; }

    public LayoutMode LayoutMode { get; set; }

    public double? HorizontalSplitRatio { get; set; }

    public double? VerticalSplitRatio { get; set; }

    public AppTab? LastTab { get; set; }


    // T-282: the two destructive flags log each write in order, so a test can pin that a stored bin-on is
    // cleared BEFORE the auto-delete flag is written (a crash between the two writes must not leave
    // auto-delete-off beside bin-on).  Writes made while a test builds its starting file are cleared by the test.
    private bool? _bulkAutoDeleteOriginals;
    private bool? _bulkAutoEmptyRecycleBin;
    public List<string> DestructiveWrites { get; } = new();
    public bool? BulkAutoDeleteOriginals { get => _bulkAutoDeleteOriginals; set { _bulkAutoDeleteOriginals = value; DestructiveWrites.Add("AutoDelete=" + value); } }
    public bool? BulkAutoEmptyRecycleBin { get => _bulkAutoEmptyRecycleBin; set { _bulkAutoEmptyRecycleBin = value; DestructiveWrites.Add("Bin=" + value); } }
    public bool? BulkAutoClearAfterRun { get; set; }

    // T-252: the Profiles card's remembered fold counts its writes (the T-186 pattern below), so a test can prove
    // that building the view-model, or setting the value it already holds, writes nothing.
    private bool? _bulkProfilesExpanded;

    public bool? BulkProfilesExpanded { get => _bulkProfilesExpanded; set { _bulkProfilesExpanded = value; ProfilesExpandedWrites++; } }

    /// <summary>T-252 — how many times <see cref="BulkProfilesExpanded"/> was written.</summary>
    public int ProfilesExpandedWrites { get; private set; }

    // T-186: the three remembered footer options count their writes, so a test can prove that building the view-model
    // (a restore) writes none of them back.
    private bool? _bulkOverwrite;
    private bool? _bulkExactCut;
    private bool? _bulkReplaceOriginals;

    public bool? BulkOverwrite { get => _bulkOverwrite; set { _bulkOverwrite = value; FooterOptionWrites++; } }

    public bool? BulkExactCut { get => _bulkExactCut; set { _bulkExactCut = value; FooterOptionWrites++; } }

    public bool? BulkReplaceOriginals { get => _bulkReplaceOriginals; set { _bulkReplaceOriginals = value; FooterOptionWrites++; } }

    /// <summary>T-186 — how many times any of the three remembered footer options was written.</summary>
    public int FooterOptionWrites { get; private set; }

    public bool? SplitAutoDeleteSource { get; set; }

    public bool? SplitAutoEmptyRecycleBin { get; set; }


    public double? BulkHorizontalSplitRatio { get; set; }

    public double? BulkVerticalSplitRatio { get; set; }

    public IReadOnlyList<CutProfile> CutProfiles => _cutProfiles;

    /// <summary>
    /// T-313 — how many times a profile was written or deleted. Records compare by value, so an identical re-save
    /// would otherwise be invisible: a test that says "this writes nothing" reads this counter, not the list.
    /// </summary>
    public int ProfileWrites { get; private set; }

    // T-333: the history goes through the real rule, CutProfileHistory.Keep, so the fake cannot drift from it.
    private readonly Dictionary<string, IReadOnlyList<CutProfileVersion>> _histories = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>T-333 — the clock a kept version is stamped with.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => new DateTimeOffset(2026, 12, 23, 10, 40, 0, TimeSpan.Zero);

    public IReadOnlyList<CutProfileVersion> ProfileHistory(string name) =>
        !string.IsNullOrWhiteSpace(name) && _histories.TryGetValue(name, out var history)
            ? history
            : Array.Empty<CutProfileVersion>();

    public void SaveProfile(CutProfile profile) => SaveProfile(profile, sameEdit: false);

    public void SaveProfile(CutProfile profile, bool sameEdit)
    {
        ProfileWrites++;
        var index = _cutProfiles.FindIndex(
            p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            if (!sameEdit)
            {
                Keep(_cutProfiles[index], profile);
            }

            _cutProfiles[index] = profile;
        }
        else
        {
            _cutProfiles.Add(profile);
        }
    }

    private void Keep(CutProfile replaced, CutProfile next)
    {
        var history = CutProfileHistory.Keep(ProfileHistory(replaced.Name), replaced, next, Now());
        if (history.Count > 0)
        {
            _histories[replaced.Name] = history;
        }
    }

    public void DeleteProfile(string name)
    {
        ProfileWrites++;
        _cutProfiles.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        _histories.Remove(name);
    }

    /// <summary>T-314 — when set, its answer replaces the list's: the refusal the real settings give after the carry.</summary>
    public Func<string, CutProfile, bool>? RenameOverride { get; set; }

    public bool RenameProfile(string currentName, CutProfile renamed)
    {
        if (RenameOverride is { } answer)
        {
            return answer(currentName, renamed);
        }

        var index = _cutProfiles.FindIndex(p => string.Equals(p.Name, currentName, StringComparison.OrdinalIgnoreCase));
        var taken = _cutProfiles.FindIndex(p => string.Equals(p.Name, renamed.Name, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || (taken >= 0 && taken != index))
        {
            return false; // nothing written, so nothing counted
        }

        ProfileWrites++;
        var current = _cutProfiles[index];
        Keep(current, renamed);
        if (_histories.Remove(current.Name, out var history))
        {
            _histories[renamed.Name] = history;
        }

        _cutProfiles[index] = renamed;
        return true;
    }

    /// <summary>T-316 — how many moves changed the order (one per write the real settings would make).</summary>
    public int ProfileMoves { get; private set; }

    public bool MoveProfile(string name, int toIndex)
    {
        var from = _cutProfiles.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (from < 0)
        {
            return false;
        }

        var to = Math.Clamp(toIndex, 0, _cutProfiles.Count - 1);
        if (to == from)
        {
            return false;
        }

        var profile = _cutProfiles[from];
        _cutProfiles.RemoveAt(from);
        _cutProfiles.Insert(to, profile);
        ProfileMoves++;
        return true;
    }
}

/// <summary>
/// T-223 / T-253: the Bulk fake probe plus the frame question, scripted (moved here from OpenGopRowTests so the run-while-scanning
/// tests share it): the answer per keyframe time (true when not listed), and an optional gate.
/// </summary>
internal sealed class BulkIdrProbe : IMediaProbe, IVideoFrameProbe, ISeekLandingProbe
{
    public Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default) =>
        Task.FromResult<KeyframeEdge?>(null);

    public Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default) =>
        Task.FromResult<bool?>(null);

    public BulkFakeProbe Inner { get; } = new();

    /// <summary>Where a seek aimed at a time lands (T-352); by default on the aim, as a good seek index does.</summary>
    public Func<TimeSpan, TimeSpan?> Landing { get; set; } = aim => aim;

    public Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default) => Task.FromResult(Landing(aim));

    public Task<EndTrimBound?> GetEndTrimBoundAsync(
        string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default) =>
        Task.FromResult<EndTrimBound?>(null);

    /// <summary>The answer for a keyframe time; a time not listed is an IDR (true).</summary>
    public Dictionary<TimeSpan, bool?> Answers { get; } = new();

    /// <summary>When set, the next answers wait for it - the row must read as before until it is released.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public List<TimeSpan> Asked { get; } = new();

    public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => Inner.ProbeAsync(path, ct);

    public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => Inner.GetKeyframesAsync(path, ct);

    public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => Inner.SnapToNearestKeyframe(keyframes, requested);

    public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => Inner.AverageGop(keyframes);

    public Task<TimeSpan?> FirstVideoFrameAtOrAfterAsync(string path, TimeSpan time, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(time);

    public Task<IReadOnlyList<TimeSpan>?> GetVideoFrameTimesAsync(string path, TimeSpan from, TimeSpan to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TimeSpan>?>(null);

    public async Task<bool?> IsIdrKeyframeAsync(string path, TimeSpan keyframeTime, CancellationToken ct = default)
    {
        Asked.Add(keyframeTime);
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        return Answers.TryGetValue(keyframeTime, out var answer) ? answer : true;
    }
}

/// <summary>
/// T-253: a single-threaded synchronization context standing in for the WPF dispatcher, for the tests of a Bulk Cut run
/// that waits for its scans. The row's scan, its keyframe-kind answer and the run's wake all post their continuations
/// here, so the test decides exactly when each runs. Modelled on the blocking pump of
/// <c>SplitViewModelNonBlockingLoadTests</c> and the guarded uninstall of <c>BulkCutViewModelDebouncedPreviewTests</c>.
/// <para>A test that installs it never awaits an unfinished task while it is installed: it starts the work and runs the
/// pump. Every deadline is a deadlock guard, not a timing assertion (T-137).</para>
/// </summary>
internal sealed class BulkPumpContext : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    private BulkPumpContext()
    {
    }

    /// <summary>The deadline every waiting test uses: long enough never to fire on a healthy run.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>Install a new pump on the current thread (uninstalled by <see cref="Dispose"/>).</summary>
    public static BulkPumpContext Install()
    {
        var pump = new BulkPumpContext();
        SetSynchronizationContext(pump);
        return pump;
    }

    /// <summary>How many posted items are waiting to run.</summary>
    public int Queued => _queue.Count;

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public override void Send(SendOrPostCallback d, object? state) => d(state);

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>Run posted items, blocking up to 50 ms for each, until <paramref name="done"/> holds; throws past the deadline.</summary>
    public void RunUntil(Func<bool> done, TimeSpan deadline)
    {
        var until = DateTime.UtcNow + deadline;
        while (!done())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("BulkPumpContext.RunUntil: the condition did not hold before the deadline.");
            }

            if (_queue.TryTake(out var item, TimeSpan.FromMilliseconds(50)))
            {
                item.Callback(item.State);
            }
        }
    }

    /// <summary>Run exactly one posted item, waiting for it up to the deadline.</summary>
    public void RunOne(TimeSpan deadline)
    {
        if (!_queue.TryTake(out var item, deadline))
        {
            throw new TimeoutException("BulkPumpContext.RunOne: nothing was posted before the deadline.");
        }

        item.Callback(item.State);
    }

    /// <summary>Block, running nothing, until at least <paramref name="count"/> items are queued.</summary>
    public void WaitUntilQueued(int count, TimeSpan deadline)
    {
        var until = DateTime.UtcNow + deadline;
        while (_queue.Count < count)
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("BulkPumpContext.WaitUntilQueued: the items were not posted before the deadline.");
            }

            Thread.Sleep(1);
        }
    }

    /// <summary>Run what is queued now, and whatever those post in turn, until the queue is empty.</summary>
    public void DrainToEmpty()
    {
        while (_queue.TryTake(out var item))
        {
            item.Callback(item.State);
        }
    }

    /// <summary>
    /// Uninstall THIS pump, and only this pump: where the context the thread holds is no longer this one (xUnit restored its
    /// own), clearing it would tear out someone else's. The queue is never disposed, so a late post from the thread pool
    /// after the test ends lands in it harmlessly instead of throwing on a pool thread.
    /// </summary>
    public void Dispose()
    {
        if (ReferenceEquals(Current, this))
        {
            SetSynchronizationContext(null);
        }
    }
}

// T-288: moved here from BulkCutViewModelDebouncedPreviewTests so the seek-on-selection tests drive the same open.
// ---- Pumpable single-threaded sync context (drains the marshalled-back open continuation) -

internal sealed class PumpContext : SynchronizationContext, IDisposable
{
    private readonly ConcurrentQueue<(SendOrPostCallback D, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

    public override void Send(SendOrPostCallback d, object? state) => d(state);

    public int Drain()
    {
        var ran = 0;
        while (_queue.TryDequeue(out var item))
        {
            item.D(item.State);
            ran++;
        }

        return ran;
    }

    /// <summary>Drain until the queue is empty (continuations that post more continuations are picked up).</summary>
    public void DrainToEmpty()
    {
        while (Drain() > 0)
        {
        }
    }

    /// <summary>
    /// Uninstall this pump from the current thread (T-148).
    ///
    /// <para>The clear lives in the scope that INSTALLED the context - a <c>using</c> in the test body -
    /// rather than in a teardown on the test class. xUnit wraps each test method in its own
    /// <c>AsyncTestSyncContext</c> and restores the pre-test ambient context in a <c>finally</c> that runs
    /// BEFORE the class is disposed, so a class-level teardown would only ever observe the
    /// already-restored context and could never clear this pump.</para>
    ///
    /// <para>Clears to <c>null</c> - a pooled thread's natural state - rather than restoring the prior
    /// value, because every suite that needs a context installs its own.</para>
    /// </summary>
    /// <summary>
    /// Uninstall THIS pump, and only this pump.
    ///
    /// <para>The guard matters. At the sites where the pump is installed inside an <c>async</c>
    /// helper, <c>AsyncTaskMethodBuilder.Start</c> has already restored the caller's context by the
    /// time this runs — so the current context is xUnit's own per-test one, not the pump. An
    /// unguarded <c>SetSynchronizationContext(null)</c> there would tear out xUnit's context rather
    /// than ours: harmless in every observed run, but it is the exact action this suite declines to
    /// take against the other suites' contexts, and code that contradicts its own rationale is a
    /// trap for whoever reads it next.</para>
    /// </summary>
    public void Dispose()
    {
        if (ReferenceEquals(SynchronizationContext.Current, this))
        {
            SynchronizationContext.SetSynchronizationContext(null);
        }
    }
}

// ---- Controllable debounce seam (parks each open in the debounce window until released) ---

/// <summary>
/// A gated debounce seam: each open's debounce await parks on a fresh <see cref="TaskCompletionSource"/>
/// until <see cref="ReleaseAll"/>, so a request can be left "in the debounce window" while a newer
/// selection supersedes it — exactly the coalesce race. A cancel faults the wait (latest-wins), so a
/// superseded / cleared / run-preempted open never proceeds to <see cref="IMediaPlayer.Open"/>.
/// </summary>
internal sealed class GatedDelay
{
    private readonly List<TaskCompletionSource> _gates = new();

    public Func<TimeSpan, CancellationToken, Task> Func => Wait;

    public int Count => _gates.Count;

    private Task Wait(TimeSpan _, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource();
        _gates.Add(tcs);
        ct.Register(() => tcs.TrySetCanceled(ct));
        return tcs.Task;
    }

    public void ReleaseAll()
    {
        foreach (var g in _gates)
        {
            g.TrySetResult();
        }
    }
}

/// <summary>
/// T-288: a preview player the seek-on-selection tests drive at the <see cref="VideoSplitJoiner.App.Media.IMediaPlayer"/> seam.
/// It records every open and every seek (<c>PlayerViewModel.Scrub</c> reaches it as <c>Seek</c>), becomes ready on
/// <see cref="MakeReady"/> (the decoder's duration arriving) or, when <see cref="ReadyOnOpen"/> is set, synchronously inside
/// <c>Open</c> — the shape of a fake that raises ready before <c>Open</c> returns — and can raise a failed open.
/// </summary>
internal sealed class SeekRecordingPlayer : VideoSplitJoiner.App.Media.IMediaPlayer
{
    public List<string> Opened { get; } = new();

    public List<TimeSpan> Seeks { get; } = new();

    /// <summary>Called inside <c>Seek</c>, so a test can read the view model's state at the moment the seek is sent.</summary>
    public Action<TimeSpan>? OnSeek { get; set; }

    /// <summary>When set, <c>Open</c> raises the duration at once, before it returns.</summary>
    public TimeSpan? ReadyOnOpen { get; set; }

    public TimeSpan Position { get; set; }

    public TimeSpan? Duration { get; private set; }

    public bool IsPlaying { get; private set; }

    public double Volume { get; set; } = 1.0;

    public bool IsMuted { get; set; }

    public double SpeedRatio { get; set; } = 1.0;

    /// <summary>The decoder's duration arrives: the shared player turns ready (raised again, it models a corrected duration).</summary>
    public void MakeReady(TimeSpan duration)
    {
        Duration = duration;
        DurationAvailable?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The open failed (a file that cannot be previewed).</summary>
    public void RaiseFailed(string reason) => Failed?.Invoke(this, reason);

    public void Open(string path)
    {
        Opened.Add(path);
        IsPlaying = false;
        Duration = null;
        if (ReadyOnOpen is { } d)
        {
            MakeReady(d);
        }
    }

    public void Play() => IsPlaying = true;

    public void Pause() => IsPlaying = false;

    public void Stop()
    {
        IsPlaying = false;
        Position = TimeSpan.Zero;
    }

    public void Seek(TimeSpan t)
    {
        Seeks.Add(t);
        Position = t;
        OnSeek?.Invoke(t);
    }

    public void Unload()
    {
        Duration = null;
        IsPlaying = false;
        Position = TimeSpan.Zero;
    }

    public void StepFrame(int direction)
    {
    }

#pragma warning disable CS0067 // Raised by the real player; the recorder raises only what a test asks for.
    public event EventHandler? PositionChanged;

    public event EventHandler? Seeked;

    public event EventHandler? DurationAvailable;

    public event EventHandler? Ended;

    public event EventHandler<string>? Failed;
#pragma warning restore CS0067
}
