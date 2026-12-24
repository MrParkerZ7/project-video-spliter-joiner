using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;
using static VideoSplitJoiner.Core.Tests.SmartCutJointTiming;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-202 — which sources Exact cuts, proven per codec (SPEC-001 I45 / I46 / I65). Each codec of the encoder map was cut
/// through the real engine on synthetic files and checked with <see cref="SmartCutJointIntegrity"/> and
/// <see cref="SmartCutJointTiming"/>. H.264, VP9 and AV1 (4:2:0) pass (<see cref="SmartCutJointTimingIntegrationTests"/>);
/// the rest fall back to the lossless cut with the reason:
///
/// <list type="bullet">
/// <item><b>MPEG-4 Part 2</b>: the concat output keeps the head's VOL header, so a source with B-frames, qpel or MPEG
/// quantisation (Xvid files among them) decoded wrong after the joint.</item>
/// <item><b>MPEG-2</b>: an open GOP (ffmpeg's default with B-frames) and interlaced pictures decoded wrong after the joint.</item>
/// <item><b>VP8</b>: only an AVI file holds it beside Matroska/WebM, which already fall back, and AVI fails.</item>
/// <item><b>AVI, whatever the codec</b>: the joint came one frame late with the sound out of step; an H.264 file with
/// B-frames decoded wrong after the joint.</item>
/// <item><b>AV1 other than 8 or 10 bit 4:2:0</b>: the head encoder writes 4:2:0 only, and a 4:4:4 source decoded wrong
/// after the joint.</item>
/// </list>
/// </summary>
public sealed class SmartCutCodecGateTests : IDisposable
{
    private const string Vp8Reason = "frame-exact cutting is not supported for VP8 video yet";
    private const string Mpeg4Reason = "frame-exact cutting is not supported for MPEG-4 Part 2 video such as Xvid or DivX yet";
    private const string Mpeg2Reason = "frame-exact cutting is not supported for MPEG-2 video yet";
    private const string Av1ColorReason = "frame-exact cutting is not supported yet for this AV1 video's color format";
    private const string AviReason = "frame-exact cutting is not supported yet for .avi files";
    private const string WmvReason = "frame-exact cutting is not supported yet for .wmv files";

    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SmartCutCodecGateTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-codec-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static MediaInfo Info(string videoCodec, string? pixFmt = "yuv420p", string container = "mov,mp4,m4a,3gp,3g2,mj2") => new(
        TimeSpan.FromSeconds(30),
        container,
        new[] { new StreamInfo(0, videoCodec, "video", 1920, 1080, pixFmt, null, null, "1/30") },
        new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") });

    private static void ShouldRefuse(MediaInfo info, string reason, string? sourcePath = null, string? outputPath = null)
    {
        SmartCutArgsBuilder.TryResolveEncoders(info, out var video, out var audio, out var why, sourcePath, outputPath)
            .Should().BeFalse();
        video.Should().BeNull();
        audio.Should().BeNull();
        why.Should().Be(reason);
        why.Should().NotContain("joint", "no internal terms in a sentence the row shows");
        why.Should().NotContainAny(new[] { "(", ")" }, "the row warning wraps the reason in parentheses already");
    }

    // ---- The gate ------------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I46 — a codec whose joint was measured to break is refused by name, before the generic branch.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("vp8", Vp8Reason)]
    [InlineData("VP8", Vp8Reason)]
    [InlineData("mpeg4", Mpeg4Reason)]
    [InlineData("mpeg2video", Mpeg2Reason)]
    public void TryResolveEncoders_RefusesACodecWhoseJointBreaks_WithItsOwnReason(string codec, string reason) =>
        ShouldRefuse(Info(codec), reason);

    // serves-spec: SPEC-001#I45 — an AVI is refused by its container, whatever its codec; a codec that cannot be cut at all
    // is still reported as itself.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("h264", AviReason)]
    [InlineData("vp9", AviReason)]
    [InlineData("mpeg4", Mpeg4Reason)]
    [InlineData("vp8", Vp8Reason)]
    public void TryResolveEncoders_RefusesAnAviContainer_AfterTheCodec(string codec, string reason) =>
        ShouldRefuse(Info(codec, container: "avi"), reason);

    // serves-spec: SPEC-001#I45 — the file name counts too: the head and the final take their container from the output name.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(@"C:\v\clip.avi", null)]
    [InlineData(@"C:\v\CLIP.AVI", null)]
    [InlineData(@"C:\v\clip.mp4", @"C:\v\clip_trimmed.avi")]
    public void TryResolveEncoders_RefusesAnAviName_OfTheSourceOrTheOutput(string source, string? output) =>
        ShouldRefuse(Info("h264"), AviReason, source, output);

    // serves-spec: SPEC-001#I46 — T-337: an ASF is refused like an AVI, by its container and by either name.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("asf", null, null)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", @"C:\v\clip.wmv", null)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", @"C:\v\CLIP.ASF", null)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", @"C:\v\clip.mp4", @"C:\v\clip_trimmed.wmv")]
    public void TryResolveEncoders_RefusesAnAsf_ByItsContainerOrItsName(string container, string? source, string? output) =>
        ShouldRefuse(Info("h264", container: container), WmvReason, source, output);

    // serves-spec: SPEC-001#I45 — the AV1 head encoder writes 8 and 10 bit 4:2:0 only; anything else falls back.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("yuv444p")]
    [InlineData("yuv422p")]
    [InlineData("yuv420p12le")]
    [InlineData("gray")]
    [InlineData(null)]
    public void TryResolveEncoders_RefusesAv1_InAPixelFormatTheHeadCannotWrite(string? pixFmt) =>
        ShouldRefuse(Info("av1", pixFmt), Av1ColorReason);

    // serves-spec: SPEC-001#I45 — the codecs that pass stay exact-cuttable.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("av1", "yuv420p", "libsvtav1")]
    [InlineData("av1", "yuv420p10le", "libsvtav1")]
    [InlineData("vp9", "yuv420p", "libvpx-vp9")]
    [InlineData("vp9", "yuv444p", "libvpx-vp9")]
    [InlineData("vp9", "yuv422p", "libvpx-vp9")]
    [InlineData("vp9", "yuv420p10le", "libvpx-vp9")]
    [InlineData("h264", "yuv444p", "libx264")]
    public void TryResolveEncoders_KeepsTheCodecsThatPass(string codec, string pixFmt, string encoder)
    {
        SmartCutArgsBuilder.TryResolveEncoders(Info(codec, pixFmt), out var video, out var audio, out var why).Should().BeTrue();
        video.Should().Be(encoder);
        audio.Should().Be("aac");
        why.Should().BeNull();
    }

    // ---- Sound (T-344) --------------------------------------------------------------------------------------

    private static MediaInfo WithSound(params string[] codecs) => new(
        TimeSpan.FromSeconds(30),
        "mov,mp4,m4a,3gp,3g2,mj2",
        new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30") },
        codecs.Select((c, i) => new StreamInfo(i + 1, c, "audio", null, null, null, 48000, 2, "1/48000")).ToArray());

    private static string SoundReason(string codec) => $"frame-exact cutting is not supported yet for videos with {codec} sound";

    // serves-spec: SPEC-001#I45 — no sound is encoded (T-331), so a codec counts by whether its copy is proven on every cut
    // shape, not by whether an encoder exists for it.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("aac")]
    [InlineData("mp3")]
    [InlineData("MP2")]
    [InlineData("opus")]
    [InlineData("vorbis")]
    [InlineData("ac3")]
    [InlineData("eac3")]
    [InlineData("dts")]
    [InlineData("flac")]
    [InlineData("alac")]
    [InlineData("pcm_s16le")]
    [InlineData("pcm_s16be")]
    [InlineData("pcm_s24le")]
    [InlineData("pcm_s24be")]
    [InlineData("pcm_s32le")]
    [InlineData("pcm_f32le")]
    [InlineData("pcm_u8")]
    [InlineData("pcm_mulaw")]
    [InlineData("pcm_alaw")]
    [InlineData("adpcm_ima_qt")]
    public void TryResolveEncoders_AdmitsASoundCodecWhoseCopyIsProven(string codec)
    {
        SmartCutArgsBuilder.TryResolveEncoders(WithSound(codec), out _, out var sound, out var why).Should().BeTrue(why);
        sound.Should().Be(codec, "the sound keeps its own codec: it is copied, never encoded");
    }

    // serves-spec: SPEC-001#I46 — a sound codec whose copy is not proven is refused by name: the head of MS ADPCM failed to
    // write and MP4 cannot hold TrueHD.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("adpcm_ms")]
    [InlineData("truehd")]
    [InlineData("wmav2")]
    public void TryResolveEncoders_RefusesAnUnprovenSoundCodec_NamingIt(string codec) =>
        ShouldRefuse(WithSound(codec), SoundReason(codec));

    // serves-spec: SPEC-001#I46 — a stream ffprobe names no codec for reads "unknown" (MediaProbe): not shown as a name.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TryResolveEncoders_RefusesASoundTrackOfNoKnownCodec_WithoutCallingItUnknown() =>
        ShouldRefuse(WithSound("unknown"), SoundReason("this kind of"));

    // serves-spec: SPEC-001#I46 — every sound track is copied, so every one is asked, not only the first.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TryResolveEncoders_AsksEverySoundTrack() =>
        ShouldRefuse(WithSound("aac", "truehd"), SoundReason("truehd"));

    // ---- The engine on real files: falls back before any ffmpeg run ------------------------------------------

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    // serves-spec: SPEC-001#I46 / SPEC-001#I65 — real files probe to the codec, container and pixel format the gate reads,
    // and the engine falls back with the reason: no ffmpeg run, no file.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpeg4-bframes.mp4", "-c:v mpeg4 -q:v 3 -bf 2", "yuv420p", "aac", Mpeg4Reason)]
    [InlineData("mpeg2-bframes.mp4", "-c:v mpeg2video -q:v 3 -bf 2", "yuv420p", "aac", Mpeg2Reason)]
    [InlineData("vp8.avi", "-c:v libvpx -b:v 1M", "yuv420p", "libmp3lame", Vp8Reason)]
    [InlineData("vp9.avi", "-c:v libvpx-vp9 -b:v 1M -cpu-used 4", "yuv420p", "libmp3lame", AviReason)]
    [InlineData("h264-bframes.avi", "-c:v libx264 -preset veryfast -bf 2", "yuv420p", "libmp3lame", AviReason)]
    [InlineData("av1-444.mp4", "-c:v libaom-av1 -usage realtime -cpu-used 8 -crf 30 -b:v 0", "yuv444p", "aac", Av1ColorReason)]
    [InlineData("adpcm.mov", "-c:v libx264 -preset veryfast", "yuv420p", "adpcm_ms",
        "frame-exact cutting is not supported yet for videos with adpcm_ms sound")]
    public async Task SmartCutEngine_OnASourceWhoseJointBreaks_FallsBackWithTheReason_AndRunsNoFfmpeg(
        string name, string video, string pixFmt, string audio, string reason)
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
        var encoder = video.Split(' ')[1];
        Skip.IfNot(await SmartCutJointIntegrityTests.HasEncoderAsync(encoder), $"the bundled ffmpeg has no {encoder}");

        var source = await MakeCodecSourceAsync(_dir, name, video, pixFmt, audio);
        var dest = Path.Combine(_dir, "cut" + Path.GetExtension(name));
        var runner = new RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));
        var engine = new SmartCutEngine(runner, new MediaProbe(new FfprobeRunner(Locator())));

        var result = await engine.CutAsync(source, TimeSpan.FromSeconds(3.3), null, dest);

        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be(reason);
        runner.Commands.Should().BeEmpty("nothing is encoded for a source Exact cannot cut");
        File.Exists(dest).Should().BeFalse();
    }
}
