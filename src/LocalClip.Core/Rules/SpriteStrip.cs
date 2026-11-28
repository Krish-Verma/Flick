using System;
using System.Collections.Generic;
using System.Globalization;

namespace LocalClip.Core.Rules;

/// <summary>
/// Hover-scrub sprite strips (spec 5.2, 6.5): ten 160x90 frames side by side in one
/// JPEG, made by one BelowNormal FFmpeg run while Flick is idle. Decoding only key
/// frames keeps a strip to a few hundred milliseconds of CPU for a 30 s clip.
/// </summary>
public static class SpriteStrip
{
    public const int FrameCount = 10;
    public const int FrameWidth = 160;
    public const int FrameHeight = 90;
    public const int StripWidth = FrameCount * FrameWidth;

    /// <summary>The frame under the pointer: x across a thumbnail of <paramref name="width"/>, clamped to the strip.</summary>
    public static int FrameIndex(double x, double width, int frames = FrameCount)
    {
        if (frames <= 0) throw new ArgumentOutOfRangeException(nameof(frames));
        if (!double.IsFinite(x) || !double.IsFinite(width) || width <= 0) return 0;
        int index = (int)Math.Floor(x / width * frames);
        return Math.Clamp(index, 0, frames - 1);
    }

    /// <summary>Left edge of a frame as a fraction of the strip width (an ImageBrush viewbox X).</summary>
    public static double ViewboxX(int index, int frames = FrameCount)
    {
        if (frames <= 0) throw new ArgumentOutOfRangeException(nameof(frames));
        return Math.Clamp(index, 0, frames - 1) / (double)frames;
    }

    /// <summary>
    /// FFmpeg arguments for one strip: key frames only, resampled to <see cref="FrameCount"/>
    /// frames over the clip, letterboxed to 160x90 and tiled 10x1. No audio, one thread.
    /// </summary>
    public static IReadOnlyList<string> FfmpegArguments(string input, string output, double durationSeconds)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("An input video is required.", nameof(input));
        if (string.IsNullOrWhiteSpace(output)) throw new ArgumentException("An output path is required.", nameof(output));
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds), "A sprite strip needs a known duration.");
        string rate = (FrameCount / durationSeconds).ToString("0.######", CultureInfo.InvariantCulture);
        string filter = $"fps={rate},scale={FrameWidth}:{FrameHeight}:force_original_aspect_ratio=decrease:flags=fast_bilinear," +
                        $"pad={FrameWidth}:{FrameHeight}:(ow-iw)/2:(oh-ih)/2:color=black,tile={FrameCount}x1";
        return new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostats", "-y",
            "-skip_frame", "nokey", "-i", input,
            "-an", "-sn", "-dn", "-threads", "1",
            "-vf", filter,
            "-frames:v", "1", "-q:v", "5", output
        };
    }
}
