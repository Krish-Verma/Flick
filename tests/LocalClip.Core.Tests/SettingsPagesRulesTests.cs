using System.Text.Json;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace LocalClip.Core.Tests;

public class SettingsPresentationTests
{
    [Fact]
    public void ShortcutErrorsUseTheSpecWordingVerbatim()
    {
        Assert.Equal("Already used by Save clip", SettingsPresentation.AlreadyUsedBy("Save clip"));
        Assert.Equal("Alt+F10 is used by another app. Pick a different shortcut.", SettingsPresentation.UsedByAnotherApp("Alt+F10"));
        Assert.Equal("Save last 15 seconds", SettingsPresentation.SaveLengthName(15));
        Assert.Equal("Changes apply next time replay starts.", SettingsPresentation.ReplayRestartNote);
        Assert.Equal("Keeps voice chat on its own track.", SettingsPresentation.SeparateGameAudioHelp);
        Assert.Equal("Oldest clips go to the Recycle Bin. Favorites are never removed.", SettingsPresentation.StorageCapHelp);
    }

    [Theory]
    [InlineData("Ctrl+Shift+F8", new[] { "Ctrl", "Shift", "F8" })]
    [InlineData("Alt+D5", new[] { "Alt", "5" })]
    [InlineData("Ctrl+OemTilde", new[] { "Ctrl", "`" })]
    [InlineData("Ctrl+NumPad3", new[] { "Ctrl", "Num 3" })]
    [InlineData("", new string[0])]
    [InlineData("  ", new string[0])]
    public void ChordKeysSplitIntoReadableKeyCaps(string chord, string[] keys) =>
        Assert.Equal(keys, SettingsPresentation.ChordKeys(chord));

    [Fact]
    public void ConflictOwnerNamesTheOtherSlotAndIgnoresBlanksAndItself()
    {
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var slots = new[]
        {
            new ShortcutSlot(SettingsPresentation.SaveSlot, "Save clip", "Ctrl+Shift+F8"),
            new ShortcutSlot(SettingsPresentation.ToggleSlot, "Start or stop replay", "Ctrl+Shift+F9"),
            new ShortcutSlot(SettingsPresentation.RewindSlot, "Rewind", ""),
        };
        Assert.Equal("Save clip", SettingsPresentation.ConflictOwner("ctrl+shift+f8", slots, SettingsPresentation.ToggleSlot, Same));
        Assert.Null(SettingsPresentation.ConflictOwner("Ctrl+Shift+F8", slots, SettingsPresentation.SaveSlot, Same));
        Assert.Null(SettingsPresentation.ConflictOwner("Alt+F10", slots, SettingsPresentation.RewindSlot, Same));
        Assert.Null(SettingsPresentation.ConflictOwner("", slots, SettingsPresentation.RewindSlot, Same));
    }

    [Theory]
    [InlineData("Off", false)]
    [InlineData("Faulted", false)]
    [InlineData("Starting", true)]
    [InlineData("Buffering", true)]
    [InlineData("Armed", true)]
    public void RestartNoteShowsOnlyWhileReplayRuns(string status, bool shows) =>
        Assert.Equal(shows, SettingsPresentation.ShowsReplayRestartNote(status));

    [Theory]
    [InlineData("30", null, 30)]
    [InlineData("15", null, 15)]
    [InlineData("120", null, 120)]
    [InlineData("121", "Choose 15–120 seconds.", 121)]
    [InlineData("abc", "Choose 15–120 seconds.", 0)]
    public void ReplayLengthValidation(string text, string? error, int seconds)
    {
        Assert.Equal(error, SettingsPresentation.ReplayLengthError(text, out int parsed));
        Assert.Equal(seconds, parsed);
    }

