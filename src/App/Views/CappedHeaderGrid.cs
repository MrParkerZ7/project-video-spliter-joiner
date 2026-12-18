using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace VideoSplitJoiner.App.Views;

/// <summary>
/// A header / content / footer <see cref="Grid"/> whose footer is never pushed off by its header (T-318). The footer
/// (row 2) takes the height it asks for, the content (row 1) keeps its <c>MinHeight</c>, and the header (row 0) is capped
/// at what is left, so a header that scrolls gives up its own height instead of the footer's.
/// <para>The cap is worked out in the measure pass from the height the grid is OFFERED. A binding to the grid's own
/// <c>ActualHeight</c> would not do: an overflowing grid is arranged at its desired height, so the cap would follow the
/// overflow and never close in when the window shrinks.</para>
/// </summary>
public sealed class CappedHeaderGrid : Grid
{
    /// <summary>The height the header keeps even when nothing is left for it, so what folds it stays in reach.</summary>
    public static readonly DependencyProperty HeaderMinimumProperty = DependencyProperty.Register(
        nameof(HeaderMinimum), typeof(double), typeof(CappedHeaderGrid),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double HeaderMinimum
    {
        get => (double)GetValue(HeaderMinimumProperty);
        set => SetValue(HeaderMinimumProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var children = InternalChildren.OfType<FrameworkElement>().ToList();
        var header = children.FirstOrDefault(c => GetRow(c) == 0 && GetRowSpan(c) == 1);
        var footer = children.FirstOrDefault(c => GetRow(c) == 2 && GetRowSpan(c) == 1);

        if (header is not null && footer is not null && RowDefinitions.Count == 3)
        {
            var cap = double.PositiveInfinity;
            if (!double.IsInfinity(constraint.Height))
            {
                footer.Measure(new Size(constraint.Width, double.PositiveInfinity));
                var room = constraint.Height - RowDefinitions[1].MinHeight - footer.DesiredSize.Height
                    - header.Margin.Top - header.Margin.Bottom;
                cap = Math.Max(HeaderMinimum, room);
            }

            header.MaxHeight = cap;
        }

        return base.MeasureOverride(constraint);
    }
}
