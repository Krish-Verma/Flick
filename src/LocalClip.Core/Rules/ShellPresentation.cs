using System;
using System.Globalization;

namespace LocalClip.Core.Rules;

/// <summary>Title-bar decisions for the shell (spec 5.1): horizon band fill, pill caption and first run.</summary>
public static class ShellPresentation
{
    /// <summary>
    /// Horizon band fill: empty when replay is off, the buffer's fill while it builds, and
    /// full once replay is ready ("stays full while armed").
    /// </summary>
    public static double BufferFill(string captureStatus, double bufferedSeconds, double maximumSeconds)
    {
        switch (captureStatus)
        {
            case "Armed":
                return 1;
            case "Buffering":
                if (!double.IsFinite(bufferedSeconds) || !double.IsFinite(maximumSeconds) || maximumSeconds <= 0) return 0;
                return Math.Clamp(bufferedSeconds / maximumSeconds, 0, 1);
            default:
                return 0;
        }
    }

    /// <summary>"· 0:30" after the pill text while replay runs; empty otherwise.</summary>
    public static string ReplayLengthCaption(string captureStatus, int replaySeconds)
    {
        if (captureStatus is not ("Armed" or "Buffering") || replaySeconds <= 0) return "";
        return "· " + ClipDisplay.Duration(replaySeconds);
    }

    /// <summary>The first-run card shows until setup is confirmed or the first clip exists.</summary>
    public static bool ShowFirstRun(bool hasCompletedFirstRun, bool libraryHasClips) =>
        !hasCompletedFirstRun && !libraryHasClips;

    /// <summary>"Flick keeps the last 30 seconds ready…", "…the last minute…", "…the last 2 minutes…".</summary>
    public static string FirstRunLede(int replaySeconds) =>
        $"Flick keeps {ReplayLengthPhrase(replaySeconds)} ready. Press your shortcut and it's saved.";

    /// <summary>"the last 30 seconds", "the last minute", "the last 2 minutes", "the last 90 seconds".</summary>
    public static string ReplayLengthPhrase(int replaySeconds)
    {
        if (replaySeconds == 60) return "the last minute";
        if (replaySeconds > 60 && replaySeconds % 60 == 0)
            return "the last " + (replaySeconds / 60).ToString(CultureInfo.InvariantCulture) + " minutes";
        return "the last " + replaySeconds.ToString(CultureInfo.InvariantCulture) + " seconds";
    }

    /// <summary>
    /// Pill meter bar fill from a peak level in dBFS: -60 dB or quieter (or no signal) is empty,
    /// 0 dB is full, linear in dB between.
    /// </summary>
    public static double MeterFill(float peakDb)
    {
        if (!float.IsFinite(peakDb)) return 0;
        return Math.Clamp((peakDb + 60d) / 60d, 0, 1);
    }
}
