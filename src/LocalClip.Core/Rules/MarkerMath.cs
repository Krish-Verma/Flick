using System;
using System.Collections.Generic;

namespace LocalClip.Core.Rules;

public static class MarkerMath
{
    /// <summary>
    /// Converts marker timestamps to offsets inside a saved clip that ends at
    /// <paramref name="saveUtc"/>. Offset = duration - (save - marker); anything
    /// outside [0, duration] is dropped. Result is sorted ascending.
    /// </summary>
    public static List<double> ToClipOffsets(IEnumerable<DateTime> markersUtc, DateTime saveUtc, double clipDurationSec)
    {
        var result = new List<double>();
        if (markersUtc == null || clipDurationSec <= 0) return result;
        foreach (var m in markersUtc)
        {
            double offset = clipDurationSec - (saveUtc - m).TotalSeconds;
            if (offset >= 0 && offset <= clipDurationSec) result.Add(offset);
        }
        result.Sort();
        return result;
    }
}
