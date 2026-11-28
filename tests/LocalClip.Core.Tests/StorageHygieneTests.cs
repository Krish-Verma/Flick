using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace LocalClip.Core.Tests;

public class StorageHygieneTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flick-sh-" + Guid.NewGuid().ToString("N"));
    public StorageHygieneTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void ReadyShareFile_UsesValidatedTrim()
    {
        string original = Path.Combine(_dir, "a.mkv");
        File.WriteAllText(original, "x");
        string exportsDir = Path.Combine(_dir, "Exports");
        Directory.CreateDirectory(exportsDir);
        string exported = Path.Combine(exportsDir, ShareExportNaming.ForOriginal(original, 10));
        File.WriteAllText(exported, "mp4data");

        var clip = new ClipMetadata
        {
            OriginalFilePath = original, DurationSeconds = 10, TrimStartSeconds = 1,
            TrimEndSeconds = 10.2, // 0.2 s past the duration
        };
        var norm = TrimValidator.Normalize(clip.TrimStartSeconds, clip.TrimEndSeconds, clip.DurationSeconds);
        clip.LastExportFingerprint = ExportFingerprint.Compute(original, norm.Start, norm.End,
            clip.AudioTracks, 10);
        clip.ExportedFilePath = exported;
        clip.ExportedFileSizeBytes = new FileInfo(exported).Length;
        clip.IsExportReady = true;

        Assert.True(ReadyShareFile.TryGet(clip, 10, out var path));
        Assert.Equal(exported, path);
    }

    [Fact]
    public void TrimValidator_Normalize_ClampsEndToDuration()
    {
        Assert.Equal((1d, 10d), TrimValidator.Normalize(1, 10.2, 10));
        Assert.Equal((0d, 10d), TrimValidator.Normalize(-0.01, 0, 10));
    }

    [Fact]
    public void DeleteClip_RemovesThumbnailAndSprite()
    {
        var storage = new ClipStorage(AppSettings.CreateDefault(), metadataDirectory: _dir);
        string original = Path.Combine(_dir, "b.mkv");
        File.WriteAllText(original, "x");
        var clip = new ClipMetadata { OriginalFilePath = original, Title = "b" };
        string thumb = Path.Combine(_dir, "Thumbnails", clip.Id + ".jpg");
        string sprite = ClipLibraryPaths.SpritePathFor(_dir, clip.Id);
        Assert.Equal(Path.Combine(_dir, "sprites", clip.Id + ".jpg"), sprite);
        Directory.CreateDirectory(Path.GetDirectoryName(sprite)!);
        File.WriteAllText(thumb, "t");
        File.WriteAllText(sprite, "s");
        clip.ThumbnailPath = thumb;
        storage.AddOrUpdateClip(clip);

        Assert.True(storage.DeleteClip(clip.Id, moveToRecycleBin: false));

        Assert.False(File.Exists(original));
        Assert.False(File.Exists(thumb));
        Assert.False(File.Exists(sprite));
    }

    [Fact]
    public void FindByPath_IsCaseInsensitiveDictionaryLookup()
    {
        var storage = new ClipStorage(AppSettings.CreateDefault(), metadataDirectory: _dir);
        string original = Path.Combine(_dir, "Clip One.mkv");
        var clip = new ClipMetadata { OriginalFilePath = original, Title = "c" };
        storage.AddOrUpdateClip(clip);
        Assert.Same(clip, storage.FindByPath(original.ToUpperInvariant()));

        string moved = Path.Combine(_dir, "Moved.mkv");
        clip.OriginalFilePath = moved;
        storage.AddOrUpdateClip(clip);
        Assert.Null(storage.FindByPath(original));
        Assert.Same(clip, storage.FindByPath(moved.ToLowerInvariant()));

        storage.DeleteClip(clip.Id, moveToRecycleBin: false);
        Assert.Null(storage.FindByPath(moved));
    }
}
