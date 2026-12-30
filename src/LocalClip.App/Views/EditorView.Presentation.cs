using System;
using System.Globalization;
using System.IO;
using System.Windows;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views;

public partial class EditorView
{
    private static readonly CultureInfo DisplayCulture = CultureInfo.GetCultureInfo("en-US");

    private bool NativePreviewAllowed => CurrentClip?.IsAvailableForUi == true &&
        !_vm.IsRecordingDiagnosticRunning && _vm.CaptureStatus != "Starting" && !_hostBusy();

    internal void UpdateSelectedAvailabilityUi(bool refreshPoster)
    {
        if (!_initialized) return;
        var clip = CurrentClip;
        bool available = clip?.IsAvailableForUi == true;
        bool canBuildPreview = available && !_editor.IsRewind && !_vm.IsCaptureActive && !_vm.IsImporting && !_vm.IsExporting &&
            !_vm.IsBackgroundWorkActive && !_vm.IsRecordingDiagnosticRunning && _previewCancellation == null;
        bool canPlay = NativePreviewAllowed && _previewCancellation == null;
        BtnPlayPause.IsEnabled = BtnPlayPoster.IsEnabled = canPlay;
        BtnBuildPreview.IsEnabled = canBuildPreview;
        if (BtnAudioMixPreview != null) BtnAudioMixPreview.IsEnabled = canBuildPreview;
        // Switching back also cancels a pending compatibility preview.
        PreviewModeSwitch.IsEnabled = NativePreviewAllowed;
        RadioPreviewExport.IsEnabled = !_editor.IsRewind;
        BtnSaveFrame.IsEnabled = available && !_editor.IsSavingFrame;
        BtnPlayPoster.ToolTip = canPlay ? "Play (Space)" :
            available ? "Preview is paused during other work" : "Original video is unavailable";
        if (!refreshPoster) return;

        if (!available)
        {
            if (VideoPlayer.Source != null) SuspendPlayback(clearSource: true);
            PlayerPoster.Visibility = PlayerPosterHint.Visibility = Visibility.Collapsed;
            PreviewFallbackPanel.Visibility = Visibility.Visible;
            bool checking = clip != null && !clip.HasKnownAvailability;
            TxtPreviewIssue.Text = clip == null ? "Choose a clip" : checking ? "Checking original…" : "Original video is offline";
            TxtPreviewFallbackHint.Text = clip == null ? "Save a replay or import a folder." :
                checking ? "You can keep browsing." : "Reconnect its folder to preview it.";
            BtnBuildPreview.Visibility = Visibility.Collapsed;
        }
        else if (VideoPlayer.Source == null)
        {
            PreviewFallbackPanel.Visibility = Visibility.Collapsed;
            BtnBuildPreview.Visibility = _editor.IsRewind ? Visibility.Collapsed : Visibility.Visible;
            // A Rewind snapshot has no still: the play button sits on the dark surface.
            PlayerPoster.Visibility = _editor.IsRewind ? Visibility.Collapsed : Visibility.Visible;
            PlayerPosterHint.Text = (_editor.IsRewind ? "Rewind · " : "Original · ") + ClipDisplay.Duration(clip!.DurationSeconds);
            PlayerPosterHint.Visibility = Visibility.Visible;
        }
        // Availability never closes the side panel or starts a decoder.
    }

    /// <summary>File facts in Details: game, recorded time, original format and size, file name.</summary>
    private void UpdateDetailsFacts()
    {
        if (!_initialized || TxtDetailGame is null) return;
        var clip = _vm.SelectedClip;
        if (clip == null || _editor.IsRewind)
        {
            TxtDetailGame.Text = TxtDetailRecorded.Text = TxtDetailOriginal.Text = TxtDetailFile.Text = "";
            TxtDetailFile.ToolTip = null;
            UpdateListStates();
            return;
        }
        string game = !string.IsNullOrWhiteSpace(clip.GameName) ? clip.GameName : ClipTitleRules.CleanSource(clip.TargetName);
        TxtDetailGame.Text = string.IsNullOrWhiteSpace(game) ? "Not set" : game;
        TxtDetailRecorded.Text = Recorded(clip.CreatedAt, DateTime.Now);
        TxtDetailOriginal.Text = OriginalSummary(clip);
        TxtDetailFile.Text = Path.GetFileName(clip.OriginalFilePath);
        TxtDetailFile.ToolTip = clip.OriginalFilePath;
        UpdateListStates();
    }

    private void UpdateListStates()
    {
        if (!_initialized || TxtNoMarkers is null) return;
        TxtNoMarkers.Visibility = _vm.ClipMarkers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtNoAudio.Visibility = _vm.SelectedClip is { } clip && clip.AudioTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>"Today, 9:41 PM", "Yesterday, 9:41 PM" or "Nov 3, 9:41 PM".</summary>
    private static string Recorded(DateTime created, DateTime now)
    {
        string time = created.ToString("h:mm tt", DisplayCulture);
        if (created.Date == now.Date) return "Today, " + time;
        if (created.Date == now.Date.AddDays(-1)) return "Yesterday, " + time;
        return created.ToString(created.Year == now.Year ? "MMM d" : "MMM d, yyyy", DisplayCulture) + ", " + time;
    }

    /// <summary>"1920×1080 · 60 fps · 41.2 MB", leaving out what is unknown.</summary>
    private static string OriginalSummary(ClipMetadata clip)
    {
        var parts = new System.Collections.Generic.List<string>(3);
        if (clip.Width > 0 && clip.Height > 0) parts.Add($"{clip.Width}×{clip.Height}");
        if (clip.Fps > 0) parts.Add($"{clip.Fps} fps");
        if (clip.FileSizeBytes > 0) parts.Add(DragTileText.Megabytes(clip.FileSizeBytes));
        return parts.Count == 0 ? "Unknown" : string.Join(" · ", parts);
    }
}
