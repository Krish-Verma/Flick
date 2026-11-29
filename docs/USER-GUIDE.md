# Flick — User Guide (Development Build)

> Flick v1.0.7-preview.1 is a publicly downloadable, **unsigned** developer preview. GitHub Latest identifies the newest preview, not trusted publisher status or completed physical Windows/GPU qualification. Source CI does not replace the owner's hardware acceptance.

Flick is a small, free, offline-first **Windows 11 x64** gameplay clipper. Save recent action, find it on a shelf grouped by day, trim it, adjust the audio in a share copy, and hand Discord a size-capped MP4 without a watermark. Replay stays manual unless you turn on automatic replay for games.

This guide describes the **Flick 1.1 redesign** on the development branch. It is not in a published installer yet; the public 1.0.x previews use the older single-window layout. Implemented features, automated checks and real-world hardware verification are separate; the development changes are not a new public release.

## 1. Install or run

Two preview formats are available after a verified Windows build: extract `Flick-v1.0.7-win-x64.zip` and launch **Flick.exe**, or run the unsigned `Flick-Setup.exe` wizard for a normal **Start Menu** entry, optional desktop shortcut and Windows **Installed Apps** uninstall registration. The Inno Setup build is publicly available as an unsigned preview, with full physical hardware and Smart App Control qualification still outstanding. **Do not run the previous `LocalClip` `uninstall.ps1`**, which could erase the directory containing user metadata. New program files install in `%LOCALAPPDATA%\Programs\Flick`, separately from settings and clips.

Flick stores settings and metadata under `%LOCALAPPDATA%\LocalClip`; originals are saved by default to `%USERPROFILE%\Videos\LocalClip\Originals`. You may change the originals folder in Settings.

### Uninstalling the normal Windows app

Choose **Settings > About > Uninstall Flick**, or open **Windows Settings > Apps > Installed Apps > Flick > Uninstall**. The installed Windows uninstaller optionally removes local settings and cache only after a separate confirmation; original recordings, exports and imported sources are never deleted. Portable ZIP copies should be closed and the extracted folder deleted manually. The downloaded Setup EXE remains in Downloads until you delete it.

Compatibility: Windows 11 x64 with working D3D11 graphics is the target. NVIDIA NVENC, AMD AMF, Intel Quick Sync and optional x264 CPU fallback are implemented but require physical exact-machine testing in v1.0.7. Windows ARM, 32-bit Windows and Windows 10 are not qualified.

## 2. The everyday clipping workflow

1. **First run.** With no clips yet, Flick shows a three-step card: what it records (your main display by default; **Change** opens Settings → Recording), your save shortcut (**Change** opens Settings → Shortcuts), and **Start replay automatically when I launch a game**, which is on in the card. **Start replay** confirms the card, turns on automatic replay for games only if you left that switch on, and starts replay now. Below it: "Local only. No account, no uploads."
2. **Replay.** The status pill in the title bar shows **Replay off** (grey), **Starting…**, **Replay on · 0:30** (green, with small game and microphone meters while the window is visible), or a Danger state with the reason in its tooltip. Click the pill, or press **Ctrl+Shift+F9** (configurable), to start or stop replay. The chevron on the pill opens a menu with the capture source, the quality preset (Light 720p 30, Balanced 1080p 30, Smooth 1080p 60), Recording health and Recording settings. The thin horizon band under the title bar fills as the buffer fills. Replay is **off** when you open Flick normally. It starts by itself only through automatic replay for games, or through **Keep replay ready in the background** when Flick is launched into the tray (see 3.2).
3. **Save.** Press **Ctrl+Shift+F8** or click **Save clip** (it is disabled with "Start replay first" while replay is off, and while the buffer is still building). Flick saves the buffer to an MKV original with a unique name and keeps replay running. After the file is checked and indexed, a toast appears at the bottom right of the monitor your game is on: the logo, **Clip saved**, the game and length, **Copy for Discord** and **Open**. It stays 4 seconds, hovering pauses it, and it never takes focus. The save sound plays only after the save is confirmed, so it is not in the clip you just saved.
4. **Share.** Click **Copy for Discord** on the toast, select a card and press **Ctrl+C**, or drag a card into Discord. If a share file for the current trim, audio, shape and size already exists, Flick copies or drags that file at once. Otherwise the card shows "Preparing for Discord…" with progress and becomes draggable when the file is ready. With **Prepare share file automatically** set to **When idle** (the default), Flick prepares share files ahead of time, one at a time and only while the PC is idle. Then paste in Discord and check the attachment before sending. **Flick never sends a message by itself.**
5. **Stop.** Click the pill to stop replay, or quit Flick from the tray. Closing the window hides Flick to the tray; replay keeps running if it was on.

