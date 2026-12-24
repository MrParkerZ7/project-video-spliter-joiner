using System.Buffers.Binary;
using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;
using static VideoSplitJoiner.Core.Tests.SmartCutJointTiming;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-360 (SPEC-001 I68) - an Exact cut with an end of an MP4, QuickTime, FLV or MXF file holds every picture of the range,
/// whatever order the file stores its sound and picture in. The concat demuxer ends its source leg at the first packet of
/// ANY stream at or past <c>outpoint</c>, so where sound is stored ahead of the picture of the same time the last pictures
/// before the end were never read, and the cut was reported done with a silent decode.
/// </summary>
public sealed class SoundAheadIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SoundAheadIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t360-" + Guid.NewGuid().ToString("N"));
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

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>A probe that cannot say where a seek lands, so an MP4 or QuickTime end trim goes by the concat list.</summary>
    private sealed class NoLandingProbe(MediaProbe inner) : IMediaProbe
    {
        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => inner.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => inner.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan time) => inner.SnapToNearestKeyframe(keyframes, time);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => inner.AverageGop(keyframes);
    }

    /// <summary>
    /// 12 s of H.264 (30 fps, a keyframe every 2 s) and one sound track. <paramref name="soundAhead"/> stores each second's
    /// sound before its picture: MP4 and QuickTime by stream order and one-second chunks, FLV by moving its audio tags.
    /// </summary>
    private async Task<string> MakeAsync(string extension, bool soundAhead, int bFrames)
    {
        var sound = extension == ".mxf" ? "pcm_s16le" : "aac";
        var plain = await MakeCodecSourceAsync(
            _dir, "plain" + extension, $"-c:v libx264 -preset veryfast -bf {bFrames} -sc_threshold 0", "yuv420p", sound);
        if (!soundAhead)
        {
            return plain;
        }

        var ahead = Path.Combine(_dir, "ahead" + extension);
        if (extension == ".flv")
        {
            MoveFlvSoundAhead(plain, ahead, 700);
            return ahead;
        }

        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(plain)
            .Raw("-map", "0:a", "-map", "0:v", "-c", "copy", "-chunk_duration", "1000000").Output(ahead));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return ahead;
    }

    /// <summary>An FLV file with every audio tag stored as if it were <paramref name="leadMs"/> earlier; no tag changes.</summary>
    private static void MoveFlvSoundAhead(string source, string dest, int leadMs)
    {
        var bytes = File.ReadAllBytes(source);
        var header = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(5, 4)) + 4;
        var tags = new List<(long Order, int Index, int Offset, int Length)>();
        for (var at = header; at + 11 <= bytes.Length;)
        {
            var size = (bytes[at + 1] << 16) | (bytes[at + 2] << 8) | bytes[at + 3];
            long time = (bytes[at + 4] << 16) | (bytes[at + 5] << 8) | bytes[at + 6] | (bytes[at + 7] << 24);
            var length = 11 + size + 4;
            // Tag 8 is audio. The headers at time 0 stay where they are, ahead of everything.
            var order = bytes[at] == 8 && time > 0 ? Math.Max(1, time - leadMs) : time;
            tags.Add((order, tags.Count, at, length));
            at += length;
        }

        using var file = File.Create(dest);
        file.Write(bytes, 0, header);
        foreach (var tag in tags.OrderBy(t => t.Order).ThenBy(t => t.Index))
        {
            file.Write(bytes, tag.Offset, tag.Length);
        }
    }

    private async Task AssertHoldsTheRangeAsync(string source, double start, double end, SmartCutResult result, string label, bool concatRoute = false)
    {
        result.FellBack.Should().BeFalse(result.FallbackReason);
        var probe = Probe();
        var from = result.EffectiveStart!.Value;
        var wanted = (await probe.GetVideoFrameTimesAsync(source, from, S(end)))!.Where(t => t < S(end - 1e-4)).ToList();
        var got = (await probe.GetVideoFrameTimesAsync(result.OutputPath!, TimeSpan.Zero, S(end + 3)))!;
        var zero = got[0];
        var missing = wanted.Where(w => !got.Any(g => Math.Abs((g - zero - (w - wanted[0])).TotalSeconds) < 0.005)).ToList();
        var soundWanted = await SourceAudioHashesAsync(source, 0, from.TotalSeconds, end);
        var soundGot = (await AudioPacketHashesAsync(result.OutputPath!, 0)).Select(p => p.Hash).ToList();
        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{label} {start}-{end}: {result.Strategy}, pictures {got.Count} for {wanted.Count} ({missing.Count} missing), sound {soundGot.Count} for {soundWanted.Count}"));

        missing.Should().BeEmpty("every picture of [Start, End) is in the result");
        got.Count.Should().BeInRange(wanted.Count, wanted.Count + await HasBFramesAsync(source), "at most has_b_frames past the end (T-220)");
        // An FLV file whose sound is stored 0.7 s ahead loses the sound of its first 0.7 s to the list's inpoint, a fault at the
        // start that the outpoint had no part in: here the sound must run to the end, with none from outside the range.
        var startMayBeLate = source.EndsWith("ahead.flv", StringComparison.Ordinal);
        if (concatRoute)
        {
            // The list's inpoint starts the sound at the keyframe's DECODING time (SPEC-001 I75), up to a few packets early: the
            // range's own sound is there to its end, with nothing after it.
            soundGot.Count.Should().BeInRange(soundWanted.Count, soundWanted.Count + 4);
            soundGot.TakeLast(soundWanted.Count).Should().Equal(soundWanted, "the sound runs to the end of the range and no further");
        }
        else
        {
            soundGot.Should().Equal(
                startMayBeLate ? soundWanted.TakeLast(soundGot.Count).ToList() : soundWanted, "the sound is the source's own packets of the range");
        }

        (await SmartCutJointIntegrity.DecodeAsync(result.OutputPath!)).Lines.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I68 - a kept middle (a head and a copied part, joined by the concat): sound ahead and picture first.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4", true, 0, 8.34)]
    [InlineData(".mp4", true, 0, 8.51)]
    [InlineData(".mp4", true, 0, 9.3)]
    [InlineData(".mp4", true, 2, 8.51)]
    [InlineData(".mp4", false, 0, 8.51)]
    [InlineData(".mp4", false, 2, 9.3)]
    [InlineData(".mov", true, 0, 8.51)]
    [InlineData(".mov", false, 2, 8.34)]
    [InlineData(".mxf", false, 0, 8.34)]
    [InlineData(".mxf", false, 0, 9.3)]
    public async Task AnExactCut_WithAnEnd_HoldsEveryPictureOfTheRange(string extension, bool soundAhead, int bFrames, double end)
    {
        RequireBinaries();
        var source = await MakeAsync(extension, soundAhead, bFrames);
        var dest = Path.Combine(_dir, "middle" + extension);

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), Probe()).CutAsync(source, S(3.3), S(end), dest);

        result.Strategy.Should().Be(SmartCutStrategy.HeadReencode);
        await AssertHoldsTheRangeAsync(source, 3.3, end, result, $"{extension} ahead={soundAhead} bf={bFrames}");
    }

    // serves-spec: SPEC-001#I71 - an MP4 or QuickTime end trim that goes by the concat list.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4", true, 0, 8.34)]
    [InlineData(".mp4", true, 0, 9.3)]
    [InlineData(".mp4", false, 2, 8.51)]
    [InlineData(".mov", true, 0, 8.51)]
    public async Task AnEndTrimByTheConcatList_HoldsEveryPictureOfTheRange(string extension, bool soundAhead, int bFrames, double end)
    {
        RequireBinaries();
        var source = await MakeAsync(extension, soundAhead, bFrames);
        var probe = Probe();
        var keyframe = (await probe.GetKeyframesAsync(source)).First(k => k >= S(3.5));
        var dest = Path.Combine(_dir, "concat" + extension);

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), new NoLandingProbe(probe)).CutAsync(source, keyframe, S(end), dest);

        await AssertHoldsTheRangeAsync(source, keyframe.TotalSeconds, end, result, $"concat {extension} ahead={soundAhead} bf={bFrames}", concatRoute: true);
    }

    // serves-spec: SPEC-001#I68 / SPEC-001#I71 - the end trim (a start on a keyframe, an end inside a GOP).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4", true, 0, 8.51)]
    [InlineData(".mp4", false, 2, 8.51)]
    [InlineData(".mov", true, 0, 8.34)]
    [InlineData(".flv", true, 0, 8.34)]
    [InlineData(".flv", true, 0, 9.3)]
    [InlineData(".flv", false, 0, 8.51)]
    [InlineData(".mxf", false, 0, 8.34)]
    public async Task AnEndTrim_HoldsEveryPictureOfTheRange(string extension, bool soundAhead, int bFrames, double end)
    {
        RequireBinaries();
        var source = await MakeAsync(extension, soundAhead, bFrames);
        var probe = Probe();
        var keyframe = (await probe.GetKeyframesAsync(source)).First(k => k >= S(3.5));
        var dest = Path.Combine(_dir, "trim" + extension);

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(source, keyframe, S(end), dest);

        await AssertHoldsTheRangeAsync(source, keyframe.TotalSeconds, end, result, $"trim {extension} ahead={soundAhead} bf={bFrames}");
    }
}
