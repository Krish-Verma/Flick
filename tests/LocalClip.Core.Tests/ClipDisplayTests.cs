using System;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.Core.Tests;

public class ClipDisplayTests
{
    private static readonly DateTime T = new(2026, 1, 1, 21, 5, 0);

    [Fact]
    public void AutoTitle_UsesGameOrClip()
    {
        Assert.Equal("Valorant · 9:05 PM", ClipDisplay.AutoTitle("Valorant", T));
        Assert.Equal("Clip · 9:05 PM", ClipDisplay.AutoTitle("", T));
    }

    [Fact]
    public void Subtitle_AutoTitled_ShowsDurationAndResolution()
    {
        var c = new ClipMetadata { GameName = "Valorant", CreatedAt = T, DurationSeconds = 30, Height = 1080, Fps = 60 };
        c.Title = ClipDisplay.AutoTitle(c.GameName, c.CreatedAt);
        Assert.Equal("0:30 · 1080p 60", ClipDisplay.Subtitle(c));
    }

    [Fact]
    public void Subtitle_CustomTitle_ShowsGameAndTime()
    {
        var c = new ClipMetadata { GameName = "Valorant", CreatedAt = T, Title = "Ace!" };
        Assert.Equal("Valorant · 9:05 PM", ClipDisplay.Subtitle(c));
    }

    [Fact]
    public void Subtitle_CustomTitle_FallsBackToSourceLabel()
    {
        var c = new ClipMetadata { SourceLabel = "Imported", CreatedAt = T, Title = "Ace!" };
        Assert.Equal("Imported · 9:05 PM", ClipDisplay.Subtitle(c));
    }
}
