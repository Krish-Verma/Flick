using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.Core.Tests;

public class EditorPlaybackTests
{
    [Theory]
    [InlineData(60, 1d / 60)]
    [InlineData(30, 1d / 30)]
    [InlineData(144, 1d / 144)]
    [InlineData(0, 1d / 60)]       // unknown fps
    [InlineData(-30, 1d / 60)]
    [InlineData(double.NaN, 1d / 60)]
    [InlineData(double.PositiveInfinity, 1d / 60)]
    public void OneFrameIsOneOverFpsWithSixtyAsTheDefault(double fps, double expected) =>
        Assert.Equal(expected, EditorPlayback.FrameSeconds(fps), 12);

    [Fact]
    public void FrameStepMovesOneFrameOnTheGrid()
    {
        Assert.Equal(1d / 30, EditorPlayback.StepFrame(0, +1, 30, 10), 9);
        Assert.Equal(2d / 30, EditorPlayback.StepFrame(1d / 30, +1, 30, 10), 9);
        Assert.Equal(0, EditorPlayback.StepFrame(1d / 30, -1, 30, 10), 9);
        // Mid-frame positions snap to the next or previous frame boundary.
        Assert.Equal(11d / 30, EditorPlayback.StepFrame(10.5 / 30, +1, 30, 10), 9);
        Assert.Equal(9d / 30, EditorPlayback.StepFrame(10.5 / 30, -1, 30, 10), 9);
        // Defaults to 1/60 s when the clip's fps is unknown.
        Assert.Equal(1d / 60, EditorPlayback.StepFrame(0, +1, 0, 10), 9);
    }

    [Fact]
    public void FrameStepIsBoundedByTheClip()
    {
        Assert.Equal(0, EditorPlayback.StepFrame(0, -1, 60, 10));
        Assert.Equal(10, EditorPlayback.StepFrame(10, +1, 60, 10));
        Assert.Equal(10, EditorPlayback.StepFrame(9.999, +1, 60, 10));
        Assert.Equal(0, EditorPlayback.StepFrame(double.NaN, +1, 60, 0));
        Assert.Equal(0, EditorPlayback.StepFrame(5, +1, 60, double.NaN));
    }

    [Fact]
    public void ManyFrameStepsDoNotDrift()
    {
        double position = 0;
        for (int i = 0; i < 600; i++) position = EditorPlayback.StepFrame(position, +1, 60, 20);
        Assert.Equal(10, position, 9);
        for (int i = 0; i < 300; i++) position = EditorPlayback.StepFrame(position, -1, 60, 20);
        Assert.Equal(5, position, 9);
    }

    [Theory]
    [InlineData(10, -5, 30, 5)]
    [InlineData(10, 5, 30, 15)]
    [InlineData(2, -5, 30, 0)]
    [InlineData(28, 5, 30, 30)]
    [InlineData(10, double.NaN, 30, 10)]
    public void JumpsStayInsideTheClip(double position, double seconds, double duration, double expected) =>
        Assert.Equal(expected, EditorPlayback.Jump(position, seconds, duration), 9);

    [Theory]
    [InlineData(7.96, 2, 8, true)]   // within one tick of the out point
    [InlineData(8.4, 2, 8, true)]    // the tick overshot
    [InlineData(7.5, 2, 8, false)]
    [InlineData(1, 2, 8, false)]
    [InlineData(5, 8, 2, false)]     // no valid range
    [InlineData(double.NaN, 2, 8, false)]
    public void LoopTriggersAtTheOutPoint(double position, double start, double end, bool expected) =>
        Assert.Equal(expected, EditorPlayback.ShouldLoop(position, start, end));

    [Theory]
    [InlineData(5, 2, 8, 5)]
    [InlineData(1, 2, 8, 2)]
    [InlineData(8, 2, 8, 2)]     // at the out point: replay the selection
    [InlineData(9, 2, 8, 2)]
    [InlineData(double.NaN, 2, 8, 2)]
    [InlineData(4, 0, 0, 4)]     // no range: unchanged
    public void PlayStartsInsideTheSelection(double position, double start, double end, double expected) =>
        Assert.Equal(expected, EditorPlayback.PlayFrom(position, start, end), 9);

