using System;
using System.Collections.Generic;
using System.Linq;
using LocalClip.Core.Models;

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

    public const string MarkedMomentLabel = "Marked moment";

    /// <summary>
    /// Converts mark-moment timestamps into main's <see cref="ClipMarker"/> list for a
    /// clip saved at <paramref name="saveUtc"/>. Markers outside the clip are dropped,
    /// near-duplicates (within 1 ms) collapse, and when there are more than
    /// <see cref="ClipOrganization.MaxMarkers"/> the ones closest to the save are kept.
    /// The result always passes <see cref="ClipOrganization.ValidateMarkers"/>.
    /// </summary>
    public static List<ClipMarker> ToClipMarkers(IEnumerable<DateTime> markersUtc, DateTime saveUtc, double clipDurationSec)
    {
        var offsets = new List<double>();
        if (!double.IsFinite(clipDurationSec)) return new List<ClipMarker>();
        foreach (double offset in ToClipOffsets(markersUtc, saveUtc, clipDurationSec))
            if (double.IsFinite(offset) && (offsets.Count == 0 || offset - offsets[^1] >= .001))
                offsets.Add(offset);
        return offsets.Skip(Math.Max(0, offsets.Count - ClipOrganization.MaxMarkers))
            .Select(offset => new ClipMarker(offset, MarkedMomentLabel)).ToList();
    }
}

/// <summary>
/// The pending mark-moment timestamps (UTC). Bounded so a held or repeated hotkey
/// can never grow memory; the oldest entries are discarded first. Not thread-safe:
/// the App uses it from the UI thread only.
/// </summary>
public sealed class MarkMomentLog
{
    public const int Capacity = 50;
    private readonly List<DateTime> _markers = new();

    public int Count => _markers.Count;
    public IReadOnlyList<DateTime> Snapshot => _markers.ToArray();

    public void Add(DateTime utc)
    {
        _markers.Add(utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : utc);
        if (_markers.Count > Capacity) _markers.RemoveRange(0, _markers.Count - Capacity);
    }

    /// <summary>
    /// Converts the markers that fall inside a clip saved at <paramref name="saveUtc"/>
    /// and removes every marker recorded at or before the save. Markers recorded after
    /// the save request stay pending for the next clip.
    /// </summary>
    public List<ClipMarker> TakeForClip(DateTime saveUtc, double clipDurationSec)
    {
        var consumed = _markers.Where(marker => marker <= saveUtc).ToList();
        _markers.RemoveAll(marker => marker <= saveUtc);
        return MarkerMath.ToClipMarkers(consumed, saveUtc, clipDurationSec);
    }

    public void Clear() => _markers.Clear();
}
