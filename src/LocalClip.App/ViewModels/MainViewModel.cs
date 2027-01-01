using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using LocalClip.Core.Diagnostics;
using LocalClip.Core.Ipc;
using LocalClip.Core.Media;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Sharing;
using LocalClip.Core.Storage;

namespace LocalClip.App.ViewModels;

public class TargetItem
{
    public string Type { get; set; } = "Monitor"; // "Monitor" or "Window"
    public int MonitorIndex { get; set; }
    public string MonitorDevice { get; set; } = "";
    public ulong WindowHwnd { get; set; }
    public uint WindowPid { get; set; }
    public string ExecutablePath { get; set; } = "";
    public ulong ProcessCreationFileTime { get; set; }
    public string DisplayName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Exe { get; set; } = "";

    public override string ToString() => DisplayName;
}

public partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AppSettings _settings;
    private readonly CaptureHostClient _captureHost;
    private readonly ClipStorage _storage;
    private readonly MediaProber _prober;
    private readonly ClipExporter _exporter;
    private readonly ResourceMonitor _resourceMonitor;
    private readonly DispatcherTimer _pollTimer;
    // Audio UI changes are reflected instantly but index writes are debounced.
    private readonly DispatcherTimer _audioEditCommitTimer;
    private ClipMetadata? _pendingAudioClip;
    private string _pendingAudioOriginalPath = "";
    private string _pendingAudioFolderId = "";
    private readonly System.Collections.Generic.List<AudioTrackInfo> _subscribedAudioTracks = new();
    private readonly System.Collections.Generic.List<(AudioTrackInfo Track, double Gain, bool IsMuted)> _committedAudioMix = new();
    private bool _restoringAudioMix;
    private Task<bool> _audioEditWriteTask = Task.FromResult(true);
    private ClipMetadata? _audioEditWriteClip;
    private int _audioEditWriteRevision = -1;
    private readonly System.Collections.Generic.Dictionary<string, (int Revision, string Error)> _audioEditFailuresByClipId = new(StringComparer.Ordinal);
    private readonly System.Collections.Generic.Dictionary<string, int> _audioEditSavedRevisionByClipId = new(StringComparer.Ordinal);

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // Diagnostics initialize only for an explicitly opened app session, never
    // from an unshown UI fixture. Journals accept closed enums/numbers only.
    private DiagnosticJournal? _diagnosticJournal;
    private Task? _diagnosticInitialization;
    private DiagnosticObservation? _lastDiagnosticObservation;
    private bool _isExportingDiagnostics;
    private CancellationTokenSource? _diagnosticExportCancellation;
    private TaskCompletionSource? _diagnosticExportCompletion;
    private bool _diagnosticsDisposed;
    private string _diagnosticStatusMessage = "Local diagnostics start when Flick opens.";
    public bool DiagnosticsInitialized => _diagnosticJournal != null;
    public bool CanExportDiagnostics => !_isExportingDiagnostics && !_diagnosticsDisposed;
    public string DiagnosticStatusText => _diagnosticStatusMessage;

    private bool _isRecordingDiagnosticRunning;
    private bool _recordingDiagnosticCancelling;
    private bool _isPreparingToQuit;
    private bool _refreshingTargets;
    private bool _diagnosticCleanupUnconfirmed;
    private string _diagnosticTestStatus = "Test recording and saving after confirmation.";
    private string _diagnosticTestDetails = "";
    private CancellationTokenSource? _recordingDiagnosticCancellation;
    private Task? _recordingDiagnosticCancellationDispatch;
    private TaskCompletionSource? _recordingDiagnosticCompletion;
    public bool IsRecordingDiagnosticRunning => _isRecordingDiagnosticRunning;
    public bool DiagnosticHelperNeedsRestart => _diagnosticCleanupUnconfirmed;
    public bool CanChangeCaptureSource => !_libraryRescanCleanupUnconfirmed && !_isRecordingDiagnosticRunning && !_isPreparingToQuit && !_diagnosticCleanupUnconfirmed
        && !_filmstripCleanupUnconfirmed && !_thumbnailCleanupUnconfirmed && !_thumbnailStopPending && !_audioPreviewOperation.CleanupFailed && !_gameAutomationBusy;
    public bool CanControlReplay => CanChangeCaptureSource && !_refreshingTargets && _manualStopOperation == null;

    public Func<bool>? DiagnosticReservationAllowed { get; set; }
    public bool CanRunRecordingDiagnostic => !_libraryRescanCleanupUnconfirmed && !_diagnosticsDisposed && !_isPreparingToQuit &&
        !_isRecordingDiagnosticRunning && !_diagnosticCleanupUnconfirmed && !_filmstripCleanupUnconfirmed && !_thumbnailCleanupUnconfirmed && !_thumbnailStopPending &&
        !_isBuildingAudioPreview && !_audioPreviewOperation.CleanupFailed && !_refreshingTargets && !CaptureActive && _stopCaptureTask == null &&
        !IsReplaySavePending && !IsImporting && !IsExporting && !_isExportingDiagnostics &&
        Volatile.Read(ref _discordUploadOperations) == 0 && Volatile.Read(ref _libraryRescanOperations) == 0 &&
        !_pollInProgress && !_gameAutomationBusy && SelectedTarget != null && Targets.Contains(SelectedTarget) &&
        DiagnosticReservationAllowed?.Invoke() != false;
    public bool CanInvokeRecordingDiagnostic => _isRecordingDiagnosticRunning
        ? !_recordingDiagnosticCancelling : CanRunRecordingDiagnostic;
    public string DiagnosticTestActionText => _isRecordingDiagnosticRunning
        ? (_recordingDiagnosticCancelling ? "Finishing test…" : "Cancel test") : "Run recording test";
    public string DiagnosticTestStatusText => _diagnosticTestStatus;
    public string DiagnosticTestDetailsText => _diagnosticTestDetails;

    private void PublishDiagnosticTest()
    {
        OnPropertyChanged(nameof(IsRecordingDiagnosticRunning));
        OnPropertyChanged(nameof(DiagnosticHelperNeedsRestart));
        OnPropertyChanged(nameof(CanRunRecordingDiagnostic));
        OnPropertyChanged(nameof(CanInvokeRecordingDiagnostic));
        OnPropertyChanged(nameof(CanChangeCaptureSource));
        OnPropertyChanged(nameof(CanControlReplay));
        OnPropertyChanged(nameof(DiagnosticTestActionText));
        OnPropertyChanged(nameof(DiagnosticTestStatusText));
        OnPropertyChanged(nameof(DiagnosticTestDetailsText));
        OnPropertyChanged(nameof(IsCaptureActive));
        OnPropertyChanged(nameof(IsBackgroundWorkActive));
        OnPropertyChanged(nameof(CanStartExport));
    }

    public RecordingDiagnosticPlan? CreateRecordingDiagnosticPlan(bool includeConfiguredAudio)
    {
        if (!CanRunRecordingDiagnostic || SelectedTarget is not { } target)
        {
            _diagnosticTestStatus = "Finish replay or background work and select a source before testing.";
            PublishDiagnosticTest();
            return null;
        }
        try
        {
            return RecordingDiagnosticPlan.Create(_settings,
                new RecordingDiagnosticTarget(target.Type, target.DisplayName,
                    target.MonitorIndex, target.MonitorDevice, target.WindowHwnd,
                    target.WindowPid, target.Title, target.Exe, target.ExecutablePath, target.ProcessCreationFileTime),
                enableSystemAudio: includeConfiguredAudio,
                enableMicrophone: includeConfiguredAudio && _settings.EnableMicrophone);
        }
        catch (ArgumentException)
        {
            _diagnosticTestStatus = "Refresh and select the source again, then review the recording profile.";
            PublishDiagnosticTest();
            return null;
        }
    }

    public void CancelRecordingDiagnostic()
    {
        if (!_isRecordingDiagnosticRunning || _recordingDiagnosticCancelling) return;
        _recordingDiagnosticCancelling = true;
        _diagnosticTestStatus = "Cancelling test and releasing its recording helper…";
        if (_recordingDiagnosticCancellation is { } cancellation)
            _recordingDiagnosticCancellationDispatch = DispatchDiagnosticCancellationAsync(cancellation);
        PublishDiagnosticTest();
    }

    private static async Task DispatchDiagnosticCancellationAsync(CancellationTokenSource cancellation)
    {
        try { await cancellation.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { /* The runner still owns and verifies helper cleanup. */ }
    }

    public async Task<bool> CancelRecordingDiagnosticAndWaitAsync()
    {
        CancelRecordingDiagnostic();
        if (_recordingDiagnosticCompletion is { } test)
        {
            try { await test.Task.WaitAsync(TimeSpan.FromSeconds(40)); }
            catch (TimeoutException) { return false; }
        }
        return !_isRecordingDiagnosticRunning && !_diagnosticCleanupUnconfirmed;
    }

    public async Task RunRecordingDiagnosticAsync(RecordingDiagnosticPlan plan, Guid confirmedPlanId)
    {
        // Recheck after the consent dialog's nested dispatcher. A hotkey, quit
        // or another operation may have run while that dialog was visible.
        if (!CanRunRecordingDiagnostic || plan.PlanId != confirmedPlanId || SelectedTarget is not { } selected ||
            plan.Target.Kind != selected.Type || plan.Target.WindowHwnd != selected.WindowHwnd ||
            plan.Target.WindowPid != selected.WindowPid || plan.Target.MonitorId != selected.MonitorDevice ||
            plan.Target.WindowTitle != selected.Title || plan.Target.WindowExecutable != selected.Exe ||
            plan.Target.WindowExecutablePath != selected.ExecutablePath || plan.Target.WindowProcessCreationFileTime != selected.ProcessCreationFileTime)
        {
            _diagnosticTestStatus = "The source or app state changed. Review the test again before recording.";
            PublishDiagnosticTest();
            return;
        }
        _isRecordingDiagnosticRunning = true; // Reserve before the first await.
        ClearFilmstrip();
        _recordingDiagnosticCancelling = false;
        _diagnosticTestStatus = "Starting the confirmed recording test…";
        _diagnosticTestDetails = "Audio is captured only as described in the confirmed test.";
        TryCancel(_thumbnailCancellation);
        using var cancellation = new CancellationTokenSource();
        _recordingDiagnosticCancellation = cancellation;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _recordingDiagnosticCompletion = completion;
        PublishDiagnosticTest();
        try
        {
            if (!await StopSelectedThumbnailAsync()) throw new InvalidOperationException("Thumbnail work is still stopping. Wait before testing recording.");
            if (!await StopFilmstripAsync()) throw new InvalidOperationException("Preview frames are still stopping. Wait before testing recording.");
            var runner = new RecordingDiagnosticRunner(_ => new NativeRecordingDiagnosticLease(),
                async (frozen, replay, token) => await _storage.RegisterNewOriginalAsync(
                    replay.FilePath, frozen.Source.Name, replay.TrackNames, token).ConfigureAwait(false));
            var progress = new Progress<RecordingDiagnosticProgress>(p => {
                if (_recordingDiagnosticCancelling || !_isRecordingDiagnosticRunning ||
                    !ReferenceEquals(_recordingDiagnosticCompletion, completion)) return;
                _diagnosticTestStatus = p.Stage switch {
                    RecordingDiagnosticStage.Starting => "Starting the test helper…",
                    RecordingDiagnosticStage.WaitingForReady => "Waiting for a decodable replay buffer…",
                    RecordingDiagnosticStage.Saving => "Saving the test clip…",
                    RecordingDiagnosticStage.Validating => "Validating and indexing the test clip…",
                    RecordingDiagnosticStage.Stopping => "Releasing the test helper…",
                    _ => "Finishing recording test…"
                };
                OnPropertyChanged(nameof(DiagnosticTestStatusText));
            });
            var result = await Task.Run(() => runner.RunAsync(plan, confirmedPlanId, progress, cancellation.Token));
            _diagnosticCleanupUnconfirmed = !result.HelperExitConfirmed;
            _diagnosticTestStatus = _diagnosticCleanupUnconfirmed
                ? "Helper exit was not confirmed. Quit and reopen Flick before recording."
                : result.Succeeded
                ? $"Test passed · {result.ValidatedClip!.DurationSeconds:F1}s clip kept in Your Clips."
                : result.Outcome == RecordingDiagnosticOutcome.Cancelled ? "Test cancelled. Any recorded original was kept."
                : "Test did not pass. See the details above.";
            string Phase(string label, TimeSpan? elapsed) => elapsed is { } duration ? $"{label}: {duration.TotalSeconds:F2}s" : $"{label}: not completed";
            _diagnosticTestDetails = $"Last recording test: {result.LocalMessage}\n{plan.AudioSummary}\n" +
                $"Actual profile: {result.ActualProfile?.DisplayText ?? "Not negotiated"}\n" +
                string.Join(" · ", Phase("Start", result.Timings.Startup), Phase("Ready", result.Timings.Readiness),
                    Phase("Save", result.Timings.Save), Phase("Validation", result.Timings.Validation), Phase("Cleanup", result.Timings.Cleanup)) +
                $"\nTest helper exited: {(result.HelperExitConfirmed ? "Confirmed" : "Not confirmed")}";
            _diagnosticJournal?.TryRecord(new DiagnosticObservation(DiagnosticEventKind.DiagnosticTestCompleted,
                SourceKind: plan.Target.Kind == "Window" ? DiagnosticSourceKind.Window : DiagnosticSourceKind.Monitor,
                Encoder: DiagnosticPolicy.KnownEncoder(result.ActualProfile?.EncoderId),
                Error: result.Succeeded ? DiagnosticErrorCode.None : DiagnosticErrorCode.Unknown,
                Width: result.ActualProfile?.Width, Height: result.ActualProfile?.Height, Fps: result.ActualProfile?.Fps,
                DurationMilliseconds: result.ValidatedClip is { } validated ? (long)(validated.DurationSeconds * 1000) : null,
                LatencyMilliseconds: result.Timings.Total is { } total ? (long)total.TotalMilliseconds : null));
            if (result.ValidatedClip != null)
            {
                var editing = SelectedClip;
                ReloadClips();
                SelectedClip = editing == null ? result.ValidatedClip
                    : FilteredClips.FirstOrDefault(c => c.Id == editing.Id) ?? editing;
            }
        }
        catch (Exception)
        {
            _diagnosticTestStatus = "The test could not finish. Your existing clips and preferences were kept.";
            _diagnosticTestDetails = "Review the selected source, recording profile and storage access before trying again.";
        }
        finally
        {
            if (_recordingDiagnosticCancellationDispatch is { } dispatched)
                await dispatched;
            _isRecordingDiagnosticRunning = false;
            _recordingDiagnosticCancelling = false;
            _recordingDiagnosticCancellation = null;
            _recordingDiagnosticCancellationDispatch = null;
            _recordingDiagnosticCompletion = null;
            completion.TrySetResult();
            PublishDiagnosticTest();
        }
    }

    private Task InitializeDiagnosticsAsync() => _diagnosticInitialization ??= InitializeDiagnosticsCoreAsync();

    private async Task InitializeDiagnosticsCoreAsync()
    {
        if (_diagnosticsDisposed) return;
        try
        {
            var assembly = typeof(MainViewModel).Assembly;
            string? versionText = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!DiagnosticAppVersion.TryParse(versionText, out var version))
            {
                var binaryVersion = assembly.GetName().Version ?? new Version(0, 0, 0);
                version = new DiagnosticAppVersion(binaryVersion.Major, binaryVersion.Minor,
                    Math.Max(0, binaryVersion.Build), DiagnosticReleaseChannel.Preview);
            }
            string directory = Path.Combine(Path.GetDirectoryName(AppSettings.GetSettingsFilePath())!, "Diagnostics");
            // Even metadata queries can block on unavailable storage. Keep the
            // entire filesystem operation off the WPF dispatcher.
            var journal = await Task.Run(() => DiagnosticJournal.OpenAsync(directory, version));
            if (_diagnosticsDisposed) { await journal.DisposeAsync(); return; }
            _diagnosticJournal = journal;
            OnPropertyChanged(nameof(DiagnosticsInitialized));
            RecordDiagnostic(DiagnosticEventKind.ApplicationStarted);
            // Window shortcuts register before asynchronous app initialization.
            // Project their outcomes now; never persist their chord or message.
            foreach (var hotkey in _health.Snapshot.Hotkeys)
                RecordDiagnosticHotkey(hotkey.Action, hotkey.IsRegistered, hotkey.Message);
            UpdateDiagnosticStatus();
        }
        catch (Exception)
        {
            // Logging must never prevent replay. Never copy exception paths or
            // raw settings into a troubleshooting report or status DTO.
            _diagnosticStatusMessage = "Local diagnostics could not start. Recording remains available.";
            OnPropertyChanged(nameof(DiagnosticStatusText));
        }
    }

    private void UpdateDiagnosticStatus()
    {
        if (_diagnosticJournal == null) return;
        _diagnosticStatusMessage = _diagnosticJournal.Status.StorageState switch {
            DiagnosticStorageState.Ready => "Local diagnostics · up to 256 events, kept for 7 days.",
            DiagnosticStorageState.Malformed => "An unreadable local log was preserved. You can export this session.",
            DiagnosticStorageState.Disposed => "Local diagnostic logging is closed.",
            _ => "Local log storage is unavailable. You can still export this session."
        };
        OnPropertyChanged(nameof(DiagnosticStatusText));
    }

    public async Task RefreshDiagnosticsStatusAsync()
    {
        if (_diagnosticJournal == null || _diagnosticsDisposed) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await _diagnosticJournal.FlushAsync(timeout.Token); }
        catch (OperationCanceledException) { }
        UpdateDiagnosticStatus();
    }

    private void RecordDiagnostic(DiagnosticEventKind kind, DiagnosticErrorCode error = DiagnosticErrorCode.None)
    {
        var journal = _diagnosticJournal;
        if (journal == null || _diagnosticsDisposed) return;
        var observation = DiagnosticObservation.FromHealth(kind, _health.Snapshot, error);
        // A repeated failed poll must not turn into one persistent write per tick.
        if (observation == _lastDiagnosticObservation) return;
        if (journal.TryRecord(observation)) _lastDiagnosticObservation = observation;
    }

    // Correlate an action with recording state without logging any raw keystroke,
    // window title, executable path or identifying process details.
    private void RecordReplayControl(DiagnosticControlOrigin origin, DiagnosticControlAction action)
    {
        if (origin == DiagnosticControlOrigin.Unknown || _diagnosticsDisposed) return;
        _diagnosticJournal?.TryRecord(DiagnosticObservation.FromHealth(
            DiagnosticEventKind.ReplayControl, _health.Snapshot) with
        {
            ControlOrigin = origin,
            ControlAction = action
        });
    }

    private static DiagnosticErrorCode DiagnosticFailure(string code, string message = "")
    {
        if (message.Contains("runtime", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("executable not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("DLL", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("ffprobe", StringComparison.OrdinalIgnoreCase)) return DiagnosticErrorCode.DependencyMissing;
        if (message.Contains("encoder", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("GPU driver", StringComparison.OrdinalIgnoreCase)) return DiagnosticErrorCode.EncoderUnavailable;
        return code switch {
            "missing-source" => DiagnosticErrorCode.MissingSource,
            "startup-refused" => DiagnosticErrorCode.StartupRefused,
            "startup-failed" => DiagnosticErrorCode.StartupFailed,
            "host-unresponsive" => DiagnosticErrorCode.HostUnresponsive,
            "host-exited" => DiagnosticErrorCode.HostExited,
            "unexpected-stop" or "capture-fault" or "target-or-engine-fault" => DiagnosticErrorCode.EngineFault,
            "forced-stop" or "stop-failed" => DiagnosticErrorCode.ForcedStop,
            "not-ready" => DiagnosticErrorCode.NotReady,
            _ => DiagnosticErrorCode.Unknown
        };
    }

    public async Task ExportDiagnosticsAsync(string destination)
    {
        if (!CanExportDiagnostics) return;
        _isExportingDiagnostics = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _diagnosticExportCompletion = completion;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _diagnosticExportCancellation = timeout;
        OnPropertyChanged(nameof(CanExportDiagnostics));
        OnPropertyChanged(nameof(IsBackgroundWorkActive));
        try
        {
            if (!Path.GetExtension(destination).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                _diagnosticStatusMessage = "Choose a ZIP filename for the troubleshooting report.";
                return;
            }
            await InitializeDiagnosticsAsync().WaitAsync(timeout.Token);
            if (_diagnosticJournal == null)
            {
                _diagnosticStatusMessage = "Diagnostics are unavailable. Recording remains available.";
                return;
            }
            var journal = _diagnosticJournal;
            var result = await Task.Run(() => journal.ExportZipAsync(destination,
                overwriteConfirmed: true, cancellationToken: timeout.Token), timeout.Token);
            _diagnosticStatusMessage = result.Success
                ? "Diagnostics exported locally. No videos or personal file details included."
                : "Could not export diagnostics. Choose an accessible folder and try again.";
        }
        catch (OperationCanceledException) { _diagnosticStatusMessage = "Diagnostic export cancelled. The existing report was kept."; }
        catch (Exception) { _diagnosticStatusMessage = "Could not export diagnostics. Choose an accessible folder and try again."; }
        finally
        {
            _isExportingDiagnostics = false;
            _diagnosticExportCancellation = null;
            _diagnosticExportCompletion = null;
            completion.TrySetResult();
            OnPropertyChanged(nameof(DiagnosticStatusText));
            OnPropertyChanged(nameof(CanExportDiagnostics));
            OnPropertyChanged(nameof(IsBackgroundWorkActive));
        }
    }

    // Engine health and save completion are independent: a stopped engine may
    // still have a real save being validated. Source identity is fixed at request.
    private readonly RecordingHealthLedger _health = new();
    private Guid _healthSession;
    private int _captureEpoch;
    private bool _localStopRequested;
    private bool _nativeStartTeardownActive;
    private bool IsLocalStopActive => _localStopRequested || _manualStopOperation != null || _stopCaptureTask != null;
    private bool _pollInProgress;
    // RequestedUtc anchors mark-moment offsets; TrimToLastSeconds > 0 is a save-length shortcut.
    private readonly System.Collections.Generic.Dictionary<string, (Guid Session, string Target, bool Validating, DateTime RequestedUtc, int TrimToLastSeconds)> _saveContexts = new(StringComparer.Ordinal);

    public RecordingHealthSnapshot RecordingHealth => _health.Snapshot;
    public string HealthStatusText => _health.Snapshot.StatusText;
    public string HealthDetailsText
    {
        get
        {
            var h = _health.Snapshot;
            string source = h.Source?.Name ?? SelectedTarget?.DisplayName ?? "No source selected";
            string profile = h.Profile?.DisplayText ?? "Not recording";
            string previous = h.LastProfile is null || h.Profile != null ? "" : $"\nLast recording: {h.LastProfile.DisplayText}";
            string buffer = h.EngineState is RecordingEngineState.Ready or RecordingEngineState.Buffering
                ? $"{(h.BufferedDurationEstimated ? "~" : "")}{h.BufferedSeconds:F1}s / {h.MaximumBufferSeconds:F0}s{(h.BufferTrackingLimited ? " · limited tracking" : "")}" : "No active replay buffer";
            return $"Engine: {h.EngineState} · Save: {h.SaveState}\nSource: {source}\nEncoder / profile: {profile}{previous}\nBuffer: {buffer}\nHost: {(_healthSession == Guid.Empty ? (_captureHost.IsRunning ? "Helper available · Replay Off" : "Stopped") : h.HostHealth.ToString())}";
        }
    }
    public string HealthLastFailureText
    {
        get
        {
            var h = _health.Snapshot;
            return $"Last recording error: {h.LastRecordingIssue?.Message ?? "None reported"}\nLast save error: {h.LastSaveIssue?.Message ?? "None reported"}";
        }
    }
    public string HealthLastSavedText => _health.Snapshot.LastValidatedClip is { } clip
        ? $"Last validated clip: {clip.DurationSeconds:F1} sec · {clip.SavedAt.ToLocalTime():g}"
        : "No clip validated in this session";
    public string HealthHotkeysText => _health.Snapshot.Hotkeys.Count == 0
        ? "Shortcuts register when the window opens."
        : string.Join("\n", _health.Snapshot.Hotkeys.Select(h =>
            $"{h.Action}: {(h.IsRegistered ? h.RegisteredChord : "Unavailable")} · {h.Message}"));

    public void ReportHotkeyHealth(string action, string requested, string? registered, string message = "")
    {
        _health.SetHotkeyHealth(new RecordingHotkeyHealth(action, requested, registered, registered != null, Message: message));
        RecordDiagnosticHotkey(action, registered != null, message);
        PublishHealth();
    }

    private void RecordDiagnosticHotkey(string action, bool registered, string message)
    {
        if (_diagnosticsDisposed) return;
        _diagnosticJournal?.TryRecord(new DiagnosticObservation(DiagnosticEventKind.HotkeyChanged,
            HotkeyAction: action == "Save replay" ? DiagnosticHotkeyAction.SaveReplay : DiagnosticHotkeyAction.ToggleReplay,
            HotkeyRegistered: registered, Error: !registered || !string.IsNullOrWhiteSpace(message)
                ? DiagnosticErrorCode.HotkeyConflict : DiagnosticErrorCode.None));
    }

    private DispatcherTimer? _saveStatusResetTimer;
    private Guid _saveStatusResetSessionId;

    private void ScheduleSaveStatusReset(Guid sessionId)
    {
        if (_pollTimer?.Dispatcher is not { } dispatcher || dispatcher.HasShutdownStarted) return;
        _saveStatusResetSessionId = sessionId;
        if (_saveStatusResetTimer == null)
        {
            _saveStatusResetTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromSeconds(4)
            };
            _saveStatusResetTimer.Tick += OnSaveStatusResetTick;
        }
        _saveStatusResetTimer.Stop();
        _saveStatusResetTimer.Start();
    }

    private void OnSaveStatusResetTick(object? sender, EventArgs e)
    {
        _saveStatusResetTimer?.Stop();
        if (_diagnosticsDisposed || _isPreparingToQuit) return;
        if (_health.ClearSaveOutcome(_saveStatusResetSessionId)) PublishHealth();
        if (StatusDetails == "Clip saved") StatusDetails = "";
    }

    private void PublishHealth()
    {
        PublishCapturePresentation();
        OnPropertyChanged(nameof(RecordingHealth));
        OnPropertyChanged(nameof(HealthStatusText));
        OnPropertyChanged(nameof(HealthDetailsText));
        OnPropertyChanged(nameof(HealthLastFailureText));
        OnPropertyChanged(nameof(HealthLastSavedText));
        OnPropertyChanged(nameof(HealthHotkeysText));
        OnPropertyChanged(nameof(CanRunRecordingDiagnostic));
        OnPropertyChanged(nameof(CanInvokeRecordingDiagnostic));
    }

    private void RecordCaptureFailure(string code, string message, bool faulted = true)
    {
        _health.RecordRecordingIssue(_healthSession, code, message, faulted);
        RecordDiagnostic(DiagnosticEventKind.RecordingFailed, DiagnosticFailure(code, message));
        StatusDetails = message;
        PublishHealth();
    }

    private void RecordSaveFailure(string saveId, string reason, DiagnosticErrorCode error = DiagnosticErrorCode.Unknown)
    {
        if (_saveContexts.Remove(saveId, out var context))
            _health.RecordSaveFailure(context.Session, saveId, "save-failed", reason);
        else _health.RecordSaveIssue("save-failed", reason);
        RecordDiagnostic(DiagnosticEventKind.SaveFailed, error);
        StatusDetails = reason;
        PublishHealth();
    }

    // Capture state
    private string _captureStatus = "Off";
    private string _bufferedDurationText = "0.0s / 30.0s";
    private bool _isArmed = false;
    private string _statusDetails = "";
    private string _resourceStatsText = "RAM -- · CPU --";
    private CaptureEncodingProfile? _captureProfile;

    // Targets
    private ObservableCollection<TargetItem> _targets = new();
    private TargetItem? _selectedTarget;

    // Clips
    private System.Collections.Generic.List<ClipMetadata> _allClips = new();
    private LibraryObservableCollection<ClipMetadata> _filteredClips = new();
    private ClipMetadata? _selectedClip;
    private string _searchQuery = "";
    private string _clipSourceFilter = "All Clips";
    private string _librarySummaryText = "0 clips";
    private string _importStatusText = "";
    private bool _isImporting;
    private CancellationTokenSource? _importCancellation;
    private TaskCompletionSource? _importCompletion;
    private CancellationTokenSource? _libraryRescanCancellation;
    private TaskCompletionSource? _libraryRescanCompletion;
    private bool _libraryRescanCleanupUnconfirmed;
    private CancellationTokenSource? _thumbnailCancellation;
    private readonly SemaphoreSlim _thumbnailGate = new(1, 1);
    private readonly HashSet<Task> _thumbnailOperations = [];
    private bool _thumbnailCleanupUnconfirmed;
    private bool _thumbnailStopPending;
    private bool CanGenerateSelectedThumbnail => !IsCaptureActive && !IsExporting && !IsImporting &&
        !_isLoadingFilmstrip && !_isBuildingAudioPreview && !_isExportingDiagnostics && !_isPreparingToQuit &&
        !_thumbnailCleanupUnconfirmed && !_thumbnailStopPending && !_filmstripCleanupUnconfirmed && !_audioPreviewOperation.CleanupFailed &&
        Volatile.Read(ref _libraryRescanOperations) == 0 && Volatile.Read(ref _discordUploadOperations) == 0;
    private readonly ObservableCollection<ConnectedClipFolder> _connectedFolders = new();

    // Export & Sharing
    private int _targetSizeMb = 20;
    private bool _isExporting = false;
    private double _exportProgress = 0.0;
    private string _exportStatusMessage = "";
    private bool _isExportReady = false;
    private string _readyExportFilePath = "";
    private CancellationTokenSource? _exportCancellation;
    private int _exportGeneration;

    public event PropertyChangedEventHandler? PropertyChanged;
    // Fired ONLY after the saved original is validated and indexed.
    public event Action<ClipMetadata>? ClipSavedConfirmed;
    public event Action<string>? ReplaySaveFailed;

    public AppSettings Settings => _settings;
    private int _saveRequestOperations;
    private int _replayIndexOperations;
    private int _discordUploadOperations;
    private int _libraryRescanOperations;
    private Task? _stopCaptureTask;
    public bool IsReplaySavePending => _saveRequestOperations > 0 || Volatile.Read(ref _replayIndexOperations) > 0
        || _captureHost.HasPendingReplaySaves;
    // These operations outlive their initiating page. The updater also checks
    // the separate capture/save/import/export flags before closing the app.
    public bool IsBackgroundWorkActive => _libraryRescanCleanupUnconfirmed || Volatile.Read(ref _discordUploadOperations) > 0
        || Volatile.Read(ref _libraryRescanOperations) > 0 || _isExportingDiagnostics || _isRecordingDiagnosticRunning
        || _isBuildingAudioPreview || _audioPreviewOperation.CleanupFailed || _isLoadingFilmstrip || _filmstripCleanupUnconfirmed
        || _gameAutomationBusy || _thumbnailOperations.Count > 0 || _thumbnailCleanupUnconfirmed || Volatile.Read(ref _activeRewindKeepCount) > 0;
    private bool HasBlockingBackgroundWorkForPreview => _libraryRescanCleanupUnconfirmed || Volatile.Read(ref _discordUploadOperations) > 0
        || Volatile.Read(ref _libraryRescanOperations) > 0 || _isExportingDiagnostics || _isRecordingDiagnosticRunning
        || _isBuildingAudioPreview || _audioPreviewOperation.CleanupFailed || _isLoadingFilmstrip || _filmstripCleanupUnconfirmed
        || _gameAutomationBusy || _thumbnailCleanupUnconfirmed || _thumbnailStopPending || Volatile.Read(ref _activeRewindKeepCount) > 0;
    public bool IsCaptureActive => CaptureActive || _gameAutomationBusy || _isRecordingDiagnosticRunning || _diagnosticCleanupUnconfirmed;
    public bool CanEditClip => SelectedClip?.IsAvailableForUi == true && !IsExporting && !_isBuildingAudioPreview;
    public bool CanStartExport => !_libraryRescanCleanupUnconfirmed && CanEditClip && !IsImporting && !_gameAutomationBusy && !_isRecordingDiagnosticRunning && !_isPreparingToQuit
        && !_diagnosticCleanupUnconfirmed && !_filmstripCleanupUnconfirmed && !_thumbnailCleanupUnconfirmed && !_thumbnailStopPending && !_audioPreviewOperation.CleanupFailed;

    // WPF shell supplies consent before an active source change discards replay.
    public Func<bool>? ConfirmTargetReset { get; set; }
    public CaptureHostClient CaptureHost => _captureHost;
    public ObservableCollection<ConnectedClipFolder> ConnectedFolders => _connectedFolders;

    public string ClipSourceFilter
    {
        get => _clipSourceFilter;
        set
        {
            if (value != "All Clips" && value != "Flick" && value != "Imported") return;
            if (_clipSourceFilter == value) return;
            _clipSourceFilter = value;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    public string LibrarySummaryText
    {
        get => _librarySummaryText;
        private set { _librarySummaryText = value; OnPropertyChanged(); }
    }

    public string ImportStatusText
    {
        get => _importStatusText;
        private set { _importStatusText = value; OnPropertyChanged(); }
    }

    public bool IsImporting
    {
        get => _isImporting;
        private set { _isImporting = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanStartExport)); }
    }

    private bool CaptureActive => CaptureStatus is "Starting" or "Buffering" or "Armed" or "Paused" or "Stopping";

    public void RefreshConnectedFolders()
    {
        _connectedFolders.Clear();
        foreach (var folder in _storage.GetConnectedFolders())
            _connectedFolders.Add(folder);
        UpdateLibrarySummary();
    }

    private void UpdateLibrarySummary()
    {
        int all = _storage.GetAllClips().Count;
        int folders = _connectedFolders.Count;
        LibrarySummaryText = $"{all} {(all == 1 ? "clip" : "clips")} · " +
                             $"{folders} {(folders == 1 ? "folder" : "folders")}";
    }

    public string CaptureStatus
    {
        get => _captureStatus;
        set
        {
            bool engineChanged = _captureStatus != value;
            _captureStatus = value;
            if (value != "Stopping") _nativeStartTeardownActive = false;
            IsArmed = value == "Armed";
            if (value is "Off" or "Faulted")
            {
                SetCaptureProfile(null);
                BufferedDurationText = "No active replay buffer";
            }
            _health.ObserveEngine(_healthSession, value switch {
                "Starting" => RecordingEngineState.Starting,
                "Buffering" => RecordingEngineState.Buffering,
                "Armed" => RecordingEngineState.Ready,
                "Paused" => RecordingEngineState.Buffering,
                "Stopping" => RecordingEngineState.Stopping,
                "Faulted" => RecordingEngineState.Faulted,
                _ => RecordingEngineState.Off
            });
            if (engineChanged) RecordDiagnostic(DiagnosticEventKind.EngineChanged);
            OnPropertyChanged();
            PublishHealth();
            SyncIdleMonitorCaptureTarget();
            if (engineChanged && _banners != null) UpdateCaptureFaultBanner();
        }
    }

    public string CaptureEncodingText => _captureProfile?.DisplayText ?? "";
    public string SoftwareFallbackWarning => _captureProfile?.SoftwareWarning ?? "";

    private void SetCaptureProfile(CaptureEncodingProfile? profile)
    {
        if (_captureProfile == profile) return;
        _captureProfile = profile;
        if (profile != null)
        {
            _shareService?.ObserveCaptureProfile(profile);
            _health.ObserveProfile(_healthSession, profile);
            RecordDiagnostic(DiagnosticEventKind.CaptureConfigured);
        }
        PublishHealth();
        OnPropertyChanged(nameof(CaptureEncodingText));
        OnPropertyChanged(nameof(SoftwareFallbackWarning));
    }

    private void OnCaptureConfigured(CaptureEncodingProfile profile)
    {
        var observedSession = _health.Snapshot.SessionId;
        int observedEpoch = _captureEpoch;
        int? observedHost = _captureHost.HostProcessId;
        // Spec 7 App #6: never block the IPC reader on the UI thread.
        PostToUi(() =>
        {
            if (observedSession != _healthSession || observedEpoch != _captureEpoch ||
                observedHost != _captureHost.HostProcessId) return;
            if (CaptureStatus is "Starting" or "Buffering" or "Armed" or "Paused") SetCaptureProfile(profile);
        });
    }

    public string BufferedDurationText
    {
        get => _bufferedDurationText;
        set { _bufferedDurationText = value; OnPropertyChanged(); }
    }

    public bool IsArmed
    {
        get => _isArmed;
        set { _isArmed = value; OnPropertyChanged(); }
    }

    public string StatusDetails
    {
        get => _statusDetails;
        set { _statusDetails = value; OnPropertyChanged(); }
    }

    public string ResourceStatsText
    {
        get => _resourceStatsText;
        set { if (_resourceStatsText == value) return; _resourceStatsText = value; OnPropertyChanged(); }
    }

    public ObservableCollection<TargetItem> Targets
    {
        get => _targets;
        set { _targets = value; OnPropertyChanged(); }
    }

    public TargetItem? SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            if (_selectedTarget != value)
            {
                if (!CanChangeCaptureSource) { OnPropertyChanged(); return; }
                bool active = CaptureStatus is "Starting" or "Buffering" or "Armed" or "Paused" or "Stopping";
                if (_selectedTarget != null && active)
                {
                    bool allowed = CaptureStatus is not ("Starting" or "Stopping")
                        && ConfirmTargetReset?.Invoke() == true;
                    if (!allowed)
                    {
                        // The ComboBox's requested item is rejected; restore the
                        // old selection without touching source settings or buffer.
                        OnPropertyChanged();
                        return;
                    }
                }
                var previousTarget = _selectedTarget;
                _selectedTarget = value;
                OnPropertyChanged();
                OnTargetChanged(previousTarget);
                PublishDiagnosticTest();
            }
        }
    }

    public ObservableCollection<ClipMetadata> FilteredClips => _filteredClips;

    public ClipMetadata? SelectedClip
    {
        get => _selectedClip;
        set
        {
            if (_selectedClip != value)
            {
                if (value == null && _applyingLibraryFilter) return;
                if (_selectedClip != null && value != null && HasUnsavedOrganization && ConfirmDiscardEditorChanges?.Invoke() != true)
                { OnPropertyChanged(); return; }
                FlushPendingAudioEdits();
                UnsubscribeAudioEvents();
                _selectedClip = value;
                OrganizationSelectionChanged();
                SubscribeAudioEvents();
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanEditClip));
                OnPropertyChanged(nameof(CanStartExport));
                OnSelectedClipChanged();
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            _searchQuery = value;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    public int TargetSizeMb
    {
        get => _targetSizeMb;
        set
        {
            if (!ShareExportTargets.IsValid(value) || _targetSizeMb == value) return;
            // Instant apply: validated, applied and saved (debounced) by the settings service.
            _settingsService.Update(settings => settings.DiscordTargetSizeMb = value);
            _targetSizeMb = value;
            OnPropertyChanged();
            OnSelectedClipChanged();
        }
    }

    public void RefreshExportPreferences()
    {
        int value = ShareExportTargets.IsValid(_settings.DiscordTargetSizeMb)
            ? _settings.DiscordTargetSizeMb : ShareExportTargets.DefaultMb;
        if (_targetSizeMb != value)
        {
            _targetSizeMb = value;
            OnPropertyChanged(nameof(TargetSizeMb));
        }
        OnSelectedClipChanged();
    }

    public bool TryGetReadyShareFile(out string path)
    {
        path = "";
        bool ready = !IsExporting && IsExportReady &&
               ReadyShareFile.TryGet(SelectedClip, TargetSizeMb, out path, _settings.ExportsFolder) &&
               string.Equals(path, ReadyExportFilePath, StringComparison.OrdinalIgnoreCase);
        if (!ready && !IsExporting && IsExportReady)
        {
            IsExportReady = false;
            ReadyExportFilePath = "";
            ExportStatusMessage = "The share file changed or is missing. Export this clip again.";
        }
        return ready;
    }

    public void CancelExport() => TryCancel(_exportCancellation);

    public bool IsExporting
    {
        get => _isExporting;
        set { _isExporting = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanEditClip)); OnPropertyChanged(nameof(CanStartExport)); }
    }

    private string? _exportingClipId;
    public string? ExportingClipId
    {
        get => _exportingClipId;
        private set { if (_exportingClipId == value) return; _exportingClipId = value; OnPropertyChanged(); }
    }

    public double ExportProgress
    {
        get => _exportProgress;
        set { _exportProgress = value; OnPropertyChanged(); }
    }

    public string ExportStatusMessage
    {
        get => _exportStatusMessage;
        set { _exportStatusMessage = value; OnPropertyChanged(); }
    }

    public bool IsExportReady
    {
        get => _isExportReady;
        set { _isExportReady = value; OnPropertyChanged(); }
    }

    public string ReadyExportFilePath
    {
        get => _readyExportFilePath;
        set { _readyExportFilePath = value; OnPropertyChanged(); }
    }

    public MainViewModel() : this(AppSettings.Load()) { }

    internal MainViewModel(AppSettings settings, string? metadataDirectory = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _captureHost = new CaptureHostClient
        {
            DiagnosticLogger = line => LocalClip.App.Services.FlickLog.Write("CaptureHost", line)
        };
        _prober = new MediaProber();
        _storage = new ClipStorage(_settings, _prober, metadataDirectory);
        _exporter = new ClipExporter(prober: _prober);
        _resourceMonitor = new ResourceMonitor();
        InitializeResourceSampling();

        _targetSizeMb = _settings.DiscordTargetSizeMb;
        InitializeServices(metadataDirectory);

        // Wire IPC events
        _captureHost.StateChanged += OnHostStateChanged;
        _captureHost.ReplaySavedDetailed += OnHostReplaySaved;
        _captureHost.FaultOccurred += OnHostFaultOccurred;
        _captureHost.CaptureConfigured += OnCaptureConfigured;
        _captureHost.EventReceived += OnHostEventReceived;
        _captureHost.PendingReplaySavesChanged += OnPendingReplaySavesChanged;
        _captureHost.ReplaySaveAborted += OnReplaySaveAborted;

        // Status polling timer
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pollTimer.Tick += OnResourcePollTick;
        _pollTimer.Tick += OnPollTick;
        _pollTimer.Tick += OnIdleShareTick;
        _pollTimer.Start();
        _audioEditCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _audioEditCommitTimer.Tick += OnAudioEditCommitTick;

        // Load library and user-authorized linked sources (no scanning on startup).
        RefreshConnectedFolders();
        ReloadClips();
        if (!string.IsNullOrWhiteSpace(_storage.LastLoadWarning))
            StatusDetails = _storage.LastLoadWarning;
    }

    public async Task InitializeAsync()
    {
        // Optional log storage must not delay source discovery or replay.
        _ = InitializeDiagnosticsAsync();
        // Banners for recovered settings, the zero-setup offer and low disk (no timers).
        _ = RunStartupChecksAsync();
        // Rewind leftovers go before replay can start, so no snapshot is mid-move (spec 5.3).
        await SweepRewindLeftoversAsync();
        await RefreshTargetsAsync();
        await ApplyGameDetectionPreferencesAsync();
    }

    public async Task RefreshTargetsAsync()
    {
        if (!CanChangeCaptureSource || _refreshingTargets) return;
        _refreshingTargets = true;
        PublishDiagnosticTest();
        try
        {
            var targets = await _captureHost.GetTargetsAsync();
            // A refresh replaces TargetItem instances. Never leave the old
            // selected object displayed while it is absent from Targets.
            SelectedTarget = null;
            Targets.Clear();

            foreach (var m in targets.Monitors)
            {
                Targets.Add(new TargetItem
                {
                    Type = "Monitor",
                    MonitorIndex = m.Index,
                    MonitorDevice = m.Device,
                    DisplayName = m.DisplayName
                });
            }

            foreach (var w in targets.Windows)
            {
                Targets.Add(new TargetItem
                {
                    Type = "Window",
                    WindowHwnd = w.Hwnd,
                    WindowPid = w.Pid,
                    ExecutablePath = w.ExecutablePath,
                    ProcessCreationFileTime = w.ProcessCreationFileTime,
                    DisplayName = w.DisplayName,
                    Title = w.Title,
                    Exe = w.Exe
                });
            }

            if (Targets.Count > 0 && SelectedTarget == null)
            {
                // Never silently replace a previously authorized game window
                // with desktop/monitor capture. Window handles may be recycled,
                // so require matching title AND executable on a new session.
                var previouslyAuthorized = Targets.Where(target =>
                    CaptureTargetSelectionRules.MatchesSavedPreference(
                        _settings, target.Type, target.MonitorIndex,
                        target.Title, target.Exe, target.MonitorDevice)).ToArray();
                if (previouslyAuthorized.Length == 1)
                    SelectedTarget = previouslyAuthorized[0];
                else
                    StatusDetails = "Saved capture source isn't available. Choose a source before starting replay.";
            }
        }
        catch (Exception ex)
        {
            StatusDetails = "Target refresh error: " + ex.Message;
        }
        finally
        {
            // Target discovery must not leave an idle native helper running.
            try
            {
                if (CaptureStatus == "Off") await _captureHost.ShutdownAsync();
            }
            finally { _refreshingTargets = false; PublishDiagnosticTest(); }
        }
    }

    private void OnTargetChanged(TargetItem? previousTarget)
    {
        if (SelectedTarget == null) return;
        var target = SelectedTarget;
        void Apply(AppSettings settings)
        {
            if (target.Type == "Monitor")
            {
                settings.TargetType = "Monitor";
                settings.MonitorIndex = target.MonitorIndex;
                settings.MonitorDevice = target.MonitorDevice;
                settings.WindowHwnd = 0;
                settings.WindowTitle = "";
            }
            else
            {
                settings.TargetType = "Window";
                settings.WindowHwnd = target.WindowHwnd;
                settings.WindowTitle = target.Title;
                settings.WindowExecutable = target.Exe;
            }
        }
        // Persistence must commit before resetting the live buffer, so this change
        // is written synchronously; nothing is applied when the write fails.
        try { _settingsService.UpdateAndCommit(Apply); }
        catch (Exception error)
        {
            // Keep source labels, saved intent and the still-running helper aligned.
            _selectedTarget = previousTarget;
            OnPropertyChanged(nameof(SelectedTarget));
            StatusDetails = "Source change was not saved. The previous source remains selected: " + error.Message;
            return;
        }

        // If currently capturing, explain that target change resets buffer
        if (CaptureStatus != "Off")
        {
            StatusDetails = "Target changed: Capture stopped to reset replay buffer.";
            _ = StopCaptureAsync();
        }
    }

    private int _manualReplayIntent;

    public async Task ToggleCaptureAsync(DiagnosticControlOrigin origin = DiagnosticControlOrigin.Unknown)
    {
        if (CaptureStatus == "Stopping") return;
        bool stopping = _automaticGame != null ||
            CaptureStatus is not ("Off" or "Faulted");
        if (stopping && origin == DiagnosticControlOrigin.GlobalHotkey && IsReplaySavePending)
        {
            // A save key event must never incidentally stop the buffer while
            // the last MKV is still being completed or indexed. Explicit UI/tray
            // Stop remains available; it settles the pending save normally.
            RecordReplayControl(origin, DiagnosticControlAction.StopDeferred);
            StatusDetails = "The previous clip is still saving. Replay remains active; use Stop Replay after it finishes.";
            return;
        }
        RecordReplayControl(origin, stopping ? DiagnosticControlAction.Stop : DiagnosticControlAction.Start);
        if (stopping) await StopCaptureAsync(userPause: true);
        else
        {
            int intent = ++_manualReplayIntent;
            bool resumed = await ResumeAutomaticReplayAsync();
            if (intent != _manualReplayIntent || _isPreparingToQuit) return;
            await StartCaptureAsync();
            if (!resumed && IsCaptureActive)
                StatusDetails = "Replay started. Check Games settings before using automatic replay.";
        }
    }

    public async Task StartCaptureAsync()
    {
        if (_manualStopOperation != null)
        {
            StatusDetails = "Previous replay is still stopping. Wait a moment and try again.";
            return;
        }
        await QuiesceGameAutomationAsync();
        if (_manualStopOperation != null || _automaticGame != null)
        {
            if (_manualStopOperation != null)
                StatusDetails = "Previous replay is still stopping. Wait a moment and try again.";
            return;
        }
        if (_isPreparingToQuit) return;
        if (_refreshingTargets)
        {
            StatusDetails = "Refreshing capture sources. Try starting replay again in a moment.";
            return;
        }
        if (_isRecordingDiagnosticRunning)
        {
            StatusDetails = "Finish or cancel the recording test before starting replay.";
            return;
        }
        if (_diagnosticCleanupUnconfirmed || _filmstripCleanupUnconfirmed || _thumbnailCleanupUnconfirmed || _audioPreviewOperation.CleanupFailed)
        {
            StatusDetails = "A background media worker did not finish cleaning up. Restart Flick before starting replay.";
            return;
        }

        if (CaptureActive || _stopCaptureTask != null)
        {
            if (_stopCaptureTask != null)
                StatusDetails = "Previous replay is still stopping. Wait a moment and try again.";
            return;
        }
        if (SelectedTarget is null || !Targets.Contains(SelectedTarget))
        {
            // Reject an absent or stale selection before invoking the native
            // recorder, including when triggered by the global hotkey.
            CaptureStatus = "Off";
            RecordCaptureFailure("missing-source", "Select an available window or monitor before starting replay.", false);
            return;
        }
        _manualReplayReserved = true;
        PublishGameAutomation("Manual replay owns recording. Automatic game replay waits until it stops.");
        // Never let folder indexing compete with the live gameplay encoder.
        try { _importCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        TryCancel(_thumbnailCancellation);
        ClearFilmstrip();
        _captureEpoch++;
        _healthSession = _health.BeginSession(new RecordingSource(SelectedTarget.Type,
            SelectedTarget.DisplayName, SelectedTarget.Exe));
        SetCaptureProfile(null);
        CaptureStatus = "Starting";
        StatusDetails = "Initializing capture encoder and audio...";
        int startingEpoch = _captureEpoch;
        Guid startingSession = _healthSession;
        try
        {
            if (!await StopLibraryRescanAsync()) throw new InvalidOperationException("Library rescan work is still stopping. Wait before starting replay.");
            if (!await StopSelectedThumbnailAsync()) throw new InvalidOperationException("Thumbnail work is still stopping. Wait before starting replay.");
            if (!await CancelAudioPreviewAndWaitAsync()) throw new InvalidOperationException("Audio preview cleanup is not finished; wait before starting replay.");
            if (!await StopFilmstripAsync()) throw new InvalidOperationException("Preview frames are still stopping. Wait before starting replay.");
            if (startingEpoch != _captureEpoch || startingSession != _healthSession || _isPreparingToQuit || _manualStopOperation != null) return;
            CaptureStartOptions? sourceOptions = null;
            if (SelectedTarget.Type == "Window")
            {
                if (string.IsNullOrWhiteSpace(SelectedTarget.ExecutablePath) || SelectedTarget.ProcessCreationFileTime == 0 || SelectedTarget.WindowPid == 0)
                    throw new InvalidOperationException("Refresh capture sources and reselect this window before recording.");
                var capabilities = await _captureHost.GetCapabilitiesAsync();
                if (startingEpoch != _captureEpoch || startingSession != _healthSession || _isPreparingToQuit || _manualStopOperation != null) return;
                if (!capabilities.ExactWindowBinding) throw new InvalidOperationException("Update the capture helper before recording this exact window.");
                sourceOptions = new(ExpectedWindow: new(SelectedTarget.WindowHwnd, SelectedTarget.WindowPid,
                    SelectedTarget.Title, SelectedTarget.Exe, SelectedTarget.ExecutablePath, SelectedTarget.ProcessCreationFileTime));
            }
            else if (SelectedTarget.Type == "Monitor" && !string.IsNullOrWhiteSpace(SelectedTarget.MonitorDevice))
            {
                // Source-bound requests require verification on this helper,
                // including after target discovery shut its idle helper down.
                var capabilities = await _captureHost.GetCapabilitiesAsync();
                if (startingEpoch != _captureEpoch || startingSession != _healthSession || _isPreparingToQuit || _manualStopOperation != null) return;
                if (!capabilities.SourceIdentityBinding) throw new InvalidOperationException("Update the capture helper before recording this exact display.");
                sourceOptions = new(ExpectedMonitorId: SelectedTarget.MonitorDevice);
            }
            bool started = await _captureHost.StartCaptureAsync(_settings, sourceOptions);

            if (startingEpoch != _captureEpoch || startingSession != _healthSession) return;
            ObserveStartupHostHealth();
            if (!started)
            {
                CaptureStatus = "Faulted";
                RecordCaptureFailure("startup-refused", _captureHost.LastStartError);
            }
        }
        catch (Exception ex)
        {
            if (startingEpoch != _captureEpoch || startingSession != _healthSession) return;
            CaptureStatus = "Faulted";
            ObserveStartupHostHealth();
            RecordCaptureFailure("startup-failed", "Capture startup failed: " + ex.Message);
        }
        finally
        {
            // Release only this failed attempt's reservation. A later Stop or
            // replacement start owns its own epoch and must not be rewritten.
            if (startingEpoch == _captureEpoch && startingSession == _healthSession && !CaptureActive)
            {
                _manualReplayReserved = false;
                PublishGameAutomation(CaptureStatus == "Faulted" ? _health.Snapshot.LastRecordingIssue?.Message : null);
            }
        }
    }

    private void ObserveStartupHostHealth() => _health.ObserveHost(_healthSession,
        !_captureHost.IsRunning ? CaptureHostHealth.Exited :
        _captureHost.HasResponded ? CaptureHostHealth.Responsive : CaptureHostHealth.Unresponsive);

    public async Task StopCaptureAsync(DiagnosticControlOrigin origin = DiagnosticControlOrigin.Unknown, bool userPause = false)
    {
        _manualReplayIntent++; // A later Stop always wins over an awaiting Start.
        if (origin != DiagnosticControlOrigin.Unknown)
            RecordReplayControl(origin, DiagnosticControlAction.Stop);
        if (_manualStopOperation is { } stopping) { await stopping; return; }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _manualStopOperation = completion.Task;
        PublishGameAutomation();
        try
        {
            if (userPause || origin is DiagnosticControlOrigin.GlobalHotkey or DiagnosticControlOrigin.CaptureBar or DiagnosticControlOrigin.SystemTray)
                await PauseAutomaticReplayAsync();
            if (CaptureStatus == "Starting")
            {
                _captureEpoch++; // A user cancellation is not a failed late start.
                await Task.Run(() => _captureHost.Dispose());
            }
            await StopRequestedCaptureAsync();
        }
        finally { _manualStopOperation = null; completion.TrySetResult(); PublishGameAutomation(); }
    }

    private async Task StopRequestedCaptureAsync()
    {
        await QuiesceGameAutomationAsync();
        await StopCaptureManagedAsync();
        _manualReplayReserved = false;
        if (_automaticGame != null)
        {
            ClearAutomaticGame();
            PublishGameAutomation("Replay stopped.");
        }
    }

    private async Task StopCaptureManagedAsync()
    {
        if (_stopCaptureTask is { } existingStop)
        {
            await existingStop;
            return;
        }
        var stop = StopCaptureCoreAsync();
        _stopCaptureTask = stop;
        try { await stop; }
        finally
        {
            if (ReferenceEquals(_stopCaptureTask, stop)) _stopCaptureTask = null;
            PublishDiagnosticTest();
        }
    }

    private async Task StopCaptureCoreAsync()
    {
        _captureEpoch++;
        _localStopRequested = true;
        _nativeStartTeardownActive = false;
        CaptureStatus = "Stopping";
        bool stopped = false;
        try { stopped = await _captureHost.StopCaptureAsync(); }
        catch (Exception ex) { RecordCaptureFailure("stop-failed", "Capture stop error: " + ex.Message); }
        finally
        {
            try { await _captureHost.ShutdownAsync(); }
            finally { _localStopRequested = false; }
            CaptureStatus = "Off";
            IsArmed = false;
            _health.ObserveEngine(_healthSession, RecordingEngineState.Stopped);
            _health.ObserveHost(_healthSession, CaptureHostHealth.Exited);
            BufferedDurationText = $"0.0s / {_settings.ReplayDurationSeconds}.0s";
            if (stopped) StatusDetails = "";
            else RecordCaptureFailure("forced-stop", "Capture was force-terminated. Check the previous clip before restarting.", false);
            PublishHealth();
        }
    }

    public async Task<bool> PrepareToQuitAsync()
    {
        StopLibraryObservations();
        ClearFilmstrip();
        _saveStatusResetTimer?.Stop();
        TryCancel(_thumbnailCancellation);
        TryCancel(_exportCancellation);
        _shareService.CancelBackgroundWork();
        _isPreparingToQuit = true;
        PublishDiagnosticTest();
        // A timer tick must not restart an exited helper during finalization.
        _pollTimer.Stop();
        PauseResourceSampling();
        _gameTimer?.Stop();
        await QuiesceGameAutomationAsync();
        bool ready = false;
        try
        {
            await FlushPendingAudioEditsAsync();
            if (!await StopLibraryRescanAsync(allowSettledShutdown: true)) return false;
            if (!await StopSelectedThumbnailAsync(allowSettledShutdown: true)) return false;
            if (!await CancelAudioPreviewAndWaitAsync(allowSettledShutdown: true)) return false;
            if (!await StopFilmstripAsync(allowUnconfirmedShutdown: true)) return false;

            var exportDeadline = Stopwatch.StartNew();
            while ((IsExporting || _shareService.ActiveExportClipIds.Count > 0 ||
                    _shareService.IsBackgroundPreparing || Volatile.Read(ref _activeRewindKeepCount) > 0) &&
                   exportDeadline.Elapsed < TimeSpan.FromSeconds(6))
            {
                await Task.Delay(50);
            }
            if (IsExporting || _shareService.ActiveExportClipIds.Count > 0 ||
                _shareService.IsBackgroundPreparing || Volatile.Read(ref _activeRewindKeepCount) > 0)
                return false;

            CancelRecordingDiagnostic();
            if (_recordingDiagnosticCompletion is { } test)
            {
                try { await test.Task.WaitAsync(TimeSpan.FromSeconds(40)); }
                catch (TimeoutException) { return false; }
            }
            // An active ZIP owns a temporary file. Cancel and await its cleanup
            // before allowing the process to exit; a slow I/O cancellation
            // refuses this quit attempt rather than abandoning that operation.
            TryCancel(_diagnosticExportCancellation);
            if (_diagnosticExportCompletion is { } export)
            {
                try { await export.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (TimeoutException) { return false; }
            }
            await StopCaptureAsync(DiagnosticControlOrigin.Quit);
            var deadline = Stopwatch.StartNew();
            while (IsReplaySavePending && deadline.Elapsed < TimeSpan.FromSeconds(30))
                await Task.Delay(100);
            // Settle optional reads after capture cleanup; resource display
            // must never delay releasing the recording source or microphone.
            if (!await StopResourceSamplingAsync()) return false;
            ready = !IsReplaySavePending;
            if (ready && _diagnosticJournal != null)
            {
                using var flushDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await _diagnosticJournal.FlushAsync(flushDeadline.Token); }
                catch (OperationCanceledException) { } // Logs cannot prevent a normal quit.
            }
            return ready;
        }
        finally
        {
            if (!ready)
            {
                _isPreparingToQuit = false;
                ResumeResourceSampling(); _pollTimer.Start(); UpdateAutomaticReplayTimer(); PublishDiagnosticTest();
                ResumeLibraryObservationsAfterRefusedQuit();
            }
        }
    }

    /// <param name="trimToLastSeconds">
    /// A save-length shortcut: the whole buffer is saved, then the registered clip gets a
    /// non-destructive trim to its last N seconds. 0 keeps the whole clip.
    /// </param>
    public async Task SaveReplayAsync(DiagnosticControlOrigin origin = DiagnosticControlOrigin.Unknown, int trimToLastSeconds = 0)
    {
        if (_isPreparingToQuit) return;
        if (_isRecordingDiagnosticRunning)
        {
            StatusDetails = "Cannot save a replay clip while a recording test is running.";
            return;
        }
        RecordReplayControl(origin, DiagnosticControlAction.Save);
        if (_captureHost.HasPendingReplaySaves || _saveRequestOperations > 0)
        {
            // Native replay writes are single-flight. A request already
            // being accepted must not produce a misleading second red toast.
            StatusDetails = "A clip is already saving. Flick is awaiting its result; the replay buffer remains active.";
            return;
        }
        // Reserve the single-flight guard BEFORE awaiting GetStatusAsync() so concurrent
        // save presses while Buffering cannot race past the check.
        _saveRequestOperations++;
        OnPropertyChanged(nameof(IsReplaySavePending));
        try
        {
            // When Flick is minimized to tray (5 s hidden poll), CaptureHost may already
            // have retained keyframes while CaptureStatus is still "Buffering". Probe once
            // on demand so pressing Save Clip arms and saves immediately.
            if (CaptureStatus is ("Buffering" or "Paused") && _captureHost.IsRunning && !_pollInProgress)
            {
                int epoch = _captureEpoch;
                var host = _captureHost;
                int? hostPid = host.HostProcessId;
                try
                {
                    var st = await host.GetStatusAsync();
                    if (_isPreparingToQuit || _isRecordingDiagnosticRunning ||
                        epoch != _captureEpoch || !ReferenceEquals(host, _captureHost) || hostPid != _captureHost.HostProcessId)
                        return;
                    if (st.State == "Armed" && st.IsArmed && st.TargetValid && string.IsNullOrWhiteSpace(st.FaultReason))
                    {
                        CaptureStatus = "Armed";
                        if (st.Profile != null) SetCaptureProfile(st.Profile);
                        BufferedDurationText = $"{(st.BufferedDurationEstimated ? "~" : "")}{st.BufferedSec:F1}s / {st.MaxSec:F0}s";
                        _health.ObserveBuffer(_healthSession, st.BufferedSec, st.MaxSec,
                            st.BufferedDurationEstimated, st.BufferTrackingLimited);
                        PublishHealth();
                    }
                    else if (st.State == "Paused" && st.TargetValid && string.IsNullOrWhiteSpace(st.FaultReason))
                    {
                        CaptureStatus = "Paused";
                        if (st.Profile != null) SetCaptureProfile(st.Profile);
                        BufferedDurationText = $"{(st.BufferedDurationEstimated ? "~" : "")}{st.BufferedSec:F1}s / {st.MaxSec:F0}s";
                        _health.ObserveBuffer(_healthSession, st.BufferedSec, st.MaxSec,
                            st.BufferedDurationEstimated, st.BufferTrackingLimited);
                        PublishHealth();
                    }
                }
                catch
                {
                    if (_isPreparingToQuit || _isRecordingDiagnosticRunning ||
                        epoch != _captureEpoch || !ReferenceEquals(host, _captureHost) || hostPid != _captureHost.HostProcessId)
                        return;
                }
            }
            if (CaptureStatus != "Armed" || !IsArmed || _health.Snapshot.EngineState != RecordingEngineState.Ready)
            {
                StatusDetails = CaptureStatus switch
                {
                    "Off" => $"Replay is off. Start replay ({_settings.CaptureToggleHotkey}) before saving a clip.",
                    "Starting" => "Replay is starting. Wait until Replay Ready before saving.",
                    "Paused" => "Replay is paused while the game is minimized or hidden. Return to the game before saving.",
                    "Faulted" when !string.IsNullOrWhiteSpace(StatusDetails) => StatusDetails,
                    "Faulted" => "Replay capture failed. Review the capture error and start replay again.",
                    _ => "Replay is not ready to save. Start replay and wait until Replay Ready."
                };
                _health.RecordSaveIssue("not-ready", StatusDetails);
                RecordDiagnostic(DiagnosticEventKind.SaveFailed, DiagnosticErrorCode.NotReady);
                PublishHealth();
                ReplaySaveFailed?.Invoke(StatusDetails);
                return;
            }

            string saveId = "clip_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N");
            var saveSession = _healthSession;
            if (!_health.BeginSave(saveSession, saveId))
            {
                _health.RecordSaveIssue("health-not-ready", "Replay health is not ready. Restart replay before saving.");
                RecordDiagnostic(DiagnosticEventKind.SaveFailed, DiagnosticErrorCode.NotReady);
                PublishHealth();
                ReplaySaveFailed?.Invoke("Replay health is not ready. Restart replay before saving.");
                return;
            }
            _saveContexts.Add(saveId, (saveSession, _health.Snapshot.Source?.Name ?? SelectedTarget?.DisplayName ?? "Screen", false,
                DateTime.UtcNow, Math.Max(0, trimToLastSeconds)));
            StatusDetails = "Snapshotting replay buffer to original MKV...";
            RecordDiagnostic(DiagnosticEventKind.SaveRequested);
            PublishHealth();
            try
            {
                if (!await _captureHost.SaveReplayAsync(saveId, "Clip"))
                {
                    // A real terminal file may have overtaken its command ACK.
                    if (_saveContexts.TryGetValue(saveId, out var pending) && !pending.Validating)
                    {
                        RecordSaveFailure(saveId, _captureHost.LastSaveError, DiagnosticErrorCode.CommandRejected);
                        ReplaySaveFailed?.Invoke(StatusDetails);
                    }
                }
                else
                {
                    if (_saveContexts.TryGetValue(saveId, out var acknowledged) && !acknowledged.Validating &&
                        _health.AcknowledgeSave(saveSession, saveId, true))
                        RecordDiagnostic(DiagnosticEventKind.SaveAccepted);
                    PublishHealth();
                }
            }
            catch (Exception ex)
            {
                // Once a real terminal file reaches validation, a late/missing ACK
                // cannot remove its health context or turn success into a failure.
                if (_saveContexts.TryGetValue(saveId, out var pending) && !pending.Validating)
                {
                    StatusDetails = _captureHost.HasPendingReplaySaves
                        ? "Replay save status could not be confirmed. Flick is still tracking the save: " + ex.Message
                        : "Replay save failed: " + ex.Message;
                    if (!_captureHost.HasPendingReplaySaves)
                        RecordSaveFailure(saveId, StatusDetails, DiagnosticErrorCode.HostExited);
                    else
                    {
                        // An IPC ACK timeout does not prove the save failed. Keep
                        // the request registered until a correlated terminal event
                        // or confirmed capture-host exit settles its outcome.
                        RecordDiagnostic(DiagnosticEventKind.HostChanged, DiagnosticErrorCode.HostUnresponsive);
                        _health.MarkSaveAcknowledgementUnconfirmed(saveSession, saveId);
                        PublishHealth();
                    }
                    if (!_captureHost.HasPendingReplaySaves)
                        ReplaySaveFailed?.Invoke(StatusDetails);
                }
            }
        }
        finally
        {
            _saveRequestOperations--;
            OnPropertyChanged(nameof(IsReplaySavePending));
        }
    }

    private void OnPendingReplaySavesChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted)
            _ = dispatcher.BeginInvoke(new Action(() => OnPropertyChanged(nameof(IsReplaySavePending))));
    }

    private void OnReplaySaveAborted(string reason)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted)
        {
            void ReportFailure()
            {
                bool rewindOnly = _saveContexts.Count == 0 && TryFailPendingRewind(reason);
                if (rewindOnly) return;
                TryFailPendingRewind(reason);
                foreach (var pending in _saveContexts.Where(p => !p.Value.Validating).Select(p => p.Key).ToArray())
                    RecordSaveFailure(pending, reason, DiagnosticErrorCode.HostExited);
                ReplaySaveFailed?.Invoke(reason);
            }
            if (dispatcher.CheckAccess()) ReportFailure();
            else _ = dispatcher.BeginInvoke(new Action(ReportFailure));
        }
    }

    private void OnHostStateChanged(string state)
    {
        var observedSession = _health.Snapshot.SessionId;
        int observedEpoch = _captureEpoch;
        int? observedHost = _captureHost.HostProcessId;
        PostToUi(() =>
        {
            if (observedSession != _healthSession || observedEpoch != _captureEpoch ||
                observedHost != _captureHost.HostProcessId) return;
            if (IsLocalStopActive) return;
            if (CaptureStatus == "Stopping" && !_nativeStartTeardownActive) return;
            if (state == "Stopping")
            {
                // A late native Stopping event must never overwrite terminal Off/Faulted.
                if (CaptureStatus is "Off" or "Faulted") return;
                _nativeStartTeardownActive = true;
                CaptureStatus = "Stopping";
                IsArmed = false;
                _health.ObserveHost(_healthSession, CaptureHostHealth.Responsive);
                PublishHealth();
                return;
            }
            if (CaptureStatus == "Faulted" && state == "Off") return;
            if (state is "Armed" or "Buffering" or "Paused" &&
                CaptureStatus is not ("Starting" or "Armed" or "Buffering" or "Paused") &&
                !_nativeStartTeardownActive) return;
            CaptureStatus = state;
            _health.ObserveHost(_healthSession, CaptureHostHealth.Responsive);
            PublishHealth();
            if (state == "Armed")
            {
                IsArmed = true;
                StatusDetails = "Ready to save retained replay.";
            }
            else if (state == "Buffering")
            {
                IsArmed = false;
                StatusDetails = "Buffering gameplay frames...";
            }
            else if (state == "Paused")
            {
                IsArmed = false;
                StatusDetails = "Replay paused while game window is minimized or hidden.";
            }
            else if (state == "Off")
            {
                IsArmed = false;
            }
        });
    }

    public event Action<ReplaySavedInfo>? RewindSnapshotSaved;

    private void OnHostReplaySaved(ReplaySavedInfo info)
    {
        string saveId = info.SaveId, filePath = info.FilePath;
        var trackNames = info.Tracks;
        // Counted here on the IPC thread, before the client releases the pending save,
        // so IsReplaySavePending never dips to false while the file waits for indexing.
        Interlocked.Increment(ref _replayIndexOperations);
        bool queued = PostToUi(async () =>
        {
            OnPropertyChanged(nameof(IsReplaySavePending));
            if (info.IsTemp)
            {
                // A Rewind snapshot is a temporary file for the editor (Task 11). It is
                // never indexed as an original; Keep selection creates the original later.
                Interlocked.Decrement(ref _replayIndexOperations);
                OnPropertyChanged(nameof(IsReplaySavePending));
                if (_saveContexts.Remove(saveId)) PublishHealth();
                CompletePendingRewind(saveId);
                RewindSnapshotSaved?.Invoke(info);
                return;
            }
            try
            {
                if (!_saveContexts.TryGetValue(saveId, out var context)) return;
                _saveContexts[saveId] = context with { Validating = true };
                _health.MarkSaveValidating(context.Session, saveId);
                StatusDetails = "Validating saved clip…";
                PublishHealth();
                if (File.Exists(filePath))
                {
                    try
                    {
                        // A thumbnail is optional work (up to 15s). Confirm the
                        // playable, indexed MKV and notify before creating it.
                        var clip = await _storage.RegisterNewOriginalAsync(
                            filePath, context.Target, trackNames, generateThumbnail: false);
                        // Registration just validated this original off-thread;
                        // don't present a freshly confirmed save as unknown while
                        // unrelated imported paths are still being checked.
                        clip.ApplyAvailabilityObservation(filePath, true);
                        // Save-length trim, mark-moment markers and the game name.
                        await ApplySavedClipMetadataAsync(clip, filePath, context.RequestedUtc,
                            context.TrimToLastSeconds, info);
                        await LocalClip.App.Services.UiThread.On(_pollTimer.Dispatcher);
                        // Reloading an ObservableCollection can temporarily clear the
                        // ListBox selection through its TwoWay binding. Snapshot the
                        // edit context BEFORE rebuilding the gallery.
                        var editing = SelectedClip;
                        ReloadClips();
                        SelectedClip = editing is null
                            ? clip
                            : FilteredClips.FirstOrDefault(c => c.Id == editing.Id) ?? editing;
                        _health.RecordValidatedClip(context.Session, saveId, clip.Id, clip.DurationSeconds);
                        _saveContexts.Remove(saveId);
                        RecordDiagnostic(DiagnosticEventKind.SaveValidated);
                        StatusDetails = "Clip saved";
                        ScheduleSaveStatusReset(context.Session);
                        PublishHealth();
                        try { ClipSavedConfirmed?.Invoke(clip); }
                        catch (Exception notificationError)
                        {
                            StatusDetails = "Clip saved. A notification could not be shown: " + notificationError.Message;
                        }
                        _shareService.QueueAutoPrepare(clip);
                        _ = RunPostSaveStorageAsync(clip);
                    }
                    catch (Exception ex)
                    {
                        RecordSaveFailure(saveId, "Saved clip could not be validated or indexed: " + ex.Message,
                            ex is UnauthorizedAccessException or IOException ? DiagnosticErrorCode.StorageUnavailable
                                : DiagnosticErrorCode.InvalidMedia);
                        ReplaySaveFailed?.Invoke(StatusDetails);
                    }
                }
                else
                {
                    RecordSaveFailure(saveId, "The capture helper reported a saved clip, but its original file is unavailable.",
                        DiagnosticErrorCode.StorageUnavailable);
                    ReplaySaveFailed?.Invoke(StatusDetails);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _replayIndexOperations);
                OnPropertyChanged(nameof(IsReplaySavePending));
            }
        });
        if (!queued) Interlocked.Decrement(ref _replayIndexOperations);
    }

    /// <summary>Queues IPC work on the UI thread without blocking the reader (spec 7 App #6).</summary>
    private static bool PostToUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return false;
        _ = dispatcher.BeginInvoke(action);
        return true;
    }

    private void OnHostEventReceived(string eventName, System.Text.Json.JsonElement? data)
    {
        if (eventName != "save_failed") return;
        string reason = "Unable to save the current replay";
        if (data.HasValue && data.Value.TryGetProperty("reason", out var value))
            reason = value.GetString() ?? reason;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null)
            _ = dispatcher.BeginInvoke(new Action(() =>
            {
                string saveId = data.HasValue && data.Value.TryGetProperty("save_id", out var id) ? id.GetString() ?? "" : "";
                // A failed Rewind snapshot is not a lost clip: the editor reports it, no failure toast.
                if (IsPendingRewind(saveId) && TryFailPendingRewind(reason)) return;
                RecordSaveFailure(saveId, "Replay save failed: " + reason,
                    reason.Contains("timed out", StringComparison.OrdinalIgnoreCase) ? DiagnosticErrorCode.SaveTimedOut
                        : DiagnosticErrorCode.CommandRejected);
                ReplaySaveFailed?.Invoke(reason);
            }));
        // Save errors leave an otherwise healthy replay buffer armed.
    }

    private void OnHostFaultOccurred(string reason)
    {
        var observedSession = _health.Snapshot.SessionId;
        int observedEpoch = _captureEpoch;
        int? observedHost = _captureHost.HostProcessId;
        PostToUi(() =>
        {
            // Queued, so the helper may have exited meanwhile: only a different live
            // helper (a replacement) makes this fault stale, not a helper that is gone.
            int? currentHost = _captureHost.HostProcessId;
            if (observedSession != _healthSession || observedEpoch != _captureEpoch ||
                (currentHost != null && observedHost != currentHost)) return;
            CaptureStatus = "Faulted";
            IsArmed = false;
            _health.ObserveHost(_healthSession, _captureHost.IsRunning ? CaptureHostHealth.Responsive : CaptureHostHealth.Exited);
            RecordCaptureFailure("capture-fault", "Capture Fault: " + reason);
        });
    }

    private async void OnPollTick(object? sender, EventArgs e)
    {
        if (_isRecordingDiagnosticRunning || _isPreparingToQuit || _gameAutomationBusy || IsLocalStopActive) return;
        if (_pollInProgress || CaptureStatus == "Starting" ||
            (CaptureStatus == "Stopping" && !_nativeStartTeardownActive)) return;
        if (!_captureHost.IsRunning)
        {
            bool hostChanged = _health.Snapshot.HostHealth != CaptureHostHealth.Exited &&
                _health.ObserveHost(_healthSession, CaptureHostHealth.Exited);
            if (CaptureActive)
            {
                CaptureStatus = "Faulted";
                RecordCaptureFailure("host-exited", "The recording helper exited. Review the source and restart replay.");
            }
            else if (hostChanged) PublishHealth(); // Idle repeats must not repaint unchanged health.
            return;
        }
        // Once the helper is already Faulted (and auto-stopping or awaiting restart),
        // avoid firing repeated 3 s get_status polls against it.
        if (CaptureStatus == "Faulted") return;
        _pollInProgress = true;
        int epoch = _captureEpoch;
        int? hostPid = _captureHost.HostProcessId;
        try
        {
            var st = await _captureHost.GetStatusAsync();
            // A query started before stop/restart must not rewrite the new session.
            if (epoch != _captureEpoch || hostPid != _captureHost.HostProcessId) return;
            SetAudioCaptureStatus(st.Audio);
            _health.ObserveHost(_healthSession, CaptureHostHealth.Responsive);
            if (st.State == "Faulted" || !string.IsNullOrWhiteSpace(st.FaultReason) || !st.TargetValid)
            {
                bool alreadyFaulted = CaptureStatus == "Faulted";
                CaptureStatus = "Faulted";
                if (!alreadyFaulted || _health.Snapshot.LastRecordingIssue == null)
                {
                    string baseMessage = st.FaultReason switch {
                        "capture_target_lost" => "Selected capture source was lost. Choose an available window or monitor and restart replay.",
                        "capture_audio_source_lost" => "Selected app audio stopped or exited. Refresh audio sources or switch to System Audio and restart replay.",
                        "capture_output_stopped" => "Recording encoder output stopped unexpectedly. Check GPU drivers or enable CPU compatibility mode and restart replay.",
                        "capture_buffer_tracking_failed" => "Replay buffer tracking failed. Restart replay before saving.",
                        "capture_save_timed_out" => "Replay save timed out. Check the previous clip and restart replay.",
                        _ => "The recording engine reported a fault. Check the selected source and encoder, then restart replay."
                    };
                    string message = !string.IsNullOrWhiteSpace(st.FaultDetail)
                        ? $"{baseMessage} ({st.FaultDetail.Trim()})"
                        : baseMessage;
                    RecordCaptureFailure("target-or-engine-fault", message);
                }
            }
            else if (CaptureStatus != "Faulted" && st.State is ("Buffering" or "Armed" or "Paused"))
            {
                // Inconsistent readiness is not permission to save.
                CaptureStatus = st.State == "Armed" && st.IsArmed ? "Armed"
                    : st.State == "Paused" ? "Paused"
                    : "Buffering";
                if (st.Profile != null) SetCaptureProfile(st.Profile);
                BufferedDurationText = $"{(st.BufferedDurationEstimated ? "~" : "")}{st.BufferedSec:F1}s / {st.MaxSec:F0}s";
                _health.ObserveBuffer(_healthSession, st.BufferedSec, st.MaxSec,
                    st.BufferedDurationEstimated, st.BufferTrackingLimited);
            }
            else if (CaptureActive && st.State == "Off")
            {
                CaptureStatus = "Faulted";
                RecordCaptureFailure("unexpected-stop", "The recording engine stopped unexpectedly. Review the source and restart replay.");
            }
            long hostMemoryLimitBytes = ActiveHostMemorySafetyLimitBytes(st);
            if (st.PrivateBytes > hostMemoryLimitBytes)
            {
                long limitMib = hostMemoryLimitBytes / 1_048_576L;
                SuspendAutomaticReplayForResourceLimit();
                await StopCaptureAsync();
                RecordCaptureFailure("host-memory-limit", $"Capture stopped: native host exceeded the {limitMib} MiB safety limit.", false);
                return;
            }
            PublishHealth();
        }
        catch (Exception ex)
        {
            if (epoch == _captureEpoch && hostPid == _captureHost.HostProcessId)
            {
                // Disable saves until the engine responds with valid readiness.
                IsArmed = false;
                _health.ObserveHost(_healthSession, CaptureHostHealth.Unresponsive);
                RecordCaptureFailure("host-unresponsive", "Capture health unavailable: " + ex.Message, false);
            }
        }
        finally
        {
            _pollInProgress = false;
            OnPropertyChanged(nameof(CanRunRecordingDiagnostic));
            OnPropertyChanged(nameof(CanInvokeRecordingDiagnostic));
        }
    }

    private long ActiveHostMemorySafetyLimitBytes(CaptureHostStatus st)
    {
        int durationSec = Math.Clamp(Math.Max(ActiveReplayDurationSeconds, (int)Math.Ceiling(st.MaxSec)), 15, 300);
        int bitrateKbps = _settings.VideoBitrateKbps;
        if (_automaticGameProfile?.QualityPreset == RecordingProfiles.Smooth)
            bitrateKbps = Math.Max(bitrateKbps, 20000);
        bool mic = _settings.EnableMicrophone || (_automaticGameProfile?.AllowMicrophone == true);
        int processAudioTracks = LocalClip.Core.Audio.AudioCapturePolicy.IsSeparated(_settings)
            ? (_settings.GameAudioSource != null ? 1 : 0) + (_settings.VoiceAudioSource != null ? 1 : 0) : 0;
        int bufferMb = RecordingProfiles.AutoReplayBufferMegabytes(durationSec, bitrateKbps, mic, processAudioTracks);
        return RecordingProfiles.HostMemorySafetyLimitBytes(bufferMb);
    }

    public async Task<ClipImportSummary> ImportFolderAsync(
        string folderPath, bool includeSubfolders = true)
    {
        if (IsCaptureActive || IsExporting)
            throw new InvalidOperationException("Finish the active replay or export before importing. Gameplay and sharing take priority.");
        if (IsImporting)
            throw new InvalidOperationException("An import is already in progress.");
        var folder = _storage.ConnectFolder(folderPath, includeSubfolders);
        RefreshConnectedFolders();
        return await RescanConnectedFolderAsync(folder.Id);
    }

    public async Task<ClipImportSummary> RescanConnectedFolderAsync(string folderId)
    {
        if (_isPreparingToQuit) throw new InvalidOperationException("Flick is finishing library work before quitting.");
        if (IsCaptureActive || IsExporting)
            throw new InvalidOperationException("Finish the active replay or export before scanning external clips.");
        if (IsImporting)
            throw new InvalidOperationException("A folder is already being scanned.");

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_libraryRescanCancellation?.Token ?? default);
        _importCancellation = cancellation;
        var importCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _importCompletion = importCompletion;
        IsImporting = true;
        ImportStatusText = "Finding videos…";
        var progress = new Progress<ClipImportProgress>(p =>
        {
            ImportStatusText = $"Checking {p.Examined:N0} of {p.TotalDiscovered:N0} Videos · " +
                               $"{p.Imported:N0} Added · {p.Failed:N0} Unavailable";
        });
        try
        {
            var result = await _storage.ScanConnectedFolderAsync(
                folderId, progress, cancellation.Token);
            ImportStatusText = result.FolderUnavailable
                ? "Folder unavailable · clips kept"
                : $"Complete · {result.Imported:N0} Added, " +
                  $"{result.AlreadyIndexed:N0} Already Indexed, {result.Failed:N0} Unavailable" +
                  (result.ScanLimitReached ? " · Scan limit reached: " + result.ScanLimitDescription + "; use smaller folders" : "");
            return result;
        }
        catch (OperationCanceledException)
        {
            ImportStatusText = "Scan cancelled · indexed clips kept";
            throw;
        }
        catch (Exception error) when (error is MediaWorkerExitUnconfirmedException or LocalClip.Core.Audio.MediaWorkerCleanupException)
        {
            _libraryRescanCleanupUnconfirmed = true;
            throw;
        }
        finally
        {
            _importCancellation = null;
            IsImporting = false;
            try { ReloadClips(); RefreshConnectedFolders(); }
            finally { _importCompletion = null; importCompletion.TrySetResult(); PublishDiagnosticTest(); }
        }
    }

    public void CancelImport()
    {
        TryCancel(_libraryRescanCancellation);
        TryCancel(_importCancellation);
    }

    public bool RemoveConnectedFolder(string folderId)
    {
        if (IsImporting) throw new InvalidOperationException("Cancel the active scan first.");
        var removed = _storage.DisconnectFolder(folderId);
        if (removed)
        {
            ReloadClips();
            RefreshConnectedFolders();
            ImportStatusText = "Folder unlinked · videos kept";
        }
        return removed;
    }

    private async Task<bool> StopLibraryRescanAsync(bool allowSettledShutdown = false)
    {
        TryCancel(_libraryRescanCancellation);
        TryCancel(_importCancellation);
        var pending = new[] { _libraryRescanCompletion?.Task, _importCompletion?.Task }
            .Where(task => task != null).Cast<Task>().ToArray();
        if (pending.Length != 0)
        {
            try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException) { return false; }
        }
        // Settled shutdown may release the application just like the other
        // media-worker guards; uncertain cleanup never authorizes recording.
        return allowSettledShutdown || !_libraryRescanCleanupUnconfirmed;
    }

    public async Task RescanLibraryAsync()
    {
        if (_isPreparingToQuit) return;
        if (IsCaptureActive || IsExporting)
        {
            StatusDetails = "Finish replay or export before a full library rescan.";
            return;
        }
        if (IsImporting || Volatile.Read(ref _libraryRescanOperations) > 0)
        {
            StatusDetails = "A library scan is already running.";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _libraryRescanCancellation = cancellation;
        _libraryRescanCompletion = completion;
        Interlocked.Increment(ref _libraryRescanOperations);
        try
        {
            OnPropertyChanged(nameof(IsBackgroundWorkActive));
            await _storage.RescanMediaFolderAsync(_settings.OriginalsFolder, cancellation.Token);
            foreach (var folder in _storage.GetConnectedFolders())
            {
                cancellation.Token.ThrowIfCancellationRequested();
                bool exists = await Task.Run(() => Directory.Exists(folder.Path), cancellation.Token);
                if (exists)
                    await RescanConnectedFolderAsync(folder.Id);
            }
            StatusDetails = "Library refreshed. Linked videos stay in their original folders.";
        }
        catch (OperationCanceledException)
        {
            StatusDetails = "Library rescan paused to prioritize gameplay.";
        }
        catch (Exception ex)
        {
            if (ex is MediaWorkerExitUnconfirmedException or LocalClip.Core.Audio.MediaWorkerCleanupException) _libraryRescanCleanupUnconfirmed = true;
            StatusDetails = "Couldn't refresh the library: " + ex.Message;
        }
        finally
        {
            try { ReloadClips(); }
            finally
            {
                Interlocked.Decrement(ref _libraryRescanOperations);
                _libraryRescanCancellation = null;
                _libraryRescanCompletion = null;
                completion.TrySetResult();
                OnPropertyChanged(nameof(IsBackgroundWorkActive));
                PublishDiagnosticTest();
            }
        }
    }

    public void OpenOriginalFolder()
    {
        string path = SelectedClip?.OriginalFilePath ?? _settings.OriginalsFolder;
        if (SelectedClip != null && !File.Exists(path))
        {
            StatusDetails = "Original Video Offline · Reconnect Its Linked Folder";
            return;
        }
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                { UseShellExecute = true });
            else if (Directory.Exists(_settings.OriginalsFolder))
                Process.Start(new ProcessStartInfo(_settings.OriginalsFolder)
                { UseShellExecute = true });
            else
                StatusDetails = "Clips folder unavailable · check Storage";
        }
        catch (Exception ex)
        {
            StatusDetails = "Couldn't open original folder: " + ex.Message;
        }
    }

    public void SaveClipEdits()
    {
        if (SelectedClip == null) return;
        InvalidateExportReady();
        _storage.AddOrUpdateClip(SelectedClip);
    }

    public bool ApplyTrim(double start, double end)
    {
        if (SelectedClip is null || !SelectedClip.IsAvailableForUi || IsExporting) return false;
        var validated = TrimValidator.Validate(start, end, SelectedClip.DurationSeconds);
        if (!validated.IsValid)
        {
            StatusDetails = validated.ErrorMessage;
            return false;
        }
        if (Math.Abs(SelectedClip.TrimStartSeconds - validated.ValidatedStart) < 1e-6 &&
            Math.Abs(SelectedClip.TrimEndSeconds - validated.ValidatedEnd) < 1e-6) return true;
        var oldStart = SelectedClip.TrimStartSeconds;
        var oldEnd = SelectedClip.TrimEndSeconds;
        bool wasReady = SelectedClip.IsExportReady;
        SelectedClip.TrimStartSeconds = validated.ValidatedStart;
        SelectedClip.TrimEndSeconds = validated.ValidatedEnd;
        try
        {
            SaveClipEdits();
            RememberTrim(oldStart, oldEnd);
            EditorSaveState = "Trim saved · original unchanged";
            StatusDetails = "Trim saved";
            return true;
        }
        catch (Exception ex)
        {
            SelectedClip.TrimStartSeconds = oldStart;
            SelectedClip.TrimEndSeconds = oldEnd;
            SelectedClip.IsExportReady = wasReady;
            OnSelectedClipChanged();
            EditorSaveState = "Couldn't save trim · previous range restored";
            StatusDetails = "Couldn't Save Trim: " + ex.Message;
            return false;
        }
    }

    private void UnsubscribeAudioEvents()
    {
        foreach (var track in _subscribedAudioTracks)
            track.PropertyChanged -= AudioTrackPropertyChanged;
        _subscribedAudioTracks.Clear();
    }

    private void SubscribeAudioEvents()
    {
        _committedAudioMix.Clear();
        if (_selectedClip is null) return;
        foreach (var track in _selectedClip.AudioTracks)
        {
            track.PropertyChanged += AudioTrackPropertyChanged;
            _subscribedAudioTracks.Add(track);
            _committedAudioMix.Add((track, track.Gain, track.IsMuted));
        }
    }

    private void AudioTrackPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_restoringAudioMix) return;
        if (e.PropertyName is nameof(AudioTrackInfo.Gain) or nameof(AudioTrackInfo.IsMuted))
            ScheduleAudioEdit(); // Only a real changed model value invalidates Ready.
    }

    private void OnAudioEditCommitTick(object? sender, EventArgs e) => _ = FlushPendingAudioEditsAsync();

    public void ScheduleAudioEdit()
    {
        _audioMixRevision++;
        OnPropertyChanged(nameof(AudioMixRevision));
        if (SelectedClip is null || !SelectedClip.IsAvailableForUi) return;
        InvalidateExportReady(); // Never let stale exported audio look ready.
        _pendingAudioClip = SelectedClip;
        _pendingAudioOriginalPath = SelectedClip.OriginalFilePath;
        _pendingAudioFolderId = SelectedClip.ConnectedFolderId;
        EditorSaveState = "Saving audio mix…";
        _audioEditCommitTimer.Stop();
        _audioEditCommitTimer.Start();
    }

    public void FlushPendingAudioEdits() => _ = FlushPendingAudioEditsAsync();

    private void RecordAudioEditFailure(ClipMetadata clip, int revision, string error)
    {
        if (_audioEditSavedRevisionByClipId.TryGetValue(clip.Id, out int savedRevision) && savedRevision > revision)
            return;
        if (_audioEditFailuresByClipId.TryGetValue(clip.Id, out var existing) && existing.Revision > revision)
            return;
        _audioEditFailuresByClipId[clip.Id] = (revision, error);
    }

    private void ClearAudioEditFailure(ClipMetadata clip, int revision)
    {
        if (!_audioEditSavedRevisionByClipId.TryGetValue(clip.Id, out int savedRevision) || revision > savedRevision)
            _audioEditSavedRevisionByClipId[clip.Id] = revision;
        if (_audioEditFailuresByClipId.TryGetValue(clip.Id, out var existing) && existing.Revision <= revision)
            _audioEditFailuresByClipId.Remove(clip.Id);
    }

    private async Task<(bool Ok, string? Error)> FlushPendingAudioEditsAsync(ClipMetadata? targetClip = null)
    {
        _audioEditCommitTimer?.Stop();
        var clip = _pendingAudioClip;
        string originalPath = _pendingAudioOriginalPath, folderId = _pendingAudioFolderId;
        _pendingAudioClip = null;
        _pendingAudioOriginalPath = _pendingAudioFolderId = "";
        if (clip is null)
        {
            var pendingWrite = _audioEditWriteTask;
            var pendingClip = _audioEditWriteClip;
            int pendingRevision = _audioEditWriteRevision;
            bool pendingSaved = true;
            Exception? pendingFailure = null;
            try { pendingSaved = await pendingWrite; }
            catch (Exception ex) { pendingFailure = ex; }

            if (_pollTimer?.Dispatcher is { } pendingDispatcher && !pendingDispatcher.HasShutdownStarted && !pendingDispatcher.HasShutdownFinished)
                await LocalClip.App.Services.UiThread.On(pendingDispatcher);

            if (pendingFailure != null || !pendingSaved)
            {
                string errMsg = pendingFailure?.Message ?? "clip removed or source changed";
                if (pendingClip != null)
                    RecordAudioEditFailure(pendingClip, pendingRevision, errMsg);
                else
                    return (false, errMsg);
            }
            else if (pendingClip != null)
            {
                ClearAudioEditFailure(pendingClip, pendingRevision);
            }

            var checkClip = targetClip ?? SelectedClip;
            if (checkClip != null && _audioEditFailuresByClipId.TryGetValue(checkClip.Id, out var existingFailure))
                return (false, existingFailure.Error);
            return (true, null);
        }

        int expectedRevision = _audioMixRevision;
        var targetMix = clip.AudioTracks.Select(track => (Track: track, track.Gain, track.IsMuted)).ToArray();
        var rollbackMix = _committedAudioMix.ToArray();
        var storage = _storage;
        var previousWrite = _audioEditWriteTask;

        var writeTask = Task.Run(async () =>
        {
            try { await previousWrite.ConfigureAwait(false); }
            catch { }
            // Gain/mute already changed the live model. A debounce callback or
            // selection-clear flush must never register a removed source again.
            return storage.TryUpdateExistingClip(clip, originalPath, folderId, _ => { });
        });
        _audioEditWriteTask = writeTask;
        _audioEditWriteClip = clip;
        _audioEditWriteRevision = expectedRevision;

        bool saved = false;
        Exception? failure = null;
        try { saved = await writeTask; }
        catch (Exception ex) { failure = ex; }

        if (_pollTimer?.Dispatcher is { } dispatcher && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            await LocalClip.App.Services.UiThread.On(dispatcher);

        if (failure != null)
        {
            if (_audioMixRevision == expectedRevision && _pendingAudioClip == null)
            {
                _restoringAudioMix = true;
                try
                {
                    foreach (var entry in rollbackMix)
                    {
                        entry.Track.Gain = entry.Gain;
                        entry.Track.IsMuted = entry.IsMuted;
                    }
                }
                finally { _restoringAudioMix = false; }
            }
            string errMsg = failure.Message;
            RecordAudioEditFailure(clip, expectedRevision, errMsg);
            StatusDetails = "Couldn't Save Audio Mix: " + errMsg;
            if (ReferenceEquals(clip, SelectedClip)) EditorSaveState = StatusDetails;
            if (targetClip != null && !ReferenceEquals(targetClip, clip))
                return _audioEditFailuresByClipId.TryGetValue(targetClip.Id, out var targetFailure)
                    ? (false, targetFailure.Error)
                    : (true, null);
            return (false, errMsg);
        }

        if (saved)
        {
            ClearAudioEditFailure(clip, expectedRevision);
            if (ReferenceEquals(clip, SelectedClip) && _audioMixRevision == expectedRevision)
            {
                _committedAudioMix.Clear();
                _committedAudioMix.AddRange(targetMix);
            }
        }
        else
        {
            RecordAudioEditFailure(clip, expectedRevision, "clip removed or source changed");
        }

        if (ReferenceEquals(clip, SelectedClip) && EditorSaveState == "Saving audio mix…")
            EditorSaveState = saved
                ? "Audio mix saved · original unchanged"
                : "Audio mix not saved · clip removed or source changed";
        if (targetClip != null && !ReferenceEquals(targetClip, clip))
            return _audioEditFailuresByClipId.TryGetValue(targetClip.Id, out var otherTargetFailure)
                ? (false, otherTargetFailure.Error)
                : (true, null);
        return (saved, saved ? null : "clip removed or source changed");
    }

    public void ResetAudioMix()
    {
        if (SelectedClip == null || IsExporting || !SelectedClip.IsAvailableForUi) return;
        LocalClip.Core.Audio.AudioTrackRoles.Reset(SelectedClip);
        ScheduleAudioEdit();
    }

    public void ReloadClips()
    {
        string? selectedId = SelectedClip?.Id;
        _allClips = _storage.GetAllClips();
        var liveClipIds = _allClips.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string id in _audioEditFailuresByClipId.Keys.Where(id => !liveClipIds.Contains(id)).ToArray())
            _audioEditFailuresByClipId.Remove(id);
        foreach (string id in _audioEditSavedRevisionByClipId.Keys.Where(id => !liveClipIds.Contains(id)).ToArray())
            _audioEditSavedRevisionByClipId.Remove(id);
        RefreshOrganizationFacets();
        ApplyFilter();
        if (selectedId != null)
        {
            var previous = _allClips.FirstOrDefault(c => c.Id == selectedId);
            if (previous == null)
                SelectedClip = null; // Never keep editing a removed/unlinked entry.
            else if (!ReferenceEquals(SelectedClip, previous))
                SelectedClip = previous;
            else
                OnSelectedClipChanged(); // Availability may change on the same cached metadata instance.
        }
        UpdateLibrarySummary();
        StartLibraryAvailabilityRefresh();
    }

    public void ApplyFilter()
    {
        DateTime? after = LibraryPeriod switch { "7 days" => DateTime.Now.AddDays(-7), "30 days" => DateTime.Now.AddDays(-30), _ => null };
        var visible = ClipLibraryQuery.Apply(_allClips, _searchQuery, _clipSourceFilter, FavoritesOnly, GameFilter, LibrarySort, after);
        if (LibrarySort == "Recently Exported") visible = visible.Where(clip => _recentExportIds.Contains(clip.Id)).ToList();
        string? previousGame = null;
        foreach (var clip in visible)
        {
            clip.ShowGameHeading = LibrarySort == "Game" && !string.Equals(previousGame, clip.GameGroup, StringComparison.OrdinalIgnoreCase);
            previousGame = clip.GameGroup;
        }
        _applyingLibraryFilter = true;
        try { _filteredClips.ReplaceAll(visible); }
        finally { _applyingLibraryFilter = false; }
        PublishLibraryPresentation();
    }

    private void OnSelectedClipChanged()
    {
        // Reopening Share or rescanning can change availability without changing
        // the selected metadata object. Refresh its derived command bindings too.
        OnPropertyChanged(nameof(CanEditClip));
        OnPropertyChanged(nameof(CanStartExport));
        if (SelectedClip == null)
        {
            InvalidateExportReady();
            return;
        }
        if (IsExporting) return; // Reopening Share must preserve the export's current stage/cancellation.
        // Unknown is not Offline, and neither a row selection nor reopening
        // Share should synchronously stat an original/remote export on the UI.
        ClearReadinessPresentation(!SelectedClip.HasKnownAvailability ? "Checking clip availability…"
            : !SelectedClip.IsAvailableForUi ? "Original video offline · reconnect its folder" : "Checking prepared MP4…");
        StartSelectedLibraryRead();
    }

    private async Task EnsureSelectedThumbnailAsync(ClipMetadata clip)
    {
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _thumbnailCancellation, cancellation);
        TryCancel(previous);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _thumbnailOperations.Add(completion.Task);
        OnPropertyChanged(nameof(IsBackgroundWorkActive));
        bool acquired = false;
        try
        {
            await _thumbnailGate.WaitAsync(cancellation.Token);
            acquired = true;
            if (!CanGenerateSelectedThumbnail || SelectedClip?.Id != clip.Id) return;
            await _storage.EnsureThumbnailAsync(clip.Id, cancellation.Token);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(clip, SelectedClip)) NotifyShareThumbnailAvailable(clip);
        }
        catch (OperationCanceledException) { }
        catch (MediaWorkerExitUnconfirmedException)
        {
            _thumbnailCleanupUnconfirmed = true;
            StatusDetails = "Thumbnail worker exit was not confirmed. Quit and reopen Flick before recording or exporting.";
            PublishDiagnosticTest(); OnPropertyChanged(nameof(CanStartExport));
        }
        catch (Exception) { /* Keep clip playable even without a thumbnail. */ }
        finally
        {
            if (acquired) _thumbnailGate.Release();
            if (ReferenceEquals(_thumbnailCancellation, cancellation))
                _thumbnailCancellation = null;
            cancellation.Dispose();
            _thumbnailOperations.Remove(completion.Task);
            if (_thumbnailOperations.Count == 0) _thumbnailStopPending = false;
            completion.TrySetResult();
            PublishDiagnosticTest(); OnPropertyChanged(nameof(CanStartExport));
            OnPropertyChanged(nameof(IsBackgroundWorkActive));
        }
    }

    public async Task<bool> StopSelectedThumbnailAsync(bool allowSettledShutdown = false, TimeSpan? cleanupBudget = null)
    {
        TryCancel(_thumbnailCancellation);
        var pending = _thumbnailOperations.ToArray();
        _thumbnailStopPending = pending.Length != 0;
        PublishDiagnosticTest(); OnPropertyChanged(nameof(CanStartExport));
        try { await Task.WhenAll(pending).WaitAsync(cleanupBudget ?? TimeSpan.FromSeconds(6)); }
        catch (TimeoutException) { return false; }
        return _thumbnailOperations.Count == 0 && (allowSettledShutdown || !_thumbnailCleanupUnconfirmed);
    }

    public void InvalidateExportReady()
    {
        CancelSelectedLibraryRead();
        IsExportReady = false;
        ReadyExportFilePath = "";
        ExportStatusMessage = "Clip changed · export again.";
        if (SelectedClip != null)
        {
            bool hadReadyExport = SelectedClip.IsExportReady;
            SelectedClip.IsExportReady = false;
            if (hadReadyExport) { RefreshRecentExports(); if (LibrarySort == "Recently Exported") ApplyFilter(); }
        }
    }

    public async Task ExportForDiscordAsync()
    {
        if (!CanStartExport || SelectedClip is null) return;

        var clip = SelectedClip;
        int targetMb = TargetSizeMb;
        var cancellation = new CancellationTokenSource();
        _exportCancellation = cancellation;
        int generation = ++_exportGeneration;
        InvalidateExportReady();
        ExportingClipId = clip.Id;
        IsExporting = true;
        ExportProgress = 0;
        ExportStatusMessage = "Preparing MP4…";
        var progress = new Progress<ExportProgress>(item =>
        {
            if (IsExporting && generation == _exportGeneration)
            {
                ExportProgress = Math.Clamp(item.Percent, 0, 99);
                ExportStatusMessage = item.Stage;
            }
        });

        try
        {
            var (audioOk, audioError) = await FlushPendingAudioEditsAsync(clip);
            if (!audioOk)
            {
                string reason = string.IsNullOrWhiteSpace(audioError)
                    ? "audio mix could not be saved."
                    : audioError;
                throw new InvalidOperationException("Couldn't save audio mix before exporting: " + reason);
            }
            ClearFilmstrip();
            TryCancel(_importCancellation);
            TryCancel(_thumbnailCancellation);
            if (!await StopSelectedThumbnailAsync()) throw new InvalidOperationException("Thumbnail work is still stopping. Wait before exporting.");
            if (!await StopFilmstripAsync()) throw new InvalidOperationException("Preview frames are still stopping. Wait before exporting.");
            var outcome = await _shareService.ExportAsync(clip, targetMb, progress, cancellation.Token);
            ExportResult result = outcome.Result;
            if (result.Success)
            {
                if (!outcome.Indexed)
                {
                    ExportStatusMessage = "Export finished; the clip was removed or its source changed. The library entry was not restored.";
                    ReloadClips();
                    return;
                }
                RefreshRecentExports();
                double mb = result.FileSizeBytes / 1_000_000d;
                if (SelectedClip?.Id == clip.Id &&
                    _targetSizeMb == outcome.TargetMb)
                {
                    ReadyExportFilePath = result.ExportFilePath;
                    IsExportReady = ReadyShareFile.TryGet(clip, TargetSizeMb, out _, _settings.ExportsFolder);
                    ExportProgress = 100;
                    ExportStatusMessage = IsExportReady
                        ? $"Ready to share · {mb:F2} MB"
                        : "Export verification failed";
                }
                else
                {
                    ExportStatusMessage = $"Exported {clip.DisplayTitle} · Select to share";
                }
            }
            else
            {
                ExportStatusMessage = "Export failed: " + result.ErrorMessage;
                StatusDetails = ExportStatusMessage;
            }
        }
        catch (OperationCanceledException)
        {
            ExportStatusMessage = "Export cancelled · original unchanged";
            ExportProgress = 0;
        }
        catch (Exception ex)
        {
            ExportStatusMessage = "Export failed: " + ex.Message;
            StatusDetails = ExportStatusMessage;
        }
        finally
        {
            if (ReferenceEquals(_exportCancellation, cancellation))
                _exportCancellation = null;
            cancellation.Dispose();
            CompleteExportPresentation(clip.Id);
        }
    }

    private void CompleteExportPresentation(string clipId)
    {
        IsExporting = false;
        ExportingClipId = null;
        // Success/failure/cancellation belongs to the exported clip. A different
        // current selection needs its own readiness after the global worker stops.
        if (SelectedClip?.Id != clipId) OnSelectedClipChanged();
    }

    public void CopyExportedFileToClipboard()
    {
        if (!TryGetReadyShareFile(out var path))
        {
            ExportStatusMessage = "Export the selected clip before copying.";
            return;
        }
        try
        {
            LocalClip.App.Services.ShareService.CopyFileToClipboard(path);
            ExportStatusMessage = "File copied · paste into Discord";
        }
        catch (Exception ex) { ExportStatusMessage = "Couldn't copy file: " + ex.Message; }
    }

    public void OpenExportFolder()
    {
        string? directory = TryGetReadyShareFile(out var path)
            ? Path.GetDirectoryName(path) : _settings.ExportsFolder;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            StatusDetails = "Export folder unavailable · check Storage";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) { StatusDetails = "Couldn't Open Export Folder: " + ex.Message; }
    }

    /// <summary>Renames the open clip. The index write runs off the UI thread.</summary>
    public Task<bool> RenameSelectedClipAsync(string newTitle) =>
        SelectedClip == null ? Task.FromResult(false) : RenameClipAsync(SelectedClip, newTitle);

    public async Task SendToDiscordWebhookAsync(string message = "")
    {
        if (Volatile.Read(ref _discordUploadOperations) > 0)
        {
            StatusDetails = "A Discord webhook upload is already in progress.";
            return;
        }
        if (!_settings.EnableDiscordWebhook)
        {
            StatusDetails = "Direct posting is off · enable it in Sharing";
            return;
        }
        if (!TryGetReadyShareFile(out var safeFile))
        {
            StatusDetails = "Export a valid MP4 for this clip before sending.";
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.MaskedWebhookUrl))
        {
            LocalClip.App.Services.FlickDialog.Show("No Discord Webhook URL is configured. Open Settings → Sharing to set one up.", "Webhook not configured", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string secretUrl = DiscordWebhookClient.UnprotectSecret(_settings.MaskedWebhookUrl);
        if (string.IsNullOrEmpty(secretUrl))
        {
            StatusDetails = "Saved Discord webhook can't be read on this PC. Re-paste it in Settings → Sharing.";
            LocalClip.App.Services.FlickDialog.Show(
                "The saved Discord Webhook URL couldn't be read on this PC or Windows account. Open Settings → Sharing and paste the webhook URL again.",
                "Webhook unreadable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var r = LocalClip.App.Services.FlickDialog.Show($"Send this clip ({Path.GetFileName(safeFile)}) to channel '{_settings.DiscordWebhookChannelName}'?", "Send to Discord?", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;

        if (Interlocked.CompareExchange(ref _discordUploadOperations, 1, 0) != 0)
        {
            StatusDetails = "A Discord webhook upload is already in progress.";
            return;
        }
        try
        {
            OnPropertyChanged(nameof(IsBackgroundWorkActive));
            ExportStatusMessage = "Posting clip to Discord webhook...";
            var client = new DiscordWebhookClient();
            var res = await client.PostClipAsync(secretUrl, safeFile, message);

            if (res.Success)
            {
                ExportStatusMessage = "Successfully posted to Discord!";
                LocalClip.App.Services.FlickDialog.Show("Clip posted successfully!", "Discord webhook", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else if (res.DeliveryAmbiguous)
            {
                string warning = res.ErrorMessage + " Discord may still have received this clip — check your channel before sending again to avoid duplicates.";
                ExportStatusMessage = "Post status unclear: " + warning;
                LocalClip.App.Services.FlickDialog.Show(warning, "Discord webhook status unclear", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                ExportStatusMessage = "Post failed: " + res.ErrorMessage;
                LocalClip.App.Services.FlickDialog.Show(res.ErrorMessage, "Discord webhook error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _discordUploadOperations, 0);
            OnPropertyChanged(nameof(IsBackgroundWorkActive));
        }
    }

    public void Dispose()
    {
        StopLibraryObservations(disposing: true);
        DisposeSharePresentation();
        ClearFilmstrip();

        DisposeGameAutomation();

        TryCancel(_exportCancellation);
        FlushPendingAudioEdits();
        try { _audioEditWriteTask.Wait(TimeSpan.FromSeconds(2)); }
        catch { }
        UnsubscribeAudioEvents();
        TryCancel(_libraryRescanCancellation);
        TryCancel(_importCancellation);
        TryCancel(_thumbnailCancellation);
        if (_saveStatusResetTimer != null)
        {
            _saveStatusResetTimer.Stop();
            _saveStatusResetTimer.Tick -= OnSaveStatusResetTick;
            _saveStatusResetTimer = null;
        }
        _audioEditCommitTimer.Stop();
        _audioEditCommitTimer.Tick -= OnAudioEditCommitTick;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTick;
        _pollTimer.Tick -= OnIdleShareTick;
        LocalClip.App.Services.IdleMonitor.SetActiveCaptureWindow(0, 0);
        DisposeServices();
        DisposeResourceSampling();
        _captureHost.CaptureConfigured -= OnCaptureConfigured;
        _captureHost.PendingReplaySavesChanged -= OnPendingReplaySavesChanged;
        _captureHost.ReplaySaveAborted -= OnReplaySaveAborted;
        _captureHost.StateChanged -= OnHostStateChanged;
        _captureHost.ReplaySavedDetailed -= OnHostReplaySaved;
        _captureHost.FaultOccurred -= OnHostFaultOccurred;
        _captureHost.EventReceived -= OnHostEventReceived;
        _captureHost.Dispose();
        _diagnosticsDisposed = true;
        if (_recordingDiagnosticCancellation is { } testCancellation)
            _recordingDiagnosticCancellationDispatch = DispatchDiagnosticCancellationAsync(testCancellation);
        TryCancel(_diagnosticExportCancellation);
        // Normal quit flushes asynchronously. Disposal is also used by unshown
        // fixtures, which never open a journal. The writer owns no UI context.
        if (_diagnosticJournal != null) _ = _diagnosticJournal.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name is nameof(SelectedTarget) or nameof(AutomaticGameSourceText) or nameof(IsAutomaticGameCapture)
            or nameof(ReplayWaitingText) or nameof(IsRecordingDiagnosticRunning))
            PublishCapturePresentation();
        OnShareDependencyChanged(name);
        if (name is nameof(IsCaptureActive) or nameof(CaptureStatus) or nameof(CanEditClip) or nameof(IsExporting) or nameof(IsBackgroundWorkActive))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLoadFilmstrip)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanUndoTrim)));
        }

        if (name is nameof(IsBackgroundWorkActive) or nameof(IsReplaySavePending) or nameof(IsImporting) or nameof(IsExporting))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanRunRecordingDiagnostic)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanInvokeRecordingDiagnostic)));
        }
    }
}
