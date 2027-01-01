using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-425 (SPEC-001 I90) - a cut of a file that was cut off part way. Real ffmpeg, synthetic media.
///
/// <para><b>The defect.</b> Such a file still states its whole length, so a range that passes where its packets end is
/// accepted; ffmpeg writes what is there and exits 0, and where the file stops between two packets it prints no line. The part,
/// or the Bulk Cut row, was reported done, seconds short, with no word.</para>
/// </summary>
public sealed class CutShortSourceIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public CutShortSourceIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t425-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private static FfmpegRunner Runner() => new(Locator());

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    private string In(string name) => Path.Combine(_dir, name);

    private Errors.ErrorLogWriter Logs() => new(In("logs"));

    private SplitEngine Splitter() => new(Runner(), Probe(), Logs());

    private static SmartCutEngine Exact() => new(Runner(), Probe());

    private BulkTrimEngine Bulk()
    {
        var probe = Probe();
        return new BulkTrimEngine(
            new SplitEngine(Runner(), probe, Logs()), new KeptMiddleRequestBuilder(probe), new SmartCutEngine(Runner(), probe));
    }

    /// <summary>10 s of picture at 30 fps with a keyframe every second, its index at the front, and sound unless asked for none.</summary>
    private async Task<string> WholeAsync(string extension = "mp4", bool sound = true)
    {
        var path = In((sound ? "whole." : "silent.") + extension);
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=10:size=320x240:rate=30");
        if (sound)
        {
            args.Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=10").Raw("-c:a", "aac");
        }

        args.Raw("-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0", "-pix_fmt", "yuv420p");
        if (extension == "mp4")
        {
            args.Raw("-movflags", "+faststart");
        }

        var run = await Runner().RunAsync(args.Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>The same file cut off between two packets: it states 10 s and holds about 4.</summary>
    private async Task<string> CutOffAsync(string extension = "mp4", bool sound = true) =>
        await CutOffFiles.BetweenPacketsAsync(await WholeAsync(extension, sound), _dir);

    private static async Task<double> LengthAsync(string path) =>
        ((ProbeResult.ProbeSucceeded)await Probe().ProbeAsync(path)).Info.Duration.TotalSeconds;

    /// <summary>The note's opening, and the figures a cut of <see cref="CutOffAsync"/> is held against.</summary>
    private async Task<(string Said, double Held)> SaidAsync(string cut)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-show_entries", "packet=pts_time,duration_time", "-of", "json").Input(cut));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        static double Of(System.Text.Json.JsonElement packet, string name) =>
            packet.TryGetProperty(name, out var value) ? double.Parse(value.GetString()!, CultureInfo.InvariantCulture) : 0;
        var held = document.RootElement.GetProperty("packets").EnumerateArray().Max(p => Of(p, "pts_time") + Of(p, "duration_time"));
        held.Should().BeInRange(3, 5, "the file has to be cut off well inside the ranges asked");
        var stated = await LengthAsync(cut);
        var said = string.Create(
            CultureInfo.InvariantCulture,
            $"The video holds footage only up to {held:0.0} s of the {stated:0.0} s it states, so it may be cut off or damaged: ");
        return (said, held);
    }

    private static string Short(double seconds) => string.Create(CultureInfo.InvariantCulture, $"{seconds:0.0} s shorter than asked.");

    // serves-spec: SPEC-001#I90 - T-425, the repro written first: every part was Done, the last one seconds short, with no word.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task A_split_of_a_cut_off_file_names_the_part_that_came_out_short(string extension)
    {
        RequireBinaries();
        var cut = await CutOffAsync(extension);

        var result = await Splitter().SplitAsync(new SplitRequest(cut, new[] { Seconds(2) }, In("parts")));

        (await LengthAsync(result.Segments[1].Path)).Should().BeLessThan(3, "8 s were asked of the second part");
        var (said, held) = await SaidAsync(cut);
        result.Warnings.Should().Equal(said + "part 2 is about " + Short(await LengthAsync(cut) - held));
    }

    // serves-spec: SPEC-001#I90 - one warning names every part that is short, and a part wholly past the end is one of them.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_split_of_chosen_parts_names_each_one_that_is_short()
    {
        RequireBinaries();
        var cut = await CutOffAsync("mkv");

        var result = await Splitter().SplitAsync(new SplitRequest(
            cut, new[] { Seconds(2), Seconds(3) }, In("parts"), SelectedSegmentIndices: new[] { 2, 3 }));

        var (said, held) = await SaidAsync(cut);
        var warning = result.Warnings.Should().ContainSingle().Subject;
        if (held > 3.25)
        {
            warning.Should().Be(said + "part 3 is about " + Short(await LengthAsync(cut) - held));
        }
        else
        {
            warning.Should().Be(said + "parts 2 and 3 are shorter than asked.");
        }
    }

    // serves-spec: SPEC-001#I90 - a lossless Bulk Cut row of such a file was Done, short, with no word.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(CutPrecision.Lossless)]
    [InlineData(CutPrecision.Exact)]
    public async Task A_bulk_row_of_a_cut_off_file_is_done_and_says_it_came_out_short(CutPrecision precision)
    {
        RequireBinaries();
        // Exact on a file with sound is I89's where ffmpeg meets a sound packet that is gone: a silent one prints nothing.
        var cut = await CutOffAsync(sound: precision != CutPrecision.Exact);
        var start = precision == CutPrecision.Exact ? 1.5 : 2;

        var batch = await Bulk().RunAsync(
            new[] { new BulkTrimItem(cut, Seconds(start), Seconds(9), In("kept.mp4")) }, new BulkTrimOptions(Precision: precision));

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        (await LengthAsync(row.OutputPath!)).Should().BeLessThan(9 - start - 3, "the file holds no more");
        var (said, held) = await SaidAsync(cut);
        row.Warnings.Should().Equal(said + "the kept part is about " + Short(9 - held));
    }

    // serves-spec: SPEC-001#I90 - a lossless row's end snaps to a keyframe, and the file has none where it stops: a row whose
    // range is there says nothing, and one that is short says what of its own range was not written. The silent file holds 4 s
    // and its last keyframe is at 3: an outro that snaps onto the intro's keyframe was dropped, and the row was held against
    // the end of the file.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(3.2, 3.8, null)]
    [InlineData(6.0, 9.0, 3.0)] // none of it is there
    [InlineData(2.0, 9.0, 6.0)] // the end snaps back to 3, a second before the footage stops
    public async Task A_lossless_row_is_held_against_its_own_range(double start, double end, double? missing)
    {
        RequireBinaries();
        var cut = await CutOffAsync(sound: false);

        var batch = await Bulk().RunAsync(
            new[] { new BulkTrimItem(cut, Seconds(start), Seconds(end), In("kept.mp4")) }, new BulkTrimOptions());

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        var (said, _) = await SaidAsync(cut);
        var about = row.Warnings.Where(w => w.Contains("holds footage")); // beside it, the planner says an outro it dropped
        if (missing is { } amount)
        {
            about.Should().Equal(said + "the kept part is about " + Short(amount));
        }
        else
        {
            about.Should().BeEmpty();
        }
    }

    // serves-spec: SPEC-001#I90 - a .wmv states its start offset on top of its end, so a whole one that starts late states more
    // than its packets reach: it is not asked on a cut.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_cut_of_a_whole_wmv_that_starts_late_says_nothing()
    {
        RequireBinaries();
        var path = In("late.wmv");
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-itsoffset", "0.6", "-f", "lavfi", "-i", "testsrc2=duration=10:size=320x240:rate=30")
            .Raw("-itsoffset", "0.6", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=10")
            .Raw("-c:v", "wmv2", "-g", "30", "-c:a", "wmav2").Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);

        var split = await Splitter().SplitAsync(new SplitRequest(path, new[] { Seconds(5) }, In("parts")));

        split.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I90 - the Exact cut's own two shapes: with a re-encoded head, and an end trim. Neither run prints a
    // line of the file on these, so I89 does not see them.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(1.5, 9.0, false)]
    [InlineData(2.0, 8.5, false)]
    [InlineData(2.0, 8.5, true)]
    public async Task An_exact_cut_of_a_cut_off_file_says_it_came_out_short(double start, double end, bool sound)
    {
        RequireBinaries();
        var cut = await CutOffAsync(sound: sound);
        var output = In("exact.mp4");

        var result = await Exact().CutAsync(cut, Seconds(start), Seconds(end), output);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        (await LengthAsync(output)).Should().BeLessThan(end - start - 3);
        var (said, held) = await SaidAsync(cut);
        result.Warning.Should().Be(said + "the kept part is about " + Short(end - held));
    }

    // serves-spec: SPEC-001#I90 - a range the file holds whole takes nothing from what was asked: nothing is said.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_cut_that_ends_before_the_file_does_says_nothing()
    {
        RequireBinaries();
        var cut = await CutOffAsync();

        var split = await Splitter().SplitAsync(new SplitRequest(
            cut, new[] { Seconds(1), Seconds(3) }, In("parts"), SelectedSegmentIndices: new[] { 1, 2 }));
        var exact = await Exact().CutAsync(cut, Seconds(1.5), Seconds(3), In("exact.mp4"));

        split.Warnings.Should().BeEmpty();
        exact.FellBack.Should().BeFalse(exact.FallbackReason);
        exact.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-001#I90 - a whole file is never called short.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mp4")]
    [InlineData("mkv")]
    public async Task A_cut_of_a_whole_file_says_nothing(string extension)
    {
        RequireBinaries();
        var whole = await WholeAsync(extension);

        var split = await Splitter().SplitAsync(new SplitRequest(whole, new[] { Seconds(2) }, In("parts")));
        var exact = await Exact().CutAsync(whole, Seconds(1.5), null, In("exact." + extension));

        split.Warnings.Should().BeEmpty();
        exact.FellBack.Should().BeFalse(exact.FallbackReason);
        exact.Warning.Should().BeNull();
    }
}
