using System;
using System.Collections.Generic;
using System.Windows;

namespace VideoSplitJoiner.App.Views;

/// <summary>Which edge of a chip carries the insertion mark of a profile drag (T-316).</summary>
public enum MarkSide
{
    None,
    Before,
    After,
}

/// <summary>
/// T-316 — the arithmetic of dragging a saved profile's chip to another place: where a drop lands, what the insertion
/// mark shows, when the bar scrolls, when a press becomes a drag and what the window's root answers. Pure, so it is tested
/// without a pointer. A SLOT is a gap between chips: slot <c>k</c> is before chip <c>k</c>, slot <c>Count</c> after the last.
/// </summary>
internal static class ProfileDragMath
{
    /// <summary>Chips whose tops differ by no more than this are one row.</summary>
    private const double RowTolerance = 1;

    /// <summary>Half the 6 px gap between chips (the chip style's margin), so the row bands tile with no dead strip.</summary>
    private const double HalfGutter = 3;

    /// <summary>How near the bar's top or bottom edge the pointer must be for a drag to scroll it.</summary>
    private const double ScrollBand = 12;

    /// <summary>How far one scroll step goes.</summary>
    private const double ScrollStep = 12;

    /// <summary>The least time between two steps: OLE raises DragOver per mouse message, far faster than a step is worth.</summary>
    private const long ScrollIntervalMs = 50;

    /// <summary>
    /// The slot a pointer is in, from the chips' rectangles in list order. Rows are told apart by their top; a row's band
    /// starts half a gap above it and ends half a gap above the next, the first row also taking everything above it, and a
    /// pointer half a gap or more below the last row is the end. Inside a row it is the first chip whose centre is right of
    /// the pointer, else after the row's last chip.
    /// </summary>
    public static int SlotAt(IReadOnlyList<Rect> chips, Point pointer)
    {
        var start = 0;
        while (start < chips.Count)
        {
            var end = start + 1;
            var bottom = chips[start].Bottom;
            while (end < chips.Count && Math.Abs(chips[end].Top - chips[start].Top) <= RowTolerance)
            {
                bottom = Math.Max(bottom, chips[end].Bottom);
                end++;
            }

            var isLast = end == chips.Count;
            if (isLast && pointer.Y >= bottom + HalfGutter)
            {
                break;
            }

            if (isLast || pointer.Y < chips[end].Top - HalfGutter)
            {
                for (var i = start; i < end; i++)
                {
                    if (chips[i].Left + chips[i].Width / 2 > pointer.X)
                    {
                        return i;
                    }
                }

                return end;
            }

            start = end;
        }

        return chips.Count;
    }

    /// <summary>Where the dragged chip ends up: taking it out moves every later slot one place left.</summary>
    public static int ToIndex(int slot, int from) => slot > from ? slot - 1 : slot;

    /// <summary>The chip and edge that show <paramref name="slot"/>; none when a drop there would change nothing.</summary>
    public static (int Chip, MarkSide Side) MarkFor(int slot, int from, int count)
    {
        if (ToIndex(slot, from) == from)
        {
            return (-1, MarkSide.None);
        }

        return slot < count ? (slot, MarkSide.Before) : (count - 1, MarkSide.After);
    }

    /// <summary>
    /// The part of the bar the card's header shows, in the bar's own coordinates: a short window scrolls the header (T-318)
    /// and cuts the bar off. <paramref name="barTop"/> is the bar's top in the header's viewport.
    /// </summary>
    public static (double Top, double Height) VisibleSpan(double barTop, double barHeight, double headerViewport)
    {
        var top = Math.Max(0, -barTop);
        return (top, Math.Max(0, Math.Min(barHeight, headerViewport - barTop) - top));
    }

    /// <summary>
    /// How far a drag-over at <paramref name="pointerY"/> (in the bar) scrolls the HEADER, to bring in the part of the bar
    /// that edge hides; 0 when the pointer is in no edge band or nothing is hidden there, and the bar's own list scrolls
    /// instead. The top band answers first, as for the list.
    /// </summary>
    public static double RevealDelta(double pointerY, double visibleTop, double visibleHeight, double barHeight)
    {
        if (pointerY - visibleTop < ScrollBand)
        {
            return -Math.Min(ScrollStep, visibleTop);
        }

        return pointerY - visibleTop > visibleHeight - ScrollBand
            ? Math.Max(0, Math.Min(ScrollStep, barHeight - visibleTop - visibleHeight))
            : 0;
    }

    /// <summary>
    /// How far a drag-over at <paramref name="pointerY"/> scrolls the bar: up in the top band, down in the bottom one, never
    /// past an end. Where the two bands overlap the top one answers.
    /// </summary>
    public static double AutoScrollDelta(double pointerY, double viewportHeight, double verticalOffset, double scrollableHeight)
    {
        if (pointerY < ScrollBand)
        {
            return verticalOffset > 0 ? -Math.Min(ScrollStep, verticalOffset) : 0;
        }

        if (pointerY > viewportHeight - ScrollBand)
        {
            return Math.Max(0, Math.Min(ScrollStep, scrollableHeight - verticalOffset));
        }

        return 0;
    }

    /// <summary>
    /// The chip and edge to mark for a pointer. It is <see cref="MarkFor"/> of the pointer's slot, except at the end of a
    /// row that wraps: that slot is also the one before the next row's first chip, and it is shown where the pointer is,
    /// on the trailing edge of the row's last chip.
    /// </summary>
    public static (int Chip, MarkSide Side) MarkAt(IReadOnlyList<Rect> chips, Point pointer, int from)
    {
        var slot = SlotAt(chips, pointer);
        var mark = MarkFor(slot, from, chips.Count);
        var endsTheRowAbove = mark.Side == MarkSide.Before
            && slot > 0
            && chips[slot].Top - chips[slot - 1].Top > RowTolerance
            && pointer.Y < chips[slot].Top - HalfGutter;
        return endsTheRowAbove ? (slot - 1, MarkSide.After) : mark;
    }

    /// <summary>Whether a scroll step may be taken now, the last one having been taken at <paramref name="lastStepMs"/>.</summary>
    public static bool ScrollStepDue(long nowMs, long? lastStepMs)
        => lastStepMs is not { } last || nowMs - last >= ScrollIntervalMs;

    /// <summary>A press becomes a drag once the pointer has travelled the system's drag distance on either axis.</summary>
    public static bool ShouldStartDrag(Point pressed, Point now, int profileCount, bool leftDown, double minX, double minY)
        => leftDown
           && profileCount >= 2
           && (Math.Abs(now.X - pressed.X) >= minX || Math.Abs(now.Y - pressed.Y) >= minY);

    /// <summary>
    /// A screen root's answer to an internal reorder drag (D3): a profile chip over Bulk Cut's bar, and since T-317 a clip
    /// row over Join's list. Over that list it says nothing, so the list's own handler answers; anywhere else it refuses and
    /// handles, because an unhandled drag-over is answered "Move" by WPF's default.
    /// </summary>
    public static (DragDropEffects? Effects, bool Handled) RootAnswer(bool overBar)
        => overBar ? (null, false) : (DragDropEffects.None, true);
}
