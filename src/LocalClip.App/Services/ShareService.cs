using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using LocalClip.Core.Ipc;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace LocalClip.App.Services;

/// <summary>Result of one share export: the exporter's result and whether the clip index accepted it.</summary>
public sealed record ShareExportOutcome(ExportResult Result, bool Indexed, int TargetMb);

/// <summary>Structured result of preparing or copying a share file, retaining the failure reason.</summary>
public sealed record ShareOperationResult(bool Success, string? FilePath = null, string ErrorMessage = "");

/// <summary>
/// Share files for Discord: export (one at a time, through ClipExporter's gate),
/// clipboard copy, drag data (CF_HDROP plus a shell drag image) and the idle
/// auto-prepare queue. The exporter and library are read through accessors so
/// the owning view model (and its tests) can replace them.
/// </summary>
public sealed class ShareService : IDisposable
{
    private readonly Func<ClipExporter> _exporter;
    private readonly Func<ClipStorage> _storage;
    private readonly Func<AppSettings> _settings;
    private readonly Queue<string> _autoPrepareQueue = new();
    private readonly object _backgroundGate = new();
    private CancellationTokenSource? _backgroundJob;
    private Task? _backgroundTask;
    private int _backgroundInFlightCount;
    private int _foregroundExports;
    private bool _disposed;
    private bool _paused;
    private long _lastIdleCheckMs = long.MinValue;
    private readonly Dictionary<string, int> _activeExports = new(StringComparer.Ordinal);
    private static volatile string? _lastCopyFailureReason;
    public static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(5);

    public ShareService(Func<ClipExporter> exporter, Func<ClipStorage> storage, Func<AppSettings> settings)
    {
        _exporter = exporter ?? throw new ArgumentNullException(nameof(exporter));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>The capture host's encoder (for example "jim_nvenc"); export tries the matching vendor first.</summary>
    public string? PreferredCaptureEncoderId { get; private set; }

    public bool IsBackgroundPreparing => Volatile.Read(ref _backgroundInFlightCount) > 0;
    public bool IsPaused => _paused;

    /// <summary>The most recent error reported by <see cref="EnsureShareFileDetailedAsync"/> or <see cref="CopyForDiscordDetailedAsync"/>.</summary>
    public string LastErrorMessage { get; private set; } = "";
    internal static string? LastCopyFailureReason => _lastCopyFailureReason;
    internal static void ClearLastCopyFailureReason() => _lastCopyFailureReason = null;

    /// <summary>Clips with an export in progress (user or idle). The storage cap never removes them.</summary>
    public IReadOnlyCollection<string> ActiveExportClipIds
    {
        get { lock (_activeExports) return _activeExports.Keys.ToArray(); }
    }

    /// <summary>
    /// Spec 6.1: no auto-export work while the window is hidden or minimized. Pausing
    /// cancels a running idle job (it is re-queued) and stops new ones; queued clips are kept.
    /// </summary>
    public void Pause()
    {
        _paused = true;
        CancelCurrentBackgroundJob();
    }

    /// <summary>The window is visible again; the next idle check may start queued work.</summary>
    public void Resume() => _paused = false;
    public int PendingAutoPrepareCount => _autoPrepareQueue.Count;

    /// <summary>Raised on the UI thread after the idle worker prepared a share file for this clip.</summary>
    public event Action<ClipMetadata>? SharePrepared;

    public void ObserveCaptureProfile(CaptureEncodingProfile? profile)
    {
        // Keep the last known encoder while replay is off: the GPU did not change.
        if (!string.IsNullOrWhiteSpace(profile?.EncoderId)) PreferredCaptureEncoderId = profile!.EncoderId;
    }

    /// <summary>
    /// Exports <paramref name="clip"/> at <paramref name="targetMb"/> with a snapshot of the
    /// current settings, then records the share file on the indexed clip. A user export
    /// cancels any idle auto-prepare first so it never waits behind background work.
    /// </summary>
    public Task<ShareExportOutcome> ExportAsync(ClipMetadata clip, int targetMb,
        IProgress<ExportProgress>? progress, CancellationToken cancellationToken) =>
        ExportCoreAsync(clip, targetMb, progress, background: false, cancellationToken);

    private async Task<ShareExportOutcome> ExportCoreAsync(ClipMetadata clip, int targetMb,
        IProgress<ExportProgress>? progress, bool background, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (!background)
        {
            Interlocked.Increment(ref _foregroundExports);
            CancelCurrentBackgroundJob();
        }
        lock (_activeExports)
            _activeExports[clip.Id] = _activeExports.TryGetValue(clip.Id, out int count) ? count + 1 : 1;
        try
        {
            string originalPath = clip.OriginalFilePath;
            string connectedFolderId = clip.ConnectedFolderId;
            var snapshot = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(_settings())) ??
                throw new InvalidOperationException("Couldn't snapshot export settings.");
            snapshot.DiscordTargetSizeMb = targetMb;
            var exporter = _exporter();
            if (PreferredCaptureEncoderId != null) exporter.PreferredCaptureEncoderId = PreferredCaptureEncoderId;
            ExportResult result = await exporter.ExportForDiscordAsync(clip, snapshot, progress, cancellationToken);
            if (!result.Success) return new ShareExportOutcome(result, false, targetMb);
            // The durable index write runs on a worker (spec 6.4); the clip's change
            // notifications are marshalled by its observers, and this method resumes
            // on the caller's context afterwards.
            var storage = _storage();
            int exportTargetMb = snapshot.DiscordTargetSizeMb;
            bool indexed = await Task.Run(() => storage.TryUpdateExistingClip(clip, originalPath, connectedFolderId, current =>
            {
                current.ExportedFilePath = result.ExportFilePath;
                current.ExportedFileSizeBytes = result.FileSizeBytes;
                current.LastExportFingerprint = result.Fingerprint;
                current.IsExportReady = true;
                current.LastExportedAtUtc = DateTimeOffset.UtcNow;
                current.LastExportTargetMb = exportTargetMb;
            }));
            return new ShareExportOutcome(result, indexed, targetMb);
        }
        finally
        {
            lock (_activeExports)
            {
                if (_activeExports.TryGetValue(clip.Id, out int count))
                {
                    if (count <= 1) _activeExports.Remove(clip.Id);
                    else _activeExports[clip.Id] = count - 1;
                }
            }
            if (!background) Interlocked.Decrement(ref _foregroundExports);
        }
    }

