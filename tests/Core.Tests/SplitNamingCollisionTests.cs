using FluentAssertions;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-273 (SPEC-001 I38, the owner's answer to T-268's D-3): <b>a naming pattern that gives two selected parts one name is
/// refused before ffmpeg.</b> Before the fix a pattern with no <c>{index}</c> rendered the same file for every part, the
/// overwrite check ran before any part existed, and each move replaced the part moved before it: the user got one file
/// holding the last part while the result listed every part. One selected part with a literal name stays valid (the Bulk
/// Cut kept-middle request relies on it).
/// </summary>
public sealed class SplitNamingCollisionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-namecollide-" + Guid.NewGuid().ToString("N"));
    private readonly string _input;
    private readonly string _outDir;

    public SplitNamingCollisionTests()
    {
        Directory.CreateDirectory(_dir);
        _input = Path.Combine(_dir, "clip.mp4");
        File.WriteAllText(_input, "placeholder");
        _outDir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(_outDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort: a temp folder left behind does not fail a test
        }
    }

    private static FakeProbe TenSecondsOneSecondGop() =>
        new(TimeSpan.FromSeconds(10), Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());

    private static readonly TimeSpan[] ThreeAndSix = { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) };

    [Theory]
    [Trait("serves-spec", "SPEC-001")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APatternThatGivesEveryPartOneName_IsRefusedBeforeFfmpeg_AndWritesNothing(bool overwrite)
    {
        var runner = new RecordingFakeRunner();
        var engine = new SplitEngine(runner, TenSecondsOneSecondGop());

        var act = () => engine.SplitAsync(new SplitRequest(
            _input, ThreeAndSix, _outDir, NamingPattern: "{name}_cut{ext}", Overwrite: overwrite));

        (await act.Should().ThrowAsync<SplitException>())
            .Which.Message.Should().Contain("{name}_cut{ext}", "the message names the pattern")
            .And.Contain("clip_cut.mp4", "and the name the parts would share");
        runner.Commands.Should().BeEmpty("the request is refused before any ffmpeg run");
        Directory.EnumerateFileSystemEntries(_outDir).Should().BeEmpty("no part, temp dir or anything else is written");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-001")]
    public async Task TwoSelectedPartsOfThree_SharingOneName_AreRefused()
    {
        var runner = new RecordingFakeRunner();
        var engine = new SplitEngine(runner, TenSecondsOneSecondGop());

        var act = () => engine.SplitAsync(new SplitRequest(
            _input, ThreeAndSix, _outDir, NamingPattern: "{name}_cut{ext}", SelectedSegmentIndices: new[] { 1, 3 }));

        await act.Should().ThrowAsync<SplitException>();
        runner.Commands.Should().BeEmpty();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-001")]
    public async Task OneSelectedPart_WithALiteralName_StillRuns()
    {
        var runner = new RecordingFakeRunner();
        var engine = new SplitEngine(runner, TenSecondsOneSecondGop());

        var result = await engine.SplitAsync(new SplitRequest(
            _input, ThreeAndSix, _outDir, NamingPattern: "{name}_cut{ext}", SelectedSegmentIndices: new[] { 2 }));

        runner.Commands.Should().ContainSingle();
        result.Segments.Should().ContainSingle()
            .Which.Path.Should().Be(Path.Combine(_outDir, "clip_cut.mp4"));
        File.Exists(Path.Combine(_outDir, "clip_cut.mp4")).Should().BeTrue();
    }

    [Theory]
    [Trait("serves-spec", "SPEC-001")]
    [InlineData("{name}-{index}{ext}", "clip-1.mp4", "clip-2.mp4", "clip-3.mp4")]
    [InlineData("{name}_part{index:00}{ext}", "clip_part01.mp4", "clip_part02.mp4", "clip_part03.mp4")]
    public async Task APatternWithAnIndex_StillRunsWithEveryPart(string pattern, string first, string second, string third)
    {
        var runner = new RecordingFakeRunner();
        var engine = new SplitEngine(runner, TenSecondsOneSecondGop());

        var result = await engine.SplitAsync(new SplitRequest(_input, ThreeAndSix, _outDir, NamingPattern: pattern));

        result.Segments.Select(s => Path.GetFileName(s.Path)).Should().Equal(first, second, third);
        result.Segments.Select(s => s.Path).Should().OnlyContain(p => File.Exists(p));
    }
}
