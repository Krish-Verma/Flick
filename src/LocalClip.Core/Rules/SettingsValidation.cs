using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LocalClip.Core.Audio;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

/// <summary>
/// Model-level version of main's Settings form validation, used by instant-apply
/// settings. Returns the first problem as a sentence, or null when valid. Chord
/// parsing is platform-specific, so the App passes its hotkey parser in.
/// </summary>
public static class SettingsValidation
{
    public static readonly IReadOnlyList<string> AutoPrepareModes = Array.AsReadOnly(new[] { "WhenIdle", "Never" });

    public static string? Validate(AppSettings settings,
        Func<string, bool>? isValidChord = null, Func<string, string, bool>? sameChord = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        isValidChord ??= chord => !string.IsNullOrWhiteSpace(chord);
        sameChord ??= (left, right) => string.Equals(NormalizeChord(left), NormalizeChord(right), StringComparison.OrdinalIgnoreCase);

        if (settings.ReplayDurationSeconds is < 15 or > 120)
            return "Choose 15–120 seconds.";
        if (settings.VideoWidth < 1 || settings.VideoHeight < 1 || settings.VideoFps < 1 || settings.VideoBitrateKbps < 1)
            return "Choose a valid recording quality.";
        if (!ShareExportTargets.IsValid(settings.DiscordTargetSizeMb))
            return "Choose a file limit from 1 to 250 MB.";

        string toggle = settings.CaptureToggleHotkey ?? "", save = settings.SaveReplayHotkey ?? "";
        if (!isValidChord(toggle) || !isValidChord(save) || sameChord(toggle, save))
            return "Choose two different valid shortcuts.";
        var extras = settings.ExtraSaveHotkeys ?? new List<SaveLengthHotkey>();
        if (extras.Count > AppSettings.MaxExtraSaveHotkeys)
            return "Use at most two extra save shortcuts.";
        if (extras.Any(hotkey => hotkey == null || !SaveLengthTrim.IsValidLength(hotkey.Seconds)))
            return $"Choose {SaveLengthTrim.MinSeconds}–{SaveLengthTrim.MaxSeconds} seconds for each save-length shortcut.";
        var chords = new List<string> { toggle, save };
        chords.AddRange(extras.Select(hotkey => hotkey.Chord ?? "").Where(chord => !string.IsNullOrWhiteSpace(chord)));
        foreach (string optional in new[] { settings.MarkMomentHotkey, settings.RewindHotkey })
            if (!string.IsNullOrWhiteSpace(optional)) chords.Add(optional);
        foreach (string chord in chords.Skip(2))
            if (!isValidChord(chord)) return $"{chord.Trim()} can't be used as a shortcut.";
        for (int i = 0; i < chords.Count; i++)
            for (int j = i + 1; j < chords.Count; j++)
                if (sameChord(chords[i], chords[j]))
                    return $"{chords[j].Trim()} is already used by another Flick shortcut.";

        try
        {
            string originals = settings.OriginalsFolder ?? "", exports = settings.ExportsFolder ?? "";
            if (!Path.IsPathFullyQualified(originals) || !Path.IsPathFullyQualified(exports) ||
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(originals)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(exports)), StringComparison.OrdinalIgnoreCase))
                return "Choose separate folders for clips and exports.";
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "Choose separate folders for clips and exports.";
        }

        if (settings.EnableDiscordWebhook && string.IsNullOrWhiteSpace(settings.MaskedWebhookUrl))
            return "Enter a valid Discord webhook or turn off direct posting.";
        if (!GameDetectionPolicy.ValidateProfiles(settings.ApprovedGameProfiles, out string gameError))
            return gameError;
        if (settings.GameDetectionEnabled && !(settings.ApprovedGameProfiles ?? new()).Any(profile => profile.Enabled))
            return "Approve and enable at least one game first.";
        if (!StorageAlerts.IsValidCapGb(settings.StorageCapGb))
            return $"Choose a storage cap from {StorageAlerts.MinCapGb} to {StorageAlerts.MaxCapGb} GB.";
        if (!AutoPrepareModes.Contains(settings.AutoPrepareShareFile ?? "", StringComparer.Ordinal))
            return "Choose when to prepare share files.";
        try { AudioCapturePolicy.Validate(settings); }
        catch (ArgumentException error) { return error.Message; }
        return null;
    }

    private static string NormalizeChord(string? chord) =>
        string.Join("+", (chord ?? "").Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(token => token, StringComparer.OrdinalIgnoreCase));
}
