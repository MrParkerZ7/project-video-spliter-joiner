using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Unosquare.FFME;
using Unosquare.FFME.Common;
using VideoSplitJoiner.Core.Errors;
using IHeadKeyframeProbe = VideoSplitJoiner.Core.Media.IHeadKeyframeProbe;
using IReadLengthProbe = VideoSplitJoiner.Core.Media.IReadLengthProbe;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// FFME-backed <see cref="IMediaPlayer"/> that wraps an <see cref="Unosquare.FFME.MediaElement"/>
/// living in the view. FFME decodes through ffmpeg, so it plays formats WPF's native
/// <c>MediaElement</c> could not (HEVC, many container/codec combos). The element is handed in
/// (ctor or <see cref="Attach"/>) with <c>LoadedBehavior=Manual</c> and <c>ScrubbingEnabled=true</c>
/// so this class fully drives transport and Open shows the first frame without auto-playing.
/// </summary>
/// <remarks>
/// FFME's transport methods are asynchronous (they return awaitables). The <see cref="IMediaPlayer"/>
/// surface is synchronous, so each call is adapted fire-and-forget: the awaitable is observed on a
/// continuation that routes any exception to <see cref="Failed"/>. FFME raises
/// <see cref="Unosquare.FFME.MediaElement.PositionChanged"/> natively, so — unlike the retired
/// WPF <c>MediaElementPlayer</c> — there is no <c>DispatcherTimer</c>. This impl is thin WPF plumbing
/// and cannot run headlessly, so it is NOT unit-tested; it only has to compile. Playback is verified
/// live on a real desktop via <c>app-run</c>. The decisions it takes are in WPF-free classes that are
/// tested: <see cref="MediaOpenGate"/>, <see cref="MediaOpenSender"/>, <see cref="MediaCloseSender"/>, <see cref="PreviewTimeline"/>.
/// </remarks>
public sealed class FfmeMediaPlayer : IMediaPlayer, IReopenTarget
{
    /// <summary>
    /// Cap the on-screen preview to ~1080p tall (T-024). A 4K source is decoded/rendered at this
    /// height so the WPF UI thread is not saturated pushing 3840×2160 BGRA frames every tick; the
    /// split still runs at full source resolution (it is <c>-c copy</c>, never decoded).
    /// </summary>
    private const int MaxPreviewHeight = 1080;

    // T-380: past this the length read is taking long enough for the file before it to be heard playing on.
    private static readonly TimeSpan LongLengthRead = TimeSpan.FromMilliseconds(150);

    private MediaElement? _element;
    private bool _isPlaying;

    // T-284: the preview's time axis, which is longer than FFME's on a file whose sound outlasts its picture.
    private readonly PreviewTimeline _timeline = new();

    // T-284/T-300: FFME refuses or drops a command sent while another is pending, so each waits its turn. _source counts
    // opens and unloads: a command that waited is dropped when its file is gone.
    private readonly TransportOrder _order = new();
    private int _source;

    // T-284: where the element is to go. Seeks waiting on one pause are all released together and FFME may run them in any
    // order, so each sends the newest target, not its own.
    private TimeSpan _latestTarget;

    // T-312: counts seeks, so that the asking for a last frame stops once a newer one is asked.
    private int _seekTurn;

    // T-322: the position reported while the picture is made anew, so that the seek away from it is not seen on the screen.
    // Every command the user gives takes it back.
    private TimeSpan? _shown;

    // T-325: the frame on screen, in the element's own timestamps. Written on FFME's rendering thread.
    private volatile ShownFrame? _frameShown;

    // T-322: counts stops. A stop releases the timeline, which the seek back of a picture being made anew must not take again.
    private int _stopTurn;

    // T-305: FFME cannot reach the first keyframe interval of a transport or program stream by itself. The index of an open
    // is kept by that open's own MediaInfo, so a superseded open's is never taken for the newer one's.
    private readonly PreviewHeadSeek _head = new();
    private readonly ConditionalWeakTable<MediaInfo, HeadSeekIndex> _headIndexes = new();
    private readonly IHeadKeyframeProbe? _keyframes;
    private string? _path;

    // T-380: the length of the file being opened where its header cannot state it (an AVI never finished), else null.
    private readonly IReadLengthProbe? _lengths;
    private TimeSpan? _readLength;

    // T-198: cancelled when the file is replaced or unloaded, so that the wait for its keyframes does not keep their scan running.
    private CancellationTokenSource _sourceGone = new();

    // T-132: the stream backing a Uri-less open. Once replaced or unloaded it goes to the close sender, which releases it.
    private FileMediaInputStream? _inputStream;

