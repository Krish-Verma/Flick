using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LocalClip.App.Hotkeys;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;

namespace LocalClip.App.Services;

/// <summary>
/// The single path for settings changes (spec 12: settings apply instantly).
/// <see cref="Update"/> validates the change on a copy, applies it to the live
/// <see cref="AppSettings"/>, raises <see cref="Changed"/> and saves 300 ms later
/// through main's reviewed save (write, then re-read and verify) off the UI thread.
///
/// Main's damaged-file protection is kept: while the loaded file still needs review
/// (<see cref="AppSettings.RequiresExplicitSettingsSave"/>, including a restore from
/// .bak), changes apply in memory only and a banner offers to keep them. Pressing it
/// (<see cref="KeepReviewedSettings"/>) is the explicit save that replaces the file.
/// </summary>
public sealed class AppSettingsService : IDisposable
{
    public const string ReviewBannerKey = "settings-review";
    public const string SaveFailedBannerKey = "settings-save-failed";
    public static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(300);

    private readonly AppSettings _settings;
    private readonly string _path;
    private readonly BannerService? _banners;
    // Test seam (App.Tests set it by reflection); production writes and verifies the file.
    private Action<AppSettings> _reviewedSave;
    private readonly object _writeGate = new();
    private CancellationTokenSource? _pendingSave;
    private long _snapshotVersion;
    private long _writtenVersion;
    private Task? _inFlightWrite;
    public static readonly TimeSpan FlushWaitLimit = TimeSpan.FromSeconds(5);
    private bool _disposed;

    public AppSettingsService(AppSettings settings, string? settingsPath = null, BannerService? banners = null,
        Action<AppSettings>? reviewedSave = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _path = settingsPath ?? AppSettings.GetSettingsFilePath();
        _banners = banners;
        _reviewedSave = reviewedSave ?? (snapshot => snapshot.SaveReviewedToFile(_path));
    }

    public AppSettings Current => _settings;
    public string SettingsPath => _path;
    public bool IsReviewPending => _settings.RequiresExplicitSettingsSave;
    public bool HasPendingSave => _pendingSave != null;
    public string LastSaveError { get; private set; } = "";

    /// <summary>Raised on the calling (UI) thread after a change is applied in memory.</summary>
    public event Action<AppSettings>? Changed;
    /// <summary>Raised when a background save fails. The live settings keep the change.</summary>
    public event Action<string>? SaveFailed;

    /// <summary>Opens Settings for the recovered-settings banner. Set by the shell.</summary>
    public Action? OpenSettingsForReview { get; set; }

    public static string? Validate(AppSettings settings) =>
        SettingsValidation.Validate(settings, HotkeyManager.IsValidHotkey, HotkeyManager.AreEquivalentHotkeys);

    /// <summary>
    /// The first problem this change introduces, comparing the full problem sets before
    /// and after. A pre-existing issue in an older file never blocks an unrelated setting,
    /// and a new problem is never hidden behind an older one reported first.
    /// </summary>
    private string? IntroducedProblem(AppSettings changed)
    {
        var introduced = SettingsValidation.IntroducedProblems(Clone(_settings), changed,
            HotkeyManager.IsValidHotkey, HotkeyManager.AreEquivalentHotkeys);
        return introduced.Count == 0 ? null : introduced[0];
    }

    /// <summary>Validates, applies and schedules a debounced save. Returns false (and the reason) when invalid.</summary>
    public bool TryUpdate(Action<AppSettings> change, out string error)
    {
        ArgumentNullException.ThrowIfNull(change);
        error = "";
        if (_disposed) { error = "Flick is closing."; return false; }
        var probe = Clone(_settings);
        change(probe);
        string? problem = IntroducedProblem(probe);
        if (problem != null)
        {
            error = problem;
            return false;
        }
        change(_settings);
        ScheduleSave();
        Changed?.Invoke(_settings);
        return true;
    }

    /// <summary>Validates, applies and schedules a debounced save. Throws <see cref="ArgumentException"/> when invalid.</summary>
    public void Update(Action<AppSettings> change)
    {
        if (!TryUpdate(change, out string error)) throw new ArgumentException(error);
    }

    /// <summary>
    /// For changes that must be on disk before they take effect (main's capture
    /// source rule): validates, saves synchronously, then applies. On a write
    /// failure nothing is applied and the exception propagates. While the file
    /// still needs review the change applies in memory only, as main did.
    /// </summary>
    public void UpdateAndCommit(Action<AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var probe = Clone(_settings);
        change(probe);
        string? problem = IntroducedProblem(probe);
        if (problem != null) throw new ArgumentException(problem);
        if (!_settings.RequiresExplicitSettingsSave)
        {
            CancelPendingSave();
            WriteSnapshot(probe, Interlocked.Increment(ref _snapshotVersion), throwOnFailure: true);
        }
        change(_settings);
        Changed?.Invoke(_settings);
    }

    /// <summary>
    /// Main's reviewed save for a complete staged snapshot (the interim SettingsWindow
    /// uses it). Supersedes any pending debounced write of older values.
    /// </summary>
    public void SaveReviewedSnapshot(AppSettings staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        ObjectDisposedException.ThrowIf(_disposed, this);
        CancelPendingSave();
        WriteSnapshot(staged, Interlocked.Increment(ref _snapshotVersion), throwOnFailure: true);
    }

