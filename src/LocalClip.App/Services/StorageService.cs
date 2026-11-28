using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace LocalClip.App.Services;

/// <summary>Outcome of one storage-cap pass.</summary>
public sealed record StorageCapResult(IReadOnlyList<ClipMetadata> Removed, long UsedBytes, long CapBytes)
{
    public static readonly StorageCapResult None = new(Array.Empty<ClipMetadata>(), 0, 0);
    /// <summary>Favorites and imported clips alone exceed the cap (Task 12 shows a warning).</summary>
    public bool StillOverCap => CapBytes > 0 && UsedBytes - Removed.Sum(clip => Math.Max(0, clip.FileSizeBytes) +
        Math.Max(0, clip.ExportedFileSizeBytes)) > CapBytes;
}

/// <summary>
/// Storage usage, the opt-in storage cap and the low-disk banner. Nothing here runs
/// on a timer: the low-disk check runs at startup and after each save, and every
/// file-system walk runs off the UI thread.
/// </summary>
public sealed class StorageService
{
    public const string LowDiskBannerKey = "low-disk";

    private readonly Func<AppSettings> _settings;
    private readonly Func<ClipStorage> _storage;
    private readonly string _dataRoot;
    private readonly BannerService? _banners;
    private readonly SemaphoreSlim _capGate = new(1, 1);
    private int _lowDiskCheckRunning;

    public StorageService(Func<AppSettings> settings, Func<ClipStorage> storage, string dataRoot, BannerService? banners = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _dataRoot = dataRoot ?? throw new ArgumentNullException(nameof(dataRoot));
        _banners = banners;
    }

    /// <summary>Opens Settings → Storage for the low-disk banner. Set by the shell.</summary>
    public Action? OpenStorage { get; set; }

    public StorageBreakdown? LastMeasurement { get; private set; }

    /// <summary>
    /// Measures Flick originals, exports and cache (the app data folder: thumbnails,
    /// sprites, rewind and temp files) plus the clips drive, off the UI thread.
    /// </summary>
    public async Task<StorageBreakdown> MeasureAsync(CancellationToken cancellationToken = default)
    {
        var settings = _settings();
        string originals = settings.OriginalsFolder, exports = settings.ExportsFolder;
        var breakdown = await Task.Run(() => StorageUsage.Measure(originals, exports, _dataRoot), cancellationToken);
        LastMeasurement = breakdown;
        return breakdown;
    }

    /// <summary>
    /// Low-disk check (free space on the clips drive only; no folder walk). Posts the
    /// banner under 5 GB free and removes it once space is back. Coalesces overlapping calls.
    /// </summary>
    public async Task<bool> CheckLowDiskAsync()
    {
        if (Interlocked.Exchange(ref _lowDiskCheckRunning, 1) == 1) return false;
        try
        {
            string originals = _settings().OriginalsFolder;
            var (free, total) = await Task.Run(() => ReadDrive(originals));
            bool low = StorageAlerts.IsLowDisk(free, total);
            if (_banners != null)
            {
                if (low)
                    _banners.Post(LowDiskBannerKey, BannerKind.Warning, StorageAlerts.LowDiskMessage(free), "Open Storage",
                        () => OpenStorage?.Invoke());
                else
                    _banners.Remove(LowDiskBannerKey);
            }
            return low;
        }
        finally { Interlocked.Exchange(ref _lowDiskCheckRunning, 0); }
    }

    private static (long Free, long Total) ReadDrive(string folder)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root)) return (0, 0);
            var drive = new DriveInfo(root);
            return drive.IsReady ? (drive.AvailableFreeSpace, drive.TotalSize) : (0, 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// When the cap is on, sends the oldest non-favorite Flick-owned originals (and their
    /// exports) to the Recycle Bin until usage is under the cap. Imported clips and the
    /// <paramref name="protectedClipIds"/> (the clip just saved, the open clip, an
    /// exporting clip) are never touched.
    /// </summary>
    public async Task<StorageCapResult> ApplyCapAsync(IEnumerable<string>? protectedClipIds = null,
        CancellationToken cancellationToken = default)
    {
        var settings = _settings();
        if (!settings.StorageCapEnabled) return StorageCapResult.None;
        await _capGate.WaitAsync(cancellationToken);
        try
        {
            long capBytes = StorageAlerts.CapBytes(settings.StorageCapGb);
            var usage = await MeasureAsync(cancellationToken);
            long used = usage.OriginalsBytes + usage.ExportsBytes;
            if (used <= capBytes) return new StorageCapResult(Array.Empty<ClipMetadata>(), used, capBytes);
            var excluded = new HashSet<string>(protectedClipIds ?? Array.Empty<string>(), StringComparer.Ordinal);
            var storage = _storage();
            var candidates = storage.GetAllClips().Where(clip => !excluded.Contains(clip.Id)).ToList();
            var selected = StorageCapPlanner.SelectForRemoval(candidates, used, capBytes);
            if (selected.Count == 0) return new StorageCapResult(Array.Empty<ClipMetadata>(), used, capBytes);
            var removed = await Task.Run(() =>
            {
                var done = new List<ClipMetadata>();
                foreach (var clip in selected)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    try { if (storage.DeleteClip(clip.Id, moveToRecycleBin: true)) done.Add(clip); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        // Keep going: one locked file must not stop the cap.
                    }
                }
                return (IReadOnlyList<ClipMetadata>)done;
            }, CancellationToken.None);
            return new StorageCapResult(removed, used, capBytes);
        }
        finally { _capGate.Release(); }
    }

    /// <summary>
    /// Settings → Storage "Clear previews": deletes the files in <see cref="CacheLocations"/>
    /// (hover and playback previews, both rebuilt when needed) off the UI thread. Thumbnails stay.
    /// The same list is what the legend's Previews figure measures. Returns the bytes freed.
    /// </summary>
    public Task<long> ClearPreviewsAsync() => Task.Run(() => CacheLocations.ClearUnder(_dataRoot));

    /// <summary>
    /// A dry run of the storage cap at <paramref name="capGb"/>: the clips a pass would send to the
    /// Recycle Bin now, with the same protected ids and planner as <see cref="ApplyCapAsync"/>.
    /// Nothing is deleted. Measures off the UI thread.
    /// </summary>
    public async Task<IReadOnlyList<ClipMetadata>> PlanCapAsync(int capGb, IEnumerable<string>? protectedClipIds = null,
        CancellationToken cancellationToken = default)
    {
        var usage = await MeasureAsync(cancellationToken);
        long used = usage.OriginalsBytes + usage.ExportsBytes, cap = StorageAlerts.CapBytes(capGb);
        if (used <= cap) return Array.Empty<ClipMetadata>();
        var excluded = new HashSet<string>(protectedClipIds ?? Array.Empty<string>(), StringComparer.Ordinal);
        var candidates = _storage().GetAllClips().Where(clip => !excluded.Contains(clip.Id)).ToList();
        return StorageCapPlanner.SelectForRemoval(candidates, used, cap);
    }
}
