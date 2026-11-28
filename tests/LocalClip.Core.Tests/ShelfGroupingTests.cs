using System;
using System.Linq;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using Xunit;

namespace LocalClip.Core.Tests;

public class ShelfGroupingTests
{
    [Fact]
    public void Group_TodayYesterdayThenDates()
    {
        var now = new DateTime(2026, 11, 28, 15, 0, 0);
        ClipMetadata M(string id, DateTime t) => new() { Id = id, CreatedAt = t };
        var clips = new[]
        {
            M("old", new DateTime(2026, 11, 24, 9, 0, 0)),
            M("t1", new DateTime(2026, 11, 28, 8, 0, 0)),
            M("y1", new DateTime(2026, 11, 27, 23, 0, 0)),
            M("t2", new DateTime(2026, 11, 28, 14, 0, 0)),
        };
        var g = ShelfGrouping.Group(clips, now);
        Assert.Equal(new[] { "Today", "Yesterday", "Tue 24 Nov" }, g.Select(x => x.Header).ToArray());
        Assert.Equal(new[] { "t2", "t1" }, g[0].Clips.Select(x => x.Id).ToArray());
    }
}