    [Fact]
    public void LoopRangeUsesTheWholeClipWhenNoEndIsSet()
    {
        Assert.Equal((0d, 30d), EditorPlayback.LoopRange(30, 0, 0));
        Assert.Equal((4d, 21d), EditorPlayback.LoopRange(30, 4, 21));
        Assert.Equal((4d, 30d), EditorPlayback.LoopRange(30, 4, 99));
        Assert.Equal((0d, 30d), EditorPlayback.LoopRange(30, 25, 20));
        Assert.Equal((0d, 0d), EditorPlayback.LoopRange(0, 1, 2));
    }

    [Theory]
    [InlineData(0.5, "0.5×")]
    [InlineData(1, "1×")]
    [InlineData(2, "2×")]
    [InlineData(3, "1×")]
    [InlineData(double.NaN, "1×")]
    public void OnlyTheThreePreviewSpeedsAreOffered(double speed, string label)
    {
        Assert.Equal(label, EditorPlayback.SpeedLabel(speed));
        Assert.Equal(new[] { 0.5, 1d, 2d }, EditorPlayback.PreviewSpeeds);
    }

    [Theory]
    [InlineData(0, "0:00.0")]
    [InlineData(12.4, "0:12.4")]
    [InlineData(12.49, "0:12.4")]
    [InlineData(30, "0:30.0")]
    [InlineData(723, "12:03.0")]
    [InlineData(3723.45, "1:02:03.4")]
    [InlineData(-3, "0:00.0")]
    [InlineData(double.NaN, "0:00.0")]
    public void TransportClockShowsTenths(double seconds, string expected) =>
        Assert.Equal(expected, EditorPlayback.FormatTime(seconds));
}

public class DragTileTextTests
{
    [Theory]
    [InlineData(62.7, "Exporting… 62%")]
    [InlineData(0, "Exporting… 0%")]
    [InlineData(100, "Exporting… 99%")]   // complete only once verified
    [InlineData(-4, "Exporting… 0%")]
    [InlineData(double.NaN, "Exporting… 0%")]
    public void ExportingShowsAPercentHeldBelowOneHundred(double percent, string expected) =>
        Assert.Equal(expected, DragTileText.Title(true, percent, false, 0, "Prepare your MP4"));

    [Fact]
    public void ReadyShowsTheActualSizeInDecimalMegabytes()
    {
        Assert.Equal("Drag to Discord · 18.4 MB", DragTileText.Title(false, 100, true, 18_400_000, ""));
        Assert.Equal("Drag to Discord · 9.6 MB", DragTileText.Title(false, 100, true, 9_649_999, ""));
        Assert.Equal("Drag to Discord", DragTileText.Title(false, 100, true, 0, ""));
    }

    [Fact]
    public void IdleShowsTheShareStateOrAPrompt()
    {
        Assert.Equal("Export failed", DragTileText.Title(false, 0, false, 0, "Export failed"));
        Assert.Equal("Export to drag", DragTileText.Title(false, 0, false, 0, " "));
    }
}

public class FrameGrabTests
{
    [Theory]
    [InlineData(0, "00-00.000")]
    [InlineData(12.4, "00-12.400")]
    [InlineData(61.0625, "01-01.063")]
    [InlineData(599.9996, "10-00.000")]
    [InlineData(6000.5, "100-00.500")]
    [InlineData(-1, "00-00.000")]
    [InlineData(double.NaN, "00-00.000")]
    public void StampIsMinutesSecondsAndMilliseconds(double seconds, string expected) =>
        Assert.Equal(expected, FrameGrab.Stamp(seconds));

