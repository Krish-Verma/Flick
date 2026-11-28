using System.Windows;
using LocalClip.App.ViewModels;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views;

/// <summary>
/// Rewind mode (spec 5.3): the editor plays a temporary snapshot of the live buffer. The header
/// reads "Rewind · last m:ss" with Keep selection and Discard; Share, Audio and Details give way
/// to a Rewind card, because the snapshot is not a clip until it is kept.
/// </summary>
public partial class EditorView
{
    /// <summary>Raised after Keep selection registered the clip, or Discard deleted the snapshot.</summary>
    public event Action<bool>? RewindClosed;

    /// <summary>Opens a snapshot. The shell shows the editor afterwards.</summary>
    internal void OpenRewind(RewindSession session)
    {
        if (!_initialized) return;
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        _vm.DeactivateSharePresentation();
        _editor.EnterRewind(session);
        ResetPlayerForSelection();
    }

    private void UpdateRewindSelection()
    {
        if (!_initialized || TxtRewindSelection is null) return;
        TxtRewindSelection.Text = _editor.IsRewind
            ? EditorPlayback.FormatTime(TrimTimeline.SelectionEnd - TrimTimeline.SelectionStart) + " from " + EditorPlayback.FormatTime(TrimTimeline.SelectionStart)
            : "";
    }

    private async void RewindKeep_Click(object sender, RoutedEventArgs e)
    {
        if (!_editor.CanDecideRewind) return;
        double start = TrimTimeline.SelectionStart, end = TrimTimeline.SelectionEnd;
        // The player must let go of the snapshot before it is copied and deleted.
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        var clip = await _editor.KeepRewindAsync(start, end);
        if (clip == null)
        {
            UpdateSelectedAvailabilityUi(refreshPoster: true);
            return;
        }
        ResetPlayerForSelection();
        if (IsVisible) _vm.ActivateSharePresentation();
        FocusDefault();
        RewindClosed?.Invoke(true);
    }

    private async void RewindDiscard_Click(object sender, RoutedEventArgs e)
    {
        if (!_editor.CanDecideRewind) return;
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        var deletion = _editor.DiscardRewindAsync();
        RewindClosed?.Invoke(false);
        BackRequested?.Invoke();
        await deletion;
    }
}
