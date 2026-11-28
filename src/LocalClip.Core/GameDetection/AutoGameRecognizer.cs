using LocalClip.Core.Rules;

namespace LocalClip.Core.GameDetection;

public enum GameRecognitionSource { KnownTitle, LauncherLibrary, ApprovedProfile }

public sealed record RecognizedGame(string Name, string ExecutablePath, GameRecognitionSource Source);

/// <summary>
/// Zero-setup recognition of the foreground game. Pure policy: no process,
/// window, filesystem, clock or capture access. An approved profile wins, then
/// the built-in <see cref="GameNameResolver"/> exe map, then a known launcher
/// library folder. Main's eligibility (exact identity, visible, not Flick, not
/// elevated) and process-scoped suppression rules still apply.
/// </summary>
public static class AutoGameRecognizer
{
    public const int MinimumWidth = 640;
    public const int MinimumHeight = 360;

    // Matched case-insensitively anywhere in the observed path. The folder
    // directly below the root names the game.
    private static readonly string[] LibraryRoots =
    [
        @"\steamapps\common\",
        @"\Epic Games\",
        @"\Riot Games\",
        @"\Battle.net\",
        @"\Blizzard\",
        @"\EA Games\",
        @"\Electronic Arts\",
        @"\Ubisoft Game Launcher\games\",
        @"\XboxGames\",
        @"\GOG Galaxy\Games\",
    ];

