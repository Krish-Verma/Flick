using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LocalClip.App.Services;
using LocalClip.Core.Models;
using LocalClip.Core.Rules;
using LocalClip.Core.Updates;

namespace LocalClip.App.Views.Settings;

/// <summary>
/// Settings → General (spec 5.4): start with Windows, tray and background replay,
/// notifications and sounds, RAM/CPU, and main's software updater, restyled. Windows startup
/// is an OS registration: the preference changes only after the registration succeeds.
/// </summary>
public partial class GeneralPage : SettingsPage
{
    private CancellationTokenSource? _updateCancellation;
    private AvailableUpdate? _availableUpdate;
    private DownloadedUpdate? _downloadedUpdate;
    private bool _installingUpdate;
    private bool _installerStarted;
    private CancellationTokenSource? _installationCancellation;
    private WindowsStartupStatus? _startupReview;

    public GeneralPage()
    {
        InitializeComponent();
        RowUpdates.Title = "Flick " + FlickUpdateService.CurrentVersion;
        RowReleaseNotes.Help = FlickUninstallLauncher.IsInstalled
            ? "Updates keep your clips and preferences."
            : "Portable copy: download the new ZIP to update.";
    }

    public override string PageKey => SettingsPageDefaults.General;

    /// <summary>Preview: play the chosen sound (sound on, tone, custom path) and show the notice.</summary>
    public event Action<bool, string, string>? PreviewNotificationRequested;
    /// <summary>The shell verifies and launches a downloaded installer (main's InstallUpdateAsync).</summary>
    public event Func<DownloadedUpdate, CancellationToken, Task<string?>>? InstallUpdateRequested;

    protected override void Populate()
    {
        ChkStartWithWindows.IsChecked = S.StartWithWindows;
        ChkStartMinimized.IsChecked = S.StartMinimizedToTray;
        ChkKeepReplayReadyInBackground.IsChecked = S.KeepReplayReadyInBackground;
        ChkClipSavedOverlay.IsChecked = S.ShowClipSavedOverlay;
        ChkClipSavedSound.IsChecked = S.PlayClipSavedSound;
        CmbNotificationTone.SelectedIndex = S.ClipSavedSoundTone switch { "Quiet" => 1, "Custom" => 2, _ => 0 };
        RowCustomSound.Help = string.IsNullOrWhiteSpace(S.ClipSavedSoundPath) ? "No sound chosen" : Path.GetFileName(S.ClipSavedSoundPath);
        ChkFailureSound.IsChecked = S.FailureSoundEnabled;
        ChkShowResourceUsage.IsChecked = S.ShowResourceUsage;
        ChkPreviewUpdates.IsChecked = S.IncludePreviewUpdates;
        UpdateSoundRows();
        RowStartWithWindows.Error = S.StartWithWindows && _startupReview is { State: not WindowsStartupRegistrationState.Registered } review
            ? review.Message : "";
    }

    private void UpdateSoundRows()
    {
        RowSoundTone.IsEnabled = S.PlayClipSavedSound;
        RowCustomSound.IsEnabled = S.PlayClipSavedSound;
        RowCustomSound.Visibility = CmbNotificationTone.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnShown()
    {
        // Main's startup review: an enabled preference whose Run entry is missing or stale says so.
        _startupReview = null;
        if (S.StartWithWindows)
        {
            try { _startupReview = Context.ReadWindowsStartupStatus(S.StartMinimizedToTray); }
            catch (Exception) { _startupReview = new(WindowsStartupRegistrationState.Unavailable, "Windows startup couldn't be checked. Turn it off and on to retry."); }
        }
        Reload();
    }

    // ---- Startup ----

    private void StartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (!Loading) SetStartWithWindows(ChkStartWithWindows.IsChecked == true);
    }