    [Fact]
    public void FileNameFollowsTheTitleFrameStampPattern()
    {
        Assert.Equal("Clutch 1v3 on Ascent-frame-00-12.400.png", FrameGrab.FileName("Clutch 1v3 on Ascent", 12.4));
        Assert.Equal("Valorant · 9-41 PM-frame-01-05.250.png", FrameGrab.FileName("Valorant · 9:41 PM", 65.25));
    }

    [Theory]
    [InlineData(null, "Clip")]
    [InlineData("   ", "Clip")]
    [InlineData("a/b\\c", "a-b-c")]
    [InlineData("What? <now> *", "What- -now- -")]
    [InlineData("..trailing dots..", "trailing dots")]
    [InlineData("CON", "Clip-CON")]
    [InlineData("nul.txt", "Clip-nul.txt")]
    [InlineData("::::", "Clip")]
    [InlineData("tab\there", "tab-here")]
    public void TitlesBecomeValidWindowsFileNames(string? title, string expected)
    {
        string safe = FrameGrab.SafeTitle(title);
        Assert.Equal(expected.TrimEnd('-', ' '), safe);
        Assert.DoesNotContain(safe, c => "<>:\"/\\|?*".Contains(c) || char.IsControl(c));
    }

    [Fact]
    public void LongTitlesAreBounded()
    {
        string safe = FrameGrab.SafeTitle(new string('x', 200));
        Assert.Equal(FrameGrab.MaxTitleLength, safe.Length);
    }

    [Fact]
    public void UniquePathNeverReusesAnExistingFrame()
    {
        string dir = Path.Combine(Path.GetTempPath(), "frames");
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(dir, "a-frame-00-01.000.png") };
        Assert.Equal(Path.Combine(dir, "b.png"), FrameGrab.UniquePath(dir, "b.png", taken.Contains));
        Assert.Equal(Path.Combine(dir, "a-frame-00-01.000 (2).png"), FrameGrab.UniquePath(dir, "a-frame-00-01.000.png", taken.Contains));
        taken.Add(Path.Combine(dir, "a-frame-00-01.000 (2).png"));
        Assert.Equal(Path.Combine(dir, "a-frame-00-01.000 (3).png"), FrameGrab.UniquePath(dir, "a-frame-00-01.000.png", taken.Contains));
    }

    [Fact]
    public void FfmpegGrabsOneVideoFrameWithoutOverwriting()
    {
        var args = FrameGrab.FfmpegArguments("in.mkv", 12.4, "out.png");
        Assert.Equal("-n", args[4]);
        int ss = IndexOf(args, "-ss"), input = IndexOf(args, "-i");
        Assert.True(ss < input); // input seeking
        Assert.Equal("12.400", args[ss + 1]);
        Assert.Equal("in.mkv", args[input + 1]);
        Assert.Equal("1", args[IndexOf(args, "-frames:v") + 1]);
        Assert.Contains("-an", args);
        Assert.Equal("0:v:0", args[IndexOf(args, "-map") + 1]);
        Assert.Equal("out.png", args[^1]);
        Assert.DoesNotContain("-y", args);
        Assert.Equal("0.000", FrameGrab.FfmpegArguments("in.mkv", double.NaN, "out.png")[IndexOf(args, "-ss") + 1]);
    }

    private static int IndexOf(IReadOnlyList<string> args, string value) => args.ToList().IndexOf(value);
}

