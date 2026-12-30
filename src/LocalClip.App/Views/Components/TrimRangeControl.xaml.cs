using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Path = System.Windows.Shapes.Path;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace LocalClip.App.Views.Components;

public sealed class TrimRangeCommittedEventArgs(double start, double end) : EventArgs
{
    public double Start { get; } = start;
    public double End { get; } = end;
}
public sealed class TrimSeekEventArgs(double seconds) : EventArgs { public double Seconds { get; } = seconds; }
public sealed class TrimMarkerEventArgs(ClipMarker marker) : EventArgs { public ClipMarker Marker { get; } = marker; }

/// <summary>
/// The editor timeline: a filmstrip with two accessible trim handles, the sunset selection
/// band between them, ◆ markers and the playhead. Persists only on drag completion, key-up
/// or validated precise time entry. This control never touches source media or starts a worker.
/// </summary>
public partial class TrimRangeControl : UserControl
{
    public static readonly DependencyProperty HintTextProperty = DependencyProperty.Register(
        nameof(HintText), typeof(string), typeof(TrimRangeControl),
        new PropertyMetadata("", (d, e) =>
        {
            var control = (TrimRangeControl)d;
            control.KeysHint.Text = e.NewValue as string ?? "";
            control.FitKeysHint();
        }));

    private const double MarkerTarget = 16;
    private const long TrackScrubIntervalMs = 80;
    private double _duration;
    private double _start;
    private double _end;
    private double _committedStart;
    private double _committedEnd;
    private bool _keyboardRangeDirty;
    private bool _refreshing;
    private bool _startTimeEdited;
    private bool _endTimeEdited;
    private double _playhead;
    private bool _scrubbing;
    private long _lastTrackScrubTickMs;
    private double? _pendingTrackSeekSeconds;
    private IReadOnlyList<ClipMarker> _markers = Array.Empty<ClipMarker>();

    public event EventHandler<TrimRangeCommittedEventArgs>? RangeCommitted;
    public event EventHandler? RangeChanging;
    public event EventHandler? RangeReverted;
    /// <summary>A click or drag on the track, or a click on a marker.</summary>
    public event EventHandler<TrimSeekEventArgs>? SeekRequested;
    /// <summary>A handle is being dragged: the video should show the frame at the handle (spec 5.3).</summary>
    public event EventHandler<TrimSeekEventArgs>? ScrubRequested;
    /// <summary>"Remove marker" from a marker's context menu.</summary>
    public event EventHandler<TrimMarkerEventArgs>? MarkerRemoveRequested;

    public double SelectionStart => _start;
    public double SelectionEnd => _end;
    public double OriginalDuration => _duration;
    /// <summary>The handle Shift+arrow nudges: the last one focused or dragged (In by default).</summary>
    public bool ActiveHandleIsStart { get; private set; } = true;

    /// <summary>Caption at the right of the In/Out/Length row (the editor's key hint).</summary>
    public string HintText
    {
        get => (string)GetValue(HintTextProperty);
        set => SetValue(HintTextProperty, value);
    }

    public TrimRangeControl()
    {
        InitializeComponent();
        SetRange(0, 0, 0);
        TrimValuesRow.SizeChanged += (_, _) => FitKeysHint();
    }

    /// <summary>
    /// The keyboard hint is a nicety: when the row is too narrow for all of it (the window minimum),
    /// hide it rather than show a lone "…" or half a shortcut list.
    /// </summary>
    private void FitKeysHint()
    {
        var hint = KeysHint;
        if (string.IsNullOrEmpty(hint.Text)) return;
        hint.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double available = TrimValuesRow.ColumnDefinitions[6].ActualWidth - hint.Margin.Left - hint.Margin.Right;
        hint.Visibility = hint.DesiredSize.Width - hint.Margin.Left - hint.Margin.Right <= available + 0.5
            ? Visibility.Visible : Visibility.Hidden;
    }

    public void SetRange(double duration, double start, double end)
    {
        _keyboardRangeDirty = false;
        _pendingTrackSeekSeconds = null;
        if (!TrimTimelineMath.TryCreate(duration, start, end, out _start, out _end))
        {
            _duration = _start = _end = 0;
            _committedStart = _committedEnd = 0;
            IsEnabled = false;
        }
        else
        {
            _duration = duration;
            _committedStart = _start;
            _committedEnd = _end;
            IsEnabled = true;
        }
        RefreshControls();
        RebuildMarkers();
    }

    /// <summary>Frames for the filmstrip (equal slices across the track), or none for a plain track.</summary>
    public void SetFilmstrip(IReadOnlyList<Brush>? frames)
    {
        Filmstrip.Children.Clear();
        if (frames is null || frames.Count == 0) return;
        Filmstrip.Columns = frames.Count;
        foreach (var brush in frames)
            Filmstrip.Children.Add(new Rectangle { Fill = brush, Stroke = Brushes.Transparent });
    }

