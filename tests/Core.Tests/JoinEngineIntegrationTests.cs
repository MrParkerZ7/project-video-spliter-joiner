using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// End-to-end join tests against the real ffmpeg over synthetic clips. Compatible sets join to
/// one playable mp4 (re-probed via T-003, duration ≈ sum, order preserved); an incompatible set
/// is refused with a named reason and NO output file on disk. Guarded to skip when the binaries
/// are absent.
/// </summary>
[Collection(JoinFixturesCollection.Name)]
public class JoinEngineIntegrationTests
{
    private readonly JoinFixtures _fixtures;
    private readonly ITestOutputHelper _output;

    public JoinEngineIntegrationTests(JoinFixtures fixtures, ITestOutputHelper output)
    {
        _fixtures = fixtures;
        _output = output;
    }

    private static MediaProbe MakeProbe() =>
        new(new FfprobeRunner(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe)));

    private static JoinEngine MakeEngine()
    {
        var locator = new FfmpegBinaryLocator(
            ffmpegOverride: FfmpegTestBinaries.Ffmpeg,
            ffprobeOverride: FfmpegTestBinaries.Ffprobe);
        var runner = new FfmpegRunner(locator);
        var probe = new MediaProbe(new FfprobeRunner(locator));
        return new JoinEngine(runner, probe);
    }

    private bool ShouldSkip()
    {
        if (FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg"))
        {
            return true;
        }

        return FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static string NewOutPath(string ext = ".mp4")
    {
        var d = Path.Combine(Path.GetTempPath(), "vsj-join-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return Path.Combine(d, "joined" + ext);
    }

    [SkippableFact]
    public async Task Join_ThreeCompatibleClips_ProducesOnePlayableFile_DurationSumsPreserved()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var engine = MakeEngine();
            var probe = MakeProbe();

            var req = new JoinRequest(
                new[] { _fixtures.ClipAPath, _fixtures.ClipBPath, _fixtures.ClipCPath }, // 3s + 2s + 2s = 7s
                outPath);

            var result = await engine.JoinAsync(req);

            result.Success.Should().BeTrue($"join should succeed for compatible clips; refusal={Describe(result.Refusal)}");
            result.OutputPath.Should().NotBeNull();
            File.Exists(result.OutputPath!).Should().BeTrue();

            var probed = await probe.ProbeAsync(result.OutputPath!);
            probed.IsSuccess.Should().BeTrue("joined output must probe cleanly");
            var info = ((ProbeResult.ProbeSucceeded)probed).Info;
            info.HasVideo.Should().BeTrue();
            info.Duration.Should().BeCloseTo(TimeSpan.FromSeconds(7), TimeSpan.FromMilliseconds(400));

            _output.WriteLine($"joined duration = {info.Duration.TotalSeconds:F3}s (expected ≈ 7s)");
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    /// <summary>Clip A with sound, with a cover of <paramref name="size"/> stored ahead of its video.</summary>
    private async Task<string> CoverFirstAsync(string dir, string name, string size)
    {
        var runner = new FfmpegRunner(new FfmpegBinaryLocator(ffmpegOverride: FfmpegTestBinaries.Ffmpeg));
        var jpeg = Path.Combine(dir, name + ".jpg");
        var covered = Path.Combine(dir, name + "-after.mp4");
        foreach (var args in new[]
        {
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=" + size, "-frames:v", "1").Output(jpeg),
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath).Input(jpeg)
                .Raw("-map", "0", "-map", "1", "-c", "copy", "-disposition:v:1", "attached_pic").Output(covered),
        })
        {
            var run = await runner.RunAsync(args);
            run.ExitCode.Should().Be(0, run.StdErrText);
        }

        var path = Path.Combine(dir, name + ".mp4");
        await File.WriteAllBytesAsync(path, Mp4Boxes.UdtaBeforeTheTracks(await File.ReadAllBytesAsync(covered)));
        return path;
    }

    private static async Task<int> PacketCountAsync(string path, string stream)
    {
        var json = await new FfprobeRunner(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe)).RunJsonAsync(
            FfmpegArgs.ForFfprobe().Raw("-v", "error", "-select_streams", stream, "-show_entries", "packet=pts", "-print_format", "json").Input(path));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("packets").GetArrayLength();
    }

    // serves-spec: SPEC-003 - T-343 review repro: with the picture listed first, a cover-first clip and a plain one passed the check, and
    // the concat, which matches streams by place, wrote a broken file (the second clip's sound gone) and reported it done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Join_ACoverFirstClip_WithAPlainOne_Refuses_NoFileWritten(bool coverFirstLeads)
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var covered = await CoverFirstAsync(Path.GetDirectoryName(outPath)!, "covered", "160x120");
            var clips = coverFirstLeads ? new[] { covered, _fixtures.ClipAWithAudioPath } : new[] { _fixtures.ClipAWithAudioPath, covered };

            var result = await MakeEngine().JoinAsync(new JoinRequest(clips, outPath));

            result.Success.Should().BeFalse();
            result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("track_positions");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343: two clips with their covers stored alike join, whatever their cover art is.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_TwoCoverFirstClips_KeepsEveryPictureAndSoundPacket()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var first = await CoverFirstAsync(dir, "one", "160x120");
            var second = await CoverFirstAsync(dir, "two", "64x64");

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { first, second }, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");
            var info = ((ProbeResult.ProbeSucceeded)await MakeProbe().ProbeAsync(result.OutputPath!)).Info;
            var places = new[] { info.VideoStreams.MaxBy(v => v.Width)!.Index, info.AudioStreams.Single().Index };
            (await PacketCountAsync(result.OutputPath!, places[0].ToString())).Should().Be(2 * await PacketCountAsync(_fixtures.ClipAWithAudioPath, "V:0"));
            (await PacketCountAsync(result.OutputPath!, places[1].ToString())).Should().Be(2 * await PacketCountAsync(_fixtures.ClipAWithAudioPath, "a:0"));
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    [SkippableFact]
    public async Task CheckCompatibility_OnCompatibleSet_ReturnsCompatibleNoMismatches()
    {
        if (ShouldSkip())
        {
            return;
        }

        var engine = MakeEngine();
        var report = await engine.CheckCompatibilityAsync(
            new[] { _fixtures.ClipAPath, _fixtures.ClipBPath, _fixtures.ClipCPath });

        report.Compatible.Should().BeTrue($"mismatches: {Describe(report)}");
        report.Mismatches.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Join_WithIncompatibleResolution_Refuses_NamesClip_NoFileWritten()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var engine = MakeEngine();

            // clipDifferentRes (640x480) is clip 2 in the set; A is the 320x240 reference.
            var req = new JoinRequest(
                new[] { _fixtures.ClipAPath, _fixtures.ClipDifferentResPath, _fixtures.ClipCPath },
                outPath);

            var result = await engine.JoinAsync(req);

            result.Success.Should().BeFalse();
            result.OutputPath.Should().BeNull();
            result.Refusal.Should().NotBeNull();
            result.Refusal!.Mismatches.Should().Contain(m => m.Field == "resolution");
            result.Refusal!.Mismatches.Single(m => m.Field == "resolution").Detail
                .Should().Contain("clip 2").And.Contain("640x480");

            // CRITICAL: nothing may be written on an incompatible join.
            File.Exists(outPath).Should().BeFalse("a refused (incompatible) join must NOT write an output file");

            _output.WriteLine($"refusal: {Describe(result.Refusal)}");
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    [SkippableFact]
    public async Task Join_TwoCompatibleClipsWithAudio_OutputKeepsAudio()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var engine = MakeEngine();
            var probe = MakeProbe();

            var result = await engine.JoinAsync(new JoinRequest(
                new[] { _fixtures.ClipAWithAudioPath, _fixtures.ClipBWithAudioPath }, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");

            var probed = await probe.ProbeAsync(result.OutputPath!);
            var info = ((ProbeResult.ProbeSucceeded)probed).Info;
            info.HasVideo.Should().BeTrue();
            info.HasAudio.Should().BeTrue("joined output must keep the audio stream (-map 0)");
            info.Duration.Should().BeCloseTo(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(400));
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    [SkippableFact]
    public async Task Join_SingleInput_PassthroughCopy_ProducesPlayableFile()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var engine = MakeEngine();
            var probe = MakeProbe();

            var result = await engine.JoinAsync(new JoinRequest(new[] { _fixtures.ClipAPath }, outPath));

            result.Success.Should().BeTrue($"single-input passthrough should succeed; refusal={Describe(result.Refusal)}");
            File.Exists(result.OutputPath!).Should().BeTrue();

            var probed = await probe.ProbeAsync(result.OutputPath!);
            probed.IsSuccess.Should().BeTrue();
            var info = ((ProbeResult.ProbeSucceeded)probed).Info;
            info.HasVideo.Should().BeTrue();
            info.Duration.Should().BeCloseTo(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(400));
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    private static string Describe(CompatReport? report) =>
        report is null ? "<none>" : string.Join("; ", report.Mismatches.Select(m => $"[{m.Field}] {m.Detail}"));

    private static void TryDeleteParent(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (dir is not null && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // best-effort
        }
    }
}
