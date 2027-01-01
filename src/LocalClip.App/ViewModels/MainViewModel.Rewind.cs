using System.Diagnostics;
using System.IO;
using LocalClip.App.Services;
using LocalClip.Core.Ipc;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.ViewModels;

/// <summary>
/// Rewind (spec 5.3, feature 8): a temporary snapshot of the live buffer that the editor opens.
/// The snapshot is a packet write by the capture host (no encode). "Keep selection" stream-copies
/// the selection into the originals folder and registers it like any saved clip; "Discard"
/// deletes the snapshot. Leftovers are swept at startup.
/// </summary>
public partial class MainViewModel
{
    private string? _rewindFolder;
    private string? _pendingRewindSaveId;
    private readonly Dictionary<string, (string Target, DateTime RequestedUtc)> _pendingRewindContexts = new(StringComparer.Ordinal);
    private string _lastRewindTarget = "";
    private int _activeRewindKeepCount;

    /// <summary>A Rewind snapshot could not be made; the text names the reason.</summary>
    public event Action<string>? RewindFailed;

    /// <summary>The exporter, for the editor's frame grab and Rewind keep (tests may replace it).</summary>
    internal ClipExporter Exporter => _exporter;

    /// <summary>True from the Rewind request until the snapshot arrives or fails.</summary>
    public bool IsRewindSaving => _pendingRewindSaveId != null;

    /// <summary>The capture source name recorded when the last Rewind was requested.</summary>
    internal string PendingRewindTarget =>
        _pendingRewindSaveId != null && _pendingRewindContexts.TryGetValue(_pendingRewindSaveId, out var context)
            ? context.Target
            : _lastRewindTarget;

