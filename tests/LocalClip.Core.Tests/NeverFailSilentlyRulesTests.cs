using System.Globalization;
using System.Text.Json;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace LocalClip.Core.Tests;

public class SaveLengthTrimTests
{
    [Theory]
    [InlineData(30.0, 15, 15.0, 30.0)]
    [InlineData(120.0, 60, 60.0, 120.0)]
    [InlineData(30.0, 30, 0.0, 30.0)]   // as long as the clip: whole clip
    [InlineData(12.5, 15, 0.0, 12.5)]   // longer than the clip: whole clip
    [InlineData(30.0, 0, 0.0, 30.0)]    // unusable request: whole clip
    [InlineData(30.0, -5, 0.0, 30.0)]
    public void ForLastSecondsTrimsToTheTailWithoutTouchingTheOriginal(double duration, int seconds, double start, double end)
    {
        var trim = SaveLengthTrim.ForLastSeconds(duration, seconds);
        Assert.Equal(start, trim.Start, 6);
        Assert.Equal(end, trim.End, 6);
        Assert.True(TrimValidator.Validate(trim.Start, trim.End, duration).IsValid);
    }

    [Fact]
    public void ForLastSecondsHandlesUnknownDurations()
    {
        Assert.Equal((0d, 0d), SaveLengthTrim.ForLastSeconds(double.NaN, 15));
        Assert.Equal((0d, 0d), SaveLengthTrim.ForLastSeconds(0, 15));
        Assert.False(SaveLengthTrim.Trims(10, 15));
        Assert.True(SaveLengthTrim.Trims(30, 15));
    }

    [Fact]
    public void ValidLengthsAreFiveToOneHundredTwentySeconds()
    {
        Assert.False(SaveLengthTrim.IsValidLength(4));
        Assert.True(SaveLengthTrim.IsValidLength(5));
        Assert.True(SaveLengthTrim.IsValidLength(120));
        Assert.False(SaveLengthTrim.IsValidLength(121));
    }
}

public class StorageAlertsTests
{
    [Fact]
    public void LowDiskIsStrictlyUnderFiveGigabytesOnAKnownDrive()
    {
        long gb = StorageAlerts.BytesPerGb;
        Assert.True(StorageAlerts.IsLowDisk(5 * gb - 1, 500 * gb));
        Assert.False(StorageAlerts.IsLowDisk(5 * gb, 500 * gb));
        Assert.True(StorageAlerts.IsLowDisk(0, 500 * gb));
        Assert.False(StorageAlerts.IsLowDisk(0, 0));        // unknown drive
        Assert.False(StorageAlerts.IsLowDisk(-1, 500 * gb));
    }

    [Fact]
    public void LowDiskMessageUsesTheSpecTextWithOneDecimal()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal("Your clips drive is almost full (3.2 GB left).",
                StorageAlerts.LowDiskMessage((long)(3.2 * StorageAlerts.BytesPerGb)));
            Assert.Equal("Your clips drive is almost full (0 GB left).", StorageAlerts.LowDiskMessage(0));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void CapBytesClampsToTheValidRange()
    {
        Assert.Equal(200 * StorageAlerts.BytesPerGb, StorageAlerts.CapBytes(200));
        Assert.Equal(StorageAlerts.BytesPerGb, StorageAlerts.CapBytes(0));
        Assert.False(StorageAlerts.IsValidCapGb(0));
        Assert.True(StorageAlerts.IsValidCapGb(200));
    }

    [Theory]
    [InlineData("Off", TrayIconState.Off)]
    [InlineData("Starting", TrayIconState.On)]
    [InlineData("Buffering", TrayIconState.On)]
    [InlineData("Armed", TrayIconState.On)]
    [InlineData("Stopping", TrayIconState.On)]
    [InlineData("Faulted", TrayIconState.Fault)]
    [InlineData("", TrayIconState.Off)]
    public void TrayIconStateFollowsCaptureStatus(string status, TrayIconState expected) =>
        Assert.Equal(expected, TrayIconRules.For(status));
}

