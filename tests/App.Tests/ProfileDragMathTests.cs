using System.Collections.Generic;
using System.Windows;
using FluentAssertions;
using VideoSplitJoiner.App.Views;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-316 (SPEC-011) — the arithmetic of a profile chip's drag: where a drop lands (D4), the insertion mark (D5), the
/// scroll at the bar's edges (D6), when a press becomes a drag (D1) and what the window's root answers (D3).
/// </summary>
public sealed class ProfileDragMathTests
{
    // Row 1: A(0..100), B(106..186), C(192..312), y 0..30. Row 2: D(0..90), E(96..196), y 36..66.
    private static readonly IReadOnlyList<Rect> Chips = new[]
    {
        new Rect(0, 0, 100, 30),
        new Rect(106, 0, 80, 30),
        new Rect(192, 0, 120, 30),
        new Rect(0, 36, 90, 30),
        new Rect(96, 36, 100, 30),
    };

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(10, 10, 0)]
    [InlineData(50, 10, 1)]     // on A's centre line: after A
    [InlineData(103, 10, 1)]    // the gap between A and B
    [InlineData(320, 10, 3)]    // right of C: after the row's last chip
    [InlineData(96, 30.9, 1)]   // still row 1 (its band ends at 33)
    [InlineData(96, 33, 4)]     // row 2 starts at 33
    [InlineData(103, 33, 4)]
    [InlineData(320, 50, 5)]    // right of E: the end
    [InlineData(100, 68.9, 4)]  // the last row's bottom is 66
    [InlineData(100, 69, 5)]    // bottom + 3: the end
    [InlineData(10, -20, 0)]    // above the first row is row 1
    public void SlotAt_GivesTheInsertionSlot_RowByRow(double x, double y, int slot)
        => ProfileDragMath.SlotAt(Chips, new Point(x, y)).Should().Be(slot);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(10, 10)]
    [InlineData(500, 500)]
    public void SlotAt_WithNoChips_IsSlotZero(double x, double y)
        => ProfileDragMath.SlotAt(new List<Rect>(), new Point(x, y)).Should().Be(0);

    /// <summary>A row whose tops differ by less than a pixel is one row (the rounding of a real layout).</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void SlotAt_GroupsChipsIntoOneRow_WithinOnePixel()
    {
        var chips = new[] { new Rect(0, 0, 100, 30), new Rect(106, 0.6, 80, 30) };

        ProfileDragMath.SlotAt(chips, new Point(170, 10)).Should().Be(2);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(5, 4)]
    public void ToIndex_AccountsForTheDraggedChipsOwnPlace(int slot, int index)
        => ProfileDragMath.ToIndex(slot, from: 1).Should().Be(index);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0, 1, 0, MarkSide.Before)]
    [InlineData(1, 1, -1, MarkSide.None)]
    [InlineData(2, 1, -1, MarkSide.None)]
    [InlineData(3, 1, 3, MarkSide.Before)]
    [InlineData(5, 1, 4, MarkSide.After)]
    [InlineData(4, 4, -1, MarkSide.None)]
    [InlineData(5, 4, -1, MarkSide.None)]
    public void MarkFor_PutsTheMarkWhereADropWouldLand_AndNoneWhereItWouldChangeNothing(int slot, int from, int chip, MarkSide side)
        => ProfileDragMath.MarkFor(slot, from, count: 5).Should().Be((chip, side));

    /// <summary>The slot after row 1's last chip is shown in row 1, not before the first chip of row 2.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(320, 10, 0, 2, MarkSide.After)]    // right of C: C's trailing edge
    [InlineData(300, 10, 0, 2, MarkSide.After)]    // the right half of C
    [InlineData(200, 10, 0, 2, MarkSide.Before)]   // the left half of C
    [InlineData(10, 40, 0, 3, MarkSide.Before)]    // row 2's start: before D, in the pointer's row
    [InlineData(150, 50, 0, 4, MarkSide.After)]    // past the last chip
    [InlineData(320, 10, 2, -1, MarkSide.None)]    // C dragged to the end of its own row: nothing would change
    public void MarkAt_ShowsARowsEndOnThatRow(double x, double y, int from, int chip, MarkSide side)
        => ProfileDragMath.MarkAt(Chips, new Point(x, y), from).Should().Be((chip, side));

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0L, null, true)]
    [InlineData(1000L, 1000L, false)]
    [InlineData(1049L, 1000L, false)]
    [InlineData(1050L, 1000L, true)]
    public void ScrollStepDue_AllowsOneStepPerFiftyMilliseconds(long now, long? last, bool due)
        => ProfileDragMath.ScrollStepDue(now, last).Should().Be(due);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(100, 120, 50, 5, -12)]
    [InlineData(100, 120, 50, 11.9, -12)]
    [InlineData(100, 120, 50, 12, 0)]
    [InlineData(100, 120, 50, 88, 0)]
    [InlineData(100, 120, 50, 88.1, 12)]
    [InlineData(100, 120, 0, 5, 0)]
    [InlineData(100, 120, 120, 95, 0)]
    [InlineData(100, 120, 115, 95, 5)]
    [InlineData(100, 0, 0, 5, 0)]
    [InlineData(100, 120, 8, 5, -8)]     // less than a step left above
    [InlineData(20, 120, 50, 10, -12)]   // the two bands overlap: the top one is tested first
    [InlineData(20, 120, 0, 10, 0)]      // and it does not fall through to the bottom one when it cannot move
    public void AutoScrollDelta_ScrollsAtTheEdges(
        double viewport, double scrollable, double offset, double pointerY, double delta)
        => ProfileDragMath.AutoScrollDelta(pointerY, viewport, offset, scrollable).Should().Be(delta);

    /// <summary>The bar is 100 px tall; the header's viewport shows what its own scrolling leaves of it.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(20, 300, 0, 100)]   // all of it on screen
    [InlineData(70, 132, 0, 62)]    // the bottom is cut off
    [InlineData(-18, 132, 18, 82)]  // the top is cut off
    [InlineData(-10, 60, 10, 60)]   // both
    [InlineData(140, 132, 0, 0)]    // none of it
    public void VisibleSpan_IsThePartOfTheBarTheHeaderShows(double barTop, double headerViewport, double top, double height)
        => ProfileDragMath.VisibleSpan(barTop, 100, headerViewport).Should().Be((top, height));

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0, 100, 95, 0)]     // nothing hidden: the list scrolls, not the header
    [InlineData(0, 62, 55, 12)]     // the bottom band of the visible part, 38 px hidden below
    [InlineData(0, 62, 30, 0)]      // the middle
    [InlineData(0, 95, 90, 5)]      // less than a step hidden
    [InlineData(18, 82, 20, -12)]   // the top band, 18 px hidden above
    [InlineData(5, 95, 8, -5)]      // less than a step hidden above
    [InlineData(0, 62, 3, 0)]       // the top band with nothing hidden above
    public void RevealDelta_ScrollsTheHeaderToTheHiddenPart(double visibleTop, double visibleHeight, double pointerY, double delta)
        => ProfileDragMath.RevealDelta(pointerY, visibleTop, visibleHeight, 100).Should().Be(delta);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(3, 3, 2, true, false)]
    [InlineData(4, 0, 2, true, true)]     // equality starts it
    [InlineData(0, -4, 2, true, true)]    // either axis, either direction
    [InlineData(-4, 0, 2, true, true)]
    [InlineData(4, 0, 1, true, false)]    // one profile: nothing to reorder
    [InlineData(4, 0, 0, true, false)]
    [InlineData(4, 0, 2, false, false)]   // the left button is up
    public void ShouldStartDrag_NeedsTheLeftButton_TwoProfiles_AndTheSystemThreshold(
        double dx, double dy, int profiles, bool leftDown, bool starts)
        => ProfileDragMath.ShouldStartDrag(new Point(10, 10), new Point(10 + dx, 10 + dy), profiles, leftDown, 4, 4)
            .Should().Be(starts);

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void RootAnswer_StaysOutOverTheBar_AndRefusesElsewhere()
    {
        ProfileDragMath.RootAnswer(overBar: true).Should().Be(((DragDropEffects?)null, false));
        ProfileDragMath.RootAnswer(overBar: false).Should().Be(((DragDropEffects?)DragDropEffects.None, true));
    }
}
