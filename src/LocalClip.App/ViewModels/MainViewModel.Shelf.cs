using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LocalClip.App.Services;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace LocalClip.App.ViewModels;

/// <summary>
/// Shelf support (Task 10): batch favorite and delete for multi-select, first-run
/// confirmation, the storage accessors the sprite worker needs, and the window
/// presence switch that slows the status poll while Flick is hidden (spec 6.1).
/// </summary>
public partial class MainViewModel
{
    private static readonly TimeSpan VisiblePollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HiddenPollInterval = TimeSpan.FromSeconds(5);
    private bool _windowPresent = true;

    /// <summary>The library the shelf reads sprites and paths from (tests may replace it).</summary>
    internal ClipStorage Library => _storage;
    internal Core.Media.MediaProber Prober => _prober;
    /// <summary>Every clip in the library, unfiltered (chip counts).</summary>
    public IReadOnlyList<ClipMetadata> AllClips => _allClips;
    /// <summary>True while replay runs (starting, buffering, armed or stopping).</summary>
    public bool IsReplayActive => CaptureActive;
    public bool IsWindowPresent => _windowPresent;

    /// <summary>
    /// Spec 6.1: hidden or minimized, the status poll drops to every 5 s (it keeps its
    /// in-flight guard) and resource sampling pauses; visible again, both return.
    /// </summary>
    public void SetWindowPresence(bool visible)
    {
        if (_windowPresent == visible) return;
        _windowPresent = visible;
        _pollTimer.Interval = visible ? VisiblePollInterval : HiddenPollInterval;
        if (visible)
        {
            if (!_isPreparingToQuit) ResumeResourceSampling();
        }
        else PauseResourceSampling();
    }

    /// <summary>
    /// Favorite or unfavorite several clips (multi-select). The cards change at once; the index is
    /// written once for the whole batch (<see cref="ClipStorage.UpdateClips"/>) off the UI thread,
    /// and a failed write puts the stars back. Returns how many changed.
    /// </summary>
    public async Task<int> SetFavoriteAsync(IEnumerable<ClipMetadata> clips, bool favorite)
    {
        var changed = clips.Where(clip => clip.IsFavorite != favorite).ToList();
        if (changed.Count == 0) return 0;
        void Present(bool value)
        {
            foreach (var clip in changed)
            {
                clip.IsFavorite = value;
                clip.NotifyOrganizationChanged();
            }
            RefreshOrganizationFacets();
            ApplyFilter();
        }
        Present(favorite);
        var storage = _storage;
        string? failure = null;
        try { await Task.Run(() => storage.UpdateClips(changed)); }
        catch (Exception error) { failure = error.Message; }
        await UiThread.On(_pollTimer.Dispatcher); // The clips and filters are bound.
        if (failure == null) return changed.Count;
        Present(!favorite);
        StatusDetails = "Couldn't save favorite: " + failure;
        return 0;
    }