    public int FilmstripFrameCount => Filmstrip.Children.Count;

    /// <summary>◆ markers (main's ClipMarker list): click seeks, right-click offers "Remove marker".</summary>
    public void SetMarkers(IReadOnlyList<ClipMarker>? markers)
    {
        _markers = markers ?? Array.Empty<ClipMarker>();
        RebuildMarkers();
    }

    public int MarkerCount => MarkerLayer.Children.Count;

    private void RangeCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTrack();

    // In's target sits before its boundary; Out's sits after it. Reserving
    // both targets keeps edge timestamps and very short ranges reachable.
    private double HandleTargetWidth => Math.Max(StartHandle.Width, EndHandle.Width);
    private double TravelWidth => Math.Max(1, RangeCanvas.ActualWidth - 2 * HandleTargetWidth);
    private double Position(double seconds) => _duration <= 0 ? 0 :
        Math.Clamp(seconds / _duration, 0, 1) * TravelWidth;
    private double SecondsAt(double canvasX) => _duration <= 0 ? 0 :
        Math.Clamp((canvasX - HandleTargetWidth) / TravelWidth, 0, 1) * _duration;
    public void SetPlayhead(double seconds) { _playhead = double.IsFinite(seconds) ? Math.Clamp(seconds, 0, _duration) : 0; UpdatePlayhead(); }
    public double Playhead => _playhead;

    private void UpdateTrack()
    {
        if (TrackBackground is null || StartHandle is null || EndHandle is null) return;
        double origin = HandleTargetWidth;
        double from = Position(_start);
        double to = Position(_end);
        TrackBackground.Width = TravelWidth;
        Canvas.SetLeft(TrackBackground, origin);
        // Outside the selection the filmstrip is dimmed; the selection keeps the sunset band.
        Canvas.SetLeft(OutsideBefore, origin);
        OutsideBefore.Width = Math.Max(0, from);
        Canvas.SetLeft(OutsideAfter, origin + to);
        OutsideAfter.Width = Math.Max(0, TravelWidth - to);
        Canvas.SetLeft(SelectedTrack, from + origin);
        SelectedTrack.Width = Math.Max(0, to - from);
        Canvas.SetLeft(StartHandle, from);
        Canvas.SetTop(StartHandle, 0);
        Canvas.SetLeft(EndHandle, to + origin);
        Canvas.SetTop(EndHandle, 0);
        PositionMarkers();
        UpdatePlayhead();
    }

    private void UpdatePlayhead()
    {
        if (PlayheadLine is null) return;
        Canvas.SetLeft(PlayheadLine, Position(_playhead) + HandleTargetWidth - PlayheadLine.Width / 2);
    }

