# Flick 1.1 redesign: design spec

Date: 2026-11-28 · Branch: `feat/flick-redesign` · Status: approved to build (the user said "build the final polished version… I'll test it later")

## 1. Intent

Flick works, but the UI makes the core loop slow and confusing. The core loop is: hotkey → clip → Discord. This redesign rebuilds the UI around that loop. It also fixes the reliability bugs found in the audit, speeds up exports, and adds the capabilities that users of competing clippers praise or ask for. Lightweight-while-gaming is the hard constraint: nothing added may cost measurable CPU or GPU while a game is running.

Product context lives in `PRODUCT.md`. Research inputs: two audits (UI layer; core/capture) and three web research passes (competitor UX, user complaints, QoL features). Their findings are summarized in §9.

## 2. Goals, non-goals, anti-goals

**Goals**
- **Shelf-first main screen.** Recent clips are grouped by day and game. You drag any card straight into Discord, and Ctrl+C on a card puts the file on the clipboard.
- **Instant share.** If the Discord-sized MP4 isn't ready when you drag, Flick exports it on the spot and shows progress on the card. When idle, Flick prepares it ahead of time.
- **Never fail silently.** A banner and the tray icon show replay stopping, encoder failure, low disk or silent audio. Every save is confirmed.
- **Clear hierarchy everywhere.** A strict type scale; Settings rebuilt as Windows 11–style setting rows that apply instantly.
- **Visual identity.** Sunset/Vice purple palette from the logo, a dark scene, and Mica plus Acrylic glass composited by the OS.
- **Capabilities:**
  - auto-name clips by game;
  - a game-only audio track;
  - the save chime kept out of clips;
  - Rewind (scrub back through the live buffer);
  - a "mark moment" hotkey;
  - favorites;
  - a storage visualizer with an opt-in cap;
  - faster exports (AMD/Intel hardware, stream copy, GPU decode).
- **Reliability:** every High and Medium audit finding is fixed (§7).

**Non-goals**
- Cloud hosting, accounts, share links, social feeds.
- Auto-clipping or AI event detection.
- An in-game overlay.
- macOS or Linux.
- Moving the UI to another framework (WinUI 3 or Avalonia were considered and rejected; see §3).

**Anti-goals** (the work fails if any of these happen, even if it "works")
- Any always-running animation, render loop or poll that keeps working while Flick is hidden in the tray.
- Glass or blur done in WPF (BitmapEffects or BlurEffect on content). Only DWM backdrops are allowed.
- Background encoding while a game is in the foreground with replay armed (unless the user explicitly triggers it).
- Settings that need a separate Save step, or more than one line of help text per setting.
- Losing or silently moving an original recording.

## 3. Approaches considered

| Approach | Trade-off | Verdict |
|---|---|---|
| **A. Rebuild the UI layer on the existing WPF core** | Split the monolithic `MainViewModel` (1,300 lines) and `MainWindow` code-behind (1,400 lines) into Shell, Shelf, Editor and Settings views and view models on a new token theme. Keeps the app light and the CI render harness working. Mica and Acrylic are nearly free. | **Chosen by the user** |
| B. Restyle in place | Faster, but the shelf-first flow and drag-from-anywhere fight the current editor-centric layout. The code-behind clutter remains. | Rejected |
| C. WinUI 3 / Avalonia | Native Acrylic controls, but a heavier runtime, a full rewrite and the loss of the render harness. Works against "lightweight". | Rejected |

## 4. Visual system

**Scene.** Gamers at night in a dim room, Flick beside or behind a game. This points to dark-only, a low-glare ground, and saturated colour reserved for state and action.

**Colour strategy: Restrained shell, committed signature.** The ground and surfaces are violet-tinted near-blacks. The logo's sunset gradient is the one saturated material. It appears only where the product is "alive":
- the replay buffer;
- trim selection;
- export progress;
- the primary action.

State colours (success, warning, danger) sit on top and only where they mean something.

