namespace LocalClip.Core.GameDetection;

/// <summary>A game the recogniser started replay for (Settings → Games, "Detected games").</summary>
public sealed record DetectedGame
{
    public string Name { get; init; } = "";
    /// <summary>File name only, e.g. "cs2.exe". The key for ignoring a game.</summary>
    public string ExecutableName { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public DateTime LastSeenUtc { get; init; }
}

/// <summary>One row of the "Detected games" list.</summary>
public sealed record DetectedGameRow(string Name, string ExecutableName, string ExecutablePath, bool Ignored,
    bool HasOverride, bool FromLibrary);

/// <summary>
/// Pure rules for the zero-setup Games page: the bounded detection history, the list
/// that merges it with the library's saved-clip games, and the ignore list. Ignoring
/// works on the executable file name, the same key the library stores (ClipMetadata.GameExe).
/// </summary>
public static class DetectedGames
{
    public const int MaxHistory = 32;
    public const int MaxIgnored = 128;
    /// <summary>History is rewritten only for a new game, a new name, or a day-old sighting.</summary>
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(1);

    public static string ExecutableName(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) return "";
        string value = pathOrName.Trim().Replace('/', '\\');
        int slash = value.LastIndexOf('\\');
        return slash >= 0 ? value[(slash + 1)..] : value;
    }

