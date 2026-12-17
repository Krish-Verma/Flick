# Flick 1.1 Preview 5 — UNSIGNED SOUND & GAMING PREVIEW

Flick 1.1.0 Preview 5 fixes Windows startup, tray-launch, Windows 11 Mica titlebar compositing, high-DPI display reporting, and verified UI layout issues:
- Launches minimized-to-tray sessions cleanly without showing or flashing an empty window while preserving second-instance activation, global hotkeys, first-run folder/registry fallbacks, and an explicit startup error dialog if initialization fails.
- Clears DWM's native caption paint behind Flick's WindowChrome glass frame on Windows 11 so custom titlebar buttons never double up or leave a 32 px seam under Mica.
- Enables PerMonitorV2 DPI awareness in both Flick and the native capture host so capture sources report physical screen resolution cleanly.
- Fixes cross-thread SpriteService filmstrip strip caching, keeps the editor poster visible until video playback opens with bounded fallback for unplayable MKVs, excludes Flick's own executables from Detected Games, and corrects stopped/saved replay status state.
- Resolves layout clipping, tooltip collisions, modal backdrop bleed, disabled control contrast, Audio/Sound/Settings responsive layout glitches, and toast acrylic fallbacks.

### Earlier in Preview 4

Flick 1.1.0 Preview 4 fixed a window that could open as a blank grey screen. Everything else from Preview 3 remained unchanged.

- **The window draws first.** Flick now paints its window before it registers shortcuts, adds the tray icon, loads optional features and looks for capture sources, so none of those can leave the window blank while they run.
- **Safe display.** If Flick's window ever fails to draw, the next start uses software rendering and a solid background instead of the Windows 11 glass effect. A banner tells you, with a **Use normal display** button to switch back. Starting Flick with `--safe-display` does the same for one session.
- **Transparency effects.** Turning off Windows "Transparency effects" while Flick was open could leave the window without a background. It now switches to the solid background.
- **Startup notes in the log.** `flick.log` records the render tier, whether glass is on, how long the first frame took, and which step was running if the window stopped responding at startup. Nothing is sent anywhere.

## Preview 3: Connect button and polish

Flick 1.1.0 Preview 3 was a polish release.

- **Connect button.** On Settings → Sound, Connect appeared as a plain, clipped system button for headphones that weren't connected. It now matches the rest of Flick.
- **Dialogs are solid.** Confirmation and rename dialogs no longer let the page behind show through their text.
- **Settings at the smallest window size.** The section list scrolls, so About is always reachable, and the selected section stays in view. Storage legend labels end in "…" instead of being cut mid-word, and notes wrap inside their card.
- **Disabled sliders look disabled.** The storage limit slider dims while the limit is off.
- **Shelf selection.** A selected clip's highlight now has room around the title and details instead of touching them.
- **Tidier spacing.** No extra gap under Linked folders on Storage or under the version row in General, and the editor's keyboard hint hides when there isn't room for it instead of showing a lone "…".

## Preview 2: Features, Sound & Bluetooth and Gaming mode

Flick 1.1.0 Preview 2 added a Features page with two optional modules, Sound & Bluetooth and Gaming mode. Both are **off until you turn them on**, so if you only want clipping, Flick runs exactly what it ran before. Your clips, library and preferences carry over.

- **Features page.** Settings → Features lists what Flick can do. Clipping is always on; Sound & Bluetooth and Gaming mode each have one switch. A feature that is off loads nothing.
- **Sound & Bluetooth (optional).** Switch your output and microphone, set their volume and mute, and set each app's volume. Connect or disconnect headphones you've already paired in Windows. AirPods and Beats show left, right and case battery; Flick listens for it only while the Sound panel or page is open, or for a minute after they connect. No drivers, admin rights or background service.
- **Tray quick panel.** With Sound & Bluetooth on, left-click Flick's tray icon for a small panel with devices, volumes, Bluetooth and app volumes. It closes when you click away. Double-click still opens Flick.
- **Device priority.** Rank your favourite outputs and microphones. When a ranked device connects, it becomes the default; a device you pick by hand stays until the next connect or disconnect.
- **Keep headphones in stereo.** When an app opens a mic, Bluetooth headphones usually drop to low-quality call audio. If you have another microphone (USB or webcam), Flick makes it the default so your headphones stay in stereo. On by default inside Sound & Bluetooth; it does nothing when the headset mic is your only mic.
- **Sound shortcuts.** Optional global shortcuts to mute the microphone and switch the output device, in Settings → Shortcuts.
- **Gaming mode (optional).** While a game is in front, Flick's window runs in Windows efficiency mode, pauses the Bluetooth battery listener and hands unused memory back. The recorder is explicitly kept at full speed, so clips are unaffected, and shortcuts keep working. Flick returns to full speed as soon as you open it.