    [Fact]
    public void SaveLengthAndCustomShareValidation()
    {
        Assert.Null(SettingsPresentation.SaveLengthError("5", out int five));
        Assert.Equal(5, five);
        Assert.Equal("Choose 5–120 seconds.", SettingsPresentation.SaveLengthError("4", out _));
        Assert.Equal("Choose 5–120 seconds.", SettingsPresentation.SaveLengthError("121", out _));
        Assert.Null(SettingsPresentation.CustomShareSizeError("25", out int mb));
        Assert.Equal(25, mb);
        Assert.Equal("Choose a size from 1 to 250 MB.", SettingsPresentation.CustomShareSizeError("251", out _));
        Assert.Equal(1, SettingsPresentation.ShareSizeIndex(20));
        Assert.Equal(4, SettingsPresentation.ShareSizeIndex(25)); // Custom
    }

    [Fact]
    public void ReplayMemoryFollowsLengthAndQuality()
    {
        var settings = AppSettings.CreateDefault();
        int balanced = SettingsPresentation.ReplayMemoryMb(settings);
        RecordingProfiles.TryApply(RecordingProfiles.Smooth, settings);
        settings.ReplayDurationSeconds = 120;
        Assert.True(SettingsPresentation.ReplayMemoryMb(settings) > balanced);
        Assert.StartsWith("About ", SettingsPresentation.ReplayMemoryText(settings));
        Assert.EndsWith(" MB", SettingsPresentation.ReplayMemoryText(settings));
    }
}

public class SettingsChangeRulesTests
{
    [Fact]
    public void NoChangeNeedsNothing()
    {
        var settings = AppSettings.CreateDefault();
        Assert.Equal(SettingsEffects.None, SettingsChangeRules.Diff(settings, Clone(settings)));
    }

    [Fact]
    public void EachSettingMapsToItsSideEffect()
    {
        var before = AppSettings.CreateDefault();
        Assert.Equal(SettingsEffects.Hotkeys, Changed(before, s => s.RewindHotkey = "Alt+F11"));
        Assert.Equal(SettingsEffects.Hotkeys, Changed(before, s => s.ExtraSaveHotkeys = [new() { Chord = "Alt+F7", Seconds = 15 }]));
        Assert.Equal(SettingsEffects.Export, Changed(before, s => s.DiscordTargetSizeMb = 50));
        Assert.Equal(SettingsEffects.ResourceUsage, Changed(before, s => s.ShowResourceUsage = false));
        Assert.Equal(SettingsEffects.GameDetection, Changed(before, s => s.AutoStartReplayForGames = true));
        Assert.Equal(SettingsEffects.GameDetection, Changed(before, s => s.IgnoredGameExes = ["cs2.exe"]));
        Assert.Equal(SettingsEffects.BackgroundReplay, Changed(before, s => s.KeepReplayReadyInBackground = false));
        Assert.Equal(SettingsEffects.AudioRouting, Changed(before, s => s.SeparateGameAudioAutomatically = false));
        Assert.Equal(SettingsEffects.Recording, Changed(before, s => s.ReplayDurationSeconds = 60));
        Assert.Equal(SettingsEffects.Notifications, Changed(before, s => s.ClipSavedSoundTone = "Quiet"));
        Assert.Equal(SettingsEffects.WindowsStartup, Changed(before, s => s.StartWithWindows = true));
        // Detection history is not a preference: no side effect.
        Assert.Equal(SettingsEffects.None, Changed(before, s => s.DetectedGames =
            [new DetectedGame { Name = "Valorant", ExecutableName = "VALORANT-Win64-Shipping.exe" }]));
    }

    [Fact]
    public void TurningTheMicrophoneOffIsFlaggedForThePrivacyStop()
    {
        var before = AppSettings.CreateDefault();
        before.EnableMicrophone = true;
        var effects = Changed(before, s => s.EnableMicrophone = false);
        Assert.True(effects.HasFlag(SettingsEffects.AudioRouting));
        Assert.True(effects.HasFlag(SettingsEffects.MicrophoneTurnedOff));
        Assert.False(Changed(AppSettings.CreateDefault(), s => s.EnableMicrophone = true).HasFlag(SettingsEffects.MicrophoneTurnedOff));
    }

