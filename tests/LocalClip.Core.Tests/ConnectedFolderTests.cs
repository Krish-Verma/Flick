using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Storage;
using Xunit;

namespace LocalClip.Core.Tests;

public sealed class ConnectedFolderTests
{
    private sealed class Sandbox : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(),
            "FlickLibraryTests", Guid.NewGuid().ToString("N"));
        public string Media => Path.Combine(Root, "Existing Videos");
        public string Metadata => Path.Combine(Root, "Metadata");

        public Sandbox()
        {
            Directory.CreateDirectory(Media);
            Directory.CreateDirectory(Metadata);
        }

        public string Video(string name = "moment.MKV")
        {
            string path = Path.Combine(Media, name);
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4, 5 });
            return path;
        }

        public ClipStorage Storage() => new(AppSettings.CreateDefault(),
            metadataDirectory: Metadata);

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch { /* Never harm files outside the dedicated test directory. */ }
        }
    }

    [Fact]
    public void ConnectedFolderPersistsAfterRestartWithNoVideoCopy()
    {
        using var env = new Sandbox();
        var original = env.Video();
        var folder = env.Storage().ConnectFolder(env.Media);
        var restarted = env.Storage();
        var entries = restarted.GetConnectedFolders();
        Assert.Single(entries);
        Assert.Equal(folder.Id, entries[0].Id);
        Assert.Equal(env.Media, entries[0].Path);
        Assert.True(File.Exists(original));
        Assert.Equal(5, new FileInfo(original).Length);
    }

    [Fact]
    public void OfflineSourceAndMetadataSurviveRestart()
    {
        using var env = new Sandbox();
        var file = env.Video();
        var db = env.Storage();
        var folder = db.ConnectFolder(env.Media);
        db.AddOrUpdateClip(new ClipMetadata
        {
            OriginalFilePath = file,
            SourceKind = "Imported",
            SourceLabel = "Existing Videos",
            ConnectedFolderId = folder.Id,
            Title = "Saved Moment",
            DurationSeconds = 29.9
        });

        var moved = Path.Combine(env.Root, "Disconnected");
        Directory.Move(env.Media, moved);
        var restarted = env.Storage();
        Assert.Single(restarted.GetAllClips());
        Assert.False(restarted.GetAllClips()[0].IsAvailable);
        Assert.Equal("Offline", restarted.GetAllClips()[0].LibraryStatus);
        Assert.Single(restarted.GetConnectedFolders());
        Assert.False(restarted.GetConnectedFolders()[0].IsAvailable);
    }

    [Fact]
    public async Task RemovingImportedClipNeverDeletesOriginalOrExportAndIgnoresRescan()
    {
        using var env = new Sandbox();
        var file = env.Video();
        var export = Path.Combine(env.Root, "share.mp4");
        File.WriteAllText(export, "user-created-export");
        var db = env.Storage();
        var folder = db.ConnectFolder(env.Media);
        var clip = new ClipMetadata
        {
            OriginalFilePath = file,
            SourceKind = "Imported",
            ConnectedFolderId = folder.Id,
            Title = "Imported Moment",
            ExportedFilePath = export
        };
        db.AddOrUpdateClip(clip);

        Assert.True(db.DeleteClip(clip.Id));
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(export));
        Assert.Empty(db.GetAllClips());

        var restarted = env.Storage();
        var result = await restarted.ScanConnectedFolderAsync(folder.Id);
        Assert.Equal(1, result.TotalDiscovered);
        Assert.Equal(1, result.Ignored);
        Assert.Equal(0, result.Imported);
        Assert.True(File.Exists(file));
        Assert.True(File.Exists(export));
    }

    [Fact]
    public void UnlinkingFolderRemovesItsEntriesOnlyNeverDeletesVideos()
    {
        using var env = new Sandbox();
        var imported = env.Video();
        var flick = Path.Combine(env.Root, "own.mkv");
        File.WriteAllText(flick, "original");
        var db = env.Storage();
        var folder = db.ConnectFolder(env.Media);
        db.AddOrUpdateClip(new ClipMetadata
        {
            OriginalFilePath = imported, ConnectedFolderId = folder.Id,
            SourceKind = "Imported"
        });
        db.AddOrUpdateClip(new ClipMetadata { OriginalFilePath = flick });
        Assert.True(db.DisconnectFolder(folder.Id));
        Assert.Empty(db.GetConnectedFolders());
        Assert.Single(db.GetAllClips());
        Assert.Equal(flick, db.GetAllClips()[0].OriginalFilePath);
        Assert.True(File.Exists(imported));
        Assert.True(File.Exists(flick));
    }

    [Fact]
    public void BoundedRecursiveDiscoveryFindsSubfoldersButNoOtherFiles()
    {
        using var env = new Sandbox();
        env.Video("first.mp4");
        var inner = Path.Combine(env.Media, "Game A");
        Directory.CreateDirectory(inner);
        File.WriteAllBytes(Path.Combine(inner, "last.mkv"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(inner, "notes.txt"), "not a video");
        var top = ClipLibraryPaths.DiscoverVideos(env.Media, includeSubfolders: false);
        var all = ClipLibraryPaths.DiscoverVideos(env.Media, includeSubfolders: true);
        Assert.Single(top);
        Assert.Equal(2, all.Count);
        Assert.All(all, x => Assert.True(ClipLibraryPaths.IsSupportedVideo(x)));
    }

    [Fact]
    public void ReconnectIsIdempotentAndFolderRootIsNotAccepted()
    {
        using var env = new Sandbox();
        var db = env.Storage();
        var a = db.ConnectFolder(env.Media);
        var b = db.ConnectFolder(env.Media + Path.DirectorySeparatorChar);
        Assert.Equal(a.Id, b.Id);
        Assert.Single(db.GetConnectedFolders());
        Assert.Throws<ArgumentException>(() =>
            ClipLibraryPaths.ValidateImportRoot(Path.GetPathRoot(env.Media)!));
    }

    [Fact]
    public void InvalidAndRelativePathsAreRejectedEarly()
    {
        Assert.False(ClipLibraryPaths.IsSupportedVideo("readme.txt"));
        Assert.True(ClipLibraryPaths.IsSupportedVideo("capture.MP4"));
        Assert.True(ClipLibraryPaths.IsSupportedVideo("capture.mkv"));
        Assert.Throws<ArgumentException>(() => ClipLibraryPaths.Normalize("relative/folder"));
    }

    [Fact]
    public void CancellingFolderDiscoveryDoesNotRemoveAnyFile()
    {
        using var env = new Sandbox();
        var video = env.Video();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            ClipLibraryPaths.DiscoverVideos(env.Media, true, cts.Token));
        Assert.True(File.Exists(video));
    }
    [Fact]
    public void DamagedClipIndexIsPreservedInsteadOfOverwritten()
    {
        using var env = new Sandbox();
        var original = Path.Combine(env.Metadata, "clips_index.json");
        const string badContents = "{THIS IS NOT A VALID CLIP INDEX";
        File.WriteAllText(original, badContents);
        var db = env.Storage();
        Assert.Contains("preserved", db.LastLoadWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidDataException>(() => db.AddOrUpdateClip(new ClipMetadata
        {
            OriginalFilePath = env.Video()
        }));
        Assert.Equal(badContents, File.ReadAllText(original));
    }

    [Fact]
    public void DamagedLinkedFolderRegistryIsPreservedInsteadOfOverwritten()
    {
        using var env = new Sandbox();
        var original = Path.Combine(env.Metadata, "connected_sources.json");
        const string badContents = "{UNREADABLE FOLDER METADATA";
        File.WriteAllText(original, badContents);
        var db = env.Storage();
        Assert.Contains("preserved", db.LastLoadWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidDataException>(() => db.ConnectFolder(env.Media));
        Assert.Equal(badContents, File.ReadAllText(original));
    }

    [Fact]
    public void LinkedFolderIdentityPreventsAccidentalExternalDeletionEvenWithLegacyKind()
    {
        using var env = new Sandbox();
        var original = env.Video("legacy-clip.mkv");
        var db = env.Storage();
        var folder = db.ConnectFolder(env.Media);
        var imported = new ClipMetadata
        {
            OriginalFilePath = original, SourceKind = "Flick",
            ConnectedFolderId = folder.Id
        };
        Assert.True(imported.IsImported);
        db.AddOrUpdateClip(imported);
        Assert.True(db.DeleteClip(imported.Id));
        Assert.True(File.Exists(original));
        Assert.Empty(db.GetAllClips());
    }

    [Theory]
    [InlineData("{CORRUPT JSON")]
    [InlineData("")]
    public void CorruptOrEmptyLinkedFolderRegistryRecoversFromBackup(string damagedPrimary)
    {
        using var env = new Sandbox();
        string second = Path.Combine(env.Root, "Second Folder");
        Directory.CreateDirectory(second);
        var db = env.Storage();
        var firstFolder = db.ConnectFolder(env.Media);
        db.ConnectFolder(second); // Creates connected_sources.json.bak containing firstFolder.

        string sourcesPath = Path.Combine(env.Metadata, "connected_sources.json");
        Assert.True(File.Exists(DurableJson.BackupPath(sourcesPath)));
        File.WriteAllText(sourcesPath, damagedPrimary);

        var recovered = env.Storage();
        var restoredFolder = Assert.Single(recovered.GetConnectedFolders());
        Assert.Equal(firstFolder.Id, restoredFolder.Id);
        Assert.Contains("backup", recovered.LastLoadWarning, StringComparison.OrdinalIgnoreCase);

        // Primary was repaired from the validated backup so new links can still be persisted.
        var readded = recovered.ConnectFolder(second);
        Assert.Equal(2, env.Storage().GetConnectedFolders().Count);
        Assert.Equal(second, readded.Path);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"Folders\":null,\"IgnoredImportedPaths\":[]}")]
    [InlineData("{\"Folders\":[null],\"IgnoredImportedPaths\":[]}")]
    [InlineData("{\"Folders\":[],\"IgnoredImportedPaths\":[null]}")]
    public void NullEntriesInLinkedFolderRegistryAreRejectedAndPreserved(string badJson)
    {
        using var env = new Sandbox();
        string sourcesPath = Path.Combine(env.Metadata, "connected_sources.json");
        File.WriteAllText(sourcesPath, badJson);

        var db = env.Storage();
        Assert.Empty(db.GetConnectedFolders());
        Assert.Contains("preserved", db.LastLoadWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidDataException>(() => db.ConnectFolder(env.Media));
        Assert.Equal(badJson, File.ReadAllText(sourcesPath));
    }

    [Fact]
    public async Task DisconnectingParentFolderPreservesIgnoredTombstonesCoveredByRemainingNestedFolder()
    {
        using var env = new Sandbox();
        string nestedDir = Path.Combine(env.Media, "Valorant");
        string siblingDir = Path.Combine(env.Media, "Other");
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(siblingDir);

        string nestedClipFile = Path.Combine(nestedDir, "ace.mkv");
        string otherClipFile = Path.Combine(siblingDir, "clutch.mkv");
        File.WriteAllBytes(nestedClipFile, [1, 2, 3, 4]);
        File.WriteAllBytes(otherClipFile, [1, 2, 3, 4]);

        var db = env.Storage();
        var parentFolder = db.ConnectFolder(env.Media, includeSubfolders: true);
        var nestedFolder = db.ConnectFolder(nestedDir, includeSubfolders: true);

        var nestedClip = new ClipMetadata
        {
            OriginalFilePath = nestedClipFile,
            SourceKind = "Imported",
            ConnectedFolderId = nestedFolder.Id
        };
        var otherClip = new ClipMetadata
        {
            OriginalFilePath = otherClipFile,
            SourceKind = "Imported",
            ConnectedFolderId = parentFolder.Id
        };
        db.AddOrUpdateClip(nestedClip);
        db.AddOrUpdateClip(otherClip);
        Assert.True(db.DeleteClip(nestedClip.Id));
        Assert.True(db.DeleteClip(otherClip.Id));

        Assert.True(db.DisconnectFolder(parentFolder.Id));

        var restarted = env.Storage();
        var scan = await restarted.ScanConnectedFolderAsync(nestedFolder.Id);
        Assert.Equal(1, scan.TotalDiscovered);
        Assert.Equal(1, scan.Ignored);
        Assert.Equal(0, scan.Imported);

        string sourcesPath = Path.Combine(env.Metadata, "connected_sources.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(sourcesPath));
        var ignored = doc.RootElement.GetProperty("IgnoredImportedPaths")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Single(ignored);
        Assert.Equal(ClipLibraryPaths.Normalize(nestedClipFile), ignored[0], ignoreCase: true);
    }

    [Fact]
    public void ReconnectingFolderWithDifferentIncludeSubfoldersUpdatesAndPersists()
    {
        using var env = new Sandbox();
        var db = env.Storage();
        var initial = db.ConnectFolder(env.Media, includeSubfolders: false);
        Assert.False(initial.IncludeSubfolders);

        var updated = db.ConnectFolder(env.Media, includeSubfolders: true);
        Assert.Equal(initial.Id, updated.Id);
        Assert.True(updated.IncludeSubfolders);

        var restarted = env.Storage();
        var persisted = Assert.Single(restarted.GetConnectedFolders());
        Assert.Equal(initial.Id, persisted.Id);
        Assert.True(persisted.IncludeSubfolders);
    }

    [Fact]
    public async Task RescanMediaFolderSkipsCorruptFileAndRegistersValidOnes()
    {
        using var env = new Sandbox();
        string badPath = env.Video("01_bad.mkv");
        string goodPath = env.Video("02_good.mkv");
        var storage = new ClipStorage(AppSettings.CreateDefault(),
            new SelectiveTestProber(goodPath), metadataDirectory: env.Metadata);

        await storage.RescanMediaFolderAsync(env.Media);

        var registered = Assert.Single(storage.GetAllClips());
        Assert.Equal(ClipLibraryPaths.Normalize(goodPath), registered.OriginalFilePath, ignoreCase: true);
        Assert.True(File.Exists(badPath));
    }

    [Fact]
    public async Task RescanMediaFolderPropagatesIndexPersistenceFailure()
    {
        using var env = new Sandbox();
        string goodPath = env.Video("01_good.mkv");
        string indexPath = Path.Combine(env.Metadata, "clips_index.json");
        const string badContents = "{THIS IS NOT A VALID CLIP INDEX";
        File.WriteAllText(indexPath, badContents);

        var storage = new ClipStorage(AppSettings.CreateDefault(),
            new SelectiveTestProber(goodPath), metadataDirectory: env.Metadata);

        await Assert.ThrowsAsync<InvalidDataException>(() => storage.RescanMediaFolderAsync(env.Media));
        Assert.Empty(storage.GetAllClips());
        Assert.Equal(badContents, File.ReadAllText(indexPath));
    }

    private sealed class SelectiveTestProber(string validPath) : MediaProber("unused-ffprobe", "unused-ffmpeg")
    {
        public override Task<ProbeResult> ProbeFileAsync(string filePath, CancellationToken cancellationToken = default)
        {
            if (ClipLibraryPaths.FileComparer.Equals(ClipLibraryPaths.Normalize(filePath), ClipLibraryPaths.Normalize(validPath)))
            {
                return Task.FromResult(new ProbeResult
                {
                    IsValid = true,
                    DurationSeconds = 10,
                    Width = 1920,
                    Height = 1080,
                    Fps = 60,
                    VideoCodec = "h264"
                });
            }
            return Task.FromResult(new ProbeResult { IsValid = false, ErrorMessage = "corrupt fixture" });
        }

        public override Task<string> GenerateThumbnailAsync(string videoPath, string outputThumbnailPath,
            double positionSec = 1.0, CancellationToken cancellationToken = default) => Task.FromResult("");
    }

}