    // ---- Close→Open lifecycle guard (T-080) -------------------------------------------------
    // FFME's Open/Close are async commands. Calling Open() while a prior Close() (or Open()) is
    // still in flight — the element is IsClosing / IsOpening / IsChanging — is a known NATIVE crash
    // spot (AccessViolation that bypasses managed handlers). The reproduction is: split → Clear
    // (fire-and-forget Close) → immediately drag a new video (Open) before the close settled.
    //
    // The guard (MediaReopenGuard, WPF-free + unit-tested) sequences it: every Open registers a
    // lifecycle generation and awaits this element out of any transitional state (via IReopenTarget,
    // implemented below) before issuing _element.Open(...). A newer Open/Unload supersedes an older
    // pending open. This class feeds the element's state; the guard owns the decision.
    private readonly MediaReopenGuard _reopenGuard;

    // T-288: the two decisions taken around an open (report only the newest open's MediaOpened; hold a seek until FFME
    // raises MediaReady). WPF-free and unit-tested as MediaOpenGate; this class feeds it the element's events.
    private readonly MediaOpenGate _openGate;

    // T-289: sends each open and sends a refused one again. WPF-free and unit-tested as MediaOpenSender.
    private readonly MediaOpenSender _openSender;

    // T-290: sends each Unload's Close, sends a refused one again, and releases a stream once the element has let go of it.
    private readonly MediaCloseSender _closeSender;

    /// <summary>
    /// Create an unattached player; call <see cref="Attach"/> once the element exists. <paramref name="keyframes"/> says where
    /// a transport or program stream's first keyframe interval ends (T-305); without it only the first seconds are handled.
    /// <paramref name="lengths"/> says how long a file is whose header cannot (T-380); without it such a file has no timeline.
    /// </summary>
    public FfmeMediaPlayer(IHeadKeyframeProbe? keyframes = null, IReadLengthProbe? lengths = null)
    {
        _keyframes = keyframes;
        _lengths = lengths;
        _reopenGuard = new MediaReopenGuard(this);
        _openGate = new MediaOpenGate(_reopenGuard);
        _openSender = new MediaOpenSender(
            _openGate,
            _reopenGuard,
            delay: Task.Delay,
            failureCount: () => _openGate.FailureCount,
            fail: RaiseFailed);
        _closeSender = new MediaCloseSender(_reopenGuard, delay: Task.Delay, holdsMedia: HoldsMedia, fail: RaiseFailed);
    }

    /// <summary>Create a player already bound to <paramref name="element"/>.</summary>
    public FfmeMediaPlayer(MediaElement element, IHeadKeyframeProbe? keyframes = null, IReadLengthProbe? lengths = null)
        : this(keyframes, lengths)
    {
        Attach(element);
    }

    /// <summary>
    /// Bind this player to the view's FFME <see cref="MediaElement"/>. Forces manual/scrubbing mode
    /// (so Open shows the first frame without playing) and hooks the media events. Safe to call once;
    /// re-attaching swaps the element.
    /// </summary>
    public void Attach(MediaElement element)
    {
        ArgumentNullException.ThrowIfNull(element);

        Detach();

        _element = element;
        // Manual playback state = FFME does not auto-play on Open; scrubbing shows the first frame.
        _element.LoadedBehavior = MediaPlaybackState.Manual;
        _element.UnloadedBehavior = MediaPlaybackState.Manual;
        _element.ScrubbingEnabled = true;

        // Pre-open hook (T-024): configure hardware decoding + a downscaled preview filter before
        // FFME opens the stream. MediaOpening carries e.Options (a MediaOptions) and e.Info (the
        // probed MediaInfo with per-stream pixel dimensions).
        _element.MediaOpening += OnMediaOpening;
        _element.MediaOpened += OnMediaOpened;
        _element.MediaReady += OnMediaReady;
        _element.MediaEnded += OnMediaEnded;
        _element.MediaFailed += OnMediaFailed;
        _element.PositionChanged += OnPositionChanged;
        _element.RenderingVideo += OnRenderingVideo;
    }

    private void Detach()
    {
        if (_element is not null)
        {
            // T-080: supersede any pending open bound to the outgoing element so a stale settle-then-
            // open can never fire against a swapped/detached element.
            _reopenGuard.NotifySuperseded();
            _openGate.Reset();

            _element.MediaOpening -= OnMediaOpening;
            _element.MediaOpened -= OnMediaOpened;
            _element.MediaReady -= OnMediaReady;
            _element.MediaEnded -= OnMediaEnded;
            _element.MediaFailed -= OnMediaFailed;
            _element.PositionChanged -= OnPositionChanged;
            _element.RenderingVideo -= OnRenderingVideo;
        }
    }

    public TimeSpan Position
    {
        get => _shown ?? _timeline.Position(_element?.ActualPosition ?? _element?.Position ?? TimeSpan.Zero);
        set => Seek(value);
    }

    public TimeSpan? Duration => _timeline.Duration;

    public TimeSpan? PictureEnd => _timeline.PictureEnd;

    public TimeSpan? LastFrameAt => _timeline.LastFrameAt;

    public bool IsPlaying => _isPlaying;

    /// <summary>FFME's own end-of-media flag, ignored while a command that moves away from the end has not run (T-299).</summary>
    public bool HasEnded => _element?.HasMediaEnded == true && !_order.IsPending;

