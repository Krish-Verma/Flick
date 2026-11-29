using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

/// <summary>One shortcut slot on the Shortcuts page, for conflict checks.</summary>
public sealed record ShortcutSlot(string Key, string Name, string Chord);

/// <summary>Copy and small decisions for the instant-apply Settings pages (spec 5.4, 12).</summary>
public static class SettingsPresentation
{
    public const string ReplayRestartNote = "Changes apply next time replay starts.";
    public const string SeparateGameAudioHelp = "Keeps voice chat on its own track.";
    public const string StorageCapHelp = "Oldest clips go to the Recycle Bin. Favorites are never removed.";

    // Shortcut slot keys (stable; used by the page and its tests).
    public const string ToggleSlot = "toggle";
    public const string SaveSlot = "save";
    public const string SaveLengthSlot1 = "length1";
    public const string SaveLengthSlot2 = "length2";
    public const string MarkMomentSlot = "mark";
    public const string RewindSlot = "rewind";
    public const string MicMuteSlot = "micmute";
    public const string SwitchOutputSlot = "switchoutput";

    public static string AlreadyUsedBy(string name) => $"Already used by {name}";
    public static string UsedByAnotherApp(string chord) => $"{chord} is used by another app. Pick a different shortcut.";

    /// <summary>"Save last 15 seconds".</summary>
    public static string SaveLengthName(int seconds) =>
        string.Create(CultureInfo.CurrentCulture, $"Save last {seconds} seconds");

    /// <summary>The note shows while replay runs or is starting: those settings apply on the next start.</summary>
    public static bool ShowsReplayRestartNote(string? captureStatus) =>
        captureStatus is "Starting" or "Buffering" or "Armed";

    /// <summary>"Ctrl+Shift+F8" → ["Ctrl", "Shift", "F8"]. Blank → none.</summary>
    public static IReadOnlyList<string> ChordKeys(string? chord) =>
        string.IsNullOrWhiteSpace(chord) ? Array.Empty<string>()
            : chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(KeyLabel).ToArray();

    private static string KeyLabel(string key) => key switch
    {
        "OemTilde" or "Oem3" => "`",
        "OemMinus" => "-",
        "OemPlus" => "=",
        "OemComma" => ",",
        "OemPeriod" => ".",
        "OemQuestion" or "Oem2" => "/",
        "OemSemicolon" or "Oem1" => ";",
        "OemQuotes" or "Oem7" => "'",
        "OemOpenBrackets" or "Oem4" => "[",
        "OemCloseBrackets" or "Oem6" => "]",
        "OemPipe" or "Oem5" => "\\",
        "Return" => "Enter",
        "Next" => "Page Down",
        "Prior" => "Page Up",
        "Capital" => "Caps Lock",
        _ when key.Length == 2 && key[0] == 'D' && char.IsDigit(key[1]) => key[1..],
        _ when key.StartsWith("NumPad", StringComparison.Ordinal) && key.Length == 7 => "Num " + key[6..],
        _ => key
    };

