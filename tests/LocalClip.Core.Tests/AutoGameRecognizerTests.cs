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
    public void Recognize_SteamLibraryFolderName(string path, string expected)
    {
        var game = AutoGameRecognizer.Recognize(path, "Window", 1280, 720, false, false);
        Assert.NotNull(game);
        Assert.Equal(expected, game.Name);
        Assert.Equal(GameRecognitionSource.LauncherLibrary, game.Source);
        // The brief's example: the known map still names Apex before the folder does.
        Assert.Equal("Apex Legends", AutoGameRecognizer.Recognize(Apex, "x", 1280, 720, false, false)!.Name);
    }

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

    [Theory]
    [InlineData("")]
    [InlineData("r5apex.exe")]
    [InlineData(@"\\server\share\steamapps\common\Game\game.exe")]
    [InlineData(@"C:\Games\..\steamapps\common\Game\game.exe")]
    public void RecognizeRefusesUnobservedOrAmbiguousPaths(string path) =>
        Assert.Null(AutoGameRecognizer.Recognize(path, "Apex Legends", 1920, 1080, false, false));

    [Fact]
    public void MinecraftNeedsItsTitleOnTheJavaHost()
    {
        const string java = @"C:\Program Files\Java\bin\javaw.exe";
        Assert.Equal("Minecraft", AutoGameRecognizer.Recognize(java, "Minecraft 1.21", 1280, 720, false, false)!.Name);
        Assert.Null(AutoGameRecognizer.Recognize(java, "Some IDE", 1280, 720, false, false));
    }

    [Fact]
    public void PollingRunsOnlyWhileAutoStartIsOnOrAutomaticReplayIsArmed()
    {
        Assert.False(AutoGameRecognizer.ShouldPoll(false, [], false));
        Assert.True(AutoGameRecognizer.ShouldPoll(true, [], false)); // Zero-setup: no profile needed.
        Assert.True(AutoGameRecognizer.ShouldPoll(false, [], true)); // Watch an armed game for exit.
        Assert.False(AutoGameRecognizer.ShouldPoll(true, [Profile("game.exe")], false));
        Assert.False(AutoGameRecognizer.ShouldPoll(true, null, false));
    }

    [Fact]
    public void EvaluateRecognisesTheForegroundGame()
    {
        var decision = AutoGameRecognizer.Evaluate(true, [], Window(), 999, @"C:\Flick\Flick.exe");
        Assert.Equal(GameDetectionReason.Eligible, decision.Reason);
        Assert.Equal("Apex Legends", decision.Game!.Name);
        Assert.Null(decision.Profile);
        Assert.Equal(Window(), decision.Window);
    }

    [Fact]
    public void EvaluateUsesApprovedProfileForTheForegroundGame()
    {
        var approved = Profile(Apex);
        var decision = AutoGameRecognizer.Evaluate(true, [approved], Window(), 999, "");
        Assert.Equal(GameDetectionReason.Eligible, decision.Reason);
        Assert.Same(approved, decision.Profile);
        Assert.Equal(GameRecognitionSource.ApprovedProfile, decision.Game!.Source);
    }

    [Fact]
    public void EvaluateDoesNothingWhenDisabledInvalidOrNotAGame()
    {
        Assert.Equal(GameDetectionReason.Disabled, AutoGameRecognizer.Evaluate(false, [], Window(), 999, "").Reason);
        Assert.Equal(GameDetectionReason.InvalidProfiles,
            AutoGameRecognizer.Evaluate(true, [Profile("game.exe")], Window(), 999, "").Reason);
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(true, [], null, 999, "").Reason);
        Assert.Equal(GameDetectionReason.NoMatch,
            AutoGameRecognizer.Evaluate(true, [], Window(@"C:\Tools\notepad.exe"), 999, "").Reason);
    }

    [Fact]
    public void EvaluateNeverRecognisesFlickOrAnIncompleteIdentity()
    {
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(true, [], Window(), 20, "").Reason);
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(true, [], Window(), 999, Apex.ToUpperInvariant()).Reason);
        Assert.Equal(GameDetectionReason.NoMatch, AutoGameRecognizer.Evaluate(true, [], Window(birth: 0), 999, "").Reason);
        Assert.Equal(GameDetectionReason.NoMatch,
            AutoGameRecognizer.Evaluate(true, [], Window() with { IdentityComplete = false }, 999, "").Reason);
    }

    [Fact]
    public void EvaluateWaitsForAnEligibleWindow()
    {
        foreach (var window in new[] { Window() with { Minimized = true }, Window() with { Visible = false },
            Window() with { Cloaked = true }, Window() with { Elevated = true }, Window() with { ToolWindow = true },
            Window(width: 800, height: 300), Window() with { WindowClass = "WorkerW" } })
            Assert.Equal(GameDetectionReason.Ineligible, AutoGameRecognizer.Evaluate(true, [], window, 999, "").Reason);
    }

    [Fact]
    public void EvaluateHonoursProcessScopedSuppression()
    {
        Assert.Equal(GameDetectionReason.Suppressed,
            AutoGameRecognizer.Evaluate(true, [], Window(hwnd: 77), 999, "", [Window().Process]).Reason);
        Assert.Equal(GameDetectionReason.Eligible,
            AutoGameRecognizer.Evaluate(true, [], Window(birth: 101), 999, "", [Window().Process]).Reason);
    }

    [Fact]
    public void ActiveGameContinuesThroughFocusChangesButStopsOnLossOrExit()
    {
        var active = Window();
        var game = new RecognizedGame("Apex Legends", Apex, GameRecognitionSource.KnownTitle);
        Assert.True(AutoGameRecognizer.CanContinue(game, null, active, active with { IsForeground = false }));
        Assert.False(AutoGameRecognizer.CanContinue(game, null, active, null)); // Window gone or process exited.
        Assert.False(AutoGameRecognizer.CanContinue(game, null, active, Window(birth: 101)));
        Assert.False(AutoGameRecognizer.CanContinue(game, null, active, Window(hwnd: 51)));
        Assert.False(AutoGameRecognizer.CanContinue(game, null, active, active with { Minimized = true }));
        Assert.False(AutoGameRecognizer.CanContinue(game, null, active, active with { WindowClass = "Other" }));

        var approved = Profile(Apex);
        var fromProfile = game with { Source = GameRecognitionSource.ApprovedProfile };
        Assert.True(AutoGameRecognizer.CanContinue(fromProfile, approved, active, active));
        Assert.False(AutoGameRecognizer.CanContinue(fromProfile, approved with { Enabled = false }, active, active));
        Assert.False(AutoGameRecognizer.CanContinue(fromProfile, null, active, active));
    }

    [Fact]
    public void ExplicitResumeClearsOnlyRunningRecognisedGames()
    {
        var paused = Window().Process;
        var unrelated = Window(pid: 21, birth: 101).Process;
        var retained = AutoGameRecognizer.PausesAfterExplicitResume([paused, unrelated], [],
            new(GameScanStatus.Complete, [Window()]), 999, "");
        Assert.True(Assert.Single(retained).Matches(unrelated));
        Assert.Single(AutoGameRecognizer.PausesAfterExplicitResume([paused], [],
            new(GameScanStatus.Complete, [Window() with { Minimized = true }]), 999, ""));
        Assert.Throws<InvalidOperationException>(() => AutoGameRecognizer.PausesAfterExplicitResume([paused], [],
            new(GameScanStatus.Truncated, [Window()]), 999, ""));
    }

    [Fact]
    public void RecognisedPausesBlockBackgroundReplayOnlyWhileDetectionIsOn()
    {
        Assert.True(AutoGameRecognizer.HasBlockingGamePause(true, [], [Window().Process]));
        Assert.False(AutoGameRecognizer.HasBlockingGamePause(false, [], [Window().Process]));
        Assert.False(AutoGameRecognizer.HasBlockingGamePause(true, [], [Window(@"C:\Tools\notepad.exe").Process]));
        const string missed = @"C:\Tools\MyEmulator\emu.exe";
        Assert.True(AutoGameRecognizer.HasBlockingGamePause(true, [Profile(missed)], [Window(missed).Process]));
        Assert.False(AutoGameRecognizer.HasBlockingGamePause(true, [Profile(missed, enabled: false)], [Window(missed).Process]));
    }

    [Fact]
    public void AutomaticPlanBindsTheExactWindowAndKeepsManualPreferences()
    {
        var manual = AppSettings.CreateDefault();
        manual.ReplayDurationSeconds = 90; manual.VideoBitrateKbps = 12345; manual.EnableMicrophone = true;
        string before = JsonSerializer.Serialize(manual);
        var game = new RecognizedGame("Apex Legends", Apex, GameRecognitionSource.KnownTitle);
        var plan = GameCapturePlan.CreateAutomatic(manual, game, Window());
        Assert.Equal("Window", plan.Settings.TargetType);
        Assert.Equal(50UL, plan.Settings.WindowHwnd);
        Assert.Equal("r5apex.exe", plan.Settings.WindowExecutable);
        Assert.Equal(90, plan.Settings.ReplayDurationSeconds);
        Assert.Equal(12345, plan.Settings.VideoBitrateKbps);
        Assert.True(plan.Settings.EnableMicrophone);
        Assert.Equal(100UL, plan.SourceOptions.ExpectedWindow!.ProcessCreationFileTime);
        Assert.Equal(before, JsonSerializer.Serialize(manual));
        Assert.Throws<ArgumentException>(() => GameCapturePlan.CreateAutomatic(manual, game, Window() with { Minimized = true }));
        Assert.Throws<ArgumentException>(() => GameCapturePlan.CreateAutomatic(manual, game, Window(@"C:\Other\r5apex.exe")));
    }

    [Fact]
    public void AutomaticPlanNeverRebindsAnExplicitDifferentGameAudioSource()
    {
        var manual = AppSettings.CreateDefault();
        manual.AudioMode = "Separated";
        manual.GameAudioSource = new(21, 100, Apex, "Old Apex");
        var game = new RecognizedGame("Apex Legends", Apex, GameRecognitionSource.KnownTitle);
        Assert.Throws<InvalidOperationException>(() => GameCapturePlan.CreateAutomatic(manual, game, Window()));
    }

    // ----- Automatic game audio -----

    private static AudioProcessIdentity Identity(uint pid = 20) => new(pid, 100, Apex, "Apex Legends");

    [Fact]
    public void AutomaticGameAudioSeparatesTheRecognisedProcessFromSystemFallback()
    {
        var transient = AppSettings.CreateDefault();
        transient.VoiceAudioSource = new(30, 100, @"C:\Discord\Discord.exe", "Discord"); // Stale, unused in fallback.
        Assert.True(AudioCapturePolicy.TryApplyAutomaticGameAudio(transient, Identity(), true));
        Assert.Equal("Separated", transient.AudioMode);
        Assert.Equal(Identity(), transient.GameAudioSource);
        Assert.Null(transient.VoiceAudioSource);
        AudioCapturePolicy.Validate(transient);
    }

    [Fact]
    public void AutomaticGameAudioFillsAnEmptyGameRoleAndKeepsVoice()
    {
        var transient = AppSettings.CreateDefault();
        transient.AudioMode = "Separated";
        transient.VoiceAudioSource = new(30, 100, @"C:\Discord\Discord.exe", "Discord");
        Assert.True(AudioCapturePolicy.TryApplyAutomaticGameAudio(transient, Identity(), true));
        Assert.Equal(Identity(), transient.GameAudioSource);
        Assert.Equal(30u, transient.VoiceAudioSource!.ProcessId);
    }

    [Fact]
    public void AutomaticGameAudioNeverOverridesAnExplicitChoiceOrTheOptOut()
    {
        var explicitChoice = AppSettings.CreateDefault();
        explicitChoice.AudioMode = "Separated";
        explicitChoice.GameAudioSource = Identity(20);
        Assert.False(AudioCapturePolicy.TryApplyAutomaticGameAudio(explicitChoice, Identity(40), true));
        Assert.Equal(20u, explicitChoice.GameAudioSource!.ProcessId);

        var optedOut = AppSettings.CreateDefault();
        Assert.False(AudioCapturePolicy.TryApplyAutomaticGameAudio(optedOut, Identity(), false));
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
    }

    // ----- Settings migration -----

    private static AppSettings LoadRaw(string json)
    {
        string path = Path.GetTempFileName();
        try { File.WriteAllText(path, json); return AppSettings.LoadExistingFile(path); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void NewSettingsDefaultToOffAndAutomaticAudio()
    {
        var settings = AppSettings.CreateDefault();
        Assert.False(settings.AutoStartReplayForGames);
        Assert.True(settings.SeparateGameAudioAutomatically);
        var loaded = LoadRaw(JsonSerializer.Serialize(settings));
        Assert.False(loaded.AutoStartReplayForGames);
        Assert.True(loaded.SeparateGameAudioAutomatically);
        Assert.False(loaded.RequiresExplicitSettingsSave);
    }

    [Fact]
    public void ExistingDetectionMigratesToAutoStart()
    {
        var settings = AppSettings.CreateDefault();
        settings.GameDetectionEnabled = true;
        settings.ApprovedGameProfiles = [Profile(Apex)];
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(settings));
        var legacy = document.RootElement.EnumerateObject()
            .Where(property => property.Name is not ("AutoStartReplayForGames" or "SeparateGameAudioAutomatically"))
            .ToDictionary(property => property.Name, property => property.Value);
        var loaded = LoadRaw(JsonSerializer.Serialize(legacy));
        Assert.True(loaded.GameDetectionEnabled);
        Assert.True(loaded.AutoStartReplayForGames);
        Assert.True(loaded.SeparateGameAudioAutomatically);
        Assert.False(loaded.RequiresExplicitSettingsSave);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void EitherSwitchOnLoadTurnsBothOn(bool detection, bool autoStart)
    {
        var settings = AppSettings.CreateDefault();
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(settings));
        var raw = document.RootElement.EnumerateObject()
            .Where(property => property.Name is not ("GameDetectionEnabled" or "AutoStartReplayForGames"))
            .ToDictionary(property => property.Name, property => (object)property.Value);
        raw["GameDetectionEnabled"] = detection;
        raw["AutoStartReplayForGames"] = autoStart;
        var loaded = LoadRaw(JsonSerializer.Serialize(raw));
        Assert.True(loaded.GameDetectionEnabled);
        Assert.True(loaded.AutoStartReplayForGames);
        Assert.False(loaded.RequiresExplicitSettingsSave);
    }

    [Fact]
    public void ZeroSetupDetectionNeedsNoApprovedGames()
    {
        var settings = AppSettings.CreateDefault();
        settings.AutoStartReplayForGames = true;
        Assert.True(settings.GameDetectionEnabled);
        var loaded = LoadRaw(JsonSerializer.Serialize(settings));
        Assert.True(loaded.GameDetectionEnabled);
        Assert.True(loaded.AutoStartReplayForGames);
        Assert.Empty(loaded.ApprovedGameProfiles);
        Assert.False(loaded.RequiresExplicitSettingsSave);
        settings.GameDetectionEnabled = false;
        Assert.False(settings.AutoStartReplayForGames);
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
        Assert.True(loaded.RequiresExplicitSettingsSave);
    }
}
