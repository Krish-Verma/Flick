using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.Core.Audio;
using LocalClip.Core.Diagnostics;
using LocalClip.Core.GameDetection;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.ViewModels;

public partial class MainViewModel
{
    private DispatcherTimer? _gameTimer;
    // Single-window reads (exit, revalidation) and the explicit Stop/Start
    // scans. Automatic starts use only the foreground probe below.
    private IGameWindowEnumerator _gameEnumerator = new WindowsGameWindowEnumerator();
    private ForegroundGameProbe _foregroundProbe = new();
    private GameSuppressionStore? _gameSuppressionStore;
    private readonly List<GameProcessIdentity> _gameSuppressed = [];
    private Task? _gameOperationTask;
    private Task? _manualStopOperation;
    private bool _manualReplayReserved;
    private CancellationTokenSource? _gameOperationCancellation;
    private bool _gameAutomationBusy, _gameAutomationDisposed, _gameStateUnavailable;
    public const string ProtectedGameBannerKey = "protected-game-detected";
    public const string AutomaticGameAudioBannerKey = "automatic-game-audio-fallback";

    private GameWindowObservation? _automaticGame;
    private ApprovedGameProfile? _automaticGameProfile; // Only when an approved profile matched.
    private RecognizedGame? _automaticRecognition;
    private readonly HashSet<string> _notifiedProtectedGames = new(StringComparer.OrdinalIgnoreCase);
    // The game preferences the live automatic session started under. Its continuation is
    // decided against these, so a Games-page edit to this game waits until the game ends.
    private GamePreferences? _sessionGamePreferences;
    private bool _gamePreferencesDeferred;
    private string? _appliedGamePreferences;
    private int _gamePreferencesRevision;
    private string _gameDetectionStatus = "Automatic game replay is off.";
    public string GameDetectionStatus => _gameDetectionStatus;
    public bool IsAutomaticGameCapture => _automaticGame != null;
    public string AutomaticGameSourceText => _automaticRecognition == null ? "" : "Auto · " + _automaticRecognition.Name;
    // Two consents: approved games only (main), and zero-setup recognition.
    private GameDetectionModes DetectionModes => new(_settings.GameDetectionEnabled, _settings.AutoStartReplayForGames);
    public int ActiveReplayDurationSeconds => _automaticGameProfile?.ReplayDurationSeconds ?? _settings.ReplayDurationSeconds;

    private void PublishGameAutomation(string? status = null)
    {
        if (status != null) _gameDetectionStatus = status;
        OnPropertyChanged(nameof(GameDetectionStatus)); OnPropertyChanged(nameof(IsAutomaticGameCapture));
        OnPropertyChanged(nameof(AutomaticGameSourceText)); OnPropertyChanged(nameof(ActiveReplayDurationSeconds));
        OnPropertyChanged(nameof(BackgroundReplayEnabled)); OnPropertyChanged(nameof(IsAutomaticReplayPaused));
        OnPropertyChanged(nameof(HasAutomaticReplayStartFailure)); OnPropertyChanged(nameof(ReplayWaitingText));
        PublishDiagnosticTest();
    }

    /// <summary>The live automatic session (for Settings → Games' "Applies after this game"), or null.</summary>
    public AutomaticGameSessionInfo? AutomaticGameSession => _automaticGame is { } game && _sessionGamePreferences is { } applied
        ? new(game.Process.ExecutablePath, _automaticGameProfile?.Id, applied, _gamePreferencesDeferred) : null;

