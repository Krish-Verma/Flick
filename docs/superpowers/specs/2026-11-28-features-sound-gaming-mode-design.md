# Features hub, Sound module and Gaming mode — design

Date: 2026-11-28 · Branch: `feat/features-sound-gaming-mode`

## Intent

The user wants Flick to grow beyond clipping into a light, Windows-native utility, starting with a sound and
Bluetooth device manager that covers AirPods. Clipping stays the core. Every extra feature is a toggle, so a
user who only wants clipping gets only clipping.

They also want an automatic Gaming mode: Flick notices a game and cuts its own optional work so the game gets
the PC, while clipping keeps working.

## Goals

1. **Features hub.** Settings → Features lists the modules: Clipping (always on), Sound & Bluetooth and Gaming
   mode. Each has one toggle and one help line saying what it costs.
2. **Sound & Bluetooth module (off by default).**
   - Output and input device switching. This sets the Windows default for all roles.
   - Output and input volume and mute.
   - Per-app volume and mute.
   - Connect and disconnect already-paired Bluetooth audio devices.
   - AirPods/Beats battery (left, right, case).
   - Two optional shortcuts: mute microphone, and switch output device.
   - A quick panel that opens from a left-click on the tray icon.
3. **Gaming mode (off by default, opt-in like every module).**
   - While a game is in front, optional modules pause (Bluetooth battery scanning) and the hidden window's memory
     is trimmed once.
   - The Flick UI process runs in Windows efficiency mode (EcoQoS).
   - The capture worker is explicitly kept at full speed.
   - Shortcuts keep working.

## Non-goals

- No Bluetooth adapter takeover, driver install, admin service or private Apple protocol (L2CAP/AAP), as wpods
  does. So there is no noise-control switching, no ear-detection auto-pause and no exact 1% battery.
- No pairing of new devices; Windows Settings does that. The panel offers a "Pair a new device" link.
- No per-app output *routing* (undocumented per-process policy). That can come later.
- No kernel drivers, injection or game hooks of any kind (anti-cheat safety).

## Anti-goals

- Anything that costs CPU, GPU or radio time while gaming when the user didn't ask for it.
- A module that is off but still loads code, runs watchers or adds tray UI.
- A crash or hang in the sound code taking down clipping. Every sound call is isolated and fails soft with an
  inline message.

## Constraints

- WPF on .NET 10, Windows 11 x64.
- Development happens on macOS. The app compiles here with Windows targeting; behaviour is verified on the user's
  PC and by CI on a Windows runner.
- Settings use instant apply through `AppSettingsService`, with page hierarchy title → group → row → one help line
  (`flick-visual-preferences`).
- Visuals: sunset palette, about 8 px squircles (no pills except toggles), glass only through DWM.

## Approaches considered

| Approach | Trade-off | Decision |
|---|---|---|
| A. Adapter takeover (wpods: WinUSB + usbip virtual adapter) | Full AirPods features, but needs admin, swaps the Bluetooth driver, runs an always-on service and breaks other Bluetooth devices during takeover. Adapter-specific. | Rejected for Flick |
| B. Public and semi-public Windows APIs: Core Audio, PolicyConfig, KS Bluetooth reconnect, passive BLE advertisement watcher | No drivers or admin; event-driven and cheap. Battery comes in 10% steps; KS reconnect and PolicyConfig are undocumented but long-stable (EarTrumpet, ToothTray, SoundSwitch use them) | **Chosen** |
| C. Separate companion app | Clean isolation, but a second install and tray icon, and against "one app, toggles" | Rejected |

## Design

### Settings (`AppSettings`, all optional and absent from older files)

| Setting | Default |
|---|---|
| `SoundModuleEnabled` | false |
| `SoundQuickPanelFromTray` | true; only acts while the module is on |
| `ShowAirPodsBattery` | true; only acts while the module is on |
| `MicMuteHotkey` | "" |
| `SwitchOutputHotkey` | "" |
| `GamingModeEnabled` | false: opt-in, so a clipping-only user runs no foreground poll |

No schema bump is needed: missing properties take their defaults.

### Core (`LocalClip.Core/Sound`)

- `AirPodsAdvertisement`: pure parser for Apple manufacturer data (company 0x004C, type 0x07). It returns the
  model, left/right/case battery (0–100 in 10s, or null), charging flags and a flipped flag. Unit-tested.
- `SoundDeviceModel`: pure records and grouping. Endpoints are grouped by Windows container ID into
  `BluetoothAudioDevice` (connected when any endpoint is active). The output cycling order lives here too.
  Unit-tested.
- `CoreAudio`: Windows-only COM interop, isolated behind try/catch:
  - endpoint enumeration (active and unplugged), with container ID, device name and the Bluetooth flag;
  - default device per role;
  - `IPolicyConfig.SetDefaultEndpoint` for console, multimedia and communications;
  - `IAudioEndpointVolume` level and mute;
  - `IAudioSessionManager2` sessions with process name and `ISimpleAudioVolume`;
  - `IMMNotificationClient` change events;
  - Bluetooth connect/disconnect by walking the endpoint's device topology to the KS filter and sending
    `KSPROPSETID_BtAudio` `ONESHOT_RECONNECT`/`ONESHOT_DISCONNECT` through `IKsControl`.

### App

