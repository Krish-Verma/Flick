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
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace LocalClip.App.Services;

/// <summary>Result of one share export: the exporter's result and whether the clip index accepted it.</summary>
public sealed record ShareExportOutcome(ExportResult Result, bool Indexed, int TargetMb);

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
    private CancellationTokenSource? _backgroundJob;
    private Task? _backgroundTask;
    private int _foregroundExports;
    private bool _disposed;

    public ShareService(Func<ClipExporter> exporter, Func<ClipStorage> storage, Func<AppSettings> settings)
    {
        _exporter = exporter ?? throw new ArgumentNullException(nameof(exporter));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>The capture host's encoder (for example "jim_nvenc"); export tries the matching vendor first.</summary>
    public string? PreferredCaptureEncoderId { get; private set; }

    public bool IsBackgroundPreparing => _backgroundTask != null;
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
            _backgroundJob?.Cancel();
        }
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
            // On the caller's (UI) thread, as before: the clip raises change
            // notifications that bound views and observers expect on the dispatcher.
            bool indexed = _storage().TryUpdateExistingClip(clip, originalPath, connectedFolderId, current =>
            {
                current.ExportedFilePath = result.ExportFilePath;
                current.ExportedFileSizeBytes = result.FileSizeBytes;
                current.LastExportFingerprint = result.Fingerprint;
                current.IsExportReady = true;
                current.LastExportedAtUtc = DateTimeOffset.UtcNow;
                current.LastExportTargetMb = snapshot.DiscordTargetSizeMb;
            });
            return new ShareExportOutcome(result, indexed, targetMb);
        }
        finally
        {
            if (!background) Interlocked.Decrement(ref _foregroundExports);
        }
    }

    /// <summary>Returns the ready share file, exporting first when it is missing or stale.</summary>
    public async Task<string?> EnsureShareFileAsync(ClipMetadata clip, int targetMb,
        IProgress<ExportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clip);
        string exports = _settings().ExportsFolder;
        if (ReadyShareFile.TryGet(clip, targetMb, out string ready, exports)) return ready;
        var outcome = await ExportAsync(clip, targetMb, progress, cancellationToken);
        if (!outcome.Result.Success || !outcome.Indexed) return null;
        return ReadyShareFile.TryGet(clip, targetMb, out ready, exports) ? ready : null;
    }

    /// <summary>"Copy for Discord": make sure the share file exists, then put it on the clipboard.</summary>
    public async Task<bool> CopyForDiscordAsync(ClipMetadata clip, int targetMb, CancellationToken cancellationToken = default)
    {
        string? path = await EnsureShareFileAsync(clip, targetMb, null, cancellationToken);
        if (path == null) return false;
        CopyFileToClipboard(path);
        return true;
    }

    /// <summary>Puts a guarded share file on the clipboard so Ctrl+V in Discord attaches it.</summary>
    public static void CopyFileToClipboard(string guardedPath)
    {
        var files = new System.Collections.Specialized.StringCollection { ValidateShareFile(guardedPath).FullName };
        Clipboard.SetFileDropList(files);
    }

    /// <summary>OS file data only. The caller must first pass ReadyShareFile's current export guard.</summary>
    public static DataObject CreateFileData(string guardedPath) =>
        new(DataFormats.FileDrop, new[] { ValidateShareFile(guardedPath).FullName });

    /// <summary>
    /// File data for a drag (CF_HDROP) plus a shell drag image from the clip's thumbnail
    /// through <c>IDragSourceHelper</c>. The image is best-effort: without it the drag
    /// still carries the file.
    /// </summary>
    public static DataObject CreateDragData(string guardedPath, string? thumbnailPath)
    {
        var data = CreateFileData(guardedPath);
        if (!string.IsNullOrWhiteSpace(thumbnailPath)) ShellDragImage.TryAttach(data, thumbnailPath);
        return data;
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
    /// Called from the existing status poll (UI thread). Starts the next queued job when idle,
    /// and cancels a running one as soon as idle ends. Does nothing when the queue is empty.
    /// </summary>
    public void OnIdleCheck(bool replayArmed, bool appBusy)
    {
        if (_disposed) return;
        if (_backgroundTask == null && _autoPrepareQueue.Count == 0) return;
        bool idle = !appBusy && Volatile.Read(ref _foregroundExports) == 0 && IdleMonitor.IsIdle(replayArmed);
        if (!idle) { _backgroundJob?.Cancel(); return; }
        if (_backgroundTask != null) return;
        if (!string.Equals(_settings().AutoPrepareShareFile, "WhenIdle", StringComparison.Ordinal))
        {
            _autoPrepareQueue.Clear();
            return;
        }
        while (_autoPrepareQueue.Count > 0)
        {
            var clip = _storage().GetClipById(_autoPrepareQueue.Dequeue());
            int targetMb = _settings().DiscordTargetSizeMb;
            if (clip == null || !clip.IsAvailable || ReadyShareFile.TryGet(clip, targetMb, out _, _settings().ExportsFolder)) continue;
            var job = new CancellationTokenSource();
            _backgroundJob = job;
            _backgroundTask = RunBackgroundAsync(clip, targetMb, job);
            return;
        }
    }

    private async Task RunBackgroundAsync(ClipMetadata clip, int targetMb, CancellationTokenSource job)
    {
        try
        {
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
            if (ReferenceEquals(_backgroundJob, job)) _backgroundJob = null;
            _backgroundTask = null;
            job.Dispose();
        }
    }

    /// <summary>Cancels idle work and forgets queued clips (for example before quitting).</summary>
    public void CancelBackgroundWork()
    {
        _autoPrepareQueue.Clear();
        _backgroundJob?.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelBackgroundWork();
    }

    /// <summary>Shell drag image (IDragSourceHelper::InitializeFromBitmap). Best-effort.</summary>
    private static class ShellDragImage
    {
        [ComImport, Guid("DE5BF786-477A-11D2-839D-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDragSourceHelper
        {
            void InitializeFromBitmap(ref ShDragImage dragImage, ComDataObject dataObject);
            void InitializeFromWindow(IntPtr hwnd, ref NativePoint point, ComDataObject dataObject);
        }

        [ComImport, Guid("4657278A-411B-11D2-839A-00C04FD918D0")]
        private class DragDropHelper { }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize { public int Width, Height; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ShDragImage
        {
            public NativeSize SizeDragImage;
            public NativePoint OffsetPoint;
            public IntPtr BitmapHandle;
            public int ColorKey;
        }

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr handle);

        private const int MaxWidth = 192;

        public static void TryAttach(DataObject data, string thumbnailPath)
        {
            IntPtr bitmap = IntPtr.Zero;
            try
            {
                if (!File.Exists(thumbnailPath)) return;
                using var source = new System.Drawing.Bitmap(thumbnailPath);
                int width = Math.Min(MaxWidth, source.Width);
                int height = Math.Max(1, (int)Math.Round(source.Height * (width / (double)source.Width)));
                using var scaled = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var graphics = System.Drawing.Graphics.FromImage(scaled))
                {
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    graphics.DrawImage(source, 0, 0, width, height);
                }
                bitmap = scaled.GetHbitmap(System.Drawing.Color.FromArgb(0, 0, 0, 0));
                var image = new ShDragImage
                {
                    SizeDragImage = new NativeSize { Width = width, Height = height },
                    OffsetPoint = new NativePoint { X = width / 2, Y = height / 2 },
                    BitmapHandle = bitmap,
                    ColorKey = unchecked((int)0xFFFFFFFF)
                };
                var helper = (IDragSourceHelper)new DragDropHelper();
                try
                {
                    helper.InitializeFromBitmap(ref image, data);
                    bitmap = IntPtr.Zero; // The shell owns the bitmap after a successful call.
                }
                finally { Marshal.ReleaseComObject(helper); }
            }
            catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException
                or IOException or OutOfMemoryException or ExternalException or UnauthorizedAccessException)
            {
                // The drag still carries the file without an image.
            }
            finally
            {
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            }
        }
    }
}