| Token | Value | Use |
|---|---|---|
| Canvas | `#0D0A14` | Window ground (visible when Mica is unavailable) |
| Surface | `#16121F` at 72–100% | Panels and cards. Translucent over Mica. |
| Raised | `#221B2E` | Inputs, hovered rows |
| Hover / Pressed | `#2C2339` / `#352A44` | |
| Stroke | `#FFFFFF` at 8% | Card and panel outlines; dividers at 6% |
| Text primary | `#F5F0FA` | |
| Text secondary | `#BDB3CC` | |
| Text tertiary | `#A39AB5` | Metadata. Never used for body copy. |
| Sunset stops | `#F29A6B` `#E8577F` `#D63BAF` `#9A2BE0` `#5A27D9` | Brand gradient, from the logo |
| Accent | `#C77DFF` | Focus ring, selection, links, toggles |
| Primary action | Gradient `#BE3A7F → #862AD0` with white text (hover `#B5377A → #7E27C8`, pressed `#A83270 → #7323B8`; deeper, not lighter, so white text stays AA) | Save clip, Export & copy |
| Success / Warning / Danger | `#7FD8A8` / `#F2BE6B` / `#FF8A9F` | |

**Glass (cheap, OS-composited only)**
- **Main window:** Windows 11 **Mica** (`DWMSBT_MAINWINDOW`) through the existing `FlickBackdropService`. The client background is transparent and surfaces are translucent fills over it.
- **Transient windows** (toast, context menus, popups): **Acrylic** (`DWMSBT_TRANSIENTWINDOW`).
- **Fallback:** on Windows 10 or with transparency turned off, solid Canvas and Surface colours. Same layout, no feature loss.
- No WPF blur effects anywhere.

**Type.** Segoe UI Variable (the native Windows 11 face): Display optical size for titles, Text for everything else. Tabular numerals for times, sizes and durations.

| Role | Size / weight | Used for |
|---|---|---|
| Display | 28 / Semibold | Page titles (Settings section title, editor clip title) |
| Title | 20 / Semibold | Day headers on the shelf, panel titles |
| Subtitle | 16 / Semibold | Settings group headings, dialog titles |
| Body strong | 14 / Semibold | Setting names, card titles, buttons |
| Body | 14 / Regular | Values, descriptions where needed |
| Caption | 12 / Regular | Help line under a setting, card metadata, timestamps |

Rules:
- Sentence case everywhere (not Title Case).
- One help line per setting, at most.
- More space above a heading than below it.

**Spacing and shape**
- 4 px base grid: 4 / 8 / 12 / 16 / 24 / 32 / 48.
- Radius: 8 for controls, 12 for cards and panels, 16 for the toast. Pill radius only for toggle switches; chips and the status pill use the 8 px control radius.
- Hit targets ≥ 32 px (36 for primary).

**Signature move: the horizon band.** The logo's banded sunset becomes one recurring element, a 4 px horizon band in the sunset gradient. Thin 1 px dark bands crossing it echo the logo's stripes.
1. **Title bar.** The live replay buffer fills left to right as it accumulates, and stays full while armed.
2. **Editor timeline.** It fills the trim selection.
3. **Shelf card.** It is the export progress bar.

No other decoration.

**Motion**
- 120–200 ms ease-out for hover, press and panel open.
- Card hover scrub is user-driven, not animated.
- Everything is disabled when Windows "Show animations" is off.
- There are no loops, and the recording indicator dot is static.

## 5. Information architecture and screens

### 5.1 Shell: one window, custom title bar (WindowChrome)

```
┌──────────────────────────────────────────────────────────────────────────┐
│ ◐ Flick   [🔍 Search clips      ]   ● Replay on · 0:30 ▁▁▁▁▁▁▁   [Save clip]  ⚙  – □ × │
│ ▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔ horizon band (buffer fill) ▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔▔ │
├──────────────────────────────────────────────────────────────────────────┤
│  (banner area: only when something is wrong)                             │
│  Content: Shelf | Editor | Settings                                      │
└──────────────────────────────────────────────────────────────────────────┘
```

