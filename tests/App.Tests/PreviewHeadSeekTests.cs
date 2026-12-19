using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-305 — the start of a transport or program stream. FFME 7.0.361-beta.1 cannot seek into its first keyframe interval: it
/// seeks by presentation time and these demuxers search by decode time, which runs earlier. The fake below behaves as the
/// real element was measured to on a 30 fps .ts.
/// </summary>
public class PreviewHeadSeekTests
{
    private const double Fps = 30;

    // The picture of a .ts starts late, about 1.4 s.
    private static readonly TimeSpan First = TimeSpan.FromSeconds(1.466666);

    private static TimeSpan Frames(double n) => TimeSpan.FromSeconds(n / Fps);

    private static TimeSpan At(int frame) => First + Frames(frame);

    /// <summary>
    /// The element: a cache of 8 frames, and a seek outside it taken 4 frames early. A seek of its own that starts inside the
    /// first keyframe interval leaves a wrong picture under the time asked for; its seek to the start lands on the second
    /// keyframe. An app's index makes a seek decode from the first frame, and a rewind fills the cache from it.
    /// </summary>
    private sealed class FakeFfme : IHeadSeekElement
    {
        private const int Cache = 8;
        private readonly int _length;
        private readonly int _keyframeEvery;
        private int _from;

        // How many frames of the cache are decoded: a rewind returns with one, the rest follow.
        private int _filled = Cache;

        private bool _wrong;

        public FakeFfme(int length = 300, int keyframeEvery = 30)
        {
            _length = length;
            _keyframeEvery = keyframeEvery;
            Position = First;
        }

        public TimeSpan SecondKeyframe => _keyframeEvery < _length ? At(_keyframeEvery) : TimeSpan.MaxValue;

        public TimeSpan Position { get; private set; }

        public TimeSpan Landed => Position;

        public bool IsPlaying { get; set; }

        /// <summary>How far the position runs on after each seek before it is read.</summary>
        public TimeSpan Drift { get; set; }

        public bool ReadsFromStart { get; private set; }

        /// <summary>The targets sought, in order.</summary>
        public List<TimeSpan> Seeks { get; } = new();

        /// <summary>For each of <see cref="Seeks"/>, whether the index was on.</summary>
        public List<bool> Indexed { get; } = new();

        public int Steps { get; private set; }

        /// <summary>How many frames a step moves: more than one where a frame of a variable frame rate is long.</summary>
        public int Stride { get; set; } = 1;

        public int Rewinds { get; private set; }

        public int Settles { get; private set; }

        public int FillsPerSettle { get; set; } = Cache;

        public TimeSpan MovedBackBy { get; private set; }

        public bool Refuses { get; set; }

        /// <summary>How many of the seeks after the first are left a frame short, as FFME does when asked too soon.</summary>
        public int LandsShort { get; set; }

        public bool Throws { get; set; }

        /// <summary>T-311: the decoder shows a broken picture where H.264 drops down to the second keyframe.</summary>
        public bool Hevc { get; init; }

        /// <summary>T-322: the index does not name the keyframes yet, so a decode that starts further in is broken too.</summary>
        public bool NoKeyframes { get; set; }

        /// <summary>T-311: true once a broken picture has been on screen.</summary>
        public bool ShowedBroken { get; private set; }

        /// <summary>T-311: the seeks sent with the start moved back that were not rewinds, and whether the index was on.</summary>
        public List<(TimeSpan Target, bool Indexed)> MovedSeeks { get; } = new();

        /// <summary>Run once, inside the next rewind, seek or wait: what the user does while it is running.</summary>
        public Action? Meanwhile { get; set; }

        /// <summary>The frame on screen, -1 for a wrong picture.</summary>
        public int Picture => _wrong ? -1 : (int)Math.Round((Position - First).TotalSeconds * Fps, MidpointRounding.AwayFromZero);

        public void ReadFromStart(bool on) => ReadsFromStart = on;

        public Task<bool> Seek(TimeSpan target)
        {
            Seeks.Add(target);
            Indexed.Add(ReadsFromStart);
            if (Throws)
            {
                throw new InvalidOperationException("boom");
            }

            if (Refuses)
            {
                return Task.FromResult(false);
            }

            Go(target);
            if (Seeks.Count > 1 && LandsShort > 0)
            {
                LandsShort--;
                Position -= Frames(1);
            }

            Position += Drift;
            Interrupt();
            return Task.FromResult(true);
        }