    /// <summary>The prepared share file when it is current for <paramref name="targetMb"/> (no export).</summary>
    public bool TryGetReady(ClipMetadata clip, int targetMb, out string path) =>
        ReadyShareFile.TryGet(clip, targetMb, out path, _settings().ExportsFolder);

    /// <summary>Returns the ready share file (or real failure message), exporting first when it is missing or stale.</summary>
    public async Task<ShareOperationResult> EnsureShareFileDetailedAsync(ClipMetadata clip, int targetMb,
        IProgress<ExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clip);
        LastErrorMessage = "";
        _lastCopyFailureReason = null;
        string exports = _settings().ExportsFolder;
        if (ReadyShareFile.TryGet(clip, targetMb, out string ready, exports))
            return new ShareOperationResult(true, ready);
        var outcome = await ExportAsync(clip, targetMb, progress, cancellationToken);
        if (!outcome.Result.Success)
        {
            string error = string.IsNullOrWhiteSpace(outcome.Result.ErrorMessage)
                ? "Couldn't prepare the share MP4."
                : outcome.Result.ErrorMessage;
            LastErrorMessage = error;
            _lastCopyFailureReason = error;
            return new ShareOperationResult(false, null, error);
        }
        if (!outcome.Indexed)
        {
            const string error = "This clip was removed or changed during export.";
            LastErrorMessage = error;
            _lastCopyFailureReason = error;
            return new ShareOperationResult(false, null, error);
        }
        if (ReadyShareFile.TryGet(clip, targetMb, out ready, exports))
            return new ShareOperationResult(true, ready);
        const string verifyError = "Exported MP4 could not be verified.";
        LastErrorMessage = verifyError;
        _lastCopyFailureReason = verifyError;
        return new ShareOperationResult(false, null, verifyError);
    }

    /// <summary>Returns the ready share file, exporting first when it is missing or stale.</summary>
    public async Task<string?> EnsureShareFileAsync(ClipMetadata clip, int targetMb,
        IProgress<ExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = await EnsureShareFileDetailedAsync(clip, targetMb, progress, cancellationToken);
        return result.Success ? result.FilePath : null;
    }

    /// <summary>"Copy for Discord" with structured error detail: prepares the share file, then puts it on the clipboard.</summary>
    public async Task<ShareOperationResult> CopyForDiscordDetailedAsync(ClipMetadata clip, int targetMb,
        CancellationToken cancellationToken = default)
    {
        var ensured = await EnsureShareFileDetailedAsync(clip, targetMb, null, cancellationToken);
        if (!ensured.Success || string.IsNullOrEmpty(ensured.FilePath))
            return ensured;
        try
        {
            CopyFileToClipboard(ensured.FilePath);
            LastErrorMessage = "";
            _lastCopyFailureReason = null;
            return new ShareOperationResult(true, ensured.FilePath);
        }
        catch (Exception ex)
        {
            string error = "Couldn't copy MP4 to clipboard: " + ex.Message;
            LastErrorMessage = error;
            _lastCopyFailureReason = error;
            return new ShareOperationResult(false, ensured.FilePath, error);
        }
    }

    /// <summary>"Copy for Discord": make sure the share file exists, then put it on the clipboard.</summary>
    public async Task<bool> CopyForDiscordAsync(ClipMetadata clip, int targetMb, CancellationToken cancellationToken = default)
    {
        var ensured = await EnsureShareFileDetailedAsync(clip, targetMb, null, cancellationToken);
        if (!ensured.Success || string.IsNullOrEmpty(ensured.FilePath)) return false;
        CopyFileToClipboard(ensured.FilePath);
        return true;
    }

    /// <summary>Puts a guarded share file on the clipboard so Ctrl+V in Discord attaches it.</summary>
    public static void CopyFileToClipboard(string guardedPath)
    {
        var files = new System.Collections.Specialized.StringCollection { ValidateShareFile(guardedPath).FullName };
        int[] delaysMs = [25, 40, 60, 100];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetFileDropList(files);
                return;
            }
            catch (ExternalException) when (attempt < delaysMs.Length)
            {
                Thread.Sleep(delaysMs[attempt]);
            }
        }
    }

    /// <summary>OS file data only. The caller must first pass ReadyShareFile's current export guard.</summary>
    public static DataObject CreateFileData(string guardedPath) =>
        new(DataFormats.FileDrop, new[] { ValidateShareFile(guardedPath).FullName });

    /// <summary>
    /// File data for a drag: a shell data object (SHCreateDataObject) carrying CF_HDROP
    /// and, when a thumbnail exists, an <c>IDragSourceHelper</c> drag image. A WPF
    /// DataObject cannot carry the image (its COM SetData is not implemented), hence
    /// the shell object. Any failure falls back to plain file data with no image, so
    /// this never throws into DoDragDrop for anything but a missing share file.
    /// </summary>
    public static DataObject CreateDragData(string guardedPath, string? thumbnailPath)
    {
        var file = ValidateShareFile(guardedPath);
        return ShellDragData.TryCreate(file.FullName, thumbnailPath) ?? CreateFileData(file.FullName);
    }

    private static FileInfo ValidateShareFile(string guardedPath)
    {
        if (!Path.IsPathFullyQualified(guardedPath) ||
            !Path.GetExtension(guardedPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Share requires a local MP4 file.", nameof(guardedPath));
        var file = new FileInfo(guardedPath);
        if (!file.Exists || file.Length == 0) throw new IOException("The MP4 is no longer available. Export it again.");
        return file;
    }

    // ---- Idle auto-prepare (spec 6.2: one low-priority job at a time, only while idle) ----

    /// <summary>Queues a freshly saved clip for an idle share-file export when the setting allows it.</summary>
    public void QueueAutoPrepare(ClipMetadata clip)
    {
        if (_disposed || clip == null || clip.IsImported) return;
        if (!string.Equals(_settings().AutoPrepareShareFile, "WhenIdle", StringComparison.Ordinal)) return;
        if (_autoPrepareQueue.Contains(clip.Id)) return;
        _autoPrepareQueue.Enqueue(clip.Id);
        while (_autoPrepareQueue.Count > 8) _autoPrepareQueue.Dequeue(); // Only recent clips matter.
    }

    /// <summary>
    /// Called from the existing status poll (UI thread), but evaluated at most once every
    /// 5 s. Starts the next queued job when idle and cancels a running one once idle ends.
    /// Does nothing while paused (window hidden) or when there is no work.
    /// </summary>
    public void OnIdleCheck(bool replayArmed, bool appBusy)
    {
        if (_disposed || _paused) return;
        if (!IsBackgroundPreparing && _autoPrepareQueue.Count == 0) return;
        long now = Environment.TickCount64;
        if (_lastIdleCheckMs != long.MinValue && now - _lastIdleCheckMs < (long)IdleCheckInterval.TotalMilliseconds) return;
        _lastIdleCheckMs = now;
        bool idle = !appBusy && Volatile.Read(ref _foregroundExports) == 0 && IdleMonitor.IsIdle(replayArmed);
        if (!idle) { CancelCurrentBackgroundJob(); return; }
        if (IsBackgroundPreparing) return;
        if (!string.Equals(_settings().AutoPrepareShareFile, "WhenIdle", StringComparison.Ordinal))
        {
            _autoPrepareQueue.Clear();
            return;
        }
        while (_autoPrepareQueue.Count > 0)
        {
            var clip = _storage().GetClipById(_autoPrepareQueue.Dequeue());
            if (clip == null) continue;
            int targetMb = _settings().DiscordTargetSizeMb;
            string exportsFolder = _settings().ExportsFolder;
            var job = new CancellationTokenSource();
            lock (_backgroundGate)
            {
                _backgroundJob = job;
                _backgroundTask = null;
            }
            Interlocked.Increment(ref _backgroundInFlightCount);
            Task task;
            try
            {
                task = RunBackgroundAsync(clip, targetMb, exportsFolder, job);
            }
            catch
            {
                lock (_backgroundGate)
                {
                    if (ReferenceEquals(_backgroundJob, job))
                    {
                        _backgroundJob = null;
                        _backgroundTask = null;
                    }
                }
                Interlocked.Decrement(ref _backgroundInFlightCount);
                job.Dispose();
                throw;
            }
            lock (_backgroundGate)
            {
                if (ReferenceEquals(_backgroundJob, job) && !task.IsCompleted)
                    _backgroundTask = task;
            }
            return;
        }
    }

    private async Task RunBackgroundAsync(ClipMetadata clip, int targetMb, string exportsFolder, CancellationTokenSource job)
    {
        try
        {
            // Keep file-existence and SHA-256 export-readiness checks off the UI thread.
            bool needsExport = await Task.Run(
                () => clip.IsAvailable && !ReadyShareFile.TryGet(clip, targetMb, out _, exportsFolder),
                job.Token);
            if (!needsExport) return;
            var outcome = await ExportCoreAsync(clip, targetMb, null, background: true, job.Token);
            if (outcome.Result.Success && outcome.Indexed && !_disposed) SharePrepared?.Invoke(clip);
        }
        catch (OperationCanceledException)
        {
            // Idle ended: try again next time Flick is idle.
            if (!_disposed && !_autoPrepareQueue.Contains(clip.Id)) _autoPrepareQueue.Enqueue(clip.Id);
        }
        catch (Exception)
        {
            // Background preparation is an optimisation. A failure stays silent here;
            // the user's own Export reports the real error when they share.
        }
        finally
        {
            lock (_backgroundGate)
            {
                if (ReferenceEquals(_backgroundJob, job))
                {
                    _backgroundJob = null;
                    _backgroundTask = null;
                }
            }
            Interlocked.Decrement(ref _backgroundInFlightCount);
            job.Dispose();
        }
    }

    /// <summary>Cancels idle work and forgets queued clips (for example before quitting).</summary>
    public void CancelBackgroundWork()
    {
        _autoPrepareQueue.Clear();
        CancelCurrentBackgroundJob();
    }

    private void CancelCurrentBackgroundJob()
    {
        CancellationTokenSource? job;
        lock (_backgroundGate) job = _backgroundJob;
        TryCancel(job);
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelBackgroundWork();
    }
}
