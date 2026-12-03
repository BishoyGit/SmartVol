using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SmartVol.Services;

public sealed record AudioDeviceInfo(string Id, string FriendlyName);

/// <summary>State of a per-app audio session after a volume change.</summary>
public readonly record struct AppVolumeState(
    bool HasSession,
    double Volume,
    bool Muted,
    string? DeviceFriendlyName);

/// <summary>
/// All CoreAudio access (per-app sessions, master volume, and the device list).
///
/// Session lookup is deliberately not limited to the default endpoint: a game
/// keeps rendering to the device it opened, so after the user switches the
/// default output (or when a game uses the "communications" role) the session
/// can live on a different device. Every active render endpoint is searched,
/// exact process id first, then a process-name match for launchers that play
/// audio from a helper process.
/// </summary>
public sealed class AudioService
{
    private ImageSource? _systemIcon;

    private static float Clamp01(float value) => value < 0f ? 0f : value > 1f ? 1f : value;

    /// <summary>
    /// Adjusts the audio-session volume of <paramref name="pid"/> by
    /// <paramref name="step"/> and reports the resulting state.
    /// </summary>
    public bool TryAdjustAppVolume(
        int pid, string? processName, double step,
        out AppVolumeState state, out int devicesScanned)
    {
        state = default;
        devicesScanned = 0;

        if (pid <= 0)
            return false;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = GetCandidateDevices(enumerator);
            try
            {
                foreach (var device in devices)
                {
                    devicesScanned++;

                    AudioSessionControl? session = null;
                    try
                    {
                        session = FindSession(device, pid, processName);
                        if (session == null)
                            continue;

                        var volume = session.SimpleAudioVolume;
                        float current = volume.Volume;
                        float next = Clamp01(current + (float)step);
                        if (Math.Abs(next - current) > 1e-6f)
                            volume.Volume = next;

                        state = new AppVolumeState(true, next, SafeMute(volume), SafeDeviceName(device));
                        return true;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error($"Audio session access failed for pid={pid}", ex);
                    }
                    finally
                    {
                        session?.Dispose();
                    }
                }
            }
            finally
            {
                foreach (var device in devices)
                {
                    try
                    {
                        device.Dispose();
                    }
                    catch
                    {
                        // Device disappeared mid-enumeration — ignore.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("TryAdjustAppVolume failed", ex);
        }

        return false;
    }

    public bool TryAdjustMasterVolume(double step, out double newVolume)
    {
        newVolume = 0;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            float current = device.AudioEndpointVolume.MasterVolumeLevelScalar;
            float next = Clamp01(current + (float)step);
            device.AudioEndpointVolume.MasterVolumeLevelScalar = next;
            newVolume = next;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("TryAdjustMasterVolume failed", ex);
            return false;
        }
    }

    public List<AudioDeviceInfo> GetActiveRenderDevices()
    {
        var result = new List<AudioDeviceInfo>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var device in devices)
            {
                try
                {
                    result.Add(new AudioDeviceInfo(device.ID.Trim(), device.FriendlyName));
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Skipping unreadable audio endpoint", ex);
                }
                finally
                {
                    try
                    {
                        device.Dispose();
                    }
                    catch
                    {
                        // Ignore.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("GetActiveRenderDevices failed", ex);
        }

        return result;
    }

    public string? GetDefaultDeviceId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
        }
        catch (Exception ex)
        {
            AppLogger.Error("GetDefaultDeviceId failed", ex);
            return null;
        }
    }

    public void SetDefaultDevice(string deviceId) =>
        DefaultDevicePolicy.SetDefaultEndpoint(deviceId);

    public ImageSource? SystemVolumeIcon => _systemIcon ??= LoadAppIconResource();

    private static ImageSource? LoadAppIconResource()
    {
        try
        {
            var frame = BitmapFrame.Create(
                new Uri("pack://application:,,,/Assets/app.ico"),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }
        catch (Exception ex)
        {
            AppLogger.Error("LoadAppIconResource failed", ex);
            return null;
        }
    }

    // ------------------------------------------------------------ internals

    /// <summary>
    /// Default endpoint first (the common case, fastest), then every other
    /// active render endpoint, de-duplicated by endpoint id.
    /// </summary>
    private static List<MMDevice> GetCandidateDevices(MMDeviceEnumerator enumerator)
    {
        var devices = new List<MMDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(MMDevice? device)
        {
            if (device == null)
                return;

            try
            {
                if (seen.Add(device.ID))
                {
                    devices.Add(device);
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Unreadable audio endpoint skipped", ex);
            }

            try
            {
                device.Dispose();
            }
            catch
            {
                // Ignore.
            }
        }

        foreach (var role in new[] { Role.Multimedia, Role.Console, Role.Communications })
        {
            try
            {
                Add(enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role));
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Default render endpoint unavailable for role {role}", ex);
            }
        }

        try
        {
            using var all = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var device in all)
                Add(device);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Render endpoint enumeration failed", ex);
        }

        return devices;
    }

    private static AudioSessionControl? FindSession(MMDevice device, int pid, string? processName)
    {
        SessionCollection? sessions;
        try
        {
            sessions = device.AudioSessionManager.Sessions;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Session enumeration failed for \"{SafeDeviceName(device)}\"", ex);
            return null;
        }

        try
        {
            // Pass 1: exact process id.
            for (int i = 0; i < sessions.Count; i++)
            {
                var session = TryGetSession(sessions, i);
                if (session == null)
                    continue;

                uint sessionPid = GetSessionPid(session);
                if (sessionPid != 0 && sessionPid == (uint)pid)
                    return session;

                session.Dispose();
            }

            if (string.IsNullOrWhiteSpace(processName))
                return null;

            // Pass 2: same executable name (launcher/helper processes).
            for (int i = 0; i < sessions.Count; i++)
            {
                var session = TryGetSession(sessions, i);
                if (session == null)
                    continue;

                uint sessionPid = GetSessionPid(session);
                if (sessionPid != 0 && sessionPid != (uint)pid &&
                    NamesMatch(GetSessionProcessName(sessionPid), processName))
                    return session;

                session.Dispose();
            }
        }
        finally
        {
            try
            {
                sessions.Dispose();
            }
            catch
            {
                // Ignore.
            }
        }

        return null;
    }

    private static AudioSessionControl? TryGetSession(SessionCollection sessions, int index)
    {
        try
        {
            return sessions[index];
        }
        catch
        {
            // Stale session whose owner just exited — skip it.
            return null;
        }
    }

    private static uint GetSessionPid(AudioSessionControl session)
    {
        try
        {
            if (session.State == AudioSessionState.AudioSessionStateExpired)
                return 0;

            return session.GetProcessID;
        }
        catch
        {
            return 0;
        }
    }

    private static string? GetSessionProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private static bool NamesMatch(string? sessionProcessName, string? processName)
    {
        if (string.IsNullOrWhiteSpace(sessionProcessName) || string.IsNullOrWhiteSpace(processName))
            return false;

        return string.Equals(
            Path.GetFileNameWithoutExtension(sessionProcessName),
            Path.GetFileNameWithoutExtension(processName),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool SafeMute(SimpleAudioVolume volume)
    {
        try
        {
            return volume.Mute;
        }
        catch
        {
            return false;
        }
    }

    private static string? SafeDeviceName(MMDevice device)
    {
        try
        {
            return device.FriendlyName;
        }
        catch
        {
            return null;
        }
    }
}
