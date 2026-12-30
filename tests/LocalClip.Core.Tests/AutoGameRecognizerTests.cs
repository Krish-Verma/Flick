using System.Text.Json;
using LocalClip.Core.Audio;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Models;

namespace LocalClip.Core.Tests;

public sealed class AutoGameRecognizerTests
{
    private const string Apex = @"C:\Program Files (x86)\Steam\steamapps\common\Apex Legends\r5apex.exe";

    private static ApprovedGameProfile Profile(string path, string name = "My override", bool enabled = true) =>
        new() { Id = Guid.NewGuid(), Enabled = enabled, Name = name, ExecutablePath = path };

    private static GameWindowObservation Window(string path = Apex, uint pid = 20, ulong birth = 100, ulong hwnd = 50,
        int width = 1920, int height = 1080, string title = "Apex Legends") =>
        new(new(path, pid, birth), hwnd, title, "GameWindow", true, false, false, false, width, height, IsForeground: true);

    // ----- Brief-named tests -----

    [Theory]
    [InlineData(@"D:\Games\Valorant\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe", "Valorant")]
    [InlineData(@"D:\Loading Bay\Marvel Rivals\MarvelGame\Marvel\Binaries\Win64\Marvel-Win64-Shipping.exe", "Marvel Rivals")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\MarvelRivals\MarvelGame\Marvel\Binaries\Win64\Marvel-Win64-Shipping.exe", "Marvel Rivals")]
    [InlineData(@"C:\Somewhere\Else\cs2.exe", "Counter-Strike 2")]
    [InlineData(@"C:\Games\EldenRing\Game\ELDENRING.EXE", "Elden Ring")]
    public void Recognize_KnownExe(string path, string expected)
    {
        var game = AutoGameRecognizer.Recognize(path, "Some window", 1920, 1080, false, false);
        Assert.NotNull(game);
        Assert.Equal(expected, game.Name);
        Assert.Equal(GameRecognitionSource.KnownTitle, game.Source);
        Assert.Equal(path, game.ExecutablePath, ignoreCase: true);
    }

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Some Indie Game\bin\x64\indie.exe", "Some Indie Game")]
    [InlineData(@"E:\SteamLibrary\STEAMAPPS\COMMON\Hades II\Ship\Hades2.exe", "Hades II")]
    [InlineData(@"C:\Program Files\Epic Games\Satisfactory\FactoryGame.exe", "Satisfactory")]
    [InlineData(@"C:\Riot Games\2XKO\game.exe", "2XKO")]
    [InlineData(@"C:\Program Files (x86)\Battle.net\Some Game\run.exe", "Some Game")]
    [InlineData(@"C:\Program Files\Blizzard\StarCraft II\SC2.exe", "StarCraft II")]
    [InlineData(@"C:\Program Files\EA Games\Apex Legends Mobile\a.exe", "Apex Legends Mobile")]
    [InlineData(@"C:\Program Files\Electronic Arts\Dead Space\DeadSpace.exe", "Dead Space")]
    [InlineData(@"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games\Anno 1800\Bin\Win64\Anno1800.exe", "Anno 1800")]
    [InlineData(@"D:\XboxGames\Forza Horizon 5\Content\ForzaHorizon5.exe", "Forza Horizon 5")]
    [InlineData(@"C:\Program Files (x86)\GOG Galaxy\Games\Disco Elysium\disco.exe", "Disco Elysium")]
    [InlineData(@"D:\Loading Bay\Some NetEase Game\game.exe", "Some NetEase Game")]
    [InlineData(@"C:\Program Files\ModifiableWindowsApps\SomeStoreGame\game.exe", "SomeStoreGame")]
    [InlineData(@"D:\HoYoPlay\games\CustomHoYo\game.exe", "CustomHoYo")]
    [InlineData(@"C:\Program Files\Rockstar Games\Max Payne 3\MaxPayne3.exe", "Max Payne 3")]
    [InlineData(@"D:\CustomGames\ArenaDemo\ArenaDemo\Binaries\Win64\ArenaDemo-Win64-Shipping.exe", "ArenaDemo")]
    public void Recognize_SteamLibraryFolderName(string path, string expected)
    {
        var game = AutoGameRecognizer.Recognize(path, "Window", 1280, 720, false, false);
        Assert.NotNull(game);
        Assert.Equal(expected, game.Name);
        Assert.Equal(GameRecognitionSource.LauncherLibrary, game.Source);
        // The brief's example: the known map still names Apex before the folder does.
        Assert.Equal("Apex Legends", AutoGameRecognizer.Recognize(Apex, "x", 1280, 720, false, false)!.Name);
    }

    // Final review minor 4: Xbox / Game Pass games installed as Store packages.
    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.624F8B84B80_3.1.2.0_x64__8wekyb3d8bbwe\ForzaHorizon5.exe", "Forza Horizon 5")]
    [InlineData(@"C:\Program Files\WindowsApps\Mojang.MinecraftDungeons_1.0.0.0_x64__8wekyb3d8bbwe\Content\Dungeons.exe", "Minecraft Dungeons")]
    [InlineData(@"D:\WindowsApps\BethesdaSoftworks.Starfield_1.7.0.0_x64__3275kfvn8vcwc\Content\Binaries\SomeGame.exe", "Some Store Game")]
    public void Recognize_StorePackageGames(string path, string title)
    {
        var game = AutoGameRecognizer.Recognize(path, title, 1920, 1080, false, false);
        Assert.NotNull(game);
        Assert.Equal(title, game.Name); // The package folder has no friendly name; the window names the game.
        Assert.Equal(GameRecognitionSource.LauncherLibrary, game.Source);
        Assert.Equal("ForzaHorizon5", AutoGameRecognizer.Recognize(
            @"C:\Program Files\WindowsApps\Microsoft.624F8B84B80_3.1.2.0_x64__8wekyb3d8bbwe\ForzaHorizon5.exe", "  ", 1920, 1080, false, false)!.Name);
    }

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.WindowsTerminal_1.21.0.0_x64__8wekyb3d8bbwe\WindowsTerminal.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.WindowsStore_22410.1401.0.0_x64__8wekyb3d8bbwe\WinStore.App.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.WindowsCalculator_11.2405.0.0_x64__8wekyb3d8bbwe\CalculatorApp.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.ZuneVideo_10.24.0.0_x64__8wekyb3d8bbwe\Video.UI.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.GamingApp_2410.1001.0.0_x64__8wekyb3d8bbwe\XboxPcApp.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.XboxGamingOverlay_7.124.0.0_x64__8wekyb3d8bbwe\GameBar.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Microsoft.XboxApp_48.104.0.0_x64__8wekyb3d8bbwe\XboxApp.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic_1.248.0.0_x64__zpdnekdrzrea0\Spotify.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\SomePublisher.SomeApp_1.0.0.0_x64__abc\Spotify.exe")]          // known app exe
    [InlineData(@"C:\Program Files\WindowsApps\SomePublisher.SomeApp_1.0.0.0_x64__abc\bin\x64\tool.exe")]  // neither shape
    [InlineData(@"C:\Program Files\WindowsApps\stray.exe")]                                                  // no package folder
    public void Recognize_ExcludesStoreAppsAndSystemPackages(string path) =>
        Assert.Null(AutoGameRecognizer.Recognize(path, "Some window", 1920, 1080, false, false));

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Steam\steam.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Some Game\steamwebhelper.exe")]
    [InlineData(@"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe")]
    [InlineData(@"C:\Riot Games\Riot Client\RiotClientServices.exe")]
    [InlineData(@"C:\Program Files (x86)\Battle.net\Battle.net.exe")]
    [InlineData(@"C:\Program Files\Electronic Arts\EA Desktop\EA Desktop\EADesktop.exe")]
    [InlineData(@"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games\Some Game\UbisoftConnect.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Some Game\EasyAntiCheat_EOS_Setup.exe")]
    [InlineData(@"C:\Program Files\Riot Vanguard\vgtray.exe")]
    [InlineData(@"C:\Program Files\Epic Games\Some Game\Engine\Binaries\Win64\CrashReportClient.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Some Game\UnityCrashHandler64.exe")]
    [InlineData(@"D:\Loading Bay\Marvel Rivals\MarvelRivals_Launcher.exe")]
    [InlineData(@"D:\Loading Bay\LoadingBay.exe")]
    [InlineData(@"D:\Loading Bay\Some Game\AntiCheatExpert.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Steamworks Shared\_CommonRedist\vcredist\2019\VC_redist.x64.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\game.exe")] // No game folder under the root.
    [InlineData(@"C:\Tools\notepad.exe")] // Neither known nor in a library.
    public void Recognize_ExcludesLaunchers(string path) =>
        Assert.Null(AutoGameRecognizer.Recognize(path, "Launcher", 1920, 1080, false, false));

    [Fact]
    public void Recognize_ApprovedProfileWins()
    {
        var approved = Profile(Apex, "Apex (ranked)");
        var game = AutoGameRecognizer.Recognize(Apex, "Apex Legends", 1920, 1080, false, false, [approved]);
        Assert.Equal(new RecognizedGame("Apex (ranked)", Apex, GameRecognitionSource.ApprovedProfile), game);

        // A profile also adds a game Flick would otherwise miss.
        const string missed = @"C:\Tools\MyEmulator\emu.exe";
        Assert.Equal(GameRecognitionSource.ApprovedProfile,
            AutoGameRecognizer.Recognize(missed, "Emu", 1280, 720, false, false, [Profile(missed)])!.Source);

        // A disabled profile is not consulted; built-in recognition still applies.
        Assert.Equal(GameRecognitionSource.KnownTitle,
            AutoGameRecognizer.Recognize(Apex, "x", 1280, 720, false, false, [Profile(Apex, enabled: false)])!.Source);
        Assert.Null(AutoGameRecognizer.Recognize(missed, "Emu", 1280, 720, false, false, [Profile(missed, enabled: false)]));
    }

    [Theory]
    [InlineData(639, 1080, false, false)]
    [InlineData(1920, 359, false, false)]
    [InlineData(1920, 1080, true, false)]
    [InlineData(1920, 1080, false, true)]
    public void Recognize_RejectsSmallOrFlickOrElevated(int width, int height, bool isFlick, bool isElevated)
    {
        Assert.Null(AutoGameRecognizer.Recognize(Apex, "Apex Legends", width, height, isFlick, isElevated));
        Assert.Null(AutoGameRecognizer.Recognize(Apex, "Apex Legends", width, height, isFlick, isElevated, [Profile(Apex)]));
        Assert.NotNull(AutoGameRecognizer.Recognize(Apex, "Apex Legends", 640, 360, false, false));
    }

    // ----- Supporting rules -----

    private static readonly GameDetectionModes ZeroSetup = new(false, true);
    private static readonly GameDetectionModes ApprovedOnly = new(true, false);
    private static readonly GameDetectionModes Both = new(true, true);

    [Theory]
    [InlineData("")]
    [InlineData("r5apex.exe")]
    [InlineData(@"\\server\share\steamapps\common\Game\game.exe")]
    [InlineData(@"C:\Games\..\steamapps\common\Game\game.exe")]
    public void RecognizeRefusesUnobservedOrAmbiguousPaths(string path) =>
        Assert.Null(AutoGameRecognizer.Recognize(path, "Apex Legends", 1920, 1080, false, false));

    [Theory]
    [InlineData(@"C:\Program Files\Epic Games\Some Game\EOSOverlayRenderer-Win64-Shipping.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\wallpaper64.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\bin\ui32.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Some Game\SomeGameLauncher.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Some Game\launcher.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\OBS Studio\bin\64bit\obs64.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Blender\blender.exe")]
    [InlineData(@"C:\Users\me\Downloads\cs2.exe")]
    [InlineData(@"C:\Users\me\AppData\Local\Temp\steamapps\common\Game\game.exe")]
    [InlineData(@"D:\Temp\Riot Games\VALORANT\game.exe")]
    public void RecognizeExcludesToolsOverlaysAndDownloadedExecutables(string path) =>
        Assert.Null(AutoGameRecognizer.Recognize(path, "Game", 1920, 1080, false, false));

    [Theory]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Tempest Rising\TempestRising.exe", "Tempest Rising")]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Temple Run\TempleRun.exe", "Temple Run")]
    [InlineData(@"D:\Templates\steamapps\common\Some Game\game.exe", "Some Game")]
    [InlineData(@"D:\Downloadsville\steamapps\common\Some Game\game.exe", "Some Game")]
    public void Recognize_DoesNotRejectGameFoldersStartingWithTemp(string path, string expected) =>
        Assert.Equal(expected, AutoGameRecognizer.Recognize(path, "Game", 1920, 1080, false, false)?.Name);

    [Theory]
    [InlineData(@"C:\Users\x\Downloads\Game\game.exe")]
    [InlineData(@"C:\Users\x\Downloads\steamapps\common\Game\game.exe")]
    [InlineData(@"C:\Users\x\AppData\Local\Temp\steamapps\common\Game\game.exe")]
    [InlineData(@"D:\Temp\steamapps\common\Game\game.exe")]
    public void Recognize_StillRejectsDownloadsAndTempFolders(string path) =>
        Assert.Null(AutoGameRecognizer.Recognize(path, "Game", 1920, 1080, false, false));

    [Fact]
    public void ApprovedProfileStillAppliesInADownloadsFolder()
    {
        const string path = @"C:\Users\me\Downloads\Indie\indie.exe";
        Assert.Equal(GameRecognitionSource.ApprovedProfile,
            AutoGameRecognizer.Recognize(path, "Indie", 1280, 720, false, false, [Profile(path)])!.Source);
    }

    [Fact]
    public void MinecraftNeedsItsTitleOnTheJavaHost()
    {
        const string java = @"C:\Program Files\Java\bin\javaw.exe";
        Assert.Equal("Minecraft", AutoGameRecognizer.Recognize(java, "Minecraft 1.21", 1280, 720, false, false)!.Name);
        Assert.Null(AutoGameRecognizer.Recognize(java, "Some IDE", 1280, 720, false, false));
    }

    [Fact]
    public void PollingRunsOnlyWhileAConsentCanActOrAutomaticReplayIsArmed()
    {
        Assert.False(AutoGameRecognizer.ShouldPoll(default, [], false));
        Assert.True(AutoGameRecognizer.ShouldPoll(ZeroSetup, [], false)); // Zero-setup: no profile needed.
        Assert.False(AutoGameRecognizer.ShouldPoll(ApprovedOnly, [], false)); // Main: approved-only needs a profile.
        Assert.True(AutoGameRecognizer.ShouldPoll(ApprovedOnly, [Profile(Apex)], false));
        Assert.False(AutoGameRecognizer.ShouldPoll(ApprovedOnly, [Profile(Apex, enabled: false)], false));
        Assert.True(AutoGameRecognizer.ShouldPoll(default, [], true)); // Watch an armed game for exit.
        Assert.False(AutoGameRecognizer.ShouldPoll(ZeroSetup, [Profile("game.exe")], false));
        Assert.False(AutoGameRecognizer.ShouldPoll(ZeroSetup, null, false));
    }

    [Fact]
    public void EvaluateRecognisesTheForegroundGame()
    {
        var decision = AutoGameRecognizer.Evaluate(ZeroSetup, [], Window(), 999, @"C:\Flick\Flick.exe");
        Assert.Equal(GameDetectionReason.Eligible, decision.Reason);
        Assert.Equal("Apex Legends", decision.Game!.Name);
        Assert.Null(decision.Profile);
        Assert.Equal(Window(), decision.Window);
    }

    [Fact]
    public void EvaluateUsesApprovedProfileForTheForegroundGame()
    {
        var approved = Profile(Apex);
        foreach (var modes in new[] { ApprovedOnly, Both })
        {
            var decision = AutoGameRecognizer.Evaluate(modes, [approved], Window(), 999, "");
            Assert.Equal(GameDetectionReason.Eligible, decision.Reason);
            Assert.Same(approved, decision.Profile);
            Assert.Equal(GameRecognitionSource.ApprovedProfile, decision.Game!.Source);
        }
    }

    [Fact]
    public void ConsentsAreIndependent()
    {
        // Approved-only (main's meaning) never starts an unapproved game.
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(ApprovedOnly, [Profile(@"C:\Other\game.exe")],
            Window(), 999, "").Reason);
        Assert.Equal(GameDetectionReason.NoProfiles, AutoGameRecognizer.Evaluate(ApprovedOnly, [], Window(), 999, "").Reason);
        // Zero-setup alone does not act on profiles the user has switched off.
        const string missed = @"C:\Tools\MyEmulator\emu.exe";
        Assert.Equal(GameDetectionReason.NoMatch,
            AutoGameRecognizer.Evaluate(ZeroSetup, [Profile(missed)], Window(missed), 999, "").Reason);
        var known = AutoGameRecognizer.Evaluate(ZeroSetup, [Profile(Apex)], Window(), 999, "");
        Assert.Equal(GameRecognitionSource.KnownTitle, known.Game!.Source);
        Assert.Null(known.Profile);
    }

    [Fact]
    public void EvaluateDoesNothingWhenDisabledInvalidOrNotAGame()
    {
        Assert.Equal(GameDetectionReason.Disabled, AutoGameRecognizer.Evaluate(default, [], Window(), 999, "").Reason);
        Assert.Equal(GameDetectionReason.InvalidProfiles,
            AutoGameRecognizer.Evaluate(ZeroSetup, [Profile("game.exe")], Window(), 999, "").Reason);
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(ZeroSetup, [], null, 999, "").Reason);
        Assert.Equal(GameDetectionReason.NoMatch,
            AutoGameRecognizer.Evaluate(ZeroSetup, [], Window(@"C:\Tools\notepad.exe"), 999, "").Reason);
    }

    [Fact]
    public void EvaluateNeverRecognisesFlickOrAnIncompleteIdentity()
    {
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(ZeroSetup, [], Window(), 20, "").Reason);
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(ZeroSetup, [], Window(), 999, Apex.ToUpperInvariant()).Reason);
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(ZeroSetup, [], Window(birth: 0), 999, "").Reason);
        Assert.Equal(GameDetectionReason.NoMatch,
            AutoGameRecognizer.Evaluate(ZeroSetup, [], Window() with { IdentityComplete = false }, 999, "").Reason);
    }

    [Fact]
    public void EvaluateWaitsForAnEligibleWindowBeforeStarting()
    {
        foreach (var window in new[] { Window() with { Minimized = true }, Window() with { Visible = false },
            Window() with { Cloaked = true }, Window() with { Elevated = true }, Window() with { ElevationUnknown = true },
            Window() with { Elevated = true, ElevationUnknown = true }, Window() with { ToolWindow = true },
            Window(width: 800, height: 300), Window() with { WindowClass = "WorkerW" } })
            Assert.Equal(GameDetectionReason.Ineligible, AutoGameRecognizer.Evaluate(ZeroSetup, [], window, 999, "").Reason);
    }

    [Fact]
    public void ProcessElevation_ThreeStatesFailClosedWhenTokenUnreadable()
    {
        var standard = Window();
        Assert.Equal(ProcessElevation.Standard, standard.Elevation);
        Assert.True(standard.Eligible);

        var elevated = Window() with { Elevated = true };
        Assert.Equal(ProcessElevation.Elevated, elevated.Elevation);
        Assert.False(elevated.Eligible);

        var unknownWithFlag = Window() with { Elevated = true, ElevationUnknown = true };
        Assert.Equal(ProcessElevation.Unknown, unknownWithFlag.Elevation);
        Assert.False(unknownWithFlag.Eligible);

        // Even if Elevated is omitted, ElevationUnknown alone fails closed.
        var unknownAlone = Window() with { Elevated = false, ElevationUnknown = true };
        Assert.Equal(ProcessElevation.Unknown, unknownAlone.Elevation);
        Assert.False(unknownAlone.Eligible);
    }

    [Fact]
    public void Evaluate_ProtectedAntiCheatGameFailsClosedButPreservesRecognitionForGuidance()
    {
        const string marvelPath = @"D:\Loading Bay\Marvel Rivals\MarvelGame\Marvel\Binaries\Win64\Marvel-Win64-Shipping.exe";
        var protectedWindow = Window(marvelPath, pid: 42, birth: 777, hwnd: 88, title: "Marvel Rivals") with
        {
            Elevated = true,
            ElevationUnknown = true,
        };

        // Never authorizes automatic recording (PRIVACY.md), while keeping game identity for actionable guidance.
        var decision = AutoGameRecognizer.Evaluate(ZeroSetup, [], protectedWindow, 999, @"C:\Flick\Flick.exe");
        Assert.Equal(GameDetectionReason.Ineligible, decision.Reason);
        Assert.NotNull(decision.Game);
        Assert.Equal("Marvel Rivals", decision.Game!.Name);
        Assert.Equal(protectedWindow, decision.Window);
        Assert.True(AutoGameRecognizer.IsProtectedGameWindow(decision.Window));

        // Approved-profile policy also fails closed on unknown elevation.
        var approvedDecision = GameDetectionPolicy.Evaluate(true, [Profile(marvelPath, "Marvel Rivals")],
            new(GameScanStatus.Complete, [protectedWindow]), 999, @"C:\Flick\Flick.exe");
        Assert.Equal(GameDetectionReason.Ineligible, approvedDecision.Reason);

        // Minimized, tiny, cloaked, tool, shell, standard, or known-elevated windows do not trigger protected-game guidance.
        foreach (var nonProtected in new[]
        {
            Window(),
            Window() with { Elevated = true },
            protectedWindow with { Minimized = true },
            protectedWindow with { Visible = false },
            protectedWindow with { Cloaked = true },
            protectedWindow with { ToolWindow = true },
            protectedWindow with { Width = AutoGameRecognizer.MinimumWidth - 1 },
            protectedWindow with { Height = AutoGameRecognizer.MinimumHeight - 1 },
            protectedWindow with { WindowClass = "WorkerW" },
        })
            Assert.False(AutoGameRecognizer.IsProtectedGameWindow(nonProtected));

        // Ignored games count as no match even when protected.
        var ignoredDecision = AutoGameRecognizer.Evaluate(ZeroSetup, [], protectedWindow, 999, @"C:\Flick\Flick.exe",
            ignoredExecutables: ["Marvel-Win64-Shipping.exe"]);
        Assert.Equal(GameDetectionReason.NoMatch, ignoredDecision.Reason);
        Assert.Null(ignoredDecision.Game);
    }

    [Fact]
    public void EvaluateHonoursProcessScopedSuppression()
    {
        Assert.Equal(GameDetectionReason.Suppressed,
            AutoGameRecognizer.Evaluate(ZeroSetup, [], Window(hwnd: 77), 999, "", [Window().Process]).Reason);
        Assert.Equal(GameDetectionReason.Eligible,
            AutoGameRecognizer.Evaluate(ZeroSetup, [], Window(birth: 101), 999, "", [Window().Process]).Reason);
    }

    [Fact]
    public void ZeroSetupSessionFollowsTheProcessThroughMinimiseAltTabAndCloak()
    {
        var active = Window();
        var game = new RecognizedGame("Apex Legends", Apex, GameRecognitionSource.KnownTitle);
        // The window is irrelevant: only the process decides.
        foreach (var current in new[] { active with { Minimized = true }, active with { Cloaked = true },
            active with { IsForeground = false }, Window(hwnd: 51), null })
            Assert.True(AutoGameRecognizer.CanContinue(game, null, active, current, GameProcessPresence.Alive));
        Assert.True(AutoGameRecognizer.CanContinue(game, null, active, null, GameProcessPresence.Unknown));
        Assert.False(AutoGameRecognizer.CanContinue(game, null, active, active, GameProcessPresence.Exited));
        Assert.False(AutoGameRecognizer.CanContinue(game with { ExecutablePath = @"C:\Other\r5apex.exe" }, null, active, active,
            GameProcessPresence.Alive));
    }

    [Fact]
    public void ApprovedProfileSessionKeepsMainsWindowRule()
    {
        var active = Window();
        var approved = Profile(Apex);
        var game = new RecognizedGame("Apex", Apex, GameRecognitionSource.ApprovedProfile);
        Assert.True(AutoGameRecognizer.CanContinue(game, approved, active, active with { IsForeground = false }, GameProcessPresence.Unknown));
        Assert.False(AutoGameRecognizer.CanContinue(game, approved, active, null, GameProcessPresence.Alive));
        Assert.False(AutoGameRecognizer.CanContinue(game, approved, active, active with { Minimized = true }, GameProcessPresence.Alive));
        Assert.False(AutoGameRecognizer.CanContinue(game, approved, active, Window(hwnd: 51), GameProcessPresence.Alive));
        Assert.False(AutoGameRecognizer.CanContinue(game, approved, active, Window(birth: 101), GameProcessPresence.Alive));
        Assert.False(AutoGameRecognizer.CanContinue(game, approved with { Enabled = false }, active, active, GameProcessPresence.Alive));
        Assert.False(AutoGameRecognizer.CanContinue(game, null, active, active, GameProcessPresence.Alive));
    }

    [Fact]
    public void ExplicitResumeClearsOnlyRunningRecognisedGames()
    {
        var paused = Window().Process;
        var unrelated = Window(pid: 21, birth: 101).Process;
        var retained = AutoGameRecognizer.PausesAfterExplicitResume([paused, unrelated], ZeroSetup, [],
            new(GameScanStatus.Complete, [Window()]), 999, "");
        Assert.True(Assert.Single(retained).Matches(unrelated));
        Assert.Single(AutoGameRecognizer.PausesAfterExplicitResume([paused], ZeroSetup, [],
            new(GameScanStatus.Complete, [Window() with { Minimized = true }]), 999, ""));
        Assert.Single(AutoGameRecognizer.PausesAfterExplicitResume([paused], ApprovedOnly, [Profile(@"C:\Other\x.exe")],
            new(GameScanStatus.Complete, [Window()]), 999, ""));
        Assert.Throws<InvalidOperationException>(() => AutoGameRecognizer.PausesAfterExplicitResume([paused], ZeroSetup, [],
            new(GameScanStatus.Truncated, [Window()]), 999, ""));
    }

    [Fact]
    public void RecognisedPausesBlockBackgroundReplayOnlyWhileAConsentCoversThem()
    {
        Assert.True(AutoGameRecognizer.HasBlockingGamePause(ZeroSetup, [], [Window().Process]));
        Assert.False(AutoGameRecognizer.HasBlockingGamePause(default, [], [Window().Process]));
        Assert.False(AutoGameRecognizer.HasBlockingGamePause(ApprovedOnly, [], [Window().Process]));
        Assert.False(AutoGameRecognizer.HasBlockingGamePause(ZeroSetup, [], [Window(@"C:\Tools\notepad.exe").Process]));
        const string missed = @"C:\Tools\MyEmulator\emu.exe";
        Assert.True(AutoGameRecognizer.HasBlockingGamePause(ApprovedOnly, [Profile(missed)], [Window(missed).Process]));
        Assert.False(AutoGameRecognizer.HasBlockingGamePause(ApprovedOnly, [Profile(missed, enabled: false)], [Window(missed).Process]));
        // A paused title-gated host was recognised by its title at Stop time.
        Assert.True(AutoGameRecognizer.HasBlockingGamePause(ZeroSetup, [], [Window(@"C:\Program Files\Java\bin\javaw.exe").Process]));
        Assert.False(AutoGameRecognizer.HasBlockingGamePause(ApprovedOnly, [Profile(missed)],
            [Window(@"C:\Program Files\Java\bin\javaw.exe").Process]));
    }

    // ----- Automatic plan -----

    private static readonly RecognizedGame ApexGame = new("Apex Legends", Apex, GameRecognitionSource.KnownTitle);

    [Fact]
    public void AutomaticPlanBindsTheExactWindowAndKeepsManualPreferences()
    {
        var manual = AppSettings.CreateDefault();
        manual.ReplayDurationSeconds = 90; manual.VideoBitrateKbps = 12345; manual.EnableMicrophone = true;
        string before = JsonSerializer.Serialize(manual);
        var plan = GameCapturePlan.CreateAutomatic(manual, ApexGame, Window());
        Assert.Equal("Window", plan.Settings.TargetType);
        Assert.Equal(50UL, plan.Settings.WindowHwnd);
        Assert.Equal("r5apex.exe", plan.Settings.WindowExecutable);
        Assert.Equal(90, plan.Settings.ReplayDurationSeconds);
        Assert.Equal(12345, plan.Settings.VideoBitrateKbps);
        Assert.True(plan.Settings.EnableMicrophone);
        Assert.Equal(100UL, plan.SourceOptions.ExpectedWindow!.ProcessCreationFileTime);
        Assert.Equal(before, JsonSerializer.Serialize(manual));
        Assert.Throws<ArgumentException>(() => GameCapturePlan.CreateAutomatic(manual, ApexGame, Window() with { Minimized = true }));
        Assert.Throws<ArgumentException>(() => GameCapturePlan.CreateAutomatic(manual, ApexGame, Window(@"C:\Other\r5apex.exe")));
    }

    [Fact]
    public void StaleExplicitGameAudioForTheSameGameIsReboundToTheLiveProcess()
    {
        var manual = AppSettings.CreateDefault();
        manual.AudioMode = "Separated";
        manual.GameAudioSource = new(21, 99, Apex.ToUpperInvariant(), "My Apex");
        string before = JsonSerializer.Serialize(manual);
        var plan = GameCapturePlan.CreateAutomatic(manual, ApexGame, Window());
        Assert.Equal(new AudioProcessIdentity(20, 100, Apex, "My Apex"), plan.Settings.GameAudioSource);
        AudioCapturePolicy.Validate(plan.Settings);
        Assert.Equal(before, JsonSerializer.Serialize(manual));
    }

    [Fact]
    public void ExplicitGameAudioForADifferentGameIsIgnoredForAutomaticSessions()
    {
        var manual = AppSettings.CreateDefault();
        manual.AudioMode = "Separated";
        manual.GameAudioSource = new(30, 100, @"C:\Riot Games\VALORANT\live\VALORANT.exe", "Valorant");
        manual.VoiceAudioSource = new(40, 100, @"C:\Discord\Discord.exe", "Discord");
        var plan = GameCapturePlan.CreateAutomatic(manual, ApexGame, Window());
        Assert.Equal(new AudioProcessIdentity(20, 100, Apex, "Apex Legends"), plan.Settings.GameAudioSource);
        Assert.Equal(40u, plan.Settings.VoiceAudioSource!.ProcessId);
        AudioCapturePolicy.Validate(plan.Settings);
        // The automatic upgrade then sees this game already on the Game track.
        Assert.True(AudioCapturePolicy.TryApplyAutomaticGameAudio(plan.Settings, new(20, 100, Apex, "Apex Legends"), true));
    }

    [Fact]
    public void ApprovedProfilePlanStillRefusesAStaleExplicitGameAudioSource()
    {
        var manual = AppSettings.CreateDefault();
        manual.AudioMode = "Separated";
        manual.GameAudioSource = new(21, 100, Apex, "Old Apex");
        Assert.Throws<InvalidOperationException>(() => GameCapturePlan.Create(manual, Profile(Apex), Window()));
    }

    // ----- Automatic game audio -----

    private static AudioProcessIdentity Identity(uint pid = 20) => new(pid, 100, Apex, "Apex Legends");
    private static readonly AudioProcessIdentity Discord = new(30, 100, @"C:\Discord\Discord.exe", "Discord");

    [Fact]
    public void AutomaticGameAudioKeepsVoiceChatOnItsOwnTrack()
    {
        var transient = AppSettings.CreateDefault();
        Assert.True(AudioCapturePolicy.TryApplyAutomaticGameAudio(transient, Identity(), true, Discord));
        Assert.Equal("Separated", transient.AudioMode);
        Assert.Equal(Identity(), transient.GameAudioSource);
        Assert.Equal(Discord, transient.VoiceAudioSource);
        AudioCapturePolicy.Validate(transient);
    }

    [Fact]
    public void AutomaticGameAudioFromSystemFallbackClearsAStaleUnresolvedVoice()
    {
        var transient = AppSettings.CreateDefault();
        transient.VoiceAudioSource = Discord;
        Assert.True(AudioCapturePolicy.TryApplyAutomaticGameAudio(transient, Identity(), true));
        Assert.Null(transient.VoiceAudioSource);
        AudioCapturePolicy.Validate(transient);
    }

    [Fact]
    public void AutomaticGameAudioFillsAnEmptyGameRoleAndKeepsVoice()
    {
        var transient = AppSettings.CreateDefault();
        transient.AudioMode = "Separated";
        transient.VoiceAudioSource = Discord;
        Assert.True(AudioCapturePolicy.TryApplyAutomaticGameAudio(transient, Identity(), true));
        Assert.Equal(Identity(), transient.GameAudioSource);
        Assert.Equal(30u, transient.VoiceAudioSource!.ProcessId);
    }

    [Fact]
    public void AutomaticGameAudioNeverOverridesADifferentExplicitChoiceOrTheOptOut()
    {
        var explicitChoice = AppSettings.CreateDefault();
        explicitChoice.AudioMode = "Separated";
        explicitChoice.GameAudioSource = Identity(20);
        Assert.False(AudioCapturePolicy.TryApplyAutomaticGameAudio(explicitChoice, Identity(40), true, Discord));
        Assert.Equal(20u, explicitChoice.GameAudioSource!.ProcessId);
        Assert.Null(explicitChoice.VoiceAudioSource);

        var optedOut = AppSettings.CreateDefault();
        Assert.False(AudioCapturePolicy.TryApplyAutomaticGameAudio(optedOut, Identity(), false, Discord));
        Assert.Equal("SystemFallback", optedOut.AudioMode);
        Assert.Null(optedOut.GameAudioSource);

        var noIdentity = AppSettings.CreateDefault();
        Assert.False(AudioCapturePolicy.TryApplyAutomaticGameAudio(noIdentity, null, true));
        Assert.False(AudioCapturePolicy.TryApplyAutomaticGameAudio(noIdentity, new(20, 0, Apex, "x"), true));
        Assert.Equal("SystemFallback", noIdentity.AudioMode);

        var voiceIsGame = AppSettings.CreateDefault();
        voiceIsGame.AudioMode = "Separated";
        voiceIsGame.VoiceAudioSource = Identity(20);
        Assert.False(AudioCapturePolicy.TryApplyAutomaticGameAudio(voiceIsGame, Identity(20), true));
        Assert.Null(voiceIsGame.GameAudioSource);

        var pickedVoiceIsGame = AppSettings.CreateDefault();
        Assert.True(AudioCapturePolicy.TryApplyAutomaticGameAudio(pickedVoiceIsGame, Identity(20), true, Identity(20)));
        Assert.Null(pickedVoiceIsGame.VoiceAudioSource);
    }

    [Theory]
    [InlineData("App audio requires Windows build 20348 or newer. Select System Audio explicitly if desired.", true)]
    [InlineData("This Windows/helper version does not support exact app audio. Select System Audio explicitly or update Flick.", true)]
    [InlineData("Game Audio could not attach to the exact selected process; refresh the source or choose System Audio explicitly", true)]
    [InlineData("Voice Audio could not attach to the exact selected process; refresh the source or choose System Audio explicitly", true)]
    [InlineData("Game and Voice audio process trees overlap. Select distinct apps to avoid duplicate audio.", true)]
    [InlineData("App audio identity is incomplete; refresh and select the app again", true)]
    [InlineData("Refresh and select an available app audio source.", true)]
    [InlineData("Game and Voice must use different app process trees.", true)]
    [InlineData("No hardware encoder could be initialised", false)]
    [InlineData("The consented window identity is incomplete or changed.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAudioFailuresQualifyForTheAutomaticAudioRetry(string? message, bool expected) =>
        Assert.Equal(expected, AudioCapturePolicy.IsAudioStartFailure(message));

    // ----- Voice app picker -----

    [Fact]
    public void PickChoosesTheFirstRunningVoiceAppButNeverTheGame()
    {
        (string, int)[] running = [("explorer.exe", 4), ("r5apex.exe", 20), ("DISCORD.EXE", 30), ("mumble.exe", 31)];
        Assert.Equal(("DISCORD.EXE", 30), VoiceAppPicker.Pick(running, 20));
        Assert.Equal(("mumble.exe", 31), VoiceAppPicker.Pick(running, 30));
        Assert.Null(VoiceAppPicker.Pick([("explorer.exe", 4), ("r5apex.exe", 20)], 20));
        Assert.Null(VoiceAppPicker.Pick([("Discord.exe", 0)], 20));
        foreach (string exe in new[] { "Discord.exe", "DiscordPTB.exe", "DiscordCanary.exe", "ts3client_win64.exe", "TeamSpeak.exe",
            "mumble.exe", "Guilded.exe", "Element.exe", "slack.exe" })
            Assert.NotNull(VoiceAppPicker.Pick([(exe, 50)], 20));
        Assert.Null(VoiceAppPicker.Pick([("Spotify.exe", 50), ("chrome.exe", 51)], 20));
    }

    [Fact]
    public void PickPrefersTheRootOfAMultiProcessVoiceApp()
    {
        (string, int, int)[] running = [("Discord.exe", 41, 40), ("Discord.exe", 40, 4), ("Discord.exe", 42, 40)];
        Assert.Equal(("Discord.exe", 40), VoiceAppPicker.Pick(running, 20));
        // A game launched under the voice app is never picked.
        Assert.Equal(("Discord.exe", 41), VoiceAppPicker.Pick([("Discord.exe", 40, 4), ("Discord.exe", 41, 40)], 40));
    }

    private static AudioProcessIdentity? Reader(int pid, string name) => pid switch
    {
        30 => new(30, 500, @"C:\Users\me\AppData\Local\Discord\app-1.0\Discord.exe", name),
        31 => new(31, 0, @"C:\mumble\mumble.exe", name), // Incomplete.
        32 => new(32, 600, @"C:\mumble\mumble.exe", name),
        _ => null
    };

    [Fact]
    public void ResolveKeepsALiveSavedVoiceAndRebindsAStaleOne()
    {
        var live = new AudioProcessIdentity(30, 500, @"C:\Users\me\AppData\Local\Discord\app-1.0\Discord.exe", "My Discord");
        Assert.Same(live, VoiceAppPicker.Resolve(live, false, [], 20, Reader));
        var stale = live with { ProcessId = 99, CreationTime = 1 };
        Assert.Equal(live, VoiceAppPicker.Resolve(stale, true, [("Discord.exe", 30, 4)], 20, Reader));
    }

    [Fact]
    public void ResolveKeepsAnUnresolvableExplicitSeparatedVoiceButPicksForSystemAudio()
    {
        var gone = new AudioProcessIdentity(99, 1, @"C:\TeamSpeak\ts3client_win64.exe", "TeamSpeak");
        (string, int, int)[] running = [("mumble.exe", 31, 4), ("mumble.exe", 32, 4)];
        Assert.Same(gone, VoiceAppPicker.Resolve(gone, true, running, 20, Reader));
        // The first mumble has an incomplete identity, so the next one is used.
        Assert.Equal(32u, VoiceAppPicker.Resolve(gone, false, running, 20, Reader)!.ProcessId);
        Assert.Equal(32u, VoiceAppPicker.Resolve(null, false, running, 20, Reader)!.ProcessId);
        Assert.Null(VoiceAppPicker.Resolve(null, false, [("Discord.exe", 20, 4)], 20, Reader));
        Assert.Null(VoiceAppPicker.Resolve(null, false, [], 20, Reader));
    }

    // ----- Settings: two independent consents -----

    private static AppSettings LoadRaw(string json)
    {
        string path = Path.GetTempFileName();
        try { File.WriteAllText(path, json); return AppSettings.LoadExistingFile(path); }
        finally { File.Delete(path); }
    }

    private static string WithoutKeys(AppSettings settings, params string[] keys)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(settings));
        return JsonSerializer.Serialize(document.RootElement.EnumerateObject().Where(property => !keys.Contains(property.Name))
            .ToDictionary(property => property.Name, property => property.Value));
    }

    [Fact]
    public void NewSettingsDefaultToOffAndAutomaticAudio()
    {
        var settings = AppSettings.CreateDefault();
        Assert.False(settings.AutoStartReplayForGames);
        Assert.False(settings.ZeroSetupOfferPending);
        Assert.True(settings.SeparateGameAudioAutomatically);
        var loaded = LoadRaw(JsonSerializer.Serialize(settings));
        Assert.False(loaded.AutoStartReplayForGames);
        Assert.False(loaded.ZeroSetupOfferPending);
        Assert.True(loaded.SeparateGameAudioAutomatically);
        Assert.False(loaded.RequiresExplicitSettingsSave);
    }

    [Fact]
    public void ExistingApprovedGameUsersAreOfferedZeroSetupButNotOptedIn()
    {
        var settings = AppSettings.CreateDefault();
        settings.GameDetectionEnabled = true;
        settings.ApprovedGameProfiles = [Profile(Apex)];
        var loaded = LoadRaw(WithoutKeys(settings, "AutoStartReplayForGames", "SeparateGameAudioAutomatically", "ZeroSetupOfferPending"));
        Assert.True(loaded.GameDetectionEnabled);
        Assert.False(loaded.AutoStartReplayForGames);
        Assert.True(loaded.ZeroSetupOfferPending);
        Assert.True(loaded.SeparateGameAudioAutomatically);
        Assert.False(loaded.RequiresExplicitSettingsSave);
    }

    [Fact]
    public void TheOfferIsShownOnlyOnce()
    {
        var settings = AppSettings.CreateDefault();
        settings.GameDetectionEnabled = true;
        settings.ApprovedGameProfiles = [Profile(Apex)];
        settings.ZeroSetupOfferPending = false; // Answered and saved.
        Assert.False(LoadRaw(JsonSerializer.Serialize(settings)).ZeroSetupOfferPending);
        var withoutDetection = AppSettings.CreateDefault();
        Assert.False(LoadRaw(WithoutKeys(withoutDetection, "ZeroSetupOfferPending")).ZeroSetupOfferPending);
    }

    [Fact]
    public void SwitchesAreIndependent()
    {
        var settings = AppSettings.CreateDefault();
        settings.AutoStartReplayForGames = true;
        Assert.False(settings.GameDetectionEnabled);
        var loaded = LoadRaw(JsonSerializer.Serialize(settings));
        Assert.False(loaded.GameDetectionEnabled);
        Assert.True(loaded.AutoStartReplayForGames); // Zero-setup needs no approved games.
        Assert.Empty(loaded.ApprovedGameProfiles);
        Assert.False(loaded.RequiresExplicitSettingsSave);
    }

    [Fact]
    public void ApprovedOnlyDetectionWithoutAProfileIsStillRepairedAsOnMain()
    {
        var settings = AppSettings.CreateDefault();
        settings.GameDetectionEnabled = true;
        settings.AutoStartReplayForGames = true;
        var loaded = LoadRaw(JsonSerializer.Serialize(settings));
        Assert.False(loaded.GameDetectionEnabled);
        Assert.False(loaded.AutoStartReplayForGames);
        Assert.True(loaded.RequiresExplicitSettingsSave);
    }

    [Fact]
    public void RepairedOrUnknownSchemaTurnsBothSwitchesOff()
    {
        var settings = AppSettings.CreateDefault();
        settings.SchemaVersion = 5;
        settings.AutoStartReplayForGames = true;
        var loaded = LoadRaw(JsonSerializer.Serialize(settings));
        Assert.False(loaded.GameDetectionEnabled);
        Assert.False(loaded.AutoStartReplayForGames);
        Assert.False(loaded.ZeroSetupOfferPending);
        Assert.True(loaded.RequiresExplicitSettingsSave);
    }
}
