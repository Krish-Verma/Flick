using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalClip.App.ViewModels;
using LocalClip.App.Views.Components;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using Brush = System.Windows.Media.Brush;

namespace LocalClip.App.Views;

/// <summary>Trim, markers, the timeline filmstrip and clip details (main's organization model).</summary>
public partial class EditorView
{
    private CancellationTokenSource? _filmstripCancellation;
    private DispatcherTimer? _filmstripDebounceTimer;
    private int _filmstripDispatchQueued;

    private void SaveOrganization_Click(object sender, RoutedEventArgs e) => _vm.SaveOrganization();
    private void ToggleFavorite_Click(object sender, RoutedEventArgs e) { if (!_editor.IsRewind) _vm.ToggleFavorite(); }

    /// <summary>The playhead on the original's timeline (export and mix previews start at their trim in point).</summary>
    private double OriginalPlayhead => Math.Clamp(_playerPosition +
        (_playerView is PlayerView.Exported or PlayerView.AudioMix ? _previewOriginalStartSeconds : 0),
        0, CurrentClip?.DurationSeconds ?? 0);

    /// <summary>Seeks the original, loading it paused when another preview (or nothing) is loaded.</summary>
    private void SeekOriginal(double seconds)
    {
        if (CurrentClip is not { } clip || !NativePreviewAllowed) return;
        seconds = Math.Clamp(seconds, 0, clip.DurationSeconds);
        if (_playerView is PlayerView.Exported or PlayerView.AudioMix || VideoPlayer.Source == null)
        {
            if (!SetPreviewSource(clip.OriginalFilePath, PlayerView.Original, startPlaying: false))
                return;
        }
        if (_playerView is not (PlayerView.Original or PlayerView.LocalCopy) || VideoPlayer.Source == null) return;
        _playerLength = Math.Max(_playerLength, clip.DurationSeconds);
        SeekPlayer(seconds);
    }

    private void RefreshTrimFromModel()
    {
        var clip = CurrentClip;
        TrimTimeline.SetRange(clip?.DurationSeconds ?? 0, clip?.TrimStartSeconds ?? 0, clip?.TrimEndSeconds ?? 0);
        TrimTimeline.SetPlayhead(OriginalPlayhead);
        UpdateRewindSelection();
    }

    /// <summary>
    /// Applies a trim. A library clip persists through main's ApplyTrim (with undo); a Rewind
    /// snapshot keeps the range in memory until Keep selection.
    /// </summary>
    private bool ApplyTrimRange(double start, double end)
    {
        if (CurrentClip is not { } clip) return false;
        if (_editor.IsRewind)
        {
            if (!TrimTimelineMath.TryCreate(clip.DurationSeconds, start, end, out double s, out double t)) return false;
            clip.TrimStartSeconds = s;
            clip.TrimEndSeconds = t;
            RefreshTrimFromModel();
            return true;
        }
        if (!_vm.ApplyTrim(start, end)) { RefreshTrimFromModel(); return false; }
        RefreshTrimFromModel();
        if (_playerView == PlayerView.Exported) ShowOriginalPreview(startPlaying: false);
        return true;
    }

