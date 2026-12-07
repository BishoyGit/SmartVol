# Changelog

## [1.3.0] - 2026-12-07

### Added

- **Mixer panel on tray left-click.** A compact, themed panel shows the current
  output device's master volume (slider, mute, and a picker to switch the default
  device) and every app that is playing, each with the device it renders to and
  its own volume/mute slider. Apps rendering to a *different* device than the
  selected output are tagged with that device name, so a game still running on
  the headset stays visible and controllable after the output is switched to the
  speakers.
- Sessions are merged per app/device like the Windows mixer (Chrome and Discord
  open several), so one slider controls all of an app's sessions on that device.
  Rows that stop playing linger dimmed for a few seconds to avoid flicker.
- **Activity-first ordering.** Rows that are actually producing sound sort to the
  top within a frame — including apps rendering to a non-default device, which
  previously stayed below every quiet app on the selected output. Sorting uses
  the level meters (threshold ≈ −46 dB, 1.2 s release), so it follows real audio
  rather than the session state; the order is frozen while a slider is held.
- **Live level meters.** Each row's bar carries a peak meter under the track fed
  from the session's `IAudioMeterInformation`, with instant attack and eased
  release; the master bar shows the output device's overall level. Metering only
  runs while the panel is open (25 fps) and costs one cheap COM read per row.
- **Fader-style scrubbing.** Pressing anywhere on a slider now jumps to that
  point *and* keeps following the pointer until release. WPF's
  `IsMoveToPointEnabled` only jumped once, which meant the thumb had to be
  grabbed to keep sliding; presses that land on the thumb still use the native
  drag. The built-in one-shot jump is disabled so it cannot race the scrub
  handler (that race made the thumb visibly jump back before settling), the row
  list is frozen while a bar is held, and the periodic refresh ignores the row
  being scrubbed — so nothing can pull the thumb away from the pointer. The dot
  highlights green while scrubbing, matching a normal thumb drag.
- The panel refreshes only while visible (1.2 s interval, ~15 ms per capture on
  a 7-device setup). Capture runs off the UI thread, snapshots are applied on the
  dispatcher, and rows are reconciled in place so scrolling and slider drags are
  never disturbed. Right-click still opens the classic tray menu.
- Hidden `--show-mixer` flag opens the panel directly (useful for screenshots and
  troubleshooting).

### Fixed

- **Level meters no longer mirror another app after an output switch.** For about
  a second after the default endpoint changes, Windows re-parents the running
  session and its `IAudioMeterInformation` briefly reports the *endpoint* mix, so
  two rows moved together (measured: a row equal to the device peak to the third
  decimal). Meters are now held at zero for 1.5 s after an output change. In the
  steady state the meters are genuinely per session — two simultaneous tones
  measured 0.800 and 0.120 on their own rows, and two rows rendered at forced
  levels 0.9 / 0.2 produced 832 / 182 meter pixels.
- **Level meters read realistically.** They mapped the raw linear peak
  amplitude, so ordinary music (−20 dBFS is only 0.1 of full scale) barely
  moved the bar. The meter now uses a −50 dB … 0 dB curve: −20 dB fills ~60 %,
  −6 dB ~88 %, and below −50 dB the bar is empty. Measured on live audio,
  a 0.63 full-scale peak now shows as 0.92 instead of 0.63.
- **No duplicate rows after switching the output device.** Windows keeps an
  app's previous session alive on the old endpoint after the default changes
  (usually inactive). The mixer now lists an app on a non-default endpoint only
  while it is actually rendering audio there, so switching no longer shows the
  same program under both devices; a program genuinely still playing on another
  device keeps its row with that device's badge.
- **Icons survive a device switch.** Rows are keyed by device + app, so a switch
  recreates them; the resolved icon is now cached per process and restored
  immediately instead of the row falling back to the initials tile (which looked
  like a corrupted icon for a second).
- **No brief duplicate from the fade-out grace.** A row that is superseded by the
  same app on the new device is dropped at once instead of lingering for the
  6-second inactive grace period.

## [1.2.0] - 2026-12-03

### Fixed

