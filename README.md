# SmartVol

Per-application and system volume control for Windows, with configurable
keyboard shortcuts, an on-screen overlay, and a system-tray menu.

## Features

- Adjust the focused app's audio-session volume or the system master volume.
- Show the app icon, window title, and current level in a non-focus-stealing
  overlay.
- Keep working in games and full-screen/borderless apps: the hotkeys have a
  raw-input fallback for games that block low-level hooks, and the overlay
  re-asserts itself above topmost game windows.
- Switch the default output device from the tray menu.
- Configure all four shortcuts, volume step, overlay appearance, startup
  behavior, and tray device visibility in Settings.
- Refresh available audio devices automatically when they change.
- **Left-click the tray icon** to open the mixer panel: master volume for the
  current output device plus a live list of every app that is playing, with the
  device each one renders to and its own volume/mute slider.

Default shortcuts:

| Keys | Action |
| ---- | ------ |
| Right Ctrl + ↑ | Raise the focused app's volume |
| Right Ctrl + ↓ | Lower the focused app's volume |
| Right Ctrl + → | Raise the system volume |
| Right Ctrl + ← | Lower the system volume |

Every shortcut can be customized from tray → Settings → Hotkeys. Either the
left or right modifier key can be enabled in Settings.

## Mixer panel

Left-clicking the tray icon opens a compact panel anchored above the tray:

- **Output** – the current default render endpoint, its master volume slider,
  master mute, and a picker to switch the default output device.
- **Playing** – one row per app that has an audio session, showing the app icon,
  name, volume, mute and a slider. Rows for apps that are rendering to a
  *different* device than the chosen output are tagged with that device's name,
  so a game still running on the headset is visible while the speakers are the
  default. Moving its slider adjusts that app on that device only. Windows keeps
  a stale copy of the old session after the default output changes; those are
  ignored, so an app only lists on another device while it is really rendering
  audio there, and switching outputs does not duplicate rows.
- Rows that stop playing linger dimmed for a few seconds, so a track change or a
  short silence does not make the list jump.
- The list is **live-sorted by activity**: an app that starts making sound jumps
  to the top within a frame, whatever device it renders to, and drops back after
  about a second of silence. Quiet apps stay below, with the current output
  device first. A row is never moved while you are holding its slider.
