using System.Text.Json;
using LocalClip.Core.Models;

namespace LocalClip.Core.Audio;

/// <summary>A frozen process instance. A PID alone is never a durable identity.</summary>
public sealed record AudioProcessIdentity(uint ProcessId, ulong CreationTime, string ExecutablePath, string DisplayName)
{
    public bool IsComplete => ProcessId > 0 && CreationTime > 0 &&
        !string.IsNullOrWhiteSpace(ExecutablePath) && ExecutablePath.Length <= 32768;
    public static AudioProcessIdentity FromWindow(TargetWindow window) =>
        new(window.Pid, window.ProcessCreationFileTime, window.ExecutablePath, window.DisplayName);
    public string DisplayLabel => $"{DisplayName} · app process tree";
}

public sealed record AudioSourceStatus(string Kind, string State, uint ProcessId, bool SignalObserved);
public sealed record CaptureAudioStatus(string RequestedMode, string ActualMode, IReadOnlyList<AudioSourceStatus> Sources)
{
    public string Summary => Sources.Count == 0 ? "Audio off" : string.Join(" · ", Sources.Select(source =>
        source.Kind is "Game" or "Voice"
            ? $"{source.Kind}: {source.State.ToLowerInvariant()} · {(source.SignalObserved ? "sound observed" : "no sound observed yet")}"
            : $"{source.Kind}: {source.State.ToLowerInvariant()}"));
    public static CaptureAudioStatus? Parse(JsonElement data)
    {
        if (!data.TryGetProperty("audio_mode_actual", out var actual) || actual.ValueKind != JsonValueKind.String) return null;
        if (actual.GetString() is not ("Separated" or "SystemFallback" or "NoSystemAudio")) throw new InvalidDataException("Unknown audio routing status.");
        var sources = new List<AudioSourceStatus>();
        if (data.TryGetProperty("audio_sources", out var values))
        {
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > 4) throw new InvalidDataException("Invalid audio sources.");
            foreach (var item in values.EnumerateArray())
            {
                string kind = item.GetProperty("kind").GetString() ?? "";
                if (kind is not ("Game" or "Voice" or "System" or "Microphone") || sources.Any(source => source.Kind == kind)) throw new InvalidDataException("Invalid audio source kind.");
                string state = item.GetProperty("state").GetString() ?? "";
                if (state is not ("Attached" or "Lost" or "Device loopback" or "Input device")) throw new InvalidDataException("Invalid audio source state.");
                sources.Add(new(kind, state, item.TryGetProperty("process_id", out var pid) ? pid.GetUInt32() : 0,
                    item.TryGetProperty("signal_observed", out var signal) && signal.GetBoolean()));
            }
        }
        return new(data.TryGetProperty("audio_mode_requested", out var requested) ? requested.GetString() ?? "" : "", actual.GetString()!, sources.AsReadOnly());
    }
}

public static class AudioCapturePolicy
{
    public static bool IsSeparated(AppSettings settings) => string.Equals(settings.AudioMode, "Separated", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Automatic game audio for one replay session. Changes only the given
    /// transient settings copy, never persisted preferences. Applies when the user
    /// has not chosen a different Game source: System Audio, Separated with an
    /// empty Game role, or a Game source that is already this exact process.
    /// A different explicit Game source wins (returns false). Switching from
    /// System Audio, <paramref name="voice"/> (a running voice-chat app) keeps
    /// voice chat on its own track; without one, a stale Voice identity is cleared.
    /// Returns true when the copy records the recognised process on the Game track.
    /// </summary>
    public static bool TryApplyAutomaticGameAudio(AppSettings transient, AudioProcessIdentity? game, bool separateAutomatically,
        AudioProcessIdentity? voice = null)
    {
        if (!separateAutomatically || game is not { IsComplete: true }) return false;
        bool separated = IsSeparated(transient);
        if (separated && transient.GameAudioSource is { } chosen && !SameProcess(chosen, game)) return false;
        if (voice is { IsComplete: true } && voice.ProcessId != game.ProcessId) transient.VoiceAudioSource = voice;
        else if (!separated) transient.VoiceAudioSource = null;
        if (transient.VoiceAudioSource?.ProcessId == game.ProcessId) return false;
        transient.AudioMode = "Separated";
        transient.GameAudioSource = game;
        return true;
    }

    private static bool SameProcess(AudioProcessIdentity a, AudioProcessIdentity b) =>
        a.ProcessId == b.ProcessId && a.CreationTime == b.CreationTime &&
        string.Equals(a.ExecutablePath, b.ExecutablePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a start failure came from per-process audio (unsupported, a
    /// source that failed to attach, overlapping or incomplete identities), so an
    /// automatic session may retry with the user's own audio configuration.
    /// </summary>
    public static bool IsAudioStartFailure(string? message) =>
        !string.IsNullOrWhiteSpace(message) && AudioFailureMarkers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] AudioFailureMarkers =
    [
        "app audio", "Game Audio could not attach", "Voice Audio could not attach", "audio process trees overlap",
        "different app process trees", "app audio source", "available app audio source",
    ];

    public static void Validate(AppSettings settings)
    {
        if (!IsSeparated(settings) && !string.Equals(settings.AudioMode, "SystemFallback", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose System Audio or Separate App Audio in Settings.");
        if (!IsSeparated(settings)) return;
        if (settings.GameAudioSource == null && settings.VoiceAudioSource == null)
            throw new ArgumentException("Select at least one Game or Voice app audio source in Settings.");
        foreach (var source in new[] { settings.GameAudioSource, settings.VoiceAudioSource })
            if (source != null && !source.IsComplete) throw new ArgumentException("Refresh and select an available app audio source.");
        if (settings.GameAudioSource != null && settings.VoiceAudioSource?.ProcessId == settings.GameAudioSource.ProcessId)
            throw new ArgumentException("Game and Voice must use different app process trees.");
    }
}