**Status pill.** Clicking it toggles replay. It has these states:
- `Replay off`: grey dot.
- `Starting…`
- `Replay on · 0:30`: success dot. Mini audio meters for game and mic appear only while the window is visible.
- `Saving…`
- `Replay stopped`: danger, with the reason as a tooltip.

**Other title-bar controls**
- Capture source and quality live in Settings → Recording, plus a small chevron menu on the pill. They are no longer a permanent toolbar dropdown.
- **Save clip** is the primary button. It is disabled with a tooltip "Start replay first" when replay is off.
- **Rewind** (⟲) sits beside Save when replay is on. It opens the live buffer in the editor.

### 5.2 Shelf (home)

- **Toolbar row:**
  - filter chips: `All`, `★ Favorites`, then one chip per game seen (max 6, then "More");
  - a `Flick | Imported` segmented filter folded into the chips menu;
  - sort (Newest / Oldest / Longest);
  - `Import folder`, a quiet button on the right.
- **Groups:** day headers (Today, Yesterday, Mon 24 Nov…), Title style. They are virtualized.
- **Card (16:9, ~240 px wide, responsive grid):**
  - thumbnail;
  - duration badge (bottom-right);
  - star (top-right, visible on hover or when set);
  - "Ready · 18.4 MB" chip when a Discord file exists;
  - title in Body strong, then `Game · 9:41 PM` as a Caption line below it.
- **Hover scrub.** Moving the cursor across the thumbnail shows frames from a 10-frame sprite strip. Strips are generated lazily and only when idle.
- **Selection and keys:**
  - Click selects; double-click or Enter opens the editor.
  - Ctrl+C copies the Discord file. It exports first if needed, with a toast "Copied, paste in Discord".
  - Delete sends the clip to the Recycle Bin, with Undo in a snackbar.
  - F2 renames.
  - Space previews the clip in a quick-look overlay.
- **Drag-out from the card:**
  - If the share file is ready, an OLE drag starts immediately with CF_HDROP and a thumbnail drag image (`IDragSourceHelper`).
  - If it isn't ready, no drag starts. The card shows "Preparing for Discord…" with the horizon band as progress and becomes draggable when done. This takes seconds with stream copy or hardware export.
- **Multi-select** (Ctrl/Shift) offers batch delete, favorite and export.
- **Context menu:** Open, Copy for Discord, Rename, Favorite, Show in Explorer, Export as…, Delete.
- **Empty state (first run):** a three-step card.
  1. "Pick what to record" (defaults to the primary display).
  2. "Your save shortcut is Alt+F10. Change it."
  3. "Start replay" as the primary button.
  Below it: "Local only. No account, no uploads." The card shows until the first clip exists.

### 5.3 Editor (opens over the shelf; Esc or ← returns)

```
← Clips   Clutch 1v3 ✎                                        ★   ⋯
┌───────────────────────────────────────────────┐ ┌───────────────────┐
│                                               │ │ Share             │
│                 video                         │ │ Size  10|20|50|…  │
│                                               │ │ [Export & copy]   │
│                                               │ │ ┌───────────────┐ │
└───────────────────────────────────────────────┘ │ │ ⇱ Drag to     │ │
 ▶  0:12.4 / 0:30.0        Original | Export  1×  │ │   Discord     │ │
 [filmstrip ▓▓▓[==== horizon band ====]▓▓▓]  ◆ ◆  │ └───────────────┘ │
  in 0:04.2   out 0:21.8   length 0:17.6          │ Audio             │
                                                  │ Game   ▮▮▮▯ 🔊 ── │
                                                  │ Mic    ▮▯▯▯ 🔊 ── │
                                                  │ System ▯▯▯▯ 🔇 ── │
                                                  └───────────────────┘
```

**Timeline**
- A filmstrip of 12 frames.
- Two trim handles, with the sunset horizon band between them.
- A playhead.
- ◆ markers from the Mark-moment hotkey.
- Dragging a handle scrubs the video to that frame.
- Playback loops within the trim range.

