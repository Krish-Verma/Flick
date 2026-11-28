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
/// Task 11 editor, in the existing unshown single-Application fixture: Rewind mode swaps the
/// header and the side panel and keeps its range off the library; Discard deletes the snapshot;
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

    private static void RewindModeKeepsItsRangeAndDiscardDeletes(MainWindow window, MainViewModel vm, EditorViewModel model)
    {
        string root = Path.Combine(Path.GetTempPath(), "Flick-Rewind-Editor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string snapshot = Path.Combine(root, "Flick_rewind_fixture.mkv");
        File.WriteAllBytes(snapshot, [1, 2, 3, 4]); // State-only sentinel; never handed to a decoder.
        var selectedBefore = vm.SelectedClip;
        var selectedTrimBefore = selectedBefore == null ? (0d, 0d) : (selectedBefore.TrimStartSeconds, selectedBefore.TrimEndSeconds);
        var editor = ShellParts.Editor(window);
        try
        {
            var clip = new ClipMetadata { Id = "rewind-fixture", Title = "Rewind", OriginalFilePath = snapshot, DurationSeconds = 120, Fps = 60, TrimEndSeconds = 120 };
            Assert.True(clip.ApplyAvailabilityObservation(snapshot, true));
            var info = new ReplaySavedInfo("rewind_fixture", snapshot, ["Game", "Mic"], "game.exe", "Game", IsTemp: true);
            ShellParts.CallEditor(window, "OpenRewind", new RewindSession(info, clip, "Game"));
            Drain(window.Dispatcher);

            Assert.True(model.IsRewind);
            Assert.True((bool)typeof(LocalClip.App.Views.EditorView).GetProperty("IsRewind", Hidden)!.GetValue(editor)!);
            Assert.Equal("Rewind · last 2:00", ShellParts.EditorPart<TextBlock>(window, "TxtRewindTitle").Text);
            Assert.Equal(Visibility.Visible, ShellParts.EditorPart<TextBlock>(window, "TxtRewindTitle").Visibility);
            Assert.Equal(Visibility.Collapsed, ShellParts.EditorPart<TextBlock>(window, "TxtEditorTitle").Visibility);
            Assert.Equal(Visibility.Visible, ShellParts.EditorPart<FrameworkElement>(window, "RewindActions").Visibility);
            Assert.Equal(Visibility.Collapsed, ShellParts.EditorPart<FrameworkElement>(window, "ClipHeaderActions").Visibility);
            foreach (string section in new[] { "SharePanel", "AudioPanel", "ClipDetailsPanel" })
                Assert.Equal(Visibility.Collapsed, ShellParts.EditorPart<FrameworkElement>(window, section).Visibility);
            Assert.Equal(Visibility.Visible, ShellParts.EditorPart<FrameworkElement>(window, "RewindPanel").Visibility);
            Assert.Equal(Visibility.Visible, ShellParts.EditorPart<FrameworkElement>(window, "SidePanel").Visibility);
            Assert.Equal(Visibility.Collapsed, ShellParts.EditorPart<Image>(window, "PlayerPoster").Visibility);
            Assert.Null(ShellParts.EditorPart<System.Windows.Controls.MediaElement>(window, "VideoPlayer").Source);
            var timeline = ShellParts.EditorPart<TrimRangeControl>(window, "TrimTimeline");
            Assert.Equal(120, timeline.OriginalDuration);
            Assert.Equal(0, timeline.MarkerCount);
            Assert.True(ShellParts.EditorPart<Button>(window, "BtnRewindKeep").IsEnabled);

            // The range stays on the snapshot: the library clip is never trimmed.
            ShellParts.CallEditor(window, "TrimTimeline_RangeCommitted", timeline, new TrimRangeCommittedEventArgs(10, 40));
            Assert.Equal(10, clip.TrimStartSeconds);
            Assert.Equal(40, clip.TrimEndSeconds);
            Assert.Equal("0:30.0 from 0:10.0", ShellParts.EditorPart<TextBlock>(window, "TxtRewindSelection").Text);
            if (selectedBefore != null)
                Assert.Equal(selectedTrimBefore, (selectedBefore.TrimStartSeconds, selectedBefore.TrimEndSeconds));

            // A library change underneath does not replace the snapshot on screen.
            typeof(MainViewModel).GetMethod("OnPropertyChanged", Hidden, null, [typeof(string)], null)!
                .Invoke(vm, [nameof(MainViewModel.SelectedClip)]);
            Drain(window.Dispatcher);
            Assert.True(model.IsRewind);
            Assert.Equal(120, timeline.OriginalDuration);
            Assert.Equal(10, timeline.SelectionStart, 6);

            ShellParts.CallEditor(window, "RewindDiscard_Click", window, new RoutedEventArgs());
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (File.Exists(snapshot) && DateTime.UtcNow < deadline)
            {
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Thread.Sleep(5);
            }
            Assert.False(File.Exists(snapshot)); // Discard deletes the temp file.
            Assert.False(model.IsRewind);
            Assert.Equal(ShellParts.Content("Shelf"), typeof(MainWindow).GetProperty("CurrentContent", Hidden)!.GetValue(window));
        }
        finally
        {
            model.LeaveRewind();
            Directory.Delete(root, true);
        }
    }

    private static void Drain(Dispatcher dispatcher)
    {
        for (int pass = 0; pass < 3; pass++)
            dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle, CancellationToken.None, TimeSpan.FromSeconds(2));
    }
}
