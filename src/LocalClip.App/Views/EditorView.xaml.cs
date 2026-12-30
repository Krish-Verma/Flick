using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.App.ViewModels;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views;

/// <summary>
/// The Flick 1.1 editor (spec 5.3): video, transport and timeline on the left; Share, Audio
/// and Details in a 320 px glass panel on the right. Rewind mode plays a temporary snapshot
/// of the live buffer. Main's player rules are kept: no decoder until Play or an explicit
/// preview, the player is released whenever the editor or window is hidden, and native
/// preview is refused while capture is starting, a diagnostic runs, or the shell is busy.
/// </summary>
public partial class EditorView : UserControl
{
    private MainViewModel _vm = null!;
    private EditorViewModel _editor = null!;
    private SpriteService? _sprites;
    private Func<bool> _hostBusy = () => false;
    private readonly DispatcherTimer _playerTimer;
    private readonly DispatcherTimer _previewOpenTimeout;
    private ClipMetadata? _observedClip;
    private bool _updatingExportCap;
    private enum PlayerView { Original, Exported, LocalCopy, AudioMix }
    private PlayerView _playerView = PlayerView.Original;
    /// <summary>Position inside the media that is loaded (an export or mix preview starts at the trim in point).</summary>
    private double _playerPosition;
    private double _playerLength;
    private double _previewOriginalStartSeconds;
    private double? _pendingSeekSeconds;
    private bool _mediaOpened;
    private CancellationTokenSource? _previewCancellation;
    private bool _previewWasReencoded;
    private bool _playerIsPlaying;
    // Only the selected poster is unloaded while hidden; the library and the editing
    // model are preserved for instant tray restoration.
    private bool _posterCacheDetached;
    private bool _initialized;

    /// <summary>The back button or Esc: the shell returns to the shelf.</summary>
    public event Action? BackRequested;
    /// <summary>The selected clip was deleted from the editor's menu.</summary>
    /// <summary>The user asked to delete (or remove) the open clip; the shell runs the shelf's Undo flow.</summary>
    public event Action<ClipMetadata>? DeleteRequested;

