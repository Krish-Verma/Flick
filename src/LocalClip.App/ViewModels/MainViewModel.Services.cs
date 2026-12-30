using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using LocalClip.App.Services;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Storage;

namespace LocalClip.App.ViewModels;

/// <summary>
/// App-level services (spec 8) and the "never fail silently" wiring: banners,
/// instant-apply settings, storage cap and low disk, share files, and the
/// mark-moment / save-length / Rewind shortcuts.
/// </summary>
public partial class MainViewModel
{
    public const string CaptureFaultBannerKey = "capture-fault";
    public const string ZeroSetupBannerKey = "zero-setup-offer";
    public const string HotkeyBannerPrefix = "hotkey:";

    private BannerService _banners = null!;
    private AppSettingsService _settingsService = null!;
    private StorageService _storageService = null!;
    private ShareService _shareService = null!;
    private readonly MarkMomentLog _markMoments = new();

    public BannerService BannerService => _banners;
    /// <summary>The banner queue; the shell shows the first item.</summary>
    public ObservableCollection<BannerItem> Banners => _banners.Items;
    public BannerItem? TopBanner => _banners.Top;
    public AppSettingsService SettingsService => _settingsService;
    public StorageService StorageService => _storageService;
    public ShareService ShareService => _shareService;

    /// <summary>The Rewind shortcut was pressed. The editor opens the live buffer (Task 11).</summary>
    public event Action? RewindRequested;
    /// <summary>A mark-moment timestamp was recorded (the shell plays the soft tick).</summary>
    public event Action? MomentMarked;
    /// <summary>A banner asked for a Settings page ("Storage", "Audio", "Shortcuts", or null for the default).</summary>
    public event Action<string?>? SettingsPageRequested;

    private void InitializeServices(string? metadataDirectory)
    {
        _banners = new BannerService(System.Windows.Application.Current?.Dispatcher);
        _banners.Changed += () => OnPropertyChanged(nameof(TopBanner));
        // Fixtures with an isolated metadata root also get an isolated settings file.
        string? settingsPath = metadataDirectory == null ? null : Path.Combine(metadataDirectory, "settings.json");
        _settingsService = new AppSettingsService(_settings, settingsPath, _banners)
        {
            OpenSettingsForReview = () => SettingsPageRequested?.Invoke(null)
        };
        _settingsService.ReviewCompleted += OnSettingsReviewCompleted;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dataRoot = metadataDirectory ?? Path.Combine(localAppData, "LocalClip");
        // Fixtures with an isolated metadata root never sweep the real profile's Rewind folder.
        _rewindFolder = metadataDirectory == null && localAppData.Length > 0 ? RewindRules.Folder(localAppData) : null;
        _storageService = new StorageService(() => _settings, () => _storage, dataRoot, _banners)
        {
            OpenStorage = () => SettingsPageRequested?.Invoke("Storage")
        };
        _shareService = new ShareService(() => _exporter, () => _storage, () => _settings);
        _shareService.SharePrepared += OnSharePrepared;
    }

    /// <summary>Startup checks that post banners: recovered settings, zero-setup offer, low disk.</summary>
    public async Task RunStartupChecksAsync()
    {
        _settingsService.PostLoadBanner();
        PostZeroSetupOffer();
        try { await _storageService.CheckLowDiskAsync(); }
        catch (Exception error) { Debug.WriteLine("[Flick] Low-disk check failed: " + error.Message); }
    }

    private void PostZeroSetupOffer()
    {
        if (!_settings.ZeroSetupOfferPending || _settings.AutoStartReplayForGames) return;
        _banners.Post(ZeroSetupBannerKey, BannerKind.Info, "Flick can now start replay for any game it recognises.",
            "Turn on", () => _ = AcceptZeroSetupOfferAsync(), dismissed: DeclineZeroSetupOffer);
    }

    private async Task AcceptZeroSetupOfferAsync()
    {
        if (!_settingsService.TryUpdate(settings =>
            {
                settings.AutoStartReplayForGames = true;
                settings.ZeroSetupOfferPending = false;
            }, out string error))
        {
            StatusDetails = error;
            return;
        }
        _banners.Remove(ZeroSetupBannerKey);
        try { await ApplyGameDetectionPreferencesAsync(allowResourceRetry: true); }
        catch (Exception ex) { StatusDetails = "Automatic replay couldn't start yet: " + ex.Message; }
    }

    private void DeclineZeroSetupOffer()
    {
        // Saving the key as false is the "seen" marker: the offer never returns.
        _settingsService.TryUpdate(settings => settings.ZeroSetupOfferPending = false, out _);
    }

