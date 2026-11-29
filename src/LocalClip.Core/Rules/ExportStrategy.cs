using System;
using System.Collections.Generic;
using System.Linq;

namespace LocalClip.Core.Rules;

/// <summary>Pure rules for the fast share-export paths: encoder choice, stream copy, GPU decode.</summary>
public static class ExportStrategy
{
    public const string Nvenc = "h264_nvenc";
    public const string Amf = "h264_amf";
    public const string Qsv = "h264_qsv";
    public const string X264 = "libx264";

    /// <summary>A stream-copied file whose duration is further than this from the trim was not keyframe-aligned.</summary>
    public const double StreamCopyDurationToleranceSeconds = 0.5;

    private static readonly string[] HardwareOrder = { Nvenc, Amf, Qsv };

    /// <summary>
    /// Maps the capture host's OBS encoder ID (Ipc/CaptureEncodingProfile.EncoderId, e.g.
    /// obs_nvenc_h264_tex, jim_nvenc, h264_texture_amf, obs_qsv11_v2, obs_x264) to an FFmpeg encoder.
    /// Null when unknown.
    /// </summary>
    public static string? MapCaptureEncoder(string? captureEncoderId)
    {
        if (string.IsNullOrWhiteSpace(captureEncoderId)) return null;
        string id = captureEncoderId.Trim();
        if (id.Contains("nvenc", StringComparison.OrdinalIgnoreCase)) return Nvenc;
        if (id.Contains("amf", StringComparison.OrdinalIgnoreCase)) return Amf;
        if (id.Contains("qsv", StringComparison.OrdinalIgnoreCase)) return Qsv;
        if (id.Contains("x264", StringComparison.OrdinalIgnoreCase)) return X264;
        return null;
    }

    /// <summary>
    /// The capture host's own encoder when known and not failed this session; otherwise
    /// NVENC, AMF, QSV in that order, skipping failures, ending at libx264.
    /// </summary>
    public static string ChooseEncoder(string? captureEncoderId, IReadOnlyCollection<string> failedThisSession)
    {
        bool Failed(string encoder) =>
            failedThisSession.Any(f => string.Equals(f, encoder, StringComparison.OrdinalIgnoreCase));

        string? mapped = MapCaptureEncoder(captureEncoderId);
        if (mapped is not null && !Failed(mapped)) return mapped;
        foreach (string encoder in HardwareOrder)
            if (!Failed(encoder)) return encoder;
        return X264;
    }

    /// <summary>
    /// True when the source video is H.264 and its proportional size for the trim fits in
    /// 95% of the cap, so the video can be copied and only the audio mix re-encoded.
    /// </summary>
    public static bool CanStreamCopy(string sourceVideoCodec, double trimmedSec, double sourceSec,
        long sourceBytes, int targetMb)
    {
        if (!string.Equals(sourceVideoCodec, "h264", StringComparison.OrdinalIgnoreCase)) return false;
        if (!double.IsFinite(trimmedSec) || !double.IsFinite(sourceSec) ||
            trimmedSec <= 0 || sourceSec <= 0 || sourceBytes <= 0 || targetMb <= 0) return false;
        double estimated = sourceBytes * Math.Min(trimmedSec, sourceSec) / sourceSec;
        long budget = BitrateBudgetCalculator.TargetMbToBytes(targetMb) * 95 / 100;
        return estimated <= budget;
    }