    /// <summary>
    /// Asks the capture host for a temporary snapshot (save_replay with temp:true). The result
    /// arrives as <see cref="RewindSnapshotSaved"/> or <see cref="RewindFailed"/>.
    /// </summary>
    public async Task<bool> SaveRewindSnapshotAsync()
    {
        if (_isRecordingDiagnosticRunning || _isPreparingToQuit) return false;
        if (_pendingRewindSaveId != null) return false; // One snapshot at a time; the first is on its way.
        if (CaptureStatus is not ("Armed" or "Buffering") || !_captureHost.IsRunning)
        {
            FailRewind($"Start replay ({_settings.CaptureToggleHotkey}) to rewind.");
            return false;
        }
        if (_captureHost.HasPendingReplaySaves || _saveRequestOperations > 0)
        {
            FailRewind("A clip is still saving. Try Rewind again in a moment.");
            return false;
        }
        string saveId = "rewind_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N");
        string targetName = _health.Snapshot.Source?.Name ?? SelectedTarget?.DisplayName ?? "Screen";
        _pendingRewindSaveId = saveId;
        if (_pendingRewindContexts.Count >= 16)
        {
            string? oldestKey = _pendingRewindContexts.OrderBy(pair => pair.Value.RequestedUtc).FirstOrDefault().Key;
            if (oldestKey != null) _pendingRewindContexts.Remove(oldestKey);
        }
        _pendingRewindContexts[saveId] = (targetName, DateTime.UtcNow);
        _lastRewindTarget = targetName;
        _saveRequestOperations++;
        OnPropertyChanged(nameof(IsReplaySavePending));
        OnPropertyChanged(nameof(IsRewindSaving));
        StatusDetails = "Opening Rewind…";
        try
        {
            if (!await _captureHost.SaveReplayAsync(saveId, "Rewind", temp: true) && IsPendingRewind(saveId))
            {
                string reason = string.IsNullOrWhiteSpace(_captureHost.LastSaveError)
                    ? "The capture helper didn't accept the Rewind snapshot." : _captureHost.LastSaveError;
                TryFailPendingRewind(reason);
                return false;
            }
            return true;
        }
        catch (Exception error)
        {
            // An acknowledgement timeout does not prove failure; a terminal event still settles it.
            if (!_captureHost.HasPendingReplaySaves && IsPendingRewind(saveId))
                TryFailPendingRewind("Rewind couldn't be opened: " + error.Message);
            return false;
        }
        finally
        {
            _saveRequestOperations--;
            OnPropertyChanged(nameof(IsReplaySavePending));
        }
    }

    private bool IsPendingRewind(string saveId) =>
        _pendingRewindSaveId != null && string.Equals(_pendingRewindSaveId, saveId, StringComparison.Ordinal);

    private void CompletePendingRewind(string saveId)
    {
        if (!IsPendingRewind(saveId)) return;
        _pendingRewindSaveId = null;
        OnPropertyChanged(nameof(IsRewindSaving));
        StatusDetails = "";
    }

    /// <summary>Settles the pending Rewind as failed. Returns false when none was pending.</summary>
    private bool TryFailPendingRewind(string reason)
    {
        if (_pendingRewindSaveId == null) return false;
        _pendingRewindContexts.Remove(_pendingRewindSaveId);
        _pendingRewindSaveId = null;
        OnPropertyChanged(nameof(IsRewindSaving));
        FailRewind(reason);
        return true;
    }

    private void FailRewind(string reason)
    {
        string text = "Rewind isn't available: " + reason.TrimEnd('.') + ".";
        StatusDetails = text;
        RewindFailed?.Invoke(text);
    }

    /// <summary>Probes the snapshot into a transient clip for the editor. It is never indexed.</summary>
    public async Task<ClipMetadata> CreateRewindClipAsync(ReplaySavedInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);
        string path = info.FilePath;
        if (!File.Exists(path)) throw new FileNotFoundException("The Rewind snapshot is missing.", path);
        var probe = await _prober.ProbeFileAsync(path, cancellationToken);
        if (!probe.IsValid || probe.DurationSeconds <= 0)
            throw new InvalidDataException("The Rewind snapshot couldn't be read." +
                (string.IsNullOrWhiteSpace(probe.ErrorMessage) ? "" : " " + probe.ErrorMessage));
        string targetName = _pendingRewindContexts.TryGetValue(info.SaveId, out var context)
            ? context.Target
            : _lastRewindTarget;
        _lastRewindTarget = targetName;
        var clip = new ClipMetadata
        {
            Id = "rewind-" + info.SaveId,
            Title = "Rewind",
            OriginalFilePath = path,
            DurationSeconds = probe.DurationSeconds,
            FileSizeBytes = probe.FileSizeBytes,
            Width = probe.Width,
            Height = probe.Height,
            Fps = probe.Fps,
            TargetName = targetName,
            CreatedAt = DateTime.Now,
            TrimStartSeconds = 0,
            TrimEndSeconds = probe.DurationSeconds,
        };
        // Named with the default mix as Keep will register them; the Rewind card edits this mix.
        RewindRules.NameSnapshotTracks(probe.AudioTracks, info.Tracks);
        clip.AudioTracks = probe.AudioTracks;
        clip.ApplyAvailabilityObservation(path, true);
        return clip;
    }

    /// <summary>
    /// "Keep selection": stream-copies the selection into the originals folder, registers it as a
    /// normal clip (title rules, game name) with the audio mix chosen in Rewind, selects it and
    /// deletes the snapshot.
    /// </summary>
    public async Task<ClipMetadata> KeepRewindSelectionAsync(ReplaySavedInfo info, string targetName,
        double snapshotSeconds, double start, double end, CancellationToken cancellationToken = default,
        IReadOnlyList<AudioTrackInfo>? audioMix = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        var (from, duration) = RewindRules.KeepRange(snapshotSeconds, start, end);
        if (duration <= 0) throw new InvalidOperationException("Choose a selection to keep.");
        string folder = _settings.OriginalsFolder;
        if (string.IsNullOrWhiteSpace(folder)) throw new IOException("The clips folder is not set. Check Storage.");
        bool hasContext = _pendingRewindContexts.TryGetValue(info.SaveId, out var rewindContext);
        DateTime requestedUtc = hasContext ? rewindContext.RequestedUtc : DateTime.UtcNow;
        string resolvedTarget = !string.IsNullOrWhiteSpace(targetName)
            ? targetName
            : (hasContext ? rewindContext.Target : _lastRewindTarget);
        string output = Path.Combine(folder, RewindRules.OriginalFileName(DateTime.UtcNow, Guid.NewGuid()));
        var exporter = _exporter;
        Interlocked.Increment(ref _activeRewindKeepCount);
        OnPropertyChanged(nameof(IsBackgroundWorkActive));
        try
        {
            bool copied = await Task.Run(async () =>
            {
                Directory.CreateDirectory(folder);
                return await exporter.StreamCopyTrimAsync(info.FilePath, output, from, duration, cancellationToken);
            }, cancellationToken);
            if (!copied) throw new IOException("FFmpeg couldn't copy the selection.");

            ClipMetadata clip;
            try
            {
                clip = await _storage.RegisterNewOriginalAsync(output, resolvedTarget, info.Tracks, cancellationToken,
                    generateThumbnail: false);
            }
            catch
            {
                // The copy is not a clip until it is registered: never leave an orphan in Originals.
                await Task.Run(() => DeleteRewindSnapshot(output));
                throw;
            }
            await UiThread.On(_pollTimer.Dispatcher); // ReloadClips and SelectedClip are bound.
            clip.ApplyAvailabilityObservation(output, true);
            ApplyKeptClipTrim(clip, output, duration);
            ApplyKeptClipMix(clip, output, audioMix);
            await ApplySavedClipMetadataAsync(clip, output, requestedUtc, 0, info, takeMarkers: false);
            await UiThread.On(_pollTimer.Dispatcher);
            ReloadClips();
            SelectedClip = FilteredClips.FirstOrDefault(c => c.Id == clip.Id) ?? clip;
            StatusDetails = "Clip saved";
            _shareService.QueueAutoPrepare(clip);
            _ = RunPostSaveStorageAsync(clip);
            await Task.Run(() => DeleteRewindSnapshot(info.FilePath));
            return clip;
        }
        finally
        {
            _pendingRewindContexts.Remove(info.SaveId);
            Interlocked.Decrement(ref _activeRewindKeepCount);
            if (_pollTimer?.Dispatcher is { } dispatcher && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                if (dispatcher.CheckAccess()) OnPropertyChanged(nameof(IsBackgroundWorkActive));
                else _ = dispatcher.BeginInvoke(new Action(() => OnPropertyChanged(nameof(IsBackgroundWorkActive))));
            }
        }
    }

    /// <summary>
    /// The copy starts on the key frame at or before the in point. Registration probed the kept
    /// length, so a non-destructive trim moves the clip's start back to the user's in point.
    /// </summary>
    private void ApplyKeptClipTrim(ClipMetadata clip, string path, double requestedSeconds)
    {
        var (start, end) = RewindRules.KeptClipTrim(clip.DurationSeconds, requestedSeconds);
        if (start <= 0) return;
        try
        {
            if (_storage.TryUpdateExistingClip(clip, path, "", current =>
                {
                    current.TrimStartSeconds = start;
                    current.TrimEndSeconds = end;
                }))
                clip.NotifyOrganizationChanged();
        }
        catch (Exception error) { Debug.WriteLine("[Flick] Kept selection trim not applied: " + error.Message); }
    }

    /// <summary>The mute and volume chosen in Rewind become the kept clip's export mix.</summary>
    private void ApplyKeptClipMix(ClipMetadata clip, string path, IReadOnlyList<AudioTrackInfo>? audioMix)
    {
        if (audioMix == null || audioMix.Count == 0) return;
        try { _storage.TryUpdateExistingClip(clip, path, "", current => RewindRules.CarryMix(audioMix, current.AudioTracks)); }
        catch (Exception error) { Debug.WriteLine("[Flick] Kept selection audio mix not applied: " + error.Message); }
    }

    /// <summary>"Discard": deletes the snapshot file (best effort; the startup sweep retries).</summary>
    public static bool DeleteRewindSnapshot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine("[Flick] Rewind snapshot not deleted yet: " + error.Message);
            return false;
        }
    }

    /// <summary>Startup: every snapshot and *.rewind-part in rewind\, and unfinished Keep copies. Off the UI thread.</summary>
    private async Task SweepRewindLeftoversAsync()
    {
        string? rewind = _rewindFolder;
        if (rewind == null) return;
        string originals = _settings.OriginalsFolder;
        try { await Task.Run(() => SweepRewindLeftovers(rewind, originals)); }
        catch (Exception error) { Debug.WriteLine("[Flick] Rewind sweep failed: " + error.Message); }
    }

    /// <summary>Deletes what <see cref="RewindRules"/> selects. Returns how many files went.</summary>
    internal static int SweepRewindLeftovers(string rewindFolder, string? originalsFolder, string? keepPath = null)
    {
        var doomed = new List<string>();
        if (Directory.Exists(rewindFolder))
            doomed.AddRange(RewindRules.SelectForSweep(
                Directory.EnumerateFiles(rewindFolder, "*", SearchOption.TopDirectoryOnly), keepPath));
        if (!string.IsNullOrWhiteSpace(originalsFolder) && Directory.Exists(originalsFolder))
            doomed.AddRange(RewindRules.SelectOriginalsLeftovers(
                Directory.EnumerateFiles(originalsFolder, "*" + RewindRules.PartExtension, SearchOption.TopDirectoryOnly)
                    .Concat(Directory.EnumerateFiles(originalsFolder, "*" + RewindRules.KeepPartialExtension, SearchOption.TopDirectoryOnly))));
        int deleted = 0;
        foreach (string path in doomed)
            if (DeleteRewindSnapshot(path)) deleted++;
        return deleted;
    }
}
