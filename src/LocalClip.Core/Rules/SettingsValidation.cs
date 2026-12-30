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
        foreach (string problem in Problems(settings, isValidChord, sameChord)) return problem;
        return null;
    }

    /// <summary>Every problem, in the order <see cref="Validate"/> reports them.</summary>
    public static IReadOnlyList<string> ValidateAll(AppSettings settings,
        Func<string, bool>? isValidChord = null, Func<string, string, bool>? sameChord = null) =>
        Problems(settings, isValidChord, sameChord).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Problems in <paramref name="after"/> that <paramref name="before"/> did not already have.</summary>
    public static IReadOnlyList<string> IntroducedProblems(AppSettings before, AppSettings after,
        Func<string, bool>? isValidChord = null, Func<string, string, bool>? sameChord = null)
    {
        var existing = new HashSet<string>(ValidateAll(before, isValidChord, sameChord), StringComparer.Ordinal);
        return ValidateAll(after, isValidChord, sameChord).Where(problem => !existing.Contains(problem)).ToArray();
    }

    private static IEnumerable<string> Problems(AppSettings settings,
        Func<string, bool>? isValidChord, Func<string, string, bool>? sameChord)
    {
        ArgumentNullException.ThrowIfNull(settings);
        isValidChord ??= chord => !string.IsNullOrWhiteSpace(chord);
        sameChord ??= (left, right) => string.Equals(NormalizeChord(left), NormalizeChord(right), StringComparison.OrdinalIgnoreCase);

        if (settings.ReplayDurationSeconds is < 15 or > 120)
            yield return "Choose 15–120 seconds.";
        if (settings.VideoWidth < 1 || settings.VideoHeight < 1 || settings.VideoFps < 1 ||
            settings.VideoBitrateKbps < RecordingProfiles.MinVideoBitrateKbps ||
            settings.VideoBitrateKbps > RecordingProfiles.MaxVideoBitrateKbps)
            yield return "Choose a valid recording quality.";
        if (!ShareExportTargets.IsValid(settings.DiscordTargetSizeMb))
            yield return "Choose a file limit from 1 to 250 MB.";

        string toggle = settings.CaptureToggleHotkey ?? "", save = settings.SaveReplayHotkey ?? "";
        if (!isValidChord(toggle) || !isValidChord(save) || sameChord(toggle, save))
            yield return "Choose two different valid shortcuts.";
        var extras = settings.ExtraSaveHotkeys ?? new List<SaveLengthHotkey>();
        if (extras.Count > AppSettings.MaxExtraSaveHotkeys)
            yield return "Use at most two extra save shortcuts.";
        if (extras.Any(hotkey => hotkey == null || !SaveLengthTrim.IsValidLength(hotkey.Seconds)))
            yield return $"Choose {SaveLengthTrim.MinSeconds}–{SaveLengthTrim.MaxSeconds} seconds for each save-length shortcut.";
        var chords = new List<string> { toggle, save };
        chords.AddRange(extras.Select(hotkey => hotkey?.Chord ?? "").Where(chord => !string.IsNullOrWhiteSpace(chord)));
        foreach (string optional in new[] { settings.MarkMomentHotkey, settings.RewindHotkey, settings.MicMuteHotkey, settings.SwitchOutputHotkey })
            if (!string.IsNullOrWhiteSpace(optional)) chords.Add(optional);
        foreach (string chord in chords.Skip(2))
            if (!isValidChord(chord)) yield return $"{chord.Trim()} can't be used as a shortcut.";
        for (int i = 0; i < chords.Count; i++)
            for (int j = i + 1; j < chords.Count; j++)
                if ((i >= 2 || j >= 2) && sameChord(chords[i], chords[j])) // Toggle vs Save is reported above.
                    yield return $"{chords[j].Trim()} is already used by another Flick shortcut.";

        if (!SeparateFolders(settings.OriginalsFolder, settings.ExportsFolder))
            yield return "Choose separate folders for clips and exports.";

        if (settings.EnableDiscordWebhook && string.IsNullOrWhiteSpace(settings.MaskedWebhookUrl))
            yield return "Enter a valid Discord webhook or turn off direct posting.";
        if (!GameDetectionPolicy.ValidateProfiles(settings.ApprovedGameProfiles, out string gameError))
            yield return gameError;
        if (settings.GameDetectionEnabled && !(settings.ApprovedGameProfiles ?? new()).Any(profile => profile.Enabled))
            yield return "Approve and enable at least one game first.";
        if (!StorageAlerts.IsValidCapGb(settings.StorageCapGb))
            yield return $"Choose a storage cap from {StorageAlerts.MinCapGb} to {StorageAlerts.MaxCapGb} GB.";
        if (!AutoPrepareModes.Contains(settings.AutoPrepareShareFile ?? "", StringComparer.Ordinal))
            yield return "Choose when to prepare share files.";
        string? audioProblem = null;
        try { AudioCapturePolicy.Validate(settings); }
        catch (ArgumentException error) { audioProblem = error.Message; }
        if (audioProblem != null) yield return audioProblem;
    }

    private static bool SeparateFolders(string? originals, string? exports)
    {
        try
        {
            return Path.IsPathFullyQualified(originals ?? "") && Path.IsPathFullyQualified(exports ?? "") &&
                !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(originals!)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(exports!)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string NormalizeChord(string? chord) =>
        string.Join("+", (chord ?? "").Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(token => token, StringComparer.OrdinalIgnoreCase));
}
