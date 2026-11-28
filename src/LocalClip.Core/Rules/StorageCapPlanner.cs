using System;
using System.Collections.Generic;
using System.Linq;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

public static class StorageCapPlanner
{
    public static IReadOnlyList<ClipMetadata> SelectForRemoval(IEnumerable<ClipMetadata> clips, long usedBytes, long capBytes)
    {
        var result = new List<ClipMetadata>();
        long remaining = usedBytes;
        if (remaining <= capBytes) return result;

        foreach (var c in clips
                     .Where(c => string.Equals(c.SourceKind, "Flick", StringComparison.OrdinalIgnoreCase) && !c.IsFavorite && !c.IsImported)
                     .OrderBy(c => c.CreatedAt))
        {
            if (remaining <= capBytes) break;
            result.Add(c);
            remaining -= Math.Max(0, c.FileSizeBytes) + Math.Max(0, c.ExportedFileSizeBytes);
        }
        return result;
    }
}
