using System;
using System.Linq;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;
using Xunit;

namespace LocalClip.Core.Tests;

public class StorageCapPlannerTests
{
    private static ClipMetadata C(string id, int day, long size, long export = 0, bool fav = false, string kind = "Flick")
        => new() { Id = id, CreatedAt = new DateTime(2026, 1, day), FileSizeBytes = size, ExportedFileSizeBytes = export, IsFavorite = fav, SourceKind = kind };

    [Fact]
    public void SelectForRemoval_OldestFirstUntilUnderCap()
    {
        var clips = new[] { C("c", 3, 100), C("a", 1, 100, 50), C("b", 2, 100) };
        var r = StorageCapPlanner.SelectForRemoval(clips, 350, 199);
        Assert.Equal(new[] { "a", "b" }, r.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void SelectForRemoval_SkipsFavoritesAndImported()
    {
        var clips = new[] { C("fav", 1, 100, fav: true), C("imp", 2, 100, kind: "Imported"), C("x", 3, 100) };
        var r = StorageCapPlanner.SelectForRemoval(clips, 300, 0);
        Assert.Equal(new[] { "x" }, r.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void SelectForRemoval_UnderCap_ReturnsNothing()
        => Assert.Empty(StorageCapPlanner.SelectForRemoval(new[] { C("a", 1, 100) }, 100, 100));

    [Fact]
    public void SelectForRemoval_SkipsLinkedFolderClipsEvenIfSourceKindFlick()
    {
        var linked = C("linked", 1, 100);
        linked.ConnectedFolderId = "x";
        var r = StorageCapPlanner.SelectForRemoval(new[] { linked, C("own", 2, 100) }, 200, 0);
        Assert.Equal(new[] { "own" }, r.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void SelectForRemoval_ZeroExportBytesCountsOriginalOnly()
    {
        var r = StorageCapPlanner.SelectForRemoval(new[] { C("a", 1, 100, 0), C("b", 2, 100, 0) }, 200, 100);
        Assert.Equal(new[] { "a" }, r.Select(x => x.Id).ToArray());
    }

    // ---- Plan: usage and removals from the same known set (final review I1) ----

    private static readonly string Originals = Path.Combine(Path.GetTempPath(), "Flick-Cap-Plan", "Originals");

    private static ClipMetadata In(string folder, string id, int day, long size, long export = 0, bool fav = false,
        string kind = "Flick", string connected = "")
    {
        var clip = C(id, day, size, export, fav, kind);
        clip.OriginalFilePath = Path.Combine(folder, id + ".mkv");
        clip.ConnectedFolderId = connected;
        return clip;
    }

    [Fact]
    public void Plan_OrphanAndStrayFilesOnDiskNeverDriveTheCap()
    {
        string root = Path.Combine(Path.GetTempPath(), "Flick-Cap-Orphans-" + Guid.NewGuid().ToString("N"));
        string originals = Path.Combine(root, "Originals"), exports = Path.Combine(root, "Exports"), old = Path.Combine(root, "OldOriginals");
        Directory.CreateDirectory(originals);
        Directory.CreateDirectory(exports);
        Directory.CreateDirectory(old);
        try
        {
            var a = In(originals, "a", 1, 100);
            var b = In(originals, "b", 2, 100);
            var c = In(originals, "c", 3, 100);
            var elsewhere = In(old, "old", 1, 500);                 // a clip in an older originals folder
            var missing = In(originals, "missing", 1, 400);          // indexed, but the file is gone
            foreach (var clip in new[] { a, b, c, elsewhere }) File.WriteAllBytes(clip.OriginalFilePath, new byte[clip.FileSizeBytes]);
            File.WriteAllBytes(Path.Combine(originals, "stray.mkv"), new byte[5000]);      // not in the index
            File.WriteAllBytes(Path.Combine(exports, "orphan-20MB.mp4"), new byte[5000]); // export of a deleted clip
            var disk = StorageUsage.Measure(originals, exports, root);
            Assert.True(disk.OriginalsBytes + disk.ExportsBytes > 10_000); // What the old disk walk would have chased.

            var plan = StorageCapPlanner.Plan(new[] { c, missing, elsewhere, b, a }, originals, 250, File.Exists);

            Assert.Equal(300, plan.UsedBytes);
            Assert.Equal(0, plan.MinimumReachableBytes);
            Assert.True(plan.Reachable);
            Assert.Equal(new[] { "a" }, plan.Selected.Select(x => x.Id).ToArray()); // Only enough to get under.
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Plan_UnreachableBecauseFavoritesAndImportsFillTheCapRemovesNothing()
    {
        var clips = new[]
        {
            In(Originals, "fav", 1, 600, fav: true),
            In(Originals, "imported", 2, 300, kind: "Imported", connected: "folder"),
            In(Originals, "old", 3, 200),
            In(Originals, "new", 4, 100),
        };
        var plan = StorageCapPlanner.Plan(clips, Originals, 800, _ => true);

        Assert.Equal(1200, plan.UsedBytes);
        Assert.Equal(900, plan.MinimumReachableBytes);
        Assert.False(plan.Reachable);
        Assert.Empty(plan.Selected); // Deleting "old" and "new" would never reach 800.
        Assert.Equal(new[] { "old" }, StorageCapPlanner.Plan(clips, Originals, 1000, _ => true).Selected.Select(x => x.Id));
    }

    [Fact]
    public void Plan_ProtectedClipsCountButAreNeverRemoved()
    {
        var clips = new[] { In(Originals, "old", 1, 100), In(Originals, "saved", 2, 500) };
        var plan = StorageCapPlanner.Plan(clips, Originals, 300, _ => true, new[] { "saved" });
        Assert.False(plan.Reachable); // Only "old" may go, and 500 alone is over 300.
        Assert.Empty(plan.Selected);
        Assert.Equal(new[] { "old" }, StorageCapPlanner.Plan(clips, Originals, 550, _ => true, new[] { "saved" })
            .Selected.Select(x => x.Id));
    }

    [Fact]
    public void Plan_ZeroSizeClipIsNeitherCountedNorRemoved()
    {
        var zero = In(Originals, "zero", 1, 0, export: 50);
        var sized = In(Originals, "sized", 2, 100);
        var plan = StorageCapPlanner.Plan(new[] { zero, sized }, Originals, 60, _ => true);

        Assert.Equal(100, plan.UsedBytes);
        Assert.Equal(new[] { "sized" }, plan.Selected.Select(x => x.Id).ToArray());
        Assert.Empty(StorageCapPlanner.SelectForRemoval(new[] { zero }, 1000, 0));
    }

    [Fact]
    public void Plan_NoCapOrUnderCapOrUnknownFolderRemovesNothing()
    {
        var clips = new[] { In(Originals, "a", 1, 100) };
        Assert.Empty(StorageCapPlanner.Plan(clips, Originals, 0, _ => true).Selected);
        Assert.Empty(StorageCapPlanner.Plan(clips, Originals, 100, _ => true).Selected);
        var unknown = StorageCapPlanner.Plan(clips, "relative\\folder", 10, _ => true);
        Assert.Equal(0, unknown.UsedBytes);
        Assert.Empty(unknown.Selected);
    }

    [Theory]
    [InlineData(true, false, null, 10L, true)]
    [InlineData(false, false, null, 10L, false)]   // network or removable drive: no Recycle Bin
    [InlineData(true, true, null, 10L, false)]     // "Don't move files to the Recycle Bin"
    [InlineData(true, false, 100L, 100L, true)]
    [InlineData(true, false, 100L, 101L, false)]   // bigger than the bin: Windows would destroy it
    public void RecycleBinRulesOnlyRecycleWhatTheBinTakes(bool hasBin, bool nuke, long? capacity, long size, bool expected) =>
        Assert.Equal(expected, RecycleBinRules.WillRecycle(new RecycleBinVolume(hasBin, nuke, capacity), size));

    [Fact]
    public void RecycleBinDefaultCapacityIsAShareOfTheDrive()
    {
        Assert.Equal(50L, RecycleBinRules.DefaultCapacity(1000));
        Assert.Null(RecycleBinRules.DefaultCapacity(0));
    }
}