    /// <summary>Per-chord shortcut failures become banners ("Change shortcut" opens Shortcuts).</summary>
    public void ReportHotkeyFailures(IEnumerable<LocalClip.App.Hotkeys.HotkeyRegistrationFailure> failures)
    {
        var current = failures.ToList();
        var keys = current.Select(failure => HotkeyBannerPrefix + failure.Chord).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _banners.RemoveWhere(banner => banner.Key.StartsWith(HotkeyBannerPrefix, StringComparison.Ordinal) && !keys.Contains(banner.Key));
        foreach (var failure in current)
            _banners.Post(HotkeyBannerPrefix + failure.Chord, BannerKind.Warning,
                failure.Kind == LocalClip.App.Hotkeys.HotkeyFailureKind.InUse ? $"{failure.Chord} is used by another app." : failure.Message,
                "Change shortcut", () => SettingsPageRequested?.Invoke("Shortcuts"));
        HotkeyFailures = current;
        OnPropertyChanged(nameof(HotkeyFailures));
    }

    /// <summary>The latest per-chord registration failures, for the Shortcuts page's inline errors.</summary>
    public IReadOnlyList<LocalClip.App.Hotkeys.HotkeyRegistrationFailure> HotkeyFailures { get; private set; } =
        Array.Empty<LocalClip.App.Hotkeys.HotkeyRegistrationFailure>();

    // ---- Shortcuts ----

    /// <summary>Mark moment: remember now; the next saved clip turns it into a marker.</summary>
    public bool MarkMoment()
    {
        if (!CaptureActive)
        {
            StatusDetails = "Start replay to mark moments.";
            return false;
        }
        _markMoments.Add(DateTime.UtcNow);
        MomentMarked?.Invoke();
        return true;
    }

    public int PendingMarkedMoments => _markMoments.Count;

    /// <summary>
    /// The Rewind shortcut or the title-bar Rewind button. The shell answers by asking the
    /// capture host for a temporary snapshot (<see cref="SaveRewindSnapshotAsync"/>).
    /// </summary>
    public void RequestRewind()
    {
        Debug.WriteLine("[Flick] Rewind requested (" + CaptureStatus + ").");
        RewindRequested?.Invoke();
    }

    /// <summary>
    /// Once a saved clip is indexed: applies a save-length trim, converts pending mark-moment
    /// timestamps and records the game. Called on the UI thread; the index write runs on a worker
    /// (spec 6.4, this runs after every save while gaming) and the method finishes on the UI thread.
    /// Non-destructive metadata only; a failure here never turns a saved clip into a failed save.
    /// </summary>
    private async Task ApplySavedClipMetadataAsync(ClipMetadata clip, string filePath, DateTime requestedUtc,
        int trimToLastSeconds, ReplaySavedInfo info, bool takeMarkers = true)
    {
        // A kept Rewind selection starts at an arbitrary offset in the snapshot, so pending
        // mark-moment timestamps stay queued for the next regular save instead.
        var markers = takeMarkers ? _markMoments.TakeForClip(requestedUtc, clip.DurationSeconds) : new List<ClipMarker>();
        bool trim = SaveLengthTrim.Trims(clip.DurationSeconds, trimToLastSeconds);
        string exe = Path.GetFileName((info.TargetExe ?? "").Replace('\\', '/'));
        string game = exe.Length == 0 || LocalClip.Core.GameDetection.DetectedGames.IsSelfExecutable(exe)
            ? ""
            : GameNameResolver.Resolve(exe, info.TargetTitle ?? "");
        bool gameKnown = game.Length > 0 && clip.GameName.Length == 0;
        if (markers.Count == 0 && !trim && !gameKnown) return;
        var range = SaveLengthTrim.ForLastSeconds(clip.DurationSeconds, trimToLastSeconds);
        var storage = _storage;
        var dispatcher = _pollTimer.Dispatcher;
        try
        {
            // The clip's change notifications from the worker are marshalled by its observers.
            bool updated = await Task.Run(() => storage.TryUpdateExistingClip(clip, filePath, "", current =>
            {
                // A freshly registered clip has no markers yet; never merge into a
                // pre-existing entry that registration returned as a duplicate.
                if (markers.Count > 0 && current.Markers.Count == 0) current.Markers = markers;
                if (trim) (current.TrimStartSeconds, current.TrimEndSeconds) = range;
                if (gameKnown)
                {
                    current.GameExe = exe;
                    current.GameName = game.Length <= ClipOrganization.MaxGameNameLength
                        ? game : game[..ClipOrganization.MaxGameNameLength].Trim();
                }
            }));
            await UiThread.On(dispatcher);
            if (updated) clip.NotifyOrganizationChanged();
        }
        catch (Exception error)
        {
            Debug.WriteLine("[Flick] Saved clip details were not applied: " + error.Message);
        }
        await UiThread.On(dispatcher);
    }

