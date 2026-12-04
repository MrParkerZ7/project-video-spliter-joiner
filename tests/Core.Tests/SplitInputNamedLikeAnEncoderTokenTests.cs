using FluentAssertions;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// The cases here change <see cref="Environment.CurrentDirectory"/>, which is process-global, so their collection never
/// runs beside another test.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessCurrentDirectoryCollection
{
    public const string Name = "process current directory";
}

/// <summary>
/// T-272 (SPEC-001 I22, the owner's answer to T-268's D-1): <b>a file name is not an encoder flag.</b> The copy-invariant
/// guard compares every token of a built command with <see cref="SplitArgsBuilder.ForbiddenEncoderTokens"/>; before the
/// fix the input path was passed as given, so a relative input called <c>aac</c> (or <c>h264</c>, <c>hevc</c>, …) equalled a
/// forbidden token and the split was refused with "would re-encode. Refusing to run". The engine now hands ffmpeg the
/// input's full path, which always holds a folder separator and so can never equal a bare flag or codec name.
/// </summary>
[Collection(ProcessCurrentDirectoryCollection.Name)]
public sealed class SplitInputNamedLikeAnEncoderTokenTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-tokenname-" + Guid.NewGuid().ToString("N"));
    private readonly string _previousDirectory = Environment.CurrentDirectory;

    public SplitInputNamedLikeAnEncoderTokenTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.CurrentDirectory = _dir;
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _previousDirectory;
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

    /// <summary>A 1,000-byte file with the given bare name in the current folder; returns the output folder.</summary>
    private string FileInCurrentFolder(string name)
    {
        File.WriteAllBytes(Path.Combine(_dir, name), new byte[1000]);
        var outDir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(outDir);
        return outDir;
    }

    [Theory]
    [Trait("serves-spec", "SPEC-001")]
    [InlineData("aac")]
    [InlineData("h264")]
    [InlineData("hevc")]
    public async Task AFileNamedLikeAnEncoderToken_SplitsOnTheMuxerPath(string name)
    {
        var outDir = FileInCurrentFolder(name);
        var runner = new RecordingFakeRunner();
        var engine = new SplitEngine(runner, TenSecondsOneSecondGop());

        var result = await engine.SplitAsync(new SplitRequest(name, new[] { TimeSpan.FromSeconds(5) }, outDir));

        runner.Commands.Should().ContainSingle("the full-file split is one muxer pass");
        result.Segments.Should().HaveCount(2, "a cut at 5 s gives two parts");
        var tokens = runner.Commands[0];
        tokens[tokens.ToList().IndexOf("-i") + 1].Should().Be(
            Path.Combine(_dir, name), "ffmpeg is handed the input's full path, never the bare name");
        result.Segments.Select(s => s.Path).Should().OnlyContain(p => File.Exists(p));
    }

    [Theory]
    [Trait("serves-spec", "SPEC-001")]
    [InlineData("h264")]
    [InlineData("mpeg4")]
    public async Task AFileNamedLikeAnEncoderToken_SplitsOnThePerSegmentPath(string name)
    {
        var outDir = FileInCurrentFolder(name);
        var runner = new RecordingFakeRunner();
        var engine = new SplitEngine(runner, TenSecondsOneSecondGop());

        var result = await engine.SplitAsync(new SplitRequest(
            name, new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) }, outDir, SelectedSegmentIndices: new[] { 2 }));

        runner.Commands.Should().ContainSingle("a subset of one part is one per-segment run");
        var tokens = runner.Commands[0];
        tokens[tokens.ToList().IndexOf("-i") + 1].Should().Be(Path.Combine(_dir, name));
        result.Segments.Should().ContainSingle();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-001")]
    public async Task AFileNamedLikeAToken_GivenWithAFolder_StillSplits()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        File.WriteAllBytes(Path.Combine(_dir, "sub", "aac"), new byte[1000]);
        var outDir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(outDir);
        var runner = new RecordingFakeRunner();
        var engine = new SplitEngine(runner, TenSecondsOneSecondGop());

        var result = await engine.SplitAsync(new SplitRequest(
            Path.Combine("sub", "aac"), new[] { TimeSpan.FromSeconds(5) }, outDir));

        result.Segments.Should().HaveCount(2);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-001")]
    public async Task TheUsersPath_StillNamesTheInputInAMessage()
    {
        var outDir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(outDir);
        var engine = new SplitEngine(new RecordingFakeRunner(), TenSecondsOneSecondGop());

        var act = () => engine.SplitAsync(new SplitRequest("aac", new[] { TimeSpan.FromSeconds(5) }, outDir));

        (await act.Should().ThrowAsync<SplitException>())
            .Which.Message.Should().Contain("'aac'", "a message names the path the user gave, not the resolved one");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-001")]
    public void AForbiddenOptionOrValue_IsStillRefusedByTheGuard()
    {
        SplitArgsBuilder.SatisfiesCopyInvariant(new[] { "-i", @"C:\v\aac", "-map", "0", "-c", "copy", "-c:v", "libx264", "out.mp4" })
            .Should().BeFalse("the guard itself did not change: a forbidden option or codec value still fails it");
        SplitArgsBuilder.SatisfiesCopyInvariant(new[] { "-i", @"C:\v\aac", "-map", "0", "-c", "copy", @"C:\v\out.mp4" })
            .Should().BeTrue("a full path holding a token's name is not the token");
    }
}
