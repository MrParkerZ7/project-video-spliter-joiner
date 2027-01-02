using FluentAssertions;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-451: ffmpeg's clock rule followed over packets. The streams here hold a picture and a sound packet every 100 ms,
/// stored in time order, one recording after another.
/// </summary>
public sealed class ClockMendingTests
{
    private const int Picture = 0;
    private const int Sound = 1;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>
    /// <paramref name="seconds"/> of picture from <paramref name="start"/>, with sound where <paramref name="sounds"/> says
    /// so, by the time into the recording.
    /// </summary>
    private static IEnumerable<StoredPacket> Recording(double seconds, double start = 0, Func<double, bool>? sounds = null)
    {
        for (var i = 0; i < (int)(seconds * 10); i++)
        {
            var into = i / 10.0;
            yield return new StoredPacket(false, Picture, S(start + into), S(0.1));
            if (sounds?.Invoke(into) ?? true)
            {
                yield return new StoredPacket(true, Sound, S(start + into), S(0.1));
            }
        }
    }

    private static IReadOnlyList<SoundShift> Shifts(IReadOnlyList<StoredPacket> packets, TimeSpan limit, int[]? stretches = null) =>
        ClockMending.Shifts(packets, ClockMending.Follow(packets, limit).Offsets, stretches ?? Array.Empty<int>());