    /// <summary>The interim SettingsWindow finished a reviewed save and committed it to the live model.</summary>
    public void NotifyReviewedSaveCompleted()
    {
        _banners?.Remove(ReviewBannerKey);
        _banners?.Remove(SaveFailedBannerKey);
        Changed?.Invoke(_settings);
    }

    /// <summary>"Review and keep": the explicit save that replaces a recovered or repaired file.</summary>
    public bool KeepReviewedSettings(out string error)
    {
        error = "";
        if (!_settings.RequiresExplicitSettingsSave) return true;
        string? problem = Validate(_settings);
        if (problem != null) { error = problem; return false; }
        var snapshot = Clone(_settings);
        try { WriteSnapshot(snapshot, Interlocked.Increment(ref _snapshotVersion), throwOnFailure: true); }
        catch (Exception ex) { error = ex.Message; return false; }
        _settings.MarkExplicitSettingsSaveCompleted();
        _banners?.Remove(ReviewBannerKey);
        Changed?.Invoke(_settings);
        return true;
    }

    /// <summary>Posts the one-time recovered/repaired settings banner when the loaded file needs review.</summary>
    public void PostLoadBanner()
    {
        if (_banners == null || !_settings.RequiresExplicitSettingsSave) return;
        if (_settings.RecoveredFromBackup)
            _banners.Post(ReviewBannerKey, BannerKind.Warning,
                "Saved settings were damaged, so Flick restored the last good copy.", "Review", OpenReview);
        else
            _banners.Post(ReviewBannerKey, BannerKind.Warning,
                "Some saved settings couldn't be used, so Flick is using safe values.", "Review and keep these settings",
                KeepFromBanner);
    }

    private void OpenReview()
    {
        // Review opens Settings; keeping the restored copy is the explicit save.
        OpenSettingsForReview?.Invoke();
        KeepFromBanner();
    }

    private void KeepFromBanner()
    {
        if (!KeepReviewedSettings(out string error) && _banners != null)
            _banners.Post(SaveFailedBannerKey, BannerKind.Danger, "Flick couldn't save your settings. " + error,
                "Try again", KeepFromBanner);
    }

    /// <summary>Writes any pending change now (used when Flick quits).</summary>
    public void Flush()
    {
        // Let an in-flight background write finish first (bounded), so quitting never
        // cuts it short and a newer flush below is the last write.
        var inFlight = _inFlightWrite;
        if (inFlight != null)
        {
            try { inFlight.Wait(FlushWaitLimit); }
            catch (AggregateException) { /* The write reports its own failure. */ }
        }
        if (CancelPendingSave() && !_settings.RequiresExplicitSettingsSave)
            WriteSnapshot(Clone(_settings), Interlocked.Increment(ref _snapshotVersion), throwOnFailure: false);
    }

    private void ScheduleSave()
    {
        if (_settings.RequiresExplicitSettingsSave) return; // Held in memory until reviewed.
        CancelPendingSave();
        var pending = new CancellationTokenSource();
        _pendingSave = pending;
        _ = SaveAfterDelayAsync(pending);
    }

    private async Task SaveAfterDelayAsync(CancellationTokenSource pending)
    {
        try { await Task.Delay(SaveDelay, pending.Token); }
        catch (OperationCanceledException) { return; }
        // Resumes on the UI context: snapshot the live model where it is mutated.
        if (!ReferenceEquals(_pendingSave, pending) || _disposed) return;
        _pendingSave = null;
        pending.Dispose();
        if (_settings.RequiresExplicitSettingsSave) return;
        var snapshot = Clone(_settings);
        long version = Interlocked.Increment(ref _snapshotVersion);
        var write = Task.Run(() =>
        {
            try { WriteSnapshot(snapshot, version, throwOnFailure: true); return (string?)null; }
            catch (Exception ex) { return ex.Message; }
        });
        _inFlightWrite = write;
        string? failure;
        try { failure = await write; }
        finally { if (ReferenceEquals(_inFlightWrite, write)) _inFlightWrite = null; }
        if (failure == null)
        {
            if (LastSaveError.Length > 0) { LastSaveError = ""; _banners?.Remove(SaveFailedBannerKey); }
            return;
        }
        LastSaveError = failure;
        _banners?.Post(SaveFailedBannerKey, BannerKind.Danger, "Flick couldn't save your settings. " + failure,
            "Try again", ScheduleSave);
        SaveFailed?.Invoke(failure);
    }

    private void WriteSnapshot(AppSettings snapshot, long version, bool throwOnFailure)
    {
        lock (_writeGate)
        {
            // A slower background write must never replace a newer snapshot on disk.
            if (version < _writtenVersion) return;
            try
            {
                _reviewedSave(snapshot);
                _writtenVersion = version;
            }
            catch when (!throwOnFailure) { }
        }
    }

    private bool CancelPendingSave()
    {
        var pending = Interlocked.Exchange(ref _pendingSave, null);
        if (pending == null) return false;
        pending.Cancel();
        pending.Dispose();
        return true;
    }

    /// <summary>A persisted-field copy. Nonpersistent recovery flags reset to "valid".</summary>
    public static AppSettings Clone(AppSettings settings) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))
        ?? throw new InvalidOperationException("Couldn't copy settings.");

    public void Dispose()
    {
        if (_disposed) return;
        Flush();
        _disposed = true;
    }
}