    /// <summary>After each save: low-disk check, then the opt-in storage cap. Off the UI thread.</summary>
    private async Task RunPostSaveStorageAsync(ClipMetadata saved)
    {
        try
        {
            await _storageService.CheckLowDiskAsync();
            // Never the new clip, the open clip, or any clip being exported (user or idle).
            var protectedIds = new[] { saved.Id, SelectedClip?.Id, ExportingClipId }
                .Concat(_shareService.ActiveExportClipIds)
                .Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct().ToArray();
            var result = await _storageService.ApplyCapAsync(protectedIds);
            if (result.Removed.Count == 0 && result.KeptClips.Count == 0) return;
            await UiThread.On(_pollTimer.Dispatcher); // ReloadClips changes bound collections.
            if (result.Removed.Count > 0) ReloadClips();
            StatusDetails = StorageCapStatus("Storage cap", result);
        }
        catch (Exception error)
        {
            Debug.WriteLine("[Flick] Post-save storage work failed: " + error.Message);
        }
    }

    /// <summary>Clips the storage cap must never remove right now: the open clip and any clip being exported.</summary>
    public IReadOnlyList<string> CapProtectedClipIds() => new[] { SelectedClip?.Id, ExportingClipId }
        .Concat(_shareService.ActiveExportClipIds)
        .Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct().ToArray();

    /// <summary>Settings → Storage confirmed a lower or new cap: apply it now (Task 12 review R1).</summary>
    public async Task<StorageCapResult> ApplyStorageCapNowAsync()
    {
        var result = await _storageService.ApplyCapAsync(CapProtectedClipIds());
        if (result.Removed.Count == 0 && result.KeptClips.Count == 0) return result;
        await UiThread.On(_pollTimer.Dispatcher);
        if (result.Removed.Count > 0) ReloadClips();
        StatusDetails = StorageCapStatus("Storage limit", result);
        return result;
    }

    /// <summary>"Storage cap: moved 2 old clips to the Recycle Bin. 1 clip couldn't be recycled and was kept."</summary>
    internal static string StorageCapStatus(string prefix, StorageCapResult result)
    {
        int moved = result.Removed.Count, kept = result.KeptClips.Count;
        string text = moved == 0 ? "" : moved == 1
            ? $"{prefix}: moved 1 old clip to the Recycle Bin."
            : $"{prefix}: moved {moved} old clips to the Recycle Bin.";
        if (kept == 0) return text;
        string keptText = kept == 1 ? "1 clip couldn't be moved to the Recycle Bin and was kept."
            : $"{kept} clips couldn't be moved to the Recycle Bin and were kept.";
        return moved == 0 ? $"{prefix}: {keptText}" : text + " " + keptText;
    }

    private void OnSharePrepared(ClipMetadata clip)
    {
        RefreshRecentExports();
        if (SelectedClip?.Id == clip.Id && !IsExporting) OnSelectedClipChanged();
    }

    /// <summary>Spec 5.6: "Replay stopped" banner with Retry; cleared when replay runs again.</summary>
    private void UpdateCaptureFaultBanner()
    {
        if (CaptureStatus == "Faulted")
            _banners.Post(CaptureFaultBannerKey, BannerKind.Danger, "Replay stopped because of a recording problem.", "Retry",
                () => _ = RetryCaptureAsync());
        else if (CaptureStatus is "Buffering" or "Armed" or "Off")
            _banners.Remove(CaptureFaultBannerKey);
    }

    // Retry always means "start": a toggle could stop a session that is starting meanwhile.
    private async Task RetryCaptureAsync()
    {
        if (CaptureStatus is not ("Faulted" or "Off")) return;
        try { await StartCaptureAsync(); }
        catch (Exception error) { StatusDetails = "Replay couldn't restart: " + error.Message; }
    }

    /// <summary>True while the shell's sprite worker runs ffmpeg. Set by the shell (spec 6.2: one ffmpeg job at a time).</summary>
    public Func<bool> IsSpriteWorkRunning { get; set; } = () => false;

    private void SyncIdleMonitorCaptureTarget()
    {
        if (!CaptureActive)
        {
            IdleMonitor.SetActiveCaptureWindow(0, 0);
            return;
        }
        if (_automaticGame is { } game)
        {
            IdleMonitor.SetActiveCaptureWindow(game.Hwnd, game.Process.ProcessId);
            return;
        }
        if (SelectedTarget is { Type: "Window" } window)
        {
            IdleMonitor.SetActiveCaptureWindow(window.WindowHwnd, window.WindowPid);
            return;
        }
        IdleMonitor.SetActiveCaptureWindow(0, 0);
    }

    private void OnIdleShareTick(object? sender, EventArgs args)
    {
        SyncIdleMonitorCaptureTarget();
        _shareService.OnIdleCheck(CaptureActive, appBusy: IsExporting || IsImporting || _isPreparingToQuit ||
            _isRecordingDiagnosticRunning || _gameAutomationBusy || IsReplaySavePending || IsBackgroundWorkActive ||
            IsSpriteWorkRunning());
    }

    private void DisposeServices()
    {
        _shareService.SharePrepared -= OnSharePrepared;
        _shareService.Dispose();
        _settingsService.Dispose();
    }
}
