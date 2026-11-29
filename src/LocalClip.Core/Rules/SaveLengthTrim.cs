using System;

namespace LocalClip.Core.Rules;

/// <summary>
/// Extra save-length shortcuts ("Save last 15 s") still save the whole buffer, then
/// set a non-destructive trim to the last N seconds of the registered clip.
/// </summary>
public static class SaveLengthTrim
{
    public const int MinSeconds = 5;
    public const int MaxSeconds = 120;

    public static bool IsValidLength(int seconds) => seconds is >= MinSeconds and <= MaxSeconds;

    /// <summary>
    /// The trim for the last <paramref name="lastSeconds"/> of a clip. A request at least
    /// as long as the clip (or an unusable value) keeps the whole clip: (0, duration).
    /// </summary>
    public static (double Start, double End) ForLastSeconds(double clipDurationSec, int lastSeconds)
    {
        if (!double.IsFinite(clipDurationSec) || clipDurationSec <= 0) return (0, 0);
        if (lastSeconds <= 0 || lastSeconds >= clipDurationSec) return (0, clipDurationSec);
        return (clipDurationSec - lastSeconds, clipDurationSec);
    }

    /// <summary>Whether <see cref="ForLastSeconds"/> changes anything for this clip.</summary>
    public static bool Trims(double clipDurationSec, int lastSeconds) =>
        ForLastSeconds(clipDurationSec, lastSeconds).Start > 0;
}
