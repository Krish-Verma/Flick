using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Storage;

namespace LocalClip.Core.Models;

public record SaveLengthHotkey
{
    public string Chord { get; set; } = "";
    public int Seconds { get; set; } = 15;
}

public class AppSettings
{
    public int SchemaVersion { get; set; } = 4;
    // Main's consent: automatic replay for approved games only.
    public bool GameDetectionEnabled { get; set; }
    // Flick 1.1 consent: zero-setup replay for any recognised game. Separate
    // from GameDetectionEnabled; only first-run setup or Settings turn it on,
    // never a migration.
    public bool AutoStartReplayForGames { get; set; }
    // One-time offer for existing approved-game users ("Flick can now start
    // replay for any game it recognises."). Set on load for files that predate
    // it; a later task clears it when the banner is answered.
    public bool ZeroSetupOfferPending { get; set; }
    public System.Collections.Generic.List<ApprovedGameProfile> ApprovedGameProfiles { get; set; } = new();

    // Capture Target
    public string TargetType { get; set; } = "Monitor"; // "Monitor" or "Window"
    public int MonitorIndex { get; set; } = 0;
    public string MonitorDevice { get; set; } = "";
    public ulong WindowHwnd { get; set; } = 0;
    public string WindowTitle { get; set; } = "";
    public string WindowExecutable { get; set; } = "";

    // Video Profile
    public int VideoWidth { get; set; } = 1920;
    public int VideoHeight { get; set; } = 1080;
    public int VideoFps { get; set; } = 30;
    public int VideoBitrateKbps { get; set; } = 15000;
    public string VideoEncoder { get; set; } = "auto"; // Prefer available hardware; report the actual encoder/profile.
    public bool AllowSoftwareFallback { get; set; } = true; // Bounded 720p/30 compatibility mode when hardware is unavailable.
    public int ReplayDurationSeconds { get; set; } = 30;
    public int BufferMemoryLimitMb { get; set; } = 256;
    public string QualityPreset { get; set; } = "Balanced"; // Light, Balanced, Smooth; user-visible presets

    // Audio Profile
    public string AudioMode { get; set; } = "SystemFallback"; // "Separated" or "SystemFallback"
    public bool EnableMicrophone { get; set; } = false; // Privacy: opt-in, never access mic on first run
    public string MicrophoneDeviceId { get; set; } = "default";
    public string SystemAudioDeviceId { get; set; } = "default";
    public LocalClip.Core.Audio.AudioProcessIdentity? GameAudioSource { get; set; }
    public LocalClip.Core.Audio.AudioProcessIdentity? VoiceAudioSource { get; set; }
    // "Record game audio separately": automatic replay for a recognised game
    // uses that game's process for the Game role, for that session only, unless
    // the user picked a Game source. Never written back to GameAudioSource.
    public bool SeparateGameAudioAutomatically { get; set; } = true;
    // Legacy PID fields are retained for loading old files, never used as consent.
    public int GameProcessId { get; set; } = 0;
    public int DiscordProcessId { get; set; } = 0;

    // Hotkeys (Configurable)
    public string CaptureToggleHotkey { get; set; } = "Ctrl+Shift+F9";
    public string SaveReplayHotkey { get; set; } = "Ctrl+Shift+F8";

    // Storage Paths
    public string StorageRoot { get; set; } = "";
    public string OriginalsFolder { get; set; } = "";
    public string ExportsFolder { get; set; } = "";
    public string TempFolder { get; set; } = "";

    // Discord Export Presets (MB = 1,000,000 bytes)
    public int DiscordTargetSizeMb { get; set; } = 20; // 20 MB free default
    public bool UseTwoPassSoftwareIfHardwareOvershoots { get; set; } = false;

    // Direct Webhook (Optional, secret stored in DPAPI)
    public bool EnableDiscordWebhook { get; set; } = false;
    public string DiscordWebhookChannelName { get; set; } = "";
    public string MaskedWebhookUrl { get; set; } = "";