**Keys**

| Key | Action |
|---|---|
| Space or K | Play / pause |
| J / L | Back / forward 5 s |
| , / . | Frame step |
| I / O | Set in / out at the playhead |
| Shift+← / Shift+→ | Nudge the selected handle by 0.1 s |
| Ctrl+C | Copy for Discord |
| Esc | Back to the shelf |

**Side panel: glass card, 320 px, with three sections**
- **Share** (the primary job):
  - size segmented control `10 MB | 20 MB | 50 MB | Custom`, defaulting to 20 MB from Settings;
  - **Export & copy**, the primary button;
  - a large **drag tile** for the actual file, which shows "Exporting… 62%" and then "Drag to Discord · 18.4 MB";
  - Show in folder;
  - an `Advanced ▸` disclosure containing the webhook "Post to channel" (unchanged behaviour, still needs confirmation).
- **Audio:**
  - one row per track: name, a mute toggle and a gain slider (WPF exposes no playback levels; live meters live in the title bar and Settings → Audio);
  - the export mix defaults to Game + Mic when a game track exists, otherwise all tracks.
- **Details:** file name, resolution and fps, original size, created time, and an "Open original" link.

**Rewind mode.** The editor opens on a temporary snapshot of the live buffer.
- The header reads "Rewind · last 2:00", with buttons **Keep selection** (primary) and **Discard**.
- Kept snapshots become normal clips; discarded ones are deleted.
- Temp snapshots older than 24 h are cleaned up on startup.

### 5.4 Settings (full view, left section list)

**Layout**
- Section list on the left, 200 px: Recording, Audio, Shortcuts, Storage, Sharing, General, About.
- Content column, max 680 px.
- Display page title, then groups. Each group is a Subtitle heading followed by a stack of **setting rows** (glass cards with 1 px dividers).
- **Setting row:** name (Body strong) and one help line (Caption, tertiary) on the left, the control on the right. Expanders hold the advanced controls.
- **Changes apply instantly** and auto-save. Settings that only take effect on the next replay start show a single Caption note at the top of the page while replay is on: "Changes apply next time replay starts."
- There are no Save or Cancel buttons. "Restore defaults" sits at the bottom of each page, with confirmation.

**Pages**
- **Recording**
  - Capture source: Display picker with a refresh button, or Window.
  - Replay length: a slider from 15 to 120 s with a numeric value.
  - Quality preset: Performance 720p30, Balanced 1080p30, Smooth 1080p60, plus Custom (resolution, fps, bitrate).
  - Encoder: Auto, which shows the detected encoder. "Allow CPU fallback" is a toggle inside an expander.
  - Memory use: the estimated buffer size, with the buffer sized automatically.
- **Audio**
  - Game audio (new, per-app): on by default when a game window is the target.
  - System audio, with a device picker.
  - Microphone: off by default, with a device picker.
  - Each source has a live meter while this page is open.
  - Save sound: toggle, volume, and Preview.
- **Shortcuts**
  - Rows: Save clip, Start/stop replay, Mark moment (new), Rewind (new).
  - Each row shows a key-chip button. Clicking it records the next chord.
  - Conflicts are detected against Flick's own shortcuts, and registration failure is detected for other apps. Both show inline in Danger.
  - Changes apply immediately.
- **Storage**
  - **Visualizer:** one horizontal stacked bar for the clips drive, with segments for Flick originals, exports, cache and the rest of the disk, and a legend with sizes. Below it, a list of linked folders with sizes, marked "indexed, not managed".
  - Saved clips folder and Export folder, each with Change and Open.
  - Linked folders: the manage list inline. It is no longer a separate window.
  - **Storage cap:** off by default. When on, a size slider, plus the note "Oldest clips go to the Recycle Bin. Favorites are never removed."
  - Clear cache.
