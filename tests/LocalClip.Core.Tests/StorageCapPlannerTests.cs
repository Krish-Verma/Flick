using System;
using System.Linq;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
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
}
