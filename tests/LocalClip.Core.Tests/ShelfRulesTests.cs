using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.Core.Tests;

public class SpriteStripTests
{
    [Theory]
    [InlineData(0, 240, 0)]
    [InlineData(23.9, 240, 0)]
    [InlineData(24, 240, 1)]
    [InlineData(119, 240, 4)]
    [InlineData(239.9, 240, 9)]
    [InlineData(240, 240, 9)]   // right edge stays on the last frame
    [InlineData(400, 240, 9)]   // pointer captured past the edge
    [InlineData(-5, 240, 0)]
    public void FrameIndexFollowsPointerAcrossTheThumbnail(double x, double width, int expected) =>
        Assert.Equal(expected, SpriteStrip.FrameIndex(x, width));

    [Theory]
    [InlineData(10, 0)]
    [InlineData(10, -1)]
    [InlineData(double.NaN, 240)]
    [InlineData(10, double.PositiveInfinity)]
    public void FrameIndexIsZeroForUnusableInput(double x, double width) =>
        Assert.Equal(0, SpriteStrip.FrameIndex(x, width));

    [Fact]
    public void ViewboxSelectsOneTenthOfTheStrip()
    {
        Assert.Equal(0, SpriteStrip.ViewboxX(0));
        Assert.Equal(0.3, SpriteStrip.ViewboxX(3), 6);
        Assert.Equal(0.9, SpriteStrip.ViewboxX(42), 6);
        Assert.Equal(SpriteStrip.FrameCount * SpriteStrip.FrameWidth, SpriteStrip.StripWidth);
    }

    [Fact]
    public void FfmpegArgumentsTileTenFramesIntoOneImage()
    {
        var args = SpriteStrip.FfmpegArguments(@"C:\clips\a b.mkv", @"C:\cache\sprites\x.jpg", 30).ToList();
        int input = args.IndexOf("-i");
        Assert.Equal(@"C:\clips\a b.mkv", args[input + 1]);
        string filter = args[args.IndexOf("-vf") + 1];
        Assert.StartsWith("fps=0.333333,", filter);
        Assert.Contains("scale=160:90", filter);
        Assert.EndsWith("tile=10x1", filter);
        Assert.Contains("-an", args);
        Assert.Equal("1", args[args.IndexOf("-frames:v") + 1]);
        Assert.Equal("1", args[args.IndexOf("-update") + 1]); // single image output
        Assert.Equal(@"C:\cache\sprites\x.jpg", args[^1]);
    }

    [Theory]
    [InlineData(30, false)]
    [InlineData(59.9, false)]  // short clips decode every frame: key frames can be seconds apart
    [InlineData(60, true)]
    [InlineData(600, true)]
    public void OnlyLongClipsDecodeKeyFramesOnly(double seconds, bool keyFramesOnly)
    {
        var args = SpriteStrip.FfmpegArguments("a.mkv", "a.jpg", seconds).ToList();
        Assert.Equal(keyFramesOnly, args.Contains("-skip_frame"));
        if (keyFramesOnly)
        {
            Assert.Equal("nokey", args[args.IndexOf("-skip_frame") + 1]);
            Assert.True(args.IndexOf("-skip_frame") < args.IndexOf("-i")); // decoder option precedes the input
        }
    }

    [Fact]
    public void FfmpegArgumentsRejectUnknownDuration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SpriteStrip.FfmpegArguments("a.mkv", "a.jpg", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SpriteStrip.FfmpegArguments("a.mkv", "a.jpg", double.NaN));
        Assert.Throws<ArgumentException>(() => SpriteStrip.FfmpegArguments("", "a.jpg", 10));
    }
}

