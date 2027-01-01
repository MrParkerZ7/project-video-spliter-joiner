using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-445: a join of MPEG program streams (<c>.mpg</c>, <c>.vob</c>) wrote pictures at wrong times and reported done. Two
/// causes: a clock that starts again partway through a file (two streams end to end, as a disc can hold at a title or cell
/// boundary), and pictures for which ffmpeg cannot work out a time at all (H.264 with B-pictures in an <c>.mpg</c>).
/// </summary>
public sealed class JoinProgramClockIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinProgramClockIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t445-" + Guid.NewGuid().ToString("N"));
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

    private string In(string name) => Path.Combine(_dir, name);

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await new FfmpegRunner(Locator()).RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>3 s of picture and sound (75 pictures), or <paramref name="seconds"/>, as an MPEG program stream.</summary>
    private async Task<string> StreamAsync(
        string name, string codec = "mpeg2video", int bPictures = 2, string format = "dvd", string seconds = "3",
        string? bitRate = null)
    {
        var path = In(name);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=" + seconds + ":size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=" + seconds)
            .Raw("-c:v", codec, "-bf", bPictures.ToString(), "-g", "15")
            .Raw(bitRate is null ? Array.Empty<string>() : new[] { "-b:v", bitRate })
            .Raw("-c:a", "ac3", "-f", format).Output(path));
        return path;
    }

    /// <summary>The files put end to end, byte for byte: each part keeps its own clock.</summary>
    private string EndToEnd(string name, params string[] parts)
    {
        var path = In(name);
        using var joined = File.Create(path);
        foreach (var part in parts)
        {
            var bytes = File.ReadAllBytes(part);
            joined.Write(bytes);
        }

        return path;
    }

    /// <summary>A disc's file whose clock starts again halfway: 6 s of picture, 150 pictures.</summary>
    private async Task<string> RestartedAsync(string format = "dvd")
    {
        var stream = await StreamAsync(format == "dvd" ? "half.vob" : "half.mpg", format: format);
        return EndToEnd(format == "dvd" ? "restart.vob" : "restart.mpg", stream, stream);
    }

    /// <summary>
    /// The same, where the clock starts again more than a minute below where the file began: ffmpeg reads that as the
    /// 33-bit clock wrapped round, a step of about 26 hours forward.
    /// </summary>
    private async Task<string> WrappedAsync()
    {
        var early = await StreamAsync("early.vob");
        var late = In("late.vob");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(early)
            .Raw("-map", "0:v", "-map", "0:a", "-c", "copy", "-muxpreload", "1000", "-f", "dvd").Output(late));
        return EndToEnd("wrapped.vob", late, early);
    }

    /// <summary>The file without its first bytes, so that it does not start with a pack header, as a cut-out piece of one.</summary>
    private string Headless(string path)
    {
        var headless = In("headless" + Path.GetExtension(path));
        File.WriteAllBytes(headless, File.ReadAllBytes(path)[1000..]);
        return headless;
    }

    private async Task<JoinResult> JoinAsync(string[] clips, string output) =>
        await new JoinEngine(
            new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())), new ErrorLogWriter(In("logs")))
            .JoinAsync(new JoinRequest(clips, In(output)));

    /// <summary>The times a player shows the pictures at, in the order it shows them; a picture with none is left out.</summary>
    private static async Task<IReadOnlyList<double>> ShownAsync(string path)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error", "-select_streams", "v:0")
            .Raw("-show_entries", "frame=best_effort_timestamp_time", "-print_format", "json").Input(path);
        using var json = System.Text.Json.JsonDocument.Parse(await new FfprobeRunner(Locator()).RunJsonAsync(args));
        return json.RootElement.GetProperty("frames").EnumerateArray()
            .Select(f => double.Parse(
                f.GetProperty("best_effort_timestamp_time").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
    }

    private static async Task<int> PicturesAsync(string path) =>
        (await SmartCutJointTiming.PacketsAsync(path, "v:0")).Count;

    // serves-spec: SPEC-003#I56 - the repro, written first: the later stretch was written over the earlier one, about 3 s of
    // the pictures frozen, and the join reported done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("dvd", ".mp4")]
    [InlineData("dvd", ".mkv")]
    [InlineData("dvd", ".vob")]
    [InlineData("dvd", ".ts")]
    [InlineData("mpeg", ".mp4")]
    [InlineData("mpeg", ".mpg")]
    public async Task A_clip_whose_clock_starts_again_partway_is_refused(string format, string output)
    {
        RequireBinaries();
        var restarted = await RestartedAsync(format);

        var result = await JoinAsync(new[] { restarted }, "joined" + output);

        result.Success.Should().BeFalse("the file would hold pictures at wrong times");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        mismatch.Field.Should().Be("clock_restart", mismatch.Detail);
        File.Exists(In("joined" + output)).Should().BeFalse();
    }

    // serves-spec: SPEC-003#I56 - the clip is named by its number where it is not the first, and a clock that starts again far
    // below the file's start is the same fault.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_later_clip_whose_clock_starts_again_far_below_is_refused_and_named()
    {
        RequireBinaries();
        var whole = await StreamAsync("whole.vob");
        var wrapped = await WrappedAsync();

        var result = await JoinAsync(new[] { whole, wrapped }, "joined.mp4");

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        mismatch.Field.Should().Be("clock_restart", mismatch.Detail);
        mismatch.Detail.Should().StartWith("Clip 2 ('wrapped.vob')");
    }

    // serves-spec: SPEC-003#I56 - review: a file cut out of a stream does not start with a pack header, and was joined as before.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mpeg2video", "clock_restart")]
    [InlineData("libx264", "untimed_pictures")]
    public async Task A_stream_that_starts_inside_a_pack_is_asked_too(string codec, string field)
    {
        RequireBinaries();
        var stream = await StreamAsync("whole.mpg", codec, format: "mpeg", seconds: "8");
        var clip = Headless(field == "clock_restart" ? EndToEnd("twice.mpg", stream, stream) : stream);

        var result = await JoinAsync(new[] { clip }, "joined.mp4");

        result.Success.Should().BeFalse();
        result.Refusal!.Mismatches.Select(m => m.Field).Should().Contain(field);
    }

    // serves-spec: SPEC-003#I54 - review: and an MPEG-2 one gets its missing times worked out like any program stream.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_stream_that_starts_inside_a_pack_has_its_times_worked_out()
    {
        RequireBinaries();
        var clip = Headless(await StreamAsync("whole.vob", seconds: "8"));

        var result = await JoinAsync(new[] { clip, clip }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step > 0.005);
    }

    // serves-spec: SPEC-003#I56 - review: a first stretch shorter than half a second is a restart too.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_clock_that_starts_again_early_is_refused()
    {
        RequireBinaries();
        var clip = EndToEnd("early.vob", await StreamAsync("first.vob", seconds: "0.4"), await StreamAsync("rest.vob"));

        var result = await JoinAsync(new[] { clip }, "joined.mp4");

        result.Success.Should().BeFalse();
        result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("clock_restart");
    }

    // serves-spec: SPEC-003#I56 - review: most H.264 pictures of a program stream state no time, so a short file has one keyframe
    // with one, and the Split tab nowhere to cut: the refusal does not send anyone there.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_restarted_clip_with_nowhere_to_cut_is_not_sent_to_the_split_tab()
    {
        RequireBinaries();
        var stream = await StreamAsync("half.mpg", "libx264", format: "mpeg");
        var clip = EndToEnd("restart.mpg", stream, stream);

        var result = await JoinAsync(new[] { clip }, "joined.ts");

        result.Refusal!.Mismatches.Should().ContainSingle().Which.Detail.Should()
            .EndWith("It cannot be joined: the Split tab finds no place to cut it.");
    }

    // serves-spec: SPEC-003#I56 - review: and where it has a place to cut, an H.264 file's two parts join.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_long_restarted_h264_clip_split_in_two_joins()
    {
        RequireBinaries();
        // At a high rate more keyframes start a pack of their own, and so state a time.
        var stream = await StreamAsync("half.mpg", "libx264", format: "mpeg", seconds: "8", bitRate: "3M");
        var restarted = EndToEnd("restart.mpg", stream, stream);
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        await probe.ProbeAsync(restarted);
        var keyframes = await probe.GetKeyframesAsync(restarted);
        keyframes.Count.Should().BeGreaterThan(1, "precondition: there is a place to cut");
        var split = await new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(In("logs")))
            .SplitAsync(new SplitRequest(restarted, new[] { keyframes[1] }, In("parts")));

        var result = await JoinAsync(split.Segments.Select(s => s.Path).ToArray(), "joined.ts");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await PicturesAsync(result.OutputPath!)).Should().Be(400);
    }

    // serves-spec: SPEC-003#I56 - the way the refusal names: a split writes the file's times as one running clock, and its two
    // parts join with every picture in its place.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restarted_clip_split_in_two_joins_with_every_picture(bool farBelow)
    {
        RequireBinaries();
        var restarted = farBelow ? await WrappedAsync() : await RestartedAsync();
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        var info = ((ProbeResult.ProbeSucceeded)await probe.ProbeAsync(restarted)).Info;
        var keyframes = await probe.GetKeyframesAsync(restarted);
        var split = await new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(In("logs")))
            .SplitAsync(new SplitRequest(restarted, new[] { keyframes[2] }, In("parts")));
        var parts = split.Segments.Select(s => s.Path).ToArray();
        parts.Should().HaveCount(2, info.Duration.ToString());

        var result = await JoinAsync(parts, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        shown.Should().HaveCount(150).And.BeInAscendingOrder();
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step > 0.005 && step < 0.1);
    }

    // serves-spec: SPEC-003#I57 - the names the refusal gives, and the others that hold such pictures as the clip does.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("libx264", ".ts")]
    [InlineData("libx264", ".m2ts")]
    [InlineData("libx264", ".mpg")]
    [InlineData("libx264", ".vob")]
    [InlineData("libx264", ".avi")]
    [InlineData("libx265", ".ts")]
    [InlineData("libx265", ".mpg")]
    public async Task Pictures_with_no_time_join_into_a_file_that_holds_them(string codec, string output)
    {
        RequireBinaries();
        var clip = await StreamAsync("clip.mpg", codec, format: "mpeg");

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await PicturesAsync(result.OutputPath!)).Should().Be(150);
    }

    // serves-spec: SPEC-003#I57 - with no B-pictures nothing is reordered: a picture with no time still gets the right one.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task A_clip_without_reordered_pictures_joins_as_before(string output)
    {
        RequireBinaries();
        var clip = await StreamAsync("clip.mpg", "libx264", bPictures: 0, format: "mpeg");

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        shown.Should().HaveCount(150).And.BeInAscendingOrder();
    }

    // serves-spec: SPEC-003#I56 - the sentences, which name the clip, where its clock breaks and the way that works.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task The_refusals_say_where_and_what_to_do()
    {
        RequireBinaries();
        var restarted = await RestartedAsync();
        var untimed = await StreamAsync("clip.mpg", "libx264", format: "mpeg");

        var first = await JoinAsync(new[] { restarted }, "a.mp4");
        var second = await JoinAsync(new[] { untimed }, "b.MP4");

        first.Refusal!.Mismatches.Single().Detail.Should().Be(
            "Clip 1 ('restart.vob') holds a clock that starts again about 0:03 in, as a disc can at a title or cell boundary: "
            + "joined as it is, the pictures after that point would be written at wrong times. To join: split that file in two "
            + "on the Split tab, and join the two parts in its place.");
        second.Refusal!.Mismatches.Single().Detail.Should().Be(
            "Clip 1 holds H.264 pictures with no time in an MPEG program stream, and a file ending in .mp4 cannot hold them at "
            + "their right times. To join: give the output a name ending in .ts or .mpg.");
    }

    // serves-spec: SPEC-003#I57 - the repro, written first: ffmpeg works out no time for H.264 pictures in a program stream, so
    // an .mp4 showed pictures at another picture's time and reported done, and an .mkv stopped with ffmpeg's error.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("libx264", ".mp4")]
    [InlineData("libx264", ".mov")]
    [InlineData("libx264", ".m4v")]
    [InlineData("libx264", ".mkv")]
    [InlineData("libx265", ".mp4")]
    [InlineData("libx265", ".avi")]
    public async Task Pictures_ffmpeg_can_give_no_time_are_refused_where_the_output_needs_one(string codec, string output)
    {
        RequireBinaries();
        var clip = await StreamAsync("clip.mpg", codec, format: "mpeg");

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        result.Success.Should().BeFalse("the output would show pictures at wrong times, or ffmpeg stop");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        mismatch.Field.Should().Be("untimed_pictures", mismatch.Detail);
        mismatch.Detail.Should().StartWith("Clips 1 and 2");
        File.Exists(In("joined" + output)).Should().BeFalse();
    }
}