    public async Task ApplyGameDetectionPreferencesAsync(bool allowResourceRetry = false)
    {
        if (_settings.RequiresExplicitSettingsSave)
        {
            _gameTimer?.Stop();
            PublishGameAutomation("Review Settings before starting automatic replay.");
            return;
        }
        // Controller ruling (Task 12 review): while a game records automatically, an edit that
        // affects that game (its entry, Ignore on it, the master switch) applies when the game
        // ends. Other edits apply now without touching the session. No restart, no buffer loss.
        if (_automaticGame != null && _sessionGamePreferences != null && !allowResourceRetry)
        {
            var current = GamePreferences.From(_settings);
            var impact = GameSessionRules.Impact(_sessionGamePreferences, current, _automaticGame.Process.ExecutablePath,
                _automaticGameProfile?.Id);
            _gamePreferencesDeferred = impact != GameSessionImpact.None;
            PublishGameAutomation();
            return; // New detections read the live settings; the session keeps its own.
        }
        // Only explicit reviewed Settings Save may clear a resource cutoff;
        // initialization and ordinary activation must retain that suspension.
        if (allowResourceRetry) _automaticReplaySession.AllowResourceRetry();
        _automaticReplaySession.RetryFailedGames();
        _gameReplayWaitingHint = "";
        string preferences = JsonSerializer.Serialize(new { _settings.GameDetectionEnabled, _settings.AutoStartReplayForGames,
            _settings.ApprovedGameProfiles, _settings.IgnoredGameExes });
        if (_appliedGamePreferences == preferences && !_gameStateUnavailable)
        {
            UpdateAutomaticReplayTimer();
            await RunAutomaticReplayTickAsync();
            return;
        }
        _appliedGamePreferences = preferences;
        int revision = ++_gamePreferencesRevision;
        _gameTimer?.Stop();
        await QuiesceGameAutomationAsync();
        if (revision != _gamePreferencesRevision) return;
        if (_automaticGame != null)
        {
            try { await StopCaptureManagedAsync(); ClearAutomaticGame(); }
            catch
            {
                _diagnosticCleanupUnconfirmed = true;
                PublishGameAutomation("Automatic replay cleanup could not be confirmed. Close Flick before recording again.");
                return;
            }
        }
        if (_gameAutomationDisposed || _isPreparingToQuit) return;
        // Zero-setup needs no approved profile; approved-only mode needs one.
        if (!AutoGameRecognizer.ShouldPoll(DetectionModes, _settings.ApprovedGameProfiles, false))
        {
            _gameStateUnavailable = false;
            _lastGameDetectionReason = !DetectionModes.Any ? GameDetectionReason.Disabled
                : GameDetectionPolicy.ValidateProfiles(_settings.ApprovedGameProfiles, out _) ? GameDetectionReason.NoProfiles
                : GameDetectionReason.InvalidProfiles;
            _gameReplayWaitingHint = _lastGameDetectionReason switch
            {
                GameDetectionReason.NoProfiles => "Add a game",
                GameDetectionReason.InvalidProfiles => "Review game settings",
                _ => ""
            };
            PublishGameAutomation(new GameDetectionDecision(_lastGameDetectionReason).StatusText);
            UpdateAutomaticReplayTimer();
            await RunAutomaticReplayTickAsync();
            return;
        }
        try
        {
            // Initialized only by the opened app/explicit Settings Save, never
            // by an unshown WPF fixture or a disabled automation constructor.
            _gameSuppressionStore ??= new GameSuppressionStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalClip", "game-replay-state.json"));
            var saved = await Task.Run(() => _gameSuppressionStore.Load());
            if (revision != _gamePreferencesRevision || _isPreparingToQuit || _gameAutomationDisposed) return;
            _gameSuppressed.Clear();
            _gameSuppressed.AddRange(saved);
            _gameStateUnavailable = false;
        }
        catch (Exception)
        {
            _gameStateUnavailable = true;
            PublishGameAutomation("Automatic game replay is paused because its saved session state could not be read safely.");
            return;
        }
        UpdateAutomaticReplayTimer();
        _gameReplayWaitingHint = "Waiting for game";
        PublishGameAutomation("Waiting for a game.");
        await RunAutomaticReplayTickAsync();
    }

    /// <summary>
    /// "Keep these settings" lifted the review hold that stopped game automation and background
    /// replay. The hold isn't a saved field, so the shell's settings diff reports no change:
    /// re-arm here (game polling, then a tick that also tries background replay) and refresh
    /// "Review Settings" at once, so replay never stays blocked until a restart.
    /// </summary>
    private async void OnSettingsReviewCompleted()
    {
        OnPropertyChanged(nameof(ReplayWaitingText));
        if (_gameAutomationDisposed || _isPreparingToQuit) return;
        try { await ApplyGameDetectionPreferencesAsync(); }
        catch (Exception) { StatusDetails = "Check recording health to resume replay."; }
    }