public class SettingsValidationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flick-sv-" + Guid.NewGuid().ToString("N"));
    public SettingsValidationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private AppSettings Valid() => new()
    {
        OriginalsFolder = Path.Combine(_dir, "Originals"),
        ExportsFolder = Path.Combine(_dir, "Exports"),
        TempFolder = Path.Combine(_dir, "Temp")
    };

    [Fact]
    public void DefaultsAreValid() => Assert.Null(SettingsValidation.Validate(Valid()));

    [Fact]
    public void RejectsMainsFormRulesOnTheModel()
    {
        var s = Valid(); s.ReplayDurationSeconds = 10;
        Assert.Equal("Choose 15–120 seconds.", SettingsValidation.Validate(s));
        s = Valid(); s.DiscordTargetSizeMb = 0;
        Assert.Equal("Choose a file limit from 1 to 250 MB.", SettingsValidation.Validate(s));
        s = Valid(); s.SaveReplayHotkey = s.CaptureToggleHotkey;
        Assert.Equal("Choose two different valid shortcuts.", SettingsValidation.Validate(s));
        s = Valid(); s.ExportsFolder = s.OriginalsFolder;
        Assert.Equal("Choose separate folders for clips and exports.", SettingsValidation.Validate(s));
        s = Valid(); s.EnableDiscordWebhook = true;
        Assert.Equal("Enter a valid Discord webhook or turn off direct posting.", SettingsValidation.Validate(s));
        s = Valid(); s.StorageCapGb = 0;
        Assert.NotNull(SettingsValidation.Validate(s));
        s = Valid(); s.AutoPrepareShareFile = "Always";
        Assert.Equal("Choose when to prepare share files.", SettingsValidation.Validate(s));
        s = Valid(); s.AudioMode = "Bogus";
        Assert.NotNull(SettingsValidation.Validate(s));
    }

    [Fact]
    public void ExtraShortcutsMustBeDistinctValidAndAtMostTwo()
    {
        var s = Valid();
        s.ExtraSaveHotkeys = [new() { Chord = "Ctrl+Shift+F7", Seconds = 15 }, new() { Chord = "Ctrl+Shift+F6", Seconds = 60 }];
        s.MarkMomentHotkey = "Ctrl+Shift+F5";
        s.RewindHotkey = "Ctrl+Shift+F4";
        Assert.Null(SettingsValidation.Validate(s));

        s.RewindHotkey = "shift+ctrl+f8"; // same chord as Save clip, different spelling
        Assert.Equal("shift+ctrl+f8 is already used by another Flick shortcut.", SettingsValidation.Validate(s));
        s.RewindHotkey = "";
        s.ExtraSaveHotkeys[1].Seconds = 3;
        Assert.Equal("Choose 5–120 seconds for each save-length shortcut.", SettingsValidation.Validate(s));
        s.ExtraSaveHotkeys[1].Seconds = 30;
        s.ExtraSaveHotkeys.Add(new() { Chord = "Ctrl+Shift+F3", Seconds = 20 });
        Assert.Equal("Use at most two extra save shortcuts.", SettingsValidation.Validate(s));
    }

    [Fact]
    public void ValidateAllReportsEveryProblemInOrder()
    {
        var s = Valid(); s.ReplayDurationSeconds = 10; s.StorageCapGb = 0;
        var all = SettingsValidation.ValidateAll(s);
        Assert.Equal(2, all.Count);
        Assert.Equal("Choose 15–120 seconds.", all[0]);
        Assert.Equal(SettingsValidation.Validate(s), all[0]);
    }

    [Fact]
    public void IntroducedProblemsComparesFullSetsSoANewProblemIsNotHiddenBehindAnOldOne()
    {
        var before = Valid(); before.ReplayDurationSeconds = 10; // pre-existing, reported first
        var after = Valid(); after.ReplayDurationSeconds = 10; after.AutoPrepareShareFile = "Always";
        Assert.Equal(new[] { "Choose when to prepare share files." }, SettingsValidation.IntroducedProblems(before, after));
        var unrelated = Valid(); unrelated.ReplayDurationSeconds = 10; unrelated.CopyAfterExport = false;
        Assert.Empty(SettingsValidation.IntroducedProblems(before, unrelated));
    }

    [Fact]
    public void UsesTheSuppliedChordParser()
    {
        var s = Valid(); s.MarkMomentHotkey = "F5";
        Assert.Equal("F5 can't be used as a shortcut.",
            SettingsValidation.Validate(s, chord => chord.Contains("Ctrl"), (a, b) => a == b));
    }

    [Fact]
    public void LoadClampsExtraSaveShortcutsToTwoWithoutTreatingItAsARepair()
    {
        var s = Valid();
        s.ExtraSaveHotkeys = [new() { Chord = "Ctrl+Shift+F7" }, new() { Chord = "Ctrl+Shift+F6" }, new() { Chord = "Ctrl+Shift+F5" }];
        string path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(s));
        var loaded = AppSettings.LoadExistingFile(path);
        Assert.Equal(2, loaded.ExtraSaveHotkeys.Count);
        Assert.Equal("Ctrl+Shift+F6", loaded.ExtraSaveHotkeys[1].Chord);
        Assert.False(loaded.RequiresExplicitSettingsSave);
        Assert.False(loaded.RecoveredFromBackup);
    }

    [Fact]
    public void LoadFromBackupIsFlaggedForTheRecoveredSettingsBanner()
    {
        var s = Valid();
        string path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(DurableJson.BackupPath(path), JsonSerializer.Serialize(s));
        File.WriteAllText(path, "{ torn");
        var loaded = AppSettings.LoadExistingFile(path);
        Assert.True(loaded.RecoveredFromBackup);
        Assert.True(loaded.RequiresExplicitSettingsSave);
        loaded.MarkExplicitSettingsSaveCompleted();
        Assert.False(loaded.RecoveredFromBackup);
    }
}

