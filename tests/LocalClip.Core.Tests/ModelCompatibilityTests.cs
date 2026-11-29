using System.Text.Json;
using LocalClip.Core.Models;
using LocalClip.Core.Storage;

namespace LocalClip.Core.Tests;

public class ModelCompatibilityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flick-mc-" + Guid.NewGuid().ToString("N"));
    public ModelCompatibilityTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void LegacySettingsJson_LoadsWithNewDefaults()
    {
        var s = JsonSerializer.Deserialize<AppSettings>("{\"SchemaVersion\":3,\"ReplayDurationSeconds\":30}")!;
        Assert.Equal("WhenIdle", s.AutoPrepareShareFile);
        Assert.False(s.StorageCapEnabled);
        Assert.Equal(200, s.StorageCapGb);
        Assert.Empty(s.ExtraSaveHotkeys);
        Assert.Equal("", s.MarkMomentHotkey);
        Assert.Equal("", s.RewindHotkey);
        Assert.True(s.CopyAfterExport);
        Assert.True(s.FailureSoundEnabled);
        Assert.False(s.HasCompletedFirstRun);
        Assert.Equal(15, new SaveLengthHotkey().Seconds);
    }

    [Fact]
    public void LegacyIndexJson_LoadsWithNewFields()
    {
        string file = Path.Combine(_dir, "clips_index.json");
        string clipFile = Path.Combine(_dir, "x.mkv");
        File.WriteAllText(clipFile, "x");
        var legacy = new System.Text.Json.Nodes.JsonArray(
            JsonSerializer.SerializeToNode(new ClipMetadata { OriginalFilePath = clipFile, Title = "t" })!.AsObject());
        var obj = legacy[0]!.AsObject();
        foreach (var k in new[] { "GameName", "GameExe", "IsFavorite", "Markers" }) obj.Remove(k);
        File.WriteAllText(file, legacy.ToJsonString());
        var storage = new ClipStorage(AppSettings.CreateDefault(), metadataDirectory: _dir);
        var clip = Assert.Single(storage.GetAllClips());
        Assert.Equal("", clip.GameName);
        Assert.Equal("", clip.GameExe);
        Assert.False(clip.IsFavorite);
        Assert.Empty(clip.Markers);
        Assert.Equal("", storage.LastLoadWarning);
    }

    [Fact]
    public void ClipMetadata_RaisesPropertyChanged_ForTitleAndFavorite()
    {
        var clip = new ClipMetadata();
        var raised = new List<string?>();
        clip.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        clip.Title = "a";
        clip.IsFavorite = true;
        clip.GameName = "g";
        clip.GameExe = "g.exe";
        clip.IsExportReady = true;
        clip.ExportedFilePath = "p";
        clip.ExportedFileSizeBytes = 5;
        foreach (var n in new[] { "Title", "IsFavorite", "GameName", "GameExe", "IsExportReady", "ExportedFilePath", "ExportedFileSizeBytes" })
            Assert.Contains(n, raised);
    }

    [Fact]
    public void Index_LoadsFromBak_WithWarning_AndStaysWritable()
    {
        string file = Path.Combine(_dir, "clips_index.json");
        string clipFile = Path.Combine(_dir, "y.mkv");
        File.WriteAllText(clipFile, "x");
        DurableJson.Save(file, new List<ClipMetadata> { new() { OriginalFilePath = clipFile, Title = "one" } });
        DurableJson.Save(file, new List<ClipMetadata> { new() { OriginalFilePath = clipFile, Title = "two" } });
        File.WriteAllText(file, "{ torn");
        var reloaded = new ClipStorage(AppSettings.CreateDefault(), metadataDirectory: _dir);
        Assert.Equal("Your clip library was restored from a backup.", reloaded.LastLoadWarning);
        var clip = Assert.Single(reloaded.GetAllClips());
        Assert.Equal("one", clip.Title);
        Assert.True(reloaded.RenameClip(clip.Id, "renamed")); // writable, not read-only
    }

    [Fact]
    public void Index_LoadsFromBak_WhenPrimaryMissing()
    {
        string file = Path.Combine(_dir, "clips_index.json");
        string clipFile = Path.Combine(_dir, "z.mkv");
        File.WriteAllText(clipFile, "x");
        DurableJson.Save(file, new List<ClipMetadata> { new() { OriginalFilePath = clipFile, Title = "one" } });
        DurableJson.Save(file, new List<ClipMetadata> { new() { OriginalFilePath = clipFile, Title = "two" } });
        File.Delete(file);
        var reloaded = new ClipStorage(AppSettings.CreateDefault(), metadataDirectory: _dir);
        Assert.Equal("Your clip library was restored from a backup.", reloaded.LastLoadWarning);
        var clip = Assert.Single(reloaded.GetAllClips());
        Assert.Equal("one", clip.Title);
        Assert.True(reloaded.RenameClip(clip.Id, "renamed"));
    }

    [Fact]
    public void Index_BakStaysValid_AfterRecoveryAndOneSave()
    {
        string file = Path.Combine(_dir, "clips_index.json");
        string clipFile = Path.Combine(_dir, "w.mkv");
        File.WriteAllText(clipFile, "x");
        DurableJson.Save(file, new List<ClipMetadata> { new() { OriginalFilePath = clipFile, Title = "one" } });
        DurableJson.Save(file, new List<ClipMetadata> { new() { OriginalFilePath = clipFile, Title = "two" } });
        File.WriteAllText(file, "{ torn");
        var reloaded = new ClipStorage(AppSettings.CreateDefault(), metadataDirectory: _dir);
        Assert.True(reloaded.RenameClip(reloaded.GetAllClips()[0].Id, "after"));
        var bak = JsonSerializer.Deserialize<List<ClipMetadata>>(File.ReadAllText(file + ".bak"));
        Assert.Equal("one", Assert.Single(bak!).Title);
    }

    [Fact]
    public void Settings_SaveUsesBak_AndLoadFallsBackToBak()
    {
        string path = Path.Combine(_dir, "settings.json");
        var s = AppSettings.CreateDefault();
        s.ReplayDurationSeconds = 30; s.SaveToFile(path);
        s.ReplayDurationSeconds = 45; s.SaveToFile(path);
        Assert.True(File.Exists(path + ".bak"));
        File.WriteAllText(path, "");
        var loaded = AppSettings.LoadExistingFile(path);
        Assert.Equal(30, loaded.ReplayDurationSeconds);
        // The damaged primary is only replaced by an explicit, reviewed Save.
        Assert.True(loaded.RequiresExplicitSettingsSave);
        Assert.Contains("restored the last good copy", loaded.LoadWarning);
    }
}
