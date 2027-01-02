using System.Globalization;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.Core.Split;

/// <summary>
/// The SINGLE choke-point that builds every ffmpeg command the split engine runs. Both the
/// segment-muxer path and the per-segment fallback go through here, and neither ever emits
/// an encoder flag — the INVARIANT is that split is pure stream-copy (<c>-c copy</c>), never
/// a re-encode. Factored out so a unit test can inspect the produced token list and assert
/// <c>copy</c> is present and no encoder token (<c>-c:v x264</c>, <c>libx264</c>, <c>-crf</c>,
/// <c>-preset</c>, …) leaks in.
/// </summary>
public static class SplitArgsBuilder
{
    /// <summary>
    /// Encoder-ish tokens that must NEVER appear in a split invocation. Used both to build
    /// safe args and (in tests) to assert the invariant on any produced token list.
    /// </summary>
    public static readonly IReadOnlyList<string> ForbiddenEncoderTokens = new[]
    {
        "-c:v", "-c:a", "-vcodec", "-acodec", "-codec:v", "-codec:a",
        "-crf", "-preset", "-b:v", "-b:a", "-qp", "-x264-params", "-x265-params",
        "libx264", "libx265", "h264", "hevc", "aac", "libmp3lame", "mpeg4", "vp9", "libvpx",
        "-filter:v", "-filter:a", "-vf", "-af", "-filter_complex",
    };

