using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-296 — Overwrite replaces earlier output. It never deletes a video the user listed: another row's input on
/// Bulk Cut, or one of the clips on Join.
/// </summary>
public sealed class OverwriteKeepsListedVideosTests
{
    private static readonly IReadOnlyList<TimeSpan> Keyframes =
        Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList();

    private static string NewDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "vsj-listed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
    }

    private static string Write(string dir, string name, string content)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static BulkTrimEngine NewBulk()
    {
        var probe = new FakeProbe(TimeSpan.FromSeconds(10), Keyframes);
        var split = new SplitEngine(
            new RecordingFakeRunner(), probe, new ErrorLogWriter(), new FakeDiskSpaceProbe(long.MaxValue));
        return new BulkTrimEngine(split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue));
    }

    private static BulkTrimItem Row(string input) =>
        new(input, TimeSpan.FromSeconds(3), null,
            Path.Combine(
                Path.GetDirectoryName(input)!,
                Path.GetFileNameWithoutExtension(input) + "_trimmed" + Path.GetExtension(input)),
            Tag: 0);

    // ---- Bulk Cut ------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-002")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overwrite_NeverWritesOverAnotherRowsInput(bool secondRowFirst)
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var b = Write(dir, "a_trimmed.mp4", "SECOND"); // a.mp4's default output name

            var rows = secondRowFirst ? new[] { Row(b), Row(a) } : new[] { Row(a), Row(b) };
            var result = await NewBulk().RunAsync(rows, new BulkTrimOptions(CollisionPolicy.Overwrite));

            File.ReadAllText(b).Should().Be("SECOND", "a listed video is never replaced");
            File.ReadAllText(a).Should().Be("FIRST");
            result.Items.Should().OnlyContain(r => r.Outcome == ItemOutcome.Done);
            result.Items.Single(r => r.Item.InputPath == a).OutputPath
                .Should().Be(Path.Combine(dir, "a_trimmed_2.mp4"), "the row takes a numbered name instead");
        }
        finally { Cleanup(dir); }
    }

    // An unticked row is not in the run, yet it is still a video the user listed.
    [Trait("serves-spec", "SPEC-002")]
    [Theory]
    [InlineData("a_trimmed.mp4")]
    [InlineData("A_TRIMMED.MP4")] // the file system ignores case, so does the guard
    [InlineData(@"\\?\")] // the same file spelled another way
    public async Task Overwrite_NeverWritesOverAListedVideoThatIsNotInTheRun(string listedAs)
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var unticked = Write(dir, "a_trimmed.mp4", "SECOND");

            var result = await NewBulk().RunAsync(
                new[] { Row(a) },
                new BulkTrimOptions(
                    CollisionPolicy.Overwrite,
                    ListedInputs: new[]
                    {
                        listedAs.EndsWith('\\') ? listedAs + unticked : Path.Combine(dir, listedAs),
                    }));

            File.ReadAllText(unticked).Should().Be("SECOND");
            result.Items.Single().OutputPath.Should().Be(Path.Combine(dir, "a_trimmed_2.mp4"));
        }
        finally { Cleanup(dir); }
    }

    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task Overwrite_StillReplacesAnEarlierOutputThatIsNotListed()
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var earlier = Write(dir, "a_trimmed.mp4", "AN-EARLIER-OUTPUT");

            var result = await NewBulk().RunAsync(new[] { Row(a) }, new BulkTrimOptions(CollisionPolicy.Overwrite));

            File.ReadAllText(earlier).Should().Be("seg");
            result.Items.Single().OutputPath.Should().Be(earlier);
        }
        finally { Cleanup(dir); }
    }

    // A player or another program holding the listed video must not hide which file it is.
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task Overwrite_KnowsAListedVideoByAnotherSpelling_EvenWhileItIsHeld()
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var held = Write(dir, "a_trimmed.mp4", "SECOND");

            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                var result = await NewBulk().RunAsync(
                    new[] { Row(a) },
                    new BulkTrimOptions(CollisionPolicy.Overwrite, ListedInputs: new[] { @"\\?\" + held }));

                result.Items.Single().OutputPath.Should().Be(Path.Combine(dir, "a_trimmed_2.mp4"));
            }

            File.ReadAllText(held).Should().Be("SECOND");
        }
        finally { Cleanup(dir); }
    }

    // ---- Join ----------------------------------------------------------------------------------

    // Path text alone would let these through: they name clip 2 in another spelling.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_RefusesAnOutputThatNamesAClipInAnotherSpelling()
    {
        var dir = NewDir();
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var runner = new RecordingFakeRunner();
            var engine = new JoinEngine(runner, new CompatibleProbe());

            var result = await engine.JoinAsync(
                new JoinRequest(new[] { one, two }, @"\\?\" + two, Overwrite: true));

            File.ReadAllText(two).Should().Be("CLIP-TWO");
            runner.Commands.Should().BeEmpty();
            result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("output_is_clip");
        }
        finally { Cleanup(dir); }
    }

    private sealed class CompatibleProbe : IMediaProbe
    {
        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ProbeResult.Success(new MediaInfo(
                TimeSpan.FromSeconds(5), "mp4",
                new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30") },
                new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") })));

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("one.mp4", 1)]
    [InlineData("two.mp4", 2)]
    [InlineData("TWO.MP4", 2)] // the file system ignores case, so does the guard
    public async Task Join_WithOverwrite_RefusesAnOutputThatIsOneOfItsClips(string outputName, int clip)
    {
        var dir = NewDir();
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var runner = new RecordingFakeRunner();
            var engine = new JoinEngine(runner, new CompatibleProbe());

            var result = await engine.JoinAsync(
                new JoinRequest(new[] { one, two }, Path.Combine(dir, outputName), Overwrite: true));

            File.ReadAllText(one).Should().Be("CLIP-ONE");
            File.ReadAllText(two).Should().Be("CLIP-TWO");
            result.Success.Should().BeFalse();
            runner.Commands.Should().BeEmpty("nothing is joined");
            var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
            mismatch.Field.Should().Be("output_is_clip");
            mismatch.Detail.Should().Contain($"clip {clip}");
        }
        finally { Cleanup(dir); }
    }
}