public class ShelfLayoutTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(200, 1)]
    [InlineData(232, 1)]
    [InlineData(479, 1)]
    [InlineData(480, 2)]        // 2 × 232 + 16
    [InlineData(1232, 5)]
    [InlineData(5000, 8)]       // capped
    public void ColumnsFitMinimumCardWidthAndGap(double width, int expected) =>
        Assert.Equal(expected, ShelfLayout.Columns(width));

    [Fact]
    public void CardWidthSharesRowAfterGaps()
    {
        Assert.Equal(240, ShelfLayout.CardWidth(1008, 4), 6); // (1008 − 3×16) / 4
        Assert.Equal(ShelfLayout.MinCardWidth, ShelfLayout.CardWidth(double.NaN, 3));
    }

    [Fact]
    public void RowsPutAHeaderBeforeEachSectionAndWrapCards()
    {
        var rows = ShelfLayout.Rows(new (string, IReadOnlyList<int>)[]
        {
            ("Today", new[] { 1, 2, 3, 4, 5 }),
            ("Yesterday", Array.Empty<int>()),
            ("Mon 24 Nov", new[] { 6 })
        }, columns: 2);
        Assert.Equal(new[] { "Today", null, null, null, "Mon 24 Nov", null },
            rows.Select(r => r.Header).ToArray());
        Assert.Equal(new[] { 1, 2 }, rows[1].Items);
        Assert.Equal(new[] { 5 }, rows[3].Items);
        Assert.Equal(5, rows[0].GroupCount);
        Assert.True(rows[0].IsHeader);
    }

    [Fact]
    public void LargeLibraryBecomesFewRowsNotThousandsOfCards()
    {
        var items = Enumerable.Range(0, 2000).ToArray();
        var rows = ShelfLayout.Rows(new (string, IReadOnlyList<int>)[] { ("Today", items) }, columns: 5);
        Assert.Equal(401, rows.Count); // header + 400 rows; only visible rows are realized
        Assert.All(rows.Skip(1), row => Assert.Equal(5, row.Items.Count));
    }

    private static readonly DateTime Now = new(2026, 11, 28, 15, 0, 0);
    private static ClipMetadata Clip(string id, DateTime at, double seconds = 30, string game = "") =>
        new() { Id = id, CreatedAt = at, DurationSeconds = seconds, GameName = game };

    [Fact]
    public void SectionsGroupByDayForNewestAndOldest()
    {
        var clips = new[] { Clip("a", Now.AddHours(-1)), Clip("b", Now.AddHours(-3)), Clip("c", Now.AddDays(-1)) };
        var newest = ShelfLayout.Sections(clips, "Newest", Now);
        Assert.Equal(new[] { "Today", "Yesterday" }, newest.Select(s => s.Header));
        Assert.Equal(new[] { "a", "b" }, newest[0].Clips.Select(c => c.Id));
        var oldest = ShelfLayout.Sections(clips.Reverse().ToArray(), "Oldest", Now);
        Assert.Equal(new[] { "Yesterday", "Today" }, oldest.Select(s => s.Header));
        Assert.Equal(new[] { "b", "a" }, oldest[1].Clips.Select(c => c.Id));
    }

    [Fact]
    public void SectionsKeepQueryOrderForLongestAndGroupGames()
    {
        var clips = ClipLibraryQuery.Apply(new[]
        {
            Clip("short", Now, 10, "Valorant"), Clip("long", Now.AddDays(-3), 90, "Apex"), Clip("mid", Now, 45, "Valorant")
        }, sort: "Longest");
        var longest = ShelfLayout.Sections(clips, "Longest", Now);
        Assert.Equal("Longest first", Assert.Single(longest).Header);
        Assert.Equal(new[] { "long", "mid", "short" }, longest[0].Clips.Select(c => c.Id));

        var byGame = ShelfLayout.Sections(ClipLibraryQuery.Apply(clips, sort: "Game"), "Game", Now);
        Assert.Equal(new[] { "Apex", "Valorant" }, byGame.Select(s => s.Header));
        Assert.Empty(ShelfLayout.Sections(Array.Empty<ClipMetadata>(), "Newest", Now));
    }
}

public class ShelfNavigationTests
{
    private static readonly int[] Rows = { 4, 2, 4 };

