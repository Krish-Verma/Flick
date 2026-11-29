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

    /// <summary>Favorite or unfavorite several clips (multi-select). Returns how many changed.</summary>
    public int SetFavorite(IEnumerable<ClipMetadata> clips, bool favorite)
    {
        int changed = 0;
        foreach (var clip in clips.ToList())
        {
            if (clip.IsFavorite == favorite) continue;
            clip.IsFavorite = favorite;
            try
            {
                _storage.AddOrUpdateClip(clip);
                clip.NotifyOrganizationChanged();
                changed++;
            }
            catch (Exception error)
            {
                clip.IsFavorite = !favorite;
                StatusDetails = "Couldn't save favorite: " + error.Message;
            }
        }
        if (changed > 0)
        {
            RefreshOrganizationFacets();
            ApplyFilter();
        }
        return changed;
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
        if (SelectedClip != null && ids.Contains(SelectedClip.Id)) SelectedClip = null;
        var storage = _storage;
        var batch = ids.ToList();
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
        if (failed > 0)
            StatusDetails = failed == 1 ? "One clip couldn't be removed. Its original was kept."
                : $"{failed} clips couldn't be removed. Their originals were kept.";
        else if (removed > 0)
            StatusDetails = result.ImportedRemoved == removed
                ? (removed == 1 ? "Imported clip removed from library. Source file kept." : $"{removed} imported clips removed from library. Source files kept.")
                : (removed == 1 ? "Original moved to the Recycle Bin." : $"{removed} clips moved to the Recycle Bin.");
        return removed;
    }

    /// <summary>Renames one clip without changing the selection (F2 on a shelf card).</summary>
    public bool RenameClip(ClipMetadata clip, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        try
        {
            if (!_storage.RenameClip(clip.Id, title.Trim()))
            {
                StatusDetails = "Clip could not be found for renaming.";
                return false;
            }
            ReloadClips();
            StatusDetails = "Clip renamed.";
            return true;
        }
        catch (Exception error)
        {
            StatusDetails = "Couldn't rename clip: " + error.Message;
            return false;
        }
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