    public EditorView()
    {
        InitializeComponent();
        // Runs only while playing and visible (spec 6.1); 100 ms keeps the tenths clock honest.
        _playerTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        _playerTimer.Tick += PlayerTimer_Tick;
        _previewOpenTimeout = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(10) };
        _previewOpenTimeout.Tick += PreviewOpenTimeout_Tick;
    }

    internal MediaElement Player => VideoPlayer;
    internal bool IsPlaying => _playerIsPlaying;
    internal EditorViewModel Model => _editor;
    internal bool IsRewind => _initialized && _editor.IsRewind;
    /// <summary>The clip on screen: the Rewind snapshot in Rewind mode, otherwise the selected clip.</summary>
    private ClipMetadata? CurrentClip => _editor?.Clip;

    /// <summary>Called once by the shell before the view is shown.</summary>
    internal void Initialize(MainViewModel vm, Func<bool> hostBusy, SpriteService? sprites = null)
    {
        if (_initialized) return;
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _hostBusy = hostBusy ?? (() => false);
        _sprites = sprites;
        _editor = new EditorViewModel(vm, Dispatcher);
        _initialized = true;
        DataContext = _editor;
        _vm.PropertyChanged += EditorPresentationChanged;
        _editor.PropertyChanged += EditorModelChanged;
        _vm.FilmstripFrames.CollectionChanged += FilmstripFramesChanged;
        if (_sprites != null) _sprites.SpriteReady += OnSpriteReady;
        UpdateSharePresetSelection();
        ResetPlayerForSelection();
    }

    /// <summary>Stops observing the model and releases the player (window closing).</summary>
    internal void Shutdown()
    {
        if (!_initialized) return;
        _vm.PropertyChanged -= EditorPresentationChanged;
        _editor.PropertyChanged -= EditorModelChanged;
        _vm.FilmstripFrames.CollectionChanged -= FilmstripFramesChanged;
        if (_sprites != null) _sprites.SpriteReady -= OnSpriteReady;
        _playerTimer.Stop();
        _previewOpenTimeout.Stop();
        AttachClipObserver(null);
        CancelFilmstripLoad();
        CancelPendingPreview();
        ReleaseVideoPlayer();
        _editor.Dispose(); // Cancels a frame grab in progress.
    }

    private void EditorPresentationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.CheckAccess())
        {
            ApplyEditorPresentationChange(args.PropertyName);
            return;
        }
        // Bindings marshal model notifications themselves; this manual observer must too.
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind,
                new Action(() => ApplyEditorPresentationChange(args.PropertyName)));
    }

    private void ApplyEditorPresentationChange(string? propertyName)
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (propertyName is nameof(MainViewModel.CaptureStatus) or nameof(MainViewModel.HealthStatusText)
            or nameof(MainViewModel.IsRecordingDiagnosticRunning) or nameof(MainViewModel.CanControlReplay)
            or nameof(MainViewModel.CaptureStateText))
        {
            UpdateSelectedAvailabilityUi(refreshPoster: false);
            if (_vm.CaptureStatus == "Starting" || _vm.IsRecordingDiagnosticRunning)
            {
                // A real gameplay session always outranks a preview decoder.
                _previewCancellation?.Cancel();
                SuspendPlayback(clearSource: true);
            }
        }
        else if (propertyName == nameof(MainViewModel.SelectedClipAvailabilityRevision))
        {
            if (!_editor.IsRewind) UpdateSelectedAvailabilityUi(refreshPoster: true);
        }
        else if (propertyName is nameof(MainViewModel.IsCaptureActive) or nameof(MainViewModel.IsImporting)
            or nameof(MainViewModel.IsExporting) or nameof(MainViewModel.IsBackgroundWorkActive))
        {
            UpdateSelectedAvailabilityUi(refreshPoster: false);
            if (propertyName == nameof(MainViewModel.IsExporting)) UpdateSharePresetSelection();
        }
        else if (propertyName == nameof(MainViewModel.AudioMixRevision))
        {
            CancelPendingPreview();
            if (_playerView is PlayerView.Exported or PlayerView.LocalCopy or PlayerView.AudioMix) ShowOriginalPreview(startPlaying: false);
        }
        else if (propertyName == nameof(MainViewModel.SelectedClip))
        {
            // Rewind plays its own snapshot; a library reload underneath never replaces it.
            if (_editor.IsRewind) return;
            ResetPlayerForSelection();
        }
        else if (propertyName == nameof(MainViewModel.ClipMarkers))
        {
            if (!_editor.IsRewind) TrimTimeline.SetMarkers(_vm.SelectedClip?.Markers);
            UpdateListStates();
        }
        else if (propertyName is nameof(MainViewModel.EditorSaveState) or nameof(MainViewModel.HasUnsavedOrganization))
        {
            UpdateDetailsFacts();
        }
        else if (propertyName == nameof(MainViewModel.TargetSizeMb))
        {
            UpdateSharePresetSelection();
        }
        else if (propertyName == nameof(MainViewModel.IsExportReady) &&
                 !_vm.IsExportReady && _playerView == PlayerView.Exported)
        {
            // The export became stale after edits: never preview it as ready. The side
            // panel stays exactly where it is; only the player falls back to the original.
            SuspendPlayback(clearSource: true);
            _playerView = PlayerView.Original;
            _previewWasReencoded = false;
            UpdatePreviewModeSwitch();
            UpdateSelectedAvailabilityUi(refreshPoster: true);
        }
    }

    private void EditorModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(EditorViewModel.PreviewSpeed) && _playerIsPlaying) ApplySpeed();
        else if (args.PropertyName == nameof(EditorViewModel.IsSavingFrame)) UpdateSelectedAvailabilityUi(refreshPoster: false);
    }

    private void BtnBackToLibrary_Click(object sender, RoutedEventArgs e) => RequestBack();

    /// <summary>Keyboard focus lands on the play button once the editor is on screen.</summary>
    internal void FocusDefault() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsVisible) return;
            if (BtnPlayPause.IsEnabled && BtnPlayPause.IsVisible) BtnPlayPause.Focus();
            else BtnBackToLibrary.Focus();
        }));

    /// <summary>The shell shows the editor: Share starts observing the clip (no export, no post).</summary>
    internal void ActivatePanel()
    {
        if (!_initialized) return;
        if (!_editor.IsRewind) _vm.ActivateSharePresentation();
        _editor.OnWindowShown();
    }

    /// <summary>Details from a card menu: scrolls the panel to Details and focuses the game label.</summary>
    internal void OpenClipDetails()
    {
        if (_editor.IsRewind) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsVisible) return;
            ClipDetailsPanel.BringIntoView();
            TxtGameLabel.Focus();
        }));
    }

    /// <summary>"Export as…" from a card menu: the Share section is always open; focus its primary action.</summary>
    internal void OpenShareTool()
    {
        if (_editor.IsRewind) return;
        _vm.ActivateSharePresentation();
        UpdateSharePresetSelection();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsVisible) return;
            SidePanelScroll.ScrollToTop();
            if (BtnExport.IsEnabled) BtnExport.Focus();
        }));
    }

    private void OpenClipDetails_Click(object sender, RoutedEventArgs e) => OpenClipDetails();

    /// <summary>
    /// The editor is leaving the screen: menus close, Share stops observing, and an open Rewind
    /// snapshot is discarded behind the shell's Undo (a Keep in progress deletes it itself).
    /// </summary>
    internal void CloseEditorContext()
    {
        if (!_initialized) return;
        if (ClipActionsMenu.IsOpen) ClipActionsMenu.IsOpen = false;
        _vm.DeactivateSharePresentation();
        _vm.ClearFilmstrip();
        CancelFilmstripLoad();
        if (_editor.IsKeepingRewind) _editor.LeaveRewind();
        else if (_editor.IsRewind) DiscardOpenRewind();
        _editor.DismissSnackbar();
    }

    /// <summary>The window is on screen again: the snackbar may time out again.</summary>
    internal void OnWindowShown()
    {
        if (_initialized) _editor.OnWindowShown();
    }

    /// <summary>Spec 6.1: hidden window, no timers. The shell releases the player separately.</summary>
    internal void OnWindowHidden()
    {
        if (!_initialized) return;
        _editor.OnWindowHidden(); // Also cancels a frame grab in progress.
        CancelFilmstripLoad();
    }

    internal void SuspendPlayback(bool clearSource)
    {
        if (!_initialized) return;
        _vm.ClearFilmstrip();
        if (clearSource)
        {
            _previewOpenTimeout.Stop();
            CancelPendingPreview();
        }
        _playerTimer.Stop();
        if (VideoPlayer is null) return;
        if (clearSource)
        {
            ReleaseVideoPlayer();
            bool poster = !_editor.IsRewind && CurrentClip?.IsAvailableForUi == true;
            PlayerPoster.Visibility = poster ? Visibility.Visible : Visibility.Collapsed;
            PlayerPosterHint.Visibility = CurrentClip?.IsAvailableForUi == true ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            try { VideoPlayer.Stop(); }
            catch (Exception) { /* Safe display-only teardown. */ }
        }
        _playerIsPlaying = false;
        SetPlayContent("Play");
    }

    /// <summary>
    /// Stops and closes the MediaElement before clearing its Source so Windows releases the
    /// underlying file handle immediately (required before deletes, renames, or Rewind cleanup).
    /// </summary>
    private void ReleaseVideoPlayer()
    {
        _mediaOpened = false;
        _pendingSeekSeconds = null;
        if (VideoPlayer is null) return;
        try { VideoPlayer.Stop(); } catch (Exception) { /* Safe display-only teardown. */ }
        try { VideoPlayer.Close(); } catch (Exception) { /* Safe display-only teardown. */ }
        try { VideoPlayer.Source = null; } catch (Exception) { /* Safe display-only teardown. */ }
    }

    internal void ReleasePosterWhileHidden()
    {
        if (_posterCacheDetached) return;
        System.Windows.Data.BindingOperations.ClearBinding(PlayerPoster, AsyncThumbnail.PathProperty);
        AsyncThumbnail.SetPath(PlayerPoster, ""); // Cancels and releases only decoded still pixels.
        _posterCacheDetached = true;
    }

    internal void RestorePosterAfterShow()
    {
        if (!_posterCacheDetached) return;
        System.Windows.Data.BindingOperations.SetBinding(PlayerPoster, AsyncThumbnail.PathProperty,
            new System.Windows.Data.Binding("Main.SelectedClip.ThumbnailPath"));
        _posterCacheDetached = false;
    }

    // WPF native preview first. An explicit, bounded local MP4 can be created when this PC
    // cannot decode the original MKV.
    internal void CancelPendingPreview()
    {
        var pending = _previewCancellation;
        _previewCancellation = null;
        if (pending != null)
        {
            // The in-flight async method owns disposal in its finally block.
            try { pending.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (BtnBuildPreview != null && _initialized)
        {
            BtnBuildPreview.Content = "Create preview";
            BtnBuildPreview.IsEnabled = CurrentClip?.IsAvailableForUi == true;
        }
        if (_initialized) UpdateSelectedAvailabilityUi(refreshPoster: false);
    }

    internal void ResetPlayerForSelection()
    {
        if (!_initialized) return;
        CancelPendingPreview();
        _previewOpenTimeout.Stop();
        _playerTimer.Stop();
        _playerIsPlaying = false;
        ReleaseVideoPlayer();
        PlayerPoster.Visibility = Visibility.Collapsed;
        PlayerPosterHint.Visibility = Visibility.Collapsed;
        SetPlayContent("Play");
        _playerView = PlayerView.Original;
        _previewWasReencoded = false;
        _previewOriginalStartSeconds = 0;
        UpdatePreviewModeSwitch();

        var clip = CurrentClip;
        AttachClipObserver(clip);
        TrimTimeline.SetRange(clip?.DurationSeconds ?? 0, clip?.TrimStartSeconds ?? 0, clip?.TrimEndSeconds ?? 0);
        TrimTimeline.SetMarkers(_editor.IsRewind ? null : clip?.Markers);
        _playerPosition = 0;
        _playerLength = clip?.DurationSeconds ?? 0;
        TrimTimeline.SetPlayhead(0);
        UpdateTransportClock();
        UpdateSelectedAvailabilityUi(refreshPoster: true);
        UpdateDetailsFacts();
        UpdateRewindSelection();
        LoadTimelineFilmstrip();
        // Important: assigning MediaElement.Source opens a decoder even without
        // Play(). Keep it null until playback is explicitly requested.
    }

    private void SetPlayContent(string content)
    {
        if (BtnPlayPause != null) BtnPlayPause.Content = content;
        if (BtnPlayPoster != null) BtnPlayPoster.Content = content;
    }

    private bool SetPreviewSource(string path, PlayerView mode, bool startPlaying, double? originalStartSeconds = null)
    {
        if (!NativePreviewAllowed) return false;
        if (!File.Exists(path))
        {
            _vm.StatusDetails = "Preview unavailable · reconnect the original";
            return false;
        }
        _playerTimer.Stop();
        _previewOpenTimeout.Stop();
        _playerIsPlaying = false;
        ReleaseVideoPlayer();
        bool keepPoster = !_editor.IsRewind && CurrentClip?.IsAvailableForUi == true;
        PlayerPoster.Visibility = keepPoster ? Visibility.Visible : Visibility.Collapsed;
        PlayerPosterHint.Visibility = Visibility.Collapsed;
        _playerPosition = 0;
        _playerLength = 0;
        try { VideoPlayer.Source = new Uri(path); }
        catch (Exception)
        {
            _vm.StatusDetails = "Preview unavailable · reconnect the original";
            return false;
        }
        _playerView = mode;
        _previewOriginalStartSeconds = mode is PlayerView.Exported or PlayerView.AudioMix
            ? Math.Max(0, originalStartSeconds ?? CurrentClip?.TrimStartSeconds ?? 0) : 0;
        if (startPlaying && _editor.LoopPlayback && mode is PlayerView.Original or PlayerView.LocalCopy)
        {
            var (start, end) = LoopRange();
            double from = EditorPlayback.PlayFrom(0, start, end);
            if (from > 0.001) _pendingSeekSeconds = from;
        }
        UpdatePreviewModeSwitch();
        SetPlayContent("Play");
        PreviewFallbackPanel.Visibility = Visibility.Collapsed;
        if (startPlaying) StartPlayback();
        return true;
    }

    private void StartPlayback()
    {
        try { VideoPlayer.Play(); }
        catch (Exception)
        {
            ShowPlaybackFallback();
            return;
        }
        _playerIsPlaying = true;
        ApplySpeed();
        SetPlayContent("Pause");
        _playerTimer.Start();
        if (!VideoPlayer.HasVideo || VideoPlayer.NaturalVideoWidth <= 0)
        {
            _previewOpenTimeout.Stop();
            _previewOpenTimeout.Start();
        }
    }

    private void PreviewSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (PreviewSurfaceContent.ActualWidth > 0 && PreviewSurfaceContent.ActualHeight > 0)
            PreviewSurfaceClip.Rect = new Rect(0, 0, PreviewSurfaceContent.ActualWidth, PreviewSurfaceContent.ActualHeight);
    }

    private void PausePlayback()
    {
        _previewOpenTimeout.Stop();
        if (!_playerIsPlaying) return;
        try { VideoPlayer.Pause(); } catch (Exception) { }
        _playerIsPlaying = false;
        _playerTimer.Stop();
        SetPlayContent("Play");
        SyncPositionFromPlayer();
    }

    /// <summary>Preview speed (0.5×/1×/2×) applies to playback only, set after Play.</summary>
    private void ApplySpeed()
    {
        try { VideoPlayer.SpeedRatio = _editor.PreviewSpeed; } catch (Exception) { }
    }

    private void ShowOriginalPreview(bool startPlaying)
    {
        var clip = CurrentClip;
        if (clip is null || !File.Exists(clip.OriginalFilePath))
        {
            _vm.StatusDetails = "Original video offline · reconnect its folder";
            return;
        }
        if (startPlaying)
        {
            if (!SetPreviewSource(clip.OriginalFilePath, PlayerView.Original, startPlaying: true))
                return;
        }
        else
            ResetPlayerForSelection(); // An inactive editor keeps the cheap poster.
        _vm.StatusDetails = "Original preview · recorded audio · use Preview mix for current edits";
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        _previewOpenTimeout.Stop();
        if (!VideoPlayer.HasVideo || VideoPlayer.NaturalVideoWidth <= 0)
        {
            ShowPlaybackFallback();
            return;
        }
        _mediaOpened = true;
        PlayerPoster.Visibility = Visibility.Collapsed;
        PlayerPosterHint.Visibility = Visibility.Collapsed;
        if (VideoPlayer.NaturalDuration.HasTimeSpan) _playerLength = VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds;
        PreviewFallbackPanel.Visibility = Visibility.Collapsed;
        if (_pendingSeekSeconds is { } pending)
        {
            _pendingSeekSeconds = null;
            double target = _playerLength > 0 ? Math.Clamp(pending, 0, _playerLength) : pending;
            SeekPlayer(target);
        }
        else
        {
            UpdateTransportClock();
        }
    }

    private void PreviewOpenTimeout_Tick(object? sender, EventArgs e)
    {
        _previewOpenTimeout.Stop();
        if (!_initialized || VideoPlayer.Source == null) return;
        if (VideoPlayer.HasVideo && VideoPlayer.NaturalVideoWidth > 0) return;
        ShowPlaybackFallback();
    }

    private void AttachClipObserver(ClipMetadata? clip)
    {
        if (ReferenceEquals(_observedClip, clip)) return;
        if (_observedClip != null) _observedClip.PropertyChanged -= OnObservedClipPropertyChanged;
        _observedClip = clip;
        if (_observedClip != null) _observedClip.PropertyChanged += OnObservedClipPropertyChanged;
    }

    private void OnObservedClipPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ClipMetadata.ThumbnailPath) || _editor?.IsRewind == true) return;
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(() => OnObservedClipPropertyChanged(sender, args)); return; }
        if (!_initialized || !ReferenceEquals(sender, CurrentClip) || VideoPlayer.Source != null) return;
        UpdateSelectedAvailabilityUi(refreshPoster: true);
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_playerIsPlaying && _editor.LoopPlayback)
        {
            // Loop: the original returns to the trim in point; a trimmed preview to its start.
            double restart = _playerView is PlayerView.Original or PlayerView.LocalCopy ? LoopRange().Start : 0;
            SeekPlayer(restart);
            try { VideoPlayer.Play(); } catch (Exception) { }
            ApplySpeed();
            return;
        }
        _playerTimer.Stop();
        _playerIsPlaying = false;
        try { VideoPlayer.Stop(); } catch (Exception) { }
        _playerPosition = 0;
        SetPlayContent("Play");
        UpdateTransportClock();
    }

    private void VideoSurface_Click(object sender, MouseButtonEventArgs e)
    {
        if (VideoPlayer.Source != null) BtnPlayPause_Click(sender, e);
    }

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayback();

    private void TogglePlayback()
    {
        var clip = CurrentClip;
        if (clip == null || !NativePreviewAllowed || _previewCancellation != null) return;
        if (_playerIsPlaying)
        {
            PausePlayback();
            return;
        }
        if (PreviewFallbackPanel.Visibility == Visibility.Visible) return;
        if (VideoPlayer.Source == null &&
            !SetPreviewSource(clip.OriginalFilePath, PlayerView.Original, false))
            return;
        if (VideoPlayer.Source == null) return;
        if (_editor.LoopPlayback && _playerView is PlayerView.Original or PlayerView.LocalCopy)
        {
            var (start, end) = LoopRange();
            double from = EditorPlayback.PlayFrom(OriginalPlayhead, start, end);
            if (Math.Abs(from - OriginalPlayhead) > 0.001) SeekPlayer(from);
        }
        StartPlayback();
    }

    /// <summary>The playable selection: the timeline's range (Rewind keeps it there, unsaved).</summary>
    private (double Start, double End) LoopRange() =>
        EditorPlayback.LoopRange(CurrentClip?.DurationSeconds ?? 0, TrimTimeline.SelectionStart, TrimTimeline.SelectionEnd);

    /// <summary>Moves the loaded media to <paramref name="seconds"/> (media time) and the playhead with it.</summary>
    private void SeekPlayer(double seconds)
    {
        if (VideoPlayer.Source == null) return;
        double safe = Math.Max(0, double.IsFinite(seconds) ? seconds : 0);
        if (!_mediaOpened) _pendingSeekSeconds = safe;
        try { VideoPlayer.Position = TimeSpan.FromSeconds(safe); } catch (Exception) { }
        _playerPosition = safe;
        TrimTimeline.SetPlayhead(OriginalPlayhead);
        UpdateTransportClock();
    }

    private void SyncPositionFromPlayer()
    {
        if (VideoPlayer.Source == null || !VideoPlayer.NaturalDuration.HasTimeSpan) return;
        try { _playerPosition = VideoPlayer.Position.TotalSeconds; } catch (Exception) { return; }
        TrimTimeline.SetPlayhead(OriginalPlayhead);
        UpdateTransportClock();
    }

    private void PlayerTimer_Tick(object? sender, EventArgs e)
    {
        if (!_mediaOpened || !VideoPlayer.NaturalDuration.HasTimeSpan) return;
        try { _playerPosition = VideoPlayer.Position.TotalSeconds; } catch (Exception) { return; }
        if (_playerIsPlaying && _editor.LoopPlayback && _playerView is PlayerView.Original or PlayerView.LocalCopy)
        {
            var (start, end) = LoopRange();
            if (EditorPlayback.ShouldLoop(OriginalPlayhead, start, end)) SeekPlayer(start);
        }
        TrimTimeline.SetPlayhead(OriginalPlayhead);
        UpdateTransportClock();
    }

    private void UpdateTransportClock()
    {
        if (RunPlayerPosition is null) return;
        RunPlayerPosition.Text = EditorPlayback.FormatTime(_playerPosition);
        RunPlayerDuration.Text = " / " + EditorPlayback.FormatTime(_playerLength > 0 ? _playerLength : CurrentClip?.DurationSeconds ?? 0);
    }

    /// <summary>At the minimum window size the speed control yields its room to the clock and modes.</summary>
    private void PlaybackControlsRow_SizeChanged(object sender, SizeChangedEventArgs e) =>
        SpeedSwitch.Visibility = e.NewSize.Width < 470 ? Visibility.Collapsed : Visibility.Visible;

    private void UpdatePreviewModeSwitch()
    {
        if (RadioPreviewOriginal is null) return;
        RadioPreviewOriginal.IsChecked = _playerView is PlayerView.Original or PlayerView.LocalCopy;
        RadioPreviewExport.IsChecked = _playerView == PlayerView.Exported;
        RadioPreviewOriginal.ToolTip = _playerView switch
        {
            PlayerView.LocalCopy => "Playing a local compatibility copy of the original",
            PlayerView.AudioMix => "Playing the audio mix preview; choose Original to return",
            _ => "The original recording with its recorded audio"
        };
    }

    private void PreviewExport_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.IsRewind || !_vm.IsExportReady || !File.Exists(_vm.ReadyExportFilePath))
        {
            _vm.StatusDetails = "Export this clip first to preview its final audio mix.";
            UpdatePreviewModeSwitch();
            return;
        }
        CancelPendingPreview();
        bool loaded = SetPreviewSource(_vm.ReadyExportFilePath, PlayerView.Exported, true);
        UpdatePreviewModeSwitch();
        if (loaded)
            _vm.StatusDetails = "Export preview · H.264/AAC MP4 with the selected audio mix";
    }

    private void PreviewOriginal_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPreview();
        if (_playerView == PlayerView.Original && VideoPlayer.Source != null) { UpdatePreviewModeSwitch(); return; }
        ShowOriginalPreview(startPlaying: true);
        UpdatePreviewModeSwitch();
    }

    private void VideoPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e) => ShowPlaybackFallback();

    private void ShowPlaybackFallback()
    {
        _previewOpenTimeout.Stop();
        _playerTimer.Stop();
        _playerIsPlaying = false;
        ReleaseVideoPlayer();
        PlayerPoster.Visibility = Visibility.Collapsed;
        PlayerPosterHint.Visibility = Visibility.Collapsed;
        SetPlayContent("Play");
        PreviewFallbackPanel.Visibility = Visibility.Visible;
        BtnBuildPreview.Visibility = !_editor.IsRewind && (_playerView == PlayerView.Original ||
            _playerView == PlayerView.LocalCopy && !_previewWasReencoded)
            ? Visibility.Visible : Visibility.Collapsed;
        BtnBuildPreview.Content = _playerView == PlayerView.LocalCopy ? "Try compatible preview" : "Create preview";
        TxtPreviewIssue.Text = _playerView switch
        {
            PlayerView.Exported => "Windows couldn't preview the MP4",
            PlayerView.AudioMix => "Windows couldn't play the audio mix",
            _ => "Windows couldn't play this video"
        };
        TxtPreviewFallbackHint.Text = "Create a preview or open it in your player.";
        _vm.StatusDetails = _playerView switch
        {
            PlayerView.Exported => "Export preview unavailable. Open the validated MP4 externally.",
            PlayerView.AudioMix => "Mix playback unavailable. The original remains unchanged; export the mix to hear it in another player.",
            _ => "Original MKV playback unsupported by Windows. Create a temporary local MP4 or open the original in another player."
        };
    }

    private async void BuildPlayablePreview_Click(object sender, RoutedEventArgs e)
    {
        var clip = _vm.SelectedClip;
        if (_editor.IsRewind || clip?.IsAvailableForUi != true || _vm.IsCaptureActive || _vm.IsImporting || _vm.IsExporting || _vm.IsBackgroundWorkActive)
        {
            _vm.StatusDetails = "Finish recording and background work before creating a local preview.";
            return;
        }
        bool forceTranscode = _playerView == PlayerView.LocalCopy;
        CancelPendingPreview();
        var cancellation = new CancellationTokenSource();
        _previewCancellation = cancellation;
        BtnBuildPreview.IsEnabled = false;
        BtnBuildPreview.Content = "Preparing…";
        _vm.StatusDetails = "Preparing a bounded, on-demand local playback copy…";
        try
        {
            string result = await _vm.CreateLocalPlaybackPreviewAsync(clip, forceTranscode, cancellation.Token);
            if (cancellation.IsCancellationRequested || !_vm.CanPresentAudioMixPreview || _vm.SelectedClip?.Id != clip.Id)
                return;
            _previewWasReencoded = forceTranscode;
            if (SetPreviewSource(result, PlayerView.LocalCopy, startPlaying: true))
            {
                _vm.StatusDetails = clip.DurationSeconds > 180
                    ? "Local preview covers the first 3 minutes. Your original remains untouched."
                    : "Playing local compatibility copy. Your original remains untouched.";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_vm.SelectedClip?.Id == clip.Id && _vm.CanPresentAudioMixPreview)
            {
                _vm.StatusDetails = ex is PlaybackPreviewCacheLimitException ? ex.Message : "Couldn't create local preview: " + ex.Message;
                PreviewFallbackPanel.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (ReferenceEquals(_previewCancellation, cancellation))
            {
                _previewCancellation = null;
                BtnBuildPreview.IsEnabled = true;
                BtnBuildPreview.Content = "Create preview";
                UpdateSelectedAvailabilityUi(refreshPoster: false);
            }
            cancellation.Dispose();
        }
    }

    private void OpenInPlayer_Click(object sender, RoutedEventArgs e)
    {
        string? path = _playerView == PlayerView.Exported && File.Exists(_vm.ReadyExportFilePath)
            ? _vm.ReadyExportFilePath : CurrentClip?.OriginalFilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _vm.StatusDetails = "Original video offline · reconnect its folder";
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { _vm.StatusDetails = "Couldn't open your player: " + ex.Message; }
    }

    private void BtnClipActions_Click(object sender, RoutedEventArgs e)
    {
        ClipActionsMenu.PlacementTarget = BtnClipActions;
        ClipActionsMenu.IsOpen = true;
    }

    private void BtnOpenMediaFolder_Click(object sender, RoutedEventArgs e) => _vm.OpenOriginalFolder();

    private void BtnRename_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.IsRewind || _vm.SelectedClip == null) return;
        string current = _vm.SelectedClip.DisplayTitle;
        string? title = FlickDialog.Prompt("Rename clip", "Enter a clip title:", current);
        if (title != null) _ = _vm.RenameSelectedClipAsync(title);
    }

    /// <summary>
    /// "Remove or delete clip…": no dialog and no delete here. The shell goes back to the shelf,
    /// which hides the card behind its Undo snackbar and deletes when that closes (final review
    /// minor 5). Spec 7 App #3: the player is released first.
    /// </summary>
    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        var clip = _vm.SelectedClip;
        if (clip == null || _editor.IsRewind) return;
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        DeleteRequested?.Invoke(clip);
    }

    private async void SaveFrame_Click(object sender, RoutedEventArgs e) => await SaveFrameAsync();

    /// <summary>"Save frame as PNG" at the playhead (original timeline).</summary>
    private async Task SaveFrameAsync()
    {
        if (CurrentClip?.IsAvailableForUi != true) return;
        PausePlayback();
        await _editor.SaveFrameAsync(OriginalPlayhead);
    }

    /// <summary>Quitting: stop on-demand FFmpeg work (a frame grab) at once.</summary>
    internal void CancelBackgroundWork()
    {
        if (_initialized) _editor.CancelFrameGrab();
    }

    private void SnackbarAction_Click(object sender, RoutedEventArgs e) => _editor.InvokeSnackbarAction();
    private void SnackbarClose_Click(object sender, RoutedEventArgs e) => _editor.DismissSnackbar();
}