    private void StartMinimized_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading) return;
        bool minimized = ChkStartMinimized.IsChecked == true;
        if (minimized == S.StartMinimizedToTray) return;
        // An enabled Run entry carries --minimized: re-register before keeping the preference.
        if (S.StartWithWindows && !RegisterStartup(true, minimized, RowStartMinimized)) { Reload(); return; }
        Apply(settings => settings.StartMinimizedToTray = minimized, RowStartMinimized);
    }

    /// <summary>Registers (or removes) the Run entry first; the preference follows only on success.</summary>
    public bool SetStartWithWindows(bool enabled)
    {
        if (enabled == S.StartWithWindows) return true;
        RowStartWithWindows.Error = "";
        if (!RegisterStartup(enabled, S.StartMinimizedToTray, RowStartWithWindows))
        {
            string error = RowStartWithWindows.Error;
            Reload();
            RowStartWithWindows.Error = error;
            return false;
        }
        string warning = RowStartWithWindows.Error;
        bool applied = Apply(settings => settings.StartWithWindows = enabled, RowStartWithWindows);
        if (applied && warning.Length > 0) RowStartWithWindows.Error = warning;
        return applied;
    }

    private bool RegisterStartup(bool enabled, bool minimized, Components.SettingRow row)
    {
        try
        {
            Context.ApplyWindowsStartup(enabled, minimized);
            if (!enabled) { _startupReview = null; return true; }
            var status = Context.ReadWindowsStartupStatus(minimized);
            _startupReview = status;
            if (status.State == WindowsStartupRegistrationState.MissingOrStale)
                throw new IOException("Windows startup registration could not be verified.");
            // Registered, or allowed by Flick but turned off in Windows settings: keep it and say so.
            row.Error = status.State == WindowsStartupRegistrationState.Registered ? "" : status.Message;
            return true;
        }
        catch (Exception)
        {
            // Never claim a startup change that Windows didn't take.
            try { Context.ApplyWindowsStartup(S.StartWithWindows, S.StartMinimizedToTray); } catch (Exception) { }
            row.Error = "Windows startup couldn't be updated. Try again.";
            return false;
        }
    }

    private void KeepReplayReady_Changed(object sender, RoutedEventArgs e)
    {
        bool keep = ChkKeepReplayReadyInBackground.IsChecked == true;
        if (keep != S.KeepReplayReadyInBackground) Apply(settings => settings.KeepReplayReadyInBackground = keep, RowKeepReplayReady);
    }

    // ---- Notifications ----

    private void ClipSavedOverlay_Changed(object sender, RoutedEventArgs e)
    {
        bool show = ChkClipSavedOverlay.IsChecked == true;
        if (show != S.ShowClipSavedOverlay) Apply(settings => settings.ShowClipSavedOverlay = show, RowClipSavedOverlay);
    }

    private void ClipSavedSound_Changed(object sender, RoutedEventArgs e)
    {
        bool play = ChkClipSavedSound.IsChecked == true;
        if (play != S.PlayClipSavedSound) Apply(settings => settings.PlayClipSavedSound = play, RowClipSavedSound);
        UpdateSoundRows();
    }

    private void NotificationTone_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Loading || CmbNotificationTone.SelectedIndex < 0) return;
        string tone = CmbNotificationTone.SelectedIndex switch { 1 => "Quiet", 2 => "Custom", _ => "Chime" };
        UpdateSoundRows();
        // Custom applies once a WAV is chosen; until then the current sound stays.
        if (tone == "Custom" && string.IsNullOrWhiteSpace(S.ClipSavedSoundPath)) return;
        if (tone != S.ClipSavedSoundTone) Apply(settings => settings.ClipSavedSoundTone = tone, RowSoundTone);
    }

    private void FailureSound_Changed(object sender, RoutedEventArgs e)
    {
        bool play = ChkFailureSound.IsChecked == true;
        if (play != S.FailureSoundEnabled) Apply(settings => settings.FailureSoundEnabled = play, RowFailureSound);
    }

    private void PreviewNotification_Click(object sender, RoutedEventArgs e) =>
        PreviewNotificationRequested?.Invoke(S.PlayClipSavedSound, S.ClipSavedSoundTone, S.ClipSavedSoundPath);

    private void ChooseSound_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Filter = "PCM WAV audio (*.wav)|*.wav", CheckFileExists = true, Multiselect = false };
        if (picker.ShowDialog(Window.GetWindow(this)) == true) SetCustomSound(picker.FileName);
    }

    /// <summary>A short PCM WAV becomes the save sound. An unusable file shows why, inline.</summary>
    public bool SetCustomSound(string path)
    {
        RowCustomSound.Error = "";
        try { _ = NotificationSoundFile.Read(path); }
        catch (Exception error) { RowCustomSound.Error = error.Message; return false; }
        bool applied = Apply(settings => { settings.ClipSavedSoundPath = path; settings.ClipSavedSoundTone = "Custom"; }, RowCustomSound);
        Reload();
        return applied;
    }

    private void ResetSound_Click(object sender, RoutedEventArgs e)
    {
        Apply(settings => { settings.ClipSavedSoundPath = ""; settings.ClipSavedSoundTone = "Chime"; }, RowCustomSound);
        Reload();
    }

    private void ShowResourceUsage_Changed(object sender, RoutedEventArgs e)
    {
        bool show = ChkShowResourceUsage.IsChecked == true;
        if (show != S.ShowResourceUsage) Apply(settings => settings.ShowResourceUsage = show, RowShowResourceUsage);
    }

    private bool _startupBeforeRestore;

    public override bool RestoreDefaults()
    {
        _startupBeforeRestore = S.StartWithWindows;
        return base.RestoreDefaults();
    }

    protected override void AfterRestoreDefaults(bool applied, string error)
    {
        // The defaults turn Windows startup off; remove the Run entry to match.
        if (!applied || !_startupBeforeRestore) return;
        try { Context.ApplyWindowsStartup(false, false); _startupReview = null; }
        catch (Exception) { RowStartWithWindows.Error = "Windows startup couldn't be updated. Try again."; }
    }

    // ---- Software updates (main's updater) ----

    /// <summary>Leaving Settings cancels network work and removes this page's staged installer.</summary>
    public override void Leave()
    {
        base.Leave();
        _updateCancellation?.Cancel();
        _installationCancellation?.Cancel();
        _updateCancellation = null;
        DiscardDownloadedUpdate();
        if (!_installingUpdate)
        {
            SetUpdateBusy(false);
            RowUpdates.Help = "Check for updates when you're ready.";
        }
    }

    /// <summary>The setup process owns its downloaded executable once it has started.</summary>
    public void MarkUpdateInstallerStarted()
    {
        _installerStarted = true;
        _downloadedUpdate = null;
    }

    private void DiscardDownloadedUpdate()
    {
        if (_downloadedUpdate != null) FlickUpdateService.DiscardDownload(_downloadedUpdate);
        _downloadedUpdate = null;
    }

    private void SetUpdateBusy(bool busy)
    {
        BtnCheckUpdates.IsEnabled = !busy;
        ChkPreviewUpdates.IsEnabled = !busy;
        BtnDownloadUpdate.Visibility = !busy && _availableUpdate != null && _downloadedUpdate == null
            && FlickUninstallLauncher.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
        BtnInstallUpdate.Visibility = !busy && _downloadedUpdate != null ? Visibility.Visible : Visibility.Collapsed;
        BtnCheckUpdates.Visibility = BtnDownloadUpdate.Visibility == Visibility.Visible || BtnInstallUpdate.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        BtnCancelUpdate.Visibility = busy && !_installingUpdate ? Visibility.Visible : Visibility.Collapsed;
        BtnCancelUpdate.IsEnabled = true;
        UpdateProgress.Visibility = busy && !_installingUpdate ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PreviewUpdates_Changed(object sender, RoutedEventArgs e)
    {
        if (Loading) return;
        bool preview = ChkPreviewUpdates.IsChecked == true;
        if (preview != S.IncludePreviewUpdates) Apply(settings => settings.IncludePreviewUpdates = preview, RowPreviewUpdates);
        if (_updateCancellation != null) return;
        _availableUpdate = null;
        DiscardDownloadedUpdate();
        RowUpdates.Help = "Check for updates to use this release channel.";
        SetUpdateBusy(false);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_updateCancellation != null || _installingUpdate) return;
        DiscardDownloadedUpdate();
        _availableUpdate = null;
        using var cancellation = new CancellationTokenSource();
        _updateCancellation = cancellation;
        SetUpdateBusy(true);
        UpdateProgress.Progress = 0;
        RowUpdates.Help = "Checking GitHub Releases…";
        try
        {
            var release = await new UpdateClient().CheckAsync(FlickUpdateService.CurrentVersion, S.IncludePreviewUpdates, cancellation.Token);
            if (!ReferenceEquals(_updateCancellation, cancellation)) return;
            _availableUpdate = release;
            RowUpdates.Help = release == null ? "You're up to date on this release channel."
                : $"Flick {release.Version} is available." + (FlickUninstallLauncher.IsInstalled ? " Ready to download." : " Open Release notes for the ZIP.");
        }
        catch (OperationCanceledException) { if (ReferenceEquals(_updateCancellation, cancellation)) RowUpdates.Help = "Update check cancelled."; }
        catch (Exception) { if (ReferenceEquals(_updateCancellation, cancellation)) RowUpdates.Help = "Couldn't check for updates. Try again or open Release notes."; }
        finally
        {
            if (ReferenceEquals(_updateCancellation, cancellation)) { _updateCancellation = null; SetUpdateBusy(false); }
        }
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate == null || _updateCancellation != null || _installingUpdate) return;
        if (!FlickUninstallLauncher.IsInstalled) { UpdateReleaseNotes_Click(sender, e); return; }
        using var cancellation = new CancellationTokenSource();
        _updateCancellation = cancellation;
        SetUpdateBusy(true);
        UpdateProgress.Progress = 0;
        RowUpdates.Help = "Downloading update…";
        var progress = new Progress<double>(percent =>
        {
            if (ReferenceEquals(_updateCancellation, cancellation)) UpdateProgress.Progress = Math.Clamp(percent, 0, 1);
        });
        try
        {
            var download = await new UpdateClient().DownloadAsync(_availableUpdate, FlickUpdateService.DownloadDirectory, progress, cancellation.Token);
            if (!ReferenceEquals(_updateCancellation, cancellation)) { FlickUpdateService.DiscardDownload(download); return; }
            _downloadedUpdate = download;
            RowUpdates.Help = $"Flick {download.Release.Version} is verified and ready to install.";
        }
        catch (OperationCanceledException) { if (ReferenceEquals(_updateCancellation, cancellation)) RowUpdates.Help = "Download cancelled. Your installed version is unchanged."; }
        catch (Exception) { if (ReferenceEquals(_updateCancellation, cancellation)) RowUpdates.Help = "The update couldn't be downloaded or verified. Try again, or open Release notes."; }
        finally
        {
            if (ReferenceEquals(_updateCancellation, cancellation)) { _updateCancellation = null; SetUpdateBusy(false); }
        }
    }

    private void CancelUpdate_Click(object sender, RoutedEventArgs e)
    {
        _updateCancellation?.Cancel();
        BtnCancelUpdate.IsEnabled = false;
        RowUpdates.Help = "Cancelling…";
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadedUpdate == null || _installingUpdate || _updateCancellation != null || InstallUpdateRequested == null) return;
        var download = _downloadedUpdate;
        using var cancellation = new CancellationTokenSource();
        _installationCancellation = cancellation;
        _installingUpdate = true;
        SetUpdateBusy(true);
        RowUpdates.Help = "Checking the installer and its Windows signature…";
        try
        {
            string? message = await InstallUpdateRequested.Invoke(download, cancellation.Token);
            if (message != null) RowUpdates.Help = message;
        }
        catch (Exception) { RowUpdates.Help = "Flick couldn't start the installer. Your installed version is unchanged."; }
        finally
        {
            if (cancellation.IsCancellationRequested && !_installerStarted) FlickUpdateService.DiscardDownload(download);
            _installationCancellation = null;
            _installingUpdate = false;
            SetUpdateBusy(false);
        }
    }

    private void UpdateReleaseNotes_Click(object sender, RoutedEventArgs e)
    {
        try { FlickUpdateService.OpenReleasePage(_availableUpdate?.ReleaseUrl); }
        catch (Exception) { RowReleaseNotes.Error = "Couldn't open GitHub Releases. Visit github.com/Krish-Verma/Flick/releases."; }
    }
}
