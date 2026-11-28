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