public class RewindRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 21, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SweepDeletesEveryPartAndSnapshotsOlderThanADay()
    {
        var files = new[]
        {
            new RewindFileInfo(@"C:\r\Flick_old.mkv", Now.AddHours(-25)),
            new RewindFileInfo(@"C:\r\Flick_day.mkv", Now.AddHours(-24)),        // exactly 24 h: kept
            new RewindFileInfo(@"C:\r\Flick_new.mkv", Now.AddMinutes(-5)),
            new RewindFileInfo(@"C:\r\Flick_x.mkv.rewind-part", Now),              // every part, even a fresh one
            new RewindFileInfo(@"C:\r\Flick_y.MKV.REWIND-PART", Now.AddDays(-3)),
            new RewindFileInfo(@"C:\r\notes.txt", Now.AddDays(-30)),              // not Flick's: left alone
        };
        var selected = RewindRules.SelectForSweep(files, Now);
        Assert.Equal(new[] { @"C:\r\Flick_old.mkv", @"C:\r\Flick_x.mkv.rewind-part", @"C:\r\Flick_y.MKV.REWIND-PART" }, selected);
    }

    [Fact]
    public void SweepNeverDeletesTheSnapshotOpenInTheEditor()
    {
        var files = new[] { new RewindFileInfo(@"C:\r\Flick_open.mkv", Now.AddDays(-2)) };
        Assert.Empty(RewindRules.SelectForSweep(files, Now, keepPath: @"c:\R\flick_open.mkv"));
        Assert.Single(RewindRules.SelectForSweep(files, Now));
    }

    [Fact]
    public void SweepTreatsLocalTimesAsLocal()
    {
        var local = Now.ToLocalTime().AddHours(-23);
        Assert.Empty(RewindRules.SelectForSweep(new[] { new RewindFileInfo(@"C:\r\a.mkv", local) }, Now));
    }

    [Fact]
    public void OriginalsFolderSweepTouchesOnlyRewindPartsAndUnfinishedKeeps()
    {
        var leftovers = RewindRules.SelectOriginalsLeftovers(new[]
        {
            @"D:\Clips\Originals\Flick_clip_1.mkv",
            @"D:\Clips\Originals\Flick_clip_2.mkv.rewind-part",
            @"D:\Clips\Originals\Flick_clip_3.mkv.partial",
            @"D:\Clips\Originals\export.mp4",
            @"D:\Clips\Originals\notes.partial",
            ""
        });
        Assert.Equal(new[] { @"D:\Clips\Originals\Flick_clip_2.mkv.rewind-part", @"D:\Clips\Originals\Flick_clip_3.mkv.partial" }, leftovers);
    }

    [Theory]
    [InlineData(31.7, 30, 1.7, 31.7)]     // copy started 1.7 s early on a key frame
    [InlineData(30.03, 30, 0, 30.03)]     // within tolerance: no trim start
    [InlineData(30, 30, 0, 30)]
    [InlineData(29.5, 30, 0, 29.5)]       // shorter than asked: keep it all
    [InlineData(31, 0, 0, 31)]            // unknown request
    [InlineData(31, double.NaN, 0, 31)]
    [InlineData(0, 30, 0, 0)]             // unknown kept length
    [InlineData(double.NaN, 30, 0, 0)]
    [InlineData(10.2, 0.1, 9.95, 10.2)]   // never below the minimum selection
    public void KeptClipOpensAtTheRequestedInPoint(double kept, double requested, double start, double end)
    {
        var (s, e) = RewindRules.KeptClipTrim(kept, requested);
        Assert.Equal(start, s, 9);
        Assert.Equal(end, e, 9);
    }

    [Fact]
    public void FolderMatchesTheCaptureHost() =>
        Assert.Equal(Path.Combine("C:", "LocalClip", "rewind"), RewindRules.Folder("C:"));

    [Theory]
    [InlineData(120, "Rewind · last 2:00")]
    [InlineData(29.6, "Rewind · last 0:30")]
    [InlineData(3725, "Rewind · last 1:02:05")]
    [InlineData(0, "Rewind · last 0:00")]
    public void HeaderShowsTheSnapshotLength(double seconds, string expected) =>
        Assert.Equal(expected, RewindRules.Header(seconds));

    [Theory]
    [InlineData(120, 10, 40, 10, 30)]
    [InlineData(120, 0, 0, 0, 120)]          // no selection: the whole snapshot
    [InlineData(120, double.NaN, 40, 0, 120)]
    [InlineData(120, 119.9, 120, 119.75, 0.25)] // clamped to the minimum selection
    [InlineData(0, 1, 2, 0, 0)]
    public void KeepRangeFollowsTheTrimRules(double length, double start, double end, double expectedStart, double expectedDuration)
    {
        var (s, d) = RewindRules.KeepRange(length, start, end);
        Assert.Equal(expectedStart, s, 9);
        Assert.Equal(expectedDuration, d, 9);
    }

    [Fact]
    public void KeepStreamCopiesEveryTrackIntoMatroska()
    {
        var args = RewindRules.StreamCopyArguments("snap.mkv", "out.mkv.partial", 10, 20).ToList();
        Assert.Equal("-n", args[4]);
        Assert.True(args.IndexOf("-ss") < args.IndexOf("-i"));
        Assert.Equal("10.000", args[args.IndexOf("-ss") + 1]);
        Assert.Equal("20.000", args[args.IndexOf("-t") + 1]);
        Assert.Equal("0", args[args.IndexOf("-map") + 1]);
        Assert.Equal("copy", args[args.IndexOf("-c") + 1]);
        Assert.Equal("matroska", args[args.IndexOf("-f") + 1]);
        Assert.Equal("out.mkv.partial", args[^1]);
        Assert.DoesNotContain("-ss", RewindRules.StreamCopyArguments("snap.mkv", "o", 0, 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => RewindRules.StreamCopyArguments("snap.mkv", "o", 0, 0));
    }

    [Fact]
    public void KeptFilesAreNamedLikeCapturedOriginals()
    {
        var id = Guid.Parse("0123456789abcdef0123456789abcdef");
        Assert.Equal("Flick_clip_20261128_210000_0123456789abcdef0123456789abcdef.mkv", RewindRules.OriginalFileName(Now, id));
    }

    private static List<Models.AudioTrackInfo> Tracks(int count) =>
        Enumerable.Range(0, count).Select(i => new Models.AudioTrackInfo { TrackIndex = i, StreamIndex = i + 1, Gain = 0.3, IsMuted = true }).ToList();

    [Fact]
    public void SnapshotTracksGetTheNamesAndDefaultMixKeepWillRegister()
    {
        var tracks = Tracks(2);
        RewindRules.NameSnapshotTracks(tracks, ["Game Audio (process tree)", "Microphone"]);
        Assert.Equal(["Game Audio (process tree)", "Microphone"], tracks.Select(track => track.Name));
        Assert.Equal([Audio.AudioTrackRole.Game, Audio.AudioTrackRole.Microphone], tracks.Select(track => track.Role));
        Assert.All(tracks, track => Assert.Equal(1, track.Gain));
        Assert.All(tracks, track => Assert.False(track.IsMuted));

        // A track list that doesn't match the probe is not guessed at.
        var unmatched = Tracks(3);
        RewindRules.NameSnapshotTracks(unmatched, ["Game"]);
        Assert.All(unmatched, track => Assert.Equal("", track.Name));
    }

    [Fact]
    public void KeepCarriesTheRewindMixByTrackIndex()
    {
        var chosen = Tracks(2);
        chosen[0].IsMuted = false; chosen[0].Gain = 1.5;
        chosen[1].IsMuted = true; chosen[1].Gain = 0.8;
        var kept = Tracks(3);
        kept.ForEach(track => { track.IsMuted = false; track.Gain = 1; });

        Assert.True(RewindRules.CarryMix(chosen, kept));
        Assert.Equal((false, 1.5), (kept[0].IsMuted, kept[0].Gain));
        Assert.Equal((true, 0.8), (kept[1].IsMuted, kept[1].Gain));
        Assert.Equal((false, 1.0), (kept[2].IsMuted, kept[2].Gain)); // No choice for this index: untouched.
        Assert.False(RewindRules.CarryMix(chosen, kept)); // Already applied.
        Assert.False(RewindRules.CarryMix(null, kept));

        chosen[1].Gain = 5; // AudioTrackInfo clamps to the slider's range.
        Assert.True(RewindRules.CarryMix(chosen, kept));
        Assert.Equal(2, kept[1].Gain);
    }
}
