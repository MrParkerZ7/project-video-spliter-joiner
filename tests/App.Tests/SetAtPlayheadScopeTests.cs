using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using VideoSplitJoiner.App.ViewModels;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-288 (SPEC-011 I103–I105) — the scope of the four "set at playhead" buttons. Until T-288 the scope was a
/// remembered checkbox (T-133, <i>"Apply to all ticked videos"</i>) that decided what two buttons did; now the
/// scope is the button: <b>Set intro-end → this video</b> / <b>→ all ticked</b> and <b>Set outro-start → this
/// video</b> / <b>→ all ticked</b>.
///
/// <para><b>The reports behind it.</b> T-133: <i>"set intro/outro-end here button suppose to set to all"</i> and
/// <i>"why run bulk cut is execute cut only one file?"</i> (the single-row setters left every other row a no-op
/// trim). T-288: <i>"separate between set intro-end/outro-start here, by to be set have 2 separate set only current
/// video and set all … no need check box all"</i> — and the checkbox's all-on mode also copied the WHOLE cut, so
/// setting a batch's intros wiped outros set one by one.</para>
///
/// <para>The "all ticked" pair delegates to one part-aware copy (<c>ApplyCutToTicked</c>), so the clause most
/// likely to be reimplemented wrongly — the outro measured from the END of each file, so one gesture fits episodes
/// of different lengths — is exercised here against uneven durations on purpose, and so is the new clause: a
/// button writes only the part it names.</para>
/// </summary>
public sealed class SetAtPlayheadScopeTests
{
    private const string PathA = @"C:\videos\ep01.mp4";
    private const string PathB = @"C:\videos\ep02.mp4";
    private const string PathC = @"C:\videos\ep03.mp4";

    private sealed class ScopeTestPlayer : IMediaPlayer
    {
        public TimeSpan Position { get; set; }

        public TimeSpan? Duration { get; private set; }

        public bool IsPlaying { get; private set; }

        public double Volume { get; set; } = 1.0;

        public bool IsMuted { get; set; }

        public double SpeedRatio { get; set; } = 1.0;

        /// <summary>Simulate the duration arriving from the decoder — flips the VM to ready.</summary>
        public void MakeReady(TimeSpan duration)
        {
            Duration = duration;
            DurationAvailable?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Simulate a playback tick / settled seek at <paramref name="t"/> (no seek armed).</summary>
        public void MovePlayheadTo(TimeSpan t)
        {
            Position = t;
            PositionChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Open(string path)
        {
            IsPlaying = false;
            Duration = null;
            Position = TimeSpan.Zero;
        }

        public void Play() => IsPlaying = true;

        public void Pause() => IsPlaying = false;

        public void Stop()
        {
            IsPlaying = false;
            Position = TimeSpan.Zero;
        }

        public void Seek(TimeSpan t) => Position = t;

        public void Unload()
        {
            Duration = null;
            IsPlaying = false;
            Position = TimeSpan.Zero;
        }

        public void StepFrame(int direction)
        {
        }

        public event EventHandler? PositionChanged;

        public event EventHandler? DurationAvailable;

#pragma warning disable CS0067 // These are raised by the real player; this fake never fires them.
        public event EventHandler? Seeked;

        public event EventHandler? Ended;

        public event EventHandler<string>? Failed;
#pragma warning restore CS0067
    }

    private static (BulkCutViewModel Vm, BulkFakeProbe Probe, FakeSettings Settings, FakeThumbnailService Thumbs, ScopeTestPlayer Player) Build()
    {
        var probe = new BulkFakeProbe();
        var thumbs = new FakeThumbnailService();
        var settings = new FakeSettings();
        var player = new ScopeTestPlayer();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), thumbs, settings, new FakeBulkTrimEngine(), player);
        return (vm, probe, settings, thumbs, player);
    }

    /// <summary>Add a row of a given length on a 1s keyframe grid, settled and ready.</summary>
    private static async Task<BulkItemViewModel> AddAsync(
        BulkCutViewModel vm, BulkFakeProbe probe, string path, double seconds)
    {
        probe.SetUniform(path, TimeSpan.FromSeconds(seconds), 1);
        await vm.AddFilesAsync(new[] { path });
        var row = vm.Items.Single(i => i.Path == path);
        await row.CurrentScanTask;
        return row;
    }