## 3. The shelf

The shelf is home. Clips are named after the game when Flick knows it ("Valorant · 9:41 PM") and grouped under **Today**, **Yesterday** and dated headings. Each card shows a thumbnail, the length, a star for favorites, **Ready · 18.4 MB** when a Discord file exists, the title and a caption line. Moving the pointer across a thumbnail scrubs through a 10-frame preview strip; strips are made lazily, one at a time, only while the PC is idle.

- **Chips:** All, Favorites, then one chip per game (up to six, then **More**). **Filters** holds the source (All clips / Saved by Flick / Imported), a 7- or 30-day date filter, Reset filters and Rescan library.
- **Search** sits in the title bar (**Ctrl+F**). It matches titles, games, sources, dates (`yyyy-mm-dd`) and tags; `#tag` matches a tag.
- **Sort:** Newest, Oldest, Longest, Game, Title or Recently exported.
- **Keys:** click selects; double-click or **Enter** opens the editor; **Space** opens a quick look; **Ctrl+C** copies for Discord; **F2** renames; **Delete** removes; **Ctrl+A** selects all; arrows, Home and End move (Shift extends); **Esc** collapses a multi-selection.
- **Multi-select** with Ctrl or Shift shows a bar with Favorite, Export and Delete.
- **Delete with Undo:** cards disappear at once and a snackbar offers **Undo** for 6 seconds. When it closes, Flick-recorded originals go to the Recycle Bin; imported clips only leave the Flick library and their files stay where they are.
- **Right-click** a card for Open, Copy for Discord, Rename, Favorite, Details…, Show in Explorer, Export as… and Delete.
- **Import folder** links a folder of clips you already have (see 3.4).

## 3.1 The editor

Open a clip to edit it; **Esc** or **← Clips** returns to the shelf. The player shows a still poster until you press Play, so no video decoder runs until you ask. If Windows cannot play an MKV, choose **Create preview** for a bounded local MP4 copy, or **Open in player**. Originals are never changed.