## Flick 1.1 redesign (Preview 1)

- **New shell and shelf.** One window with a title-bar status pill, Save clip button and search. Clips are named after the game when Flick knows it and grouped under Today, Yesterday and dated headings, with chips for All, Favorites and each game, sort, a quick look on Space, and hover-scrub previews that are made only while your PC is idle.
- **Zero-setup game detection and automatic replay (opt-in).** Flick can recognise games from its built-in list or from Steam, Epic, Riot, Battle.net, EA, Ubisoft and Xbox / Game Pass library folders, checking only the foreground window every 3 seconds, and start replay with the game and stop it when the game exits. This is **off unless you choose it**: new installs are offered it in first-run setup, and upgraded installs keep it off (approved-game users see a one-time offer). You can ignore a game, add one Flick missed, and keep per-game quality, length and microphone settings.
- **Automatic game audio.** With a detected game, Flick records that game's audio on its own track and a running voice-chat app (Discord, TeamSpeak, Mumble and similar) on the Voice track. Music players, browsers and other apps are not captured in that mode. Settings → Audio → **Record game audio separately** turns it off. The microphone stays off until you turn it on.
- **One-gesture sharing.** Drag a card into Discord, press Ctrl+C on a card, or click **Copy for Discord** on the new clip-saved toast. Flick prepares a size-capped H.264/AAC MP4 ahead of time while idle. Flick never sends a message by itself; optional webhook posting stays off unless you enable it and confirm each post.
- **New editor.** Filmstrip timeline with two trim handles, loop selection, J/K/L scrubbing and frame step, 0.5×/2× preview speed, markers, per-track mute and gain, Save frame as PNG, Enter to export and copy, and a 9:16 **Fill (crop)** option beside Fit. Originals are never changed.
- **Rewind.** Open the live replay buffer in the editor, keep the part you want as a clip, or discard it with Undo. A Rewind requested while Flick is in the background waits behind a toast instead of taking focus from your game.
- **More shortcuts.** Up to two extra "Save last N seconds" shortcuts and a Mark moment shortcut that adds a marker to the next clip you save.
- **Never fails silently.** A failed save shows a toast and plays a distinct sound; banners warn about less than 5 GB free on the clips drive and a microphone that has picked up nothing; the tray icon shows replay state.
- **Storage you can see.** Settings → Storage shows what clips, exports and previews use. An optional storage limit moves the oldest clips to the Recycle Bin; favorites and imported clips are never removed.
- **Instant-apply Settings.** Recording, Games, Audio, Shortcuts, Storage, Sharing, General and About apply changes as you make them. A settings file restored from its backup is flagged with a banner, and reset preferences wait for **Keep these settings**.
- **Batch actions.** Ctrl- or Shift-select clips to favorite, export or delete them together; deletes wait behind a 6-second Undo.
- **Reliability.** Crash-durable library and settings writes with backup recovery, media-scaled export and probe timeouts, a quality-first export encoder ladder with stream copy when the clip already fits, and one background FFmpeg job at a time.

## Install

Quit Flick, then install **Flick-Setup.exe** over the current installation. Portable users should replace the complete extracted folder from **Flick-v1.1.0-win-x64.zip**. Clips and preferences are retained. Previous releases, assets and tags remain available.

## Known limits

- AMD and Intel hardware-encoder export and the stream-copy export path are implemented and covered by automated tests, but are **untested on real AMD/Intel hardware**.
- Physical gameplay, GPU, audio-device, Discord drag/paste, Narrator and per-monitor DPI acceptance remain pending for this build.
- Sound & Bluetooth and Gaming mode are CI-tested but **untested on real hardware**. AirPods battery depends on your Bluetooth adapter receiving Apple's broadcasts and shows 10% steps. Bluetooth Connect works only for devices already paired in Windows. Automatic game detection may miss some games or launchers; use Settings → Games to add one.

## Safety and consent

This is an **UNSIGNED** preview with no trusted publisher signature. Windows Smart App Control may block it. Checksums in SHA256SUMS.txt verify transfer consistency, not publisher identity; keep Windows security protections enabled. Trusted signing and Microsoft Store certification remain separate work.

Hardware acceptance is still pending. Replay is off when you open Flick normally; it starts by itself only through automatic replay for games that you opted into, or through **Keep replay ready in the background** when Flick launches into the tray. Microphone capture and diagnostic recordings stay separate, explicit opt-ins. Everything stays on your PC: no account, telemetry or automatic uploads.