    // App Behavior
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimizedToTray { get; set; } = false;
    // Tray/background operation is intended to keep the saved replay source
    // ready. Normal foreground launches still wait for a game or user action.
    public bool KeepReplayReadyInBackground { get; set; } = true;
    public bool ShowResourceUsage { get; set; } = true;
    // Explicit release-channel preference; checking for updates never changes it implicitly.
    public bool IncludePreviewUpdates { get; set; } = true;

    // Clip feedback is independently opt-out. No overlay or sound engine is
    // resident until a confirmed saved clip or a user-initiated preview.
    public bool ShowClipSavedOverlay { get; set; } = true;
    public bool PlayClipSavedSound { get; set; } = true;
    public string ClipSavedSoundTone { get; set; } = "Chime";
    public string ClipSavedSoundPath { get; set; } = "";
    // Flick 1.1 additions. All optional; absent from older files.
    public List<SaveLengthHotkey> ExtraSaveHotkeys { get; set; } = new(); // max 2, clamped on load
    public const int MaxExtraSaveHotkeys = 2;
    public string MarkMomentHotkey { get; set; } = "";
    public string RewindHotkey { get; set; } = "";
    public bool StorageCapEnabled { get; set; } = false;
    public int StorageCapGb { get; set; } = 200;
    public string AutoPrepareShareFile { get; set; } = "WhenIdle"; // WhenIdle | Never
    public bool CopyAfterExport { get; set; } = true;
    public bool FailureSoundEnabled { get; set; } = true;
    public bool HasCompletedFirstRun { get; set; } = false;
    // Settings → Games (zero-setup). Executable file names (e.g. "cs2.exe") the
    // user chose to ignore; automatic recognition skips them. Approved profiles win.
    public List<string> IgnoredGameExes { get; set; } = new();
    // Games the recogniser has started replay for, newest first, bounded. Only
    // feeds the "Detected games" list; never a consent.
    public List<GameDetection.DetectedGame> DetectedGames { get; set; } = new();

    // Settings → Features. Clipping is always on; every other module is a toggle
    // and loads nothing while off. Absent from older files, so they take these defaults.
    public bool SoundModuleEnabled { get; set; } = false;
    // Left-click on the tray icon opens the Sound quick panel (only while the module is on).
    public bool SoundQuickPanelFromTray { get; set; } = true;
    // AirPods/Beats battery from their Bluetooth LE broadcasts (only while the module is on).
    public bool ShowAirPodsBattery { get; set; } = true;
    // Device priority: when devices connect or disconnect, the highest-ranked connected one
    // becomes the Windows default. A manual pick holds until the next connect or disconnect.
    public bool AutoSwitchToPreferredDevices { get; set; } = true;
    public List<Sound.PreferredSoundDevice> PreferredSoundDevices { get; set; } = new();
    // While Bluetooth headphones play, apps' default microphone is a non-Bluetooth mic when one
    // exists, so opening a mic never drops the headphones to low-quality hands-free audio.
    public bool KeepBluetoothStereo { get; set; } = true;
    public string MicMuteHotkey { get; set; } = "";
    public string SwitchOutputHotkey { get; set; } = "";
    // Gaming mode is opt-in like every module: off, Flick runs no foreground poll at all.
    public bool GamingModeEnabled { get; set; } = false;

    // Nonpersistent diagnostic: unreadable/invalid settings are not deleted or
    // silently overwritten. Display the warning after app initialization.
    [JsonIgnore]
    public string LoadWarning { get; private set; } = "";

    // When an existing file is malformed or its values were repaired in memory,
    // automatic capture-source/size changes must NOT silently rewrite it.
    // Only the explicit Settings Save flow can commit a reviewed replacement.
    [JsonIgnore]
    public bool RequiresExplicitSettingsSave { get; private set; }

