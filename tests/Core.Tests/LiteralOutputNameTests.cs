using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-294 — a video's own name may hold the text of a naming token (<c>{index}</c>, <c>{ext}</c>, <c>{name}</c>).
/// A resolved output file name is a name, not a pattern: expanding it wrote the row to another path, over a
/// neighbouring video.
/// </summary>
public sealed class LiteralOutputNameTests
{
    private static readonly IReadOnlyList<TimeSpan> Keyframes =
        Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList();

    private static string NewDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "vsj-literal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
    }

    private sealed class RecordingDisposer : IOriginalDisposer
    {
        public List<string> Disposed { get; } = new();

        public void DisposeOriginalBackup(string backupPath) => Disposed.Add(backupPath);
    }

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.GetFiles(dir).ToDictionary(p => Path.GetFileName(p), File.ReadAllText);

    private static (BulkTrimEngine Engine, RecordingDisposer Disposer) NewBulk()
    {
        var probe = new FakeProbe(TimeSpan.FromSeconds(10), Keyframes);
        var disposer = new RecordingDisposer();
        var split = new SplitEngine(
            new RecordingFakeRunner(), probe, new ErrorLogWriter(), new FakeDiskSpaceProbe(long.MaxValue), disposer);
        var engine = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue));
        return (engine, disposer);
    }

    // The neighbours are the names an expansion of the chosen video's name would land on.
    [Trait("serves-spec", "SPEC-002")]
    [Theory]
    [InlineData("clip{index}.mp4", "clip2.mp4")]
    [InlineData("clip{ext}.mp4", "clip.mp4.mp4")]
    [InlineData("clip{name}.mp4", "clipclip{name}.mp4")]
    public async Task ReplacingAnOriginalWhoseNameHoldsAToken_RewritesThatVideoOnly(string chosen, string neighbour)
    {
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, chosen);
            File.WriteAllText(input, "CHOSEN");
            File.WriteAllText(Path.Combine(dir, neighbour), "NEIGHBOUR");

            var (engine, disposer) = NewBulk();
            var item = new BulkTrimItem(
                input, TimeSpan.FromSeconds(3), null,
                Path.Combine(dir, Path.GetFileNameWithoutExtension(chosen) + "_trimmed.mp4"), Tag: 0);

            var result = await engine.RunAsync(new[] { item }, new BulkTrimOptions(Output: OutputMode.ReplaceOriginal));

            var after = Snapshot(dir);
            after[neighbour].Should().Be("NEIGHBOUR", "no other video in the folder may change");
            after[chosen].Should().Be("seg", "the chosen video is the one rewritten");
            after.Keys.Should().BeEquivalentTo(new[] { chosen, neighbour, chosen + ".vsj-original" });
            result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
            result.Items.Single().OutputPath.Should().Be(input);
            disposer.Disposed.Should().ContainSingle().Which.Should().Be(input + ".vsj-original");
        }
        finally { Cleanup(dir); }
    }

    [Trait("serves-spec", "SPEC-002")]
    [Theory]
    [InlineData("clip{index}.mp4", "clip2_trimmed.mp4")]
    [InlineData("clip{ext}.mp4", "clip.mp4_trimmed.mp4")]
    [InlineData("clip{name}.mp4", "clipclip{name}_trimmed.mp4")]
    public async Task ANewTrimmedFileForANameThatHoldsAToken_IsWrittenAtItsResolvedPath(string chosen, string neighbour)
    {
        var dir = NewDir();
        try
        {
            var input = Path.Combine(dir, chosen);
            var trimmed = Path.GetFileNameWithoutExtension(chosen) + "_trimmed.mp4";
            File.WriteAllText(input, "CHOSEN");
            File.WriteAllText(Path.Combine(dir, neighbour), "NEIGHBOUR");

            var (engine, _) = NewBulk();
            var item = new BulkTrimItem(
                input, TimeSpan.FromSeconds(3), null, Path.Combine(dir, trimmed), Tag: 0);

            var result = await engine.RunAsync(new[] { item }, new BulkTrimOptions(CollisionPolicy.Overwrite));

            var after = Snapshot(dir);
            after[neighbour].Should().Be("NEIGHBOUR");
            after[chosen].Should().Be("CHOSEN");
            after[trimmed].Should().Be("seg");
            after.Should().HaveCount(3);
            result.Items.Single().OutputPath.Should().Be(Path.Combine(dir, trimmed));
        }
        finally { Cleanup(dir); }
    }

    // The Split screen: the typed pattern's tokens expand, the video's own name is inserted as it is.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("{name}_part{index:00}{ext}", "clip{index}", "clip{index}_part03.mp4")]
    [InlineData("{name}-{index}{ext}", "clip{ext}", "clip{ext}-3.mp4")]
    [InlineData("{index}_{name}{ext}", "{name}", "3_{name}.mp4")]
    [InlineData("{name}_{index:000}{ext}", "a{index}b{ext}", "a{index}b{ext}_003.mp4")]
    public void APatternsNameTokenInsertsTheVideoNameAsItIs(string pattern, string name, string expected)
    {
        SplitEngine.ApplyNamingPattern(pattern, name, ".mp4", 3).Should().Be(expected);
    }

    // An unclosed {index: stays as typed, so its ':' still gets the pattern refused; it never swallows the next token.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void AnUnclosedIndexToken_LeavesTheNextTokenAlone()
    {
        SplitEngine.ApplyNamingPattern("{name}_{index:00{ext}", "clip", ".mp4", 3).Should().Be("clip_{index:00.mp4");
    }
}