    [Theory]
    [InlineData(0, 3, ShelfMove.Right, 1, 0)]  // wraps to the next row
    [InlineData(1, 0, ShelfMove.Left, 0, 3)]   // wraps back to the end of the previous row
    [InlineData(0, 3, ShelfMove.Down, 1, 1)]   // a short row clamps the column
    [InlineData(1, 1, ShelfMove.Down, 2, 1)]
    [InlineData(0, 2, ShelfMove.Up, 0, 2)]     // nowhere to go
    [InlineData(2, 3, ShelfMove.Right, 2, 3)]
    [InlineData(1, 1, ShelfMove.Home, 0, 0)]
    [InlineData(0, 0, ShelfMove.End, 2, 3)]
    public void MoveFollowsRowsOfDifferentLengths(int row, int column, ShelfMove move, int toRow, int toColumn) =>
        Assert.Equal((toRow, toColumn), ShelfNavigation.Move(row, column, Rows, move));

    [Fact]
    public void MoveInAnEmptyShelfStaysPut() =>
        Assert.Equal((0, 0), ShelfNavigation.Move(3, 3, Array.Empty<int>(), ShelfMove.Down));
}

public class ShelfSelectionTests
{
    private static readonly string[] Ids = { "a", "b", "c", "d", "e" };

    [Fact]
    public void PlainClickSelectsOnlyThatCard()
    {
        var (selected, anchor) = ShelfSelection.Click(Ids, new[] { "a", "c" }, "a", "d", false, false);
        Assert.Equal(new[] { "d" }, selected);
        Assert.Equal("d", anchor);
    }

    [Fact]
    public void CtrlClickTogglesAndKeepsShelfOrder()
    {
        var (added, anchor) = ShelfSelection.Click(Ids, new[] { "d" }, "d", "b", true, false);
        Assert.Equal(new[] { "b", "d" }, added);
        Assert.Equal("b", anchor);
        var (removed, _) = ShelfSelection.Click(Ids, added, anchor, "d", true, false);
        Assert.Equal(new[] { "b" }, removed);
    }

    [Fact]
    public void ShiftClickSelectsRangeFromAnchorInEitherDirection()
    {
        Assert.Equal(new[] { "b", "c", "d" }, ShelfSelection.Click(Ids, new[] { "b" }, "b", "d", false, true).Selected);
        var (back, anchor) = ShelfSelection.Click(Ids, new[] { "d" }, "d", "a", false, true);
        Assert.Equal(new[] { "a", "b", "c", "d" }, back);
        Assert.Equal("d", anchor); // the anchor stays for the next Shift+click
        Assert.Equal(new[] { "a", "c", "d", "e" }, ShelfSelection.Click(Ids, new[] { "a" }, "c", "e", true, true).Selected);
    }

    [Fact]
    public void UnknownCardLeavesSelectionAlone() =>
        Assert.Equal(new[] { "a" }, ShelfSelection.Click(Ids, new[] { "a" }, "a", "zz", false, false).Selected);
}

public class ShelfChipsTests
{
    private static ClipMetadata Clip(string game, int day, bool favorite = false) =>
        new() { GameName = game, CreatedAt = new DateTime(2026, 11, day), IsFavorite = favorite };

    [Fact]
    public void GamesAreOrderedByClipsThenRecencyAndCappedAtSix()
    {
        var clips = new List<ClipMetadata>
        {
            Clip("Valorant", 1), Clip("Valorant", 2), Clip("valorant", 3),
            Clip("Apex Legends", 5), Clip("Apex Legends", 6),
            Clip("Counter-Strike 2", 7), Clip("Counter-Strike 2", 4),
            Clip("", 8), Clip("  ", 8)
        };
        for (int i = 0; i < 5; i++) clips.Add(Clip("Game " + i, 10 + i));
        var (chips, overflow) = ShelfChips.Games(clips);
        Assert.Equal(6, chips.Count);
        Assert.Equal("Valorant", chips[0].Label);
        Assert.Equal(3, chips[0].Count); // case-insensitive merge
        Assert.Equal("Counter-Strike 2", chips[1].Label); // same count as Apex, more recent
        Assert.Equal("Apex Legends", chips[2].Label);
        Assert.Equal("Game 4", chips[3].Label);
        Assert.Equal(2, overflow.Count);
        Assert.All(chips.Concat(overflow), chip => Assert.True(chip.IsGame));
    }