    private void SetTrimIn_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentClip is not { } clip || clip.DurationSeconds < TrimTimelineMath.MinSelectionSeconds) return;
        double end = TrimTimeline.SelectionEnd > 0 ? TrimTimeline.SelectionEnd : clip.DurationSeconds;
        ApplyTrimRange(TrimTimelineMath.MoveStart(OriginalPlayhead, end, clip.DurationSeconds), end);
    }

    private void SetTrimOut_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentClip is not { } clip || clip.DurationSeconds < TrimTimelineMath.MinSelectionSeconds) return;
        double start = TrimTimeline.SelectionStart;
        ApplyTrimRange(start, TrimTimelineMath.MoveEnd(OriginalPlayhead, start, clip.DurationSeconds));
    }

    private void UndoTrim_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.IsRewind) return;
        if (_vm.UndoTrim()) RefreshTrimFromModel();
    }

    private void ResetTrim_Click(object sender, RoutedEventArgs e) => TrimTimeline.ResetSelection();

    private void AddMarker_Click(object sender, RoutedEventArgs e)
    {
        if (!_editor.IsRewind) _vm.AddMarker(OriginalPlayhead);
    }

    private void SeekMarker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ClipMarker marker } &&
            _vm.SelectedClip?.Markers.Exists(existing => ReferenceEquals(existing, marker)) == true)
            SeekOriginal(marker.PositionSeconds);
    }

    private void RemoveMarker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ClipMarker marker }) _vm.RemoveMarker(marker);
    }

    private void TrimTimeline_MarkerRemoveRequested(object? sender, TrimMarkerEventArgs e)
    {
        if (!_editor.IsRewind) _vm.RemoveMarker(e.Marker);
    }

    private async void LoadFilmstrip_Click(object sender, RoutedEventArgs e)
    {
        if (!_editor.IsRewind) await _vm.LoadFilmstripAsync();
    }

    private void TrimTimeline_RangeCommitted(object? sender, TrimRangeCommittedEventArgs e) => ApplyTrimRange(e.Start, e.End);
    private void TrimTimeline_RangeChanging(object? sender, EventArgs e)
    {
        if (_editor.IsRewind) UpdateRewindSelection();
        else _vm.ReportUnsavedTrim();
    }
    private void TrimTimeline_RangeReverted(object? sender, EventArgs e)
    {
        if (_editor.IsRewind) UpdateRewindSelection();
        else _vm.ReportRevertedTrim();
    }
    private void TrimTimeline_SeekRequested(object? sender, TrimSeekEventArgs e) => SeekOriginal(e.Seconds);

    /// <summary>Dragging a handle scrubs the video to that frame (spec 5.3); playback pauses first.</summary>
    private void TrimTimeline_ScrubRequested(object? sender, TrimSeekEventArgs e)
    {
        PausePlayback();
        SeekOriginal(e.Seconds);
    }

    // ---- Timeline filmstrip: the idle sprite strip, or main's on-demand frames ----

    private void FilmstripFramesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ScheduleTimelineFilmstripUpdate();

    private void OnSpriteReady(string clipId)
    {
        void Apply() { if (!_editor.IsRewind && _vm.SelectedClip?.Id == clipId) ScheduleTimelineFilmstripUpdate(); }
        if (Dispatcher.CheckAccess()) Apply();
        else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(Apply));
    }

    private void ScheduleTimelineFilmstripUpdate()
    {
        if (!_initialized || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess())
        {
            if (Interlocked.Exchange(ref _filmstripDispatchQueued, 1) == 0)
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    Interlocked.Exchange(ref _filmstripDispatchQueued, 0);
                    ScheduleTimelineFilmstripUpdate();
                }));
            return;
        }
        if (!IsVisible)
        {
            // No timers while hidden (spec 6.1): apply directly without starting a sprite load.
            LoadTimelineFilmstrip();
            return;
        }
        _filmstripDebounceTimer ??= CreateFilmstripDebounceTimer();
        _filmstripDebounceTimer.Stop();
        _filmstripDebounceTimer.Start();
    }

    private DispatcherTimer CreateFilmstripDebounceTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            LoadTimelineFilmstrip();
        };
        return timer;
    }

    private void CancelFilmstripLoad()
    {
        _filmstripDebounceTimer?.Stop();
        var pending = Interlocked.Exchange(ref _filmstripCancellation, null);
        if (pending == null) return;
        try { pending.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Fills the timeline with frames: main's decoded frames for this clip when loaded, otherwise
    /// the idle sprite strip (read and decoded off the UI thread by SpriteService). Nothing loads
    /// while the editor is hidden, and a Rewind snapshot shows a plain track.
    /// </summary>
    private void LoadTimelineFilmstrip()
    {
        if (!_initialized) return;
        CancelFilmstripLoad();
        var clip = _vm.SelectedClip;
        if (_editor.IsRewind || clip == null) { TrimTimeline.SetFilmstrip(null); return; }
        var decoded = _vm.FilmstripFrames.Where(frame => frame.ClipId == clip.Id).ToList();
        if (decoded.Count > 0)
        {
            TrimTimeline.SetFilmstrip(decoded.Select(frame => (Brush)Frozen(new ImageBrush(frame.Image) { Stretch = Stretch.UniformToFill })).ToList());
            return;
        }
        TrimTimeline.SetFilmstrip(null);
        if (_sprites == null || !IsVisible) return;
        var cancellation = new CancellationTokenSource();
        _filmstripCancellation = cancellation;
        _ = ApplySpriteStripAsync(clip, cancellation);
    }

    private async Task ApplySpriteStripAsync(ClipMetadata clip, CancellationTokenSource cancellation)
    {
        try
        {
            BitmapSource? strip = await _sprites!.GetAsync(clip, cancellation.Token);
            if (strip == null || cancellation.IsCancellationRequested || !ReferenceEquals(_vm.SelectedClip, clip) || _editor.IsRewind) return;
            var frames = new List<Brush>(SpriteStrip.FrameCount);
            for (int i = 0; i < SpriteStrip.FrameCount; i++)
                frames.Add(Frozen(new ImageBrush(strip)
                {
                    ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                    Viewbox = new Rect(SpriteStrip.ViewboxX(i), 0, 1d / SpriteStrip.FrameCount, 1),
                    Stretch = Stretch.UniformToFill
                }));
            TrimTimeline.SetFilmstrip(frames);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Services.FlickLog.Write("Editor", "Timeline frames unavailable: " + error.Message); }
        finally
        {
            Interlocked.CompareExchange(ref _filmstripCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }

    // ---- Recent exports ----

    private bool _selectingRecentExport;
    private void RecentExport_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_selectingRecentExport || sender is not ComboBox { SelectedItem: RecentClipExport recent } selector) return;
        _selectingRecentExport = true;
        try
        {
            if (!_vm.IsExporting && _vm.SelectRecentExport(recent.ClipId))
            {
                UpdateSharePresetSelection();
                _vm.ActivateSharePresentation();
            }
        }
        finally { selector.SelectedIndex = -1; _selectingRecentExport = false; }
    }
}
