using System;
using System.IO;
using System.Text.Json;
using LocalClip.Core.Models;
using LocalClip.Core.Storage;
using Xunit;

namespace LocalClip.Core.Tests;

public sealed class SettingsRecoveryTests
{
    [Fact]
    public void DamagedSettingsArePreservedInsteadOfSilentlyOverwritten()
    {
        string path = Path.Combine(Path.GetTempPath(), "flick-settings-" + Guid.NewGuid().ToString("N") + ".json");
        const string damaged = "{NOT_VALID_JSON";
        try
        {
            File.WriteAllText(path, damaged);
            var loaded = AppSettings.LoadExistingFile(path);
            Assert.False(loaded.StartArmed);
            Assert.False(loaded.EnableMicrophone);
            Assert.Equal(30, loaded.ReplayDurationSeconds);
            Assert.Equal(20, loaded.DiscordTargetSizeMb);
            Assert.Contains("NOT overwritten", loaded.LoadWarning);
            Assert.True(loaded.RequiresExplicitSettingsSave);
            Assert.Equal(damaged, File.ReadAllText(path));
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void OutOfRangePersistedValuesCannotCrashCaptureHeader()
    {
        string path = Path.Combine(Path.GetTempPath(), "flick-settings-" + Guid.NewGuid().ToString("N") + ".json");
        const string raw = "{\"SchemaVersion\":1,\"ReplayDurationSeconds\":0,\"DiscordTargetSizeMb\":999,\"EnableMicrophone\":true}";
        try
        {
            File.WriteAllText(path, raw);
            var loaded = AppSettings.LoadExistingFile(path);
            Assert.Equal(30, loaded.ReplayDurationSeconds);
            Assert.Equal(20, loaded.DiscordTargetSizeMb);
            Assert.False(loaded.EnableMicrophone);
            Assert.False(loaded.StartArmed);
            Assert.True(Path.IsPathFullyQualified(loaded.OriginalsFolder));
            Assert.True(Path.IsPathFullyQualified(loaded.ExportsFolder));
            Assert.NotEmpty(loaded.LoadWarning);
            Assert.True(loaded.RequiresExplicitSettingsSave);
            Assert.Equal(raw, File.ReadAllText(path)); // Recovery is in-memory only.
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void ValidSettingsSurviveIsolatedReloadWithNoUnrequestedWrite()
    {
        string path = Path.Combine(Path.GetTempPath(), "flick-settings-" + Guid.NewGuid().ToString("N") + ".json");
        const string raw = "{\"SchemaVersion\":2,\"ReplayDurationSeconds\":60,\"DiscordTargetSizeMb\":10,\"EnableMicrophone\":true,\"OriginalsFolder\":\"C:\\\\Videos\\\\Originals\",\"ExportsFolder\":\"C:\\\\Videos\\\\Exports\"}";
        try
        {
            File.WriteAllText(path, raw);
            var loaded = AppSettings.LoadExistingFile(path);
            Assert.Equal(60, loaded.ReplayDurationSeconds);
            Assert.Equal(10, loaded.DiscordTargetSizeMb);
            Assert.True(loaded.EnableMicrophone);
            Assert.Equal("", loaded.LoadWarning);
            Assert.False(loaded.RequiresExplicitSettingsSave);
            Assert.Equal(raw, File.ReadAllText(path));
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void AutomaticCaptureSourceWriteDoesNotReplaceMalformedSettings()
    {
        string path = Path.Combine(Path.GetTempPath(), "flick-settings-" + Guid.NewGuid().ToString("N") + ".json");
        const string damaged = "{NOT_VALID_JSON";
        try
        {
            File.WriteAllText(path, damaged);
            var settings = AppSettings.LoadExistingFile(path);
            settings.MonitorIndex = 3; // Simulate initial target discovery.
            settings.SaveToFile(path); // Non-interactive save is blocked.
            Assert.Equal(damaged, File.ReadAllText(path));
            Assert.True(settings.RequiresExplicitSettingsSave);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void RepairedValuesAreOnlyPersistedAfterExplicitUserReview()
    {
        string path = Path.Combine(Path.GetTempPath(), "flick-settings-" + Guid.NewGuid().ToString("N") + ".json");
        const string invalid = "{\"SchemaVersion\":2,\"ReplayDurationSeconds\":0,\"DiscordTargetSizeMb\":0}";
        try
        {
            File.WriteAllText(path, invalid);
            var settings = AppSettings.LoadExistingFile(path);
            Assert.True(settings.RequiresExplicitSettingsSave);
            settings.MonitorIndex = 2;
            settings.SaveToFile(path);
            Assert.Equal(invalid, File.ReadAllText(path));

            // The real Settings dialog does this only after its staged copy
            // has successfully completed a user-initiated Save.
            settings.MarkExplicitSettingsSaveCompleted();
            settings.SaveToFile(path);
            var restored = AppSettings.LoadExistingFile(path);
            Assert.False(restored.RequiresExplicitSettingsSave);
            Assert.Equal(2, restored.MonitorIndex);
            Assert.Equal(30, restored.ReplayDurationSeconds);
            Assert.Equal(20, restored.DiscordTargetSizeMb);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void MissingPrimaryRecoversFromBackupWithoutWritingDefaults()
    {
        string folder = Path.Combine(Path.GetTempPath(), "flick-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "settings.json");
        try
        {
            var good = AppSettings.CreateDefault();
            good.ReplayDurationSeconds = 50;
            File.WriteAllText(DurableJson.BackupPath(path), JsonSerializer.Serialize(good));

            var loaded = AppSettings.Load(path);

            Assert.Equal(50, loaded.ReplayDurationSeconds);
            Assert.True(loaded.RecoveredFromBackup); // The restored-settings banner and review row.
            Assert.True(loaded.RequiresExplicitSettingsSave);
            Assert.False(File.Exists(path)); // Nothing written until the user keeps it.
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }

    [Fact]
    public void FirstRunWithNoFilesWritesDefaults()
    {
        string folder = Path.Combine(Path.GetTempPath(), "flick-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "settings.json");
        try
        {
            var loaded = AppSettings.Load(path);
            Assert.False(loaded.RequiresExplicitSettingsSave);
            Assert.True(File.Exists(path));
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }

    [Theory]
    [InlineData("WhenIdle", "WhenIdle")]
    [InlineData("Never", "Never")]
    [InlineData("never", "Never")]
    [InlineData("Always", "WhenIdle")]
    [InlineData("", "WhenIdle")]
    public void AutoPrepareShareFileIsClampedOnLoad(string stored, string expected)
    {
        string path = Path.Combine(Path.GetTempPath(), "flick-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var settings = AppSettings.CreateDefault();
            settings.AutoPrepareShareFile = stored;
            File.WriteAllText(path, JsonSerializer.Serialize(settings));
            var loaded = AppSettings.LoadExistingFile(path);
            Assert.Equal(expected, loaded.AutoPrepareShareFile);
            Assert.False(loaded.RequiresExplicitSettingsSave); // A clamp, not a repair.
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void FirstRunWithUnwritablePathFailsSoftWithLoadWarning()
    {
        string blockerFile = Path.Combine(Path.GetTempPath(), "flick-blocker-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blockerFile, "not a directory");
        string unwritablePath = Path.Combine(blockerFile, "settings.json");
        try
        {
            var loaded = AppSettings.Load(unwritablePath);
            Assert.False(string.IsNullOrWhiteSpace(loaded.LoadWarning));
            Assert.Equal(30, loaded.ReplayDurationSeconds);
        }
        finally { try { File.Delete(blockerFile); } catch { } }
    }
}
