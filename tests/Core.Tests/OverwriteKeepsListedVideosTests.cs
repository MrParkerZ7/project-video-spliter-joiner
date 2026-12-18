using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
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

    // ---- A list that changes during the run (T-298) ---------------------------------------------

    /// <summary>An Exact cut that writes "exact" where it is told to, after running <see cref="DuringCut"/>.</summary>
    private sealed class WritingSmartCut : ISmartCutEngine
    {
        public Action? DuringCut { get; set; }

        public List<string> Targets { get; } = new();

        public Task<SmartCutResult> CutAsync(
            string inputPath, TimeSpan start, TimeSpan? end, string outputPath,
            IProgress<double>? progress = null, CancellationToken ct = default)
        {
            DuringCut?.Invoke();
            Targets.Add(outputPath);
            File.WriteAllText(outputPath, "exact");
            return Task.FromResult(new SmartCutResult(outputPath, SmartCutStrategy.HeadReencode, false, null, TimeSpan.Zero));
        }
    }

    private static BulkTrimEngine NewExactBulk(WritingSmartCut smart)
    {
        var probe = new FakeProbe(TimeSpan.FromSeconds(10), Keyframes);
        var split = new SplitEngine(
            new RecordingFakeRunner(), probe, new ErrorLogWriter(), new FakeDiskSpaceProbe(long.MaxValue));
        return new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), smart);
    }

    private static string[] NamesIn(string dir) =>
        Directory.GetFiles(dir).Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Trait("serves-spec", "SPEC-002")]
    [Theory]
    [InlineData(CollisionPolicy.Overwrite)]
    [InlineData(CollisionPolicy.AutoSuffix)]
    [InlineData(CollisionPolicy.Skip)]
    public async Task ExactCut_NeverWritesOverAVideoListedWhileItRuns(CollisionPolicy policy)
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var theirs = Path.Combine(dir, "a_trimmed.mp4");
            var listed = new List<string> { a };
            var smart = new WritingSmartCut
            {
                DuringCut = () =>
                {
                    Write(dir, "a_trimmed.mp4", "THEIRS"); // appears, and is listed, after the run chose its names
                    listed.Add(theirs);
                },
            };

            var result = await NewExactBulk(smart).RunAsync(
                new[] { Row(a) },
                new BulkTrimOptions(policy, Precision: CutPrecision.Exact, ListedNow: () => listed.ToArray()));

            File.ReadAllText(theirs).Should().Be("THEIRS");
            result.Items.Single().OutputPath.Should().Be(Path.Combine(dir, "a_trimmed_2.mp4"));
            File.ReadAllText(Path.Combine(dir, "a_trimmed_2.mp4")).Should().Be("exact");
            NamesIn(dir).Should().Equal("a.mp4", "a_trimmed.mp4", "a_trimmed_2.mp4");
        }
        finally { Cleanup(dir); }
    }

    // Row 2 already holds a_trimmed_2 (its own name was taken), so row 1's numbered name is the next one.
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task ANumberedNameTakenLateSkipsTheNamesOtherRowsHold()
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var other = Write(dir, "other.mp4", "OTHER");
            var theirs = Path.Combine(dir, "a_trimmed.mp4");
            var listed = new List<string> { a, other };
            var smart = new WritingSmartCut();
            smart.DuringCut = () =>
            {
                if (smart.Targets.Count == 0)
                {
                    Write(dir, "a_trimmed.mp4", "THEIRS");
                    listed.Add(theirs);
                }
            };
            var second = Row(other) with { DesiredOutputPath = Path.Combine(dir, "a_trimmed_2.mp4") };

            var result = await NewExactBulk(smart).RunAsync(
                new[] { Row(a), second },
                new BulkTrimOptions(
                    CollisionPolicy.Overwrite, Precision: CutPrecision.Exact, ListedNow: () => listed.ToArray()));

            result.Items.Select(r => Path.GetFileName(r.OutputPath)).Should().Equal("a_trimmed_3.mp4", "a_trimmed_2.mp4");
            File.ReadAllText(theirs).Should().Be("THEIRS");
        }
        finally { Cleanup(dir); }
    }

    // NTFS takes 255 characters in one name: the working name must not be the output's with more on it.
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task AVeryLongVideoNameStillCutsWhenTheListCanChange()
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, new string('a', 240) + ".mp4", "FIRST");

            var result = await NewBulk().RunAsync(
                new[] { Row(a) }, new BulkTrimOptions(CollisionPolicy.Overwrite, ListedNow: () => new[] { a }));

            result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
            File.ReadAllText(Path.Combine(dir, new string('a', 240) + "_trimmed.mp4")).Should().Be("seg");
            NamesIn(dir).Should().HaveCount(2);
        }
        finally { Cleanup(dir); }
    }

    // The name cannot be taken (another program holds it): the row fails, the file stays and no working file is left.
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task ACutThatCannotTakeItsNameFailsTheRowAndLeavesNoWorkingFile()
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var held = Write(dir, "a_trimmed.mp4", "AN-EARLIER-OUTPUT");

            BatchResult result;
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                result = await NewBulk().RunAsync(
                    new[] { Row(a) },
                    new BulkTrimOptions(CollisionPolicy.Overwrite, ListedNow: () => new[] { a }));
            }

            result.Items.Single().Outcome.Should().Be(ItemOutcome.Failed);
            result.Items.Single().Error!.Message.Should().Contain(held, "the row says which file it could not write");
            File.ReadAllText(held).Should().Be("AN-EARLIER-OUTPUT");
            NamesIn(dir).Should().Equal("a.mp4", "a_trimmed.mp4");
        }
        finally { Cleanup(dir); }
    }

    // A sync client or an indexer holds a file but lets it be deleted: the earlier output was replaced before, and still is.
    [Trait("serves-spec", "SPEC-002")]
    [Theory]
    [InlineData("a")]
    [InlineData("long")] // a name near the file system's limit leaves no room for a longer one beside it
    public async Task AnEarlierOutputHeldWithDeleteSharingIsStillReplaced(string stem)
    {
        var dir = NewDir();
        try
        {
            stem = stem == "long" ? new string('a', 240) : stem;
            var a = Write(dir, stem + ".mp4", "FIRST");
            var earlier = Write(dir, stem + "_trimmed.mp4", "AN-EARLIER-OUTPUT");

            BatchResult result;
            using (new FileStream(earlier, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                result = await NewBulk().RunAsync(
                    new[] { Row(a) },
                    new BulkTrimOptions(CollisionPolicy.Overwrite, ListedNow: () => new[] { a }));
            }

            result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
            File.ReadAllText(earlier).Should().Be("seg");
            NamesIn(dir).Should().HaveCount(2);
        }
        finally { Cleanup(dir); }
    }

    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task AReadOnlyEarlierOutputIsLeftAsItIs()
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var earlier = Write(dir, "a_trimmed.mp4", "AN-EARLIER-OUTPUT");
            File.SetAttributes(earlier, FileAttributes.ReadOnly);

            var result = await NewBulk().RunAsync(
                new[] { Row(a) }, new BulkTrimOptions(CollisionPolicy.Overwrite, ListedNow: () => new[] { a }));

            result.Items.Single().Outcome.Should().Be(ItemOutcome.Failed);
            File.ReadAllText(earlier).Should().Be("AN-EARLIER-OUTPUT");
            NamesIn(dir).Should().Equal("a.mp4", "a_trimmed.mp4");
            File.SetAttributes(earlier, FileAttributes.Normal);
        }
        finally { Cleanup(dir); }
    }

    // A scanner opening the working file for a moment just before it takes its name is waited out.
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task AWorkingFileHeldForAMomentStillTakesItsName()
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            Task? release = null;

            var result = await NewBulk().RunAsync(
                new[] { Row(a) },
                new BulkTrimOptions(CollisionPolicy.Overwrite, ListedNow: () =>
                {
                    if (release is null)
                    {
                        var scan = new FileStream(
                            Directory.GetFiles(dir, ".vsj-new-*").Single(), FileMode.Open, FileAccess.Read, FileShare.Read);
                        release = Task.Delay(150).ContinueWith(_ => scan.Dispose(), TaskScheduler.Default);
                    }

                    return new[] { a };
                }));
            await release!;

            result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
            NamesIn(dir).Should().Equal("a.mp4", "a_trimmed.mp4");
        }
        finally { Cleanup(dir); }
    }

    // Held for good: the row fails, the earlier output is as it was, and the error says where the cut was left.
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task AWorkingFileThatStaysHeldIsNamedAndTheEarlierOutputStays()
    {
        var dir = NewDir();
        FileStream? scan = null;
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var earlier = Write(dir, "a_trimmed.mp4", "AN-EARLIER-OUTPUT");

            var result = await NewBulk().RunAsync(
                new[] { Row(a) },
                new BulkTrimOptions(CollisionPolicy.Overwrite, ListedNow: () =>
                {
                    scan ??= new FileStream(
                        Directory.GetFiles(dir, ".vsj-new-*").Single(), FileMode.Open, FileAccess.Read, FileShare.Read);
                    return new[] { a };
                }));

            result.Items.Single().Outcome.Should().Be(ItemOutcome.Failed);
            result.Items.Single().Error!.Message.Should().Contain(scan!.Name);
            File.ReadAllText(earlier).Should().Be("AN-EARLIER-OUTPUT");
        }
        finally
        {
            scan?.Dispose();
            Cleanup(dir);
        }
    }

    // ---- A refused rename, forced (T-298 review round 2) ----------------------------------------

    private static BulkTrimEngine NewBulkRenaming(Action<string, string> rename)
    {
        var probe = new FakeProbe(TimeSpan.FromSeconds(10), Keyframes);
        var split = new SplitEngine(
            new RecordingFakeRunner(), probe, new ErrorLogWriter(), new FakeDiskSpaceProbe(long.MaxValue));
        return new BulkTrimEngine(split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue))
        {
            Rename = rename,
        };
    }

    // The cut is refused its name, and so is the earlier output on its way back, for a moment or for good.
    [Trait("serves-spec", "SPEC-002")]
    [Theory]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public async Task AnEarlierOutputThatCannotGoBackIsNeverLostOrUnnamed(int refusals)
    {
        var dir = NewDir();
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var earlier = Write(dir, "a_trimmed.mp4", "AN-EARLIER-OUTPUT");
            var refused = 0;

            var result = await NewBulkRenaming((from, to) =>
            {
                // Every move ONTO the output's name: the cut's and the earlier output's way back.
                if (to == earlier && refused < 2L * refusals)
                {
                    refused++;
                    throw new IOException("refused");
                }

                File.Move(from, to);
            }).RunAsync(new[] { Row(a) }, new BulkTrimOptions(CollisionPolicy.Overwrite, ListedNow: () => new[] { a }));

            var row = result.Items.Single();
            if (refusals == 1)
            {
                row.Outcome.Should().Be(ItemOutcome.Done);
                File.ReadAllText(earlier).Should().Be("seg");
                NamesIn(dir).Should().Equal("a.mp4", "a_trimmed.mp4");
                return;
            }

            row.Outcome.Should().Be(ItemOutcome.Failed);
            var aside = Directory.GetFiles(dir, ".vsj-new-*").Single();
            File.ReadAllText(aside).Should().Be("AN-EARLIER-OUTPUT");
            row.Error!.Message.Should().Contain(aside);
        }
        finally { Cleanup(dir); }
    }

    // The earlier output is grabbed as it steps aside and cannot be deleted: the row says where it is.
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task AnEarlierOutputThatCannotBeDeletedIsNamedOnTheRow()
    {
        var dir = NewDir();
        FileStream? scan = null;
        try
        {
            var a = Write(dir, "a.mp4", "FIRST");
            var earlier = Write(dir, "a_trimmed.mp4", "AN-EARLIER-OUTPUT");

            var result = await NewBulkRenaming((from, to) =>
            {
                File.Move(from, to);
                if (from == earlier)
                {
                    scan = new FileStream(to, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
            }).RunAsync(new[] { Row(a) }, new BulkTrimOptions(CollisionPolicy.Overwrite, ListedNow: () => new[] { a }));

            var row = result.Items.Single();
            row.Outcome.Should().Be(ItemOutcome.Done);
            File.ReadAllText(earlier).Should().Be("seg");
            row.Warnings.Should().ContainSingle().Which.Should().Contain(scan!.Name);
        }
        finally
        {
            scan?.Dispose();
            Cleanup(dir);
        }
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

    // T-303: the list is asked just before the joined file takes its name. A candidate is skipped when a file has it or a
    // listed video does, and a listed video is known by the file it names, so another spelling of it counts.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_TakesTheFirstNumberedNameThatIsNeitherOnDiskNorListed()
    {
        var dir = NewDir();
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var theirs = Write(dir, "joined.mp4", "THEIR-VIDEO");
            Write(dir, "joined_2.mp4", "ANOTHER-FILE");
            var listed = new[] { @"\\?\" + theirs, Path.Combine(dir, "JOINED_3.MP4") };
            var engine = new JoinEngine(new WritingJoinRunner(), new CompatibleProbe());

            var result = await engine.JoinAsync(new JoinRequest(
                new[] { one, two }, theirs, Overwrite: true, ListedNow: () => listed));

            result.OutputPath.Should().Be(Path.Combine(dir, "joined_4.mp4"));
            File.ReadAllText(result.OutputPath!).Should().Be("JOINED");
            File.ReadAllText(theirs).Should().Be("THEIR-VIDEO");
            NamesIn(dir).Should().BeEquivalentTo(
                "one.mp4", "two.mp4", "joined.mp4", "joined_2.mp4", "joined_4.mp4");
        }
        finally { Cleanup(dir); }
    }

    // A folder that happens to have a numbered name is no free name for a file.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_PassesOverAFolderThatHasTheNumberedName()
    {
        var dir = NewDir();
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var theirs = Write(dir, "joined.mp4", "THEIR-VIDEO");
            Directory.CreateDirectory(Path.Combine(dir, "joined_2.mp4"));
            var engine = new JoinEngine(new WritingJoinRunner(), new CompatibleProbe());

            var result = await engine.JoinAsync(new JoinRequest(
                new[] { one, two }, theirs, Overwrite: true, ListedNow: () => new[] { theirs }));

            result.OutputPath.Should().Be(Path.Combine(dir, "joined_3.mp4"));
            File.ReadAllText(theirs).Should().Be("THEIR-VIDEO");
        }
        finally { Cleanup(dir); }
    }

    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public void NumberedName_GivesNothingWhenEveryNameIsTaken()
    {
        var asked = 0;

        var name = NumberedName.FirstFree(@"C:\v\a.mp4", _ => ++asked > 0);

        name.Should().BeNull();
        asked.Should().Be(10_000, "the name itself and its forms _2 to _10000");
    }

    // ---- Join: the last step refused (T-304) ----------------------------------------------------

    private static JoinEngine NewJoin(Action? onWait = null) =>
        new(new WritingJoinRunner(), new CompatibleProbe())
        {
            SweepDelay = _ =>
            {
                onWait?.Invoke();
                return Task.CompletedTask;
            },
        };

    // The earlier output cannot be replaced: it stays as it was, and no joined file is left under a working name.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(true)]  // read-only
    [InlineData(false)] // open in a program that does not share delete
    public async Task Join_AnEarlierOutputThatCannotBeReplacedStaysAndNoWorkingFileIsLeft(bool readOnly)
    {
        var dir = NewDir();
        FileStream? held = null;
        var earlier = Path.Combine(dir, "joined.mp4");
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            Write(dir, "joined.mp4", "AN-EARLIER-OUTPUT");
            if (readOnly)
            {
                File.SetAttributes(earlier, FileAttributes.ReadOnly);
            }
            else
            {
                held = new FileStream(earlier, FileMode.Open, FileAccess.Read, FileShare.Read);
            }

            var waits = 0;

            var error = await Record.ExceptionAsync(() => NewJoin(() => waits++)
                .JoinAsync(new JoinRequest(new[] { one, two }, earlier, Overwrite: true)));

            NamesIn(dir).Should().BeEquivalentTo("one.mp4", "two.mp4", "joined.mp4");
            error.Should().BeOfType<IOException>().Which.Message.Should().Contain(earlier)
                .And.NotContain("could not be removed", "the working file went, so the error must not say it stayed");
            waits.Should().BeGreaterThan(0, "a short hold is waited out before the join gives up");
            held?.Dispose();
            File.ReadAllText(earlier).Should().Be("AN-EARLIER-OUTPUT");
        }
        finally
        {
            held?.Dispose();
            if (File.Exists(earlier))
            {
                File.SetAttributes(earlier, FileAttributes.Normal);
            }

            Cleanup(dir);
        }
    }

    // A scanner holding the earlier output, or the joined file, for a moment is waited out.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Join_AHoldThatEndsIsWaitedOut(bool holdTheWorkingFile)
    {
        var dir = NewDir();
        FileStream? scan = null;
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var earlier = Write(dir, "joined.mp4", "AN-EARLIER-OUTPUT");
            var waits = 0;

            // ListedNow is asked just before the result takes its name, so the working file is whole by then.
            var result = await NewJoin(() =>
            {
                waits++;
                scan?.Dispose();
            }).JoinAsync(new JoinRequest(new[] { one, two }, earlier, Overwrite: true, ListedNow: () =>
            {
                scan ??= new FileStream(
                    holdTheWorkingFile ? Directory.GetFiles(dir, "*.vsj-join-*").Single() : earlier,
                    FileMode.Open, FileAccess.Read, FileShare.Read);
                return Array.Empty<string>();
            }));

            result.OutputPath.Should().Be(earlier);
            waits.Should().Be(1);
            File.ReadAllText(earlier).Should().Be("JOINED");
            NamesIn(dir).Should().BeEquivalentTo("one.mp4", "two.mp4", "joined.mp4");
        }
        finally
        {
            scan?.Dispose();
            Cleanup(dir);
        }
    }

    // The joined file is held for good: the earlier output is back as it was, and the error says where the join was left.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_AWorkingFileThatStaysHeldIsNamedAndTheEarlierOutputStays()
    {
        var dir = NewDir();
        FileStream? scan = null;
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var earlier = Write(dir, "joined.mp4", "AN-EARLIER-OUTPUT");
            var waits = 0;

            // The hold ends right after the join gives up: the file its error names must not be removed behind it.
            var engine = NewJoin(() =>
            {
                if (++waits > TempSweep.Backoff.Count)
                {
                    scan!.Dispose();
                }
            });

            var error = await Record.ExceptionAsync(() => engine.JoinAsync(new JoinRequest(
                new[] { one, two }, earlier, Overwrite: true, ListedNow: () =>
                {
                    scan ??= new FileStream(
                        Directory.GetFiles(dir, "*.vsj-join-*").Single(), FileMode.Open, FileAccess.Read, FileShare.Read);
                    return Array.Empty<string>();
                })));

            error.Should().BeOfType<IOException>().Which.Message.Should().Contain(scan!.Name);
            File.ReadAllText(earlier).Should().Be("AN-EARLIER-OUTPUT");
            NamesIn(dir).Should().BeEquivalentTo("one.mp4", "two.mp4", "joined.mp4", Path.GetFileName(scan.Name));
        }
        finally
        {
            scan?.Dispose();
            Cleanup(dir);
        }
    }

    // A player that lets the file be deleted: stepping the old file aside replaces it, with nothing left behind.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_AnEarlierOutputHeldWithDeleteSharingIsStillReplaced()
    {
        var dir = NewDir();
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var earlier = Write(dir, "joined.mp4", "AN-EARLIER-OUTPUT");

            JoinResult result;
            using (new FileStream(earlier, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                result = await NewJoin().JoinAsync(new JoinRequest(new[] { one, two }, earlier, Overwrite: true));
            }

            result.OutputPath.Should().Be(earlier);
            File.ReadAllText(earlier).Should().Be("JOINED");
            NamesIn(dir).Should().BeEquivalentTo("one.mp4", "two.mp4", "joined.mp4");
        }
        finally { Cleanup(dir); }
    }

    // The list is asked on every try: a video added while a refusal is waited out is not written over.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_AVideoListedWhileARefusalIsWaitedOutIsNotWrittenOver()
    {
        var dir = NewDir();
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var theirs = Write(dir, "joined.mp4", "THEIR-VIDEO");
            var listed = Array.Empty<string>();

            JoinResult result;
            using (new FileStream(theirs, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                result = await NewJoin(() => listed = new[] { theirs }).JoinAsync(
                    new JoinRequest(new[] { one, two }, theirs, Overwrite: true, ListedNow: () => listed));
            }

            result.OutputPath.Should().Be(Path.Combine(dir, "joined_2.mp4"));
            File.ReadAllText(theirs).Should().Be("THEIR-VIDEO");
        }
        finally { Cleanup(dir); }
    }

    // On a network share a delete that succeeds leaves the name until the last handle closes: that is waited out too.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_OnAShare_AnEarlierOutputStillBeingLetGoIsNotReportedAsLeftBehind()
    {
        var local = NewDir();
        FileStream? scan = null;
        try
        {
            var dir = @"\\localhost\" + local[0] + "$" + local[2..];
            Skip.IfNot(Directory.Exists(dir), "this machine does not serve its own drive as a share");
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var earlier = Write(dir, "joined.mp4", "AN-EARLIER-OUTPUT");
            var engine = NewJoin(() => scan?.Dispose());
            engine.Rename = (from, to) =>
            {
                File.Move(from, to);
                if (from == earlier)
                {
                    scan = new FileStream(to, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                }
            };

            var result = await engine.JoinAsync(new JoinRequest(new[] { one, two }, earlier, Overwrite: true));

            result.Warning.Should().BeNull();
            NamesIn(dir).Should().BeEquivalentTo("one.mp4", "two.mp4", "joined.mp4");
        }
        finally
        {
            scan?.Dispose();
            Cleanup(local);
        }
    }

    // The earlier output is grabbed as it steps aside and cannot be deleted: the result says where it is.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_AnEarlierOutputThatCannotBeDeletedIsNamedOnTheResult()
    {
        var dir = NewDir();
        FileStream? held = null;
        try
        {
            var one = Write(dir, "one.mp4", "CLIP-ONE");
            var two = Write(dir, "two.mp4", "CLIP-TWO");
            var earlier = Write(dir, "joined.mp4", "AN-EARLIER-OUTPUT");
            var engine = NewJoin();
            engine.Rename = (from, to) =>
            {
                File.Move(from, to);
                if (from == earlier)
                {
                    held = new FileStream(to, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
            };

            var result = await engine.JoinAsync(new JoinRequest(new[] { one, two }, earlier, Overwrite: true));

            result.Success.Should().BeTrue();
            File.ReadAllText(earlier).Should().Be("JOINED");
            result.Warning.Should().Contain(held!.Name);
        }
        finally
        {
            held?.Dispose();
            Cleanup(dir);
        }
    }

    private sealed class WritingJoinRunner : IFfmpegRunner
    {
        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args,
            TimeSpan? totalDuration = null,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            File.WriteAllText(args.ToList()[^1], "JOINED");
            return Task.FromResult(new FfmpegResult(0, new List<string>().AsReadOnly()));
        }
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
