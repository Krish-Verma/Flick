using System.Text.Json;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.Core.GameDetection;

public sealed record GameCapturePlan(AppSettings Settings, CaptureStartOptions SourceOptions)
{
    /// <summary>A transient deep copy; never changes or saves manual preferences.</summary>
    public static GameCapturePlan Create(AppSettings manual, ApprovedGameProfile profile, GameWindowObservation window)
    {
        if (!GameDetectionPolicy.ValidateProfiles([profile], out _) || !profile.Enabled || !window.Eligible ||
            !string.Equals(profile.ExecutablePath.Replace('/', '\\'), window.Process.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An eligible exact approved game window is required.");
        var plan = Bind(manual, window);
        plan.Settings.ReplayDurationSeconds = profile.ReplayDurationSeconds;
        RecordingProfiles.TryApply(profile.QualityPreset, plan.Settings);
        plan.Settings.EnableMicrophone = manual.EnableMicrophone && profile.AllowMicrophone;
        return plan;
    }

    /// <summary>
    /// Zero-setup plan for a game recognised without a profile. The user's
    /// own recording preferences (quality, duration, microphone) apply as-is;
    /// profiles stay optional per-game overrides.
    /// </summary>
    public static GameCapturePlan CreateAutomatic(AppSettings manual, RecognizedGame game, GameWindowObservation window)
    {
        if (game.Source == GameRecognitionSource.ApprovedProfile || !window.Eligible ||
            !string.Equals(game.ExecutablePath, window.Process.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An eligible exact recognised game window is required.");
        return Bind(manual, window);
    }

    private static GameCapturePlan Bind(AppSettings manual, GameWindowObservation window)
    {
        if (LocalClip.Core.Audio.AudioCapturePolicy.IsSeparated(manual) && manual.GameAudioSource is { } audio &&
            !new GameProcessIdentity(audio.ExecutablePath, audio.ProcessId, audio.CreationTime).Matches(window.Process))
            throw new InvalidOperationException("Select this running game's app audio in Settings → Audio before automatic replay. A restarted or different game needs fresh audio consent.");
        var settings = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(manual))!;
        settings.TargetType = "Window"; settings.WindowHwnd = window.Hwnd;
        settings.WindowTitle = window.Title;
        settings.WindowExecutable = window.Process.ExecutablePath[(window.Process.ExecutablePath.LastIndexOf('\\') + 1)..];
        return new(settings, new(ExpectedWindow: new(window.Hwnd, window.Process.Pid, window.Title, settings.WindowExecutable,
            window.Process.ExecutablePath, window.Process.CreationFileTime)));
    }
}
