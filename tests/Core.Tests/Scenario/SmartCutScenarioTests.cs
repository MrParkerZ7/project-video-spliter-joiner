using FluentAssertions;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests.Scenario;

/// <summary>
/// T-254 (G-060, SPEC-001): scenario cases for the frame-exact (Exact) engine, 7 of the ticket's 50. Every case drives
/// <see cref="SmartCutEngine.CutAsync"/> through its public API with the real planner, argument builder and temp-dir move, and
/// fakes only the probe (<c>VideoFrameProbeTests.FrameProbe</c>, which also answers the frame questions) and the ffmpeg runner.
///
/// <para>The cases are the boundaries the existing tests leave open on the frame-exact path: the head check's tolerance either side of
/// its 2 ms floor (R46-B1 to B3), the end trim's 10 ms keyframe tolerance either side (R71-B1, B2), and three rules around them: a
/// source with no video is not snapped to a frame (R43), the final file replaces one already there (R47), and a cut that falls back
/// leaves nothing behind (R46-B3, R47).</para>
///
/// <para>Each test carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec", "SPEC-001")]</c>, and its name starts with the case
/// id. Nothing depends on the clock or on randomness.</para>
/// </summary>
public sealed class SmartCutScenarioTests : IDisposable
{
    private readonly string _dir;

    public SmartCutScenarioTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t254-smart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>SC workspace: <c>&lt;dir&gt;/clip.mp4</c> holding <c>the-original-bytes</c>.</summary>
    private string Input()
    {
        var path = Path.Combine(_dir, "clip.mp4");
        File.WriteAllText(path, "the-original-bytes");
        return path;
    }

    /// <summary>SC workspace: the output, <c>&lt;dir&gt;/cut.mp4</c>.</summary>
    private string Output => Path.Combine(_dir, "cut.mp4");

    private static VideoFrameProbeTests.FrameProbe FrameProbe(MediaInfoKind kind, double firstFrame) => kind switch
    {
        MediaInfoKind.AudioOnly => new(VideoFrameProbeTests.H264Aac(video: false), VideoFrameProbeTests.Grid2s(), firstFrame: S(firstFrame)),
        MediaInfoKind.Fps300 => new(VideoFrameProbeTests.H264At(300), VideoFrameProbeTests.Grid2s(), firstFrame: S(firstFrame)),
        MediaInfoKind.Fps30 => new(VideoFrameProbeTests.H264At(30), VideoFrameProbeTests.Grid2s(), firstFrame: S(firstFrame)),
        _ => new(VideoFrameProbeTests.H264Aac(), VideoFrameProbeTests.Grid2s(), firstFrame: S(firstFrame)),
    };

    private enum MediaInfoKind
    {
        /// <summary>A 60 s MP4 of AAC only.</summary>
        AudioOnly,

        /// <summary>A 60 s MP4, 1080p H.264 at 300 fps: the head check's tolerance is max(0.5/300 s, 2 ms) = 2 ms.</summary>
        Fps300,

        /// <summary>The same at 30 fps.</summary>
        Fps30,

        /// <summary>The same with no frame rate (<c>VideoFrameProbeTests.H264Aac()</c>).</summary>
        NoRate,
    }

    private void NoTempDir() =>
        Directory.GetDirectories(_dir, ".vsj-smartcut-*").Should().BeEmpty("the temp dir is swept in a finally");

    // ---- R43: a file without video is not frame-snapped ------------------------------------------------------------------------------