    [Fact]
    public void AllAndFavoritesCountTheWholeLibrary()
    {
        var clips = new[] { Clip("A", 1, true), Clip("B", 2), Clip("", 3, true) };
        Assert.Equal(3, ShelfChips.All(clips).Count);
        Assert.Equal(2, ShelfChips.Favorites(clips).Count);
    }

    [Theory]
    [InlineData("all", false, "All Games")]
    [InlineData("favorites", true, "All Games")]
    [InlineData("game:Valorant", false, "Valorant")]
    [InlineData("game:", false, "All Games")]
    [InlineData("nonsense", false, "All Games")]
    public void ChipsMapToExclusiveQueryFilters(string key, bool favorites, string game) =>
        Assert.Equal((favorites, game), ShelfChips.Apply(key));

    [Theory]
    [InlineData(false, "All Games", "all")]
    [InlineData(false, null, "all")]
    [InlineData(true, "All Games", "favorites")]
    [InlineData(false, "Apex", "game:Apex")]
    [InlineData(true, "Apex", "")]
    public void SelectedChipFollowsTheFilters(bool favorites, string? game, string expected) =>
        Assert.Equal(expected, ShelfChips.KeyFor(favorites, game));

    [Fact]
    public void ChipFiltersComposeWithSourceAndSearch()
    {
        var clips = new[]
        {
            new ClipMetadata { Id = "f", Title = "Ace retake", GameName = "Valorant", IsFavorite = true },
            new ClipMetadata { Id = "i", Title = "Ace imported", GameName = "Valorant", SourceKind = "Imported" },
            new ClipMetadata { Id = "o", Title = "Ace other", GameName = "Apex" }
        };
        var (favorites, game) = ShelfChips.Apply("game:Valorant");
        var visible = ClipLibraryQuery.Apply(clips, "ace", "Flick", favorites, game);
        Assert.Equal("f", Assert.Single(visible).Id);
        (favorites, game) = ShelfChips.Apply("favorites");
        Assert.Equal("f", Assert.Single(ClipLibraryQuery.Apply(clips, "", "All Clips", favorites, game)).Id);
    }
}

public class ShellPresentationTests
{
    [Theory]
    [InlineData("Off", 10, 30, 0)]
    [InlineData("Starting", 10, 30, 0)]
    [InlineData("Buffering", 15, 30, 0.5)]
    [InlineData("Buffering", 45, 30, 1)]
    [InlineData("Buffering", 15, 0, 0)]
    [InlineData("Armed", 3, 30, 1)]       // stays full while armed
    [InlineData("Faulted", 30, 30, 0)]
    public void BufferFillFollowsReplayState(string status, double buffered, double max, double expected) =>
        Assert.Equal(expected, ShellPresentation.BufferFill(status, buffered, max), 6);

    [Fact]
    public void ReplayCaptionOnlyWhileReplayRuns()
    {
        Assert.Equal("· 0:30", ShellPresentation.ReplayLengthCaption("Armed", 30));
        Assert.Equal("· 2:00", ShellPresentation.ReplayLengthCaption("Buffering", 120));
        Assert.Equal("", ShellPresentation.ReplayLengthCaption("Off", 30));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void FirstRunShowsUntilConfirmedOrFirstClip(bool completed, bool hasClips, bool expected) =>
        Assert.Equal(expected, ShellPresentation.ShowFirstRun(completed, hasClips));

    [Theory]
    [InlineData(30, "Flick keeps the last 30 seconds ready. Press your shortcut and it's saved.")]
    [InlineData(60, "Flick keeps the last minute ready. Press your shortcut and it's saved.")]
    [InlineData(90, "Flick keeps the last 90 seconds ready. Press your shortcut and it's saved.")]
    [InlineData(120, "Flick keeps the last 2 minutes ready. Press your shortcut and it's saved.")]
    public void FirstRunLedeNamesTheReplayLength(int seconds, string expected) =>
        Assert.Equal(expected, ShellPresentation.FirstRunLede(seconds));

    [Theory]
    [InlineData(-90f, 0)]
    [InlineData(-60f, 0)]
    [InlineData(-30f, 0.5)]
    [InlineData(0f, 1)]
    [InlineData(6f, 1)]
    [InlineData(float.NegativeInfinity, 0)]
    [InlineData(float.NaN, 0)]
    public void MeterFillMapsPeakDecibels(float db, double expected) =>
        Assert.Equal(expected, ShellPresentation.MeterFill(db), 6);
}

public class ClipCardTextTests
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");
    private static readonly DateTime T = new(2026, 11, 28, 21, 41, 0);

