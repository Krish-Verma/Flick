using System;
using System.Collections.Generic;
using System.Linq;
using LocalClip.Core.Models;

namespace LocalClip.Core.Rules;

public sealed record ShelfChip(string Key, string Label, int Count)
{
    public const string AllKey = "all";
    public const string FavoritesKey = "favorites";
    public const string GamePrefix = "game:";
    public bool IsGame => Key.StartsWith(GamePrefix, StringComparison.Ordinal);
    public string Game => IsGame ? Key[GamePrefix.Length..] : "";
}

/// <summary>
/// Shelf filter chips (spec 5.2): All, Favorites, then one chip per game seen (most clips
/// first, at most six; the rest go in "More"). A chip maps to the library query's
/// favorites and game filters; source, date and search compose on top of it.
/// </summary>
public static class ShelfChips
{
    public const int MaxGameChips = 6;
    public const string AllGames = "All Games";

    public static ShelfChip All(IReadOnlyCollection<ClipMetadata> clips) => new(ShelfChip.AllKey, "All", clips.Count);
    public static ShelfChip Favorites(IEnumerable<ClipMetadata> clips) => new(ShelfChip.FavoritesKey, "Favorites", clips.Count(c => c.IsFavorite));

    /// <summary>Games with a detected name, most clips first, then most recent, then name.</summary>
    public static (IReadOnlyList<ShelfChip> Chips, IReadOnlyList<ShelfChip> Overflow) Games(IEnumerable<ClipMetadata> clips, int max = MaxGameChips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        var games = clips.Where(c => !string.IsNullOrWhiteSpace(c.GameName))
            .GroupBy(c => c.GameName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.First().GameName.Trim(), Count: g.Count(), Latest: g.Max(c => c.CreatedAt)))
            .OrderByDescending(g => g.Count).ThenByDescending(g => g.Latest).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ShelfChip(ShelfChip.GamePrefix + g.Name, g.Name, g.Count))
            .ToList();
        max = Math.Max(0, max);
        return (games.Take(max).ToList(), games.Skip(max).ToList());
    }

    /// <summary>The query filters a chip selects. Chips are exclusive: Favorites clears the game and a game clears Favorites.</summary>
    public static (bool FavoritesOnly, string Game) Apply(string key)
    {
        if (key == ShelfChip.FavoritesKey) return (true, AllGames);
        if (key.StartsWith(ShelfChip.GamePrefix, StringComparison.Ordinal) && key.Length > ShelfChip.GamePrefix.Length)
            return (false, key[ShelfChip.GamePrefix.Length..]);
        return (false, AllGames);
    }

    /// <summary>The chip that shows as selected for the current filters, or "" when the combination has no chip.</summary>
    public static string KeyFor(bool favoritesOnly, string? game)
    {
        bool allGames = string.IsNullOrWhiteSpace(game) || game == AllGames;
        if (favoritesOnly) return allGames ? ShelfChip.FavoritesKey : "";
        return allGames ? ShelfChip.AllKey : ShelfChip.GamePrefix + game;
    }
}
