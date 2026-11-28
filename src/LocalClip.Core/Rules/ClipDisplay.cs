using System;
using System.Globalization;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

public static class ClipDisplay
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");

    private static string Time(DateTime t) => t.ToString("h:mm tt", Culture);

    public static string AutoTitle(string game, DateTime createdLocal)
        => $"{(string.IsNullOrWhiteSpace(game) ? "Clip" : game)} · {Time(createdLocal)}";

    public static string Subtitle(ClipMetadata c)
    {
        if (c.Title == AutoTitle(c.GameName, c.CreatedAt))
        {
            var ts = TimeSpan.FromSeconds(Math.Max(0, c.DurationSeconds));
            string dur = ((int)ts.TotalMinutes).ToString(Culture) + ":" + ts.Seconds.ToString("00", Culture);
            return $"{dur} · {c.Height}p {c.Fps}";
        }

        string label = !string.IsNullOrWhiteSpace(c.GameName) ? c.GameName : c.SourceLabel;
        return $"{label} · {Time(c.CreatedAt)}";
    }
}
