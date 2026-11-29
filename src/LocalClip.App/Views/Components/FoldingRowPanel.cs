using System;
using System.Windows;
using System.Windows.Controls;
using Size = System.Windows.Size;

namespace LocalClip.App.Views.Components;

/// <summary>
/// A single row that never wraps: children are laid out left to right while they fit, and the
/// rest are folded (arranged at zero size, so they are clipped and not hit-testable). The shelf
/// lists folded game chips in its Filters menu. <see cref="VisibleCount"/> says how many fit.
/// </summary>
public class FoldingRowPanel : Panel
{
    public FoldingRowPanel() => ClipToBounds = true;

    /// <summary>How many leading children fit in the last measure.</summary>
    public int VisibleCount { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var widths = new double[InternalChildren.Count];
        double height = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            widths[i] = child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        int visible = Fit(widths, availableSize.Width);
        double width = 0;
        for (int i = 0; i < visible; i++) width += widths[i];
        VisibleCount = visible;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (i < VisibleCount)
            {
                child.Arrange(new Rect(x, 0, child.DesiredSize.Width, finalSize.Height));
                x += child.DesiredSize.Width;
            }
            else
            {
                child.Arrange(new Rect(0, 0, 0, 0)); // Folded: fully clipped.
            }
        }
        return finalSize;
    }

    /// <summary>How many leading items of <paramref name="widths"/> fit in <paramref name="available"/>.</summary>
    public static int Fit(double[] widths, double available)
    {
        if (double.IsPositiveInfinity(available)) return widths.Length;
        double used = 0;
        for (int i = 0; i < widths.Length; i++)
        {
            used += widths[i];
            if (used > available + 0.5) return i;
        }
        return widths.Length;
    }
}
