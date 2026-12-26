using System.Collections.Concurrent;
using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// The synthetic sources of <see cref="LosslessBoundaryIntegrationTests"/>, generated once per class run in a temp
/// folder of their own (never a user's video) and deleted afterwards.
/// </summary>
public sealed class LosslessBoundaryFixtures : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _made = new();

    public LosslessBoundaryFixtures()
    {
        Dir = Path.Combine(Path.GetTempPath(), "vsj-lossless-boundary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
    }

    public string Dir { get; }

    /// <summary>The shape's source file, made on first use. Callers check the binaries first.</summary>
    public Task<string> GetAsync(string shape) =>
        _made.GetOrAdd(shape, key => new Lazy<Task<string>>(() => MakeAsync(key))).Value;

    private async Task<string> MakeAsync(string shape)
    {
        switch (shape)
        {
            // The MediaFixtures recipe (VideoWithAudioPath): libx264 with its default B-frames (has_b_frames 2), 1 s GOP.
            case "bframes":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "bframes.mp4", 10, 30, "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0");

            // The same recipe with no B-frames: the control the segment muxer always got right.
            case "bf0":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "bf0.mp4", 10, 30, "-c:v", "libx264", "-bf", "0", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0");

            // H.264 + AAC MPEG-TS, 2 s GOP with B-frames. The mpegts muxer starts it at about 1.4 s (format.start_time
            // 1.443444 with this 44.1 kHz AAC; the video stream starts at 1.466667), keyframes at 1.4667 + 2k s.
            case "ts":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "src.ts", 10, 30, "-c:v", "libx264", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0");

            // T-336: open-GOP MPEG-TS, 16 s with a keyframe every 2 s: every keyframe after the first is decoded before the B-frames shown
            // ahead of it. x265's defaults at 25 fps show a keyframe 0.24 s after it is decoded; x264 at 30 fps with five B-frames
            // shows its own 0.2 s after, well past the 0.1304 s that ffmpeg takes off a seek.
            case "tsopenx265":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "openx265.ts", 16, 25, "-c:v", "libx265", "-x265-params", "keyint=50:min-keyint=50:scenecut=0:open-gop=1:log-level=error");
            case "tsopenx264":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "openx264.ts", 8, 30, "-c:v", "libx264", "-bf", "5", "-b_strategy", "0",
                    "-x264-params", "open-gop=1:keyint=30:min-keyint=30:scenecut=0");

            // T-336 review: a TS with two pictures, the second with B-frames and so a longer decoding lag than the first: its keyframe is
            // stored before the first's.
            case "tstwovideo":
                {
                    var path = Path.Combine(Dir, "twov.ts");
                    var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
                        .Raw("-y", "-loglevel", "error")
                        .Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=8")
                        .Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=8")
                        .Raw("-map", "0:v", "-map", "0:v", "-map", "1:a", "-c:v", "libx264", "-g", "60", "-keyint_min", "60")
                        .Raw("-sc_threshold", "0", "-bf:v:0", "0", "-bf:v:1", "3", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest")
                        .Output(path));
                    run.ExitCode.Should().Be(0, run.StdErrText);
                    return path;
                }

            // That TS remuxed to MP4 with -c copy: format.start_time 0, but its video starts at 0.023 s (the AAC
            // priming carried over), keyframes at 0.023 + 2k s.
            case "tsremux":
                return await RemuxAsync(await GetAsync("ts"), "tsremux.mp4");

            // The B-frame MP4 remuxed to Matroska with -c copy (T-234): format.start_time 0 and the audio at 0, but the
            // video starts 0.023 s in (the AAC priming, the shape of the bench's mkv fixture: 0.021 s), so the engine's
            // muxer conversion relies on StreamInfo.StartTime here too. Keyframes at 0.023 + k s.
            case "mkv":
                return await RemuxAsync(await GetAsync("bframes"), "bframes.mkv");

            // The same remux to QuickTime: the mov muxer writes an edit list, so both streams start at 0 as in the MP4.
            case "mov":
                return await RemuxAsync(await GetAsync("bframes"), "bframes.mov");

            // A Matroska file encoded straight to .mkv (what a recorder writes): the video starts at 0 and the AAC audio
            // at -0.023 s, so the format start_time is negative; keyframes at k s. B-frames, 1 s GOP.
            case "mkvnative":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "native.mkv", 10, 30, "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0");

            // The B-frame MP4 remuxed to Matroska with its timestamps shifted by 1.5 s (-output_ts_offset, what a capture muxed
            // with a sync offset looks like): the format starts at 1.477 s (the audio), the video at 1.5 s, the first keyframe is
            // at 1.5 s and the others at 1.5 + k s. The Matroska counterpart of the TS (a first keyframe above 0, T-233).
            case "mkvlate":
                return await RemuxAsync(await GetAsync("bframes"), "late.mkv", "-output_ts_offset", "1.5");

            // The same without B-frames: no video delay, so ffmpeg takes nothing off the seek target (T-245). The control for the
            // seek lead, which would overshoot here.
            case "mkvbf0":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "nativebf0.mkv", 10, 30, "-c:v", "libx264", "-bf", "0", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0");

            // T-245: keyframes closer together than ffmpeg's 0.1304 s seek offset. A 1 s GOP with one extra keyframe at 3.1 s (a
            // scene cut), and a file with a keyframe every 3 frames. MPEG-2 without B-frames is the control for "video delay,
            // not B-frames": ffprobe says has_b_frames 1 for it all the same, and ffmpeg offsets its seek.
            case "mkvshortgap":
                return await ForcedKeyframesMkvAsync("shortgap.mkv", 6 * 30, "0,1,2,3,3.1,4,5", "-c:v", "libx264");
            case "mkvgop3":
                return await ForcedKeyframesMkvAsync("gop3.mkv", 4 * 30, "expr:gte(n,n_forced*3)", "-c:v", "libx264");
            case "mkvgop3mpeg2":
                return await ForcedKeyframesMkvAsync("gop3mpeg2.mkv", 4 * 30, "expr:gte(n,n_forced*3)", "-c:v", "mpeg2video", "-bf", "0");
            case "mkvgop3bf0":
                return await ForcedKeyframesMkvAsync("gop3bf0.mkv", 4 * 30, "expr:gte(n,n_forced*3)", "-c:v", "libx264", "-bf", "0");

            // T-245: a last GOP of one, two and three frames (the file ends right after the keyframe at 4 s).
            case "mkvlast1":
            case "mkvlast2":
            case "mkvlast3":
                return await ForcedKeyframesMkvAsync(shape + ".mkv", (4 * 30) + (shape[^1] - '0'), "expr:gte(t,n_forced)", "-c:v", "libx264");

            // T-245: a Matroska file whose cues are earlier than its keyframes (seen in no real muxer; patched), by 50 and 200 ms with
            // B-frames and by 50 ms without.
            case "mkvearly50":
                return await ShiftedCuesAsync("mkvnative", "early50.mkv", -50);
            case "mkvearly200":
                return await ShiftedCuesAsync("mkvnative", "early200.mkv", -200);
            case "mkvearly50bf0":
                return await ShiftedCuesAsync("mkvbf0", "early50bf0.mkv", -50);

            // T-245: 6 s with a 2 s GOP and two chapters, the second from 3.5 s.
            case "mkvchapters":
                return await WithChaptersAsync("chapters.mkv");
            case "mkvchaptersbf0":
                return await WithChaptersAsync("chaptersbf0.mkv", "-bf", "0");

            // T-245 (review): cues one millisecond later than their keyframes.
            case "mkvlate1":
                return await ShiftedCuesAsync("mkvnative", "late1.mkv", +1);

            // T-245 (review): 25 fps with one extra keyframe at 2.001 s, a millisecond (Matroska's usual time unit) after the one at 2 s.
            case "mkvtwins":
                return await TwinKeyframesMkvAsync("twins.mkv");

            // T-245 (review): the same without B-frames, and with a cover picture, whose size ffmpeg counts as video.
            case "mkvlate1bf0":
                return await ShiftedCuesAsync("mkvbf0", "late1bf0.mkv", +1);
            case "mkvlate1bf0cover":
                return await ShiftedCuesAsync("mkvbf0cover", "late1bf0cover.mkv", +1);
            case "mkvbf0cover":
                return await WithCoverAsync(await GetAsync("mkvbf0"), "bf0cover.mkv");

            // T-245 (review): FLV and AVI with a video delay, 1 s GOP. ffmpeg takes its 0.1304 s off their seeks too.
            case "flv":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "bframes.flv", 8, 30, "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0", "-ar", "44100");
            case "avimpeg4":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "xvid.avi", 8, 30, "-c:v", "mpeg4", "-bf", "2", "-g", "30", "-b:v", "1M");
            case "avih264":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "h264.avi", 8, 30, "-c:v", "libx264", "-bf", "2", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0");

            // T-330: 12 s of AVI with a 2 s GOP and MP3 sound, B-frames (H.264, MPEG-4, MPEG-2) and the control without.
            case "avigop2h264":
                return await MakeAviAsync("gop2h264.avi", "-c:v", "libx264", "-bf", "2", "-keyint_min", "60", "-sc_threshold", "0");
            case "avigop2mpeg4":
                return await MakeAviAsync("gop2mpeg4.avi", "-c:v", "mpeg4", "-bf", "2", "-b:v", "1M");
            case "avigop2mpeg2":
                return await MakeAviAsync("gop2mpeg2.avi", "-c:v", "mpeg2video", "-bf", "2", "-b:v", "1M");
            case "avigop2bf0":
                return await MakeAviAsync("gop2bf0.avi", "-c:v", "libx264", "-bf", "0", "-keyint_min", "60", "-sc_threshold", "0");

            // T-375: the same files as an interrupted recording leaves them, without the index (idx1) written last; "halfidx" keeps
            // half of it, so only the keyframes up to the one at 4 s can be sought.
            case "avinoidxh264":
                return await CutShortAviAsync("avigop2h264", "noidxh264.avi", 0);
            case "avinoidxmpeg4":
                return await CutShortAviAsync("avigop2mpeg4", "noidxmpeg4.avi", 0);
            case "avinoidxmpeg2":
                return await CutShortAviAsync("avigop2mpeg2", "noidxmpeg2.avi", 0);
            case "avinoidxbf0":
                return await CutShortAviAsync("avigop2bf0", "noidxbf0.avi", 0);
            case "avihalfidxh264":
                return await CutShortAviAsync("avigop2h264", "halfidxh264.avi", 0.5);

            // T-330 review: the first B-frame comes 3 s in (noise, adaptive B-frames), so it is the first packet with a presentation time.
            case "avilateb":
                return await MakeAviAsync(
                    "lateb.avi", "-vf", "noise=alls=100:allf=t:enable='lt(t,3)'", "-c:v", "mpeg4", "-bf", "2", "-b_strategy", "1", "-b:v", "2M");

            // T-330 review: an FLV with a second keyframe one frame after the one at frame 120, inside the video delay.
            case "flvclose":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "close.flv", 8, 30, "-c:v", "libx264", "-bf", "2", "-g", "600", "-sc_threshold", "0",
                    "-force_key_frames", "expr:eq(n,60)+eq(n,120)+eq(n,121)", "-ar", "44100");

            // HEVC with B-frames (libx265 defaults), closed 2 s GOP.
            case "hevc":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "hevc.mp4", 12, 30, "-c:v", "libx265", "-tag:v", "hvc1",
                    "-x265-params", "keyint=60:min-keyint=60:scenecut=0:open-gop=0:log-level=error");

            // A long GOP: 10 s between keyframes.
            case "longgop":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "longgop.mp4", 30, 30, "-c:v", "libx264", "-g", "300", "-keyint_min", "300", "-sc_threshold", "0");

            // The tiny source from T-188's review: 3 s, 1 s GOP, B-frames. Its last cut snaps to the final keyframe,
            // which made the shipped Split fail outright (one segment short).
            case "tiny":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "tiny.mp4", 3, 30, "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0");

            // A variable-frame-rate source (T-237, SPEC-001 I68's known limit): the MediaFixtures B-frame recipe, 20 s at 30 fps, 2 s GOP
            // in source frames, with every fifth frame dropped before the encoder (what a phone or screen recording does when it
            // skips frames): 24 frames per second on average, 60 frames (2.5 s) per GOP, a 1/30 s gap and a 2/30 s gap alternating.
            case "vfr":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "vfr.mp4", 20, 30, "-vf", "select='not(eq(mod(n,5),4))'", "-fps_mode", "vfr",
                    "-c:v", "libx264", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0");

            // Frames dropped at random (a quarter of them, a fixed seed): the gaps are 1/30, 2/30, 3/30 ... s with no pattern.
            case "vfrrandom":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "vfrrandom.mp4", 20, 30, "-vf", "select='gt(random(7),0.25)'", "-fps_mode", "vfr",
                    "-c:v", "libx264", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0");

            // The random-drop file remuxed (-c copy) to the other containers a VFR recording comes in.
            case "vfrrandommov":
                return await RemuxAsync(await GetAsync("vfrrandom"), "vfrrandom.mov");
            case "vfrrandommkv":
                return await RemuxAsync(await GetAsync("vfrrandom"), "vfrrandom.mkv");
            case "vfrrandomts":
                return await RemuxAsync(await GetAsync("vfrrandom"), "vfrrandom.ts");

            // Two regimes: 10 s at 30 fps, then 14 s at 5 fps (one frame in six): the rate varies by 6x, the GOP is 2 s, then 12 s.
            case "vfr2x":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "vfr2x.mp4", 24, 30, "-vf", "select='lt(n,300)+gte(n,300)*eq(mod(n,6),0)'", "-fps_mode", "vfr",
                    "-c:v", "libx264", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0");

            // The random-drop file cut short so that its last GOP is a tail of under half a second (T-237 review: the last keyframe of a
            // file has no later keyframe to overshoot onto, and its short tail started one GOP early with the first version).
            case "vfrtail":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "vfrtail.mp4", 18.8, 30, "-vf", "select='gt(random(7),0.25)'", "-fps_mode", "vfr",
                    "-c:v", "libx264", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0");

            // A low-frame-rate file with three B-frames and 30 % of its frames dropped, GOP 6 frames (T-237 review): the next keyframe's
            // index time can be 0.8 s before its presentation time, so the middle of a 1.2 s GOP lands one GOP LATE (the first version).
            case "vfrlowfps":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "vfrlowfps.mp4", 30, 10, "-vf", "select='gt(mod(abs(sin(n*12.9898+105))*43758.5453,1),0.3)+eq(n,0)'", "-fps_mode", "vfr",
                    "-c:v", "libx264", "-g", "6", "-keyint_min", "6", "-sc_threshold", "0", "-bf", "3");

            // A screen-recording-style file (T-237 review): 20 frames of every 120 are kept, so each GOP is a burst of 0.67 s and 3.3 s of
            // nothing, with three B-frames. The next keyframe's index time sits right after the last frame of the burst, so a seek aimed
            // 2 s past a keyframe (the middle of the GOP) lands one GOP LATE while the keyframe's own aim is right: no rule on times
            // is safe here, the demuxer has to be asked.
            case "vfrburst":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "vfrburst.mp4", 60, 30, "-vf", "select='lt(mod(n,120),20)'", "-fps_mode", "vfr",
                    "-c:v", "libx264", "-g", "20", "-keyint_min", "20", "-sc_threshold", "0", "-bf", "3");

            // T-339: a Matroska file whose sound starts 1.5 s before its picture (a sync offset), so the format starts before 0
            // (-1.522 s with the AAC priming) while the video starts at 0.
            case "earlyaudio":
                {
                    var path = Path.Combine(Dir, "earlyaudio.mkv");
                    var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
                        .Raw("-y", "-loglevel", "error")
                        .Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=10")
                        .Raw("-itsoffset", "-1.5", "-f", "lavfi", "-i", "sine=frequency=440:duration=11.5")
                        .Raw("-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
                        .Raw("-c:a", "aac", "-avoid_negative_ts", "disabled")
                        .Output(path));
                    run.ExitCode.Should().Be(0, run.StdErrText);
                    return path;
                }

            // T-339: a .ts whose 33-bit clock wraps round about 3 s in (2^33 / 90000 = 95443.7 s), so ffmpeg reads the part
            // before the wrap as negative time and the format starts before 0.
            case "tswrap":
                return await RemuxAsync(await GetAsync("bframes"), "wrap.ts", "-output_ts_offset", "95440.7");

            // A constant-frame-rate MP4 with a 2.5 s GOP and B-frames (T-237 review: an end trim whose end is before the middle of the GOP).
            case "cfr25":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "cfr25.mp4", 20, 30, "-c:v", "libx264", "-g", "75", "-keyint_min", "75", "-sc_threshold", "0");

            // The 2.5 s GOP file re-cut with the options a trimming tool uses (ffmpeg -ss 3.3 -c copy -avoid_negative_ts disabled), T-237
            // review 3: the first keyframe is at -0.8 s, the others at 1.7, 4.2, 6.7 ... s, and the first part starts at 0, which is no keyframe.
            case "negkf":
                {
                    var path = Path.Combine(Dir, "negkf.mp4");
                    var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
                        .Raw("-y", "-loglevel", "error", "-ss", "3.3").Input(await GetAsync("cfr25"))
                        .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(path));
                    run.ExitCode.Should().Be(0, run.StdErrText);
                    return path;
                }

            // T-340: recordings that start between two keyframes, as a capture of a running broadcast does: 16 s of picture with a 4 s GOP
            // whose first 2 s are cut off with -copyinkf, so the pictures before the first keyframe are in the file and cannot be decoded.
            // The video starts at 1.734 s and its keyframes are at 3.867 + 4k s; in the wrapped one the clock passes 2^33 on the way.
            case "midgopsource":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "midsource.ts", 16, 30, "-c:v", "libx264", "-g", "120", "-keyint_min", "120", "-sc_threshold", "0");
            case "midgop":
                return await MidGopAsync("midgop.ts");
            case "midgopwrap":
                return await MidGopAsync("midgopwrap.ts", "-output_ts_offset", "95441");
            case "midgopmkv":
                return await MidGopAsync("midgop.mkv");

            // T-340 review: two recordings joined byte for byte (copy /b), the second starting at an earlier time than the first: the
            // first's keyframes are at 2.46 + 2k s, the second's at 1.47 + 2k s, so the smallest keyframe time is not the first in the file.
            case "tsjoined":
                {
                    var second = await GetAsync("ts");
                    var first = await RemuxAsync(second, "tslate.ts", "-output_ts_offset", "1");
                    var path = Path.Combine(Dir, "tsjoined.ts");
                    await File.WriteAllBytesAsync(path, (await File.ReadAllBytesAsync(first)).Concat(await File.ReadAllBytesAsync(second)).ToArray());
                    return path;
                }

            case "negkfmov":
                return await RemuxAsync(await GetAsync("negkf"), "negkf.mov");

            // T-340: "negkf" with a first GOP (5 s) longer than the others (1 s), re-cut 4.4 s in: keyframes at -4.4, 0.6, 1.6, 2.6 ... s.
            case "negkflong":
                {
                    var whole = await SmartCutJointIntegrityTests.MakeFixtureAsync(
                        Dir, "longfirst.mp4", 12, 30, "-c:v", "libx264", "-force_key_frames", "0,5,6,7,8,9,10,11", "-g", "600", "-sc_threshold", "0");
                    var path = Path.Combine(Dir, "negkflong.mp4");
                    var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
                        .Raw("-y", "-loglevel", "error", "-ss", "4.4").Input(whole)
                        .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(path));
                    run.ExitCode.Should().Be(0, run.StdErrText);
                    return path;
                }

            // T-280: a burst-style file (a screen recording, a security camera clip, a timelapse): 30 s of testsrc at 30 fps of which the
            // first 30 frames of every 300 are kept (bursts of 1 s at 0, 10 and 20 s, each followed by 9 s of nothing), x264 -g 30 with
            // three B-frames (has_b_frames 2), AAC. The first packets of each burst carry decoding times from the previous burst's last
            // frames: the keyframe at 10.0 s decodes at 0.933 s, the one at 20.0 s at 10.933 s.
            case "burst300":
                return await MakeBurstAsync(Dir, "burst300.mp4");
            case "burst300mov":
                return await RemuxAsync(await GetAsync("burst300"), "burst300.mov");
            case "burst300mkv":
                return await RemuxAsync(await GetAsync("burst300"), "burst300.mkv");
            case "burst300ts":
                return await RemuxAsync(await GetAsync("burst300"), "burst300.ts");

            // T-376: still stretches over 10 s (30 of every 600 frames: bursts of 1 s at 0, 20, 40 and 60 s), as a TS. With B-frames the
            // later keyframes are decoded 19 s before they are shown; without, the decoding time steps 19 s from one picture to the next.
            // Either step is over the 10 s at which ffmpeg takes a transport stream's clock for broken.
            case "burst600ts":
                return await RemuxAsync(
                    await MakeBurstAsync(Dir, "burst600.mp4", select: "lt(mod(n,600),30)", seconds: 80), "burst600.ts");
            case "burst600bf0ts":
                return await RemuxAsync(
                    await MakeBurstAsync(Dir, "burst600bf0.mp4", select: "lt(mod(n,600),30)", seconds: 80, bFrames: 0), "burst600bf0.ts");

            // T-376 (review): two recordings joined byte for byte, the first 3600 s later on the clock than the second: the clock goes
            // back, which ffmpeg reads as the 33-bit clock wrapping, a step forward of about 26 hours.
            case "tsjumpback":
                {
                    var second = await GetAsync("ts");
                    var first = await RemuxAsync(second, "tshour.ts", "-output_ts_offset", "3600");
                    var path = Path.Combine(Dir, "tsjumpback.ts");
                    await File.WriteAllBytesAsync(path, (await File.ReadAllBytesAsync(first)).Concat(await File.ReadAllBytesAsync(second)).ToArray());
                    return path;
                }

            // T-376 (review): the same two the other way round: the clock jumps 10 minutes forward, the sound with it.
            case "tsjumpfwd":
                {
                    var first = await GetAsync("ts");
                    var second = await RemuxAsync(first, "tsten.ts", "-output_ts_offset", "600");
                    var path = Path.Combine(Dir, "tsjumpfwd.ts");
                    await File.WriteAllBytesAsync(path, (await File.ReadAllBytesAsync(first)).Concat(await File.ReadAllBytesAsync(second)).ToArray());
                    return path;
                }

            // T-376: a .ts whose clock wraps about 4 s in, so three keyframes have negative times (-2.618, -1.618 and -0.618 s).
            case "tswrapearly":
                return await RemuxAsync(await GetAsync("bframes"), "wrapearly.ts", "-output_ts_offset", "95439.7");

            // The same picture with no sound (T-280: a stream copy does not hold the last frame to the end).
            case "burst300vo":
                return await MakeBurstAsync(Dir, "burst300vo.mp4", audio: false);

            // One frame per burst, every frame a keyframe (-g 1): the frames at 0, 10 and 20 s.
            case "burst1":
                return await MakeBurstAsync(Dir, "burst1.mp4", select: "eq(mod(n,300),0)", gop: 1);

            // T-224's end-trim source (SmartCutEndTrimIntegrationTests): 12 s, 25 fps, a closed GOP of 50 frames, two B-frames.
            case "g50":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "g50.mp4", 12, 25, "-c:v", "libx264", "-g", "50", "-keyint_min", "50", "-sc_threshold", "0", "-bf", "2");
            case "g50bf0":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "g50bf0.mp4", 12, 25, "-c:v", "libx264", "-g", "50", "-keyint_min", "50", "-sc_threshold", "0", "-bf", "0");
            case "g50avi":
                return await RemuxAsync(await GetAsync("g50"), "g50.avi");
            // FLV is the other non-MP4 container Exact still admits for H.264 (without B-frames; with them it starts past 0).
            case "g50flv":
                return await RemuxAsync(await GetAsync("g50bf0"), "g50.flv");

            // An open-GOP H.264 file (x264 open-gop=1, SmartCutOpenGopIntegrationTests' recipe): every keyframe after the first is a
            // non-IDR I-frame whose leading B-frames are shown before it and decode after it.
            case "opengop":
                return await SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "opengop.mp4", 12, 25, "-c:v", "libx264", "-x264-params", "open-gop=1:keyint=50:min-keyint=50:scenecut=0");

            // T-280 review round 1: a CFR B-frame MP4 whose video timescale is 10,000,000 (100 ns, Windows Media Foundation's native unit,
            // so a Windows screen recording's), GOP 31 frames: keyframes at 1.0333333, 2.0666667, 3.1, 4.1333333, 5.1666667 ... s, whose
            // microsecond times round up at 2.0666667 and 5.1666667 s. With and without sound.
            case "ts1e7":
                return await MakeTimescaleAsync("ts1e7.mp4", audio: true);
            case "ts1e7vo":
                return await MakeTimescaleAsync("ts1e7vo.mp4", audio: false);

            // T-280 review round 2: the same recipe at the other common video timescales - 600 (QuickTime's classic), 15360 (ffmpeg's
            // x264 default for 30 fps) and 90 kHz - where the end trim's lead must leave an edit list that names the keyframe.
            case "ts600":
                return await MakeTimescaleAsync("ts600.mp4", audio: true, timescale: 600);
            case "ts15360":
                return await MakeTimescaleAsync("ts15360.mp4", audio: true, timescale: 15360);
            case "ts90k":
                return await MakeTimescaleAsync("ts90k.mp4", audio: true, timescale: 90000);

            // T-280's long cut: 600 s of testsrc 320x240 at 30 fps, -g 30, AAC: more than 16,384 video packets. Built once per machine
            // and kept in a cache folder of its own (about 20 s to build), never a user's video.
            case "long600":
                return await CachedAsync("long600-v1.mp4", () => SmartCutJointIntegrityTests.MakeFixtureAsync(
                    Dir, "long600.mp4", 600, 30, "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0"));

            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown fixture shape");
        }
    }

    private async Task<string> MakeAviAsync(string name, params string[] videoArgs)
    {
        var path = Path.Combine(Dir, name);
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=12")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=12")
            .Raw(videoArgs)
            .Raw("-g", "60", "-pix_fmt", "yuv420p", "-c:a", "libmp3lame", "-shortest")
            .Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>
    /// T-280's burst recipe: 30 s of <c>testsrc</c> 320x240 at 30 fps with the frames <paramref name="select"/> keeps, variable frame
    /// rate, libx264 with a GOP of <paramref name="gop"/> frames and three B-frames, and a 440 Hz AAC sine unless
    /// <paramref name="audio"/> is false. Static so a test class without this fixture (the scenario file) makes the same file.
    /// </summary>
    internal static async Task<string> MakeBurstAsync(
        string dir, string name, bool audio = true, string select = "lt(mod(n,300),30)", int gop = 30, int seconds = 30,
        int bFrames = 3)
    {
        var path = Path.Combine(dir, name);
        var g = gop.ToString(CultureInfo.InvariantCulture);
        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"testsrc=size=320x240:rate=30:duration={seconds}"));
        if (audio)
        {
            args.Raw("-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"sine=frequency=440:duration={seconds}"));
        }

        args.Raw("-vf", $"select='{select}'", "-fps_mode", "vfr")
            .Raw("-c:v", "libx264", "-g", g, "-keyint_min", g, "-sc_threshold", "0", "-bf", bFrames.ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", "yuv420p");
        if (audio)
        {
            args.Raw("-c:a", "aac", "-shortest");
        }

        var run = await Runner().RunAsync(args.Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>
    /// T-280 review round 1's source: 8 s of testsrc 320x240 at 30 fps, x264 -g 31 with three B-frames, AAC unless video-only, its video
    /// stored at <paramref name="timescale"/> ticks a second (10 MHz by default, Windows Media Foundation's unit).
    /// </summary>
    private async Task<string> MakeTimescaleAsync(string name, bool audio, int timescale = 10_000_000)
    {
        var path = Path.Combine(Dir, name);
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=30");
        if (audio)
        {
            args.Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100");
        }

        args.Raw("-t", "8", "-c:v", "libx264", "-g", "31", "-keyint_min", "31", "-sc_threshold", "0", "-bf", "3", "-pix_fmt", "yuv420p")
            .Raw(audio ? new[] { "-c:a", "aac" } : new[] { "-an" })
            .Raw("-video_track_timescale", timescale.ToString(CultureInfo.InvariantCulture));
        var run = await Runner().RunAsync(args.Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>
    /// A fixture kept between runs in <c>%TEMP%\vsj-test-fixture-cache</c> under <paramref name="name"/> (which carries the recipe's
    /// version): built by <paramref name="make"/> into this run's folder the first time, then copied in under a temporary name and
    /// moved into place, so a half-written file is never taken for the fixture.
    /// </summary>
    private static async Task<string> CachedAsync(string name, Func<Task<string>> make)
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "vsj-test-fixture-cache");
        var cached = Path.Combine(cacheDir, name);
        if (File.Exists(cached) && new FileInfo(cached).Length > 0)
        {
            return cached;
        }

        Directory.CreateDirectory(cacheDir);
        var made = await make();
        var partial = cached + "." + Guid.NewGuid().ToString("N") + ".partial";
        File.Copy(made, partial);
        try
        {
            File.Move(partial, cached);
        }
        catch (IOException) when (File.Exists(cached))
        {
            File.Delete(partial); // another run put it there first
        }

        return cached;
    }

    /// <summary>T-375: <paramref name="shape"/>'s AVI cut off inside or before its <c>idx1</c> chunk, keeping <paramref name="indexKept"/> of
    /// the index's entries.</summary>
    private async Task<string> CutShortAviAsync(string shape, string name, double indexKept)
    {
        var bytes = await File.ReadAllBytesAsync(await GetAsync(shape));
        var at = 12;
        while (System.Text.Encoding.ASCII.GetString(bytes, at, 4) != "idx1")
        {
            var size = BitConverter.ToInt32(bytes, at + 4);
            at += 8 + size + (size & 1);
        }

        var entries = BitConverter.ToInt32(bytes, at + 4) / 16;
        var path = Path.Combine(Dir, name);
        await File.WriteAllBytesAsync(path, bytes[..(indexKept == 0 ? at : at + 8 + (16 * (int)(entries * indexKept)))]);
        return path;
    }

    /// <summary>
    /// Every stream of <paramref name="source"/> copied (<c>-c copy</c>) into <paramref name="name"/>, whose extension picks the
    /// muxer, with <paramref name="outputOptions"/> before the output.
    /// </summary>
    private async Task<string> RemuxAsync(string source, string name, params string[] outputOptions)
    {
        var path = Path.Combine(Dir, name);
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(source).Raw("-map", "0", "-c", "copy").Raw(outputOptions).Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>T-340: "midgopsource" from 2 s in, its pictures before the next keyframe kept (<c>-copyinkf</c>).</summary>
    private async Task<string> MidGopAsync(string name, params string[] outputOptions)
    {
        var path = Path.Combine(Dir, name);
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error", "-ss", "2").Input(await GetAsync("midgopsource"))
            .Raw("-map", "0", "-c", "copy", "-copyinkf").Raw(outputOptions).Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>
    /// T-245: a testsrc 320x240 clip of exactly <paramref name="frames"/> frames at 30 fps with a 440 Hz AAC sine, encoded straight to
    /// Matroska with its keyframes where <paramref name="forced"/> (<c>-force_key_frames</c>) puts them.
    /// </summary>
    private async Task<string> ForcedKeyframesMkvAsync(string name, int frames, string forced, params string[] videoArgs)
    {
        var path = Path.Combine(Dir, name);
        var length = (frames / 30.0).ToString("0.######", CultureInfo.InvariantCulture);
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=" + length)
            .Raw(videoArgs)
            .Raw("-frames:v", frames.ToString(CultureInfo.InvariantCulture), "-force_key_frames", forced, "-sc_threshold", "0")
            .Raw("-pix_fmt", "yuv420p", "-c:a", "aac")
            .Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>T-245: 6 s of testsrc, x264 with a 2 s GOP, and chapters from 0 and 3.5 s, encoded straight to Matroska.</summary>
    private async Task<string> WithChaptersAsync(string name, params string[] videoArgs)
    {
        var meta = Path.Combine(Dir, name + ".txt");
        await File.WriteAllTextAsync(meta,
            ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=3500\ntitle=one\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=3500\nEND=6000\ntitle=two\n");
        var path = Path.Combine(Dir, name);
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=6")
            .Input(meta)
            .Raw("-map", "0:v", "-map_chapters", "1", "-c:v", "libx264")
            .Raw(videoArgs)
            .Raw("-g", "60", "-keyint_min", "60", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>T-245: 4 s at 25 fps, x264, a keyframe a second and one more, on a frame of its own, at 2.001 s.</summary>
    private async Task<string> TwinKeyframesMkvAsync(string name)
    {
        var path = Path.Combine(Dir, name);
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=1000:duration=4,select='not(mod(n,40))+eq(n,2001)'")
            .Raw("-fps_mode", "passthrough", "-enc_time_base", "1/1000", "-c:v", "libx264")
            .Raw("-force_key_frames", "0,1,2,2.001,3", "-g", "1000", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>T-245: <paramref name="source"/> copied with a JPEG cover attached, as a tagging tool leaves it.</summary>
    private async Task<string> WithCoverAsync(string source, string name)
    {
        var cover = Path.Combine(Dir, name + ".cover.jpg");
        var made = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=1:duration=1", "-frames:v", "1").Output(cover));
        made.ExitCode.Should().Be(0, made.StdErrText);
        return await RemuxAsync(source, name, "-attach", cover, "-metadata:s:t", "mimetype=image/jpeg", "-metadata:s:t", "filename=cover.jpg");
    }

    /// <summary>T-245: a copy of <paramref name="shape"/> with every cue time after the first moved by <paramref name="ms"/>.</summary>
    private async Task<string> ShiftedCuesAsync(string shape, string name, int ms)
    {
        var bytes = await File.ReadAllBytesAsync(await GetAsync(shape));
        MatroskaCues.Shift(bytes, ms).Should().BeGreaterThan(5, "precondition: the file has a cue per keyframe");
        var path = Path.Combine(Dir, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    internal static FfmpegRunner Runner() => new(new FfmpegBinaryLocator(
        ffmpegOverride: FfmpegTestBinaries.FfmpegRequired, ffprobeOverride: FfmpegTestBinaries.FfprobeRequired));

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); } catch { /* best-effort */ }
    }
}

/// <summary>
/// T-219 — a lossless (<c>-c copy</c>) part starts on its planned keyframe, on a B-frame source and on a source whose
/// timestamps do not start at zero (SPEC-001 I66). Each part's first decoded frame is compared by md5 with the source's
/// frame at the planned keyframe, and a segment-muxer part, or a part that runs to the end of the file, must hold
/// exactly the source's frames of its planned range. A per-segment part that has an end is checked for its start only:
/// stream copy applies <c>-to</c> to decoding timestamps, so on a B-frame source it keeps the next keyframe and a frame
/// coded after it (T-220); its count is written to the output, not asserted equal.
/// </summary>
public sealed class LosslessBoundaryIntegrationTests : IClassFixture<LosslessBoundaryFixtures>, IDisposable
{
    private readonly LosslessBoundaryFixtures _fx;
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public LosslessBoundaryIntegrationTests(LosslessBoundaryFixtures fx, ITestOutputHelper output)
    {
        _fx = fx;
        _output = output;
        _dir = Path.Combine(fx.Dir, "run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private SplitEngine Engine(MediaProbe probe) =>
        new(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(Path.Combine(_dir, "logs"))); // never %LOCALAPPDATA%

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>One written part against its plan: frame count, first frame, and the planned values.</summary>
    private sealed record PartCheck(int Index, int Frames, int PlannedFrames, string FirstFrame, string PlannedFirstFrame, bool StartsRight)
    {
        public bool CountRight => Frames == PlannedFrames;

        public string Describe() => string.Create(
            CultureInfo.InvariantCulture,
            $"part {Index}: {Frames} frames (planned {PlannedFrames}), first frame = {FirstFrame} (planned {PlannedFirstFrame})");
    }

    /// <summary>
    /// Measure each written part of <paramref name="result"/> against <paramref name="plan"/>: the part whose planned
    /// range is <c>[SnappedStart, SnappedEnd)</c> (the first from the source's first frame, the last to its last).
    /// </summary>
    private async Task<IReadOnlyList<PartCheck>> CheckPartsAsync(
        string source, IReadOnlyList<LosslessBoundary.Frame> sourceFrames, IReadOnlyList<(int OneBased, TimeSpan Start, TimeSpan? End, string Path)> parts)
    {
        var checks = new List<PartCheck>();
        foreach (var (oneBased, start, end, path) in parts)
        {
            var frames = await LosslessBoundary.FramesAsync(path, _dir);
            frames.Should().NotBeEmpty($"part {oneBased} must decode");
            var counted = await LosslessBoundary.CountFramesAsync(path);
            var plannedFirst = start == TimeSpan.Zero ? 0 : LosslessBoundary.IndexAt(sourceFrames, start);
            var plannedCount = LosslessBoundary.CountIn(sourceFrames, start == TimeSpan.Zero ? null : start, end);
            checks.Add(new PartCheck(
                oneBased,
                counted,
                plannedCount,
                LosslessBoundary.Describe(sourceFrames, frames[0].Hash),
                LosslessBoundary.Describe(sourceFrames, sourceFrames[plannedFirst].Hash),
                frames[0].Hash == sourceFrames[plannedFirst].Hash));
        }

        foreach (var c in checks)
        {
            _output.WriteLine($"{Path.GetFileName(source)}: {c.Describe()}");
        }

        return checks;
    }

    /// <summary>The planned ranges of a full split, from the engine's own snap of the requested cuts.</summary>
    private static async Task<IReadOnlyList<(TimeSpan Start, TimeSpan? End)>> PlanAsync(MediaProbe probe, string source, IReadOnlyList<TimeSpan> cuts)
    {
        var keyframes = await probe.GetKeyframesAsync(source);
        var snapped = cuts.Select(c => probe.SnapToNearestKeyframe(keyframes, c).Snapped).ToList();
        var ranges = new List<(TimeSpan, TimeSpan?)>();
        var start = TimeSpan.Zero;
        foreach (var s in snapped)
        {
            ranges.Add((start, s));
            start = s;
        }

        ranges.Add((start, null));
        return ranges;
    }

    private async Task<(IReadOnlyList<PartCheck> Checks, IReadOnlyList<LosslessBoundary.Frame> Source)> FullSplitAsync(string source, params double[] cuts)
    {
        var probe = Probe();
        var cutTimes = cuts.Select(S).ToList();
        var plan = await PlanAsync(probe, source, cutTimes);
        var sourceFrames = await LosslessBoundary.FramesAsync(source, _dir);

        var outDir = Path.Combine(_dir, "full-" + Path.GetFileNameWithoutExtension(source));
        var result = await Engine(probe).SplitAsync(new SplitRequest(source, cutTimes, outDir));

        result.Segments.Should().HaveCount(plan.Count);
        var parts = result.Segments.Select((s, i) => (i + 1, plan[i].Start, plan[i].End, s.Path)).ToList();
        return (await CheckPartsAsync(source, sourceFrames, parts), sourceFrames);
    }

    /// <summary>Precondition of the Matroska shape: the format starts at 0 but its video stream starts after it (the bench's mkv: 0.021 s).</summary>
    private async Task AssertVideoStartsAfterTheFormatAsync(string source)
    {
        (await LosslessBoundary.FormatStartTimeAsync(source)).Should().Be(0, "precondition: the format starts at 0");
        var info = (await Probe().ProbeAsync(source)).Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;
        info.VideoStreams[0].StartTime.Should().NotBeNull();
        info.VideoStreams[0].StartTime!.Value.TotalSeconds.Should().BeInRange(0.020, 0.024,
            "precondition: the video starts after the audio, so the muxer conversion depends on StreamInfo.StartTime");
    }

    private static void AssertEveryPartExact(IReadOnlyList<PartCheck> checks)
    {
        checks.Should().AllSatisfy(c =>
        {
            c.StartsRight.Should().BeTrue($"every lossless part starts on its planned keyframe (SPEC-001 I66): {c.Describe()}");
            c.CountRight.Should().BeTrue($"a segment-muxer part holds exactly its planned frames (SPEC-001 I66): {c.Describe()}");
        });
    }

    // ---- (a) the segment muxer on a B-frame source -------------------------------------------------------------

    // serves-spec: SPEC-001#I66 — repro (a): the MediaFixtures B-frame recipe split at 3 s and 6 s. Shipped code wrote
    // 120/90/90 frames, each boundary on the next keyframe.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task FullSplit_BFrameSource_EachPartStartsOnItsKeyframe_AndHoldsItsPlannedFrames()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("bframes");

        var (checks, _) = await FullSplitAsync(src, 3, 6);

        checks.Select(c => c.PlannedFrames).Should().Equal(new[] { 90, 90, 120 }, "precondition: the plan is 3 s / 3 s / 4 s at 30 fps");
        AssertEveryPartExact(checks);
    }

    // serves-spec: SPEC-001#I66 — the same check on the other shapes the drain named (T-188's bench): HEVC, a 10 s GOP,
    // the tiny clip whose last cut snaps to its final keyframe (shipped Split threw "got fewer segments than planned"),
    // a TS (its video starts 1.47 s in), that TS remuxed to MP4 (its video starts 0.023 s in, format start 0), the
    // -bf 0 control, and (T-234) the B-frame source remuxed to Matroska (video 0.023 s in, audio and format at 0) and to
    // QuickTime (both streams at 0).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("bf0", 3.0, 6.0)]
    [InlineData("hevc", 4.0, 8.0)]
    [InlineData("longgop", 10.0, 20.0)]
    [InlineData("tiny", 1.0, 2.0)]
    [InlineData("ts", 3.5, 5.5)]
    [InlineData("tsremux", 2.0, 4.0)]
    [InlineData("mkv", 3.0, 6.0)]
    [InlineData("mov", 3.0, 6.0)]
    [InlineData("mkvnative", 3.0, 6.0)]
    [InlineData("mkvbf0", 3.0, 6.0)]
    [InlineData("mkvlate", 3.5, 5.5)]
    public async Task FullSplit_EveryShape_EachPartStartsOnItsKeyframe_AndHoldsItsPlannedFrames(string shape, double cut1, double cut2)
    {
        RequireBinaries();
        if (shape == "hevc")
        {
            Skip.IfNot(await SmartCutJointIntegrityTests.HasEncoderAsync("libx265"), "the bundled ffmpeg has no libx265");
        }

        var src = await _fx.GetAsync(shape);
        if (shape == "ts")
        {
            (await LosslessBoundary.FormatStartTimeAsync(src)).Should().BeGreaterThan(0.001, "precondition: a TS starts after 0");
        }

        if (shape == "mkv")
        {
            await AssertVideoStartsAfterTheFormatAsync(src);
        }

        if (shape == "mkvlate")
        {
            (await LosslessBoundary.FormatStartTimeAsync(src)).Should().BeGreaterThan(1, "precondition: the file starts after 0");
        }

        var (checks, _) = await FullSplitAsync(src, cut1, cut2);

        AssertEveryPartExact(checks);
    }

    // serves-spec: SPEC-001#I67 - T-340 repro: a recording that starts between two keyframes. A stream copy drops the pictures before
    // the first keyframe, so the muxer counts from that keyframe; shipped code counted from the video stream's start, 2.13 s earlier,
    // and every part but the first began one GOP late (part 1 held 240 pictures for 120), or, with a cut on the last keyframe as here,
    // the split failed ("got fewer segments than planned").
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("midgop", 7.9, 11.9)]
    [InlineData("midgopwrap", 4.7, 8.7)]
    [InlineData("midgopmkv", 6.5, 10.5)]
    public async Task FullSplit_OfAFileThatStartsBetweenKeyframes_EachPartStartsOnItsKeyframe_AndHoldsItsPlannedFrames(string shape, double cut1, double cut2)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var info = (await probe.ProbeAsync(src)).Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;
        ((await probe.GetKeyframesAsync(src))[0] - info.VideoStreams[0].StartTime!.Value).Should().BeGreaterThan(
            S(2), "precondition: the first keyframe is later than the video's start");

        var (checks, _) = await FullSplitAsync(src, cut1, cut2);

        checks.Select(c => c.PlannedFrames).Take(2).Should().Equal(new[] { 120, 120 }, "precondition: a part is one 4 s GOP");
        AssertEveryPartExact(checks);
    }

    // serves-spec: SPEC-001#I67 - T-340, the other way round: the first keyframe is BEFORE the video's start (an MP4 re-cut without
    // shifting its timestamps, its edit list hides the pictures up to the start), and it is the first packet the muxer gets. In
    // "negkflong" the times were 4.4 s too early, more than the GOPs that follow, so part 2 began at 0.6 s for 3.6 s.
    // serves-spec: SPEC-001#I81 - T-341 repro: part 1 showed the hidden pictures (75 for 51 on "negkf"); the source does not.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("negkf", 1.7, 4.2)]
    [InlineData("negkfmov", 1.7, 4.2)]
    [InlineData("negkflong", 3.6, 5.6)]
    public async Task FullSplit_WhenTheFirstKeyframeIsBeforeZero_EveryPartIsExact_AndTheHiddenPicturesStayHidden(string shape, double cut1, double cut2)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        (await Probe().GetKeyframesAsync(src))[0].Should().BeLessThan(S(-0.5), "precondition: the first keyframe is well before zero");

        var (checks, _) = await FullSplitAsync(src, cut1, cut2);

        AssertEveryPartExact(checks);
        var part1 = Directory.GetFiles(Path.Combine(_dir, "full-" + Path.GetFileNameWithoutExtension(src)), "*01.*").Should().ContainSingle().Subject;
        (await HiddenSoundAsync(part1)).Should().Be(await HiddenSoundAsync(src), "the sound stays hidden with its pictures");
    }

    /// <summary>How many sound packets are before the file's start, the AAC priming (one or two, 0.023 s each) aside.</summary>
    private static async Task<int> HiddenSoundAsync(string path) => (await LosslessBoundary.AudioPacketTimesAsync(path)).Count(t => t < -0.03);

    // serves-spec: SPEC-001#I81 - T-341 repro: the first part, exported alone (a Bulk Cut row that trims only the end is this too).
    // Shipped code moved every timestamp up to zero, so the 24 pictures and 38 sound packets the source hides were shown and heard:
    // 77 pictures for 51. They are still in the file, before its start, as they are in the source.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("negkf", 1.7)]
    [InlineData("negkfmov", 1.7)]
    [InlineData("negkflong", 3.6)]
    public async Task SubsetFirstPart_WhenTheSourceHidesItsFirstPictures_StartsOnTheFirstPictureItShows(string shape, double cut)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var hiddenSound = await HiddenSoundAsync(src);
        hiddenSound.Should().BeGreaterThan(10, "precondition: the source hides sound with the pictures");

        var (check, path) = await SubsetAsync(shape, 1, cut);

        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, "stream copy's end overrun (T-220) at most: " + check.Describe());
        (await HiddenSoundAsync(path)).Should().Be(hiddenSound, "the sound stays hidden with its pictures");
        (await LosslessBoundary.FormatStartTimeAsync(path)).Should().BeApproximately(0, 0.001);
    }

    // serves-spec: SPEC-001#I67 - T-340 review: a file whose clock starts again, cut inside its first recording. It was split right before
    // T-340, and counting from the smallest keyframe time of the file (the second recording's) made part 1 one GOP too long.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task FullSplit_OfTwoRecordingsJoined_CutsTheFirstOneOnItsKeyframes()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("tsjoined");
        var probe = Probe();
        var (keyframes, first) = await probe.GetKeyframesAndCopyStartAsync(src);
        first.Should().NotBeNull();
        (first!.Value - keyframes[0]).Should().BeGreaterThan(S(0.5), "precondition: the first keyframe in the file is not the smallest time");
        var cuts = new[] { first.Value + S(2), first.Value + S(6) };
        cuts.Should().BeSubsetOf(keyframes, "precondition: both cuts are keyframes of the first recording");
        var source = await LosslessBoundary.FramesAsync(src, _dir);

        var result = await Engine(probe).SplitAsync(new SplitRequest(src, cuts, Path.Combine(_dir, "joined")));

        (await LosslessBoundary.CountFramesAsync(result.Segments[0].Path)).Should().Be(60);
        (await LosslessBoundary.CountFramesAsync(result.Segments[1].Path)).Should().Be(120);
        (await LosslessBoundary.FramesAsync(result.Segments[1].Path, _dir))[0].Hash.Should().Be(source[60].Hash);
    }

    // serves-spec: SPEC-001#I7 - T-233 repro: a cut near the very start of a TS snaps to the file's FIRST keyframe (1.47 s, a source pts;
    // nothing is before it). Shipped code kept it as an interior boundary, so the plan had an empty part 1 and the segment muxer, which never
    // cuts before its first packet, ignored the boundary and shifted every later part (60/60/180 frames against the plan's empty/120/180).
    // The snap to the file's start is the file's start: that cut is dropped, and the remaining parts match the plan.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task FullSplit_Ts_ACutThatSnapsToTheFirstKeyframe_IsDropped_AndTheOtherPartsMatchThePlan()
    {
        RequireBinaries();
        await AssertACutOnTheFirstKeyframeIsDroppedAsync("ts");
    }

    // serves-spec: SPEC-001#I7 - T-234 (the shape T-233's note asked for): the same on a Matroska file whose first keyframe is
    // above 0 (1.5 s): the cut at 1.0 s snaps to it and is dropped, and the other two parts match the plan.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task FullSplit_Mkv_StartingAfterZero_ACutThatSnapsToTheFirstKeyframe_IsDropped_AndTheOtherPartsMatchThePlan()
    {
        RequireBinaries();
        await AssertACutOnTheFirstKeyframeIsDroppedAsync("mkvlate");
    }

    private async Task AssertACutOnTheFirstKeyframeIsDroppedAsync(string shape)
    {
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var keyframes = await probe.GetKeyframesAsync(src);
        keyframes[0].Should().BeGreaterThan(S(1), "precondition: the first keyframe is a source pts above 0");
        probe.SnapToNearestKeyframe(keyframes, S(1.0)).Snapped.Should().Be(keyframes[0], "precondition: a cut at 1.0 s snaps to the first keyframe");
        var second = probe.SnapToNearestKeyframe(keyframes, S(5.5)).Snapped;
        second.Should().BeGreaterThan(keyframes[0], "precondition: the second cut snaps to an interior keyframe");

        var cutTimes = new[] { S(1.0), S(5.5) };
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var outDir = Path.Combine(_dir, "first-kf-" + shape);
        var result = await Engine(probe).SplitAsync(new SplitRequest(src, cutTimes, outDir));

        result.Segments.Should().HaveCount(2, "the cut on the file's start is dropped: one cut remains, two parts");
        result.Warnings.Should().Contain(w => w.Contains("start of the file") && w.Contains("dropped"));
        var checks = await CheckPartsAsync(
            src,
            sourceFrames,
            new[] { (1, TimeSpan.Zero, (TimeSpan?)second, result.Segments[0].Path), (2, second, (TimeSpan?)null, result.Segments[1].Path) });
        AssertEveryPartExact(checks);
    }

    // serves-spec: SPEC-001#I73 - T-222 repro: the segment muxer's output is an ffmpeg numbered pattern, and ffmpeg expands every
    // percent sign in it, not only the part%03d. Shipped code put the output folder into that pattern as it was, so a folder such as
    // "out 100% done" made the pattern invalid and the whole Split failed. The folder part of the pattern is now escaped; the parts
    // land in the real folder, each on its planned keyframe, and the temp folder is gone afterwards. The folder named %03d would be
    // taken for the pattern itself if it were not escaped; the last one checks that a Unicode name beside the sign is unaffected.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("out 100% done")]
    [InlineData("%03d")]
    [InlineData("100%% sure")]
    [InlineData("\u0e44\u0e17\u0e22 50%")]
    public async Task FullSplit_OutputFolderWithAPercentSign_WritesEveryPart_AndLeavesNoTempFolder(string folderName)
    {
        RequireBinaries();
        var src = await _fx.GetAsync("bframes");
        var probe = Probe();
        var cutTimes = new[] { S(3), S(6) };
        var plan = await PlanAsync(probe, src, cutTimes);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var outDir = Path.Combine(_dir, folderName);

        var result = await Engine(probe).SplitAsync(new SplitRequest(src, cutTimes, outDir));

        result.Segments.Should().HaveCount(plan.Count);
        result.Segments.Should().AllSatisfy(s => Path.GetDirectoryName(s.Path).Should().Be(outDir, "the parts land in the real folder, not an escaped one"));
        var parts = result.Segments.Select((s, i) => (i + 1, plan[i].Start, plan[i].End, s.Path)).ToList();
        AssertEveryPartExact(await CheckPartsAsync(src, sourceFrames, parts));
        Directory.GetDirectories(outDir, ".vsj-split-*").Should().BeEmpty("the temp folder is removed once the parts are in place");
    }

    // ---- (b) the per-segment path on a source whose start_time is not zero -------------------------------------

    private async Task<(PartCheck Check, string Path)> SubsetAsync(string shape, int part, params double[] cuts)
    {
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var cutTimes = cuts.Select(S).ToList();
        var plan = await PlanAsync(probe, src, cutTimes);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);

        var outDir = Path.Combine(_dir, $"sub{part}-" + Path.GetFileNameWithoutExtension(src));
        var result = await Engine(probe).SplitAsync(new SplitRequest(src, cutTimes, outDir, SelectedSegmentIndices: new[] { part }));

        result.Segments.Should().ContainSingle();
        var checks = await CheckPartsAsync(src, sourceFrames, new[] { (part, plan[part - 1].Start, plan[part - 1].End, result.Segments[0].Path) });
        return (checks[0], result.Segments[0].Path);
    }

    // serves-spec: SPEC-001#I66 — repro (b): the final part of a TS (it runs to the end, so PerSegment emits no -to)
    // starts on its planned keyframe and holds every frame from there. Shipped code seeked to the keyframe's source pts,
    // which ffmpeg reads as an offset from start_time, and started one GOP late.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SubsetFinalPart_OnTs_StartsOnItsKeyframe_AndHoldsEveryFrameToTheEnd()
    {
        RequireBinaries();
        (await LosslessBoundary.FormatStartTimeAsync(await _fx.GetAsync("ts"))).Should().BeGreaterThan(0.001, "precondition: a TS starts after 0");

        var (check, _) = await SubsetAsync("ts", 3, 3.5, 5.5);

        check.StartsRight.Should().BeTrue(check.Describe());
        check.CountRight.Should().BeTrue("a part that runs to the end of the file is exact: " + check.Describe());
    }

    // serves-spec: SPEC-001#I75 - T-237 review 3: the first part of an MP4 whose first keyframe is before zero starts at 0, which is no
    // keyframe, so no seek could "land on" it; the first version asked anyway and warned that the part "may start before its keyframe"
    // (a made-up finding: the part is written as before). Part 2 starts on a keyframe and is asked as usual, and is right.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SubsetFirstPart_WhenTheFirstKeyframeIsBeforeZero_HasNoSeekWarning()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("negkf");
        var probe = Probe();
        (await probe.GetKeyframesAsync(src))[0].Should().BeLessThan(TimeSpan.Zero, "precondition: the file's first keyframe is before zero");
        var cuts = new[] { 1.7, 4.2, 6.7 }.Select(S).ToList();

        var first = await Engine(probe).SplitAsync(new SplitRequest(src, cuts, Path.Combine(_dir, "neg1"), SelectedSegmentIndices: new[] { 1 }));
        first.Warnings.Should().NotContain(w => w.StartsWith("Part ", StringComparison.Ordinal));

        var (check, _) = await SubsetAsync("negkf", 2, 1.7, 4.2, 6.7);
        check.StartsRight.Should().BeTrue(check.Describe());
    }

    // serves-spec: SPEC-001#I66 — repro (b): an interior TS part (it has an end) starts on its planned keyframe. Its
    // count keeps stream copy's end overrun (T-220) and is written to the output, not asserted equal.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SubsetInteriorPart_OnTs_StartsOnItsKeyframe()
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync("ts", 2, 3.5, 5.5);

        check.StartsRight.Should().BeTrue(check.Describe());
        _output.WriteLine($"end overrun (T-220): {check.Frames - check.PlannedFrames} frame(s)");
    }

    // serves-spec: SPEC-001#I66 (boundary) — the first part of a TS planned from 0: the seek clamps to the file's start
    // and its -to is measured from there, so the part ends at its planned keyframe (plus at most T-220's reorder
    // overrun). Shipped code measured -to from 0 and ran start_time (1.44 s, 46 frames) past the end.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SubsetFirstPart_OnTs_StartsAtTheFirstFrame_AndEndsAtItsKeyframe()
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync("ts", 1, 3.5, 5.5);

        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3,
            "the part may keep only stream copy's reorder overrun past its end (T-220), not start_time's worth: " + check.Describe());
    }

    // Controls: the per-segment path on sources whose format start_time is 0 — unchanged tokens, right before and after.
    // T-234 adds Matroska: the remux of the B-frame MP4 has a video that starts 0.023 s in while the format starts at 0
    // (like the MP4 remux of the TS), and the natively encoded .mkv starts its audio at -0.023 s, so its format start is
    // negative. Shipped code started the Matroska parts one GOP early (150 frames against the planned 120): on a B-frame
    // stream ffmpeg's Matroska input seek lands about 0.13 s before its target, so a seek to the keyframe lands on the one
    // before it. The no-B-frame file was right. The QuickTime remux starts both streams at 0 and was always right.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("bframes", 3.0, 6.0)]
    [InlineData("tsremux", 2.0, 4.0)]
    [InlineData("mkv", 3.0, 6.0)]
    [InlineData("mov", 3.0, 6.0)]
    [InlineData("mkvnative", 3.0, 6.0)]
    [InlineData("mkvbf0", 3.0, 6.0)]
    public async Task SubsetFinalPart_ZeroStartControls_StartOnTheirKeyframe_AndHoldEveryFrame(string shape, double cut1, double cut2)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync(shape, 3, cut1, cut2);

        check.StartsRight.Should().BeTrue(check.Describe());
        check.CountRight.Should().BeTrue(check.Describe());
    }

    // serves-spec: SPEC-001#I74 - T-234: the other parts of a Matroska file. The first part (from the file's start) and an
    // interior part (with an end) start on their planned keyframes, on the remux (video 0.023 s in) and on the natively
    // encoded file (format start -0.023 s); the QuickTime remux is the control. An interior part keeps stream copy's end
    // overrun (T-220), so only its start is asserted.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkv", 1)]
    [InlineData("mkv", 2)]
    [InlineData("mkvnative", 1)]
    [InlineData("mkvnative", 2)]
    [InlineData("mkvbf0", 2)]
    [InlineData("mov", 2)]
    public async Task SubsetFirstAndInteriorParts_OnMatroskaAndQuickTime_StartOnTheirKeyframe(string shape, int part)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync(shape, part, 3.0, 6.0);

        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, "an end overrun of stream copy (T-220) at most: " + check.Describe());
    }

    // serves-spec: SPEC-001#I74 - T-234: a Matroska file whose timestamps start after 0 (video 1.5 s, format start 1.477 s, keyframes at
    // 1.5 + k s): the first, an interior and the final part of a selection start on their keyframe, and the final part holds every frame
    // to the end. The seek is converted by the positive format start (I16) before the lead is added.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SubsetParts_OnAMatroskaFileThatStartsAfterZero_StartOnTheirKeyframe(int part)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync("mkvlate", part, 3.5, 5.5);

        check.StartsRight.Should().BeTrue(check.Describe());
        if (part == 3)
        {
            check.CountRight.Should().BeTrue("a part that runs to the end of the file is exact: " + check.Describe());
        }
        else
        {
            (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, "an end overrun of stream copy (T-220) at most: " + check.Describe());
        }
    }

    // serves-spec: SPEC-001#I74 - T-234 (boundary): a final part that starts on the LAST keyframe holds the last GOP, 30 frames,
    // and not the one before it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkv")]
    [InlineData("mkvnative")]
    [InlineData("mkvbf0")]
    public async Task SubsetFinalPart_OnMatroska_ThatStartsOnTheLastKeyframe_HoldsOnlyTheLastGop(string shape)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync(shape, 2, 8.8);

        check.PlannedFrames.Should().Be(30, "precondition: the cut at 8.8 s snaps to the last keyframe, 1 s before the end");
        check.StartsRight.Should().BeTrue(check.Describe());
        check.CountRight.Should().BeTrue(check.Describe());
    }

    // serves-spec: SPEC-001#I74 - T-245 repro: a part between two keyframes 0.1 s apart. Shipped code aimed 1 ms before the next
    // keyframe, ffmpeg took 0.1304 s off that, and the part started one GOP early (35 frames for 3 at the scene cut). The part's
    // end keeps stream copy's overrun (T-220): the same two frames the MP4 remux of the file keeps.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkvshortgap", 2, 3.0, 3.1)]
    [InlineData("mkvgop3", 2, 1.0, 1.1)]
    [InlineData("mkvgop3", 2, 1.0, 1.3)]
    [InlineData("mkvgop3mpeg2", 2, 1.0, 1.1)]
    [InlineData("mkvgop3bf0", 2, 1.0, 1.1)]
    public async Task SubsetPart_OnMatroska_BetweenKeyframesCloserThanTheSeekOffset_StartsOnItsKeyframe(string shape, int part, double cut1, double cut2)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync(shape, part, cut1, cut2);

        check.PlannedFrames.Should().Be((int)Math.Round((cut2 - cut1) * 30), "precondition: both cuts are on keyframes");
        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 2, "an end overrun of stream copy (T-220) at most: " + check.Describe());
    }

    // serves-spec: SPEC-001#I74 - T-245: the part after two close keyframes runs to the end of the file and is exact.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkvshortgap", 3.0, 3.1)]
    [InlineData("mkvgop3", 1.0, 1.1)]
    [InlineData("mkvgop3mpeg2", 1.0, 1.1)]
    [InlineData("mkvgop3bf0", 1.0, 1.1)]
    public async Task SubsetFinalPart_OnMatroska_AfterCloseKeyframes_HoldsEveryFrame(string shape, double cut1, double cut2)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync(shape, 3, cut1, cut2);

        check.StartsRight.Should().BeTrue(check.Describe());
        check.CountRight.Should().BeTrue(check.Describe());
    }

    // serves-spec: SPEC-001#I74 - T-245 repro: a last GOP of one to three frames. Shipped code aimed 1 ms before the end of the file,
    // less than ffmpeg's 0.1304 s after the keyframe, and wrote the whole GOP before it too (31, 32 and 33 frames).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkvlast1", 1)]
    [InlineData("mkvlast2", 2)]
    [InlineData("mkvlast3", 3)]
    public async Task SubsetFinalPart_OnMatroska_WithALastGopOfAFewFrames_HoldsOnlyThoseFrames(string shape, int frames)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync(shape, 2, 4.0);

        check.PlannedFrames.Should().Be(frames, "precondition: the file ends that many frames after its last keyframe");
        check.StartsRight.Should().BeTrue(check.Describe());
        check.CountRight.Should().BeTrue(check.Describe());
    }

    // serves-spec: SPEC-001#I74 - T-245 repro: cues earlier than their keyframes. Shipped code landed on the NEXT keyframe (a part of
    // one GOP came out empty and was reported as written), since its aim sat right before it. Cues a millisecond late did the same.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkvearly50", 2)]
    [InlineData("mkvearly50", 3)]
    [InlineData("mkvearly200", 2)]
    [InlineData("mkvearly200", 3)]
    [InlineData("mkvearly50bf0", 2)]
    [InlineData("mkvearly50bf0", 3)]
    [InlineData("mkvlate1", 2)]
    [InlineData("mkvlate1", 3)]
    public async Task SubsetPart_OnMatroska_WithCuesOffTheKeyframes_StartsOnItsKeyframe(string shape, int part)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync(shape, part, 3.0, 4.0);

        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, part == 3 ? 0 : 2, check.Describe());
    }

    // serves-spec: SPEC-001#I74 (boundary) - T-245 (review): keyframes a millisecond apart, the least Matroska's usual time unit can say.
    // The lead must not pass the keyframe by half of that: 131 ms did, and the part lost its first picture.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SubsetFinalPart_OnMatroska_FromTheFirstOfTwoKeyframesAMillisecondApart_KeepsBoth()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("mkvtwins");
        (await Probe().GetKeyframesAsync(src)).Select(k => k.TotalSeconds).Should().Equal(new[] { 0, 1, 2, 2.001, 3 }, "precondition");

        var (check, _) = await SubsetAsync("mkvtwins", 2, 2.0);

        check.StartsRight.Should().BeTrue(check.Describe());
        check.CountRight.Should().BeTrue(check.Describe());
    }

    // serves-spec: SPEC-001#I16 - T-245 (review) repro: the first part of an FLV or AVI with a video delay. Its -ss 0 became a target before
    // the file, ffmpeg said "could not seek" and went on from where its stream probe had stopped, so the part lost its start and was
    // reported as written.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("flv", 1.0)]
    [InlineData("flv", 6.0)]
    [InlineData("avimpeg4", 1.0)]
    [InlineData("avimpeg4", 6.0)]
    [InlineData("avih264", 1.0)]
    [InlineData("avih264", 6.0)]
    public async Task SubsetFirstPart_OnFlvAndAvi_StartsWithTheFilesFirstPicture(string shape, double cut)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync(shape, 1, cut);

        check.PlannedFrames.Should().BeGreaterThan((int)(cut * 30) - 5, "precondition: the cut snaps to its own second");
        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, "an end overrun of stream copy (T-220) at most: " + check.Describe());
    }

    // serves-spec: SPEC-001#I16 - T-339: the first part of a file whose format starts before 0 is read from the file's start.
    // Shipped code seeked by the size of that negative start, so the sound before the picture (the Matroska file) and the
    // pictures before the clock wrapped (the TS) were left out of part 1.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("earlyaudio", 3.0)]
    [InlineData("tswrap", 1.4)]
    public async Task SubsetFirstPart_WhenTheFormatStartsBeforeZero_KeepsItsOpeningSoundAndPictures(string shape, double cut)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        (await LosslessBoundary.FormatStartTimeAsync(src)).Should().BeLessThan(-0.5, "precondition: the format starts before 0");
        var probe = Probe();
        var end = (await PlanAsync(probe, src, new[] { S(cut) }))[0].End!.Value;

        var (check, path) = await SubsetAsync(shape, 1, cut);
        var sound = (await LosslessBoundary.AudioPacketTimesAsync(path)).Count;
        var planned = (await LosslessBoundary.AudioPacketTimesAsync(src)).Count(t => t < end.TotalSeconds);
        _output.WriteLine($"{shape}: {sound} sound packets (planned {planned})");

        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, "stream copy's end overrun (T-220) at most: " + check.Describe());
        sound.Should().BeInRange(planned - 1, planned + 2, "the part holds the file's sound from its first packet to the cut");
    }

    // serves-spec: SPEC-001#I16 - T-339: the first parts that were right before stay right: a Matroska file whose sound starts
    // 0.023 s early (its AAC priming), and a TS, which starts after 0. (An MP4 whose first keyframe is before zero: T-341's test.)
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkvnative", 3.0)]
    [InlineData("ts", 3.5)]
    public async Task SubsetFirstPart_OnShapesThatWereRight_KeepsItsFirstPictureAndItsSound(string shape, double cut)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var end = (await PlanAsync(probe, src, new[] { S(cut) }))[0].End!.Value;

        var (check, path) = await SubsetAsync(shape, 1, cut);
        var sound = (await LosslessBoundary.AudioPacketTimesAsync(path)).Count;
        var planned = (await LosslessBoundary.AudioPacketTimesAsync(src)).Count(t => t < end.TotalSeconds);
        _output.WriteLine($"{shape}: format start {await LosslessBoundary.FormatStartTimeAsync(src)}, {sound} sound packets (planned {planned})");

        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, check.Describe());
        sound.Should().BeInRange(planned - 1, planned + 2);
    }

    // serves-spec: SPEC-001#I74 - T-245: the chapters of a selected part keep their place. Shipped code counted the part from its aim,
    // up to a GOP after its keyframe, so ffmpeg moved the chapters that much early (here the one at 3.5 s was dropped from a part of
    // a 2 s GOP file that starts at 2 s).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkvchapters")]
    [InlineData("mkvchaptersbf0")]
    public async Task SubsetFinalPart_OnMatroska_KeepsItsChaptersWhereTheyWere(string shape)
    {
        RequireBinaries();

        var (check, path) = await SubsetAsync(shape, 2, 2.0);

        check.StartsRight.Should().BeTrue(check.Describe());
        (await LosslessBoundary.ChapterStartsAsync(path)).Should().Equal(new[] { 0.0, 1.502 }, "the chapter at 3.5 s is 1.5 s into a part whose zero is 2 ms before its keyframe at 2 s (T-371)");
    }

    // ---- The probe fields the engine converts by (SPEC-004 I37-I39), on the real files -------------------------

    // serves-spec: SPEC-004#I37/I38/I39 — on the real TS the probe reads the format start (the audio's, about 1.44 s),
    // the later video start (1.466667 s) and the frame rate; on the MP4 remux the format starts at 0 and the video
    // 0.023 s in; the Matroska remux of the B-frame MP4 (T-234) does the same (the bench's mkv: 0.021 s) and the QuickTime
    // remux starts both at 0. The format start is checked against ffprobe read directly, not through the code under test,
    // and against the value each shape is known to have.
    [Trait("serves-spec", "SPEC-004")]
    [SkippableTheory]
    [InlineData("ts", 1.466667, 1.443444)]
    [InlineData("tsremux", 0.023, 0.0)]
    [InlineData("bframes", 0.0, 0.0)]
    [InlineData("mkv", 0.023, 0.0)]
    [InlineData("mov", 0.0, 0.0)]
    [InlineData("mkvnative", 0.0, -0.023)]
    [InlineData("mkvbf0", 0.0, -0.023)]
    [InlineData("mkvlate", 1.5, 1.477)]
    public async Task Probe_MapsTheFormatStart_TheVideoStart_AndTheFrameRate(string shape, double videoStart, double formatStart)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);

        var result = await Probe().ProbeAsync(src);

        var info = result.Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;
        info.StartTime.TotalSeconds.Should().BeApproximately(await LosslessBoundary.FormatStartTimeAsync(src), 1e-6);
        info.StartTime.TotalSeconds.Should().BeApproximately(formatStart, 0.0005);
        var video = info.VideoStreams[0];
        video.StartTime.Should().NotBeNull();
        video.StartTime!.Value.TotalSeconds.Should().BeApproximately(videoStart, 0.0005);
        video.FrameRate.Should().BeApproximately(30, 1e-6);
        info.AudioStreams[0].FrameRate.Should().BeNull("ffprobe prints 0/0 for an audio stream");
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{shape}: format start {info.StartTime.TotalSeconds:0.######} s, video start {video.StartTime.Value.TotalSeconds:0.######} s, {video.FrameRate:0.######} fps"));
    }

    // serves-spec: SPEC-004#I58 — T-245: the video delay on real files: 2 for x264 with B-frames, 0 without, and 1 for MPEG-2 without any.
    [Trait("serves-spec", "SPEC-004")]
    [SkippableTheory]
    [InlineData("mkv", 2)]
    [InlineData("bframes", 2)]
    [InlineData("mkvbf0", 0)]
    [InlineData("mkvgop3mpeg2", 1)]
    public async Task Probe_MapsTheVideoDelay(string shape, int expected)
    {
        RequireBinaries();

        var info = (await Probe().ProbeAsync(await _fx.GetAsync(shape))).Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;

        info.VideoStreams[0].VideoDelay.Should().Be(expected);
        info.AudioStreams[0].VideoDelay.Should().BeNull();
    }

    /// <summary>The real probe, saying every video stream has a delay (T-245: a lead ffmpeg does not take off).</summary>
    private sealed class ClaimsADelayProbe : IMediaProbe
    {
        private readonly MediaProbe _real;

        public ClaimsADelayProbe(MediaProbe real) => _real = real;

        public async Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            await _real.ProbeAsync(path, ct) is ProbeResult.ProbeSucceeded ok
                ? ProbeResult.Success(ok.Info with { VideoStreams = ok.Info.VideoStreams.Select(v => v with { VideoDelay = 2 }).ToList() })
                : ProbeResult.Failure("the fixture must probe");

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => _real.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => _real.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _real.AverageGop(keyframes);
    }

    // serves-spec: SPEC-001#I77 - T-245: real ffmpeg's own words for a part with no picture, and the second cut that follows them. The
    // probe claims a delay the file does not have, so the lead overshoots: the first cut of a 0.1 s part, and of a last part whose cue is 1 ms
    // late, holds nothing.
    // With a cover picture ffmpeg's "video:" size is the cover's, so the picture count alone has to say it (review).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mkvgop3bf0", 1.0, 1.1)]
    [InlineData("mkvlate1bf0", 9.0, null)]
    [InlineData("mkvlate1bf0cover", 9.0, null)]
    public async Task SubsetPart_OnMatroska_WhoseFirstCutHoldsNoPicture_IsCutAgain_AndIsRight(string shape, double cut1, double? cut2)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var cuts = cut2 is { } c ? new[] { S(cut1), S(c) } : new[] { S(cut1) };
        var plan = await PlanAsync(probe, src, cuts);
        var engine = new SplitEngine(new FfmpegRunner(Locator()), new ClaimsADelayProbe(probe), new ErrorLogWriter(Path.Combine(_dir, "logs")));

        var result = await engine.SplitAsync(new SplitRequest(src, cuts, Path.Combine(_dir, "again"), SelectedSegmentIndices: new[] { 2 }));

        result.Warnings.Should().ContainSingle(w => w.Contains("the first cut of it held no picture", StringComparison.Ordinal), "precondition: the guard ran");
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var check = (await CheckPartsAsync(src, sourceFrames, new[] { (2, plan[1].Start, plan[1].End, result.Segments.Single().Path) }))[0];
        check.StartsRight.Should().BeTrue(check.Describe());
        check.CountRight.Should().BeTrue(check.Describe());
    }

    // ---- T-330: AVI and FLV with a video delay -----------------------------------------------------------------
    //
    // The AVI fixtures have a keyframe every 60 frames. Their packets carry only a decoding time, which the keyframe list
    // holds, so the expected first frame of a part is named by its number and not looked up by its time.

    private async Task<int> AssertStartsOnFrameAsync(IReadOnlyList<LosslessBoundary.Frame> sourceFrames, string part, int frame)
    {
        var frames = await LosslessBoundary.FramesAsync(part, _dir);
        var described = $"{Path.GetFileName(part)}: {frames.Count} frames, first = {LosslessBoundary.Describe(sourceFrames, frames[0].Hash)}";
        _output.WriteLine(described);
        frames[0].Hash.Should().Be(sourceFrames[frame].Hash, $"the part starts on source frame {frame}; {described}");
        return frames.Count;
    }

    // serves-spec: SPEC-001#I83 - T-330 repro: ffmpeg takes 0.1304 s off an input seek on an AVI with a video delay, so a
    // selected part after the first began one keyframe group early and was reported done. The control without B-frames was right.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("avigop2h264")]
    [InlineData("avigop2mpeg4")]
    [InlineData("avigop2mpeg2")]
    [InlineData("avigop2bf0")]
    public async Task SubsetLaterParts_OnAvi_StartOnTheirKeyframes(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var outDir = Path.Combine(_dir, "later-" + shape);

        var result = await Engine(Probe()).SplitAsync(
            new SplitRequest(src, new[] { S(4.5), S(8.5) }, outDir, SelectedSegmentIndices: new[] { 2, 3 }));

        // An open GOP (MPEG-2, MPEG-4) loses the two pictures coded after the next keyframe and shown before it.
        (await AssertStartsOnFrameAsync(sourceFrames, result.Segments[0].Path, 120)).Should().BeInRange(118, 120);
        (await AssertStartsOnFrameAsync(sourceFrames, result.Segments[1].Path, 240)).Should().Be(120);
    }

    // serves-spec: SPEC-001#I83 - T-330: a split of an AVI with B-frames into all its parts failed (its packets carry no
    // presentation time, so the segment muxer cut on none of them).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("avigop2h264")]
    [InlineData("avigop2mpeg4")]
    [InlineData("avigop2mpeg2")]
    [InlineData("avigop2bf0")]
    public async Task FullSplit_OfAnAvi_EachPartStartsOnItsKeyframe(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);

        var result = await Engine(Probe()).SplitAsync(
            new SplitRequest(src, new[] { S(4.5), S(8.5) }, Path.Combine(_dir, "all-" + shape)));

        result.Segments.Should().HaveCount(3);
        for (var i = 0; i < 3; i++)
        {
            (await AssertStartsOnFrameAsync(sourceFrames, result.Segments[i].Path, 120 * i)).Should().BeInRange(118, 120);
        }
    }

    // serves-spec: SPEC-001#I83 - T-330 review: cut by time, the all-parts split of this file started parts seconds early and said
    // nothing. Each part starts on the picture of the keyframe it was planned on, as the per-part cut of it does.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task FullSplit_OfAnAviWhoseFirstBFrameComesLate_StartsEachPartWhereItsOwnPartDoes()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("avilateb");
        var probe = Probe();
        var cuts = new[] { S(4), S(8) };
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);

        var all = await Engine(probe).SplitAsync(new SplitRequest(src, cuts, Path.Combine(_dir, "lateb-all")));
        var alone = await Engine(probe).SplitAsync(
            new SplitRequest(src, cuts, Path.Combine(_dir, "lateb-sub"), SelectedSegmentIndices: new[] { 2, 3 }));

        all.Segments.Should().HaveCount(3);
        for (var i = 0; i < 2; i++)
        {
            var part = await LosslessBoundary.FramesAsync(alone.Segments[i].Path, _dir);
            var start = sourceFrames.ToList().FindIndex(f => f.Hash == part[0].Hash);
            start.Should().BeGreaterThan(60, "precondition: the part alone starts at its own cut, not at the file's start");
            await AssertStartsOnFrameAsync(sourceFrames, all.Segments[i + 1].Path, start);
        }
    }

    // serves-spec: SPEC-001#I83 - T-330 review: an FLV is sought by decoding time; aimed by the shown time, the keyframe one frame
    // later was landed on and the part started a picture late.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SubsetPart_OnAnFlvWithAKeyframeInsideTheDelay_StartsOnItsOwn()
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync("flvclose", 2, 4.0);

        check.StartsRight.Should().BeTrue(check.Describe());
    }

    // serves-spec: SPEC-001#I83 - T-330: a Bulk Cut lossless row on an AVI with B-frames keeps its middle from the intro's keyframe.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("avigop2h264")]
    [InlineData("avigop2mpeg4")]
    [InlineData("avigop2mpeg2")]
    public async Task BulkLosslessRow_OnAvi_KeptMiddleStartsAtTheSnappedIntro(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var runner = new FfmpegRunner(Locator());
        var disposer = new KeepOriginalBackupDisposer();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")), new FakeDiskSpaceProbe(long.MaxValue), disposer);
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), disposer);

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(src, S(4.5), S(8.5), Path.Combine(_dir, shape + "_trimmed.avi")) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        (await AssertStartsOnFrameAsync(sourceFrames, result.Items.Single().OutputPath!, 120)).Should().BeInRange(118, 120);
    }

    // serves-spec: SPEC-001#I83 - T-375 repro: an AVI without an index (an interrupted recording) cannot be sought, so ffmpeg read on
    // from where its stream probe had stopped and a selected later part started seconds early, reported done. The same with an index
    // that stops early.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("avinoidxh264")]
    [InlineData("avinoidxmpeg4")]
    [InlineData("avinoidxmpeg2")]
    [InlineData("avinoidxbf0")]
    [InlineData("avihalfidxh264")]
    public async Task SubsetLaterParts_OnAnAviWithoutAnIndex_StartOnTheirKeyframes(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var outDir = Path.Combine(_dir, "later-" + shape);

        var result = await Engine(Probe()).SplitAsync(
            new SplitRequest(src, new[] { S(4.5), S(8.5) }, outDir, SelectedSegmentIndices: new[] { 2, 3 }));

        result.Segments.Should().HaveCount(2);
        (await AssertStartsOnFrameAsync(sourceFrames, result.Segments[0].Path, 120)).Should().BeInRange(118, 120);
        (await AssertStartsOnFrameAsync(sourceFrames, result.Segments[1].Path, 240)).Should().Be(120);
        Directory.GetFiles(outDir).Should().BeEquivalentTo(result.Segments.Select(s => s.Path), "a part not selected is not written");
        Directory.GetDirectories(outDir).Should().BeEmpty("the temp folder is swept");
    }

    /// <summary>The real runner, keeping the commands it ran.</summary>
    private sealed class RecordingRealRunner : IFfmpegRunner
    {
        private readonly FfmpegRunner _real;

        public RecordingRealRunner(FfmpegRunner real) => _real = real;

        public List<IReadOnlyList<string>> Runs { get; } = new();

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Runs.Add(args.ToList().ToList());
            return _real.RunAsync(args, totalDuration, progress, ct);
        }
    }

    // serves-spec: SPEC-001#I83 - T-375's control: a real AVI with its index is asked and can be sought, so its selected parts keep the
    // run a part; without the index one run of the muxer writes them.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("avigop2h264", 2)]
    [InlineData("avigop2mpeg4", 2)]
    [InlineData("avigop2mpeg2", 2)]
    [InlineData("avigop2bf0", 2)]
    [InlineData("avilateb", 2)]
    [InlineData("avimpeg4", 2)]
    [InlineData("avih264", 2)]
    [InlineData("avinoidxh264", 1)]
    [InlineData("avinoidxmpeg4", 1)]
    [InlineData("avihalfidxh264", 1)]
    public async Task SubsetParts_OfAnAvi_TakeARunEachOnlyWhereItCanBeSought(string shape, int runs)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var runner = new RecordingRealRunner(new FfmpegRunner(Locator()));
        var engine = new SplitEngine(runner, Probe(), new ErrorLogWriter(Path.Combine(_dir, "logs")));

        await engine.SplitAsync(new SplitRequest(
            src, new[] { S(2.5), S(5) }, Path.Combine(_dir, "route-" + shape), SelectedSegmentIndices: new[] { 2, 3 }));

        runner.Runs.Should().HaveCount(runs);
    }

    // serves-spec: SPEC-001#I83 - T-375: one selected part, the last and a middle one: each starts on its own keyframe.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("avinoidxh264", 2, 120)]
    [InlineData("avinoidxh264", 3, 240)]
    [InlineData("avinoidxmpeg4", 3, 240)]
    public async Task SubsetOnePart_OnAnAviWithoutAnIndex_StartsOnItsKeyframe(string shape, int part, int frame)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);

        var result = await Engine(Probe()).SplitAsync(new SplitRequest(
            src, new[] { S(4.5), S(8.5) }, Path.Combine(_dir, "one-" + shape), SelectedSegmentIndices: new[] { part }));

        (await AssertStartsOnFrameAsync(sourceFrames, result.Segments.Single().Path, frame)).Should().BeInRange(118, 120);
        Path.GetFileName(result.Segments.Single().Path).Should().Contain($"part{part:00}");
    }

    // serves-spec: SPEC-001#I83 - T-375: a Bulk Cut lossless row on an AVI without an index keeps its middle from the intro's keyframe.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("avinoidxh264")]
    [InlineData("avinoidxmpeg4")]
    public async Task BulkLosslessRow_OnAnAviWithoutAnIndex_KeptMiddleStartsAtTheSnappedIntro(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var runner = new FfmpegRunner(Locator());
        var disposer = new KeepOriginalBackupDisposer();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")), new FakeDiskSpaceProbe(long.MaxValue), disposer);
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), disposer);

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(src, S(4.5), S(8.5), Path.Combine(_dir, shape + "_trimmed.avi")) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        (await AssertStartsOnFrameAsync(sourceFrames, result.Items.Single().OutputPath!, 120)).Should().BeInRange(118, 120);
    }

    // serves-spec: SPEC-001#I83 - T-330: FLV takes the same seek lead; every selected part after the first was one group early.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SubsetLaterParts_OnFlv_StartOnTheirKeyframes(int part)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync("flv", part, 3.0, 6.0);

        check.StartsRight.Should().BeTrue(check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, "an end overrun of stream copy (T-220) at most: " + check.Describe());
    }

    // serves-spec: SPEC-001#I84 - T-336: a TS seeks by decoding time, so a seek aimed by the shown time of an open-GOP keyframe
    // that is decoded early landed on the next keyframe, and the part started a group late.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("tsopenx265", 2)]
    [InlineData("tsopenx264", 1)]
    public async Task SubsetLaterParts_OnAnOpenGopTs_StartOnTheirKeyframes(string shape, int gopSeconds)
    {
        RequireBinaries();
        if (shape == "tsopenx265")
        {
            Skip.IfNot(await SmartCutJointIntegrityTests.HasEncoderAsync("libx265"), "the bundled ffmpeg has no libx265");
        }

        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var cuts = Enumerable.Range(1, 7).Select(i => S(gopSeconds * i + 1.4)).ToList();
        var plan = await PlanAsync(probe, src, cuts);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);

        var result = await Engine(probe).SplitAsync(new SplitRequest(
            src, cuts, Path.Combine(_dir, "open-" + shape), SelectedSegmentIndices: Enumerable.Range(2, 7).ToArray()));

        result.Segments.Should().HaveCount(7);
        // T-378: the pictures an open GOP gives up below are said.
        result.Warnings.Should().ContainSingle().Which.Should().Contain("may be missing");
        var parts = result.Segments.Select((s, i) => (i + 2, plan[i + 1].Start, plan[i + 1].End, s.Path)).ToList();
        var checks = await CheckPartsAsync(src, sourceFrames, parts);
        checks.Should().OnlyContain(c => c.StartsRight, string.Join("; ", checks.Select(c => c.Describe())));

        // The sound of each part lasts as long as the part does.
        foreach (var (segment, check) in result.Segments.Zip(checks))
        {
            var sound = await LosslessBoundary.AudioPacketTimesAsync(segment.Path);
            (sound.Max() - sound.Min()).Should().BeGreaterThan(gopSeconds - 0.15, check.Describe());
        }

        // An open GOP gives up the pictures shown before the next keyframe and decoded after it, and stream copy may keep
        // that keyframe and the picture after it (T-220); a part a group off is further out than that.
        checks.Should().OnlyContain(
            c => c.Frames >= c.PlannedFrames - 5 && c.Frames <= c.PlannedFrames + 3, string.Join("; ", checks.Select(c => c.Describe())));
    }

    // serves-spec: SPEC-001#I84 - T-336: a Bulk Cut lossless row on an open-GOP TS keeps its middle from the intro's keyframe.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task BulkLosslessRow_OnAnOpenGopTs_KeptMiddleStartsAtTheSnappedIntro()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("tsopenx264");
        var probe = Probe();
        var runner = new FfmpegRunner(Locator());
        var disposer = new KeepOriginalBackupDisposer();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")), new FakeDiskSpaceProbe(long.MaxValue), disposer);
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), disposer);

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(src, S(3.4), S(6.4), Path.Combine(_dir, "opengop_trimmed.ts")) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        await AssertStartsOnFrameAsync(sourceFrames, result.Items.Single().OutputPath!, 60);
    }

    // serves-spec: SPEC-001#I84 - T-336 review: aimed exactly at the first picture's decoding time, the second picture, whose keyframe is
    // stored before it, lost its whole first group.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SubsetLaterParts_OnATsWithTwoPictures_KeepTheFirstGroupOfBoth()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("tstwovideo");

        var result = await Engine(Probe()).SplitAsync(new SplitRequest(
            src, new[] { S(3.4), S(5.4) }, Path.Combine(_dir, "twov"), SelectedSegmentIndices: new[] { 2, 3 }));

        foreach (var segment in result.Segments)
        {
            (await LosslessBoundary.CountFramesAsync(segment.Path)).Should().BeGreaterThanOrEqualTo(60);
            (await LosslessBoundary.CountFramesAsync(segment.Path, videoStream: 1)).Should().BeGreaterThanOrEqualTo(60);
        }
    }

    // serves-spec: SPEC-001#I84 - T-336 (from T-281): a burst-style TS, whose keyframes are decoded 9 s before they are shown. Part 2 held
    // two pictures of the next burst and part 3 none.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SubsetLaterPart_OnABurstTs_StartsOnItsKeyframe(int part)
    {
        RequireBinaries();

        var (check, _) = await SubsetAsync("burst300ts", part, 10.5, 20.5);

        check.StartsRight.Should().BeTrue(check.Describe());
        check.Frames.Should().BeInRange(check.PlannedFrames, check.PlannedFrames + 3, check.Describe());
    }

    // ---- T-376: a TS with still stretches over 10 s, and one whose clock wraps ---------------------------------

    /// <summary>Each written part against its plan: its first picture, its pictures (stream copy's end overrun, T-220) and its own sound.</summary>
    private async Task AssertOwnStretchAsync(string source, PartCheck check, TimeSpan start, TimeSpan? end, string path)
    {
        var planned = (await LosslessBoundary.AudioPacketTimesAsync(source))
            .Count(t => (start == TimeSpan.Zero || t >= start.TotalSeconds) && (end is null || t < end.Value.TotalSeconds));
        var sound = (await LosslessBoundary.AudioPacketTimesAsync(path)).Count;
        _output.WriteLine($"part {check.Index}: {sound} sound packets (planned {planned})");

        check.StartsRight.Should().BeTrue(check.Describe());
        check.Frames.Should().BeInRange(check.PlannedFrames, check.PlannedFrames + 3, check.Describe());
        // A TS part cut with the plain seek keeps the sound stored just before its keyframe (I84): under 0.12 s, never the stretch before.
        sound.Should().BeInRange(planned - 2, planned + 5, $"part {check.Index} holds the sound of its own stretch");
    }

    // serves-spec: SPEC-001#I84 - T-376: a selected part of a TS with still stretches over 10 s starts on its keyframe and holds its own
    // stretch. Shipped code left ffmpeg to take the step for a broken clock: with B-frames part 2 failed and part 3 held 3 pictures of the
    // next burst, without them parts held two or three bursts, each reported done.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst600ts", 1)]
    [InlineData("burst600ts", 2)]
    [InlineData("burst600ts", 3)]
    [InlineData("burst600ts", 4)]
    [InlineData("burst600bf0ts", 1)]
    [InlineData("burst600bf0ts", 2)]
    [InlineData("burst600bf0ts", 3)]
    public async Task SubsetPart_OnATsWithStillStretchesOver10s_HoldsItsOwnStretch(string shape, int part)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var (start, end) = (await PlanAsync(Probe(), src, new[] { S(21.5), S(41.5), S(61.5) }))[part - 1];

        var (check, path) = await SubsetAsync(shape, part, 21.5, 41.5, 61.5);

        await AssertOwnStretchAsync(src, check, start, end, path);
    }

    // serves-spec: SPEC-001#I84 - T-376: and so does every part of a split into all of them, which shipped code refused.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst600ts")]
    [InlineData("burst600bf0ts")]
    public async Task FullSplit_OnATsWithStillStretchesOver10s_EveryPartHoldsItsOwnStretch(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var cuts = new[] { S(21.5), S(41.5), S(61.5) };
        var plan = await PlanAsync(Probe(), src, cuts);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);

        var result = await Engine(Probe()).SplitAsync(new SplitRequest(src, cuts, Path.Combine(_dir, "full-" + shape)));

        result.Segments.Should().HaveCount(plan.Count);
        var checks = await CheckPartsAsync(
            src, sourceFrames, result.Segments.Select((s, i) => (i + 1, plan[i].Start, plan[i].End, s.Path)).ToList());
        for (var i = 0; i < plan.Count; i++)
        {
            await AssertOwnStretchAsync(src, checks[i], plan[i].Start, plan[i].End, result.Segments[i].Path);
        }
    }

    // serves-spec: SPEC-001#I16 - T-376: only the part planned from 0 is read from the file's start. A part that starts on a keyframe
    // before the clock wraps has a negative time, and was read from the file's start too: 92 pictures for 30.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task PerSegment_APartFromAKeyframeBeforeTheClockWraps_StartsOnIt()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("tswrapearly");
        var keyframes = await Probe().GetKeyframesAsync(src);
        keyframes[2].Should().BeLessThan(TimeSpan.Zero, "precondition: three keyframes come before the wrap");
        var formatStart = S(await LosslessBoundary.FormatStartTimeAsync(src));
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var part = Path.Combine(_dir, "prewrap.ts");

        var run = await new FfmpegRunner(Locator()).RunAsync(
            SplitArgsBuilder.PerSegment(src, keyframes[2], keyframes[3], formatStart, part));

        run.ExitCode.Should().Be(0, run.StdErrText);
        var check = (await CheckPartsAsync(src, sourceFrames, new[] { (2, keyframes[2], (TimeSpan?)keyframes[3], part) }))[0];
        check.StartsRight.Should().BeTrue(check.Describe());
        check.Frames.Should().BeInRange(check.PlannedFrames, check.PlannedFrames + 3, check.Describe());
    }

    // serves-spec: SPEC-001#I7 - T-376: the plan makes no cut on a keyframe before the wrap, and says so.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task ACutWhoseKeyframeIsBeforeTheClockWraps_IsNotMade_AndTheResultSaysSo()
    {
        RequireBinaries();
        var src = await RemuxForWrapAsync();
        var keyframes = await Probe().GetKeyframesAsync(src);
        keyframes[0].Should().BeGreaterThan(S(-0.5)).And.BeLessThan(TimeSpan.Zero, "precondition: the first keyframe is just before the wrap");

        var result = await Engine(Probe()).SplitAsync(new SplitRequest(
            src, new[] { S(0.001), S(1.7) }, Path.Combine(_dir, "wrapcut"), SelectedSegmentIndices: new[] { 1 }));

        result.Warnings.Should().Contain(w => w.Contains("outside the file bounds", StringComparison.Ordinal));
    }

    // serves-spec: SPEC-001#I84 - T-376: the still measured is the fixture's own. A clock that goes back (read as the 33-bit clock
    // wrapping, a step of about 26 hours) is no still, and nor is one that jumps forward, the sound with it, so ffmpeg keeps its own limit
    // there and corrects it as before.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst600ts", true, 19.0, 20.0)]
    [InlineData("burst600bf0ts", true, 19.0, 20.0)]
    [InlineData("burst600ts", false, 19.0, 20.0)]
    [InlineData("ts", true, -1.0, 0.0)]
    [InlineData("tsjumpback", true, -1.0, 0.0)]
    [InlineData("tsjumpfwd", true, -1.0, 0.0)]
    public async Task TheLongestStillOfATs_IsMeasured_AndAClockJumpIsNotOne(string shape, bool withSound, double over, double upTo)
    {
        RequireBinaries();

        var still = await ((IHeadKeyframeProbe)Probe()).GetLongestStillAsync(await _fx.GetAsync(shape), withSound);

        still.Should().NotBeNull();
        still!.Value.Should().BeGreaterThan(S(over)).And.BeLessThanOrEqualTo(S(upTo));
    }

    private async Task<string> RemuxForWrapAsync()
    {
        var path = Path.Combine(_dir, "wrapjust.ts");
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(await _fx.GetAsync("bframes"))
            .Raw("-map", "0", "-c", "copy", "-output_ts_offset", "95442").Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    // ---- Bulk Cut: a lossless row on a TS ----------------------------------------------------------------------

    // serves-spec: SPEC-001#I66 — a Bulk Cut lossless row on the TS (intro and outro set) writes a kept middle whose
    // first frame is the source's frame at the snapped intro (BulkTrimEngine → KeptMiddleRequestBuilder → SplitEngine's
    // per-segment path).
    // T-234 runs the same row on the Matroska remux: before the fix its kept middle started a GOP before the intro.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("ts", ".ts")]
    [InlineData("mkv", ".mkv")]
    public async Task BulkLosslessRow_KeptMiddleStartsAtTheSnappedIntro(string shape, string extension)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var runner = new FfmpegRunner(Locator());
        var disposer = new KeepOriginalBackupDisposer();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")), new FakeDiskSpaceProbe(long.MaxValue), disposer);
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), disposer);

        var keyframes = await probe.GetKeyframesAsync(src);
        var intro = probe.SnapToNearestKeyframe(keyframes, S(3.5)).Snapped;
        var outro = probe.SnapToNearestKeyframe(keyframes, S(7.5)).Snapped;
        var desired = Path.Combine(_dir, "src_trimmed" + extension);

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(src, S(3.5), S(7.5), desired) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
        var written = result.Items.Single().OutputPath!;
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var check = (await CheckPartsAsync(src, sourceFrames, new[] { (2, intro, (TimeSpan?)outro, written) }))[0];

        check.StartsRight.Should().BeTrue("the kept middle starts at the snapped intro: " + check.Describe());
        _output.WriteLine($"kept middle end overrun (T-220): {check.Frames - check.PlannedFrames} frame(s)");
    }

    // ---- T-237: a variable-frame-rate source -------------------------------------------------------------------
    //
    // The shipped code, on a phone-style file (B-frames, a quarter of the frames dropped at random, 2.5 s GOP): a per-segment
    // lossless part began a whole GOP early (242 frames against 180 planned, its first frame the previous keyframe's) in MP4 and
    // QuickTime, because ffmpeg's seek to a keyframe's own time landed on the keyframe before it; an Exact cut that only trims the
    // end (T-224) did the same through the concat demuxer's inpoint (202 frames against 140) and was reported Done. The segment
    // muxer (a full split), Matroska (T-234's anchor) and MPEG-TS were right. An Exact cut with a head is refused for such a file
    // before it writes anything (its keyframe cannot be read where the seek lands, SPEC-001 I70).

    private async Task<IReadOnlyList<LosslessBoundary.Frame>> AssertVfrPreconditionAsync(string src)
    {
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var gaps = sourceFrames.Zip(sourceFrames.Skip(1), (a, b) => Math.Round(b.Seconds - a.Seconds, 3)).Distinct().Order().ToList();
        gaps.Count.Should().BeGreaterThan(1, "precondition: the frame gaps differ, the source is variable-frame-rate: " + string.Join(", ", gaps));
        var keyframes = await Probe().GetKeyframesAsync(src);
        _output.WriteLine("keyframes: " + string.Join(", ", keyframes.Select(k => k.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture))));
        keyframes.Count.Should().BeGreaterThan(4, "precondition: several keyframes");
        return sourceFrames;
    }

    // serves-spec: SPEC-001#I66 - the full split (segment muxer) on a variable-frame-rate source: every part starts on its planned
    // keyframe and holds its planned frames. (Right before T-237 too: the control the per-segment path is held to.)
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("vfr", 6.0, 13.0)]
    [InlineData("vfrrandom", 6.0, 13.0)]
    [InlineData("vfr2x", 6.0, 15.0)]
    [InlineData("vfr2x", 9.0, 11.0)]
    public async Task Vfr_FullSplit_EachPartStartsOnItsKeyframe_AndHoldsItsPlannedFrames(string shape, double cut1, double cut2)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        await AssertVfrPreconditionAsync(src);

        var (checks, _) = await FullSplitAsync(src, cut1, cut2);

        AssertEveryPartExact(checks);
    }

    // serves-spec: SPEC-001#I75 - T-237 repro: the per-segment path (selected parts) on a variable-frame-rate source. Shipped code
    // wrote parts 2 and 3 of the random-drop MP4 and QuickTime one GOP early (242/180 and 212/152 frames, the first frame the
    // previous keyframe's); Matroska and MPEG-TS were right. Parts 1 and 2 keep stream copy's end overrun (T-220), which is
    // bounded here, not asserted equal.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("vfr", 1)]
    [InlineData("vfr", 2)]
    [InlineData("vfr", 3)]
    [InlineData("vfrrandom", 1)]
    [InlineData("vfrrandom", 2)]
    [InlineData("vfrrandom", 3)]
    [InlineData("vfrrandommov", 2)]
    [InlineData("vfrrandommov", 3)]
    [InlineData("vfrrandommkv", 2)]
    [InlineData("vfrrandommkv", 3)]
    [InlineData("vfrrandomts", 2)]
    [InlineData("vfrrandomts", 3)]
    [InlineData("vfr2x", 1)]
    [InlineData("vfr2x", 2)]
    [InlineData("vfr2x", 3)]
    public async Task Vfr_SubsetParts_StartOnTheirKeyframe(string shape, int part)
    {
        RequireBinaries();
        await AssertVfrPreconditionAsync(await _fx.GetAsync(shape));

        var (check, _) = await SubsetAsync(shape, part, 6.0, shape == "vfr2x" ? 15.0 : 13.0);

        check.StartsRight.Should().BeTrue(check.Describe());
        if (part == 3)
        {
            check.CountRight.Should().BeTrue("a part that runs to the end of the file is exact: " + check.Describe());
        }
        else
        {
            (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, "an end overrun of stream copy (T-220) at most: " + check.Describe());
        }
    }

    // serves-spec: SPEC-001#I75 - the Bulk Cut lossless row (BulkTrimEngine -> KeptMiddleRequestBuilder -> the per-segment path) on
    // the random-drop MP4 and QuickTime: the kept middle starts at the snapped intro (shipped code: a GOP before it).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("vfrrandom", ".mp4")]
    [InlineData("vfrrandommov", ".mov")]
    public async Task Vfr_BulkLosslessRow_KeptMiddleStartsAtTheSnappedIntro(string shape, string extension)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        await AssertVfrPreconditionAsync(src);
        var probe = Probe();
        var runner = new FfmpegRunner(Locator());
        var disposer = new KeepOriginalBackupDisposer();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")), new FakeDiskSpaceProbe(long.MaxValue), disposer);
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), disposer);

        var keyframes = await probe.GetKeyframesAsync(src);
        var intro = probe.SnapToNearestKeyframe(keyframes, S(5.5)).Snapped;
        var outro = probe.SnapToNearestKeyframe(keyframes, S(12.0)).Snapped;
        intro.Should().BeGreaterThan(S(2.8), "precondition: the intro is an interior keyframe, not the first");
        var desired = Path.Combine(_dir, "vfr_trimmed" + extension);

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(src, S(5.5), S(12.0), desired) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
        var written = result.Items.Single().OutputPath!;
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var check = (await CheckPartsAsync(src, sourceFrames, new[] { (2, intro, (TimeSpan?)outro, written) }))[0];

        check.StartsRight.Should().BeTrue("the kept middle starts at the snapped intro: " + check.Describe());
        (check.Frames - check.PlannedFrames).Should().BeInRange(0, 3, "an end overrun of stream copy (T-220) at most: " + check.Describe());
    }

    // serves-spec: SPEC-001#I75 - T-237 repro: an Exact cut that only trims the end (the start is a keyframe, the end is inside a
    // GOP) writes the source's frames from that keyframe on. Shipped code, on the random-drop MP4 and QuickTime, wrote the
    // previous GOP too (202 frames against 140) and reported Done, the concat demuxer's inpoint having landed on the keyframe
    // before. The first frame is the keyframe's, the planned frames follow in the source's order, and the file holds at most the
    // end overrun of the other Exact cuts (T-220) beyond them. The B-frame and QuickTime constant-frame-rate files are the controls.
    // T-280: an MP4 or QuickTime end trim on the seek route holds past the end only the frames the oracle allows (EndTrimOracle: at most
    // has_b_frames, decoded before the end, never of a GOP that starts at or after it); one on the concat (an aim T-237 moved later)
    // keeps the allowance of 3.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("vfr", 5.0, 11.3)]
    [InlineData("vfrrandom", 5.233008, 11.0)]
    [InlineData("vfrrandom", 7.699674, 14.0)]
    [InlineData("vfrrandommov", 5.233008, 11.0)]
    [InlineData("vfr2x", 6.0, 14.2)]
    [InlineData("bframes", 3.0, 6.3)]
    [InlineData("mov", 3.0, 6.5)]
    // T-237 review: an end BEFORE the middle of the GOP. The first version wrote inpoint 6.25 for the end 5.3 on this plain 2.5 s GOP
    // MP4 and ffmpeg stopped on the list (inpoint after outpoint): the row failed. The anchor never passes the end now.
    [InlineData("cfr25", 5.0, 5.3)]
    [InlineData("cfr25", 5.0, 6.2)]
    [InlineData("cfr25", 5.0, 6.3)]
    [InlineData("cfr25", 2.5, 2.6)]
    [InlineData("bframes", 3.0, 3.4)]
    [InlineData("vfrrandom", 5.233008, 5.6)]
    [InlineData("vfrrandom", 5.233008, 6.0)]
    // T-237 review (N1): the idle-burst file, where the keyframe's own aim is right and the middle of the GOP lands one GOP late.
    [InlineData("vfrburst", 8.0, 10.0)]
    [InlineData("vfrburst", 8.0, 8.4)]
    [InlineData("vfrburst", 20.0, 23.9)]
    public async Task Vfr_ExactEndTrim_StartsOnItsKeyframe_AndHoldsTheSourcesFramesFromThere(string shape, double keyframe, double end)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var dest = Path.Combine(_dir, $"endtrim-{shape}-{keyframe}.mp4");
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var first = LosslessBoundary.IndexAt(sourceFrames, S(keyframe));
        var planned = sourceFrames.Skip(first).Count(f => f.Seconds < end - LosslessBoundary.HalfFrame(sourceFrames));

        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));
        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(keyframe), S(end), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.Strategy.Should().Be(SmartCutStrategy.PureCopy, "the start is a keyframe: an end trim, nothing re-encoded");
        var outFrames = await LosslessBoundary.FramesAsync(dest, _dir);
        var route = runner.ConcatLists.Count == 1 ? "concat" : "seek";
        _output.WriteLine($"{shape}: {outFrames.Count} frames, planned {planned}, first frame = {LosslessBoundary.Describe(sourceFrames, outFrames[0].Hash)} ({route})");
        outFrames[0].Hash.Should().Be(sourceFrames[first].Hash, "the file starts on the keyframe the cut was asked to start on");
        outFrames.Take(planned).Select(f => f.Hash).Should().Equal(
            sourceFrames.Skip(first).Take(planned).Select(f => f.Hash), "the source's frames from the keyframe, in order");
        if (route == "concat")
        {
            // An aim T-237 moved later keeps the concat (T-280), and with it stream copy's end overrun (T-220).
            outFrames.Count.Should().BeInRange(planned, planned + 3, "the planned frames, and stream copy's end overrun (T-220) at most");
        }
        else
        {
            // T-280's seek: past the end only the frames the oracle allows (at most has_b_frames, decoded before the end), and never a
            // frame of a GOP that starts at or after the end.
            var verdict = EndTrimOracle.Check(
                await EndTrimOracle.ReadSourceAsync(src, _dir), await EndTrimOracle.ReadOutputAsync(dest, _dir), keyframe, end);
            _output.WriteLine(verdict.Describe());
            verdict.Violations.Where(v => v.StartsWith("picture", StringComparison.Ordinal)).Should().BeEmpty(verdict.Describe());
            verdict.Extra.Should().BeLessThanOrEqualTo(await SmartCutJointTiming.HasBFramesAsync(src));
        }
    }

    // serves-spec: SPEC-001#I75 - T-237 review 3: a real file in which no aim fits. The cut ends 17 ms past its keyframe, so the last aim in
    // reach (12 ms past it) still lands on the keyframe before; the engine says so and writes nothing, where the shipped code wrote the
    // previous GOP too and reported Done. (Until now only a fake demuxer reached this path.)
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task Vfr_ExactEndTrim_WhereNoAimFits_FallsBackBeforeAnythingIsWritten()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("vfrrandom");
        var probe = Probe();
        const double keyframe = 5.233008;
        var atKeyframe = await probe.GetSeekLandingAsync(src, S(keyframe));
        var atLastAim = await probe.GetSeekLandingAsync(src, S(keyframe + 0.012));
        atKeyframe.Should().NotBeNull();
        atLastAim.Should().NotBeNull();
        atKeyframe!.Value.TotalSeconds.Should().BeLessThan(keyframe - 0.002, "precondition: a seek aimed at this keyframe lands on the one before it");
        atLastAim!.Value.TotalSeconds.Should().BeLessThan(keyframe - 0.002, "precondition: so does the last aim in reach");
        var dest = Path.Combine(_dir, "endtrim-nofit.mp4");

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(src, S(keyframe), S(keyframe + 0.017), dest);

        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be(SmartCutEngine.SeekNotExactReason);
        result.OutputPath.Should().BeNull();
        File.Exists(dest).Should().BeFalse("nothing is written when the seek cannot be made exact");
        Directory.GetDirectories(Path.GetDirectoryName(dest)!, ".vsj-*").Should().BeEmpty("no temp folder is left");
    }

    // serves-spec: SPEC-001#I70 / I75 - an Exact cut with a head on a variable-frame-rate source either is refused (the lossless cut
    // is then what the caller runs) or is the source's frames: the copied part from the boundary keyframe is the source's, in
    // number and in picture, and the whole file holds one frame per source frame of the range. Never a Done with a GOP too many.
    // The random-drop MP4 and QuickTime are refused (the keyframe the copy would start from cannot be read where the seek lands);
    // the periodic and two-rate files are cut.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("vfr", 6.3, null)]
    [InlineData("vfr", 6.3, 14.2)]
    [InlineData("vfr2x", 6.3, null)]
    [InlineData("vfr2x", 6.3, 14.2)]
    [InlineData("vfr2x", 11.3, null)]
    [InlineData("vfrrandom", 6.3, null)]
    [InlineData("vfrrandom", 6.3, 14.2)]
    [InlineData("vfrrandommov", 8.9, null)]
    public async Task Vfr_ExactCutWithAHead_IsRefusedOrIsTheSourcesFrames(string shape, double start, double? end)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var dest = Path.Combine(_dir, $"exact-{shape}-{start}-{end}.mp4");

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(src, S(start), end is null ? null : S(end.Value), dest);

        _output.WriteLine($"{shape} {start}->{end}: fellBack={result.FellBack} ({result.FallbackReason}), strategy {result.Strategy}");
        if (result.FellBack)
        {
            File.Exists(dest).Should().BeFalse("a refused cut writes nothing");
            return;
        }

        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var outFrames = await LosslessBoundary.FramesAsync(dest, _dir);
        var effective = result.EffectiveStart!.Value;
        var half = LosslessBoundary.HalfFrame(sourceFrames);
        var range = sourceFrames.Where(f => f.Seconds >= effective.TotalSeconds - half && (end is null || f.Seconds < end.Value - half)).ToList();
        outFrames.Count.Should().BeInRange(range.Count, range.Count + (end is null ? 0 : 3), "one frame per source frame of the range (T-220's overrun with an end)");

        // From the boundary keyframe on the file is the source's pictures, byte for byte, in order.
        var keyframes = await probe.GetKeyframesAsync(src);
        var boundary = keyframes.First(k => k > effective).TotalSeconds;
        var headFrames = range.Count(f => f.Seconds < boundary - half);
        var tailStart = range.FindIndex(f => f.Seconds >= boundary - half);
        var tailLength = Math.Min(range.Count - tailStart, outFrames.Count - headFrames);
        tailLength.Should().BeGreaterThan(5, "precondition: there is a copied part to compare");
        outFrames.Skip(headFrames).Take(tailLength).Select(f => f.Hash).Should().Equal(
            range.Skip(tailStart).Take(tailLength).Select(f => f.Hash), "the copied part is the source's frames from the boundary keyframe");
    }

    // serves-spec: SPEC-001#I75 - every keyframe of the file, one after the other, as the start of the final selected part (a cut ON the
    // keyframe, part 2 of 2): it starts on that keyframe and holds every frame to the end. This is the sweep that finds a keyframe
    // the anchor misses, in either direction: the first version of the anchor, reviewed (T-237), started the LAST keyframe's part one GOP
    // early when its tail was under half a second (vfrtail) and one GOP LATE on a 10 fps file with three B-frames (vfrlowfps), where
    // the aim at the keyframe had been right.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("vfr")]
    [InlineData("vfrrandom")]
    [InlineData("vfrrandommov")]
    [InlineData("vfrtail")]
    [InlineData("vfrlowfps")]
    [InlineData("vfrburst")]
    [InlineData("cfr25")]
    public async Task Vfr_EveryKeyframeAsAPartStart_LandsOnItself(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        IReadOnlyList<LosslessBoundary.Frame> sourceFrames;
        if (shape == "cfr25")
        {
            sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
            sourceFrames.Zip(sourceFrames.Skip(1), (a, b) => Math.Round(b.Seconds - a.Seconds, 3)).Distinct().Count()
                .Should().BeLessThan(4, "precondition: the control is constant-frame-rate");
        }
        else
        {
            sourceFrames = await AssertVfrPreconditionAsync(src);
        }

        var keyframes = await probe.GetKeyframesAsync(src);
        if (shape == "vfrtail")
        {
            var info = ((ProbeResult.ProbeSucceeded)await probe.ProbeAsync(src)).Info;
            (info.Duration - keyframes[^1]).Should().BeLessThan(S(0.5), "precondition: the last GOP is a tail of under half a second");
        }

        var wrong = new List<string>();
        foreach (var keyframe in keyframes.Skip(1))
        {
            var outDir = Path.Combine(_dir, $"sweep-{shape}-{keyframe.TotalSeconds:0.###}");
            var result = await Engine(probe).SplitAsync(new SplitRequest(src, new[] { keyframe }, outDir, SelectedSegmentIndices: new[] { 2 }));
            var check = (await CheckPartsAsync(src, sourceFrames, new[] { (2, keyframe, (TimeSpan?)null, result.Segments.Single().Path) }))[0];
            if (!check.StartsRight || !check.CountRight)
            {
                wrong.Add($"keyframe {keyframe.TotalSeconds:0.###} s: {check.Describe()}");
            }
        }

        wrong.Should().BeEmpty($"{keyframes.Count - 1} keyframes of {shape} were tried, each as the start of the final part");
    }
}
