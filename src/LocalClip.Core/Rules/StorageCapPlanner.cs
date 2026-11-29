using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

/// <summary>
/// One storage-cap pass, worked out before anything is deleted. <see cref="UsedBytes"/> and
/// <see cref="MinimumReachableBytes"/> come from the same set of known clips (see
/// <see cref="StorageCapPlanner.Plan"/>), so a pass can never chase bytes it can't remove.
/// </summary>
public sealed record StorageCapPlan(long UsedBytes, long MinimumReachableBytes, long CapBytes,
    IReadOnlyList<ClipMetadata> Selected)
{
    public static readonly StorageCapPlan None = new(0, 0, 0, Array.Empty<ClipMetadata>());

    /// <summary>Usage is over a set cap.</summary>
    public bool OverCap => CapBytes > 0 && UsedBytes > CapBytes;

    /// <summary>False when removing every removable clip still leaves usage over the cap.</summary>
    public bool Reachable => IsReachable(UsedBytes, MinimumReachableBytes, CapBytes);

    public static bool IsReachable(long usedBytes, long minimumReachableBytes, long capBytes) =>
        capBytes <= 0 || usedBytes <= capBytes || minimumReachableBytes <= capBytes;
}

public static class StorageCapPlanner
{
    /// <summary>
    /// Plans a cap pass over the clips the cap can account for: those whose original exists inside
    /// <paramref name="originalsFolder"/> and has a known size (<see cref="ClipMetadata.FileSizeBytes"/>
    /// above 0). Usage is the sum of their originals and exports, so orphan exports, stray files and
    /// clips in older originals folders are neither counted nor removed. The removable clips are the
    /// Flick-owned, non-favorite, non-imported ones not in <paramref name="protectedClipIds"/>.
    /// A pass either gets usage under the cap or removes nothing: when the cap is out of reach
    /// (favorites, imports and protected clips alone exceed it) <see cref="StorageCapPlan.Selected"/> is empty.
    /// </summary>
    public static StorageCapPlan Plan(IEnumerable<ClipMetadata> clips, string originalsFolder, long capBytes,
        Func<string, bool> originalExists, IEnumerable<string>? protectedClipIds = null)
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(originalExists);
        string? root = NormalizeFolder(originalsFolder);
        var excluded = new HashSet<string>(protectedClipIds ?? Array.Empty<string>(), StringComparer.Ordinal);
        var known = root == null ? new List<ClipMetadata>() : clips
            .Where(clip => clip != null && clip.FileSizeBytes > 0 && IsInside(clip.OriginalFilePath, root) &&
                           SafeExists(originalExists, clip.OriginalFilePath))
            .ToList();
        long used = known.Sum(Size);
        var removable = known.Where(clip => IsRemovable(clip) && !excluded.Contains(clip.Id)).ToList();
        long minimum = Math.Max(0, used - removable.Sum(Size));
        bool act = capBytes > 0 && used > capBytes && minimum <= capBytes;
        var selected = act ? SelectForRemoval(removable, used, capBytes) : Array.Empty<ClipMetadata>();
        return new StorageCapPlan(used, minimum, capBytes, selected);
    }

    /// <summary>
    /// The oldest removable clips (Flick-owned, not favorite, not imported, with a known size) until
    /// <paramref name="usedBytes"/> minus their originals and exports is at or under the cap.
    /// </summary>
    public static IReadOnlyList<ClipMetadata> SelectForRemoval(IEnumerable<ClipMetadata> clips, long usedBytes, long capBytes)
    {
        var result = new List<ClipMetadata>();
        long remaining = usedBytes;
        if (remaining <= capBytes) return result;

        foreach (var c in clips.Where(c => IsRemovable(c) && c.FileSizeBytes > 0).OrderBy(c => c.CreatedAt))
        {
            if (remaining <= capBytes) break;
            result.Add(c);
            remaining -= Size(c);
        }
        return result;
    }

    private static bool IsRemovable(ClipMetadata clip) =>
        string.Equals(clip.SourceKind, "Flick", StringComparison.OrdinalIgnoreCase) && !clip.IsFavorite && !clip.IsImported;

    private static long Size(ClipMetadata clip) => Math.Max(0, clip.FileSizeBytes) + Math.Max(0, clip.ExportedFileSizeBytes);

    private static bool SafeExists(Func<string, bool> exists, string path)
    {
        try { return exists(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException) { return false; }
    }

    private static string? NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            if (!Path.IsPathFullyQualified(folder)) return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsInside(string? path, string root)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return false;
            string full = Path.GetFullPath(path.Trim());
            if (Path.EndsInDirectorySeparator(root)) // A drive root ("D:\").
                return full.Length > root.Length && full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            return full.Length > root.Length + 1 &&
                   full.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                   (full[root.Length] == Path.DirectorySeparatorChar || full[root.Length] == Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
