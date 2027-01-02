using System.Text.RegularExpressions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.Core.Split;

/// <summary>The outcome of one frame-exact cut, including whether it had to fall back.</summary>
/// <param name="OutputPath">Where the produced file landed.</param>
/// <param name="Strategy">Which path actually ran.</param>
/// <param name="FellBack">True when exact cutting was unavailable and the caller should use the lossless path.</param>
/// <param name="FallbackReason">Why exact cutting was unavailable (null unless <paramref name="FellBack"/>).</param>
/// <param name="ReencodedDuration">How much video was re-encoded — the cost actually paid.</param>
/// <param name="EffectiveStart">
/// Where the produced file really starts in the source (T-190): the requested start moved up to the first source video
/// frame at or after it, so at most one frame later (33 ms at 30 fps) and equal to the request when it already sat on a
/// frame or the source cannot be asked. Null unless a file was produced. A caller that shows the cut time (T-196) reads
/// this, not the time it asked for. For a cut that only trims the end (T-224) it is the keyframe the file starts on.
/// </param>
/// <param name="EndSnapped">
/// T-224: true when the request starts on a keyframe (so <paramref name="Strategy"/> is <see cref="SmartCutStrategy.PureCopy"/>)
/// but ends inside a GOP and the engine could not cut it exactly (<paramref name="FallbackReason"/> says why): the lossless cut
/// the caller falls back to ends at a keyframe, not at the end that was asked for, which is worth telling the user. False for a
/// start on a keyframe with the end on one too, or with no end - there the lossless cut is exact and needs no note.
/// </param>
public sealed record SmartCutResult(
    string? OutputPath,
    SmartCutStrategy Strategy,
    bool FellBack,
    string? FallbackReason,
    TimeSpan ReencodedDuration,
    TimeSpan? EffectiveStart = null,
    bool EndSnapped = false)
{
    /// <summary>
    /// T-425 (SPEC-001 I90): what to say of a file that was made with less than its range, because the source holds less than
    /// it states. Null otherwise. A fall back says nothing here: the lossless cut that takes its place says its own.
    /// </summary>
    public string? Warning { get; init; }
}

/// <summary>
/// Frame-exact cutting (T-124, epic G-042): produce <c>[start, end)</c> starting at the requested time, to the frame,
/// rather than at the nearest keyframe.
/// </summary>
public interface ISmartCutEngine
{
    /// <summary>
    /// Cut <paramref name="inputPath"/> from <paramref name="start"/> to <paramref name="end"/> (null =
    /// end of file) into <paramref name="outputPath"/>, starting at the first video frame at or after <paramref name="start"/>
    /// (<see cref="SmartCutResult.EffectiveStart"/>; the request itself when it sits on a frame).
    /// Returns a result whose <c>FellBack</c> flag tells the caller exact cutting was not possible for
    /// this source — the caller then runs the ordinary lossless cut rather than shipping a bad file.
    /// </summary>
    Task<SmartCutResult> CutAsync(
        string inputPath,
        TimeSpan start,
        TimeSpan? end,
        string outputPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default);
}

/// <summary>
/// Default <see cref="ISmartCutEngine"/>. Re-encodes only the picture of the head fragment (requested start → next
/// keyframe) and joins it to the source's own packets from that keyframe on — so the cut is frame-exact while
/// 99%+ of the output stays untouched bytes. Every sound track is the source's own packets over the kept range (T-331).
///
/// <para><b>Two ffmpeg runs for a head re-encode (T-190):</b> the head encode, then one concat that reads
/// <c>[head, the source itself with inpoint/outpoint]</c> (<see cref="SmartCutArgsBuilder.RenderJointList"/>), taking the
/// sound from the source beside it (<see cref="SmartCutArgsBuilder.JointCopy"/>). The kept
/// part is never copied into a file of its own first, so it is written once, and the joint lands on its boundary frame
/// with no audio overlap. <b>HEVC takes three (T-201):</b> its copied part needs the source's parameter sets in its packets, which
/// is a run of its own (<see cref="SmartCutArgsBuilder.HevcTailCopy"/>). A source whose format <c>start_time</c> is not zero and that is not Matroska/WebM is a FALLBACK
/// (<see cref="SmartCutArgsBuilder.TryResolveEncoders"/>).</para>
///
/// <para><b>Matroska and WebM (T-352, SPEC-001 I45/I46).</b> They are cut like the rest, whatever their format start is: every
/// input seek is counted from it (<see cref="MediaInfo.ToSeekOffset"/>), the concat's points stay source timestamps, and an
/// end trim takes its sound from the source (<see cref="SmartCutArgsBuilder.JointCopy"/>), since the concat hands over sound
/// from before its inpoint. A seek index that points past its keyframes hands the demuxer pictures from before a keyframe,
/// so before anything is written each seek the cut will make is asked of the demuxer (<see cref="ISeekLandingProbe"/>): one
/// that does not land on a keyframe where it should is a fall back (<see cref="SeekIndexReason"/>).</para>
///
/// <para><b>The start is snapped to a frame (T-190, SPEC-001 I43).</b> The cut starts at the first source video frame at or
/// after the requested time (within a few frame intervals: a video gap is a fall back, <see cref="MaxSnapShift"/>), found
/// before the plan is made, so the head's frames sit on the same grid as the copied part's.
/// A Start between two frames used to leave the head's frames on the encoder's 1/fps grid counted from the Start: the joint
/// 33 ms early with a muxer timestamp line, or one repeated frame. The head the engine wrote is also checked against the
/// source (T-191, SPEC-001 I46): it must hold as many video frames as the source has in the span it was cut from, the first
/// at its time 0, and not none - a head with none would make the concat drop the source's video. A head that fails is a fall
/// back to the lossless cut, not a result.</para>
///
/// <para><b>The head seeks to its keyframe before it decodes (T-191, SPEC-001 I44).</b> <see cref="SmartCutArgsBuilder.HeadReencode"/>
/// puts <c>-ss</c> before <c>-i</c>, so the decode starts at the keyframe before the start whatever the position in the file;
/// the output seek it replaced decoded everything from the start of the file up to the cut.</para>
///
/// <para><b>Real progress (T-191, SPEC-001 I69).</b> Each ffmpeg run reports into its own slice of the row's fraction, below
/// 1.0: the head encode into <c>[0, w)</c>, the concat into <c>[w, 1)</c>, with <c>w = h·k / (h·k + c)</c> from
/// <see cref="SmartCutCost"/> (the same function the Bulk Cut batch weighs the row by). A <c>FullReencode</c> reports its one
/// run across <c>[0, 1)</c>. The fraction never goes backwards, a run that reports nothing still ends at its slice's end, and
/// 1.0 is reported once, after the output is in place — never by a cut that fails, is cancelled or falls back. The ffprobe
/// reads around the head (the frame snap before it, the head's frame times and the source's after it) carry no progress of
/// their own and no weight: each is bounded by a GOP and costs a fraction of a second against a head of seconds (measured
/// 0.06-0.15 s each on the bench's 4K fixtures against a head of 1.5-5 s), so the row sits at 0 while the snap is read, at or
/// just below the end of the head's slice while the head is checked (a head that fails the check is handed back to the lossless cut, which the Bulk
/// engine keeps from moving the row's bar back).</para>
///
/// <para><b>An end inside a GOP under a start on a keyframe is an end trim (T-224, SPEC-001 I71).</b> The planner calls a start
/// on a keyframe a <c>PureCopy</c> whatever the end is, and the lossless cut ends at a keyframe, so that request used to come back
/// with its outro snapped. It is now the joint without its head: one concat of the source itself, <c>inpoint</c> the keyframe and
/// <c>outpoint</c> the end (<see cref="SmartCutArgsBuilder.RenderEndTrimList"/>), a stream copy; on an MP4 or QuickTime source whose seek
/// is known to land on its keyframe, one input seek with a video decoding-time bound instead (T-280, SPEC-001 I75,
/// <see cref="SmartCutArgsBuilder.EndTrimSeek"/>): the concat's end and its sound start went wrong on a burst-style file. It asks the same encoder gate as
/// every Exact cut, and a source with a subtitle, data or cover-picture stream keeps the lossless cut: for the end trim with the
/// end's snap announced (<see cref="SmartCutResult.EndSnapped"/>), and for the head leg too (T-238) - the gate is asked before
/// the frame snap and answers both with the one <see cref="SmartCutArgsBuilder.ExtraStreamsReason"/>.</para>
///
/// <para>Every intermediate lands in a temp dir that is swept in a <c>finally</c>, and the final file is
/// only moved into place once it exists — the same cancel-safety contract <see cref="SplitEngine"/>
/// holds. A source whose codecs cannot be reproduced is reported as a FALLBACK, never guessed at.</para>
/// </summary>
public sealed class SmartCutEngine : ISmartCutEngine
{
    private readonly IFfmpegRunner _runner;
    private readonly IMediaProbe _probe;
    private readonly IVideoFrameProbe? _frames;
    private readonly ISeekLandingProbe? _landing;
    private readonly ISoundPacketProbe? _sound;
    private readonly IClipContentProbe? _contents; // T-425: how much of the source is there