    public static bool IsIgnored(string? pathOrName, IReadOnlyCollection<string>? ignored)
    {
        string name = ExecutableName(pathOrName);
        return name.Length > 0 && ignored != null &&
            ignored.Any(entry => string.Equals(ExecutableName(entry), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The ignore list with <paramref name="pathOrName"/> added or removed (bounded, no duplicates).</summary>
    public static List<string> SetIgnored(IReadOnlyList<string>? ignored, string pathOrName, bool ignore)
    {
        string name = ExecutableName(pathOrName);
        var result = CleanIgnored(ignored).Where(entry => !string.Equals(entry, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (ignore && name.Length > 0)
        {
            result.Insert(0, name);
            if (result.Count > MaxIgnored) result.RemoveRange(MaxIgnored, result.Count - MaxIgnored);
        }
        return result;
    }

    /// <summary>Load clamp: file names only, no blanks or duplicates, at most <see cref="MaxIgnored"/>.</summary>
    public static List<string> CleanIgnored(IEnumerable<string?>? ignored) =>
        (ignored ?? []).Select(ExecutableName).Where(name => name.Length > 0 && name.Length <= 260 && !name.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxIgnored).ToList();

    /// <summary>True when an executable belongs to Flick itself and must never appear as a detected game.</summary>
    public static bool IsSelfExecutable(string? pathOrName)
    {
        string exe = ExecutableName(pathOrName);
        if (exe.Length == 0) return false;
        if (string.Equals(exe, "Flick.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exe, "LocalClip.App.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exe, "LocalClip.CaptureHost.exe", StringComparison.OrdinalIgnoreCase))
            return true;
        string currentExe = ExecutableName(Environment.ProcessPath);
        return currentExe.Length > 0 && string.Equals(exe, currentExe, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Load clamp: complete entries only, one per executable, newest first, at most <see cref="MaxHistory"/>.</summary>
    public static List<DetectedGame> CleanHistory(IEnumerable<DetectedGame?>? history) =>
        (history ?? []).Where(game => game != null && !string.IsNullOrWhiteSpace(game.Name) &&
                ExecutableName(game.ExecutableName).Length > 0 && !IsSelfExecutable(game.ExecutableName))
            .Select(game => game! with { ExecutableName = ExecutableName(game.ExecutableName), Name = game.Name.Trim() })
            .OrderByDescending(game => game.LastSeenUtc)
            .DistinctBy(game => game.ExecutableName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxHistory).ToList();

    /// <summary>
    /// Records a recognised game. Returns the new history, or null when nothing worth a
    /// settings write changed (same game, same name, seen within <see cref="RefreshAfter"/>).
    /// Approved-profile matches are not recorded: those games already have their own row.
    /// </summary>
    public static List<DetectedGame>? Record(IReadOnlyList<DetectedGame>? history, RecognizedGame game, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (game.Source == GameRecognitionSource.ApprovedProfile || string.IsNullOrWhiteSpace(game.Name)) return null;
        string exe = ExecutableName(game.ExecutablePath);
        if (exe.Length == 0 || IsSelfExecutable(exe)) return null;
        var current = CleanHistory(history);
        var existing = current.FirstOrDefault(entry => string.Equals(entry.ExecutableName, exe, StringComparison.OrdinalIgnoreCase));
        string name = game.Name.Trim();
        if (existing != null && existing.Name == name &&
            string.Equals(existing.ExecutablePath, game.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
            nowUtc - existing.LastSeenUtc < RefreshAfter)
            return null;
        current.RemoveAll(entry => string.Equals(entry.ExecutableName, exe, StringComparison.OrdinalIgnoreCase));
        current.Insert(0, new DetectedGame { Name = name, ExecutableName = exe, ExecutablePath = game.ExecutablePath, LastSeenUtc = nowUtc });
        if (current.Count > MaxHistory) current.RemoveRange(MaxHistory, current.Count - MaxHistory);
        return current;
    }

    /// <summary>
    /// The "Detected games" list: detection history plus the games of saved clips, one row per
    /// executable (history wins for the name), sorted by name. Ignored games stay listed so they
    /// can be turned back on; games with an approved profile are flagged.
    /// </summary>
    public static IReadOnlyList<DetectedGameRow> Rows(IReadOnlyList<DetectedGame>? history,
        IEnumerable<(string Exe, string Name)>? library, IReadOnlyCollection<string>? ignored,
        IReadOnlyList<ApprovedGameProfile>? profiles)
    {
        var rows = new Dictionary<string, DetectedGameRow>(StringComparer.OrdinalIgnoreCase);
        bool HasOverride(string exe) => profiles?.Any(profile =>
            string.Equals(ExecutableName(profile.ExecutablePath), exe, StringComparison.OrdinalIgnoreCase)) == true;
        foreach (var game in CleanHistory(history))
            rows[game.ExecutableName] = new(game.Name, game.ExecutableName, game.ExecutablePath,
                IsIgnored(game.ExecutableName, ignored), HasOverride(game.ExecutableName), false);
        foreach (var (rawExe, rawName) in library ?? [])
        {
            string exe = ExecutableName(rawExe), name = (rawName ?? "").Trim();
            if (exe.Length == 0 || name.Length == 0 || IsSelfExecutable(exe) || rows.ContainsKey(exe)) continue;
            rows[exe] = new(name, exe, "", IsIgnored(exe, ignored), HasOverride(exe), true);
        }
        return rows.Values.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.ExecutableName, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>
/// How the Games page's controls map onto the two consents (spec 12). The master switch,
/// "Start replay automatically when I launch a game", is on when either consent is on.
/// "Only games I add" (Advanced) is main's approved-only mode: approved profiles without
/// zero-setup. With zero-setup on, enabled per-game entries also count, so a game added
/// by hand starts replay and its overrides apply. Approved-only mode needs one enabled game.
/// </summary>
public static class GameAutomationChoice
{
    public static bool MasterOn(bool gameDetectionEnabled, bool autoStart) => gameDetectionEnabled || autoStart;
    public static bool ApprovedOnly(bool gameDetectionEnabled, bool autoStart) => gameDetectionEnabled && !autoStart;

    /// <summary>
    /// The note under the master switch: why replay won't start on its own, or null when it will
    /// (the note is hidden then). <paramref name="automaticStartBlocked"/> is the live paused or
    /// start-failure state, and <paramref name="liveStatus"/> its explanation.
    /// </summary>
    public static string? WontStartReason(bool masterOn, bool settingsNeedReview, bool automaticStartBlocked,
        string? liveStatus)
    {
        if (settingsNeedReview) return "Replay won't start on its own until you review Settings.";
        if (!masterOn) return "Replay won't start on its own while this is off.";
        if (!automaticStartBlocked) return null;
        return string.IsNullOrWhiteSpace(liveStatus)
            ? "Replay won't start on its own right now. Start replay to retry."
            : liveStatus.Trim();
    }

    /// <summary>
    /// The settings for a choice, or null when approved-only is asked for with no enabled game
    /// (the page shows "Add a game below first." and changes nothing).
    /// </summary>
    public static (bool GameDetectionEnabled, bool AutoStartReplayForGames)? For(bool master, bool approvedOnly,
        bool hasEnabledProfiles)
    {
        if (!master) return (false, false);
        if (approvedOnly) return hasEnabledProfiles ? (true, false) : null;
        return (hasEnabledProfiles, true);
    }

    /// <summary>
    /// After the per-game list changed. Only adding a game (<paramref name="adding"/>, an explicit
    /// consent for that game) may turn approved-game replay on; edits, switching a game off or
    /// removing one never widen consent, and drop approved-game replay once no game is enabled.
    /// </summary>
    public static (bool GameDetectionEnabled, bool AutoStartReplayForGames) AfterProfilesChanged(bool gameDetectionEnabled,
        bool autoStart, bool hasEnabledProfiles, bool adding = false)
    {
        bool detection = hasEnabledProfiles && (gameDetectionEnabled || (adding && autoStart));
        return (detection, autoStart);
    }
}

/// <summary>The game-replay preferences an automatic session started under (spec 12).</summary>
public sealed record GamePreferences(bool GameDetectionEnabled, bool AutoStartReplayForGames,
    IReadOnlyList<ApprovedGameProfile> Profiles, IReadOnlyList<string> Ignored)
{
    public static GamePreferences From(Models.AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new(settings.GameDetectionEnabled, settings.AutoStartReplayForGames,
            (settings.ApprovedGameProfiles ?? new()).ToArray(), (settings.IgnoredGameExes ?? new()).ToArray());
    }
}

/// <summary>Which parts of a Games-page edit touch the automatic session that is recording now.</summary>
[Flags]
public enum GameSessionImpact
{
    None = 0,
    /// <summary>The master switch or approved-only mode changed.</summary>
    Consent = 1,
    /// <summary>The active game's own entry changed, was removed, or was added.</summary>
    ActiveProfile = 2,
    /// <summary>The active game was ignored or un-ignored.</summary>
    ActiveIgnore = 4,
}

/// <summary>
/// Controller ruling (Task 12 review): a Games-page edit that affects the live automatic session
/// applies when that game ends ("Applies after this game"), so the replay keeps running and no
/// buffer is lost. Edits that don't touch it apply at once without disturbing it.
/// </summary>
public static class GameSessionRules
{
    public const string AppliesAfterThisGame = "Applies after this game";

    public static GameSessionImpact Impact(GamePreferences applied, GamePreferences current, string activeExecutablePath,
        Guid? activeProfileId)
    {
        ArgumentNullException.ThrowIfNull(applied);
        ArgumentNullException.ThrowIfNull(current);
        var impact = GameSessionImpact.None;
        if (applied.GameDetectionEnabled != current.GameDetectionEnabled || applied.AutoStartReplayForGames != current.AutoStartReplayForGames)
            impact |= GameSessionImpact.Consent;
        if (ProfileFor(applied, activeExecutablePath, activeProfileId) != ProfileFor(current, activeExecutablePath, activeProfileId))
            impact |= GameSessionImpact.ActiveProfile;
        if (DetectedGames.IsIgnored(activeExecutablePath, applied.Ignored) != DetectedGames.IsIgnored(activeExecutablePath, current.Ignored))
            impact |= GameSessionImpact.ActiveIgnore;
        return impact;
    }

    /// <summary>The entry that governs the active game: its own profile by id, else any entry for its executable.</summary>
    private static ApprovedGameProfile? ProfileFor(GamePreferences preferences, string path, Guid? id) =>
        preferences.Profiles.FirstOrDefault(profile => id != null && profile.Id == id) ??
        preferences.Profiles.FirstOrDefault(profile => !string.IsNullOrEmpty(path) &&
            string.Equals(profile.ExecutablePath.Replace('/', '\\'), path, StringComparison.OrdinalIgnoreCase));
}
