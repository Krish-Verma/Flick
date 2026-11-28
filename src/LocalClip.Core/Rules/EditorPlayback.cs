using System;
using System.Collections.Generic;
using System.Globalization;

namespace LocalClip.Core.Rules;

/// <summary>
/// Editor transport rules (spec 5.3, feature 14): frame step, J/L jumps, looping inside the
/// trim range, preview speed and the transport clock. Pure, so the WPF player stays thin.
/// </summary>
public static class EditorPlayback
{
    /// <summary>Frame rate assumed when a clip has no known fps (one step = 1/60 s).</summary>
    public const double DefaultFps = 60;
    /// <summary>J and L move the playhead by this many seconds.</summary>
    public const double JumpSeconds = 5;
    /// <summary>
    /// How close to the out point counts as "at the end": the 200 ms player tick can overshoot,
    /// so looping triggers once the playhead is within one tick of the out point.
    /// </summary>
    public const double LoopToleranceSeconds = 0.05;
    public const double DefaultSpeed = 1;
    public static IReadOnlyList<double> PreviewSpeeds { get; } = Array.AsReadOnly(new[] { 0.5, 1d, 2d });

    /// <summary>Length of one frame: 1/fps, or 1/60 s when the fps is unknown or invalid.</summary>
    public static double FrameSeconds(double fps) =>
        double.IsFinite(fps) && fps > 0 ? 1d / fps : 1d / DefaultFps;

    /// <summary>
    /// The position one frame before (direction &lt; 0) or after (direction &gt; 0) the frame that
    /// contains <paramref name="position"/>. Results sit on the frame grid and stay in 0..duration.
    /// </summary>
    public static double StepFrame(double position, int direction, double fps, double duration)
    {
        double max = Bound(duration);
        double frame = FrameSeconds(fps);
        double current = Clamp(position, max);
        // A tiny epsilon keeps a position that is already on a frame boundary on that frame.
        double index = Math.Floor(current / frame + 1e-6);
        double next = (index + Math.Sign(direction)) * frame;
        return Clamp(next, max);
    }

    /// <summary>J/L: move by <paramref name="seconds"/> and stay inside the clip.</summary>
    public static double Jump(double position, double seconds, double duration) =>
        Clamp(Clamp(position, Bound(duration)) + (double.IsFinite(seconds) ? seconds : 0), Bound(duration));

    /// <summary>True when playback has reached the trim out point and should jump back to the in point.</summary>
    public static bool ShouldLoop(double position, double trimStart, double trimEnd)
    {
        if (!double.IsFinite(position) || !double.IsFinite(trimStart) || !double.IsFinite(trimEnd) || trimEnd <= trimStart)
            return false;
        return position >= trimEnd - LoopToleranceSeconds;
    }

    /// <summary>
    /// Where play starts: the current position when it is inside the trim range, otherwise the
    /// in point (pressing play at the out point or outside the selection replays the selection).
    /// </summary>
    public static double PlayFrom(double position, double trimStart, double trimEnd)
    {
        if (!double.IsFinite(trimStart) || !double.IsFinite(trimEnd) || trimEnd <= trimStart)
            return double.IsFinite(position) && position > 0 ? position : 0;
        if (!double.IsFinite(position) || position < trimStart || position >= trimEnd - LoopToleranceSeconds)
            return trimStart;
        return position;
    }

    /// <summary>The trim range as a playable window; an unset end (0) means the whole clip.</summary>
    public static (double Start, double End) LoopRange(double duration, double trimStart, double trimEnd)
    {
        double max = Bound(duration);
        if (max <= 0) return (0, 0);
        double start = Clamp(trimStart, max);
        double end = trimEnd > 0 && double.IsFinite(trimEnd) ? Clamp(trimEnd, max) : max;
        return end > start ? (start, end) : (0, max);
    }

    /// <summary>A supported preview speed, or 1× for anything else.</summary>
    public static double NormalizeSpeed(double speed)
    {
        foreach (double supported in PreviewSpeeds)
            if (Math.Abs(supported - speed) < 1e-9) return supported;
        return DefaultSpeed;
    }

    /// <summary>"0.5×", "1×", "2×".</summary>
    public static string SpeedLabel(double speed) =>
        NormalizeSpeed(speed).ToString("0.##", CultureInfo.InvariantCulture) + "×";

    /// <summary>Transport clock with tenths: "0:12.4", "12:03.0", "1:02:03.4".</summary>
    public static string FormatTime(double seconds)
    {
        double safe = double.IsFinite(seconds) && seconds > 0 ? seconds : 0;
        long tenths = (long)Math.Floor(safe * 10 + 1e-6);
        long whole = tenths / 10;
        long fraction = tenths % 10;
        long hours = whole / 3600, minutes = whole / 60 % 60, secs = whole % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{secs:00}.{fraction}"
            : $"{whole / 60}:{secs:00}.{fraction}";
    }

    private static double Bound(double duration) => double.IsFinite(duration) && duration > 0 ? duration : 0;
    private static double Clamp(double value, double max) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, max) : 0;
}

/// <summary>Text for the editor's drag tile (spec 5.3): "Exporting… 62%", then "Drag to Discord · 18.4 MB".</summary>
public static class DragTileText
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");

    /// <param name="idleTitle">What the tile says when nothing is exporting or ready (main's share state).</param>
    public static string Title(bool exporting, double percent, bool ready, long bytes, string idleTitle)
    {
        if (exporting)
        {
            // The exporter holds progress at 99 until the file is verified.
            int shown = double.IsFinite(percent) ? (int)Math.Clamp(Math.Floor(percent), 0, 99) : 0;
            return $"Exporting… {shown}%";
        }
        if (ready) return bytes > 0 ? "Drag to Discord · " + Megabytes(bytes) : "Drag to Discord";
        return string.IsNullOrWhiteSpace(idleTitle) ? "Export to drag" : idleTitle;
    }

    /// <summary>Decimal megabytes with one decimal, as the shelf's "Ready · 18.4 MB".</summary>
    public static string Megabytes(long bytes) =>
        (Math.Max(0, bytes) / 1_000_000d).ToString("0.0", Culture) + " MB";
}