- `SoundModule` (`Services/Sound`): created only when the module is on, disposed when it turns off.
  - Owns the device-change subscription.
  - Owns the AirPods watcher, which runs only while the quick panel or the Sound page is visible, or for 60 s after
    a Bluetooth audio device connects. It never runs in Gaming mode unless the panel is open.
  - Exposes a snapshot and a `Changed` event.
- `AirPodsBatteryWatcher`: a passive WinRT `BluetoothLEAdvertisementWatcher`.
  - It accepts readings at RSSI ≥ −70 dBm and expires them after 2 minutes.
  - It is matched to a paired device whose name contains "AirPods" or "Beats", or shown as "AirPods nearby" when
    no name matches.
- The app's target framework becomes `net10.0-windows10.0.19041.0` for the WinRT projection. Projection assemblies
  load only when the watcher is first used.
- `SoundQuickPanel` (Views/Sound): a borderless tool window with Mica where available.
  - It is anchored above the tray corner of the work area and closes when it loses focus.
  - It is created on open and fully released on close.
  - Contents: output devices, output volume and mute, microphone volume and mute, Bluetooth devices with
    Connect/Disconnect and battery, and links to "Sound settings" and "Pair a new device".
- Settings → **Features** page: the module toggles and a live "Gaming mode is active now" line.
- Settings → **Sound** page, shown in the section list only while the module is on, with these groups:
  - Devices: output, input, volumes;
  - Bluetooth: device list, AirPods battery toggle;
  - Apps: per-app volume;
  - Quick panel: open from tray.
- Settings → Shortcuts gets a **Sound** group (mute microphone, switch output), visible only while the module is
  on. These register through `HotkeyManager.ConfigureExtras` only while the module is on.
- Tray: a left click opens the quick panel when the module and panel are on. Double-click still opens Flick.
  The tray menu gains "Sound panel" while the module is on.
- `GamingModeService` (Services):
  - It polls every 3 s, and only while Gaming mode is on. A game is any of:
    - Flick's automatic game session is active;
    - the foreground window is a recognised game (`AutoGameRecognizer.Recognize`);
    - the foreground window is fullscreen and not Flick or the shell.
  - It enters on the first hit and exits after 2 misses, or at once when Flick is activated.
  - On entry it does three things:
    1. raises `ActiveChanged(true)`;
    2. applies EcoQoS to Flick.exe, and explicitly opts the capture worker PID out of throttling;
    3. if the window is hidden, trims the working set once. There is deliberately no GC call, because a blocking
       collection would pause the hotkey and save path.
  - Flick in front wins over everything, including the automatic game session. While the user is in Flick (the
    editor or the quick panel), Gaming mode stays off.
  - On exit it removes EcoQoS.

### Added after the competitor research (same day)

- **Device priority list.** `AutoSwitchToPreferredDevices` (default on) and `PreferredSoundDevices` (at most 8 per
  flow). When a device connects or disconnects, the highest-ranked connected device becomes the default for every
  role. A hand-picked device holds until the next connect or disconnect, as in Vorssaint and SoundSwitch.
- **Keep headphones in stereo.** `KeepBluetoothStereo`, default on. While a Bluetooth output is the default and apps'
  default mic is that headset's hands-free mic, the best non-Bluetooth mic becomes the default instead (ranked first,
  then by name). This means opening a mic never drops the headphones to call-quality audio. It does nothing when
  the headset mic is the only mic. It is driver-free, unlike disabling the Hands-Free service, which needs admin and
  removes the device node where Windows keeps battery level.

### Researched and deliberately not done

- **Codec selection, forcing A2DP, latency modes and per-device Bluetooth packet priority.** Windows has no app API
  for any of them; claiming one would be fiction.
  - The AAC registry switch and MMCSS tweaks need admin (HKLM) and a reboot.
  - LE Audio "stereo while the mic is on" is a Windows 11 24H2 user setting on supported hardware; we can only point
    to it.
- **Alternative A2DP Driver, MagicPods' unsigned AAP driver and wpods' adapter takeover.** All of them are driver or
  kernel changes.
- **Volume boost above 100% and per-app EQ.** Both would need injection into other processes, which is an
  anti-cheat risk.

### Follow-ups (not in this branch)

1. **Game-triggered audio profile:** switch to the preferred headset and mic when a game starts, and restore after.
2. **Battery for non-Apple headsets.** Windows stores it on the hands-free device node, as PnP property
   `{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2`. This is undocumented, so test it on a standard account first.
3. **Per-app output routing** through the undocumented `IAudioPolicyConfigFactory`, which has different interfaces on
   Windows 10 and 11.
4. **A one-shot Bluetooth health check**, run only when opened. It would cover: Wi-Fi on 2.4 GHz, a Bluetooth
   controller and headset sharing one radio, the headset currently in hands-free mode, and whether LE Audio is
   available. It would add tips about USB 3 interference and a 2.4 GHz dongle for controllers.
5. **AirPods ear detection → pause/resume media (SMTC)**, from the same broadcast we already parse. Paused while
   gaming.
6. **An optional keep-alive for clipped first sounds.** Off by default, and always off while gaming.

### Failure behaviour

Every sound operation returns a result with a short message, shown in the row help or the panel status. Nothing
throws to the UI, and the module never blocks Flick's start, quit or clipping.

## Left to the builder

- Exact visual spacing, inside the design system.
- Wording of help lines, in Flick's voice.
- Render fixtures for the Features page, Sound page and quick panel; hardware behaviour is verified on the user's PC.