    /// <summary>
    /// The name of another slot that already uses <paramref name="proposal"/>, or null.
    /// Blank slots never conflict.
    /// </summary>
    public static string? ConflictOwner(string proposal, IEnumerable<ShortcutSlot> slots, string editingKey,
        Func<string, string, bool> sameChord)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(sameChord);
        if (string.IsNullOrWhiteSpace(proposal)) return null;
        return slots.FirstOrDefault(slot => slot.Key != editingKey && !string.IsNullOrWhiteSpace(slot.Chord) &&
            sameChord(slot.Chord, proposal))?.Name;
    }

    /// <summary>Estimated replay memory in MiB for the Recording page's memory row.</summary>
    public static int ReplayMemoryMb(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return RecordingProfiles.AutoReplayBufferMegabytes(settings.ReplayDurationSeconds, settings.VideoBitrateKbps,
            settings.EnableMicrophone);
    }

    public static string ReplayMemoryText(AppSettings settings) =>
        string.Create(CultureInfo.CurrentCulture, $"About {ReplayMemoryMb(settings)} MB");

    /// <summary>Quality preset label, e.g. "Balanced · 1080p 30".</summary>
    public static string QualityLabel(string preset) => preset switch
    {
        RecordingProfiles.Light => "Performance · 720p 30",
        RecordingProfiles.Smooth => "Smooth · 1080p 60",
        _ => "Balanced · 1080p 30"
    };

    /// <summary>The Discord size choices; Custom is the last index.</summary>
    public static IReadOnlyList<int> ShareSizePresets => ShareExportTargets.Presets;

    /// <summary>Index into presets plus Custom (presets.Count) for a target size.</summary>
    public static int ShareSizeIndex(int megabytes)
    {
        int index = ShareExportTargets.Presets.ToList().IndexOf(megabytes);
        return index >= 0 ? index : ShareExportTargets.Presets.Count;
    }

    /// <summary>Validation message for a typed custom size, or null when valid.</summary>
    public static string? CustomShareSizeError(string? text, out int megabytes)
    {
        megabytes = 0;
        if (!int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out megabytes) ||
            !ShareExportTargets.IsValid(megabytes))
            return $"Choose a size from {ShareExportTargets.MinimumMb} to {ShareExportTargets.MaximumMb} MB.";
        return null;
    }

    /// <summary>Validation message for a typed replay length, or null when valid.</summary>
    public static string? ReplayLengthError(string? text, out int seconds)
    {
        if (!int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out seconds) ||
            seconds is < 15 or > 120)
            return "Choose 15–120 seconds.";
        return null;
    }

    /// <summary>Validation message for a save-length slot's seconds, or null when valid.</summary>
    public static string? SaveLengthError(string? text, out int seconds)
    {
        if (!int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out seconds) ||
            !SaveLengthTrim.IsValidLength(seconds))
            return $"Choose {SaveLengthTrim.MinSeconds}–{SaveLengthTrim.MaxSeconds} seconds.";
        return null;
    }
}

/// <summary>What a settings change requires the running app to do (spec 12: instant apply).</summary>
[Flags]
public enum SettingsEffects
{
    None = 0,
    Hotkeys = 1,
    Export = 2,
    ResourceUsage = 4,
    GameDetection = 8,
    BackgroundReplay = 16,
    AudioRouting = 32,
    MicrophoneTurnedOff = 64,
    WindowsStartup = 128,
    Recording = 256,
    Notifications = 512,
    // Settings → Features: a module turned on or off, or one of its options changed.
    Features = 1024,
}

