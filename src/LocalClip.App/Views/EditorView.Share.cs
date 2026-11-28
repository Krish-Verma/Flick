using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalClip.App.Services;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views;

/// <summary>
/// Share (spec 5.3): size presets plus Custom, shape (Original, Fit 9:16, Fill 9:16, Square),
/// Export &amp; copy, the drag tile, Show in folder, Copy file, Recent exports and the webhook.
/// Export runs through main's tested ExportForDiscordAsync; a stale export only changes the
/// tile and the buttons, never the panel.
/// </summary>
public partial class EditorView
{
    private const int CustomCapIndex = 4;
    private static readonly int[] CapPresets = [10, 20, 50, 100];

    private void ExportCap_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _updatingExportCap || ExportCapChoices is null || CustomCapPanel is null || TxtCustomMb is null) return;
        bool custom = ExportCapChoices.SelectedIndex == CustomCapIndex;
        CustomCapPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (custom)
        {
            TxtCustomMb.Text = _vm.TargetSizeMb.ToString();
            TxtCustomMb.SelectAll();
            return; // Choosing Custom never silently changes a saved cap.
        }
        int index = ExportCapChoices.SelectedIndex;
        ApplyExportSize(index >= 0 && index < CapPresets.Length ? CapPresets[index] : _vm.TargetSizeMb);
    }

    private void ApplyExportSize(int cap)
    {
        if (_vm.IsExporting)
        {
            _vm.StatusDetails = "Finish or cancel the current export before changing its size.";
            UpdateSharePresetSelection();
            return;
        }
        try
        {
            _vm.TargetSizeMb = cap;
            _vm.RecheckShareReadiness(); // Keeps a recent export's active cap while clearing a rejected draft.
            UpdateSharePresetSelection();
        }
        catch (Exception ex)
        {
            _vm.StatusDetails = "Couldn't save the size limit: " + ex.Message;
            _vm.ExportStatusMessage = _vm.StatusDetails;
            UpdateSharePresetSelection();
        }
    }

    private void TxtCustomMb_LostFocus(object sender, RoutedEventArgs e)
    {
        if (ExportCapChoices.SelectedIndex == CustomCapIndex) TryApplyCustomSize();
    }

    private void CustomMb_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TryApplyCustomSize();
            e.Handled = true;
        }
    }

    private bool TryApplyCustomSize()
    {
        if (!int.TryParse(TxtCustomMb.Text, out var cap) || !ShareExportTargets.IsValid(cap))
        {
            _vm.IsExportReady = false; // No copy or drag with a rejected size draft.
            _vm.ExportStatusMessage = "Choose a custom size from 1 to 250 MB before exporting.";
            return false;
        }
        ApplyExportSize(cap);
        return _vm.TargetSizeMb == cap;
    }

    /// <summary>
    /// Esc inside the custom size field: the first press restores the applied size, the next
    /// leaves the field (a third returns to the shelf). Returns true when handled.
    /// </summary>
    private bool HandleCustomSizeEscape(KeyEventArgs e)
    {
        if (CustomCapPanel.Visibility != Visibility.Visible ||
            !(ReferenceEquals(e.OriginalSource, TxtCustomMb) || TxtCustomMb.IsKeyboardFocusWithin)) return false;
        if (TxtCustomMb.Text != _vm.TargetSizeMb.ToString())
        {
            TxtCustomMb.Text = _vm.TargetSizeMb.ToString();
            _vm.RecheckShareReadiness();
            return true;
        }
        if (ExportCapChoices.ItemContainerGenerator.ContainerFromIndex(CustomCapIndex) is ListBoxItem item && item.IsVisible) item.Focus();
        else Keyboard.ClearFocus();
        return true;
    }

    internal void UpdateSharePresetSelection()
    {
        if (!_initialized) return;
        _updatingExportCap = true;
        try
        {
            int cap = _vm.TargetSizeMb;
            int index = Array.IndexOf(CapPresets, cap);
            ExportCapChoices.SelectedIndex = index >= 0 ? index : CustomCapIndex;
            CustomCapPanel.Visibility = ExportCapChoices.SelectedIndex == CustomCapIndex ? Visibility.Visible : Visibility.Collapsed;
            TxtCustomMb.Text = cap.ToString();
            ExportCapChoices.IsEnabled = !_vm.IsExporting;
            TxtCustomMb.IsEnabled = !_vm.IsExporting;
        }
        finally { _updatingExportCap = false; }
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e) => await RunPrimaryShareAsync(copyOnly: false);

    /// <summary>
    /// Export &amp; copy (button and Enter), or Ctrl+C (<paramref name="copyOnly"/>): a ready file is
    /// copied at once; otherwise the player is released and the clip exported.
    /// </summary>
    private async Task RunPrimaryShareAsync(bool copyOnly)
    {
        if (_editor.IsRewind || _vm.SelectedClip == null) return;
        if (ExportCapChoices.SelectedIndex == CustomCapIndex && !TryApplyCustomSize()) return;
        bool exports = copyOnly ? !_vm.ShareCanCopy : !_editor.PrimaryCopiesReadyFile;
        if (exports)
        {
            if (!_vm.CanStartExport) return;
            CancelPendingPreview();
            SuspendPlayback(clearSource: true);
        }
        var operation = copyOnly ? _editor.CopyForDiscordAsync() : _editor.ExportAndCopyAsync();
        UpdateSharePresetSelection(); // Size switching is disabled as soon as the export starts.
        await operation;
        UpdateSharePresetSelection();
    }

    private void BtnCancelExport_Click(object sender, RoutedEventArgs e) => _vm.CancelShareExport();

    private void ShareDragTile_DragRequested(object? sender, EventArgs e)
    {
        if (!_vm.TryGetReadyShareFile(out var path))
        {
            _vm.ExportStatusMessage = "Share file changed · export again";
            return;
        }
        try
        {
            var data = ShareService.CreateDragData(path, _vm.SelectedClip?.ThumbnailPath);
            var result = DragDrop.DoDragDrop(ShareDragTile, data, DragDropEffects.Copy);
            _vm.ExportStatusMessage = result == DragDropEffects.None
                ? "Drag cancelled. Your MP4 is still ready."
                : "File handed to Windows. Check the attachment in Discord.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        { _vm.ExportStatusMessage = "Windows couldn't start the drag. Try Copy file instead."; }
        catch (IOException)
        { _vm.IsExportReady = false; _vm.ExportStatusMessage = "The MP4 is no longer available. Export it again."; }
    }

    private async void ShareDragTile_CopyRequested(object? sender, EventArgs e) => await RunPrimaryShareAsync(copyOnly: true);

    private void BtnCopyFile_Click(object sender, RoutedEventArgs e)
    {
        _vm.CopyExportedFileToClipboard();
        if (_vm.ExportStatusMessage.StartsWith("File copied", StringComparison.Ordinal))
            _editor.ShowSnackbar(ViewModels.EditorViewModel.CopiedMessage);
    }

    private void BtnOpenExportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.TryGetReadyShareFile(out var path)) ViewModels.EditorViewModel.ShowInFolder(path);
        else _vm.OpenExportFolder();
    }

    private async void BtnSendWebhook_Click(object sender, RoutedEventArgs e) => await _vm.SendToDiscordWebhookAsync();

    private void ShareDetails_Click(object sender, RoutedEventArgs args)
    {
        string message = _vm.ExportStatusMessage;
        if (string.IsNullOrWhiteSpace(message)) message = _vm.ShareTileHint;
        FlickDialog.Show(message + "\n\n" + _vm.ExportAspectDescription + "\n" + _vm.ShareSizeHint,
            "Export details", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ResetAudioMix_Click(object sender, RoutedEventArgs e)
    {
        _vm.ResetAudioMix();
        if (_playerView == PlayerView.Exported) ShowOriginalPreview(startPlaying: false);
    }
}