    public SmartCutEngine(IFfmpegRunner runner, IMediaProbe probe)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _frames = probe as IVideoFrameProbe; // MediaProbe is one; a probe that is not leaves the frame snap and the head check off
        _landing = probe as ISeekLandingProbe; // T-237: and the end trim's inpoint at the keyframe, unverified, as before
        _sound = probe as ISoundPacketProbe; // T-352: and a Matroska result's sound, unchecked
        _contents = probe as IClipContentProbe; // and a short result from a short source unsaid, but for I89's
    }

    /// <summary>
    /// True when the probe this engine was built over answers the frame questions (<see cref="IVideoFrameProbe"/>), so the frame
    /// snap and the head check run. False is silent by design - a fake probe in a unit test cuts at the request - which is why the
    /// production graph is pinned to be true (<c>SmartCutEngineCompositionTests</c>, and the composition root's source in the App
    /// tests): swapping the shared <c>MediaProbe</c> for a probe without the interface would switch both off with every test green.
    /// </summary>
    internal bool FrameQuestionsActive => _frames is not null;

    /// <summary>True when the probe can say where a seek lands (<see cref="ISeekLandingProbe"/>), so an end trim on an MP4 aims its inpoint where it lands on the keyframe (T-237) and takes the seek with the probe's decoding-time bound where it lands there (T-280); pinned for the production graph like <see cref="FrameQuestionsActive"/>.</summary>
    internal bool SeekLandingActive => _landing is not null;

    /// <inheritdoc />
    public async Task<SmartCutResult> CutAsync(
        string inputPath,
        TimeSpan start,
        TimeSpan? end,
        string outputPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (!File.Exists(inputPath))
        {
            throw new SplitException($"Input '{inputPath}' does not exist.");
        }

        var probed = await _probe.ProbeAsync(inputPath, ct).ConfigureAwait(false);
        if (probed is not ProbeResult.ProbeSucceeded ok)
        {
            var reason = probed is ProbeResult.ProbeFailed f ? f.Reason : "unknown probe error";
            throw new SplitException($"Cannot cut '{inputPath}': {reason}");
        }

        var keyframes = await _probe.GetKeyframesAsync(inputPath, ct).ConfigureAwait(false);
        var plan = SmartCutPlanner.Plan(start, end, keyframes);

        // T-224: a start on a keyframe is a PureCopy whatever the end is, and the lossless cut ends at a keyframe - so with an end
        // inside a GOP it would snap the end the user set. That one case is not handed back: it is the joint without its head.
        var endTrim = plan.Strategy == SmartCutStrategy.PureCopy && EndIsInsideAGop(plan.End, keyframes, LatestEnd(ok.Info));

        // Already on a keyframe, and so is the end (or there is none): the lossless path yields exactly this - hand back to it
        // rather than re-encoding for no reason.
        if (plan.Strategy == SmartCutStrategy.PureCopy && !endTrim)
        {
            return new SmartCutResult(null, plan.Strategy, FellBack: true,
                "the requested time is already on a keyframe — the lossless cut is exact here",
                TimeSpan.Zero);
        }

        // Only re-encode when we can genuinely reproduce the source's streams. The end trim re-encodes nothing, but it asks the
        // same question: the Bulk Cut row decides from this one predicate whether it shows the end as requested, so the row and
        // the run must not disagree (SPEC-001 I71). A source with a subtitle, data or cover-picture stream is refused here too, for
        // the head leg and the end trim alike (T-224, T-238): the lossless cut carries every stream its file can be written with (SPEC-001 I88) and the reason says so.
        if (!SmartCutArgsBuilder.TryResolveEncoders(ok.Info, out var vEnc, out _, out var why, inputPath, outputPath))
        {
            return new SmartCutResult(null, plan.Strategy, FellBack: true, why, TimeSpan.Zero, EndSnapped: endTrim);
        }

        // T-346 (SPEC-001 I95): the muxer the output's name cannot do without. Where none holds the tracks, the lossless cut names
        // the one that is in the way and writes nothing either.
        if (PartMuxer.For(ok.Info, Path.GetExtension(outputPath)).Refusal is not null)
        {
            return new SmartCutResult(null, plan.Strategy, FellBack: true, TrackNotHeldReason, TimeSpan.Zero, EndSnapped: endTrim);
        }

        // T-352: a Matroska file is found by its seek index, which can point past its keyframes. Asked of the demuxer before
        // anything is read through it (the frame snap below is such a read), so the row names the index, not what it broke.
        var indexed = SplitArgsBuilder.IsMatroskaContainer(ok.Info.Container) ? _landing : null;
        var requested = start;
        if (indexed is not null && !await SeekLandsByAsync(indexed, inputPath, start, keyframes, ct).ConfigureAwait(false))
        {
            return new SmartCutResult(null, plan.Strategy, FellBack: true, SeekIndexReason, TimeSpan.Zero, EndSnapped: endTrim);
        }

        // T-190: start ON a frame. The first source video frame at or after the request (a frame within a millisecond before
        // it counts as at it) becomes the start BEFORE the head is built, so the head's frame grid is the copied part's.
        // The plan is made again from it: a start within a frame of a keyframe becomes PureCopy (the lossless cut is exact
        // there), and one between the last frame and the end of the range stays as it was. Asked only now, so a source Exact
        // refuses costs no ffprobe. An end trim starts on a keyframe, which is a frame: nothing to snap.
        if (!endTrim
            && _frames is not null && ok.Info.HasVideo
            && await _frames.FirstVideoFrameAtOrAfterAsync(inputPath, start, ct).ConfigureAwait(false) is { } firstFrame
            && firstFrame != start
            && (end is not { } endTime || firstFrame < endTime))
        {
            // The snap moves the start by up to a frame, not by a gap in the picture: when the next frame is further than a
            // few frame intervals away (a video that stops while its audio goes on) the cut would start there and silently
            // drop the audio in between, so the request is handed back to the lossless cut with the reason instead.
            if (firstFrame - start > MaxSnapShift(ok.Info))
            {
                return new SmartCutResult(null, plan.Strategy, FellBack: true, NoFrameNearReason, TimeSpan.Zero);
            }

            start = firstFrame;
            plan = SmartCutPlanner.Plan(start, end, keyframes);
            if (plan.Strategy == SmartCutStrategy.PureCopy)
            {
                // The snapped start sits on a keyframe: with the end inside a GOP that is an end trim too (T-224).
                endTrim = EndIsInsideAGop(plan.End, keyframes, LatestEnd(ok.Info));
                if (!endTrim)
                {
                    return new SmartCutResult(null, plan.Strategy, FellBack: true,
                        "the first frame at or after the requested time is a keyframe — the lossless cut is exact here",
                        TimeSpan.Zero);
                }
            }
        }

        // T-352: the final plan of a Matroska cut: its seeks, and what an end trim or an open-ended re-encode needs.
        if (indexed is not null
            && await MatroskaPlanReasonAsync(indexed, _frames, inputPath, ok.Info, keyframes, plan, endTrim, requested, ct)
                .ConfigureAwait(false) is { } whyNotHere)
        {
            return new SmartCutResult(null, plan.Strategy, FellBack: true, whyNotHere, TimeSpan.Zero, EndSnapped: endTrim);
        }

        // T-345: a cut that re-encodes (a head, or a whole range inside one GOP) does it to every video track with the first one's
        // settings, so a second track is not reproduced. Asked on the final plan: a start the snap moved onto a keyframe is an end
        // trim, which re-encodes nothing and is exact with any number of tracks.
        if (plan.HasReencode && SmartCutArgsBuilder.HasManyVideoTracks(ok.Info))
        {
            return new SmartCutResult(null, plan.Strategy, FellBack: true, SmartCutArgsBuilder.ManyVideoTracksReason, TimeSpan.Zero);
        }

        // T-223: the copied part starts at HeadEnd, and behind a keyframe that is not an IDR (an open GOP: x264 open-gop=1, some
        // cameras) it is not self-contained - its frames refer to the GOP before it and the SPS/PPS are the head's - so the final
        // printed decoder errors and lost frames at the joint with exit code 0. HEVC is not asked: its copied part is made to
        // start clean (T-201, CopyHevcTailAsync). Asked per HeadEnd (a file can mix both), only
        // where there is a joint (a FullReencode has no copied part), and before anything is written: a keyframe that is not
        // provably an IDR (the probe could not say included) is a fall back, never an Exact cut on unknown ground. An end trim has
        // no head and no joint: its file is the source's own packets from the keyframe, as the lossless cut's is.
        if (plan.Strategy == SmartCutStrategy.HeadReencode
            && _frames is not null
            && IsH264(ok.Info) // a Matroska file is asked here too, after its index
            && await IsIdrAsync(_frames, inputPath, plan.HeadEnd!.Value, ct).ConfigureAwait(false) is not true)
        {
            return new SmartCutResult(null, plan.Strategy, FellBack: true, NotAnIdrKeyframeReason, TimeSpan.Zero);
        }

        // T-201: the head of an HEVC video with a second layer would lose it. What cannot be read is not cut.
        var hevc = SmartCutArgsBuilder.IsHevc(ok.Info);
        if (hevc && plan.HasReencode && await ReadHevcLayersAsync(inputPath, ok.Info, ct).ConfigureAwait(false) is not 1)
        {
            return new SmartCutResult(null, plan.Strategy, FellBack: true, SmartCutArgsBuilder.HevcLayersReason, TimeSpan.Zero);
        }

        // T-237: an end trim on an MP4 or QuickTime file seeks to its start with the list's inpoint, and where that lands is the demuxer's
        // to say (SeekAim). When no aim lands on the keyframe the cut would begin earlier and be reported Done, so it is a fall back, before
        // anything is written, with the end snapped like every refusal of an end trim.
        var trimInpoint = TimeSpan.Zero;
        var trimLandsOnKeyframe = false;
        if (endTrim)
        {
            var (resolved, unresolved, landsOnKeyframe) =
                await ResolveEndTrimInpointAsync(inputPath, plan, keyframes, ok.Info, ct).ConfigureAwait(false);
            if (unresolved)
            {
                return new SmartCutResult(null, plan.Strategy, FellBack: true, SeekNotExactReason, TimeSpan.Zero, EndSnapped: true);
            }

            trimInpoint = resolved;
            trimLandsOnKeyframe = landsOnKeyframe;
        }

        // T-425 (SPEC-001 I90): I89 sees only what ffmpeg says it could not read, and a source that stops between two packets gives
        // a short file with no line. Asked before anything is written, so a cancel here leaves no output behind.
        var cutShort = await SourceContent.ShortCutNoteAsync(
            _contents, inputPath, ok.Info, new[] { new SourceContent.CutRange(null, plan.Start, plan.End) }, ct).ConfigureAwait(false);

        var outDir = Path.GetDirectoryName(Path.GetFullPath(outputPath))
            ?? throw new SplitException($"Cannot resolve an output directory for '{outputPath}'.");
        Directory.CreateDirectory(outDir);

        var tempDir = Path.Combine(outDir, ".vsj-smartcut-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var ext = Path.GetExtension(outputPath);

            if (endTrim)
            {
                var trimmed = await TrimEndAsync(
                    inputPath, ok.Info, plan, keyframes, trimInpoint, trimLandsOnKeyframe, outputPath, tempDir, progress, ct).ConfigureAwait(false);
                return trimmed.FellBack ? trimmed : trimmed with { Warning = cutShort };
            }

            // T-201: the parts of an HEVC joint are .mp4 for a Matroska cut too: a Matroska file has no decoding times for its
            // first packets, and the joint list's empty entry would let those through.
            var hevcJoint = hevc && plan.Strategy == SmartCutStrategy.HeadReencode;
            var headPath = Path.Combine(tempDir, "head" + (hevcJoint ? ".mp4" : ext));
            var finalTemp = Path.Combine(tempDir, "final" + ext);

            // The row's fraction (T-191): the head encode owns [0, w), the concat [w, 1), w = the head's share of the cut's cost
            // (SmartCutCost, the function the Bulk Cut batch weighs this row by). A FullReencode's one run owns all of [0, 1).
            var rowProgress = new RowProgress(progress);
            var headShare = plan.Strategy == SmartCutStrategy.HeadReencode
                ? SmartCutCost.Of(plan, ok.Info.Duration).ReencodeShare
                : 1d;

            // --- 1. The re-encoded head fragment (the decode starts at the keyframe before the start: one GOP at most). ---
            var headEnd = plan.Strategy == SmartCutStrategy.HeadReencode
                ? plan.HeadEnd!.Value
                : plan.End ?? (SplitArgsBuilder.IsMatroskaContainer(ok.Info.Container) ? plan.Start + OpenEnd : ok.Info.Duration);
            var headLength = (plan.HeadEnd ?? plan.End ?? ok.Info.Duration) - plan.Start; // what the progress is counted over

            // T-365: of the profile that lossless H.264 has, is this file lossless? Null = could not be read. A Matroska file of
            // that profile is refused before this.
            var mayBeLossless = IsH264(ok.Info)
                && string.Equals(ok.Info.VideoStreams[0].Profile, SmartCutArgsBuilder.LosslessCapableProfile, StringComparison.OrdinalIgnoreCase);
            var lossless = mayBeLossless ? await ReadTransformBypassAsync(inputPath, ct).ConfigureAwait(false) : false;

            var writer = PartMuxer.For(ok.Info, ext);
            var headArgs = hevcJoint
                ? SmartCutArgsBuilder.HevcHead(inputPath, plan.Start, headEnd, ok.Info, headPath)
                : writer.Apply(SmartCutArgsBuilder.HeadReencode(
                    inputPath, plan.Start, headEnd, ok.Info, vEnc!, headPath, lossless == true));

            // ffmpeg's time= counts the head's OUTPUT time, 0 .. HeadEnd - Start.
            var headRun = await _runner.RunAsync(
                headArgs, headLength, rowProgress.Slice(0d, headShare), ct).ConfigureAwait(false);
            if (headRun.ExitCode != 0 || !File.Exists(headPath))
            {
                // T-331: the output's file type cannot hold one of the source's tracks (E-AC-3 in an .m4v): ffmpeg wrote nothing,
                // so the cut is handed back with that reason, not reported as a failed re-encode.
                if (headRun.StdErrText.Contains("Could not write header", StringComparison.Ordinal))
                {
                    return new SmartCutResult(null, plan.Strategy, FellBack: true, TrackNotHeldReason, TimeSpan.Zero);
                }

                throw new SplitException(
                    $"Exact cut failed while re-encoding the leading fragment of '{Path.GetFileName(inputPath)}'.");
            }

            await ThrowIfReadStoppedShortAsync(headRun, headPath, headLength, ok.Info, inputPath, ct).ConfigureAwait(false);

            // The head must be the frames it should be (T-190: not empty; T-191: the source's own frames of [Start, HeadEnd), in
            // number, starting on the first of them). A head that is not is a fall back, never a Done.
            if (_frames is not null && ok.Info.HasVideo
                && await CheckHeadAsync(_frames, inputPath, headPath, plan.Start, headEnd, ok.Info, ct).ConfigureAwait(false) is { } whyNot)
            {
                return new SmartCutResult(null, plan.Strategy, FellBack: true, whyNot, TimeSpan.Zero);
            }

            // The head is verified: its slice is done, even when ffmpeg printed no time= for a run this short.
            rowProgress.Reach(headShare);

            // --- 2. No copyable tail (request sits in the final GOP) -> the head IS the output. ---
            if (plan.Strategy == SmartCutStrategy.FullReencode)
            {
                if (SplitArgsBuilder.IsMatroskaContainer(ok.Info.Container)
                    && !await SoundStartsOnTimeAsync(inputPath, headPath, plan.Start, ok.Info, ct).ConfigureAwait(false))
                {
                    return new SmartCutResult(null, plan.Strategy, FellBack: true, SoundStartReason, TimeSpan.Zero);
                }

                MoveIntoPlace(headPath, outputPath);
                rowProgress.Complete();
                return new SmartCutResult(outputPath, plan.Strategy, false, null, plan.ReencodedDuration, plan.Start) { Warning = cutShort };
            }

            // T-331: the concat matches the head's streams to the source's by position. The MP4 muxer leaves out a sound track with no
            // packet in the head's window, and one left out ahead of the picture moves the picture up: the concat would then take the
            // source's sound for it, and the final had no video. Asked only of a file with sound ahead of its picture.
            if (ok.Info.HasVideo && !hevcJoint && !await HeadKeepsThePictureInPlaceAsync(headPath, ok.Info, ct).ConfigureAwait(false))
            {
                return new SmartCutResult(null, plan.Strategy, FellBack: true, SoundLayoutReason, TimeSpan.Zero);
            }

            // --- 3. One concat: the head, then the SOURCE ITSELF from the boundary keyframe, the sound from the source over
            //        the kept range (T-331), all stream copy. The kept bytes are written once, into the final. ---
            var headEndTime = plan.HeadEnd!.Value;
            var listPath = Path.Combine(tempDir, "concat.txt");
            // T-352 / T-360: a list of a source with sound has no outpoint; its end is the output's -t (JointCopy says why).
            // A Matroska source with no video is refused before, so its list never has one.
            var matroska = SplitArgsBuilder.IsMatroskaContainer(ok.Info.Container);
            var copiedFrom = headShare; // where the concat's slice of the row's fraction begins
            string list;
            if (hevcJoint)
            {
                // T-201: the copied part's own run gets half of what the head leaves of the row's fraction.
                copiedFrom = headShare + ((1d - headShare) / 2);
                var tailPath = await CopyHevcTailAsync(
                    inputPath, ok.Info, headEndTime, plan.End, tempDir, rowProgress.Slice(headShare, copiedFrom), ct).ConfigureAwait(false);
                if (tailPath is null)
                {
                    return new SmartCutResult(null, plan.Strategy, FellBack: true, NotAnIdrKeyframeReason, TimeSpan.Zero);
                }

                rowProgress.Reach(copiedFrom);
                list = SmartCutArgsBuilder.RenderHevcJointList(headPath, headEndTime - plan.Start, tailPath);
            }
            else
            {
                list = SmartCutArgsBuilder.RenderJointList(
                    headPath, headEndTime - plan.Start, inputPath, headEndTime, matroska || ok.Info.HasAudio ? null : plan.End, headFromZero: matroska);
            }

            await File.WriteAllTextAsync(listPath, list, ct).ConfigureAwait(false);

            // A Matroska joint drops everything shown from the next keyframe on (T-352). An MP4 or QuickTime joint does too (T-357):
            // its end goes by decoding times as well, and on a burst-style file the next burst's keyframe decodes before the end.
            // There the drop is made only with a probe to say the keyframe starts a closed GOP.
            var bounded = matroska || (_frames is not null && SplitArgsBuilder.IsMovContainer(ok.Info.Container));
            var drop = bounded && plan.End is { } cutEnd
                ? await NextGopStartAsync(_frames, inputPath, ok.Info, keyframes, cutEnd, ct).ConfigureAwait(false)
                : null;

            // ffmpeg's time= counts the concat's output time from the START of the head, so the whole kept range is the total
            // and the head's own part of it (already reported by the head's slice) is where the concat's slice begins.
            var kept = (plan.End ?? ok.Info.Duration) - plan.Start;
            var headFraction = kept > TimeSpan.Zero ? (headEndTime - plan.Start).TotalSeconds / kept.TotalSeconds : 0d;

            var concatArgs = hevcJoint
                ? SmartCutArgsBuilder.HevcJointCopy(
                    listPath, inputPath, plan.Start, plan.End - plan.Start, ok.Info, finalTemp, drop)
                : matroska
                ? SmartCutArgsBuilder.MatroskaJointCopy(
                    listPath, inputPath, plan.Start, plan.End - plan.Start, ok.Info, finalTemp, drop)
                : ok.Info.HasAudio
                    ? SmartCutArgsBuilder.JointCopy(listPath, inputPath, plan.Start, plan.End - plan.Start, ok.Info, finalTemp, drop)
                    : SmartCutArgsBuilder.SilentJointCopy(listPath, plan.Start, finalTemp, drop);
            writer.Apply(concatArgs);
            if (!JoinArgsBuilder.SatisfiesCopyInvariant(concatArgs.ToList()))
            {
                throw new SplitException(
                    "Internal error: built ffmpeg command violates the stream-copy invariant (would re-encode). Refusing to run.");
            }

            var concatRun = await _runner.RunAsync(
                concatArgs, kept, rowProgress.Slice(copiedFrom, 1d, headFraction), ct).ConfigureAwait(false);
            if (concatRun.ExitCode != 0 || !File.Exists(finalTemp))
            {
                // T-201: an HEVC head holds no sound, so a track the output cannot hold shows here, not at the head (T-331).
                if (hevcJoint && concatRun.StdErrText.Contains("Could not write header", StringComparison.Ordinal))
                {
                    return new SmartCutResult(null, plan.Strategy, FellBack: true, TrackNotHeldReason, TimeSpan.Zero);
                }

                throw new SplitException(
                    $"Exact cut failed while joining the fragments of '{Path.GetFileName(inputPath)}'.");
            }

            await ThrowIfReadStoppedShortAsync(concatRun, finalTemp, kept, ok.Info, inputPath, ct).ConfigureAwait(false);

            // T-352: on Matroska the copied part is checked too, as the head is: a file that looks done and is not was found three
            // ways (sound stored ahead, another timestamp scale, lossless H.264), and each passed a check of the head alone.
            // T-365: so is the copied part of a lossless file, and of one that could not be told: a wrong head there spoils every
            // copied picture with no error line. T-201: so is every HEVC joint, its head included.
            if ((matroska || hevc || lossless != false) && _frames is not null && ok.Info.HasVideo
                && !await CopiedPartMatchesAsync(_frames, inputPath, headPath, finalTemp, tempDir, plan, headEndTime, ok.Info, keyframes, hevc, ct)
                    .ConfigureAwait(false))
            {
                return new SmartCutResult(null, plan.Strategy, FellBack: true, HeadNotFrameExactReason, TimeSpan.Zero);
            }

            if (matroska && !await SoundStartsOnTimeAsync(inputPath, finalTemp, plan.Start, ok.Info, ct).ConfigureAwait(false))
            {
                return new SmartCutResult(null, plan.Strategy, FellBack: true, SoundStartReason, TimeSpan.Zero);
            }

            rowProgress.Reach(1d);
            MoveIntoPlace(finalTemp, outputPath);
            rowProgress.Complete();

            return new SmartCutResult(outputPath, plan.Strategy, false, null, plan.ReencodedDuration, plan.Start) { Warning = cutShort };
        }
        finally
        {
            await TempSweep.DeleteAsync(tempDir, SweepDelay).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// True when <paramref name="end"/> is a time inside a GOP: there is one, it is before the end of the file and it is not on a
    /// keyframe (within <see cref="SmartCutPlanner.OnKeyframeTolerance"/>). A lossless cut ends at a keyframe, so only then does it
    /// not end where it was asked to (T-224); an end on a keyframe, or at or past the end of the file, is exact either way. The
    /// end of the file is exact: the lossless pass drops a cut only when it is at or past the duration, so an end a few
    /// milliseconds short of it still snaps to a keyframe there.
    /// </summary>
    private static TimeSpan LatestEnd(MediaInfo info) =>
        info.Duration > TimeSpan.Zero && SplitArgsBuilder.IsMatroskaContainer(info.Container) && info.StartTime > TimeSpan.Zero
            ? info.StartTime + info.Duration // a Matroska Duration may be a length, counted from a start above zero (T-352)
            : info.Duration;

    private static bool EndIsInsideAGop(TimeSpan? end, IReadOnlyList<TimeSpan> keyframes, TimeSpan duration) =>
        end is { } e
        && (duration <= TimeSpan.Zero || e < duration) // a file that records no length (T-352): the end asked for is inside it
        && !SmartCutPlanner.IsOnKeyframe(e, keyframes);

    /// <summary>
    /// Why this Matroska or WebM cut cannot be made exactly, or null (T-352, SPEC-001 I46): the checks the engine makes before
    /// it writes, on a plan made from <paramref name="start"/>. The Bulk Cut row asks them too, so that before Run it says what
    /// the run would say. Null for a cut that is the lossless one anyway.
    /// </summary>
    public static async Task<string?> MatroskaFallbackReasonAsync(
        ISeekLandingProbe landing,
        IVideoFrameProbe frames,
        string path,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        TimeSpan start,
        TimeSpan? end,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(landing);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(keyframes);

        var plan = SmartCutPlanner.Plan(start, end, keyframes);
        var endTrim = plan.Strategy == SmartCutStrategy.PureCopy && EndIsInsideAGop(plan.End, keyframes, LatestEnd(info));
        if (plan.Strategy == SmartCutStrategy.PureCopy && !endTrim)
        {
            return null;
        }

        if (!await SeekLandsByAsync(landing, path, plan.Start, keyframes, ct).ConfigureAwait(false))
        {
            return SeekIndexReason;
        }

        // The frame snap the run makes (I43): a start just short of a keyframe becomes it, and the cut another shape.
        var asked = plan.Start;
        if (!endTrim
            && await frames.FirstVideoFrameAtOrAfterAsync(path, asked, ct).ConfigureAwait(false) is { } first
            && first != asked
            && (end is not { } last || first < last))
        {
            if (first - asked > MaxSnapShift(info))
            {
                return NoFrameNearReason;
            }

            plan = SmartCutPlanner.Plan(first, end, keyframes);
            endTrim = plan.Strategy == SmartCutStrategy.PureCopy && EndIsInsideAGop(plan.End, keyframes, LatestEnd(info));
            if (plan.Strategy == SmartCutStrategy.PureCopy && !endTrim)
            {
                return null;
            }
        }

        if (await MatroskaPlanReasonAsync(landing, frames, path, info, keyframes, plan, endTrim, asked, ct).ConfigureAwait(false)
            is { } reason)
        {
            return reason;
        }

        // The keyframe the head ends on (T-223), which the engine asks of every container.
        return plan.Strategy == SmartCutStrategy.HeadReencode
            && IsH264(info)
            && await IsIdrAsync(frames, path, plan.HeadEnd!.Value, ct).ConfigureAwait(false) is not true
                ? NotAnIdrKeyframeReason
                : null;
    }

    /// <summary>
    /// The checks of a Matroska plan after its start is final: a start the snap moved is asked again, the keyframe the copied
    /// part (or the end trim) starts at must be where a seek to it lands, and an end trim's next GOP must be closed.
    /// <paramref name="askedStart"/> is the start a seek was already asked about.
    /// </summary>
    private static async Task<string?> MatroskaPlanReasonAsync(
        ISeekLandingProbe landing,
        IVideoFrameProbe? frames,
        string path,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        SmartCutPlan plan,
        bool endTrim,
        TimeSpan askedStart,
        CancellationToken ct)
    {
        if ((plan.Start != askedStart && !await SeekLandsByAsync(landing, path, plan.Start, keyframes, ct).ConfigureAwait(false))
            || (endTrim && !await SeekLandsOnAsync(landing, path, NearestKeyframe(plan, keyframes), ct).ConfigureAwait(false))
            || (plan.Strategy == SmartCutStrategy.HeadReencode
                && !await SeekLandsOnAsync(landing, path, plan.HeadEnd!.Value, ct).ConfigureAwait(false)))
        {
            return SeekIndexReason;
        }

        // A Matroska end trim drops everything shown from the next keyframe on. Behind a keyframe that is not an IDR (an open
        // GOP) pictures shown before it need it, so such a file is not trimmed there.
        if (endTrim && frames is not null && await NextGopStartAsync(frames, path, info, keyframes, plan.End!.Value, ct).ConfigureAwait(false) is null
            && KeyframeAtOrAfter(plan.End!.Value, keyframes) is not null)
        {
            return NotAnIdrKeyframeReason;
        }

        return null;
    }

    /// <summary>
    /// The keyframe from which a Matroska, MP4 or QuickTime cut ending at <paramref name="end"/> may drop every picture: the first one shown at
    /// or after the end, when it starts a closed GOP (an H.264 or HEVC one must be an IDR). Null when there is none, or it is not.
    /// </summary>
    private static async Task<TimeSpan?> NextGopStartAsync(
        IVideoFrameProbe? frames, string path, MediaInfo info, IReadOnlyList<TimeSpan> keyframes, TimeSpan end, CancellationToken ct)
    {
        if (KeyframeAtOrAfter(end, keyframes) is not { } following)
        {
            return null;
        }

        return frames is not null && (IsH264(info) || SmartCutArgsBuilder.IsHevc(info)) && await IsIdrAsync(frames, path, following, ct).ConfigureAwait(false) is not true
            ? null
            : following;
    }

    /// <summary>The first keyframe of the list shown at or after <paramref name="time"/>, or null when the list holds none.</summary>
    private static TimeSpan? KeyframeAtOrAfter(TimeSpan time, IReadOnlyList<TimeSpan> keyframes)
    {
        foreach (var keyframe in keyframes)
        {
            if (keyframe >= time)
            {
                return keyframe;
            }
        }

        return null;
    }

    /// <summary>
    /// True when a seek aimed at <paramref name="time"/> lands on a keyframe shown no later than it (or on the file's first
    /// keyframe, when <paramref name="time"/> is before that): what an input seek needs to decode from, and what the reads of
    /// frame times need to see every frame from there on (T-352). A probe that cannot say, or a first packet that is not a
    /// keyframe, is not true.
    /// </summary>
    private static async Task<bool> SeekLandsByAsync(
        ISeekLandingProbe probe, string path, TimeSpan time, IReadOnlyList<TimeSpan> keyframes, CancellationToken ct)
    {
        var latest = keyframes.Count > 0 && keyframes[0] > time ? keyframes[0] : time;
        return await SeekAim.LandingAsync(probe, path, time, ct).ConfigureAwait(false) is { } landed
            && landed <= latest + SeekAim.LandingTolerance;
    }

    /// <summary>
    /// True when a seek aimed at <paramref name="keyframe"/> lands on it (T-352). The Bulk Cut row asks it too, so that before Run
    /// it names a bad seek index and not the keyframe question the same index left unanswered.
    /// </summary>
    public static async Task<bool> SeekLandsOnAsync(ISeekLandingProbe probe, string path, TimeSpan keyframe, CancellationToken ct) =>
        await SeekAim.LandingAsync(probe, path, keyframe, ct).ConfigureAwait(false) is { } landed
        && (landed - keyframe).Duration() <= SeekAim.LandingTolerance;

    /// <summary>
    /// A cut that starts on a keyframe and ends inside a GOP (T-224, SPEC-001 I71): the Exact joint without its head, a stream copy of the
    /// source itself, nothing re-encoded and the kept bytes written once. Two routes:
    ///
    /// <para><b>An MP4 or QuickTime source whose seek is known to land on the keyframe (T-280, SPEC-001 I75)</b> - one video stream, the
    /// probe can say where a seek lands (<see cref="ISeekLandingProbe"/>), the aim at the keyframe lands on it (or it is the file's first
    /// keyframe), and the probe answers the end's decoding-time bound (<see cref="ISeekLandingProbe.GetEndTrimBoundAsync"/>, asked with the
    /// last keyframe before the end): one input seek, <see cref="SmartCutArgsBuilder.EndTrimSeek"/>. The concat decides twice on decoding
    /// times, and a burst-style file (bursts of frames, long idle stretches) breaks both: its end copied the next burst's first packets or
    /// stopped before the burst's last frames, and its sound started at the keyframe's decoding time, 9 s early on the fixture. The seek
    /// keeps every video packet decoded before the end in the GOPs that start before it (the concat's set less a GOP that starts at or
    /// after the end, so T-220's overrun of up to <c>has_b_frames</c> frames stays), and the sound from the keyframe to the end.</para>
    ///
    /// <para><b>Every other case: the concat</b>, <see cref="SmartCutArgsBuilder.RenderEndTrimList"/> read by
    /// <see cref="SmartCutArgsBuilder.EndTrimConcat"/> (a source with no sound: an outpoint and the unchanged
    /// <see cref="JoinArgsBuilder.ConcatCopy"/>): an aim T-237 moved later than the keyframe or a landing it could not verify,
    /// two video streams, a probe that cannot say, and any other container the encoder gate admits (FLV, MXF). Its end is a decoding time to the
    /// concat demuxer, so on a source with B-frames the file keeps up to <c>has_b_frames</c> frames past it (T-220).</para>
    /// </summary>
    private async Task<SmartCutResult> TrimEndAsync(
        string inputPath,
        MediaInfo info,
        SmartCutPlan plan,
        IReadOnlyList<TimeSpan> keyframes,
        TimeSpan listInpoint,
        bool landsOnKeyframe,
        string outputPath,
        string tempDir,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        // The lossless cut starts on the keyframe the request sits on (within the planner's 10 ms): so does this one. The keyframe's
        // own time, not the request, because the demuxer's seek to an inpoint a few ms past it still lands on the keyframe and the
        // list should say what happens.
        var inpoint = NearestKeyframe(plan, keyframes);
        var end = plan.End!.Value;
        var finalTemp = Path.Combine(tempDir, "final" + Path.GetExtension(outputPath));
        var rowProgress = new RowProgress(progress);
        var writer = PartMuxer.For(info, Path.GetExtension(outputPath)); // T-346

        var bound = landsOnKeyframe ? await AskEndTrimBoundAsync(inputPath, info, inpoint, keyframes, end, ct).ConfigureAwait(false) : null;

        // T-352: a Matroska end trim is one input seek too, with no bound. The concat of an H.264 one held three sound packets from
        // before the start and showed the picture 53 to 75 ms late.
        var matroska = SplitArgsBuilder.IsMatroskaContainer(info.Container);
        if (bound is not null || matroska)
        {
            // T-280: -ss the keyframe minus the format start (I16), 2 ms early and floored to the microsecond (the builder's lead, review
            // rounds 1 and 2), -t to the same end (I17), the latch from the probe. The progress total and the reported start stay the keyframe's.
            var next = matroska && KeyframeAtOrAfter(end, keyframes) is { } following ? info.ToSeekOffset(following) : (TimeSpan?)null;
            var seek = writer.Apply(SmartCutArgsBuilder.EndTrimSeek(
                inputPath, info.ToSeekOffset(inpoint), end - inpoint, bound?.DropFrom, finalTemp, next));
            if (!SplitArgsBuilder.SatisfiesCopyInvariant(seek.ToList()))
            {
                throw new SplitException(
                    "Internal error: built ffmpeg command violates the stream-copy invariant (would re-encode). Refusing to run.");
            }

            await RunEndTrimAsync(seek, info, inputPath, end - inpoint, rowProgress, ct).ConfigureAwait(false);
            if (await HasPictureAsync(finalTemp, unreadableIsEmpty: matroska, ct).ConfigureAwait(false))
            {
                if (matroska && !await SoundStartsOnTimeAsync(inputPath, finalTemp, inpoint, info, ct).ConfigureAwait(false))
                {
                    return new SmartCutResult(null, plan.Strategy, FellBack: true, SoundStartReason, TimeSpan.Zero, EndSnapped: true);
                }

                rowProgress.Reach(1d);
                MoveIntoPlace(finalTemp, outputPath);
                rowProgress.Complete();
                return new SmartCutResult(outputPath, plan.Strategy, false, null, TimeSpan.Zero, inpoint);
            }

            // T-280 review round 1: the run exited 0 but its file holds no picture (a keyframe dropped by -copypriorss 0 with its GOP, or
            // anything else that leaves the video out): never moved into place. It is swept, and the cut is today's concat below, like any
            // cut off the route.
            File.Delete(finalTemp);
            if (matroska)
            {
                // T-352: the concat is not the way back for a Matroska file (its picture starts late).
                return new SmartCutResult(null, plan.Strategy, FellBack: true, SeekNotExactReason, TimeSpan.Zero, EndSnapped: true);
            }
        }

        // T-237: the list's inpoint is where a seek lands on the keyframe, asked of the demuxer before (ResolveEndTrimInpointAsync): the
        // keyframe's own time unless a seek aimed there lands on the keyframe before it. Nothing follows this entry, so the shift a later
        // inpoint makes to the file's timestamps moves nothing else. The progress total and the reported start stay the keyframe's.
        var listPath = Path.Combine(tempDir, "concat.txt");
        var list = SmartCutArgsBuilder.RenderEndTrimList(inputPath, listInpoint, info.HasAudio ? null : end);
        await File.WriteAllTextAsync(listPath, list, ct).ConfigureAwait(false);

        // T-360: with sound the end is the output's -t, counted from the list's inpoint.
        var concat = info.HasAudio
            ? SmartCutArgsBuilder.EndTrimConcat(listPath, end - listInpoint, finalTemp)
            : JoinArgsBuilder.ConcatCopy(listPath, finalTemp);
        writer.Apply(concat);
        if (!JoinArgsBuilder.SatisfiesCopyInvariant(concat.ToList()))
        {
            throw new SplitException(
                "Internal error: built ffmpeg command violates the stream-copy invariant (would re-encode). Refusing to run.");
        }

        await RunEndTrimAsync(concat, info, inputPath, end - inpoint, rowProgress, ct).ConfigureAwait(false);

        rowProgress.Reach(1d);
        MoveIntoPlace(finalTemp, outputPath);
        rowProgress.Complete();

        return new SmartCutResult(outputPath, plan.Strategy, false, null, TimeSpan.Zero, inpoint);
    }

    /// <summary>
    /// One end-trim run (T-224, T-280): ffmpeg's time= counts the run's output time, 0 .. End - keyframe, and the run owns the whole row's
    /// fraction (a concat after a seek whose file had no picture reports into the same slice, which never goes back). A run that exits
    /// non-zero or writes nothing is the end trim's one error.
    /// </summary>
    private async Task RunEndTrimAsync(
        FfmpegArgs args, MediaInfo info, string inputPath, TimeSpan total, RowProgress rowProgress, CancellationToken ct)
    {
        var output = args.ToList()[^1];
        var run = await _runner.RunAsync(args, total, rowProgress.Slice(0d, 1d), ct).ConfigureAwait(false);
        if (run.ExitCode != 0 || !File.Exists(output))
        {
            throw new SplitException(
                $"Exact cut failed while cutting the end of '{Path.GetFileName(inputPath)}'.");
        }

        await ThrowIfReadStoppedShortAsync(run, output, total, info, inputPath, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// T-415: ffmpeg takes a source it cannot go on reading as ended and exits 0, so a cut that reached the damage came out
    /// short and was reported done. The file it wrote is measured where ffmpeg says so (a failed read, or a file that stops
    /// short of itself): it reads ahead, and can meet the damage past the end of a cut that is whole.
    /// </summary>
    private async Task ThrowIfReadStoppedShortAsync(
        FfmpegResult run, string output, TimeSpan asked, MediaInfo source, string inputPath, CancellationToken ct)
    {
        if (!run.InputMayBeShort)
        {
            return;
        }

        var frame = source.VideoStreams.Count > 0 && source.VideoStreams[0].FrameRate is > 0 and var fps
            ? TimeSpan.FromSeconds(1 / fps)
            : TimeSpan.Zero;
        var slack = frame * 2 > ReadShortSlack ? frame * 2 : ReadShortSlack;
        if (await _probe.ProbeAsync(output, ct).ConfigureAwait(false) is ProbeResult.ProbeSucceeded { Info: var made }
            && made.Duration >= asked - slack)
        {
            return;
        }

        throw new SplitException(
            $"Exact cut failed: ffmpeg could not read '{Path.GetFileName(inputPath)}' to the end of the range (the file may be "
            + "damaged or cut off), so footage would be missing.");
    }

    /// <summary>
    /// How far short of the range a cut may be and still be whole, where two frames are less (T-415): the rounding of a cut's
    /// end to a frame and a sound packet.
    /// </summary>
    private static readonly TimeSpan ReadShortSlack = TimeSpan.FromMilliseconds(150);

    /// <summary>The span read for the first video packets of a seek's output (<see cref="HasPictureAsync"/>): its picture starts at the keyframe, about 0.</summary>
    private static readonly TimeSpan PictureCheckWindow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// True when the file the end trim's seek wrote holds a picture (T-280 review round 1): the probe reads it with a video stream, and, when
    /// the probe can read frame times, a video packet in its first <see cref="PictureCheckWindow"/>. A file the probe cannot read, one with
    /// no video stream (only the sound was kept) and one whose video stream holds no packet are not; frame times the probe cannot read are
    /// not called missing, the stream being there. Two ffprobe reads of the output's header and its first packets.
    /// </summary>
    private async Task<bool> HasPictureAsync(string output, bool unreadableIsEmpty, CancellationToken ct)
    {
        if (await _probe.ProbeAsync(output, ct).ConfigureAwait(false) is not ProbeResult.ProbeSucceeded { Info.HasVideo: true })
        {
            return false;
        }

        if (_frames is null)
        {
            return true;
        }

        var frames = await _frames.GetVideoFrameTimesAsync(output, TimeSpan.Zero, PictureCheckWindow, ct).ConfigureAwait(false);
        // T-352: a Matroska file with a video track and no packet in it answers null, so there null is no picture.
        return frames is null ? !unreadableIsEmpty : frames.Count > 0;
    }

    /// <summary>The keyframe an end trim starts on: the nearest one in the plan's list (within the planner's 10 ms of the request).</summary>
    private static TimeSpan NearestKeyframe(SmartCutPlan plan, IReadOnlyList<TimeSpan> keyframes) =>
        keyframes.OrderBy(k => (k - plan.Start).Duration()).First();

    /// <summary>
    /// The inpoint of an end trim's list (T-237): the keyframe's own time, or the first later aim the demuxer lands on the keyframe with
    /// when a seek aimed at the keyframe lands earlier (an MP4 or QuickTime file with B-frames and irregular frame times: the output
    /// began a whole GOP early and was reported Done). The aim stays before the next keyframe and before the cut's end, because an
    /// inpoint after the outpoint is an error ffmpeg stops on. <c>Unresolved</c> when the probe said and no aim lands on the keyframe.
    /// <c>LandsOnKeyframe</c> (T-280) when, on an MP4 or QuickTime source with the probe there, a seek aimed at the keyframe itself is known
    /// to land on it: the aim's outcome is <c>OnKeyframe</c>, or the keyframe is the file's first, where no aim is asked (the bound's own
    /// first read confirms it). False for <c>Unverified</c> and <c>Anchored</c>, which keep the concat.
    /// </summary>
    private async Task<(TimeSpan Inpoint, bool Unresolved, bool LandsOnKeyframe)> ResolveEndTrimInpointAsync(
        string inputPath, SmartCutPlan plan, IReadOnlyList<TimeSpan> keyframes, MediaInfo info, CancellationToken ct)
    {
        var keyframe = NearestKeyframe(plan, keyframes);
        if (!SplitArgsBuilder.IsMovContainer(info.Container) || _landing is null || keyframes.Count == 0)
        {
            return (keyframe, false, false);
        }

        if (keyframe <= keyframes[0])
        {
            return (keyframe, false, true);
        }

        var after = keyframe + TimeSpan.FromMilliseconds(1);
        var next = keyframes.FirstOrDefault(k => k > after);
        var upper = next > TimeSpan.Zero ? next : info.StartTime + info.Duration;
        var choice = await SeekAim.ChooseAsync(_landing, inputPath, keyframe, plan.End!.Value < upper ? plan.End!.Value : upper, ct).ConfigureAwait(false);
        return choice.Outcome switch
        {
            SeekAim.Outcome.Unresolved => (keyframe, true, false),
            SeekAim.Outcome.OnKeyframe => (choice.Aim, false, true),
            _ => (choice.Aim, false, false),
        };
    }

    /// <summary>
    /// The end trim's decoding-time bound (T-280), or null for the concat: asked only of an MP4 or QuickTime source with one video stream
    /// (the bound is read from the first video stream; a second real video track, a dual-lens camera say, keeps the concat) and a probe
    /// that can say where a seek lands. The last keyframe before the end is the plan list's. A probe that throws (anything but a
    /// cancellation) cannot say, which is the same as null.
    /// </summary>
    private async Task<EndTrimBound?> AskEndTrimBoundAsync(
        string inputPath, MediaInfo info, TimeSpan keyframe, IReadOnlyList<TimeSpan> keyframes, TimeSpan end, CancellationToken ct)
    {
        if (_landing is null || !SplitArgsBuilder.IsMovContainer(info.Container) || info.VideoStreams.Count != 1)
        {
            return null;
        }

        var lastKeyframe = keyframes.Where(k => k >= keyframe && k < end).DefaultIfEmpty(keyframe).Max();
        try
        {
            return await _landing.GetEndTrimBoundAsync(inputPath, keyframe, lastKeyframe, end, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The reason an end trim is not used when no seek aim lands on its keyframe (T-237, SPEC-001 I75). No parentheses and no internal terms.</summary>
    public const string SeekNotExactReason = "frame-exact cutting is not supported yet for this video's timestamps";

    /// <summary>
    /// Why a cut whose head could not keep the source's stream layout is not used (T-331). No parentheses and no internal terms
    /// (the row warning wraps the reason in its own parentheses and the user reads it).
    /// </summary>
    internal const string SoundLayoutReason = "frame-exact cutting is not supported yet for this video's sound track layout";

    /// <summary>
    /// True when the head's video streams sit at the source's own stream indices (T-331), or no sound track stands ahead of a
    /// video stream, where a dropped one cannot move the picture and nothing is asked. A head the probe cannot read is not true.
    /// </summary>
    private async Task<bool> HeadKeepsThePictureInPlaceAsync(string headPath, MediaInfo source, CancellationToken ct)
    {
        var lastPicture = source.VideoStreams.Max(v => v.Index);
        if (!source.AudioStreams.Any(a => a.Index < lastPicture))
        {
            return true;
        }

        return await _probe.ProbeAsync(headPath, ct).ConfigureAwait(false) is ProbeResult.ProbeSucceeded head
            && head.Info.VideoStreams.Select(v => v.Index).SequenceEqual(source.VideoStreams.Select(v => v.Index));
    }

    /// <summary>
    /// Why a cut into a file type that cannot hold one of the source's tracks is not made (T-331). No parentheses and no internal
    /// terms (the row warning wraps the reason in its own parentheses and the user reads it).
    /// </summary>
    internal const string TrackNotHeldReason = "frame-exact cutting is not supported for a track this file type cannot hold";

    /// <summary>
    /// Why a Matroska or WebM cut is not made when a seek does not land where the cut needs it (T-352, SPEC-001 I46): the file's
    /// seek index points past its keyframes. No parentheses and no internal terms beyond the index (the row warning wraps the
    /// reason in its own parentheses and the user reads it).
    /// </summary>
    public const string SeekIndexReason = "frame-exact cutting is not supported for a file whose seek index does not match its video";

    /// <summary>
    /// The length of a re-encode with no end on a Matroska source (T-352): far past any file, so it runs to the last picture.
    /// A Matroska Duration may be a length rather than the end time, or be missing, and a re-encode up to it lost the tail.
    /// </summary>
    private static readonly TimeSpan OpenEnd = TimeSpan.FromDays(1);

    /// <summary>Why a start with no video frame near it is not used (T-190). No parentheses.</summary>
    internal const string NoFrameNearReason = "the video has no frame within a few frames after the requested time";

    /// <summary>
    /// Why a head with no video frame is not used (T-190): the concat would take its streams from an audio-only file and drop
    /// the source's video, and the file would be Done and have no picture. No parentheses (the row warning wraps the reason).
    /// </summary>
    internal const string NoPictureReason = "no video frame lies in the part to re-encode, so the cut would have no picture";

    /// <summary>
    /// Why a cut whose copied part would start at a keyframe that is not an IDR picture is not used (T-223, SPEC-001 I70). No
    /// parentheses and no internal terms (the row warning wraps the reason in its own parentheses and the user reads it).
    /// </summary>
    public const string NotAnIdrKeyframeReason = "frame-exact cutting is not supported yet for this video's keyframe type";

    /// <summary>
    /// The probe's answer to "is the keyframe an IDR?"; a probe that throws (anything but a cancellation) cannot say, which is the
    /// same as null: a fall back, never an Exact cut on unknown ground (SPEC-001 I70).
    /// </summary>
    private static async Task<bool?> IsIdrAsync(IVideoFrameProbe frames, string path, TimeSpan keyframe, CancellationToken ct)
    {
        try
        {
            return await frames.IsIdrKeyframeAsync(path, keyframe, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the first video stream's H.264 parameters set the lossless transform bypass
    /// (<c>qpprime_y_zero_transform_bypass_flag</c>), read with ffmpeg's <c>trace_headers</c> filter over one packet: what
    /// tells a lossless file from a lossy 4:4:4 one, which ffprobe names alike (T-365). Null when it could not be read.
    /// </summary>
    private async Task<bool?> ReadTransformBypassAsync(string path, CancellationToken ct)
    {
        var args = FfmpegArgs.ForFfmpeg()
            .Input(path)
            .Raw("-map", "0:v:0", "-c", "copy", "-bsf:v", "trace_headers", "-frames:v", "1", "-f", "null")
            .Output("-");
        var run = await _runner.RunAsync(args, ct: ct).ConfigureAwait(false);
        var flags = TransformBypassFlag.Matches(run.StdErrText);
        return run.ExitCode != 0 || flags.Count == 0 ? null : flags.Any(m => m.Groups[1].Value == "1");
    }

    private static readonly Regex TransformBypassFlag = new(@"qpprime_y_zero_transform_bypass_flag\s+\d+\s*=\s*(\d)", RegexOptions.CultureInvariant);

    /// <summary>
    /// How many layers the first video stream's HEVC parameter sets state (T-201): 1 for an ordinary video, more with a
    /// transparency layer or a second view. Read like <see cref="ReadTransformBypassAsync"/>; null when it could not be read.
    /// </summary>
    private async Task<int?> ReadHevcLayersAsync(string path, MediaInfo info, CancellationToken ct)
    {
        var picture = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0:{info.VideoStreams[0].Index}");
        var args = FfmpegArgs.ForFfmpeg()
            .Input(path)
            .Raw("-map", picture, "-c", "copy", "-bsf:v", "trace_headers", "-frames:v", "1", "-f", "null")
            .Output("-");
        var run = await _runner.RunAsync(args, ct: ct).ConfigureAwait(false);
        var layers = HevcMaxLayers.Matches(run.StdErrText);
        return run.ExitCode != 0 || layers.Count == 0
            ? null
            : layers.Max(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) + 1;
    }

    private static readonly Regex HevcMaxLayers = new(@"vps_max_layers_minus1\s+\d+\s*=\s*(\d{1,2})\b", RegexOptions.CultureInvariant);

    /// <summary>
    /// The copied part of an HEVC joint, written to a file of its own in <paramref name="tempDir"/>
    /// (<see cref="SmartCutArgsBuilder.HevcTailCopy"/>, T-201) and made to start clean (<see cref="HevcTailStart"/>). Null when it does
    /// not start on a random access picture.
    /// </summary>
    private async Task<string?> CopyHevcTailAsync(
        string inputPath, MediaInfo info, TimeSpan from, TimeSpan? end, string tempDir, IProgress<double>? progress, CancellationToken ct)
    {
        var listPath = Path.Combine(tempDir, "tail.txt");
        await File.WriteAllTextAsync(listPath, SmartCutArgsBuilder.RenderEndTrimList(inputPath, from, null), ct).ConfigureAwait(false);

        var tailPath = Path.Combine(tempDir, "tail.mp4");
        var args = SmartCutArgsBuilder.HevcTailCopy(listPath, end - from, info, tailPath);
        if (!JoinArgsBuilder.SatisfiesCopyInvariant(args.ToList()))
        {
            throw new SplitException(
                "Internal error: built ffmpeg command violates the stream-copy invariant (would re-encode). Refusing to run.");
        }

        var length = (end ?? info.Duration) - from;
        var run = await _runner.RunAsync(args, length, progress, ct).ConfigureAwait(false);
        if (run.ExitCode != 0 || !File.Exists(tailPath))
        {
            throw new SplitException($"Exact cut failed while copying the kept part of '{Path.GetFileName(inputPath)}'.");
        }

        await ThrowIfReadStoppedShortAsync(run, tailPath, length, info, inputPath, ct).ConfigureAwait(false);
        return HevcTailStart.MakeClean(tailPath) ? tailPath : null;
    }

    /// <summary>True for an H.264 first video stream (the codec the IDR question is about).</summary>
    private static bool IsH264(MediaInfo info) =>
        info.HasVideo
        && (string.Equals(info.VideoStreams[0].CodecName, "h264", StringComparison.OrdinalIgnoreCase)
            || string.Equals(info.VideoStreams[0].CodecName, "avc1", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Why a head that is not the source's frames is not used (T-191). No parentheses and no internal terms (the row warning
    /// wraps the reason in its own parentheses and the user reads it).
    /// </summary>
    internal const string HeadNotFrameExactReason = "the cut cannot be made frame-exact for this video yet";

    /// <summary>
    /// The end-to-end check of the head the engine wrote (T-191, SPEC-001 I46): its frames against the source's. Null when the head
    /// passes, or when the SOURCE's frames cannot be told; otherwise the reason it is not used. A head that cannot be read never
    /// passes (T-352): a head with no video packet at all reads as that.
    ///
    /// <para>The input seek lands on the key frame before the Start by its DECODING time and decodes from there. Where that key
    /// frame has leading pictures - B-frames displayed before it that need the GOP before it (an open GOP, MPEG-4 part 2 with
    /// B-frames) - the decoder cannot output them, so a head that should hold the source's two frames of <c>[Start, HeadEnd)</c>
    /// holds one, starting a frame late, or none, with exit code 0. (The output seek decoded from the start of the file and had
    /// them.) So the head must hold exactly as many frames as the source has in the span it was cut from, the first at the head's
    /// time 0. A count or a first frame that does not match - also a variable-frame-rate source ffmpeg retimed, whatever the
    /// cause - is a fall back to the lossless cut. A head with none keeps its own reason (<see cref="NoPictureReason"/>).</para>
    /// </summary>
    private static async Task<string?> CheckHeadAsync(
        IVideoFrameProbe frames, string sourcePath, string headPath, TimeSpan start, TimeSpan headEnd, MediaInfo info, CancellationToken ct)
    {
        // The head's whole file is the question, so the window runs a second past its length: a frame beyond it would be an extra
        // frame (and an AVI head lists its last frame at the length itself, its times being decoding times).
        var head = await frames.GetVideoFrameTimesAsync(headPath, TimeSpan.Zero, headEnd - start + HeadReadSlack, ct).ConfigureAwait(false);
        if (head is null)
        {
            return HeadNotFrameExactReason; // a head that cannot be read is not passed (T-352)
        }

        if (head.Count == 0)
        {
            return NoPictureReason;
        }

        // Half a frame of the source's rate, at least 2 ms (the encoder's time base): the first frame of a head is at its time 0.
        var rate = info.VideoStreams.Count > 0 ? info.VideoStreams[0].FrameRate : null;
        var tolerance = rate is { } fps && double.IsFinite(fps) && fps > 0
            ? TimeSpan.FromSeconds(Math.Max(0.5 / fps, 0.002))
            : TimeSpan.FromSeconds(1d / 60);
        if (head[0] > tolerance)
        {
            return HeadNotFrameExactReason;
        }

        var source = await frames.GetVideoFrameTimesAsync(sourcePath, start, headEnd, ct).ConfigureAwait(false);
        return source is not null && source.Count != head.Count ? HeadNotFrameExactReason : null;
    }

    /// <summary>Why a Matroska result whose sound does not begin where it should is not used (T-352). No parentheses.</summary>
    internal const string SoundStartReason = "frame-exact cutting cannot keep the sound from the start for this file";

    /// <summary>How far before the start the source's sound is read from, to find packets stored ahead of their picture.</summary>
    private static readonly TimeSpan SoundReadBack = TimeSpan.FromSeconds(5);

    /// <summary>
    /// True when every sound track of a written Matroska file begins where the source's does (T-352): its first packet, counted
    /// from the file's first picture, is within a packet and a half of the source's first packet at or after
    /// <paramref name="start"/>, counted from the start. A Matroska seek lands on the picture's cluster, and sound stored ahead
    /// of the picture sits before it: up to 1.3 s was left out of a cut reported done. True when the probe cannot be asked
    /// about sound (a test's fake); false when it can and either file cannot be read.
    /// </summary>
    private async Task<bool> SoundStartsOnTimeAsync(string sourcePath, string outputPath, TimeSpan start, MediaInfo info, CancellationToken ct)
    {
        if (_sound is null || _frames is null || !info.HasAudio)
        {
            return true;
        }

        var picture = await _frames.GetVideoFrameTimesAsync(outputPath, TimeSpan.Zero, TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        if (picture is not { Count: > 0 })
        {
            return false;
        }

        var from = start > SoundReadBack ? start - SoundReadBack : TimeSpan.Zero;
        for (var i = 0; i < info.AudioStreams.Count; i++)
        {
            var index = info.AudioStreams[i].Index;
            var source = await _sound.GetSoundPacketTimesAsync(sourcePath, index, from, start + TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (source is null)
            {
                return false;
            }

            var wanted = source.Where(t => t >= start - TimeSpan.FromMilliseconds(1)).Take(2).ToList();
            if (wanted.Count == 0)
            {
                continue; // the track has no sound here
            }

            // The written file keeps the source's stream layout, so the track has the source's index.
            var written = await _sound.GetSoundPacketTimesAsync(outputPath, index, TimeSpan.Zero, SoundReadBack, ct).ConfigureAwait(false);
            if (written is not { Count: > 0 })
            {
                return false;
            }

            var packet = wanted.Count > 1 ? wanted[1] - wanted[0] : TimeSpan.FromMilliseconds(40);
            var late = written[0] - picture[0] - (wanted[0] - start);
            if (late > (packet * 1.5) + TimeSpan.FromMilliseconds(2))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>How many pictures after the joint are decoded and compared with the source's (<see cref="CopiedPartMatchesAsync"/>).</summary>
    private const int JointFramesCompared = 5;

    /// <summary>
    /// The check of a written Matroska or HEVC joint (T-352, T-201, SPEC-001 I46). Two questions, each of the final file against the source:
    ///
    /// <para><b>The pictures after the joint decode to the source's.</b> The final is decoded from its start, through the head,
    /// since a head's parameters can spoil what follows it only for a reader that came through them; the source is decoded
    /// from the keyframe the copied part starts at.</para>
    ///
    /// <para><b>The end is there, and on time.</b> Every picture of the source's last second before the end (from the last
    /// keyframe on for a cut with no end) has a picture in the final at the same time counted from the start.</para>
    ///
    /// <para>With <paramref name="checkHead"/> the head's pictures must also decode in the final as they do in the head's own file
    /// (T-201: parameter sets put in the wrong place spoil it).</para>
    ///
    /// <para>False also when either file cannot be read: what cannot be checked is not reported done.</para>
    /// </summary>
    private async Task<bool> CopiedPartMatchesAsync(
        IVideoFrameProbe frames,
        string sourcePath,
        string headPath,
        string finalPath,
        string tempDir,
        SmartCutPlan plan,
        TimeSpan headEnd,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        bool checkHead,
        CancellationToken ct)
    {
        // The copied pictures keep their own times, rounded to Matroska's millisecond, so half a frame of a sparse file's
        // average rate would be far too loose.
        var rate = info.VideoStreams[0].FrameRate;
        var tolerance = rate is { } fps && double.IsFinite(fps) && fps > 0
            ? TimeSpan.FromSeconds(Math.Clamp(0.5 / fps, 0.002, 0.01))
            : TimeSpan.FromSeconds(0.01);

        // The end. It is read from a second before the end, or from the last keyframe before it when that is earlier, so a
        // picture that stops well before the end still has something to be compared.
        var until = plan.End ?? headEnd + OpenEnd;
        var lastKeyframe = keyframes.Where(k => k < until).DefaultIfEmpty(headEnd).Max();
        var from = plan.End is { } end && end - TimeSpan.FromSeconds(1) < lastKeyframe ? end - TimeSpan.FromSeconds(1) : lastKeyframe;
        from = from > headEnd ? from : headEnd;
        var wanted = await frames.GetVideoFrameTimesAsync(sourcePath, from, until, ct).ConfigureAwait(false);
        var first = await frames.GetVideoFrameTimesAsync(finalPath, TimeSpan.Zero, TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        if (wanted is null || first is not { Count: > 0 })
        {
            return false;
        }

        var back = from - plan.Start - TimeSpan.FromSeconds(1);
        var got = await frames.GetVideoFrameTimesAsync(
            finalPath, back > TimeSpan.Zero ? back : TimeSpan.Zero, OpenEnd, ct).ConfigureAwait(false);
        if (got is null)
        {
            return false;
        }

        var at = 0;
        foreach (var picture in wanted)
        {
            var time = first[0] + (picture - plan.Start);
            while (at < got.Count && got[at] < time - tolerance)
            {
                at++;
            }

            if (at >= got.Count || got[at] > time + tolerance)
            {
                return false;
            }
        }

        // The pictures after the joint.
        var head = await frames.GetVideoFrameTimesAsync(headPath, TimeSpan.Zero, OpenEnd, ct).ConfigureAwait(false);
        var copied = await frames.GetVideoFrameTimesAsync(
            sourcePath, headEnd, plan.End is { } last && last < headEnd + TimeSpan.FromSeconds(1) ? last : headEnd + TimeSpan.FromSeconds(1), ct)
            .ConfigureAwait(false);
        if (head is null || copied is null)
        {
            return false;
        }

        var count = Math.Min(JointFramesCompared, copied.Count);
        if (count == 0 && !checkHead)
        {
            return true; // nothing is copied before the end
        }

        var seek = info.ToSeekOffset(headEnd) - TimeSpan.FromMilliseconds(1);
        var source = count == 0 ? Array.Empty<string>() : await PictureHashesAsync(
            sourcePath, seek > TimeSpan.Zero ? seek : TimeSpan.Zero, count, Path.Combine(tempDir, "source.md5"), ct).ConfigureAwait(false);
        var written = await PictureHashesAsync(
            finalPath, null, head.Count + count, Path.Combine(tempDir, "final.md5"), ct).ConfigureAwait(false);
        if (source.Count != count || written.Count != head.Count + count || !written.Skip(head.Count).SequenceEqual(source))
        {
            return false;
        }

        return !checkHead
            || written.Take(head.Count).SequenceEqual(
                await PictureHashesAsync(headPath, null, head.Count, Path.Combine(tempDir, "head.md5"), ct).ConfigureAwait(false));
    }

    /// <summary>The md5 of each of the first <paramref name="count"/> pictures of the first video stream, from <paramref name="seek"/>.</summary>
    private async Task<IReadOnlyList<string>> PictureHashesAsync(
        string path, TimeSpan? seek, int count, string listPath, CancellationToken ct)
    {
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-v", "error", "-noautorotate");
        if (seek is { } from)
        {
            args.Raw("-ss", SplitPlanner.ToFfmpegSeconds(from));
        }

        args.Input(path)
            .Raw("-map", "0:v:0", "-frames:v", count.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Raw("-fps_mode", "passthrough", "-f", "framemd5");
        var run = await _runner.RunAsync(args.Output(listPath), null, null, ct).ConfigureAwait(false);
        if (run.ExitCode != 0 || !File.Exists(listPath))
        {
            return Array.Empty<string>();
        }

        return (await File.ReadAllLinesAsync(listPath, ct).ConfigureAwait(false))
            .Where(line => line.Length > 0 && line[0] != '#')
            .Select(line => line[(line.LastIndexOf(',') + 1)..].Trim())
            .ToList();
    }

    /// <summary>How far past its length the head is read for its frames (<see cref="CheckHeadAsync"/>).</summary>
    private static readonly TimeSpan HeadReadSlack = TimeSpan.FromSeconds(1);

    /// <summary>How many frame intervals the start may move up to a frame (the next frame is normally under one away).</summary>
    internal const int SnapShiftFrames = 3;

    /// <summary>The largest move of the start when the video's frame rate is unknown.</summary>
    internal static readonly TimeSpan SnapShiftWhenRateUnknown = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The furthest the frame snap may move the start (T-190, third pass): <see cref="SnapShiftFrames"/> frame intervals of the
    /// first video stream's frame rate, or <see cref="SnapShiftWhenRateUnknown"/> when the rate is unknown or not usable. A
    /// frame further away than that is a gap in the picture, not the next frame.
    /// </summary>
    internal static TimeSpan MaxSnapShift(MediaInfo info)
    {
        var fps = info.VideoStreams.Count > 0 ? info.VideoStreams[0].FrameRate : null;
        return fps is { } rate && double.IsFinite(rate) && rate > 0
            ? TimeSpan.FromSeconds(SnapShiftFrames / rate)
            : SnapShiftWhenRateUnknown;
    }

    /// <summary>
    /// Copy-equivalent seconds per second of re-encoded video (T-191): a second of head the engine re-encodes costs this many
    /// times the wall time of a second it stream-copies. It weights the cut's two runs against each other
    /// (<see cref="SmartCutCost"/>), both in the row's own fraction (<c>w = h·k / (h·k + c)</c>) and in the Bulk Cut batch bar and
    /// time left, which weigh an Exact row by <c>h·k + c</c>. Chosen from the bench's <c>smart</c> scenario (T-191's and T-192's Build
    /// logs): at each cut position the row's measured head share of the wall time, head over head plus concat, is matched by
    /// <c>h·k / (h·k + c)</c>. T-191 fitted 38 to 244 (median 120, geometric mean 102) for a head at libx264's default <c>medium</c>
    /// preset and chose 100. T-192 encodes the head at <c>veryfast</c> (<see cref="SmartCutArgsBuilder.X264HeadPreset"/>), 1.5-1.9
    /// times faster, and re-measured it in one run with the medium head beside it: <c>k</c> 24 to 93 (median 57, geometric mean 51)
    /// on <c>4k</c>, <c>1080</c>, <c>g10</c> and <c>4k10m</c> at their named positions, against 39 to 150 (median 96, geometric
    /// mean 84) for the medium head of the same run, because a head now costs 0.2-0.6 s of wall time per second re-encoded and the
    /// concat 3-18 ms per second copied (its start-up included), and the concat's cost depends on the disk and the bitrate. 50 is the
    /// round number in that range. T-240 moved the head's rate factor from crf 20 to 18 (<see cref="SmartCutArgsBuilder.X264HeadCrf"/>)
    /// and re-timed the heads in an A B A B run of the same scenario on <c>4k</c>, <c>1080</c> and <c>g10</c>: a head took 0.96 to 1.07
    /// times as long (median 1.03, about the spread between two runs of one build) and the concat the same time, so <c>k</c> is still 50.
    /// The fixtures are libx264 only: an av1 head did not get faster and is weighed about half as heavy as it should be, which
    /// moves the bars' shape and the estimate, not what is cut (a vp9 head is faster since T-332, not re-fitted). It is approximate by nature and shapes only how the bars move, never what is cut: the row's
    /// fraction is monotonic whatever it is.
    /// </summary>
    public const double EncodeCostFactor = 50d;

    /// <summary>
    /// The highest fraction a RUN may report (T-191). 1.0 is reported once, by the engine, after the output is in place - never by
    /// an ffmpeg run, whose last <c>time=</c> reaches its total a moment before the file is closed and moved.
    /// </summary>
    internal const double MaxRunProgress = 0.999;

    /// <summary>
    /// One cut's reports into the row's fraction (T-191, SPEC-001 I69): a run reports into a slice of it, the value never goes
    /// below an earlier one, no run reports 1.0, and 1.0 is reported once, by <see cref="Complete"/>. Every call comes from the
    /// ffmpeg run in flight or from the engine between runs (the runner returns only after its stderr is read), and each is
    /// serialized by the lock anyway.
    /// </summary>
    private sealed class RowProgress
    {
        private readonly IProgress<double>? _sink;
        private readonly object _gate = new();
        private double _last;
        private bool _completed;

        public RowProgress(IProgress<double>? sink) => _sink = sink;

        /// <summary>
        /// The progress handed to a run: its fractions 0..1 land in <c>[<paramref name="lo"/>, <paramref name="hi"/>]</c>.
        /// <paramref name="from"/> is the run's own fraction at which the slice begins (the concat's <c>time=</c> starts at the head's
        /// length, which the head's slice already reported). Null when nobody listens, so the runner is handed no progress.
        /// </summary>
        public IProgress<double>? Slice(double lo, double hi, double from = 0d) =>
            _sink is null ? null : new SliceProgress(this, lo, hi, from);

        /// <summary>A run finished without reporting its slice's end (very short, or no <c>time=</c>): the row is at least there.</summary>
        public void Reach(double value) => Report(value);

        /// <summary>The output is in place: report 1.0, once.</summary>
        public void Complete()
        {
            lock (_gate)
            {
                if (_completed || _sink is null)
                {
                    return;
                }

                _completed = true;
                _last = 1d;
                _sink.Report(1d);
            }
        }

        private void Report(double value)
        {
            if (_sink is null || double.IsNaN(value))
            {
                return;
            }

            value = Math.Min(Math.Max(value, 0d), MaxRunProgress);
            lock (_gate)
            {
                if (_completed || value <= _last)
                {
                    return;
                }

                _last = value;
                _sink.Report(value);
            }
        }

        private sealed class SliceProgress : IProgress<double>
        {
            private readonly RowProgress _row;
            private readonly double _lo;
            private readonly double _hi;
            private readonly double _from;

            public SliceProgress(RowProgress row, double lo, double hi, double from)
            {
                _row = row;
                _lo = lo;
                _hi = hi;
                _from = from;
            }

            public void Report(double fraction)
            {
                var span = 1d - _from;
                var within = span > 0d ? Math.Clamp((fraction - _from) / span, 0d, 1d) : 1d;
                _row.Report(_lo + ((_hi - _lo) * within));
            }
        }
    }

    private static void MoveIntoPlace(string tempFile, string destination)
    {
        var dest = Path.GetFullPath(destination);
        if (File.Exists(dest))
        {
            File.Delete(dest);
        }

        File.Move(tempFile, dest);
    }

    /// <summary>How the sweep waits between tries; a test replaces it to release its hold, with no clock involved.</summary>
    internal Func<TimeSpan, Task> SweepDelay { get; set; } = Task.Delay;
}