- **Sharing**
  - Default Discord size: 10 / 20 / 50 / 100 MB / Custom, defaulting to 20 MB.
  - "Prepare share file automatically": When idle (default) / Never.
  - "Copy after export" toggle.
  - Advanced expander: webhook channel label and URL. The DPAPI text stays as one help line.
- **General**
  - Start with Windows.
  - Close button minimizes to tray.
  - Clip saved notification and Save sound toggles.
  - Software updates: the existing updater UI, restyled.
- **About:** version, licences, privacy, Uninstall (unchanged behaviour).

### 5.5 Toast (clip saved)

- A small Acrylic window, bottom-right of the monitor the game is on. It is non-activating (`WS_EX_NOACTIVATE`).
- Contents: the logo, "Clip saved", and `Valorant · 0:30` in Caption, plus **Copy** and **Open** buttons.
- It shows for 4 s, and hovering pauses the timer.
- On failure it shows in a Danger variant, "Clip not saved", with the reason.
- The window is created lazily and destroyed after it closes.
- The save chime plays **after** the host acknowledges the save, so it is never in the clip just saved. When a game audio track exists, the default export excludes the system track, which also keeps chimes out of later clips.

### 5.6 Banners and tray

- **Banners** sit at the top of the content area: one line, an icon and an action button.

  | Condition | Action |
  |---|---|
  | Replay stopped: encoder failed | Retry |
  | Disk almost full (< 5 GB) | Open Storage |
  | Microphone hasn't picked up sound for 2 min | Check audio |
  | Clip library is read-only (index failed); restored from backup when possible | |

- **Tray icon:** grey logo when off, logo with a red dot when replay is on, a warning badge on a fault.
- **Tray menu:** Start/stop replay, Save clip, Rewind, Open Flick, Quit.
- **Single instance:** launching again brings up the existing window instead of silently exiting.

### 5.7 Quality-of-life additions (from the QoL research)

**Included**
- **Extra save-length hotkeys.** Besides Save clip, which saves the whole buffer, up to two more Save hotkeys can be set, such as "Save last 15 s". Each still saves the full buffer, then sets a non-destructive trim to the last N s. It costs nothing more than a normal save.
- **Auto-arm per game (opt-in).** In Settings → Recording, under "Start replay automatically for…", you pick games from the exes Flick has seen. Replay arms when one of those becomes the foreground app and disarms when it exits. A foreground-exe check every 3 s is the only cost. Off by default, so it keeps the "manually armed" promise unless the user opts in.
- **Distinct failure sound** and a Danger toast when a save fails.
- **Editor additions:** Enter = Export & copy. Preview playback speed of 0.25× / 0.5× / 1× / 2×, preview only.
- **Hotkey registration failures** show inline in Shortcuts ("Alt+F10 is used by another app").

**Later (not in this round):** 9:16 vertical crop, speed on export, renaming files on disk, a screenshot hotkey, GIF export, an option to restart the buffer after each save.

## 6. Lightweight-while-gaming rules (binding)

1. **When the main window is hidden or minimized:**
   - the status poll drops to every 5 s, with an in-flight guard;
   - meters and the player timer stop;
   - the MediaElement source is released;
   - no thumbnail, sprite or auto-export work starts.
2. **Idle** means replay is off, OR the foreground window belongs to Flick, OR the foreground window is not full-screen and the user has been inactive for more than 60 s. Background jobs run on a single low-priority worker (`BelowNormal` process priority for ffmpeg, one at a time), only when idle, and are cancelled as soon as idle ends.
3. **All visual effects are DWM backdrops or static brushes.** No `DropShadowEffect` on list items; use 1 px strokes instead.
4. **The UI thread never does file IO, image decoding or JSON writes:**
   - thumbnails are decoded off-thread into a path+mtime LRU cache of 200 entries;
   - index writes are debounced to 500 ms on a background writer;
   - IPC events are marshalled with `BeginInvoke`.
5. **Features that run only on demand:**
   - Rewind (a buffer snapshot is a packet write, not an encode);
   - markers (timestamps only);
   - hover scrub (sprite strips made when idle).

