using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LocalClip.App.Views.Components;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.App.Tests;

// Runs in the suite's existing STA/Application. No source media, decoder,
// playback surface, device, profile or external process is opened.
internal static class TrimHandleAssertions
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run()
    {
        EndpointsAndShortRangesRemainReachable();
        KeyboardAndDragRemainBoundedAndCommitOnce();
        PreciseTimesSurviveFocusAndSingleFieldEdits();
        BandMarkersFilmstripAndNudge();
    }

    private static void EndpointsAndShortRangesRemainReachable()
    {
        foreach (double width in new[] { 300d, 420d, 720d })
        foreach (double scale in new[] { 1d, 1.25d, 1.5d, 2d })
        {
            var timeline = new TrimRangeControl { Width = width, LayoutTransform = new ScaleTransform(scale, scale) };
            timeline.SetRange(3600, 0, 3600);
            timeline.Measure(new Size(width * scale, 200 * scale));
            timeline.Arrange(new Rect(0, 0, width * scale, 200 * scale));
            timeline.UpdateLayout();
            var canvas = Find<Canvas>(timeline, "RangeCanvas");
            var start = Find<Thumb>(timeline, "StartHandle");
            var end = Find<Thumb>(timeline, "EndHandle");
            Assert.InRange(start.ActualWidth, 24, 32);
            // Task 11: handles span the 56 px filmstrip (prototype), never under a 32 px target.
            Assert.True(start.ActualHeight >= 32);
            Assert.Equal(canvas.ActualHeight, start.ActualHeight, 6);
            Assert.Equal(start.ActualWidth, end.ActualWidth);
            Assert.True(start.Focusable && end.Focusable);
            Assert.True(start.IsTabStop && end.IsTabStop);
            Assert.Same(Cursors.SizeWE, start.Cursor);
            Assert.Equal(0, Canvas.GetLeft(start), 6);
            Assert.Equal(canvas.ActualWidth, Canvas.GetLeft(end) + end.ActualWidth, 6);
            double origin = Canvas.GetLeft(start) + start.ActualWidth;
            double finish = Canvas.GetLeft(end);
            Assert.Equal(0, (double)Invoke(timeline, "SecondsAt", origin)!, 6);
            Assert.Equal(3600, (double)Invoke(timeline, "SecondsAt", finish)!, 6);
            Assert.Equal(1800, (double)Invoke(timeline, "SecondsAt", (origin + finish) / 2)!, 6);
            Assert.Equal(0, (double)Invoke(timeline, "SecondsAt", -100)!, 6);
            Assert.Equal(3600, (double)Invoke(timeline, "SecondsAt", canvas.ActualWidth + 100)!, 6);
            AssertGripAndReservedFocus(start);
            AssertGripAndReservedFocus(end);
            AssertHit(canvas, start);
            AssertHit(canvas, end);

            // The minimum temporal range occupies much less than one DIP on
            // a one-hour clip. Its two full targets must still never overlap.
            timeline.SetRange(3600, 1800, 1800 + TrimTimelineMath.MinSelectionSeconds);
            timeline.UpdateLayout();
            Assert.True(Canvas.GetLeft(start) + start.ActualWidth <= Canvas.GetLeft(end));
            AssertHit(canvas, start);
            AssertHit(canvas, end);
            timeline.SetRange(double.NaN, 0, 0);
            Assert.False(timeline.IsEnabled);
            Assert.Same(Cursors.Arrow, start.Cursor);
            Assert.Same(Cursors.Arrow, end.Cursor);
        }
    }

    private static void KeyboardAndDragRemainBoundedAndCommitOnce()
    {
        var timeline = new TrimRangeControl { Width = 420 };
        timeline.SetRange(10, 1, 8);
        timeline.Measure(new Size(420, 160));
        timeline.Arrange(new Rect(0, 0, 420, 160));
        timeline.UpdateLayout();
        int commits = 0;
        timeline.RangeCommitted += (_, _) => commits++;
        Assert.True((bool)Invoke(timeline, "MoveHandle", true, Key.Right, false)!);
        Assert.True((bool)Invoke(timeline, "MoveHandle", true, Key.Right, false)!);
        Assert.Equal(1.2, timeline.SelectionStart, 8);
        Assert.Equal(0, commits); // Held-key repeat has not completed.
        Invoke(timeline, "CommitKeyboardRange");
        Assert.Equal(1, commits);
        Invoke(timeline, "CommitKeyboardRange"); // Focus loss after key-up is inert.
        Assert.Equal(1, commits);
        Invoke(timeline, "MoveHandle", false, Key.Left, true);
        Assert.Equal(7, timeline.SelectionEnd, 8);
        Invoke(timeline, "CommitKeyboardRange");
        Assert.Equal(2, commits);
        Invoke(timeline, "MoveHandle", true, Key.End, false);
        Assert.Equal(timeline.SelectionEnd - TrimTimelineMath.MinSelectionSeconds, timeline.SelectionStart, 8);
        Invoke(timeline, "MoveHandle", false, Key.Home, false);
        Assert.Equal(TrimTimelineMath.MinSelectionSeconds, timeline.SelectionEnd - timeline.SelectionStart, 8);
        Assert.False((bool)Invoke(timeline, "MoveHandle", true, Key.A, false)!);
        Invoke(timeline, "CommitKeyboardRange");
        timeline.SetRange(10, 1, 8);
        var start = Find<Thumb>(timeline, "StartHandle");
        var end = Find<Thumb>(timeline, "EndHandle");
        Invoke(timeline, "StartHandle_DragDelta", start, new DragDeltaEventArgs(10000, 0));
        Assert.Equal(7.75, timeline.SelectionStart, 8);
        Invoke(timeline, "EndHandle_DragDelta", end, new DragDeltaEventArgs(-10000, 0));
        Assert.Equal(8, timeline.SelectionEnd, 8);
        Invoke(timeline, "StartHandle_DragDelta", start, new DragDeltaEventArgs(-10000, 0));
        Assert.Equal(0, timeline.SelectionStart, 8);
        Invoke(timeline, "EndHandle_DragDelta", end, new DragDeltaEventArgs(10000, 0));
        Assert.Equal(10, timeline.SelectionEnd, 8);
        Assert.True(TrimValidator.Validate(timeline.SelectionStart, timeline.SelectionEnd, timeline.OriginalDuration).IsValid);
    }

    private static void PreciseTimesSurviveFocusAndSingleFieldEdits()
    {
        var timeline = new TrimRangeControl();
        const double exactIn = 1.23456789, exactOut = 8.98765432;
        timeline.SetRange(10, exactIn, exactOut);
        int commits = 0;
        timeline.RangeCommitted += (_, _) => commits++;
        Invoke(timeline, "CommitTimeBoxes"); // Merely entering/leaving a rounded display field.
        Assert.Equal(exactIn, timeline.SelectionStart);
        Assert.Equal(exactOut, timeline.SelectionEnd);
        Assert.Equal(0, commits);
        Find<TextBox>(timeline, "EndTimeBox").Text = "9.125";
        Invoke(timeline, "CommitTimeBoxes");
        Assert.Equal(exactIn, timeline.SelectionStart);
        Assert.Equal(9.125, timeline.SelectionEnd);
        Assert.Equal(1, commits);
        Invoke(timeline, "CommitTimeBoxes");
        Assert.Equal(1, commits);
        Find<TextBox>(timeline, "StartTimeBox").Text = "9.5";
        Invoke(timeline, "CommitTimeBoxes"); // Reject crossed input without rounding either value.
        Assert.Equal(exactIn, timeline.SelectionStart);
        Assert.Equal(9.125, timeline.SelectionEnd);
        Assert.Equal(1, commits);
        Invoke(timeline, "ResetTrim_Click", timeline, new RoutedEventArgs());
        Assert.Equal(0, timeline.SelectionStart);
        Assert.Equal(10, timeline.SelectionEnd);
        Assert.Equal(2, commits);
    }

    /// <summary>
    /// Task 11 timeline parts: the sunset band fills exactly the selection, ◆ markers sit at
    /// their time and seek on click, the filmstrip takes the frames it is given, a handle drag
    /// scrubs, and Shift+arrow nudges the active handle with exactly one commit.
    /// </summary>
    private static void BandMarkersFilmstripAndNudge()
    {
        var timeline = new TrimRangeControl { Width = 528 };
        timeline.SetRange(10, 2, 8);
        timeline.Measure(new Size(528, 160));
        timeline.Arrange(new Rect(0, 0, 528, 160));
        timeline.UpdateLayout();
        var canvas = Find<Canvas>(timeline, "RangeCanvas");
        var selection = Find<Grid>(timeline, "SelectedTrack");
        var band = Find<HorizonBand>(timeline, "SelectionBand");
        double travel = canvas.ActualWidth - 2 * 28;
        Assert.Equal(1d, band.Progress);
        Assert.Equal(28 + travel * 0.2, Canvas.GetLeft(selection), 6);
        Assert.Equal(travel * 0.6, selection.Width, 6);
        Assert.Equal(travel * 0.2, Find<System.Windows.Shapes.Rectangle>(timeline, "OutsideBefore").Width, 6);
        Assert.Equal(travel * 0.2, Find<System.Windows.Shapes.Rectangle>(timeline, "OutsideAfter").Width, 6);

        var first = new LocalClip.Core.Models.ClipMarker(5, "Marked moment");
        timeline.SetMarkers([first, new LocalClip.Core.Models.ClipMarker(11, "Past the end"), new LocalClip.Core.Models.ClipMarker(double.NaN, "")]);
        Assert.Equal(1, timeline.MarkerCount); // Out-of-range and invalid markers are skipped.
        var layer = Find<Canvas>(timeline, "MarkerLayer");
        var target = Assert.IsAssignableFrom<FrameworkElement>(layer.Children[0]);
        Assert.Same(first, target.Tag);
        Assert.Equal(28 + travel * 0.5 - target.Width / 2, Canvas.GetLeft(target), 6);
        Assert.NotNull(target.ContextMenu);
        LocalClip.Core.Models.ClipMarker? removed = null;
        timeline.MarkerRemoveRequested += (_, e) => removed = e.Marker;
        var remove = Assert.IsType<MenuItem>(target.ContextMenu!.Items[0]);
        remove.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Same(first, removed);

        var frame = new SolidColorBrush(Colors.Gray);
        timeline.SetFilmstrip([frame, frame, frame]);
        Assert.Equal(3, timeline.FilmstripFrameCount);
        timeline.SetFilmstrip(null);
        Assert.Equal(0, timeline.FilmstripFrameCount);

        var scrubs = new List<double>();
        timeline.ScrubRequested += (_, e) => scrubs.Add(e.Seconds);
        Invoke(timeline, "EndHandle_DragDelta", Find<Thumb>(timeline, "EndHandle"), new DragDeltaEventArgs(-travel * 0.1, 0));
        Assert.Equal(7, timeline.SelectionEnd, 6);
        Assert.Equal(new[] { 7d }, scrubs.Select(v => Math.Round(v, 6)));
        Assert.False(timeline.ActiveHandleIsStart);
        Invoke(timeline, "Handle_DragCompleted", Find<Thumb>(timeline, "EndHandle"), new DragCompletedEventArgs(0, 0, false));

        int commits = 0;
        timeline.RangeCommitted += (_, _) => commits++;
        Assert.Equal(6.9, timeline.NudgeActiveHandle(-1), 6);
        Assert.Equal(1, commits);
        Assert.Equal(6.9, timeline.SelectionEnd, 6);
        Invoke(timeline, "Handle_PreviewMouseLeftButtonDown", Find<Thumb>(timeline, "StartHandle"),
            new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
        Assert.True(timeline.ActiveHandleIsStart);
        Assert.Equal(2.1, timeline.NudgeActiveHandle(+1), 6);
        Assert.Equal(2, commits);
        Assert.Equal("I / O", (timeline.HintText = "I / O").Trim());
        Assert.Equal("I / O", Find<TextBlock>(timeline, "KeysHint").Text);
        timeline.SetRange(0, 0, 0);
        Assert.True(double.IsNaN(timeline.NudgeActiveHandle(1)));
        Assert.Equal(0, timeline.MarkerCount);
    }

    private static void AssertGripAndReservedFocus(Thumb thumb)
    {
        thumb.ApplyTemplate();
        var grip = Assert.IsType<Border>(thumb.Template.FindName("Grip", thumb));
        Assert.InRange(grip.ActualWidth, 8, 12);
        var focus = Assert.IsType<Border>(thumb.Template.FindName("FocusFrame", thumb));
        Assert.Equal(new Thickness(2), focus.BorderThickness);
    }

    private static void AssertHit(Canvas canvas, Thumb thumb)
    {
        var point = new Point(Canvas.GetLeft(thumb) + thumb.ActualWidth / 2, Canvas.GetTop(thumb) + thumb.ActualHeight / 2);
        DependencyObject? hit = VisualTreeHelper.HitTest(canvas, point)?.VisualHit;
        while (hit != null && hit is not Thumb) hit = VisualTreeHelper.GetParent(hit);
        Assert.Same(thumb, hit);
    }

    private static T Find<T>(TrimRangeControl timeline, string name) => Assert.IsType<T>(timeline.FindName(name));
    private static object? Invoke(TrimRangeControl timeline, string method, params object[] args) => typeof(TrimRangeControl)
        .GetMethod(method, Hidden)!.Invoke(timeline, args);
}
