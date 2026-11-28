# Flick 1.1 Redesign Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Rebuild Flick's UI into a shelf-first, sunset-glass Windows app with one-gesture Discord sharing. Fix every High/Medium audit bug, speed up exports, and add the capabilities in the spec.

**Architecture:** The WPF app keeps its existing Core and capture host. The UI layer is split into app-level services plus Shell/Shelf/Editor/Settings views and view models on a new token theme. Pure decision logic goes into `LocalClip.Core/Rules` so it is unit-tested on macOS.

**Tech Stack:** .NET 10 (`net10.0-windows`), WPF, C++ libobs host (`main.cpp`), FFmpeg/ffprobe, xUnit.

**Spec:** `docs/superpowers/specs/2026-11-28-flick-redesign-design.md`. The visual reference is `docs/design/prototype/index.html`, and its CSS values are the tokens.

## Global Constraints

- **Build:** `~/.dotnet/dotnet build LocalClip.slnx -c Release -p:EnableWindowsTargeting=true` must finish with 0 warnings and 0 errors. CI uses `--warnaserror`.
- **Tests:** `~/.dotnet/dotnet test tests/LocalClip.Core.Tests -c Release -p:EnableWindowsTargeting=true`. The baseline on macOS is 4 known Windows-only failures:
  - `TestDpapiSecretProtection`
  - `TestResourceMonitorSamplesCurrentProcess`
  - `TestResourceMonitorSamplesSubprocess`
  - `ValidSettingsSurviveIsolatedReloadWithNoUnrequestedWrite`

  No other test may fail.
- **Platform:** Windows 11 x64 only. P/Invoke is allowed. Code that cannot run on macOS must not be needed by Core unit tests.
- **Backwards compatibility:** existing `clips_index.json` and settings JSON must load. New fields are optional and have defaults. The data root stays `%LOCALAPPDATA%\LocalClip`.
- **Lightweight while gaming (spec §6):**
  - No timers, animations or background work while the window is hidden, except a status poll every ≥5 s with an in-flight guard.
  - No WPF `BlurEffect` and no `DropShadowEffect` on repeated items.
  - Background ffmpeg jobs run one at a time, at `BelowNormal` priority, only while idle.
