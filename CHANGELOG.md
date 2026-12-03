# Changelog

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
