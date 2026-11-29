using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Size = System.Windows.Size;

namespace LocalClip.App.Views.Components;

/// <summary>
/// One-row panel for a segmented control that fills its track: each segment gets its own
/// natural width plus an equal share of the space left over. Unlike a UniformGrid, a longer
/// label ("Custom" beside "10 MB") never clips while the row still fits.
/// </summary>
public class SegmentFillPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        // Report the natural width so the parent can size to it; arrange adds the leftover.
        return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = InternalChildren.Cast<UIElement>().ToArray();
        double[] widths = Distribute(children.Select(child => child.DesiredSize.Width).ToArray(), finalSize.Width);
        double x = 0;
        for (int i = 0; i < children.Length; i++)
        {
            children[i].Arrange(new Rect(x, 0, widths[i], finalSize.Height));
            x += widths[i];
        }
        return finalSize;
    }

    /// <summary>
    /// Natural widths plus an equal share of the leftover. When the row is too narrow,
    /// every segment shrinks in proportion (the only case where text can clip).
    /// </summary>
    public static double[] Distribute(double[] natural, double available)
    {
        double total = natural.Sum();
        if (natural.Length == 0 || !double.IsFinite(available) || available <= 0) return natural.ToArray();
        if (total <= available)
        {
            double share = (available - total) / natural.Length;
            return natural.Select(width => width + share).ToArray();
        }
        return natural.Select(width => total > 0 ? width * available / total : available / natural.Length).ToArray();
    }
}
