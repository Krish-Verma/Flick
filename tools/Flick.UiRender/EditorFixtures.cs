using System.IO;
using System.Windows;
using System.Windows.Controls;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.App.Views.Components;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;

namespace Flick.UiRender;

internal static partial class Program
{
    /// <summary>
    /// Editor (spec 5.3): Share panel, exporting and ready drag tile, Audio and Details sections,
    /// markers on the timeline, the window minimum, the Frame saved snackbar, and Rewind mode.
    /// Replay is on in the title bar, as when Rewind is reachable. No decoder or export runs.
    /// </summary>
    private static void RenderEditorFixtures(Harness h)
    {
        var vm = h.Vm;
        var lib = h.Lib;
        var model = h.EditorModel;
        vm.CaptureStatus = "Armed";

        Open(h, lib.MarkerClip);
        Require(h.Content() == "Editor", "The editor did not open for the selected clip.");
        RenderEditor(h, "220-editor-share.png", WideWidth, WideHeight,
            "Editor, normal: 'Clutch 1v3' with poster, transport (Play, 0:00.0, frame, speed, Original | Export), filmstrip timeline with the " +
            "sunset band between trim handles at 0:04.2–0:21.8, and the side panel's Share section (size segments, shape, Export, drag tile).");

        RenderEditorRegion(h, "221-editor-timeline-markers.png", "TrimPanel",
            "Editor timeline (2x crop): synthetic filmstrip, trim handles, the selected range band and three ◆ markers at 0:06.2, 0:14.8 and 0:24.1.");

        try
        {
            vm.IsExporting = true;
            vm.ExportProgress = 62;
            vm.ExportStatusMessage = "Visual fixture: encoding the MP4. No export is running for this capture.";
            RenderEditor(h, "222-editor-exporting.png", WideWidth, WideHeight,
                "Editor while exporting: the drag tile reads 'Exporting… 62%' with the horizon band as progress and Cancel beside the primary button.");
        }
        finally
        {
            vm.IsExporting = false;
            vm.ExportProgress = 0;
            vm.ExportStatusMessage = "";
            vm.ActivateSharePresentation();
        }

        const int SectionWidth = 1240, SectionHeight = 720;
        ScrollSidePanelTo(h, "AudioPanel", SectionWidth, SectionHeight);
        RenderEditor(h, "224-editor-audio.png", SectionWidth, SectionHeight,
            "Editor side panel scrolled to Audio: Game, Microphone and System rows with mute toggles and gain sliders (System muted), Reset and Preview mix.",
            keepScroll: true);
        ScrollSidePanelTo(h, "ClipDetailsPanel", SectionWidth, SectionHeight);
        RenderEditor(h, "225-editor-details.png", SectionWidth, SectionHeight,
            "Editor side panel scrolled to Details: game, recorded, original and file facts, Open original, game label, tags, Save details and the marker list.",
            keepScroll: true);
        h.EditorPart<ScrollViewer>("SidePanelScroll").ScrollToTop();

        RenderEditor(h, "226-editor-minimum.png", MinimumWidth(h), MinimumHeight(h),
            "Editor at the window minimum: speed segments hide, the side panel and timeline stay usable.");

        model.ShowSnackbar(EditorViewModel.FrameSavedMessage, "Show in folder", () => { });
        StopTimer(model, "_snackbarTimer"); // A slow runner must not time the snackbar out before the image.
        RenderEditor(h, "227-editor-frame-saved.png", WideWidth, WideHeight,
            "Editor with the 'Frame saved' snackbar and its Show in folder action over the player.");
        model.DismissSnackbar();

        Open(h, lib.ReadyClip);
        if (!PumpUntil(() => model.DragTileReady, h.Main.Dispatcher, 5))
        {
            // Keep the image, but say plainly that the production readiness check refused the file.
            Fail("223: the placeholder export did not pass the production readiness check; the Ready state was forced for the image.");
            vm.IsExportReady = true;
            vm.ReadyExportFilePath = lib.ReadyExportPath;
        }
        RenderEditor(h, "223-editor-ready.png", WideWidth, WideHeight,
            "Editor with a ready share file: the dashed drag tile reads 'Drag to Discord · 18.4 MB' with the file name; Show in folder and Copy file; " +
            "the primary button copies the ready file.");

        // Rewind mode: a synthetic snapshot of the live buffer (a sentinel file, never decoded).
        string rewindFolder = Path.Combine(h.Fixtures, "rewind");
        Directory.CreateDirectory(rewindFolder);
        string snapshot = Path.Combine(rewindFolder, "Flick_rewind_render.mkv");
        File.WriteAllBytes(snapshot, [0x1A, 0x45, 0xDF, 0xA3]);
        var clip = new ClipMetadata
        {
            Id = "rewind-render", Title = "Rewind", OriginalFilePath = snapshot, DurationSeconds = 120, TrimEndSeconds = 120,
            Fps = 60, Width = 1920, Height = 1080, GameName = FixtureLibrary.Valorant
        };
        clip.ApplyAvailabilityObservation(snapshot, true);
        var info = new ReplaySavedInfo("rewind_render", snapshot, ["Game Audio (process tree)", "Microphone"], FixtureLibrary.ValorantExe,
            FixtureLibrary.Valorant, IsTemp: true);
        // The tracks a probe of the snapshot finds, named the way production names them.
        clip.AudioTracks = new()
        {
            new AudioTrackInfo { StreamIndex = 1, TrackIndex = 0, Codec = "aac" },
            new AudioTrackInfo { StreamIndex = 2, TrackIndex = 1, Codec = "aac" },
        };
        LocalClip.Core.Rules.RewindRules.NameSnapshotTracks(clip.AudioTracks, info.Tracks);
        clip.AudioTracks[0].Name = "Game"; // Short labels, as on the library fixtures' tracks.
        clip.AudioTracks[1].Gain = .8;
        h.Call("OpenRewindNow", new RewindSession(info, clip, FixtureLibrary.Valorant));
        Require(model.IsRewind, "Rewind mode did not open.");
        RenderEditor(h, "228-editor-rewind.png", WideWidth, WideHeight,
            "Rewind mode: header 'Rewind · last 2:00' with Discard and Keep selection, a plain track (snapshots have no filmstrip), the Rewind card " +
            "(length, selection) and its Audio section (Game and Microphone mute and volume for the kept clip's export) in place of Share and Details.", filmstrip: false);

        // Leaving Rewind discards with Undo (R2): the shelf shows "Rewind discarded" · Undo.
        h.Call("ShowShelf");
        Require(h.Shelf.IsSnackbarVisible && h.Shelf.HasSnackbarAction, "Leaving Rewind did not offer Undo.");
        StopTimer(h.Shelf, "_snackbarTimer");
        Render(h, "229-shelf-rewind-discarded-undo.png", WideWidth, WideHeight,
            "Shelf after leaving Rewind: the 'Rewind discarded' snackbar with Undo (the snapshot is deleted when it closes).");
        h.Shelf.DismissSnackbar(commit: true);
    }