public class ErrorReportThrottleTests
{
    private static readonly DateTime T0 = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FirstSightingIsLoggedInFullAndRepeatsBecomeACounter()
    {
        var throttle = new ErrorReportThrottle();
        string key = ErrorReportThrottle.KeyFor("System.InvalidOperationException", "boom");
        Assert.Equal(new ErrorLogDecision(true, null), throttle.Observe(key, T0));
        for (int i = 1; i <= 5; i++)
            Assert.Equal(new ErrorLogDecision(false, null), throttle.Observe(key, T0.AddSeconds(i)));
        // The sixth repeat crosses the 10 s summary interval.
        Assert.Equal(new ErrorLogDecision(false, "(repeated 6 times)"), throttle.Observe(key, T0.AddSeconds(10)));
        Assert.Equal(new ErrorLogDecision(false, null), throttle.Observe(key, T0.AddSeconds(11)));
    }

    [Fact]
    public void ADifferentErrorIsLoggedInFullAndFlushesThePreviousCount()
    {
        var throttle = new ErrorReportThrottle();
        throttle.Observe("A|x", T0);
        throttle.Observe("A|x", T0.AddSeconds(1));
        throttle.Observe("A|x", T0.AddSeconds(2));
        Assert.Equal(new ErrorLogDecision(true, "Previous error (repeated 2 times)"), throttle.Observe("B|y", T0.AddSeconds(3)));
        Assert.Equal(new ErrorLogDecision(true, null), throttle.Observe("A|x", T0.AddSeconds(4)));
    }

    [Fact]
    public void BannerIsPostedAtMostOncePerTenSeconds()
    {
        var throttle = new ErrorReportThrottle();
        Assert.True(throttle.TryPostBanner(T0));
        Assert.False(throttle.TryPostBanner(T0.AddSeconds(9.9)));
        Assert.True(throttle.TryPostBanner(T0.AddSeconds(10)));
        Assert.False(throttle.TryPostBanner(T0.AddSeconds(12)));
    }
}
