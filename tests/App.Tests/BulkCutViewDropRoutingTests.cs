using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// D-004 / T-097 — the Bulk Cut drop routing. <see cref="BulkCutView.HandleDroppedFiles"/> is extracted
/// static (like Join/Split) so the video-filter + add-routing is unit-testable without a window: it
/// keeps only known video paths (order preserved), routes them to
/// <see cref="BulkCutViewModel.AddFilesCommand"/>, and is a no-op when nothing survives the filter.
/// (The rows are appended synchronously before the first probe await, so Items reflects them at once.)
/// </summary>
public sealed class BulkCutViewDropRoutingTests
{
    private static BulkCutViewModel BuildVm()
        => new(new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), new FakeBulkTrimEngine());

    [Fact]
    public void HandleDroppedFiles_FiltersNonVideos_AddsOnlyVideosInOrder()
    {
        var vm = BuildVm();
        var dropped = new[] { @"C:\v\a.mp4", @"C:\v\notes.txt", @"C:\v\b.mkv", @"C:\v\cover.jpg" };

        var added = BulkCutView.HandleDroppedFiles(dropped, vm);

        added.Should().Equal(@"C:\v\a.mp4", @"C:\v\b.mkv");
        vm.Items.Select(i => i.FileName).Should().Equal("a.mp4", "b.mkv");
    }

    [Fact]
    public void HandleDroppedFiles_NoVideos_IsANoOp()
    {
        var vm = BuildVm();
        var dropped = new[] { @"C:\v\notes.txt", @"C:\v\cover.jpg" };

        var added = BulkCutView.HandleDroppedFiles(dropped, vm);

        added.Should().BeEmpty();
        vm.Items.Should().BeEmpty();
    }

    [Fact]
    public void HandleDroppedFiles_PreservesFirstSeenOrder_AndDedupes()
    {
        var vm = BuildVm();
        var dropped = new[] { @"C:\v\b.mkv", @"C:\v\a.mp4", @"C:\v\b.mkv" };

        var added = BulkCutView.HandleDroppedFiles(dropped, vm);

        added.Should().Equal(@"C:\v\b.mkv", @"C:\v\a.mp4");
        vm.Items.Select(i => i.FileName).Should().Equal("b.mkv", "a.mp4");
    }

    // ---- T-316: a profile chip's drag -------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void IsProfileDrag_IsTrueForAProfilePayloadOnly()
    {
        StaViewHarness.OnSta(() =>
        {
            var profile = new CutProfile("A", TimeSpan.FromSeconds(1), null);

            BulkCutView.IsProfileDrag(new DataObject(typeof(CutProfile), profile)).Should().BeTrue();
            BulkCutView.IsProfileDrag(new DataObject(DataFormats.FileDrop, new[] { @"C:\v\a.mp4" })).Should().BeFalse();
            BulkCutView.IsProfileDrag(new DataObject("some text")).Should().BeFalse();
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void IsWithin_SaysWhetherTheSourceIsInsideTheBar()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, _, _) = LaidOut(Names(3));
            var bar = ProfileBarRig.BarOf(view);
            var label = StaViewHarness.Descendants<TextBlock>(Chip(bar, 1)).First();
            var footer = StaViewHarness.Find<FrameworkElement>(view, "ProfileActions")!;

            BulkCutView.IsWithin(label, bar).Should().BeTrue();
            BulkCutView.IsWithin(bar, bar).Should().BeTrue();
            BulkCutView.IsWithin(footer, bar).Should().BeFalse();
            BulkCutView.IsWithin(null, bar).Should().BeFalse();
            BulkCutView.IsWithin(new Run("loose"), bar).Should().BeFalse("a source that is no visual is walked, not thrown on");
            var run = new Run("inside");
            var block = new TextBlock(run);
            BulkCutView.IsWithin(run, block).Should().BeTrue("a Run is reached through its logical parent");
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ProfileUnder_FindsTheChipBelowTheSource_AndNothingElse()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, _) = LaidOut(Names(40));
            var bar = ProfileBarRig.BarOf(view);
            var label = StaViewHarness.Descendants<TextBlock>(Chip(bar, 2)).First();
            var scrollbar = StaViewHarness.Descendants<ScrollBar>(bar).First(s => s.Orientation == Orientation.Vertical);

            BulkCutView.ProfileUnder(label).Should().BeSameAs(vm.Profiles[2]);
            BulkCutView.ProfileUnder(Chip(bar, 5)).Should().BeSameAs(vm.Profiles[5]);
            BulkCutView.ProfileUnder(scrollbar).Should().BeNull("the scrollbar is no chip");
            BulkCutView.ProfileUnder(StaViewHarness.Descendants<WrapPanel>(bar).First()).Should().BeNull("nor is the space between");
            BulkCutView.ProfileUnder(bar).Should().BeNull();
            BulkCutView.ProfileUnder(null).Should().BeNull();
            BulkCutView.ProfileUnder(new Run("loose")).Should().BeNull();
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ChipBounds_GivesOneRectanglePerChip_InOrder_RelativeToTheBar()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, _, _) = LaidOut(new[] { "A", "A much longer profile name", "Mid length", "B" });
            var bar = ProfileBarRig.BarOf(view);

            var bounds = BulkCutView.ChipBounds(bar);

            bounds.Should().Equal(Enumerable.Range(0, 4).Select(i =>
            {
                var chip = Chip(bar, i);
                return new Rect(chip.TranslatePoint(new Point(0, 0), bar), new Size(chip.ActualWidth, chip.ActualHeight));
            }));
            bounds[1].Width.Should().BeGreaterThan(bounds[0].Width, "the names differ, so the chips do");
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData("P09", "P03", 0.25, "P01 P02 P09 P03 P04 P05 P06 P07 P08 P10 P11 P12")]
    [InlineData("P02", "P05", 0.75, "P01 P03 P04 P05 P02 P06 P07 P08 P09 P10 P11 P12")]
    public void HandleProfileDrop_MovesTheDraggedProfile_ToTheSideOfTheChipUnderThePointer(
        string dragged, string over, double acrossTheChip, string order)
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, settings) = LaidOut(Names(12));
            var bar = ProfileBarRig.BarOf(view);
            vm.SelectedProfile = vm.Profiles[0];
            var bounds = BulkCutView.ChipBounds(bar);
            bounds.Select(b => b.Top).Distinct().Count().Should().BeGreaterThan(1, "precondition: the bar has wrapped");
            var target = bounds[IndexOf(vm, over)];

            BulkCutView.HandleProfileDrop(
                vm, Named(vm, dragged), bounds, new Point(target.Left + target.Width * acrossTheChip, target.Top + target.Height / 2))
                .Should().BeTrue();

            Order(vm).Should().Equal(order.Split(' '));
            settings.ProfileMoves.Should().Be(1);
            view.UpdateLayout();
            bar.SelectedItem.Should().NotBeNull().And.BeSameAs(vm.SelectedProfile);
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void HandleProfileDrop_InTheBlankAfterARowsLastChip_PutsTheProfileAtTheEndOfThatRow()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, _) = LaidOut(Names(12));
            var bar = ProfileBarRig.BarOf(view);
            var bounds = BulkCutView.ChipBounds(bar);
            var k = bounds.Count(b => Math.Abs(b.Top - bounds[0].Top) <= 1);
            k.Should().BeInRange(3, 11, "precondition: P03 is in row 1 and the row is not the last");
            bounds[k - 1].Right.Should().BeLessThan(bar.ActualWidth - 4, "precondition: there is blank after the row");

            BulkCutView.HandleProfileDrop(vm, Named(vm, "P03"), bounds, new Point(bar.ActualWidth - 2, bounds[0].Top + 10))
                .Should().BeTrue();

            var expected = Enumerable.Range(1, 12).Where(i => i != 3).Select(i => $"P{i:00}").ToList();
            expected.Insert(k - 1, "P03");
            Order(vm).Should().Equal(expected);
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void HandleProfileDrop_BelowTheLastRow_PutsTheProfileLast()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, _) = LaidOut(Names(12));
            var bounds = BulkCutView.ChipBounds(ProfileBarRig.BarOf(view));

            BulkCutView.HandleProfileDrop(vm, Named(vm, "P01"), bounds, new Point(5, bounds[^1].Bottom + 10))
                .Should().BeTrue();

            Order(vm).Should().Equal("P02", "P03", "P04", "P05", "P06", "P07", "P08", "P09", "P10", "P11", "P12", "P01");
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0.25)]
    [InlineData(0.75)]
    public void HandleProfileDrop_OnTheDraggedChipsOwnPlace_ChangesNothing(double acrossTheChip)
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, settings) = LaidOut(Names(12));
            var bounds = BulkCutView.ChipBounds(ProfileBarRig.BarOf(view));
            var own = bounds[2];

            BulkCutView.HandleProfileDrop(
                vm, Named(vm, "P03"), bounds, new Point(own.Left + own.Width * acrossTheChip, own.Top + own.Height / 2))
                .Should().BeFalse();

            settings.ProfileMoves.Should().Be(0);
            Order(vm).Should().Equal(Enumerable.Range(1, 12).Select(i => $"P{i:00}"));
        });
    }

    /// <summary>A picture landing mid-drag replaces the record with a same-named one: the drop goes by the name.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void HandleProfileDrop_FindsTheDraggedProfileByName_NotByValue()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, _) = LaidOut(Names(12));
            var bounds = BulkCutView.ChipBounds(ProfileBarRig.BarOf(view));
            var stale = Named(vm, "P09") with { ThumbnailPath = @"C:\pictures\landed-mid-drag.png" };

            BulkCutView.HandleProfileDrop(vm, stale, bounds, new Point(bounds[0].Left + 2, bounds[0].Top + 10))
                .Should().BeTrue();

            Order(vm)[0].Should().Be("P09");
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void HandleProfileDrop_WithAStaleProfileOrStaleRectangles_ChangesNothing()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, settings) = LaidOut(Names(12));
            var bounds = BulkCutView.ChipBounds(ProfileBarRig.BarOf(view));
            var gone = new CutProfile("Deleted meanwhile", TimeSpan.FromSeconds(1), null);
            var start = new Point(2, 10);

            BulkCutView.HandleProfileDrop(vm, gone, bounds, start).Should().BeFalse();
            BulkCutView.HandleProfileDrop(vm, Named(vm, "P05"), bounds.Take(11).ToList(), start).Should().BeFalse();

            settings.ProfileMoves.Should().Be(0);
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void HandleProfileDrop_OnAScrolledBar_KeepsTheScrollOffset()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, _) = LaidOut(Names(40));
            var bar = ProfileBarRig.BarOf(view);
            var viewer = StaViewHarness.Descendants<ScrollViewer>(bar).First();
            viewer.ScrollToVerticalOffset(60);
            view.UpdateLayout();
            viewer.VerticalOffset.Should().BeGreaterThan(0, "precondition: the bar scrolls");
            var offset = viewer.VerticalOffset;
            var bounds = BulkCutView.ChipBounds(bar);
            var seen = Enumerable.Range(0, bounds.Count)
                .Where(i => bounds[i].Top >= 0 && bounds[i].Bottom <= viewer.ViewportHeight).ToList();
            seen.Count.Should().BeGreaterThan(2, "precondition: chips are in view");
            var target = bounds[seen[0]];
            var dragged = vm.Profiles[seen[^1]];

            BulkCutView.HandleProfileDrop(vm, dragged, bounds, new Point(target.Left + 2, target.Top + target.Height / 2))
                .Should().BeTrue();
            view.UpdateLayout();

            vm.Profiles[seen[0]].Name.Should().Be(dragged.Name);
            viewer.VerticalOffset.Should().Be(offset);
        });
    }

    // ---- T-316: the press that becomes a drag ------------------------------------------------------

    // PreviewMouseDown / Up, as input raises them: WPF derives the Left events from these, element by element.
    private static void Press(FrameworkElement on) => on.RaiseEvent(
        new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });

    private static void Release(FrameworkElement on) => on.RaiseEvent(
        new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseUpEvent });

    private static readonly Point FarAway = new(5000, 5000);

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void APressOnAChip_ThenAMoveBeyondTheThreshold_DragsThatProfile_AndSelectsIt()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, vm, _) = LaidOut(Names(4));
            var label = StaViewHarness.Descendants<TextBlock>(Chip(ProfileBarRig.BarOf(view), 2)).First();
            var dragged = new List<object>();

            Press(label);
            view.TryStartDrag(FarAway, leftDown: true, data => dragged.Add(data.GetData(typeof(CutProfile))!))
                .Should().BeTrue();

            dragged.Should().ContainSingle().Which.Should().BeSameAs(vm.Profiles[2]);
            vm.SelectedProfile.Should().BeSameAs(vm.Profiles[2]);
            view.TryStartDrag(FarAway, leftDown: true, _ => dragged.Add("again")).Should().BeFalse("one press, one drag");
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void NoDragStarts_FromTheBlankSpace_AfterARelease_WithTheButtonUp_OrWithOneProfile()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, _, _) = LaidOut(Names(4));
            var bar = ProfileBarRig.BarOf(view);
            var chip = Chip(bar, 1);
            var drags = 0;

            Press(StaViewHarness.Descendants<WrapPanel>(bar).First());
            view.TryStartDrag(FarAway, leftDown: true, _ => drags++).Should().BeFalse("the space between chips");
            Press(chip);
            Release(chip);
            view.TryStartDrag(FarAway, leftDown: true, _ => drags++).Should().BeFalse("a plain click leaves no press behind");
            Press(chip);
            view.TryStartDrag(FarAway, leftDown: false, _ => drags++).Should().BeFalse("the button is up");

            var (lone, _, _) = LaidOut(Names(1));
            Press(Chip(ProfileBarRig.BarOf(lone), 0));
            lone.TryStartDrag(FarAway, leftDown: true, _ => drags++).Should().BeFalse("nothing to reorder");
            drags.Should().Be(0);
        });
    }

    /// <summary>Only the list's own capture ending forgets the press: something inside it changing capture must not.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void LosingTheCapture_ForgetsThePress_OnlyWhenItIsTheListsOwn()
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, _, _) = LaidOut(Names(4));
            var bar = ProfileBarRig.BarOf(view);
            var chip = Chip(bar, 1);
            static void Lose(FrameworkElement on) =>
                on.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });

            Press(chip);
            Lose(chip);
            view.TryStartDrag(FarAway, leftDown: true, _ => { }).Should().BeTrue("a child's capture change keeps the press");
            Press(chip);
            Lose(bar);
            view.TryStartDrag(FarAway, leftDown: true, _ => { }).Should().BeFalse("the list's own loss cancels it");
        });
    }

    /// <summary>A button state cannot be faked, so the move's wiring is read off the element.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData("PreviewMouseMove", "OnProfileBarMouseMove")]
    [InlineData("LostMouseCapture", "OnProfileBarLostCapture")]
    public void TheProfileBar_HasItsPointerHandlersWired(string eventName, string handler)
    {
        StaViewHarness.OnSta(() =>
        {
            var (view, _, _) = LaidOut(Names(2));
            var bar = ProfileBarRig.BarOf(view);
            var routed = eventName == "PreviewMouseMove" ? UIElement.PreviewMouseMoveEvent : UIElement.LostMouseCaptureEvent;
            var store = typeof(UIElement).GetProperty("EventHandlersStore", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bar)!;
            var handlers = (RoutedEventHandlerInfo[]?)store.GetType().GetMethod("GetRoutedEventHandlers")!.Invoke(store, new object[] { routed });

            (handlers ?? Array.Empty<RoutedEventHandlerInfo>()).Select(h => h.Handler.Method.Name).Should().Contain(handler);
        });
    }

    private static string[] Names(int count) => Enumerable.Range(1, count).Select(i => $"P{i:00} season opener").ToArray();

    /// <summary>The profile bar of a 1280x800 window, laid out.</summary>
    private static (BulkCutView View, BulkCutViewModel Vm, FakeSettings Settings) LaidOut(IEnumerable<string> names)
    {
        var rig = ProfileBarRig.BuildViewWithProfiles(names);
        StaViewHarness.LayOut(rig.View, 1280, 800);
        return rig;
    }

    private static ListBoxItem Chip(ListBox bar, int index) => (ListBoxItem)bar.ItemContainerGenerator.ContainerFromIndex(index);

    private static CutProfile Named(BulkCutViewModel vm, string prefix) => vm.Profiles.Single(p => p.Name.StartsWith(prefix, StringComparison.Ordinal));

    private static int IndexOf(BulkCutViewModel vm, string prefix) => vm.Profiles.IndexOf(Named(vm, prefix));

    private static List<string> Order(BulkCutViewModel vm) => vm.Profiles.Select(p => p.Name[..3]).ToList();
}