    private static void StopTimer(object owner, string field) =>
        (owner.GetType().GetField(field, Private)?.GetValue(owner) as System.Windows.Threading.DispatcherTimer)?.Stop();

    /// <summary>Selects a clip and opens it in the editor the way the shelf does.</summary>
    private static void Open(Harness h, ClipMetadata clip)
    {
        if (h.Content() == "Editor") h.Call("ShowShelf");
        h.Vm.SelectedClip = clip;
        SettleLibraryPresentation(h.Vm, h.Main.Dispatcher);
        Require(ReferenceEquals(h.Vm.SelectedClip, clip), "The fixture clip could not be selected.");
        h.Call("ShowEditor", ShelfOpenTarget.Editor);
        SettleLibraryPresentation(h.Vm, h.Main.Dispatcher);
    }

    private static void RenderEditor(Harness h, string file, int width, int height, string shows, bool filmstrip = true, bool keepScroll = false)
    {
        if (!keepScroll) h.EditorPart<ScrollViewer>("SidePanelScroll").ScrollToTop();
        if (filmstrip) ApplyFilmstrip(h);
        Render(h, file, width, height, shows);
    }

    /// <summary>Re-applied before each image: selection changes reset the filmstrip to the plain track.</summary>
    private static void ApplyFilmstrip(Harness h)
    {
        // Let a queued selection-driven filmstrip load (which clears it while hidden) run first.
        SettleLibraryPresentation(h.Vm, h.Main.Dispatcher);
        var timeline = h.EditorPart<TrimRangeControl>("TrimTimeline");
        int seed = h.Vm.SelectedClip is { } clip ? Math.Max(0, h.Lib.Clips.IndexOf(clip)) * 3 : 0;
        timeline.SetFilmstrip(SyntheticFilmstrip(seed));
    }

    private static void RenderEditorRegion(Harness h, string file, string part, string shows)
    {
        ApplyFilmstrip(h);
        var region = h.EditorPart<FrameworkElement>(part);
        RenderShell(h, file, WideWidth, WideHeight, shows, () =>
        {
            Rect bounds = RelativeBounds(region, h.Root);
            bounds.Inflate(16, 12);
            return bounds;
        }, 2);
    }

    /// <summary>Scrolls the editor's side panel so a section starts at its top.</summary>
    private static void ScrollSidePanelTo(Harness h, string section, int width, int height)
    {
        ApplyFilmstrip(h);
        SettleShell(h, width, height);
        var scroll = h.EditorPart<ScrollViewer>("SidePanelScroll");
        var host = h.EditorPart<FrameworkElement>("SidePanelHost");
        var target = h.EditorPart<FrameworkElement>(section);
        Require(target.Visibility == Visibility.Visible, section + " is not visible in clip mode.");
        double offset = target.TranslatePoint(new Point(0, 0), host).Y;
        scroll.ScrollToVerticalOffset(offset);
        SettleLayout(h.Root, width, height);
    }
}
