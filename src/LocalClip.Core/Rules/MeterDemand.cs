using System;
using System.Collections.Generic;

namespace LocalClip.Core.Rules;

/// <summary>
/// Who wants live audio levels (the status pill, the Audio settings page). The helper's
/// meters are one switch, so callers add or drop a reason and the shell turns the meters
/// on while any reason holds, the window is on screen and replay runs. Two viewers never
/// switch each other off.
/// </summary>
public sealed class MeterDemand
{
    public const string Pill = "pill";
    public const string AudioSettings = "settings-audio";

    private readonly HashSet<string> _reasons = new(StringComparer.Ordinal);

    /// <summary>Adds or drops a reason. Returns true when the set changed.</summary>
    public bool Set(string reason, bool wanted)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return wanted ? _reasons.Add(reason) : _reasons.Remove(reason);
    }

    public bool Has(string reason) => _reasons.Contains(reason);
    public bool Any => _reasons.Count > 0;
    public int Count => _reasons.Count;

    /// <summary>Meters run only for a visible window, live replay (not a recording test) and some reason.</summary>
    public bool ShouldEnable(bool windowPresent, string? captureStatus, bool recordingTest) =>
        Any && windowPresent && !recordingTest && captureStatus is "Buffering" or "Armed";
}