        public Task<bool> Step(int direction)
        {
            Steps++;
            Go(Position + Frames(direction * Stride));
            return Task.FromResult(true);
        }

        public Task<bool> Rewind(TimeSpan target, TimeSpan back)
        {
            if (target > First + TimeSpan.FromMilliseconds(2))
            {
                // A seek with the start moved back, further in than the first frame.
                MovedSeeks.Add((target, ReadsFromStart));
                Go(target, movedBack: true);
                Interrupt();
                return Task.FromResult(true);
            }

            Rewinds++;
            MovedBackBy = back;
            _from = 0;
            _filled = 1;
            _wrong = false;
            Position = target;
            Interrupt();
            return Task.FromResult(true);
        }

        public Task Settle(int attempt)
        {
            Settles++;
            _filled = Math.Min(Cache, _filled + (FillsPerSettle * (attempt + 1)));
            Interrupt();
            return Task.CompletedTask;
        }

        private bool Cached(TimeSpan t) => t >= At(_from) && t <= At(Math.Min(_from + _filled, _length)) + Frames(0.01);

        private void Go(TimeSpan target, bool movedBack = false)
        {
            if (!Cached(target))
            {
                var frame = (int)Math.Floor((target - First).TotalSeconds * Fps + 0.001);
                var early = target - Frames(4);
                if (early <= First && movedBack)
                {
                    // FFME finds no frame at or before its early target: the cache is left as it was.
                }
                else if (early <= First)
                {
                    // Its own seek to the start, which the index has no part in: the second keyframe, or in HEVC broken
                    // pictures from where it landed.
                    _from = !Hevc && _keyframeEvery < _length ? _keyframeEvery : 0;
                    _wrong = Hevc;
                    _filled = Cache;
                }
                else
                {
                    _from = Math.Max(0, Math.Min(frame, _length) - Cache + 2);
                    _wrong = !ReadsFromStart && (early < SecondKeyframe || NoKeyframes);
                    _filled = Cache;
                }

                ShowedBroken |= _wrong;
            }

            var low = At(_from);
            var high = At(Math.Min(_from + _filled, _length));
            Position = target < low ? low : target > high ? high : target;
        }

        private void Interrupt()
        {
            var meanwhile = Meanwhile;
            Meanwhile = null;
            meanwhile?.Invoke();
        }
    }

    // ---- A decoder that needs a keyframe to start from (T-311) -----------------------------

