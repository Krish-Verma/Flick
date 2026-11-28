using System;
using System.Linq;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.Core.Tests;

public class MarkerMathTests
{
    [Fact]
    public void ToClipOffsets_DropsOutOfWindow()
    {
        var save = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var markers = new[]
        {
            save.AddSeconds(-5),   // offset 25
            save.AddSeconds(-45),  // before clip start: dropped
            save.AddSeconds(5),    // after save: dropped
            save.AddSeconds(-29),  // offset 1
            save,                  // offset 30 (edge kept)
        };
        var r = MarkerMath.ToClipOffsets(markers, save, 30);
        Assert.Equal(new[] { 1.0, 25.0, 30.0 }, r.ToArray());
    }

    [Fact]
    public void ToClipOffsets_EmptyOrNoDuration()
    {
        var save = DateTime.UtcNow;
        Assert.Empty(MarkerMath.ToClipOffsets(Array.Empty<DateTime>(), save, 30));
        Assert.Empty(MarkerMath.ToClipOffsets(new[] { save }, save, 0));
    }
}

public class MarkMomentConversionTests
{
    private static readonly DateTime Save = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ToClipMarkersMapsOffsetsToMainsClipMarkerWithTheMarkedMomentLabel()
    {
        var markers = MarkerMath.ToClipMarkers(new[] { Save.AddSeconds(-5), Save.AddSeconds(-50), Save.AddSeconds(-29) }, Save, 30);
        Assert.Equal(new[] { 1.0, 25.0 }, markers.Select(marker => marker.PositionSeconds).ToArray());
        Assert.All(markers, marker => Assert.Equal("Marked moment", marker.Label));
        Assert.Equal(markers, LocalClip.Core.Rules.ClipOrganization.ValidateMarkers(markers, 30));
    }

    [Fact]
    public void ToClipMarkersCollapsesNearDuplicatesAndKeepsTheNewestWithinMainsLimit()
    {
        var duplicate = MarkerMath.ToClipMarkers(new[] { Save.AddSeconds(-5), Save.AddSeconds(-5).AddTicks(10) }, Save, 30);
        Assert.Single(duplicate);

        var many = Enumerable.Range(1, 40).Select(i => Save.AddSeconds(-i)).ToArray();
        var kept = MarkerMath.ToClipMarkers(many, Save, 60);
        Assert.Equal(LocalClip.Core.Rules.ClipOrganization.MaxMarkers, kept.Count);
        Assert.Equal(60 - 32, kept[0].PositionSeconds, 6); // The 8 oldest are dropped.
        Assert.Equal(59, kept[^1].PositionSeconds, 6);
        LocalClip.Core.Rules.ClipOrganization.ValidateMarkers(kept, 60);
    }

    [Fact]
    public void ToClipMarkersIgnoresUnusableDurations()
    {
        Assert.Empty(MarkerMath.ToClipMarkers(new[] { Save }, Save, double.NaN));
        Assert.Empty(MarkerMath.ToClipMarkers(new[] { Save }, Save, 0));
    }

    [Fact]
    public void MarkMomentLogIsBoundedToFiftyAndDropsTheOldest()
    {
        var log = new MarkMomentLog();
        for (int i = 0; i < 60; i++) log.Add(Save.AddSeconds(i));
        Assert.Equal(MarkMomentLog.Capacity, log.Count);
        Assert.Equal(Save.AddSeconds(10), log.Snapshot[0]);
    }

    [Fact]
    public void TakeForClipConvertsMarkersInsideTheWindowAndClearsEverythingUpToTheSave()
    {
        var log = new MarkMomentLog();
        log.Add(Save.AddSeconds(-90)); // older than the clip: cleared, not converted
        log.Add(Save.AddSeconds(-10));
        log.Add(Save.AddSeconds(3));   // after the save request: stays for the next clip
        var markers = log.TakeForClip(Save, 30);
        Assert.Equal(new[] { 20.0 }, markers.Select(marker => marker.PositionSeconds).ToArray());
        Assert.Equal(new[] { Save.AddSeconds(3) }, log.Snapshot);
        Assert.Empty(log.TakeForClip(Save, 30));
    }
}