    /// <summary>
    /// Deletes clips the shelf already hid behind its Undo snackbar: Flick originals go to
    /// the Recycle Bin, imported clips leave the library (their files stay). The work runs
    /// on a worker as one Recycle Bin operation and one index write
    /// (<see cref="ClipStorage.DeleteClips"/>); the library reloads on the UI thread after.
    /// The shell releases the player first and awaits this before quitting. Returns how many were removed.
    /// </summary>
    public async Task<int> DeleteClipsAsync(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return 0;
        var batch = ids.ToList();
        var idSet = new HashSet<string>(batch, StringComparer.Ordinal);
        int skippedExporting = 0;
        bool overlapsForeground = ExportingClipId is { Length: > 0 } currentExportId && idSet.Contains(currentExportId);
        bool overlapsShare = _shareService.ActiveExportClipIds.Any(idSet.Contains);
        if (overlapsForeground || overlapsShare)
        {
            if (overlapsForeground) CancelExport();
            if (overlapsShare) _shareService.CancelBackgroundWork();
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (((ExportingClipId is { Length: > 0 } activeExportId && idSet.Contains(activeExportId)) ||
                    _shareService.ActiveExportClipIds.Any(idSet.Contains)) &&
                   deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(50);
            }
            var stillExporting = new HashSet<string>(StringComparer.Ordinal);
            if (ExportingClipId is { Length: > 0 } remainingExportId && idSet.Contains(remainingExportId))
                stillExporting.Add(remainingExportId);
            foreach (string activeId in _shareService.ActiveExportClipIds)
                if (idSet.Contains(activeId)) stillExporting.Add(activeId);
            if (stillExporting.Count > 0)
            {
                skippedExporting = batch.RemoveAll(stillExporting.Contains);
                if (batch.Count == 0)
                {
                    await UiThread.On(_pollTimer.Dispatcher);
                    ReloadClips();
                    StatusDetails = skippedExporting == 1
                        ? "Couldn't delete clip while its export is still finishing. Wait for cancellation and try again."
                        : $"Couldn't delete {skippedExporting} clips while their exports are still finishing. Wait for cancellation and try again.";
                    return 0;
                }
            }
        }
        if (SelectedClip != null && batch.Contains(SelectedClip.Id)) SelectedClip = null;
        var storage = _storage;
        ClipDeleteBatch? result = null;
        try { result = await Task.Run(() => storage.DeleteClips(batch, moveToRecycleBin: true)); }
        catch (Exception error)
        {
            StatusDetails = "Couldn't change the library: " + error.Message + " Your clips were kept.";
        }
        await UiThread.On(_pollTimer.Dispatcher); // ReloadClips changes bound collections.
        ReloadClips();
        if (result == null) return 0;
        int removed = result.Removed.Count, failed = result.Failed.Count;
        string skippedNote = skippedExporting == 0 ? ""
            : skippedExporting == 1 ? " 1 clip was kept because its export is still finishing."
            : $" {skippedExporting} clips were kept because their exports are still finishing.";
        if (failed > 0)
            StatusDetails = (failed == 1 ? "One clip couldn't be removed. Its original was kept."
                : $"{failed} clips couldn't be removed. Their originals were kept.") + skippedNote;
        else if (removed > 0)
            StatusDetails = (result.ImportedRemoved == removed
                ? (removed == 1 ? "Imported clip removed from library. Source file kept." : $"{removed} imported clips removed from library. Source files kept.")
                : (removed == 1 ? "Original moved to the Recycle Bin." : $"{removed} clips moved to the Recycle Bin.")) + skippedNote;
        else if (skippedExporting > 0)
            StatusDetails = skippedNote.TrimStart();
        return removed;
    }

    /// <summary>Renames one clip without changing the selection (F2 on a shelf card). The index write runs off the UI thread.</summary>
    public async Task<bool> RenameClipAsync(ClipMetadata clip, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var storage = _storage;
        string id = clip.Id, trimmed = title.Trim();
        bool renamed;
        try { renamed = await Task.Run(() => storage.RenameClip(id, trimmed)); }
        catch (Exception error)
        {
            await UiThread.On(_pollTimer.Dispatcher);
            StatusDetails = "Couldn't rename clip: " + error.Message;
            return false;
        }
        await UiThread.On(_pollTimer.Dispatcher); // ReloadClips changes bound collections.
        if (!renamed)
        {
            StatusDetails = "Clip could not be found for renaming.";
            return false;
        }
        ReloadClips();
        StatusDetails = "Clip renamed.";
        return true;
    }

    /// <summary>
    /// First-run "Start replay" (spec 12): confirming the toggle turns on automatic replay
    /// for detected games (the zero-setup offer is then settled), and setup is marked done.
    /// </summary>
    public bool CompleteFirstRun(bool autoStartForGames)
    {
        bool ok = _settingsService.TryUpdate(settings =>
        {
            if (autoStartForGames)
            {
                settings.AutoStartReplayForGames = true;
                settings.ZeroSetupOfferPending = false;
            }
            settings.HasCompletedFirstRun = true;
        }, out string error);
        if (!ok)
        {
            StatusDetails = error;
            return false;
        }
        if (autoStartForGames) _banners.Remove(ZeroSetupBannerKey);
        OnPropertyChanged(nameof(Settings));
        return true;
    }

    /// <summary>Applies a quality preset from the status pill menu (takes effect when replay next starts).</summary>
    public bool ApplyQualityPreset(string preset)
    {
        if (preset is not (RecordingProfiles.Light or RecordingProfiles.Balanced or RecordingProfiles.Smooth)) return false;
        if (!_settingsService.TryUpdate(settings => RecordingProfiles.TryApply(preset, settings), out string error))
        {
            StatusDetails = error;
            return false;
        }
        StatusDetails = CaptureActive ? $"Quality set to {preset}. It applies the next time replay starts." : $"Quality set to {preset}.";
        return true;
    }
}
