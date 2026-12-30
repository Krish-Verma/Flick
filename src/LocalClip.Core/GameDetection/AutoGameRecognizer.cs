using LocalClip.Core.Rules;

namespace LocalClip.Core.GameDetection;

public enum GameRecognitionSource { KnownTitle, LauncherLibrary, ApprovedProfile }

public sealed record RecognizedGame(string Name, string ExecutablePath, GameRecognitionSource Source);

/// <summary>
/// The two independent consents. <see cref="ApprovedProfiles"/> is main's
/// <c>GameDetectionEnabled</c> (approved games only); <see cref="ZeroSetup"/> is
/// <c>AutoStartReplayForGames</c> (any recognised game).
/// </summary>
public readonly record struct GameDetectionModes(bool ApprovedProfiles, bool ZeroSetup)
{
    public bool Any => ApprovedProfiles || ZeroSetup;
    public IReadOnlyList<ApprovedGameProfile>? ProfilesFor(IReadOnlyList<ApprovedGameProfile>? profiles) =>
        ApprovedProfiles ? profiles : null;
}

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
        @"\GOG Games\",
        @"\Loading Bay\",
        @"\NetEase\",
        @"\Program Files\ModifiableWindowsApps\",
        @"\HoYoPlay\games\",
        @"\Rockstar Games\",
        @"\Wargaming.net\",
        @"\Amazon Games\Library\",
        @"\Itch\apps\",
    ];

    // Launcher installs and shared tooling that live under a library root.
    private static readonly HashSet<string> ExcludedLibraryFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Steamworks Shared", "SteamVR", "Launcher", "DirectXRedist", "Riot Client", "EA Desktop", "EA app",
        "Battle.net", "Origin", "Loading Bay", "HoYoPlay", "Rockstar Games Launcher", "Social Club",
    };

    // Xbox / Game Pass and other Microsoft Store packages: ...\WindowsApps\<Name>_<Version>_<Arch>__<Publisher>\.
    // Most Store packages are apps, not games, so only two shapes count: a game's Content folder,
    // or an exe directly in the package folder. Known apps and system packages never count.
    private const string WindowsAppsRoot = @"\WindowsApps\";
    private const string ContentFolder = @"Content\";

    private static readonly string[] ExcludedPackagePrefixes =
    [
        "Microsoft.Windows", "MicrosoftWindows.", "Microsoft.Xbox", "Microsoft.Gaming", "Microsoft.Zune",
        "Microsoft.MicrosoftEdge", "Microsoft.Edge", "Microsoft.Office", "Microsoft.MicrosoftOffice", "Microsoft.OneDrive",
        "Microsoft.OneNote", "Microsoft.OutlookForWindows", "Microsoft.Teams", "MicrosoftTeams", "MSTeams",
        "Microsoft.SkypeApp", "Microsoft.Bing", "Microsoft.Todos", "Microsoft.Paint", "Microsoft.MSPaint",
        "Microsoft.ScreenSketch", "Microsoft.Photos", "Microsoft.YourPhone", "Microsoft.People", "Microsoft.GetHelp",
        "Microsoft.Getstarted", "Microsoft.Copilot", "Microsoft.549981C3F5F10", "Microsoft.MicrosoftStickyNotes",
        "Microsoft.MicrosoftJournal", "Microsoft.Whiteboard", "Microsoft.PowerAutomateDesktop", "Microsoft.PowerToys",
        "Microsoft.DesktopAppInstaller", "Microsoft.StorePurchaseApp", "Microsoft.Services.Store", "Microsoft.SecHealthUI",
        "Microsoft.VCLibs", "Microsoft.NET", "Microsoft.UI.Xaml", "Microsoft.WindowsAppRuntime", "Microsoft.Wallet",
        "Microsoft.MixedReality", "Microsoft.Microsoft3DViewer", "Microsoft.Print3D", "Microsoft.Messaging",
        "Microsoft.WebMediaExtensions", "Microsoft.HEIFImageExtension", "Microsoft.HEVCVideoExtension",
        "Microsoft.VP9VideoExtensions", "Microsoft.WebpImageExtension", "Microsoft.RawImageExtension",
        "Microsoft.AV1VideoExtension", "Microsoft.MPEG2VideoExtension", "Clipchamp.", "SpotifyAB.", "5319275A.",
        "4DF9E0F8.Netflix", "Disney.", "AppleInc.", "Facebook.", "NVIDIACorp.", "AdvancedMicroDevicesInc",
        "RealtekSemiconductorCorp.", "AppUp.IntelGraphicsExperience", "DolbyLaboratories.",
    ];

    // Store apps that live directly in their package folder.
    private static readonly HashSet<string> ExcludedPackageExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost.exe", "WinStore.App.exe", "WindowsTerminal.exe", "Notepad.exe", "CalculatorApp.exe",
        "mspaint.exe", "PaintApp.exe", "SnippingTool.exe", "ScreenSketch.exe", "Photos.exe", "Microsoft.Photos.exe",
        "Video.UI.exe", "Music.UI.exe", "GameBar.exe", "XboxPcApp.exe", "XboxPcAppFT.exe", "msedge.exe", "olk.exe",
        "ms-teams.exe", "Teams.exe", "Copilot.exe", "PhoneExperienceHost.exe", "Clipchamp.exe", "Spotify.exe",
        "WhatsApp.exe", "Netflix.exe", "Disney.exe", "iTunes.exe", "AppleMusic.exe", "AppleTV.exe", "Messenger.exe",
        "Instagram.exe", "Telegram.exe", "Discord.exe", "Slack.exe", "Zoom.exe", "Code.exe", "PowerToys.exe",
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
        "LoadingBay.exe", "LoadingBayHelper.exe", "HoYoPlay.exe", "hyp.exe",
        "AntiCheatExpert.exe", "ACE-Tray.exe", "SGuard64.exe", "SGuardSvc64.exe",
        "ui32.exe", "obs64.exe", "blender.exe",
    };

    private static readonly string[] ExcludedPrefixes =
    [
        "EasyAntiCheat", "CrashReport", "UnityCrashHandler", "vc_redist", "vcredist", "UE4PrereqSetup", "UEPrereqSetup",
        "EOSOverlayRenderer", "wallpaper",
    ];

    // Any exe name containing this is a launcher, never the game itself.
    private const string LauncherInfix = "Launcher";

    // Downloaded or unpacked executables are never recognised automatically.
    // Whole folder names only (trailing separator): "Tempest Rising" or
    // "Templates" must not match "\Temp".
    private static readonly string[] ExcludedPathSegments = [@"\Downloads\", @"\Temp\", @"\AppData\Local\Temp\"];

    /// <summary>
    /// The foreground probe runs only while a consent can act: zero-setup is on
    /// (no profile needed), or approved-game replay is on with an enabled
    /// profile. Saved profiles must be valid either way. It also runs while
    /// automatic replay is armed, so a game's exit still stops it.
    /// </summary>
    public static bool ShouldPoll(GameDetectionModes modes, IReadOnlyList<ApprovedGameProfile>? profiles,
        bool automaticReplayActive) =>
        automaticReplayActive || (GameDetectionPolicy.ValidateProfiles(profiles, out _) &&
            (modes.ZeroSetup || (modes.ApprovedProfiles && profiles!.Any(profile => profile.Enabled))));

    /// <summary>The brief's entry point: one observed window, no suppression.</summary>
    public static RecognizedGame? Recognize(string exePath, string windowTitle, int width, int height, bool isFlick,
        bool isElevated, IReadOnlyList<ApprovedGameProfile>? approvedProfiles = null)
    {
        if (isFlick || isElevated || width < MinimumWidth || height < MinimumHeight) return null;
        return Identify(exePath, windowTitle, approvedProfiles);
    }

    /// <summary>
    /// Identity only (path and title), without any window-shape rule. Pass
    /// <paramref name="includeAutomatic"/> false to consult approved profiles only.
    /// </summary>
    public static RecognizedGame? Identify(string? exePath, string? windowTitle, IReadOnlyList<ApprovedGameProfile>? approvedProfiles,
        bool includeAutomatic = true)
    {
        if (!GameDetectionPolicy.TryNormalizePath(exePath, out string path)) return null;
        if (MatchProfile(path, approvedProfiles) is { } profile)
            return new(profile.Name, path, GameRecognitionSource.ApprovedProfile);
        if (!includeAutomatic || IsExcludedPath(path)) return null;
        string exeName = path[(path.LastIndexOf('\\') + 1)..];
        if (IsExcludedExecutable(exeName)) return null;
        if (GameNameResolver.TryGetKnownName(exeName, windowTitle ?? "", out string known))
            return new(known, path, GameRecognitionSource.KnownTitle);
        if (LibraryFolder(path) is { } folder) return new(folder, path, GameRecognitionSource.LauncherLibrary);
        if (StorePackageGame(path, exeName, windowTitle) is { } storeName) return new(storeName, path, GameRecognitionSource.LauncherLibrary);
        return UnrealShippingGame(path, exeName, windowTitle) is { } unrealName ? new(unrealName, path, GameRecognitionSource.LauncherLibrary) : null;
    }

    public static ApprovedGameProfile? MatchProfile(string path, IReadOnlyList<ApprovedGameProfile>? profiles) =>
        profiles?.FirstOrDefault(profile => profile is { Enabled: true } &&
            string.Equals(profile.ExecutablePath.Replace('/', '\\'), path, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Decides on the single foreground window. Several matching windows can
    /// never compete: only the window the player is actually using is observed.
    /// When the foreground window is not a recognised game, nothing happens.
    /// A game the user ignored (Settings → Games, <paramref name="ignoredExecutables"/>)
    /// counts as no game at all, unless an approved profile names it explicitly.
    /// </summary>
    public static GameDetectionDecision Evaluate(GameDetectionModes modes, IReadOnlyList<ApprovedGameProfile>? profiles,
        GameWindowObservation? foreground, uint selfPid, string selfExecutablePath,
        IReadOnlyList<GameProcessIdentity>? suppressed = null, IReadOnlyCollection<string>? ignoredExecutables = null)
    {
        if (!modes.Any) return new(GameDetectionReason.Disabled);
        if (!GameDetectionPolicy.ValidateProfiles(profiles, out _)) return new(GameDetectionReason.InvalidProfiles);
        if (!modes.ZeroSetup && !profiles!.Any(profile => profile.Enabled)) return new(GameDetectionReason.NoProfiles);
        if (foreground == null || IsSelf(foreground, selfPid, selfExecutablePath) ||
            !foreground.IdentityComplete || !foreground.Process.IsComplete) return new(GameDetectionReason.NoMatch);
        profiles = modes.ProfilesFor(profiles);
        var game = Identify(foreground.Process.ExecutablePath, foreground.Title, profiles, modes.ZeroSetup);
        if (game == null) return new(GameDetectionReason.NoMatch);
        if (game.Source != GameRecognitionSource.ApprovedProfile && DetectedGames.IsIgnored(game.ExecutablePath, ignoredExecutables))
            return new(GameDetectionReason.NoMatch);
        if (!foreground.Eligible || foreground.Width < MinimumWidth || foreground.Height < MinimumHeight)
            return new(GameDetectionReason.Ineligible, null, foreground, game);
        if (suppressed?.Any(process => process.Matches(foreground.Process)) == true)
            return new(GameDetectionReason.Suppressed);
        var profile = game.Source == GameRecognitionSource.ApprovedProfile ? MatchProfile(game.ExecutablePath, profiles) : null;
        return new(GameDetectionReason.Eligible, profile, foreground, game);
    }

    /// <summary>
    /// True when a foreground window satisfies every shape and identity rule for
    /// automatic game replay except verifiable standard elevation (e.g. a
    /// protected anti-cheat process or elevated game where TOKEN_QUERY was denied).
    /// Detection stays separate from automatic recording authorization: such a
    /// window remains <see cref="GameDetectionReason.Ineligible"/>.
    /// </summary>
    public static bool IsProtectedGameWindow(GameWindowObservation? window) =>
        window != null && window.ElevationUnknown && window.IdentityComplete && window.Process.IsComplete &&
        window.Hwnd != 0 && window.Visible && !window.Minimized && !window.Cloaked && !window.ToolWindow &&
        window.Width >= MinimumWidth && window.Height >= MinimumHeight &&
        !string.IsNullOrWhiteSpace(window.Title) && !string.IsNullOrWhiteSpace(window.WindowClass) &&
        window.WindowClass is not ("Progman" or "WorkerW" or "Shell_TrayWnd");

    /// <summary>
    /// Approved-profile sessions keep main's rule on the one revalidated window
    /// (<paramref name="current"/>): the same exact window must still exist and be
    /// eligible. Zero-setup sessions follow the process instead
    /// (<paramref name="presence"/>): they continue while the game is alive, even
    /// minimised, alt-tabbed or cloaked, and stop only when it has exited.
    /// <see cref="GameProcessPresence.Unknown"/> continues.
    /// </summary>
    public static bool CanContinue(RecognizedGame game, ApprovedGameProfile? profile, GameWindowObservation active,
        GameWindowObservation? current, GameProcessPresence presence)
    {
        if (game.Source == GameRecognitionSource.ApprovedProfile)
            return profile != null && current != null &&
                GameDetectionPolicy.CanContinue(profile, active, new(GameScanStatus.Complete, [current]));
        return string.Equals(game.ExecutablePath, active.Process.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
            presence != GameProcessPresence.Exited;
    }

    /// <summary>Explicit Start clears pauses only for running, eligible, recognised game windows.</summary>
    public static IReadOnlyList<GameProcessIdentity> PausesAfterExplicitResume(IReadOnlyList<GameProcessIdentity> paused,
        GameDetectionModes modes, IReadOnlyList<ApprovedGameProfile> profiles, GameWindowSnapshot snapshot, uint selfPid,
        string selfExecutablePath)
    {
        if (snapshot.Status != GameScanStatus.Complete || !GameDetectionPolicy.ValidateProfiles(profiles, out _))
            throw new InvalidOperationException("Running game identities could not be verified.");
        var resumed = RecognizedWindows(modes, profiles, snapshot, selfPid, selfExecutablePath).Select(window => window.Process).ToArray();
        return paused.Where(identity => !resumed.Any(current => current.Matches(identity))).ToArray();
    }

    /// <summary>Eligible windows of recognised games in a full snapshot (used only on explicit Stop/Start).</summary>
    public static IEnumerable<GameWindowObservation> RecognizedWindows(GameDetectionModes modes,
        IReadOnlyList<ApprovedGameProfile> profiles, GameWindowSnapshot snapshot, uint selfPid, string selfExecutablePath) =>
        snapshot.Windows.Where(window => window.Eligible && !IsSelf(window, selfPid, selfExecutablePath) &&
            IsRecognized(modes, profiles, window.Process.ExecutablePath, window.Title));

    public static bool IsRecognized(GameDetectionModes modes, IReadOnlyList<ApprovedGameProfile>? profiles, string path, string? title) =>
        modes.Any && Identify(path, title, modes.ProfilesFor(profiles), modes.ZeroSetup) != null;

    /// <summary>
    /// A saved pause blocks background replay while a consent still covers it.
    /// Pauses carry no window title, so a title-gated host (javaw, Discovery)
    /// counts: it was only paused because its title matched at Stop time.
    /// </summary>
    public static bool HasBlockingGamePause(GameDetectionModes modes, IReadOnlyList<ApprovedGameProfile> profiles,
        IReadOnlyList<GameProcessIdentity> paused) => modes.Any &&
        paused.Any(identity => IsRecognized(modes, profiles, identity.ExecutablePath, null) ||
            (modes.ZeroSetup && GameDetectionPolicy.TryNormalizePath(identity.ExecutablePath, out string path) && !IsExcludedPath(path) &&
             GameNameResolver.IsTitleGatedHost(path[(path.LastIndexOf('\\') + 1)..])));

    private static bool IsSelf(GameWindowObservation window, uint selfPid, string selfExecutablePath) =>
        window.Process.Pid == selfPid || (!string.IsNullOrEmpty(selfExecutablePath) &&
            string.Equals(window.Process.ExecutablePath, selfExecutablePath, StringComparison.OrdinalIgnoreCase));

    private static bool IsExcludedExecutable(string exeName) =>
        ExcludedExecutables.Contains(exeName) ||
        exeName.Contains(LauncherInfix, StringComparison.OrdinalIgnoreCase) ||
        ExcludedPrefixes.Any(prefix => exeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsExcludedPath(string path) =>
        ExcludedPathSegments.Any(segment => path.Contains(segment, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// An Xbox / Game Pass game installed as a Store package: its exe sits in a Content folder of the
    /// package, or directly in the package folder, and neither the package nor the exe is a known
    /// app or system component. The package folder has no friendly name, so the window title names
    /// the game (the exe name when there is no title).
    /// </summary>
    private static string? StorePackageGame(string path, string exeName, string? windowTitle)
    {
        int start = path.IndexOf(WindowsAppsRoot, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += WindowsAppsRoot.Length;
        int end = path.IndexOf('\\', start);
        if (end <= start) return null; // An exe directly in WindowsApps.
        string package = path[start..end];
        string packageName = package.Split('_')[0];
        if (packageName.Length == 0 || ExcludedPackagePrefixes.Any(prefix =>
                packageName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return null;
        if (ExcludedPackageExecutables.Contains(exeName)) return null;
        string inside = path[(end + 1)..];
        bool content = inside.StartsWith(ContentFolder, StringComparison.OrdinalIgnoreCase) ||
                       inside.Contains("\\" + ContentFolder, StringComparison.OrdinalIgnoreCase);
        bool packageRoot = inside.IndexOf('\\') < 0;
        if (!content && !packageRoot) return null;
        string title = (windowTitle ?? "").Trim();
        if (title.Length is > 0 and <= ClipOrganization.MaxGameNameLength) return title;
        return Path.GetFileNameWithoutExtension(exeName);
    }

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

    private static readonly HashSet<string> GenericUnrealSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "Engine", "Game", "ShooterGame", "Client", "Content", "Shipping", "UE4Game", "UnrealGame", "Binaries", "Windows", "Win64", "WinGDK",
    };

    /// <summary>
    /// Unreal Engine 4/5 shipping binaries (*-Win64-Shipping.exe / *-WinGDK-Shipping.exe)
    /// installed outside the known launcher library roots (e.g., custom drive folders).
    /// Requires the standard \Binaries\Win64\ or \Binaries\WinGDK\ game layout.
    /// </summary>
    private static string? UnrealShippingGame(string path, string exeName, string? windowTitle)
    {
        bool shippingExe = exeName.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) ||
                           exeName.EndsWith("-WinGDK-Shipping.exe", StringComparison.OrdinalIgnoreCase);
        if (!shippingExe) return null;
        int binariesIndex = path.IndexOf(@"\Binaries\Win64\", StringComparison.OrdinalIgnoreCase);
        if (binariesIndex < 0) binariesIndex = path.IndexOf(@"\Binaries\WinGDK\", StringComparison.OrdinalIgnoreCase);
        if (binariesIndex <= 3) return null;
        int parentSlash = path.LastIndexOf('\\', binariesIndex - 1);
        if (parentSlash >= 0 && binariesIndex - parentSlash - 1 > 0)
        {
            string parentFolder = path[(parentSlash + 1)..binariesIndex].Trim();
            if (parentFolder.Length is > 0 and <= ClipOrganization.MaxGameNameLength &&
                !GenericUnrealSegments.Contains(parentFolder))
                return parentFolder;
        }
        string stem = Path.GetFileNameWithoutExtension(exeName);
        int suffixLen = exeName.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase)
            ? "-Win64-Shipping".Length : "-WinGDK-Shipping".Length;
        string cleanedStem = stem.Length > suffixLen ? stem[..^suffixLen].Trim() : "";
        if (cleanedStem.Length is > 0 and <= ClipOrganization.MaxGameNameLength &&
            !GenericUnrealSegments.Contains(cleanedStem))
            return cleanedStem;
        string resolved = GameNameResolver.Resolve(exeName, windowTitle ?? "").Trim();
        return resolved.Length is > 0 and <= ClipOrganization.MaxGameNameLength ? resolved : null;
    }
}