    [Fact]
    public void TrayStartupMattersToWindowsStartupOnlyWhenStartupIsOn()
    {
        var off = AppSettings.CreateDefault();
        Assert.Equal(SettingsEffects.BackgroundReplay, Changed(off, s => s.StartMinimizedToTray = true));
        var on = AppSettings.CreateDefault();
        on.StartWithWindows = true;
        Assert.Equal(SettingsEffects.BackgroundReplay | SettingsEffects.WindowsStartup, Changed(on, s => s.StartMinimizedToTray = true));
    }

    private static SettingsEffects Changed(AppSettings before, Action<AppSettings> change)
    {
        var after = Clone(before);
        change(after);
        return SettingsChangeRules.Diff(before, after);
    }

    internal static AppSettings Clone(AppSettings settings) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
}

public class SettingsPageDefaultsTests
{
    [Fact]
    public void EachPageResetsOnlyItsOwnFields()
    {
        var defaults = AppSettings.CreateDefault();
        foreach (string page in SettingsPageDefaults.Pages)
        {
            var custom = Customised();
            var expected = SettingsChangeRulesTests.Clone(custom);
            SettingsPageDefaults.Apply(page, custom, defaults);
            // Something changed, and the change is confined to this page's effects.
            Assert.NotEqual(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(custom));
            Assert.Equal(custom.ApprovedGameProfiles.Count, expected.ApprovedGameProfiles.Count); // Saved games are kept.
            Assert.Equal(custom.DetectedGames.Count, expected.DetectedGames.Count);
        }
    }

    [Fact]
    public void ShortcutsAndSharingReturnToTheirDefaults()
    {
        var defaults = AppSettings.CreateDefault();
        var custom = Customised();
        SettingsPageDefaults.Apply(SettingsPageDefaults.Shortcuts, custom, defaults);
        Assert.Equal("Ctrl+Shift+F9", custom.CaptureToggleHotkey);
        Assert.Equal("Ctrl+Shift+F8", custom.SaveReplayHotkey);
        Assert.Empty(custom.ExtraSaveHotkeys);
        Assert.Equal("", custom.RewindHotkey);
        Assert.Equal(50, custom.DiscordTargetSizeMb); // Another page's field is untouched.
        SettingsPageDefaults.Apply(SettingsPageDefaults.Sharing, custom, defaults);
        Assert.Equal(20, custom.DiscordTargetSizeMb);
        Assert.Equal("", custom.MaskedWebhookUrl);
        Assert.Throws<ArgumentOutOfRangeException>(() => SettingsPageDefaults.Apply("About", custom, defaults));
    }

    private static AppSettings Customised()
    {
        var s = AppSettings.CreateDefault();
        s.ReplayDurationSeconds = 90; s.AllowSoftwareFallback = false; RecordingProfiles.TryApply(RecordingProfiles.Smooth, s);
        s.AutoStartReplayForGames = true; s.IgnoredGameExes = ["cs2.exe"];
        s.ApprovedGameProfiles = [new ApprovedGameProfile { Id = Guid.NewGuid(), Name = "Game", ExecutablePath = @"C:\Games\Game.exe", Enabled = true }];
        s.DetectedGames = [new DetectedGame { Name = "Valorant", ExecutableName = "VALORANT-Win64-Shipping.exe" }];
        s.SeparateGameAudioAutomatically = false; s.EnableMicrophone = true; s.MicrophoneDeviceId = "mic";
        s.CaptureToggleHotkey = "Alt+F9"; s.SaveReplayHotkey = "Alt+F8"; s.RewindHotkey = "Alt+F11";
        s.SoundModuleEnabled = true; s.GamingModeEnabled = false; s.SoundQuickPanelFromTray = false; s.ShowAirPodsBattery = false;
        s.MicMuteHotkey = "Alt+F12";
        s.ExtraSaveHotkeys = [new() { Chord = "Alt+F7", Seconds = 15 }];
        s.StorageCapEnabled = true; s.StorageCapGb = 300; s.OriginalsFolder = @"D:\Clips"; s.ExportsFolder = @"D:\Exports";
        s.DiscordTargetSizeMb = 50; s.AutoPrepareShareFile = "Never"; s.CopyAfterExport = false; s.MaskedWebhookUrl = "x";
        s.StartWithWindows = true; s.ShowResourceUsage = false; s.ClipSavedSoundTone = "Quiet"; s.FailureSoundEnabled = false;
        return s;
    }
}

