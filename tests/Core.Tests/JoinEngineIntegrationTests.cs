using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// End-to-end join tests against the real ffmpeg over synthetic clips. Compatible sets join to
/// one playable mp4 (re-probed via T-003, duration ≈ sum, order preserved); an incompatible set
/// is refused with a named reason and NO output file on disk. Guarded to skip when the binaries
/// are absent.
/// </summary>
[Collection(JoinFixturesCollection.Name)]
public class JoinEngineIntegrationTests
{
    private readonly JoinFixtures _fixtures;
    private readonly ITestOutputHelper _output;

    public JoinEngineIntegrationTests(JoinFixtures fixtures, ITestOutputHelper output)
    {
        _fixtures = fixtures;
        _output = output;
    }

    private static MediaProbe MakeProbe() =>
        new(new FfprobeRunner(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe)));

    private static JoinEngine MakeEngine()
    {
        var locator = new FfmpegBinaryLocator(
            ffmpegOverride: FfmpegTestBinaries.Ffmpeg,
            ffprobeOverride: FfmpegTestBinaries.Ffprobe);
        var runner = new FfmpegRunner(locator);
        var probe = new MediaProbe(new FfprobeRunner(locator));
        return new JoinEngine(runner, probe);
    }

    private bool ShouldSkip()
    {
        if (FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg"))
        {
            return true;
        }

        return FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static string NewOutPath(string ext = ".mp4")
    {
        var d = Path.Combine(Path.GetTempPath(), "vsj-join-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return Path.Combine(d, "joined" + ext);
    }

    [SkippableFact]
    public async Task Join_ThreeCompatibleClips_ProducesOnePlayableFile_DurationSumsPreserved()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var engine = MakeEngine();
            var probe = MakeProbe();

            var req = new JoinRequest(
                new[] { _fixtures.ClipAPath, _fixtures.ClipBPath, _fixtures.ClipCPath }, // 3s + 2s + 2s = 7s
                outPath);

            var result = await engine.JoinAsync(req);

            result.Success.Should().BeTrue($"join should succeed for compatible clips; refusal={Describe(result.Refusal)}");
            result.OutputPath.Should().NotBeNull();
            File.Exists(result.OutputPath!).Should().BeTrue();

            var probed = await probe.ProbeAsync(result.OutputPath!);
            probed.IsSuccess.Should().BeTrue("joined output must probe cleanly");
            var info = ((ProbeResult.ProbeSucceeded)probed).Info;
            info.HasVideo.Should().BeTrue();
            info.Duration.Should().BeCloseTo(TimeSpan.FromSeconds(7), TimeSpan.FromMilliseconds(400));

            _output.WriteLine($"joined duration = {info.Duration.TotalSeconds:F3}s (expected ≈ 7s)");
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    private static async Task FfmpegAsync(FfmpegArgs args)
    {
        var run = await new FfmpegRunner(new FfmpegBinaryLocator(ffmpegOverride: FfmpegTestBinaries.Ffmpeg)).RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>Clip A with sound, or <paramref name="source"/>, with a cover of <paramref name="size"/> stored ahead of its video.</summary>
    private async Task<string> CoverFirstAsync(string dir, string name, string size, string picture = "jpg", string? source = null)
    {
        var cover = Path.Combine(dir, name + "." + picture);
        var covered = Path.Combine(dir, name + "-after.mp4");
        await FfmpegAsync(
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=" + size, "-frames:v", "1").Output(cover));
        await FfmpegAsync(
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(source ?? _fixtures.ClipAWithAudioPath).Input(cover)
                .Raw("-map", "0", "-map", "1", "-c", "copy", "-disposition:v:1", "attached_pic").Output(covered));

        var path = Path.Combine(dir, name + ".mp4");
        await File.WriteAllBytesAsync(path, Mp4Boxes.UdtaBeforeTheTracks(await File.ReadAllBytesAsync(covered)));
        return path;
    }

    private static async Task<int> PacketCountAsync(string path, string stream)
    {
        var json = await new FfprobeRunner(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe)).RunJsonAsync(
            FfmpegArgs.ForFfprobe().Raw("-v", "error", "-select_streams", stream, "-show_entries", "packet=pts", "-print_format", "json").Input(path));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("packets").GetArrayLength();
    }

    // serves-spec: SPEC-003 - T-343 review repro: with the picture listed first, a cover-first clip and a plain one passed the check, and
    // the concat, which matches streams by place, wrote a broken file (the second clip's sound gone) and reported it done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Join_ACoverFirstClip_WithAPlainOne_Refuses_NoFileWritten(bool coverFirstLeads)
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var covered = await CoverFirstAsync(Path.GetDirectoryName(outPath)!, "covered", "160x120");
            var clips = coverFirstLeads ? new[] { covered, _fixtures.ClipAWithAudioPath } : new[] { _fixtures.ClipAWithAudioPath, covered };

            var result = await MakeEngine().JoinAsync(new JoinRequest(clips, outPath));

            result.Success.Should().BeFalse();
            result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("track_positions");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343: two clips with their covers stored alike join, whatever their cover art is.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_TwoCoverFirstClips_KeepsEveryPictureAndSoundPacket()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var first = await CoverFirstAsync(dir, "one", "160x120");
            var second = await CoverFirstAsync(dir, "two", "64x64");

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { first, second }, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");
            var info = ((ProbeResult.ProbeSucceeded)await MakeProbe().ProbeAsync(result.OutputPath!)).Info;
            var places = new[] { info.VideoStreams.MaxBy(v => v.Width)!.Index, info.AudioStreams.Single().Index };
            (await PacketCountAsync(result.OutputPath!, places[0].ToString())).Should().Be(2 * await PacketCountAsync(_fixtures.ClipAWithAudioPath, "V:0"));
            (await PacketCountAsync(result.OutputPath!, places[1].ToString())).Should().Be(2 * await PacketCountAsync(_fixtures.ClipAWithAudioPath, "a:0"));
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343: a subtitle stored where the other clip stores its cover would be written into the cover's track,
    // and the cover into the subtitle's.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Join_ASubtitleWhereTheOtherClipHasItsCover_Refuses_NoFileWritten(bool coverLeads)
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var covered = await CoverFirstAsync(dir, "covered", "160x120");
            var cues = Path.Combine(dir, "cues.srt");
            await File.WriteAllTextAsync(cues, "1\n00:00:00,200 --> 00:00:01,500\nwords\n\n");
            var subtitled = Path.Combine(dir, "subtitle-first.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath).Input(cues)
                .Raw("-map", "1", "-map", "0", "-c", "copy", "-c:s", "mov_text").Output(subtitled));
            var clips = coverLeads ? new[] { covered, subtitled } : new[] { subtitled, covered };

            var result = await MakeEngine().JoinAsync(new JoinRequest(clips, outPath));

            result.Success.Should().BeFalse();
            result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("track_positions");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343: the cover's track takes the first clip's codec, so a PNG written into a JPEG track is a broken one.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_CoversOfTwoCodecsAtOnePlace_Refuses_NoFileWritten()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var jpeg = await CoverFirstAsync(dir, "one", "160x120");
            var png = await CoverFirstAsync(dir, "two", "160x120", "png");

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { jpeg, png }, outPath));

            result.Success.Should().BeFalse();
            result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("cover_codec");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343: a later clip with fewer tracks than the first, whose cover is last, still joins.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_TwoSoundsAndACover_WithAPlainClip_KeepsEveryPictureAndSoundPacket()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var cover = Path.Combine(dir, "cover.jpg");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120", "-frames:v", "1").Output(cover));
            var covered = Path.Combine(dir, "two-sounds.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath).Input(cover)
                .Raw("-map", "0:v", "-map", "0:a", "-map", "0:a", "-map", "1", "-c", "copy", "-disposition:v:1", "attached_pic").Output(covered));

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { covered, _fixtures.ClipAWithAudioPath }, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");
            var pictures = await PacketCountAsync(_fixtures.ClipAWithAudioPath, "V:0");
            var sounds = await PacketCountAsync(_fixtures.ClipAWithAudioPath, "a:0");
            (await PacketCountAsync(result.OutputPath!, "V:0")).Should().Be(2 * pictures);
            (await PacketCountAsync(result.OutputPath!, "a:0")).Should().Be(2 * sounds);
            (await PacketCountAsync(result.OutputPath!, "a:1")).Should().Be(sounds, "the second clip has one sound");
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343 review: chapters on one of two covered clips put a data track where the other has its cover. Such a
    // pair joins cleanly, so it is not refused.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_ACoveredClip_WithACoveredOneThatHasChapters_KeepsEveryPictureAndSoundPacket()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var cover = Path.Combine(dir, "cover.jpg");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120", "-frames:v", "1").Output(cover));
            var chapters = Path.Combine(dir, "chapters.txt");
            await File.WriteAllTextAsync(chapters, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1000\ntitle=one\n");
            var covered = Path.Combine(dir, "covered.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath).Input(cover)
                .Raw("-map", "0", "-map", "1", "-c", "copy", "-disposition:v:1", "attached_pic").Output(covered));
            var chaptered = Path.Combine(dir, "chaptered.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath).Input(cover)
                .Input(chapters).Raw("-map", "0", "-map", "1", "-map_chapters", "2", "-c", "copy", "-disposition:v:1", "attached_pic")
                .Output(chaptered));
            var listed = ((ProbeResult.ProbeSucceeded)await MakeProbe().ProbeAsync(chaptered)).Info;
            listed.ExtraStreams.Should().Be(2, "precondition: a chapter track besides the cover");

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { covered, chaptered }, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");
            (await PacketCountAsync(result.OutputPath!, "V:0")).Should().Be(2 * await PacketCountAsync(_fixtures.ClipAWithAudioPath, "V:0"));
            (await PacketCountAsync(result.OutputPath!, "a:0")).Should().Be(2 * await PacketCountAsync(_fixtures.ClipAWithAudioPath, "a:0"));
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343 review: a join writes a cover as an ordinary video (T-389), and its output still joins with a
    // covered clip; chapters on the other clip do not stop a clip with a second sound.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_AnEarlierJoinsOutput_AndAChapteredClip_AreNotRefused()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var covered = await CoverAsync(dir, "covered");
            var joined = Path.Combine(dir, "joined-before.mp4");
            (await MakeEngine().JoinAsync(new JoinRequest(new[] { covered, covered }, joined))).Success.Should().BeTrue();
            var chapters = Path.Combine(dir, "chapters.txt");
            await File.WriteAllTextAsync(chapters, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1000\ntitle=one\n");
            var chaptered = Path.Combine(dir, "chaptered.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath).Input(chapters)
                .Raw("-map", "0", "-map_chapters", "1", "-c", "copy").Output(chaptered));
            var twoSounds = Path.Combine(dir, "two-sounds.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(covered)
                .Raw("-map", "0:v:0", "-map", "0:a", "-map", "0:a", "-map", "0:v:1", "-c", "copy", "-disposition:v:1", "attached_pic")
                .Output(twoSounds));

            var again = await MakeEngine().JoinAsync(new JoinRequest(new[] { joined, covered }, outPath));
            var chapteredResult = await MakeEngine().JoinAsync(new JoinRequest(new[] { twoSounds, chaptered }, outPath, Overwrite: true));

            again.Success.Should().BeTrue($"refusal={Describe(again.Refusal)}");
            chapteredResult.Success.Should().BeTrue($"refusal={Describe(chapteredResult.Refusal)}");
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343 review: a join writes a cover stored first as an ordinary video, still first (T-389). That video is
    // not taken for the picture beside a real cover.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Join_AnEarlierJoinOfCoverFirstClips_WithACoverFirstClip_Joins(bool earlierLeads)
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var covered = await CoverFirstAsync(dir, "covered", "160x120");
            var joined = Path.Combine(dir, "joined-before.mp4");
            (await MakeEngine().JoinAsync(new JoinRequest(new[] { covered, covered }, joined))).Success.Should().BeTrue();
            var clips = earlierLeads ? new[] { joined, covered } : new[] { covered, joined };

            var result = await MakeEngine().JoinAsync(new JoinRequest(clips, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-343 review: ffmpeg cannot write a cover into the track of an attached font, so it is refused by name.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_ACoverWhereTheFirstClipHasAFont_Refuses_NoFileWritten()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath(".mkv");
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var font = Path.Combine(dir, "font.ttf");
            await File.WriteAllBytesAsync(font, new byte[2000]);
            var fonted = Path.Combine(dir, "fonted.mkv");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath)
                .Raw("-c", "copy", "-attach", font, "-metadata:s:t:0", "mimetype=application/x-truetype-font").Output(fonted));
            var cover = Path.Combine(dir, "cover.jpg");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120", "-frames:v", "1").Output(cover));
            var covered = Path.Combine(dir, "covered.mkv");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath)
                .Raw("-c", "copy", "-attach", cover, "-metadata:s:t:0", "mimetype=image/jpeg").Output(covered));
            var listed = ((ProbeResult.ProbeSucceeded)await MakeProbe().ProbeAsync(covered)).Info;
            listed.VideoStreams.Should().Contain(v => v.IsCoverPicture, "precondition: the MKV holds a cover");

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { fonted, covered }, outPath));

            result.Success.Should().BeFalse();
            result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("track_positions");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-388 repro: a clip that stores its sound ahead of its video passed the check, and the concat, which
    // matches tracks by place, wrote each into the other's track and reported the join done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Join_ASoundFirstClip_WithAVideoFirstOne_Refuses_NoFileWritten(bool soundFirstLeads)
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var soundFirst = Path.Combine(Path.GetDirectoryName(outPath)!, "sound-first.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath)
                .Raw("-map", "0:a", "-map", "0:v", "-c", "copy").Output(soundFirst));
            var clips = soundFirstLeads
                ? new[] { soundFirst, _fixtures.ClipBWithAudioPath }
                : new[] { _fixtures.ClipBWithAudioPath, soundFirst };

            var check = await MakeEngine().CheckCompatibilityAsync(clips);
            var result = await MakeEngine().JoinAsync(new JoinRequest(clips, outPath));

            check.Mismatches.Should().ContainSingle(Describe(check)).Which.Field.Should().Be("track_positions");
            result.Success.Should().BeFalse("each clip's sound would be written into the other's video track");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-388: a later clip with tracks to spare (a second sound, a subtitle) still joins, whichever clips have them.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Join_ALaterClipWithATrackToSpare_KeepsEveryPictureAndSoundPacket(bool subtitle)
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var spare = await SpareTrackAsync(Path.GetDirectoryName(outPath)!, "spare", subtitle);

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { _fixtures.ClipAWithAudioPath, spare }, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");
            if (subtitle)
            {
                // T-442: the subtitle has no place in the result, and is said.
                result.Warning.Should().Be("Only clip 1's tracks were kept: the extra tracks of later clips could not be joined.");
            }
            else
            {
                // T-406: the second sound has no place in the result, and is named.
                result.Warning.Should().Be("A further sound track of clip 2 was not copied: the result has no track for it.");
            }

            foreach (var selector in new[] { "V:0", "a:0" })
            {
                var each = await PacketCountAsync(_fixtures.ClipAWithAudioPath, selector) + await PacketCountAsync(spare, selector);
                (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(each, selector);
            }
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-388, from the reviews of T-343: two later clips with different tracks at one place beyond clip 1's.
    // ffmpeg can take the first of them into the output while it reads ahead (seen with short cover-first clips), and then wrote the
    // other's second sound into its subtitle track and reported the join done. Only clip 1's tracks are copied there.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_TwoLaterClipsWithDifferentSpareTracks_WritesNeitherIntoTheOthersTrack()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var first = await CoverFirstAsync(dir, "one", "160x120", source: _fixtures.ClipBWithAudioPath);
            var second = await CoverFirstAsync(dir, "two", "160x120", source: await SpareTrackAsync(dir, "with-subtitle", subtitle: true, seconds: 2));
            var third = await CoverFirstAsync(dir, "three", "160x120", source: await SpareTrackAsync(dir, "with-sound", subtitle: false, seconds: 2));

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { first, second, third }, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");
            // The join writes a cover as an ordinary video (T-389), so in the result the picture is the second video.
            foreach (var (selector, inResult) in new[] { ("V:0", "v:1"), ("a:0", "a:0") })
            {
                var each = await PacketCountAsync(first, selector) + await PacketCountAsync(second, selector) + await PacketCountAsync(third, selector);
                (await PacketCountAsync(result.OutputPath!, inResult)).Should().Be(each, selector);
            }

            (await PacketCountAsync(result.OutputPath!, "s")).Should().Be(0, "the third clip's sound has no place in a subtitle track");
            (await PacketCountAsync(result.OutputPath!, "a:1")).Should().Be(0);
            result.Warning.Should().Contain("Only clip 1's tracks were kept");
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-388, from the reviews of T-343: ffmpeg cannot write a subtitle into the track of an attached font; the
    // join failed with ffmpeg's own error. It is refused by name before ffmpeg.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_ASubtitleWhereTheFirstClipHasAFont_Refuses_NoFileWritten()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath(".mkv");
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var font = Path.Combine(dir, "font.ttf");
            await File.WriteAllBytesAsync(font, new byte[2000]);
            var fonted = Path.Combine(dir, "fonted.mkv");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath)
                .Raw("-c", "copy", "-attach", font, "-metadata:s:t:0", "mimetype=application/x-truetype-font").Output(fonted));
            var words = Path.Combine(dir, "words.srt");
            await File.WriteAllTextAsync(words, "1\n00:00:00,100 --> 00:00:01,500\nhello\n");
            var subtitled = Path.Combine(dir, "subtitled.mkv");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath).Input(words)
                .Raw("-map", "0", "-map", "1", "-c:v", "copy", "-c:a", "copy", "-c:s", "srt").Output(subtitled));

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { fonted, subtitled }, outPath));

            result.Success.Should().BeFalse();
            result.Refusal!.Mismatches.Should().ContainSingle(Describe(result.Refusal)).Which.Field.Should().Be("track_positions");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-388 review: a second sound of another sample rate, or AAC 5.1 beside a mono one, was written into
    // clip 1's second track, which then did not decode, and the join was reported done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("-ar:a:1", "22050")]
    [InlineData("-ac:a:1", "6")]
    public async Task Join_ASecondSoundOfAnotherFormat_Refuses_NoFileWritten(string option, string value)
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var twoSounds = await SpareTrackAsync(dir, "two-sounds", subtitle: false);
            var other = Path.Combine(dir, "other-format.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath)
                .Raw("-map", "0:v", "-map", "0:a", "-map", "0:a", "-c:v", "copy", "-c:a:0", "copy", "-c:a:1", "aac", option, value)
                .Output(other));

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { twoSounds, other }, outPath));

            result.Success.Should().BeFalse();
            result.Refusal!.Mismatches.Should().ContainSingle(Describe(result.Refusal)).Which.Field.Should().Be("audio_track");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    // serves-spec: SPEC-003 - T-388 review: a join writes a cover as an ordinary video, first where the source had it first (T-389).
    // Joining such files compared the covers and not the pictures behind them, so two codecs were written into one track.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_ACoverWrittenAsVideoAheadOfThePicture_ComparesThePicture()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var dir = Path.GetDirectoryName(outPath)!;
            var cover = Path.Combine(dir, "cover.jpg");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120", "-frames:v", "1").Output(cover));
            var h264 = Path.Combine(dir, "h264.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(cover).Input(_fixtures.ClipAWithAudioPath)
                .Raw("-map", "0", "-map", "1", "-c", "copy").Output(h264));
            var mpeg4 = Path.Combine(dir, "mpeg4.mp4");
            await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(cover).Input(_fixtures.ClipAWithAudioPath)
                .Raw("-map", "0", "-map", "1", "-c", "copy", "-c:v:1", "mpeg4").Output(mpeg4));
            var listed = ((ProbeResult.ProbeSucceeded)await MakeProbe().ProbeAsync(h264)).Info;
            listed.VideoStreams[0].CodecName.Should().Be("mjpeg", "precondition: the cover is a plain video, stored first");

            var result = await MakeEngine().JoinAsync(new JoinRequest(new[] { h264, mpeg4 }, outPath));

            result.Success.Should().BeFalse();
            result.Refusal!.Mismatches.Should().Contain(m => m.Field == "codec");
            File.Exists(outPath).Should().BeFalse();
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    /// <summary>Clip B with sound, or clip A, with one track more at the end: a subtitle, or a second sound.</summary>
    private async Task<string> SpareTrackAsync(string dir, string name, bool subtitle, int seconds = 3)
    {
        var source = seconds == 2 ? _fixtures.ClipBWithAudioPath : _fixtures.ClipAWithAudioPath;
        var path = Path.Combine(dir, name + ".mp4");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(source);
        if (subtitle)
        {
            var words = Path.Combine(dir, name + ".srt");
            await File.WriteAllTextAsync(words, "1\n00:00:00,100 --> 00:00:01,500\nhello\n");
            args.Input(words).Raw("-map", "0", "-map", "1", "-c:v", "copy", "-c:a", "copy", "-c:s", "mov_text");
        }
        else
        {
            args.Raw("-map", "0:v", "-map", "0:a", "-map", "0:a", "-c", "copy");
        }

        await FfmpegAsync(args.Output(path));
        return path;
    }

    /// <summary>Clip A with sound, with a cover stored after it.</summary>
    private async Task<string> CoverAsync(string dir, string name)
    {
        var cover = Path.Combine(dir, name + ".jpg");
        await FfmpegAsync(
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120", "-frames:v", "1").Output(cover));
        var covered = Path.Combine(dir, name + ".mp4");
        await FfmpegAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(_fixtures.ClipAWithAudioPath).Input(cover)
            .Raw("-map", "0", "-map", "1", "-c", "copy", "-disposition:v:1", "attached_pic").Output(covered));
        return covered;
    }

    [SkippableFact]
    public async Task CheckCompatibility_OnCompatibleSet_ReturnsCompatibleNoMismatches()
    {
        if (ShouldSkip())
        {
            return;
        }

        var engine = MakeEngine();
        var report = await engine.CheckCompatibilityAsync(
            new[] { _fixtures.ClipAPath, _fixtures.ClipBPath, _fixtures.ClipCPath });

        report.Compatible.Should().BeTrue($"mismatches: {Describe(report)}");
        report.Mismatches.Should().BeEmpty();
    }

    [SkippableFact]
    public async Task Join_WithIncompatibleResolution_Refuses_NamesClip_NoFileWritten()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var engine = MakeEngine();

            // clipDifferentRes (640x480) is clip 2 in the set; A is the 320x240 reference.
            var req = new JoinRequest(
                new[] { _fixtures.ClipAPath, _fixtures.ClipDifferentResPath, _fixtures.ClipCPath },
                outPath);

            var result = await engine.JoinAsync(req);

            result.Success.Should().BeFalse();
            result.OutputPath.Should().BeNull();
            result.Refusal.Should().NotBeNull();
            result.Refusal!.Mismatches.Should().Contain(m => m.Field == "resolution");
            result.Refusal!.Mismatches.Single(m => m.Field == "resolution").Detail
                .Should().Contain("clip 2").And.Contain("640x480");

            // CRITICAL: nothing may be written on an incompatible join.
            File.Exists(outPath).Should().BeFalse("a refused (incompatible) join must NOT write an output file");

            _output.WriteLine($"refusal: {Describe(result.Refusal)}");
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    [SkippableFact]
    public async Task Join_TwoCompatibleClipsWithAudio_OutputKeepsAudio()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var engine = MakeEngine();
            var probe = MakeProbe();

            var result = await engine.JoinAsync(new JoinRequest(
                new[] { _fixtures.ClipAWithAudioPath, _fixtures.ClipBWithAudioPath }, outPath));

            result.Success.Should().BeTrue($"refusal={Describe(result.Refusal)}");

            var probed = await probe.ProbeAsync(result.OutputPath!);
            var info = ((ProbeResult.ProbeSucceeded)probed).Info;
            info.HasVideo.Should().BeTrue();
            info.HasAudio.Should().BeTrue("joined output must keep the audio stream (-map 0)");
            info.Duration.Should().BeCloseTo(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(400));
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    [SkippableFact]
    public async Task Join_SingleInput_PassthroughCopy_ProducesPlayableFile()
    {
        if (ShouldSkip())
        {
            return;
        }

        var outPath = NewOutPath();
        try
        {
            var engine = MakeEngine();
            var probe = MakeProbe();

            var result = await engine.JoinAsync(new JoinRequest(new[] { _fixtures.ClipAPath }, outPath));

            result.Success.Should().BeTrue($"single-input passthrough should succeed; refusal={Describe(result.Refusal)}");
            File.Exists(result.OutputPath!).Should().BeTrue();

            var probed = await probe.ProbeAsync(result.OutputPath!);
            probed.IsSuccess.Should().BeTrue();
            var info = ((ProbeResult.ProbeSucceeded)probed).Info;
            info.HasVideo.Should().BeTrue();
            info.Duration.Should().BeCloseTo(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(400));
        }
        finally
        {
            TryDeleteParent(outPath);
        }
    }

    private static string Describe(CompatReport? report) =>
        report is null ? "<none>" : string.Join("; ", report.Mismatches.Select(m => $"[{m.Field}] {m.Detail}"));

    private static void TryDeleteParent(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (dir is not null && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // best-effort
        }
    }
}