## 7. Reliability and speed work (from the audits)

### Core / capture

| # | Fix |
|---|---|
| 1 | A probe or thumbnail timeout no longer counts as cancellation: return a failure and register the clip without a thumbnail. |
| 2 | Size-capped export checks feasibility up front. When the bitrate floor can't fit, it steps down resolution and fps (1080→720→540→360) and lowers the floor before encoding. If it still can't fit, it fails fast with "Too long for 10 MB, try trimming or a bigger size". |
| 3 | A timed-out `save_replay` still settles when the host replies late, and the host emits `save_failed` for rejected saves. A pending save never sticks. |
| 4 | Index and settings writes are crash-durable: FileStream with `Flush(true)`, then `File.Replace` keeping a `.bak`, and load falls back to the `.bak`. |
| 5 | Host error replies keep the request id. JSON is dumped with `error_handler_t::replace`. |
| 6 | Pending-save completion moves into a `finally`. |
| 7 | The webhook timeout scales with file size. HTTP 413 is mapped to "too large for this server, pick a smaller size". |
| 8 | Export and verify timeouts scale with duration, and a timeout is reported as a timeout. |
| 9 | Monitor capture sends a persistent `monitor_id`. |
| 10 | Path→clip dictionary; thumbnail and sprite files are deleted with their clip; `FOF_NOERRORUI \| FOF_SILENT \| FOF_WANTNUKEWARNING`; the fingerprint uses validated trim values in both places. |

