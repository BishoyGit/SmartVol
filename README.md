# SmartVol

**Per-app and system volume control for Windows — from the keyboard, from the tray, and from a mixer panel.**

[![Release](https://img.shields.io/github/v/release/BishoyGit/SmartVol?color=2ea44f&label=release)](https://github.com/BishoyGit/SmartVol/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011-0078D4)](#download)
[![Runtime](https://img.shields.io/badge/.NET-10-512BD4)](#download)

<p align="center">
  <img src="screenshots/mixer-panel.png" width="430" alt="SmartVol mixer panel">
</p>

SmartVol sits in the system tray and puts volume control where your hands already are:
Right Ctrl + arrow keys change the focused app's volume (or the system volume) and show a
small overlay with the app icon and the new level. Left-clicking the tray icon opens a live
mixer with every app that is producing sound, the device each one renders to, and a volume
slider for each.

## Highlights

- **Per-app hotkeys that work in games.** Right Ctrl + ↑/↓ adjusts the focused app's
  audio session; Right Ctrl + →/← adjusts the system volume. A low-level hook swallows the
  combination, and a raw-input fallback keeps working when a game or anti-cheat blocks it.
- **A mixer panel on tray left-click.** Master volume for the selected output device, a
  device picker, and one row per app with its own slider and mute.
- **Apps on other devices stay visible.** A game still rendering to the headset is listed
  with the headset's name while the speakers are the default, and its slider controls that
  device only.
- **Live level meters.** Every bar shows the app's actual output with a decibel-scaled peak
  meter, so you can see who is making noise at a glance.
- **Activity-first ordering.** Whatever starts speaking jumps to the top of the list,
  whichever device it uses, and drops back after a moment of silence.
- **Fader-style scrubbing.** Press anywhere on a bar and drag — the volume follows the
  pointer, and the thumb highlights green like a normal drag.
- **Works with games and elevated apps,** including an optional elevated start at logon
  through a Task Scheduler task (no UAC prompt after the first setup).

## Screenshots

| | |
| :---: | :---: |
| **Per-app overlay**<br>![Per-app volume overlay](screenshots/chrome-volume-overlay.jpg) | **System volume**<br>![System volume overlay](screenshots/system-volume-overlay.jpg) |
| **Hotkeys**<br>![Hotkey settings](screenshots/settings-panel-1.jpg) | **General settings**<br>![General settings](screenshots/settings-panel-2.jpg) |
| **Audio devices**<br>![Audio device settings](screenshots/settings-panel-3.jpg) | **Mixer panel**<br>![Mixer panel](screenshots/mixer-panel.png) |

![SmartVol demo](screenshots/demo.gif)

## Download

Grab the latest release from the
[Releases page](https://github.com/BishoyGit/SmartVol/releases/latest):

| Build | Size | Requirements |
| --- | --- | --- |
| **SmartVol.exe** | ~2 MB | Windows 10/11 x64 + [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) |
| **SmartVol-portable.exe** | ~167 MiB | Windows 10/11 x64, no runtime needed (currently available in [v1.1.0](https://github.com/BishoyGit/SmartVol/releases/tag/v1.1.0)) |

Current releases ship the small framework-dependent `SmartVol.exe`. Both are single-file
executables; the portable one bundles the .NET runtime and WPF, which is why it is much
larger.

## Hotkeys

| Keys | Action |
| --- | --- |
| `Right Ctrl` + `↑` | Raise the focused app's volume |
| `Right Ctrl` + `↓` | Lower the focused app's volume |
| `Right Ctrl` + `→` | Raise the system volume |
| `Right Ctrl` + `←` | Lower the system volume |

Every shortcut is rebindable from **tray → Settings → Hotkeys** — any combination of
Ctrl/Shift/Alt/Win plus any key. **Either side works** can be enabled so the left modifier
counts as the right one.

## Mixer panel

Left-clicking the tray icon opens a compact panel anchored above the tray.

- **Output** — the current default device, its master slider and mute, and a picker to
  switch the output device.
- **Playing** — one row per app, with icon, name, volume, mute and a slider. Apps that
  render to a different device are tagged with that device's name.
- Sessions of the same app on one device (Chrome and Discord routinely open several) are
  merged into a single row, exactly like the Windows volume mixer.
- Rows that stop playing linger dimmed for a few seconds so a track change does not make
  the list jump. Windows leaves a stale session on the old endpoint after an output switch;
  those are ignored, so switching outputs never duplicates a row.
- The panel refreshes every 1.2 s only while it is open, capture runs off the UI thread
  (~15 ms warm), rows are updated in place, and the list is frozen while you hold a slider.
- Closes on `Esc`, on losing focus, or by clicking the tray icon again.

## Settings

Open from the tray menu or with `SmartVol.exe --show-settings`. Settings are stored in
`settings.json` next to the executable and mirrored to `%APPDATA%\SmartVol\`.

- Volume step, overlay duration, and overlay opacity.
- Startup: a classic `Run` entry (normal rights) **or** a Task Scheduler task that starts
  SmartVol as administrator at sign-in. The two are mutually exclusive; enabling the task
  asks for elevation once, then Windows starts it silently with full rights every logon.
- The four hotkey combinations and either-side modifiers.
- Which audio devices appear in the tray menu.

## Games and elevated apps

Two independent detectors watch the keyboard: a low-level keyboard hook (which also
swallows the combination so the game never sees it) and a raw-input listener. Games that
block hooks — usually by running elevated or under an anti-cheat — still trigger the
raw-input fallback, so the volume changes and the overlay appears either way. The fallback
cannot swallow the keypress, so a game bound to `Ctrl` + arrow keys would still see it.

The overlay is a click-through, no-activate, always-on-top window that re-raises itself
above topmost game windows. It cannot appear over a true exclusive-full-screen mode (no
window can); switch the game to borderless/windowed if it hides the HUD.

Games that run **as administrator** restrict what a non-elevated SmartVol can read. Use
**tray → Restart as administrator (games)** for a one-off, or **Settings → Startup → Start
as administrator when Windows starts** to run elevated at every logon.

If a game has no audio session at all (WASAPI exclusive mode), the overlay says
"No audio session for this window" — that is the game taking the endpoint exclusively, and
nothing an external app can change.

## Troubleshooting

All diagnostics write `smartvol.log` next to the executable.

| Command | What it does |
| --- | --- |
| `SmartVol.exe --show-settings` | Opens Settings directly |
| `SmartVol.exe --show-mixer` | Opens the mixer panel directly |
| `SmartVol.exe --diag` | Dumps foreground window, icon source, audio-session lookup, hook and raw-input status, then exits |
| `SmartVol.exe --selftest-audio` | Headless audio-pipeline check, then exits |
| `SmartVol.exe --diag-startup` | Reports startup configuration and writes the scheduled-task definition to a temp file |

Environment variables: `SMARTVOL_TRACE_INPUT=1` logs every key event seen by both detectors;
`SMARTVOL_DISABLE_HOOK=1` runs the input layer on raw input only (useful for testing the
game fallback on a normal desktop).

## Build from source

Requirements: Windows 10/11 and the .NET 10 SDK.

```powershell
# Run from source
dotnet run --project SmartVol

# Build
dotnet build SmartVol/SmartVol.csproj -c Release

# Publish both executables into publish/
.\publish.ps1
```

Trimming is disabled because the app uses WPF/XAML and the WinForms `NotifyIcon`.

## Project layout

```text
SmartVol/
  App.xaml(.cs)               startup, single-instance guard, global logging
  VolumeController.cs         hotkey event -> audio + overlay glue
  TrayManager.cs              tray icon, menu, mixer panel toggle
  Services/
    InputService.cs           hook + raw-input hotkey detection (own thread)
    AudioService.cs           CoreAudio sessions and devices
    MixerService.cs           all-endpoint mixer snapshot, meters, per-row volume
    AppIconService.cs         window/executable icon resolution + cache
    HotkeyBindings.cs         binding model, defaults, display names
    ForegroundAppService.cs   foreground window/process lookup
    ConfigService.cs          settings load/save
    DeviceChangeWatcher.cs    endpoint change notifications
    StartupService.cs         run-at-startup entry + elevated task
    PolicyConfig.cs           default-endpoint switching
    AppLogger.cs              thread-safe rolling log
    NativeMethods.cs          Win32 interop
  UI/                         overlay, mixer panel and settings windows
  Assets/                     app resources
README.md
CHANGELOG.md
publish.ps1                   builds both release variants
```

## Credits

The speaker glyph in the app icon comes from
[Flaticon](https://www.flaticon.com/free-icon/speaker_149139) and is used under its free
license with attribution. See [Assets/ATTRIBUTION.txt](Assets/ATTRIBUTION.txt).
