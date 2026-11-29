using System.Text.Json;
using LocalClip.Core.Models;
using LocalClip.Core.Storage;

namespace LocalClip.Core.Tests;

/// <summary>The shelf's batch favorite: one durable index write for the whole batch (final review I3).</summary>
public sealed class ClipStorageUpdateClipsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Flick-Update-Clips-" + Guid.NewGuid().ToString("N"));
    private readonly string _metadata;
    private readonly AppSettings _settings = new();

    public ClipStorageUpdateClipsTests()
    {
        Directory.CreateDirectory(_root);
        _metadata = Path.Combine(_root, "Metadata");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Index => Path.Combine(_metadata, "clips_index.json");

    private (ClipStorage Storage, ClipMetadata[] Clips) Library(int count)
    {
        var storage = new ClipStorage(_settings, metadataDirectory: _metadata);
        var clips = Enumerable.Range(0, count)
            .Select(i => new ClipMetadata { OriginalFilePath = Path.Combine(_root, $"clip{i}.mkv") }).ToArray();
        foreach (var clip in clips) storage.AddOrUpdateClip(clip);
        return (storage, clips);
    }

    private static int Favorites(string file)
    {
        var clips = JsonSerializer.Deserialize<List<ClipMetadata>>(File.ReadAllText(file))!;
        return clips.Count(clip => clip.IsFavorite);
    }

    [Fact]
    public void BatchIsOneDurableWrite()
    {
        var (storage, clips) = Library(3);
        foreach (var clip in clips) clip.IsFavorite = true;

        Assert.Equal(3, storage.UpdateClips(clips));

        Assert.Equal(3, Favorites(Index));
        // The previous good copy is the library before the batch: there was no per-clip write in between.
        Assert.Equal(0, Favorites(DurableJson.BackupPath(Index)));
        var restarted = new ClipStorage(_settings, metadataDirectory: _metadata);
        Assert.All(restarted.GetAllClips(), clip => Assert.True(clip.IsFavorite));
    }

    [Fact]
    public void UnindexedClipsAreSkippedAndNothingIsWrittenForAnEmptyBatch()
    {
        var (storage, clips) = Library(2);
        var stranger = new ClipMetadata { OriginalFilePath = Path.Combine(_root, "stranger.mkv"), IsFavorite = true };
        clips[0].IsFavorite = true;
        DateTime before = File.GetLastWriteTimeUtc(Index);

        Assert.Equal(0, storage.UpdateClips(new[] { stranger }));
        Assert.Equal(before, File.GetLastWriteTimeUtc(Index));
        Assert.Equal(1, storage.UpdateClips(new[] { clips[0], stranger, clips[0] }));
        Assert.Equal(2, storage.GetAllClips().Count); // The stranger is never added.
        Assert.Null(storage.GetClipById(stranger.Id));
    }

    [Fact]
    public void WriteFailureRestoresEveryEntryAndThrows()
    {
        var (storage, clips) = Library(2);
        byte[] onDisk = File.ReadAllBytes(Index);
        var replacements = clips.Select(clip => new ClipMetadata
        {
            Id = clip.Id, OriginalFilePath = clip.OriginalFilePath, Title = "replaced", IsFavorite = true
        }).ToArray();
        Directory.CreateDirectory(Index + ".tmp"); // Blocks the atomic index write only.

        Assert.ThrowsAny<Exception>(() => storage.UpdateClips(replacements));

        Assert.All(storage.GetAllClips(), clip => Assert.Contains(clip, clips));
        Assert.Equal(onDisk, File.ReadAllBytes(Index));
    }
}
