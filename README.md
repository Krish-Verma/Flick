# Flick — lightweight gameplay clipping for Windows

**Latest download: [Flick 1.1 Preview 3 — UNSIGNED Sound & Gaming Preview](https://github.com/Krish-Verma/Flick/releases/tag/v1.1.0-preview.3).** See [software updates](docs/SOFTWARE-UPDATES.md) for the one-time upgrade from older builds.


Flick is a Windows-native game clipper for capturing the last 15–120 seconds, trimming a clip without altering its original file, and exporting an MP4 suitable for sharing. The product is designed to be free, offline-first and open source, without accounts, telemetry, forced uploads or a heavyweight permanent gaming overlay.

**Status: unsigned developer preview, not a trusted signed or fully hardware-qualified release.** The repository is public; Windows hardware acceptance and trusted signing remain separate release gates. The application is distributed under GPL-2.0-or-later for original Flick code, subject to third-party component terms. Unsigned preview builds are explicitly labelled; they are not stable, Windows-trusted releases.

## Features

The **Flick 1.1 redesign** ships in the unsigned **v1.1.0-preview.3** preview. It is implemented and CI-tested, but physical gameplay, GPU, audio-device and Discord acceptance is still pending, and AMD/Intel hardware export and stream copy are untested on real hardware. The older 1.0.x previews described below do not contain it.

- **Replay you control.** Keep the last 15–120 seconds (default 30) in a bounded buffer via a separate libobs capture worker, with automatic NVIDIA/AMD/Intel H.264 selection and an optional CPU fallback. Replay is **off** when you open Flick; it starts by itself only through automatic replay for games or the Keep replay ready in the background option when Flick launches into the tray. Global shortcuts save a clip and start or stop replay.
- **Zero-setup game detection and automatic replay (opt-in).** When you turn it on in first-run setup or Settings → Games, Flick recognises games from its built-in list or from Steam, Epic, Riot, Battle.net, EA, Ubisoft and Xbox library folders, checking only the foreground window every 3 seconds. Replay starts with the game and stops when it exits. You can ignore a game, add one Flick missed, and give a game its own quality, length and microphone setting.
- **Game audio on its own track.** With a detected game, Flick records that game's audio separately and keeps a running voice app (Discord, TeamSpeak, Mumble and similar) on its own track. Settings → Audio → **Record game audio separately** turns this off. The microphone stays off until you turn it on.
- **A shelf grouped by day.** Clips are auto-named by game and grouped under Today, Yesterday and dated headings, with chips for All, Favorites and each game, search, sort (newest, oldest, longest and more), hover-scrub previews made only while your PC is idle, and a quick look on Space.
- **One-gesture sharing.** Drag a card into Discord once its share file is ready, press Ctrl+C on a card, or click **Copy for Discord** on the clip-saved toast. Flick prepares a size-capped H.264/AAC MP4 (20 MB default; 10/50/100 MB or a custom 1–250 MB) ahead of time while idle, so it is usually ready. Optional webhook posting stays off unless you enable it and confirm each post.
- **Editor.** Trim with two handles on a filmstrip timeline, loop the selection, scrub with J/K/L, step frames, preview at 0.5× or 2×, mark moments, mute or adjust each audio track, save a frame as PNG, and press Enter to export and copy. Exports can keep the original shape, fit 9:16 or 1:1 with bars, or **fill 9:16 with a centre crop**. Originals are never changed.
- **Rewind.** Open the live buffer in the editor, keep the part you want as a clip, or discard it (with Undo). A Rewind requested while Flick is in the background waits behind a "Rewind ready" toast instead of taking focus from your game.
- **More shortcuts.** Up to two extra "Save last N seconds" shortcuts (5–120 seconds) and a Mark moment shortcut that puts a marker at that moment in the clip you save next.
- **Never fails silently.** A failed save shows a Danger toast and plays a distinct sound; banners warn when the clips drive has less than 5 GB free or the microphone has picked up nothing for 2 minutes; the tray icon shows off, on and fault states.
- **Storage you can see.** Settings → Storage shows what clips, exports and previews use on the drive. An optional storage limit moves the oldest clips to the Recycle Bin after you confirm; favorites and imported clips are never removed.
- **Instant-apply Settings.** Recording, Games, Audio, Shortcuts, Storage, Sharing, General and About apply changes as you make them, show problems under the setting, and offer Restore defaults per page. A settings file restored from its backup is flagged with a banner.
- **Batch actions.** Ctrl- or Shift-select clips to favorite, export or delete them together; deletes wait behind a 6-second Undo.
- In-app update checks, verified downloads and confirmed install/restart for installed copies, and a local diagnostics export that leaves out videos, titles, paths and credentials.

## Current product and pending reliability update

The public **v1.0.7-preview.1** includes Recording Health, optional approved-game replay, selected Game/Voice process audio, clip organization, nondestructive editor tools and the updated Share interface. These features are implemented and CI-tested; physical gameplay, audio device and Discord acceptance remains pending.

The development **v1.0.8-preview.1 candidate** builds on v1.0.7 with fixes for unintended replay stop commands during an in-flight save, truthful save acknowledgment feedback, earlier success notifications after durable indexing, private recording-command origin diagnostics and direct Windows playback/microphone device selectors. These changes are not yet in the published v1.0.7 installer. See [release readiness](docs/RELEASE-READINESS-1.0.8.md) and [game behavior](docs/product-phase/B-GAME-AUTOMATION.md).

## What the current Windows build supports

**Earlier replay fix preview — v1.0.6-preview.1:** fixes premature Save Clip enabling, silent save-hotkey errors while replay is off, hotkey registration feedback, clip rename error handling, and the clip-deletion warning. The preceding 1.0.5 preview added NVIDIA/AMD/Intel hardware selection and CPU fallback; neither preview has fresh physical GPU qualification.

**Implemented since 1.0.5; physical hardware qualification pending:** automatic H.264 selection across available NVIDIA NVENC, AMD AMF and Intel Quick Sync encoders, with optional x264 CPU compatibility recording capped at 720p/30 fps. CPU fallback is enabled by default and can be disabled in Recording settings; it can increase CPU use and reduce game performance. Hardware registration and successful initialization, rather than the GPU's brand name, determine the path. See the [compatibility matrix and exact-machine test procedure](docs/WINDOWS-GPU-COMPATIBILITY.md).

AMD-only, Intel-only, hybrid-GPU and software-fallback recordings still require physical Windows acceptance before a stable release. Windows 10, Windows-on-ARM, 32-bit Windows, macOS and Linux remain unqualified; this work does not add ports to those platforms.

**Uninstall:** Flick Settings > General > Uninstall Flick (Settings > About in the 1.1 development build) opens the Windows installer’s removal tool. The Start Menu and Windows Installed Apps also offer Uninstall. After explicit confirmation, you can remove local settings, clip indexes and cache; saved videos/exports/imported originals remain safe. The setup file downloaded in Downloads is separate from the installed program and may be manually deleted after installation. Neither the Windows installer nor the uninstaller can guarantee the removal of Windows-managed history/logs.

## Windows requirements

Windows 11 x86-64, a working Direct3D 11 graphics/capture driver and the [Microsoft Visual C++ v14 x64 runtime](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist) are required. Install graphics drivers from your GPU or device manufacturer. Software encoding still needs the graphics/capture runtime and enough CPU headroom; it does not make a system without compatible graphics universally supported.

Keep the entire bundled OBS and FFmpeg runtime with the application. Self-contained .NET 10 publishing removes the end user's .NET SDK requirement, but does not install the Microsoft C++ runtime used by OBS. Flick does not automatically install that prerequisite or change administrator/security settings. A clean Windows installation remains a separate acceptance case.

## Download Flick for Windows

**[Current public latest — Flick 1.1.0 Preview 3 (UNSIGNED)](https://github.com/Krish-Verma/Flick/releases/tag/v1.1.0-preview.3)**

**[Download Flick-Setup.exe](https://github.com/Krish-Verma/Flick/releases/download/v1.1.0-preview.3/Flick-Setup.exe)**

Run Setup to install Flick for your Windows account, with a Start Menu shortcut and optional desktop shortcut. The package includes .NET, OBS and FFmpeg. Windows may block this unsigned preview; it has no verified publisher identity. Check SHA-256 against the release's SHA256SUMS.txt. Trusted signing and fresh physical GPU/CPU acceptance remain pending.

Installed 1.0.4 and 1.0.5 previews can use the in-app updater. Versions 1.0.3 and older need **one manual upgrade**: install over Flick without uninstalling it. Then use **Settings → General → Software Updates** to check, download and install a newer release, with explicit confirmation before Flick restarts. An update waits for recording, clip saving, imports, exports, scans and uploads to finish. See [Software Updates](docs/SOFTWARE-UPDATES.md).

## Run or install

1. **Flick-Setup.exe** installs under **%LOCALAPPDATA%\Programs\Flick**, registers Flick in Windows Installed Apps and needs no administrator access.
2. **[Flick-v1.1.0-win-x64.zip](https://github.com/Krish-Verma/Flick/releases/download/v1.1.0-preview.3/Flick-v1.1.0-win-x64.zip)** runs as a portable copy. Extract the entire folder before launching Flick.exe; keep the packaged runtime files together. Portable copies link to Releases for manual folder replacement after quitting Flick.

Flick saves settings, indexes and thumbnail cache under the **legacy %LOCALAPPDATA%\LocalClip** path for compatibility with previous builds. Default original videos are in your Videos/LocalClip/Originals folder (or a user-selected folder). The new program directory is **different**: an ordinary uninstall removes program files, not your recordings or legacy profile data. **Do not run older LocalClip uninstall.ps1 scripts:** those previously removed the whole legacy data directory.

See [Installation and Migration](docs/INSTALLATION-DISTRIBUTION.md) for upgrade and safe-uninstall instructions.

## Build from source

On a supported Windows development machine, install the pinned .NET 10 SDK from global.json, MinGW-w64 GCC, and optionally **Inno Setup 6** for the graphical installer. Review and run the pinned download script only from a trusted repository checkout.

~~~powershell
./scripts/setup_tools.ps1
dotnet restore LocalClip.slnx
dotnet build LocalClip.slnx -c Release --warnaserror
./scripts/run_tests.ps1
./scripts/check_flick_release_source.ps1
./scripts/build_package.ps1
./scripts/build_installer.ps1 -SkipPortable
~~~

The last command compiles a local unsigned Setup EXE from the previously built portable package. To build the installer and portable payload in one step, omit -SkipPortable. ISCC.exe from Inno Setup 6 must be installed; scripts never silently download an installer compiler.

For compatibility acceptance, use [scripts/test_gpu_compatibility.ps1](scripts/test_gpu_compatibility.ps1) on an explicitly authorized Windows desktop, with the exact packaged host and expected encoder ID. It records the selected display using automatic selection and forced CPU compatibility, then validates the saved files; recordings and machine metadata are retained for review. Hardware tests and GPU FPS measurements are not replaced by GitHub-hosted CI. The broader **./scripts/run_tests.ps1 -Hardware** suite remains optional and machine-dependent.

## Code organization

- **src/LocalClip.App** — WPF UI, clip library, editor, icon and tray.
- **src/LocalClip.Core** — media, storage, IPC, privacy and rules.
- **src/LocalClip.CaptureHost** — standalone native C++ libobs worker.
- **installer/Flick.iss** — declarative per-user Windows Setup wizard.
- **scripts/build_package.ps1** and **scripts/build_installer.ps1** — reproducible build steps from pinned inputs and SHA-256 reporting.
- **docs/PERFORMANCE-OPTIMIZATION-IMPLEMENTATION.md** — optimization rationale and real-world benchmarking protocol.
- **docs/OPEN-SOURCE-RELEASE-CHECKLIST.md** — release blockers and artifact provenance.
- **docs/FLICK-PREVIEW-ANTIGRAVITY-TEST-HANDOFF.md** — separate hardware/installer acceptance; AntiGravity tests but does not edit source.

## Privacy and security

Read the [Privacy policy](PRIVACY.md), [Code signing policy](CODE_SIGNING_POLICY.md), and [candidate release-readiness record](docs/RELEASE-READINESS-1.0.6.md). The SignPath Foundation application has been submitted; signing remains pending approval and verified integration. Current downloads are unsigned.

Flick has no required login and no built-in telemetry/cloud synchronization. Manual recording requires arming. The development source also permits explicitly enabled, approved-game automation as described above. Microphone recording is opt-in; webhook publishing is disabled by default and requires confirmation. Review source-selection and permissions before gameplay. A linked import folder is indexed locally without copying or deleting imported originals.

## Contributing and licensing

See [CONTRIBUTING.md](CONTRIBUTING.md), [SECURITY.md](SECURITY.md), [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md), [LICENSE](LICENSE), [LICENSE-NOTICE.md](LICENSE-NOTICE.md), and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Before publishing binaries publicly, verify complete corresponding source and actual third-party license obligations for shipped OBS/FFmpeg builds. Unapproved preview artifacts are not a public release.
