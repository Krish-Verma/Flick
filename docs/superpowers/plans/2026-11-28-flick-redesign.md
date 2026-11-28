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

## Phase C: App layer (re-grounded on current main, 2026-11-28)

> Supersedes the earlier Tasks 8–12. The branch is rebased on `origin/main` 7e2c18c. Spec §12 is binding.
>
> Main's App has these large pieces:
> - `MainWindow.xaml` (690 lines) and `.cs` (1679, plus partials);
> - `MainViewModel.cs` (2285, plus 9 partials of about 1600);
> - `SettingsWindow` (480 + 987, plus Audio and Games partials).
>
> Main's App.Tests (WPF, run on Windows CI) reflect on these. Rule: new behaviour goes into focused services and child view models. Existing MainViewModel partials may stay as the coordinating shell, but code is MOVED, never duplicated. App.Tests that assert removed UI or the draft settings model are updated or replaced in the same task. They must still compile (`dotnet build LocalClip.slnx`).

### Task 8: Zero-setup game detection and automatic game audio

**Files**
- Create `src/LocalClip.Core/GameDetection/AutoGameRecognizer.cs`.
- Create `src/LocalClip.App/Services/ForegroundGameProbe.cs`. It P/Invokes `GetForegroundWindow`, `GetWindowThreadProcessId`, `QueryFullProcessImageName`, the window rect and DWM cloaked state.
- Modify `MainViewModel.GameAutomation.cs`, `MainViewModel.BackgroundReplay.cs`, `Core/Models/Settings.cs` and `Core/Audio/AudioCapture.cs` (where the identity is chosen).
- Test: `tests/LocalClip.Core.Tests/AutoGameRecognizerTests.cs`.