public static class SettingsChangeRules
{
    /// <summary>Compares two snapshots and lists the side effects the change needs.</summary>
    public static SettingsEffects Diff(AppSettings before, AppSettings after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var effects = SettingsEffects.None;
        if (before.CaptureToggleHotkey != after.CaptureToggleHotkey || before.SaveReplayHotkey != after.SaveReplayHotkey ||
            before.MarkMomentHotkey != after.MarkMomentHotkey || before.RewindHotkey != after.RewindHotkey ||
            !Same(before.ExtraSaveHotkeys, after.ExtraSaveHotkeys) ||
            before.MicMuteHotkey != after.MicMuteHotkey || before.SwitchOutputHotkey != after.SwitchOutputHotkey ||
            before.SoundModuleEnabled != after.SoundModuleEnabled)
            effects |= SettingsEffects.Hotkeys;
        if (before.SoundModuleEnabled != after.SoundModuleEnabled || before.SoundQuickPanelFromTray != after.SoundQuickPanelFromTray ||
            before.ShowAirPodsBattery != after.ShowAirPodsBattery || before.GamingModeEnabled != after.GamingModeEnabled ||
            before.AutoSwitchToPreferredDevices != after.AutoSwitchToPreferredDevices || before.KeepBluetoothStereo != after.KeepBluetoothStereo ||
            !Same(before.PreferredSoundDevices, after.PreferredSoundDevices))
            effects |= SettingsEffects.Features;
        if (before.DiscordTargetSizeMb != after.DiscordTargetSizeMb || before.ExportsFolder != after.ExportsFolder ||
            before.AutoPrepareShareFile != after.AutoPrepareShareFile || before.CopyAfterExport != after.CopyAfterExport ||
            before.EnableDiscordWebhook != after.EnableDiscordWebhook ||
            before.DiscordWebhookChannelName != after.DiscordWebhookChannelName || before.MaskedWebhookUrl != after.MaskedWebhookUrl)
            effects |= SettingsEffects.Export;
        if (before.ShowResourceUsage != after.ShowResourceUsage)
            effects |= SettingsEffects.ResourceUsage;
        if (before.GameDetectionEnabled != after.GameDetectionEnabled ||
            before.AutoStartReplayForGames != after.AutoStartReplayForGames ||
            !Same(before.ApprovedGameProfiles, after.ApprovedGameProfiles) ||
            !Same(before.IgnoredGameExes, after.IgnoredGameExes))
            effects |= SettingsEffects.GameDetection;
        if (before.KeepReplayReadyInBackground != after.KeepReplayReadyInBackground ||
            before.StartMinimizedToTray != after.StartMinimizedToTray)
            effects |= SettingsEffects.BackgroundReplay;
        if (before.AudioMode != after.AudioMode || !Same(before.GameAudioSource, after.GameAudioSource) ||
            !Same(before.VoiceAudioSource, after.VoiceAudioSource) || before.EnableMicrophone != after.EnableMicrophone ||
            before.MicrophoneDeviceId != after.MicrophoneDeviceId || before.SystemAudioDeviceId != after.SystemAudioDeviceId ||
            before.SeparateGameAudioAutomatically != after.SeparateGameAudioAutomatically)
            effects |= SettingsEffects.AudioRouting;
        if (before.EnableMicrophone && !after.EnableMicrophone)
            effects |= SettingsEffects.MicrophoneTurnedOff;
        if (before.StartWithWindows != after.StartWithWindows ||
            (after.StartWithWindows && before.StartMinimizedToTray != after.StartMinimizedToTray))
            effects |= SettingsEffects.WindowsStartup;
        if (before.ReplayDurationSeconds != after.ReplayDurationSeconds || before.VideoWidth != after.VideoWidth ||
            before.VideoHeight != after.VideoHeight || before.VideoFps != after.VideoFps ||
            before.VideoBitrateKbps != after.VideoBitrateKbps || before.QualityPreset != after.QualityPreset ||
            before.VideoEncoder != after.VideoEncoder || before.AllowSoftwareFallback != after.AllowSoftwareFallback ||
            before.OriginalsFolder != after.OriginalsFolder)
            effects |= SettingsEffects.Recording;
        if (before.ShowClipSavedOverlay != after.ShowClipSavedOverlay || before.PlayClipSavedSound != after.PlayClipSavedSound ||
            before.ClipSavedSoundTone != after.ClipSavedSoundTone || before.ClipSavedSoundPath != after.ClipSavedSoundPath ||
            before.FailureSoundEnabled != after.FailureSoundEnabled)
            effects |= SettingsEffects.Notifications;
        return effects;
    }

    private static bool Same<T>(T left, T right) =>
        JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
}

/// <summary>
/// "Restore defaults" per Settings page: only that page's fields return to their defaults.
/// Saved data that is not a preference (approved games, linked folders, detection history)
/// is kept.
/// </summary>
public static class SettingsPageDefaults
{
    public const string Recording = "Recording";
    public const string Games = "Games";
    public const string Audio = "Audio";
    public const string Shortcuts = "Shortcuts";
    public const string Storage = "Storage";
    public const string Sharing = "Sharing";
    public const string General = "General";
    public const string Features = "Features";
    public const string Sound = "Sound";

    public static IReadOnlyList<string> Pages { get; } = [Recording, Games, Audio, Shortcuts, Storage, Sharing, General, Features, Sound];

