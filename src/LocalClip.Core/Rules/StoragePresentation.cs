using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LocalClip.Core.Models;
using LocalClip.Core.Storage;

namespace LocalClip.Core.Rules;

/// <summary>One segment of the storage bar. <see cref="Fraction"/> is of the whole drive (0–1).</summary>
public sealed record StorageSegment(string Key, string Label, long Bytes, double Fraction);

/// <summary>Settings → Storage: the stacked drive bar, its legend, and the storage cap copy.</summary>
public static class StoragePresentation
{
    public const string ClipsKey = "clips";
    public const string ExportsKey = "exports";
    public const string CacheKey = "cache";
    public const string OtherKey = "other";

    /// <summary>
    /// Flick clips, Discord exports, cache and the rest of the used disk, as fractions of the
    /// drive. Free space is what remains. An unknown drive (total 0) sizes the segments
    /// against Flick's own total so the legend still reads.
    /// </summary>
    public static IReadOnlyList<StorageSegment> Segments(StorageBreakdown breakdown)
    {
        long clips = Math.Max(0, breakdown.OriginalsBytes);
        long exports = Math.Max(0, breakdown.ExportsBytes);
        long cache = Math.Max(0, breakdown.CacheBytes);
        long total = Math.Max(0, breakdown.DriveTotalBytes);
        long free = Math.Clamp(breakdown.DriveFreeBytes, 0, total);
        long flick = clips + exports + cache;
        long other = total > 0 ? Math.Max(0, total - free - flick) : 0;
        double basis = total > 0 ? total : Math.Max(1, flick);
        double Fraction(long bytes) => Math.Clamp(bytes / basis, 0, 1);
        return
        [
            new(ClipsKey, "Flick clips", clips, Fraction(clips)),
            new(ExportsKey, "Discord exports", exports, Fraction(exports)),
            new(CacheKey, "Previews", cache, Fraction(cache)),
            new(OtherKey, "Other files", other, Fraction(other)),
        ];
    }

    /// <summary>"212 GB", "1.2 GB", "340 MB", "0 MB" (binary units, like Windows Explorer).</summary>
    public static string FormatBytes(long bytes)
    {
        bytes = Math.Max(0, bytes);
        const double mb = 1024d * 1024d, gb = mb * 1024d, tb = gb * 1024d;
        var culture = CultureInfo.CurrentCulture;
        if (bytes >= tb) return (bytes / tb).ToString(bytes >= 10 * tb ? "0" : "0.#", culture) + " TB";
        if (bytes >= gb) return (bytes / gb).ToString(bytes >= 10 * gb ? "0" : "0.#", culture) + " GB";
        return Math.Round(bytes / mb).ToString("0", culture) + " MB";
    }

    /// <summary>"Space used on D:", or "Space used" for an unknown drive.</summary>
    public static string Heading(StorageBreakdown breakdown)
    {
        string drive = (breakdown.DriveName ?? "").TrimEnd('\\', '/');
        return drive.Length == 0 ? "Space used" : "Space used on " + drive;
    }

    /// <summary>"Free: 351 GB of 1 TB. Linked folders are indexed in place and not counted here."</summary>
    public static string FreeNote(StorageBreakdown breakdown) => breakdown.DriveTotalBytes <= 0
        ? "Linked folders are indexed in place and not counted here."
        : $"Free: {FormatBytes(breakdown.DriveFreeBytes)} of {FormatBytes(breakdown.DriveTotalBytes)}. " +
          "Linked folders are indexed in place and not counted here.";

    /// <summary>
    /// The smallest usage the cap can reach: what is used minus every clip the cap may remove
    /// (Flick originals that are not favorites, with their exports).
    /// </summary>
    public static long MinimumReachableBytes(IEnumerable<ClipMetadata> clips, long usedBytes)
    {
        ArgumentNullException.ThrowIfNull(clips);
        return Math.Max(0, usedBytes - clips.Where(IsRemovable).Sum(Size));
    }