    [Fact]
    public void MainAutoTitleIsRecognisedAndShownWithoutTheDate()
    {
        var c = new ClipMetadata { TargetName = "VALORANT (VALORANT-Win64-Shipping.exe)", GameName = "Valorant", CreatedAt = T,
            DurationSeconds = 17, Height = 1080, Fps = 60 };
        c.Title = ClipTitleRules.Create(c.TargetName, c.CreatedAt, Us);
        Assert.StartsWith("VALORANT · Nov 28, 9:41", c.Title); // ICU may use a narrow space before PM
        Assert.True(ClipDisplay.IsAutoTitled(c, Us));
        Assert.Equal("Valorant · 9:41 PM", ClipDisplay.CardTitle(c, Us));
        Assert.Equal("0:17 · 1080p 60", ClipDisplay.Subtitle(c, Us));
    }

    [Fact]
    public void GenericDisplayTitleBecomesClipAtTime()
    {
        var c = new ClipMetadata { TargetName = "Display 1", CreatedAt = T, DurationSeconds = 30 };
        c.Title = ClipTitleRules.Create(c.TargetName, c.CreatedAt, Us);
        Assert.Equal("Clip · 9:41 PM", ClipDisplay.CardTitle(c, Us));
        Assert.Equal("0:30", ClipDisplay.Subtitle(c, Us)); // no resolution known
    }

    [Fact]
    public void RenamedAndImportedClipsKeepTheirTitles()
    {
        var renamed = new ClipMetadata { TargetName = "Valorant", GameName = "Valorant", CreatedAt = T, Title = "Clutch 1v3 on Ascent" };
        Assert.False(ClipDisplay.IsAutoTitled(renamed, Us));
        Assert.Equal("Clutch 1v3 on Ascent", ClipDisplay.CardTitle(renamed, Us));
        Assert.Equal("Valorant · 9:41 PM", ClipDisplay.Subtitle(renamed, Us));

        var imported = new ClipMetadata { SourceKind = "Imported", SourceLabel = "OBS", CreatedAt = T, Title = "2026-11-28 21-41-00" };
        Assert.False(ClipDisplay.IsAutoTitled(imported, Us));
        Assert.Equal("OBS · 9:41 PM", ClipDisplay.Subtitle(imported, Us));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(17.4, "0:17")]
    [InlineData(59.6, "1:00")]
    [InlineData(3725, "1:02:05")]
    [InlineData(double.NaN, "0:00")]
    public void DurationBadge(double seconds, string expected) => Assert.Equal(expected, ClipDisplay.Duration(seconds));

    [Fact]
    public void ReadyLabelNeedsAPreparedFile()
    {
        var c = new ClipMetadata { IsExportReady = true, ExportedFileSizeBytes = 18_400_000 };
        Assert.Equal("Ready · 18.4 MB", ClipDisplay.ReadyLabel(c));
        c.IsExportReady = false;
        Assert.Equal("", ClipDisplay.ReadyLabel(c));
        Assert.Equal("", ClipDisplay.ReadyLabel(new ClipMetadata { IsExportReady = true }));
    }

    [Fact]
    public void CleanSourceDropsSuffixesAndGenericNames()
    {
        Assert.Equal("Apex Legends", ClipTitleRules.CleanSource("Apex Legends (r5apex.exe) (automatic)"));
        Assert.Equal("", ClipTitleRules.CleanSource("Monitor 2"));
        Assert.Equal("", ClipTitleRules.CleanSource(null));
    }
}