**Interfaces**
- `AutoGameRecognizer.Recognize(string exePath, string windowTitle, int width, int height, bool isFlick, bool isElevated) -> RecognizedGame?`
  - `RecognizedGame` is `record RecognizedGame(string Name, string ExecutablePath, GameRecognitionSource Source)`.
  - `GameRecognitionSource` is `{ KnownTitle, LauncherLibrary, ApprovedProfile }`.
  - An approved profile wins. Otherwise use the `GameNameResolver` known map, otherwise the launcher-library roots. The folder name under the library root gives the name (for example `steamapps\common\Apex Legends\r5apex.exe` gives "Apex Legends").
  - The launcher-library roots are matched case-insensitively, anywhere in the path:
    - `\steamapps\common\`
    - `\Epic Games\`
    - `\Riot Games\`
    - `\Battle.net\` and `\Blizzard\`
    - `\EA Games\` and `\Electronic Arts\`
    - `\Ubisoft Game Launcher\games\`
    - `\XboxGames\`
    - `\GOG Galaxy\Games\`
  - Excluded exe names: launchers, overlays and anti-cheat, including `steam.exe`, `steamwebhelper.exe`, `EpicGamesLauncher.exe`, `RiotClientServices.exe`, `Battle.net.exe`, `EADesktop.exe`, `UbisoftConnect.exe`, `EasyAntiCheat*.exe`, `vgtray.exe`, `CrashReport*.exe` and `UnityCrashHandler*.exe`.
  - The window must be at least 640×360, not Flick and not elevated.
- New settings: `bool AutoStartReplayForGames = false` (turned on in first-run setup) and `bool SeparateGameAudioAutomatically = true`.
  - `GameDetectionEnabled` stays as the master switch. Migrate it so that `AutoStartReplayForGames` mirrors it when it is already true.
- Polling uses `ForegroundGameProbe` every 3 s, and only while `AutoStartReplayForGames` is on or replay is armed. It replaces the EnumWindows scan for auto-start. Main's eligibility, suppression and `AutomaticReplaySession` rules stay.
- Automatic audio: when replay starts for a recognised game, `SeparateGameAudioAutomatically` is true and the user has no explicit `GameAudioSource`, use that process's `AudioProcessIdentity` for the Game role. The setting is not persisted. It is a session choice.

**Steps**
- [ ] Write the tests:
  - `Recognize_KnownExe`
  - `Recognize_SteamLibraryFolderName`
  - `Recognize_ExcludesLaunchers`
  - `Recognize_ApprovedProfileWins`
  - `Recognize_RejectsSmallOrFlickOrElevated`
- [ ] Confirm they fail (RED).
- [ ] Implement until they pass (GREEN).
- [ ] Wire the probe, the auto-start and the automatic audio.
- [ ] Build 0/0. The full Core suite shows only main's baseline failures.
- [ ] Commit.

### Task 9: Services, instant-apply settings, never-fail-silently, hotkeys, storage cap

**Files**
- Create in `src/LocalClip.App/Services/`:
  - `AppSettingsService.cs`: holds the live `AppSettings`. `Update(Action<AppSettings>)` validates, then saves with a 300 ms debounce through main's reviewed save path, and raises `Changed`. A load from `.bak` or `RequiresExplicitSettingsSave` puts up a banner, not a draft.
  - `BannerService.cs`: an observable queue of `{ Kind, Text, ActionLabel, Action, Key }`, de-duplicated by `Key`.
  - `StorageService.cs`:
    - `Measure()` runs `StorageUsage` off-thread.
    - `ApplyCapAsync()` runs `StorageCapPlanner` and sends the selected clips to the Recycle Bin via `ClipStorage.DeleteClip(moveToRecycleBin: true)`.
    - A low-disk check runs on every save and at startup, with a threshold under 5 GB free.
  - `ShareService.cs`, built from `MainViewModel.Share.cs` logic plus the new pieces:
    - `EnsureShareFileAsync`
    - `CopyForDiscordAsync`
    - `CreateDragData(path, thumb)`: CF_HDROP plus an `IDragSourceHelper` drag image.
    - Idle auto-prepare via `IdleRules`.
- Modify:
  - `Hotkeys/HotkeyManager.cs`: register `ExtraSaveHotkeys` (save, then set a non-destructive trim to the last N seconds), `MarkMomentHotkey` (record a UTC timestamp, then on save turn it into `ClipMarker`s via `MarkerMath`) and `RewindHotkey`. Report per-chord registration failures, replacing the MessageBox with a banner and a Shortcuts-page error.
  - Tray, in `MainWindow.xaml.cs SetupSystemTray`: icon state (off / on / fault), with three icons generated from the logo (grey, normal, plus a red dot or amber badge) and cached.
  - `FlickNotificationService`: on save failure, show a Danger toast and play the failure sound when `FailureSoundEnabled`. Subscribe `AudioSilenceChanged`, so a silent mic raises the banner "Your microphone hasn't picked up sound for 2 minutes." with the action "Check audio".
  - Set `ClipExporter.PreferredCaptureEncoderId` from `CaptureHostClient.CurrentProfile`. Ledger carry: it is not wired yet.
  - Saves registered from `ReplaySavedInfo.IsTemp == true` (Rewind) are NOT indexed as originals.

**Steps**
- [ ] Add Core tests for any new pure logic you extract, such as save-length trim maths and the low-disk threshold.
- [ ] Implement.
- [ ] Update the App.Tests affected by the MessageBox-to-banner change.
- [ ] Build 0/0 and run the tests.
- [ ] Commit.

### Task 10: Shell and Shelf (spec §5.1, §5.2, §12; prototype screens "Shelf" and "First run")

**Files**
- Rewrite `MainWindow.xaml(.cs)` as the new shell:
  - a WindowChrome title bar;
  - the status pill, which opens a small menu with capture source, quality and Recording Health (main's `RecordingHealthPanel` stays reachable from it);
  - the Rewind and Save clip buttons;
  - the gear and caption buttons;
  - a `HorizonBand` bound to buffer fill;
  - the banner host;
  - a content host switching between Shelf, Editor and Settings.
- Create:
  - `ViewModels/ShelfViewModel.cs`
  - `Views/ShelfView.xaml(.cs)`
  - `Views/Components/ClipCard.xaml(.cs)`, `StatusPill.xaml(.cs)`, `Banner.xaml(.cs)` and `FirstRunCard.xaml(.cs)`

**What the shelf must do**
- Use `ShelfGrouping` and `ClipDisplay`. Reconcile the title format: keep main's `ClipTitleRules` at registration, and make `ClipDisplay.Subtitle` recognise main's auto-titles.
- Chips: All, Favorites, then games (max 6); a source filter; sort; search (Ctrl+F); Import folder (main's connected folders).
- Cards: hover scrub from idle-generated sprites (`ClipLibraryPaths.SpritePathFor`; ffmpeg 10 frames at 160 px wide, at BelowNormal priority, one at a time, only while idle).
  - Show a Ready chip, a Preparing progress bar (HorizonBand) and a star.
  - Drag-out from any card.
- Keys: Ctrl+C copies, Delete deletes with an Undo snackbar, F2 renames, Space opens quick look, Enter opens the clip.
- Multi-select with batch delete, favorite and export.
- A context menu that keeps main's Details (game label, tags).
- First-run setup per the prototype:
  - step 1: capture source;
  - step 2: save shortcut;
  - step 3: a "Start replay automatically when I launch a game" toggle, on by default, plus a Start replay button;
  - the line "Everything stays on this PC. No account, no uploads, no ads."
  - It sets `HasCompletedFirstRun`.
- Every window root uses `Style="{StaticResource Flick.Window}"`.
- While the window is hidden: release the player, stop timers, and poll every 5 s.

**Steps**
- [ ] Implement.
- [ ] Update the App.Tests that reference removed controls.
- [ ] Build 0/0.
- [ ] Commit.

### Task 11: Editor (spec §5.3, §12 item 14; prototype screen "Editor")

**Files**
- Create `ViewModels/EditorViewModel.cs` and `Views/EditorView.xaml(.cs)`.
- Restyle or reuse main's `TrimRangeControl` with the filmstrip, the sunset selection band and markers.
- Create `Views/Components/DragTile.xaml(.cs)`.

**Steps**
- [ ] Lay out the video, transport and timeline on the left, and a 320 px glass side panel on the right with three sections:
  - Share: main's size and aspect presets plus "Fill (crop)" for 9:16; Export & copy; the drag tile; Show in folder; Recent exports; Post with webhook (advanced).
  - Audio: main's per-track mute and volume, "Preview mix", and roles.
  - Details: game label, tags, markers list, file info.
- [ ] Keep main's keys (I/O, M, Ctrl+Z, arrows). Add:
  - J/K/L, `,` and `.`, Space, Enter (Export & copy) and Esc (back);
  - loop within the trim range;
  - 0.5×/1×/2× preview speed;
  - "Save frame as PNG": ffmpeg grabs the current frame into the exports folder.
- [ ] Rewind mode:
  - header "Rewind · last m:ss";
  - Keep selection does a stream-copy trim into Originals and registers it;
  - Discard deletes the temp file;
  - at startup, sweep rewind temp files older than 24 h and every `*.rewind-part`.
- [ ] A stale export never closes the panel.
- [ ] Build 0/0.
- [ ] Commit.

### Task 12: Settings with instant apply, plus the toast

**Files**
- Rewrite `Views/SettingsWindow.*` as `Views/Settings/SettingsView.xaml(.cs)` plus one page per section:
  - Recording, Games, Audio, Shortcuts, Storage, Sharing, General, About.
- Create `Components/SettingRow`, `KeyChip` and `StorageBar`.
- Rewrite `ToastOverlayWindow` (Acrylic, `WS_EX_NOACTIVATE`, Copy for Discord / Open, 4 s with hover-pause, Danger variant).
- Fold `ConnectedFoldersWindow` into Storage, then delete it.

**Steps**
- [ ] Every page has the same hierarchy:
  - Display title;
  - a one-line lede;
  - a Subtitle group heading;
  - a Card of SettingRows, each with a Body-strong name and one Caption help line.
- [ ] All changes go through `AppSettingsService` (instant). No Save or Cancel. Restore defaults per page, with a confirmation.
- [ ] Show the note "Changes apply next time replay starts." while replay is on.
- [ ] Games page:
  - the detected-games list (from the recognizer plus the library's `GameExe` values), each with an Ignore toggle;
  - per-game override rows (main's profile fields);
  - an "Add a game Flick missed" picker.
- [ ] Audio page:
  - "Record game audio separately" (automatic);
  - main's Separated/SystemFallback controls folded under an Advanced expander;
  - live meters while the page is open (`SetMetersAsync`).
- [ ] Shortcuts page: KeyChips for Save clip, the two save-length slots, Mark moment, Rewind and Start/stop replay, with inline conflict errors.
- [ ] Storage page: StorageBar plus legend, locations, linked folders inline, the cap toggle and slider (with a warning when the cap can't be met because favorites or imported clips fill it), and Clear cache.
- [ ] General page: startup and tray, notifications and sounds, updates (main's updater UI, restyled).
- [ ] About page: version, licences, uninstall.
- [ ] Replace the draft-model App.Tests (SettingsStagingTests and similar) with instant-apply tests.
- [ ] Build 0/0.
- [ ] Commit.

### Task 13: Render harness, docs and cleanup

**Files:** `tools/Flick.UiRender/**`, `docs/USER-GUIDE.md`, `README.md` and `scripts/check_gui_*.ps1`.

**Steps**
- [ ] Update the fixtures to render:
  - Shelf: populated, first run, filtered, multi-select, banner.
  - Editor: normal, exporting, rewind.
  - Every settings page, at wide and minimum sizes.
  - Toast: saved and failed.
  - The status-pill menu.
- [ ] Remove fixtures for views that no longer exist.
- [ ] Update the docs. Real capabilities only.
- [ ] Build all the tools.
- [ ] Push, run `render-ui.yml`, then review every PNG.
- [ ] Commit.

## Phase D: Verify and review (controller)

- [ ] Fix the visual issues from the renders. Batch them, then do one re-render round.
- [ ] Run a whole-branch code review (superpowers:requesting-code-review) and fix Critical and Important findings.
- [ ] Run the impeccable finish reviewer on the renders against the spec and prototype.
- [ ] Write the final report for the user, including a hardware test checklist covering: game audio track, AMF/QSV export, Rewind, chime exclusion, drag into Discord, auto-arm.