public class StoragePresentationTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void SegmentsAreFractionsOfTheDriveAndOtherIsTheRestOfTheUsedSpace()
    {
        var breakdown = new StorageBreakdown(212 * Gb, 38 * Gb, Gb, 1000 * Gb, 351 * Gb, @"D:\");
        var segments = StoragePresentation.Segments(breakdown);
        Assert.Equal(["clips", "exports", "cache", "other"], segments.Select(s => s.Key));
        Assert.Equal(["Flick clips", "Discord exports", "Previews", "Other files"], segments.Select(s => s.Label));
        Assert.Equal(0.212, segments[0].Fraction, 3);
        Assert.Equal((1000 - 351 - 212 - 38 - 1) * Gb, segments[3].Bytes);
        Assert.True(segments.Sum(s => s.Fraction) <= 1);
        Assert.Equal("Space used on D:", StoragePresentation.Heading(breakdown));
        Assert.Equal("Free: 351 GB of 1000 GB. Linked folders are indexed in place and not counted here.",
            StoragePresentation.FreeNote(breakdown));
    }

    [Fact]
    public void UnknownDriveStillProducesALegend()
    {
        var segments = StoragePresentation.Segments(new StorageBreakdown(3 * Gb, Gb, 0, 0, 0, ""));
        Assert.Equal(0.75, segments[0].Fraction, 3);
        Assert.Equal(0, segments[3].Bytes);
        Assert.Equal("Space used", StoragePresentation.Heading(new StorageBreakdown(0, 0, 0, 0, 0, "")));
    }

    [Theory]
    [InlineData(0L, "0 MB")]
    [InlineData(340L * 1024 * 1024, "340 MB")]
    [InlineData(1288490189L, "1.2 GB")]
    [InlineData(212L * 1024 * 1024 * 1024, "212 GB")]
    [InlineData(1024L * 1024 * 1024 * 1024, "1 TB")]
    public void FormatsSizesLikeExplorer(long bytes, string text) =>
        Assert.Equal(text, StoragePresentation.FormatBytes(bytes));

    [Fact]
    public void CapIsUnreachableWhenFavoritesAndImportedClipsAloneExceedIt()
    {
        var clips = new[]
        {
            Clip(40, favorite: true),
            Clip(30, favorite: false),
            Clip(50, favorite: false, imported: true),
        };
        long used = 120 * Gb;
        Assert.True(StoragePresentation.CapReachable(clips, used, 100 * Gb));   // Removing the 30 GB clip fits.
        Assert.False(StoragePresentation.CapReachable(clips, used, 80 * Gb));   // 90 GB can never go.
        Assert.Equal(90 * Gb, StoragePresentation.MinimumReachableBytes(clips, used));
        Assert.True(StoragePresentation.CapReachable(clips, 50 * Gb, 80 * Gb)); // Under the cap already.
        Assert.Equal("Favorites and imported clips use 90 GB, more than this limit. Raise it to 90 GB or more.",
            StoragePresentation.CapWarning(90 * Gb));
    }

    [Fact]
    public void CapSliderSnapsToTenGigabyteSteps()
    {
        Assert.Equal(250, StoragePresentation.SnapCapGb(247));
        Assert.Equal(10, StoragePresentation.SnapCapGb(1));
        Assert.Equal(940, StoragePresentation.CapMaximumGb(931 * Gb + 1, 200));
        Assert.Equal(100, StoragePresentation.CapMaximumGb(0, 50));
        Assert.Equal(300, StoragePresentation.CapMaximumGb(0, 300));
        Assert.Equal(100, StoragePresentation.SuggestedCapGb(95 * Gb));
        Assert.Equal("Currently 250 GB of 300 GB", StoragePresentation.CapUsage(250 * Gb, 300));
        Assert.Equal("2 folders · 46 clips, indexed without copying", StoragePresentation.LinkedFoldersSummary(2, 46));
        Assert.Equal("1 folder · 1 clip, indexed without copying", StoragePresentation.LinkedFoldersSummary(1, 1));
    }

    private static ClipMetadata Clip(int gb, bool favorite, bool imported = false) => new()
    {
        Id = Guid.NewGuid().ToString("N"), FileSizeBytes = gb * Gb, IsFavorite = favorite,
        SourceKind = imported ? "Imported" : "Flick", CreatedAt = DateTime.UtcNow
    };
}