    /// <summary>
    /// Copied video must play in Discord/browsers as-is: 8-bit 4:2:0 and even dimensions.
    /// Unknown pixel formats are treated as unsafe.
    /// </summary>
    public static bool IsShareSafeVideo(string? pixelFormat, int width, int height) =>
        (string.Equals(pixelFormat, "yuv420p", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(pixelFormat, "yuvj420p", StringComparison.OrdinalIgnoreCase)) &&
        width > 0 && height > 0 && width % 2 == 0 && height % 2 == 0;

    /// <summary>GPU decode arguments to pair with a hardware encoder; empty for libx264.</summary>
    public static string HwDecodeArgs(string encoder) => encoder switch
    {
        Nvenc => "-hwaccel cuda",
        Amf or Qsv => "-hwaccel d3d11va",
        _ => ""
    };

    public static bool IsHardware(string encoder) => HardwareOrder.Contains(encoder);

    private static readonly string[] EncoderInitMarkers =
    {
        "Cannot load", "No capable devices", "OpenEncodeSessionEx", "Error while opening encoder",
        "Could not open encoder", "No NVENC capable", "DLL", "MFX session"
    };

    // FFmpeg's messages when the -hwaccel decode device itself cannot be created or initialised.
    private static readonly string[] GpuDecodeSetupMarkers =
    {
        "hwaccel requested", "cannot be initialized", "Device creation failed", "Device setup failed",
        "Failed setup for format", "hwaccel initialisation returned error", "Failed to create Direct3D device"
    };

    private static readonly string[] EncoderLineMarkers = { Nvenc, Amf, Qsv, "encoder" };

    /// <summary>
    /// True when FFmpeg's stderr shows the encoder itself could not start (missing GPU, driver
    /// or runtime), as opposed to a problem with the input or filters. Only such failures mark
    /// an encoder failed for the session. "not supported" counts only on an encoder's line.
    /// </summary>
    public static bool IsEncoderInitFailure(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return false;
        foreach (string marker in EncoderInitMarkers)
            if (stderr.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string line in stderr.Split('\n'))
        {
            if (line.Contains("not supported", StringComparison.OrdinalIgnoreCase) &&
                EncoderLineMarkers.Any(m => line.Contains(m, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when FFmpeg's stderr shows the GPU decode device (the -hwaccel half of a hardware
    /// attempt) could not be set up. Encoders that share that device skip GPU decode for the
    /// rest of the export instead of paying one failed launch each.
    /// </summary>
    public static bool IsGpuDecodeSetupFailure(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return false;
        foreach (string marker in GpuDecodeSetupMarkers)
            if (stderr.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// What to do after a hardware encode attempt fails. An encoder-init error means the encoder
    /// (or its driver) cannot start at all, so it is marked failed for the session and the
    /// no-GPU-decode retry is skipped: it would fail the same way, and on a PC without that GPU
    /// it is a wasted FFmpeg launch per encoder. Any other failure with GPU decode retries once
    /// without it; any other failure without GPU decode skips the encoder for this export only.
    /// </summary>
    public static HardwareFailureAction ClassifyHardwareFailure(string? stderr, bool usedGpuDecode) =>
        IsEncoderInitFailure(stderr) ? HardwareFailureAction.MarkEncoderFailed
        : usedGpuDecode ? HardwareFailureAction.RetryWithoutGpuDecode
        : HardwareFailureAction.SkipEncoderForThisExport;

    /// <summary>
    /// True when a stream-copied file may be shared: under the cap and within
    /// <see cref="StreamCopyDurationToleranceSeconds"/> of the trim. A copy that starts before
    /// the trim (the trim start is not on a keyframe) carries the extra video and runs long.
    /// </summary>
    public static bool IsAcceptableStreamCopy(long copiedBytes, long capBytes, double copiedSeconds,
        double requestedSeconds) =>
        copiedBytes > 0 && copiedBytes <= capBytes &&
        double.IsFinite(copiedSeconds) && double.IsFinite(requestedSeconds) &&
        Math.Abs(copiedSeconds - requestedSeconds) <= StreamCopyDurationToleranceSeconds;

    /// <summary>Encoder-specific FFmpeg options (rate control and speed).</summary>
    public static string[] EncoderOptions(string encoder) => encoder switch
    {
        Nvenc => new[] { "-preset", "p4", "-tune", "hq" },
        Amf => new[] { "-quality", "balanced", "-rc", "vbr_peak" },
        Qsv => new[] { "-preset", "medium" },
        _ => new[] { "-preset", "fast", "-threads", "4" }
    };

    /// <summary>Pixel format fed to the encoder. QSV wants NV12; the others take yuv420p.</summary>
    public static string EncoderPixelFormat(string encoder) => encoder == Qsv ? "nv12" : "yuv420p";

    public static string DisplayName(string encoder) => encoder switch
    {
        Nvenc => "NVIDIA hardware",
        Amf => "AMD hardware",
        Qsv => "Intel hardware",
        _ => "CPU compatibility"
    };
}

/// <summary>Next step after a failed hardware encode attempt (<see cref="ExportStrategy.ClassifyHardwareFailure"/>).</summary>
public enum HardwareFailureAction
{
    /// <summary>The encoder cannot start on this PC: remember it for the session and move on.</summary>
    MarkEncoderFailed,
    /// <summary>GPU decode may be the culprit: retry the same encoder once without it.</summary>
    RetryWithoutGpuDecode,
    /// <summary>Unclassified failure without GPU decode: skip the encoder for this export only.</summary>
    SkipEncoderForThisExport
}

/// <summary>
/// FFmpeg encoders that failed to run. <see cref="Session"/> lives for the app session so a
/// missing hardware encoder costs one failed attempt, not one per export.
/// </summary>
public sealed class EncoderFailureSet
{
    public static EncoderFailureSet Session { get; } = new();

    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public void Add(string encoder) { lock (_gate) _failed.Add(encoder); }
    public bool Contains(string encoder) { lock (_gate) return _failed.Contains(encoder); }
    public void Remove(string encoder) { lock (_gate) _failed.Remove(encoder); }
    public IReadOnlyCollection<string> Snapshot() { lock (_gate) return _failed.ToArray(); }
    public void Clear() { lock (_gate) _failed.Clear(); }
}