    // serves-spec: SPEC-001#I84 - a running clock is left as it is.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_running_clock_is_left_alone()
    {
        var packets = Recording(20).ToList();

        var (offsets, steps) = ClockMending.Follow(packets, Limit);

        offsets.Should().OnlyContain(o => o == TimeSpan.Zero);
        steps.Should().BeEmpty();
        Shifts(packets, Limit).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I84 - one step back moves every track alike.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_restart_moves_picture_and_sound_alike()
    {
        var packets = Recording(20).Concat(Recording(20)).ToList();

        var (offsets, steps) = ClockMending.Follow(packets, Limit);

        offsets[^1].Should().Be(S(20));
        steps.Should().ContainSingle();
        Shifts(packets, Limit).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I84 - a sound that comes back late after a restart is moved at the default limit, and stays with
    // its picture at a longer one.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_late_sound_after_a_restart_is_moved_until_the_limit_takes_it_in()
    {
        var packets = Recording(12).Concat(Recording(24, sounds: t => t >= 14)).ToList();

        var moved = Shifts(packets, Limit, Enumerable.Repeat(0, 120).Concat(Enumerable.Repeat(1, 240)).ToArray());

        moved.Should().ContainSingle();
        moved[0].By.Should().BeCloseTo(S(-14), S(0.2));
        moved[0].From.Should().BeCloseTo(S(14), S(0.2));
        moved[0].Stretch.Should().Be(1);
        Shifts(packets, S(15)).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I84 - a pause where the picture runs on is a step of the sound alone.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_pause_past_the_limit_moves_the_sound_after_it()
    {
        var packets = Recording(40, sounds: t => t < 5 || t >= 25).ToList();

        Shifts(packets, Limit).Should().ContainSingle().Which.By.Should().BeCloseTo(S(-20), S(0.2));
        Shifts(packets, S(21)).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I93 - less than a second and a half out of step is a damaged time or a boundary, not a track.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_moment_of_sound_out_of_step_is_no_moved_track()
    {
        var packets = Recording(40, sounds: t => t < 5 || (t >= 25 && t < 26)).ToList();

        Shifts(packets, Limit).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I93 - sound with no picture near its time, as inside a still, is held against none.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Sound_with_no_picture_near_it_is_held_against_none()
    {
        var picture = Recording(5, sounds: _ => false);
        var sound = Enumerable.Range(300, 100).Select(i => new StoredPacket(true, Sound, S(i / 10.0), S(0.1)));
        var packets = picture.Concat(new[] { new StoredPacket(true, Sound, S(0), S(0.1)) }).Concat(sound).ToList();

        Shifts(packets, Limit).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I93 - a track whose first packet comes long after the last of any other is held against that one,
    // as ffmpeg holds it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_tracks_first_packet_is_held_against_the_last_of_any()
    {
        var packets = Recording(5, sounds: _ => false).Append(new StoredPacket(true, Sound, S(100), S(0.1))).ToList();

        var (offsets, steps) = ClockMending.Follow(packets, Limit);

        steps.Should().ContainSingle();
        offsets[^1].Should().BeCloseTo(S(-95.1), S(0.01));
    }

    // serves-spec: SPEC-001#I93 - T-451: a picture of another stretch with the same times is not the one a sound packet is
    // stored with, however near it lies: a recording of few pictures was told of a move it has not.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Sound_is_held_against_its_own_stretchs_pictures()
    {
        // A picture every 6 s. The first recording is stored in time order; the second stores all its sound straight after
        // its first picture, so the first's pictures of the same times lie nearer to it than its own.
        var pictures = Enumerable.Range(0, 10).Select(i => new StoredPacket(false, Picture, S(i * 6), S(6))).ToList();
        var sound = Enumerable.Range(0, 600).Select(i => new StoredPacket(true, Sound, S(i / 10.0), S(0.1))).ToList();
        var packets = Recording(0).ToList();
        for (var i = 0; i < 10; i++)
        {
            packets.Add(pictures[i]);
            packets.AddRange(sound.Skip(i * 60).Take(60));
        }

        packets.Add(pictures[0]);
        packets.AddRange(sound);
        packets.AddRange(pictures.Skip(1));

        Shifts(packets, Limit, Enumerable.Repeat(0, 10).Concat(Enumerable.Repeat(1, 10)).ToArray()).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I93 - T-451: a packet's stretch is by its place in the file, and one that states none is where the
    // last of its track was: ffmpeg hands on a recording's last packet after the first of the next.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_packet_handed_on_late_keeps_the_stretch_of_its_place()
    {
        var packets = new[]
        {
            new StoredPacket(false, Picture, S(0), S(1), 0),
            new StoredPacket(true, Sound, S(0), S(1), 10),
            new StoredPacket(false, Picture, S(0), S(1), 100),
            new StoredPacket(true, Sound, S(1), S(1)),
            new StoredPacket(true, Sound, S(0), S(1), 110),
            new StoredPacket(true, Sound, S(1), S(1)),
        };

        ClockMending.Stretches(packets, new[] { 0, 1 }).Should().Equal(0, 0, 1, 0, 1, 1);
    }

    // serves-spec: SPEC-001#I93 - T-451: later sound mended to before the earlier pictures end is laid among them, half a
    // second of it or more, past a restart and past a jump alike.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.0, 4.0, true)]
    [InlineData(600.0, 4.0, true)]
    [InlineData(0.0, 0.2, false)]
    [InlineData(600.0, 0.2, false)]
    public void Sound_that_leads_a_later_recording_is_laid_among_the_earlier_pictures(double moved, double lead, bool laid)
    {
        // 20 s with sound to 14 s, then a recording whose picture starts <lead> s after its sound.
        var packets = Recording(20, sounds: t => t < 14).ToList();
        var second = Recording(20, start: moved).Where(p => p.Sound || p.Time >= S(moved + lead)).ToList();
        packets.AddRange(second);
        var pictures = Enumerable.Repeat(0, 200)
            .Concat(Enumerable.Repeat(moved == 0 ? 1 : 0, second.Count(p => !p.Sound))).ToArray();

        var found = ClockMending.Laid(packets, ClockMending.Follow(packets, Limit).Offsets, pictures, Limit);

        found.Select(f => Math.Round(f.From.TotalSeconds)).Should().Equal(laid ? new[] { 14.0 } : Array.Empty<double>());
    }

    // serves-spec: SPEC-001#I93 - T-451: a damaged picture time after a jump makes the next picture look like one more jump,
    // and it opens nothing: the sound, in step, is not held against a picture past it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_damaged_picture_time_after_a_jump_moves_no_sound()
    {
        var packets = Recording(60).Concat(Recording(30, start: 80)).ToList();
        var damaged = packets.FindIndex(p => !p.Sound && p.Time == S(83));
        packets[damaged] = packets[damaged] with { Time = S(20) };

        var offsets = ClockMending.Follow(packets, Limit).Offsets;

        ClockMending.Shifts(packets, offsets, Array.Empty<int>(), Limit).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I93 - T-451: sound leading a jump is held against a picture before the next jump, not past it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Sound_leading_a_jump_is_not_held_against_a_picture_past_the_next()
    {
        // 20 s, then 5 s past a jump whose picture starts 3 s after its sound, so 20 pictures, then another jump.
        var packets = Recording(20).ToList();
        packets.AddRange(Recording(5, start: 40).Where(p => p.Sound || p.Time >= S(43)));
        packets.AddRange(Recording(20, start: 600));

        var offsets = ClockMending.Follow(packets, Limit).Offsets;

        ClockMending.Shifts(packets, offsets, Array.Empty<int>(), Limit)
            .Should().NotContain(s => s.By.Duration() >= S(30), "no size of the second jump");
    }

    // serves-spec: SPEC-001#I93 - T-451: what mending adds to a picture's time on screen, past what the file holds.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Standing_is_what_mending_adds_to_the_files_own_stills()
    {
        var packets = new[] { 0.0, 1, 2, 20, 21 }.Select(t => new StoredPacket(false, Picture, S(t), S(1))).ToList();
        var none = new TimeSpan[5];

        ClockMending.Standing(packets, none).Should().Be(TimeSpan.Zero, "the file's own still");
        ClockMending.Standing(packets, new[] { S(0), S(0), S(0), S(0), S(7) }).Should().Be(S(7));
    }

    // serves-spec: SPEC-001#I84 - a file with no picture has nothing to hold its sound against.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Sound_alone_is_never_out_of_step()
    {
        var packets = Recording(40, sounds: t => t < 5 || t >= 25).Where(p => p.Sound).ToList();

        Shifts(packets, Limit).Should().BeEmpty();
    }
}