- Every bar doubles as a **live level meter**: while the app is actually
  outputting sound, a peak indicator runs under the track (the master bar shows
  the endpoint's overall level), so you can see which app is making noise even
  when its slider is low. The meter uses a decibel scale (−50 dB … 0 dB), so a
  normal −20 dBFS signal fills about 60 % of the bar instead of hugging its left
  edge.
- Pressing anywhere on a bar jumps the volume to that point *and keeps
  following the pointer* until you release — no need to grab the thumb first.
  Grabbing the thumb still works exactly as before, and the dot highlights green
  in both cases. While you hold a bar the list is frozen (no row reordering) and
  the 1.2 s refresh cannot push the old volume back, so the thumb never jumps
  away from the pointer.

Several sessions of the same app on the same device (Chrome and Discord
routinely open more than one) are merged into a single row, exactly like the
Windows volume mixer. The panel refreshes every 1.2 s only while it is open;
capture runs off the UI thread, costs ~15 ms warm, and rows are updated in place
so the scroll position and an in-progress drag are never disturbed. It closes
on Escape, when it loses focus, or when the tray icon is clicked again.

## Games and elevated apps

Two independent detectors watch the keyboard: a low-level keyboard hook (which
also swallows the combination so the game never sees it) and a raw-input
listener. Games that block hooks — usually by running elevated or under an
anti-cheat — still trigger the raw-input fallback, so the volume changes and
the overlay appears either way. The only thing the fallback cannot do is
swallow the keypress, so a game bound to `Ctrl` + arrow keys would still see it.

The overlay is a click-through, no-activate, always-on-top window that is
re-raised above topmost game windows. It cannot appear on top of a *true*
exclusive-full-screen mode (no window can); if a game hides it, switch the game
to borderless/windowed — Windows' full-screen optimizations also make most
"full-screen" games work as-is.

Games that run **as administrator** restrict what a non-elevated SmartVol may
read: their icon cannot be resolved and some anti-cheat setups block hooks from
a lower integrity level. Use tray → **Restart as administrator (games)** for a
one-off, or Settings → Startup → **Start as administrator when Windows starts**
to make every logon elevated through a Task Scheduler task (one UAC prompt now,
none afterwards).

If a game has no audio session at all (WASAPI exclusive mode), the overlay says
"No audio session for this window" — that is the game taking the endpoint
exclusively, and not something an external app can change.

## Screenshots

![SmartVol demo](screenshots/demo.gif)

![Per-app volume overlay](screenshots/chrome-volume-overlay.jpg)

![System volume overlay](screenshots/system-volume-overlay.jpg)

![Hotkey settings](screenshots/settings-panel-1.jpg)

![General settings](screenshots/settings-panel-2.jpg)

![Audio device settings](screenshots/settings-panel-3.jpg)

## Download

Get the Windows x64 release from the
[GitHub Releases page](https://github.com/BishoyGit/SmartVol/releases/latest):

- **SmartVol.exe** — about 2 MB; requires the .NET 10 Windows Desktop Runtime.
- **SmartVol-portable.exe** — about 167 MiB; includes the runtime and needs no
  separate .NET installation.

The latest release currently contains the small framework-dependent
`SmartVol.exe`. The self-contained `SmartVol-portable.exe` is available in the
[v1.1.0 release](https://github.com/BishoyGit/SmartVol/releases/tag/v1.1.0)
and will be updated separately. Both are single-file executables. The portable
version is much larger because it bundles the .NET runtime and WPF framework
alongside the application.

## Run and build

Requirements: Windows 10/11 and the .NET 10 SDK.

```powershell
# Run from source
dotnet run --project SmartVol

# Build
dotnet build SmartVol/SmartVol.csproj -c Release

# Publish both downloadable executables to publish/
.\publish.ps1
```

The small framework-dependent executable requires the .NET 10 Windows Desktop
Runtime on the target PC. The self-contained portable executable does not.
Trimming is disabled because the app uses WPF/XAML and WinForms `NotifyIcon`.

Useful flags: `SmartVol.exe --show-settings` opens Settings directly;
`SmartVol.exe --selftest-audio` runs a headless audio-pipeline check and exits;
`SmartVol.exe --diag` dumps the foreground window, icon source, audio-session
lookup and hook/raw-input status; `SmartVol.exe --diag-startup` reports the
startup configuration and writes the scheduled-task definition to a temp file;
`SmartVol.exe --show-mixer` opens the mixer panel immediately.
All of them write `smartvol.log` next to the executable.

For troubleshooting set `SMARTVOL_TRACE_INPUT=1` before launching: every key
event seen by both detectors is logged. `SMARTVOL_DISABLE_HOOK=1` makes the
input layer run on raw input only, which is useful to verify the game fallback
on a normal desktop.

## Settings

Settings are stored in `settings.json` next to the executable and mirrored to
`%APPDATA%\SmartVol\`. The Settings window includes:

- Volume step, overlay duration, and opacity.
- Startup behavior: either the classic `Run` registry entry (normal rights) or
  a Task Scheduler task that starts SmartVol **as administrator** at sign-in.
  Enabling the task asks for elevation once; after that Windows starts SmartVol
  silently with full rights at every logon. The two options are mutually
  exclusive, and a stale `Run` entry is repaired when the executable moves.
- The four hotkey combinations and optional either-side modifiers.
- Per-device tray-menu visibility.

Changes to volume, overlay, and device settings take effect immediately.

## Project layout

```text
SmartVol/
  App.xaml(.cs)               startup, single-instance guard, global logging
  VolumeController.cs         hotkey event -> audio + overlay glue
  TrayManager.cs               tray icon, device menu, settings/exit
  Services/
    InputService.cs            hook + raw-input hotkey detection (own thread)
    AudioService.cs            CoreAudio sessions and devices
    MixerService.cs            all-endpoint mixer snapshot + per-row volume
    AppIconService.cs          window/executable icon resolution + cache
    HotkeyBindings.cs          binding model, defaults, display names
    ForegroundAppService.cs    foreground window/process lookup
    ConfigService.cs           settings load/save
    DeviceChangeWatcher.cs     endpoint change notifications
    StartupService.cs          run-at-startup registry entry + elevated task
    PolicyConfig.cs            default-endpoint switching
    AppLogger.cs               thread-safe rolling log
    NativeMethods.cs           Win32 interop
  UI/                          overlay, mixer panel and settings windows
  Assets/                      app resources
README.md
publish.ps1                    builds both release variants
```

## Icon attribution

The speaker glyph used in the app icon is from
[Flaticon](https://www.flaticon.com/free-icon/speaker_149139), used under its
free license with attribution. See [Assets/ATTRIBUTION.txt](Assets/ATTRIBUTION.txt).
