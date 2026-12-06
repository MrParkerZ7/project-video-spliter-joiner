using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-288 (SPEC-011 I178) — a selected row opens with the playhead already on its intro-end. Driven over a
/// <see cref="SeekRecordingPlayer"/> at the <see cref="VideoSplitJoiner.App.Media.IMediaPlayer"/> seam, a gated debounce
/// and a pumpable context (the harness of <see cref="BulkCutViewModelDebouncedPreviewTests"/>, whose helpers moved to
/// <c>BulkTestFakes</c>): the test decides when each debounced open is sent and when the decoder reports ready. The
/// player's own wiring (the late ready of a superseded open, FFME's <c>MediaReady</c>) is pinned in
/// <see cref="MediaOpenGateTests"/> and checked on the running app.
/// </summary>
public sealed class BulkCutSeekOnSelectionTests
{
    private const string PathA = @"C:\videos\a.mp4";
    private const string PathB = @"C:\videos\b.mp4";

    private static (BulkCutViewModel Vm, BulkFakeProbe Probe, SeekRecordingPlayer Player, GatedDelay Delay, PumpContext Pump) Build(
        TimeSpan? readyOnOpen = null)
    {
        var pump = new PumpContext();
        SynchronizationContext.SetSynchronizationContext(pump);

        var probe = new BulkFakeProbe();
        var player = new SeekRecordingPlayer { ReadyOnOpen = readyOnOpen };
        var delay = new GatedDelay();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(),
            new FakeBulkTrimEngine(), player, selectionOpenDelay: delay.Func);
        return (vm, probe, player, delay, pump);
    }

    private static async Task<BulkItemViewModel> AddRowAsync(
        BulkCutViewModel vm, BulkFakeProbe probe, string path, double introSeconds, double durationSeconds = 120)
    {
        probe.SetUniform(path, TimeSpan.FromSeconds(durationSeconds), 2);
        await vm.AddFilesAsync(new[] { path });
        var row = vm.Items.Single(i => i.Path == path);
        await row.CurrentScanTask;
        row.IntroEnd.Requested = TimeSpan.FromSeconds(introSeconds);
        return row;
    }

    /// <summary>Let the settled debounce elapse and the open it was waiting for run.</summary>
    private static void SendTheOpen(GatedDelay delay, PumpContext pump)
    {
        delay.ReleaseAll();
        pump.DrainToEmpty();
    }

    // SPEC-011#I178 — select a row with an intro-end: after the debounce and ready, one Scrub(requested), paused.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ASelectedRow_OpensPaused_WithThePlayheadOnItsRequestedIntroEnd_OnceReady()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 91);   // between keyframes 90 / 92: requested 91, snapped 90
            player.Seeks.Should().BeEmpty("nothing is sought before the player is ready");

            SendTheOpen(delay, pump);
            player.Opened.Should().Equal(PathA);
            player.Seeks.Should().BeEmpty("the open is sent, the decoder has not reported yet");

            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(91) }, "the time in the IN field, not the keyframe it snapped to");
            vm.Player.IsPlaying.Should().BeFalse("selecting never starts playback");
        }
    }

    // SPEC-011#I178 — the seek is sent on the IsReady notification, which comes AFTER the Duration notification and after
    // DurationSeconds (the scrub slider's Maximum) has been announced: a seek sent at the Duration notification would run
    // while that Maximum binding still reads 0, where WPF could clamp the slider's value back (PlayerView.xaml:65-66).
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheSeek_IsSentOnlyOnceTheSlidersMaximumHasBeenAnnounced()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 30);
            var maximumAnnounced = false;
            vm.Player.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PlayerViewModel.DurationSeconds))
                {
                    maximumAnnounced = true;
                }
            };
            var announcedWhenSeekWasSent = false;
            player.OnSeek = _ => announcedWhenSeekWasSent = maximumAnnounced;
            SendTheOpen(delay, pump);

            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().HaveCount(1);
            announcedWhenSeekWasSent.Should().BeTrue("the seek waits for the IsReady notification, not the Duration one");
        }
    }

    // SPEC-011#I178 — a fake that raises ready before Open returns still seeks (the record is set before the open is sent).
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task APlayerThatIsReadyBeforeOpenReturns_StillSeeks()
    {
        var (vm, probe, player, delay, pump) = Build(readyOnOpen: TimeSpan.FromSeconds(120));
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 30);

            SendTheOpen(delay, pump);

            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(30) });
        }
    }

    // SPEC-011#I178 — an intro-end of 0 is "none set": the row opens at 0:00, as before.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ARowWithNoIntroEnd_OpensAtZero_AndIsNotSought()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 0);
            SendTheOpen(delay, pump);

            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().BeEmpty();
            player.Position.Should().Be(TimeSpan.Zero);
        }
    }

    // SPEC-011#I178 — clamped to the opened file's duration, no exception.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AnIntroEndPastTheFilesDuration_IsClampedToIt()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 200, durationSeconds: 60);
            SendTheOpen(delay, pump);

            Action act = () => player.MakeReady(TimeSpan.FromSeconds(60));

            act.Should().NotThrow();
            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(60) });
        }
    }

    // SPEC-011#I178 — once per open: a later duration change (T-284's correction) and a later edit never seek again.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheSeekHappensOncePerOpen_ALaterDurationChange_OrAnEditOfTheIntroEnd_NeverMovesThePlayheadAgain()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            var row = await AddRowAsync(vm, probe, PathA, introSeconds: 30);
            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));
            player.Seeks.Should().HaveCount(1);

            player.MakeReady(TimeSpan.FromSeconds(125));   // the duration corrected after open
            row.IntroEnd.Requested = TimeSpan.FromSeconds(50);   // a button, the IN field or a profile

            player.Seeks.Should().HaveCount(1, "the playhead belongs to the user once the row has opened");
        }
    }

    // SPEC-011#I178 — re-selecting a row after changing its intro-end seeks to the new value.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ReSelectingARow_AfterChangingItsIntroEnd_SeeksToTheNewValue()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            var a = await AddRowAsync(vm, probe, PathA, introSeconds: 20);
            var b = await AddRowAsync(vm, probe, PathB, introSeconds: 40);
            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));

            a.IntroEnd.Requested = TimeSpan.FromSeconds(55);
            vm.SelectedItem = b;
            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));
            vm.SelectedItem = a;
            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().Equal(
                new[] { TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(55) });
        }
    }

    // SPEC-011#I178 — (a) A is open and ready and sought, then B is selected: only B's intro-end on B's own ready.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task SelectingBAfterAIsReady_SeeksAFirst_ThenOnlyBsOwnIntroEndOnBsReady()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 20);
            var b = await AddRowAsync(vm, probe, PathB, introSeconds: 40);
            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));

            vm.SelectedItem = b;
            SendTheOpen(delay, pump);
            player.Opened.Should().Equal(PathA, PathB);
            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(20) }, "B has not reported ready, so nothing of B's is sought yet");
            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40) });
        }
    }

    // SPEC-011#I178 — (b, VM half) A's open is issued, then B is selected: the record names B, A's stale ready seeks nothing,
    // and B's own ready seeks B's intro-end.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ASupersededOpensStaleReady_SeeksNothing_AndTheRecordNamesTheNewerRow()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 20);
            var b = await AddRowAsync(vm, probe, PathB, introSeconds: 40);
            SendTheOpen(delay, pump);                          // A's open is sent
            vm.SelectedItem = b;                               // ... and B is selected before A reported

            player.MakeReady(TimeSpan.FromSeconds(120));       // A's late ready
            player.Seeks.Should().BeEmpty("A's ready is nobody's to seek on once B is selected");

            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));       // B's own ready

            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(40) }, "B's playhead lands on B's intro-end, never A's");
        }
    }

    // SPEC-011#I178 — A then B within the debounce: only B opens and only B is sought.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AThenBWithinTheDebounce_OnlyBOpens_AndOnlyBIsSought()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 20);
            var b = await AddRowAsync(vm, probe, PathB, introSeconds: 40);
            vm.SelectedItem = b;

            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Opened.Should().Equal(PathB);
            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(40) });
        }
    }

    // SPEC-011#I178 — a preview that fails to open: no seek, no exception; the next selection seeks normally.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task APreviewThatFailsToOpen_SeeksNothing_AndTheNextSelectionSeeksNormally()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 20);
            var b = await AddRowAsync(vm, probe, PathB, introSeconds: 40);
            SendTheOpen(delay, pump);

            Action fail = () => player.RaiseFailed("cannot decode");
            fail.Should().NotThrow();
            player.Seeks.Should().BeEmpty();

            vm.SelectedItem = b;
            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(40) });
        }
    }

    // SPEC-011#I178 — the record is cleared by clearing the list: a ready that lands afterwards seeks nothing.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ClearingTheList_ClearsTheRecord()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 20);
            SendTheOpen(delay, pump);

            vm.Clear();
            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().BeEmpty();
        }
    }

    // SPEC-011#I178 — removing the selected row: the neighbour's intro-end is sought, never the removed row's.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task RemovingTheSelectedRow_SeeksTheNeighboursIntroEnd_NeverTheRemovedRows()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            var a = await AddRowAsync(vm, probe, PathA, introSeconds: 20);
            await AddRowAsync(vm, probe, PathB, introSeconds: 40);
            SendTheOpen(delay, pump);                          // A is open (selected)

            vm.RemoveCommand.Execute(a);
            player.MakeReady(TimeSpan.FromSeconds(120));       // A's stale ready, before the neighbour opens
            player.Seeks.Should().BeEmpty("the removed row's ready seeks nothing");

            SendTheOpen(delay, pump);
            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().Equal(new[] { TimeSpan.FromSeconds(40) });
        }
    }

    // SPEC-011#I178 — a run cancels the pending open and with it the record.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ARun_ClearsTheRecord_SoALateReadySeeksNothing()
    {
        var (vm, probe, player, delay, pump) = Build();
        using (pump)
        {
            await AddRowAsync(vm, probe, PathA, introSeconds: 20);
            SendTheOpen(delay, pump);                          // A's open is sent, ready still to come

            await vm.RunBatchAsync();
            player.MakeReady(TimeSpan.FromSeconds(120));

            player.Seeks.Should().BeEmpty("the run took the preview over; the open it interrupted no longer wants a seek");
        }
    }
}
