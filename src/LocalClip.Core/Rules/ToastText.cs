using System;

namespace LocalClip.Core.Rules;

/// <summary>Copy for the clip-saved toast (spec 5.5).</summary>
public static class ToastText
{
    public const string Saved = "Clip saved";
    public const string NotSaved = "Clip not saved";
    public const string CopyForDiscord = "Copy for Discord";
    public const string Open = "Open";
    public const string Preparing = "Preparing for Discord…";
    public const string Copied = "Copied, paste in Discord";
    public const string CopyFailed = "Couldn't copy the clip";
    public const string RewindReady = "Rewind ready";

    public static readonly TimeSpan SavedDuration = TimeSpan.FromSeconds(4);
    /// <summary>A failure reason and the Rewind toast need longer to read.</summary>
    public static readonly TimeSpan LongDuration = TimeSpan.FromSeconds(6);

    /// <summary>"Valorant · 0:30", or "0:30" when no game is known.</summary>
    public static string SavedDetail(string? gameName, double durationSeconds)
    {
        string duration = ClipDisplay.Duration(durationSeconds);
        string game = (gameName ?? "").Trim();
        return game.Length == 0 ? duration : game + " · " + duration;
    }

    /// <summary>The failure reason, first line only, at most 96 characters.</summary>
    public static string FailureDetail(string? message)
    {
        string text = string.IsNullOrWhiteSpace(message) ? "Check Flick for details." : message.Trim();
        int newline = text.IndexOfAny(['\r', '\n']);
        if (newline > 0) text = text[..newline];
        return text.Length <= 96 ? text : text[..95] + "…";
    }
}
