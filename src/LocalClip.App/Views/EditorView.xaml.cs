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
using LocalClip.App.Views.Components;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views;

/// <summary>
/// Task 10 interim editor: main's editor panel (preview, trim, audio, share) moved
/// out of MainWindow with its code unchanged in behaviour. The shell shows it over
/// the shelf; Task 11 rebuilds it as the new editor. The shell supplies the view
/// model and a "host busy" guard (quitting or installing an update).
/// </summary>
public partial class EditorView : UserControl
{
    private MainViewModel _vm = null!;
    private Func<bool> _hostBusy = () => false;
    private readonly DispatcherTimer _playerTimer;
    private bool _isDraggingSlider = false;
    private System.Windows.Point? _shareDragStart;
    private bool _updatingExportCap;
    private enum PlayerView { Original, Exported, LocalCopy, AudioMix }
    private PlayerView _playerView = PlayerView.Original;
    private double _previewOriginalStartSeconds;
    private CancellationTokenSource? _previewCancellation;
    private bool _previewWasReencoded;
    private bool _playerIsPlaying;
    // Only the currently selected small poster is unloaded while hidden; the
    // clip library and editing model are preserved for instant tray restoration.
    private bool _posterCacheDetached;
    private Button? _activeEditorTool;
    private bool _initialized;

    /// <summary>The back button or Esc with nothing open: the shell returns to the shelf.</summary>
    public event Action? BackRequested;
    /// <summary>The selected clip was deleted from the editor's menu.</summary>
    public event Action? ClipDeleted;

    public EditorView()
    {
        InitializeComponent();
        _playerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _playerTimer.Tick += PlayerTimer_Tick;
    }

    internal MediaElement Player => VideoPlayer;
    internal bool IsPlaying => _playerIsPlaying;

    /// <summary>Called once by the shell before the view is shown.</summary>
    internal void Initialize(MainViewModel vm, Func<bool> hostBusy)
    {
        if (_initialized) return;
        _initialized = true;
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _hostBusy = hostBusy ?? (() => false);
        DataContext = vm;
        ApplyShareAccessiblePalette(SystemParameters.HighContrast);
        Loaded += (_, _) =>
        {
            ApplyShareAccessiblePalette(SystemParameters.HighContrast);
            SystemParameters.StaticPropertyChanged -= ShareSystemParametersChanged;
            SystemParameters.StaticPropertyChanged += ShareSystemParametersChanged;
        };
        Unloaded += (_, _) => SystemParameters.StaticPropertyChanged -= ShareSystemParametersChanged;
        _vm.PropertyChanged += EditorPresentationChanged;
        UpdateShareActionStyles();
        UpdateSharePresetSelection();
        ResetPlayerForSelection();
    }

    /// <summary>Stops observing the model and releases the player (window closing).</summary>
    internal void Shutdown()
    {
        if (!_initialized) return;
        _vm.PropertyChanged -= EditorPresentationChanged;
        SystemParameters.StaticPropertyChanged -= ShareSystemParametersChanged;
        _playerTimer.Stop();
        CancelPendingPreview();
        try { VideoPlayer.Stop(); VideoPlayer.Source = null; } catch { }
    }