    // Nonpersistent: this session's values came from settings.json.bak because
    // the primary file was torn or unreadable. The App shows a banner for it.
    [JsonIgnore]
    public bool RecoveredFromBackup { get; private set; }

    public void MarkExplicitSettingsSaveCompleted()
    {
        RequiresExplicitSettingsSave = false;
        RecoveredFromBackup = false;
        LoadWarning = "";
    }

    // ALWAYS FALSE by specification: "Capture starts DISARMED"
    [JsonIgnore]
    public bool StartArmed => false;

    public static AppSettings CreateDefault()
    {
        var settings = new AppSettings();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string myVideos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(myVideos))
        {
            myVideos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        }

        settings.StorageRoot = Path.Combine(myVideos, "LocalClip");
        settings.OriginalsFolder = Path.Combine(settings.StorageRoot, "Originals");
        settings.ExportsFolder = Path.Combine(settings.StorageRoot, "Exports");
        settings.TempFolder = Path.Combine(localAppData, "LocalClip", "Temp");
        return settings;
    }

    /// <summary>Returns the per-user Flick data directory, falling back to temp if LocalAppData is unavailable or read-only.</summary>
    internal static string ResolveLocalDataDirectory()
    {
        string? localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string primary = Path.Combine(localAppData, "LocalClip");
            try
            {
                Directory.CreateDirectory(primary);
                return primary;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        }

        string fallback = Path.Combine(Path.GetTempPath(), "LocalClip");
        try { Directory.CreateDirectory(fallback); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        return fallback;
    }

    public static string GetSettingsFilePath() => Path.Combine(ResolveLocalDataDirectory(), "settings.json");

    public static AppSettings Load() => Load(GetSettingsFilePath());

    /// <summary>
    /// Loads <paramref name="path"/>. A missing primary with a surviving .bak (a crash between the
    /// durable write's steps, or a deleted file) recovers from the backup through the restored-settings
    /// review flow; defaults are written only on a true first run, when neither file exists.
    /// </summary>
    public static AppSettings Load(string path)
    {
        if (File.Exists(path) || File.Exists(DurableJson.BackupPath(path)))
            return LoadExistingFile(path);

        var initial = CreateDefault();
        try
        {
            initial.SaveToFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or PathTooLongException or ArgumentException)
        {
            initial.LoadWarning = "Could not write initial settings (" + ex.Message + "). Using defaults for this session.";
        }
        return initial;
    }

    /// <summary>
    /// Isolated settings recovery. Valid old files are migrated in memory;
    /// malformed originals are never overwritten. Future explicit Save is
    /// the only way to replace a damaged JSON file.
    /// </summary>
    public static AppSettings LoadExistingFile(string filePath)
    {
        try
        {
            string json;
            AppSettings loaded;
            bool fromBackup = false;
            try
            {
                json = File.ReadAllText(filePath);
                loaded = JsonSerializer.Deserialize<AppSettings>(json)
                    ?? throw new JsonException("Settings JSON contains no configuration.");
            }
            catch (Exception primaryEx) when (primaryEx is IOException or UnauthorizedAccessException
                or JsonException or ArgumentException or NotSupportedException)
            {
                // Crash-torn or empty primary: recover from the last good copy.
                string bak = DurableJson.BackupPath(filePath);
                if (!File.Exists(bak)) throw;
                json = File.ReadAllText(bak);
                loaded = JsonSerializer.Deserialize<AppSettings>(json)
                    ?? throw new JsonException("Settings backup contains no configuration.");
                fromBackup = true;
            }
            using var document = JsonDocument.Parse(json);
            bool legacyEncoderDefault = !document.RootElement.TryGetProperty("SchemaVersion", out _) || loaded.SchemaVersion < 3;
            var defaults = CreateDefault();
            bool repaired = false;
            if (loaded.SchemaVersion < 2)
            {
                loaded.EnableMicrophone = false;
                loaded.SchemaVersion = 2;
                repaired = true;
            }
            // Previous presets always wrote this NVIDIA-only default, even on
            // other GPUs. Migrate that legacy default in memory, while retaining
            // explicitly selected vendor encoders and the user's CPU opt-out.
            if (legacyEncoderDefault && loaded.VideoEncoder == "obs_nvenc_h264_tex")
            {
                loaded.VideoEncoder = defaults.VideoEncoder;
                repaired = true;
            }
            if (loaded.SchemaVersion < 3) loaded.SchemaVersion = 3;
            if (string.IsNullOrWhiteSpace(loaded.VideoEncoder))
            {
                loaded.VideoEncoder = defaults.VideoEncoder;
                repaired = true;
            }
            if (loaded.ReplayDurationSeconds is < 15 or > 120)
            {
                loaded.ReplayDurationSeconds = defaults.ReplayDurationSeconds;
                repaired = true;
            }
            if (loaded.DiscordTargetSizeMb is < 1 or > 250)
            {
                loaded.DiscordTargetSizeMb = defaults.DiscordTargetSizeMb;
                repaired = true;
            }
            if (loaded.VideoWidth < 1 || loaded.VideoHeight < 1 ||
                loaded.VideoFps < 1 || loaded.VideoBitrateKbps < 1)
            {
                loaded.VideoWidth = defaults.VideoWidth;
                loaded.VideoHeight = defaults.VideoHeight;
                loaded.VideoFps = defaults.VideoFps;
                loaded.VideoBitrateKbps = defaults.VideoBitrateKbps;
                loaded.VideoEncoder = defaults.VideoEncoder;
                loaded.QualityPreset = defaults.QualityPreset;
                repaired = true;
            }
            if (string.IsNullOrWhiteSpace(loaded.OriginalsFolder) ||
                !Path.IsPathFullyQualified(loaded.OriginalsFolder))
            {
                loaded.OriginalsFolder = defaults.OriginalsFolder;
                repaired = true;
            }
            if (string.IsNullOrWhiteSpace(loaded.ExportsFolder) ||
                !Path.IsPathFullyQualified(loaded.ExportsFolder))
            {
                loaded.ExportsFolder = defaults.ExportsFolder;
                repaired = true;
            }

            bool validGameSchema = document.RootElement.TryGetProperty("SchemaVersion", out var gameSchema) &&
                gameSchema.TryGetInt32(out int schema) && schema == 4;
            bool duplicateGameKeys = document.RootElement.EnumerateObject().Count(property => property.Name == "GameDetectionEnabled") > 1 ||
                document.RootElement.EnumerateObject().Count(property => property.Name == "ApprovedGameProfiles") > 1 ||
                document.RootElement.EnumerateObject().Count(property => property.Name == "AutoStartReplayForGames") > 1;
            if (!validGameSchema || duplicateGameKeys || !GameDetectionPolicy.ValidateProfiles(loaded.ApprovedGameProfiles, out _) ||
                (loaded.GameDetectionEnabled && !loaded.ApprovedGameProfiles.Any(profile => profile.Enabled)))
            {
                bool hadGameConfiguration = loaded.GameDetectionEnabled || loaded.AutoStartReplayForGames ||
                    loaded.ApprovedGameProfiles?.Count > 0;
                loaded.GameDetectionEnabled = false;
                loaded.AutoStartReplayForGames = false;
                loaded.ApprovedGameProfiles = new();
                if (hadGameConfiguration || duplicateGameKeys || loaded.SchemaVersion > 4) repaired = true;
            }
            if (loaded.SchemaVersion < 4) loaded.SchemaVersion = 4;
            // In-memory migration: an approved-game user from before Flick 1.1
            // is offered zero-setup once. It never turns AutoStartReplayForGames on.
            if (!repaired && loaded.GameDetectionEnabled && !loaded.AutoStartReplayForGames &&
                !document.RootElement.TryGetProperty(nameof(ZeroSetupOfferPending), out _))
                loaded.ZeroSetupOfferPending = true;

            // Flick 1.1 allows at most two extra save-length shortcuts. Extra
            // entries are dropped in memory; this is a clamp, not a repair.
            loaded.ExtraSaveHotkeys = (loaded.ExtraSaveHotkeys ?? new())
                .Where(hotkey => hotkey != null).Take(MaxExtraSaveHotkeys).ToList();
            // Same clamp for the Games page lists: drop empties and keep the bounds.
            loaded.IgnoredGameExes = GameDetection.DetectedGames.CleanIgnored(loaded.IgnoredGameExes);
            loaded.DetectedGames = GameDetection.DetectedGames.CleanHistory(loaded.DetectedGames);
            // Sharing offers only "When idle" and "Never"; anything else behaves and shows as "When idle".
            loaded.AutoPrepareShareFile = NormalizeAutoPrepare(loaded.AutoPrepareShareFile);
            // Sound priorities: drop blanks, duplicates and anything past each flow's bound.
            loaded.PreferredSoundDevices = Sound.SoundPriority.Clean(loaded.PreferredSoundDevices);

            if (repaired)
            {
                loaded.GameDetectionEnabled = false;
                loaded.AutoStartReplayForGames = false;
                loaded.RequiresExplicitSettingsSave = true;
                loaded.LoadWarning = "Some old or invalid preferences were safely reset in memory. Review Settings and Save to keep the changes.";
            }
            else if (fromBackup)
            {
                // The damaged primary is preserved like any unreadable file: only an
                // explicit, reviewed Save replaces it (and rotates it into .bak).
                loaded.RequiresExplicitSettingsSave = true;
                loaded.RecoveredFromBackup = true;
                loaded.LoadWarning = "Saved settings were damaged, so Flick restored the last good copy. Review Settings and Save to keep it.";
            }
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or JsonException or ArgumentException or NotSupportedException)
        {
            var fallback = CreateDefault();
            fallback.RequiresExplicitSettingsSave = true;
            fallback.LoadWarning =
                "Saved settings could not be read. Flick is using safe defaults for this session; the original settings.json was NOT overwritten. Back it up before saving new settings.";
            return fallback;
        }
    }

    /// <summary>"WhenIdle" or "Never" (any case); anything else, including a missing value, is "WhenIdle".</summary>
    public static string NormalizeAutoPrepare(string? mode) =>
        Rules.SettingsValidation.AutoPrepareModes.FirstOrDefault(known =>
            string.Equals(known, mode?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "WhenIdle";

    public void Save() => SaveToFile(GetSettingsFilePath());

    /// <summary>
    /// Used only after a user-reviewed Settings Save. Verifies the persisted
    /// JSON against the complete staged snapshot, not merely that WriteAllText
    /// returned. Tests may supply an isolated path without touching a real profile.
    /// </summary>
    public void SaveReviewedToFile(string path)
    {
        if (RequiresExplicitSettingsSave)
            throw new InvalidOperationException("Only a reviewed, unlocked settings snapshot can be saved.");
        SaveToFile(path);
        var expected = JsonSerializer.Serialize(this);
        var persisted = File.ReadAllText(path);
        using var expectedJson = JsonDocument.Parse(expected);
        using var actualJson = JsonDocument.Parse(persisted);
        if (!JsonElement.DeepEquals(expectedJson.RootElement, actualJson.RootElement))
            throw new IOException("Saved settings verification failed; review the saved preferences before continuing.");
    }

    /// <summary>
    /// Writes only an already-valid settings snapshot. Incidental actions such
    /// as selecting an initial capture source cannot replace a recovered file.
    /// An explicit Settings Save persists a freshly staged, validated snapshot.
    /// The path overload enables isolated regression tests without touching
    /// the current user's real profile.
    /// </summary>
    public void SaveToFile(string path)
    {
        if (RequiresExplicitSettingsSave) return;
        string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        DurableJson.Save(path, this);
    }
}