    // Launcher installs and shared tooling that live under a library root.
    private static readonly HashSet<string> ExcludedLibraryFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Steamworks Shared", "SteamVR", "Launcher", "DirectXRedist", "Riot Client", "EA Desktop", "EA app",
        "Battle.net", "Origin",
    };

    // Launchers, overlays, anti-cheat, crash reporters and installers.
    private static readonly HashSet<string> ExcludedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam.exe", "steamwebhelper.exe", "steamservice.exe", "steamerrorreporter.exe", "steamerrorreporter64.exe",
        "GameOverlayUI.exe", "gameoverlayui64.exe",
        "EpicGamesLauncher.exe", "EpicWebHelper.exe", "EpicOnlineServicesUserHelper.exe",
        "RiotClientServices.exe", "RiotClientUx.exe", "RiotClientUxRender.exe", "RiotClientCrashHandler.exe",
        "Battle.net.exe", "Battle.net Launcher.exe", "Agent.exe",
        "EADesktop.exe", "EALauncher.exe", "EABackgroundService.exe", "Origin.exe", "OriginWebHelperService.exe",
        "UbisoftConnect.exe", "upc.exe", "UplayWebCore.exe", "UbisoftGameLauncher.exe", "UbisoftGameLauncher64.exe",
        "GalaxyClient.exe", "GalaxyClient Helper.exe", "XboxPcApp.exe",
        "vgtray.exe", "vgc.exe", "BEService.exe", "BEService_x64.exe", "BELauncher.exe", "DXSETUP.exe",
    };

    private static readonly string[] ExcludedPrefixes =
    [
        "EasyAntiCheat", "CrashReport", "UnityCrashHandler", "vc_redist", "vcredist", "UE4PrereqSetup", "UEPrereqSetup",
    ];

    /// <summary>
    /// The foreground probe runs only while auto-start is on (zero-setup: no
    /// profile is needed, but saved profiles must be valid), or while automatic
    /// replay is armed so a game's exit or window loss still stops it.
    /// </summary>
    public static bool ShouldPoll(bool autoStartReplayForGames, IReadOnlyList<ApprovedGameProfile>? profiles,
        bool automaticReplayActive) =>
        automaticReplayActive || (autoStartReplayForGames && GameDetectionPolicy.ValidateProfiles(profiles, out _));

    /// <summary>The brief's entry point: one observed window, no suppression.</summary>
    public static RecognizedGame? Recognize(string exePath, string windowTitle, int width, int height, bool isFlick,
        bool isElevated, IReadOnlyList<ApprovedGameProfile>? approvedProfiles = null)
    {
        if (isFlick || isElevated || width < MinimumWidth || height < MinimumHeight) return null;
        return Identify(exePath, windowTitle, approvedProfiles);
    }

    /// <summary>Identity only (path and title), without any window-shape rule.</summary>
    public static RecognizedGame? Identify(string? exePath, string? windowTitle, IReadOnlyList<ApprovedGameProfile>? approvedProfiles)
    {
        if (!GameDetectionPolicy.TryNormalizePath(exePath, out string path)) return null;
        if (MatchProfile(path, approvedProfiles) is { } profile)
            return new(profile.Name, path, GameRecognitionSource.ApprovedProfile);
        string exeName = path[(path.LastIndexOf('\\') + 1)..];
        if (IsExcludedExecutable(exeName)) return null;
        if (GameNameResolver.TryGetKnownName(exeName, windowTitle ?? "", out string known))
            return new(known, path, GameRecognitionSource.KnownTitle);
        return LibraryFolder(path) is { } folder ? new(folder, path, GameRecognitionSource.LauncherLibrary) : null;
    }

    public static ApprovedGameProfile? MatchProfile(string path, IReadOnlyList<ApprovedGameProfile>? profiles) =>
        profiles?.FirstOrDefault(profile => profile is { Enabled: true } &&
            string.Equals(profile.ExecutablePath.Replace('/', '\\'), path, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Decides on the single foreground window. Several matching windows can
    /// never compete: only the window the player is actually using is observed.
    /// When the foreground window is not a recognised game, nothing happens.
    /// </summary>
    public static GameDetectionDecision Evaluate(bool enabled, IReadOnlyList<ApprovedGameProfile>? profiles,
        GameWindowObservation? foreground, uint selfPid, string selfExecutablePath,
        IReadOnlyList<GameProcessIdentity>? suppressed = null)
    {
        if (!enabled) return new(GameDetectionReason.Disabled);
        if (!GameDetectionPolicy.ValidateProfiles(profiles, out _)) return new(GameDetectionReason.InvalidProfiles);
        if (foreground == null || IsSelf(foreground, selfPid, selfExecutablePath) ||
            !foreground.IdentityComplete || !foreground.Process.IsComplete) return new(GameDetectionReason.NoMatch);
        var game = Identify(foreground.Process.ExecutablePath, foreground.Title, profiles);
        if (game == null) return new(GameDetectionReason.NoMatch);
        if (!foreground.Eligible || foreground.Width < MinimumWidth || foreground.Height < MinimumHeight)
            return new(GameDetectionReason.Ineligible);
        if (suppressed?.Any(process => process.Matches(foreground.Process)) == true)
            return new(GameDetectionReason.Suppressed);
        var profile = game.Source == GameRecognitionSource.ApprovedProfile ? MatchProfile(game.ExecutablePath, profiles) : null;
        return new(GameDetectionReason.Eligible, profile, foreground, game);
    }

    /// <summary>
    /// Main's continuation rule on one revalidated window: the same exact
    /// window and process must still exist and be eligible. Focus changes do not
    /// stop replay; window loss, process exit or a minimised game do.
    /// </summary>
    public static bool CanContinue(RecognizedGame game, ApprovedGameProfile? profile, GameWindowObservation active,
        GameWindowObservation? current)
    {
        if (current == null) return false;
        if (game.Source == GameRecognitionSource.ApprovedProfile)
            return profile != null && GameDetectionPolicy.CanContinue(profile, active, new(GameScanStatus.Complete, [current]));
        return string.Equals(game.ExecutablePath, active.Process.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
            current.Eligible && current.Hwnd == active.Hwnd && current.Process.Matches(active.Process) &&
            current.WindowClass == active.WindowClass;
    }

    /// <summary>Explicit Start clears pauses only for running, eligible, recognised game windows.</summary>
    public static IReadOnlyList<GameProcessIdentity> PausesAfterExplicitResume(IReadOnlyList<GameProcessIdentity> paused,
        IReadOnlyList<ApprovedGameProfile> profiles, GameWindowSnapshot snapshot, uint selfPid, string selfExecutablePath)
    {
        if (snapshot.Status != GameScanStatus.Complete || !GameDetectionPolicy.ValidateProfiles(profiles, out _))
            throw new InvalidOperationException("Running game identities could not be verified.");
        var resumed = RecognizedWindows(profiles, snapshot, selfPid, selfExecutablePath).Select(window => window.Process).ToArray();
        return paused.Where(identity => !resumed.Any(current => current.Matches(identity))).ToArray();
    }

    /// <summary>Eligible windows of recognised games in a full snapshot (used only on explicit Stop/Start).</summary>
    public static IEnumerable<GameWindowObservation> RecognizedWindows(IReadOnlyList<ApprovedGameProfile> profiles,
        GameWindowSnapshot snapshot, uint selfPid, string selfExecutablePath) =>
        snapshot.Windows.Where(window => window.Eligible && !IsSelf(window, selfPid, selfExecutablePath) &&
            Identify(window.Process.ExecutablePath, window.Title, profiles) != null);

    public static bool HasBlockingGamePause(bool gameDetectionEnabled, IReadOnlyList<ApprovedGameProfile> profiles,
        IReadOnlyList<GameProcessIdentity> paused) => gameDetectionEnabled &&
        paused.Any(identity => Identify(identity.ExecutablePath, null, profiles) != null);

    private static bool IsSelf(GameWindowObservation window, uint selfPid, string selfExecutablePath) =>
        window.Process.Pid == selfPid || (!string.IsNullOrEmpty(selfExecutablePath) &&
            string.Equals(window.Process.ExecutablePath, selfExecutablePath, StringComparison.OrdinalIgnoreCase));

    private static bool IsExcludedExecutable(string exeName) =>
        ExcludedExecutables.Contains(exeName) ||
        ExcludedPrefixes.Any(prefix => exeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static string? LibraryFolder(string path)
    {
        foreach (string root in LibraryRoots)
        {
            int start = path.IndexOf(root, StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            start += root.Length;
            int end = path.IndexOf('\\', start);
            // The exe must live inside a game folder, not directly in the root.
            if (end <= start) continue;
            string folder = path[start..end].Trim();
            if (folder.Length == 0 || ExcludedLibraryFolders.Contains(folder)) continue;
            return folder;
        }
        return null;
    }
}
