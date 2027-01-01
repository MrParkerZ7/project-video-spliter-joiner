using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-425 (SPEC-001 I90) - which sentence a cut of a source that holds less than it states gets, on a scripted probe.</summary>
public sealed class CutShortSourceUnitTests
{
    private sealed class ScriptedContents : IClipContentProbe
    {
        public TimeSpan? Reaches { get; init; }

        public bool Shorter { get; init; }

        public Exception? Throws { get; init; }

        public int Asked { get; private set; }

        public Task<TimeSpan?> GetContentEndAsync(string path, TimeSpan stated, CancellationToken ct = default)
        {
            Asked++;
            return Throws is null ? Task.FromResult(Reaches) : Task.FromException<TimeSpan?>(Throws);
        }

        public bool IsShorterThanItsHeader(string path) => Shorter;

        public bool StatesItsSize(string path) => false;
    }

    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    private static MediaInfo Info(string container, double seconds, double start = 0) => new(
        Seconds(seconds),
        container,
        new[] { new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/1000", 30, 30) },
        Array.Empty<StreamInfo>(),
        Seconds(start));

    private static Task<string?> NoteAsync(
        IClipContentProbe? contents, MediaInfo info, params (int? Number, double From, double? To)[] parts) =>
        SourceContent.ShortCutNoteAsync(
            contents, "clip", info,
            parts.Select(p => new SourceContent.CutRange(p.Number, Seconds(p.From), p.To is { } to ? Seconds(to) : null)).ToList(),
            CancellationToken.None);

    private const string Mp4 = "mov,mp4,m4a,3gp,3g2,mj2";

    // serves-spec: SPEC-001#I90 - one short part is given its amount, times from a minute on as a clock.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task One_short_part_is_said_with_what_it_misses()
    {
        var note = await NoteAsync(new ScriptedContents { Reaches = Seconds(90) }, Info(Mp4, 600), (2, 60, 300));

        note.Should().Be(
            "The video holds footage only up to 1:30 of the 10:00 it states, so it may be cut off or damaged: "
            + "part 2 is about 3:30 shorter than asked.");
    }

    // serves-spec: SPEC-001#I90 - several are named together, in one sentence; one that ends in time is not among them.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Several_short_parts_are_named_in_one_note()
    {
        var note = await NoteAsync(
            new ScriptedContents { Reaches = Seconds(4) }, Info(Mp4, 10), (1, 0, 2), (2, 2, 5), (3, 5, 7), (4, 7, null));

        note.Should().EndWith("parts 2, 3 and 4 are shorter than asked.");
    }

    // serves-spec: SPEC-001#I90 - a range with no end runs to the file's, one past it is held against the file's, and a part
    // that starts past what is there misses no more than its own length.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(2.0, null, "6.0 s")]
    [InlineData(2.0, 60.0, "6.0 s")]
    [InlineData(6.0, 9.0, "3.0 s")]
    public async Task What_a_kept_part_misses_is_counted_inside_its_own_range(double from, double? to, string missing)
    {
        var note = await NoteAsync(new ScriptedContents { Reaches = Seconds(4) }, Info(Mp4, 10), (null, from, to));

        note.Should().EndWith($"the kept part is about {missing} shorter than asked.");
    }

    // serves-spec: SPEC-001#I90 - a lossless cut that ends on a keyframe before the file stops did not write what is there past it.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(2.0, 9.0, 3.0, "6.0 s")] // the end snapped back to 3
    [InlineData(2.0, 9.0, 8.0, "5.0 s")] // a keyframe past what is there: it writes up to where the file stops
    [InlineData(6.0, 9.0, 3.0, "3.0 s")] // no more than the range asked
    public async Task A_lossless_ranges_missing_part_is_counted_from_where_it_ends(double from, double to, double keyframe, string missing)
    {
        var note = await SourceContent.ShortCutNoteAsync(
            new ScriptedContents { Reaches = Seconds(4) }, "clip", Info(Mp4, 10),
            new[] { new SourceContent.CutRange(null, Seconds(from), Seconds(to), Seconds(keyframe)) }, CancellationToken.None);

        note.Should().EndWith($"the kept part is about {missing} shorter than asked.");
    }

    // serves-spec: SPEC-001#I90 - within the slack, and a file that holds what it states: nothing.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(4.0, 0.0, 4.2)] // the range passes the end by less than the slack
    [InlineData(4.0, 0.0, 3.0)] // the range ends in time
    [InlineData(9.9, 0.0, 10.0)] // the file holds what it states
    public async Task A_range_the_file_holds_says_nothing(double reaches, double from, double to)
    {
        var note = await NoteAsync(new ScriptedContents { Reaches = Seconds(reaches) }, Info(Mp4, 10), (1, from, to));

        note.Should().BeNull();
    }

    // serves-spec: SPEC-001#I90 - a container that states no length, and a file with none, are not asked at all.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("mpegts", 10.0)]
    [InlineData("mpeg", 10.0)]
    [InlineData("mxf", 10.0)]
    [InlineData("asf", 10.0)]
    [InlineData("mp3", 10.0)]
    [InlineData(Mp4, 0.0)]
    public async Task A_file_whose_length_tells_nothing_is_not_asked(string container, double seconds)
    {
        var contents = new ScriptedContents { Reaches = Seconds(2) };

        var note = await NoteAsync(contents, Info(container, seconds), (1, 0, 9));

        note.Should().BeNull();
        contents.Asked.Should().Be(0);
    }

    // serves-spec: SPEC-001#I90 - where the header is not taken at its word nothing can be said, so a file is not read for it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_file_whose_times_start_late_is_not_read()
    {
        var contents = new ScriptedContents { Reaches = Seconds(2) };

        var note = await NoteAsync(contents, Info(Mp4, 10, start: 30), (1, 30, 39));

        note.Should().BeNull();
        contents.Asked.Should().Be(0);
    }

    // serves-spec: SPEC-001#I90 - what cannot be said is not said, and the note never fails the cut.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task An_answer_that_cannot_be_had_says_nothing()
    {
        (await NoteAsync(null, Info(Mp4, 10), (1, 0, 9))).Should().BeNull();
        (await NoteAsync(new ScriptedContents { Reaches = null }, Info(Mp4, 10), (1, 0, 9))).Should().BeNull();
        (await NoteAsync(new ScriptedContents { Throws = new IOException("held") }, Info(Mp4, 10), (1, 0, 9))).Should().BeNull();
    }

    // serves-spec: SPEC-001#I90 - the caller's own cancel is not swallowed.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_cancel_gets_out()
    {
        var asking = () => NoteAsync(new ScriptedContents { Throws = new OperationCanceledException() }, Info(Mp4, 10), (1, 0, 9));

        await asking.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class ShortSmartCut : ISmartCutEngine
    {
        public Task<SmartCutResult> CutAsync(
            string inputPath, TimeSpan start, TimeSpan? end, string outputPath, IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            File.WriteAllText(outputPath, "cut");
            return Task.FromResult(
                new SmartCutResult(outputPath, SmartCutStrategy.HeadReencode, false, null, Seconds(0.5), start) { Warning = "short" });
        }
    }

    private sealed class NeverSplit : ISplitEngine
    {
        public Task<SplitResult> SplitAsync(
            SplitRequest req, IProgress<double>? progress = null, CancellationToken ct = default,
            IProgress<OperationStatus>? status = null, IProgress<PartProgress>? partProgress = null) =>
            throw new NotSupportedException();
    }

    private sealed class NeverBuild : IBulkTrimRequestBuilder
    {
        public Task<SplitRequest> BuildAsync(BulkTrimItem item, string effectiveOutputPath, bool overwrite, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    // serves-spec: SPEC-001#I90 - an Exact row that was made is Done, with the engine's warning as its own.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task An_exact_rows_warning_is_the_engines()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-t425u-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = Path.Combine(dir, "a.mp4");
            await File.WriteAllTextAsync(input, "clip");

            var batch = await new BulkTrimEngine(new NeverSplit(), new NeverBuild(), new ShortSmartCut()).RunAsync(
                new[] { new BulkTrimItem(input, Seconds(1), null, Path.Combine(dir, "out.mp4")) },
                new BulkTrimOptions(Precision: CutPrecision.Exact));

            var row = batch.Items.Should().ContainSingle().Subject;
            row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
            row.Warnings.Should().Equal("short");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