    [Fact]
    public async Task The_fake_hevc_element_shows_a_broken_picture_from_its_own_seek_to_the_start()
    {
        var element = new FakeFfme { Hevc = true };
        await element.Seek(At(270));

        await element.Seek(At(2));

        element.Picture.Should().Be(-1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task In_hevc_a_first_frame_the_cache_lacks_is_waited_for_and_never_shown_broken(int frame)
    {
        var element = new FakeFfme { Hevc = true, FillsPerSettle = 1 };
        var head = OpenedHevc(element);
        await Seek(head, element, At(270));
        element.Seeks.Clear();

        await Seek(head, element, At(frame));

        element.Picture.Should().Be(frame);
        element.ShowedBroken.Should().BeFalse();
        element.Seeks.Should().BeEmpty("a plain seek there would be FFME's seek to the start");
        element.MovedSeeks.Should().NotBeEmpty();
        element.MovedSeeks.Should().OnlyContain(s => s.Target == At(frame) && s.Indexed);
        element.ReadsFromStart.Should().BeFalse("the index is for that one seek only");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task In_hevc_frame_steps_back_reach_the_first_frame_with_no_broken_picture(int fillsPerSettle)
    {
        var element = new FakeFfme { Hevc = true, FillsPerSettle = fillsPerSettle };
        var head = OpenedHevc(element);
        await Seek(head, element, At(34));

        for (var frame = 33; frame >= 0; frame--)
        {
            await Step(head, element, -1);
            element.Picture.Should().Be(frame);
        }

        element.ShowedBroken.Should().BeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task In_hevc_frame_steps_forward_from_the_start_show_each_frame(int fillsPerSettle)
    {
        var element = new FakeFfme { Hevc = true, FillsPerSettle = fillsPerSettle };
        var head = OpenedHevc(element);
        await Seek(head, element, At(270));
        await Seek(head, element, At(0));

        for (var frame = 1; frame <= 45; frame++)
        {
            await Step(head, element, 1);
            element.Picture.Should().Be(frame);
        }

        element.ShowedBroken.Should().BeFalse();
    }

    [Theory]
    [InlineData(3, -1)]
    [InlineData(1, 1)]
    public async Task In_hevc_a_first_frame_already_cached_is_stepped_to_with_no_rewind(int from, int direction)
    {
        var element = new FakeFfme { Hevc = true };
        var head = OpenedHevc(element);
        await Seek(head, element, At(270));
        await Seek(head, element, At(from));
        var rewinds = element.Rewinds;

        await Step(head, element, direction);

        element.Picture.Should().Be(from + direction);
        element.Rewinds.Should().Be(rewinds, "a rewind shows the first frame on the way");
    }

    [Fact]
    public async Task In_hevc_a_step_further_in_is_still_the_elements_own()
    {
        var element = new FakeFfme { Hevc = true };
        var head = OpenedHevc(element);
        await Seek(head, element, At(20));
        element.Seeks.Clear();

        await Step(head, element, -1);

        element.Steps.Should().Be(1);
        element.Seeks.Should().BeEmpty();
        element.Picture.Should().Be(19);
    }

    private static PreviewHeadSeek OpenedHevc(FakeFfme element)
    {
        var head = new PreviewHeadSeek();
        head.Open(First, Fps, element.ReadFromStart, needsKeyframe: true)!(element.SecondKeyframe);
        return head;
    }

    // ---- Seeks made before the keyframes are in (T-322) -------------------------------------

    [Fact]
    public async Task The_fake_element_keeps_a_broken_picture_it_has_cached()
    {
        var element = new FakeFfme(length: 600) { Hevc = true, NoKeyframes = true };
        var head = OpenedHevc(element);
        await Seek(head, element, At(300));
        element.NoKeyframes = false;

        await Seek(head, element, At(300));

        element.Picture.Should().Be(-1, "FFME answers a cached seek from its cache");
    }

    [Fact]
    public async Task Leaving_the_cache_and_seeking_back_shows_the_frame()
    {
        var element = new FakeFfme(length: 600) { Hevc = true, NoKeyframes = true };
        var head = OpenedHevc(element);
        await Seek(head, element, At(300));
        element.NoKeyframes = false;

        head.KeyframesAreIn().Should().BeTrue();
        (await head.LeaveCacheAsync(element.Landed, element)).Should().BeTrue();
        await Seek(head, element, At(300));

        element.Seeks.Should().Equal(At(300), At(270), At(300));
        element.Picture.Should().Be(300);
    }

    [Fact]
    public async Task A_seek_left_to_the_element_without_keyframes_is_told_of_once()
    {
        var element = new FakeFfme(length: 600) { Hevc = true };
        var head = OpenedHevc(element);
        await Seek(head, element, At(300));

        head.KeyframesAreIn().Should().BeTrue();
        head.KeyframesAreIn().Should().BeFalse();
    }

    [Fact]
    public async Task A_step_left_to_the_element_without_keyframes_is_told_of_too()
    {
        var element = new FakeFfme(length: 600) { Hevc = true };
        var head = OpenedHevc(element);
        await Seek(head, element, At(20));
        await Seek(head, element, At(300));
        head.KeyframesAreIn();

        var fresh = OpenedHevc(element);
        await Step(fresh, element, 1);

        fresh.KeyframesAreIn().Should().BeTrue();
    }

    [Fact]
    public async Task Seeks_near_the_start_break_nothing()
    {
        var element = new FakeFfme(length: 600) { Hevc = true };
        var head = OpenedHevc(element);

        await Seek(head, element, At(2));
        await Seek(head, element, At(20));
        await Step(head, element, 1);

        head.KeyframesAreIn().Should().BeFalse();
    }

    [Fact]
    public async Task A_seek_made_with_the_keyframes_in_breaks_nothing()
    {
        var element = new FakeFfme(length: 600) { Hevc = true };
        var head = OpenedHevc(element);
        head.KeyframesAreIn();

        await Seek(head, element, At(300));

        head.KeyframesAreIn().Should().BeFalse();
    }

    [Fact]
    public async Task A_decoder_that_needs_no_keyframe_is_left_as_it_is()
    {
        var element = new FakeFfme(length: 600);
        var head = Opened(element);

        await Seek(head, element, At(300));
        await Step(head, element, -1);

        head.KeyframesAreIn().Should().BeFalse();
    }

    [Theory]
    [InlineData(40, 10)]
    [InlineData(20, 50)]
    public async Task The_seek_away_goes_back_where_there_is_room_and_else_on(int from, int to)
    {
        var element = new FakeFfme(length: 600) { Hevc = true };
        var head = OpenedHevc(element);

        await head.LeaveCacheAsync(At(from), element);

        element.Seeks.Should().ContainSingle().Which.Should().BeCloseTo(At(to), TimeSpan.FromMilliseconds(2));
    }

    [Fact]
    public async Task At_a_low_frame_rate_the_seek_away_still_clears_the_cached_frames()
    {
        var element = new FakeFfme(length: 600);
        var head = new PreviewHeadSeek();
        head.Open(First, 5, element.ReadFromStart, needsKeyframe: true)!(First + TimeSpan.FromSeconds(1));
        var at = First + TimeSpan.FromSeconds(10);

        await head.LeaveCacheAsync(at, element);

        element.Seeks.Should().Equal(at - TimeSpan.FromSeconds(3.2));
    }

    [Fact]
    public async Task With_no_file_there_is_nothing_to_leave()
    {
        var element = new FakeFfme();
        var head = new PreviewHeadSeek();

        head.KeyframesAreIn().Should().BeFalse();
        (await head.LeaveCacheAsync(At(100), element)).Should().BeFalse();
        element.Seeks.Should().BeEmpty();
    }

    // ---- The last frame (T-310) -------------------------------------------------------------

    [Fact]
    public async Task A_seek_to_the_pictures_end_asks_again_inside_the_last_frame()
    {
        var element = new FakeFfme();
        var head = Opened(element);

        var sent = await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element);

        sent.Should().BeTrue();
        element.Seeks.Should().Equal(At(300), At(299) + Frames(0.5));
        element.Settles.Should().Be(1, "asked with no wait, FFME leaves the frame before the last on screen");
    }

    [Fact]
    public async Task A_last_frame_not_yet_there_is_asked_for_again()
    {
        var element = new FakeFfme { LandsShort = 1 };
        var head = Opened(element);

        await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element);

        element.Seeks.Should().Equal(At(300), At(299) + Frames(0.5), At(299) + Frames(0.5));
        element.Position.Should().Be(At(299) + Frames(0.5));
    }

    [Fact]
    public async Task A_last_frame_that_never_shows_is_given_up_after_three_asks()
    {
        var element = new FakeFfme { LandsShort = 100 };
        var head = Opened(element);

        await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element);

        element.Seeks.Should().HaveCount(4, "the end and three asks for the last frame");
    }

    [Fact]
    public async Task While_playing_the_pictures_end_is_asked_for_once()
    {
        var element = new FakeFfme { IsPlaying = true };
        var head = Opened(element);

        await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element);

        element.Seeks.Should().Equal(At(300));
    }

