using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using LocalClip.App.Services;
using LocalClip.Core.Diagnostics;
using LocalClip.Core.Ipc;
using LocalClip.Core.Models;
using Xunit;

namespace LocalClip.App.Tests;

public sealed class Preview6StartupAssertions
{
    private const int GwlStyle = -16;
    private const int WsSysMenu = 0x00080000;
    private const int WsThickFrame = 0x00040000;
    private const int WsMaximizeBox = 0x00010000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [Fact]
    public void TryApplyDarkTitleBarCanDeferSysMenuSuppressionUntilWindowSettles()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemParameters.HighContrast) return;

        RunOnSta(() =>
        {
            var window = new Window
            {
                Width = 320,
                Height = 200,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.SingleBorderWindow,
                ResizeMode = ResizeMode.CanResize
            };
            System.Windows.Shell.WindowChrome.SetWindowChrome(
                window,
                new System.Windows.Shell.WindowChrome
                {
                    CaptionHeight = 52,
                    GlassFrameThickness = new Thickness(-1),
                    UseAeroCaptionButtons = false
                });

            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).EnsureHandle();
                Assert.NotEqual(0, GetWindowLong(hwnd, GwlStyle) & WsSysMenu);

                // SourceInitialized path: apply DWM dark attributes without triggering SWP_FRAMECHANGED.
                Assert.True(FlickBackdropService.TryApplyDarkTitleBar(window, suppressNativeCaptionChrome: false));
                Assert.NotEqual(0, GetWindowLong(hwnd, GwlStyle) & WsSysMenu);

                // Deferred visible-and-Loaded path: suppress native caption buttons while keeping resize/Snap.
                Assert.True(FlickBackdropService.TryApplyDarkTitleBar(window));
                int updated = GetWindowLong(hwnd, GwlStyle);
                Assert.Equal(0, updated & WsSysMenu);
                Assert.NotEqual(0, updated & WsThickFrame);
                Assert.NotEqual(0, updated & WsMaximizeBox);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SafeDisplayDisablesMicaAndAcrylic()
    {
        bool previousSafeDisplay = FlickBackdropService.SafeDisplay;
        try
        {
            FlickBackdropService.SafeDisplay = true;
            Assert.True(FlickBackdropService.IsSafeDisplayActive);
            Assert.False(FlickBackdropService.CanUseAcrylic);

            RunOnSta(() =>
            {
                var window = new Window { Width = 200, Height = 120, ShowInTaskbar = false };
                try
                {
                    _ = new WindowInteropHelper(window).EnsureHandle();
                    Assert.False(FlickBackdropService.TryApplyMica(window));
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            FlickBackdropService.SafeDisplay = previousSafeDisplay;
        }
    }

    [Fact]
    public void FlickLogDirectoryPathUsesUnifiedLocalDataDirectory()
    {
        string expectedRoot = Path.GetDirectoryName(AppSettings.GetSettingsFilePath())!;
        Assert.Equal(Path.Combine(expectedRoot, "logs"), FlickLog.DirectoryPath);
    }

    [Fact]
    public void StartupTraceRearmsDrawGuardWhenTrayHiddenWindowOpensVisibly()
    {
        string root = Path.Combine(Path.GetTempPath(), $"flick-draw-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var traceType = typeof(FlickBackdropService).Assembly.GetType("LocalClip.App.Services.FlickStartupTrace", throwOnError: true)!;
        const BindingFlags StaticAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        var drawGuardProp = traceType.GetProperty("DrawGuard", StaticAll)!;
        var windowExpectedField = traceType.GetField("WindowExpected", StaticAll)!;
        var firstFrameField = traceType.GetField("_firstFrameMs", StaticAll)!;
        var visibleSinceField = traceType.GetField("_visibleWindowSinceMs", StaticAll)!;

        object? previousGuard = drawGuardProp.GetValue(null);
        object? previousExpected = windowExpectedField.GetValue(null);
        object? previousFirstFrame = firstFrameField.GetValue(null);
        object? previousVisibleSince = visibleSinceField.GetValue(null);

        try
        {
            var guard = new StartupDrawGuard(root);
            guard.BeginAttempt();
            drawGuardProp.SetValue(null, guard);
            firstFrameField.SetValue(null, -1L);
            windowExpectedField.SetValue(null, true);

            string pendingPath = Path.Combine(root, StartupDrawGuard.PendingFileName);
            Assert.True(File.Exists(pendingPath));

            // Launching hidden in the tray clears the pending marker while hidden.
            traceType.GetMethod("StartedHidden", StaticAll)!.Invoke(null, null);
            Assert.False(File.Exists(pendingPath));
            Assert.False((bool)windowExpectedField.GetValue(null)!);

            // Opening the window visibly for the first time re-arms the draw guard.
            traceType.GetMethod("BeginVisibleWindow", StaticAll)!.Invoke(null, null);
            Assert.True(File.Exists(pendingPath));
            Assert.True((bool)windowExpectedField.GetValue(null)!);

            // Completing the first visible frame clears the pending marker.
            traceType.GetMethod("FirstFrame", StaticAll)!.Invoke(null, null);
            Assert.False(File.Exists(pendingPath));
        }
        finally
        {
            drawGuardProp.SetValue(null, previousGuard);
            windowExpectedField.SetValue(null, previousExpected);
            firstFrameField.SetValue(null, previousFirstFrame);
            visibleSinceField.SetValue(null, previousVisibleSince);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MainWindowDefersVisibleOnlyMicaAndGuardsHiddenTrayRestore()
    {
        string mainWindow = ReadRepoFile("src", "LocalClip.App", "MainWindow.xaml.cs");

        // SourceInitialized must hook caption hit-testing first, avoid SWP_FRAMECHANGED,
        // and never apply Mica or Brushes.Transparent before the window is visible and Loaded.
        string sourceInit = ExtractBlock(mainWindow, "SourceInitialized += (_, _) =>");
        int hookPos = sourceInit.IndexOf("HookCaptionHitTest()", StringComparison.Ordinal);
        int darkPos = sourceInit.IndexOf("TryApplyDarkTitleBar(this, suppressNativeCaptionChrome: false)", StringComparison.Ordinal);
        Assert.True(hookPos >= 0 && darkPos > hookPos, "SourceInitialized must hook caption hit-testing before applying non-frame-changing dark title bar attributes.");
        Assert.DoesNotContain("TryApplyMica", sourceInit, StringComparison.Ordinal);
        Assert.DoesNotContain("Brushes.Transparent", sourceInit, StringComparison.Ordinal);

        // Deferred backdrop application must run at DispatcherPriority.Loaded and guard visibility, Loaded, and SafeDisplay.
        string scheduleMethod = ExtractBlock(mainWindow, "private void ScheduleVisibleBackdropAndChrome()");
        Assert.Contains("DispatcherPriority.Loaded", scheduleMethod, StringComparison.Ordinal);
        string applyMethod = ExtractBlock(mainWindow, "private void ApplyVisibleBackdropAndChrome()");
        Assert.Contains("!IsVisible || WindowState == WindowState.Minimized || !IsLoaded", applyMethod, StringComparison.Ordinal);
        Assert.Contains("FlickBackdropService.TryApplyDarkTitleBar(this)", applyMethod, StringComparison.Ordinal);
        Assert.Contains("!FlickBackdropService.IsSafeDisplayActive && FlickBackdropService.TryApplyMica(this)", applyMethod, StringComparison.Ordinal);
        Assert.Contains("ClearValue(BackgroundProperty)", applyMethod, StringComparison.Ordinal);

        // StartHiddenInTray must keep the solid opaque background while hidden.
        string startHidden = ExtractBlock(mainWindow, "internal async void StartHiddenInTray()");
        Assert.Contains("ClearValue(BackgroundProperty)", startHidden, StringComparison.Ordinal);
        Assert.Contains("HiddenTrayStartupCompleted?.Invoke()", startHidden, StringComparison.Ordinal);
        Assert.DoesNotContain("TryApplyMica", startHidden, StringComparison.Ordinal);
        Assert.DoesNotContain("Brushes.Transparent", startHidden, StringComparison.Ordinal);

        // ShowAndRestoreWindow must re-arm draw guard for first visible open, restore WindowState before Show(),
        // activate, and schedule/refresh the visible backdrop.
        string showAndRestore = ExtractBlock(mainWindow, "private void ShowAndRestoreWindow()");
        int rearmPos = showAndRestore.IndexOf("FlickStartupTrace.BeginVisibleWindow()", StringComparison.Ordinal);
        int restoreBeforeShowPos = showAndRestore.IndexOf("WindowState = WindowState.Normal;", StringComparison.Ordinal);
        int showPos = showAndRestore.IndexOf("Show();", StringComparison.Ordinal);
        int activatePos = showAndRestore.IndexOf("Activate();", StringComparison.Ordinal);
        int backdropPos = showAndRestore.IndexOf("ScheduleVisibleBackdropAndChrome();", StringComparison.Ordinal);
        int invalidatePos = showAndRestore.IndexOf("InvalidateVisual();", StringComparison.Ordinal);
        Assert.True(rearmPos >= 0, "ShowAndRestoreWindow must re-arm StartupDrawGuard before the first visible open.");
        Assert.True(restoreBeforeShowPos >= 0 && showPos > restoreBeforeShowPos, "WindowState = WindowState.Normal must run before Show() when minimized.");
        Assert.True(activatePos > showPos && backdropPos > activatePos && invalidatePos > backdropPos,
            "ShowAndRestoreWindow must Activate(), schedule deferred visible backdrop, and InvalidateVisual().");
    }

    [Fact]
    public void AppGatesStartupCompleteOnFirstVisibleFrameOrHiddenInitAndUsesUnifiedDataDir()
    {
        string appSource = ReadRepoFile("src", "LocalClip.App", "App.xaml.cs");
        string logSource = ReadRepoFile("src", "LocalClip.App", "Services", "FlickLog.cs");

        string onStartup = ExtractBlock(appSource, "protected override void OnStartup(StartupEventArgs e)");
        Assert.Contains("main.FirstVisibleFrameRendered += onStartupCompleted", onStartup, StringComparison.Ordinal);
        Assert.Contains("main.HiddenTrayStartupCompleted += onStartupCompleted", onStartup, StringComparison.Ordinal);
        Assert.DoesNotContain("main.Show();\n            _startupComplete = true;", onStartup.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("main.Show();\n            }\n            _startupComplete = true;", onStartup.Replace("\r\n", "\n"), StringComparison.Ordinal);

        string dispatcherHandler = ExtractBlock(appSource, "private void OnDispatcherUnhandledException(");
        Assert.Contains("if (!fatal && !_startupComplete)", dispatcherHandler, StringComparison.Ordinal);
        Assert.DoesNotContain("MainWindow is not LocalClip.App.MainWindow", dispatcherHandler, StringComparison.Ordinal);

        Assert.DoesNotContain("SpecialFolder.LocalApplicationData", appSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SpecialFolder.LocalApplicationData", logSource, StringComparison.Ordinal);
        Assert.Contains("FlickLog.ResolveLocalDataDirectory()", appSource, StringComparison.Ordinal);
        Assert.Contains("AppSettings.GetSettingsFilePath()", logSource, StringComparison.Ordinal);
    }

    [Fact]
    public void EarlyMinimizeAndHideAbandonStartupDrawGuardBeforeFirstVisibleFrame()
    {
        string mainWindow = ReadRepoFile("src", "LocalClip.App", "MainWindow.xaml.cs").Replace("\r\n", "\n");

        string stateChanged = ExtractBlock(mainWindow, "StateChanged += (_, _) =>\n        {\n            UpdateMaximizedChrome();");
        Assert.Contains("if (WindowState == WindowState.Minimized)", stateChanged, StringComparison.Ordinal);
        Assert.Contains("if (!_hasRenderedVisibleFrame)\n                    FlickStartupTrace.StartedHidden();", stateChanged, StringComparison.Ordinal);
        Assert.Contains("if (!_hasRenderedVisibleFrame && IsVisible)\n                    FlickStartupTrace.BeginVisibleWindow();", stateChanged, StringComparison.Ordinal);

        string closing = ExtractBlock(mainWindow, "private void Window_Closing(object sender, CancelEventArgs e)");
        Assert.Contains("if (!_hasRenderedVisibleFrame)\n                FlickStartupTrace.StartedHidden();", closing, StringComparison.Ordinal);
    }

    [Fact]
    public void ElevationFailsClosedAndGameAutomationNeverFallsBackToFullDisplay()
    {
        string probe = ReadRepoFile("src", "LocalClip.App", "Services", "ForegroundGameProbe.cs");
        string enumerator = ReadRepoFile("src", "LocalClip.Core", "GameDetection", "WindowsGameWindowEnumerator.cs");
        string automation = ReadRepoFile("src", "LocalClip.App", "ViewModels", "MainViewModel.GameAutomation.cs");
        string background = ReadRepoFile("src", "LocalClip.App", "ViewModels", "MainViewModel.BackgroundReplay.cs");

        // Fail closed on ERROR_ACCESS_DENIED: never force elevated = false.
        Assert.DoesNotContain("elevated = false", probe, StringComparison.Ordinal);
        Assert.DoesNotContain("elevated = false", enumerator, StringComparison.Ordinal);
        Assert.Contains("ProcessElevation.Unknown", probe, StringComparison.Ordinal);
        Assert.Contains("ProcessElevation.Unknown", enumerator, StringComparison.Ordinal);
        Assert.Contains("ElevationUnknown:", probe, StringComparison.Ordinal);
        Assert.Contains("ElevationUnknown:", enumerator, StringComparison.Ordinal);

        // No unconsented full-display Monitor fallback anywhere in automatic game replay.
        Assert.DoesNotContain("TargetType = \"Monitor\"", automation, StringComparison.Ordinal);
        Assert.DoesNotContain("TryGetMonitorDeviceForWindow", automation, StringComparison.Ordinal);

        // Cancellation dispose callback must guard against disposing a newer capture host epoch.
        string startPlan = ExtractBlock(automation, "private async Task StartAutomaticCaptureWithPlanAsync(");
        Assert.Contains("int startEpoch = ++_captureEpoch;", startPlan, StringComparison.Ordinal);
        Assert.Contains("Volatile.Read(ref _captureEpoch) == startEpoch", startPlan, StringComparison.Ordinal);

        // Automatic game audio fallback must post a visible warning banner and refuse zero-game-audio separated fallback.
        Assert.Contains("AudioCapturePolicy.IsSeparated(settings) && settings.GameAudioSource == null", startPlan, StringComparison.Ordinal);
        Assert.Contains("AutomaticGameAudioBannerKey", startPlan, StringComparison.Ordinal);

        // Idle tick must short-circuit before allocating TaskCompletionSource / flipping _gameAutomationBusy.
        string tick = ExtractBlock(automation, "private async Task RunAutomaticReplayTickAsync()");
        int shortCircuitPos = tick.IndexOf("if (!shouldRunGameTick)", StringComparison.Ordinal);
        int tcsPos = tick.IndexOf("new TaskCompletionSource(", StringComparison.Ordinal);
        Assert.True(shortCircuitPos >= 0 && tcsPos > shortCircuitPos,
            "RunAutomaticReplayTickAsync must short-circuit idle ticks before allocating TaskCompletionSource.");
        Assert.Contains("if (!suppressBackgroundStart && CanTryBackgroundReplayNow())", tick, StringComparison.Ordinal);

        // Repeated background replay preference apply must preserve failed-attempt state when enabled is unchanged.
        string applyBg = ExtractBlock(background, "public async Task ApplyBackgroundReplayPreferencesAsync(bool enabled, bool resetAttempt)");
        Assert.Contains("if (changed || resetAttempt)", applyBg, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindowGuardsIdleWorkUpdatesExportRefreshSoftwareBannerAndCiMatrix()
    {
        string mainWindow = ReadRepoFile("src", "LocalClip.App", "MainWindow.xaml.cs");
        string features = ReadRepoFile("src", "LocalClip.App", "MainWindow.Features.cs");
        string workflow = ReadRepoFile(".github", "workflows", "startup-smoke.yml");

        string idleWork = ExtractBlock(mainWindow, "private void CheckIdleWork(bool force)");
        Assert.Contains("_vm.IsReplaySavePending", idleWork, StringComparison.Ordinal);
        Assert.Contains("_vm.IsBackgroundWorkActive", idleWork, StringComparison.Ordinal);

        int updatePos = mainWindow.IndexOf("private bool UpdateRequiresFinishingWork()", StringComparison.Ordinal);
        Assert.True(updatePos >= 0);
        int updateEnd = mainWindow.IndexOf(';', updatePos);
        string updateGuard = mainWindow[updatePos..(updateEnd + 1)];
        Assert.Contains("_vm.ShareService.ActiveExportClipIds.Count > 0", updateGuard, StringComparison.Ordinal);
        Assert.Contains("EditorPanel.IsKeepingRewind", updateGuard, StringComparison.Ordinal);

        string settingsChanged = ExtractBlock(mainWindow, "private async void OnSettingsServiceChanged(AppSettings current)");
        Assert.Contains("previous.DiscordTargetSizeMb != current.DiscordTargetSizeMb", settingsChanged, StringComparison.Ordinal);
        Assert.Contains("previous.ExportsFolder, current.ExportsFolder", settingsChanged, StringComparison.Ordinal);
        Assert.Contains("if (effects.HasFlag(SettingsEffects.BackgroundReplay))\n                    await ApplyBackgroundReplayIntentAsync();",
            settingsChanged.Replace("\r\n", "\n"), StringComparison.Ordinal);

        string fallbackBanner = ExtractBlock(mainWindow, "private void UpdateSoftwareFallbackBanner()");
        Assert.Contains("SoftwareFallbackBannerKey", fallbackBanner, StringComparison.Ordinal);
        Assert.Contains("_softwareFallbackNotifiedSession", fallbackBanner, StringComparison.Ordinal);

        Assert.Contains("Array.Empty<ApprovedGameProfile>()", features, StringComparison.Ordinal);

        // Published smoke matrix must include tray-only.
        int publishedPos = workflow.IndexOf("published:", StringComparison.Ordinal);
        Assert.True(publishedPos >= 0);
        int matrixLine = workflow.IndexOf("scenario:", publishedPos, StringComparison.Ordinal);
        Assert.True(matrixLine >= 0);
        int matrixLineEnd = workflow.IndexOf('\n', matrixLine);
        string publishedMatrix = workflow[matrixLine..(matrixLineEnd >= 0 ? matrixLineEnd : workflow.Length)];
        Assert.Contains("tray-only", publishedMatrix, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview6Round2ContractsGuardPausedLifecycleNativeStoppingGenerationSweepAndBackgroundQuit()
    {
        string vm = ReadRepoFile("src", "LocalClip.App", "ViewModels", "MainViewModel.cs");
        string automation = ReadRepoFile("src", "LocalClip.App", "ViewModels", "MainViewModel.GameAutomation.cs");
        string mainWindow = ReadRepoFile("src", "LocalClip.App", "MainWindow.xaml.cs");
        string hostClient = ReadRepoFile("src", "LocalClip.Core", "Ipc", "CaptureHostClient.cs");
        string exporter = ReadRepoFile("src", "LocalClip.Core", "Media", "ClipExporter.cs");
        string storage = ReadRepoFile("src", "LocalClip.Core", "Storage", "ClipStorage.cs");
        string share = ReadRepoFile("src", "LocalClip.App", "Services", "ShareService.cs");
        string notify = ReadRepoFile("src", "LocalClip.App", "Services", "FlickNotificationService.cs");

        // P1-1: Paused is an active capture session across lifecycle, toggle, health, and UI,
        // without overriding SaveReady / IsArmed gating.
        Assert.Contains("private bool CaptureActive => CaptureStatus is \"Starting\" or \"Buffering\" or \"Armed\" or \"Paused\" or \"Stopping\";", vm, StringComparison.Ordinal);
        string statusSetter = ExtractBlock(vm, "public string CaptureStatus");
        Assert.Contains("\"Paused\" => RecordingEngineState.Buffering", statusSetter, StringComparison.Ordinal);
        Assert.Contains("if (value is \"Off\" or \"Faulted\")", statusSetter, StringComparison.Ordinal);
        string toggle = ExtractBlock(vm, "public async Task ToggleCaptureAsync(");
        Assert.Contains("CaptureStatus is not (\"Off\" or \"Faulted\")", toggle, StringComparison.Ordinal);
        string saveReplay = ExtractBlock(vm, "public async Task SaveReplayAsync(");
        Assert.Contains("CaptureStatus != \"Armed\" || !IsArmed || _health.Snapshot.EngineState != RecordingEngineState.Ready", saveReplay, StringComparison.Ordinal);
        string updateBadge = ExtractBlock(mainWindow, "private void UpdateStatusBadgeColor()");
        Assert.Contains("bool active = status is \"Armed\" or \"Buffering\" or \"Paused\";", updateBadge, StringComparison.Ordinal);
        string settingsChanged = ExtractBlock(mainWindow, "private async void OnSettingsServiceChanged(AppSettings current)");
        Assert.Contains("effects.HasFlag(SettingsEffects.MicrophoneTurnedOff) && _vm.IsCaptureActive", settingsChanged, StringComparison.Ordinal);

        // P1-3: Distinguish local stops from native start teardown so failed starts never strand in Stopping.
        string onHostState = ExtractBlock(vm, "private void OnHostStateChanged(string state)");
        Assert.Contains("if (IsLocalStopActive) return;", onHostState, StringComparison.Ordinal);
        Assert.Contains("if (CaptureStatus == \"Stopping\" && !_nativeStartTeardownActive) return;", onHostState, StringComparison.Ordinal);
        Assert.Contains("_nativeStartTeardownActive = true;", onHostState, StringComparison.Ordinal);
        string onPoll = ExtractBlock(vm, "private async void OnPollTick(object? sender, EventArgs e)");
        Assert.Contains("(CaptureStatus == \"Stopping\" && !_nativeStartTeardownActive)", onPoll, StringComparison.Ordinal);
        Assert.Contains("st.State is (\"Buffering\" or \"Armed\" or \"Paused\")", onPoll, StringComparison.Ordinal);
        string stopCore = ExtractBlock(vm, "private async Task StopCaptureCoreAsync()");
        Assert.Contains("_localStopRequested = true;", stopCore, StringComparison.Ordinal);
        Assert.Contains("_localStopRequested = false;", stopCore, StringComparison.Ordinal);

        // P1-1 protected-game guidance & audio-fallback fresh session.
        string runGameTick = ExtractBlock(automation, "private async Task<bool> RunGameTickAsync(CancellationToken token)");
        Assert.Contains("bool protectedFailure =", runGameTick, StringComparison.Ordinal);
        string startPlan = ExtractBlock(automation, "private async Task StartAutomaticCaptureWithPlanAsync(");
        Assert.Contains("host.DisposeIfGenerationMatches(Volatile.Read(ref helperGeneration));", startPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("host.Dispose();", startPlan, StringComparison.Ordinal);
        int fallbackBegin = startPlan.IndexOf("_healthSession = _health.BeginSession(", startPlan.IndexOf("fallbackNotice", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.True(fallbackBegin >= 0, "Audio fallback must start a fresh health session before restarting.");

        // P2-2: Exact GUID temp regex in SweepOrphanedExportTemps.
        Assert.Contains(@"^\.flick-export-[0-9a-f]{32}(?:\.copy)?\.tmp\.mp4$", exporter, StringComparison.Ordinal);
        string sweep = ExtractBlock(exporter, "public static int SweepOrphanedExportTemps(");
        Assert.Contains("OrphanedExportTempNamePattern.IsMatch(Path.GetFileName(path))", sweep, StringComparison.Ordinal);

        // P2-3: Atomic in-flight counter in ShareService so sync completion never blocks quit.
        Assert.Contains("public bool IsBackgroundPreparing => Volatile.Read(ref _backgroundInFlightCount) > 0;", share, StringComparison.Ordinal);
        Assert.Contains("Interlocked.Increment(ref _backgroundInFlightCount);", share, StringComparison.Ordinal);
        Assert.Contains("Interlocked.Decrement(ref _backgroundInFlightCount);", share, StringComparison.Ordinal);

        // P2-4: Generation-guarded helper disposal on CaptureHostClient.
        Assert.Contains("public long HelperGeneration", hostClient, StringComparison.Ordinal);
        Assert.Contains("public bool DisposeIfGenerationMatches(long expectedGeneration)", hostClient, StringComparison.Ordinal);
        Assert.Contains("_helperGeneration++;", hostClient, StringComparison.Ordinal);

        // P2-5: Separate index persistence errors from per-file media errors in RescanMediaFolderAsync.
        string rescan = ExtractBlock(storage, "public async Task RescanMediaFolderAsync(");
        Assert.Contains("wrapIndexPersistenceFailure: true", rescan, StringComparison.Ordinal);
        Assert.Contains("catch (IndexPersistenceException error)", rescan, StringComparison.Ordinal);

        // P3-1: Default chime fallback executes before reporting outcome wording.
        string playSound = ExtractBlock(notify, "private void PlaySound(");
        Assert.Contains("defaultPlayed = true", playSound, StringComparison.Ordinal);
        Assert.Contains("ReportCustomChimeFailure(error, defaultPlayed, defaultError);", playSound, StringComparison.Ordinal);
        Assert.Contains("and the default chime also failed.", notify, StringComparison.Ordinal);
    }

    [Fact]
    public void CancelledCustomChimeFallbackDoesNotReportFailureOrPostBanner()
    {
        RunOnSta(() =>
        {
            var banners = new BannerService();
            using var host = new CaptureHostClient(Path.Combine(Path.GetTempPath(), "flick-no-host.exe"));
            using var service = new FlickNotificationService(Dispatcher.CurrentDispatcher);
            service.ObserveAudioSilence(host, banners, () => { });
            int reported = 0;
            service.CustomChimeLoadFailed += _ => Interlocked.Increment(ref reported);

            var playSound = typeof(FlickNotificationService).GetMethod("PlaySound", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var soundBusy = typeof(FlickNotificationService).GetField("_soundBusy", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Func<MemoryStream> failingCustomWave = () =>
            {
                service.StopSound();
                throw new IOException("Simulated unreadable custom WAV");
            };
            playSound.Invoke(service, [failingCustomWave, true]);

            var deadline = Stopwatch.StartNew();
            while ((int)soundBusy.GetValue(service)! != 0 && deadline.Elapsed < TimeSpan.FromSeconds(5))
                Thread.Sleep(15);

            Assert.Equal(0, (int)soundBusy.GetValue(service)!);
            Assert.Equal(0, Volatile.Read(ref reported));
            Assert.False(banners.Contains(FlickNotificationService.CustomChimeBannerKey));
            Assert.Empty(banners.Items);
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            try { action(); }
            catch (Exception error) { failure = error; }
            finally { dispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA test thread timed out.");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static string ReadRepoFile(params string[] relativeSegments)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            string candidate = Path.Combine([dir, .. relativeSegments]);
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException($"Could not locate repo file '{Path.Combine(relativeSegments)}' from '{AppContext.BaseDirectory}'.");
    }

    private static string ExtractBlock(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing expected signature: {signature}");
        int openBrace = source.IndexOf('{', start);
        Assert.True(openBrace >= 0, $"Missing opening brace for: {signature}");
        int depth = 0;
        for (int i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source[start..(i + 1)];
            }
        }
        throw new InvalidOperationException($"Unbalanced braces for: {signature}");
    }
}