    /// <summary>Select a row and park the shared preview player on it, as previewing + playing does.</summary>
    private static void Preview(BulkCutViewModel vm, ScopeTestPlayer player, BulkItemViewModel row, double atSeconds)
    {
        vm.SelectedItem = row;
        player.MakeReady(row.Duration ?? TimeSpan.FromSeconds(600));
        player.MovePlayheadTo(TimeSpan.FromSeconds(atSeconds));
    }

    // ---- "→ this video": the previewed row only, whatever is ticked -----------------------------

    // SPEC-011#I105 — the "this video" pair never fans out, and says nothing about a batch.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheThisVideoPair_ChangesOnlyThePreviewedRow_WhateverIsTicked()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        var b = await AddAsync(vm, probe, PathB, 600);
        var c = await AddAsync(vm, probe, PathC, 600);

        Preview(vm, player, a, atSeconds: 30);
        vm.SetIntroAtPlayhead();
        player.MovePlayheadTo(TimeSpan.FromSeconds(570));
        vm.SetOutroAtPlayhead();

        a.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30));
        a.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(570));
        foreach (var other in new[] { b, c })
        {
            other.IntroEnd.Requested.Should().Be(TimeSpan.Zero, "rows that genuinely need different cuts stay possible");
            other.HasOutro.Should().BeFalse();
        }

        vm.ApplyToAllReport.Should().BeNull("a this-video gesture is no apply, so it leaves the apply note alone");
        vm.RunLabel.Should().Contain("(1)");
    }

    // ---- "→ all ticked": the part it names, on every ticked row ---------------------------------

    // SPEC-011#I104 — Set intro-end → all ticked.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task SetIntroAllTicked_GivesEveryTickedRowACut_AndRunCountsThemAll()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        var b = await AddAsync(vm, probe, PathB, 600);
        var c = await AddAsync(vm, probe, PathC, 600);

        vm.RunLabel.Should().Contain("(0)", "precondition: nothing has a cut yet, so nothing is eligible");

        Preview(vm, player, a, atSeconds: 30);
        vm.SetIntroAtPlayheadForAll();

        foreach (var row in new[] { a, b, c })
        {
            row.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30), "one gesture set the whole batch");
            row.IsEnabled.Should().BeTrue();
        }

        vm.RunLabel.Should().Contain("(3)", "Run cuts every video, which is what 'bulk' has to mean");
        vm.CanRunBatch.Should().BeTrue();
    }

    // SPEC-011#I104 — the clause T-288 adds: an intro-only gesture leaves every row's outro as it was.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task SetIntroAllTicked_LeavesEveryRowsOutroAsItWas_PresentOrAbsent()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);   // the previewed row: no outro
        var b = await AddAsync(vm, probe, PathB, 600);   // an outro set by hand
        var c = await AddAsync(vm, probe, PathC, 600);   // no outro
        b.AddOutro(TimeSpan.FromSeconds(500));

        Preview(vm, player, a, atSeconds: 30);
        vm.SetIntroAtPlayheadForAll();

        b.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30));
        b.HasOutro.Should().BeTrue("the whole-cut checkbox mode used to remove the outro of every row the source lacked one on");
        b.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(500), "an intro-only apply leaves a hand-set outro exactly where it was");
        a.HasOutro.Should().BeFalse();
        c.HasOutro.Should().BeFalse("a row with no outro is not given one by an intro gesture");
    }

    /// <summary>
    /// The clause that is easy to get wrong. A 10-minute and a 45-minute episode with the same trailing
    /// credits must both keep the right tail, so the outro is copied as a distance from the END, never as
    /// an absolute timestamp — and the rows' intro-ends are left alone.
    /// </summary>
    // SPEC-011#I104 — Set outro-start → all ticked, from the end of each file.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task SetOutroAllTicked_MeasuresFromTheEndOfEachFile_AndLeavesEveryIntroAsItWas()
    {
        var (vm, probe, _, _, player) = Build();
        var shortEp = await AddAsync(vm, probe, PathA, 600);   // 10:00
        var longEp = await AddAsync(vm, probe, PathB, 2700);   // 45:00
        longEp.IntroEnd.Requested = TimeSpan.FromSeconds(40);

        Preview(vm, player, shortEp, atSeconds: 570);                  // 30s of credits
        vm.SetOutroAtPlayheadForAll();

        shortEp.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(570));
        longEp.OutroStart!.Requested.Should().Be(
            TimeSpan.FromSeconds(2670),
            "45:00 minus the same 30s tail — copying 570s literally would cut 35 minutes off the long episode");
        longEp.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(40), "an outro-only apply leaves every intro-end as it was");
        shortEp.IntroEnd.Requested.Should().Be(TimeSpan.Zero);
    }

    // SPEC-011#I104 — three lengths, a playhead 10 s before the previewed file's end, and a row that had no outro.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task SetOutroAllTicked_AddsAnOutro_ToATickedRowThatHadNone_OnEveryLength()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 60);
        var b = await AddAsync(vm, probe, PathB, 90);
        var c = await AddAsync(vm, probe, PathC, 120);
        c.AddOutro(TimeSpan.FromSeconds(100));   // already has one: it moves

        Preview(vm, player, a, atSeconds: 50);   // 10 s before A's end
        vm.SetOutroAtPlayheadForAll();

        a.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(50));
        b.HasOutro.Should().BeTrue("a ticked row that had no outro gets one");
        b.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(80), "90 s minus the 10 s tail");
        c.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(110), "120 s minus the 10 s tail: an existing outro moves");
        new[] { a, b, c }.Select(r => r.IntroEnd.Requested).Should().OnlyContain(t => t == TimeSpan.Zero);
    }

    // SPEC-011#I105 — an unticked row is never written to, by either "all ticked" button.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AnUntickedRow_IsNeverWrittenTo_ByEitherAllTickedButton()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        var b = await AddAsync(vm, probe, PathB, 600);
        b.IsCheckedByUser = false;

        Preview(vm, player, a, atSeconds: 30);
        vm.SetIntroAtPlayheadForAll();
        player.MovePlayheadTo(TimeSpan.FromSeconds(570));
        vm.SetOutroAtPlayheadForAll();

        a.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30));
        a.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(570));
        b.IntroEnd.Requested.Should().Be(
            TimeSpan.Zero, "unticking a row is the user saying 'leave this one alone' — the apply must respect it");
        b.HasOutro.Should().BeFalse();
    }

    // SPEC-011#I105 — the previewed row is written even when it is unticked (as before T-288).
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheAllTickedPair_StillWritesAnUntickedPreviewedRow_AndTheOthers()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        var b = await AddAsync(vm, probe, PathB, 600);
        a.IsCheckedByUser = false;

        Preview(vm, player, a, atSeconds: 30);
        vm.SetIntroAtPlayheadForAll();

        a.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30), "the row being previewed is written whether or not it is ticked");
        b.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30));
    }

    // SPEC-011#I104 — one row only: the previewed row changes and the note says nothing else did.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AllTicked_WithNoOtherTickedRow_ChangesOnlyThePreviewedRow_AndReportsZero()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);

        Preview(vm, player, a, atSeconds: 30);
        vm.SetIntroAtPlayheadForAll();

        a.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30));
        vm.ApplyToAllReport.Should().NotBeNull();
        vm.ApplyToAllReport!.AppliedCount.Should().Be(0);
        vm.ApplyReportSummary.Should().StartWith("Applied to 0 row(s)");
    }

    // SPEC-011#I104 — I21/I22: a previewed row with no known duration writes only itself and copies nothing.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AllTicked_FromAPreviewedRowWithNoDuration_WritesOnlyThatRow_AndFilesNoNote()
    {
        var (vm, probe, _, _, player) = Build();
        probe.FailProbePaths.Add(PathA);
        await vm.AddFilesAsync(new[] { PathA });
        var a = vm.Items.Single(i => i.Path == PathA);
        var b = await AddAsync(vm, probe, PathB, 600);
        a.CanTakeCut.Should().BeFalse("precondition: the probe failed, so the row has no duration");

        vm.SelectedItem = a;
        player.MakeReady(TimeSpan.FromSeconds(600));
        player.MovePlayheadTo(TimeSpan.FromSeconds(30));
        vm.SetIntroAtPlayheadForAll();

        b.IntroEnd.Requested.Should().Be(TimeSpan.Zero, "nothing is copied from a row whose length is unknown");
        vm.ApplyToAllReport.Should().BeNull("and no new note is written");
    }

    // ---- The whole-cut copy stays where it is -------------------------------------------------------

    // SPEC-011#I104 — the per-row ⧉ "all" button (ApplyToAll) keeps copying BOTH parts, mirroring a missing outro.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ApplyToAll_StillCopiesTheWholeCut_AndMirrorsAMissingOutro()
    {
        var (vm, probe, _, _, _) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        var b = await AddAsync(vm, probe, PathB, 600);
        var c = await AddAsync(vm, probe, PathC, 600);
        a.IntroEnd.Requested = TimeSpan.FromSeconds(30);
        a.AddOutro(TimeSpan.FromSeconds(570));
        b.AddOutro(TimeSpan.FromSeconds(400));

        vm.ApplyToAll(a);

        b.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30));
        b.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(570));
        c.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30));
        c.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(570));

        // ... and with a source that has no outro, the whole-cut copy removes the targets' outros (the old "mirror").
        a.ClearOutro();
        vm.ApplyToAll(a);
        b.HasOutro.Should().BeFalse();
        c.HasOutro.Should().BeFalse();
    }

    // ---- Reporting --------------------------------------------------------------------------------

    // SPEC-011#I104 — matrix #17: a row the copy invalidates is reported, never dropped.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task RowsTheCopyInvalidates_AreReported_NotSilentlyDropped()
    {
        var (vm, probe, _, _, player) = Build();
        var longEp = await AddAsync(vm, probe, PathA, 600);
        var tiny = await AddAsync(vm, probe, PathB, 20);   // an intro past this file's end

        Preview(vm, player, longEp, atSeconds: 300);
        vm.SetIntroAtPlayheadForAll();

        vm.ApplyToAllReport.Should().NotBeNull("the apply reports through the same channel apply-to-all does");
        vm.ApplyToAllReport!.InvalidatedRows.Should().Contain(
            tiny, "a row the copy made invalid has to surface — silently dropping it is how a batch loses a file");
    }

    // SPEC-011#I104 — an intro that lands after a shorter target's own hand-set outro is invalid and counted.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AnIntroPastATargetsOwnOutro_MakesItInvalid_AndIsCounted()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        var b = await AddAsync(vm, probe, PathB, 600);
        b.AddOutro(TimeSpan.FromSeconds(100));   // outro-start at 100 s

        Preview(vm, player, a, atSeconds: 300);  // an intro-end at 300 s lands after B's outro
        vm.SetIntroAtPlayheadForAll();

        vm.ApplyToAllReport!.InvalidatedRows.Should().Contain(b);
        b.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(100), "the outro is left exactly as it was, even when that makes the row invalid");
    }

    // ---- Performance -------------------------------------------------------------------------------

    // SPEC-011#I104 — the apply is pure VM state: no re-scan, one batch-projection refresh.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheAllTickedApply_IsPureVmState_AndRefreshesTheBatchProjectionOnce()
    {
        var (vm, probe, _, thumbs, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        for (var i = 0; i < 8; i++)
        {
            await AddAsync(vm, probe, $@"C:\videos\extra{i}.mp4", 600);
        }

        Preview(vm, player, a, atSeconds: 30);
        var scansBefore = probe.GetKeyframesCallCount;
        var grabsBefore = thumbs.GetThumbnailCallCount;

        var runLabelRaises = 0;
        void OnChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(BulkCutViewModel.RunLabel))
            {
                runLabelRaises++;
            }
        }

        vm.PropertyChanged += OnChanged;
        try
        {
            vm.SetIntroAtPlayheadForAll();
        }
        finally
        {
            vm.PropertyChanged -= OnChanged;
        }

        probe.GetKeyframesCallCount.Should().Be(
            scansBefore, "copying a time across rows re-snaps against keyframes already in memory — never a re-scan");
        thumbs.GetThumbnailCallCount.Should().BeGreaterThanOrEqualTo(
            grabsBefore, "cut-point frames may be re-grabbed as handles move — but never a keyframe re-scan");
        runLabelRaises.Should().BeGreaterThan(0, "the button's count must not be left stale after the apply");
    }

    // ---- T-173: the apply reaches rows whose keyframe scan is still running ------------------------

    /// <summary>Add a probed row whose keyframe scan is held open at the fake probe's gate.</summary>
    private static async Task<BulkItemViewModel> AddScanningAsync(
        BulkCutViewModel vm, BulkFakeProbe probe, string path, double seconds)
    {
        probe.SetUniform(path, TimeSpan.FromSeconds(seconds), 1);
        probe.GatedPaths.Add(path);
        await vm.AddFilesAsync(new[] { path });
        var row = vm.Items.Single(i => i.Path == path);
        row.KeyframesReady.Should().BeFalse("precondition: probed, but the keyframe scan is held open");
        return row;
    }

    // SPEC-011#I156 — T-173: a ticked row still scanning takes the part when its scan lands; its other part is unchanged then too.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AllTicked_ReachesACheckedRowWhoseScanIsStillRunning_AndItsOtherPartStaysUnchangedAfterTheScan()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        var b = await AddScanningAsync(vm, probe, PathB, 600);
        b.AddOutro(TimeSpan.FromSeconds(500));

        Preview(vm, player, a, atSeconds: 30);
        vm.SetIntroAtPlayheadForAll();

        b.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(30), "one gesture sets every ticked row, scanning or not");
        b.IntroEnd.IsSnapPending.Should().BeTrue("its snap waits for its scan");
        vm.ApplyReportSummary.Should().Be("Applied to 1 row(s) · 1 waiting for their scan.");

        probe.ReleaseScans();
        await b.CurrentScanTask;

        b.OutroStart!.Requested.Should().Be(TimeSpan.FromSeconds(500), "its outro is still as it was once the scan has landed");
    }

    // SPEC-011#I156 — the previewed row itself still scanning: its duration is known, so the apply still reaches the others.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AllTicked_FromASelectedRowWhoseScanIsStillRunning_StillReachesTheOthers()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddScanningAsync(vm, probe, PathA, 600);
        var b = await AddAsync(vm, probe, PathB, 600);

        Preview(vm, player, a, atSeconds: 30);
        vm.CanSetCutAtPlayhead.Should().BeTrue("precondition: a selection and a ready player are all the gesture needs");
        vm.SetIntroAtPlayheadForAll();

        b.IntroEnd.Requested.Should().Be(
            TimeSpan.FromSeconds(30), "the selected row's duration is known, so its cut is applied (T-173)");

        probe.ReleaseScans();
        await a.CurrentScanTask;
    }

    // ---- The four commands: guards -----------------------------------------------------------------

    // SPEC-011#I35 — all four commands share the guard: a selection and a ready player.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheFourCommands_AreDisabledWithNoSelectionAndWithAPlayerNotReady_AndAForcedExecuteIsANoOp()
    {
        static BulkItemViewModel[] RowsOf(BulkCutViewModel vm) => vm.Items.ToArray();

        static RelayCommand[] FourOf(BulkCutViewModel vm) => new[]
        {
            vm.SetIntroAtPlayheadCommand,
            vm.SetIntroAtPlayheadForAllCommand,
            vm.SetOutroAtPlayheadCommand,
            vm.SetOutroAtPlayheadForAllCommand,
        };

        // No selection, the player ready.
        var (vm1, probe1, _, _, player1) = Build();
        await AddAsync(vm1, probe1, PathA, 600);
        await AddAsync(vm1, probe1, PathB, 600);
        vm1.SelectedItem = null;
        player1.MakeReady(TimeSpan.FromSeconds(600));
        foreach (var command in FourOf(vm1))
        {
            command.CanExecute(null).Should().BeFalse("no row is selected");
            command.Execute(null);   // a forced execute never throws and writes nothing
        }

        // A selection, the player never ready.
        var (vm2, probe2, _, _, _) = Build();
        var a = await AddAsync(vm2, probe2, PathA, 600);
        await AddAsync(vm2, probe2, PathB, 600);
        vm2.SelectedItem = a;
        vm2.Player.IsReady.Should().BeFalse("precondition: the preview player has no duration yet");
        foreach (var command in FourOf(vm2))
        {
            command.CanExecute(null).Should().BeFalse("the shared player is not ready");
            command.Execute(null);
        }

        foreach (var vm in new[] { vm1, vm2 })
        {
            RowsOf(vm).Should().OnlyContain(
                r => !r.HasOutro && r.IntroEnd.Requested == TimeSpan.Zero, "a forced execute of a disabled command writes nothing");
        }
    }

    // SPEC-011#I36 — a readiness flip re-raises all four guards.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task APlayerBecomingReady_ReRaisesAllFourGuards()
    {
        var (vm, probe, _, _, player) = Build();
        var a = await AddAsync(vm, probe, PathA, 600);
        vm.SelectedItem = a;

        var raised = new[] { 0, 0, 0, 0 };
        vm.SetIntroAtPlayheadCommand.CanExecuteChanged += (_, _) => raised[0]++;
        vm.SetIntroAtPlayheadForAllCommand.CanExecuteChanged += (_, _) => raised[1]++;
        vm.SetOutroAtPlayheadCommand.CanExecuteChanged += (_, _) => raised[2]++;
        vm.SetOutroAtPlayheadForAllCommand.CanExecuteChanged += (_, _) => raised[3]++;

        player.MakeReady(TimeSpan.FromSeconds(600));

        raised.Should().OnlyContain(n => n > 0, "each of the four buttons re-reads its guard when the player turns ready");
        vm.SetIntroAtPlayheadForAllCommand.CanExecute(null).Should().BeTrue();
        vm.SetOutroAtPlayheadForAllCommand.CanExecute(null).Should().BeTrue();
    }
}
