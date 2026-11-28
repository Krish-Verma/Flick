using System;
using System.Threading;

namespace LocalClip.Core.Rules;

/// <summary>Timeout helpers for ffmpeg/ffprobe worker processes.</summary>
public static class ProcessTimeout
{
    /// <summary>
    /// True only when the caller's own token requested the cancellation. An
    /// internal timeout also raises OperationCanceledException, but must be
    /// reported as "timed out", not as a user cancellation.
    /// </summary>
    public static bool IsCallerCancellation(OperationCanceledException ex, CancellationToken caller) =>
        caller.IsCancellationRequested;

    /// <summary>Timeout scaled to media length: clamp(seconds * ratio, floor, ceiling).</summary>
    public static TimeSpan ForMedia(double mediaSeconds, TimeSpan floor, double secondsPerMediaSecond,
        TimeSpan ceiling)
    {
        double media = double.IsFinite(mediaSeconds) ? Math.Max(0d, mediaSeconds) : 0d;
        double ratio = double.IsFinite(secondsPerMediaSecond) ? Math.Max(0d, secondsPerMediaSecond) : 0d;
        double scaled = Math.Min(media * ratio, ceiling.TotalSeconds);
        var value = TimeSpan.FromSeconds(scaled);
        if (value < floor) value = floor;
        if (value > ceiling) value = ceiling;
        return value;
    }
}