- **Hotkeys work in games.** The low-level keyboard hook now lives on a
  dedicated input thread with its own message pump, so a busy UI thread can no
  longer make Windows silently drop it (the old health check also reinstalled
  the hook from a thread without a message loop, which left it dead until
  restart). The hook is probed and reinstalled every 10 s, and a second
  detector based on raw input (`RIDEV_INPUTSINK`) fires the hotkey when a game
  or anti-cheat blocks the hook entirely. Duplicate fires are de-duplicated.
- **The overlay appears over games.** It is now click-through and never
  activates, re-asserts `HWND_TOPMOST` on every show and every 400 ms while
  visible (a game that raises itself to topmost can no longer hide it), and is
  positioned with `SetWindowPos` in physical pixels — mixed-DPI
  multi-monitor setups used to compute the position from the wrong DPI and
  could place the HUD off-screen.
- **Per-app volume finds game sessions.** Session lookup no longer assumes the
  default Multimedia endpoint: every active render endpoint is searched, exact
  process id first and then a process-name match for launcher/helper
  processes. A watchdog restarts the audio worker if a CoreAudio call blocks on
  an exclusive-mode device — previously that one stuck call disabled per-app
  volume until the app was restarted.
- **Icon retrieval reworked.** The icon the window itself displays
  (`WM_GETICON`, then the class icon, then child windows for UWP hosts and
  launchers) is preferred, followed by a 256 px executable icon
  (`PrivateExtractIcons` → shell large icon → `ExtractAssociatedIcon`), cached
  in memory and as PNG in `%LOCALAPPDATA%\SmartVol\IconCache`. Resolution takes
  ~10 ms for normal windows, protected processes are no longer re-queried and
  logged on every hotkey press, and the overlay shows the app's initials when
  no icon can be obtained.

### Added

- Settings → Startup → **Start as administrator when Windows starts**. This
  registers a Task Scheduler task named `SmartVol` (trigger: sign-in +20 s,
  principal: the current user, `RunLevel=HighestAvailable`, no time limit) so
  SmartVol starts elevated without a UAC prompt at every logon. Enabling or
  removing it asks for elevation once, because Windows only lets an elevated
  process change the run level of a task. The classic "Run SmartVol when
  Windows starts" checkbox stays available for normal-rights starts; the two
  are mutually exclusive and the Run-key entry is removed while the task is
  used.
- The Run-key entry now repairs itself when the executable has been moved: a
  stale path (the old `SmartVolCSharp\publish\SmartVol.exe` location, for
  example) is rewritten to the current executable on start-up.
- `SmartVol.exe --diag-startup` — reports whether the Run key/scheduled task
  exist and writes the generated task definition to a temp file, then exits.
- Tray → **Restart as administrator (games)**, for games that run elevated:
  Windows hides their executable path from a medium-integrity process, and
  some anti-cheat setups block low-level hooks coming from a lower integrity
  level.
- Muted sessions are called out in the overlay.
- Per-press diagnostics in `smartvol.log` (`Per-app +5% → game.exe pid=… vol=…
  device=…`, `Overlay placed at …`).
- `SmartVol.exe --diag` — reports elevation, hook/raw-input status, the
  foreground window, where its icon came from and whether it has an audio
  session, then exits.
- `SMARTVOL_TRACE_INPUT=1` logs every key event seen by both detectors.

## [1.1.1] - 2026-10-11

### Fixed

- Reduced stuttering during per-app volume hotkeys by moving session work off
  the UI thread, coalescing repeated same-direction presses for one process,
  and preferring exact audio-session PID matches.
- Restored per-app overlay icons with background extraction and persistent
  caching under `%LOCALAPPDATA%\SmartVol\IconCache`.
- Kept loaded app icons visible across repeated hotkeys and switches between
  per-app and system volume overlays.
- Retrieved executable paths for games that do not expose `Process.MainModule`,
  allowing their icons to be extracted and cached.

### Release assets

- `SmartVol.exe` — framework-dependent Windows x64 single-file executable;
  requires the .NET 10 Windows Desktop Runtime.
- The self-contained `SmartVol-portable.exe` is intentionally deferred and is
  not included in this release.