public class DetectedGamesTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RecordAddsNewGamesNewestFirstAndSkipsRepeatsWithinADay()
    {
        var valorant = new RecognizedGame("Valorant", @"C:\Riot Games\VALORANT\live\VALORANT-Win64-Shipping.exe", GameRecognitionSource.KnownTitle);
        var first = DetectedGames.Record([], valorant, Now)!;
        Assert.Equal("VALORANT-Win64-Shipping.exe", Assert.Single(first).ExecutableName);
        Assert.Null(DetectedGames.Record(first, valorant, Now.AddHours(3)));             // Nothing to write.
        Assert.NotNull(DetectedGames.Record(first, valorant, Now.AddDays(2)));           // Refresh the sighting.
        var cs = new RecognizedGame("Counter-Strike 2", @"D:\Steam\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe",
            GameRecognitionSource.LauncherLibrary);
        var second = DetectedGames.Record(first, cs, Now.AddMinutes(5))!;
        Assert.Equal(["cs2.exe", "VALORANT-Win64-Shipping.exe"], second.Select(g => g.ExecutableName));
        Assert.Null(DetectedGames.Record(second, cs with { Source = GameRecognitionSource.ApprovedProfile }, Now.AddDays(3)));
    }

    [Fact]
    public void HistoryIsBounded()
    {
        var history = new List<DetectedGame>();
        for (int i = 0; i < DetectedGames.MaxHistory + 5; i++)
            history = DetectedGames.Record(history, new RecognizedGame("Game " + i, $@"C:\Games\G{i}\g{i}.exe",
                GameRecognitionSource.LauncherLibrary), Now.AddMinutes(i))!;
        Assert.Equal(DetectedGames.MaxHistory, history.Count);
        Assert.Equal("g36.exe", history[0].ExecutableName);
    }

    [Fact]
    public void IgnoreListUsesExecutableNamesCaseInsensitively()
    {
        var ignored = DetectedGames.SetIgnored([], @"C:\Games\Cs2\CS2.exe", true);
        Assert.Equal(["CS2.exe"], ignored);
        Assert.True(DetectedGames.IsIgnored("cs2.exe", ignored));
        Assert.True(DetectedGames.IsIgnored(@"D:\other\cs2.EXE", ignored));
        Assert.Single(DetectedGames.SetIgnored(ignored, "cs2.exe", true)); // No duplicates.
        Assert.Empty(DetectedGames.SetIgnored(ignored, "cs2.exe", false));
        Assert.Equal(["a.exe"], DetectedGames.CleanIgnored(["a.exe", "", "A.EXE", null]));
    }

    [Fact]
    public void RowsMergeHistoryWithLibraryGamesAndFlagOverridesAndIgnores()
    {
        var history = new List<DetectedGame>
        {
            new() { Name = "Valorant", ExecutableName = "VALORANT-Win64-Shipping.exe", ExecutablePath = @"C:\Riot Games\v.exe", LastSeenUtc = Now },
        };
        var library = new[] { ("cs2.exe", "Counter-Strike 2"), ("valorant-win64-shipping.exe", "Old name"), ("", "Nothing") };
        var profiles = new[] { new ApprovedGameProfile { Id = Guid.NewGuid(), Name = "CS", ExecutablePath = @"D:\Steam\cs2.exe", Enabled = true } };
        var rows = DetectedGames.Rows(history, library, ["cs2.exe"], profiles);
        Assert.Equal(["Counter-Strike 2", "Valorant"], rows.Select(r => r.Name));
        Assert.True(rows[0].Ignored);
        Assert.True(rows[0].HasOverride);
        Assert.True(rows[0].FromLibrary);
        Assert.False(rows[1].Ignored);
        Assert.False(rows[1].FromLibrary);
    }

    [Fact]
    public void IgnoredGamesAreNotRecognisedButApprovedProfilesStillWin()
    {
        var process = new GameProcessIdentity(@"C:\Riot Games\VALORANT\live\VALORANT-Win64-Shipping.exe", 42, 99);
        var window = new GameWindowObservation(process, 7, "VALORANT", "UnrealWindow", true, false, false, false, 1920, 1080, IsForeground: true);
        var modes = new GameDetectionModes(false, true);
        Assert.Equal(GameDetectionReason.Eligible, AutoGameRecognizer.Evaluate(modes, [], window, 1, @"C:\Flick\Flick.exe").Reason);
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(modes, [], window, 1, @"C:\Flick\Flick.exe",
            ignoredExecutables: ["valorant-win64-shipping.exe"]).Reason);
        var profile = new ApprovedGameProfile { Id = Guid.NewGuid(), Name = "Valorant", ExecutablePath = process.ExecutablePath, Enabled = true };
        var approved = AutoGameRecognizer.Evaluate(new GameDetectionModes(true, true), [profile], window, 1, @"C:\Flick\Flick.exe",
            ignoredExecutables: ["VALORANT-Win64-Shipping.exe"]);
        Assert.Equal(GameDetectionReason.Eligible, approved.Reason);
        Assert.Same(profile, approved.Profile);
    }

    [Fact]
    public void LoadClampsTheGamesLists()
    {
        string dir = Path.Combine(Path.GetTempPath(), "flick-games-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "settings.json");
            var settings = AppSettings.CreateDefault();
            settings.IgnoredGameExes = ["a.exe", "A.EXE", @"C:\x\b.exe", ""];
            settings.DetectedGames = [new DetectedGame { Name = "", ExecutableName = "x.exe" },
                new DetectedGame { Name = "Game", ExecutableName = "g.exe", LastSeenUtc = Now }];
            File.WriteAllText(file, JsonSerializer.Serialize(settings));
            var loaded = AppSettings.LoadExistingFile(file);
            Assert.Equal(["a.exe", "b.exe"], loaded.IgnoredGameExes);
            Assert.Equal("g.exe", Assert.Single(loaded.DetectedGames).ExecutableName);
            Assert.False(loaded.RequiresExplicitSettingsSave); // A clamp, not a repair.
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void OlderFilesWithoutTheGamesListsStillLoad()
    {
        string dir = Path.Combine(Path.GetTempPath(), "flick-games-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "settings.json");
            File.WriteAllText(file, "{\"SchemaVersion\":4,\"ReplayDurationSeconds\":45}");
            var loaded = AppSettings.LoadExistingFile(file);
            Assert.Equal(45, loaded.ReplayDurationSeconds);
            Assert.Empty(loaded.IgnoredGameExes);
            Assert.Empty(loaded.DetectedGames);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class MeterDemandTests
{
    [Fact]
    public void TwoViewersNeverSwitchEachOtherOff()
    {
        var demand = new MeterDemand();
        Assert.True(demand.Set(MeterDemand.Pill, true));
        Assert.False(demand.Set(MeterDemand.Pill, true));
        Assert.True(demand.Set(MeterDemand.AudioSettings, true));
        Assert.True(demand.Set(MeterDemand.AudioSettings, false));
        Assert.True(demand.Any); // The pill still wants levels.
        Assert.True(demand.ShouldEnable(true, "Armed", false));
        Assert.True(demand.Set(MeterDemand.Pill, false));
        Assert.False(demand.ShouldEnable(true, "Armed", false));
    }

    [Theory]
    [InlineData(true, "Buffering", false, true)]
    [InlineData(false, "Armed", false, false)]
    [InlineData(true, "Off", false, false)]
    [InlineData(true, "Armed", true, false)]
    public void MetersRunOnlyOnScreenWhileReplayRuns(bool present, string status, bool test, bool enabled)
    {
        var demand = new MeterDemand();
        demand.Set(MeterDemand.AudioSettings, true);
        Assert.Equal(enabled, demand.ShouldEnable(present, status, test));
    }
}

public class ToastTextTests
{
    [Fact]
    public void SavedDetailShowsTheGameAndDuration()
    {
        Assert.Equal("Valorant · 0:30", ToastText.SavedDetail("Valorant", 30));
        Assert.Equal("1:05", ToastText.SavedDetail("", 64.6));
        Assert.Equal("Clip saved", ToastText.Saved);
        Assert.Equal("Clip not saved", ToastText.NotSaved);
        Assert.Equal("Copy for Discord", ToastText.CopyForDiscord);
        Assert.Equal(TimeSpan.FromSeconds(4), ToastText.SavedDuration);
    }

    [Fact]
    public void FailureDetailKeepsTheFirstLineOnly()
    {
        Assert.Equal("The disk is full.", ToastText.FailureDetail("The disk is full.\nDetails"));
        Assert.Equal("Check Flick for details.", ToastText.FailureDetail(" "));
        Assert.Equal(96, ToastText.FailureDetail(new string('x', 200)).Length);
    }
}

public class GameAutomationChoiceTests
{
    [Theory]
    // master, approvedOnly, hasProfiles → GameDetectionEnabled, AutoStart
    [InlineData(false, false, true, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, false, false, false, true)]
    [InlineData(true, false, true, true, true)]
    [InlineData(true, true, true, true, false)]
    public void ChoicesMapOntoTheTwoConsents(bool master, bool approvedOnly, bool profiles, bool detection, bool autoStart)
    {
        var modes = GameAutomationChoice.For(master, approvedOnly, profiles);
        Assert.Equal((detection, autoStart), modes);
        Assert.Equal(master, GameAutomationChoice.MasterOn(detection, autoStart));
    }

    [Fact]
    public void ApprovedOnlyNeedsAnEnabledGame() =>
        Assert.Null(GameAutomationChoice.For(true, true, false));

    [Fact]
    public void ExistingApprovedOnlyUsersShowAsOnWithApprovedOnly()
    {
        Assert.True(GameAutomationChoice.MasterOn(true, false));
        Assert.True(GameAutomationChoice.ApprovedOnly(true, false));
        Assert.False(GameAutomationChoice.ApprovedOnly(true, true));
    }

    [Fact]
    public void RemovingTheLastGameTurnsProfilesOffButKeepsZeroSetup()
    {
        Assert.Equal((false, true), GameAutomationChoice.AfterProfilesChanged(true, true, false));
        Assert.Equal((false, false), GameAutomationChoice.AfterProfilesChanged(true, false, false));
        Assert.Equal((false, false), GameAutomationChoice.AfterProfilesChanged(false, false, true)); // Off stays off.
    }

    [Fact]
    public void OnlyAddingAGameMayWidenConsent()
    {
        Assert.Equal((true, true), GameAutomationChoice.AfterProfilesChanged(false, true, true, adding: true));
        Assert.Equal((false, true), GameAutomationChoice.AfterProfilesChanged(false, true, true)); // An edit never does.
        Assert.Equal((false, false), GameAutomationChoice.AfterProfilesChanged(false, false, true, adding: true)); // Master off.
        Assert.Equal((true, true), GameAutomationChoice.AfterProfilesChanged(true, true, true));
    }

    [Fact]
    public void TheNoteShowsOnlyWhenReplayWontStartOnItsOwn()
    {
        // On and healthy: no note, even though the view model's first status still reads "off".
        Assert.Null(GameAutomationChoice.WontStartReason(true, false, false, "Automatic game replay is off."));
        Assert.Null(GameAutomationChoice.WontStartReason(true, false, false, "Waiting for a game."));
        Assert.Equal("Replay won't start on its own while this is off.",
            GameAutomationChoice.WontStartReason(false, false, false, "Waiting for a game."));
        Assert.Equal("Replay won't start on its own until you review Settings.",
            GameAutomationChoice.WontStartReason(true, true, false, null));
        // Paused or failed: the live explanation is the reason.
        Assert.Equal("Automatic replay paused. Review Games settings to resume.",
            GameAutomationChoice.WontStartReason(true, false, true, "Automatic replay paused. Review Games settings to resume."));
        Assert.Equal("Replay won't start on its own right now. Start replay to retry.",
            GameAutomationChoice.WontStartReason(true, false, true, " "));
    }
}

public class GameSessionRulesTests
{
    private const string Active = @"C:\Games\Live\live.exe";
    private static readonly ApprovedGameProfile LiveProfile = new()
        { Id = Guid.NewGuid(), Name = "Live", ExecutablePath = Active, Enabled = true, QualityPreset = "Balanced" };
    private static readonly ApprovedGameProfile Other = new()
        { Id = Guid.NewGuid(), Name = "Other", ExecutablePath = @"C:\Games\Other\other.exe", Enabled = true };

    private static GamePreferences Prefs(bool detection = true, bool auto = true, ApprovedGameProfile[]? profiles = null,
        string[]? ignored = null) => new(detection, auto, profiles ?? [LiveProfile, Other], ignored ?? []);

    [Fact]
    public void EditsToTheLiveGameWaitForItToEnd()
    {
        var applied = Prefs();
        Assert.Equal(GameSessionImpact.None, GameSessionRules.Impact(applied, Prefs(), Active, LiveProfile.Id));
        Assert.Equal(GameSessionImpact.Consent, GameSessionRules.Impact(applied, Prefs(auto: false), Active, LiveProfile.Id));
        Assert.Equal(GameSessionImpact.ActiveProfile, GameSessionRules.Impact(applied,
            Prefs(profiles: [LiveProfile with { QualityPreset = "Smooth" }, Other]), Active, LiveProfile.Id));
        Assert.Equal(GameSessionImpact.ActiveProfile, GameSessionRules.Impact(applied, Prefs(profiles: [Other]), Active, LiveProfile.Id));
        Assert.Equal(GameSessionImpact.ActiveIgnore, GameSessionRules.Impact(applied, Prefs(ignored: ["LIVE.exe"]), Active, LiveProfile.Id));
        Assert.Equal("Applies after this game", GameSessionRules.AppliesAfterThisGame);
    }

    [Fact]
    public void EditsToOtherGamesApplyNow()
    {
        var applied = Prefs();
        Assert.Equal(GameSessionImpact.None, GameSessionRules.Impact(applied,
            Prefs(profiles: [LiveProfile, Other with { AllowMicrophone = true }], ignored: ["cs2.exe"]), Active, LiveProfile.Id));
    }

    [Fact]
    public void AddingAnEntryForTheLiveZeroSetupGameWaits()
    {
        var applied = Prefs(profiles: [Other]);
        var added = LiveProfile with { Id = Guid.NewGuid() };
        Assert.Equal(GameSessionImpact.ActiveProfile, GameSessionRules.Impact(applied, Prefs(profiles: [Other, added]), Active, null));
    }
}

public class StorageCapPromptTests
{
    [Fact]
    public void PromptNamesTheClipsAndSize()
    {
        const long gb = 1024L * 1024 * 1024;
        Assert.Equal("Move 3 clips · 4.2 GB to the Recycle Bin?", StoragePresentation.CapRemovalPrompt(3, (long)(4.2 * gb)));
        Assert.Equal("Move 1 clip · 512 MB to the Recycle Bin?", StoragePresentation.CapRemovalPrompt(1, 512L * 1024 * 1024));
        var clips = new[] { new ClipMetadata { FileSizeBytes = gb, ExportedFileSizeBytes = gb / 2 }, new ClipMetadata { FileSizeBytes = gb } };
        Assert.Equal(gb * 5 / 2, StoragePresentation.RemovalBytes(clips));
        Assert.Equal("Move to Recycle Bin", StoragePresentation.CapRemovalConfirm);
    }
}
