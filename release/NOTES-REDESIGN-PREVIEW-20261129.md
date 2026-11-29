# Flick 1.1 — UNSIGNED REDESIGN PREVIEW

Flick 1.1.0 Preview 1 is a full redesign of the Windows app: one window with a clip shelf, a new editor, Rewind, instant-apply Settings and faster sharing. Your clips, library and preferences carry over.

## What's new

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
- Physical gameplay, GPU, audio-device, Discord drag/paste, Narrator and per-monitor DPI acceptance remain pending for this build. Automatic game detection may miss some games or launchers; use Settings → Games to add one.

## Safety and consent

This is an **UNSIGNED** preview with no trusted publisher signature. Windows Smart App Control may block it. Checksums in SHA256SUMS.txt verify transfer consistency, not publisher identity; keep Windows security protections enabled. Trusted signing and Microsoft Store certification remain separate work.

Hardware acceptance is still pending. Replay is off when you open Flick normally; it starts by itself only through automatic replay for games that you opted into, or through **Keep replay ready in the background** when Flick launches into the tray. Microphone capture and diagnostic recordings stay separate, explicit opt-ins. Everything stays on your PC: no account, telemetry or automatic uploads.