    [Fact]
    public async Task A_refused_seek_to_the_end_is_not_followed_by_another()
    {
        var element = new FakeFfme { Refuses = true };
        var head = Opened(element);

        var sent = await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element);

        sent.Should().BeFalse();
        element.Seeks.Should().Equal(At(300));
    }

    [Fact]
    public async Task A_file_replaced_during_the_seek_to_the_end_gets_no_second_seek()
    {
        var element = new FakeFfme();
        var head = Opened(element);
        element.Meanwhile = head.Reset;

        await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element);

        element.Seeks.Should().Equal(At(300));
    }

    // T-312: an MP4 or MKV is opened by no head seek; its end is asked for the same way.
    [Fact]
    public async Task A_file_the_element_seeks_by_itself_is_asked_for_its_last_frame_too()
    {
        var element = new FakeFfme();
        var head = new PreviewHeadSeek();

        var sent = await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element);

        sent.Should().BeTrue();
        head.Applies.Should().BeFalse();
        element.Seeks.Should().Equal(At(300), At(299) + Frames(0.5));
        element.Indexed.Should().Equal(false, false);
        element.Settles.Should().Be(1);
    }

    [Theory]
    [InlineData(1, 1)]   // superseded during the first seek: nothing more is sent
    [InlineData(2, 2)]   // superseded during the first ask inside: no third
    public async Task A_newer_seek_ends_the_asking(int after, int sends)
    {
        var element = new FakeFfme { LandsShort = 100 };
        var head = new PreviewHeadSeek();

        await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element, () => element.Seeks.Count >= after);

        element.Seeks.Should().HaveCount(sends);
    }

    // ---- T-326: the frame drawn inside is not the last ----------------------------------------

    [Fact]
    public async Task A_place_named_from_the_drawn_frame_is_sought_once_after_the_asking()
    {
        var element = new FakeFfme();
        var head = new PreviewHeadSeek();
        var asked = 0;

        var sent = await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element, pastShown: () =>
        {
            asked++;
            element.Seeks.Should().HaveCount(2, "the frame on screen is the one drawn inside");
            return Task.FromResult<TimeSpan?>(At(299) + Frames(0.75));
        });

        sent.Should().BeTrue();
        asked.Should().Be(1);
        element.Seeks.Should().Equal(At(300), At(299) + Frames(0.5), At(299) + Frames(0.75));
    }

    [Fact]
    public async Task Where_no_place_is_named_nothing_more_is_sought()
    {
        var element = new FakeFfme();
        var head = new PreviewHeadSeek();

        await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element, pastShown: () => Task.FromResult<TimeSpan?>(null));

        element.Seeks.Should().Equal(At(300), At(299) + Frames(0.5));
    }

    [Theory]
    [InlineData(true, false)]    // playing
    [InlineData(false, true)]    // the seek was refused
    public async Task The_drawn_frame_is_not_asked_about(bool playing, bool refused)
    {
        var element = new FakeFfme { IsPlaying = playing, Refuses = refused };
        var head = new PreviewHeadSeek();

        await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element, pastShown: () =>
            throw new InvalidOperationException("not to be asked"));

        element.Seeks.Should().Equal(At(300));
    }

    [Fact]
    public async Task A_newer_seek_made_while_the_frame_is_waited_for_takes_the_place()
    {
        var element = new FakeFfme();
        var head = new PreviewHeadSeek();
        var newer = false;

        await head.SeekToEndAsync(At(300), At(299) + Frames(0.5), element, () => newer, () =>
        {
            newer = true;
            return Task.FromResult<TimeSpan?>(At(299) + Frames(0.75));
        });

        element.Seeks.Should().Equal(At(300), At(299) + Frames(0.5));
    }

    private static PreviewHeadSeek Opened(FakeFfme element, bool secondKnown = true)
    {
        var head = new PreviewHeadSeek();
        var learn = head.Open(First, Fps, element.ReadFromStart);
        if (secondKnown)
        {
            learn!(element.SecondKeyframe);
        }

        return head;
    }

    private static Task<bool> Seek(PreviewHeadSeek head, FakeFfme element, TimeSpan target) => head.SeekAsync(target, element);

    private static Task<bool> Step(PreviewHeadSeek head, FakeFfme element, int direction) => head.StepAsync(direction, element);

    [Fact]
    public async Task The_fake_element_misses_as_the_real_one_was_measured_to()
    {
        var element = new FakeFfme();

        await element.Seek(At(270));
        await element.Seek(At(15));
        element.Picture.Should().Be(-1, "a seek into the first interval shows a wrong picture");

        await element.Seek(At(270));
        await element.Seek(At(0));
        element.Picture.Should().Be(30, "a seek to the start lands on the second keyframe");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(15)]
    [InlineData(29)]
    [InlineData(31)]
    [InlineData(36)]
    [InlineData(150)]
    public async Task A_seek_shows_the_frame_asked_for(int frame)
    {
        var element = new FakeFfme();
        var head = Opened(element);
        await Seek(head, element, At(270));

        var sent = await Seek(head, element, At(frame));

        sent.Should().BeTrue();
        element.Picture.Should().Be(frame);
        element.ReadsFromStart.Should().BeFalse("the index is for that one seek only");
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(239)]
    public async Task A_long_first_interval_is_read_from_the_start_throughout(int frame)
    {
        var element = new FakeFfme(length: 600, keyframeEvery: 240);
        var head = Opened(element);
        await Seek(head, element, At(500));

        await Seek(head, element, At(frame));

        element.Picture.Should().Be(frame);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(44)]
    public async Task Before_the_second_keyframe_is_known_the_first_second_and_a_half_is_read_at_once(int frame)
    {
        var element = new FakeFfme(length: 600, keyframeEvery: 240);
        var head = Opened(element, secondKnown: false);

        var seek = Seek(head, element, At(frame));

        seek.IsCompleted.Should().BeTrue();
        await seek;
        element.Picture.Should().Be(frame);
    }

    [Fact]
    public async Task A_seek_further_on_waits_for_the_second_keyframe()
    {
        var element = new FakeFfme(length: 600, keyframeEvery: 240);
        var head = new PreviewHeadSeek();
        var learn = head.Open(First, Fps, element.ReadFromStart)!;

        var seek = Seek(head, element, At(100));

        element.Seeks.Should().BeEmpty("the answer says whether FFME can make this seek itself");
        learn(element.SecondKeyframe);
        (await seek).Should().BeTrue();
        element.Picture.Should().Be(100);
    }

    [Fact]
    public async Task A_second_keyframe_that_cannot_be_said_leaves_the_far_seek_to_the_element()
    {
        var element = new FakeFfme(length: 600, keyframeEvery: 240);
        var head = new PreviewHeadSeek();
        head.Open(First, Fps, element.ReadFromStart)!(null);

        await Seek(head, element, At(100));

        element.Indexed.Should().Equal(false);
    }

    [Fact]
    public async Task A_file_replaced_while_a_seek_waits_is_sent_nothing()
    {
        var element = new FakeFfme(length: 600, keyframeEvery: 240);
        var head = new PreviewHeadSeek();
        var learn = head.Open(First, Fps, element.ReadFromStart)!;
        var seek = Seek(head, element, At(100));

        head.Reset();
        learn(element.SecondKeyframe);

        (await seek).Should().BeFalse();
        element.Seeks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_long_frame_near_the_start_is_stepped_over_not_sought()
    {
        // A variable frame rate: one press moves half a second, short of the second keyframe.
        var element = new FakeFfme(keyframeEvery: 90) { Stride = 15 };
        var head = Opened(element);

        await Step(head, element, 1);

        element.Picture.Should().Be(15);
        element.Rewinds.Should().Be(0);
        element.Seeks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_back_on_the_first_frame_sends_nothing()
    {
        var element = new FakeFfme();
        var head = Opened(element);

        var sent = await Step(head, element, -1);

        sent.Should().BeTrue();
        element.Steps.Should().Be(0);
        element.Seeks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_keyframe_inside_the_first_second_and_a_half_shortens_nothing()
    {
        var element = new FakeFfme(length: 300, keyframeEvery: 10);
        var head = Opened(element);
        await Seek(head, element, At(270));
        element.Indexed.Clear();

        await Seek(head, element, At(30));

        element.Indexed.Should().Equal(true);
    }

    [Fact]
    public async Task A_seek_past_the_first_interval_is_the_elements_own()
    {
        var element = new FakeFfme();
        var head = Opened(element);

        await Seek(head, element, At(150));

        element.Seeks.Should().Equal(At(150));
        element.Indexed.Should().Equal(false);
        element.Rewinds.Should().Be(0);
    }

    [Fact]
    public async Task A_first_interval_past_reach_is_read_only_that_far()
    {
        var element = new FakeFfme(length: 3000, keyframeEvery: 3000);
        var head = Opened(element);
        element.SecondKeyframe.Should().Be(TimeSpan.MaxValue);

        await Seek(head, element, First + PreviewHeadSeek.Reach + Frames(1));

        element.Indexed.Should().Equal(false);
    }

    [Fact]
    public async Task A_file_with_one_keyframe_is_read_from_the_start_to_its_end()
    {
        var element = new FakeFfme(length: 150, keyframeEvery: 3000);
        var head = Opened(element);

        await Seek(head, element, At(100));

        element.Picture.Should().Be(100);
    }

    [Fact]
    public async Task A_target_before_the_picture_goes_to_its_first_frame()
    {
        // Counted from the file's start, 0:00 is before the picture: the sound starts first.
        var element = new FakeFfme();
        var head = Opened(element);
        await Seek(head, element, At(270));

        await Seek(head, element, First - TimeSpan.FromMilliseconds(23));

        element.Picture.Should().Be(0);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 0)]
    [InlineData(20, 0)]
    public async Task Only_the_first_frames_are_reached_by_a_rewind(int frame, int rewinds)
    {
        var element = new FakeFfme();
        var head = Opened(element);
        await Seek(head, element, At(270));

        await Seek(head, element, At(frame));

        element.Rewinds.Should().Be(rewinds);
        element.Picture.Should().Be(frame);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_frame_the_cache_has_not_decoded_yet_is_waited_for(int frame)
    {
        var element = new FakeFfme { FillsPerSettle = 2 };
        var head = Opened(element);
        await Seek(head, element, At(270));

        await Seek(head, element, At(frame));

        element.Picture.Should().Be(frame);
        element.Settles.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task The_wait_for_the_cache_gives_up()
    {
        var element = new FakeFfme { FillsPerSettle = 0 };
        var head = Opened(element);
        await Seek(head, element, At(270));

        var sent = await Seek(head, element, At(3));

        sent.Should().BeTrue();
        element.Settles.Should().Be(4);
        element.Picture.Should().Be(0, "the first frame, not the second keyframe, is left on screen");
    }

    [Fact]
    public async Task A_landing_that_ran_on_during_playback_is_not_sent_again()
    {
        var element = new FakeFfme { IsPlaying = true };
        var head = Opened(element);
        await Seek(head, element, At(270));
        element.Drift = TimeSpan.FromMilliseconds(200);

        await Seek(head, element, At(3));

        element.Rewinds.Should().Be(1);
    }

    [Fact]
    public async Task The_rewind_moves_the_start_back_far_enough_for_its_seek_to_the_start()
    {
        var element = new FakeFfme();
        var head = Opened(element);

        await Seek(head, element, At(270));
        await Seek(head, element, At(0));

        // FFME's early seek for the first frame (4 frames before it) must land at or before the moved start.
        var early = First + TimeSpan.FromMilliseconds(1) - Frames(4);
        (First - element.MovedBackBy).Should().BeGreaterThanOrEqualTo(early);
        element.MovedBackBy.Should().BeGreaterThan(Frames(3), "a first frame's decode time runs up to a few frames ahead");
    }

    [Fact]
    public async Task Frame_steps_back_go_to_the_first_frame_and_stay_there()
    {
        var element = new FakeFfme();
        var head = Opened(element);
        await Seek(head, element, At(34));

        for (var frame = 33; frame >= 0; frame--)
        {
            await Step(head, element, -1);
            element.Picture.Should().Be(frame);
        }

        await Step(head, element, -1);
        element.Picture.Should().Be(0);
    }

    [Fact]
    public async Task Frame_steps_forward_from_the_start_never_jump()
    {
        // A rewind returns with its cache barely filled: FFME's own step past it would jump to the second keyframe.
        var element = new FakeFfme { FillsPerSettle = 2 };
        var head = Opened(element);
        await Seek(head, element, At(270));
        await Seek(head, element, At(0));

        for (var frame = 1; frame <= 45; frame++)
        {
            await Step(head, element, 1);
            element.Picture.Should().Be(frame);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task A_step_past_the_first_interval_is_the_elements_own(int direction)
    {
        var element = new FakeFfme();
        var head = Opened(element);
        await Seek(head, element, At(150));
        element.Seeks.Clear();

        await Step(head, element, direction);

        element.Steps.Should().Be(1);
        element.Seeks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_seek_is_reported_as_it_was()
    {
        var element = new FakeFfme { Refuses = true };
        var head = Opened(element);

        var sent = await Seek(head, element, At(15));

        sent.Should().BeFalse();
        element.Seeks.Should().ContainSingle();
    }

    [Fact]
    public async Task The_index_is_switched_off_when_the_seek_fails()
    {
        var element = new FakeFfme { Throws = true };
        var head = Opened(element);

        var seek = () => Seek(head, element, At(15));

        await seek.Should().ThrowAsync<InvalidOperationException>();
        element.ReadsFromStart.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_unloaded_or_replaced_during_the_rewind_is_sent_nothing_more(bool replaced)
    {
        var element = new FakeFfme();
        var head = Opened(element);
        await Seek(head, element, At(270));
        element.Seeks.Clear();
        element.Meanwhile = replaced ? () => head.Open(First, Fps, element.ReadFromStart) : head.Reset;

        var sent = await Seek(head, element, At(3));

        sent.Should().BeFalse();
        element.Seeks.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_file_starts_without_the_last_ones_second_keyframe()
    {
        var element = new FakeFfme(length: 600, keyframeEvery: 240);
        var head = Opened(element);
        head.Open(First, Fps, element.ReadFromStart);

        await Seek(head, element, At(100));

        element.Indexed.Should().Equal(false);
    }

    [Fact]
    public async Task Another_container_is_left_as_it_is()
    {
        var element = new FakeFfme();
        var head = new PreviewHeadSeek();

        await head.SeekAsync(TimeSpan.Zero, element);
        await head.StepAsync(-1, element);

        head.Applies.Should().BeFalse();
        element.Seeks.Should().Equal(TimeSpan.Zero);
        element.Steps.Should().Be(1);
    }

    [Fact]
    public void A_reset_forgets_the_file()
    {
        var head = Opened(new FakeFfme());

        head.Reset();

        head.Applies.Should().BeFalse();
    }

    [Fact]
    public void A_file_that_gives_no_start_is_left_to_the_element()
    {
        var head = new PreviewHeadSeek();

        var learn = head.Open(TimeSpan.MinValue, Fps, _ => { });

        learn.Should().BeNull();
        head.Applies.Should().BeFalse();
    }

    private sealed class Component
    {
        public TimeSpan StartTime { get; set; } = TimeSpan.FromSeconds(1.4);

        public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(10);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_moved_start_and_the_length_are_put_back(bool fails)
    {
        var component = new Component();
        var start = typeof(Component).GetProperty(nameof(Component.StartTime))!;
        var length = typeof(Component).GetProperty(nameof(Component.Duration))!;
        var during = TimeSpan.Zero;

        var run = () => FfmePictureStart.AroundAsync(component, start, length, TimeSpan.FromSeconds(0.1), () =>
        {
            during = component.StartTime;
            component.Duration += TimeSpan.FromSeconds(1);
            return fails ? throw new InvalidOperationException("boom") : Task.FromResult(true);
        });

        if (fails)
        {
            await run.Should().ThrowAsync<InvalidOperationException>();
        }
        else
        {
            (await run()).Should().BeTrue();
        }

        during.Should().Be(TimeSpan.FromSeconds(1.3));
        component.StartTime.Should().Be(TimeSpan.FromSeconds(1.4));
        component.Duration.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void The_library_has_the_members_the_moved_start_needs() =>
        FfmePictureStart.IsSupported.Should().BeTrue("another FFME needs PreviewHeadSeek's way to the start looked at again");

    [Theory]
    [InlineData("mpegts", true)]
    [InlineData("mpeg", true)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", false)]
    [InlineData("matroska,webm", false)]
    [InlineData(null, false)]
    public void Only_transport_and_program_streams_seek_by_decode_time(string? format, bool expected) =>
        HeadSeekIndex.IsNeeded(format).Should().Be(expected);

    [Theory]
    [InlineData("en-US")]
    [InlineData("sv-SE")]   // its minus sign is not the hyphen: the index is text, written and read back
    public void The_index_holds_nothing_until_it_is_switched_on(string culture)
    {
        var before = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            var index = new HeadSeekIndex(2);
            index.Index.StreamIndex.Should().Be(2);
            index.Index.Entries.Should().BeEmpty();

            index.ReadFromStart(true);
            index.ReadFromStart(true);

            var entry = index.Index.Entries.Should().ContainSingle().Subject;
            entry.StartTime.Should().Be(TimeSpan.Zero);
            entry.PresentationTime.Should().BeLessThan(0, "a time before the file's first sends the seek to its first byte");

            index.ReadFromStart(false);
            index.Index.Entries.Should().BeEmpty();
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("sv-SE")]
    public void Keyframes_fill_the_index_while_it_is_off_and_are_sought_by_their_decoding_time(string culture)
    {
        static KeyframeSeekPoint Point(double shown, double decoded) =>
            new(TimeSpan.FromSeconds(shown), TimeSpan.FromSeconds(decoded));

        var before = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            var index = new HeadSeekIndex(2);

            // The first is decoded before the clock's zero: a minus sign goes through the text too.
            index.UseKeyframes(new[] { Point(0.033333, -0.033333), Point(2, 1.866667), Point(4, 3.9) });

            index.Index.Entries.Should().HaveCount(3);
            index.Index.Entries.Should().OnlyContain(e => e.StreamIndex == 2);
            index.Index.Entries[0].PresentationTime.Should().Be(-3000);

            // What FFME asks: the last keyframe at or before its target, sought by the time the entry carries.
            var found = index.Index.Find(TimeSpan.FromSeconds(3.9))!;
            found.StartTime.Should().Be(TimeSpan.FromSeconds(2));
            found.PresentationTime.Should().Be(168000);
            found.DecodingTime.Should().Be(168000);
            index.Index.Find(TimeSpan.FromSeconds(9))!.PresentationTime.Should().Be(351000);

            index.ReadFromStart(true);
            index.Index.Entries.Should().ContainSingle().Which.StartTime.Should().Be(TimeSpan.Zero);

            index.ReadFromStart(false);
            index.Index.Entries.Should().HaveCount(3);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = before;
        }
    }

    [Fact]
    public void Keyframes_that_arrive_while_the_index_is_on_wait_for_it_to_be_switched_off()
    {
        var index = new HeadSeekIndex(0);
        index.ReadFromStart(true);

        index.UseKeyframes(new[] { new KeyframeSeekPoint(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1.9)) });
        index.Index.Entries.Should().ContainSingle().Which.StartTime.Should().Be(TimeSpan.Zero);

        index.ReadFromStart(false);
        index.Index.Entries.Should().ContainSingle().Which.StartTime.Should().Be(TimeSpan.FromSeconds(2));
    }
}
