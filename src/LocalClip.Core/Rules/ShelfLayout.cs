using System;
using System.Collections.Generic;
using System.Linq;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

/// <summary>One virtualized shelf row: a day (or group) header, or up to <c>columns</c> cards.</summary>
public sealed record ShelfRowSpec<T>(string? Header, int GroupCount, IReadOnlyList<T> Items)
{
    public bool IsHeader => Header != null;
}

/// <summary>
/// Responsive card grid as rows of cards (spec 5.2): rows virtualize in a plain
/// VirtualizingStackPanel, so a 2,000-clip library only realizes the visible cards.
/// </summary>
public static class ShelfLayout
{
    public const double MinCardWidth = 232;
    public const double Gap = 16;
    public const int MaxColumns = 8;

    public static int Columns(double availableWidth, double minCardWidth = MinCardWidth, double gap = Gap, int maxColumns = MaxColumns)
    {
        if (!double.IsFinite(availableWidth) || availableWidth <= 0) return 1;
        int columns = (int)Math.Floor((availableWidth + gap) / (minCardWidth + gap));
        return Math.Clamp(columns, 1, Math.Max(1, maxColumns));
    }

    /// <summary>Card width when <paramref name="columns"/> cards and their gaps share the row.</summary>
    public static double CardWidth(double availableWidth, int columns, double gap = Gap)
    {
        columns = Math.Max(1, columns);
        if (!double.IsFinite(availableWidth) || availableWidth <= 0) return MinCardWidth;
        return Math.Max(0, (availableWidth - gap * (columns - 1)) / columns);
    }

    /// <summary>A header row per non-empty section (when it has a header), then its cards in rows.</summary>
    public static IReadOnlyList<ShelfRowSpec<T>> Rows<T>(IEnumerable<(string Header, IReadOnlyList<T> Items)> sections, int columns)
    {
        columns = Math.Max(1, columns);
        var rows = new List<ShelfRowSpec<T>>();
        foreach (var (header, items) in sections)
        {
            if (items.Count == 0) continue;
            if (!string.IsNullOrEmpty(header)) rows.Add(new ShelfRowSpec<T>(header, items.Count, Array.Empty<T>()));
            for (int start = 0; start < items.Count; start += columns)
                rows.Add(new ShelfRowSpec<T>(null, items.Count, items.Skip(start).Take(columns).ToArray()));
        }
        return rows;
    }

    /// <summary>
    /// Shelf sections for clips already filtered and ordered by the library query. Newest
    /// and Oldest group by day, Game by game; other sorts are one section in query order.
    /// </summary>
    public static IReadOnlyList<ShelfGroup> Sections(IReadOnlyList<ClipMetadata> ordered, string sort, DateTime nowLocal)
    {
        ArgumentNullException.ThrowIfNull(ordered);
        if (ordered.Count == 0) return Array.Empty<ShelfGroup>();
        switch (sort)
        {
            case "Newest":
                return ShelfGrouping.Group(ordered, nowLocal);
            case "Oldest":
                return ShelfGrouping.Group(ordered, nowLocal).Reverse()
                    .Select(group => new ShelfGroup(group.Header, group.Clips.Reverse().ToList())).ToList();
            case "Game":
                return ordered.GroupBy(c => c.GameGroup, StringComparer.OrdinalIgnoreCase)
                    .Select(group => new ShelfGroup(group.First().GameGroup, group.ToList())).ToList();
            default:
                return new[] { new ShelfGroup(SectionTitle(sort), ordered) };
        }
    }

    public static string SectionTitle(string sort) => sort switch
    {
        "Longest" => "Longest first",
        "Title" => "By title",
        "Recently Exported" => "Recently exported",
        "Oldest" => "Oldest first",
        _ => "Newest first"
    };
}

public enum ShelfMove { Left, Right, Up, Down, Home, End }

/// <summary>Arrow-key movement between cards across rows of different lengths (headers excluded).</summary>
public static class ShelfNavigation
{
    /// <returns>The target (row, column) among card rows; the input when there is nowhere to go.</returns>
    public static (int Row, int Column) Move(int row, int column, IReadOnlyList<int> cardRowLengths, ShelfMove move)
    {
        ArgumentNullException.ThrowIfNull(cardRowLengths);
        if (cardRowLengths.Count == 0) return (0, 0);
        row = Math.Clamp(row, 0, cardRowLengths.Count - 1);
        column = Math.Clamp(column, 0, Math.Max(0, cardRowLengths[row] - 1));
        switch (move)
        {
            case ShelfMove.Left:
                if (column > 0) return (row, column - 1);
                return row > 0 ? (row - 1, Math.Max(0, cardRowLengths[row - 1] - 1)) : (row, column);
            case ShelfMove.Right:
                if (column < cardRowLengths[row] - 1) return (row, column + 1);
                return row < cardRowLengths.Count - 1 ? (row + 1, 0) : (row, column);
            case ShelfMove.Up:
                return row > 0 ? (row - 1, Math.Min(column, cardRowLengths[row - 1] - 1)) : (row, column);
            case ShelfMove.Down:
                return row < cardRowLengths.Count - 1 ? (row + 1, Math.Min(column, cardRowLengths[row + 1] - 1)) : (row, column);
            case ShelfMove.Home:
                return (0, 0);
            case ShelfMove.End:
                return (cardRowLengths.Count - 1, Math.Max(0, cardRowLengths[^1] - 1));
            default:
                return (row, column);
        }
    }
}

/// <summary>Click selection with Ctrl (toggle) and Shift (range from the anchor), as in Explorer.</summary>
public static class ShelfSelection
{
    public static (IReadOnlyList<string> Selected, string? Anchor) Click(IReadOnlyList<string> orderedIds,
        IReadOnlyCollection<string> current, string? anchor, string clicked, bool ctrl, bool shift)
    {
        ArgumentNullException.ThrowIfNull(orderedIds);
        ArgumentNullException.ThrowIfNull(current);
        int clickedIndex = IndexOf(orderedIds, clicked);
        if (clickedIndex < 0) return (current.ToList(), anchor);
        if (shift)
        {
            int anchorIndex = anchor == null ? -1 : IndexOf(orderedIds, anchor);
            if (anchorIndex < 0) anchorIndex = clickedIndex;
            int from = Math.Min(anchorIndex, clickedIndex), to = Math.Max(anchorIndex, clickedIndex);
            var range = orderedIds.Skip(from).Take(to - from + 1);
            var selected = ctrl ? current.Concat(range).Distinct(StringComparer.Ordinal).ToList() : range.ToList();
            return (OrderLike(orderedIds, selected), orderedIds[anchorIndex]);
        }
        if (ctrl)
        {
            var toggled = current.Contains(clicked)
                ? current.Where(id => id != clicked).ToList()
                : current.Append(clicked).ToList();
            return (OrderLike(orderedIds, toggled), clicked);
        }
        return (new[] { clicked }, clicked);
    }

    private static int IndexOf(IReadOnlyList<string> ids, string id)
    {
        for (int i = 0; i < ids.Count; i++) if (ids[i] == id) return i;
        return -1;
    }

    private static IReadOnlyList<string> OrderLike(IReadOnlyList<string> ordered, IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids, StringComparer.Ordinal);
        return ordered.Where(set.Contains).ToList();
    }
}
