using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-223 (G-059, SPEC-011 I164) - a Bulk Cut row in Exact mode whose intro lands behind a keyframe that is not an IDR (an open-GOP
/// H.264 file) is honest BEFORE Run, like the row of a codec Exact cannot cut (T-189): it asks the SAME question the engine falls back on
/// (<see cref="IVideoFrameProbe.IsIdrKeyframeAsync"/>, about the keyframe the head would end on), and while the answer is "not an IDR"
/// it behaves exactly as in Lossless - snap note, snapped cut, snapped chip - and states the reason in the run's own words. The
/// question follows the intro (asked once per keyframe), is not asked where there is no joint, nor for a source that is not H.264 (VP9, HEVC),
/// and a row whose probe cannot answer is unchanged.
/// </summary>
public sealed class OpenGopRowTests : IDisposable
{
    private const string Reason = SmartCutEngine.NotAnIdrKeyframeReason;

    private static readonly string Note = $"{BulkTrimEngine.ExactFallbackPrefix} ({Reason}) - cut snapped to the nearest keyframe";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t223-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string MakeVideo(string name)
    {
        Directory.CreateDirectory(_dir);
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "video bytes");
        return p;
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static Task Immediate(TimeSpan _, CancellationToken ct) =>
        ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask;

    private static (BulkCutViewModel Vm, BulkIdrProbe Probe, FakeThumbnailService Thumbs) Build()
    {
        var probe = new BulkIdrProbe();
        var thumbs = new FakeThumbnailService { ThumbnailFactory = (_, time, _) => $"frame-{time.TotalSeconds}.jpg" };
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), thumbs, new FakeSettings(), new FakeBulkTrimEngine(),
            thumbnailDebounce: TimeSpan.FromMilliseconds(1), thumbnailDelay: Immediate);
        vm.LookupFileHolders = _ => Array.Empty<string>();
        return (vm, probe, thumbs);
    }

    private static async Task<BulkItemViewModel> AddAsync(BulkCutViewModel vm, BulkIdrProbe probe, string path, string videoCodec = "h264")
    {
        probe.Inner.SetUniform(path, S(60), 2);
        probe.Inner.SetCodecs(path, videoCodec);
        await vm.AddFilesAsync(new[] { path });
        var row = vm.Items.Single(i => i.Path == path);
        await row.CurrentScanTask;
        return row;
    }

    // T-231: awaited, not blocked on - every test here is async and installs no pump. The 30 s is a deadlock guard (T-137): a grab
    // that never completes fails the test with a TimeoutException.
    private static Task SettleAsync(BulkItemViewModel row) =>
        row.InFlightGrabs.WaitAsync(TimeSpan.FromSeconds(30));

    // serves-spec: SPEC-011#I164 / SPEC-001#I70 - the row of an open-GOP file in Exact: the keyframe its head ends on (4 s) is not an
    // IDR, so it shows the snapped cut, is judged on it, and states the reason before Run in the run's own words.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AnOpenGopRowInExact_ShowsTheSnappedCut_AndTheReason_BeforeRun()
    {
        var (vm, probe, thumbs) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = false;
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));

        row.IntroEnd.Requested = S(3.4);
        await SettleAsync(row);

        probe.Asked.Should().Equal(new[] { S(4) }, "asked about the keyframe the head ends on, once");
        row.KeyframeKindReason.Should().Be(Reason);
        row.ExactCutApplies.Should().BeFalse();
        row.IntroEnd.Snapped.Should().Be(S(4), "3.4 snaps to the 4 s keyframe on the 2 s grid");
        row.IntroEnd.HasSnapNote.Should().BeTrue("the run cuts at the keyframe, so the row says so");
        row.KeptDuration.Should().Be(S(56), "eligibility and the kept length come from Snapped: 60 - 4");
        row.Warning.Should().Contain(Note, "the reason is stated before Run, in the run's own words");
        thumbs.Requests.Where(r => r.InputPath == row.Path).Select(r => r.Time).Last()
            .Should().Be(S(4), "the chip shows the frame the run cuts at");
    }

    // serves-spec: SPEC-011#I164 / SPEC-001#I46 - a Matroska row asks the run's own checks before Run (T-352), whatever its
    // codec and for an end trim too: a seek index that does not land where the cut needs it, a next GOP that is open, and the
    // keyframe the head ends on. It keeps the Exact cut only when the run would.
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData("h264", 3.4, null, "good", null)]
    [InlineData("vp9", 3.4, null, "good", null)]
    [InlineData("h264", 3.4, null, "index", "index")]
    [InlineData("vp9", 3.4, null, "index", "index")]
    [InlineData("h264", 4.0, 7.3, "index", "index")]     // an end trim
    [InlineData("h264", 3.4, null, "head", "keyframe")]  // the keyframe the head ends on is not an IDR
    [InlineData("h264", 4.0, 7.3, "next", "keyframe")]   // the end trim's next GOP is open
    [InlineData("hevc", 3.4, null, "good", null)]
    [InlineData("hevc", 3.4, null, "head", null)]        // an HEVC head may end on any keyframe (T-201)
    [InlineData("hevc", 4.0, 7.3, "next", "keyframe")]
    [InlineData("vp9", 4.0, 7.3, "next", null)]          // VP9 has no open GOP
    public async Task AMatroskaRow_SaysBeforeRunWhatTheRunWouldSay(string codec, double intro, double? outro, string fault, string? expected)
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        if (fault == "index")
        {
            probe.Landing = _ => null; // the first packet after the seek is no keyframe
        }
        else if (fault is "head" or "next")
        {
            probe.Answers[fault == "head" ? S(4) : S(8)] = false;
        }

        var path = MakeVideo("camera.mkv");
        probe.Inner.SetContainer(path, "matroska,webm");
        var row = await AddAsync(vm, probe, path, codec);

        row.IntroEnd.Requested = S(intro);
        if (outro is { } end)
        {
            row.AddOutro(S(end));
        }

        await SettleAsync(row);

        row.KeyframeKindReason.Should().Be(expected switch
        {
            "index" => SmartCutEngine.SeekIndexReason,
            "keyframe" => Reason,
            _ => null,
        });
        row.ExactCutApplies.Should().Be(expected is null);
    }

    // serves-spec: SPEC-011#I164 - two intros in one GOP can get two answers, since the run's frame snap depends on the exact
    // start: the row asks each, and never shows one intro's answer for another.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AMatroskaRow_AsksAgainForAnotherIntroInTheSameGop()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Landing = aim => aim == S(3.4) ? null : aim;
        var path = MakeVideo("camera.mkv");
        probe.Inner.SetContainer(path, "matroska,webm");
        var row = await AddAsync(vm, probe, path);

        row.IntroEnd.Requested = S(2.6);
        await SettleAsync(row);
        row.KeyframeKindReason.Should().BeNull();

        row.IntroEnd.Requested = S(3.4);
        await SettleAsync(row);
        row.KeyframeKindReason.Should().Be(SmartCutEngine.SeekIndexReason);
    }

    // serves-spec: SPEC-011#I164 - an IDR keyframe: the row is the Exact row it always was.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AClosedGopRowInExact_IsUnchanged()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));

        row.IntroEnd.Requested = S(3.4);
        await SettleAsync(row);

        probe.Asked.Should().Equal(new[] { S(4) });
        row.KeyframeKindReason.Should().BeNull();
        row.ExactCutApplies.Should().BeTrue();
        row.KeptDuration.Should().Be(S(60) - S(3.4), "an Exact row keeps the requested cut");
        row.Warning.Should().NotContain(Reason);
    }

    // serves-spec: SPEC-011#I164 - the reason follows the intro: it goes when the intro moves to a GOP whose keyframe is an IDR, and
    // comes back with it; each keyframe is asked once (the answer is kept).
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheReason_FollowsTheIntro_AndEachKeyframeIsAskedOnce()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = false;          // behind this one the file is open-GOP
        probe.Answers[S(8)] = true;           // a forced IDR
        var row = await AddAsync(vm, probe, MakeVideo("mixed.mp4"));

        row.IntroEnd.Requested = S(3.4);
        row.KeyframeKindReason.Should().Be(Reason);
        row.IntroEnd.Requested = S(7.4);
        row.KeyframeKindReason.Should().BeNull("the head of this intro ends on the IDR at 8 s");
        row.ExactCutApplies.Should().BeTrue();
        row.IntroEnd.Requested = S(3.2);
        row.KeyframeKindReason.Should().Be(Reason);

        probe.Asked.Should().Equal(new[] { S(4), S(8) }, "the answer for 4 s was kept when the intro came back to it");
    }

    // serves-spec: SPEC-011#I164 - no joint, no question: an intro on a keyframe is the lossless cut; the question is not asked
    // for it, and not while Exact is off (switching Exact on asks).
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task NoQuestionIsAsked_OnAKeyframe_OrWhileExactIsOff_ButExactSwitchedOnAsks()
    {
        var (vm, probe, _) = Build();
        probe.Answers[S(4)] = false;
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));

        row.IntroEnd.Requested = S(3.4);                 // Lossless: the row is the snapped row already
        row.KeyframeKindReason.Should().BeNull();
        probe.Asked.Should().BeEmpty("Exact is off");

        vm.ExactCut = true;
        probe.Asked.Should().Equal(new[] { S(4) }, "switching Exact on asks about the current intro");
        row.KeyframeKindReason.Should().Be(Reason);

        row.IntroEnd.Requested = S(6);                   // on a keyframe: PureCopy, no joint
        row.KeyframeKindReason.Should().BeNull();
        probe.Asked.Should().Equal(new[] { S(4) }, "nothing to ask where there is no joint");

        vm.ExactCut = false;
        row.IntroEnd.Requested = S(3.4);
        row.KeyframeKindReason.Should().BeNull("Exact is off again: the row is a Lossless row");
    }

    // serves-spec: SPEC-011#I164 - the question is about H.264: a row of another codec is never asked.
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData("vp9")]
    [InlineData("hevc")] // T-201
    public async Task ARowThatIsNotH264_IsNeverAsked(string codec)
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = false;
        var row = await AddAsync(vm, probe, MakeVideo("old.mp4"), videoCodec: codec);

        row.IntroEnd.Requested = S(3.4);

        probe.Asked.Should().BeEmpty();
        row.KeyframeKindReason.Should().BeNull();
        row.ExactCutApplies.Should().BeTrue();
    }

    // serves-spec: SPEC-011#I164 - a probe that cannot say (null) or that throws is "not provably an IDR", the engine's rule: the
    // row states the reason; and until the answer comes the row reads exactly as before.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ARowWhoseProbeCannotSay_StatesTheReason_AndUntilTheAnswerComesReadsAsBefore()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = null;
        probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));

        row.IntroEnd.Requested = S(3.4);

        row.KeyframeKindReason.Should().BeNull("the answer has not come yet");
        row.ExactCutApplies.Should().BeTrue();

        probe.Gate.SetResult();
        await WaitForAsync(() => row.KeyframeKindReason is not null);
        row.KeyframeKindReason.Should().Be(Reason);
        row.ExactCutApplies.Should().BeFalse();
    }

    // serves-spec: SPEC-011#I164 - a removed row drops the answer that was on its way (no change after Remove / Clear).
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AnAnswerThatArrivesAfterTheRowWasCancelled_ChangesNothing()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = false;
        probe.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));
        row.IntroEnd.Requested = S(3.4);

        row.CancelScan();
        probe.Gate.TrySetResult();
        await Task.Delay(50);

        row.KeyframeKindReason.Should().BeNull();
        row.ExactCutApplies.Should().BeTrue();
    }

    // serves-spec: SPEC-011#I164 - review finding: a crossed range (the outro at or before the intro) is hopeless before any snap, and
    // the drag that crosses it passes through the row on every move. It must not throw (the planner refuses a range that ends before
    // it starts): not when the intro is dragged past the outro in Exact, not when Exact is switched on with the range already crossed.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ACrossedRange_IsNotAskedAndNeverThrows()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = false;
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));
        row.AddOutro(S(10));

        var drag = () => row.IntroEnd.Requested = S(12);
        drag.Should().NotThrow("the intro dragged past the outro is a hopeless range, not an error");
        row.KeyframeKindReason.Should().BeNull();
        probe.Asked.Should().BeEmpty();

        vm.ExactCut = false;
        var switchOn = () => vm.ExactCut = true;
        switchOn.Should().NotThrow("Exact switched on with the range already crossed");
        row.KeyframeKindReason.Should().BeNull();
    }

    // serves-spec: SPEC-011#I164 - review finding: the outro is an input of the question (the engine plans with it as the cut's end).
    // An outro that ends the range before the keyframe removes the joint, so the reason goes; clearing it brings the joint back, and
    // the row asks then.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AddingAnOutro_ThatRemovesTheJoint_ClearsTheReason_AndClearingItAsksAgain()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = false;
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));
        row.IntroEnd.Requested = S(3.4);
        row.KeyframeKindReason.Should().Be(Reason);

        row.AddOutro(S(3.9)); // the cut ends before the 4 s keyframe: the head is the whole output, no joint
        row.KeyframeKindReason.Should().BeNull("with the outro there is no copied part behind a keyframe");
        row.ExactCutApplies.Should().BeTrue();

        row.ClearOutro();
        row.KeyframeKindReason.Should().Be(Reason, "the joint is back");
    }

    // serves-spec: SPEC-011#I164 - the same with a keyframe that was never asked about: clearing the outro asks.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ClearingTheOutro_ThatHidAJoint_AsksTheQuestion()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = false;
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));
        row.AddOutro(S(3.9));
        row.IntroEnd.Requested = S(3.4);
        probe.Asked.Should().BeEmpty("no joint while the outro ends the range first");

        row.ClearOutro();

        probe.Asked.Should().Equal(new[] { S(4) });
        row.KeyframeKindReason.Should().Be(Reason);
    }

    // serves-spec: SPEC-011#I164 - review finding: a probe that could not say is not remembered for good. The row states the reason
    // (the engine's rule) and asks again once the intro has been to another keyframe and come back.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AnAnswerOfNull_IsAskedAgain_AfterTheIntroMovedAwayAndBack()
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        probe.Answers[S(4)] = null;
        var row = await AddAsync(vm, probe, MakeVideo("camera.mp4"));

        row.IntroEnd.Requested = S(3.4);
        row.KeyframeKindReason.Should().Be(Reason, "the probe could not say");
        row.IntroEnd.Requested = S(3.2);
        probe.Asked.Should().Equal(new[] { S(4) }, "the same keyframe is not asked again at once");

        row.IntroEnd.Requested = S(7.4); // another keyframe (8 s: an IDR)
        row.KeyframeKindReason.Should().BeNull();
        probe.Answers[S(4)] = true;      // the failure was transient
        row.IntroEnd.Requested = S(3.4);

        probe.Asked.Should().Equal(new[] { S(4), S(8), S(4) });
        row.KeyframeKindReason.Should().BeNull("the second answer is an IDR");
    }

    // serves-spec: SPEC-011#I164 / SPEC-001#I71 - T-345: a source with two video tracks, of any codec, is not re-encoded. The
    // row says so before Run while the cut would re-encode, without asking the probe about the keyframe, and drops the reason
    // when the intro sits on a keyframe (an end trim, which stays exact).
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData("h264")]
    [InlineData("vp9")]
    public async Task ARowWithTwoVideoTracks_StatesTheReason_WhileTheCutWouldReencode(string codec)
    {
        var (vm, probe, _) = Build();
        vm.ExactCut = true;
        var path = MakeVideo("dual.mp4");
        probe.Inner.SetUniform(path, S(60), 2);
        probe.Inner.StreamsByPath[path] = (
            new[]
            {
                new StreamInfo(0, codec, "video", 1920, 1080, "yuv420p", null, null, "1/30"),
                new StreamInfo(1, codec, "video", 640, 480, "yuv420p", null, null, "1/30"),
            },
            new[] { new StreamInfo(2, "aac", "audio", null, null, null, 48000, 2, "1/48000") });
        await vm.AddFilesAsync(new[] { path });
        var row = vm.Items.Single(i => i.Path == path);
        await row.CurrentScanTask;

        row.IntroEnd.Requested = S(3.4);
        await SettleAsync(row);

        row.KeyframeKindReason.Should().Be(SmartCutArgsBuilder.ManyVideoTracksReason);
        row.ExactCutApplies.Should().BeFalse();
        row.Warning.Should().Contain(
            $"{BulkTrimEngine.ExactFallbackPrefix} ({SmartCutArgsBuilder.ManyVideoTracksReason}) - cut snapped to the nearest keyframe");
        probe.Asked.Should().BeEmpty("no keyframe question for a cut that is refused");

        row.IntroEnd.Requested = S(6);

        row.KeyframeKindReason.Should().BeNull("on a keyframe nothing is re-encoded");
        row.ExactCutApplies.Should().BeTrue();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(10);
        }
    }
}
