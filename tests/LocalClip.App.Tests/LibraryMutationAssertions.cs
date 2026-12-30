using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalClip.App.ViewModels;
using LocalClip.Core.Diagnostics;
using LocalClip.Core.Ipc;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;
using LocalClip.Testing;
using Xunit;

namespace LocalClip.App.Tests;

/// <summary>Owned metadata and held media operations exercise persistence and
/// late completions. No real media tools, device, capture, or profile writes.</summary>
internal static class LibraryMutationAssertions
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    public static void Run(Action<string>? reportStage = null)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Application.Current.Dispatcher));
        try
        {
            RunStage("Source persistence failure keeps live source", SourcePersistenceFailureKeepsLiveSource);
            foreach (bool unlink in new[] { false, true })
                RunStage("Held export after " + (unlink ? "unlink" : "remove"), () => ExportCompletionCannotRestoreRemovedClip(unlink));
            foreach (bool unlink in new[] { false, true })
                RunStage("Pending audio after " + (unlink ? "unlink" : "remove"), () => PendingAudioCannotRestoreRemovedClip(unlink));
            foreach (bool quit in new[] { false, true })
                RunStage("Held rescan before " + (quit ? "quit" : "capture"), () => RescanCleanupFinishesBeforeCaptureOrQuit(quit));
            RunStage("Rescan timeout refuses capture until explicit retry", RescanCleanupTimeoutRefusesCaptureUntilExplicitRetry);
            RunStage("Settled uncertain scan permits quit", SettledUnconfirmedScanBlocksRecordingButAllowsQuit);
            RunStage("Audio edit persistence failure aborts export", AudioEditPersistenceFailureAbortsExport);
            RunStage("Clip switch during failed audio export still aborts", ClipSwitchDuringFailedAudioExportStillAborts);
            RunStage("Audio edit persistence failure preserves preview work", AudioEditPersistenceFailurePreservesPreviewWork);
            reportStage?.Invoke("All twelve library mutation scenarios completed");
            void RunStage(string name, Action scenario)
            {
                reportStage?.Invoke(name + " · starting");
                scenario();
                reportStage?.Invoke(name + " · completed");
            }
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void SourcePersistenceFailureKeepsLiveSource()
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        var old = new TargetItem { Type = "Monitor", MonitorIndex = 7, MonitorDevice = "fixture-monitor-id", DisplayName = "Old display" };
        var next = new TargetItem { Type = "Monitor", MonitorIndex = 8, MonitorDevice = "different-display", DisplayName = "New display" };
        vm.Targets.Clear(); vm.Targets.Add(old); vm.Targets.Add(next); Set(vm, "_selectedTarget", old);
        fixture.Client.StateChanged += RequireMethod(typeof(MainViewModel), "OnHostStateChanged").CreateDelegate<Action<string>>(vm);
        fixture.Client.CaptureConfigured += RequireMethod(typeof(MainViewModel), "OnCaptureConfigured").CreateDelegate<Action<CaptureEncodingProfile>>(vm);
        Set(vm, "_captureHost", fixture.Client);
        string saved = Path.Combine(fixture.Root, "settings.json");
        vm.Settings.SaveToFile(saved); byte[] before = File.ReadAllBytes(saved);
        // Source changes commit through the settings service's reviewed-save path.
        Set(Get(vm, "_settingsService"), "_reviewedSave", (Action<AppSettings>)(_ => throw new IOException("Owned fixture disk failure")));
        vm.ConfirmTargetReset = () => true;
        Pump(vm.StartCaptureAsync()); fixture.StopTimers();
        Assert.True(vm.IsCaptureActive);
        int commands = fixture.Pipe.Requests().Length;
        vm.SelectedTarget = next; // Actual bound setter must contain this write failure.
        Assert.Same(old, vm.SelectedTarget);
        Assert.Equal("fixture-monitor-id", vm.Settings.MonitorDevice);
        Assert.Equal(7, vm.Settings.MonitorIndex);
        Assert.True(vm.IsCaptureActive);
        Assert.Equal("Buffering", vm.CaptureStatus);
        Assert.Equal("Old display", vm.RecordingHealth.Source?.Name);
        Assert.Contains("Source change was not saved", vm.StatusDetails);
        Assert.Equal(commands, fixture.Pipe.Requests().Length);
        Assert.Equal(before, File.ReadAllBytes(saved));
        Pump(vm.StopCaptureAsync());
    }

    private static void ExportCompletionCannotRestoreRemovedClip(bool unlink)
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        string source = Path.Combine(fixture.Root, "source.mkv");
        byte[] original = [1, 2, 3, 4]; File.WriteAllBytes(source, original);
        var folder = fixture.Storage.ConnectFolder(fixture.Root);
        string thumbnail = Path.Combine(fixture.Root, "existing.jpg"); File.WriteAllBytes(thumbnail, [1]);
        var clip = new ClipMetadata { OriginalFilePath = source, DurationSeconds = 10, TrimEndSeconds = 10,
            Width = 1920, Height = 1080, ThumbnailPath = thumbnail, SourceKind = "Imported", ConnectedFolderId = folder.Id,
            AudioTracks = [new AudioTrackInfo { TrackIndex = 0, Codec = "aac" }] };
        fixture.Storage.AddOrUpdateClip(clip);
        vm.ReloadClips(); vm.SelectedClip = clip; LibraryObservationAssertions.Settle(vm);
        var held = new HeldExporter(); Set(vm, "_exporter", held);
        Assert.True(vm.CanStartExport);
        Task export = vm.ExportForDiscordAsync();
        Until(() => held.Started.Task.IsCompleted);
        try
        {
            if (unlink) Assert.True(vm.RemoveConnectedFolder(folder.Id));
            else { Assert.True(fixture.Storage.DeleteClip(clip.Id)); vm.ReloadClips(); }
            held.Release.TrySetResult(); Pump(export);
            Assert.Empty(fixture.Storage.GetAllClips());
            Assert.Empty(new ClipStorage(vm.Settings, metadataDirectory: fixture.Metadata).GetAllClips());
            Assert.Equal(original, File.ReadAllBytes(source));
            Assert.False(vm.IsExportReady);
            Assert.False(clip.IsExportReady);
            Assert.DoesNotContain(vm.RecentExports, item => item.ClipId == clip.Id);
        }
        finally { held.Release.TrySetResult(); Pump(export); }
    }

    private static void PendingAudioCannotRestoreRemovedClip(bool unlink)
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        string source = Path.Combine(fixture.Root, "source.mkv"), thumbnail = Path.Combine(fixture.Root, "existing.jpg");
        byte[] original = [7, 8, 9]; File.WriteAllBytes(source, original); File.WriteAllBytes(thumbnail, [1]);
        var folder = fixture.Storage.ConnectFolder(fixture.Root);
        var track = new AudioTrackInfo { TrackIndex = 0, Codec = "aac" };
        var clip = new ClipMetadata { OriginalFilePath = source, DurationSeconds = 10, TrimEndSeconds = 10,
            ThumbnailPath = thumbnail, SourceKind = "Imported", ConnectedFolderId = folder.Id, AudioTracks = [track] };
        fixture.Storage.AddOrUpdateClip(clip);
        vm.ReloadClips(); vm.SelectedClip = clip; LibraryObservationAssertions.Settle(vm);
        Assert.True(clip.IsAvailableForUi);
        track.Gain = .5; // Actual subscribed track event schedules the production debounce.
        var timer = (DispatcherTimer)Get(vm, "_audioEditCommitTimer");
        Assert.True(timer.IsEnabled); timer.Stop();
        Assert.Same(clip, Get(vm, "_pendingAudioClip"));
        if (unlink) Assert.True(vm.RemoveConnectedFolder(folder.Id));
        else
        {
            Assert.True(fixture.Storage.DeleteClip(clip.Id));
            vm.SelectedClip = null; // This production setter flushes the old pending audio before changing selection.
            vm.ReloadClips();
        }
        vm.FlushPendingAudioEdits(); // A later timer/dispose flush is harmless too.
        Assert.Null(vm.SelectedClip);
        Assert.Empty(vm.FilteredClips);
        Assert.Empty(fixture.Storage.GetAllClips());
        Assert.Empty(new ClipStorage(vm.Settings, metadataDirectory: fixture.Metadata).GetAllClips());
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.False(timer.IsEnabled);
        Assert.Null(typeof(MainViewModel).GetField("_pendingAudioClip", Hidden)!.GetValue(vm));
    }

    private static void RescanCleanupFinishesBeforeCaptureOrQuit(bool quit)
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        var held = new HeldProbe();
        Set(vm, "_storage", new ClipStorage(vm.Settings, held, fixture.Metadata));
        File.WriteAllBytes(Path.Combine(vm.Settings.OriginalsFolder, "pending.mkv"), [1, 2]);
        var target = new TargetItem { Type = "Monitor", MonitorIndex = 7, MonitorDevice = "fixture-monitor-id", DisplayName = "Owned monitor" };
        vm.Targets.Clear(); vm.Targets.Add(target); Set(vm, "_selectedTarget", target);
        fixture.Client.StateChanged += RequireMethod(typeof(MainViewModel), "OnHostStateChanged").CreateDelegate<Action<string>>(vm);
        fixture.Client.CaptureConfigured += RequireMethod(typeof(MainViewModel), "OnCaptureConfigured").CreateDelegate<Action<CaptureEncodingProfile>>(vm);
        Set(vm, "_captureHost", fixture.Client);
        Task scan = vm.RescanLibraryAsync();
        Until(() => held.Started.Task.IsCompleted);
        Task transition = quit ? vm.PrepareToQuitAsync() : vm.StartCaptureAsync();
        try
        {
            Until(() => held.Cancelled.Task.IsCompleted);
            Assert.False(transition.IsCompleted);
            Assert.Empty(fixture.Pipe.Requests()); // Not even capability negotiation precedes confirmed cleanup.
            held.Release.TrySetResult(); Pump(scan); Pump(transition); fixture.StopTimers();
            Assert.True(held.Exited);
            Assert.False(vm.IsBackgroundWorkActive);
            if (quit) Assert.True(((Task<bool>)transition).GetAwaiter().GetResult());
            else
            {
                Assert.Equal("Buffering", vm.CaptureStatus);
                Assert.False(vm.IsArmed);
                Assert.Equal(new[] { "get_capabilities", "start_capture" }, fixture.Pipe.Requests().Select(item => item.GetProperty("cmd").GetString()).ToArray());
                Pump(vm.StopCaptureAsync());
            }
        }
        finally { held.Release.TrySetResult(); Pump(scan); Pump(transition); }
    }

    private static void RescanCleanupTimeoutRefusesCaptureUntilExplicitRetry()
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        var held = new HeldProbe();
        Set(vm, "_storage", new ClipStorage(vm.Settings, held, fixture.Metadata));
        File.WriteAllBytes(Path.Combine(vm.Settings.OriginalsFolder, "pending.mkv"), [1]);
        var target = new TargetItem { Type = "Monitor", MonitorDevice = "fixture-monitor-id", MonitorIndex = 7, DisplayName = "Owned monitor" };
        vm.Targets.Clear(); vm.Targets.Add(target); Set(vm, "_selectedTarget", target);
        fixture.Client.StateChanged += RequireMethod(typeof(MainViewModel), "OnHostStateChanged").CreateDelegate<Action<string>>(vm);
        fixture.Client.CaptureConfigured += RequireMethod(typeof(MainViewModel), "OnCaptureConfigured").CreateDelegate<Action<CaptureEncodingProfile>>(vm);
        Set(vm, "_captureHost", fixture.Client);
        Task scan = vm.RescanLibraryAsync(); Until(() => held.Started.Task.IsCompleted);
        try
        {
            Pump(vm.StartCaptureAsync()); // Actual 3-second cleanup deadline must refuse capture.
            fixture.StopTimers();
            Assert.Equal("Faulted", vm.CaptureStatus);
            Assert.Contains("Library rescan work is still stopping", vm.RecordingHealth.LastRecordingIssue?.Message);
            Assert.Empty(fixture.Pipe.Requests());
            Assert.False(scan.IsCompleted);
            held.Release.TrySetResult(); Pump(scan);
            Assert.True(held.Exited);
            Assert.Empty(fixture.Pipe.Requests()); // Cleanup does not automatically retry capture.
            Pump(vm.StartCaptureAsync()); fixture.StopTimers();
            Assert.Equal("Buffering", vm.CaptureStatus);
            Pump(vm.StopCaptureAsync());
        }
        finally { held.Release.TrySetResult(); Pump(scan); }
    }

    private static void SettledUnconfirmedScanBlocksRecordingButAllowsQuit()
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        Set(vm, "_storage", new ClipStorage(vm.Settings, new UnconfirmedProbe(), fixture.Metadata));
        Set(vm, "_captureHost", fixture.Client);
        File.WriteAllBytes(Path.Combine(vm.Settings.OriginalsFolder, "pending.mkv"), [1]);
        var target = new TargetItem { Type = "Monitor", MonitorDevice = "fixture-monitor-id", DisplayName = "Owned monitor" };
        vm.Targets.Clear(); vm.Targets.Add(target); Set(vm, "_selectedTarget", target);
        Pump(vm.RescanLibraryAsync());
        Assert.True(vm.IsBackgroundWorkActive);
        Assert.False(vm.CanRunRecordingDiagnostic);
        Pump(vm.StartCaptureAsync());
        Assert.Equal("Faulted", vm.CaptureStatus);
        Assert.Empty(fixture.Pipe.Requests());
        Task<bool> quit = vm.PrepareToQuitAsync(); Pump(quit);
        Assert.True(quit.GetAwaiter().GetResult());
        Assert.Empty(fixture.Pipe.Requests());
    }

    private static void AudioEditPersistenceFailureAbortsExport()
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        string source = Path.Combine(fixture.Root, "source.mkv"), thumbnail = Path.Combine(fixture.Root, "existing.jpg");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        File.WriteAllBytes(thumbnail, [1]);
        var folder = fixture.Storage.ConnectFolder(fixture.Root);
        var track = new AudioTrackInfo { TrackIndex = 0, Codec = "aac" };
        var clip = new ClipMetadata
        {
            OriginalFilePath = source,
            DurationSeconds = 10,
            TrimEndSeconds = 10,
            Width = 1920,
            Height = 1080,
            ThumbnailPath = thumbnail,
            SourceKind = "Imported",
            ConnectedFolderId = folder.Id,
            AudioTracks = [track]
        };
        fixture.Storage.AddOrUpdateClip(clip);
        vm.ReloadClips();
        vm.SelectedClip = clip;
        LibraryObservationAssertions.Settle(vm);
        var held = new HeldExporter();
        Set(vm, "_exporter", held);
        var timer = (DispatcherTimer)Get(vm, "_audioEditCommitTimer");
        using var editor = new EditorViewModel(vm, Application.Current.Dispatcher);
        Assert.True(clip.IsAvailableForUi);
        Assert.True(vm.CanStartExport);

        // 1. Mute + failing index persistence + immediate Export & copy aborts before exporting or copying.
        Set(fixture.Storage, "_indexReadFailed", true);
        track.IsMuted = true;
        Assert.True(timer.IsEnabled);
        Assert.Same(clip, Get(vm, "_pendingAudioClip"));
        Pump(editor.CopyForDiscordAsync());
        Assert.False(held.Started.Task.IsCompleted);
        Assert.False(vm.IsExporting);
        Assert.False(vm.IsExportReady);
        Assert.False(vm.ShareCanCopy);
        Assert.False(clip.IsExportReady);
        Assert.True(string.IsNullOrEmpty(vm.ReadyExportFilePath));
        Assert.DoesNotContain("File copied", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.Contains("Couldn't save audio mix before exporting", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.Contains("damaged clips_index.json", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.False(track.IsMuted); // Rolled back to last persisted mix.
        Assert.Empty(Directory.GetFiles(vm.Settings.ExportsFolder));

        // 2. Retrying export with no new edit still aborts while the persistence failure stands.
        Assert.Null(Get(vm, "_pendingAudioClip"));
        Pump(vm.ExportForDiscordAsync());
        Assert.False(held.Started.Task.IsCompleted);
        Assert.False(vm.IsExportReady);
        Assert.False(vm.ShareCanCopy);
        Assert.Contains("Couldn't save audio mix before exporting", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(vm.Settings.ExportsFolder));

        // 3. A debounced _audioEditWriteTask started before export (clip is null branch) that fails also aborts export.
        // First confirm switching selection alone does not clear the clip's recorded failure,
        // then clear it via a real successful audio save before triggering the fresh failure.
        var failures = (IDictionary)Get(vm, "_audioEditFailuresByClipId");
        Assert.True(failures.Contains(clip.Id));
        vm.SelectedClip = null;
        vm.SelectedClip = clip;
        LibraryObservationAssertions.Settle(vm);
        Assert.True(failures.Contains(clip.Id));
        Set(fixture.Storage, "_indexReadFailed", false);
        track.Gain = 0.8;
        timer.Stop();
        vm.FlushPendingAudioEdits();
        Until(() => !failures.Contains(clip.Id));
        Set(fixture.Storage, "_indexReadFailed", true);
        track.IsMuted = true;
        timer.Stop();
        vm.FlushPendingAudioEdits();
        Assert.Null(Get(vm, "_pendingAudioClip"));
        Pump(vm.ExportForDiscordAsync());
        Assert.False(held.Started.Task.IsCompleted);
        Assert.False(vm.IsExporting);
        Assert.False(vm.IsExportReady);
        Assert.False(vm.ShareCanCopy);
        Assert.Contains("Couldn't save audio mix before exporting", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.Contains("damaged clips_index.json", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(vm.Settings.ExportsFolder));
    }

    private static void ClipSwitchDuringFailedAudioExportStillAborts()
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        string sourceA = Path.Combine(fixture.Root, "clipA.mkv");
        string sourceB = Path.Combine(fixture.Root, "clipB.mkv");
        string thumbnail = Path.Combine(fixture.Root, "existing.jpg");
        File.WriteAllBytes(sourceA, [1, 2, 3, 4]);
        File.WriteAllBytes(sourceB, [5, 6, 7, 8]);
        File.WriteAllBytes(thumbnail, [1]);
        var folder = fixture.Storage.ConnectFolder(fixture.Root);
        var trackA = new AudioTrackInfo { TrackIndex = 0, Codec = "aac" };
        var trackB = new AudioTrackInfo { TrackIndex = 0, Codec = "aac" };
        var clipA = new ClipMetadata
        {
            Id = "clip-a",
            OriginalFilePath = sourceA,
            DurationSeconds = 10,
            TrimEndSeconds = 10,
            Width = 1920,
            Height = 1080,
            ThumbnailPath = thumbnail,
            SourceKind = "Imported",
            ConnectedFolderId = folder.Id,
            AudioTracks = [trackA]
        };
        var clipB = new ClipMetadata
        {
            Id = "clip-b",
            OriginalFilePath = sourceB,
            DurationSeconds = 10,
            TrimEndSeconds = 10,
            Width = 1920,
            Height = 1080,
            ThumbnailPath = thumbnail,
            SourceKind = "Imported",
            ConnectedFolderId = folder.Id,
            AudioTracks = [trackB]
        };
        fixture.Storage.AddOrUpdateClip(clipA);
        fixture.Storage.AddOrUpdateClip(clipB);
        vm.ReloadClips();
        vm.SelectedClip = clipA;
        LibraryObservationAssertions.Settle(vm);
        var held = new HeldExporter();
        Set(vm, "_exporter", held);
        var timer = (DispatcherTimer)Get(vm, "_audioEditCommitTimer");
        using var editor = new EditorViewModel(vm, Application.Current.Dispatcher);
        Assert.True(clipA.IsAvailableForUi);
        Assert.True(clipB.IsAvailableForUi);

        // 1. In-flight debounced write (clip is null branch) fails after switching selection to clipB.
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(vm, "_audioEditWriteTask", gate.Task);
        Set(fixture.Storage, "_indexReadFailed", true);
        trackA.IsMuted = true;
        timer.Stop();
        vm.FlushPendingAudioEdits();
        Assert.Null(Get(vm, "_pendingAudioClip"));
        Task exportA = editor.CopyForDiscordAsync();
        Assert.True(vm.IsExporting);
        Assert.False(exportA.IsCompleted);
        vm.SelectedClip = clipB;
        Assert.Same(clipB, vm.SelectedClip);
        string clipBEditorState = vm.EditorSaveState;
        gate.SetResult(true);
        Pump(exportA);
        Assert.False(held.Started.Task.IsCompleted);
        Assert.False(vm.IsExporting);
        Assert.False(vm.IsExportReady);
        Assert.False(vm.ShareCanCopy);
        Assert.False(clipA.IsExportReady);
        Assert.True(string.IsNullOrEmpty(vm.ReadyExportFilePath));
        Assert.False(trackA.IsMuted);
        Assert.Contains("Couldn't save audio mix before exporting", vm.StatusDetails, StringComparison.Ordinal);
        Assert.Contains("damaged clips_index.json", vm.StatusDetails, StringComparison.Ordinal);
        Assert.DoesNotContain("File copied", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.Equal(clipBEditorState, vm.EditorSaveState);
        Assert.Empty(Directory.GetFiles(vm.Settings.ExportsFolder));
        var failures = (IDictionary)Get(vm, "_audioEditFailuresByClipId");
        Assert.True(failures.Contains(clipA.Id));
        Assert.False(failures.Contains(clipB.Id));

        // 2. Switching back to clipA still blocks export for clipA even with no new edit.
        vm.SelectedClip = clipA;
        LibraryObservationAssertions.Settle(vm);
        Pump(vm.ExportForDiscordAsync());
        Assert.False(held.Started.Task.IsCompleted);
        Assert.False(vm.IsExportReady);
        Assert.Contains("Couldn't save audio mix before exporting", vm.ExportStatusMessage, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(vm.Settings.ExportsFolder));

        // 3. Direct pending write (clip non-null branch) failing after switching to clipB also aborts export.
        var gate2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Set(vm, "_audioEditWriteTask", gate2.Task);
        trackA.IsMuted = true;
        timer.Stop();
        Assert.Same(clipA, Get(vm, "_pendingAudioClip"));
        Task exportA2 = editor.CopyForDiscordAsync();
        Assert.True(vm.IsExporting);
        Assert.False(exportA2.IsCompleted);
        vm.SelectedClip = clipB;
        Assert.Same(clipB, vm.SelectedClip);
        clipBEditorState = vm.EditorSaveState;
        gate2.SetResult(true);
        Pump(exportA2);
        Assert.False(held.Started.Task.IsCompleted);
        Assert.False(vm.IsExporting);
        Assert.False(clipA.IsExportReady);
        Assert.False(trackA.IsMuted);
        Assert.Contains("Couldn't save audio mix before exporting", vm.StatusDetails, StringComparison.Ordinal);
        Assert.Contains("damaged clips_index.json", vm.StatusDetails, StringComparison.Ordinal);
        Assert.Equal(clipBEditorState, vm.EditorSaveState);
        Assert.Empty(Directory.GetFiles(vm.Settings.ExportsFolder));
        Assert.True(failures.Contains(clipA.Id));
        Assert.False(failures.Contains(clipB.Id));

        // 4. clipB itself is not poisoned by clipA's persisted failure.
        Set(fixture.Storage, "_indexReadFailed", false);
        Task exportB = vm.ExportForDiscordAsync();
        try
        {
            Until(() => held.Started.Task.IsCompleted);
            Assert.True(held.Started.Task.IsCompleted);
            Assert.True(failures.Contains(clipA.Id));
        }
        finally { held.Release.TrySetResult(); Pump(exportB); }
    }

    private static void AudioEditPersistenceFailurePreservesPreviewWork()
    {
        using var fixture = new Fixture();
        var vm = fixture.Vm;
        string source = Path.Combine(fixture.Root, "source.mkv"), thumbnail = Path.Combine(fixture.Root, "existing.jpg");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        File.WriteAllBytes(thumbnail, [1]);
        var folder = fixture.Storage.ConnectFolder(fixture.Root);
        var track = new AudioTrackInfo { TrackIndex = 0, Codec = "aac" };
        var clip = new ClipMetadata
        {
            OriginalFilePath = source,
            DurationSeconds = 10,
            TrimEndSeconds = 10,
            Width = 1920,
            Height = 1080,
            ThumbnailPath = thumbnail,
            SourceKind = "Imported",
            ConnectedFolderId = folder.Id,
            AudioTracks = [track]
        };
        fixture.Storage.AddOrUpdateClip(clip);
        vm.ReloadClips();
        vm.SelectedClip = clip;
        LibraryObservationAssertions.Settle(vm);
        var held = new HeldExporter();
        Set(vm, "_exporter", held);
        var frameImage = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 0, 255 }, 4);
        frameImage.Freeze();
        vm.FilmstripFrames.Add(new TimelineFrame(clip.Id, frameImage, 0.5, "0:00.5"));
        var timer = (DispatcherTimer)Get(vm, "_audioEditCommitTimer");
        object? originalImportCts = Get(vm, "_importCancellation");
        object? originalThumbnailCts = Get(vm, "_thumbnailCancellation");
        using var importCts = new CancellationTokenSource();
        using var thumbnailCts = new CancellationTokenSource();
        Set(vm, "_importCancellation", importCts);
        Set(vm, "_thumbnailCancellation", thumbnailCts);
        try
        {
            Set(fixture.Storage, "_indexReadFailed", true);
            track.IsMuted = true;
            Assert.True(timer.IsEnabled);
            Pump(vm.ExportForDiscordAsync());
            Assert.False(held.Started.Task.IsCompleted);
            Assert.Single(vm.FilmstripFrames);
            Assert.Equal(clip.Id, vm.FilmstripFrames[0].ClipId);
            Assert.Same(frameImage, vm.FilmstripFrames[0].Image);
            Assert.False(importCts.IsCancellationRequested);
            Assert.False(thumbnailCts.IsCancellationRequested);
            Assert.Contains("Couldn't save audio mix before exporting", vm.ExportStatusMessage, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(vm.Settings.ExportsFolder));
        }
        finally
        {
            Set(vm, "_importCancellation", originalImportCts);
            Set(vm, "_thumbnailCancellation", originalThumbnailCts);
        }
    }

    private sealed class UnconfirmedProbe : MediaProber
    {
        public override Task<ProbeResult> ProbeFileAsync(string file, CancellationToken ct = default) =>
            Task.FromException<ProbeResult>(new LocalClip.Core.Audio.MediaWorkerCleanupException());
    }

    private sealed class HeldExporter : ClipExporter
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The held step is the re-encode; the stream-copy fast path would bypass it.
        public HeldExporter() => AllowStreamCopy = false;
        protected override async Task<FfmpegRunResult> RunFfmpegEncodeAsync(EncodeJob job, CancellationToken ct)
        {
            Started.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
            await File.WriteAllBytesAsync(job.OutputPath, new byte[1024], ct); return new FfmpegRunResult(true, "");
        }
        protected override Task<ProbeResult> ProbeExportAsync(string path, CancellationToken ct) => Task.FromResult(new ProbeResult
        { IsValid = true, VideoCodec = "h264", DurationSeconds = 10, Width = 1920, Height = 1080,
            AudioTracks = [new AudioTrackInfo { Codec = "aac" }] });
        protected override Task<bool> VerifyFullDecodeAsync(string path, CancellationToken ct, double mediaSeconds = 0) => Task.FromResult(true);
    }

    private sealed class HeldProbe : MediaProber
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Exited { get; private set; }
        public override async Task<ProbeResult> ProbeFileAsync(string file, CancellationToken ct = default)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException)
            {
                Cancelled.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(8));
                Exited = true; throw;
            }
            throw new InvalidOperationException("Owned probe must be cancelled.");
        }
    }

    private sealed class Fixture : IDisposable
    {
        public CaptureHostPipeFixture Pipe { get; } = new();
        public string Root => Pipe.Root;
        public string Metadata => Path.Combine(Root, "Metadata");
        public MainViewModel Vm { get; }
        public ClipStorage Storage => (ClipStorage)Get(Vm, "_storage");
        public CaptureHostClient Client { get; }
        private readonly CaptureHostClient _original;
        public Fixture()
        {
            var seed = new AppSettings { OriginalsFolder = Path.Combine(Root, "Originals"), ExportsFolder = Path.Combine(Root, "Exports"),
                TempFolder = Path.Combine(Root, "Temp"), MonitorIndex = 7, MonitorDevice = "fixture-monitor-id", DiscordTargetSizeMb = 2,
                ShowClipSavedOverlay = false, PlayClipSavedSound = false, FailureSoundEnabled = false };
            foreach (string path in new[] { seed.OriginalsFolder, seed.ExportsFolder, seed.TempFolder }) Directory.CreateDirectory(path);
            var constructor = typeof(MainViewModel).GetConstructor(Hidden, null, [typeof(AppSettings), typeof(string)], null)
                ?? throw new InvalidOperationException("Owned MainViewModel(AppSettings, metadataDirectory) constructor is missing.");
            Vm = (MainViewModel)constructor.Invoke([seed, Metadata]);
            StopTimers(); LibraryObservationAssertions.Settle(Vm);
            _original = Vm.CaptureHost; Client = Pipe.CreateClient();
        }
        public void StopTimers() { foreach (var field in typeof(MainViewModel).GetFields(Hidden)) if (field.GetValue(Vm) is DispatcherTimer timer) timer.Stop(); }
        public void Dispose() { StopTimers(); Vm.Dispose(); Client.Dispose(); _original.Dispose(); Pipe.Dispose(); }
    }
    private static object Get(object value, string name) => value.GetType().GetField(name, Hidden)!.GetValue(value)!;
    private static void Set(object value, string name, object? data) => value.GetType().GetField(name, Hidden)!.SetValue(value, data);
    private static MethodInfo RequireMethod(Type type, string name) =>
        type.GetMethod(name, Hidden | BindingFlags.Public)
        ?? throw new InvalidOperationException($"Required fixture production handler {type.Name}.{name} is missing.");
    private static void Pump(Task task) => LibraryObservationAssertions.Pump(task.WaitAsync(TimeSpan.FromSeconds(12)));
    private static void Until(Func<bool> complete) => LibraryObservationAssertions.PumpUntil(complete, Application.Current.Dispatcher);
}