    private void EditorPresentationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.CheckAccess())
        {
            ApplyEditorPresentationChange(args.PropertyName);
            return;
        }
        // Bindings marshal model notifications themselves; this manual view
        // observer must do the same after asynchronous worker completion.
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
        else if (propertyName == nameof(MainViewModel.ShareCanCopy))
        {
            UpdateShareActionStyles();
        }
        else if (propertyName == nameof(MainViewModel.SelectedClipAvailabilityRevision))
        {
            UpdateSelectedAvailabilityUi(refreshPoster: true);
        }
        else if (propertyName is nameof(MainViewModel.IsCaptureActive) or nameof(MainViewModel.IsImporting)
            or nameof(MainViewModel.IsExporting) or nameof(MainViewModel.IsBackgroundWorkActive))
        {
            UpdateSelectedAvailabilityUi(refreshPoster: false);
        }
        else if (propertyName == nameof(MainViewModel.AudioMixRevision))
        {
            CancelPendingPreview();
            if (_playerView is PlayerView.Exported or PlayerView.LocalCopy or PlayerView.AudioMix) ShowOriginalPreview(startPlaying: false);
        }
        else if (propertyName == nameof(MainViewModel.SelectedClip))
        {
            ClipDetailsPanel.Visibility = Visibility.Collapsed;
            ResetPlayerForSelection();
        }
        else if (propertyName == nameof(MainViewModel.IsExportReady) &&
                 !_vm.IsExportReady && _playerView == PlayerView.Exported)
        {
            // The export became stale after edits, so never preview it as ready.
            SuspendPlayback(clearSource: true);
            _playerView = PlayerView.Original;
            _previewWasReencoded = false;
            BtnPreviewMode.Content = "Original";
            UpdateSelectedAvailabilityUi(refreshPoster: true);
        }
    }

    /// <summary>
    /// Editor keys, routed by the shell while the editor is showing. Returns true when
    /// handled: trim shortcuts, Esc closing a tool card (then the editor), Space to play.
    /// </summary>
    internal bool HandlePreviewKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ClipDetailsPanel.Visibility == Visibility.Visible)
        {
            CloseClipDetails();
            return true;
        }
        if (HandleEditorShortcut(e)) return true;
        if (e.Key == Key.Escape && EditorContextLayer.Visibility == Visibility.Visible)
        {
            // PreviewKeyDown tunnels through the window before the text box. The
            // first Escape restores a size draft; a second closes the card.
            if (SharePanel.Visibility == Visibility.Visible && CmbExportCap.SelectedIndex == 4 &&
                (ReferenceEquals(e.OriginalSource, TxtCustomMb) || TxtCustomMb.IsKeyboardFocusWithin) &&
                TxtCustomMb.Text != _vm.TargetSizeMb.ToString())
            {
                TxtCustomMb.Text = _vm.TargetSizeMb.ToString();
                _vm.RecheckShareReadiness();
                return true;
            }
            CloseEditorContext();
            return true;
        }
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None &&
            Keyboard.FocusedElement is not (TextBox or ComboBox))
        {
            BackRequested?.Invoke();
            return true;
        }
        if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None) return false;
        // Space is a preview shortcut only when the user is pointing at the
        // player, never while typing in trim boxes or operating source controls.
        if (Keyboard.FocusedElement is TextBox ||
            Keyboard.FocusedElement is ComboBox ||
            Keyboard.FocusedElement is Slider) return false;
        if (VideoPlayer.IsMouseOver || BtnPlayPause.IsKeyboardFocused || PreviewSurface.IsMouseOver)
        {
            BtnPlayPause_Click(BtnPlayPause, new RoutedEventArgs());
            return true;
        }
        return false;
    }

    private void BtnBackToLibrary_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    /// <summary>Keyboard focus lands on the play button once the editor is on screen.</summary>
    internal void FocusDefault() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!IsVisible) return;
            if (BtnPlayPause.IsEnabled && BtnPlayPause.IsVisible) BtnPlayPause.Focus();
            else BtnBackToLibrary.Focus();
        }));

    // ---- Details (game label and tags), moved from the old library panel ----

    /// <summary>Opens the clip details card (game label and tags).</summary>
    internal void OpenClipDetails()
    {
        CloseEditorContext();
        ClipDetailsPanel.Visibility = Visibility.Visible;
        BtnCloseClipDetails.Focus();
    }

    private void OpenClipDetails_Click(object sender, RoutedEventArgs e) => OpenClipDetails();
    private void CloseClipDetails_Click(object sender, RoutedEventArgs e) => CloseClipDetails();

    private void CloseClipDetails()
    {
        ClipDetailsPanel.Visibility = Visibility.Collapsed;
        BtnClipActions.Focus();
    }

    /// <summary>Opens the Share card, as "Export as…" on a shelf card does.</summary>
    internal void OpenShareTool()
    {
        if (SharePanel.Visibility != Visibility.Visible)
            EditorTool_Click(ToolShare, new RoutedEventArgs());
    }

    internal void SuspendPlayback(bool clearSource)
    {
        _vm.ClearFilmstrip();
        if (clearSource) CancelPendingPreview();
        _playerTimer.Stop();
        if (VideoPlayer is null) return;
        try
        {
            VideoPlayer.Stop();
            if (clearSource)
            {
                VideoPlayer.Source = null;
                PlayerPoster.Visibility = _vm.SelectedClip?.IsAvailableForUi == true
                    ? Visibility.Visible : Visibility.Collapsed;
                PlayerPosterHint.Visibility = PlayerPoster.Visibility;
            }
        }
        catch (Exception) { /* Safe display-only teardown. */ }
        _playerIsPlaying = false;
        if (BtnPlayPause != null) BtnPlayPause.Content = "Play";
    }

    internal void ReleasePosterWhileHidden()
    {
        if (_posterCacheDetached) return;
        System.Windows.Data.BindingOperations.ClearBinding(
            PlayerPoster, AsyncThumbnail.PathProperty);
        AsyncThumbnail.SetPath(PlayerPoster, ""); // Cancels and releases only decoded still pixels.
        _posterCacheDetached = true;
    }

    internal void RestorePosterAfterShow()
    {
        if (!_posterCacheDetached) return;
        System.Windows.Data.BindingOperations.SetBinding(
            PlayerPoster, AsyncThumbnail.PathProperty,
            new System.Windows.Data.Binding("SelectedClip.ThumbnailPath"));
        _posterCacheDetached = false;
    }

    // Player/Editor Slice 4: WPF native preview first. An explicit, bounded
    // local MP4 can be created if this PC cannot decode the original MKV.
    internal void CancelPendingPreview()
    {
        var pending = _previewCancellation;
        _previewCancellation = null;
        if (pending != null)
        {
            // The in-flight async method owns disposal in its finally block.
            try { pending.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (BtnBuildPreview != null)
        {
            BtnBuildPreview.Content = "Create preview";
            BtnBuildPreview.IsEnabled = _vm.SelectedClip?.IsAvailableForUi == true;
        }
        UpdateSelectedAvailabilityUi(refreshPoster: false);
    }

    internal void ResetPlayerForSelection()
    {
        CloseEditorContext();
        CancelPendingPreview();

        _playerTimer.Stop();
        _playerIsPlaying = false;
        VideoPlayer.Stop();
        VideoPlayer.Source = null;
        PlayerPoster.Visibility = Visibility.Collapsed;
        PlayerPosterHint.Visibility = Visibility.Collapsed;
        PlayerSlider.Value = 0;
        BtnPlayPause.Content = "Play";
        _playerView = PlayerView.Original;
        _previewWasReencoded = false;
        BtnPreviewMode.Content = "Original";

        var clip = _vm.SelectedClip;
        TrimTimeline.SetRange(clip?.DurationSeconds ?? 0,
            clip?.TrimStartSeconds ?? 0, clip?.TrimEndSeconds ?? 0);
        PlayerSlider.Maximum = Math.Max(.25, clip?.DurationSeconds ?? 0);
        TxtPlayerTime.Text = "0:00 / " + (clip is null ? "0:00" : clip.FormattedDuration);
        UpdateSelectedAvailabilityUi(refreshPoster: true);
        // Important: assigning MediaElement.Source opens a decoder even without
        // Play(). Keep it null until playback is explicitly requested.
    }

    private void SetPreviewSource(string path, PlayerView mode, bool startPlaying, double? originalStartSeconds = null)
    {
        if (!NativePreviewAllowed) return;
        if (!File.Exists(path))
        {
            _vm.StatusDetails = "Preview unavailable · reconnect the original";
            return;
        }
        _playerTimer.Stop();
        _playerIsPlaying = false;
        VideoPlayer.Stop();
        PlayerPoster.Visibility = Visibility.Collapsed;
        PlayerPosterHint.Visibility = Visibility.Collapsed;
        VideoPlayer.Source = new Uri(path);
        PlayerSlider.Value = 0;
        _playerView = mode;
        _previewOriginalStartSeconds = mode is PlayerView.Exported or PlayerView.AudioMix
            ? Math.Max(0, originalStartSeconds ?? _vm.SelectedClip?.TrimStartSeconds ?? 0) : 0;
        BtnPreviewMode.Content = mode switch
        {
            PlayerView.Exported => "Export preview",
            PlayerView.LocalCopy => "Local preview",
            PlayerView.AudioMix => "Mix preview",
            _ => "Original"
        };
        BtnPlayPause.Content = "Play";
        PreviewFallbackPanel.Visibility = Visibility.Collapsed;
        if (startPlaying)
        {
            VideoPlayer.Play();
            _playerIsPlaying = true;
            BtnPlayPause.Content = "Pause";
            _playerTimer.Start();
        }
    }

    private void ShowOriginalPreview(bool startPlaying)
    {
        var clip = _vm.SelectedClip;
        if (clip is null || !File.Exists(clip.OriginalFilePath))
        {
            _vm.StatusDetails = "Original video offline · reconnect its folder";
            return;
        }
        if (startPlaying)
            SetPreviewSource(clip.OriginalFilePath, PlayerView.Original, startPlaying: true);
        else
            ResetPlayerForSelection(); // Inactive editor retains the cheap poster.
        _vm.StatusDetails = "Original preview · recorded audio · use Preview Mix for current edits";
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (VideoPlayer.NaturalDuration.HasTimeSpan)
        {
            var duration = VideoPlayer.NaturalDuration.TimeSpan;
            PlayerSlider.Maximum = Math.Max(.25, duration.TotalSeconds);
            TxtPlayerTime.Text = "0:00 / " + duration.ToString(
                duration.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");
        }
        PreviewFallbackPanel.Visibility = Visibility.Collapsed;
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        _playerTimer.Stop();
        _playerIsPlaying = false;
        VideoPlayer.Stop();
        PlayerSlider.Value = 0;
        BtnPlayPause.Content = "Play";
    }

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
    {
        var clip = _vm.SelectedClip;
        if (clip == null || !NativePreviewAllowed || _previewCancellation != null) return;
        if (_playerIsPlaying)
        {
            VideoPlayer.Pause();
            _playerIsPlaying = false;
            _playerTimer.Stop();
            BtnPlayPause.Content = "Play";
            return;
        }
        if (PreviewFallbackPanel.Visibility == Visibility.Visible) return;
        if (VideoPlayer.Source == null)
            SetPreviewSource(clip.OriginalFilePath, PlayerView.Original, false);
        if (VideoPlayer.Source == null) return;
        VideoPlayer.Play();
        _playerIsPlaying = true;
        _playerTimer.Start();
        BtnPlayPause.Content = "Pause";
    }

    private void CloseEditorTool_Click(object sender, RoutedEventArgs e) => CloseEditorContext();

    internal void CloseEditorContext()
    {
        ShareMoreMenu.IsOpen = false;
        _vm.DeactivateSharePresentation();
        _vm.ClearFilmstrip();
        EditorContextLayer.Visibility = Visibility.Collapsed;
        TrimPanel.Visibility = AudioPanel.Visibility = SharePanel.Visibility = Visibility.Collapsed;
        UpdateEditorContextHeight();
        AudioExpander.IsExpanded = false;
        if (_activeEditorTool != null)
        {
            System.Windows.Automation.AutomationProperties.SetHelpText(_activeEditorTool, "Closed");
            _activeEditorTool.Focus();
        }
        _activeEditorTool = null;
    }

    private void PreviewSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Trim/Audio scroll within the preview. Share fits as a complete card
        // in the full editor allocation without adding a scrolling body.
        UpdateEditorContextHeight();
    }

    private void EditorTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tool } button) return;
        if (tool == "Original") { BtnPreviewMode_Click(sender, e); return; }
        var panel = tool switch { "Trim" => TrimPanel, "Audio" => AudioPanel, _ => SharePanel };
        bool open = panel.Visibility != Visibility.Visible;
        CloseEditorContext();
        if (!open) return;
        _activeEditorTool = button;
        panel.Visibility = Visibility.Visible;
        EditorContextLayer.Visibility = Visibility.Visible;
        if (tool == "Audio") AudioExpander.IsExpanded = true;
        System.Windows.Automation.AutomationProperties.SetHelpText(button, "Open");
        // Opening Share is navigation only; never starts export or posting.
        if (tool == "Share") { UpdateSharePresetSelection(); _vm.ActivateSharePresentation(); }
        UpdateEditorContextHeight();
        CloseEditorTool.Focus();
        EditorContextScroll.ScrollToTop();
    }

    private void BtnPreviewMode_Click(object sender, RoutedEventArgs e)
    {
        if (BtnPreviewMode.ContextMenu is null) return;
        BtnPreviewMode.ContextMenu.PlacementTarget = sender as Button ?? BtnPreviewMode;
        BtnPreviewMode.ContextMenu.IsOpen = true;
    }

    private void PreviewExport_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.IsExportReady || !File.Exists(_vm.ReadyExportFilePath))
        {
            _vm.StatusDetails = "Export this clip first to preview its final audio mix.";
            return;
        }
        CancelPendingPreview();
        SetPreviewSource(_vm.ReadyExportFilePath, PlayerView.Exported, true);
        _vm.StatusDetails = "Export Preview · H.264/AAC MP4 with the selected audio mix";
    }

    private void PreviewOriginal_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPreview();
        ShowOriginalPreview(startPlaying: true);
    }

    private void PlayerSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isDraggingSlider)
        {
            double seconds = Math.Clamp(PlayerSlider.Value, 0,
                Math.Max(0, PlayerSlider.Maximum));
            var position = TimeSpan.FromSeconds(seconds);
            TxtPlayerTime.Text = position.ToString(position.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss") +
                " / " + (_vm.SelectedClip?.FormattedDuration ?? "0:00");
        }
    }

    private void PlayerSlider_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!VideoPlayer.NaturalDuration.HasTimeSpan) return;
        double seconds = PlayerSlider.Value;
        double amount = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? 5 : 1;
        switch (e.Key)
        {
            case Key.Left: seconds -= amount; break;
            case Key.Right: seconds += amount; break;
            case Key.Home: seconds = 0; break;
            case Key.End: seconds = PlayerSlider.Maximum; break;
            default: return;
        }
        PlayerSlider.Value = Math.Clamp(seconds, 0, PlayerSlider.Maximum);
        VideoPlayer.Position = TimeSpan.FromSeconds(PlayerSlider.Value);
        e.Handled = true;
    }

    private void PlayerTimer_Tick(object? sender, EventArgs e)
    {
        if (_isDraggingSlider || !VideoPlayer.NaturalDuration.HasTimeSpan) return;
        PlayerSlider.Value = VideoPlayer.Position.TotalSeconds;
        TrimTimeline.SetPlayhead(OriginalPlayhead);
        var position = VideoPlayer.Position;
        var length = VideoPlayer.NaturalDuration.TimeSpan;
        TxtPlayerTime.Text = position.ToString(position.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss") +
                             " / " + length.ToString(length.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");
    }

    private void PlayerSlider_MouseDown(object sender, MouseButtonEventArgs e) =>
        _isDraggingSlider = true;

    private void PlayerSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingSlider && VideoPlayer.NaturalDuration.HasTimeSpan)
            VideoPlayer.Position = TimeSpan.FromSeconds(
                Math.Clamp(PlayerSlider.Value, 0, PlayerSlider.Maximum));
        _isDraggingSlider = false;
    }

    private void VideoPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _playerTimer.Stop();
        _playerIsPlaying = false;
        BtnPlayPause.Content = "Play";
        PreviewFallbackPanel.Visibility = Visibility.Visible;
        BtnBuildPreview.Visibility = _playerView == PlayerView.Original ||
            _playerView == PlayerView.LocalCopy && !_previewWasReencoded
            ? Visibility.Visible : Visibility.Collapsed;
        BtnBuildPreview.Content = _playerView == PlayerView.LocalCopy
            ? "Try compatible preview" : "Create preview";
        TxtPreviewIssue.Text = _playerView switch {
            PlayerView.Exported => "Windows couldn't preview the MP4",
            PlayerView.AudioMix => "Windows couldn't play the audio mix",
            _ => "Windows couldn't play this video" };
        TxtPreviewFallbackHint.Text = "Create a preview or open your player.";
        _vm.StatusDetails = _playerView switch {
            PlayerView.Exported => "Export preview unavailable. Open the validated MP4 externally.",
            PlayerView.AudioMix => "Mix playback unavailable. The original remains unchanged; export the mix to hear it in another player.",
            _ => "Original MKV playback unsupported by Windows. Create a temporary local MP4 or open the original in another player." };
    }

    private async void BuildPlayablePreview_Click(object sender, RoutedEventArgs e)
    {
        var clip = _vm.SelectedClip;
        if (clip?.IsAvailableForUi != true || _vm.IsCaptureActive || _vm.IsImporting || _vm.IsExporting || _vm.IsBackgroundWorkActive)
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
            SetPreviewSource(result, PlayerView.LocalCopy, startPlaying: true);
            _vm.StatusDetails = clip.DurationSeconds > 180
                ? "Local preview covers the first 3 minutes. Your original remains untouched."
                : "Playing local compatibility copy. Your original remains untouched.";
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
        string? path = _playerView == PlayerView.Exported &&
                       File.Exists(_vm.ReadyExportFilePath)
            ? _vm.ReadyExportFilePath : _vm.SelectedClip?.OriginalFilePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _vm.StatusDetails = "Original video offline · reconnect its folder";
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { _vm.StatusDetails = "Could Not Open External Player: " + ex.Message; }
    }

    private void BtnClipActions_Click(object sender, RoutedEventArgs e)
    {
        if (BtnClipActions.ContextMenu is null) return;
        BtnClipActions.ContextMenu.PlacementTarget = BtnClipActions;
        BtnClipActions.ContextMenu.IsOpen = true;
    }

    private void TrimTimeline_RangeCommitted(object sender, TrimRangeCommittedEventArgs e)
    {
        if (!_vm.ApplyTrim(e.Start, e.End))
        {
            var clip = _vm.SelectedClip;
            TrimTimeline.SetRange(clip?.DurationSeconds ?? 0,
                clip?.TrimStartSeconds ?? 0, clip?.TrimEndSeconds ?? 0);
            return;
        }
        if (_playerView == PlayerView.Exported)
            ShowOriginalPreview(startPlaying: false);
    }

    private void ResetAudioMix_Click(object sender, RoutedEventArgs e)
    {
        _vm.ResetAudioMix();
        if (_playerView == PlayerView.Exported)
            ShowOriginalPreview(startPlaying: false);
    }

    // Share UI Slice 5: one size chooser, optional custom field, and real MP4.
    private void ExportCap_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || _updatingExportCap || CmbExportCap is null ||
            CustomCapPanel is null || TxtCustomMb is null) return;
        bool custom = CmbExportCap.SelectedIndex == 4;
        CustomCapPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (custom)
        {
            TxtCustomMb.Text = _vm.TargetSizeMb.ToString();
            TxtCustomMb.SelectAll();
            return; // Selecting Custom does not silently change a saved cap.
        }
        int selected = CmbExportCap.SelectedIndex switch
        {
            0 => 10,
            1 => 20,
            2 => 50,
            3 => 100,
            _ => _vm.TargetSizeMb
        };
        ApplyExportSize(selected);
    }

    private void ApplyExportSize(int cap)
    {
        if (_vm.IsExporting)
        {
            _vm.StatusDetails = "Finish or Cancel the Current Export Before Changing Its Limit.";
            UpdateSharePresetSelection();
            return;
        }
        try
        {
            _vm.TargetSizeMb = cap;
            _vm.RecheckShareReadiness(); // Preserve a recent export's active cap while clearing a rejected draft.
            UpdateSharePresetSelection();
        }
        catch (Exception ex)
        {
            _vm.StatusDetails = "Couldn't Save File Limit: " + ex.Message;
            _vm.ExportStatusMessage = _vm.StatusDetails;
            UpdateSharePresetSelection();
        }
    }

    private void TxtCustomMb_LostFocus(object sender, RoutedEventArgs e)
    {
        if (CmbExportCap.SelectedIndex == 4) TryApplyCustomSize();
    }

    private void CustomMb_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TryApplyCustomSize();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            TxtCustomMb.Text = _vm.TargetSizeMb.ToString();
            _vm.RecheckShareReadiness();
            e.Handled = true;
        }
    }

    private bool TryApplyCustomSize()
    {
        if (!int.TryParse(TxtCustomMb.Text, out var cap) ||
            !ShareExportTargets.IsValid(cap))
        {
            _vm.IsExportReady = false; // No copy/drag with a rejected size draft.
            _vm.ExportStatusMessage = "Choose a custom size from 1 to 250 MB before exporting.";
            return false;
        }
        ApplyExportSize(cap);
        return _vm.TargetSizeMb == cap;
    }

    internal void UpdateSharePresetSelection()
    {
        _updatingExportCap = true;
        try
        {
            int cap = _vm.TargetSizeMb;
            CmbExportCap.SelectedIndex = cap switch
            {
                10 => 0, 20 => 1, 50 => 2, 100 => 3, _ => 4
            };
            CustomCapPanel.Visibility = CmbExportCap.SelectedIndex == 4
                ? Visibility.Visible : Visibility.Collapsed;
            TxtCustomMb.Text = cap.ToString();
            CmbExportCap.IsEnabled = !_vm.IsExporting;
            TxtCustomMb.IsEnabled = !_vm.IsExporting;
        }
        finally { _updatingExportCap = false; }
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (CmbExportCap.SelectedIndex == 4 && !TryApplyCustomSize()) return;
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        var operation = _vm.ExportForDiscordAsync();
        UpdateSharePresetSelection(); // Disable size switching as soon as export starts.
        await operation;
        UpdateSharePresetSelection();
    }

    private void BtnCancelExport_Click(object sender, RoutedEventArgs e)
    {
        _vm.CancelShareExport();
    }

    private void DragHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _shareDragStart = _vm.TryGetReadyShareFile(out _)
            ? e.GetPosition(DragHandle) : null;
    }

    private void DragHandle_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _shareDragStart is null)
        {
            _shareDragStart = null;
            return;
        }
        System.Windows.Point pos = e.GetPosition(DragHandle);
        System.Windows.Point from = _shareDragStart.Value;
        if (Math.Abs(pos.X - from.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - from.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _shareDragStart = null;
        if (!_vm.TryGetReadyShareFile(out var path))
        {
            _vm.ExportStatusMessage = "Share file changed · export again";
            return;
        }
        try
        {
            var data = ShareService.CreateDragData(path, _vm.SelectedClip?.ThumbnailPath);
            var result = DragDrop.DoDragDrop(DragHandle, data, DragDropEffects.Copy);
            _vm.ExportStatusMessage = result == DragDropEffects.None
                ? "Drag cancelled. Your MP4 is still ready."
                : "File handed to Windows. Check the attachment in Discord.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        { _vm.ExportStatusMessage = "Windows could not start the drag. Try Copy File instead."; }
        catch (IOException)
        { _vm.IsExportReady = false; _vm.ExportStatusMessage = "The MP4 is no longer available. Export it again."; }
    }

    private void BtnCopyFile_Click(object sender, RoutedEventArgs e) =>
        _vm.CopyExportedFileToClipboard();

    private void BtnOpenExportFolder_Click(object sender, RoutedEventArgs e) =>
        _vm.OpenExportFolder();

    private async void BtnSendWebhook_Click(object sender, RoutedEventArgs e)
    {
        await _vm.SendToDiscordWebhookAsync();
    }

    private void BtnOpenMediaFolder_Click(object sender, RoutedEventArgs e)
    {
        _vm.OpenOriginalFolder();
    }

    private void BtnRename_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedClip == null) return;
        string current = _vm.SelectedClip.DisplayTitle;
        string? title = FlickDialog.Prompt("Rename clip", "Enter a clip title:", current);
        if (title != null) _vm.RenameSelectedClip(title);
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        string? before = _vm.SelectedClip?.Id;
        if (before == null) return;
        // Spec 7 App #3: release the player before the file is removed.
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        _vm.DeleteSelectedClip();
        if (_vm.SelectedClip?.Id != before) ClipDeleted?.Invoke();
    }
}
