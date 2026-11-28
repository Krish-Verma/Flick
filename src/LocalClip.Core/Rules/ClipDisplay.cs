using System;
using System.Globalization;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

/// <summary>
/// Shelf card text. Titles are created at save time by main's <see cref="ClipTitleRules"/>
/// ("Valorant · Nov 28, 9:41 PM"); the shelf already groups by day, so an automatic title
/// is shown without the date ("Valorant · 9:41 PM") and its caption shows length and size.
/// A title the user typed is shown as is, with "Game · time" underneath.
/// </summary>
public static class ClipDisplay
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");

    private static string Time(DateTime t) => t.ToString("h:mm tt", Culture);

    public static string AutoTitle(string game, DateTime createdLocal)
        => $"{(string.IsNullOrWhiteSpace(game) ? "Clip" : game)} · {Time(createdLocal)}";

    /// <summary>
    /// True when the clip still has a title Flick generated: the shelf's own
    /// <see cref="AutoTitle"/>, or main's <see cref="ClipTitleRules.Create"/> title for the
    /// capture source or the detected game (in <paramref name="culture"/>, the culture the
    /// title was created in; current culture by default). Imported clips keep their file names.
    /// </summary>
    public static bool IsAutoTitled(ClipMetadata c, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(c);
        string title = c.DisplayTitle;
        if (title == AutoTitle(c.GameName, c.CreatedAt)) return true;
        if (c.IsImported) return false;
        culture ??= CultureInfo.CurrentCulture;
        if (title == ClipTitleRules.Create(c.TargetName, c.CreatedAt, culture)) return true;
        return !string.IsNullOrWhiteSpace(c.GameName) && title == ClipTitleRules.Create(c.GameName, c.CreatedAt, culture);
    }

    /// <summary>Card title: an automatic title loses its date (the day header carries it).</summary>
    public static string CardTitle(ClipMetadata c, CultureInfo? culture = null)
    {
        if (!IsAutoTitled(c, culture)) return c.DisplayTitle;
        string label = !string.IsNullOrWhiteSpace(c.GameName) ? c.GameName : ClipTitleRules.CleanSource(c.TargetName);
        return AutoTitle(label, c.CreatedAt);
    }

    /// <summary>The caption under a card title.</summary>
    public static string Subtitle(ClipMetadata c, CultureInfo? culture = null)
    {
        if (IsAutoTitled(c, culture))
        {
            string dur = Duration(c.DurationSeconds);
            return c.Height > 0 ? $"{dur} · {c.Height}p {c.Fps}" : dur;
        }

        string label = !string.IsNullOrWhiteSpace(c.GameName) ? c.GameName
            : !string.IsNullOrWhiteSpace(c.SourceLabel) ? c.SourceLabel
            : ClipTitleRules.CleanSource(c.TargetName) is { Length: > 0 } source ? source : "Clip";
        return $"{label} · {Time(c.CreatedAt)}";
    }

    /// <summary>Duration badge: m:ss, or h:mm:ss from one hour.</summary>
    public static string Duration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Max(0, Math.Round(seconds)) : 0);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";
    }

    /// <summary>"Ready · 18.4 MB" when a Discord share file was prepared; empty otherwise. Decimal MB, as Discord counts.</summary>
    public static string ReadyLabel(ClipMetadata c)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (!c.IsExportReady || c.ExportedFileSizeBytes <= 0) return "";
        return "Ready · " + (c.ExportedFileSizeBytes / 1_000_000d).ToString("0.0", Culture) + " MB";
    }
}