    /// <summary>
    /// Output volume 0..1, mapped to FFME's <see cref="MediaElement.Volume"/> (a double
    /// DependencyProperty). Unlike the transport calls, this is a plain synchronous property set on
    /// the control — no <see cref="Run"/> adaption needed. Null-guarded like every other member; the
    /// getter returns 1.0 (full) before an element is attached.
    /// </summary>
    public double Volume
    {
        get => _element?.Volume ?? 1.0;
        set
        {
            if (_element is not null)
            {
                _element.Volume = value;
            }
        }
    }

    /// <summary>Mute flag, mapped to FFME's <see cref="MediaElement.IsMuted"/> (a bool DependencyProperty).</summary>
    public bool IsMuted
    {
        get => _element?.IsMuted ?? false;
        set
        {
            if (_element is not null)
            {
                _element.IsMuted = value;
            }
        }
    }

    /// <summary>Playback speed, mapped to FFME's <see cref="MediaElement.SpeedRatio"/> (a double DependencyProperty).</summary>
    public double SpeedRatio
    {
        get => _element?.SpeedRatio ?? 1.0;
        set
        {
            if (_element is not null)
            {
                _element.SpeedRatio = value;
            }
        }
    }

    public event EventHandler? PositionChanged;

    public event EventHandler? Seeked;

    public event EventHandler? DurationAvailable;

    public event EventHandler? Ended;

    public event EventHandler<string>? Failed;