    /// <summary>
    /// Build the SEGMENT-MUXER single-pass command for a contiguous full-file split:
    /// <c>-i in -map 0 -c copy -f segment -segment_times t1,t2,… [-segment_time_delta d] -reset_timestamps 1 outpattern</c>.
    /// Because every boundary is a keyframe, copy is clean. <paramref name="outputPattern"/> is
    /// an ffmpeg numbered pattern (e.g. <c>…/part%03d.mp4</c>), built by <see cref="SegmentPattern"/> so that a
    /// percent sign in the folder is not read as part of it (T-222).
    ///
    /// <para><b>The muxer's time base (T-219).</b> ffmpeg's segment muxer counts <c>-segment_times</c> from the first
    /// packet of its reference (video) stream and starts a segment at the first keyframe whose pts is at or after
    /// <c>time + that first pts − delta</c>, comparing in microseconds (libavformat <c>segment.c</c>). So the caller
    /// passes each boundary as keyframe time − the first keyframe's (<see cref="SplitEngine"/> does; T-340), and a
    /// <paramref name="segmentTimeDelta"/> of half a frame: without it a keyframe whose pts rounds a fraction of a
    /// microsecond below the target is skipped and the part ends one GOP late (every B-frame H.264/HEVC source, whose
    /// first packet sits a frame or two after zero). Half a frame can never reach an earlier keyframe, because keyframes
    /// are at least one frame apart. <see cref="TimeSpan.Zero"/> emits no <c>-segment_time_delta</c> token.</para>
    /// </summary>
    /// <param name="keepHiddenStart">
    /// True for a source that hides its first pictures (<see cref="HidesItsFirstPictures"/>, T-341): <c>-avoid_negative_ts disabled</c>, so
    /// they stay before the first part's start. By default ffmpeg moves everything up to zero for this muxer, which shows them.
    /// </param>
    /// <param name="segmentFrames">
    /// For a source whose packets carry no presentation time (<see cref="LacksPresentationTimes"/>, T-330): the video packet number each
    /// boundary keyframe has, counted from the first keyframe's, sent as <c>-segment_frames</c> in place of the times, which the muxer
    /// could compare with nothing. Null for every other source.
    /// </param>
    /// <param name="until">
    /// T-348: where the PICTURE stops, counted from the format start, for a source that hides its end (<see cref="DropFrom"/>). Null: the
    /// whole file. The sound is not touched: the demuxer itself ends it where the edit does.
    /// </param>
    /// <param name="clockStep">
    /// <see cref="ClockStepToAllow"/>: how far the source's decoding time may step before ffmpeg takes its clock for broken, or null for
    /// ffmpeg's own limit (T-376).
    /// </param>
    /// <param name="leftOut">The data tracks the part's name cannot be written with (<see cref="LeftOutTracks"/>, T-391).</param>
    /// <param name="unheard">The sounds the part is written without (<see cref="LeftOutSounds"/>, T-441).</param>
    /// <param name="segmentFormat">
    /// T-346: the muxer of each part, where the one its name picks cannot hold the source's tracks, or null;
    /// <paramref name="experimental"/> when it takes one only with <c>-strict -2</c> (<c>PartMuxer</c>).
    /// </param>
    public static FfmpegArgs SegmentMuxer(
        string inputPath,
        IReadOnlyList<TimeSpan> interiorSnappedCuts,
        string outputPattern,
        TimeSpan segmentTimeDelta,
        bool keepHiddenStart = false,
        IReadOnlyList<int>? segmentFrames = null,
        TimeSpan? until = null,
        int pictureOrdinal = 0,
        TimeSpan? clockStep = null,
        IReadOnlyList<int>? leftOut = null,
        IReadOnlyList<int>? unheard = null,
        TimeSpan? strayPast = null,
        string? segmentList = null,
        string? segmentFormat = null,
        bool experimental = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentNullException.ThrowIfNull(interiorSnappedCuts);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPattern);
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentTimeDelta, TimeSpan.Zero);

        if (interiorSnappedCuts.Count == 0)
        {
            throw new SplitException("Segment muxer needs at least one interior cut time.");
        }

        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y");
        AllowClockStep(args, clockStep);

        // T-321: the muxer cuts on no packet without a presentation time, which a program stream leaves off most of them.
        args.WithPresentationTimes(inputPath)
            .Input(inputPath)
            .Raw("-map", "0");
        LeaveOut(args, leftOut);
        LeaveOut(args, unheard);
        args.Raw("-c", "copy")
            .Raw("-f", "segment");

        // T-346: the muxer of each part, where the one its name picks cannot hold the tracks, and what it needs to take them.
        if (segmentFormat is not null)
        {
            args.Raw("-segment_format", segmentFormat);
        }

        var formatOptions = new List<string>(2);
        // T-346: by the muxer that writes the parts, which is not the name's where one is forced.
        if (NeedsNoTimecodeTrack(leftOut, segmentFormat is null ? outputPattern : "part." + segmentFormat))
        {
            formatOptions.Add("write_tmcd=0");
        }

        if (experimental)
        {
            formatOptions.Add("strict=-2");
        }

        if (formatOptions.Count > 0)
        {
            args.Raw("-segment_format_options", string.Join(":", formatOptions));
        }

        if (segmentFrames is not null)
        {
            args.Raw("-segment_frames", string.Join(",", segmentFrames.Select(n => n.ToString(CultureInfo.InvariantCulture))));
        }
        else
        {
            args.Raw("-segment_times", SplitPlanner.ToSegmentTimes(interiorSnappedCuts));
            if (segmentTimeDelta > TimeSpan.Zero)
            {
                args.Raw("-segment_time_delta", SplitPlanner.ToFfmpegSeconds(segmentTimeDelta));
            }
        }

        if (keepHiddenStart)
        {
            args.Raw("-avoid_negative_ts", "disabled");
        }

        FilterPicture(args, pictureOrdinal, until is { } stop ? "noise=drop=" + DropFrom(stop) : null, strayPast);

        // T-449: where each part really starts, asked of a file with two stretches at one time.
        if (segmentList is not null)
        {
            args.Raw("-segment_list", segmentList, "-segment_list_type", "csv");
        }

        return args
            .Raw("-reset_timestamps", "1")
            .Output(outputPattern);
    }

    /// <summary>
    /// T-222: the segment muxer's output pattern for the temp folder <paramref name="dir"/> and the output extension
    /// <paramref name="extension"/> (with its dot): <c>&lt;dir&gt;/part%03d&lt;ext&gt;</c>, where the one placeholder
    /// is the only percent sign left unescaped. ffmpeg expands EVERY percent sign of the pattern it is given
    /// (<c>%03d</c> is the part number, <c>%%</c> a literal percent, anything else an invalid template), so an output
    /// folder such as <c>D:\Videos\100% done</c> used to fail the whole Split with "Invalid segment filename template".
    /// The temp files then land in the real folder, and the engine reads them back by their real names.
    /// </summary>
    internal static string SegmentPattern(string dir, string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dir);
        ArgumentNullException.ThrowIfNull(extension);

        return Path.Combine(EscapeSegmentPatternLiteral(dir), "part%03d" + EscapeSegmentPatternLiteral(extension));
    }

    /// <summary>
    /// T-222: <paramref name="literal"/> with each percent sign doubled, so ffmpeg's filename-template expansion
    /// (<c>%%</c> becomes <c>%</c>) gives the text back unchanged. A folder named <c>%03d</c> is escaped like any other,
    /// so it cannot be taken for the placeholder.
    /// </summary>
    internal static string EscapeSegmentPatternLiteral(string literal)
    {
        ArgumentNullException.ThrowIfNull(literal);

        return literal.Replace("%", "%%", StringComparison.Ordinal);
    }

    /// <summary>
    /// Build the PER-SEGMENT command for one range <c>[start..end]</c> (T-049 subset extraction) —
    /// input-seek before <c>-i</c> for speed, then <c>-map 0 -c copy -avoid_negative_ts make_zero</c>
    /// so the copied segment starts at zero. <paramref name="end"/> may be null for "to end of file".
    ///
    /// <para><b>The seek's time base (T-219).</b> <paramref name="start"/> and <paramref name="end"/> are source
    /// timestamps (keyframe times), but ffmpeg's input <c>-ss</c> is an offset from the format's
    /// <paramref name="sourceStartTime"/> (<see cref="Media.MediaInfo.StartTime"/>, about 1.4 s on an MPEG-TS). The
    /// builder emits <c>-ss (start − sourceStartTime)</c>; passing the raw keyframe time on such a source seeked
    /// one GOP late. A start at or before the file's own start emits no <c>-ss</c>: the file is read from its start (T-245).
    /// So does a start of exactly zero, which is the plan's first part (T-339): when the format starts before 0 (sound that begins
    /// ahead of the picture, a transport stream whose clock wraps round) a seek would skip everything before 0. A later part on a
    /// keyframe before such a wrap has a negative time and is sought like any other (T-376).</para>
    ///
    /// <para>IMPORTANT ffmpeg semantics: because <c>-ss</c> is placed BEFORE <c>-i</c> (an INPUT
    /// seek), the input timeline is reset to zero at the seek point, so <c>-to</c> is measured from
    /// the seek point — i.e. it is effectively a DURATION, not an absolute source timestamp. This
    /// builder therefore emits <c>-to (end − seek point)</c>: <c>end − start</c> whenever the seek is not clamped
    /// (emitting the absolute end would over-run by <c>start</c>), and <c>end − sourceStartTime</c> when it is, so a part
    /// planned from 0 on a TS does not run <c>sourceStartTime</c> past its end, and one on a file that starts before 0 ends at its cut. Under stream copy <c>-to</c> acts on
    /// decoding timestamps, so on a B-frame source a part that has an end still keeps the next keyframe and the frame
    /// coded after it (T-220).</para>
    /// </summary>
    /// <param name="seekAnchor">
    /// <b>MP4 and QuickTime (T-237).</b> A source timestamp inside the part's first GOP, after <paramref name="start"/> and before
    /// the next keyframe (the engine's <c>SeekAim</c>, which asks the demuxer where a seek lands), that the input seek is aimed at
    /// instead of the keyframe itself. Every other container passes null and seeks to the keyframe. <c>-to</c> is measured from
    /// the anchor, the same way it is from the keyframe.
    /// </param>
    /// <param name="seekLead">
    /// <b>Matroska, AVI, FLV and MPEG-TS (T-234, T-245, T-330, T-336).</b> How much later than the keyframe this source's seek has to aim
    /// (<see cref="SeekLead"/>, less an FLV keyframe's decoding lag, or <see cref="TransportStreamLead"/>; either can be negative), or zero. It is
    /// added to <c>-ss</c>, and <c>-itsoffset</c> adds it to the input's timestamps, so they still count from the keyframe: <c>-to</c>,
    /// the chapters and the progress are those of a seek to the keyframe itself. Moving <c>-ss</c> alone is not enough: a part shorter than
    /// the lead would end before its own time zero, and ffmpeg refuses a <c>-to</c> of 0. Not used for a part read from the file's start.
    /// </param>
    /// <param name="keepHiddenStart">
    /// True for a source that hides its first pictures (<see cref="HidesItsFirstPictures"/>, T-341). A part read from the file's start then
    /// keeps its timestamps (<c>-avoid_negative_ts disabled</c>), so the output hides them as the source does; <c>make_zero</c> would move
    /// them, and their sound, into view. A part that starts later has none of them, and is written as ever.
    /// </param>
    /// <param name="clockStep">As <see cref="SegmentMuxer"/>'s (T-376).</param>
    /// <param name="dropBeforeStart">
    /// <b>MPEG-TS, after a still stretch longer than <see cref="LongStillLag"/> (T-376).</b> The keyframe is stored that long before it
    /// is shown, with the sound of the stretch behind it: <c>-copypriorss 0</c> leaves out what is shown before the part starts. A
    /// <paramref name="seekLead"/> that brings the seek to the file's start or before it emits no <c>-ss</c>: the file is read from
    /// its start, everything before the keyframe dropped the same way.
    /// </param>
    public static FfmpegArgs PerSegment(
        string inputPath,
        TimeSpan start,
        TimeSpan? end,
        TimeSpan sourceStartTime,
        string outputPath,
        TimeSpan? seekAnchor = null,
        TimeSpan seekLead = default,
        bool keepHiddenStart = false,
        TimeSpan? until = null,
        int pictureOrdinal = 0,
        TimeSpan? clockStep = null,
        bool dropBeforeStart = false,
        IReadOnlyList<int>? leftOut = null,
        IReadOnlyList<int>? unheard = null,
        TimeSpan? strayPast = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        // The seek offset from the format's start; none at (or before) the file's start, and none for the part planned from 0.
        var seekTarget = seekAnchor is { } anchor && anchor > start ? anchor : start;
        var seekOffset = seekTarget - sourceStartTime;
        if (start == TimeSpan.Zero || seekOffset <= TimeSpan.Zero)
        {
            seekOffset = TimeSpan.Zero;
            seekLead = TimeSpan.Zero;
        }

        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y");
        AllowClockStep(args, clockStep);
        if (seekLead != TimeSpan.Zero)
        {
            args.Raw("-itsoffset", SplitPlanner.ToFfmpegSeconds(seekLead));
        }

        if (seekOffset > TimeSpan.Zero && seekOffset + seekLead > TimeSpan.Zero)
        {
            // Never "-ss 0" (T-245): on an FLV or AVI with a video delay ffmpeg turns it into a time before the file, cannot seek
            // there, and goes on from where its stream probe stopped, one or two seconds in. Without it the file is read from its start.
            args.Raw("-ss", SplitPlanner.ToFfmpegSeconds(seekOffset + seekLead));
        }

        args.Input(inputPath);

        if (end is { } e)
        {
            // -to is relative to the input-seek point (sourceStartTime + seekOffset, i.e. max(start, sourceStartTime))
            // → pass the DURATION from there to the end, clamped ≥ 0.
            var duration = e - (sourceStartTime + seekOffset);
            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            args.Raw("-to", SplitPlanner.ToFfmpegSeconds(duration));
        }

        FilterPicture(
            args, pictureOrdinal, until is { } stop ? "noise=drop=" + DropFrom(stop - sourceStartTime - seekOffset) : null, strayPast);

        args.Raw("-map", "0");
        LeaveOut(args, leftOut);
        LeaveOut(args, unheard);
        args.Raw("-c", "copy");
        if (dropBeforeStart)
        {
            args.Raw("-copypriorss", "0");
        }

        if (NeedsNoTimecodeTrack(leftOut, outputPath))
        {
            args.Raw("-write_tmcd", "0");
        }

        return args
            .Raw("-avoid_negative_ts", keepHiddenStart && seekOffset == TimeSpan.Zero ? "disabled" : "make_zero")
            .Output(outputPath);
    }

    /// <summary>
    /// Build the command of one part of an MP4, QuickTime or Matroska file (T-371, SPEC-001 I82): an input seek; what is shown before the
    /// part is dropped, and what is shown from its end on. The part from the keyframe K to the keyframe E holds the pictures shown in
    /// [K, E) and the sound from <see cref="SmartCutArgsBuilder.EndTrimSeekLead"/> before K to as much before E. All times are source
    /// timestamps. <c>-to</c> and stream copy's own end test go by DECODING time, which on a file with idle stretches is far before the
    /// time a keyframe is shown; so the part's zero is W = K less the lead, the length is <c>-t</c>, and the pictures are dropped by the
    /// time they are shown.
    /// </summary>
    /// <param name="start">K, the keyframe the part starts on; null for the first part, read from the file's start (W is the format start).</param>
    /// <param name="aim">
    /// Where the input seek is aimed: a time at or before W (normally W itself) or an earlier keyframe's, whose landing is at or before K;
    /// null to read from the file's start. Not used for the first part.
    /// </param>
    /// <param name="end">E, the keyframe the next part starts on; null for the last part, which runs to the end.</param>
    /// <param name="until">For the last part (<paramref name="end"/> null) of a file that hides its end, the time it stops at (T-348).</param>
    /// <param name="keepEnd">True when E has leading pictures (an open GOP): they cannot be decoded without E, which is kept with them.</param>
    /// <param name="clampEarlyCues">
    /// T-377: for the first part of a file with subtitle tracks. A cue timed before the file's start (an MP4 subtitle track's first, empty,
    /// sample when the sound starts over a second late) is cut at zero, and one that ends there is dropped: left in, ffmpeg's MP4 reader
    /// moves the whole track to start at its first text.
    /// </param>
    /// <param name="side">
    /// T-377: the tracks that are not picture or sound, copied to a side file (<see cref="SideStreamsFile"/>). The part takes them from it,
    /// and only the picture and sound from the source, so the source is read no further than the part.
    /// </param>
    public static FfmpegArgs PerSegmentSeek(
        string inputPath,
        TimeSpan? start,
        TimeSpan? aim,
        TimeSpan? end,
        bool keepEnd,
        TimeSpan sourceStartTime,
        string outputPath,
        string? videoTimeBase = null,
        TimeSpan? until = null,
        bool clampEarlyCues = false,
        SideStreams? side = null,
        int pictureOrdinal = 0,
        IReadOnlyList<int>? leftOut = null,
        IReadOnlyList<int>? unheard = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var tick = TickOf(videoTimeBase);
        // Where the output shows the source time t: ffmpeg rounds the whole offset (-W) to the video's own ticks, half away from zero.
        double Written(TimeSpan t, TimeSpan zeroAt) => tick is { } s
            ? (Math.Round(t.TotalSeconds / s) + Math.Round(-(sourceStartTime + zeroAt).TotalSeconds / s, MidpointRounding.AwayFromZero)) * s
            : (t - sourceStartTime - zeroAt).TotalSeconds;
        // Half a tick beside a picture's time separates it from its neighbour at any frame rate; never under the times' own rounding.
        var margin = tick is { } step ? Math.Max(step / 2, 0.000005) : 0.000005;

        var lead = SmartCutArgsBuilder.EndTrimSeekLead;
        // W and E, counted from the format start as ffmpeg's input -ss is, floored to the microsecond ffmpeg reads.
        var zero = start is { } k ? Floored(k - sourceStartTime) - lead : TimeSpan.Zero;

        var args = FfmpegArgs.ForFfmpeg().Raw("-y");
        var seek = TimeSpan.Zero;
        if (start is not null)
        {
            if (aim is { } a)
            {
                seek = a == start.Value - lead ? zero : Floored(a - sourceStartTime);
            }

            var offset = seek > TimeSpan.Zero ? seek - zero : -zero;
            if (offset != TimeSpan.Zero)
            {
                args.Raw("-itsoffset", SplitPlanner.ToFfmpegSeconds(offset));
            }

            if (seek > TimeSpan.Zero)
            {
                args.Raw("-ss", SplitPlanner.ToFfmpegSeconds(seek));
            }
        }

        args.Input(inputPath);
        if (side is not null)
        {
            // An MP4 or QuickTime side file is sought where the source is, so a data track starts where it did; a Matroska one, which
            // holds none, is read whole. Both keep the source's times, which ffmpeg counts from the file's own start and seek.
            var sideSeek = side.Matroska || seek <= TimeSpan.Zero ? TimeSpan.Zero : sourceStartTime + seek - side.Start;
            sideSeek = sideSeek > TimeSpan.Zero ? sideSeek : TimeSpan.Zero;
            var shift = side.Start + sideSeek - sourceStartTime - zero;
            if (shift != TimeSpan.Zero)
            {
                args.Raw("-itsoffset", SplitPlanner.ToFfmpegSeconds(shift));
            }

            if (sideSeek > TimeSpan.Zero)
            {
                args.Raw("-ss", SplitPlanner.ToFfmpegSeconds(sideSeek));
            }

            args.Input(side.Path);
        }

        var terms = new List<string>();
        if (start is not null)
        {
            // An unknown time base: below 0, so K itself can never be taken for a picture before it.
            var first = tick is null ? 0 : Written(start.Value, zero) - margin;
            terms.Add(string.Create(CultureInfo.InvariantCulture, $"lt(pts*tb\\,{(first > 0 ? first.ToString("0.000000", CultureInfo.InvariantCulture) : "0")})"));
        }

        if (end is { } e)
        {
            // Each part ends the lead before E, where the next one starts; 2 µs less, so a packet exactly there is the next part's only.
            var at = Floored(e - sourceStartTime) - zero;
            var length = at - lead - TimeSpan.FromMicroseconds(2);
            args.Raw("-t", SplitPlanner.ToFfmpegSeconds(length > TimeSpan.Zero ? length : TimeSpan.Zero));

            // By where E itself is written: at a timescale of 24 or 30 the lead of W rounds away, at 480 it rounds up to a whole tick.
            var from = tick is null
                ? (keepEnd ? at + lead : at - lead - TimeSpan.FromMicroseconds(10)).TotalSeconds
                : Written(e, zero) + (keepEnd ? margin : -margin);
            terms.Add(string.Create(CultureInfo.InvariantCulture, $"gte(pts*tb\\,{from:0.000000})"));
        }

        // T-348: the last part of a file that hides its end.
        if (end is null && until is { } stop)
        {
            terms.Add(DropFrom(Floored(stop - sourceStartTime) - zero));
        }

        if (side is null)
        {
            args.Raw("-map", "0");
            LeaveOut(args, leftOut);
            LeaveOut(args, unheard);
        }
        else
        {
            foreach (var index in side.PictureAndSound)
            {
                args.Raw("-map", "0:" + index.ToString(CultureInfo.InvariantCulture));
            }

            args.Raw("-map", "1");
            if (side.Matroska)
            {
                args.Raw("-map", "-1:a"); // the side file's own sound, there only to make it a file
            }
        }

        args.Raw("-c", "copy");
        if (NeedsNoTimecodeTrack(leftOut, outputPath))
        {
            args.Raw("-write_tmcd", "0");
        }

        if (start is not null)
        {
            // Per stream: a bare -copypriorss drops the cover picture and the timecode track.
            args.Raw("-copypriorss:" + Picture(pictureOrdinal), "0", "-copypriorss:a", "0", "-copypriorss:s", "0");
        }

        args.Raw("-avoid_negative_ts", "disabled");
        if (terms.Count > 0)
        {
            // A picture with no time at all is left to the muxer, which refuses it: dropping it would write an unplayable file.
            args.Raw("-bsf:" + Picture(pictureOrdinal), $"noise=drop=not(eq(pts\\,nopts))*({string.Join("+", terms)})");
        }

        if (start is null && clampEarlyCues)
        {
            args.Raw("-bsf:s", EarlyCueFilter);
        }

        return args.Output(outputPath);
    }

    /// <summary>
    /// T-391 (SPEC-001 I88): the places of the source's data tracks ffprobe knows no codec for (a camera's <c>tmcd</c> timecode, an
    /// iPhone's <c>mebx</c> metadata) that a part named <paramref name="extension"/> cannot be written with. Most writers refuse them
    /// ("Could not find tag for codec none"). QuickTime (<c>.mov</c>) writes a timecode track whole, and any other such track with no
    /// sample description, which nothing can read back, so it keeps the timecode only. The places of <see cref="LeftOutNavigation"/>
    /// follow them.
    /// </summary>
    internal static IReadOnlyList<int> LeftOutTracks(MediaInfo info, string extension)
    {
        ArgumentNullException.ThrowIfNull(info);

        var quickTime = IsQuickTimeName(extension);
        var navigation = LeftOutNavigation(info, extension);
        if (info.UnreadableExtras is not { } unread || !(quickTime || RefusesUnreadData.Contains(extension, StringComparer.OrdinalIgnoreCase)))
        {
            return navigation;
        }

        return unread
            .Where(t => string.Equals(t.Type, "data", StringComparison.OrdinalIgnoreCase) && !(quickTime && IsTimecodeTrack(t)))
            .Select(t => t.Index)
            .Concat(navigation)
            .ToList();
    }

    /// <summary>
    /// T-444 (SPEC-001 I92, SPEC-003 I53): the places of a DVD's navigation track (its menu and chapter points, a data track of a
    /// <c>.vob</c>) that a file named <paramref name="extension"/> cannot be written with. ffmpeg knows the track, so <c>-map 0</c>
    /// carried it, and the MP4, MOV, Matroska, ASF, <c>.m2ts</c> and MPEG program stream writers refuse it ("Could not find tag
    /// for codec dvd_nav_packet", "Invalid media type data"). AVI's writer takes it, then fails or makes a file several times
    /// too large, since its packets come half a second apart. It is not footage: only a <c>.ts</c>, <c>.m2t</c> or <c>.mts</c>
    /// part holds it.
    /// </summary>
    internal static IReadOnlyList<int> LeftOutNavigation(MediaInfo info, string extension)
    {
        ArgumentNullException.ThrowIfNull(info);

        return TakesNavigation.Contains(extension, StringComparer.OrdinalIgnoreCase)
            ? Array.Empty<int>()
            : info.OtherTracks?.Where(IsDvdNavigation).Select(t => t.Index).ToList() ?? (IReadOnlyList<int>)Array.Empty<int>();
    }

    /// <summary>True for a DVD's navigation track.</summary>
    internal static bool IsDvdNavigation(StreamInfo track) => track.CodecName == "dvd_nav_packet";

    /// <summary>The output names ffmpeg was measured to write a DVD's navigation track into (ffmpeg n7.1.5).</summary>
    private static readonly string[] TakesNavigation = { ".ts", ".m2t", ".mts" };

    /// <summary>What a split or a join says where it left a DVD's navigation track out (T-444).</summary>
    internal const string NavigationNote = "The disc's navigation data (its menu and chapter points) was not copied.";

    /// <summary>
    /// T-441 (SPEC-001 I91): the places of the sounds of no known codec that a part named <paramref name="extension"/> is written
    /// without: those of <see cref="MediaInfo.UnreadSoundsBesideReadable"/>, unless ffmpeg copies them there whole without
    /// knowing them. It does from an AVI or ASF file into <c>.avi</c>, <c>.wmv</c> or <c>.asf</c>, which describe a sound alike,
    /// format tag and setup with it, and from a QuickTime or MP4 file into <c>.mov</c>, all but Apple's <c>apac</c>, whose
    /// decoder setup is lost there. Into <c>.mp4</c> or <c>.mkv</c> the writer refuses such a sound.
    /// </summary>
    internal static IReadOnlyList<int> LeftOutSounds(MediaInfo info, string extension)
    {
        ArgumentNullException.ThrowIfNull(info);

        bool Named(string name) => string.Equals(extension, name, StringComparison.OrdinalIgnoreCase);

        var unread = info.UnreadSoundsBesideReadable;
        if ((IsAviContainer(info.Container) || IsAsfContainer(info.Container)) && (Named(".avi") || Named(".wmv") || Named(".asf")))
        {
            return Array.Empty<int>();
        }

        return IsQuickTimeName(extension) && IsMovContainer(info.Container)
            ? unread.Where(i => info.AudioStreams.Any(a => a.Index == i && IsSpatialAudio(a))).ToList()
            : unread;
    }

    /// <summary>True for a sound tagged <c>apac</c>: Apple's Spatial Audio.</summary>
    private static bool IsSpatialAudio(StreamInfo sound) => string.Equals(sound.CodecTag, "apac", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a track tagged <c>tmcd</c>.</summary>
    internal static bool IsTimecodeTrack(StreamInfo track) => string.Equals(track.CodecTag, "tmcd", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a part name that ffmpeg's QuickTime writer takes.</summary>
    internal static bool IsQuickTimeName(string extension) => string.Equals(extension, ".mov", StringComparison.OrdinalIgnoreCase);

    /// <summary>The output names, besides <c>.mov</c>, whose muxer was measured to refuse such a track (ffmpeg n7.1.5).</summary>
    private static readonly string[] RefusesUnreadData =
        { ".mp4", ".m4v", ".3gp", ".3g2", ".f4v", ".mkv", ".webm", ".m2ts", ".mpg", ".mpeg", ".vob" };

    /// <summary>The names ffmpeg writes with an MP4-family writer, which makes a timecode track from a picture's tag.</summary>
    private static readonly string[] Mp4Writers = { ".mp4", ".m4v", ".3gp", ".3g2", ".f4v" };

    /// <summary>
    /// Takes the tracks of <see cref="LeftOutTracks"/>, or the sounds of <see cref="LeftOutSounds"/>, back out of a <c>-map 0</c>.
    /// </summary>
    private static void LeaveOut(FfmpegArgs args, IReadOnlyList<int>? leftOut)
    {
        foreach (var index in leftOut ?? Array.Empty<int>())
        {
            args.Raw("-map", "-0:" + index.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// T-391: with a data track left out, an MP4 writer makes a timecode track of its own from the picture's <c>timecode</c> tag. That
    /// is the source's start, wrong for every later part, so it is told to write none. Only those writers are told: the segment muxer
    /// refuses an option its muxer does not know, and QuickTime keeps the source's own timecode track.
    /// </summary>
    private static bool NeedsNoTimecodeTrack(IReadOnlyList<int>? leftOut, string outputPath) =>
        leftOut is { Count: > 0 } && Mp4Writers.Contains(Path.GetExtension(outputPath), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The picture's stream specifier in an output of <c>-map 0</c>, which keeps the source's order: <c>v:0</c> is a cover stored ahead of
    /// the picture (<see cref="MediaInfo.PictureOrdinal"/>, T-343).
    /// </summary>
    private static string Picture(int ordinal) => "v:" + ordinal.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The one bitstream filter chain of the part's picture: <paramref name="drop"/> (T-348), and, with
    /// <paramref name="strayPast"/> (T-449), a presentation time further than that from its decoding time put at it.
    /// <c>-fflags +genpts</c> works a program stream's missing presentation time out from the packets after it, also across a
    /// place where the clock moves, which put that one picture as far out as the clock moved. A picture with no time of either
    /// kind is left so: H.264 in a program stream has many, and its decoding time is not when it is shown.
    /// </summary>
    private static void FilterPicture(FfmpegArgs args, int pictureOrdinal, string? drop, TimeSpan? strayPast)
    {
        var mend = strayPast is { } most
            ? "setts=pts=if(eq(PTS\\,NOPTS)+eq(DTS\\,NOPTS)\\,PTS\\,if(gt(abs(PTS-DTS)*TB\\,"
                + SplitPlanner.ToFfmpegSeconds(most) + ")\\,DTS\\,PTS))"
            : null;
        var filters = string.Join(",", new[] { drop, mend }.Where(f => f is not null));
        if (filters.Length > 0)
        {
            args.Raw("-bsf:" + Picture(pictureOrdinal), filters);
        }
    }

    /// <summary>T-377: drops a cue that ends before zero, and starts one that began before it at zero, its end unchanged.</summary>
    internal const string EarlyCueFilter =
        "noise=drop=lt(pts\\,0)*lte((pts+duration)*tb\\,0),setts=pts=max(PTS\\,0):dts=max(DTS\\,0):duration=DURATION+min(PTS\\,0)";

    /// <summary>
    /// T-377: the command that copies every track that is not picture or sound (subtitles, cover pictures, data, attachments) to
    /// <paramref name="outputPath"/>, at the source's own times. It reads the whole source, once for a split. A Matroska side file also
    /// gets a moment of silence: with attachments alone it has no packet, and ffmpeg writes such a file broken.
    /// </summary>
    public static FfmpegArgs SideStreamsFile(string inputPath, string outputPath, bool matroska, IReadOnlyList<int>? leftOut = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-copyts")
            .Input(inputPath);
        if (matroska)
        {
            args.Raw("-f", "lavfi", "-t", "0.01").Input("anullsrc=r=8000:cl=mono");
        }

        args.Raw("-map", "0", "-map", "-0:V", "-map", "-0:a");
        LeaveOut(args, leftOut);
        if (matroska)
        {
            args.Raw("-map", "1:a");
        }

        return args
            .Raw("-map_chapters", "-1")
            .Raw("-c", "copy")
            .Raw("-avoid_negative_ts", "disabled")
            .Output(outputPath);
    }

    /// <summary>
    /// T-348: the noise filter's term that drops the pictures from <paramref name="at"/> on, a time of the output, by DECODING time: a
    /// picture a shown one is built from is decoded before it, so it is kept, and a few past the end with it.
    /// </summary>
    private static string DropFrom(TimeSpan at) =>
        string.Create(CultureInfo.InvariantCulture, $"gte(dts*tb\\,{at.TotalSeconds - 0.001:0.000000})");

    /// <summary>The seconds of one tick of a stream's time base (<c>1/480</c>), or null when it is not known.</summary>
    private static double? TickOf(string? timeBase)
    {
        var parts = timeBase?.Split('/');
        return parts is { Length: 2 }
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den)
            && num > 0 && den > 0
            ? num / den
            : null;
    }

    /// <summary>
    /// True for an output name whose muxer keeps the route's times (T-371): the MP4, QuickTime and Matroska names. The route writes with
    /// <c>-avoid_negative_ts disabled</c>, and another muxer (an MP4 named <c>.flv</c>) stores its first decoding times, which are below 0,
    /// as huge ones.
    /// </summary>
    internal static bool KeepsRouteTimes(string extension) =>
        RouteExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

    private static readonly string[] RouteExtensions = { ".mp4", ".m4v", ".mov", ".3gp", ".3g2", ".f4v", ".mkv", ".webm" };

    private static TimeSpan Floored(TimeSpan t) => TimeSpan.FromTicks(t.Ticks - (t.Ticks % TimeSpan.TicksPerMicrosecond));

    /// <summary>
    /// Build the command of one part of an ASF file (<c>.wmv</c>), which no aim of a seek starts on its keyframe reliably (T-337): the
    /// input is read from <paramref name="seekFrom"/>, a time well before <paramref name="start"/> (null: from the file's start), and every
    /// packet before the keyframe is dropped on the output's side. All times are source timestamps.
    ///
    /// <para><c>-itsoffset</c> moves the input's timestamps so that the keyframe is at zero (<see cref="DropRounding"/> after it), and an
    /// OUTPUT <c>-ss 0</c> drops what is below zero. The part then counts from its keyframe like any other: <c>-to</c> is
    /// <c>end − start</c>, and its chapters and its progress are those of a seek to the keyframe.</para>
    /// </summary>
    public static FfmpegArgs PerSegmentFromBefore(
        string inputPath,
        TimeSpan start,
        TimeSpan? end,
        TimeSpan sourceStartTime,
        string outputPath,
        TimeSpan? seekFrom,
        IReadOnlyList<int>? unheard = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        // ffmpeg counts the input from where it is read, so the keyframe is this much after zero until the offset takes it off.
        var readFrom = seekFrom ?? sourceStartTime;
        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-itsoffset", SplitPlanner.ToFfmpegSeconds(readFrom + DropRounding - start));
        if (seekFrom is not null)
        {
            args.Raw("-ss", SplitPlanner.ToFfmpegSeconds(readFrom - sourceStartTime));
        }

        args.Input(inputPath).Raw("-ss", "0");
        if (end is { } e)
        {
            args.Raw("-to", SplitPlanner.ToFfmpegSeconds(e - start));
        }

        args.Raw("-map", "0");
        LeaveOut(args, unheard);
        return args
            .Raw("-c", "copy")
            .Raw("-avoid_negative_ts", "make_zero")
            .Output(outputPath);
    }

    /// <summary>
    /// The reading of an ASF part starts this much before its keyframe, on top of the file's preroll (<see cref="AsfHeader"/>): the
    /// preroll is what the sound can be ahead of the picture by, and this is for a writer that keeps to it only roughly.
    /// </summary>
    internal static readonly TimeSpan AsfRewindMargin = TimeSpan.FromSeconds(2);

    /// <summary>The keyframe is put half of ASF's millisecond after zero, so rounding cannot drop the keyframe itself.</summary>
    internal static readonly TimeSpan DropRounding = TimeSpan.FromMicroseconds(500);

    /// <summary>
    /// What ffmpeg takes off an input seek's target by itself: <c>3 * 1000000 / 23</c> microseconds (<c>ffmpeg_demux.c</c>), when the
    /// container's demuxer does not say it seeks by presentation time and any stream has a video delay (ffprobe <c>has_b_frames</c> above
    /// 0). Measured on n7.1.5 at 24, 25, 29.97 and 60 fps, with and without sound, H.264 and HEVC: the first aim that lands on a Matroska
    /// keyframe is 0.1299 s after it (this, less the half millisecond Matroska's usual time unit rounds away), and none is needed without
    /// a delay.
    /// </summary>
    internal static readonly TimeSpan FfmpegSeekOffset = TimeSpan.FromMicroseconds(130_434);

    /// <summary>
    /// The probe's times are rounded to a microsecond, so a keyframe of a file with a finer time unit can be a hair later than its time
    /// here; a seek must not aim before it. More would be too much: half a millisecond already rounds up to the next one.
    /// </summary>
    internal static readonly TimeSpan SeekRounding = TimeSpan.FromMicroseconds(1);

    /// <summary>
    /// The <c>seekLead</c> of <see cref="PerSegment"/> for <paramref name="info"/> (T-245, T-330). <see cref="FfmpegSeekOffset"/> plus
    /// <see cref="SeekRounding"/> for a Matroska, AVI or FLV source when any video stream has a delay, the condition ffmpeg itself goes
    /// by; <see cref="SeekRounding"/> alone for a Matroska source without one; zero otherwise. The seek then aims at the keyframe itself, so it lands on it however close the next one is, on a
    /// last GOP of a single frame, and in a file whose cues are earlier than its keyframes (by less than a GOP). T-234 aimed just before
    /// the next keyframe instead, which failed in all three.
    /// </summary>
    internal static TimeSpan SeekLead(MediaInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        var matroska = IsMatroskaContainer(info.Container);
        if (info.VideoStreams.Any(v => v.VideoDelay > 0))
        {
            return matroska || IsAviContainer(info.Container) || IsFlvContainer(info.Container)
                ? FfmpegSeekOffset + SeekRounding
                : TimeSpan.Zero;
        }

        return matroska ? SeekRounding : TimeSpan.Zero;
    }

    /// <summary>
    /// How far a transport or program stream's decoding time may step before ffmpeg takes its clock for broken, by its own default.
    /// </summary>
    internal static readonly TimeSpan FfmpegClockStep = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The step ffmpeg is to allow (<c>-dts_delta_threshold</c>) on a stream whose longest gap to keep, in its picture or sound, is
    /// <paramref name="longestStep"/> (T-448: a program stream's too), or null where its own limit does (T-376). Past that limit ffmpeg takes the still for a
    /// broken clock and moves the packets, and the cuts are planned on the file's own times, so a moved packet is a packet in the wrong
    /// part. No more than the still and a second: ffmpeg needs the same limit to undo the 33-bit clock's 95,444 s, which its reading of
    /// a wrapped clock puts in, after a seek far into a long file and where a clock goes back.
    /// </summary>
    internal static TimeSpan? ClockStepToAllow(TimeSpan? longestStep) =>
        longestStep > FfmpegClockStep ? longestStep + TimeSpan.FromSeconds(1) : null;

    private static void AllowClockStep(FfmpegArgs args, TimeSpan? clockStep)
    {
        if (clockStep is { } step)
        {
            args.Raw("-dts_delta_threshold", SplitPlanner.ToFfmpegSeconds(step));
        }
    }

    /// <summary>
    /// A keyframe decoded longer than this before it is shown ends a long still stretch: the sound of the stretch is stored after it, so
    /// its part leaves out what is shown before it and a split into all parts writes one run a part (T-376).
    /// </summary>
    internal static readonly TimeSpan LongStillLag = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The <c>seekLead</c> of <see cref="PerSegment"/> for the MPEG-TS part that starts at <paramref name="keyframe"/> (T-336). A transport
    /// stream is sought by DECODING time, and stream copy then drops everything up to the first keyframe it reads. So the plain seek is
    /// right, and is kept (zero), whenever the first keyframe decoded at or after its target is this one: it also keeps the sound, and a
    /// second picture, that the file stores just before the keyframe. Otherwise the seek aims <see cref="FfmpegSeekOffset"/> before the
    /// keyframe's decoding time, or, when another keyframe is decoded in that stretch, at the decoding time itself.
    /// </summary>
    /// <param name="keyframe">The part's keyframe by both of its times.</param>
    /// <param name="keyframes">Every keyframe of the picture by both of its times.</param>
    /// <param name="videoDelay">True when any video stream has a delay: ffmpeg then takes <see cref="FfmpegSeekOffset"/> off the target.</param>
    internal static TimeSpan TransportStreamLead(KeyframeSeekPoint keyframe, IReadOnlyList<KeyframeSeekPoint> keyframes, bool videoDelay)
    {
        var lag = keyframe.Presentation - keyframe.Decoding;
        var takenOff = videoDelay ? FfmpegSeekOffset : TimeSpan.Zero;
        bool ReadsItFirst(TimeSpan target) =>
            target <= keyframe.Decoding && !keyframes.Any(k => k.Decoding >= target && k.Decoding < keyframe.Decoding);

        if (ReadsItFirst(keyframe.Presentation - takenOff))
        {
            return TimeSpan.Zero;
        }

        return ReadsItFirst(keyframe.Decoding - FfmpegSeekOffset)
            ? takenOff - FfmpegSeekOffset - lag
            : takenOff + SeekRounding - lag;
    }

    /// <summary>
    /// True for a source whose video packets have no presentation time: an AVI with a video delay (T-330), which stores one time per
    /// packet and ffmpeg takes it for the decoding time. The segment muxer then cuts on none of them.
    /// </summary>
    internal static bool LacksPresentationTimes(MediaInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        return IsAviContainer(info.Container) && info.VideoStreams.Any(v => v.VideoDelay > 0);
    }

    /// <summary>
    /// True for a source whose packets hold no time a picture is shown, so an open group cannot be seen in them (T-378): an AVI and an ASF
    /// keep one time per packet, and ffmpeg gives an H.264 MXF the decoding time as both.
    /// </summary>
    internal static bool HoldsNoShownTimes(string? container, string codec) =>
        IsAviContainer(container) || IsAsfContainer(container)
        || (string.Equals(container, "mxf", StringComparison.OrdinalIgnoreCase) && string.Equals(codec, "h264", StringComparison.OrdinalIgnoreCase));

    /// <summary>True for ffprobe's <c>format_name</c> of an AVI file (<c>avi</c>); null or blank is false.</summary>
    internal static bool IsAviContainer(string? container) => string.Equals(container, "avi", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for ffprobe's <c>format_name</c> of an FLV file (<c>flv</c>); null or blank is false.</summary>
    internal static bool IsFlvContainer(string? container) => string.Equals(container, "flv", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for ffprobe's <c>format_name</c> of an MPEG transport stream (<c>mpegts</c>: <c>.ts</c>, <c>.m2ts</c>); null or blank is false.</summary>
    internal static bool IsTransportStreamContainer(string? container) => string.Equals(container, "mpegts", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for ffprobe's <c>format_name</c> of a Matroska or WebM file (<c>matroska,webm</c>); null or blank is false.</summary>
    internal static bool IsMatroskaContainer(string? container) =>
        !string.IsNullOrWhiteSpace(container) && container.Contains("matroska", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for ffprobe's <c>format_name</c> of an MP4 or QuickTime file (<c>mov,mp4,m4a,3gp,3g2,mj2</c>); null or blank is false.</summary>
    internal static bool IsMovContainer(string? container) =>
        !string.IsNullOrWhiteSpace(container)
        && (container.Contains("mp4", StringComparison.OrdinalIgnoreCase) || container.Contains("mov", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The names of the MP4 and QuickTime family whose parts, written by ffmpeg, hide a picture both ways (one part, all parts). An
    /// <c>.f4v</c> is of the family and is left out: its all-parts split shows them whatever the option.
    /// </summary>
    private static readonly string[] MovExtensions = { ".mp4", ".m4v", ".mov", ".3gp", ".3g2" };

    /// <summary>
    /// T-341: true when the source has pictures before its start that it does not show, and a part written under <paramref name="extension"/>
    /// can hide them as well. An MP4 or QuickTime file cut without re-encoding (by ffmpeg, a trimming tool, a phone) keeps everything from
    /// the keyframe before the cut and hides what comes before the cut with an edit list, so <paramref name="copyStart"/>, where a stream copy of
    /// the video starts (T-340), is before the video's own start. A difference under a millisecond is rounding.
    /// </summary>
    internal static bool HidesItsFirstPictures(MediaInfo info, TimeSpan? copyStart, string extension) =>
        HidesPicturesBeforeItsStart(info, copyStart) && HidesHiddenFootage(extension);

    /// <summary>True for an output name whose muxer can hide what is before a part's start (T-341, T-348).</summary>
    internal static bool HidesHiddenFootage(string extension) => MovExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The half of <see cref="HidesItsFirstPictures"/> that is about the source alone (T-347): an MP4 or QuickTime file whose picture,
    /// copied, starts before the picture it shows. A Join asks this one, since what such a clip hides is squeezed into the joint
    /// whatever the output is called. <paramref name="picture"/> is the video stream <paramref name="copyStart"/> is of, the first
    /// one when not said.
    /// </summary>
    internal static bool HidesPicturesBeforeItsStart(MediaInfo info, TimeSpan? copyStart, StreamInfo? picture = null)
    {
        ArgumentNullException.ThrowIfNull(info);

        return IsMovContainer(info.Container)
            && info.VideoStreams.Count > 0
            && copyStart < ((picture ?? info.VideoStreams[0]).StartTime ?? info.StartTime) - TimeSpan.FromMilliseconds(1);
    }

    /// <summary>True for ffprobe's <c>format_name</c> of an ASF file (<c>asf</c>: <c>.wmv</c>, <c>.asf</c>); null or blank is false.</summary>
    internal static bool IsAsfContainer(string? container) =>
        !string.IsNullOrWhiteSpace(container) && container.Contains("asf", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True if the token list satisfies the split invariant: it contains a bare <c>copy</c>
    /// token AND none of <see cref="ForbiddenEncoderTokens"/>. The engine asserts this on
    /// every command before launching; tests assert it on the built args directly.
    /// </summary>
    public static bool SatisfiesCopyInvariant(IReadOnlyList<string> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        var hasCopy = tokens.Any(t => string.Equals(t, "copy", StringComparison.Ordinal));
        if (!hasCopy)
        {
            return false;
        }

        foreach (var token in tokens)
        {
            foreach (var forbidden in ForbiddenEncoderTokens)
            {
                if (string.Equals(token, forbidden, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
