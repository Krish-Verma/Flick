using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalClip.Core.Sound;

/// <summary>One ranked device in Settings → Sound → Device priority. The name shows while it is disconnected.</summary>
public sealed record PreferredSoundDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public SoundFlow Flow { get; set; }
}

/// <summary>
/// Device priority and "Keep Bluetooth headphones in stereo". Both act only when Windows
/// reports a change (a device connecting or disconnecting, or the default output moving),
/// so a device the user picks by hand holds until the next such change.
/// </summary>
public static class SoundPriority
{
    public const int MaximumPerFlow = 8;

    /// <summary>The ranked devices of one flow, in order.</summary>
    public static IReadOnlyList<PreferredSoundDevice> Of(IEnumerable<PreferredSoundDevice>? priorities, SoundFlow flow) =>
        (priorities ?? []).Where(device => device != null && device.Flow == flow && !string.IsNullOrWhiteSpace(device.Id))
            .Take(MaximumPerFlow).ToArray();

    /// <summary>True when the set of connected endpoints differs (something connected or disconnected).</summary>
    public static bool ActiveSetChanged(IEnumerable<SoundEndpoint> before, IEnumerable<SoundEndpoint> after)
    {
        var left = before.Where(endpoint => endpoint.IsActive).Select(endpoint => endpoint.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var right = after.Where(endpoint => endpoint.IsActive).Select(endpoint => endpoint.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return !left.SetEquals(right);
    }

    /// <summary>The highest-ranked connected device of a flow, when it isn't already the default; otherwise null.</summary>
    public static SoundEndpoint? PreferredDefault(IEnumerable<PreferredSoundDevice>? priorities, SoundFlow flow,
        IReadOnlyList<SoundEndpoint> endpoints)
    {
        foreach (var ranked in Of(priorities, flow))
        {
            var match = endpoints.FirstOrDefault(endpoint => endpoint.Flow == flow && endpoint.IsActive &&
                string.Equals(endpoint.Id, ranked.Id, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.IsDefault ? null : match;
        }
        return null;
    }

    /// <summary>
    /// "Keep Bluetooth headphones in stereo": while a Bluetooth output is the default and apps'
    /// default microphone is that headset's (hands-free) mic, the best non-Bluetooth microphone.
    /// Ranked inputs win, then the first by name. Null when nothing needs to change or no other mic exists.
    /// </summary>
    public static SoundEndpoint? StereoMicrophone(IReadOnlyList<SoundEndpoint> endpoints, IEnumerable<PreferredSoundDevice>? priorities)
    {
        var output = endpoints.FirstOrDefault(endpoint => endpoint.Flow == SoundFlow.Output && endpoint.IsActive && endpoint.IsDefault);
        if (output is not { IsBluetooth: true }) return null;
        var inputs = endpoints.Where(endpoint => endpoint.Flow == SoundFlow.Input && endpoint.IsActive).ToList();
        bool headsetMicInUse = inputs.Any(endpoint => endpoint.IsBluetooth && (endpoint.IsDefault || endpoint.IsDefaultCommunications));
        if (!headsetMicInUse) return null;
        var wired = inputs.Where(endpoint => !endpoint.IsBluetooth).ToList();
        if (wired.Count == 0) return null;
        foreach (var ranked in Of(priorities, SoundFlow.Input))
        {
            var match = wired.FirstOrDefault(endpoint => string.Equals(endpoint.Id, ranked.Id, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return wired.OrderBy(endpoint => endpoint.Name, StringComparer.CurrentCultureIgnoreCase).First();
    }

    /// <summary>Adds an endpoint at the bottom of its flow's ranking (no-op when ranked or full).</summary>
    public static List<PreferredSoundDevice> Add(IEnumerable<PreferredSoundDevice>? priorities, SoundEndpoint endpoint)
    {
        var list = Clean(priorities);
        if (list.Any(device => string.Equals(device.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase)) ||
            list.Count(device => device.Flow == endpoint.Flow) >= MaximumPerFlow)
            return list;
        list.Add(new PreferredSoundDevice { Id = endpoint.Id, Name = endpoint.Name, Flow = endpoint.Flow });
        return list;
    }

    public static List<PreferredSoundDevice> Remove(IEnumerable<PreferredSoundDevice>? priorities, string id) =>
        Clean(priorities).Where(device => !string.Equals(device.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Moves a ranked device up (−1) or down (+1) among its own flow; other flows keep their places.</summary>
    public static List<PreferredSoundDevice> Move(IEnumerable<PreferredSoundDevice>? priorities, string id, int direction)
    {
        var list = Clean(priorities);
        int index = list.FindIndex(device => string.Equals(device.Id, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || direction == 0) return list;
        var flow = list[index].Flow;
        int step = Math.Sign(direction);
        for (int other = index + step; other >= 0 && other < list.Count; other += step)
        {
            if (list[other].Flow != flow) continue;
            (list[index], list[other]) = (list[other], list[index]);
            break;
        }
        return list;
    }

    /// <summary>Copies, drops blanks and duplicates, and keeps each flow's bound (the settings file is user-editable).</summary>
    public static List<PreferredSoundDevice> Clean(IEnumerable<PreferredSoundDevice>? priorities)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<SoundFlow, int>();
        var list = new List<PreferredSoundDevice>();
        foreach (var device in priorities ?? [])
        {
            if (device == null || string.IsNullOrWhiteSpace(device.Id) || !seen.Add(device.Id)) continue;
            if (!Enum.IsDefined(device.Flow)) continue;
            counts.TryGetValue(device.Flow, out int count);
            if (count >= MaximumPerFlow) continue;
            counts[device.Flow] = count + 1;
            list.Add(device with { Name = string.IsNullOrWhiteSpace(device.Name) ? "Audio device" : device.Name.Trim() });
        }
        return list;
    }
}
