using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalClip.Core.Sound;

public enum SoundFlow { Output, Input }

/// <summary>Windows endpoint states (DEVICE_STATE_*). Unplugged is how a paired, disconnected Bluetooth headset shows.</summary>
[Flags]
public enum SoundDeviceState : uint { Active = 0x1, Disabled = 0x2, NotPresent = 0x4, Unplugged = 0x8 }

/// <summary>
/// One Windows audio endpoint. <see cref="Name"/> is the endpoint ("Headphones (AirPods Pro)"),
/// <see cref="DeviceName"/> the physical device ("AirPods Pro"). Endpoints of one physical device
/// share <see cref="ContainerId"/>.
/// </summary>
public sealed record SoundEndpoint(
    string Id,
    string Name,
    string DeviceName,
    SoundFlow Flow,
    SoundDeviceState State,
    bool IsBluetooth,
    string ContainerId,
    bool IsDefault,
    bool IsDefaultCommunications)
{
    public bool IsActive => State == SoundDeviceState.Active;
}

/// <summary>A paired Bluetooth audio device: every endpoint Windows made for it (stereo, hands-free, mic).</summary>
public sealed record BluetoothAudioDevice(string ContainerId, string Name, bool IsConnected, IReadOnlyList<string> EndpointIds);

/// <summary>An app playing (or able to play) sound, merged across its audio sessions.</summary>
public sealed record AudioAppSession(int ProcessId, string Name, float Volume, bool Muted, bool IsSystemSounds);

/// <summary>Level and mute of an endpoint (0–1).</summary>
public readonly record struct EndpointLevel(float Volume, bool Muted);

/// <summary>Outcome of a sound action, with a short message for the row or panel.</summary>
public sealed record SoundResult(bool Succeeded, string Message)
{
    public static SoundResult Ok(string message = "") => new(true, message);
    public static SoundResult Fail(string message) => new(false, message);
}

/// <summary>Pure rules over endpoint lists, kept apart from COM so they can be tested anywhere.</summary>
public static class SoundDeviceModel
{
    /// <summary>
    /// Groups Bluetooth endpoints by physical device. A device is connected when any of its
    /// endpoints is active. Sorted connected first, then by name.
    /// </summary>
    public static IReadOnlyList<BluetoothAudioDevice> GroupBluetooth(IEnumerable<SoundEndpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints
            .Where(endpoint => endpoint.IsBluetooth && endpoint.State is SoundDeviceState.Active or SoundDeviceState.Unplugged)
            .GroupBy(endpoint => string.IsNullOrWhiteSpace(endpoint.ContainerId) ? endpoint.Id : endpoint.ContainerId,
                StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var members = group.ToList();
                string name = members.Select(member => member.DeviceName).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                    ?? StripRole(members[0].Name);
                return new BluetoothAudioDevice(group.Key, name.Trim(), members.Any(member => member.IsActive),
                    members.Select(member => member.Id).ToArray());
            })
            .OrderByDescending(device => device.IsConnected)
            .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>Active endpoints of one flow, default first, then by name: the order the panel and pages list them.</summary>
    public static IReadOnlyList<SoundEndpoint> ActiveOf(IEnumerable<SoundEndpoint> endpoints, SoundFlow flow) =>
        endpoints.Where(endpoint => endpoint.Flow == flow && endpoint.IsActive)
            .OrderBy(endpoint => endpoint.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

    /// <summary>
    /// The output the "Switch output" shortcut moves to: the next active output after the
    /// current default, by name, wrapping around. Null with fewer than two outputs.
    /// </summary>
    public static SoundEndpoint? NextOutput(IEnumerable<SoundEndpoint> endpoints)
    {
        var outputs = ActiveOf(endpoints, SoundFlow.Output);
        if (outputs.Count < 2) return null;
        int current = -1;
        for (int i = 0; i < outputs.Count; i++) if (outputs[i].IsDefault) { current = i; break; }
        return outputs[(current + 1) % outputs.Count];
    }

    /// <summary>"Headphones (AirPods Pro)" → "AirPods Pro"; names without a role stay as they are.</summary>
    public static string StripRole(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Audio device";
        int open = name.IndexOf('(');
        int close = name.LastIndexOf(')');
        return open >= 0 && close > open + 1 ? name[(open + 1)..close].Trim() : name.Trim();
    }

    /// <summary>The target for "Mute microphone": unmute only when every active input is muted now.</summary>
    public static bool MicMuteTarget(IEnumerable<bool> activeInputMuted)
    {
        var states = activeInputMuted.ToList();
        return states.Count == 0 || !states.All(muted => muted);
    }

    /// <summary>Whole percent for a 0–1 level, clamped.</summary>
    public static int Percent(float level) => (int)Math.Round(Math.Clamp(level, 0f, 1f) * 100f);

    /// <summary>
    /// Merges per-session levels into one row per process. The quietest volume and "all muted"
    /// win so the row never claims the app is louder than any of its streams.
    /// </summary>
    public static IReadOnlyList<AudioAppSession> MergeSessions(IEnumerable<AudioAppSession> sessions) =>
        sessions.GroupBy(session => session.IsSystemSounds ? -1 : session.ProcessId)
            .Select(group => group.First() with
            {
                Volume = group.Min(session => session.Volume),
                Muted = group.All(session => session.Muted)
            })
            .OrderByDescending(session => session.IsSystemSounds)
            .ThenBy(session => session.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
}
