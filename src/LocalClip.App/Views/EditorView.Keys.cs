using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LocalClip.Core.Rules;

namespace LocalClip.App.Views;

/// <summary>
/// Editor keys (spec 5.3 and feature 14), routed by the shell's PreviewKeyDown while the editor
/// shows. Every shortcut is inactive while typing; arrows stay with sliders, segmented controls
/// and the trim handles that own them.
/// </summary>
public partial class EditorView
{
    /// <summary>Returns true when the key was handled.</summary>
    internal bool HandlePreviewKey(KeyEventArgs e)
    {
        if (!_initialized) return false;
        var focused = Keyboard.FocusedElement;
        bool typing = focused is TextBoxBase or PasswordBox || focused is ComboBox { IsEditable: true };
        var modifiers = Keyboard.Modifiers;

        if (e.Key == Key.Escape)
        {
            if (HandleCustomSizeEscape(e)) return true;
            if (_editor.IsSnackbarVisible && modifiers == ModifierKeys.None && !typing) { _editor.DismissSnackbar(); return true; }
            if (_editor.IsKeepingRewind) return true; // Swallowed while Keep copies the snapshot.
            if (modifiers != ModifierKeys.None || typing || focused is ComboBox) return false;
            RequestBack();
            return true;
        }
        if (typing || CurrentClip == null) return false;

        if (modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.Z when !_editor.IsRewind: UndoTrim_Click(this, new RoutedEventArgs()); return true;
                case Key.C when !_editor.IsRewind: _ = RunPrimaryShareAsync(copyOnly: true); return true;
                case Key.Left when !OwnsArrows(focused): SeekOriginal(OriginalPlayhead - 5); return true;
                case Key.Right when !OwnsArrows(focused): SeekOriginal(OriginalPlayhead + 5); return true;
                default: return false;
            }
        }
        if (modifiers == ModifierKeys.Shift)
        {
            // Nudge the selected handle by 0.1 s (one press = one committed edit).
            if (e.Key is not (Key.Left or Key.Right) || focused is Thumb || OwnsArrows(focused)) return false;
            double moved = TrimTimeline.NudgeActiveHandle(e.Key == Key.Left ? -1 : 1);
            if (double.IsFinite(moved)) { PausePlayback(); SeekOriginal(moved); }
            return true;
        }
        if (modifiers != ModifierKeys.None) return false;

        bool button = focused is ButtonBase && !ReferenceEquals(focused, BtnPlayPause) && !ReferenceEquals(focused, BtnPlayPoster);
        switch (e.Key)
        {
            case Key.Space:
                // A focused button, segment or handle keeps Space for itself.
                if (button || focused is ListBoxItem or Thumb or Slider or ComboBox) return false;
                TogglePlayback();
                return true;
            case Key.K: TogglePlayback(); return true;
            case Key.J: PausePlayback(); SeekOriginal(EditorPlayback.Jump(OriginalPlayhead, -EditorPlayback.JumpSeconds, CurrentClip.DurationSeconds)); return true;
            case Key.L: PausePlayback(); SeekOriginal(EditorPlayback.Jump(OriginalPlayhead, EditorPlayback.JumpSeconds, CurrentClip.DurationSeconds)); return true;
            case Key.OemComma: StepFrame(-1); return true;
            case Key.OemPeriod: StepFrame(+1); return true;
            case Key.I: SetTrimIn_Click(this, new RoutedEventArgs()); return true;
            case Key.O: SetTrimOut_Click(this, new RoutedEventArgs()); return true;
            case Key.M when !_editor.IsRewind: AddMarker_Click(this, new RoutedEventArgs()); return true;
            case Key.F2 when !_editor.IsRewind: BtnRename_Click(this, new RoutedEventArgs()); return true;
            case Key.Enter:
                if (button || focused is ListBoxItem or ComboBox or Expander) return false;
                if (_editor.IsRewind) { RewindKeep_Click(this, new RoutedEventArgs()); return true; }
                _ = RunPrimaryShareAsync(copyOnly: false);
                return true;
            case Key.Left when !OwnsArrows(focused): SeekOriginal(OriginalPlayhead - 1); return true;
            case Key.Right when !OwnsArrows(focused): SeekOriginal(OriginalPlayhead + 1); return true;
            case Key.Home when !OwnsArrows(focused): SeekOriginal(0); return true;
            case Key.End when !OwnsArrows(focused): SeekOriginal(CurrentClip.DurationSeconds); return true;
            default: return false;
        }
    }

    /// <summary>Controls that use the arrow keys themselves.</summary>
    private static bool OwnsArrows(IInputElement? focused) =>
        focused is Slider or Thumb or ListBoxItem or ComboBox or ScrollViewer or MenuItem;

    /// <summary>, and . : one frame (1/fps, or 1/60 s when the fps is unknown), paused.</summary>
    private void StepFrame(int direction)
    {
        if (CurrentClip is not { } clip) return;
        PausePlayback();
        SeekOriginal(EditorPlayback.StepFrame(OriginalPlayhead, direction, clip.Fps, clip.DurationSeconds));
    }
}
