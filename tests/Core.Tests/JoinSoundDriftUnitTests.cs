using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-411 (SPEC-003 I46) - how far the sound is said to move, and which way out is offered, on a scripted probe.</summary>
public sealed class JoinSoundDriftUnitTests : IDisposable
{
    private readonly string _dir;

    public JoinSoundDriftUnitTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t411u-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private sealed class WritingRunner : IFfmpegRunner
    {
        public async Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            await File.WriteAllTextAsync(args.ToList()[^1], "written", ct);
            return new FfmpegResult(0, Array.Empty<string>());
        }
    }

    /// <summary>One clip of a script: what the probe says of it, and where each of its sound streams ends.</summary>
    private sealed record Clip(MediaInfo Info, params double[] SoundEnds)
    {
        /// <summary>Where each sound stream's first packet lies; null for each stream's own start time, and empty for none found.</summary>
        public double[]? SoundStarts { get; init; }

        public bool Unreadable { get; init; }

        public bool Pieced { get; init; }
    }

    private sealed class ScriptedProbe : IMediaProbe, ISoundSpanProbe, IEditPiecesProbe
    {
        private readonly IReadOnlyList<Clip> _clips;

        public ScriptedProbe(IReadOnlyList<Clip> clips) => _clips = clips;

        public List<int> Asked { get; } = new();

        private Clip Of(string path) => _clips[int.Parse(Path.GetFileNameWithoutExtension(path))];

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult<ProbeResult>(new ProbeResult.ProbeSucceeded(Of(path).Info));

        public Task<IReadOnlyDictionary<int, TimeSpan>?> GetSoundStartsAsync(
            string path, TimeSpan? from, CancellationToken ct = default)
        {
            var clip = Of(path);
            IReadOnlyDictionary<int, TimeSpan>? starts = clip.Unreadable
                ? null
                : clip.Info.AudioStreams
                    .Select((a, n) => (a.Index, Start: clip.SoundStarts is { } said
                        ? n < said.Length ? TimeSpan.FromSeconds(said[n]) : (TimeSpan?)null
                        : a.StartTime))
                    .Where(p => p.Start is not null)
                    .ToDictionary(p => p.Index, p => p.Start!.Value);
            return Task.FromResult(starts);
        }

        public Task<IReadOnlyDictionary<int, TimeSpan>?> GetSoundEndsAsync(
            string path, IReadOnlyCollection<int> streams, TimeSpan stated, TimeSpan? until, CancellationToken ct = default)
        {
            Asked.Add(int.Parse(Path.GetFileNameWithoutExtension(path)));
            var clip = Of(path);
            IReadOnlyDictionary<int, TimeSpan>? ends = clip.Unreadable ? null : clip.Info.AudioStreams
                .Select((a, n) => (a.Index, End: TimeSpan.FromSeconds(clip.SoundEnds[n])))
                .ToDictionary(p => p.Index, p => p.End);
            return Task.FromResult(ends);
        }

        public bool HasSeveralPieces(string path) => Of(path).Pieced;

        public Task<EditPieces?> GetEditPiecesAsync(string path, CancellationToken ct = default) => Task.FromResult<EditPieces?>(null);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    private static StreamInfo Sound(int index, string codec = "pcm_s16le", double start = 0) => new(
        index, codec, "audio", null, null, null, 48000, 1, "1/48000", StartTime: TimeSpan.FromSeconds(start));

    private static MediaInfo Info(double seconds, params StreamInfo[] sound) => new(
        TimeSpan.FromSeconds(seconds),
        "mov,mp4,m4a,3gp,3g2,mj2",
        new[] { new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/15360", 30, 30) },
        sound);

    /// <summary>A 10 s clip whose one sound track ends at <paramref name="soundEnds"/>.</summary>
    private static Clip Plain(double soundEnds, string codec = "pcm_s16le", double soundStarts = 0) =>
        new(Info(10, Sound(1, codec, soundStarts)), soundEnds);

    // serves-spec: SPEC-003#I46 - T-406: a sound is matched by its track's position, not by its place among the clip's sounds. A
    // clip with a data track where the others keep a sound of no known codec was said to run ahead.
    [Fact]
    public async Task Sounds_are_matched_by_their_track_positions()
    {
        var spatial = new Clip(Info(10, Sound(1), Sound(2, "unknown"), Sound(3)), 10, 10, 10);
        var data = new StreamInfo(2, "unknown", "data", null, null, null, null, null, null);
        var other = new Clip(
            Info(10, Sound(1), Sound(3)) with { ExtraStreams = 1, UnreadableExtras = new[] { data }, OtherTracks = new[] { data } },
            10, 10);

        var (warning, _) = await JoinAsync(".mov", spatial, other, spatial);

        warning.Should().NotContain("uncompressed");
    }

    private async Task<(string? Warning, List<int> Asked)> JoinAsync(string extension, params Clip[] clips)
    {
        var paths = Enumerable.Range(0, clips.Length).Select(i => Path.Combine(_dir, $"{i}.mov")).ToArray();
        foreach (var path in paths)
        {
            await File.WriteAllTextAsync(path, "clip");
        }

        var probe = new ScriptedProbe(clips);
        var engine = new JoinEngine(new WritingRunner(), probe, new Errors.ErrorLogWriter(Path.Combine(_dir, "logs")));
        var result = await engine.JoinAsync(new JoinRequest(paths, Path.Combine(_dir, $"joined.{extension}"), Overwrite: true));
        result.Success.Should().BeTrue(string.Join(" ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        return (result.Warning, probe.Asked);
    }

    private static string Text(string amount, string way, int clip, string out_ = " To keep it in step, give the output a name ending in .mkv.") =>
        $"The sound runs about {amount} s {way} the picture by clip {clip}: some clips' uncompressed (PCM) sound does not start "
        + "or end where their pictures do, and this kind of file cannot hold the difference." + out_;

    // serves-spec: SPEC-003#I46 - the differences add up, and the last clip's sound is not asked about.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("mp4")]
    [InlineData("m4v")]
    [InlineData("mov")]
    [InlineData("3gp")]
    [InlineData("3g2")]
    [InlineData("avi")]
    [InlineData("MOV")]
    public async Task Sound_that_ends_early_moves_the_rest_ahead(string extension)
    {
        var (warning, asked) = await JoinAsync(extension, Plain(9.8), Plain(9.8), Plain(9.8), Plain(9.8));

        warning.Should().Be(Text("0.6", "ahead of", 4));
        asked.Should().Equal(0, 1, 2);
    }

    // serves-spec: SPEC-003#I46 - these hold each packet's time.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("mkv")]
    [InlineData("mka")]
    [InlineData("nut")]
    [InlineData("wmv")]
    public async Task An_output_that_holds_times_is_not_asked_about(string extension)
    {
        var (warning, asked) = await JoinAsync(extension, Plain(8), Plain(8), Plain(8));

        warning.Should().BeNull();
        asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-003#I46 - compressed sound keeps its times in an MP4 or MOV.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Compressed_sound_is_not_asked_about()
    {
        var (warning, asked) = await JoinAsync("mp4", Plain(8, "aac"), Plain(8, "aac"), Plain(8, "aac"));

        warning.Should().BeNull();
        asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-003#I46 - a single clip has nothing after it.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_single_clip_is_not_asked_about()
    {
        var (warning, asked) = await JoinAsync("mov", Plain(8));

        warning.Should().BeNull();
        asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-003#I46 - sound past the place of the next clip moves the rest back.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Sound_that_runs_on_moves_the_rest_behind()
    {
        var (warning, _) = await JoinAsync("mov", Plain(10.3), Plain(10));

        warning.Should().Be(Text("0.3", "behind", 2));
    }

    // serves-spec: SPEC-003#I46 - a later clip whose sound starts late in it plays it early: the silence before it is not written.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Sound_that_starts_late_in_a_later_clip_plays_early()
    {
        var (warning, _) = await JoinAsync("mov", Plain(10), Plain(10, soundStarts: 0.5));

        warning.Should().Be(Text("0.5", "ahead of", 2));
    }

    // serves-spec: SPEC-003#I46 - the same late start in every clip moves nothing: the first clip's is held by the file.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_late_start_every_clip_has_moves_nothing_while_the_sound_ends_with_the_picture()
    {
        // 10 s of sound from 0.5 s on: as long as the place each clip takes, so nothing moves.
        (await JoinAsync("mov", Plain(10.5, soundStarts: 0.5), Plain(10.5, soundStarts: 0.5))).Warning.Should().BeNull();
        // 9.5 s of sound from 0.5 s on, ending with the picture: the late start of the second clip is not written.
        (await JoinAsync("mov", Plain(10, soundStarts: 0.5), Plain(10, soundStarts: 0.5))).Warning.Should().Be(Text("0.5", "ahead of", 2));
    }

    // serves-spec: SPEC-003#I46 - what an edit list hides ahead of a later clip is written too, so its sound lasts longer.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Sound_packets_ahead_of_a_clips_start_count()
    {
        var hidden = Plain(10) with { SoundStarts = new[] { -0.3 } };

        // Clip 2 starts 0.3 s before its place: behind by as much.
        (await JoinAsync("mov", Plain(10), hidden)).Warning.Should().Be(Text("0.3", "behind", 2));
        // Two such clips after each other, each in step by itself: the first one's 10.3 s of sound puts the next one back.
        (await JoinAsync("mov", hidden, hidden, Plain(10))).Warning.Should().Be(Text("0.3", "behind", 2));
    }

    // serves-spec: SPEC-003#I46 - a track not among a file's first packets starts where its start time says.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_track_with_no_packet_at_the_start_takes_its_start_time()
    {
        var late = Plain(10, soundStarts: 0.5) with { SoundStarts = Array.Empty<double>() };

        (await JoinAsync("mov", Plain(10), late)).Warning.Should().Be(Text("0.5", "ahead of", 2));
    }

    // serves-spec: SPEC-003#I46 - an AVI cannot say that its sound starts late, so the first clip counts too.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_late_start_in_the_first_clip_moves_an_avi_and_not_a_mov()
    {
        var late = Plain(10, soundStarts: 0.5);

        (await JoinAsync("avi", late, Plain(10))).Warning.Should().Be(Text("0.5", "ahead of", 1));
        // The MOV holds the late start, and the 9.5 s of sound after it end where the next clip's begins.
        (await JoinAsync("mov", late, Plain(10))).Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I46 - a tenth of a second is said, less is not.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(9.901, false)]
    [InlineData(9.9, true)]
    [InlineData(10.099, false)]
    [InlineData(10.1, true)]
    public async Task A_tenth_of_a_second_is_said(double soundEnds, bool said)
    {
        var (warning, _) = await JoinAsync("mov", Plain(soundEnds), Plain(10));

        (warning is not null).Should().Be(said);
    }

    // serves-spec: SPEC-003#I46 - the clip where the sound is furthest out is the one named.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task The_clip_furthest_out_is_named()
    {
        var (warning, _) = await JoinAsync("mov", Plain(9), Plain(11), Plain(10));

        warning.Should().Be(Text("1.0", "ahead of", 2));
    }

    // serves-spec: SPEC-003#I46 - a clip with a sound track fewer leaves that track a whole clip ahead.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_clip_without_the_second_sound_track_moves_that_track()
    {
        var two = new Clip(Info(10, Sound(1), Sound(2)), 10, 10);

        var (warning, _) = await JoinAsync("mov", two, Plain(10), two);

        warning.Should().Be(Text("10.0", "ahead of", 3));
    }

    // serves-spec: SPEC-003#I46 - what cannot be measured ends the count; what was measured before it is still said.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_clip_that_cannot_be_measured_ends_the_count()
    {
        var unread = Plain(9) with { Unreadable = true };

        (await JoinAsync("mov", unread, Plain(9), Plain(10))).Warning.Should().BeNull();
        (await JoinAsync("mov", Plain(9), unread, Plain(10))).Warning.Should().BeNull("where its sound starts is not known either");
        (await JoinAsync("mov", Plain(9), Plain(10), unread)).Warning.Should().Be(Text("1.0", "ahead of", 2));
    }

    // serves-spec: SPEC-003#I46 - a clip of several pieces has no one end (T-349).
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_clip_of_several_pieces_ends_the_count()
    {
        var (warning, asked) = await JoinAsync("mov", Plain(9) with { Pieced = true }, Plain(10));

        warning.Should().NotContain("The sound runs");
        asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-003#I46 - the way out is said only where Matroska takes the clips.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("subtitle", "mov_text", " To keep it in step, save the clips again without their subtitle and data tracks, and join them into an .mkv.")]
    [InlineData("data", "bin_data", " To keep it in step, save the clips again without their subtitle and data tracks, and join them into an .mkv.")]
    [InlineData("data", "unknown", " To keep it in step, give the output a name ending in .mkv.")]
    [InlineData("data", "bin_data", " To keep it in step, give the output a name ending in .mkv.", "text")] // a chapter track (T-404)
    [InlineData("subtitle", "subrip", " To keep it in step, give the output a name ending in .mkv.")]
    public async Task The_way_out_follows_what_matroska_takes(string type, string codec, string way, string? tag = null)
    {
        var info = Info(10, Sound(1)) with
        {
            ExtraStreams = 1,
            OtherTracks = new[] { new StreamInfo(2, codec, type, null, null, null, null, null, "1/1000", CodecTag: tag) },
        };

        var (warning, _) = await JoinAsync("mov", new Clip(info, 9), new Clip(info, 9));

        warning.Should().Contain(Text("1.0", "ahead of", 2, way)); // a chapter track's note follows it (I47)
    }

    // serves-spec: SPEC-003#I46, I51 - T-442: a track past clip 1's last one is never mapped, so it keeps no clip out of an .mkv.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("subtitle", "mov_text")]
    [InlineData("data", "bin_data")]
    public async Task A_track_only_a_later_clip_has_does_not_change_the_way_out(string type, string codec)
    {
        var info = Info(10, Sound(1)) with
        {
            ExtraStreams = 1,
            OtherTracks = new[] { new StreamInfo(2, codec, type, null, null, null, null, null, "1/1000") },
        };

        var (warning, _) = await JoinAsync("mov", Plain(9), new Clip(info, 9));

        warning.Should().Contain(Text("1.0", "ahead of", 2));
    }

    // serves-spec: SPEC-003#I46 - ffmpeg writes no pcm_s8 into Matroska.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Sound_matroska_refuses_gets_no_way_out()
    {
        var (warning, _) = await JoinAsync("mov", Plain(9, "pcm_s8"), Plain(9, "pcm_s8"));

        warning.Should().Be(Text("1.0", "ahead of", 2, string.Empty));
    }
}