    /// <summary>
    /// False when the cap can't be met even after every removable clip is gone, because
    /// favorites or imported clips alone exceed it.
    /// </summary>
    public static bool CapReachable(IEnumerable<ClipMetadata> clips, long usedBytes, long capBytes) =>
        capBytes <= 0 || usedBytes <= capBytes || MinimumReachableBytes(clips, usedBytes) <= capBytes;

    /// <summary>The warning shown under the cap slider when it can't be met.</summary>
    public static string CapWarning(long minimumReachableBytes) =>
        $"Favorites and imported clips use {FormatBytes(minimumReachableBytes)}, more than this limit. " +
        $"Raise it to {FormatBytes(SuggestedCapGb(minimumReachableBytes) * StorageAlerts.BytesPerGb)} or more.";

    /// <summary>"Currently 250 GB of 300 GB".</summary>
    public static string CapUsage(long usedBytes, int capGb) =>
        $"Currently {FormatBytes(usedBytes)} of {FormatBytes(StorageAlerts.CapBytes(capGb))}";

    /// <summary>The smallest whole-GB cap (rounded up to the slider step) that fits the protected clips.</summary>
    public static int SuggestedCapGb(long protectedBytes)
    {
        long gb = (Math.Max(0, protectedBytes) + StorageAlerts.BytesPerGb - 1) / StorageAlerts.BytesPerGb;
        long stepped = (gb + CapStepGb - 1) / CapStepGb * CapStepGb;
        return (int)Math.Clamp(Math.Max(stepped, CapMinimumGb), CapMinimumGb, StorageAlerts.MaxCapGb);
    }

    public const int CapMinimumGb = 10;
    public const int CapStepGb = 10;

    /// <summary>Slider maximum: the drive size rounded up to the step, at least 100 GB and never below the current cap.</summary>
    public static int CapMaximumGb(long driveTotalBytes, int currentCapGb)
    {
        long driveGb = (Math.Max(0, driveTotalBytes) + StorageAlerts.BytesPerGb - 1) / StorageAlerts.BytesPerGb;
        long stepped = (driveGb + CapStepGb - 1) / CapStepGb * CapStepGb;
        return (int)Math.Clamp(Math.Max(Math.Max(stepped, 100), currentCapGb), CapMinimumGb, StorageAlerts.MaxCapGb);
    }

    /// <summary>Snaps a slider value to the 10 GB step.</summary>
    public static int SnapCapGb(double value) =>
        (int)Math.Clamp(Math.Round(value / CapStepGb) * CapStepGb, CapMinimumGb, StorageAlerts.MaxCapGb);

    /// <summary>"Move 3 clips · 4.2 GB to the Recycle Bin?" for a cap that removes clips now.</summary>
    public static string CapRemovalPrompt(int clips, long bytes) =>
        $"Move {(clips == 1 ? "1 clip" : $"{Math.Max(0, clips)} clips")} · {FormatBytes(bytes)} to the Recycle Bin?";

    public const string CapRemovalConfirm = "Move to Recycle Bin";
    public const string CapRemovalCancel = "Cancel";

    /// <summary>The bytes a cap pass frees: each selected clip with its export.</summary>
    public static long RemovalBytes(IEnumerable<ClipMetadata> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        return clips.Sum(Size);
    }

    /// <summary>"2 folders · 46 clips, indexed without copying".</summary>
    public static string LinkedFoldersSummary(int folders, int clips) => folders switch
    {
        0 => "Add folders of clips you already have. Flick indexes them without copying.",
        1 => $"1 folder · {ClipCount(clips)}, indexed without copying",
        _ => $"{folders} folders · {ClipCount(clips)}, indexed without copying"
    };

    private static string ClipCount(int clips) => clips == 1 ? "1 clip" : $"{Math.Max(0, clips)} clips";

    private static bool IsRemovable(ClipMetadata clip) =>
        string.Equals(clip.SourceKind, "Flick", StringComparison.OrdinalIgnoreCase) && !clip.IsFavorite && !clip.IsImported;

    private static long Size(ClipMetadata clip) => Math.Max(0, clip.FileSizeBytes) + Math.Max(0, clip.ExportedFileSizeBytes);
}
