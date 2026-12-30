using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using LocalClip.App.Hotkeys;
using LocalClip.App.ViewModels;
using LocalClip.App.Views;
using LocalClip.App.Services;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LocalClip.Core.Models;
using LocalClip.Core.Diagnostics;
using LocalClip.Core.Rules;
using LocalClip.Core.Media;
using LocalClip.Core.Updates;
using LocalClip.Core.Ipc;
using LocalClip.App.Views.Components;
using System.Threading;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Colors = System.Windows.Media.Colors;
using Point = System.Windows.Point;
using Image = System.Windows.Controls.Image;

namespace LocalClip.App;

/// <summary>What the shell's content host shows (spec 5.1).</summary>
internal enum ShellContent { Shelf, Editor, Settings }

/// <summary>
/// The Flick 1.1 shell (spec 5.1): custom title bar, horizon band, banners and one content
/// host for the Shelf, the Editor and Settings (the instant-apply SettingsView, Task 12).
/// Tray, hotkeys, replay routing, Recording health, quit and update installation are
/// unchanged from main. Settings changes reach the running app through
/// <see cref="OnSettingsServiceChanged"/>, which diffs each change for its side effects.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly HotkeyManager _hotkeyManager;
    private System.Windows.Forms.NotifyIcon? _notifyIcon;
    private System.Windows.Forms.ToolStripMenuItem? _trayReplayItem;
    private System.Windows.Forms.ToolStripMenuItem? _traySaveItem;
    private System.Drawing.Icon? _trayBrandIcon;
    private bool _ownsTrayBrandIcon;
    // Off (grey), on (red dot) and fault (amber badge): generated once from the logo.
    private readonly System.Collections.Generic.Dictionary<TrayIconState, System.Drawing.Icon> _trayStateIcons = new();
    private TrayIconState? _trayIconState;
    private readonly FlickNotificationService _notificationService;
    private readonly SpriteService _sprites;
    private readonly ShelfViewModel _shelf;
    private bool _trayHintShown;
    private Views.Settings.SettingsView? _settingsPage;
    // The settings the running app last reacted to; each change is diffed against it.
    private AppSettings _appliedSettings;
    // Who wants live levels: the pill always, the Audio settings page while it is open.
    private readonly MeterDemand _meterDemand = new();
    private bool _isRealClosing = false;
    private ShellContent _content = ShellContent.Shelf;
    private ShellContent _clipView = ShellContent.Shelf;
    // The view model starts "present" (fixtures never show the window); background work
    // starts only once the window is actually on screen.
    private bool _windowPresent = true;
    private bool _backgroundWorkRunning;
    private string _trayText = "";
    private readonly ContextMenu PillMenu;
    private readonly MenuItem MenuToggleReplay, MenuCaptureSource, MenuQuality, MenuRecordingHealth;
    internal MainViewModel ViewModel => _vm;
    internal FrameworkElement InteractionSurface => MainInteractionSurface;
    internal Border ModalLayer => DialogLayer;
    internal ContentControl DialogHost => DialogContentHost;
    /// <summary>The editor (Task 11): player, timeline, Share/Audio/Details, Rewind mode.</summary>
    internal EditorView Editor => EditorPanel;
    internal ShelfView Shelf => ShelfPanel;
    internal ShelfViewModel ShelfModel => _shelf;
    internal StatusPill Pill => StatusPill;
    internal ShellContent CurrentContent => _content;
    private bool _updateInstallInProgress;
    private bool _quitInProgress;
    private bool _backgroundReplayContext;
    private bool _runtimeInitialized;
    private bool _hasRenderedVisibleFrame;
    private bool _backdropRefreshQueued;
    private Guid _softwareFallbackNotifiedSession;
    internal bool HasRenderedVisibleFrame => _hasRenderedVisibleFrame;
    internal event Action? FirstVisibleFrameRendered;
    internal event Action? HiddenTrayStartupCompleted;

    public MainWindow() : this(null) { }

    internal MainWindow(MainViewModel? viewModel)
    {
        InitializeComponent();
        PillMenu = (ContextMenu)FindResource("PillMenu");
        MenuItem PillItem(string tag) => PillMenu.Items.OfType<MenuItem>().First(item => Equals(item.Tag, tag));
        MenuToggleReplay = PillItem("toggle");
        MenuCaptureSource = PillItem("source");
        MenuQuality = PillItem("quality");
        MenuRecordingHealth = PillItem("health");
        _vm = viewModel ?? new MainViewModel();
        DataContext = _vm;
        _notificationService = new FlickNotificationService(Dispatcher);
        _vm.ConfirmTargetReset = ConfirmSourceReset;
        _vm.ConfirmDiscardEditorChanges = ConfirmDiscardOrganization;
        _vm.DiagnosticReservationAllowed = () => !_updateInstallInProgress && !_quitInProgress && !_isRealClosing;
        _vm.ClipSavedConfirmed += OnClipSavedConfirmed;
        _vm.ReplaySaveFailed += OnReplaySaveFailed;
        _vm.SettingsPageRequested += OnSettingsPageRequested;
        _vm.MomentMarked += OnMomentMarked;
        // Rewind (Task 11): the shortcut or the title-bar button asks for a temp snapshot,
        // which opens in the editor's Rewind mode when it arrives.
        _vm.RewindRequested += () => _ = _vm.SaveRewindSnapshotAsync();
        _vm.RewindSnapshotSaved += OnRewindSnapshotSaved;
        _vm.RewindFailed += OnRewindFailed;
        _announceRewind = (detail, open) => _notificationService.NotifyRewindReady(detail, open);
        // A waiting snapshot opens when the user brings Flick forward (R1).
        Activated += (_, _) => OpenPendingRewind();
        _notificationService.ObserveAudioSilence(_vm.CaptureHost, _vm.BannerService, () => OnSettingsPageRequested("Audio"));
        _vm.CaptureHost.LevelsReceived += OnLevelsReceived;
        _meterDemand.Set(MeterDemand.Pill, true);
        // Instant apply (spec 12): every settings change, from any surface, is diffed here.
        _appliedSettings = AppSettingsService.Clone(_vm.Settings);
        _vm.SettingsService.Changed += OnSettingsServiceChanged;

        _hotkeyManager = new HotkeyManager();
        _hotkeyManager.OnCaptureToggleHotkeyPressed += async () =>
        { await RouteReplayControlAsync(DiagnosticControlOrigin.GlobalHotkey, save: false); };
        _hotkeyManager.OnSaveReplayHotkeyPressed += async () =>
        { await RouteReplayControlAsync(DiagnosticControlOrigin.GlobalHotkey, save: true); };
        _hotkeyManager.OnSaveLengthHotkeyPressed += async seconds =>
        { await RouteReplayControlAsync(DiagnosticControlOrigin.GlobalHotkey, save: true, trimToLastSeconds: seconds); };
        _hotkeyManager.OnMarkMomentHotkeyPressed += () =>
        { if (!_updateInstallInProgress && !_quitInProgress && !_isRealClosing) _vm.MarkMoment(); };
        _hotkeyManager.OnRewindHotkeyPressed += () =>
        { if (!_updateInstallInProgress && !_quitInProgress && !_isRealClosing && !FlickDialog.BlocksHotkeys) _vm.RequestRewind(); };
        _hotkeyManager.ShortcutRestoreFailed += error =>
        {
            _vm.ReportHotkeyHealth("Toggle replay", _vm.Settings.CaptureToggleHotkey,
                _hotkeyManager.RegisteredToggleHotkey, error);
            _vm.ReportHotkeyHealth("Save replay", _vm.Settings.SaveReplayHotkey,
                _hotkeyManager.RegisteredSaveHotkey, error);
            _vm.ReportHotkeyFailures(CurrentHotkeyFailures());
        };

        InitializeFeatureModules();

        // Shelf and editor (content host).
        _sprites = new SpriteService(() => _vm.Library, () => _vm.Prober);
        _vm.IsSpriteWorkRunning = () => _sprites.IsGenerating; // Share auto-prepare waits for it.
        _shelf = new ShelfViewModel(_vm, _sprites, Dispatcher);
        _shelf.DeletesCommitting += () => { EditorPanel.CancelPendingPreview(); EditorPanel.SuspendPlayback(clearSource: true); };
        ShelfPanel.Initialize(_shelf);
        ShelfPanel.OpenRequested += OnShelfOpenRequested;
        ShelfPanel.ImportFolderRequested += OpenLinkedFolders;
        ShelfPanel.ClearSearchRequested += () => ClearClipSearch_Click(this, new RoutedEventArgs());
        ShelfPanel.SettingsRequested += category => OpenSettings(category);
        ShelfPanel.FirstRunStartRequested += OnFirstRunStart;
        _shelf.PropertyChanged += (_, args) =>
        {
            // First run has no search yet (prototype "First run").
            if (args.PropertyName == nameof(ShelfViewModel.ShowFirstRun))
            {
                SearchHost.Visibility = _shelf.ShowFirstRun ? Visibility.Collapsed : Visibility.Visible;
                UpdateResponsiveTitleBar();
            }
        };
        SearchHost.Visibility = _shelf.ShowFirstRun ? Visibility.Collapsed : Visibility.Visible;
        EditorPanel.Initialize(_vm, () => _quitInProgress || _updateInstallInProgress, _sprites);
        EditorPanel.BackRequested += ShowShelf;
        EditorPanel.RewindDiscardRequested += OnRewindDiscardRequested;
        EditorPanel.DeleteRequested += DeleteFromEditor;

        // Spec 6.1: background work (share files, sprites) runs only while the window is on screen.
        _vm.ShareService.Pause();
        _sprites.Pause();
        IsVisibleChanged += (_, _) => UpdateBackgroundWorkVisibility();
        StateChanged += (_, _) => UpdateBackgroundWorkVisibility();
        _vm.PropertyChanged += (_, args) =>
        {
            // Replay starting (or a save/background job while generating) can end idle:
            // re-check at once so a sprite job stops now.
            if (args.PropertyName == nameof(MainViewModel.CaptureStatus) ||
                ((args.PropertyName is nameof(MainViewModel.IsReplaySavePending) or nameof(MainViewModel.IsBackgroundWorkActive)) &&
                 _sprites.IsGenerating))
                Dispatcher.BeginInvoke(() => CheckIdleWork(force: true));
        };
        _idleWorkTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = SpriteService.IdleCheckInterval };
        _idleWorkTimer.Tick += (_, _) => OnIdleWorkTick();

        Loaded += MainWindow_Loaded;
        ContentRendered += OnFirstContentRendered;
        SizeChanged += (_, _) => UpdateResponsiveTitleBar();
        DpiChanged += (_, _) => UpdateMaximizedChrome();
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        StateChanged += (_, _) =>
        {
            UpdateMaximizedChrome();
            if (WindowState == WindowState.Minimized)
            {
                if (!_hasRenderedVisibleFrame)
                    FlickStartupTrace.StartedHidden();
                PrepareWindowForBackground();
                ClearValue(BackgroundProperty);
                // Minimize to tray is a user preference, not only a
                // launch-time flag. Capture continues safely in the tray.
                if (_vm.Settings.StartMinimizedToTray)
                {
                    Hide();
                    _backgroundReplayContext = true;
                    _ = ApplyBackgroundReplayIntentAsync();
                }
            }
            else
            {
                if (!_hasRenderedVisibleFrame && IsVisible)
                    FlickStartupTrace.BeginVisibleWindow();
                if (_content == ShellContent.Editor)
                    EditorPanel.RestorePosterAfterShow();
                if (IsVisible && IsLoaded)
                    ScheduleVisibleBackdropAndChrome();
            }
        };
        SourceInitialized += (_, _) =>
        {
            HookCaptionHitTest();
            // Keep the solid opaque Canvas background and defer SWP_FRAMECHANGED / Mica until
            // the window is actually visible and Loaded so initial composition never races blank.
            _ = FlickBackdropService.TryApplyDarkTitleBar(this, suppressNativeCaptionChrome: false);
        };
        InitializeWorkspacePresentation();
    }

    internal bool ShouldLaunchInTray =>
        _vm.Settings.StartMinimizedToTray ||
        Environment.GetCommandLineArgs().Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

    internal async void StartHiddenInTray()
    {
        if (_runtimeInitialized || _isRealClosing || _quitInProgress) return;
        _runtimeInitialized = true;
        _backgroundReplayContext = true;
        try
        {
            FlickStartupTrace.StartedHidden();
            PrepareWindowForBackground();
            ClearValue(BackgroundProperty);
            UpdateBackgroundWorkVisibility();
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            await InitializeRuntimeCoreAsync(hwnd);
            if (!_isRealClosing && !_quitInProgress)
                HiddenTrayStartupCompleted?.Invoke();
        }
        catch (Exception error)
        {
            HandleRuntimeInitializationError(error);
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var arguments = Environment.GetCommandLineArgs();
        bool launchInTray = _vm.Settings.StartMinimizedToTray || arguments.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (_runtimeInitialized)
        {
            // A window launched hidden in the tray reaches Loaded on its first visible Show().
            if (IsVisible && WindowState != WindowState.Minimized)
                ScheduleVisibleBackdropAndChrome();
            return;
        }
        _runtimeInitialized = true;
        _backgroundReplayContext = launchInTray || arguments.Any(a =>
            a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
        try
        {
            // Loaded runs before the first frame. A visible launch paints first, so nothing below
            // (shortcuts, tray, optional modules, source discovery) can hold the window blank.
            if (!launchInTray)
            {
                if (IsVisible && WindowState != WindowState.Minimized)
                    ScheduleVisibleBackdropAndChrome();
                FlickStartupTrace.Step("drawing the first frame");
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                if (_isRealClosing || _quitInProgress) return;
            }

            var hwnd = new WindowInteropHelper(this).Handle;
            if (launchInTray)
            {
                FlickStartupTrace.StartedHidden();
                PrepareWindowForBackground();
                ClearValue(BackgroundProperty);
                Hide();
                UpdateBackgroundWorkVisibility();
            }

            await InitializeRuntimeCoreAsync(hwnd);
            if (launchInTray && !_isRealClosing && !_quitInProgress)
                HiddenTrayStartupCompleted?.Invoke();
        }
        catch (Exception error)
        {
            HandleRuntimeInitializationError(error);
        }
    }

    private void ScheduleVisibleBackdropAndChrome()
    {
        if (_backdropRefreshQueued || _isRealClosing || _quitInProgress || Dispatcher.HasShutdownStarted) return;
        _backdropRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _backdropRefreshQueued = false;
            ApplyVisibleBackdropAndChrome();
        }));
    }

    private void ApplyVisibleBackdropAndChrome()
    {
        if (_isRealClosing || _quitInProgress || Dispatcher.HasShutdownStarted) return;
        if (!IsVisible || WindowState == WindowState.Minimized || !IsLoaded)
        {
            ClearValue(BackgroundProperty);
            return;
        }

        _ = FlickBackdropService.TryApplyDarkTitleBar(this);
        if (!FlickBackdropService.IsSafeDisplayActive && FlickBackdropService.TryApplyMica(this))
            Background = Brushes.Transparent;
        else
            ClearValue(BackgroundProperty);
        InvalidateVisual();
    }

    private async System.Threading.Tasks.Task InitializeRuntimeCoreAsync(IntPtr hwnd)
    {
        FlickStartupTrace.Step("registering shortcuts");
        _hotkeyManager.Initialize(hwnd);

        // Register default shortcuts
        RegisterHotkeys();

        // Setup Tray Icon
        FlickStartupTrace.Step("creating the tray icon");
        SetupSystemTray();
        // Settings -> Features: start only the modules the user turned on.
        FlickStartupTrace.Step("starting optional features");
        ApplyFeatureModules();

        // Initialize targets
        // Recovered or repaired settings now raise a banner (VM startup checks), not a status line.
        FlickStartupTrace.Step("finding capture sources");
        await _vm.InitializeAsync();
        if (_isRealClosing || _quitInProgress) return;

        FlickStartupTrace.Step("starting background replay");
        await ApplyBackgroundReplayIntentAsync();
        if (_vm.Settings.StartWithWindows)
        {
            var startup = WindowsStartupRegistration.ReadStatus(_vm.Settings.StartMinimizedToTray);
            if (startup.State != WindowsStartupRegistrationState.Registered)
                _vm.StatusDetails = startup.Message;
        }
        FlickStartupTrace.Step("ready");
    }

    private void HandleRuntimeInitializationError(Exception error)
    {
        FlickLog.Error("Startup", error);
        _vm.BannerService.Post(App.RecoveredErrorBannerKey, BannerKind.Danger,
            "Something went wrong while starting Flick. Check the log for details.", "Open log", FlickLog.Open);
    }

    public const string SafeDisplayBannerKey = "safe-display";
    public const string SoftwareFallbackBannerKey = "software-fallback";

    private void OnFirstContentRendered(object? sender, EventArgs e)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        ContentRendered -= OnFirstContentRendered;
        _hasRenderedVisibleFrame = true;
        FlickStartupTrace.FirstFrame();
        FirstVisibleFrameRendered?.Invoke();
        if (!FlickBackdropService.SafeDisplay) return;
        _vm.BannerService.Post(SafeDisplayBannerKey, BannerKind.Info,
            "Flick is using safe display (no glass effect) because its window didn't draw last time.",
            "Use normal display", () =>
            {
                FlickStartupTrace.DrawGuard?.ClearSafeDisplay();
                _vm.StatusDetails = "Normal display returns the next time Flick starts.";
            });
    }

    private void InitializeWorkspacePresentation()
    {
        // Presentation observes the model before asynchronous startup.
        // This subscribes UI only; discovery, hotkeys, tray and replay stay in Loaded.
        _vm.PropertyChanged += WorkspacePresentationChanged;
        UpdateStatusBadgeColor();
        PresentFirstRun();
        ShowContent(ShellContent.Shelf);
        UpdateResponsiveTitleBar();
        UpdateSearchHint();
    }

    private void WorkspacePresentationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (Dispatcher.CheckAccess())
        {
            ApplyWorkspacePresentationChange(args.PropertyName);
            return;
        }
        // Bindings marshal model notifications themselves; this manual view
        // observer must do the same after asynchronous worker completion.
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind,
                new Action(() => ApplyWorkspacePresentationChange(args.PropertyName)));
    }

    private void ApplyWorkspacePresentationChange(string? propertyName)
    {
        if (_isRealClosing || Dispatcher.HasShutdownStarted) return;
        if (propertyName is nameof(MainViewModel.CaptureStatus) or nameof(MainViewModel.HealthStatusText)
            or nameof(MainViewModel.IsRecordingDiagnosticRunning) or nameof(MainViewModel.CanControlReplay)
            or nameof(MainViewModel.ActiveReplayDurationSeconds) or nameof(MainViewModel.IsAutomaticGameCapture)
            or nameof(MainViewModel.GameDetectionStatus) or nameof(MainViewModel.CaptureStateText)
            or nameof(MainViewModel.CaptureStateTone) or nameof(MainViewModel.CaptureStateDetail)
            or nameof(MainViewModel.BufferedDurationText) or nameof(MainViewModel.IsArmed)
            or nameof(MainViewModel.SoftwareFallbackWarning))
        {
            UpdateStatusBadgeColor();
            UpdateSoftwareFallbackBanner();
            if (_shelf.ShowFirstRun) PresentFirstRun();
        }
        else if (propertyName is nameof(MainViewModel.ResourceStatsVisible) or nameof(MainViewModel.ResourceStatsText))
        {
            UpdateResponsiveTitleBar();
        }
        else if (propertyName is nameof(MainViewModel.SelectedTarget) or nameof(MainViewModel.Settings)
                 or nameof(MainViewModel.CaptureSourceCaption))
        {
            PresentFirstRun();
        }
        else if (propertyName == nameof(MainViewModel.SearchQuery))
        {
            UpdateSearchHint();
        }
        else if (propertyName == nameof(MainViewModel.SelectedClip) && _vm.SelectedClip == null && _content == ShellContent.Editor &&
                 !EditorPanel.IsRewind)
        {
            ShowShelf(); // The clip under the editor was removed or unlinked.
        }
    }

    private void UpdateSoftwareFallbackBanner()
    {
        var health = _vm.RecordingHealth;
        bool activeSoftwareFallback = !string.IsNullOrWhiteSpace(_vm.SoftwareFallbackWarning) &&
            _vm.CaptureStatus is "Starting" or "Buffering" or "Armed" or "Paused";
        if (!activeSoftwareFallback)
        {
            if (_vm.CaptureStatus is "Off" or "Faulted" || health.Profile?.UsesSoftwareEncoding == false)
                _vm.BannerService.Remove(SoftwareFallbackBannerKey);
            return;
        }
        Guid sessionId = health.SessionId;
        if (sessionId != Guid.Empty && sessionId == _softwareFallbackNotifiedSession) return;
        if (sessionId == Guid.Empty && _vm.BannerService.Contains(SoftwareFallbackBannerKey)) return;
        _softwareFallbackNotifiedSession = sessionId;
        _vm.BannerService.Post(SoftwareFallbackBannerKey, BannerKind.Info,
            "No hardware GPU encoder was available, so Flick fell back to CPU compatibility mode (720p · 30 FPS max).",
            "Recording settings", () => OnSettingsPageRequested("Recording"));
    }

    private async System.Threading.Tasks.Task ApplyBackgroundReplayIntentAsync(bool resetAttempt = false)
    {
        try
        {
            await _vm.ApplyBackgroundReplayPreferencesAsync(_vm.Settings.KeepReplayReadyInBackground &&
                (_backgroundReplayContext || _vm.Settings.StartMinimizedToTray), resetAttempt);
        }
        catch (Exception)
        {
            _vm.StatusDetails = "Automatic replay couldn't start. Choose a source or check recording health.";
        }
        UpdateStatusBadgeColor();
    }

    internal void ActivateFromSecondInstance()
    {
        if (!_quitInProgress && !_isRealClosing && !_updateInstallInProgress)
            ShowAndRestoreWindow();
    }

    private void RegisterHotkeys()
    {
        string? oldToggle = _hotkeyManager.RegisteredToggleHotkey;
        string? oldSave = _hotkeyManager.RegisteredSaveHotkey;
        string requestedToggle = _vm.Settings.CaptureToggleHotkey, requestedSave = _vm.Settings.SaveReplayHotkey;
        var failures = new System.Collections.Generic.List<HotkeyRegistrationFailure>();
        // Release the optional chords first so a chord moved between shortcuts is free.
        _hotkeyManager.ConfigureExtras(null, null, null);
        if (!_hotkeyManager.TryConfigure(requestedToggle, requestedSave, out string error))
        {
            // Never fail silently, never block with a dialog: each lost chord gets a
            // banner ("… is used by another app" → Change shortcut) and a Shortcuts error.
            failures.AddRange(MainShortcutFailures(_hotkeyManager.LastFailures, requestedToggle, requestedSave, error));
            if (oldToggle != null && oldSave != null)
                _vm.SettingsService.TryUpdate(settings =>
                {
                    settings.CaptureToggleHotkey = oldToggle;
                    settings.SaveReplayHotkey = oldSave;
                }, out _);
        }
        bool sound = _vm.Settings.SoundModuleEnabled;
        failures.AddRange(_hotkeyManager.ConfigureExtras(_vm.Settings.ExtraSaveHotkeys,
            _vm.Settings.MarkMomentHotkey, _vm.Settings.RewindHotkey,
            sound ? _vm.Settings.MicMuteHotkey : null, sound ? _vm.Settings.SwitchOutputHotkey : null));
        _vm.ReportHotkeyFailures(failures);
        string toggleError = failures.FirstOrDefault(f => f.Action == HotkeyManager.ToggleAction)?.Message
            ?? (_hotkeyManager.RegisteredToggleHotkey == null ? error : "");
        string saveError = failures.FirstOrDefault(f => f.Action == HotkeyManager.SaveAction)?.Message
            ?? (_hotkeyManager.RegisteredSaveHotkey == null ? error : "");
        _vm.ReportHotkeyHealth("Toggle replay", _vm.Settings.CaptureToggleHotkey,
            _hotkeyManager.RegisteredToggleHotkey, toggleError);
        _vm.ReportHotkeyHealth("Save replay", _vm.Settings.SaveReplayHotkey,
            _hotkeyManager.RegisteredSaveHotkey, saveError);
        UpdateStatusBadgeColor();
    }

    private static System.Collections.Generic.IEnumerable<HotkeyRegistrationFailure> MainShortcutFailures(
        System.Collections.Generic.IReadOnlyList<HotkeyRegistrationFailure> reported,
        string toggle, string save, string error)
    {
        if (reported.Count > 0)
        {
            foreach (var failure in reported) yield return failure;
            yield break;
        }
        bool invalid = !HotkeyManager.IsValidHotkey(toggle) || !HotkeyManager.IsValidHotkey(save) ||
            HotkeyManager.AreEquivalentHotkeys(toggle, save);
        if (invalid)
        {
            yield return new(HotkeyManager.SaveAction, save, HotkeyFailureKind.Invalid, error);
            yield break;
        }
        bool toggleFailed = error.Contains($"'{toggle}'", StringComparison.OrdinalIgnoreCase);
        bool saveFailed = error.Contains($"'{save}'", StringComparison.OrdinalIgnoreCase);
        if (toggleFailed)
            yield return new(HotkeyManager.ToggleAction, toggle, HotkeyFailureKind.InUse, $"{toggle} is used by another app.");
        if (saveFailed)
            yield return new(HotkeyManager.SaveAction, save, HotkeyFailureKind.InUse, $"{save} is used by another app.");
        if (!toggleFailed && !saveFailed)
            yield return new(HotkeyManager.ToggleAction, toggle, HotkeyFailureKind.InUse, $"{toggle} is used by another app.");
    }

    private System.Collections.Generic.IEnumerable<HotkeyRegistrationFailure> CurrentHotkeyFailures()
    {
        if (_hotkeyManager.RegisteredToggleHotkey == null && !string.IsNullOrWhiteSpace(_vm.Settings.CaptureToggleHotkey))
            yield return new(HotkeyManager.ToggleAction, _vm.Settings.CaptureToggleHotkey, HotkeyFailureKind.InUse,
                $"{_vm.Settings.CaptureToggleHotkey} is used by another app.");
        if (_hotkeyManager.RegisteredSaveHotkey == null && !string.IsNullOrWhiteSpace(_vm.Settings.SaveReplayHotkey))
            yield return new(HotkeyManager.SaveAction, _vm.Settings.SaveReplayHotkey, HotkeyFailureKind.InUse,
                $"{_vm.Settings.SaveReplayHotkey} is used by another app.");
        foreach (var failure in _hotkeyManager.ExtraFailures) yield return failure;
    }

    // ---- Banners (spec 5.6) ----

    private void BannerStrip_ActionClicked(BannerItem banner) => _vm.BannerService.Invoke(banner.Key);
    private void BannerStrip_DismissClicked(BannerItem banner) => _vm.BannerService.Dismiss(banner.Key);

    private void OnSettingsPageRequested(string? category)
    {
        if (_quitInProgress || _isRealClosing || _updateInstallInProgress) return;
        ShowAndRestoreWindow();
        OpenSettings(category);
    }

    private void OnMomentMarked()
    {
        // A soft tick, only when the save sound is on (spec 7: mark moment).
        if (_vm.Settings.PlayClipSavedSound)
            try { _notificationService.PlayMarkTick(); } catch { }
    }

    private void BtnRecordingHealth_Click(object sender, RoutedEventArgs e)
    {
        RecordingHealthPanel.Visibility = Visibility.Visible;
        BtnCloseRecordingHealth.Focus();
        _ = _vm.RefreshDiagnosticsStatusAsync();
    }

    private async void BtnExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanExportDiagnostics) return;
        var dialog = new Microsoft.Win32.SaveFileDialog {
            Title = "Export Flick diagnostics", Filter = "ZIP archive (*.zip)|*.zip",
            DefaultExt = ".zip", AddExtension = true, OverwritePrompt = true,
            FileName = "Flick-diagnostics-" + DateTime.Now.ToString("yyyy-MM-dd-HHmmss") + ".zip"
        };
        if (dialog.ShowDialog(this) == true)
            await _vm.ExportDiagnosticsAsync(dialog.FileName);
    }

    private async void BtnRunRecordingDiagnostic_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRecordingDiagnosticRunning) { _vm.CancelRecordingDiagnostic(); return; }
        var plan = _vm.CreateRecordingDiagnosticPlan(ChkDiagnosticAudio.IsChecked == true);
        if (plan == null) return;
        if (FlickDialog.Show(plan.ConsentSummary, "Run recording test?", MessageBoxButton.YesNo,
            MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await _vm.RunRecordingDiagnosticAsync(plan, plan.PlanId);
    }

    private void BtnCloseRecordingHealth_Click(object sender, RoutedEventArgs e)
    {
        RecordingHealthPanel.Visibility = Visibility.Collapsed;
        StatusPill.BtnPillToggle.Focus();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);

    private System.Drawing.Icon CreateTrayIcon()
    {
        try { return CreateTrayIconCore(); }
        catch { return System.Drawing.SystemIcons.Application; }
    }

    private System.Drawing.Icon CreateTrayIconCore() => CreateTrayIconCore(TrayIconState.On, badge: false);

    /// <summary>
    /// Renders the round logo for a tray state: greyscale when off, normal colour with
    /// a small red dot while replay runs, or normal colour with an amber badge on a fault.
    /// Called once per state; the icons are cached for the window's lifetime.
    /// </summary>
    private System.Drawing.Icon CreateTrayIconCore(TrayIconState state, bool badge = true)
    {
        var asset = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Flick;component/Assets/Brand/FlickLogo.png"));
        if (asset == null) throw new IOException("The embedded Flick brand artwork was not found.");
        using var stream = asset.Stream;
        using var source = new System.Drawing.Bitmap(stream);
        // Match the shared WPF/ICO viewport using the approved full-canvas
        // artwork; its placement replaces the old bitmap's optical offset.
        const int size = 128;
        using var bitmap = new System.Drawing.Bitmap(size, size,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        using (var clip = new System.Drawing.Drawing2D.GraphicsPath())
        using (var canvas = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 0, 0, 0)))
        using (var attributes = new System.Drawing.Imaging.ImageAttributes())
        {
            graphics.Clear(System.Drawing.Color.Transparent);
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            var viewport = new System.Drawing.RectangleF(0, 0, size, size);
            graphics.FillEllipse(canvas, viewport);
            clip.AddEllipse(viewport);
            graphics.SetClip(clip);
            if (state == TrayIconState.Off)
            {
                // Luminance greyscale, slightly dimmed so "off" reads at a glance.
                attributes.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix(new[]
                {
                    new[] { .25f, .25f, .25f, 0f, 0f },
                    new[] { .5f, .5f, .5f, 0f, 0f },
                    new[] { .1f, .1f, .1f, 0f, 0f },
                    new[] { 0f, 0f, 0f, 1f, 0f },
                    new[] { 0f, 0f, 0f, 0f, 1f }
                }));
                graphics.DrawImage(source, System.Drawing.Rectangle.Round(viewport), 0, 0, source.Width, source.Height,
                    System.Drawing.GraphicsUnit.Pixel, attributes);
            }
            else graphics.DrawImage(source, viewport);
            graphics.ResetClip();
            if (badge && state != TrayIconState.Off)
            {
                // Large enough to survive the 16 px tray downscale; a dark ring separates it from the logo.
                var dot = state == TrayIconState.Fault
                    ? new System.Drawing.RectangleF(size * .50f, size * .50f, size * .48f, size * .48f)
                    : new System.Drawing.RectangleF(size * .56f, size * .56f, size * .42f, size * .42f);
                using var ring = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 18, 12, 24));
                using var fill = new System.Drawing.SolidBrush(state == TrayIconState.Fault
                    ? System.Drawing.Color.FromArgb(255, 245, 166, 35)
                    : System.Drawing.Color.FromArgb(255, 232, 52, 64));
                graphics.FillEllipse(ring, dot);
                dot.Inflate(-size * .05f, -size * .05f);
                graphics.FillEllipse(fill, dot);
                if (state == TrayIconState.Fault)
                {
                    using var mark = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 18, 12, 24));
                    float cx = dot.X + dot.Width / 2, w = dot.Width * .16f;
                    graphics.FillRectangle(mark, cx - w / 2, dot.Y + dot.Height * .2f, w, dot.Height * .38f);
                    graphics.FillEllipse(mark, cx - w / 2, dot.Y + dot.Height * .66f, w, w);
                }
            }
        }
        IntPtr native = bitmap.GetHicon();
        try
        {
            var copy = (System.Drawing.Icon)System.Drawing.Icon.FromHandle(native).Clone();
            _ownsTrayBrandIcon = true;
            return copy;
        }
        finally { _ = DestroyIcon(native); }
    }

    private System.Drawing.Icon TrayIconFor(TrayIconState state)
    {
        if (_trayStateIcons.TryGetValue(state, out var cached)) return cached;
        System.Drawing.Icon icon;
        try { icon = CreateTrayIconCore(state); }
        catch { return _trayBrandIcon ?? System.Drawing.SystemIcons.Application; }
        _trayStateIcons[state] = icon;
        return icon;
    }

    private void UpdateTrayIconState(string captureStatus)
    {
        if (_notifyIcon == null) return;
        var state = TrayIconRules.For(captureStatus);
        if (_trayIconState == state) return; // Only on a state change, never per tick.
        _trayIconState = state;
        _notifyIcon.Icon = TrayIconFor(state);
    }

    private void SetupSystemTray()
    {
        if (_notifyIcon != null) return;
        _trayBrandIcon = CreateTrayIcon();
        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _trayBrandIcon,
            Text = "Flick — Replay Off",
            Visible = true
        };

        _notifyIcon.ContextMenuStrip = CreateTrayMenu();
        _notifyIcon.DoubleClick += (sender, args) =>
            _ = Dispatcher.BeginInvoke(new Action(() => { CloseSoundPanel(); ShowAndRestoreWindow(); }));
        _notifyIcon.MouseClick += (sender, args) =>
        {
            if (args.Button == System.Windows.Forms.MouseButtons.Left)
                _ = Dispatcher.BeginInvoke(new Action(OnTrayIconClicked));
        };
        UpdateStatusBadgeColor(); // Initialize tray/menu from the same presentation as the capture bar.
    }

    private System.Windows.Forms.ContextMenuStrip CreateTrayMenu()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open Flick", null, (sender, args) =>
            _ = Dispatcher.BeginInvoke(new Action(ShowAndRestoreWindow)));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

        _trayReplayItem = new System.Windows.Forms.ToolStripMenuItem("Start replay");
        _trayReplayItem.Click += (sender, args) =>
            _ = Dispatcher.BeginInvoke(new Action(async () => { await RouteReplayControlAsync(DiagnosticControlOrigin.SystemTray, save: false); }));
        menu.Items.Add(_trayReplayItem);

        _traySaveItem = new System.Windows.Forms.ToolStripMenuItem("Save last 30 seconds")
        {
            Enabled = false
        };
        _traySaveItem.Click += (sender, args) =>
            _ = Dispatcher.BeginInvoke(new Action(async () => { await RouteReplayControlAsync(DiagnosticControlOrigin.SystemTray, save: true); }));
        menu.Items.Add(_traySaveItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

        menu.Items.Add("Settings", null, (sender, args) =>
            _ = Dispatcher.BeginInvoke(new Action(() => { ShowAndRestoreWindow(); OpenSettings(); })));
        menu.Items.Add("Quit Flick", null, (sender, args) =>
            _ = Dispatcher.BeginInvoke(new Action(RealQuit)));

        UpdateStatusBadgeColor();
        return menu;
    }

    private void OnClipSavedConfirmed(ClipMetadata clip)
    {
        if (_isRealClosing) return;
        // Only the verified, indexed file produces a success indication.
        try
        {
            // Spec 5.5: "Clip saved", "{Game} · m:ss", Copy for Discord (primary) and Open.
            _notificationService.NotifyClipSaved(clip.GameName, clip.DurationSeconds,
                _vm.Settings.ShowClipSavedOverlay, _vm.Settings.PlayClipSavedSound,
                _vm.Settings.ClipSavedSoundTone, _vm.Settings.ClipSavedSoundPath,
                copy: () => _vm.ShareService.CopyForDiscordAsync(clip, _vm.TargetSizeMb),
                open: () => OpenClipFromToast(clip));
        }
        catch (Exception)
        {
            // Nonessential overlays must never break capture or file persistence.
            if (_vm.Settings.ShowClipSavedOverlay)
                _notifyIcon?.ShowBalloonTip(1800, "Clip saved",
                    NotificationWaveRules.DurationText(clip.DurationSeconds),
                    System.Windows.Forms.ToolTipIcon.Info);
        }
    }

    /// <summary>"Open" on the clip-saved toast: that click is the user's request to bring Flick forward.</summary>
    private void OpenClipFromToast(ClipMetadata clip)
    {
        if (_quitInProgress || _isRealClosing || _updateInstallInProgress) return;
        ShowAndRestoreWindow();
        var current = _vm.AllClips.FirstOrDefault(candidate => candidate.Id == clip.Id) ?? clip;
        if (!ReferenceEquals(_vm.SelectedClip, current)) _vm.SelectedClip = current;
        if (ReferenceEquals(_vm.SelectedClip, current)) ShowEditor(ShelfOpenTarget.Editor);
    }

    private void OnReplaySaveFailed(string reason)
    {
        if (_isRealClosing) return;
        try
        {
            _notificationService.NotifySaveFailed(reason, _vm.Settings.FailureSoundEnabled);
        }
        catch
        {
            // Real failure remains visible in the application's status bar.
        }
    }

    private void UpdateStatusBadgeColor()
    {
        string status = _vm.CaptureStatus;
        bool ready = status == "Armed" && _vm.IsArmed;
        bool active = status is "Armed" or "Buffering" or "Paused";
        bool transitional = status == "Starting" || status == "Stopping";
        bool testing = _vm.IsRecordingDiagnosticRunning;

        string text = testing ? "Testing recording" : _vm.CaptureStateText;
        string tone = testing ? "Warning" : _vm.CaptureStateTone;
        bool canToggle = (!testing && status == "Starting") || (!transitional && _vm.CanControlReplay);
        string toggleHint = (active || transitional ? "Click to stop replay" : "Click to start replay") +
                            $" ({_vm.Settings.CaptureToggleHotkey})";
        string detail = _vm.CaptureStateDetail;
        if (_vm.ResourceStatsVisible && !string.IsNullOrWhiteSpace(_vm.ResourceStatsText) && TxtResourceStats.Visibility != Visibility.Visible)
            detail += "\n" + _vm.ResourceStatsText;
        if (!string.IsNullOrWhiteSpace(_vm.SoftwareFallbackWarning)) detail += "\n" + _vm.SoftwareFallbackWarning;
        StatusPill.Present(text,
            tone,
            testing ? "" : ShellPresentation.ReplayLengthCaption(status, _vm.ActiveReplayDurationSeconds),
            detail, toggleHint, canToggle);

        var health = _vm.RecordingHealth;
        BufferBand.Progress = ShellPresentation.BufferFill(status, health.BufferedSeconds, health.MaximumBufferSeconds);

        // Spec 5.1: Save clip is the primary action, disabled with "Start replay first" while off.
        // A buffering encoder is not yet guaranteed to hold a decodable replay.
        BtnSaveReplay.IsEnabled = ready && !testing;
        BtnSaveReplay.ToolTip = active || transitional
            ? (ready ? $"Save the last {_vm.ActiveReplayDurationSeconds} seconds ({_vm.Settings.SaveReplayHotkey})"
                : status == "Paused" ? "Replay is paused while the game is minimized or hidden"
                : "The replay is still building")
            : "Start replay first";
        BtnRewind.Visibility = status is "Armed" or "Buffering" ? Visibility.Visible : Visibility.Collapsed;
        MenuToggleReplay.Header = active || transitional ? "Stop replay" : "Start replay";
        MenuToggleReplay.IsEnabled = canToggle;

        string saveLabel = WorkspaceLayoutRules.SaveActionLabel(_vm.ActiveReplayDurationSeconds, compact: false);
        if (_trayReplayItem != null)
        {
            _trayReplayItem.Text = active || transitional ? "Stop replay" : "Start replay";
            _trayReplayItem.Enabled = canToggle;
        }
        if (_traySaveItem != null)
        {
            _traySaveItem.Text = saveLabel;
            _traySaveItem.Enabled = ready && !testing;
        }
        UpdateTrayIconState(status);
        UpdateMeters();
        _settingsPage?.OnCaptureStateChanged();
        if (_notifyIcon != null)
        {
            string tooltip = $"Flick — {text}";
            // NotifyIcon rejects over 63 characters. Error text must never
            // crash the dashboard while it updates the tray's truthful state.
            tooltip = tooltip.Length <= 63 ? tooltip : tooltip[..62] + "…";
            if (tooltip != _trayText) { _trayText = tooltip; _notifyIcon.Text = tooltip; }
        }
    }

    // ---- Lightweight while hidden (spec 6.1) ----

    private readonly DispatcherTimer _idleWorkTimer;

    /// <summary>
    /// Visible and not minimized: share and sprite work may run (only when idle), the poll
    /// runs every second and the 5 s idle check ticks. Hidden or minimized: everything pauses,
    /// the player and decoded stills are released and the status poll drops to 5 s.
    /// </summary>
    private void UpdateBackgroundWorkVisibility()
    {
        bool present = IsVisible && WindowState != WindowState.Minimized && !_isRealClosing;
        if (present == _windowPresent && present == _backgroundWorkRunning) return;
        _windowPresent = present;
        _backgroundWorkRunning = present;
        _vm.SetWindowPresence(present);
        if (present)
        {
            _vm.ShareService.Resume();
            _sprites.Resume();
            _shelf.OnWindowShown();
            _idleWorkTimer.Start();
            _settingsPage?.SetWindowVisible(true);
            UpdateMeters();
            if (_content == ShellContent.Editor) EditorPanel.RestorePosterAfterShow();
            EditorPanel.OnWindowShown();
            if (_pendingRewind != null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(OpenPendingRewind));
        }
        else
        {
            _vm.ShareService.Pause();
            _sprites.Pause();
            _sprites.ClearCache();
            _idleWorkTimer.Stop();
            _settingsPage?.SetWindowVisible(false); // Settings pages stop meters, measurements and key recording.
            UpdateMeters(); // Off while hidden: the helper stops sending levels.
            _shelf.OnWindowHidden();
            ShelfPanel.CloseQuickLook();
            EditorPanel.CancelPendingPreview();
            EditorPanel.SuspendPlayback(clearSource: true);
            EditorPanel.ReleasePosterWhileHidden();
            EditorPanel.OnWindowHidden();
        }
    }

    // ---- Pill meters (spec 5.1): live game/mic levels only while visible and replay is on ----

    private bool _metersOn;
    private int? _metersHostPid;
    private float _pendingGameDb = float.NegativeInfinity, _pendingMicDb = float.NegativeInfinity, _pendingSystemDb = float.NegativeInfinity;
    private int _levelsQueued;

    /// <summary>
    /// Asks the helper for 10 Hz levels only while the window is on screen and replay runs;
    /// turns them off when hidden or when replay stops. A restarted helper is asked again.
    /// </summary>
    private void UpdateMeters()
    {
        // One helper switch, two viewers (the pill and Settings → Audio): the reasons set
        // keeps either from turning the other's levels off.
        bool want = !_isRealClosing && _meterDemand.ShouldEnable(_backgroundWorkRunning, _vm.CaptureStatus,
            _vm.IsRecordingDiagnosticRunning);
        int? host = want ? _vm.CaptureHost.HostProcessId : null;
        StatusPill.ShowMeters(want && _meterDemand.Has(MeterDemand.Pill));
        if (want == _metersOn && host == _metersHostPid) return;
        bool wasOn = _metersOn;
        _metersOn = want;
        _metersHostPid = host;
        if (want || wasOn) _ = SetMetersAsync(want);
    }

    private async System.Threading.Tasks.Task SetMetersAsync(bool enabled)
    {
        try { await _vm.CaptureHost.SetMetersAsync(enabled); }
        catch (Exception error) { FlickLog.Write("Meters", "Couldn't switch level meters: " + error.Message); }
    }

    /// <summary>
    /// IPC thread. Keeps only the latest levels and queues at most one UI update, so a busy
    /// dispatcher never builds a backlog of meter frames.
    /// </summary>
    private void OnLevelsReceived(float gameDb, float micDb, float systemDb)
    {
        Volatile.Write(ref _pendingGameDb, gameDb);
        Volatile.Write(ref _pendingMicDb, micDb);
        Volatile.Write(ref _pendingSystemDb, systemDb);
        if (Interlocked.Exchange(ref _levelsQueued, 1) == 1 || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyLevels));
    }

    private void ApplyLevels()
    {
        Interlocked.Exchange(ref _levelsQueued, 0);
        if (!_metersOn || _isRealClosing) return;
        StatusPill.SetLevels(Volatile.Read(ref _pendingGameDb), Volatile.Read(ref _pendingMicDb));
        _settingsPage?.SetLevels(Volatile.Read(ref _pendingGameDb), Volatile.Read(ref _pendingMicDb), Volatile.Read(ref _pendingSystemDb));
    }

    /// <summary>Idle sprite generation: evaluated every 5 s while the window is on screen.</summary>
    private void OnIdleWorkTick() => CheckIdleWork(force: false);

    private void CheckIdleWork(bool force)
    {
        if (!_backgroundWorkRunning || _isRealClosing) return;
        _sprites.OnIdleCheck(_vm.IsReplayActive, appBusy: _vm.IsExporting || _vm.IsImporting ||
            _vm.IsReplaySavePending || _vm.IsBackgroundWorkActive ||
            _vm.IsRecordingDiagnosticRunning || _vm.ShareService.IsBackgroundPreparing || _quitInProgress || _updateInstallInProgress,
            force);
    }

    private void PrepareWindowForBackground()
    {
        // Hidden settings must never keep global shortcuts suspended or keep
        // interpreting the next key as a replacement chord when reopened.
        _settingsPage?.CancelShortcutEditingForHide();
        _hotkeyManager.IsShortcutEditing = false;
        Keyboard.ClearFocus();
        FocusManager.SetFocusedElement(this, null);
        EditorPanel.SuspendPlayback(clearSource: true);
        EditorPanel.ReleasePosterWhileHidden();
    }

    private async System.Threading.Tasks.Task RouteReplayControlAsync(DiagnosticControlOrigin origin, bool save, int trimToLastSeconds = 0)
    {
        // Only a dialog the user can see blocks replay control (spec 7 App #1).
        if (_updateInstallInProgress || _quitInProgress || _isRealClosing || FlickDialog.BlocksHotkeys || _vm.IsRecordingDiagnosticRunning) return;
        if (save) await _vm.SaveReplayAsync(origin, trimToLastSeconds);
        else await _vm.ToggleCaptureAsync(origin);
    }

    private void ShowAndRestoreWindow()
    {
        if (_quitInProgress || _isRealClosing || _updateInstallInProgress) return;
        if (!_hasRenderedVisibleFrame)
        {
            FlickStartupTrace.BeginVisibleWindow();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        UpdateBackgroundWorkVisibility();
        if (_content == ShellContent.Editor)
        {
            EditorPanel.RestorePosterAfterShow();
            if (EditorPanel.Player.Source is null) EditorPanel.ResetPlayerForSelection();
        }
        Activate();
        ScheduleVisibleBackdropAndChrome();
        InvalidateVisual();
    }

    private async void RealQuit()
    {
        if (_quitInProgress || _isRealClosing) return;
        if (!ConfirmDiscardOrganization()) return;
        _quitInProgress = true;
        bool wasEnabled = IsEnabled;
        IsEnabled = false;
        EditorPanel.SuspendPlayback(clearSource: true);
        EditorPanel.CancelBackgroundWork(); // A frame grab stops now.
        _vm.StatusDetails = "Finishing replay saves before quitting...";
        try
        {
            // Whatever waits behind Undo (clips, a discarded Rewind) commits now; a Rewind
            // snapshot nobody opened is deleted too.
            _shelf.DismissSnackbar(commit: true);
            if (_pendingRewind is { } waiting) { _pendingRewind = null; DeleteRewindLater(waiting); }
            // Clips waiting behind Undo are deleted (one worker batch) before quitting, and quit waits for it.
            await _shelf.CommitPendingDeletesAsync();
            if (!await _vm.PrepareToQuitAsync())
            {
                _vm.StatusDetails = "A replay save is still being finalized. Flick stayed open to protect it. Try quitting again after it finishes.";
                return;
            }
            _isRealClosing = true;
            Close();
        }
        catch (Exception error)
        {
            _vm.StatusDetails = "Flick could not finish closing safely: " + error.Message;
        }
        finally
        {
            if (!_isRealClosing)
            {
                IsEnabled = wasEnabled;
                _quitInProgress = false;
            }
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (!_isRealClosing)
        {
            e.Cancel = true;
            if (!_hasRenderedVisibleFrame)
                FlickStartupTrace.StartedHidden();
            PrepareWindowForBackground();
            ClearValue(BackgroundProperty);
            Hide();
            UpdateBackgroundWorkVisibility();
            _backgroundReplayContext = true;
            _ = ApplyBackgroundReplayIntentAsync();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _notifyIcon?.ShowBalloonTip(1800, "Flick",
                    "Still in the tray. Right-click Flick to stop replay or quit.",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            return;
        }

        ContentRendered -= OnFirstContentRendered;
        FirstVisibleFrameRendered = null;
        HiddenTrayStartupCompleted = null;
        UnhookCaptionHitTest();
        _settingsPage?.LeavePage();
        _settingsPage = null;
        DisposeFeatureModules();
        WorkspacePageHost.Content = null;
        _vm.PropertyChanged -= WorkspacePresentationChanged;
        _vm.SettingsService.Changed -= OnSettingsServiceChanged;
        _vm.RewindSnapshotSaved -= OnRewindSnapshotSaved;
        _vm.RewindFailed -= OnRewindFailed;
        _idleWorkTimer.Stop();
        _vm.CaptureHost.LevelsReceived -= OnLevelsReceived;
        EditorPanel.Shutdown();
        _shelf.Dispose();
        _sprites.Dispose();
        _vm.ConfirmTargetReset = null;
        _vm.ConfirmDiscardEditorChanges = null;
        FlickBackdropService.Reset(this);
        _vm.ClipSavedConfirmed -= OnClipSavedConfirmed;
        _vm.ReplaySaveFailed -= OnReplaySaveFailed;
        _notificationService.Dispose();
        _hotkeyManager.Dispose();
        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip?.Dispose();
            _notifyIcon.ContextMenuStrip = null;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        if (_ownsTrayBrandIcon)
            _trayBrandIcon?.Dispose();
        foreach (var icon in _trayStateIcons.Values) icon.Dispose();
        _trayStateIcons.Clear();
        _vm.SettingsPageRequested -= OnSettingsPageRequested;
        _vm.MomentMarked -= OnMomentMarked;
        _vm.Dispose();
    }

    private bool ConfirmSourceReset()
    {
        return LocalClip.App.Services.FlickDialog.Show(
            "Changing the capture source will stop replay and clear the current unsaved buffer. Continue?",
            "Change capture source", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            == MessageBoxResult.Yes;
    }

    private bool ConfirmDiscardOrganization() => !_vm.HasUnsavedOrganization || FlickDialog.Show(
        "Clip details have not been saved. Discard those changes?", "Unsaved clip details",
        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    // ---- Content host: Shelf, Editor, Settings ----

    /// <summary>Shows one of the three content views; the others release what they hold.</summary>
    private void ShowContent(ShellContent content)
    {
        _content = content;
        if (content != ShellContent.Settings) _clipView = content;
        ShelfPanel.Visibility = content == ShellContent.Shelf ? Visibility.Visible : Visibility.Collapsed;
        EditorPanel.Visibility = content == ShellContent.Editor ? Visibility.Visible : Visibility.Collapsed;
        WorkspacePageLayer.Visibility = content == ShellContent.Settings ? Visibility.Visible : Visibility.Collapsed;
        if (content != ShellContent.Editor)
        {
            // The capture host continues; a hidden editor never keeps a decoder open.
            EditorPanel.CancelPendingPreview();
            EditorPanel.SuspendPlayback(clearSource: true);
            EditorPanel.CloseEditorContext();
            EditorPanel.ReleasePosterWhileHidden();
        }
        else
        {
            EditorPanel.RestorePosterAfterShow();
            EditorPanel.ResetPlayerForSelection();
            EditorPanel.ActivatePanel();
        }
        if (content != ShellContent.Shelf) ShelfPanel.CloseQuickLook();
        UpdateWorkspaceNavigation();
    }

    /// <summary>The editor's Delete: back to the shelf, where the card waits behind Undo like a shelf delete.</summary>
    private void DeleteFromEditor(ClipMetadata clip)
    {
        if (_quitInProgress || _isRealClosing) return;
        _shelf.BeginDelete(new[] { clip });
        ShowShelf();
    }

    private void ShowShelf()
    {
        if (_content == ShellContent.Settings) ReturnToClipWorkspace();
        ShowContent(ShellContent.Shelf);
        if (_shelf.PrimaryItem is { } item) ShelfPanel.FocusItem(item);
    }

    /// <summary>Opens the selected clip in the editor (optionally on Details or Share).</summary>
    private void ShowEditor(ShelfOpenTarget target = ShelfOpenTarget.Editor)
    {
        if (_vm.SelectedClip == null) return;
        // From Settings (the toast's Open, a banner): close Settings properly first.
        if (_content == ShellContent.Settings) ReturnToClipWorkspace();
        _shelf.CommitAndCloseUndo();
        ShowContent(ShellContent.Editor);
        if (target == ShelfOpenTarget.Details) EditorPanel.OpenClipDetails();
        else if (target == ShelfOpenTarget.Share) EditorPanel.OpenShareTool();
        else EditorPanel.FocusDefault();
    }

    // ---- Rewind (spec 5.3) ----

    /// <summary>A snapshot that arrived while Flick was hidden or behind another window (R1).</summary>
    private RewindSession? _pendingRewind;
    /// <summary>A discarded snapshot held behind "Rewind discarded" · Undo (R2).</summary>
    private RewindSession? _pendingDiscard;
    /// <summary>Announces a waiting snapshot: the non-activating "Rewind ready" toast. Fixtures replace it.</summary>
    private Action<string, Action> _announceRewind;

    /// <summary>A temp snapshot arrived: probe it, then present it without ever taking focus.</summary>
    private async void OnRewindSnapshotSaved(ReplaySavedInfo info)
    {
        if (_quitInProgress || _isRealClosing || _updateInstallInProgress)
        {
            MainViewModel.DeleteRewindSnapshot(info.FilePath);
            return;
        }
        RewindSession session;
        try
        {
            var clip = await _vm.CreateRewindClipAsync(info);
            session = new RewindSession(info, clip, _vm.PendingRewindTarget);
        }
        catch (Exception error)
        {
            FlickLog.Write("Rewind", "Snapshot couldn't be opened: " + FlickLog.Describe(error));
            OnRewindFailed("Rewind isn't available: the snapshot couldn't be opened.");
            _ = System.Threading.Tasks.Task.Run(() => MainViewModel.DeleteRewindSnapshot(info.FilePath));
            return;
        }
        PresentRewind(session);
    }

    /// <summary>
    /// R1: a Rewind request never steals focus. When Flick is on screen and in the foreground the
    /// editor opens at once. Otherwise the snapshot waits (no player work while hidden) behind a
    /// non-activating "Rewind ready" toast; it opens when the user opens Flick or clicks Open.
    /// A newer snapshot replaces a waiting one, which is deleted.
    /// </summary>
    internal void PresentRewind(RewindSession session)
    {
        if (_quitInProgress || _isRealClosing || _updateInstallInProgress)
        {
            DeleteRewindLater(session);
            return;
        }
        _vm.BannerService.Remove(RewindFailedBannerKey);
        if (_pendingRewind is { } replaced && !SamePath(replaced, session)) DeleteRewindLater(replaced);
        _pendingRewind = null;
        if (IsVisible && WindowState != WindowState.Minimized && IsActive)
        {
            OpenRewindNow(session);
            return;
        }
        _pendingRewind = session;
        _announceRewind(RewindRules.Header(session.Seconds), () =>
        {
            // The click is the user's request to see it: now Flick may come forward.
            ShowAndRestoreWindow();
            OpenPendingRewind();
        });
    }

    /// <summary>Opens the waiting snapshot once Flick is shown or activated (or Open is clicked).</summary>
    internal void OpenPendingRewind()
    {
        var session = _pendingRewind;
        if (session == null || _quitInProgress || _isRealClosing || _updateInstallInProgress) return;
        _pendingRewind = null;
        if (!File.Exists(session.Path)) return;
        OpenRewindNow(session);
    }

    private void OpenRewindNow(RewindSession session)
    {
        _shelf.CommitAndCloseUndo();
        if (_content == ShellContent.Settings) ReturnToClipWorkspace();
        EditorPanel.OpenRewind(session);
        ShowContent(ShellContent.Editor);
        EditorPanel.FocusDefault();
    }

    /// <summary>
    /// R2: Discard, Esc or Back in Rewind (or leaving the editor) holds the snapshot behind
    /// "Rewind discarded" · Undo for 6 s (the shelf snackbar; its timer runs only while visible).
    /// Undo reopens Rewind; any other close deletes the file.
    /// </summary>
    private void OnRewindDiscardRequested(RewindSession session)
    {
        _pendingDiscard = session;
        _shelf.ShowUndoSnackbar("Rewind discarded",
            undo: () =>
            {
                _shelf.DismissSnackbar(commit: false);
                if (!ReferenceEquals(_pendingDiscard, session)) return;
                _pendingDiscard = null;
                if (File.Exists(session.Path) && !_quitInProgress && !_isRealClosing) OpenRewindNow(session);
            },
            commit: () =>
            {
                if (ReferenceEquals(_pendingDiscard, session)) _pendingDiscard = null;
                DeleteRewindLater(session);
            });
    }

    private static bool SamePath(RewindSession a, RewindSession b) =>
        string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);

    private static void DeleteRewindLater(RewindSession session) =>
        _ = System.Threading.Tasks.Task.Run(() => MainViewModel.DeleteRewindSnapshot(session.Path));

    internal const string RewindFailedBannerKey = "rewind-failed";

    /// <summary>Never silent: the reason goes to a banner as well as the status line.</summary>
    private void OnRewindFailed(string message)
    {
        _vm.BannerService.Post(RewindFailedBannerKey, BannerKind.Warning, message);
    }

    private void OnShelfOpenRequested(ShelfCardItem item, ShelfOpenTarget target)
    {
        if (!ReferenceEquals(_vm.SelectedClip, item.Clip)) _vm.SelectedClip = item.Clip;
        if (ReferenceEquals(_vm.SelectedClip, item.Clip)) ShowEditor(target);
    }

    private void ShowWorkspacePage(UserControl page)
    {
        RecordingHealthPanel.Visibility = Visibility.Collapsed;
        WorkspacePageHost.Content = page;
        ShowContent(ShellContent.Settings);
    }

    private void UpdateWorkspaceNavigation()
    {
        BtnNavSettings.Background = _content == ShellContent.Settings
            ? (Brush)FindResource("Flick.Brush.ControlFill")
            : Brushes.Transparent;
    }

    private void ReturnToClipWorkspace()
    {
        _hotkeyManager.IsShortcutEditing = false;
        if (_settingsPage != null)
        {
            var page = _settingsPage;
            _settingsPage = null;
            page.CloseRequested -= CloseSettingsPage;
            page.InstallUpdateRequested -= InstallUpdateAsync;
            page.UninstallRequested -= OnUninstallRequested;
            page.ShortcutEditingChanged -= OnSettingsShortcutEditingChanged;
            page.PreviewNotificationRequested -= OnSettingsPreviewNotificationRequested;
            page.MetersRequested -= OnSettingsMetersRequested;
            page.RecordingHealthRequested -= OnSettingsRecordingHealthRequested;
            page.DiagnosticsRequested -= OnSettingsDiagnosticsRequested;
            page.LeavePage(); // Changes are already applied; this only stops scans, downloads and meters.
            if (_meterDemand.Set(MeterDemand.AudioSettings, false)) UpdateMeters();
            _vm.RefreshConnectedFolders();
        }
        WorkspacePageHost.Content = null; // Do not retain invisible page UI.
        ShowContent(_vm.SelectedClip == null ? ShellContent.Shelf : _clipView);
    }


    /// <summary>"Import folder" opens Settings → Storage, where linked folders now live (spec 5.4).</summary>
    private void OpenLinkedFolders()
    {
        OpenSettings("Storage");
        if (_settingsPage?.CurrentPage is Views.Settings.StoragePage storage) storage.FocusLinkedFolders();
    }

    // ---- First run (spec 5.2, 12) ----

    private void PresentFirstRun()
    {
        var target = _vm.SelectedTarget;
        bool mainDisplay = target == null || target.Type == "Monitor" && target.MonitorIndex == 0;
        string? source = _vm.IsAutomaticGameCapture ? _vm.AutomaticGameSourceText : target?.DisplayName;
        ShelfPanel.FirstRunCard.Present(source, mainDisplay && !_vm.IsAutomaticGameCapture, _vm.Settings.SaveReplayHotkey,
            _vm.Settings.ReplayDurationSeconds, _vm.CanControlReplay, _vm.IsCaptureActive);
        _shelf.RefreshFirstRun();
    }

    /// <summary>
    /// First-run Start replay: confirming the toggle turns on automatic replay for detected
    /// games, setup is marked complete, then replay starts now.
    /// </summary>
    private async void OnFirstRunStart(bool autoStartForGames)
    {
        if (_updateInstallInProgress || _quitInProgress) return;
        if (!_vm.CompleteFirstRun(autoStartForGames)) return;
        _shelf.RefreshFirstRun();
        if (autoStartForGames)
        {
            try { await _vm.ApplyGameDetectionPreferencesAsync(allowResourceRetry: true); }
            catch (Exception error) { _vm.StatusDetails = "Automatic replay couldn't start yet: " + error.Message; }
        }
        if (!_vm.IsCaptureActive) await _vm.ToggleCaptureAsync(DiagnosticControlOrigin.CaptureBar);
    }

    // ---- Title bar ----

    private void StatusPill_ToggleRequested() => BtnToggleCapture_Click(StatusPill, new RoutedEventArgs());
    private void MenuToggleReplay_Click(object sender, RoutedEventArgs e) => BtnToggleCapture_Click(sender, e);
    private void MenuRecordingSettings_Click(object sender, RoutedEventArgs e) => OpenSettings("Recording");

    private void BtnRewind_Click(object sender, RoutedEventArgs e)
    {
        if (!_updateInstallInProgress && !_quitInProgress) _vm.RequestRewind();
    }

    /// <summary>The pill menu lists capture sources and the quality preset fresh each time it opens.</summary>
    private void PillMenu_Opened(object sender, RoutedEventArgs e)
    {
        MenuCaptureSource.Items.Clear();
        if (_vm.IsAutomaticGameCapture)
            MenuCaptureSource.Items.Add(new MenuItem { Header = _vm.AutomaticGameSourceText, IsChecked = true, IsEnabled = false,
                ToolTip = "Automatic game replay. Stop replay to return to your manual capture source." });
        foreach (var target in _vm.Targets)
        {
            var item = new MenuItem
            {
                Header = target.DisplayName, IsCheckable = true, IsChecked = ReferenceEquals(target, _vm.SelectedTarget),
                IsEnabled = _vm.CanChangeCaptureSource && !_vm.IsAutomaticGameCapture, Tag = target,
                ToolTip = string.Equals(target.Type, "Monitor", StringComparison.OrdinalIgnoreCase)
                    ? "Display capture can include notifications." : null
            };
            item.Click += (_, _) => { if (!ReferenceEquals(_vm.SelectedTarget, target)) _vm.SelectedTarget = target; };
            MenuCaptureSource.Items.Add(item);
        }
        if (_vm.Targets.Count == 0)
            MenuCaptureSource.Items.Add(new MenuItem { Header = "No sources found", IsEnabled = false });
        MenuCaptureSource.Items.Add(new Separator());
        var refresh = new MenuItem { Header = "Refresh sources" };
        refresh.Click += BtnRefreshTargets_Click;
        MenuCaptureSource.Items.Add(refresh);
        MenuCaptureSource.ToolTip = null;
        string preset = RecordingProfiles.Identify(_vm.Settings);
        foreach (var item in MenuQuality.Items.OfType<MenuItem>()) item.IsChecked = Equals(item.Tag, preset);
    }

    private void QualityChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string preset }) _vm.ApplyQualityPreset(preset);
    }

    private void ClearClipSearch_Click(object sender, RoutedEventArgs args)
    {
        // Clear the delayed target as well as the model so a pending search
        // cannot restore the old query after the user chooses Clear.
        TxtClipSearch.SetCurrentValue(TextBox.TextProperty, "");
        TxtClipSearch.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        _vm.ClearLibrarySearch();
        TxtClipSearch.Focus();
    }

    private void Search_FocusChanged(object sender, KeyboardFocusChangedEventArgs e) => UpdateSearchHint();

    private void UpdateSearchHint() =>
        SearchShortcutHint.Visibility = TxtClipSearch.IsKeyboardFocusWithin || !string.IsNullOrEmpty(TxtClipSearch.Text) || _vm.LibraryHasSearch
            ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Narrow windows drop the brand label and the resource caption before the search shrinks.</summary>
    private void UpdateResponsiveTitleBar()
    {
        double width = ActualWidth > 0 ? ActualWidth : Width;
        bool showBrandText = width >= 900;
        TxtBrand.Visibility = showBrandText ? Visibility.Visible : Visibility.Collapsed;
        Brand.MinWidth = showBrandText ? 92 : 0;
        Brand.Margin = showBrandText ? new Thickness(14, 0, 12, 0) : new Thickness(12, 0, 8, 0);
        if (_shelf.ShowFirstRun)
        {
            SearchColumn.MinWidth = 0;
            SearchColumn.Width = new GridLength(0);
        }
        else
        {
            SearchColumn.MinWidth = width >= 820 ? 140 : 100;
            SearchColumn.Width = new GridLength(2, GridUnitType.Star);
        }
        // RAM/CPU (ShowResourceUsage) is a quiet title-bar caption when there is room,
        // otherwise part of the status pill's tooltip.
        bool roomForStats = width >= 1100 && _vm.ResourceStatsVisible;
        var visibility = roomForStats ? Visibility.Visible : Visibility.Collapsed;
        if (TxtResourceStats.Visibility != visibility)
        {
            TxtResourceStats.Visibility = visibility;
            UpdateStatusBadgeColor();
        }
    }

    private async void BtnToggleCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_updateInstallInProgress || _quitInProgress) return;
        await _vm.ToggleCaptureAsync(DiagnosticControlOrigin.CaptureBar);
    }

    private async void BtnSaveReplay_Click(object sender, RoutedEventArgs e)
    {
        if (_updateInstallInProgress || _quitInProgress) return;
        await _vm.SaveReplayAsync(DiagnosticControlOrigin.CaptureBar);
    }

    private async void BtnRefreshTargets_Click(object sender, RoutedEventArgs e)
    {
        await _vm.RefreshTargetsAsync();
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings(string? category = null)
    {
        if (FlickDialog.IsOpen || _updateInstallInProgress || _quitInProgress) return;
        if (_settingsPage != null)
        {
            ShowWorkspacePage(_settingsPage);
            if (category != null) _settingsPage.ShowCategory(category);
            return;
        }
        var settings = new Views.Settings.SettingsView(CreateSettingsContext());
        settings.CloseRequested += CloseSettingsPage;
        settings.InstallUpdateRequested += InstallUpdateAsync;
        settings.UninstallRequested += OnUninstallRequested;
        settings.ShortcutEditingChanged += OnSettingsShortcutEditingChanged;
        settings.PreviewNotificationRequested += OnSettingsPreviewNotificationRequested;
        settings.MetersRequested += OnSettingsMetersRequested;
        settings.RecordingHealthRequested += OnSettingsRecordingHealthRequested;
        settings.DiagnosticsRequested += OnSettingsDiagnosticsRequested;
        _settingsPage = settings;
        settings.SetWindowVisible(_windowPresent);
        ShowWorkspacePage(settings);
        if (category != null) settings.ShowCategory(category);
    }

    private void OnSettingsShortcutEditingChanged(bool editing) => _hotkeyManager.IsShortcutEditing = editing;

    private void OnSettingsPreviewNotificationRequested(bool sound, string tone, string path)
    {
        try { _notificationService.Preview(sound, tone, path); } catch { }
    }

    private void OnSettingsMetersRequested(bool wanted)
    {
        if (_meterDemand.Set(MeterDemand.AudioSettings, wanted)) UpdateMeters();
    }

    private void OnSettingsRecordingHealthRequested() => BtnRecordingHealth_Click(this, new RoutedEventArgs());

    private void OnSettingsDiagnosticsRequested() => BtnExportDiagnostics_Click(this, new RoutedEventArgs());

    /// <summary>What the Settings pages may use: the settings service (the only write path) and the live app.</summary>
    internal Views.Settings.SettingsContext CreateSettingsContext() => new(_vm.SettingsService)
    {
        ViewModel = _vm,
        Storage = _vm.StorageService,
        IsCaptureActive = () => _vm.IsCaptureActive,
        CaptureStatus = () => _vm.IsRecordingDiagnosticRunning ? "Testing" : _vm.CaptureStatus,
        LoadAudioSources = _vm.GetAudioSourcesAsync,
        HotkeyFailures = () => _vm.HotkeyFailures,
        LibraryGames = () => Views.Settings.SettingsContext.GamesOf(_vm.AllClips),
        ClearPreviews = async () =>
        {
            _sprites.ClearCache();
            long freed = await _vm.StorageService.ClearPreviewsAsync();
            _shelf.OnPreviewsCleared(); // Realized cards ask for their strips again (idle-gated).
            return freed;
        },
        CapProtectedClipIds = () => _vm.CapProtectedClipIds(),
        ApplyCapNow = () => _vm.ApplyStorageCapNowAsync(),
        ActiveGameSession = () => _vm.AutomaticGameSession,
        IsGamingModeActive = () => _gaming?.IsActive == true,
        SoundModule = () => _sound,
    };

    /// <summary>
    /// Instant apply (spec 12): the side effects of a settings change, wherever it came from.
    /// Each change is diffed against the last one the app reacted to. Hotkeys re-register,
    /// export and resource preferences refresh, game detection and background replay re-apply,
    /// and turning the microphone off during replay stops it so the device is released.
    /// Everything that only matters when replay starts waits for the next start.
    /// </summary>
    private async void OnSettingsServiceChanged(AppSettings current)
    {
        if (_isRealClosing || Dispatcher.HasShutdownStarted) return;
        var previous = _appliedSettings;
        var effects = SettingsChangeRules.Diff(previous, current);
        _appliedSettings = AppSettingsService.Clone(current);
        if (effects == SettingsEffects.None) return;
        // A fixture window is never loaded: no hotkeys, no helper and no game polling there.
        if (effects.HasFlag(SettingsEffects.Hotkeys) && _runtimeInitialized) RegisterHotkeys();
        if (effects.HasFlag(SettingsEffects.Export))
        {
            if (previous.DiscordTargetSizeMb != current.DiscordTargetSizeMb ||
                !string.Equals(previous.ExportsFolder, current.ExportsFolder, StringComparison.OrdinalIgnoreCase))
            {
                _vm.RefreshExportPreferences();
            }
            if (previous.DiscordTargetSizeMb != current.DiscordTargetSizeMb)
            {
                EditorPanel.UpdateSharePresetSelection();
            }
        }
        if (effects.HasFlag(SettingsEffects.ResourceUsage)) _vm.RefreshResourceUsagePreferences();
        PresentFirstRun();
        UpdateStatusBadgeColor();
        if (!_runtimeInitialized) return;
        if (effects.HasFlag(SettingsEffects.Features)) ApplyFeatureModules();
        if (effects.HasFlag(SettingsEffects.MicrophoneTurnedOff) && _vm.IsCaptureActive)
        {
            // The Audio page asked first; the microphone must not stay open.
            if (!await StopCaptureForMicPrivacyAsync()) return;
        }
        if (effects.HasFlag(SettingsEffects.GameDetection) || effects.HasFlag(SettingsEffects.BackgroundReplay))
        {
            try
            {
                // Never a resource retry from an edit: only an explicit "Try again" passes that.
                if (effects.HasFlag(SettingsEffects.GameDetection))
                    await _vm.ApplyGameDetectionPreferencesAsync();
                if (effects.HasFlag(SettingsEffects.BackgroundReplay))
                    await ApplyBackgroundReplayIntentAsync();
            }
            catch (Exception) { _vm.StatusDetails = "Check recording health to resume replay."; }
            UpdateStatusBadgeColor();
        }
    }

    private bool UpdateRequiresFinishingWork() =>
        _vm.IsCaptureActive || _vm.IsReplaySavePending || _vm.IsImporting || _vm.IsExporting ||
        _vm.IsBackgroundWorkActive || _vm.ShareService.ActiveExportClipIds.Count > 0 ||
        EditorPanel.IsKeepingRewind;

    private async System.Threading.Tasks.Task<string?> InstallUpdateAsync(DownloadedUpdate download, CancellationToken cancellationToken)
    {
        var originatingSettings = _settingsPage;
        if (cancellationToken.IsCancellationRequested || originatingSettings == null ||
            !ReferenceEquals(WorkspacePageHost.Content, originatingSettings))
            return "Open Software Updates again to install the update.";
        if (_updateInstallInProgress) return "An update installation is already being prepared.";
        if (_quitInProgress) return "Flick is already finishing its work before closing.";
        if (!FlickUninstallLauncher.IsInstalled)
            return "This copy is portable. Open Release Notes for a new ZIP, then quit Flick and replace its extracted application folder.";
        if (UpdateRequiresFinishingWork())
            return "Save any replay you want to keep, stop replay yourself, and wait for clip saving, imports, library scans, exports and uploads to finish before installing. Flick will not stop or discard your work for an update.";

        _updateInstallInProgress = true;
        bool wasEnabled = MainInteractionSurface.IsEnabled;
        bool wasEditingShortcut = _hotkeyManager.IsShortcutEditing;
        MainInteractionSurface.IsEnabled = false;
        _hotkeyManager.IsShortcutEditing = true;
        try
        {
            // Native trust verification may contact Windows' revocation service;
            // keep it off the dispatcher and do not let hotkeys start capture meanwhile.
            using var prepared = await FlickUpdateService.PrepareInstallationAsync(download, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_isRealClosing || Dispatcher.HasShutdownStarted) return null;
            if (!ReferenceEquals(_settingsPage, originatingSettings) ||
                !ReferenceEquals(WorkspacePageHost.Content, originatingSettings))
                return "Open Software Updates again to install the update.";
            string warning = prepared.IsUnsignedPreview
                ? $"Install Flick {download.Release.Version}? This preview installer is unsigned. Its download checksum matches this GitHub release, but Windows has not verified its publisher. Smart App Control may block it. Continue only if you trust this release; Flick will not disable or bypass Windows protections. Flick will close and restart after installation."
                : $"Install Flick {download.Release.Version} and restart? Windows verified the installer's signature. Flick will close while the update is installed. Saved clips and preferences are kept.";
            if (FlickDialog.Show(warning, prepared.IsUnsignedPreview ? "Install unsigned preview" : "Install Flick update",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return "Installation cancelled. The downloaded update is ready when you are.";

            // The consent UI pumps dispatcher messages. Recheck live work, the
            // page and installation immediately before launching; never stop capture.
            cancellationToken.ThrowIfCancellationRequested();
            if (_isRealClosing || Dispatcher.HasShutdownStarted) return null;
            if (UpdateRequiresFinishingWork())
                return "New work started while preparing the update. Stop replay and wait for clip saving, imports, library scans, exports and uploads to finish, then try again.";
            if (!ReferenceEquals(_settingsPage, originatingSettings) ||
                !ReferenceEquals(WorkspacePageHost.Content, originatingSettings))
                return "Open Software Updates again to install the update.";
            cancellationToken.ThrowIfCancellationRequested();
            FlickUpdateService.LaunchInstaller(prepared);
            originatingSettings.MarkUpdateInstallerStarted();
            RealQuit(); // Normal tray cleanup and App.OnExit release the single-instance mutex.
            return null;
        }
        catch (OperationCanceledException) { return "Update preparation cancelled."; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or CryptographicException)
        {
            return "The update was not started. " + error.Message;
        }
        finally
        {
            _updateInstallInProgress = false;
            MainInteractionSurface.IsEnabled = wasEnabled;
            _hotkeyManager.IsShortcutEditing = wasEditingShortcut && IsVisible && WindowState != WindowState.Minimized;
        }
    }

    /// <summary>Back to clips. Nothing to save: every change already applied.</summary>
    private void CloseSettingsPage() => ReturnToClipWorkspace();

    /// <summary>About → Uninstall, after the page's confirmation (main's flow).</summary>
    private void OnUninstallRequested()
    {
        ReturnToClipWorkspace();
        if (UpdateRequiresFinishingWork())
        {
            _vm.StatusDetails = "Stop recording and wait for clip saving and background work before uninstalling Flick.";
            return;
        }
        if (FlickUninstallLauncher.TryLaunch(out string error))
            RealQuit();
        else
            LocalClip.App.Services.FlickDialog.Show(this, error, "Uninstall Flick",
                MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private async System.Threading.Tasks.Task<bool> StopCaptureForMicPrivacyAsync()
    {
        try
        {
            if (_vm.IsRecordingDiagnosticRunning || _vm.DiagnosticHelperNeedsRestart)
            {
                _vm.StatusDetails = "Disabling the microphone and stopping the recording test…";
                bool exited = await _vm.CancelRecordingDiagnosticAndWaitAsync();
                _vm.StatusDetails = exited
                    ? "Microphone disabled and recording test stopped. Any produced original was kept."
                    : "Microphone preference is off, but test helper exit was not confirmed. Quit Flick to release its recording resources.";
                return exited;
            }
            await _vm.StopCaptureAsync(DiagnosticControlOrigin.Settings);
            _vm.StatusDetails = "Audio preferences saved.";
            return true;
        }
        catch (Exception ex)
        {
            _vm.StatusDetails = "Couldn't stop the capture worker to release the microphone: " +
                                ex.Message + ". Quit Flick if the input remains active.";
            return false;
        }
    }

    // ---- Keyboard ----

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.System && e.SystemKey == Key.F4 && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            Close();
            e.Handled = true;
            return;
        }
        if (FlickDialog.IsOpen) return;
        if (e.Key == Key.Escape && RecordingHealthPanel.Visibility == Visibility.Visible)
        {
            BtnCloseRecordingHealth_Click(sender, e);
            e.Handled = true;
            return;
        }
        // Keep selection is copying the snapshot: the editor stays until it finishes.
        if (_content == ShellContent.Editor && EditorPanel.IsKeepingRewind &&
            (e.Key == Key.Escape || e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && _content != ShellContent.Settings)
        {
            if (_content == ShellContent.Editor) ShowShelf();
            TxtClipSearch.Focus();
            TxtClipSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && TxtClipSearch.IsKeyboardFocusWithin)
        {
            if (_vm.LibraryHasSearch) ClearClipSearch_Click(sender, e);
            else if (_shelf.PrimaryItem is { } item) ShelfPanel.FocusItem(item);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && TxtClipSearch.IsKeyboardFocusWithin && _content == ShellContent.Shelf)
        {
            var first = _shelf.PrimaryItem ?? _shelf.OrderedItems.FirstOrDefault();
            if (first != null) { _shelf.SelectOnly(first); ShelfPanel.FocusItem(first); }
            e.Handled = true;
            return;
        }
        if (_content == ShellContent.Editor && EditorPanel.HandlePreviewKey(e)) e.Handled = true;
    }
}