- **Copy:** sentence case. At most one help line per setting. Follow the spec's exact strings where they are given.
- **Commits:** end every commit message with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`. Never commit `Flick.ico`, `.DS_Store` or `artifacts/`.

## Review Focus

1. **A long trim with a small cap** (for example 10 min at 10 MB) must fail fast with a clear message rather than encode three times. → Task 3, `PlanForTarget_InfeasibleTrim_FailsFastWithReason`.
2. **A crash in the middle of an index write** must not lock the library. → Task 1, `Load_FallsBackToBak_WhenPrimaryZeroLength`.
3. **Dragging a card whose export is stale** must re-export, never hand over the old file. → Task 11, `ReadyShareFile` is still the gate. Covered in Task 2 by `ReadyShareFile_UsesValidatedTrim`.
4. **Imported (linked-folder) clips and favorites** must never be removed by the storage cap. → Task 6, `SelectForRemoval_SkipsFavoritesAndImported`.
5. **A save while the capture host is busy** must never leave a pending spinner stuck. → Task 4, `TimedOutSave_IsSettledByLateFailureResponse`.

---

## Phase A: Core and engine (one agent, main checkout, sequential)

### Task 1: Crash-durable JSON and model fields

**Files:**
- Create: `src/LocalClip.Core/Storage/DurableJson.cs`
- Modify: `src/LocalClip.Core/Storage/ClipStorage.cs` (replace `SaveJsonAtomic` and the load path)
- Modify: `src/LocalClip.Core/Models/Settings.cs` (save and load)
- Modify: `src/LocalClip.Core/Models/ClipInfo.cs`
- Test: `tests/LocalClip.Core.Tests/DurableJsonTests.cs`
- Test: `tests/LocalClip.Core.Tests/ModelCompatibilityTests.cs`

**Interfaces (produces):**
- `DurableJson.Save<T>(string path, T value)`: write the temp file through a `FileStream`, then `Flush(true)`. If the target exists, call `File.Replace(temp, path, path + ".bak")`; otherwise `File.Move`.
- `DurableJson.TryLoad<T>(string path, out T? value, out bool fromBackup) -> bool`.
- New `ClipMetadata` members. All of them raise `PropertyChanged`, and so do the existing `Title`, `IsExportReady`, `ExportedFilePath` and `ExportedFileSizeBytes`:
  - `string GameName = ""`
  - `string GameExe = ""`
  - `bool IsFavorite`
  - `List<double> MarkerSeconds = new()`
- New `AppSettings` members:
  - `List<SaveLengthHotkey> ExtraSaveHotkeys`, max 2. The record is `SaveLengthHotkey { string Chord = ""; int Seconds = 15 }`.
  - `string MarkMomentHotkey = ""`
  - `string RewindHotkey = ""`
  - `List<string> AutoArmGameExes = new()`
  - `bool StorageCapEnabled = false`
  - `int StorageCapGb = 200`
  - `string AutoPrepareShareFile = "WhenIdle"`. Values are `WhenIdle` and `Never`.
  - `bool CopyAfterExport = true`
  - `bool GameAudioEnabled = true`
  - `bool FailureSoundEnabled = true`
  - `bool HasCompletedFirstRun = false`
  - `string CaptureMonitorId = ""`

**Steps:**
- [ ] Write tests:
  - `Save_WritesBakOfPrevious`
  - `Load_FallsBackToBak_WhenPrimaryCorrupt`
  - `Load_FallsBackToBak_WhenPrimaryZeroLength`
  - `LegacySettingsJson_LoadsWithNewDefaults`: load a JSON string that has no new keys, then assert `AutoPrepareShareFile=="WhenIdle"`, `StorageCapEnabled==false` and `ExtraSaveHotkeys.Count==0`.
  - `LegacyIndexJson_LoadsWithNewFields`
  - `ClipMetadata_RaisesPropertyChanged_ForTitleAndFavorite`
- [ ] Run them and confirm they fail.
- [ ] Implement. When `ClipStorage` loads with `fromBackup==true`, set `LastLoadWarning = "Your clip library was restored from a backup."` and do not enter read-only mode.
- [ ] Run the tests and confirm they pass. Run the full Core suite and confirm only the baseline tests fail.
- [ ] Commit `fix(core): crash-durable index/settings writes with .bak recovery; new model fields`.

### Task 2: Probe timeouts, duration-scaled timeouts, storage hygiene

**Files:**
- Create: `src/LocalClip.Core/Rules/ProcessTimeout.cs`
- Modify: `Media/MediaProber.cs` (`:80-90`, `:253-260`)
- Modify: `Storage/ClipStorage.cs` (`:252`, `:315`, `:406-441`, `:459`)
- Modify: `Rules/ReadyShareFile.cs`
- Modify: `Media/ClipExporter.cs` (`:84`, `:413`, `:454`)
- Test: `tests/LocalClip.Core.Tests/ProcessTimeoutTests.cs`
- Test: `tests/LocalClip.Core.Tests/StorageHygieneTests.cs`

**Interfaces (produces):**
- `ProcessTimeout.IsCallerCancellation(OperationCanceledException ex, CancellationToken caller) -> bool`
- `ProcessTimeout.ForMedia(double mediaSeconds, TimeSpan floor, double secondsPerMediaSecond, TimeSpan ceiling) -> TimeSpan`
- `TrimValidator`'s validated trim is used by both `ReadyShareFile.TryGet` and the exporter's fingerprint. Expose `TrimValidator.Normalize(double start, double end, double duration) -> (double Start, double End)` if it doesn't already exist.

**Steps:**
- [ ] Write tests:
  - `IsCallerCancellation_FalseForInternalTimeout`
  - `ForMedia_ScalesAndClamps`: 30 s of media with floor 2 min, 4 s/s and ceiling 60 min gives 2 min; 1,200 s of media gives 80 min clamped to 60 min.
  - `ReadyShareFile_UsesValidatedTrim`: a trim end 0.2 s past the duration still reports ready once the fingerprint is matched.
  - `DeleteClip_RemovesThumbnailAndSprite`
  - `FindByPath_IsCaseInsensitiveDictionaryLookup`
- [ ] Run them and confirm they fail.
- [ ] Implement:
  - A probe or thumbnail timeout returns an invalid result or an empty thumbnail. Registration continues without a thumbnail.
  - Export and verify timeouts use `ForMedia`. Export uses floor 2 min, 6 s/s, ceiling 60 min. Verify uses floor 1 min, 2 s/s, ceiling 20 min.
  - Error text says "timed out", never "cancelled" and never "corrupt".
  - `SHFileOperation` flags: `FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT | FOF_WANTNUKEWARNING`.
  - Use a path→clip `Dictionary<string, ClipMetadata>(StringComparer.OrdinalIgnoreCase)` on full paths, maintained on every mutation.
  - Linked-folder probing uses `Parallel.ForEachAsync` with `MaxDegreeOfParallelism = 3`.
  - Mutating `_clips` happens only after a successful save, or it is rolled back.
- [ ] Run the tests and confirm they pass. Run the full suite.
- [ ] Commit.

### Task 3: Export feasibility and fast paths

**Files:**
- Modify: `src/LocalClip.Core/Rules/BitrateBudgetCalculator.cs`
- Create: `src/LocalClip.Core/Rules/ExportStrategy.cs`
- Modify: `src/LocalClip.Core/Media/ClipExporter.cs`
- Test: `tests/LocalClip.Core.Tests/ExportPlanningTests.cs`

**Interfaces (produces):**
- `ExportPlan` record with fields `bool Feasible, int Width, int Height, int Fps, int VideoBps, int AudioBps, string Reason`.
- `BitrateBudgetCalculator.PlanForTarget(double durationSec, int targetMb, int srcW, int srcH, int srcFps) -> ExportPlan`.
  - It budgets 95% of the cap.
  - The resolution ladder is source → 1080 → 720 → 540 → 360, never upscaling. The video floor is 500 kbps at 720 and above, 250 kbps at 540, and 150 kbps at 360.
  - FPS drops to 30 when the video bitrate is under 2.5 Mbps.
  - Audio is 128 kbps, or 64 kbps when the total is under 800 kbps.
  - When it is infeasible, `Reason` is `$"Too long for {targetMb} MB. Trim it or pick a bigger size."`.
- `ExportStrategy.ChooseEncoder(string? captureEncoderId, IReadOnlyCollection<string> failedThisSession) -> string`. It maps the capture host's encoder IDs in `Ipc/CaptureEncodingProfile.cs` (NVENC, AMF, QSV) to `h264_nvenc`, `h264_amf` or `h264_qsv`. Anything unknown or already failed falls through in that order to `libx264`.
- `ExportStrategy.CanStreamCopy(string sourceVideoCodec, double trimmedSec, double sourceSec, long sourceBytes, int targetMb) -> bool`. True when the codec is h264 and `sourceBytes * trimmedSec / sourceSec <= 0.95 * cap`.
- `ExportStrategy.HwDecodeArgs(string encoder) -> string`:
  - `-hwaccel cuda` for `h264_nvenc`;
  - `-hwaccel d3d11va` for `h264_amf` and `h264_qsv`;
  - an empty string for `libx264`.

**Steps:**
- [ ] Write tests:
  - `PlanForTarget_ShortClip_KeepsSource`: 30 s, 20 MB, 1920×1080 at 60 gives Feasible, Height 1080.
  - `PlanForTarget_LongClip_StepsDown`: 150 s, 10 MB gives Feasible, Height ≤ 540.
  - `PlanForTarget_InfeasibleTrim_FailsFastWithReason`: 600 s, 10 MB gives `!Feasible` and a `Reason` that starts with "Too long for 10 MB".
  - `ChooseEncoder_MapsAmfAndQsv`
  - `ChooseEncoder_SkipsFailed`
  - `CanStreamCopy_TrueWhenUnderCap`
  - `CanStreamCopy_FalseForHevc`
- [ ] Run them and confirm they fail.
- [ ] Implement, and wire into `ExportForDiscordAsync`:
  1. Plan first. Fail immediately when infeasible.
  2. Try stream copy: `-ss` before `-i`, `-c:v copy`, re-encode only the audio mix, `-movflags +faststart`. If the output exceeds the cap or the copy errors, fall back to a re-encode.
  3. Choose the encoder and record failures in a static per-session set.
  4. Add hardware decode args.
  5. Skip the full decode verification when reusing a cache-hit export whose fingerprint and size match.
  6. Run ffmpeg at `BelowNormal` priority.
- [ ] Run the tests and confirm they pass.
- [ ] Commit.

### Task 4: IPC reliability and host protocol

**Files:**
- Modify: `src/LocalClip.Core/Ipc/CaptureHostClient.cs`
- Modify: `src/LocalClip.Core/Ipc/PendingReplaySaves.cs`
- Modify: `src/LocalClip.Core/Ipc/CaptureHostProtocol.cs`
- Modify: `src/LocalClip.CaptureHost/main.cpp`
- Test: `tests/LocalClip.Core.Tests/PendingReplaySavesTests.cs`

**Interfaces (produces):**
- `ReplaySavedInfo` record with fields `string SaveId, string FilePath, IReadOnlyList<string> Tracks, string TargetExe, string TargetTitle, bool IsTemp`.
- `event Action<ReplaySavedInfo>? ReplaySavedDetailed`. Keep the existing events working.
- `SaveReplayAsync(string saveId, string prefix = "Clip", bool temp = false)`.
- Host `replay_saved` adds `target_exe`, `target_title` and `temp`.
- Host `save_replay` accepts `temp`. When true it writes into `%LOCALAPPDATA%\LocalClip\rewind\`.
- The host emits `save_failed {save_id, reason}` for every rejected save.
- The host's catch-all reply carries the parsed id. `send_json_line` uses `dump(-1, ' ', false, json::error_handler_t::replace)`.
- `start_capture` accepts:
  - `game_audio` (bool), which adds `wasapi_process_output_capture` for the target window's exe on a new track named "Game";
  - `monitor_id` (string, preferred over index);
  - `buffer_mb` (int).
- Host audio levels (needed for the title-bar meters and the silent-mic banner):
  - The host attaches an OBS volmeter to each audio source.
  - Command `set_meters {enabled: bool}`. While enabled, the host emits `levels {game, mic, system}` (peak dB) at 10 Hz. The client enables it only while the window is visible.
  - Regardless of `set_meters`, the host emits `audio_silent {source}` once a source has stayed below −60 dB for 120 s while armed, and `audio_resumed {source}` when it recovers. This uses the existing volmeter callback, so there is no added polling.
  - Client events: `LevelsReceived(float game, float mic, float system)` and `AudioSilenceChanged(string source, bool silent)`.
- `CreateStartParameters` sends `monitor_id = settings.CaptureMonitorId`, `game_audio = settings.GameAudioEnabled`, and `buffer_mb = clamp(estimate * 1.25, 256, 1024)`. The estimate comes from `BitrateBudgetCalculator` or the existing settings estimate.

**Steps:**
- [ ] Write tests:
  - `TimedOutSave_IsSettledByLateFailureResponse`
  - `HandlerException_StillCompletesPendingSave`
  - `CreateStartParameters_IncludesMonitorIdGameAudioAndBuffer`
- [ ] Run them and confirm they fail.
- [ ] Implement. Late responses go to a per-id callback that settles `_pendingSaves`. Completion runs in a `finally` around the event handlers. Status polling stays client-driven.
- [ ] Run the tests and confirm they pass. Confirm `main.cpp` still compiles in CI (it is built by `scripts/build_package.ps1`). Keep the C++ change minimal and match the existing style.
- [ ] Commit.

### Task 5: Engine capabilities (rules)

**Files:**
- Create: `src/LocalClip.Core/Rules/GameNameResolver.cs`
- Create: `src/LocalClip.Core/Rules/MarkerMath.cs`
- Create: `src/LocalClip.Core/Rules/ClipDisplay.cs`
- Modify: `src/LocalClip.Core/Sharing/DiscordWebhook.cs`
- Tests: `GameNameResolverTests.cs`, `MarkerMathTests.cs`, `ClipDisplayTests.cs`, `WebhookTimeoutTests.cs`

**Interfaces (produces):**
- `GameNameResolver.Resolve(string exe, string windowTitle) -> string`:
  - Use a built-in map of about 60 popular PC games, matched on the exe file name case-insensitively.
  - Otherwise use the window title cleaned of " - ", "|" and version suffixes.
  - Otherwise use the exe name without its extension.
  - Otherwise return "".
- `MarkerMath.ToClipOffsets(IEnumerable<DateTime> markersUtc, DateTime saveUtc, double clipDurationSec) -> List<double>`. Offset = duration − (save − marker). Keep values in [0, duration], sorted.
- `ClipDisplay.AutoTitle(string game, DateTime createdLocal) -> string`. Returns `"{game} · {h:mm tt}"`, or `"Clip · {h:mm tt}"` when there is no game.
- `ClipDisplay.Subtitle(ClipMetadata c) -> string`:
  - when the title equals the auto title, `"{m:ss} · {height}p {fps}"`;
  - otherwise `"{game or SourceLabel} · {h:mm tt}"`.
- `DiscordWebhookClient.TimeoutFor(long bytes) -> TimeSpan` = clamp(15 s + bytes / 250,000 B/s, 30 s, 15 min). HTTP 413 maps to the message `"Too large for this server. Pick a smaller size."`.

**Steps:**
- [ ] Write tests:
  - `Resolve_KnownExes`:
    - `VALORANT-Win64-Shipping.exe` gives "Valorant";
    - `cs2.exe` gives "Counter-Strike 2";
    - `r5apex.exe` gives "Apex Legends";
    - `FortniteClient-Win64-Shipping.exe` gives "Fortnite".
  - `Resolve_FallsBackToCleanTitle`: ("MyGame.exe", "My Game - v1.2") gives "My Game".
  - `ToClipOffsets_DropsOutOfWindow`
  - `Subtitle_AutoTitled_ShowsDurationAndResolution`
  - `TimeoutFor_ScalesWithSize`
  - `Webhook413_MapsToFriendlyMessage` (use the existing mock in `WebhookMockTests`)
- [ ] Run them and confirm they fail.
- [ ] Implement.
- [ ] Run the tests and confirm they pass.
- [ ] Commit.

### Task 6: Storage cap, usage, shelf and idle rules

**Files:**
- Create: `src/LocalClip.Core/Rules/StorageCapPlanner.cs`
- Create: `src/LocalClip.Core/Storage/StorageUsage.cs`
- Create: `src/LocalClip.Core/Rules/ShelfGrouping.cs`
- Create: `src/LocalClip.Core/Rules/IdleRules.cs`
- Tests: matching `*Tests.cs`

**Interfaces (produces):**
- `StorageCapPlanner.SelectForRemoval(IEnumerable<ClipMetadata> clips, long usedBytes, long capBytes) -> IReadOnlyList<ClipMetadata>`. Picks oldest first, only `SourceKind == "Flick"` and `!IsFavorite`, until `used − Σ ≤ cap`. Each clip counts its original plus its export bytes.
- `StorageUsage.Measure(string originalsDir, string exportsDir, string cacheDir) -> StorageBreakdown` with fields `long OriginalsBytes, ExportsBytes, CacheBytes, DriveTotalBytes, DriveFreeBytes; string DriveName`.
- `ShelfGrouping.Group(IEnumerable<ClipMetadata> clips, DateTime nowLocal) -> IReadOnlyList<ShelfGroup>` with `ShelfGroup { string Header; IReadOnlyList<ClipMetadata> Clips }`. Headers are "Today", "Yesterday", then `ddd d MMM` (en-US). Order is newest first, both across groups and inside each group.
- `IdleRules.IsIdle(bool replayArmed, bool flickForeground, bool foregroundFullscreen, TimeSpan userInactive) -> bool`, following spec §6.2.

**Steps:**
- [ ] Write tests:
  - `SelectForRemoval_OldestFirstUntilUnderCap`
  - `SelectForRemoval_SkipsFavoritesAndImported`
  - `Measure_SumsDirectories` (temp dirs)
  - `Group_TodayYesterdayThenDates`
  - `IsIdle_TrueWhenReplayOff`
  - `IsIdle_FalseWhenFullscreenGameWithReplayOn`
- [ ] Run them and confirm they fail.
- [ ] Implement.
- [ ] Run the tests and confirm they pass.
- [ ] Commit.

## Phase B: Theme (one agent, separate worktree, runs alongside Phase A)

### Task 7: Token theme and base control styles

**Files:**
- Rewrite: `src/LocalClip.App/Resources/Theme/Flick.Colors.xaml`, `Flick.Typography.xaml`, `Flick.Metrics.xaml`, `Flick.Controls.xaml`, `Flick.Chrome.xaml`, `Flick.Icons.xaml`
- Create: `src/LocalClip.App/Views/Components/HorizonBand.xaml(.cs)`

**Interfaces (produces).** Resource keys used by every later view. Keep the `Flick.` prefix.

- **Brushes** (values from spec §4 or the prototype `:root`):
  - `Flick.Brush.Canvas`, `Surface` (72% translucent), `SurfaceSolid`, `Raised`, `Hover`, `Pressed`
  - `Stroke`, `Divider`
  - `Text1`, `Text2`, `Text3`
  - `Accent`, `Success`, `Warning`, `Danger`
  - `Sunset` (horizontal 5-stop), `Primary`, `PrimaryHover`
- **Text styles:**
  - `Flick.Text.Display` 28 Semibold, `Title` 20 Semibold, `Subtitle` 16 Semibold
  - `BodyStrong` 14 Semibold, `Body` 14, `Caption` 12 (Text3)
  - Fonts are "Segoe UI Variable Display" for Display/Title/Subtitle and "Segoe UI Variable Text" for the rest. Use `Typography.NumeralAlignment="Tabular"` on `Flick.Text.Numeric`.
- **Buttons:** `Flick.Button.Primary` (36 high, Primary gradient, white text), `Secondary`, `Subtle`, `Icon` (32×32).
- **Other controls:**
  - `Flick.Toggle` (CheckBox as a 40×20 switch)
  - `Flick.Chip` (RadioButton pill), `Flick.Segmented` (ListBox / RadioButton group)
  - `Flick.Slider`, `Flick.ComboBox`, `Flick.TextBox`, `Flick.Expander`, `Flick.ScrollBar`
  - `Flick.ContextMenu`, `Flick.ToolTip`, `Flick.Card` (Border: Surface, Stroke, CornerRadius 12)
- **Metrics:** spacing `Flick.Space.4…48` and radii `Flick.Radius.Control=8`, `Card=12`, `Toast=16`.
- **Icons:** stroke `Geometry` resources. Use the existing ones and add the prototype set: search, gear, rewind, star, check, drag, copy, folder, back, play, pause, more, warn, chevron, speaker, mute, record, mic, key, disk, share, app, info, trash.
- **`HorizonBand` UserControl:** DPs `double Progress` (0–1) and `bool ShowStripes`. A 4 px Sunset fill with 1 px dark stripes every 23 px. It must be static: no animation.
- **Implicit styles:** keep implicit styles for Button, TextBlock (`Body`), ScrollBar and ToolTip so unstyled controls inherit the theme.
- **Focus:** a 2 px Accent focus visual with offset 2 on every interactive style.
- **Disabled:** 45% opacity.

**Steps:**
- [ ] Implement the dictionaries and `HorizonBand`. Update `DesignSystemPreviewWindow.xaml` to show every style, since the render harness can capture it.
- [ ] Build (Global Constraints). Expected: 0/0. Views that reference removed keys are fine at this stage, because Phase C replaces them. Keep `x:Key` aliases for any old key that `ToastOverlayWindow`, `SettingsWindow` or `MainWindow` still use, so the intermediate build renders.
- [ ] Commit `feat(ui): sunset glass token theme and control styles`.

## Phase C: App layer (sequential, main checkout, after A and B are merged)

### Task 8: App services, single instance, global handlers

**Files:**
- Create in `src/LocalClip.App/Services/`:
  - `CaptureService.cs` (owns `CaptureHostClient`, the status poll with an in-flight guard, 1 s visible / 5 s hidden, hotkeys and markers)
  - `LibraryService.cs` (`ClipStorage`, a debounced 500 ms background index writer, a thumbnail LRU of 200 entries keyed by path and mtime and decoded off-thread, sprite-strip jobs, the storage cap after each save)
  - `ShareService.cs` (export queue, auto-prepare when idle, `CopyToClipboard(clip)`, `CreateDragData(clip) -> DataObject` with CF_HDROP and an `IDragSourceHelper.InitializeFromBitmap` thumbnail drag image)
  - `IdleMonitor.cs` (uses `IdleRules`: `GetForegroundWindow`, the monitor rect for full screen, `GetLastInputInfo`, polled every 3 s only while the app is hidden or idle work is queued)
  - `AppSettingsService.cs` (auto-save debounced 300 ms, raises `Changed`)
  - `SingleInstance.cs` (named mutex plus a named `EventWaitHandle` "Local\\Flick.Activate" that calls `ShowAndRestoreWindow`)
- Modify: `App.xaml.cs`
  - Register `DispatcherUnhandledException`, `TaskScheduler.UnobservedTaskException` and `AppDomain.UnhandledException`. Log to `%LOCALAPPDATA%\LocalClip\logs\flick.log` and raise `NotificationService.ShowBanner(Danger, "Something went wrong. Flick recovered.", ...)`.
- Modify: `Services/FlickNotificationService.cs`
  - Banners plus toast.
  - The chime plays after the save is acknowledged.
  - A distinct failure sound.
  - Webhook results go through the toast, never through `FlickDialog`.
- Modify: `Hotkeys/HotkeyManager.cs`
  - Register extra save-length hotkeys, Mark moment and Rewind.
  - `RegisterResult` reports a failure per chord.
  - Hotkeys are blocked only while `FlickDialog.IsOpen && dialog owner is visible`.

**Interfaces (produces):**
- `CaptureService`:
  - properties `CaptureState State`, `double BufferSeconds`, `double BufferFill`, `string? FaultReason`, `float GameLevel`, `float MicLevel`;
  - events `StateChanged`, `ClipSaved(ClipMetadata)`, `SaveFailed(string reason)`;
  - methods `ToggleReplayAsync()`, `SaveClipAsync(int? lastSeconds = null)`, `RewindAsync() -> Task<ClipMetadata?>`.
- `LibraryService`:
  - `ObservableCollection<ClipMetadata> Clips`;
  - `Task<ClipMetadata> RegisterSavedAsync(ReplaySavedInfo)` (resolves the game name, sets the auto title, applies markers);
  - `RenameAsync`, `SetFavorite`, `DeleteAsync(IEnumerable<ClipMetadata>) -> UndoToken`, `UndoDelete(UndoToken)`;
  - `GetThumbnailAsync(clip)`, `GetSpriteAsync(clip)`;
  - `StorageBreakdown MeasureUsage()`.
- `ShareService`:
  - `Task<string?> EnsureShareFileAsync(ClipMetadata, int targetMb, IProgress<double>?, CancellationToken)`;
  - `bool TryGetReady(ClipMetadata, int targetMb, out string path)`;
  - `Task CopyForDiscordAsync(ClipMetadata)`;
  - `DataObject CreateDragData(string path, BitmapSource? thumb)`.

**Steps:**
- [ ] Implement the services. Move the corresponding logic out of `MainViewModel` and `MainWindow.xaml.cs`. Do not duplicate it.
- [ ] Fix audit App items 1, 3–9 (spec §7, App layer) inside these services. IPC handlers use `Dispatcher.BeginInvoke`.
- [ ] Build: 0/0. Run the Core tests (baseline).
- [ ] Commit.

### Task 9: Shell window and Shelf

**Files:**
- Rewrite: `MainWindow.xaml(.cs)`
  - WindowChrome title bar 52 high: brand, search (Ctrl+F), status pill, Rewind, Save clip, gear, caption buttons.
  - `HorizonBand` bound to `BufferFill`.
  - Banner host.
  - A `ContentControl` that switches between Shelf, Editor and Settings.
  - Mica via `FlickBackdropService`.
- Create:
  - `ViewModels/ShellViewModel.cs`, `ViewModels/ShelfViewModel.cs`
  - `Views/ShelfView.xaml(.cs)`
  - `Views/Components/ClipCard.xaml(.cs)`, `StatusPill.xaml(.cs)` (includes mini game/mic meters), `Banner.xaml(.cs)`, `LevelMeter.xaml(.cs)`
- Modify: `Services/` tray icon state (off, on, fault) and menu (spec §5.6).
- Delete:
  - `ViewModels/MainViewModel.cs`, once its logic has moved to the services and view models;
  - `Views/ConnectedFoldersWindow.*`, which is folded into Storage in Task 11.

**Interfaces:**
- **Consumes:** Task 8 services, Task 6 `ShelfGrouping`, Task 5 `ClipDisplay`.
- **Produces:**
  - `ShellViewModel.Navigate(Page page, ClipMetadata? clip = null)`, where `enum Page { Shelf, Editor, Settings }`;
  - `ShellViewModel.ShowBanner(BannerKind kind, string text, string? actionLabel, Action? action)`.

**Steps:**
- [ ] Shelf (spec §5.2):
  - Chips: All, Favorites, then games (max 6). Sort. Import folder.
  - Virtualized grouped grid: a `ListBox` with `VirtualizingWrapPanel`-like behaviour. Use an `ItemsControl` per group inside a virtualizing `ScrollViewer` when the clip count is under 500, otherwise a flat virtualized list with headers.
  - Card states: Ready chip, Preparing progress (HorizonBand), star, duration.
  - Hover scrub from the sprite strip, falling back to the static thumbnail.
  - Keys: Enter or double-click opens; Ctrl+C copies; Delete with Undo snackbar; F2 renames inline; Space quick-look.
  - Multi-select. Context menu.
  - Drag-out with a 4 px threshold. When ready, `DoDragDrop(CreateDragData)`. Otherwise call `EnsureShareFileAsync` and show progress on the card. Spec copy: "Preparing for Discord…".
- [ ] First-run empty state (spec §5.2 copy, verbatim from the prototype). Set `HasCompletedFirstRun` once the first clip exists.
- [ ] When the window is hidden: release the player, stop the timers, switch the poll to 5 s.
- [ ] Build: 0/0.
- [ ] Commit.

### Task 10: Editor and Rewind

**Files:**
- Create:
  - `ViewModels/EditorViewModel.cs`
  - `Views/EditorView.xaml(.cs)`
  - `Views/Components/TrimTimeline.xaml(.cs)`, replacing `TrimRangeControl`: a filmstrip of 12 frames from `GetSpriteAsync`, handles, sunset selection band, markers, playhead
  - `Views/Components/DragTile.xaml(.cs)`
- Delete: `Views/Components/TrimRangeControl.*`

**Steps:**
- [ ] Implement spec §5.3:
  - Dragging a handle scrubs the video, and playback loops within the trim range.
  - Keys: Space/K, J/L ±5 s, `,`/`.` frame step, I/O, Shift+arrows nudge 0.1 s, Ctrl+C, Enter = Export & copy, Esc = back.
  - Speed 0.5×/1×/2× (preview only).
  - Original/Export toggle.
  - Share panel: segmented 10/20/50/Custom, Export & copy, DragTile ("Exporting… 62%", then "Drag to Discord · 18.4 MB"), Show in folder, a "Post with webhook" expander that reuses the existing webhook flow.
  - Audio rows with the track name, a mute toggle and a gain slider. WPF can't expose playback levels, so the editor has no live meter. The default mix is Game + Mic when a "Game" track exists.
  - Details.
  - A stale export never closes the panel (audit item 2).
- [ ] Rewind mode: header "Rewind · last {m:ss}". Keep selection = stream-copy trim into Originals, then register. Discard deletes the temp file. On startup, delete rewind files older than 24 h.
- [ ] Build: 0/0.
- [ ] Commit.

### Task 11: Settings pages, toast, auto-arm

**Files:**
- Rewrite: `Views/SettingsWindow.xaml(.cs)` → `Views/Settings/SettingsView.xaml(.cs)`, plus one page per section:
  - `RecordingPage`, `AudioPage`, `ShortcutsPage`, `StoragePage`, `SharingPage`, `GeneralPage`, `AboutPage`
- Create:
  - `Views/Components/SettingRow.xaml(.cs)` (Title, Description, Content)
  - `KeyChip.xaml(.cs)`
  - `StorageBar.xaml(.cs)`
  - `ViewModels/SettingsViewModel.cs`
- Rewrite: `Views/ToastOverlayWindow.xaml(.cs)`
  - Acrylic (`DWMSBT_TRANSIENTWINDOW`), `WS_EX_NOACTIVATE`.
  - Copy for Discord and Open actions.
  - Shows for 4 s; hovering pauses it.
  - Danger variant.
  - Positioned on the game's monitor.
  - Created lazily.
- Delete: `Views/Components/FlickClipToast.*` if it is superseded.
- Modify: `Services/FlickBackdropService.cs`: add `TryApplyAcrylic(Window)`.
- Create: `Services/AutoArmService.cs`. Checks the foreground exe every 3 s, only when `AutoArmGameExes` is non-empty. Arms on match and disarms when the process exits.

**Steps:**
- [ ] Implement spec §5.4. Every page follows the hierarchy:
  - Display title, then a one-line lede;
  - a Subtitle group heading, then a Card of SettingRows.
  - Changes apply instantly through `AppSettingsService`.
  - No Save/Cancel. "Restore defaults" per page, with a confirmation.
- [ ] Add the "Changes apply next time replay starts." note while replay is on.
- [ ] Shortcuts:
  - KeyChip records the chord.
  - Duplicate chords within Flick show "Already used by {name}".
  - A registration failure shows "{chord} is used by another app. Pick a different shortcut."
- [ ] Storage: StorageBar plus legend, Locations, the linked-folder manage list inline, the storage cap toggle and slider, Clear cache.
- [ ] Recording: the "Start replay automatically for…" game list, picked from `GameExe` values seen in the library.
- [ ] Toast per spec §5.5.
- [ ] Build: 0/0.
- [ ] Commit.

### Task 12: Render harness, docs, cleanup

**Files:**
- Modify: `tools/Flick.UiRender/**`. Render the following with synthetic fixtures, labelled synthetic:
  - shelf (populated, first run, filtered);
  - editor (normal, exporting, rewind);
  - every settings page;
  - toast (saved, failed);
  - banner.
- Modify: `docs/USER-GUIDE.md` and `README.md` feature list. Use only real capabilities; invent no benchmarks.
- Modify: `scripts/check_gui_*.ps1`. Delete or retire checks that assert old XAML names, so CI stays green. Update `.github/workflows/ci.yml` only if a script it calls is removed.

**Steps:**
- [ ] Implement.
- [ ] Build: 0/0. Run the Core tests.
- [ ] Push the branch and run `gh workflow run render-ui.yml --ref feat/flick-redesign`.
- [ ] Download the artifact and inspect every PNG.
- [ ] Commit.

## Phase D: Verify and review (controller)

- [ ] Fix the visual issues from the renders. Batch them, then do one re-render round.
- [ ] Run a whole-branch code review (superpowers:requesting-code-review) and fix Critical and Important findings.
- [ ] Run the impeccable finish reviewer on the renders against the spec and prototype.
- [ ] Write the final report for the user, including a hardware test checklist covering: game audio track, AMF/QSV export, Rewind, chime exclusion, drag into Discord, auto-arm.
