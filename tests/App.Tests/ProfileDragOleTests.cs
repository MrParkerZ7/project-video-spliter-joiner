using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-316 (D3) — a chip's drag through WPF's own OLE drop target, over the real view in a real (off-screen) window, so the
/// event routing is WPF's and not a test's: who answers over the bar, who refuses elsewhere, and that a file drag keeps
/// its old answer. No pointer and no drag source are needed: the four IOleDropTarget calls are made directly.
///
/// <para>One collection with <see cref="DroppedFileFeedbackTests"/>: a file drag writes to <see cref="DropDiagnostics"/>,
/// whose folder is process-wide.</para>
/// </summary>
[Collection("DropDiagnostics")]
public sealed class ProfileDragOleTests : IDisposable
{
    private const int None = 0;
    private const int Copy = 1;
    private const int Move = 2;

    private readonly string _logs = Path.Combine(Path.GetTempPath(), "vsj-t316-ole-" + Guid.NewGuid().ToString("N"));

    public ProfileDragOleTests() => DropDiagnostics.LogDirectory = _logs;

    public void Dispose()
    {
        DropDiagnostics.ResetLogDirectory();
        try { Directory.Delete(_logs, recursive: true); } catch { /* best-effort */ }
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AProfileDrag_IsTakenByTheBar_RefusedEverywhereElse_AndMovesOnTheDrop()
    {
        StaViewHarness.OnSta(() => InWindow((view, vm) =>
        {
            var bar = ProfileBarRig.BarOf(view);
            var elsewhere = StaViewHarness.Find<FrameworkElement>(view, "ProfileActions")!;
            var first = Chip(bar, 0);
            var second = Chip(bar, 1);
            var drag = new OleDrag(view, new DataObject(typeof(CutProfile), vm.Profiles[2]), allowed: Move);

            drag.Over(second, LeftQuarter(second)).Should().Be(Move, "entering the bar");
            drag.Over(first, LeftQuarter(first)).Should().Be(Move, "another chip");
            drag.Over(first, LeftQuarter(first)).Should().Be(Move, "resting on it");
            BulkCutView.GetProfileDropMarker(first).Should().Be(MarkSide.Before, "the drop would land before the first chip");

            drag.Over(elsewhere, new Point(2, 2)).Should().Be(None, "the first answer on a new element outside the bar");
            BulkCutView.GetProfileDropMarker(first).Should().Be(MarkSide.None, "the mark goes when the pointer leaves");
            drag.Over(elsewhere, new Point(2, 2)).Should().Be(None, "and while it rests there");
            StaViewHarness.Find<FrameworkElement>(view, "DropHighlight")!.Visibility.Should().Be(Visibility.Collapsed);

            drag.Over(first, LeftQuarter(first)).Should().Be(Move, "back over the bar");
            drag.Drop(first, LeftQuarter(first)).Should().Be(Move);

            vm.Profiles.Select(p => p.Name).Should().Equal("Gamma the third one", "Alpha", "Beta season", "Delta");
            view.UpdateLayout();
            Enumerable.Range(0, 4).Select(i => BulkCutView.GetProfileDropMarker(Chip(bar, i)))
                .Should().OnlyContain(side => side == MarkSide.None, "no mark is left after a drop");
        }));
    }

    /// <summary>A drop on the chip's own place shows no mark and changes nothing.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AProfileDraggedOntoItself_ShowsNoMark_AndChangesNothing()
    {
        StaViewHarness.OnSta(() => InWindow((view, vm) =>
        {
            var bar = ProfileBarRig.BarOf(view);
            var own = Chip(bar, 1);
            var drag = new OleDrag(view, new DataObject(typeof(CutProfile), vm.Profiles[1]), allowed: Move);

            drag.Over(own, LeftQuarter(own));
            drag.Over(own, LeftQuarter(own)).Should().Be(Move, "the bar still takes the drag");
            Enumerable.Range(0, 4).Select(i => BulkCutView.GetProfileDropMarker(Chip(bar, i)))
                .Should().OnlyContain(side => side == MarkSide.None);
            drag.Drop(own, LeftQuarter(own));

            vm.Profiles.Select(p => p.Name).Should().Equal("Alpha", "Beta season", "Gamma the third one", "Delta");
        }));
    }

    /// <summary>The bar's handlers ignore everything but a profile, so a video dragged over the chips is still added.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AFileDragOverTheBar_KeepsTheScreensAnswer_AndTheScrim()
    {
        StaViewHarness.OnSta(() => InWindow((view, vm) =>
        {
            var chip = Chip(ProfileBarRig.BarOf(view), 0);
            var data = new DataObject(DataFormats.FileDrop, new[] { Path.Combine(_logs, "no-such-video.mp4") });
            var drag = new OleDrag(view, data, allowed: Copy | Move);

            drag.Over(chip, LeftQuarter(chip)); // the DragEnter call, which the screen never answered for files
            drag.Over(chip, LeftQuarter(chip)).Should().Be(Copy);

            StaViewHarness.Find<FrameworkElement>(view, "DropHighlight")!.Visibility.Should().Be(Visibility.Visible);
            BulkCutView.GetProfileDropMarker(chip).Should().Be(MarkSide.None);
        }));
    }

    /// <summary>OLE raises DragOver far faster than the bar should move: one step per 50 ms of the clock, both ways.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ADragHeldAtAnEdge_ScrollsTheBar_OneStepAtATime()
    {
        var names = Enumerable.Range(1, 40).Select(i => $"P{i:00} season opener").ToArray();
        StaViewHarness.OnSta(() => InWindow(names, (view, vm) =>
        {
            var bar = ProfileBarRig.BarOf(view);
            var viewer = StaViewHarness.Descendants<ScrollViewer>(bar).First();
            long now = 1000;
            view.DragClock = () => now;
            var drag = new OleDrag(view, new DataObject(typeof(CutProfile), vm.Profiles[0]), allowed: Move);
            var bottom = new Point(20, bar.ActualHeight - 4);
            var top = new Point(20, 3);

            for (var i = 0; i < 6; i++)
            {
                drag.Over(bar, bottom);
            }

            viewer.VerticalOffset.Should().Be(12, "the clock has not moved: one step");
            now += 50;
            drag.Over(bar, bottom);
            viewer.VerticalOffset.Should().Be(24);
            now += 50;
            drag.Over(bar, top);
            viewer.VerticalOffset.Should().Be(12);
        }));
    }

    /// <summary>
    /// T-316 (D6) under T-318's scrolling header: a short window shows only the top of the bar, so the edges that scroll are
    /// the visible ones, and the header moves until the bar's hidden part is in sight.
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void WhereTheHeaderCutsTheBarOff_ADragStillReachesTheLastAndTheFirstChip()
    {
        var names = Enumerable.Range(1, 40).Select(i => $"P{i:00} season opener").ToArray();
        var shortest = new Size(942, 498); // the view inside a 960 x 620 window
        StaViewHarness.OnSta(() => InWindow(names, shortest, (view, vm) =>
        {
            var bar = ProfileBarRig.BarOf(view);
            var header = StaViewHarness.Find<ScrollViewer>(view, "HeaderScroller")!;
            var viewer = StaViewHarness.Descendants<ScrollViewer>(bar).First();
            Rect InHeader(FrameworkElement e) => e.TransformToAncestor(header).TransformBounds(new Rect(e.RenderSize));
            InHeader(bar).Bottom.Should().BeGreaterThan(header.ViewportHeight + 12, "precondition: the bar's bottom is cut off");
            var x = InHeader(bar).Left + 20;
            long now = 1000;
            view.DragClock = () => now;
            var drag = new OleDrag(view, new DataObject(typeof(CutProfile), vm.Profiles[0]), allowed: Move);

            void Hold(double y)
            {
                for (var i = 0; i < 80; i++)
                {
                    now += 50;
                    drag.Over(header, new Point(x, y));
                    view.UpdateLayout();
                }
            }

            Hold(header.ViewportHeight - 4);

            viewer.VerticalOffset.Should().Be(viewer.ScrollableHeight, "the bar is at its end");
            var last = InHeader(Chip(bar, 39));
            last.Bottom.Should().BeLessThanOrEqualTo(header.ViewportHeight + 0.5, "and its last chip is in sight");

            header.ScrollToVerticalOffset(header.ScrollableHeight);
            view.UpdateLayout();
            InHeader(bar).Top.Should().BeLessThan(-12, "precondition: now the bar's top is cut off");

            Hold(4);

            viewer.VerticalOffset.Should().Be(0, "the bar is at its start");
            InHeader(Chip(bar, 0)).Top.Should().BeGreaterThanOrEqualTo(-0.5, "and its first chip is in sight");
        }));
    }

    /// <summary>At the end of a wrapped row the mark is on that row's last chip, not before the next row's first.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void PointingAfterARowsLastChip_MarksThatChipsTrailingEdge()
    {
        var names = Enumerable.Range(1, 12).Select(i => $"P{i:00} season opener").ToArray();
        StaViewHarness.OnSta(() => InWindow(names, (view, vm) =>
        {
            var bar = ProfileBarRig.BarOf(view);
            var bounds = BulkCutView.ChipBounds(bar);
            var k = bounds.Count(b => Math.Abs(b.Top - bounds[0].Top) <= 1);
            k.Should().BeInRange(3, 11, "precondition: the bar has wrapped");
            var drag = new OleDrag(view, new DataObject(typeof(CutProfile), vm.Profiles[1]), allowed: Move);
            var blank = new Point(bar.ActualWidth - 3, bounds[0].Top + 10);

            drag.Over(bar, blank);
            drag.Over(bar, blank);

            BulkCutView.GetProfileDropMarker(Chip(bar, k - 1)).Should().Be(MarkSide.After);
            BulkCutView.GetProfileDropMarker(Chip(bar, k)).Should().Be(MarkSide.None);
        }));
    }

    /// <summary>A reorder must not leave the arrow keys dead: the keyboard goes back to the selected chip.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AfterADrop_TheKeyboardStaysOnTheSelectedChip()
    {
        StaViewHarness.OnSta(() => InWindow((view, vm) =>
        {
            var bar = ProfileBarRig.BarOf(view);
            vm.SelectedProfile = vm.Profiles[2];
            view.UpdateLayout();
            var chip = Chip(bar, 2);
            chip.Focusable.Should().BeTrue("precondition: a chip that cannot take focus would skip the check below");
            if (!chip.Focus() || !chip.IsKeyboardFocused)
            {
                return; // no window here can take the keyboard (a runner with no foreground): nothing to observe
            }

            var drag = new OleDrag(view, new DataObject(typeof(CutProfile), vm.Profiles[2]), allowed: Move);
            var first = Chip(bar, 0);
            drag.Over(first, LeftQuarter(first));
            drag.Drop(first, LeftQuarter(first));
            view.UpdateLayout();

            vm.Profiles[0].Name.Should().Be("Gamma the third one", "precondition: it moved");
            Chip(bar, 0).IsKeyboardFocused.Should().BeTrue();
        }));
    }

    // ---- plumbing -----------------------------------------------------------------------------------

    private static ListBoxItem Chip(ListBox bar, int index) => (ListBoxItem)bar.ItemContainerGenerator.ContainerFromIndex(index);

    private static Point LeftQuarter(FrameworkElement chip) => new(chip.ActualWidth / 4, chip.ActualHeight / 2);

    private static void InWindow(Action<BulkCutView, BulkCutViewModel> body)
        => InWindow(new[] { "Alpha", "Beta season", "Gamma the third one", "Delta" }, body);

    private static void InWindow(string[] names, Action<BulkCutView, BulkCutViewModel> body)
        => InWindow(names, new Size(1280, 800), body);

    private static void InWindow(string[] names, Size size, Action<BulkCutView, BulkCutViewModel> body)
    {
        var (view, vm, _) = ProfileBarRig.BuildViewWithProfiles(names);
        var window = new Window
        {
            Content = view,
            Width = size.Width,
            Height = size.Height,
            Left = -3000,
            Top = -3000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
        };

        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background); // the first layout pass
            ProfileBarRig.BarOf(view).Should().NotBeNull("precondition: the window laid the view out");
            body(view, vm);
        }
        finally
        {
            window.Close();
        }
    }
}
