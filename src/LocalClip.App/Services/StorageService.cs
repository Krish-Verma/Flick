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
/// <param name="Removed">Clips moved to the Recycle Bin.</param>
/// <param name="UsedBytes">Known clip usage before the pass (<see cref="StorageCapPlanner.Plan"/>).</param>
/// <param name="CapBytes">The cap.</param>
/// <param name="Kept">Clips the pass chose but couldn't recycle; they stay where they are.</param>
/// <param name="Reachable">False when favorites, imports and protected clips alone exceed the cap, so nothing was removed.</param>
public sealed record StorageCapResult(IReadOnlyList<ClipMetadata> Removed, long UsedBytes, long CapBytes,
    IReadOnlyList<ClipMetadata>? Kept = null, bool Reachable = true)
{
    public static readonly StorageCapResult None = new(Array.Empty<ClipMetadata>(), 0, 0);
    public IReadOnlyList<ClipMetadata> KeptClips => Kept ?? Array.Empty<ClipMetadata>();
    /// <summary>Usage is still over the cap after the pass (unreachable, or some clips couldn't be recycled).</summary>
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
    /// exports) to the Recycle Bin until usage is under the cap. Usage and the clips that may go
    /// come from the same known set (<see cref="StorageCapPlanner.Plan"/>), so files the cap can't
    /// remove never drive it. Imported clips and the <paramref name="protectedClipIds"/> (the clip
    /// just saved, the open clip, an exporting clip) are never touched. When the cap is out of reach
    /// nothing is removed and the Storage page keeps its warning. The delete is one batch
    /// (<see cref="ClipStorage.DeleteClips"/>, recycle-only, no dialogs): a clip the Recycle Bin
    /// can't take stays and is reported in <see cref="StorageCapResult.Kept"/>.
    /// </summary>
    public async Task<StorageCapResult> ApplyCapAsync(IEnumerable<string>? protectedClipIds = null,
        CancellationToken cancellationToken = default)
    {
        var settings = _settings();
        if (!settings.StorageCapEnabled) return StorageCapResult.None;
        await _capGate.WaitAsync(cancellationToken);
        try
        {
            var plan = await PlanAsync(settings.StorageCapGb, protectedClipIds, cancellationToken);
            if (!plan.Reachable)
                return new StorageCapResult(Array.Empty<ClipMetadata>(), plan.UsedBytes, plan.CapBytes, Reachable: false);
            if (plan.Selected.Count == 0)
                return new StorageCapResult(Array.Empty<ClipMetadata>(), plan.UsedBytes, plan.CapBytes);
            var storage = _storage();
            var ids = plan.Selected.Select(clip => clip.Id).ToList();
            var batch = await Task.Run(() => storage.DeleteClips(ids, moveToRecycleBin: true, recycleOnly: true),
                CancellationToken.None);
            var removedIds = new HashSet<string>(batch.Removed, StringComparer.Ordinal);
            var removed = plan.Selected.Where(clip => removedIds.Contains(clip.Id)).ToList();
            var kept = plan.Selected.Where(clip => !removedIds.Contains(clip.Id)).ToList();
            return new StorageCapResult(removed, plan.UsedBytes, plan.CapBytes, kept);
        }
        finally { _capGate.Release(); }
    }

    /// <summary>
    /// The cap plan at <paramref name="capGb"/> over the library's known clips: which clips exist in
    /// the originals folder is checked off the UI thread. Nothing is deleted.
    /// </summary>
    public Task<StorageCapPlan> PlanAsync(int capGb, IEnumerable<string>? protectedClipIds = null,
        CancellationToken cancellationToken = default)
    {
        string originals = _settings().OriginalsFolder;
        var clips = _storage().GetAllClips();
        var excluded = (protectedClipIds ?? Array.Empty<string>()).ToArray();
        long cap = StorageAlerts.CapBytes(capGb);
        return Task.Run(() => StorageCapPlanner.Plan(clips, originals, cap, File.Exists, excluded), cancellationToken);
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
    /// Nothing is deleted.
    /// </summary>
    public async Task<IReadOnlyList<ClipMetadata>> PlanCapAsync(int capGb, IEnumerable<string>? protectedClipIds = null,
        CancellationToken cancellationToken = default) =>
        (await PlanAsync(capGb, protectedClipIds, cancellationToken)).Selected;
}