**Timeline.** A filmstrip with two trim handles and the sunset band between them, a playhead and ◆ markers. Dragging a handle scrubs the video to that frame, and playback loops inside the selection (turn this off with **Loop selection** in the timeline's right-click menu). The right-click menu also has Set in, Set out, Undo trim, Reset trim, Add marker, Save frame as PNG and Load preview frames. Start and end boxes accept decimal seconds, `M:SS.ff` or `H:MM:SS.ff`; the shortest selection is 0.25 seconds.

| Key | Action |
|---|---|
| Space or K | Play / pause |
| J / L | Back / forward 5 seconds |
| , / . | Step one frame (paused) |
| I / O | Set the in / out point at the playhead |
| Shift+← / Shift+→ | Nudge the selected handle by 0.1 second |
| ← / → (Ctrl) | Seek 1 second (5 seconds) |
| Home / End | Seek to the start / end |
| M | Add a marker |
| Ctrl+Z | Undo the last trim |
| Ctrl+C | Copy for Discord (exports first if needed) |
| Enter | Export & copy |
| F2 | Rename |
| Esc | Back to the shelf |

The transport row also has **Save frame as PNG** (saved to your exports folder, with "Frame saved · Show in folder"), a preview speed of **0.5×, 1× or 2×** (preview only), and **Original | Export** to play the original or the finished share file.

**Share** (the side panel's first section):
- Size: **10 MB | 20 MB | 50 MB | 100 MB | Custom** (1–250 MB). The default comes from Settings → Sharing (20 MB). Sizes are decimal megabytes: 20 MB means 20,000,000 bytes.
- Shape: **Original shape**, **Fit 9:16** or **Square 1:1** (the whole picture with bars), or **Fill 9:16 (crop)** (fills a vertical frame by cropping the sides around the centre).
- **Export & copy** exports an H.264/AAC MP4 and copies it so you can paste it in Discord (or **Export MP4** when Copy after export is off). When a current file already exists it just copies it. **Cancel** stops an export and removes its partial output.
- The **drag tile** reads "Exporting… 62%" while working and "Drag to Discord · 18.4 MB" when ready; drag it into Discord, or use **Copy file** and **Show in folder**. A long status keeps its full message behind **Details**. Recent exports can be reopened from the list under it.
- **Post with webhook** holds the optional direct post. It works only after you enable it in Settings → Sharing, and every post asks first.

**Audio:** one row per recorded track (for example Game, Microphone, System) with a mute toggle and a gain slider; **Reset** returns to the default mix and **Preview mix** builds a short temporary copy to listen to. When a game track exists the default mix is Game + Microphone, which also keeps system sounds (like the save chime) out of exports.

**Details:** the game, recording time, original size and file name, **Open original**, the game label and tags (**Save details**), and the marker list (right-click a marker on the timeline to remove it).

**Rewind.** With replay on, the **Rewind** button beside Save clip (or the Rewind shortcut, if you set one) opens a temporary snapshot of the live buffer in the editor. The header reads "Rewind · last 2:00" with **Keep selection** and **Discard**. Keep selection turns the selected part into a normal clip; Discard, Esc or Back discards the snapshot with **Undo** for 6 seconds. If you ask for Rewind while Flick is hidden or behind your game, Flick never takes focus: the snapshot waits behind a "Rewind ready" toast and opens when you open Flick or click **Open**. Snapshots older than 24 hours are deleted when Flick starts.

## 3.2 Settings

Open **Settings** with the gear in the title bar, from the tray, or from a banner's action. The sections are **Recording, Games, Audio, Shortcuts, Storage, Sharing, General and About**. **Changes apply as you make them**; there is no Save or Cancel. A value Flick cannot use (a replay length out of range, a shortcut another app holds, the same folder for clips and exports) shows a short message in red under that setting and is not applied. Settings that only matter when replay starts show "Changes apply next time replay starts." while replay is on. Each page except About has **Restore defaults** at the bottom, with a confirmation. If your settings file was damaged and restored from its backup, a banner says so and asks you to review it.

| Page | What it holds |
|---|---|
| Recording | Replay length (15–120 seconds, default 30), quality preset, estimated memory use, capture source (display or window, with refresh), the encoder in use, **Allow CPU fallback** (on by default; x264 at up to 720p 30, which costs CPU), and Recording health |
| Games | **Start replay automatically when I launch a game**, **Only games I add** (under Advanced), detected games each with a record switch (off ignores the game), **Add a game Flick missed** (choose its .exe), and per-game quality, replay length and microphone. Edits that affect a game being recorded right now show "Applies after this game" and take effect when it ends, so the running replay is not lost |
| Audio | **Record game audio separately** (on by default), Advanced capture mode (System audio, or Separate app audio with a game app and a voice app) and the playback device, **Record microphone** (off by default) and its device, and live levels while replay is on |
| Shortcuts | Save clip, two **Save last N seconds** slots (5–120 seconds, preset to 15 and 60), Mark moment, Start or stop replay, and Rewind. Click a key chip and press the new chord; a chord Flick already uses says "Already used by …", and one another app holds says "… is used by another app" |
| Storage | A bar and legend for clips, exports, previews and other files on the clips drive; the saved clips and Discord exports folders (Open, Change); linked folders (Rescan, Unlink, Link a folder, Include subfolders, Cancel scan); **Limit space used by clips** with a size; and **Clear previews** |
| Sharing | Default Discord size, **Prepare share file automatically** (When idle or Never), **Copy after export** (on by default), and under Advanced the optional webhook channel label and URL (stored encrypted for your Windows account) |
| General | Start with Windows, Start in the tray, Keep replay ready in the background, clip-saved toast and sound (each independent), the sound choice and Preview, a distinct failure sound, Show RAM and CPU, and software updates (check, download, install, preview releases, release notes) |
| About | Version, privacy, licences, the log file, **Export diagnostics**, and **Uninstall Flick** |

**Storage limit.** Off by default. Turning it on, or lowering it, first checks what it would remove now; if anything would go, Flick asks "Move N clips · X GB to the Recycle Bin?" before doing it, and Cancel puts the setting back. After that the limit is checked after each save. Favorites and imported clips are never removed. **Clear previews** deletes only hover and playback previews, which Flick rebuilds when needed.

**Startup and tray.** **Start with Windows** registers a per-user startup entry only when you change it, and its status is checked. **Keep replay ready in the background** (on by default) starts replay from your saved capture source when Flick is launched into the tray (Start in the tray, or Start with Windows). Turn it off if replay should stay manual after sign-in; automatic replay for games is a separate switch. The tray icon is grey when replay is off, shows a red dot while replay runs and an amber badge on a fault; its menu has Open Flick, Start or stop replay, Save, Settings and Quit Flick. Launching Flick again brings the running window forward.

**Hover, focus and accessibility.** Controls show a subtle hover highlight and a visible keyboard focus ring. Windows High Contrast, reduced animations and the transparency setting are honoured; Mica and Acrylic fall back to solid surfaces when they are off or unavailable. RAM and CPU readings (when on) sit in the title bar on wide windows and in the status pill's tooltip otherwise.

## 3.3 Automatic replay for games

Automatic replay is **off** until you leave the first-run switch on or turn on **Start replay automatically when I launch a game** in Settings → Games. Upgraded installs that used approved games see a one-time banner offering it.

- Flick recognises a game when the foreground program is in its built-in list, or lives in a Steam, Epic, Riot, Battle.net, EA, Ubisoft or Xbox game library folder, and its window is visible, at least 640×360, not Flick and not elevated. It checks only the foreground window, every 3 seconds, and only while automatic replay is on or replay is running.
- Replay starts for the game and keeps running while the game process is alive, even if you alt-tab or minimize it, and stops when it exits.
- With **Record game audio separately** on, the game's own audio goes on its own track, and a running voice app (Discord, TeamSpeak, Mumble, Guilded, Element or Slack) goes on the Voice track. Music and other apps are not captured in that mode.
- Turning a detected game's switch off stops Flick recognising it; its line then reads "ignored". **Add a game Flick missed** adds one by its .exe, and per-game settings override quality, replay length and the microphone for that game. **Only games I add** limits automatic replay to that list.
- Protected or elevated games, several eligible windows and uncertain identities do not start replay. This development feature still needs real game, display and anti-cheat acceptance.

## 3.4 Import clips from other recording apps

Click **Import folder** on the shelf, or go to **Settings → Storage → Linked folders → Link a folder**. Choose a folder of clips from another recorder (MP4 and MKV). Flick indexes them **in place**; files are never copied, moved or uploaded. **Include subfolders** scans game subfolders. Scans are cancelable and limited to 10,000 videos and eight folder levels. An unplugged drive's clips stay in the library marked **Offline** until it returns; use **Rescan** after reconnecting. **Unlink** removes only that folder's entries from Flick, never files on disk.

## 3.5 Recording health and diagnostics

Open **Recording health** from the status pill's menu or Settings → Recording. It shows the source, the encoder actually in use, resolution and frame rate, the estimated buffered length, helper health, shortcut registration, and recent errors and saved clips. **Run recording test** records a short test of the selected source after you confirm the source and audio (audio is off in the test unless you tick **Include audio**); the test clip is kept on your shelf. **Export diagnostics** (also in Settings → About) saves a local ZIP of bounded state and numeric details; it leaves out recordings, titles, file paths, clip IDs and webhook credentials, and is never sent anywhere automatically.

## 4. Limitations and troubleshooting

- **Nothing was saved:** replay is off until you start it. Start it from the pill or **Ctrl+Shift+F9**, wait until the pill reads Replay on, then press **Ctrl+Shift+F8** or **Save clip**. A failed save always shows a red "Clip not saved" toast with the reason and plays the failure sound (if on). Open Recording health for runtime, encoder, source or file errors.
- **Banners:** a red or amber strip under the title bar explains problems: replay stopped by a recording fault (**Retry**), the clips drive under 5 GB free (**Open Storage**), a microphone that has picked up nothing for 2 minutes (**Check audio**), a shortcut another app holds (**Change shortcut**) or settings restored from backup.
- **Clip shorter than the replay length:** startup time, key frames and the bounded buffer can shorten it. Try Balanced or Light, or a shorter replay.
- **No game audio track:** check that **Record game audio separately** is on and that Flick recognised the game (Recording health names the automatic game). Separate app audio needs Windows build 20348 or newer and access to the game's process; if it cannot attach, replay refuses rather than silently recording the whole device.
- **Audio sounds doubled:** use the separate tracks or the combined track, not both. Separate tracks cannot remove echo that headset monitoring already put in the source.
- **The video will not play:** use **Create preview** (a bounded copy of up to 180 seconds and 120 MB, only when you ask) or **Open in player**. Previews never run during replay or an export.
- **Editing controls are disabled:** trim and audio need an available original; they are disabled during an export or while the original is offline.
- **A shortcut doesn't work:** Settings → Shortcuts shows "… is used by another app" for chords Windows refused. Pick a different one.
- **Discord refuses the attachment:** use a smaller size, or Copy file instead of dragging. Limits differ by account and server; Flick cannot promise every destination accepts every size.
- **Automatic replay didn't start:** check Settings → Games (the game may be ignored, or **Only games I add** may be on), and Recording health for the reason.
- **Performance:** compare game FPS with replay off and on in the same scene. Flick pauses its polling, meters, player and background work while its window is hidden or minimized, but the capture itself still uses your GPU's encoder.

## 5. Verification for contributors

Read `docs/product-phase/MASTER-PLAN.md` and `docs/product-phase/EVIDENCE.md` for the current implementation and acceptance record. Authored tests, builds, rendered fixtures, physical capture and publication are separate gates. Do not treat a skipped hardware case or an attractive screenshot as a passing real-world test.

```powershell
powershell -ExecutionPolicy Bypass -File scripts/run_tests.ps1
powershell -ExecutionPolicy Bypass -File scripts/run_tests.ps1 -Hardware
```

The second command requires an authorized Windows hardware setup and may exercise recording. Review its source/audio requirements first. Missing required hardware must **fail**, not silently pass. `scripts/check_motion.ps1` samples video frames for motion but does not replace watching real gameplay, listening to each track and testing the full installed app and Discord drag/paste.

See `LICENSE` and `THIRD-PARTY-NOTICES.md` for Flick’s license and bundled software notices. Development changes do not establish signing, universal hardware compatibility, completed Discord acceptance or permission to publish a new release.
