using System.Text.RegularExpressions;
using FluentAssertions;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-205 (SPEC-004 I78): whole-file keyframe scans take turns on a spinning disk, and only on one.</summary>
public sealed class SpinningDiskTests(ITestOutputHelper output) : IDisposable
{
    private const string Packets = """{"packets":[{"pts_time":"0.000000","dts_time":"0.000000","flags":"K__"},{"pts_time":"2.000000","dts_time":"2.000000","flags":"K__"}]}""";

    private readonly string _folder = Directory.CreateTempSubdirectory("vsj-t205-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("")]
    [InlineData("C:\\a\0b.mp4")]
    public void APathThatCannotBeAsked_IsNoSpinningDisk(string path) => SpinningDisk.NumberOf(path).Should().BeNull();

    [Trait("serves-spec", "SPEC-004")]
    [SkippableFact]
    public void TheDriveOfAFile_SaysItsDiskAndWhetherItSpins()
    {
        var disk = SpinningDisk.Ask(Path.Combine(_folder, "a.ts"));

        output.WriteLine($"{_folder}: {disk?.ToString() ?? "the drive does not say"}");
        Skip.If(disk is null && Environment.GetEnvironmentVariable("CI") is not null, "a build machine's virtual disk need not say");
        disk.Should().NotBeNull("otherwise no scan ever takes turns, and nothing else would show it");
        SpinningDisk.Ask(Path.Combine(_folder, "sub", "b.ts")).Should().Be(disk);
        SpinningDisk.NumberOf(Path.Combine(_folder, "a.ts")).Should().Be(disk!.Value.SeekPenalty ? disk.Value.Number : null);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task WholeFileScansOnOneSpinningDisk_RunInTheOrderAsked_AndOneOnAnotherDriveDoesNotWait()
    {
        var runner = new ParkedFfprobeRunner();
        var probe = new MediaProbe(runner) { WholeFileTurns = new DiskTurns(path => path.Contains("spinning") ? 7 : null) };
        var first = probe.GetKeyframesAsync(NewFile("spinning1.ts"));
        var run1 = await runner.NextRunAsync();
        using var gone = new CancellationTokenSource();
        var second = probe.GetKeyframesAsync(NewFile("spinning2.ts"), gone.Token);
        await Task.Delay(50);
        var third = probe.GetKeyframesAsync(NewFile("spinning3.ts"));
        var elsewhere = probe.GetKeyframesAsync(NewFile("ssd.ts"));

        var run2 = await runner.NextRunAsync();
        run2.Args[^1].Should().EndWith("ssd.ts");
        run2.Answer(Packets);
        (await elsewhere.WaitAsync(ParkedFfprobeRunner.Deadline)).Should().HaveCount(2);
        runner.Count.Should().Be(2, "the disk is still being read");

        await gone.CancelAsync();
        await FluentActions.Awaiting(() => second).Should().ThrowAsync<OperationCanceledException>();
        run1.Answer(Packets);
        await first.WaitAsync(ParkedFfprobeRunner.Deadline);

        var run3 = await runner.NextRunAsync();
        run3.Args[^1].Should().EndWith("spinning3.ts", "a scan nobody waits for any more gives up its turn");
        run3.Answer(Packets);
        await third.WaitAsync(ParkedFfprobeRunner.Deadline);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task AScanThatFailsOrIsAbandoned_GivesItsTurnBack()
    {
        var runner = new ParkedFfprobeRunner();
        var probe = new MediaProbe(runner) { WholeFileTurns = new DiskTurns(_ => 7) };
        var fails = probe.GetKeyframesAsync(NewFile("1.ts"));
        (await runner.NextRunAsync()).Fail(new IOException("gone"));
        await FluentActions.Awaiting(() => fails.WaitAsync(ParkedFfprobeRunner.Deadline)).Should().ThrowAsync<IOException>();

        using var gone = new CancellationTokenSource();
        var abandoned = probe.GetKeyframesAsync(NewFile("2.ts"), gone.Token);
        var run = await runner.NextRunAsync();
        await gone.CancelAsync();
        await run.WasStoppedAsync();

        var last = probe.GetKeyframesAsync(NewFile("3.ts"));
        (await runner.NextRunAsync()).Answer(Packets);
        (await last.WaitAsync(ParkedFfprobeRunner.Deadline)).Should().HaveCount(2);
        await FluentActions.Awaiting(() => abandoned).Should().ThrowAsync<OperationCanceledException>();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task AFileWhoseOwnIndexAnswers_TakesNoTurn()
    {
        // On the source: the turn is asked for only where the index gave no list, so a quick file never waits behind a slow one.
        var source = await File.ReadAllTextAsync(SourceOf("MediaProbe.cs"));

        Regex.Matches(source, @"\.EnterAsync\(").Should().ContainSingle();
        source.Should().Contain("if (result is null && WholeFileTurns is { } turns)");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ADriveSlowToAnswer_HoldsUpNoOtherDrive()
    {
        using var answer = new ManualResetEventSlim();
        var turns = new DiskTurns(path =>
        {
            if (path.StartsWith(@"\\slow", StringComparison.Ordinal))
            {
                answer.Wait(ParkedFfprobeRunner.Deadline);
            }

            return null;
        });

        var slow = turns.EnterAsync(@"\\slow\share\a.ts", default);
        (await turns.EnterAsync(@"C:\v\b.ts", default).WaitAsync(ParkedFfprobeRunner.Deadline)).Should().BeNull();
        slow.IsCompleted.Should().BeFalse();
        answer.Set();
        await slow;
    }

    private string NewFile(string name)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, name);
        return path;
    }

    private static string SourceOf(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "Core", "Media", name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException(name);
    }
}
