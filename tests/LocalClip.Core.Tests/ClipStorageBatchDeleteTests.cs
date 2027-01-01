using System.Text.Json;
using LocalClip.Core.Models;
using LocalClip.Core.Storage;

namespace LocalClip.Core.Tests;

/// <summary>The shelf's batch delete: one shell operation, one index write, main's rollback contract.</summary>
public sealed class ClipStorageBatchDeleteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Flick-Batch-Delete-" + Guid.NewGuid().ToString("N"));
    private readonly string _metadata;
    private readonly AppSettings _settings = new();

    public ClipStorageBatchDeleteTests()
    {
        Directory.CreateDirectory(_root);
        _metadata = Path.Combine(_root, "Metadata");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string Media(string name)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        return path;
    }

    [Fact]
    public void DeletesOwnedOriginalsRemovesImportsAndReportsUnknownIds()
    {
        var storage = new ClipStorage(_settings, metadataDirectory: _metadata);
        var folder = storage.ConnectFolder(_root);
        string export = Media("a-20MB.mp4");
        var a = new ClipMetadata { OriginalFilePath = Media("a.mkv"), ExportedFilePath = export };
        var b = new ClipMetadata { OriginalFilePath = Media("b.mkv") };
        var missing = new ClipMetadata { OriginalFilePath = Path.Combine(_root, "already-gone.mkv") };
        var imported = new ClipMetadata { OriginalFilePath = Media("imported.mkv"), SourceKind = "Imported", ConnectedFolderId = folder.Id };
        var kept = new ClipMetadata { OriginalFilePath = Media("kept.mkv") };
        foreach (var clip in new[] { a, b, missing, imported, kept }) storage.AddOrUpdateClip(clip);

        var result = storage.DeleteClips(new[] { a.Id, b.Id, missing.Id, imported.Id, "no-such-id", a.Id }, moveToRecycleBin: false);

        Assert.Equal(new[] { a.Id, b.Id, missing.Id, imported.Id }.OrderBy(x => x), result.Removed.OrderBy(x => x));
        Assert.Equal(new[] { "no-such-id" }, result.Failed);
        Assert.Equal(1, result.ImportedRemoved);
        Assert.False(File.Exists(a.OriginalFilePath));
        Assert.False(File.Exists(b.OriginalFilePath));
        Assert.False(File.Exists(export)); // A Flick original's export goes with it, as in DeleteClip.
        Assert.True(File.Exists(imported.OriginalFilePath)); // Imported files are never deleted.
        Assert.Equal(kept.Id, Assert.Single(storage.GetAllClips()).Id);

        var restarted = new ClipStorage(_settings, metadataDirectory: _metadata);
        Assert.Equal(kept.Id, Assert.Single(restarted.GetAllClips()).Id);
        using var sources = JsonDocument.Parse(File.ReadAllText(Path.Combine(_metadata, "connected_sources.json")));
        Assert.Single(sources.RootElement.GetProperty("IgnoredImportedPaths").EnumerateArray());
    }

    [Fact]
    public void RecycleOnlyKeepsAnOriginalTheRecycleBinWouldNotTake()
    {
        var storage = new ClipStorage(_settings, metadataDirectory: _metadata);
        var clip = new ClipMetadata { OriginalFilePath = Media("cap.mkv") };
        storage.AddOrUpdateClip(clip);
        bool recyclable = RecycleBinProbe.WillRecycle(clip.OriginalFilePath); // false off Windows or without a bin

        var result = storage.DeleteClips(new[] { clip.Id }, moveToRecycleBin: true, recycleOnly: true);

        if (recyclable)
        {
            Assert.Equal(new[] { clip.Id }, result.Removed);
            Assert.False(File.Exists(clip.OriginalFilePath));
        }
        else
        {
            Assert.Empty(result.Removed);
            Assert.Equal(new[] { clip.Id }, result.Failed);
            Assert.True(File.Exists(clip.OriginalFilePath)); // Never destroyed, never asked about.
            Assert.Equal(clip.Id, Assert.Single(storage.GetAllClips()).Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexWriteFailureRestoresTheLibrary(bool includeImported)
    {
        var storage = new ClipStorage(_settings, metadataDirectory: _metadata);
        var folder = storage.ConnectFolder(_root);
        var imported = new ClipMetadata { OriginalFilePath = Media("imported.mkv"), SourceKind = "Imported", ConnectedFolderId = folder.Id };
        var gone = new ClipMetadata { OriginalFilePath = Path.Combine(_root, "gone.mkv") }; // nothing to delete on disk
        storage.AddOrUpdateClip(imported);
        storage.AddOrUpdateClip(gone);
        string index = Path.Combine(_metadata, "clips_index.json");
        byte[] before = File.ReadAllBytes(index);
        string blocked = index + ".tmp";
        Directory.CreateDirectory(blocked); // Blocks the atomic index write only.

        var ids = includeImported ? new[] { gone.Id, imported.Id } : new[] { gone.Id };
        Exception? failure = Record.Exception(() => storage.DeleteClips(ids, moveToRecycleBin: false));

        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString() ?? "Expected the blocked index write to fail");
        Assert.Equal(2, storage.GetAllClips().Count);
        Assert.Equal(before, File.ReadAllBytes(index));
        Assert.True(File.Exists(imported.OriginalFilePath));
        Assert.NotNull(storage.FindByPath(imported.OriginalFilePath)); // The path index was not touched either.

        Directory.Delete(blocked);
        var result = storage.DeleteClips(ids, moveToRecycleBin: false);
        Assert.Equal(ids.Length, result.Removed.Count);
        Assert.Equal(includeImported ? 0 : 1, new ClipStorage(_settings, metadataDirectory: _metadata).GetAllClips().Count);
    }

    [Fact]
    public void FileOperationRunsWithoutTheLibraryLockAndPendingClipsAreSkipped()
    {
        var storage = new ClipStorage(_settings, metadataDirectory: _metadata);
        var target = new ClipMetadata { OriginalFilePath = Media("target.mkv") };
        var other = new ClipMetadata { OriginalFilePath = Media("other.mkv") };
        storage.AddOrUpdateClip(target);
        storage.AddOrUpdateClip(other);
        bool hookRan = false;
        storage.BeforeBatchFileOperation = marked =>
        {
            hookRan = true;
            Assert.Equal(new[] { target.Id }, marked);
            // Another thread can use the library while the shell operation would run.
            var read = Task.Run(() => storage.GetAllClips().Count);
            Assert.True(read.Wait(TimeSpan.FromSeconds(5)), "The library lock was held during the file operation.");
            Assert.Equal(2, read.Result);
            // The pending clip cannot be deleted twice or mutated while deletion is in flight.
            Assert.False(Task.Run(() => storage.DeleteClip(target.Id, moveToRecycleBin: false)).Result);
            Assert.Equal(new[] { target.Id }, Task.Run(() => storage.DeleteClips(new[] { target.Id }, moveToRecycleBin: false)).Result.Failed);
            Assert.False(Task.Run(() => storage.TryUpdateExistingClip(target, target.OriginalFilePath, target.ConnectedFolderId, c => c.Title = "ShouldNotCommit")).Result);
            var replacement = new ClipMetadata { Id = target.Id, OriginalFilePath = target.OriginalFilePath, Title = "ShouldNotOverwrite" };
            Assert.True(Task.Run(() => storage.AddOrUpdateClip(replacement)).Wait(TimeSpan.FromSeconds(5)));
            Assert.Same(target, storage.GetClipById(target.Id));
            Assert.True(File.Exists(target.OriginalFilePath)); // Nothing moved before the shell operation.
        };

        var result = storage.DeleteClips(new[] { target.Id }, moveToRecycleBin: false);

        Assert.True(hookRan);
        Assert.Equal(new[] { target.Id }, result.Removed);
        Assert.False(File.Exists(target.OriginalFilePath));
        Assert.Equal(other.Id, Assert.Single(storage.GetAllClips()).Id);
        storage.BeforeBatchFileOperation = null;
        Assert.True(storage.DeleteClip(other.Id, moveToRecycleBin: false)); // The pending mark was released.
    }

    [Fact]
    public void AnEntryChangedDuringTheFileOperationStays()
    {
        var storage = new ClipStorage(_settings, metadataDirectory: _metadata);
        var clip = new ClipMetadata { OriginalFilePath = Media("moving.mkv") };
        storage.AddOrUpdateClip(clip);
        string relocated = Media("relocated.mkv");
        storage.BeforeBatchFileOperation = _ => clip.OriginalFilePath = relocated;

        var result = storage.DeleteClips(new[] { clip.Id }, moveToRecycleBin: false);

        Assert.Empty(result.Removed);
        Assert.Equal(new[] { clip.Id }, result.Failed); // The entry now points at another file; it is kept.
        Assert.Single(storage.GetAllClips());
        Assert.True(File.Exists(relocated));
    }

    [Fact]
    public void NothingToRemoveWritesNothing()
    {
        var storage = new ClipStorage(_settings, metadataDirectory: _metadata);
        storage.AddOrUpdateClip(new ClipMetadata { OriginalFilePath = Media("a.mkv") });
        string index = Path.Combine(_metadata, "clips_index.json");
        var stamp = File.GetLastWriteTimeUtc(index);
        var result = storage.DeleteClips(new[] { "unknown" }, moveToRecycleBin: false);
        Assert.Empty(result.Removed);
        Assert.Equal(new[] { "unknown" }, result.Failed);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(index));
    }
}