    /// <summary>Copies <paramref name="page"/>'s defaults from <paramref name="defaults"/> into <paramref name="target"/>.</summary>
    public static void Apply(string page, AppSettings target, AppSettings defaults)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(defaults);
        switch (page)
        {
            case Recording:
                target.ReplayDurationSeconds = defaults.ReplayDurationSeconds;
                target.QualityPreset = defaults.QualityPreset;
                target.VideoWidth = defaults.VideoWidth;
                target.VideoHeight = defaults.VideoHeight;
                target.VideoFps = defaults.VideoFps;
                target.VideoBitrateKbps = defaults.VideoBitrateKbps;
                target.VideoEncoder = defaults.VideoEncoder;
                target.AllowSoftwareFallback = defaults.AllowSoftwareFallback;
                target.BufferMemoryLimitMb = defaults.BufferMemoryLimitMb;
                break;
            case Games:
                target.AutoStartReplayForGames = defaults.AutoStartReplayForGames;
                target.GameDetectionEnabled = defaults.GameDetectionEnabled;
                target.IgnoredGameExes = new List<string>(defaults.IgnoredGameExes);
                break;
            case Audio:
                target.SeparateGameAudioAutomatically = defaults.SeparateGameAudioAutomatically;
                target.AudioMode = defaults.AudioMode;
                target.GameAudioSource = defaults.GameAudioSource;
                target.VoiceAudioSource = defaults.VoiceAudioSource;
                target.SystemAudioDeviceId = defaults.SystemAudioDeviceId;
                target.EnableMicrophone = defaults.EnableMicrophone;
                target.MicrophoneDeviceId = defaults.MicrophoneDeviceId;
                break;
            case Shortcuts:
                target.CaptureToggleHotkey = defaults.CaptureToggleHotkey;
                target.SaveReplayHotkey = defaults.SaveReplayHotkey;
                target.ExtraSaveHotkeys = defaults.ExtraSaveHotkeys.Select(hotkey => hotkey with { }).ToList();
                target.MarkMomentHotkey = defaults.MarkMomentHotkey;
                target.RewindHotkey = defaults.RewindHotkey;
                target.MicMuteHotkey = defaults.MicMuteHotkey;
                target.SwitchOutputHotkey = defaults.SwitchOutputHotkey;
                break;
            case Storage:
                target.OriginalsFolder = defaults.OriginalsFolder;
                target.ExportsFolder = defaults.ExportsFolder;
                target.StorageCapEnabled = defaults.StorageCapEnabled;
                target.StorageCapGb = defaults.StorageCapGb;
                break;
            case Sharing:
                target.DiscordTargetSizeMb = defaults.DiscordTargetSizeMb;
                target.AutoPrepareShareFile = defaults.AutoPrepareShareFile;
                target.CopyAfterExport = defaults.CopyAfterExport;
                target.EnableDiscordWebhook = defaults.EnableDiscordWebhook;
                target.DiscordWebhookChannelName = defaults.DiscordWebhookChannelName;
                target.MaskedWebhookUrl = defaults.MaskedWebhookUrl;
                break;
            case General:
                target.StartWithWindows = defaults.StartWithWindows;
                target.StartMinimizedToTray = defaults.StartMinimizedToTray;
                target.KeepReplayReadyInBackground = defaults.KeepReplayReadyInBackground;
                target.ShowResourceUsage = defaults.ShowResourceUsage;
                target.ShowClipSavedOverlay = defaults.ShowClipSavedOverlay;
                target.PlayClipSavedSound = defaults.PlayClipSavedSound;
                target.ClipSavedSoundTone = defaults.ClipSavedSoundTone;
                target.ClipSavedSoundPath = defaults.ClipSavedSoundPath;
                target.FailureSoundEnabled = defaults.FailureSoundEnabled;
                target.IncludePreviewUpdates = defaults.IncludePreviewUpdates;
                break;
            case Features:
                target.SoundModuleEnabled = defaults.SoundModuleEnabled;
                target.GamingModeEnabled = defaults.GamingModeEnabled;
                break;
            case Sound:
                target.SoundQuickPanelFromTray = defaults.SoundQuickPanelFromTray;
                target.ShowAirPodsBattery = defaults.ShowAirPodsBattery;
                target.AutoSwitchToPreferredDevices = defaults.AutoSwitchToPreferredDevices;
                target.KeepBluetoothStereo = defaults.KeepBluetoothStereo;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(page), page, "Unknown settings page.");
        }
    }
}
