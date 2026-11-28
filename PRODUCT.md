# Product

<!-- impeccable:product-schema 1 -->

## Platform

windows

Native Windows 11 x64 desktop app: WPF on .NET 10, plus a native C++ libobs capture worker and bundled FFmpeg. It is not a web app, and no other OS is in scope.

## Users

PC gamers who share highlights with friends, mostly in Discord. They are mid-session or just finished a round, with the game still running or minimized, and want the clip in a Discord chat within seconds. Flick is headed for a public GitHub release, so first-time users are strangers who installed it themselves.

## Product Purpose

Flick keeps a rolling replay buffer and saves the last 15–120 seconds on a hotkey. It lets you trim and adjust audio without touching the original. It then hands you a Discord-ready MP4 to drag or paste. Success means "hotkey → clip in Discord" takes a few seconds and a single gesture, with no measurable hit to game performance.

## Positioning

Flick is free, open source (GPL-2.0-or-later), offline-first and lightweight. It has no accounts, telemetry, forced cloud uploads, ads or permanent in-game overlay, which Medal, Outplayed and SteelSeries Moments cannot honestly claim. Recording is always manually armed.

## Operating Context

- Flick lives in the system tray while a game runs, and global hotkeys toggle replay and save a clip.
- A short toast and an optional chime confirm the save.
- The user alt-tabs to Flick and finds the clip on the shelf. They drag it straight into Discord, or open it to trim or adjust audio first.
- Clips can also come from linked folders (OBS, ShadowPlay and others), indexed in place.

## Capabilities and Constraints

- Capture uses NVIDIA NVENC, AMD AMF or Intel QSV, with an optional x264 CPU fallback capped at 720p30. The buffer is bounded, and capture always starts Off.
- Editing is non-destructive: a two-handle trim, per-track audio mute and gain, and an original or export preview.
- Export is a size-capped H.264/AAC MP4. The default is 20 MB, matching Discord's free limit as of Aug 2026, with 10, 50 and 100 MB presets and custom sizes.
- Sharing works by FileDrop drag-out and Copy File.
- Optional Discord webhook posting is off by default, needs confirmation for every post, and lives in an advanced area rather than the main flow.
- The share file is prepared automatically only when the user is idle: replay is off or the game is not focused. Otherwise export starts the moment the user drags or presses Export.
- Settings and indexes stay under the legacy `%LOCALAPPDATA%\LocalClip` path. Originals default to `Videos\LocalClip\Originals`.
- Lightweight comes first. Visual effects must be composited by the OS or otherwise cheap. Anything that costs measurable CPU or GPU while gaming is cut.
- Development happens on macOS. The WPF app is verified by compiling on macOS with Windows targeting, by CI renders on a Windows runner (`render-ui.yml`, `tools/Flick.UiRender`), and by the user's own hardware tests.

## Brand Commitments

- The name is Flick. The logo is a sunset disc cut by horizontal bands, with a slashed "F" (`src/LocalClip.App/Assets/Brand/FlickLogo.png`).
- The user has made the logo's sunset gradient binding: a Vice City–style purple sunset running sunset orange → coral → magenta → violet → indigo.
- The user wants it intuitive, clean and minimal, with a light touch of Apple-style frosted glass where it is cheap. Glass is dropped wherever it would cost performance.
- Settings, and every screen, need a strict and consistent hierarchy of headings, labels and helper text.

## Evidence on Hand

- Real UI renders from the CI render harness are in `artifacts/compact-share-20261023/`.
- There are no testimonials, user counts or benchmarks, and none may be invented.

## Product Principles

1. **One gesture to share.** Getting a saved clip into Discord never takes more than a drag or a copy.
2. **Invisible while gaming.** No overlay, a minimal footprint, and nothing that competes with the game for the GPU.
3. **Never fail silently.** Every save is confirmed. A buffer that stops, a failed encoder, missing audio or a full disk is reported clearly.
4. **Originals are sacred.** Edits are non-destructive, and Flick never silently moves or deletes recordings.
5. **Quiet confidence.** Clear defaults and short copy. Each setting explains itself in one line.

## Accessibility & Inclusion

- Full keyboard operation, including the trim handles, with visible focus.
- AA contrast on dark surfaces.
- Readable with Windows text scaling up to 200%.
- Respects the Windows "show animations" setting.