    private void RebuildMarkers()
    {
        if (MarkerLayer is null) return;
        MarkerLayer.Children.Clear();
        if (_duration <= 0) return;
        foreach (var marker in _markers)
        {
            if (marker is null || !double.IsFinite(marker.PositionSeconds) || marker.PositionSeconds < 0 || marker.PositionSeconds > _duration)
                continue;
            var diamond = new Path
            {
                Data = Geometry.Parse("M4.5,0 L9,4.5 4.5,9 0,4.5Z"),
                Fill = (Brush)FindResource("Flick.Brush.Warning"),
                Stroke = (Brush)FindResource("Trim.Brush.MarkerEdge"),
                StrokeThickness = 1.5,
                Width = 9,
                Height = 9,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 0, 0),
                IsHitTestVisible = false
            };
            var target = new Border
            {
                Width = MarkerTarget,
                Height = 22,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Tag = marker,
                Child = diamond,
                ToolTip = marker.DisplayText + " · click to jump, right-click to remove"
            };
            System.Windows.Automation.AutomationProperties.SetName(target, "Marker " + marker.DisplayText);
            var remove = new MenuItem { Header = "Remove marker", Tag = marker };
            remove.Click += (_, _) => MarkerRemoveRequested?.Invoke(this, new TrimMarkerEventArgs(marker));
            target.ContextMenu = new ContextMenu { Items = { remove } };
            MarkerLayer.Children.Add(target);
        }
        PositionMarkers();
    }

    private void PositionMarkers()
    {
        if (MarkerLayer is null) return;
        foreach (UIElement child in MarkerLayer.Children)
            if (child is FrameworkElement { Tag: ClipMarker marker } target)
                Canvas.SetLeft(target, HandleTargetWidth + Position(marker.PositionSeconds) - MarkerTarget / 2);
    }

    private void RefreshControls()
    {
        if (StartTimeBox is null) return;
        _refreshing = true;
        StartTimeBox.Text = TrimTimelineMath.Format(_start);
        EndTimeBox.Text = TrimTimelineMath.Format(_end);
        _refreshing = false;
        _startTimeEdited = _endTimeEdited = false;
        SelectedDurationText.Text = _duration > 0 ? TrimTimelineMath.Format(_end - _start) : "0:00.00";
        UpdateTrack();
    }

    private void StartHandle_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_duration <= 0) return;
        ActiveHandleIsStart = true;
        _start = TrimTimelineMath.MoveStart(
            _start + e.HorizontalChange * _duration / TravelWidth, _end, _duration);
        RefreshControls();
        RangeChanging?.Invoke(this, EventArgs.Empty);
        ScrubRequested?.Invoke(this, new TrimSeekEventArgs(_start));
    }

    private void EndHandle_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_duration <= 0) return;
        ActiveHandleIsStart = false;
        _end = TrimTimelineMath.MoveEnd(
            _end + e.HorizontalChange * _duration / TravelWidth, _start, _duration);
        RefreshControls();
        RangeChanging?.Invoke(this, EventArgs.Empty);
        ScrubRequested?.Invoke(this, new TrimSeekEventArgs(_end));
    }

    private void Handle_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled) { Commit(); return; }
        _start = _committedStart;
        _end = _committedEnd;
        RefreshControls();
        RangeReverted?.Invoke(this, EventArgs.Empty);
    }

    private void Handle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ActiveHandleIsStart = ReferenceEquals(sender, StartHandle);
        ((Thumb)sender).Focus();
    }

    private void Handle_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        ActiveHandleIsStart = ReferenceEquals(sender, StartHandle);

    private void Handle_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.Escape && modifiers == ModifierKeys.None && CancelPendingKeyboardRange())
        {
            e.Handled = true;
            return;
        }
        if (modifiers is not (ModifierKeys.None or ModifierKeys.Control)) return;
        if (MoveHandle(ReferenceEquals(sender, StartHandle), e.Key,
            modifiers == ModifierKeys.Control)) e.Handled = true;
    }

    internal bool CancelPendingKeyboardRange()
    {
        if (!_keyboardRangeDirty) return false;
        _keyboardRangeDirty = false;
        _start = _committedStart;
        _end = _committedEnd;
        RefreshControls();
        RangeReverted?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private bool MoveHandle(bool startHandle, Key key, bool coarse) =>
        MoveHandleCore(startHandle, key, coarse, emitScrub: true);

    private bool MoveHandleCore(bool startHandle, Key key, bool coarse, bool emitScrub)
    {
        if (_duration <= 0) return false;
        double step = coarse ? TrimTimelineMath.KeyboardCoarseStep : TrimTimelineMath.KeyboardFineStep;
        double current = startHandle ? _start : _end;
        double desired = key switch
        {
            Key.Left => current - step,
            Key.Right => current + step,
            Key.Home => 0,
            Key.End => _duration,
            _ => double.NaN
        };
        if (!double.IsFinite(desired)) return false;
        ActiveHandleIsStart = startHandle;
        if (startHandle)
            _start = TrimTimelineMath.MoveStart(desired, _end, _duration);
        else
            _end = TrimTimelineMath.MoveEnd(desired, _start, _duration);
        RefreshControls();
        _keyboardRangeDirty = true;
        RangeChanging?.Invoke(this, EventArgs.Empty);
        if (emitScrub) ScrubRequested?.Invoke(this, new TrimSeekEventArgs(startHandle ? _start : _end));
        return true;
    }

    /// <summary>
    /// Shift+←/→ in the editor: moves the active handle by 0.1 s and commits at once (one
    /// keypress is one completed edit). Returns the handle's new time, or NaN when inactive.
    /// </summary>
    public double NudgeActiveHandle(int direction)
    {
        if (_duration <= 0 || direction == 0) return double.NaN;
        bool start = ActiveHandleIsStart;
        if (!MoveHandleCore(start, direction < 0 ? Key.Left : Key.Right, coarse: false, emitScrub: false)) return double.NaN;
        CommitKeyboardRange();
        return start ? _start : _end;
    }

    private void Handle_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_keyboardRangeDirty && e.Key is Key.Left or Key.Right or Key.Home or Key.End)
        {
            CommitKeyboardRange();
            e.Handled = true;
        }
    }

    private void Handle_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitKeyboardRange();

    private void CommitKeyboardRange()
    {
        if (!_keyboardRangeDirty) return;
        _keyboardRangeDirty = false;
        Commit(); // One completed held-key action, rather than each repeat.
    }

    private void TimeBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitTimeBoxes();
            Keyboard.ClearFocus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            RefreshControls();
            RangeReverted?.Invoke(this, EventArgs.Empty);
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void TimeBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        => CommitTimeBoxes();
    private void TimeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_refreshing || _duration <= 0) return;
        if (ReferenceEquals(sender, StartTimeBox)) _startTimeEdited = true;
        if (ReferenceEquals(sender, EndTimeBox)) _endTimeEdited = true;
        RangeChanging?.Invoke(this, EventArgs.Empty);
    }

    private void Track_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_duration <= 0) return;
        DependencyObject? source = e.OriginalSource as DependencyObject;
        while (source != null && !ReferenceEquals(source, RangeCanvas))
        {
            if (source is Thumb) return;
            if (source is FrameworkElement { Tag: ClipMarker marker })
            {
                SetPlayhead(marker.PositionSeconds);
                SeekRequested?.Invoke(this, new TrimSeekEventArgs(marker.PositionSeconds));
                e.Handled = true;
                return;
            }
            source = VisualTreeHelper.GetParent(source);
        }
        double seconds = SecondsAt(e.GetPosition(RangeCanvas).X);
        SetPlayhead(seconds);
        _lastTrackScrubTickMs = Environment.TickCount64;
        _pendingTrackSeekSeconds = null;
        SeekRequested?.Invoke(this, new(seconds));
        e.Handled = true;
        // Keep following the pointer until release: dragging along the track scrubs.
        _scrubbing = RangeCanvas.CaptureMouse();
    }

    private void Track_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_scrubbing || e.LeftButton != MouseButtonState.Pressed || _duration <= 0) return;
        double seconds = SecondsAt(e.GetPosition(RangeCanvas).X);
        if (Math.Abs(seconds - _playhead) < 1e-6) return;
        SetPlayhead(seconds);
        long now = Environment.TickCount64;
        if (now - _lastTrackScrubTickMs >= TrackScrubIntervalMs)
        {
            _lastTrackScrubTickMs = now;
            _pendingTrackSeekSeconds = null;
            SeekRequested?.Invoke(this, new TrimSeekEventArgs(seconds));
        }
        else
        {
            _pendingTrackSeekSeconds = seconds;
        }
    }

    private void Track_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        RangeCanvas.ReleaseMouseCapture();
        FlushPendingTrackSeek();
    }

    private void Track_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _scrubbing = false;
        FlushPendingTrackSeek();
    }

    private void FlushPendingTrackSeek()
    {
        if (_pendingTrackSeekSeconds is not { } pending) return;
        _pendingTrackSeekSeconds = null;
        _lastTrackScrubTickMs = Environment.TickCount64;
        SeekRequested?.Invoke(this, new TrimSeekEventArgs(pending));
    }

    private void CommitTimeBoxes()
    {
        if (_duration <= 0 || (!_startTimeEdited && !_endTimeEdited)) return;
        // The display rounds to hundredths. Reparse only fields the user edited,
        // so focus changes and editing Out preserve an exact In timestamp.
        double s = _start, t = _end;
        if ((_startTimeEdited && !TrimTimelineMath.TryParseTime(StartTimeBox.Text, out s)) ||
            (_endTimeEdited && !TrimTimelineMath.TryParseTime(EndTimeBox.Text, out t)) ||
            s < 0 || t <= s)
        {
            RefreshControls(); // Reject rather than persist an invalid range.
            RangeReverted?.Invoke(this, EventArgs.Empty);
            return;
        }
        var validation = TrimValidator.Validate(s, t, _duration);
        if (!validation.IsValid)
        {
            RefreshControls(); // Reject rather than persist an invalid or too-short range.
            RangeReverted?.Invoke(this, EventArgs.Empty);
            return;
        }
        _start = validation.ValidatedStart;
        _end = validation.ValidatedEnd;
        RefreshControls();
        Commit();
    }

    /// <summary>Restores the entire recording (the editor's "Reset trim").</summary>
    public void ResetSelection() => ResetTrim_Click(this, new RoutedEventArgs());

    private void ResetTrim_Click(object sender, RoutedEventArgs e)
    {
        if (_duration <= 0) return;
        _start = 0;
        _end = _duration;
        RefreshControls();
        Commit();
    }

    private void Commit()
    {
        if (_duration <= 0) return;
        if (Math.Abs(_start - _committedStart) < 1e-7 &&
            Math.Abs(_end - _committedEnd) < 1e-7)
        { RangeReverted?.Invoke(this, EventArgs.Empty); return; }
        if (!TrimValidator.Validate(_start, _end, _duration).IsValid)
        {
            _start = _committedStart;
            _end = _committedEnd;
            RefreshControls();
            RangeReverted?.Invoke(this, EventArgs.Empty);
            return;
        }
        // Change is announced only after the user completes an intentional edit.
        _committedStart = _start;
        _committedEnd = _end;
        RangeCommitted?.Invoke(this, new TrimRangeCommittedEventArgs(_start, _end));
    }
}
