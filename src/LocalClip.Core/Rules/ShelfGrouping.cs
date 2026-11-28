using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

public sealed class ShelfGroup
{
    public ShelfGroup(string header, IReadOnlyList<ClipMetadata> clips) { Header = header; Clips = clips; }
    public string Header { get; }
    public IReadOnlyList<ClipMetadata> Clips { get; }
}

public static class ShelfGrouping
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");

    public static IReadOnlyList<ShelfGroup> Group(IEnumerable<ClipMetadata> clips, DateTime nowLocal)
    {
        var today = nowLocal.Date;
        return clips
            .OrderByDescending(c => c.CreatedAt)
            .GroupBy(c => c.CreatedAt.Date > today ? today : c.CreatedAt.Date) // future (clock skew) folds into Today
            .OrderByDescending(g => g.Key)
            .Select(g => new ShelfGroup(Header(g.Key, today), g.ToList()))
            .ToList();
    }

    private static string Header(DateTime day, DateTime today)
        => day >= today ? "Today"
         : day == today.AddDays(-1) ? "Yesterday"
         : day.ToString("ddd d MMM", Culture);
}