    [Trait("case", "SC-split-R43-OS1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R43_OS1_ASourceWithNoVideo_IsCutAtTheRequest_WithNoFrameQuestionAsked()
    {
        var probe = FrameProbe(MediaInfoKind.AudioOnly, firstFrame: 7.033333);
        var runner = new RecordingFakeRunner();

        var result = await new SmartCutEngine(runner, probe).CutAsync(Input(), S(7.018), null, Output);

        result.FellBack.Should().BeFalse();
        result.EffectiveStart.Should().Be(S(7.018), "a file without video is not snapped to a frame");
        probe.SnapAsked.Should().BeEmpty();
        probe.IdrAsked.Should().BeEmpty();
        probe.CountAsked.Should().Be(0);
        runner.Commands.Should().HaveCount(2);
        runner.Commands[1].Should().Contain("concat");
    }

    // ---- R46: the head check's tolerance, and what a fall back leaves ------------------------------------------------------------------

    [Trait("case", "SC-split-R46-B1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R46_B1_AHeadWhoseFirstFrameIs1_9Ms_PassesTheCheck()
    {
        var probe = FrameProbe(MediaInfoKind.Fps300, firstFrame: 7.0);
        probe.HeadFirst = TimeSpan.FromMilliseconds(1.9);
        var runner = new RecordingFakeRunner();

        var result = await new SmartCutEngine(runner, probe).CutAsync(Input(), S(7.0), null, Output);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.Commands.Should().HaveCount(2);
        File.Exists(Output).Should().BeTrue();
    }

    [Trait("case", "SC-split-R46-B2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R46_B2_AHeadWhoseFirstFrameIsExactlyTheTwoMillisecondFloor_PassesTheCheck()
    {
        var probe = FrameProbe(MediaInfoKind.Fps300, firstFrame: 7.0);
        probe.HeadFirst = TimeSpan.FromMilliseconds(2.0);
        var runner = new RecordingFakeRunner();

        var result = await new SmartCutEngine(runner, probe).CutAsync(Input(), S(7.0), null, Output);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.Commands.Should().HaveCount(2);
    }

    [Trait("case", "SC-split-R46-B3")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R46_B3_AHeadWhoseFirstFrameIs2_1Ms_FallsBack_AndLeavesNothing()
    {
        var probe = FrameProbe(MediaInfoKind.Fps300, firstFrame: 7.0);
        probe.HeadFirst = TimeSpan.FromMilliseconds(2.1);
        var runner = new RecordingFakeRunner();

        var result = await new SmartCutEngine(runner, probe).CutAsync(Input(), S(7.0), null, Output);

        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be("the cut cannot be made frame-exact for this video yet");
        runner.Commands.Should().ContainSingle("only the head ran");
        File.Exists(Output).Should().BeFalse();
        NoTempDir();
    }

    // ---- R47: the final file replaces an existing one ---------------------------------------------------------------------------------

    [Trait("case", "SC-split-R47-OS1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R47_OS1_AnExistingOutput_IsReplacedByTheFinalFile_AndNoTempDirIsLeft()
    {
        File.WriteAllText(Output, "old");
        var probe = FrameProbe(MediaInfoKind.Fps30, firstFrame: 7.0);

        var result = await new SmartCutEngine(new RecordingFakeRunner(), probe).CutAsync(Input(), S(7.0), null, Output);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        File.ReadAllText(Output).Should().Be("seg");
        NoTempDir();
    }

    // ---- R71: where an end counts as inside a GOP, either side of the planner's 10 ms ---------------------------------------------------

    [Trait("case", "SC-split-R71-B1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R71_B1_AnEnd9MsPastAKeyframe_IsStillOnIt_AndStaysTheQuietLosslessFallBack()
    {
        var probe = FrameProbe(MediaInfoKind.NoRate, firstFrame: 8.0);
        var runner = new RecordingFakeRunner();

        var result = await new SmartCutEngine(runner, probe).CutAsync(Input(), S(8.0), S(10.009), Output);

        result.FellBack.Should().BeTrue();
        result.Strategy.Should().Be(SmartCutStrategy.PureCopy);
        result.EndSnapped.Should().BeFalse();
        runner.Commands.Should().BeEmpty();
        File.Exists(Output).Should().BeFalse();
    }

    [Trait("case", "SC-split-R71-B2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R71_B2_AnEnd11MsPastAKeyframe_IsInsideTheGop_AndIsCutAsAnEndTrim()
    {
        var probe = FrameProbe(MediaInfoKind.NoRate, firstFrame: 8.0);
        var runner = new ListCapturingRunner();

        var result = await new SmartCutEngine(runner, probe).CutAsync(Input(), S(8.0), S(10.011), Output);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.EffectiveStart.Should().Be(S(8));
        runner.Commands.Should().ContainSingle().Which.Should().Contain("concat");
        var lines = runner.Lists.Should().ContainSingle().Subject.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        lines.Should().Contain("inpoint 8");
        lines.Should().NotContain(l => l.StartsWith("outpoint", StringComparison.Ordinal), "the end is the output's -t (T-360)");
        runner.Commands.Single().Should().ContainInOrder("-t", "2.011");
        File.Exists(Output).Should().BeTrue();
    }
}
