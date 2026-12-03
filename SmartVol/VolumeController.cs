using System.Diagnostics;
using System.Windows.Media;
using SmartVol.Services;
using SmartVol.UI;

namespace SmartVol;

/// <summary>
/// Bridges hotkey events to audio + overlay. Per-app audio work is serialized
/// off the UI thread so session enumeration cannot stall foreground input.
///
/// A watchdog restarts the worker if a CoreAudio call blocks forever — an
/// exclusive-mode game can hang endpoint enumeration, and without the watchdog
/// that single stuck call would silently disable per-app volume until restart.
/// </summary>
public sealed class VolumeController
{
    private const double StuckWorkerMs = 5000;

    private readonly OverlayWindow _overlay;
    private readonly AudioService _audio;
    private readonly AppIconService _icons;
    private readonly AppConfig _config;
    private readonly object _lock = new();
    private readonly LinkedList<AppAdjustmentRequest> _queue = new();
    private readonly HashSet<(int Pid, long StartTicks, IntPtr Hwnd)> _iconLoads = new();
    private bool _workerRunning;
    private long _workerStartedTicks;

    public VolumeController(OverlayWindow overlay, AudioService audio, AppIconService icons, AppConfig config)
    {
        _overlay = overlay;
        _audio = audio;
        _icons = icons;
        _config = config;
    }

    public void Handle(VolumeAction action)
    {
        try
        {
            double step = _config.Step;
            switch (action)
            {
                case VolumeAction.AppUp:
                    AdjustApp(step);
                    break;
                case VolumeAction.AppDown:
                    AdjustApp(-step);
                    break;
                case VolumeAction.SystemUp:
                    AdjustSystem(step);
                    break;
                default:
                    AdjustSystem(-step);
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("VolumeController.Handle failed", ex);
        }
    }

    private void AdjustApp(double delta)
    {
        var target = ForegroundAppService.CaptureForegroundWindow();
        if (target == null)
        {
            AppLogger.Info("Per-app volume ignored: no foreground window");
            return;
        }

        if (target.Pid == Environment.ProcessId)
        {
            AppLogger.Info("Per-app volume ignored: SmartVol itself is focused");
            return;
        }

        if (ForegroundAppService.IsDesktopWindow(target.Handle))
            return;

        bool startWorker;
        lock (_lock)
        {
            var last = _queue.Last;
            if (last != null && last.Value.Target.Pid == target.Pid &&
                Math.Sign(last.Value.Delta) == Math.Sign(delta))
            {
                last.Value = last.Value with { Delta = last.Value.Delta + delta };
            }
            else
            {
                _queue.AddLast(new AppAdjustmentRequest(target, delta));
            }

            startWorker = ShouldStartWorkerLocked();
            if (startWorker)
            {
                _workerRunning = true;
                _workerStartedTicks = Stopwatch.GetTimestamp();
            }
        }

        if (startWorker)
            _ = Task.Run(ProcessQueue);
    }

    private bool ShouldStartWorkerLocked()
    {
        if (!_workerRunning)
            return true;

        double elapsed = ElapsedMs(_workerStartedTicks);
        if (elapsed < StuckWorkerMs)
            return false;

        AppLogger.Error(
            $"Audio worker has been blocked for {elapsed:F0} ms — starting a replacement worker");
        return true;
    }

    private void ProcessQueue()
    {
        while (true)
        {
            AppAdjustmentRequest request;
            lock (_lock)
            {
                if (_queue.Count == 0)
                {
                    _workerRunning = false;
                    return;
                }

                request = _queue.First!.Value;
                _queue.RemoveFirst();
            }

            try
            {
                Process(request);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Asynchronous app volume adjustment failed", ex);
            }
        }
    }

    private void Process(AppAdjustmentRequest request)
    {
        var app = ForegroundAppService.GetForeground(request.Target);
        if (app == null)
        {
            AppLogger.Info("Per-app volume skipped: the foreground process exited");
            return;
        }

        bool hasSession = _audio.TryAdjustAppVolume(
            app.Pid, app.ProcessName, request.Delta, out var state, out int devicesScanned);

        ImageSource? icon = _icons.GetCached(app.Pid, app.ProcessStartTimeUtcTicks, app.Hwnd);

        string step = request.Delta >= 0
            ? $"+{request.Delta:P0}"
            : $"{request.Delta:P0}";

        if (hasSession)
        {
            AppLogger.Info(
                $"Per-app {step} → {app.ProcessName} pid={app.Pid} hwnd=0x{app.Hwnd:X} " +
                $"vol={state.Volume:P0} device=\"{state.DeviceFriendlyName}\" muted={state.Muted}");
        }
        else
        {
            AppLogger.Info(
                $"Per-app {step} → {app.ProcessName} pid={app.Pid} hwnd=0x{app.Hwnd:X}: " +
                $"no audio session on {devicesScanned} render device(s)");
        }

        _ = _overlay.Dispatcher.BeginInvoke(() =>
        {
            if (hasSession)
            {
                _overlay.ShowAppVolume(
                    app.Pid, app.DisplayName, app.WindowTitle, icon,
                    state.Volume, state.Muted, _config);
            }
            else
            {
                _overlay.ShowNoSession(
                    app.Pid, app.DisplayName, app.WindowTitle, icon, _config);
            }
        });

        if (icon == null)
            StartIconLoad(app);
    }

    private void StartIconLoad(ForegroundApp app)
    {
        var key = (app.Pid, app.ProcessStartTimeUtcTicks, app.Hwnd);
        lock (_lock)
        {
            if (!_iconLoads.Add(key))
                return;
        }

        _ = LoadIconAsync(app, key);
    }

    private async Task LoadIconAsync(
        ForegroundApp app, (int Pid, long StartTicks, IntPtr Hwnd) key)
    {
        try
        {
            var result = await _icons
                .GetOrLoadAsync(app.Pid, app.ProcessStartTimeUtcTicks, app.Hwnd, app.ProcessName)
                .ConfigureAwait(false);

            if (result.Icon != null)
            {
                AppLogger.Info($"Icon resolved for {app.ProcessName} pid={app.Pid}: {result.Source}");
                _ = _overlay.Dispatcher.BeginInvoke(() => _overlay.SetAppIcon(app.Pid, result.Icon));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Asynchronous app icon update failed for pid={app.Pid}", ex);
        }
        finally
        {
            lock (_lock)
            {
                _iconLoads.Remove(key);
            }
        }
    }

    private void AdjustSystem(double delta)
    {
        if (!_audio.TryAdjustMasterVolume(delta, out double volume))
        {
            AppLogger.Error("System volume adjustment failed");
            return;
        }

        AppLogger.Info($"System volume {volume:P0}");
        _overlay.ShowSystemVolume(volume, _audio.SystemVolumeIcon, _config);
    }

    private static double ElapsedMs(long sinceTicks) =>
        (Stopwatch.GetTimestamp() - sinceTicks) * 1000.0 / Stopwatch.Frequency;

    private sealed record AppAdjustmentRequest(ForegroundWindowSnapshot Target, double Delta);
}