**Export speed**
- Encoder chosen from the capture host's detected encoder: `h264_nvenc`, `h264_amf`, `h264_qsv`, then `libx264`. A failed encoder is cached for the session.
- **Stream-copy fast path:** when the trimmed source is H.264 and its estimated size is ≤ 95% of the cap, copy the video (keyframe-aligned start via `-ss` before `-i`, falling back to a re-encode if the start isn't on a keyframe within 0.5 s) and re-encode only the audio mix.
- **GPU decode** (`-hwaccel d3d11va` / `cuda`) when hardware encoding is used.
- Skip the full decode verification on a cache-hit reuse.
- Linked-folder probing with bounded parallelism of 3.
- Buffer `buffer_mb` sized automatically from the estimate, up to 1 GiB.

**Capabilities**
- **Auto-name by game.** The host includes the target exe name and window title in `replay_saved`. The app maps that to a friendly name: a built-in map of about 60 common games, otherwise a cleaned window title, otherwise the exe name. It is stored in `ClipMetadata.GameName`, and the title defaults to `{Game} · {time}`.
- **Game audio track.** When the target is a window (or the foreground game exe is known at arm time), the host adds an OBS `wasapi_process_output_capture` source for that exe on its own track named "Game". The existing tracks stay: 1 Combined, 2 System, 3 Mic, 4 Game.
- **Mark moment.** A hotkey stores a UTC timestamp. On save, markers inside the saved window are converted to offsets and stored in `ClipMetadata.Markers`. A tiny tick sound plays only if the save sound is on.
- **Rewind.** The host gets a `save_replay` `{temp:true}` flag that writes into `%LOCALAPPDATA%\LocalClip\rewind\`. The editor opens it in Rewind mode. Keep runs a stream-copy trim into Originals and indexes the result.
- **Favorites.** `ClipMetadata.IsFavorite`; the storage cap never removes favorites.
- **Storage cap.** An opt-in max size. On each new save, the oldest non-favorite Flick-owned originals and their exports go to the Recycle Bin until usage is under the cap. Imported clips are never touched.

### App layer
1. A hidden modal no longer blocks hotkeys. Webhook results go to the toast or status, and hotkeys are blocked only while a visible dialog is open.
2. A stale export no longer closes the open editor panel.
3. Delete releases the MediaElement before removing the file.
4. Global exception handlers (Dispatcher, TaskScheduler, AppDomain) log the error and show a recoverable error banner. Rename failures are caught.
5. `ClipMetadata` raises change notifications for Title, IsExportReady, IsFavorite, GameName and ExportedFileSizeBytes.
6. IPC events use `BeginInvoke`, and the status poll has an in-flight guard.
7. Slider drag state resets on `LostMouseCapture`.
8. Single-instance activation goes through a named event.
9. Navigation no longer cancels scans or downloads: they run on app-level services, not on page lifetime.

## 8. Architecture changes (App)

- **Services** (singletons created in `App.xaml.cs`):
  - `CaptureService`: wraps `CaptureHostClient`, status, polling, hotkeys and markers.
  - `LibraryService`: `ClipStorage`, debounced writer, thumbnail cache, sprite jobs, storage cap.
  - `ShareService`: export, auto-prepare, copy and drag data objects.
  - `IdleMonitor`.
  - `NotificationService`: toast, chime, banners.
  - `SettingsService`: auto-save.
- **ViewModels:**
  - `ShellViewModel`: status pill, navigation, banners.
  - `ShelfViewModel`: groups, filters, selection.
  - `EditorViewModel`: player, trim, audio, share, rewind.
  - `SettingsViewModel` with one sub-view-model per page.
- **Views:**
  - `MainWindow` (shell plus title bar);
  - `Views/ShelfView`, `Views/EditorView`, `Views/Settings/*Page`;
  - `Views/Components/` (ClipCard, HorizonBand, TrimTimeline, SettingRow, KeyChip, StorageBar, LevelMeter, Banner, StatusPill);
  - `ToastWindow` (Acrylic).
- **Theme:** `Resources/Theme/Flick.*.xaml` rewritten with the tokens in §4. Control styles cover Button (Primary, Secondary, Subtle, Icon), ToggleSwitch-style CheckBox, Slider, ComboBox, TextBox, Chip RadioButton, Segmented control, Expander, ScrollBar, ContextMenu, ToolTip and ListBoxItem.
- **The existing render harness** (`tools/Flick.UiRender`) is updated to render the new views with synthetic fixtures: shelf (populated, empty/first run, filtered), editor (normal, exporting, rewind), each settings page, toast, banner.

## 9. Research summary (why these choices)

- **Top complaints across clippers:** silent failures, wrong or missing audio, bloat/ads/accounts, auto-clipping clutter, unbounded storage. These drive §5.6, the audio meters, §2's anti-goals and the storage cap.
- **Most loved:** one key that just works, low FPS impact, Steam's scrub-back (→ Rewind), auto-sorting by game and day (→ shelf groups), quick trim plus per-source audio.
- **Most requested:** fit-for-Discord in one action, copying a file so Ctrl+V in Discord attaches it, auto-naming by game, an opt-in storage cap that spares favorites, hover-scrub previews, a save sound that isn't recorded.
- **Discord, Nov 2026:**
  - free 20 MB (raised Aug 2026), Nitro Basic 50 MB, Nitro 1 GB, server boost 50/100 MB;
  - H.264/AAC MP4 is the only format that plays reliably inline;
  - Discord's own built-in Clips (Alt+C) is a competitor, so Flick wins on trim, size targeting, privacy and reliability.

## 10. Verification

- **Mac:** `dotnet build LocalClip.slnx -c Release -p:EnableWindowsTargeting=true` must stay at 0 warnings and 0 errors (it builds with warnings as errors on CI). The local `Flick.ico` is generated by a Python stand-in and is gitignored.
- **Visual:**
  - an HTML prototype of the key screens (scratchpad), served locally and checked in the browser pane before the XAML;
  - the real WPF renders from `render-ui.yml` on a pushed feature branch, downloaded and reviewed;
  - a fix round on what they show.
- **Tests:** add Core unit tests for the feasibility ladder, the stream-copy decision, encoder selection, timeout-vs-cancel, durable writes with `.bak` recovery, the storage-cap selection, marker offset maths and game-name mapping. These run on the Windows CI.
- **Hardware (the user, on their PC):** game audio track, AMF/QSV export, Rewind, chime exclusion, drag into Discord.

## 11. Left to the builder

- Exact control templates and the micro-spacing inside components, within §4's grid.
- The built-in game-name map contents.
- The sprite strip resolution (≤ 160 px wide frames, JPEG).
- How the services are wired (constructor injection without a DI container is fine).
- Backwards compatibility: existing `clips_index.json` and settings must load. New fields are optional with defaults.

---

## 12. Amendment, 2026-11-28: rebased on current `main` and final feature list

The branch is rebased onto `origin/main` (7e2c18c). Main's existing mechanisms take precedence where they already covered the same problem:

- per-process audio (`AudioMode` / `AudioProcessIdentity`, with Game/Voice/System/Microphone roles);
- game detection and auto-replay (`GameDetectionPolicy`, `ApprovedGameProfiles`, `AutomaticReplaySession`);
- monitor identity (`MonitorDevice`);
- markers (`List<ClipMarker>`);
- title rules (`ClipTitleRules`);
- the theme interaction contract (`FlickHoverFeedback`, 2 px reserved focus boundaries, opaque `BorderStrong`).

The §7 game-audio, `CaptureMonitorId`, `AutoArmGameExes` and `MarkerSeconds` designs are superseded by main's.

### User decisions (2026-11-28)

- **Settings apply instantly.** There is no draft or Save/Cancel. Main's damaged-file recovery is kept: a settings file restored from `.bak` shows a one-line banner. `RequiresExplicitSettingsSave` becomes a one-time "Review and keep these settings" banner, not a blocking draft.
- **Game audio is automatic.** When a game is detected, Separated audio uses that game's process identity without a prompt. A single switch, Settings → Audio → "Record game audio separately", turns it off.
- **Game detection is zero-setup:**
  - A game is recognised when either (a) the foreground exe matches the built-in `GameNameResolver` map, or (b) the exe lives under a known launcher library: Steam `steamapps\common`, Epic, Riot Games, Battle.net, EA Games, Ubisoft, or XboxGames / WindowsApps game packages. In both cases the window must be eligible (visible, ≥ 640×360, not Flick, not elevated).
  - `ApprovedGameProfiles` remain as optional per-game overrides for quality, duration and mic, and as a way to add a game Flick missed.
  - "Ignore this game" adds a suppression.
  - Detection checks only the foreground window every 3 s, replacing the EnumWindows scan. It is off while Flick is fully idle (replay off and the auto-start setting off).
- **Auto start/stop replay for detected games** is offered in first-run setup and defaults on once the user confirms there.

### Final feature list

1. Zero-setup game detection.
2. Auto start/stop replay.
3. Automatic separated game audio.
4. Game auto-naming with a shelf grouped by day.
5. One-gesture share:
   - drag any card;
   - Ctrl+C on a card;
   - "Copy for Discord" in the toast;
   - the share file is prepared ahead of time while idle.
6. Save-length hotkeys.
7. Global mark-moment hotkey, wired to main's `ClipMarker` via `MarkerMath`.
8. Rewind UI.
9. Never-fail-silently:
   - a failed-save toast and failure sound;
   - a low-disk banner (< 5 GB);
   - a silent-mic banner (from `AudioSilenceChanged`);
   - a tray icon that shows recording state.
10. Storage visualizer and opt-in cap.
11. First-run setup.
12. Instant-apply Settings with a strict hierarchy.
13. Hover-scrub previews, generated only while idle.
14. Editor polish:
    - J/K/L scrubbing and frame step;
    - loop the trim range;
    - 0.5×/2× preview speed;
    - Enter = Export & copy;
    - "Save frame as PNG".
15. Batch select, delete with Undo, and a Favorites chip.
16. A 9:16 "Fill (crop)" option beside main's letterbox "Fit".

**Skipped:** AI event detection and auto-clipping, cloud links and accounts, in-game overlay, GIF export, watermarks, speed-ramped export.
