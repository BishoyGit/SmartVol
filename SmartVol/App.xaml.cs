using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using SmartVol.Services;
using SmartVol.UI;

namespace SmartVol;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Global\SmartVol_SingleInstance";

    private Mutex? _mutex;
    private InputService? _input;
    private DeviceChangeWatcher? _deviceWatcher;
    private TrayManager? _tray;
    private OverlayWindow? _overlay;
    private SettingsWindow? _settings;
    private ConfigService? _configService;
    private AppConfig? _config;
    private AudioService? _audio;
    private AppIconService? _icons;
    private VolumeController? _controller;
    private MixerService? _mixer;
    private MixerWindow? _mixerWindow;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppLogger.Info("SmartVol starting up");

        _mutex = new Mutex(true, MutexName, out bool firstInstance);
        if (!firstInstance)
        {
            System.Windows.MessageBox.Show(
                "SmartVol is already running.\nLook for its icon in the system tray.",
                "SmartVol", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.Error("Dispatcher exception", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLogger.Error("Process exception: " + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.Error("Background task exception", args.Exception);
            args.SetObserved();
        };

        _configService = new ConfigService();
        _config = _configService.Load();

        // The Run-key entry points at a stale path when the executable has been
        // moved; repair it so "run at startup" keeps working.
        Safe(StartupService.RepairRunKeyPath, "Run-at-startup path repair failed");

        _audio = new AudioService();
        _icons = new AppIconService();
        _mixer = new MixerService();
        _overlay = new OverlayWindow();
        _controller = new VolumeController(_overlay, _audio, _icons, _config);

        _input = new InputService(action =>
            Dispatcher.BeginInvoke(() => _controller.Handle(action)));
        Safe(_input.Start, "Hotkey start failed");
        Safe(() => _input.SetBindings(
            HotkeyBindings.FromConfig(_config), _config.HotkeyEitherSideModifiers),
            "Hotkey bindings load failed");

        _tray = new TrayManager(
            _audio, _config,
            onOpenPanel: () => Dispatcher.BeginInvoke(ShowMixer),
            onSettings: () => Dispatcher.BeginInvoke(ShowSettings),
            onFixHotkeys: () => Dispatcher.BeginInvoke(() => Safe(() => _input?.Restart(), "Hotkey restart failed")),
            onRestartElevated: () => Dispatcher.BeginInvoke(RestartElevated),
            onExit: () => Dispatcher.BeginInvoke(ShutdownApp));
        _tray.Start();

        // Must be created on the UI thread (owns a DispatcherTimer).
        _deviceWatcher = new DeviceChangeWatcher(() => Dispatcher.BeginInvoke(() =>
        {
            _tray?.RebuildMenu();
            _settings?.RefreshDevices();
            _mixerWindow?.Refresh();
        }));
        _deviceWatcher.Start();

        if (e.Args.Contains("--show-settings", StringComparer.OrdinalIgnoreCase))
            Dispatcher.BeginInvoke(ShowSettings);

        if (e.Args.Contains("--show-mixer", StringComparer.OrdinalIgnoreCase))
            Dispatcher.BeginInvoke(ShowMixer);

        if (e.Args.Contains("--selftest-audio", StringComparer.OrdinalIgnoreCase))
            Dispatcher.BeginInvoke(RunAudioSelfTest);

        if (e.Args.Contains("--diag", StringComparer.OrdinalIgnoreCase))
            Dispatcher.BeginInvoke(RunDiagnostics);

        if (e.Args.Contains("--diag-startup", StringComparer.OrdinalIgnoreCase))
            Dispatcher.BeginInvoke(RunStartupDiagnostics);
    }

    /// <summary>
    /// Hidden diagnostic: exercises device enumeration, default-device
    /// selection (re-selecting the current default = harmless no-op) and a
    /// net-zero master-volume round trip, then exits. Results go to the log.
    /// </summary>
    private void RunAudioSelfTest()
    {
        try
        {
            var devices = _audio!.GetActiveRenderDevices();
            AppLogger.Info($"SELFTEST render devices: {devices.Count}");
            foreach (var device in devices)
                AppLogger.Info($"SELFTEST device: {device.FriendlyName} [{device.Id}]");

            string? currentDefault = _audio.GetDefaultDeviceId();
            AppLogger.Info($"SELFTEST current default: {currentDefault}");
            if (currentDefault != null)
            {
                _audio.SetDefaultDevice(currentDefault);
                AppLogger.Info("SELFTEST re-select current default: OK");
            }

            if (_audio.TryAdjustMasterVolume(-0.05, out double lowered) &&
                _audio.TryAdjustMasterVolume(0.05, out double restored))
            {
                AppLogger.Info($"SELFTEST master volume round trip: OK ({lowered:P0} -> {restored:P0})");
            }
            else
            {
                AppLogger.Error("SELFTEST master volume round trip failed");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("SELFTEST failed", ex);
        }
        finally
        {
            ShutdownApp();
        }
    }

    /// <summary>
    /// Hidden diagnostic for game compatibility: dumps the input layer status,
    /// the foreground window, where its icon came from, and whether it has an
    /// audio session. Exits afterwards. Run it, then send smartvol.log.
    /// </summary>
    private void RunDiagnostics()
    {
        try
        {
            AppLogger.Info(
                $"DIAG elevated={NativeMethods.IsProcessElevated()} " +
                $"hook={_input?.HookInstalled} rawInput={_input?.RawInputRegistered} " +
                $"os={Environment.OSVersion.Version}");

            var devices = _audio!.GetActiveRenderDevices();
            AppLogger.Info($"DIAG render devices: {devices.Count}");
            foreach (var device in devices)
                AppLogger.Info($"DIAG device: {device.FriendlyName}");

            var snapshot = ForegroundAppService.CaptureForegroundWindow();
            if (snapshot == null)
            {
                AppLogger.Info("DIAG no foreground window");
                return;
            }

            var app = ForegroundAppService.GetForeground(snapshot);
            AppLogger.Info(
                $"DIAG foreground: hwnd=0x{snapshot.Handle:X} pid={snapshot.Pid} " +
                $"exe={app?.ProcessName} title=\"{app?.WindowTitle}\"");

            if (app == null)
                return;

            var watch = Stopwatch.StartNew();
            var icon = _icons!
                .GetOrLoadAsync(app.Pid, app.ProcessStartTimeUtcTicks, app.Hwnd, app.ProcessName)
                .GetAwaiter().GetResult();
            AppLogger.Info(
                $"DIAG icon: source={icon.Source} resolved={icon.Icon != null} " +
                $"in {watch.ElapsedMilliseconds} ms");

            bool hasSession = _audio.TryAdjustAppVolume(
                app.Pid, app.ProcessName, 0, out var state, out int scanned);
            AppLogger.Info(hasSession
                ? $"DIAG session: device=\"{state.DeviceFriendlyName}\" vol={state.Volume:P0} muted={state.Muted} scanned={scanned}"
                : $"DIAG session: none found on {scanned} device(s)");

            AppLogger.Info("DIAG done");
        }
        catch (Exception ex)
        {
            AppLogger.Error("DIAG failed", ex);
        }
        finally
        {
            ShutdownApp();
        }
    }

    /// <summary>
    /// Hidden diagnostic for the startup integration: reports the current
    /// state and writes the scheduled-task definition to a temp file, then
    /// exits without changing anything.
    /// </summary>
    private void RunStartupDiagnostics()
    {
        try
        {
            AppLogger.Info(
                $"STARTUP elevated={NativeMethods.IsProcessElevated()} " +
                $"runKey={StartupService.IsRunKeyEnabled()} " +
                $"taskInstalled={StartupService.IsElevatedTaskInstalled()} " +
                $"exe=\"{Environment.ProcessPath}\"");

            string path = StartupService.WriteTaskDefinitionForDiagnostics();
            AppLogger.Info($"STARTUP task definition written to {path}");
        }
        catch (Exception ex)
        {
            AppLogger.Error("STARTUP diagnostics failed", ex);
        }
        finally
        {
            ShutdownApp();
        }
    }

    /// <summary>
    /// Opens (or toggles) the tray mixer panel. The window is created lazily:
    /// the panel is optional and costs a whole visual tree.
    /// </summary>
    private void ShowMixer()
    {
        try
        {
            _mixerWindow ??= new MixerWindow(
                _mixer!, _icons!, _audio!, onSettings: ShowSettings);
            _mixerWindow.ShowPanel();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Could not open the mixer panel", ex);
        }
    }

    private void ShowSettings()    {
        if (_settings != null)
        {
            if (_settings.WindowState == WindowState.Minimized)
                _settings.WindowState = WindowState.Normal;
            _settings.Activate();
            return;
        }

        _settings = new SettingsWindow(
            _configService!, _config!, _audio!,
            onChanged: () =>
            {
                _tray?.RebuildMenu();
                _input?.SetBindings(
                    HotkeyBindings.FromConfig(_config!), _config!.HotkeyEitherSideModifiers);
                _mixerWindow?.Refresh();
            },
            onCaptureStateChanged: suspended => _input?.SetSuspended(suspended));
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
    }

    /// <summary>
    /// Relaunches SmartVol with the "runas" verb. Needed for games that run
    /// elevated: a medium-integrity process cannot read their icon, and some
    /// anti-cheat setups block low-level hooks coming from a lower integrity
    /// level. The single-instance mutex is released first so the elevated
    /// instance can take over.
    /// </summary>
    private void RestartElevated()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            AppLogger.Error("Cannot restart elevated: executable path is unknown");
            return;
        }

        AppLogger.Info("Restarting SmartVol as administrator");

        var mutex = _mutex;
        _mutex = null;
        try
        {
            mutex?.ReleaseMutex();
        }
        catch
        {
            // Not owned — fine.
        }

        mutex?.Dispose();

        try
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            AppLogger.Info("Elevation was cancelled");
            RestoreMutex();
            return;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Restart as administrator failed", ex);
            RestoreMutex();
            return;
        }

        ShutdownApp();
    }

    private void RestoreMutex()
    {
        try
        {
            _mutex = new Mutex(true, MutexName, out _);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Could not re-acquire the single-instance mutex", ex);
        }
    }

    private static void Safe(Action action, string context)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLogger.Error(context, ex);
        }
    }

    private void ShutdownApp()
    {
        Safe(() => _tray?.Dispose(), "Tray shutdown failed");
        Safe(() => _deviceWatcher?.Dispose(), "Device watcher shutdown failed");
        Safe(() => _input?.Dispose(), "Hotkey shutdown failed");
        Safe(() => _mixerWindow?.Close(), "Mixer shutdown failed");
        Safe(() => _overlay?.Close(), "Overlay shutdown failed");

        AppLogger.Info("SmartVol shutting down");

        try
        {
            _mutex?.ReleaseMutex();
        }
        catch
        {
            // Already released or not owned — safe to ignore during shutdown.
        }

        _mutex?.Dispose();
        Shutdown();
    }
}