    public void Open(string path)
    {
        if (_element is null || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _isPlaying = false;
        ForgetSource();
        _path = path;

        // T-080: register this open with the lifecycle guard (superseding any earlier pending open),
        // then sequence Close→Open safely — the actual _element.Open(...) runs only once the element
        // has left any transitional (IsClosing/IsOpening/IsChanging) state. This is the crash fix: a
        // fresh Open right after Clear's fire-and-forget Close must not hit the element mid-close.
        var gen = _reopenGuard.RequestOpen();
        _ = OpenWhenSettledAsync(path, gen);
    }

    /// <summary>
    /// Open <paramref name="path"/> once the lifecycle guard reports the element is settled (T-080).
    /// The guard awaits the element out of any transitional state — a prior <see cref="Unload"/>'s
    /// async Close, or an in-flight Open — on the UI dispatcher so the thread is never blocked. A
    /// newer <see cref="Open"/> / <see cref="Unload"/> supersedes this request (it drops without
    /// opening); a settle timeout surfaces a friendly failure rather than risk the native
    /// Open-while-closing crash. Any managed fault is routed to <see cref="Failed"/>, mirroring
    /// <see cref="Run"/>.
    /// </summary>
    private async Task OpenWhenSettledAsync(string path, long gen)
    {
        try
        {
            // Before the wait for the element, so that a newer open or an unload meanwhile still supersedes this one.
            var readLength = await ReadLengthAsync(path).ConfigureAwait(true);
            var decision = await _reopenGuard.WaitUntilReopenableAsync(gen).ConfigureAwait(true);

            switch (decision)
            {
                case ReopenDecision.Superseded:
                    // A newer Open/Unload now owns the element → drop this stale open silently.
                    return;

                case ReopenDecision.Timeout:
                    // The prior close never settled → opening is unsafe. Surface a recoverable failure.
                    RaiseFailed(MediaOpenSender.StillClosingMessage);
                    return;

                case ReopenDecision.Open:
                    if (_element is null)
                    {
                        return;
                    }

                    _readLength = readLength;   // T-380: of the open sent now, whose MediaOpened the gate reports

                    // T-131: a UNC path whose SERVER NAME is not a legal URI hostname (a space, as on
                    // many consumer NAS boxes) makes new Uri throw, and the catch below used to surface
                    // .NET's "Invalid URI: The hostname could not be parsed." verbatim. Decide first, and
                    // explain the refusal in terms the user can act on.
                    if (!MediaSourceUri.TryCreate(path, out var source) || source is null)
                    {
                        // T-132: the path cannot be a Uri (a share whose server name holds a space), so
                        // address the file directly through FFME's stream entry point instead. Only this
                        // branch is new behaviour -- every path that already opened still takes Open(Uri).
                        if (TryOpenAsStream(path, gen))
                        {
                            return;
                        }

                        // Still unopenable: record it (the original failure logged nothing, which is why
                        // diagnosing it needed a from-scratch reproduction) and explain it.
                        TryLogRefusal(path);
                        RaiseFailed(MediaSourceUri.ExplainRefusal(path));
                        return;
                    }

                    // LoadedBehavior=Manual means Open loads + shows the first frame without playing;
                    // the MediaOpened event then supplies the duration. T-288: tell the gate which open this is
                    // first, so the late MediaOpened of a superseded one is never mistaken for it.
                    RetireStream();
                    _openGate.Sent(gen, source);
                    SendOpen(gen, () => _element!.Open(source));
                    return;
            }
        }
        catch (Exception ex)
        {
            RaiseFailed(ex.Message);
        }
    }

    // T-380: null for every file whose header is to be trusted, for one replaced while it was asked about, and when it cannot be said:
    // the preview then opens as before. A long read (a large unfinished file not probed yet) pauses the file before it meanwhile.
    private async Task<TimeSpan?> ReadLengthAsync(string path)
    {
        if (_lengths is null)
        {
            return null;
        }

        try
        {
            var source = _source;
            var reading = _lengths.GetReadLengthAsync(path, _sourceGone.Token);
            if (await Task.WhenAny(reading, Task.Delay(LongLengthRead)).ConfigureAwait(true) != reading && source == _source)
            {
                Run(SendPause);
            }

            return await reading.ConfigureAwait(true);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Send one open to the element and see to its result (T-289): <see cref="MediaOpenSender"/> sends a refused open again, a bounded
    /// number of times, and reports the failure when the attempts are spent. The first send happens before this returns.
    /// </summary>
    private void SendOpen(long gen, Func<ConfiguredTaskAwaitable<bool>> open) =>
        _ = _openSender.SendAsync(gen, () => _closeSender.TrackOpen(Ask(open)), () => _element is not null);

    private static async Task<bool> Ask(Func<ConfiguredTaskAwaitable<bool>> command) => await command();

    // T-132/T-290: the element may still be reading the outgoing stream, so it is released later, not here.
    private void RetireStream()
    {
        _closeSender.Retire(_inputStream);
        _inputStream = null;
    }

    /// <summary>
    /// Open <paramref name="path"/> through <see cref="FileMediaInputStream"/> (T-132) for files whose
    /// path cannot be expressed as a <see cref="Uri"/>. Returns false if the file cannot even be opened,
    /// leaving the caller to report the ordinary refusal.
    /// </summary>
    private bool TryOpenAsStream(string? path, long gen)
    {
        if (string.IsNullOrWhiteSpace(path) || _element is null)
        {
            return false;
        }

        FileMediaInputStream? stream = null;
        try
        {
            stream = new FileMediaInputStream(path!);
        }
        catch (Exception)
        {
            // Missing, locked, or unreachable — not a URI problem, so fall through to the refusal path.
            return false;
        }

        // The element owns the stream once opened; keep the reference so the handle is released after the element lets go
        // (a held handle on the source would also block a later cut over the same file).
        RetireStream();
        _inputStream = stream;
        _openGate.Sent(gen, stream.StreamUri);   // T-288: a stream open is told apart by its own StreamUri
        SendOpen(gen, () => _element!.Open(stream));
        return true;
    }

    /// <summary>
    /// Best-effort note that a path could not be expressed as a media address (T-131), so the next
    /// report of this is diagnosable from the log instead of by reproducing the path shape by hand.
    /// Never throws and never blocks the refusal it is recording.
    /// </summary>
    private static void TryLogRefusal(string? path)
    {
        try
        {
            new ErrorLogWriter().TryWrite(
                operation: "preview-open-refused",
                command: path ?? string.Empty,
                exitCode: 0,
                fullStdErr: MediaSourceUri.ExplainRefusal(path));
        }
        catch
        {
            // Logging must never turn a handled refusal into a crash.
        }
    }

    // ---- IReopenTarget (T-080): the element-state seam the guard reads --------------------------

    /// <summary>
    /// True when the FFME element is safe to (re)open: it is not mid-close, mid-open, or changing
    /// components. The guard polls this between its settle waits; a null element reads as reopenable
    /// (nothing to close), and a detached element is handled by <see cref="IsDetached"/>.
    /// </summary>
    bool IReopenTarget.IsReopenable
    {
        get
        {
            var element = _element;
            if (element is null)
            {
                return true;
            }

            return !element.IsClosing && !element.IsOpening && !element.IsChanging;
        }
    }

    /// <summary>True when no element is attached — the guard stops waiting on a detached player.</summary>
    bool IReopenTarget.IsDetached => _element is null;

    public void Play()
    {
        if (_element is null)
        {
            return;
        }

        _isPlaying = true;
        _shown = null;
        _timeline.Release();   // T-284: playback runs on the picture's clock, so it takes the playhead back from past it

        // T-300: after what is pending, and not at all if a pause, a step or a stop has been asked for meanwhile.
        var source = _source;
        Run(() => _order.Command(() => _isPlaying ? Send(source, () => _element!.Play()) : Task.FromResult(false))
            .ConfigureAwait(true));
    }

    public void Pause()
    {
        if (_element is null)
        {
            return;
        }

        _isPlaying = false;
        Run(SendPause);
    }

    private ConfiguredTaskAwaitable<bool> SendPause()
    {
        var source = _source;
        return _order.Command(() => Send(source, () => _element!.Pause())).ConfigureAwait(true);
    }

    /// <summary>
    /// Send one command to the element, unless its file has been replaced or unloaded since it was asked for. FFME's
    /// awaitables resume on the UI thread, so the element is only ever touched from it.
    /// </summary>
    private async Task<bool> Send(int source, Func<ConfiguredTaskAwaitable<bool>> command) =>
        source == _source && _element is not null && await command();

    private void ForgetSource()
    {
        _shown = null;
        _frameShown = null;
        _timeline.Reset();
        _head.Reset();
        _order.Forget();
        _source++;
        _sourceGone.Cancel();
        _sourceGone.Dispose();
        _sourceGone = new CancellationTokenSource();
    }

    public void Stop()
    {
        if (_element is null)
        {
            return;
        }

        _isPlaying = false;
        _shown = null;
        _stopTurn++;
        _timeline.Release();
        // FFME Stop resets the position to the start; surface the position change to listeners.
        var source = _source;
        Run(
            () => _order.Command(() => SendStop(source)).ConfigureAwait(true),
            () => PositionChanged?.Invoke(this, EventArgs.Empty));
    }

    // T-305: FFME's Stop is its own seek to the start, which lands on the second keyframe of a transport or program stream,
    // so there a stop is a pause and a seek to 0:00.
    private async Task<bool> SendStop(int source)
    {
        if (source != _source)
        {
            return false;
        }

        if (!_head.Applies)
        {
            return await Send(source, () => _element!.Stop());
        }

        await Send(source, () => _element!.Pause());
        return await _head.SeekAsync(TimeSpan.Zero, new HeadElement(this, source));
    }

    // T-305: the element as PreviewHeadSeek drives it, for the file that was open when the command was asked.
    private sealed class HeadElement(FfmeMediaPlayer player, int source) : IHeadSeekElement
    {
        public TimeSpan Landed => player._element?.ActualPosition ?? TimeSpan.Zero;

        public bool IsPlaying => player._isPlaying;

        public Task<bool> Seek(TimeSpan target) => player.Send(source, () => player._element!.Seek(target));

        public Task<bool> Step(int direction) => player.Send(
            source, () => direction > 0 ? player._element!.StepForward() : player._element!.StepBackward());

        public Task<bool> Rewind(TimeSpan target, TimeSpan back) =>
            source == player._source && player._element is { } element
                ? FfmePictureStart.MovedBackAsync(element, back, () => Seek(target))
                : Task.FromResult(false);

        public Task Settle(int attempt) => Task.Delay(40 * (attempt + 1));
    }

    public void Seek(TimeSpan t)
    {
        if (_element is null)
        {
            return;
        }

        var clamped = _timeline.Clamp(t);

        // T-288: between a reported MediaOpened and FFME's MediaReady the element cannot take a seek (it can refuse
        // it, and Run would still raise Seeked, snapping the preview back to 0:00 with no error). Hold the latest one;
        // OnMediaReady sends it. After ready a seek goes straight through, as it always did.
        if (_openGate.TryHoldSeek(clamped))
        {
            return;
        }

        SendSeek(clamped);
    }

    private void SendSeek(TimeSpan clamped)
    {
        if (_element is null)
        {
            return;
        }

        _shown = null;

        // T-284: past the picture's end the element goes to the last frame and the timeline keeps the asked position.
        _latestTarget = _timeline.Seek(clamped);
        var lastFrame = _timeline.LastFrameSeek;   // T-310: read now, with the seek it belongs to
        var turn = ++_seekTurn;

        // On completion of the async seek, surface the new position AND signal seek-completion so the
        // VM can release its seek-target hold deterministically (T-033).
        var source = _source;
        void Landed()
        {
            PositionChanged?.Invoke(this, EventArgs.Empty);
            Seeked?.Invoke(this, EventArgs.Empty);
        }

        // T-305/T-312: a seek on a transport or program stream, or into any file's last frame, may be sent more than once: it
        // runs alone, and only the newest.
        if (_head.Applies || lastFrame is not null)
        {
            Func<Task<bool>> seek = () => source != _source ? Task.FromResult(false)
                : lastFrame is { } inside
                    ? _head.SeekToEndAsync(
                        _latestTarget, inside, new HeadElement(this, source), () => turn != _seekTurn,
                        PastShownFrame(source, _latestTarget))
                    : _head.SeekAsync(_latestTarget, new HeadElement(this, source));

            // A newer seek may be one that does not run alone: then the landing is its to report.
            Run(() => _order.SeekAlone(seek, () =>
                {
                    if (turn == _seekTurn)
                    {
                        Landed();
                    }
                })
                .ConfigureAwait(true));
            return;
        }

        Run(() => _order.Seek(() => Send(source, () => _element!.Seek(_latestTarget))).ConfigureAwait(true), Landed);
    }

    public void Unload()
    {
        if (_element is null)
        {
            return;
        }

        // Reset our own transport state first so IsPlaying/Duration read blank immediately.
        _isPlaying = false;
        ForgetSource();

        // T-080: supersede any pending open so a stale Open queued before this Unload never fires
        // against the now-closing element (the crash window works the other way too: Open then a fast
        // Clear). The next real Open will register a fresh generation and wait for THIS close to settle.
        _reopenGuard.NotifySuperseded();
        _openGate.Reset();   // T-288: nothing is left to seek once the element is closing

        // Close the media (async, like the other transport calls) so the decode stops and the
        // preview surface goes blank. FFME's Source DP is read-only (driven by Open/Close), so Close
        // is the surface-blanking path; once it has closed, surface a PositionChanged so listeners refresh.
        // T-290: FFME refuses a Close while an open over a loaded file (or another close) runs, so the sender looks at the
        // result and sends it again; a stream a Uri-less open took is released only once the element has let go (T-132).
        RetireStream();
        _ = _closeSender.SendAsync(
            _reopenGuard.Generation,
            () => Ask(() => _element!.Close()),
            () => PositionChanged?.Invoke(this, EventArgs.Empty));
    }

    // T-290: a file is open, or one is being opened or closed.
    private bool HoldsMedia() =>
        _element is { } element && (element.IsOpen || element.IsOpening || element.IsClosing || element.IsChanging);

    public void StepFrame(int direction)
    {
        if (_element is null || direction == 0)
        {
            return;
        }

        _shown = null;

        // Frame-step is a paused operation: if we were playing, pause first so the single-frame
        // seek lands on a stable frame rather than fighting the play loop.
        if (_isPlaying)
        {
            _isPlaying = false;
            Run(SendPause);
        }

        // T-284: past the picture there is no frame to step to. Back returns to the picture's end; forward stays put.
        if (_timeline.IsPastPicture)
        {
            if (direction < 0 && _timeline.PictureEnd is { } end)
            {
                SendSeek(end);
            }

            return;
        }

        // StepForward()/StepBackward() are FFME's single-frame seeks, so a step waits for the pause as a seek does
        // (T-300: sent with it, the step was refused and the press only paused). Surface the position change after it.
        var source = _source;
        // T-305: on a transport or program stream a step back may become a seek sent twice: it runs alone.
        // T-325: forward from the picture's last frame stays put. A step forward runs alone on every file, so that it sees
        // where the one before it landed.
        Func<Task<bool>> step = async () =>
        {
            if (source == _source && direction > 0 && await IsOnLastFrameAsync(source).ConfigureAwait(true))
            {
                return true;
            }

            return source == _source && await _head.StepAsync(direction, new HeadElement(this, source)).ConfigureAwait(true);
        };
        Run(
            () => (direction > 0 || _head.Applies ? _order.Command(step) : _order.Seek(step)).ConfigureAwait(true),
            () => PositionChanged?.Invoke(this, EventArgs.Empty));
    }

    private async Task<bool> IsOnLastFrameAsync(int source)
    {
        // With no figure for the picture's end no frame can be called the last, and such a file's position does not move.
        if (!_timeline.HasPictureEnd)
        {
            return false;
        }

        return await ShownFrameAsync(source).ConfigureAwait(true) is { } shown && _timeline.IsLastFrame(shown.End);
    }

    // T-326: where a seek to the end goes from the frame it drew, on a variable frame rate that left it short.
    private Func<Task<TimeSpan?>> PastShownFrame(int source, TimeSpan target) => async () =>
        await ShownFrameAsync(source).ConfigureAwait(true) is { } shown
            ? _timeline.SeekPastFrame(target, shown.Start, shown.End)
            : null;

    // T-325: a seek or a step is done before its frame is drawn: the frame at the position is waited for, a fifth of a second
    // at most, and the one drawn last is then taken. Null once the file is another.
    private async Task<ShownFrame?> ShownFrameAsync(int source)
    {
        for (var wait = 0; wait < 20 && source == _source && _element is { } element; wait++)
        {
            if (_frameShown is { } frame
                && PreviewTimeline.IsFrameAt(element.ActualPosition ?? TimeSpan.Zero, frame.Start, frame.End))
            {
                break;
            }

            await Task.Delay(10).ConfigureAwait(true);
        }

        return source == _source ? _frameShown : null;
    }

    /// <summary>
    /// Adapt an async FFME transport call to the synchronous <see cref="IMediaPlayer"/> surface:
    /// start the operation, and on a UI-thread continuation route any fault to <see cref="Failed"/>
    /// or run <paramref name="onSuccess"/>. Fire-and-forget — the caller does not await.
    /// </summary>
    private void Run(Func<ConfiguredTaskAwaitable<bool>> op, Action? onSuccess = null)
    {
        try
        {
            var awaiter = op().GetAwaiter();
            awaiter.OnCompleted(() =>
            {
                try
                {
                    awaiter.GetResult();
                    onSuccess?.Invoke();
                }
                catch (Exception ex)
                {
                    RaiseFailed(ex.Message);
                }
            });
        }
        catch (Exception ex)
        {
            RaiseFailed(ex.Message);
        }
    }

    private void RaiseFailed(string reason)
    {
        _isPlaying = false;
        Failed?.Invoke(this, string.IsNullOrWhiteSpace(reason) ? "The video could not be played." : reason);
    }

    private void OnRenderingVideo(object? sender, RenderingVideoEventArgs e) =>
        _frameShown = new ShownFrame(e.StartTime, e.StartTime + e.Duration);

    private sealed record ShownFrame(TimeSpan Start, TimeSpan End);

    private void OnPositionChanged(object? sender, PositionChangedEventArgs e) =>
        PositionChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Pre-open configuration hook (T-024). Runs before FFME decodes anything:
    /// <list type="number">
    /// <item>enables hardware-accelerated decoding (D3D11VA / DXVA2 / any device ffmpeg reports
    /// compatible with the video stream) by handing the probed device list to
    /// <see cref="MediaOptions.VideoHardwareDevices"/>; and</item>
    /// <item>installs a <c>scale=W:H</c> preview filter (<see cref="MediaOptions.VideoFilter"/>)
    /// capping the preview at <see cref="MaxPreviewHeight"/> so a 4K source renders at ~1080p.</item>
    /// </list>
    /// Both steps are best-effort and independently wrapped: a HW-init failure or a filter-build
    /// failure falls back silently to software / native-resolution decode — never a crash. The
    /// source and the eventual cut are untouched (split is <c>-c copy</c>).
    /// </summary>
    private void OnMediaOpening(object? sender, MediaOpeningEventArgs e)
    {
        // T-289: FFME raises this once per real open, from its worker thread, before any MediaOpened of that open, and passes the
        // same MediaInfo instance to that open's MediaOpened. The gate keeps it so that when a newer open is sent while this one's
        // MediaOpened is still to be delivered (A, B, A of one file), that late event is told from the newer open's.
        _openGate.OnOpening(e.Info, MediaSourceUri.Reported(e.Info?.MediaSource));

        // T-291: FFME makes this file's sound output right after this event. Asked for each file, since a device can come and go.
        if (_element is { } element)
        {
            PreviewSoundOutput.Choose(element.RendererOptions);
        }

        var video = FindVideoStream(e);

        // --- (1) Hardware decoding -----------------------------------------------------------
        try
        {
            // The video stream carries the list of hardware devices ffmpeg found compatible with
            // its codec (D3D11VA / DXVA2 / CUDA / ...). Handing this array to VideoHardwareDevices
            // lets FFME pick the first that initializes; an empty array = software decode.
            var devices = video?.HardwareDevices;
            if (devices is { Count: > 0 })
            {
                e.Options.VideoHardwareDevices = devices.ToArray();
            }
        }
        catch (Exception ex)
        {
            // HW accel is a best-effort optimization — never fail the open over it.
            Debug.WriteLine($"[FFME] Hardware-decode setup skipped: {ex.Message}");
        }

        // --- (2) Downscaled preview filter ---------------------------------------------------
        try
        {
            if (video is not null && string.IsNullOrWhiteSpace(e.Options.VideoFilter))
            {
                var filter = PreviewScale.BuildScaleFilter(video.PixelWidth, video.PixelHeight, MaxPreviewHeight);
                if (filter is not null)
                {
                    // scale runs on CPU frames; FFME downloads hardware frames before this filter,
                    // so HW-decode + software-scale compose cleanly. Preview-only — cut is full-res.
                    e.Options.VideoFilter = filter;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FFME] Preview downscale filter skipped: {ex.Message}");
        }

        // --- (3) An empty seek index, for a stream FFME cannot seek from its start (T-305) ------
        try
        {
            if (e.Info is { } info && HeadSeekIndex.IsNeeded(info.Format) && e.Options.VideoStream is { } picture)
            {
                var index = new HeadSeekIndex(picture.StreamIndex);
                e.Options.VideoSeekIndex = index.Index;
                _headIndexes.AddOrUpdate(info, index);
            }
        }
        catch (Exception ex)
        {
            // Without it the preview opens as before, with the start of such a stream out of reach.
            Debug.WriteLine($"[FFME] Seek index skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// Find the first video stream in the probed <see cref="MediaInfo"/>, matching on the
    /// string <c>CodecTypeName</c> ("video") so this class does not take a compile-time dependency
    /// on the FFmpeg.AutoGen <c>AVMediaType</c> enum. Returns <c>null</c> if there is none.
    /// </summary>
    private static StreamInfo? FindVideoStream(MediaOpeningEventArgs e) =>
        e.Info?.Streams?.Values.FirstOrDefault(
            s => string.Equals(s.CodecTypeName, "video", StringComparison.OrdinalIgnoreCase));

    private void OnMediaOpened(object? sender, MediaOpenedEventArgs e)
    {
        // T-288: FFME posts its events on the UI thread, so the MediaOpened of an open a newer one (or an unload) has
        // since replaced can arrive after the newer open was sent. Reporting it would make the player ready with the
        // old file's duration; the gate drops it by generation and by source, and (T-289) by the open's own MediaInfo, which
        // is what tells two opens of the same file apart.
        if (!_openGate.ShouldReportOpened(MediaSourceUri.Reported(e.Info?.MediaSource), e.Info))
        {
            return;
        }

        // T-380: a file whose header states no length, or a wrong one, is given the one read from its packets, or FFME cannot seek it.
        if (_readLength is { } read && _element is { } element)
        {
            FfmeStreamLength.Set(element, read);
        }

        // T-284: FFME's natural duration is the picture's length; the container and stream figures say whether sound runs past it.
        _timeline.Open(
            _element?.NaturalDuration,
            e.Info?.StartTime ?? TimeSpan.Zero,
            e.Info?.Duration ?? TimeSpan.Zero,
            e.Info?.Streams?.Values.Select(s => new PreviewStream(
                s.CodecTypeName, s.StartTime, s.Duration, s.Disposition, s.FPS, s.Metadata))
            ?? Enumerable.Empty<PreviewStream>(),
            e.Info?.Metadata?.FirstOrDefault(t => t.Key.Equals("encoder", StringComparison.OrdinalIgnoreCase)).Value,
            e.Info?.Format,
            _readLength);

        if (e.Info is { } info && _headIndexes.TryGetValue(info, out var index)
            && info.Streams?.Values.FirstOrDefault(s => s.StreamIndex == index.Index.StreamIndex) is { } picture)
        {
            // T-311: HEVC shows a broken picture from anywhere but a keyframe; H.264 and MPEG-2 were measured not to.
            var needsKeyframe = string.Equals(picture.CodecName, "hevc", StringComparison.OrdinalIgnoreCase);
            var learn = _head.Open(picture.StartTime, picture.FPS, index.ReadFromStart, needsKeyframe);
            if (learn is not null)
            {
                _ = LearnSecondKeyframeAsync(_keyframes, _path, learn);
                if (needsKeyframe)
                {
                    _ = LearnKeyframesAsync(index, _source);
                }
            }
        }

        DurationAvailable?.Invoke(this, EventArgs.Empty);
    }

    // T-305: read beside the open, never holding it up. It always answers, since a seek past the start waits for it.
    private static async Task LearnSecondKeyframeAsync(IHeadKeyframeProbe? keyframes, string? path, Action<TimeSpan?> learn)
    {
        TimeSpan? second = null;
        try
        {
            if (keyframes is not null && path is not null)
            {
                second = await keyframes.GetSecondKeyframeAsync(path).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FFME] The second keyframe could not be read: {ex.Message}");
        }

        learn(second);
    }

    // T-311: every keyframe, for the index. They come from the scan the screen runs anyway, which takes as long as the file
    // is big: until it is done a seek past the first interval is FFME's own, and its picture is made anew then (T-322).
    private async Task LearnKeyframesAsync(HeadSeekIndex index, int source)
    {
        try
        {
            if (_keyframes is null || _path is not { } path
                || await _keyframes.GetKeyframeSeekPointsAsync(path, _sourceGone.Token).ConfigureAwait(true) is not { } points
                || source != _source)
            {
                return;
            }

            // Between seeks: FFME reads the index on another thread while one runs.
            await _order.Command(async () =>
            {
                if (source == _source)
                {
                    index.UseKeyframes(points);
                    if (_head.KeyframesAreIn())
                    {
                        await RefreshPictureAsync(source).ConfigureAwait(true);
                    }
                }

                return true;
            }).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // T-198: the file is gone from the preview.
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FFME] The keyframes could not be indexed: {ex.Message}");
        }
    }

    // T-322: a seek made before the keyframes were in can have left a broken picture, cached by FFME. Seek away, so that the
    // cache goes, then back to the time on screen. A seek or a stop asked meanwhile makes its own picture.
    private async Task RefreshPictureAsync(int source)
    {
        var turn = _seekTurn;
        var stops = _stopTurn;
        bool Superseded() => turn != _seekTurn || stops != _stopTurn || source != _source;
        var at = Position;
        var element = new HeadElement(this, source);
        _shown = at;
        try
        {
            await _head.LeaveCacheAsync(element.Landed, element).ConfigureAwait(true);
            if (Superseded())
            {
                return;
            }

            var target = _timeline.Seek(at);
            await (_timeline.LastFrameSeek is { } inside
                    ? _head.SeekToEndAsync(target, inside, element, Superseded, PastShownFrame(source, target))
                    : _head.SeekAsync(target, element))
                .ConfigureAwait(true);
        }
        finally
        {
            _shown = null;
        }

        PositionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// FFME raises MediaReady after MediaOpened, once the element can take commands such as Seek (T-288). The ready of
    /// a superseded open finds the gate not opened for it and sends nothing; the ready of the newest open sends the
    /// seek held since its MediaOpened, if any. No source is passed: FIFO event posting puts a superseded open's ready
    /// ahead of the newer open's MediaOpened, which is what the gate keys on.
    /// </summary>
    private void OnMediaReady(object? sender, EventArgs e)
    {
        if (_openGate.OnReady(null) is { } held)
        {
            SendSeek(held);
        }
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        _isPlaying = false;
        Ended?.Invoke(this, EventArgs.Empty);
    }

    private void OnMediaFailed(object? sender, MediaFailedEventArgs e)
    {
        // T-290: the failure of an earlier open's file is not this one's: it is not shown, and it does not stop this one's retry.
        var reason = e.ErrorException?.Message;
        if (_openGate.OnFailed(reason))
        {
            RaiseFailed(reason ?? string.Empty);
        }
    }
}
