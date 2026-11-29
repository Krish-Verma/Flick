using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalClip.App.ViewModels;
using LocalClip.App.Views.Components;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.App.Tests;

/// <summary>
/// Task 11 editor, in the existing unshown single-Application fixture: Rewind never takes focus
/// (R1), Discard/Esc/Back hold the snapshot behind Undo (R2), Rewind mode swaps the header and
/// the side panel and keeps its range off the library;
/// a stale export never closes the panel; the Export &amp; copy label follows the setting; the
/// snackbar, speed and Fill choices are wired. No video decoder, FFmpeg, capture or clipboard.
/// </summary>
internal static class EditorAssertions
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static void Run(MainWindow window, MainViewModel vm)
    {
        Assert.True(window.Dispatcher.CheckAccess());
        Assert.False(window.IsLoaded);
        var editor = ShellParts.Editor(window);
        var model = Assert.IsType<EditorViewModel>(editor.DataContext);
        Assert.Same(vm, model.Main);
        SidePanelChoicesAndLabels(window, vm, model);
        StaleExportNeverClosesThePanel(window, vm);
        SnackbarStopsWhenHidden(window, model);
        RewindModeKeepsItsRangeAndDiscardDeletes(window, vm, model);
        Assert.False(vm.CaptureHost.IsRunning);
    }

    private static void SidePanelChoicesAndLabels(MainWindow window, MainViewModel vm, EditorViewModel model)
    {
        var aspect = ShellParts.EditorPart<ComboBox>(window, "CmbShareAspect");
        Assert.Contains(ExportAspectPresets.Fill9x16, aspect.ItemsSource.Cast<string>());
        Assert.Contains(ExportAspectPresets.Vertical9x16, aspect.ItemsSource.Cast<string>());

        var speed = ShellParts.EditorPart<ListBox>(window, "SpeedSwitch");
        Assert.Equal(new[] { "0.5×", "1×", "2×" }, model.SpeedChoices.Select(choice => choice.Label));
        Assert.Equal(1d, model.PreviewSpeed);
        model.SelectedSpeed = model.SpeedChoices[2];
        Drain(window.Dispatcher);
        Assert.Equal(2d, model.PreviewSpeed);
        Assert.Same(model.SpeedChoices[2], speed.SelectedItem);
        model.PreviewSpeed = 1;
        Assert.Same(model.SpeedChoices[1], model.SelectedSpeed);
        Assert.True(model.LoopPlayback); // Playback loops inside the trim range by default.

        var label = ShellParts.EditorPart<TextBlock>(window, "TxtExportLabel");
        bool copyBefore = vm.Settings.CopyAfterExport;
        var notify = typeof(EditorViewModel).GetMethod("OnSettingsChanged", Hidden)!;
        try
        {
            vm.Settings.CopyAfterExport = true; notify.Invoke(model, [vm.Settings]); Drain(window.Dispatcher);
            Assert.Equal("Export & copy", label.Text);
            vm.Settings.CopyAfterExport = false; notify.Invoke(model, [vm.Settings]); Drain(window.Dispatcher);
            Assert.Equal("Export MP4", label.Text);
            Assert.False(model.PrimaryCopiesReadyFile);
        }
        finally { vm.Settings.CopyAfterExport = copyBefore; notify.Invoke(model, [vm.Settings]); }

        var tile = ShellParts.EditorPart<DragTile>(window, "ShareDragTile");
        Drain(window.Dispatcher);
        Assert.Equal(model.DragTileTitle, Assert.IsType<TextBlock>(tile.FindName("TxtTileTitle")).Text);
        Assert.Equal(Visibility.Collapsed, Assert.IsType<HorizonBand>(tile.FindName("TileProgress")).Visibility);
        Assert.Equal("I / O set trim · J K L scrub · , . step frame", ShellParts.EditorPart<TrimRangeControl>(window, "TrimTimeline").HintText);
    }

    private static void StaleExportNeverClosesThePanel(MainWindow window, MainViewModel vm)
    {
        var editor = ShellParts.Editor(window);
        var mode = ShellParts.EditorField("_playerView");
        object before = mode.GetValue(editor)!;
        bool readyBefore = vm.IsExportReady;
        var panels = new[] { "SidePanel", "SharePanel", "AudioPanel", "ClipDetailsPanel" }
            .Select(name => ShellParts.EditorPart<FrameworkElement>(window, name)).ToArray();
        var visibility = panels.Select(panel => panel.Visibility).ToArray();
        try
        {
            mode.SetValue(editor, Enum.Parse(mode.FieldType, "Exported"));
            vm.IsExportReady = true;
            vm.IsExportReady = false; // The export went stale after an edit.
            Drain(window.Dispatcher);
            Assert.Equal("Original", mode.GetValue(editor)!.ToString());
            Assert.Equal(visibility, panels.Select(panel => panel.Visibility).ToArray());
            Assert.Null(ShellParts.EditorPart<System.Windows.Controls.MediaElement>(window, "VideoPlayer").Source);
        }
        finally { mode.SetValue(editor, before); vm.IsExportReady = readyBefore; }
    }

    private static void SnackbarStopsWhenHidden(MainWindow window, EditorViewModel model)
    {
        var snackbar = ShellParts.EditorPart<Border>(window, "EditorSnackbar");
        var timer = Assert.IsType<DispatcherTimer>(typeof(EditorViewModel).GetField("_snackbarTimer", Hidden)!.GetValue(model));
        bool invoked = false;
        model.OnWindowShown();
        model.ShowSnackbar(EditorViewModel.FrameSavedMessage, "Show in folder", () => invoked = true);
        Drain(window.Dispatcher);
        Assert.Equal(Visibility.Visible, snackbar.Visibility);
        Assert.Equal("Frame saved", ShellParts.EditorPart<TextBlock>(window, "TxtEditorSnackbar").Text);
        Assert.Equal(Visibility.Visible, ShellParts.EditorPart<Button>(window, "BtnEditorSnackbarAction").Visibility);
        Assert.True(timer.IsEnabled);
        model.InvokeSnackbarAction();
        Assert.True(invoked);
        Assert.False(model.IsSnackbarVisible);

        model.ShowSnackbar(EditorViewModel.CopiedMessage);
        Assert.Equal("Copied, paste in Discord", model.SnackbarText);
        ShellParts.CallEditor(window, "OnWindowHidden"); // Spec 6.1: no timers while hidden.
        Drain(window.Dispatcher);
        Assert.False(timer.IsEnabled);
        Assert.Equal(Visibility.Collapsed, snackbar.Visibility);
        model.ShowSnackbar("Hidden message");
        Assert.False(timer.IsEnabled);
        model.DismissSnackbar();
        model.OnWindowShown();
    }

    private static RewindSession Snapshot(string root, string name, double seconds = 120)
    {
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, [1, 2, 3, 4]); // State-only sentinel; never handed to a decoder.
        var clip = new ClipMetadata { Id = "rewind-" + name, Title = "Rewind", OriginalFilePath = path, DurationSeconds = seconds, Fps = 60, TrimEndSeconds = seconds };
        Assert.True(clip.ApplyAvailabilityObservation(path, true));
        var info = new ReplaySavedInfo("rewind_" + name, path, ["Game", "Mic"], "game.exe", "Game", IsTemp: true);
        return new RewindSession(info, clip, "Game");
    }

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < deadline)
        {
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(5);
        }
        Assert.True(done());
    }

    /// <summary>
    /// R1: a snapshot never takes focus. The unshown fixture window is neither visible nor active,
    /// so the snapshot waits behind the toast (no player work), a newer one replaces and deletes it,
    /// and it opens when the user brings Flick forward. R2: Discard, Esc and Back hold it behind
    /// "Rewind discarded" · Undo; Undo reopens it; closing the snackbar deletes it. Esc and Back
    /// are swallowed while Keep runs. The range stays on the snapshot, never on the library clip.
    /// </summary>
    private static void RewindModeKeepsItsRangeAndDiscardDeletes(MainWindow window, MainViewModel vm, EditorViewModel model)
    {
        string root = Path.Combine(Path.GetTempPath(), "Flick-Rewind-Editor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var selectedBefore = vm.SelectedClip;
        var selectedTrimBefore = selectedBefore == null ? (0d, 0d) : (selectedBefore.TrimStartSeconds, selectedBefore.TrimEndSeconds);
        var editor = ShellParts.Editor(window);
        var shelf = Assert.IsType<ShelfViewModel>(typeof(MainWindow).GetProperty("ShelfModel", Hidden)!.GetValue(window));
        var announce = typeof(MainWindow).GetField("_announceRewind", Hidden)!;
        var pending = typeof(MainWindow).GetField("_pendingRewind", Hidden)!;
        object? announceBefore = announce.GetValue(window);
        object Content() => typeof(MainWindow).GetProperty("CurrentContent", Hidden)!.GetValue(window)!;
        void Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, Hidden)!.Invoke(window, args);
        using var input = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("Flick rewind keyboard fixture")
        { Width = 1, Height = 1, WindowStyle = 0 });
        bool Escape()
        {
            var key = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, input, Environment.TickCount,
                System.Windows.Input.Key.Escape) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
            Call("MainWindow_PreviewKeyDown", window, key);
            return key.Handled;
        }
        var announced = new List<string>();
        try
        {
            // ---- R1: hidden or behind another window, the snapshot waits behind the toast ----
            announce.SetValue(window, new Action<string, Action>((detail, _) => announced.Add(detail)));
            Assert.False(window.IsVisible || window.IsActive);
            var first = Snapshot(root, "Flick_first.mkv");
            Call("PresentRewind", first);
            Assert.Same(first, pending.GetValue(window));
            Assert.Equal(new[] { "Rewind · last 2:00" }, announced);
            Assert.False(model.IsRewind); // No editor and no decoder while hidden.
            Assert.Null(ShellParts.EditorPart<System.Windows.Controls.MediaElement>(window, "VideoPlayer").Source);

            var session = Snapshot(root, "Flick_second.mkv");
            Call("PresentRewind", session);
            Assert.Same(session, pending.GetValue(window));
            PumpUntil(window.Dispatcher, () => !File.Exists(first.Path)); // The replaced snapshot never leaks.
            Assert.Equal(2, announced.Count);

            Call("OpenPendingRewind"); // What showing or activating Flick (or Open) does.
            Drain(window.Dispatcher);
            Assert.Null(pending.GetValue(window));
            Assert.True(model.IsRewind);
            Assert.Equal(ShellParts.Content("Editor"), Content());

            Assert.True((bool)typeof(LocalClip.App.Views.EditorView).GetProperty("IsRewind", Hidden)!.GetValue(editor)!);
            Assert.Equal("Rewind · last 2:00", ShellParts.EditorPart<TextBlock>(window, "TxtRewindTitle").Text);
            Assert.Equal(Visibility.Visible, ShellParts.EditorPart<TextBlock>(window, "TxtRewindTitle").Visibility);
            Assert.Equal(Visibility.Collapsed, ShellParts.EditorPart<TextBlock>(window, "TxtEditorTitle").Visibility);
            Assert.Equal(Visibility.Visible, ShellParts.EditorPart<FrameworkElement>(window, "RewindActions").Visibility);
            Assert.Equal(Visibility.Collapsed, ShellParts.EditorPart<FrameworkElement>(window, "ClipHeaderActions").Visibility);
            foreach (string section in new[] { "SharePanel", "AudioPanel", "ClipDetailsPanel" })
                Assert.Equal(Visibility.Collapsed, ShellParts.EditorPart<FrameworkElement>(window, section).Visibility);
            Assert.Equal(Visibility.Visible, ShellParts.EditorPart<FrameworkElement>(window, "RewindPanel").Visibility);
            Assert.Equal(Visibility.Collapsed, ShellParts.EditorPart<Image>(window, "PlayerPoster").Visibility);
            Assert.Null(ShellParts.EditorPart<System.Windows.Controls.MediaElement>(window, "VideoPlayer").Source);
            var timeline = ShellParts.EditorPart<TrimRangeControl>(window, "TrimTimeline");
            Assert.Equal(120, timeline.OriginalDuration);
            Assert.Equal(0, timeline.MarkerCount);

            // The range stays on the snapshot: the library clip is never trimmed.
            ShellParts.CallEditor(window, "TrimTimeline_RangeCommitted", timeline, new TrimRangeCommittedEventArgs(10, 40));
            Assert.Equal(10, session.Clip.TrimStartSeconds);
            Assert.Equal(40, session.Clip.TrimEndSeconds);
            Assert.Equal("0:30.0 from 0:10.0", ShellParts.EditorPart<TextBlock>(window, "TxtRewindSelection").Text);
            if (selectedBefore != null)
                Assert.Equal(selectedTrimBefore, (selectedBefore.TrimStartSeconds, selectedBefore.TrimEndSeconds));
            typeof(MainViewModel).GetMethod("OnPropertyChanged", Hidden, null, [typeof(string)], null)!
                .Invoke(vm, [nameof(MainViewModel.SelectedClip)]);
            Drain(window.Dispatcher);
            Assert.True(model.IsRewind); // A library change underneath does not replace the snapshot.
            Assert.Equal(10, timeline.SelectionStart, 6);

            // ---- Esc and Back are swallowed while Keep copies the snapshot ----
            var keeping = typeof(EditorViewModel).GetProperty(nameof(EditorViewModel.IsKeepingRewind))!;
            keeping.SetValue(model, true);
            try
            {
                Assert.True(Escape());
                ShellParts.CallEditor(window, "BtnBackToLibrary_Click", window, new RoutedEventArgs());
                Assert.True(model.IsRewind);
                Assert.Equal(ShellParts.Content("Editor"), Content());
                Assert.False(shelf.IsSnackbarVisible);
            }
            finally { keeping.SetValue(model, false); }

            // ---- R2: Esc discards with Undo; Undo reopens ----
            Assert.True(Escape());
            Drain(window.Dispatcher);
            Assert.False(model.IsRewind);
            Assert.Equal(ShellParts.Content("Shelf"), Content());
            Assert.Equal("Rewind discarded", shelf.SnackbarText);
            Assert.Equal("Undo", shelf.SnackbarAction);
            Assert.True(shelf.HasPendingSnackbarCommit);
            var shelfTimer = Assert.IsType<DispatcherTimer>(typeof(ShelfViewModel).GetField("_snackbarTimer", Hidden)!.GetValue(shelf));
            bool shelfVisible = (bool)typeof(ShelfViewModel).GetField("_windowVisible", Hidden)!.GetValue(shelf)!;
            Assert.Equal(shelfVisible, shelfTimer.IsEnabled); // 6 s, and only while the window is visible.
            Assert.True(File.Exists(session.Path));
            shelf.InvokeSnackbarAction();
            Drain(window.Dispatcher);
            Assert.True(model.IsRewind);
            Assert.Same(session, model.Rewind);
            Assert.Equal(ShellParts.Content("Editor"), Content());
            Assert.False(shelf.IsSnackbarVisible);
            Assert.True(File.Exists(session.Path));

            // ---- Opening another snapshot discards the open one through the same Undo ----
            var third = Snapshot(root, "Flick_third.mkv", 60);
            ShellParts.CallEditor(window, "OpenRewind", third);
            Drain(window.Dispatcher);
            Assert.Same(third, model.Rewind);
            Assert.Equal("Rewind · last 1:00", ShellParts.EditorPart<TextBlock>(window, "TxtRewindTitle").Text);
            Assert.Equal("Rewind discarded", shelf.SnackbarText);
            shelf.DismissSnackbar(commit: true); // The snackbar closed without Undo.
            PumpUntil(window.Dispatcher, () => !File.Exists(session.Path));
            Assert.True(File.Exists(third.Path));

            // ---- Discard and Back go the same way; hiding the window commits (no timer while hidden) ----
            ShellParts.CallEditor(window, "RewindDiscard_Click", window, new RoutedEventArgs());
            Drain(window.Dispatcher);
            Assert.False(model.IsRewind);
            Assert.Equal(ShellParts.Content("Shelf"), Content());
            Assert.Equal("Rewind discarded", shelf.SnackbarText);
            Assert.True(File.Exists(third.Path));
            shelf.OnWindowHidden();
            Assert.False(shelfTimer.IsEnabled);
            PumpUntil(window.Dispatcher, () => !File.Exists(third.Path));
            Assert.False(shelf.IsSnackbarVisible);
            Assert.False(shelf.HasPendingSnackbarCommit);
        }
        finally
        {
            if (shelfVisibleRestore(shelf)) shelf.OnWindowShown();
            announce.SetValue(window, announceBefore);
            pending.SetValue(window, null);
            model.LeaveRewind();
            shelf.DismissSnackbar(commit: false);
            Directory.Delete(root, true);
        }
    }

    private static bool shelfVisibleRestore(ShelfViewModel shelf) =>
        !(bool)typeof(ShelfViewModel).GetField("_windowVisible", Hidden)!.GetValue(shelf)!;

    private static void Drain(Dispatcher dispatcher)
    {
        for (int pass = 0; pass < 3; pass++)
            dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle, CancellationToken.None, TimeSpan.FromSeconds(2));
    }
}
