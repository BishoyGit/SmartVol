using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SmartVol.Services;

/// <summary>One active render endpoint as shown at the top of the mixer panel.</summary>
public sealed record MixerDevice(
    string Id,
    string FriendlyName,
    bool IsDefault,
    float Volume,
    bool Muted);

/// <summary>
/// One app on one device. Sessions are grouped by app identity (the session's
/// display name), so the panel shows a single slider per app/device pair – like
/// the Windows mixer – and setting it updates every session that app owns on
/// that endpoint (Chrome/Discord frequently open several).
/// </summary>
public sealed record MixerApp(
    string Key,
    string DeviceId,
    string DeviceName,
    bool IsCurrentOutput,
    int ProcessId,
    string DisplayName,
    string ProcessName,
    long ProcessStartTicks,
    bool IsSystemSounds,
    float Volume,
    bool Muted,
    bool IsActive,
    int SessionCount);

/// <summary>Everything the panel needs for one repaint, captured off the UI thread.</summary>
public sealed record MixerSnapshot(
    IReadOnlyList<MixerDevice> Devices,
    IReadOnlyList<MixerApp> Apps,
    string? CurrentOutputId);

/// <summary>
/// CoreAudio enumeration for the mixer panel: every app that has an audio
/// session on <em>any</em> active render endpoint, paired with the device it is
/// actually rendering to. This is deliberately broader than the per-app hotkey
/// path in <see cref="AudioService"/> – it must show a game that is still
/// playing on the headset after the default output was switched to the speakers.
///
/// Cost is kept low for the panel's refresh loop:
///  * one enumerator + one endpoint pass per capture,
///  * session collections and devices are cached between captures for writes,
///  * captures are serialized and never touch the UI thread,
///  * all writable state is updated under a single lock, so a slider drag cannot
///    race a refresh.
/// </summary>
public sealed class MixerService
{
    private sealed class DeviceEntry : IDisposable
    {
        public required MMDevice Device { get; init; }

        public required string Id { get; init; }

        public required string Name { get; init; }

        public SessionCollection? Sessions { get; set; }

        /// <summary>Endpoint-level peak meter (what the master bar visualises).</summary>
        public AudioMeterInformation? Meter { get; set; }

        /// <summary>Row key (device id + app identity) to the sessions it controls.</summary>
        public Dictionary<string, RowSessions> ByKey { get; } = new(StringComparer.Ordinal);

        public void Dispose()
        {
            foreach (var group in ByKey.Values)
            {
                foreach (var session in group.Sessions)
                    SafeDispose(session);
            }

            ByKey.Clear();

            var collection = Sessions;
            Sessions = null;
            if (collection != null)
            {
                try
                {
                    collection.Dispose();
                }
                catch
                {
                    // Endpoint disappeared mid-capture – nothing to release.
                }
            }

            try
            {
                Device.Dispose();
            }
            catch
            {
                // Ignore.
            }
        }
    }

    /// <summary>The sessions behind one panel row, plus their peak meters.</summary>
    private sealed class RowSessions(
        List<AudioSessionControl> sessions,
        List<AudioMeterInformation> meters)
    {
        public List<AudioSessionControl> Sessions { get; } = sessions;

        public List<AudioMeterInformation> Meters { get; } = meters;
    }

    private readonly object _gate = new();
    private readonly object _captureGate = new();

    private Dictionary<string, DeviceEntry> _devices = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, RowSessions> _sessionsByKey = new(StringComparer.Ordinal);
    private string? _currentOutputId;
    private long _lastCaptureTicks;

    /// <summary>
    /// While Windows re-parents a session to the new default endpoint (about a
    /// second after an output switch) the session's meter briefly reports the
    /// endpoint mix, which made two rows show the same level. Meters stay at zero
    /// across that window instead.
    /// </summary>
    private long _metersPausedUntilTicks;

    /// <summary>Last known default render endpoint (trimmed endpoint id).</summary>
    public string? CurrentOutputId
    {
        get
        {
            lock (_gate)
                return _currentOutputId;
        }
    }

