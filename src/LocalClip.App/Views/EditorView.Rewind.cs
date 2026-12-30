using System.Windows;
using LocalClip.App.ViewModels;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views;

/// <summary>
/// Rewind mode (spec 5.3): the editor plays a temporary snapshot of the live buffer. The header
/// reads "Rewind · last m:ss" with Keep selection and Discard; Share and Details give way to a
/// Rewind card, because the snapshot is not a clip until it is kept. Its Audio section edits the
/// snapshot's mix in memory, and Keep carries it onto the kept clip. Leaving any way but
/// Keep (Discard, Esc, Back, another view) discards the snapshot with an Undo in the shell.
/// </summary>
public partial class EditorView
{
    /// <summary>Raised after Keep selection registered the clip.</summary>
    public event Action? RewindKept;

    /// <summary>
    /// The snapshot was discarded (R2). The shell holds it behind "Rewind discarded" · Undo and
    /// deletes the file when that closes. Without a subscriber the file is deleted at once.
    /// </summary>
    public event Action<RewindSession>? RewindDiscardRequested;

    internal bool IsKeepingRewind => _initialized && _editor.IsKeepingRewind;

    /// <summary>
    /// Opens a snapshot. The shell shows the editor afterwards. A snapshot already open is
    /// discarded first (with Undo), so a replaced snapshot never leaks.
    /// </summary>
    internal void OpenRewind(RewindSession session)
    {
        if (!_initialized) return;
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        _vm.DeactivateSharePresentation();
        var previous = _editor.LeaveRewind();
        if (previous != null && !string.Equals(previous.Path, session.Path, StringComparison.OrdinalIgnoreCase))
            Discard(previous);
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

    /// <summary>Esc and Back: a library clip returns to the shelf; Rewind discards (with Undo) first.</summary>
    private void RequestBack()
    {
        if (TrimTimeline.CancelPendingKeyboardRange()) return;
        if (_editor.IsKeepingRewind) return; // Keep is copying the snapshot: stay until it finishes.
        if (_editor.IsRewind) DiscardOpenRewind();
        BackRequested?.Invoke();
    }

    /// <summary>Leaves Rewind mode and hands the snapshot to the shell's Undo. The player lets go first.</summary>
    private void DiscardOpenRewind()
    {
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        ReleaseVideoPlayer();
        var session = _editor.LeaveRewind();
        if (session != null) Discard(session);
    }

    private void Discard(RewindSession session)
    {
        ReleaseVideoPlayer();
        if (RewindDiscardRequested != null) RewindDiscardRequested(session);
        else _ = Task.Run(() => MainViewModel.DeleteRewindSnapshot(session.Path));
    }

    private async void RewindKeep_Click(object sender, RoutedEventArgs e)
    {
        if (!_editor.CanDecideRewind) return;
        double start = TrimTimeline.SelectionStart, end = TrimTimeline.SelectionEnd;
        // The player must let go of the snapshot before it is copied and deleted.
        CancelPendingPreview();
        SuspendPlayback(clearSource: true);
        ReleaseVideoPlayer();
        var clip = await _editor.KeepRewindAsync(start, end);
        if (clip == null)
        {
            UpdateSelectedAvailabilityUi(refreshPoster: true);
            return;
        }
        ResetPlayerForSelection();
        if (IsVisible) _vm.ActivateSharePresentation();
        FocusDefault();
        RewindKept?.Invoke();
    }

    private void RewindDiscard_Click(object sender, RoutedEventArgs e)
    {
        if (!_editor.CanDecideRewind) return;
        RequestBack();
    }
}
