using System;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.App.Services.Sound;
using LocalClip.App.Views.Sound;
using LocalClip.Core.GameDetection;

namespace LocalClip.App;

/// <summary>
/// Settings → Features in the shell. Each optional module exists only while its toggle is on:
/// the Sound &amp; Bluetooth module (device watcher, quick panel, sound shortcuts) and Gaming mode
/// (foreground poll, efficiency mode). Turning one off disposes it, so a clipping-only user
/// runs exactly what Flick ran before these modules existed (both start off).
/// </summary>
public partial class MainWindow
{
    private SoundModule? _sound;
    private SoundQuickPanel? _soundPanel;
    private GamingModeService? _gaming;
    private System.Windows.Forms.ToolStripMenuItem? _traySoundItem;
    // Mouse-down on the tray deactivates (closes) the panel before the click arrives on mouse-up.
    private DateTime _soundPanelClosedUtc;
    private static readonly TimeSpan TrayReopenGuard = TimeSpan.FromMilliseconds(400);

    internal SoundModule? Sound => _sound;
    internal GamingModeService? GamingMode => _gaming;

    /// <summary>Creates the Gaming mode service and hooks the sound shortcuts. Constructor time; nothing runs yet.</summary>
    private void InitializeFeatureModules()
    {
        _gaming = new GamingModeService(Dispatcher,
            () => _vm.IsAutomaticGameCapture,
            () => _vm.CaptureHost.HostProcessId,
            () => !IsVisible || WindowState == WindowState.Minimized,
            () => _vm.Settings.ApprovedGameProfiles.Count == 0
                ? Array.Empty<ApprovedGameProfile>()
                : _vm.Settings.ApprovedGameProfiles.ToArray());
        _gaming.ActiveChanged += OnGamingModeChanged;
        Activated += (_, _) => _gaming?.NotifyFlickActivated();
        _hotkeyManager.OnMicMuteHotkeyPressed += () =>
        {
            if (!_quitInProgress && !_isRealClosing && _sound is { } sound) _ = sound.ToggleMicrophoneMuteAsync();
        };
        _hotkeyManager.OnSwitchOutputHotkeyPressed += () =>
        {
            if (!_quitInProgress && !_isRealClosing && _sound is { } sound) _ = sound.SwitchOutputAsync();
        };
    }

    /// <summary>Starts or stops modules to match the settings. Runtime only (never in render fixtures).</summary>
    private void ApplyFeatureModules()
    {
        if (!_runtimeInitialized || _isRealClosing) return;
        var settings = _vm.Settings;
        bool soundChanged = false;
        if (settings.SoundModuleEnabled && _sound == null)
        {
            _sound = new SoundModule(Dispatcher, () => _vm.Settings);
            _sound.Notice += OnSoundNotice;
            _ = _sound.RefreshAsync();
            soundChanged = true;
        }
        else if (!settings.SoundModuleEnabled && _sound != null)
        {
            CloseSoundPanel();
            _sound.Notice -= OnSoundNotice;
            _sound.Dispose();
            _sound = null;
            soundChanged = true;
        }
        if (_sound != null)
        {
            _sound.SetBatteryEnabled(settings.ShowAirPodsBattery);
            _sound.SetGaming(_gaming?.IsActive == true);
        }
        if (!settings.SoundQuickPanelFromTray) CloseSoundPanel();
        _gaming?.SetEnabled(settings.GamingModeEnabled);
        UpdateTraySoundItem();
        if (soundChanged) _settingsPage?.OnSoundModuleChanged();
    }

    private void OnGamingModeChanged(bool active)
    {
        _sound?.SetGaming(active);
        _settingsPage?.OnGamingModeChanged();
    }

    /// <summary>A short notice after a sound shortcut or automatic switch. The open panel shows its own.</summary>
    private void OnSoundNotice(string message)
    {
        if (_soundPanel != null || _isRealClosing) return;
        _notificationService.NotifyStatus(message, "Flick Sound");
    }

    /// <summary>Left-click on the tray icon: the Sound quick panel, while the module and its tray option are on.</summary>
    private void OnTrayIconClicked()
    {
        if (_quitInProgress || _isRealClosing || _updateInstallInProgress) return;
        if (_sound == null || !_vm.Settings.SoundQuickPanelFromTray) return;
        if (_soundPanel != null) { CloseSoundPanel(); return; }
        if (DateTime.UtcNow - _soundPanelClosedUtc < TrayReopenGuard) return; // This click closed it.
        OpenSoundPanel();
    }

    private void OpenSoundPanel()
    {
        if (_sound == null || _soundPanel != null) return;
        var panel = new SoundQuickPanel(_sound)
        {
            OpenWindowsSettings = uri =>
            {
                if (!uri.StartsWith("ms-settings:", StringComparison.Ordinal)) return;
                try { using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true }); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        };
        panel.SettingsRequested += () => Dispatcher.BeginInvoke(new Action(() => OnSettingsPageRequested("Sound")));
        panel.Closed += (_, _) =>
        {
            _soundPanelClosedUtc = DateTime.UtcNow;
            if (ReferenceEquals(_soundPanel, panel)) _soundPanel = null;
        };
        _soundPanel = panel;
        _gaming?.NotifyFlickActivated(); // The user is in Flick now: full speed for the panel.
        panel.Show();
        panel.Activate();
    }

    private void CloseSoundPanel()
    {
        var panel = _soundPanel;
        _soundPanel = null;
        panel?.Close();
    }

    /// <summary>"Sound panel" in the tray menu while the module is on.</summary>
    private void UpdateTraySoundItem()
    {
        if (_notifyIcon?.ContextMenuStrip is not { } menu) return;
        bool want = _sound != null;
        if (want && _traySoundItem == null)
        {
            _traySoundItem = new System.Windows.Forms.ToolStripMenuItem("Sound panel");
            _traySoundItem.Click += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(OpenSoundPanel));
            // After "Open Flick" and its separator.
            menu.Items.Insert(Math.Min(2, menu.Items.Count), _traySoundItem);
        }
        else if (!want && _traySoundItem != null)
        {
            menu.Items.Remove(_traySoundItem);
            _traySoundItem.Dispose();
            _traySoundItem = null;
        }
    }

    private void DisposeFeatureModules()
    {
        CloseSoundPanel();
        if (_sound != null)
        {
            _sound.Notice -= OnSoundNotice;
            _sound.Dispose();
            _sound = null;
        }
        if (_gaming != null)
        {
            _gaming.ActiveChanged -= OnGamingModeChanged;
            _gaming.Dispose();
            _gaming = null;
        }
    }
}