    /// <summary>
    /// Enumerates endpoints and sessions. Runs on a worker thread; the returned
    /// snapshot is immutable data, safe to hand to the UI.
    /// </summary>
    public MixerSnapshot Capture()
    {
        lock (_captureGate)
        {
            var devices = new List<MixerDevice>();
            var apps = new List<MixerApp>();
            var next = new Dictionary<string, DeviceEntry>(StringComparer.OrdinalIgnoreCase);
            string? currentOutputId = null;

            try
            {
                using var enumerator = new MMDeviceEnumerator();

                // The "chosen output device" is the Multimedia default – the same
                // endpoint the master-volume hotkeys and the overlay use.
                try
                {
                    using var current = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    currentOutputId = current.ID.Trim();
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Mixer: no default render endpoint", ex);
                }

                foreach (var (id, name) in ListEndpoints(enumerator))
                {
                    DeviceEntry? entry = null;
                    try
                    {
                        var device = enumerator.GetDevice(id);
                        entry = new DeviceEntry { Device = device, Id = id, Name = name };
                        CaptureDevice(entry, currentOutputId, apps, devices);
                        next[id] = entry;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error($"Mixer: endpoint \"{name}\" unavailable", ex);
                        entry?.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Mixer capture failed", ex);
            }

            Dictionary<string, DeviceEntry> retired;
            lock (_gate)
            {
                bool outputChanged =
                    _currentOutputId != null &&
                    currentOutputId != null &&
                    !string.Equals(_currentOutputId, currentOutputId, StringComparison.OrdinalIgnoreCase);

                if (outputChanged)
                {
                    _metersPausedUntilTicks = Stopwatch.GetTimestamp() + (long)(1.5 * Stopwatch.Frequency);
                    AppLogger.Info("Mixer: default output changed, level meters paused while sessions migrate");
                }

                retired = _devices;
                _devices = next;
                _sessionsByKey = BuildSessionIndex(next);
                _currentOutputId = currentOutputId;
                _lastCaptureTicks = Stopwatch.GetTimestamp();
            }

            foreach (var entry in retired.Values)
                entry.Dispose();

            apps.Sort(CompareApps);
            devices.Sort((a, b) =>
            {
                int byDefault = b.IsDefault.CompareTo(a.IsDefault);
                return byDefault != 0
                    ? byDefault
                    : string.Compare(a.FriendlyName, b.FriendlyName, StringComparison.CurrentCultureIgnoreCase);
            });

            return new MixerSnapshot(devices, apps, currentOutputId);
        }
    }

    /// <summary>Sets the volume of every session behind one panel row.</summary>
    public bool TrySetAppVolume(string appKey, float volume, out float applied)
    {
        applied = Math.Clamp(volume, 0f, 1f);

        lock (_gate)
        {
            if (!_sessionsByKey.TryGetValue(appKey, out var group) || group.Sessions.Count == 0)
                return false;

            bool any = false;
            foreach (var session in group.Sessions)
            {
                try
                {
                    var simple = session.SimpleAudioVolume;
                    simple.Volume = applied;
                    applied = simple.Volume;
                    any = true;
                }
                catch (Exception ex)
                {
                    // Expired session or a device that was just unplugged.
                    AppLogger.Error("Mixer: could not set a session volume", ex);
                }
            }

            return any;
        }
    }

    public bool TrySetAppMuted(string appKey, bool muted)
    {
        lock (_gate)
        {
            if (!_sessionsByKey.TryGetValue(appKey, out var group) || group.Sessions.Count == 0)
                return false;

            bool any = false;
            foreach (var session in group.Sessions)
            {
                try
                {
                    session.SimpleAudioVolume.Mute = muted;
                    any = true;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Mixer: could not mute a session", ex);
                }
            }

            return any;
        }
    }

    public bool TrySetDeviceVolume(string deviceId, float volume, out float applied)
    {
        applied = Math.Clamp(volume, 0f, 1f);

        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out var entry))
                return false;

            try
            {
                var endpoint = entry.Device.AudioEndpointVolume;
                endpoint.MasterVolumeLevelScalar = applied;
                applied = endpoint.MasterVolumeLevelScalar;
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Mixer: could not set master volume for \"{entry.Name}\"", ex);
                return false;
            }
        }
    }

    public bool TrySetDeviceMuted(string deviceId, bool muted)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(deviceId, out var entry))
                return false;

            try
            {
                entry.Device.AudioEndpointVolume.Mute = muted;
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Mixer: could not set master mute for \"{entry.Name}\"", ex);
                return false;
            }
        }
    }

    // ------------------------------------------------------------ internals

    private static Dictionary<string, RowSessions> BuildSessionIndex(
        Dictionary<string, DeviceEntry> devices)
    {
        var index = new Dictionary<string, RowSessions>(StringComparer.Ordinal);
        foreach (var entry in devices.Values)
        {
            foreach (var (key, group) in entry.ByKey)
                index[key] = group;
        }

        return index;
    }

    /// <summary>Instantaneous output peak (0..1) of one panel row.</summary>
    public float GetPeak(string appKey)
    {
        lock (_gate)
        {
            if (Stopwatch.GetTimestamp() < _metersPausedUntilTicks)
                return 0f;

            if (!_sessionsByKey.TryGetValue(appKey, out var group))
                return 0f;

            float peak = 0f;
            foreach (var meter in group.Meters)
            {
                try
                {
                    float value = meter.MasterPeakValue;
                    if (value > peak)
                        peak = value;
                }
                catch
                {
                    // Meter unavailable while the device is reconfiguring.
                }
            }

            return Math.Clamp(peak, 0f, 1f);
        }
    }

    /// <summary>Instantaneous peak (0..1) of an endpoint (the master bar meter).</summary>
    public float GetDevicePeak(string deviceId)
    {
        lock (_gate)
        {
            if (Stopwatch.GetTimestamp() < _metersPausedUntilTicks)
                return 0f;

            if (!_devices.TryGetValue(deviceId, out var entry))
                return 0f;

            try
            {
                return Math.Clamp(entry.Meter?.MasterPeakValue ?? 0f, 0f, 1f);
            }
            catch
            {
                return 0f;
            }
        }
    }

    private static List<(string Id, string Name)> ListEndpoints(MMDeviceEnumerator enumerator)
    {
        var endpoints = new List<(string, string)>();

        try
        {
            using var collection = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var device in collection)
            {
                try
                {
                    endpoints.Add((device.ID.Trim(), device.FriendlyName));
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Mixer: unreadable endpoint skipped", ex);
                }
                finally
                {
                    SafeDispose(device);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Mixer: render endpoint enumeration failed", ex);
        }

        return endpoints;
    }

    private static void CaptureDevice(
        DeviceEntry entry,
        string? currentOutputId,
        List<MixerApp> apps,
        List<MixerDevice> devices)
    {
        float masterVolume = 0f;
        bool masterMuted = false;

        try
        {
            var endpoint = entry.Device.AudioEndpointVolume;
            masterVolume = endpoint.MasterVolumeLevelScalar;
            masterMuted = endpoint.Mute;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Mixer: endpoint volume unavailable for \"{entry.Name}\"", ex);
        }

        bool isDefault = string.Equals(entry.Id, currentOutputId, StringComparison.OrdinalIgnoreCase);
        devices.Add(new MixerDevice(entry.Id, entry.Name, isDefault, masterVolume, masterMuted));

        try
        {
            entry.Meter = entry.Device.AudioMeterInformation;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Mixer: endpoint meter unavailable for \"{entry.Name}\"", ex);
        }

        SessionCollection? sessions = null;
        try
        {
            sessions = entry.Device.AudioSessionManager.Sessions;
            entry.Sessions = sessions;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Mixer: session enumeration failed for \"{entry.Name}\"", ex);
            return;
        }

        int count;
        try
        {
            count = sessions.Count;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Mixer: session count failed for \"{entry.Name}\"", ex);
            return;
        }

        var builders = new Dictionary<string, AppBuilder>(StringComparer.Ordinal);
        var processNames = new Dictionary<int, string?>();

        for (int i = 0; i < count; i++)
        {
            AudioSessionControl? session = null;
            try
            {
                session = sessions[i];
            }
            catch
            {
                continue; // stale session whose owner just exited
            }

            try
            {
                if (session.State == AudioSessionState.AudioSessionStateExpired)
                {
                    SafeDispose(session);
                    continue;
                }

                int pid = unchecked((int)session.GetProcessID);
                bool systemSounds;
                try
                {
                    systemSounds = session.IsSystemSoundsSession;
                }
                catch
                {
                    systemSounds = pid == 0;
                }

                string identity = IdentityOf(session, pid, systemSounds, ResolveProcessName(pid, processNames));

                if (!builders.TryGetValue(identity, out var builder))
                {
                    builder = new AppBuilder(identity, pid, systemSounds);
                    builders[identity] = builder;
                    ResolveProcessInfo(pid, builder);
                }

                builder.Add(session);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Mixer: unreadable session on \"{entry.Name}\"", ex);
                SafeDispose(session);
            }
        }

        foreach (var builder in builders.Values)
        {
            if (builder.SessionCount == 0)
                continue;

            // The system-sounds pseudo session exists on every endpoint even when
            // silent; only show it while it is actually playing something.
            if (builder.IsSystemSounds && !builder.IsActive)
                continue;

            // Windows keeps an app's old session alive on the previous endpoint
            // after the default output changes. That stale copy is not "this app
            // is playing somewhere else" – only keep rows on other endpoints while
            // they are actually rendering audio.
            if (!isDefault && !builder.IsActive)
                continue;

            string key = entry.Id + "|" + builder.Identity;

            entry.ByKey[key] = new RowSessions(builder.Sessions, builder.Meters);

            apps.Add(new MixerApp(
                Key: key,
                DeviceId: entry.Id,
                DeviceName: entry.Name,
                IsCurrentOutput: isDefault,
                ProcessId: builder.ProcessId,
                DisplayName: builder.DisplayName(),
                ProcessName: builder.ProcessName,
                ProcessStartTicks: builder.StartTicks,
                IsSystemSounds: builder.IsSystemSounds,
                Volume: builder.Volume,
                Muted: builder.Muted,
                IsActive: builder.IsActive,
                SessionCount: builder.SessionCount));
        }
    }

    /// <summary>
    /// Identity used to merge sessions into one mixer row. The executable name
    /// wins because an app routinely spreads its audio over several processes
    /// (Discord, Chrome, Electron helpers) and those sessions often report no
    /// display name at all; the display name is the fallback for hosted apps
    /// whose process is a shared host.
    /// </summary>
    private static string IdentityOf(
        AudioSessionControl session,
        int pid,
        bool systemSounds,
        string? processName)
    {
        if (systemSounds)
            return "$system";

        if (!string.IsNullOrWhiteSpace(processName))
            return "proc:" + processName.Trim().ToLowerInvariant();

        try
        {
            string? displayName = session.DisplayName;
            if (!string.IsNullOrWhiteSpace(displayName))
                return "app:" + displayName.Trim().ToLowerInvariant();
        }
        catch
        {
            // Ignore.
        }

        return "pid:" + pid;
    }

    private static string? ResolveProcessName(int pid, Dictionary<int, string?> cache)
    {
        if (pid <= 0)
            return null;

        if (cache.TryGetValue(pid, out string? cached))
            return cached;

        string? name = null;
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
        }
        catch
        {
            // The process exited between enumeration and lookup.
        }

        cache[pid] = name;
        return name;
    }

    private static void ResolveProcessInfo(int pid, AppBuilder builder)
    {
        if (pid <= 0)
            return;

        try
        {
            using var process = Process.GetProcessById(pid);
            builder.ProcessName = process.ProcessName;

            try
            {
                builder.StartTicks = process.StartTime.ToUniversalTime().Ticks;
            }
            catch
            {
                // Protected processes can hide their start time; icons still work
                // through the executable-path fallback.
            }
        }
        catch
        {
            // The process exited between enumeration and lookup.
        }
    }

    private static int CompareApps(MixerApp a, MixerApp b)
    {
        int byOutput = b.IsCurrentOutput.CompareTo(a.IsCurrentOutput);
        if (byOutput != 0)
            return byOutput;

        int byDevice = string.Compare(a.DeviceName, b.DeviceName, StringComparison.CurrentCultureIgnoreCase);
        if (byDevice != 0)
            return byDevice;

        int byActive = b.IsActive.CompareTo(a.IsActive);
        if (byActive != 0)
            return byActive;

        return string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
    }

    private static void SafeDispose(IDisposable disposable)
    {
        try
        {
            disposable.Dispose();
        }
        catch
        {
            // Already released by a collection dispose – ignore.
        }
    }

    /// <summary>Aggregates the sessions of one app on one device.</summary>
    private sealed class AppBuilder(string identity, int processId, bool isSystemSounds)
    {
        private string? _sessionDisplayName;

        public string Identity { get; } = identity;

        public int ProcessId { get; } = processId;

        public bool IsSystemSounds { get; } = isSystemSounds;

        public string ProcessName { get; set; } = string.Empty;

        public long StartTicks { get; set; }

        public float Volume { get; private set; }

        public bool Muted { get; private set; }

        public bool IsActive { get; private set; }

        public int SessionCount { get; private set; }

        public List<AudioSessionControl> Sessions { get; } = [];

        public List<AudioMeterInformation> Meters { get; } = [];

        public void Add(AudioSessionControl session)
        {
            Sessions.Add(session);

            try
            {
                Meters.Add(session.AudioMeterInformation);
            }
            catch
            {
                // Some (protected) sessions expose no meter.
            }

            if (SessionCount == 0)
            {
                try
                {
                    var simple = session.SimpleAudioVolume;
                    Volume = simple.Volume;
                    Muted = simple.Mute;
                }
                catch
                {
                    // A session without volume control (some protected apps) still
                    // shows up, it just cannot be adjusted.
                }

                try
                {
                    _sessionDisplayName = session.DisplayName;
                }
                catch
                {
                    // Ignore.
                }
            }

            SessionCount++;

            if (!IsActive)
            {
                try
                {
                    IsActive = session.State == AudioSessionState.AudioSessionStateActive;
                }
                catch
                {
                    // Ignore.
                }
            }
        }

        public string DisplayName()
        {
            if (IsSystemSounds)
                return "System sounds";

            if (!string.IsNullOrWhiteSpace(_sessionDisplayName))
                return _sessionDisplayName!.Trim();

            if (!string.IsNullOrWhiteSpace(ProcessName))
                return ProcessName;

            return ProcessId > 0 ? $"Process {ProcessId}" : "Unknown app";
        }
    }
}
