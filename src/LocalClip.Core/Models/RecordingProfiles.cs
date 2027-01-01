using System;

namespace LocalClip.Core.Models;

/// <summary>Requested quality profiles; encoder selection and CPU compatibility are independent preferences.</summary>
public static class RecordingProfiles
{
    public const string Light = "Light";
    public const string Balanced = "Balanced";
    public const string Smooth = "Smooth";

    public static bool TryApply(string preset, AppSettings settings)
    {
        (int width, int height, int fps, int kbps) profile = preset switch
        {
            Light => (1280, 720, 30, 6000),
            Balanced => (1920, 1080, 30, 15000),
            Smooth => (1920, 1080, 60, 20000),
            _ => default
        };
        if (profile.width == 0) return false;
        settings.QualityPreset = preset;
        settings.VideoWidth = profile.width;
        settings.VideoHeight = profile.height;
        settings.VideoFps = profile.fps;
        settings.VideoBitrateKbps = profile.kbps;
        return true;
    }

    public static string Identify(AppSettings settings)
    {
        if (settings.VideoWidth == 1280 && settings.VideoHeight == 720 &&
            settings.VideoFps == 30 && settings.VideoBitrateKbps == 6000) return Light;
        if (settings.VideoWidth == 1920 && settings.VideoHeight == 1080 &&
            settings.VideoFps == 60 && settings.VideoBitrateKbps == 20000) return Smooth;
        return Balanced;
    }

    // Estimate compressed packet usage, not total process RAM. Use warning only.
    public static long EstimatedReplayBytes(int durationSeconds, int videoBitrateKbps, bool microphone, int processAudioTracks = 0)
    {
        // combined, system, optional mic, plus one 128 kbps track per separated app (Game/Voice)
        int audioKbps = (microphone ? 384 : 256) + 128 * Math.Max(0, processAudioTracks);
        return (long)Math.Ceiling((videoBitrateKbps + audioKbps) * 1000d / 8d * durationSeconds * 1.15d);
    }

    public const int MinVideoBitrateKbps = 100;
    public const int MaxVideoBitrateKbps = 50_000;
    public const int MinAutoReplayBufferMb = 256;
    public const int MaxAutoReplayBufferMb = 1024;
    public const long MinHostMemorySafetyLimitBytes = 768L * 1024 * 1024;
    public const long HostMemoryHeadroomBytes = 512L * 1024 * 1024;
    public const long MaxHostMemorySafetyLimitBytes = 1536L * 1024 * 1024;

    /// <summary>Helper packet budget: the replay estimate plus 25% headroom, 256 MiB to 1 GiB.</summary>
    public static int AutoReplayBufferMegabytes(int durationSeconds, int videoBitrateKbps, bool microphone, int processAudioTracks = 0)
    {
        double estimateMib = EstimatedReplayBytes(durationSeconds, videoBitrateKbps, microphone, processAudioTracks) / 1_048_576d;
        return (int)Math.Clamp(Math.Ceiling(estimateMib * 1.25d), MinAutoReplayBufferMb, MaxAutoReplayBufferMb);
    }

    /// <summary>
    /// Runtime private-bytes safety ceiling for the native capture helper: scales above the
    /// configured replay packet budget plus OBS/D3D11/encoder headroom, clamped to 768..1536 MiB.
    /// </summary>
    public static long HostMemorySafetyLimitBytes(int bufferMegabytes)
    {
        long configuredBytes = Math.Max(0L, bufferMegabytes) * 1_048_576L;
        return Math.Clamp(configuredBytes + HostMemoryHeadroomBytes, MinHostMemorySafetyLimitBytes, MaxHostMemorySafetyLimitBytes);
    }

    public static long HostMemorySafetyLimitBytes(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        int processAudioTracks = LocalClip.Core.Audio.AudioCapturePolicy.IsSeparated(settings)
            ? (settings.GameAudioSource != null ? 1 : 0) + (settings.VoiceAudioSource != null ? 1 : 0) : 0;
        int bufferMb = AutoReplayBufferMegabytes(
            settings.ReplayDurationSeconds, settings.VideoBitrateKbps, settings.EnableMicrophone, processAudioTracks);
        return HostMemorySafetyLimitBytes(bufferMb);
    }
}