    private async void GameTimerTick(object? sender, EventArgs e) => await RunAutomaticReplayTickAsync();

    /// <summary>
    /// Adds a recognised game to Settings → Games ("Detected games"). Writes only for a new game,
    /// a new name or a day-old sighting, so a running game costs no settings writes.
    /// </summary>
    private void RecordDetectedGame(RecognizedGame game)
    {
        var history = DetectedGames.Record(_settings.DetectedGames, game, DateTime.UtcNow);
        if (history == null) return;
        _settingsService.TryUpdate(settings => settings.DetectedGames = history.ToList(), out _);
    }

    private async Task RunAutomaticReplayTickAsync()
    {
        if (_automaticReplaySession.ResourceLimitSuspended || _settings.RequiresExplicitSettingsSave || _automaticReplayResumeInProgress || _backgroundReplayStarting || _gameOperationTask != null || _gameAutomationDisposed || _isPreparingToQuit || _gameStateUnavailable ||
            _isRecordingDiagnosticRunning || _diagnosticCleanupUnconfirmed || _refreshingTargets || _pollInProgress || _manualStopOperation != null ||
            DiagnosticReservationAllowed?.Invoke() == false) return;
        // A failed manual attempt must not retain recording ownership forever.
        if (!CaptureActive) _manualReplayReserved = false;
        if (_automaticGame == null && ((_manualReplayReserved && !_backgroundReplayOwned) ||
            (CaptureActive && !_backgroundReplayOwned) || _stopCaptureTask != null || IsReplaySavePending ||
            IsImporting || IsExporting || IsBackgroundWorkActive)) return;
        if (_backgroundReplayOwned && !CaptureActive) _backgroundReplayOwned = false;
        bool shouldRunGameTick = _automaticGame != null ||
            AutoGameRecognizer.ShouldPoll(DetectionModes, _settings.ApprovedGameProfiles, false);
        if (!shouldRunGameTick)
        {
            if (CanTryBackgroundReplayNow())
                await TryStartBackgroundReplayAsync();
            return;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        _gameOperationTask = completion.Task;
        _gameOperationCancellation = cancellation;
        _gameAutomationBusy = true;
        PublishGameAutomation();
        bool suppressBackgroundStart = false;
        try { suppressBackgroundStart = await RunGameTickAsync(cancellation.Token); }
        catch (OperationCanceledException) { suppressBackgroundStart = true; }
        catch (Exception)
        {
            suppressBackgroundStart = true;
            _gameStateUnavailable = true;
            if (_automaticGame != null)
            {
                try { await StopCaptureManagedAsync(); ClearAutomaticGame(); }
                catch { _diagnosticCleanupUnconfirmed = true; }
            }
            PublishGameAutomation("Automatic game replay is paused after a detection or state-storage error. Start replay manually.");
        }
        finally
        {
            _gameAutomationBusy = false;
            _gameOperationCancellation = null;
            _gameOperationTask = null;
            completion.TrySetResult();
            PublishGameAutomation();
        }
        // Starting the saved source here avoids self-awaiting the game-operation
        // reservation through StartCaptureAsync's normal quiesce path. Never start
        // background replay on the same tick an automatic game session failed.
        if (!suppressBackgroundStart && CanTryBackgroundReplayNow())
            await TryStartBackgroundReplayAsync();
    }

    private static string ProtectedGameMessage(string gameName) =>
        $"Detected {gameName} (protected anti-cheat process). Select Display capture or run Flick as Administrator to clip protected games.";

    private static string ProtectedWindowCaptureMessage(string gameName) =>
        $"Couldn't capture {gameName} directly (protected anti-cheat window). Select Display capture or run Flick as Administrator to clip protected games.";

    private static bool IsProtectedWindowCaptureFailure(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        (message.Contains("protected or anti-cheat", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("window_init_failed", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("could not be captured directly", StringComparison.OrdinalIgnoreCase));

    private void NotifyProtectedGameOnce(GameProcessIdentity process, string message)
    {
        if (!process.IsComplete) return;
        if (_notifiedProtectedGames.Count >= GameSuppressionStore.MaximumEntries)
            _notifiedProtectedGames.Clear();
        if (!_notifiedProtectedGames.Add(process.Key)) return;
        FlickLog.Write("GameAutomation", message);
        StatusDetails = message;
        _banners?.Post(ProtectedGameBannerKey, BannerKind.Info, message,
            "Recording settings", () => SettingsPageRequested?.Invoke("Recording"));
    }

    private async Task<bool> RunGameTickAsync(CancellationToken token)
    {
        if (_automaticGame != null)
        {
            var active = _automaticGame;
            var recognized = _automaticRecognition;
            bool fromProfile = recognized?.Source == GameRecognitionSource.ApprovedProfile;
            // Decided against the preferences the session started under (see _sessionGamePreferences).
            var applied = _sessionGamePreferences ?? GamePreferences.From(_settings);
            bool configured = recognized != null && (fromProfile
                ? applied.GameDetectionEnabled && applied.Profiles.Any(profile =>
                    profile.Enabled && profile.Id == _automaticGameProfile?.Id && profile == _automaticGameProfile)
                : applied.AutoStartReplayForGames);
            // Approved-profile sessions re-read only the armed window (main's
            // rule). Zero-setup sessions follow the process: minimised, alt-tabbed
            // or cloaked games keep recording until the process exits.
            GameWindowObservation? current = null;
            var presence = GameProcessPresence.Unknown;
            if (configured && fromProfile) current = await Task.Run(() => _gameEnumerator.Revalidate(active), token);
            else if (configured) presence = await Task.Run(() => _gameEnumerator.Probe(active.Process), token);
            token.ThrowIfCancellationRequested();
            bool sameChoice = configured && AutoGameRecognizer.CanContinue(recognized!, _automaticGameProfile, active, current, presence);
            // Only treat a Faulted/Off helper as a game failure when the game itself is still
            // running and valid — a normal game exit (!sameChoice) must never blacklist the game.
            bool helperFailed = configured && sameChoice && CaptureStatus is ("Faulted" or "Off");
            if (!configured || !sameChoice || helperFailed)
            {
                string? failureReason = helperFailed && _health.Snapshot.LastRecordingIssue is { } issue &&
                    issue.SessionId == _healthSession ? issue.Message : null;
                string? hostStartError = helperFailed ? _captureHost.LastStartError : null;
                bool protectedFailure = helperFailed &&
                    (IsProtectedWindowCaptureFailure(failureReason) || IsProtectedWindowCaptureFailure(hostStartError));
                if (helperFailed) _automaticReplaySession.RecordGameFailure(active.Process);
                await StopCaptureManagedAsync(); ClearAutomaticGame();
                if (protectedFailure)
                {
                    string message = ProtectedWindowCaptureMessage(recognized!.Name);
                    _gameReplayWaitingHint = "Protected game window";
                    RecordCaptureFailure("target-or-engine-fault", message);
                    NotifyProtectedGameOnce(active.Process, message);
                    PublishGameAutomation(message);
                }
                else
                {
                    _gameReplayWaitingHint = helperFailed ? "Start replay to retry" : "Waiting for game window";
                    PublishGameAutomation(helperFailed ? "Game replay couldn't continue. Start replay to retry."
                        : "Waiting for the game window.");
                }
                return helperFailed;
            }
            return false;
        }
        var profiles = _settings.ApprovedGameProfiles.Count == 0
            ? Array.Empty<ApprovedGameProfile>() : _settings.ApprovedGameProfiles.ToArray();
        // Off while Flick is idle: the probe never runs unless auto-start is on.
        if (!AutoGameRecognizer.ShouldPoll(DetectionModes, profiles, false)) return false;
        var foreground = await Task.Run(() => _foregroundProbe.Probe(), token);
        token.ThrowIfCancellationRequested();
        var modes = DetectionModes;
        if (!modes.Any || _isPreparingToQuit || (CaptureActive && !_backgroundReplayOwned) || _isRecordingDiagnosticRunning ||
            DiagnosticReservationAllowed?.Invoke() == false || !profiles.SequenceEqual(_settings.ApprovedGameProfiles)) return false;

        // Absence from window enumeration is NOT exit. Probe each previously
        // approved instance; inaccessible processes remain suppressed.
        var failedGames = _automaticReplaySession.FailedGames;
        if (_gameSuppressed.Count > 0 || failedGames.Count > 0)
        {
            var old = _gameSuppressed.ToArray();
            var observed = old.Concat(failedGames)
                .GroupBy(process => process.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
            var exited = await Task.Run(() => observed.Where(process => _gameEnumerator.Probe(process) == GameProcessPresence.Exited).ToArray(), token);
            _automaticReplaySession.RemoveExitedGames(exited);
            if (exited.Any(process => old.Any(paused => paused.Matches(process))))
            {
                var retained = old.Where(process => !exited.Any(gone => gone.Matches(process))).ToArray();
                await Task.Run(() => _gameSuppressionStore!.Save(retained), token);
                _gameSuppressed.Clear(); _gameSuppressed.AddRange(retained);
            }
        }
        var ignoredExes = _settings.IgnoredGameExes.Count == 0
            ? Array.Empty<string>() : _settings.IgnoredGameExes.ToArray();
        var decision = AutoGameRecognizer.Evaluate(modes, profiles, foreground, checked((uint)Environment.ProcessId),
            Environment.ProcessPath ?? "", _gameSuppressed, ignoredExes);
        _lastGameDetectionReason = decision.Reason;
        if (decision.Reason == GameDetectionReason.Ineligible &&
            decision.Window is { } ineligibleWindow &&
            decision.Game is { } protectedGame &&
            AutoGameRecognizer.IsProtectedGameWindow(ineligibleWindow))
        {
            // Keep detection separate from automatic recording authorization: never
            // auto-record a process whose elevation cannot be verified (PRIVACY.md),
            // and never fail silently (PRODUCT.md).
            RecordDetectedGame(protectedGame);
            string protectedMessage = ProtectedGameMessage(protectedGame.Name);
            _gameReplayWaitingHint = "Protected game detected";
            PublishGameAutomation(protectedMessage);
            NotifyProtectedGameOnce(ineligibleWindow.Process, protectedMessage);
            return false;
        }
        _gameReplayWaitingHint = decision.Reason switch
        {
            GameDetectionReason.Suppressed => "Replay paused for game",
            GameDetectionReason.Ambiguous => "Choose a game source",
            GameDetectionReason.Ineligible => "Waiting for game window",
            GameDetectionReason.Unavailable => "Game detection unavailable",
            GameDetectionReason.NoProfiles => "Add a game",
            GameDetectionReason.InvalidProfiles => "Review game settings",
            _ => "Waiting for game"
        };
        PublishGameAutomation(decision.StatusText);
        if (decision.Reason != GameDetectionReason.Eligible || decision.Window == null || decision.Game is not { } game) return false;
        RecordDetectedGame(game);
        if (!_automaticReplaySession.CanTryGame(decision.Window.Process))
        {
            _gameReplayWaitingHint = "Start replay to retry";
            PublishGameAutomation("Game replay couldn't start. Start replay to retry.");
            return false;
        }
        var candidate = await Task.Run(() => _gameEnumerator.Revalidate(decision.Window), token);
        token.ThrowIfCancellationRequested();
        if (candidate?.Eligible != true || candidate.Hwnd != decision.Window.Hwnd ||
            candidate.Width < AutoGameRecognizer.MinimumWidth || candidate.Height < AutoGameRecognizer.MinimumHeight ||
            !candidate.Process.Matches(decision.Window.Process) || DetectionModes != modes ||
            (CaptureActive && !_backgroundReplayOwned) || _isPreparingToQuit ||
            DiagnosticReservationAllowed?.Invoke() == false || !profiles.SequenceEqual(_settings.ApprovedGameProfiles)) return false;
        GameCapturePlan plan;
        try
        {
            plan = decision.Profile is { } approved ? GameCapturePlan.Create(_settings, approved, candidate)
                : GameCapturePlan.CreateAutomatic(_settings, game, candidate);
        }
        catch (InvalidOperationException error)
        {
            _gameReplayWaitingHint = "Review game audio";
            PublishGameAutomation("Automatic replay is waiting. " + error.Message);
            return true; // No helper, fallback or new process-audio consent is created.
        }
        // A successful/failed start is not a manual pause. Durable suppression
        // is written only by PauseAutomaticReplayAsync after a real user Stop.
        if (_backgroundReplayOwned)
        {
            await StopCaptureManagedAsync();
            _backgroundReplayOwned = false;
            _automaticReplaySession.ResetBackgroundAttempt();
        }
        token.ThrowIfCancellationRequested();
        _automaticGame = candidate; _automaticGameProfile = decision.Profile; _automaticRecognition = game;
        _sessionGamePreferences = GamePreferences.From(_settings);
        _gamePreferencesDeferred = false;
        PublishGameAutomation("Starting replay · " + game.Name);
        try
        {
            await StartAutomaticCaptureWithPlanAsync(plan, candidate, game, decision.Profile, token);
            return false;
        }
        catch (Exception error)
        {
            string? startErrorDetail = error.Message;
            string? hostStartError = _captureHost.LastStartError;
            string? sessionIssue = _health.Snapshot.LastRecordingIssue is { } issue &&
                issue.SessionId == _healthSession ? issue.Message : null;
            string effectiveFailure = !string.IsNullOrWhiteSpace(startErrorDetail) ? startErrorDetail
                : !string.IsNullOrWhiteSpace(hostStartError) ? hostStartError
                : sessionIssue ?? "";
            bool protectedFailure = IsProtectedWindowCaptureFailure(startErrorDetail) ||
                IsProtectedWindowCaptureFailure(hostStartError) ||
                IsProtectedWindowCaptureFailure(sessionIssue);
            await StopCaptureManagedAsync(); ClearAutomaticGame();
            if (error is not OperationCanceledException)
            {
                _automaticReplaySession.RecordGameFailure(candidate.Process);
                if (protectedFailure)
                {
                    string message = ProtectedWindowCaptureMessage(game.Name);
                    _gameReplayWaitingHint = "Protected game window";
                    RecordCaptureFailure("automatic-start-failed", message);
                    NotifyProtectedGameOnce(candidate.Process, message);
                    PublishGameAutomation(message);
                }
                else
                {
                    _gameReplayWaitingHint = "Start replay to retry";
                    RecordCaptureFailure("automatic-start-failed", "Game replay couldn't start: " + effectiveFailure);
                    PublishGameAutomation("Game replay couldn't start. Start replay to retry.");
                }
            }
            else
            {
                PublishGameAutomation("Game replay couldn't start. Start replay to retry.");
            }
            return true;
        }
    }

    private async Task StartAutomaticCaptureWithPlanAsync(
        GameCapturePlan plan, GameWindowObservation candidate, RecognizedGame game,
        ApprovedGameProfile? profile, CancellationToken token)
    {
        var settings = plan.Settings;
        var sourceOptions = plan.SourceOptions;
        _importCancellation?.Cancel(); _thumbnailCancellation?.Cancel();
        int startEpoch = ++_captureEpoch;
        var host = _captureHost;
        long helperGeneration = host.HelperGeneration;
        int[] startActive = { 1 };
        _healthSession = _health.BeginSession(new RecordingSource("Window", game.Name + " (automatic)", settings.WindowExecutable));
        SetCaptureProfile(null); CaptureStatus = "Starting";
        PublishHealth();
        bool started = false;
        using var interrupt = token.Register(() => _ = Task.Run(() =>
        {
            if (Volatile.Read(ref startActive[0]) == 1 &&
                Volatile.Read(ref _captureEpoch) == startEpoch &&
                ReferenceEquals(_captureHost, host))
                host.DisposeIfGenerationMatches(Volatile.Read(ref helperGeneration));
        }));
        try
        {
            var capabilities = await _captureHost.GetCapabilitiesAsync();
            long observedGeneration = host.HelperGeneration;
            if (Volatile.Read(ref _captureEpoch) == startEpoch && ReferenceEquals(_captureHost, host))
                Volatile.Write(ref helperGeneration, observedGeneration);
            token.ThrowIfCancellationRequested();
            if (!capabilities.ExactWindowBinding) throw new InvalidOperationException("The helper cannot bind an approved game exactly.");
            // Automatic game audio is a session-only upgrade on a further copy;
            // neither plan.Settings nor saved preferences change.
            var automaticAudio = profile != null && _settings.GameAudioSource != null ? null
                : await Task.Run(() => AutomaticGameAudioSettings(settings, candidate, game, capabilities.ExactProcessAudio), token);
            token.ThrowIfCancellationRequested();
            if (automaticAudio == null) started = await _captureHost.StartCaptureAsync(settings, sourceOptions);
            else
            {
                string? audioFailure = null;
                try
                {
                    started = await _captureHost.StartCaptureAsync(automaticAudio, sourceOptions);
                    if (!started) audioFailure = _captureHost.LastStartError;
                }
                catch (Exception error) when (error is not OperationCanceledException &&
                    AudioCapturePolicy.IsAudioStartFailure(error.Message))
                {
                    audioFailure = error.Message;
                }
                token.ThrowIfCancellationRequested();
                if (started)
                {
                    _banners?.Remove(AutomaticGameAudioBannerKey);
                }
                else
                {
                    // Exact-process capture failed closed for that attempt. Only
                    // an audio failure falls back to the user's own audio setup;
                    // anything else surfaces through the normal failure path.
                    if (!AudioCapturePolicy.IsAudioStartFailure(audioFailure))
                        throw new InvalidOperationException(audioFailure ?? _captureHost.LastStartError);
                    if (AudioCapturePolicy.IsSeparated(settings) && settings.GameAudioSource == null)
                    {
                        string noGameAudio = $"Couldn't attach separate game audio for {game.Name}, and your Audio settings have no fallback game audio source. Select System Audio or pick the game in Settings → Audio.";
                        _health.RecordRecordingIssue(_healthSession, "automatic-game-audio-failed",
                            noGameAudio + " " + audioFailure, true);
                        StatusDetails = noGameAudio;
                        _banners?.Post(AutomaticGameAudioBannerKey, BannerKind.Warning, noGameAudio,
                            "Audio settings", () => SettingsPageRequested?.Invoke("Audio"));
                        throw new InvalidOperationException(noGameAudio);
                    }
                    string fallbackNotice = $"Game audio for {game.Name} couldn't be recorded separately, so Flick used your audio settings.";
                    // Attempt 1 may have emitted native Stopping -> Off and closed _healthSession.
                    // Start a fresh session before fallback so its Starting/Buffering/Armed events
                    // are accepted cleanly and stale Attempt 1 events are ignored.
                    _healthSession = _health.BeginSession(new RecordingSource("Window", game.Name + " (automatic)", settings.WindowExecutable));
                    _health.RecordRecordingIssue(_healthSession, "automatic-game-audio-failed",
                        fallbackNotice + " " + audioFailure, false);
                    SetCaptureProfile(null);
                    CaptureStatus = "Starting";
                    StatusDetails = fallbackNotice;
                    PublishHealth();
                    _banners?.Post(AutomaticGameAudioBannerKey, BannerKind.Warning, fallbackNotice,
                        "Audio settings", () => SettingsPageRequested?.Invoke("Audio"));
                    started = await _captureHost.StartCaptureAsync(settings, sourceOptions);
                }
            }
            token.ThrowIfCancellationRequested();
            if (!started) throw new InvalidOperationException(_captureHost.LastStartError);
        }
        finally
        {
            Volatile.Write(ref startActive[0], 0);
        }
    }

    /// <summary>
    /// The transient settings for one automatic session with the recognised
    /// game's process on the Game track and a running voice-chat app on the
    /// Voice track, or null when automatic game audio does not apply (opted
    /// out, a different explicit Game source, no exact-process support).
    /// Runs off the UI thread: one process snapshot per session start.
    /// </summary>
    private AppSettings? AutomaticGameAudioSettings(AppSettings session, GameWindowObservation window, RecognizedGame game,
        bool exactProcessAudio)
    {
        if (!exactProcessAudio || !_settings.SeparateGameAudioAutomatically) return null;
        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(session))!;
        var identity = new AudioProcessIdentity(window.Process.Pid, window.Process.CreationFileTime,
            window.Process.ExecutablePath, game.Name);
        var voice = VoiceAppPicker.Resolve(copy.VoiceAudioSource, AudioCapturePolicy.IsSeparated(copy),
            RunningProcessReader.Snapshot(), checked((int)window.Process.Pid), RunningProcessReader.TryReadIdentity);
        return AudioCapturePolicy.TryApplyAutomaticGameAudio(copy, identity, true, voice) ? copy : null;
    }

    private async Task ReserveManualGameSessionsAsync(GameProcessIdentity? active = null)
    {
        // A user Stop pauses every running game a consent covers (approved
        // profiles and, with zero-setup, any recognised game), so replay does not
        // restart three seconds later.
        var modes = DetectionModes;
        if (!AutoGameRecognizer.ShouldPoll(modes, _settings.ApprovedGameProfiles, false)) return;
        if (_gameStateUnavailable || _gameSuppressionStore == null)
            throw new InvalidOperationException("Turn off automatic game replay in Games before starting manually; its pause state is unavailable.");
        var profiles = _settings.ApprovedGameProfiles.ToArray();
        var snapshot = await Task.Run(() => _gameEnumerator.Scan(CancellationToken.None));
        if (snapshot.Status != GameScanStatus.Complete) throw new IOException("Approved game sessions could not be verified safely.");
        uint selfPid = checked((uint)Environment.ProcessId);
        string selfPath = Environment.ProcessPath ?? "";
        var identities = snapshot.Windows.Where(window => window.IdentityComplete && window.Process.IsComplete &&
            window.Process.Pid != selfPid &&
            !string.Equals(window.Process.ExecutablePath, selfPath, StringComparison.OrdinalIgnoreCase) &&
            AutoGameRecognizer.IsRecognized(modes, profiles, window.Process.ExecutablePath, window.Title)).Select(window => window.Process);
        IEnumerable<GameProcessIdentity> activeProcess = active is { } current ? [current] : [];
        var reserved = _gameSuppressed.Concat(identities).Concat(activeProcess)
            .GroupBy(identity => identity.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).ToArray();
        if (reserved.Length == _gameSuppressed.Count) return;
        await Task.Run(() => _gameSuppressionStore.Save(reserved));
        _gameSuppressed.Clear(); _gameSuppressed.AddRange(reserved);
    }

    private void ClearAutomaticGame()
    {
        _automaticGame = null; _automaticGameProfile = null; _automaticRecognition = null;
        _sessionGamePreferences = null;
        bool deferred = _gamePreferencesDeferred;
        _gamePreferencesDeferred = false;
        PublishGameAutomation();
        // The game ended: edits that waited for it apply now (after the current operation).
        if (deferred) PostToUi(() => _ = ApplyGameDetectionPreferencesAsync());
    }

    private async Task QuiesceGameAutomationAsync()
    {
        _gameOperationCancellation?.Cancel();
        if (_gameOperationTask is { } work) await work;
    }

    private void DisposeGameAutomation()
    {
        _gameAutomationDisposed = true;
        _gameTimer?.Stop();
        _gameOperationCancellation?.Cancel();
    }
}

/// <summary>The automatic session recording now, and whether Games-page edits wait for it to end.</summary>
public sealed record AutomaticGameSessionInfo(string ExecutablePath, Guid? ProfileId, GamePreferences Applied, bool PreferencesDeferred);
