using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SmartVol.Services;

/// <summary>
/// Global hotkey detection. Runs on a dedicated, above-normal-priority thread
/// that owns its own message pump, a hidden raw-input window and the
/// WH_KEYBOARD_LL hook.
///
/// Two independent detectors are used on purpose:
///
///  * WH_KEYBOARD_LL is the primary source. It also lets SmartVol swallow the
///    combination so the game never sees it.
///  * Raw input (RIDEV_INPUTSINK) is a fallback. Games that run elevated or
///    under an anti-cheat can stop low-level hooks from being called at all;
///    raw input is delivered to us regardless of which window has focus, so
///    the hotkey still fires there (it cannot be swallowed in that case).
///
/// Keeping the hook off the WPF UI thread also stops a busy UI (settings,
/// audio COM calls, GC pauses) from making Windows drop the hook for
/// exceeding LowLevelHooksTimeout.
/// </summary>
public sealed class InputService : IDisposable
{
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmSysKeyDown = 0x0104;
    private const uint WmSysKeyUp = 0x0105;

    private const int LlkhfExtended = 0x01;

    private const string WindowClassName = "SmartVolRawInputSink";

    /// <summary>
    /// Set SMARTVOL_TRACE_INPUT=1 to log every key event seen by both
    /// detectors. Useful when a specific game's input needs to be diagnosed.
    /// </summary>
    private static readonly bool TraceInput =
        Environment.GetEnvironmentVariable("SMARTVOL_TRACE_INPUT") == "1";

    /// <summary>A hook edge this recent wins over the raw-input duplicate.</summary>
    private const double HookDedupeMs = 150;

    /// <summary>Identical raw key-downs closer than this are one press.</summary>
    private const double RawRepeatDedupeMs = 60;

    /// <summary>The hook is considered dead after this long without any event.</summary>
    private const double HookSilentMs = 1500;

    /// <summary>Stuck-modifier cleanup interval.</summary>
    private const uint HealthTimerMs = 1000;

    /// <summary>Reinstall the hook every N health ticks (~10 s).</summary>
    private const int HookRefreshEveryTicks = 10;

    private readonly Action<VolumeAction> _onAction;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _keyLock = new();

    /// <summary>Modifier VKs currently held, from hook + raw input + polling.</summary>
    private readonly HashSet<int> _downModifiers = new();

    /// <summary>Last hook key-down per non-modifier VK, for de-duplication.</summary>
    private readonly Dictionary<int, long> _lastHookKeyDown = new();

    // Rule state: replaced atomically on the UI thread, never mutated afterwards.
    private volatile Dictionary<int, List<HotkeyRule>> _rulesByKey = new();
    private volatile bool _eitherSide;
    private volatile bool _suspended;
    private volatile bool _disposed;

    private long _lastHookEventTicks;
    private long _lastRawFallbackLogTicks;
    private int _lastRawVk;
    private long _lastRawTicks;

    // Input-thread affine state.
    private int _threadId;
    private int _hookInstalled;
    private IntPtr _hookId;
    private IntPtr _window;
    private IntPtr _timerId;
    private NativeMethods.LowLevelKeyboardProc? _hookProc;
    private NativeMethods.WndProcDelegate? _wndProc;
    private bool _rawInputRegistered;
    private bool _hookFailureLogged;
    private bool _hookInstalledLogged;
    private bool _hookDisabledLogged;
    private int _healthTicks;

    public InputService(Action<VolumeAction> onAction)
    {
        _onAction = onAction;
        _lastHookEventTicks = Stopwatch.GetTimestamp();
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "SmartVol.Input",
            Priority = ThreadPriority.AboveNormal,
        };
    }

    /// <summary>True once the low-level hook has been installed successfully.</summary>
    public bool HookInstalled => Volatile.Read(ref _hookInstalled) != 0;

    /// <summary>True while raw input is registered as a fallback source.</summary>
    public bool RawInputRegistered { get; private set; }

    /// <summary>
    /// Replaces the active hotkey rules (e.g. after the user saves settings).
    /// When <paramref name="eitherSideModifiers"/> is on, left/right variants
    /// of a modifier count as the same key. Safe to call at any time.
    /// </summary>
    public void SetBindings(IEnumerable<HotkeyRule> rules, bool eitherSideModifiers)
    {
        var map = new Dictionary<int, List<HotkeyRule>>();
        int count = 0;
        foreach (var rule in rules)
        {
            if (rule.Key == 0 || HotkeyBindings.IsModifierVk(rule.Key))
                continue;

            var modifiers = rule.Modifiers
                .Where(HotkeyBindings.IsModifierVk)
                .Distinct()
                .ToArray();

            if (!map.TryGetValue(rule.Key, out var list))
            {
                list = new List<HotkeyRule>();
                map[rule.Key] = list;
            }

            list.Add(rule with { Modifiers = modifiers });
            count++;
        }

        _rulesByKey = map;
        _eitherSide = eitherSideModifiers;

        lock (_keyLock)
        {
            _downModifiers.Clear();
        }

        AppLogger.Info($"Hotkey bindings updated ({count} rules, either-side={(eitherSideModifiers ? "on" : "off")})");
        foreach (var entry in map)
        {
            foreach (var rule in entry.Value)
            {
                AppLogger.Info(
                    $"  rule: {rule.Action} key=0x{rule.Key:X2} " +
                    $"mods=[{string.Join(",", rule.Modifiers.Select(m => $"0x{m:X2}"))}]");
            }
        }
    }

    /// <summary>
    /// Temporarily stops hotkeys from firing (used while the user is
    /// capturing a new combination in Settings, so half-pressed combos cannot
    /// trigger volume changes mid-capture). Modifier tracking continues so
    /// resume is seamless.
    /// </summary>
    public void SetSuspended(bool suspended)
    {
        _suspended = suspended;
        AppLogger.Info(suspended ? "Hotkeys suspended (capturing)" : "Hotkeys resumed");
    }

    public void Start()
    {
        if (_thread.IsAlive)
            return;

        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(3)))
            AppLogger.Error("Input thread did not become ready within 3 seconds");
    }

    /// <summary>Forces a hook reinstall on the input thread (tray → Fix Hotkeys).</summary>
    public void Restart()
    {
        int threadId = Volatile.Read(ref _threadId);
        if (threadId == 0)
        {
            AppLogger.Error("Cannot restart the keyboard hook: input thread is not running");
            return;
        }

        if (!NativeMethods.PostThreadMessage(
                (uint)threadId, NativeMethods.WmSmartVolReinstallHook, IntPtr.Zero, IntPtr.Zero))
            AppLogger.Error($"Could not post hook reinstall (win32={Marshal.GetLastWin32Error()})");
        else
            AppLogger.Info("Keyboard hook reinstall requested");
    }

    // ------------------------------------------------------------ input thread

    private void ThreadMain()
    {
        Volatile.Write(ref _threadId, (int)NativeMethods.GetCurrentThreadId());
        try
        {
            CreateHiddenWindow();
            InstallHook();
            RegisterRawInput();
            SeedModifierState();
            _timerId = NativeMethods.SetTimer(_window, new IntPtr(1), HealthTimerMs, IntPtr.Zero);
            _ready.Set();
            RunMessageLoop();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Input thread failed", ex);
            _ready.Set();
        }
        finally
        {
            CleanupInputThread();
        }
    }

    private void CreateHiddenWindow()
    {
        _wndProc = WindowProc;
        IntPtr instance = NativeMethods.GetModuleHandle(null);

        var windowClass = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = instance,
            lpszClassName = WindowClassName,
        };

        ushort atom = NativeMethods.RegisterClassEx(ref windowClass);
        if (atom == 0)
        {
            int error = Marshal.GetLastWin32Error();
            const int errorClassAlreadyExists = 1410;
            if (error != errorClassAlreadyExists)
                throw new InvalidOperationException($"RegisterClassEx failed (win32={error})");
        }

        // Never shown: only used as the raw-input target and timer owner.
        _window = NativeMethods.CreateWindowEx(
            0, WindowClassName, null, unchecked((int)0x80000000),
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

        if (_window == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowEx failed (win32={Marshal.GetLastWin32Error()})");
    }

    private void RunMessageLoop()
    {
        while (!_disposed)
        {
            int result = NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0);
            if (result == 0)
                break; // WM_QUIT — disposed

            if (result == -1)
            {
                AppLogger.Error($"Input message loop failed (win32={Marshal.GetLastWin32Error()})");
                break;
            }

            if (msg.hwnd == IntPtr.Zero)
            {
                // Thread message (no window) — must be handled by hand.
                if (msg.message == NativeMethods.WmQuit)
                    break;

                if (msg.message == NativeMethods.WmSmartVolReinstallHook)
                    RefreshHook();

                continue;
            }

            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case NativeMethods.WmInput:
                    HandleRawInput(lParam);
                    return IntPtr.Zero;

                case NativeMethods.WmTimer:
                    OnHealthTick();
                    return IntPtr.Zero;

                case NativeMethods.WmClose:
                    NativeMethods.DestroyWindow(hWnd);
                    return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Input window message failed", ex);
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void OnHealthTick()
    {
        // A key-up delivered while another window had focus leaves a stuck
        // modifier; drop anything that is not physically down any more.
        lock (_keyLock)
        {
            _downModifiers.RemoveWhere(vk => (NativeMethods.GetAsyncKeyState(vk) & 0x8000) == 0);
        }

        // Probe + reinstall. UnhookWindowsHookEx fails with
        // ERROR_INVALID_HOOK_HANDLE when Windows already dropped the hook
        // (for example after the callback exceeded LowLevelHooksTimeout).
        if (++_healthTicks % HookRefreshEveryTicks == 0)
            RefreshHook();
    }

    /// <summary>
    /// Seeds the modifier state once at startup, so a modifier that was
    /// already held when SmartVol launched is still recognised. After that the
    /// tracked state (hook + raw input) is authoritative — GetAsyncKeyState is
    /// only used to *remove* keys that are physically up again, because it can
    /// report the wrong side for some synthetic/elevated input paths.
    /// </summary>
    private void SeedModifierState()
    {
        int held = 0;
        lock (_keyLock)
        {
            _downModifiers.Clear();
            foreach (int vk in HotkeyBindings.AllModifierVks)
            {
                if ((NativeMethods.GetAsyncKeyState(vk) & 0x8000) == 0)
                    continue;

                _downModifiers.Add(vk);
                held++;
            }
        }

        AppLogger.Info($"Modifier state seeded ({held} held at startup)");
    }

    private void InstallHook()
    {
        // Test/diagnostic switch: exercise the raw-input fallback on a machine
        // where the low-level hook cannot be blocked by a game.
        if (Environment.GetEnvironmentVariable("SMARTVOL_DISABLE_HOOK") == "1")
        {
            if (!_hookDisabledLogged)
            {
                AppLogger.Info("Keyboard hook disabled by SMARTVOL_DISABLE_HOOK — raw input only");
                _hookDisabledLogged = true;
            }

            return;
        }

        _hookProc ??= HookCallback;
        IntPtr hook = NativeMethods.SetWindowsHookEx(
            NativeMethods.WhKeyboardLl, _hookProc, NativeMethods.GetModuleHandle(null), 0);

        _hookId = hook;
        Volatile.Write(ref _hookInstalled, hook != IntPtr.Zero ? 1 : 0);

        if (hook == IntPtr.Zero)
        {
            if (!_hookFailureLogged)
            {
                AppLogger.Error($"Keyboard hook install failed (win32={Marshal.GetLastWin32Error()})");
                _hookFailureLogged = true;
            }

            return;
        }

        _hookFailureLogged = false;
        if (!_hookInstalledLogged)
        {
            AppLogger.Info("Keyboard hook installed (dedicated input thread)");
            _hookInstalledLogged = true;
        }
    }

    private void RefreshHook()
    {
        if (_disposed)
            return;

        bool dropped = false;
        if (_hookId != IntPtr.Zero)
        {
            if (!NativeMethods.UnhookWindowsHookEx(_hookId))
                dropped = Marshal.GetLastWin32Error() == NativeMethods.ErrorInvalidHookHandle;

            _hookId = IntPtr.Zero;
            Volatile.Write(ref _hookInstalled, 0);
        }

        InstallHook();

        if (dropped && HookInstalled)
            AppLogger.Info("Keyboard hook had been dropped by Windows — reinstalled");
    }

    private void RegisterRawInput()
    {
        var devices = new[]
        {
            new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = NativeMethods.UsagePageGenericDesktop,
                usUsage = NativeMethods.UsageKeyboard,
                dwFlags = NativeMethods.RidevInputSink,
                hwndTarget = _window,
            },
        };

        _rawInputRegistered = NativeMethods.RegisterRawInputDevices(
            devices, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());
        RawInputRegistered = _rawInputRegistered;

        if (!_rawInputRegistered)
            AppLogger.Error($"Raw input registration failed (win32={Marshal.GetLastWin32Error()})");
        else
            AppLogger.Info("Raw input fallback registered");
    }

    private void CleanupInputThread()
    {
        try
        {
            if (_hookId != IntPtr.Zero)
                NativeMethods.UnhookWindowsHookEx(_hookId);
        }
        catch
        {
            // Shutdown path — nothing useful to do.
        }

        _hookId = IntPtr.Zero;
        Volatile.Write(ref _hookInstalled, 0);

        try
        {
            if (_timerId != IntPtr.Zero && _window != IntPtr.Zero)
                NativeMethods.KillTimer(_window, _timerId);
        }
        catch
        {
            // Ignore.
        }

        try
        {
            if (_rawInputRegistered)
            {
                var removal = new[]
                {
                    new NativeMethods.RAWINPUTDEVICE
                    {
                        usUsagePage = NativeMethods.UsagePageGenericDesktop,
                        usUsage = NativeMethods.UsageKeyboard,
                        dwFlags = NativeMethods.RidevRemove,
                        hwndTarget = IntPtr.Zero,
                    },
                };
                NativeMethods.RegisterRawInputDevices(
                    removal, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());
            }
        }
        catch
        {
            // Ignore.
        }

        try
        {
            if (_window != IntPtr.Zero)
                NativeMethods.DestroyWindow(_window);
        }
        catch
        {
            // Ignore.
        }

        _window = IntPtr.Zero;
        Volatile.Write(ref _threadId, 0);
    }

    // ------------------------------------------------------------- detection

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                uint message = (uint)wParam.ToInt32();
                bool down = message is WmKeyDown or WmSysKeyDown;
                bool up = message is WmKeyUp or WmSysKeyUp;

                if (down || up)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    bool extended = (info.flags & LlkhfExtended) != 0;
                    int vk = NormalizeVk((int)info.vkCode, extended, (int)info.scanCode);
                    _lastHookEventTicks = Stopwatch.GetTimestamp();

                    if (TraceInput)
                        AppLogger.Info($"trace hook msg=0x{message:X} vk=0x{vk:X2} ext={extended} flags=0x{info.flags:X}");

                    if (HotkeyBindings.IsModifierVk(vk))
                    {
                        lock (_keyLock)
                        {
                            if (down)
                                _downModifiers.Add(vk);
                            else
                                _downModifiers.Remove(vk);
                        }
                    }
                    else if (down && !_suspended)
                    {
                        long now = _lastHookEventTicks;
                        lock (_keyLock)
                        {
                            _lastHookKeyDown[vk] = now;
                        }

                        var rules = _rulesByKey;
                        if (rules.TryGetValue(vk, out var list))
                        {
                            if (TraceInput)
                            {
                                string mods = string.Join(" ", HotkeyBindings.AllModifierVks.Select(m =>
                                    $"0x{m:X2}={(IsDown(m) ? "DOWN" : "-")}"));
                                AppLogger.Info($"trace mods for vk=0x{vk:X2}: {mods}");
                            }

                            foreach (var rule in list)
                            {
                                if (!ModifiersMatch(rule.Modifiers))
                                    continue;

                                Fire(rule.Action);
                                return (IntPtr)1; // swallow: the game never sees it
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Keyboard hook callback failed", ex);
        }

        return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private void HandleRawInput(IntPtr lParam)
    {
        uint headerSize = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTHEADER>();
        uint size = 0;
        if (NativeMethods.GetRawInputData(lParam, NativeMethods.RidInput, IntPtr.Zero, ref size, headerSize) != 0)
            return;

        if (size == 0 || size > 4096)
            return;

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            uint written = size;
            uint read = NativeMethods.GetRawInputData(lParam, NativeMethods.RidInput, buffer, ref written, headerSize);
            if (read == 0 || read == uint.MaxValue)
                return;

            var raw = Marshal.PtrToStructure<NativeMethods.RAWINPUT>(buffer);
            if (raw.header.dwType != NativeMethods.RimTypeKeyboard)
                return;

            var keyboard = raw.keyboard;
            if (keyboard.VKey == 0 || keyboard.VKey == 0xFF)
                return;

            bool isBreak = (keyboard.Flags & NativeMethods.RawKeyBreak) != 0;
            bool extended = (keyboard.Flags & NativeMethods.RawKeyE0) != 0
                            || (keyboard.Flags & NativeMethods.RawKeyE1) != 0;
            int vk = NormalizeVk(keyboard.VKey, extended, keyboard.MakeCode);

            if (TraceInput)
                AppLogger.Info(
                    $"trace raw vk=0x{vk:X2} (raw 0x{keyboard.VKey:X2}) scan=0x{keyboard.MakeCode:X2} " +
                    $"flags=0x{keyboard.Flags:X} break={isBreak}");

            if (HotkeyBindings.IsModifierVk(vk))
            {
                lock (_keyLock)
                {
                    if (isBreak)
                        _downModifiers.Remove(vk);
                    else
                        _downModifiers.Add(vk);
                }

                return;
            }

            if (isBreak || _suspended)
                return;

            long now = Stopwatch.GetTimestamp();
            lock (_keyLock)
            {
                // The hook already fired for this physical edge.
                if (_lastHookKeyDown.TryGetValue(vk, out long hookTick) &&
                    ElapsedMs(hookTick, now) < HookDedupeMs)
                    return;

                if (_lastRawVk == vk && ElapsedMs(_lastRawTicks, now) < RawRepeatDedupeMs)
                    return;

                _lastRawVk = vk;
                _lastRawTicks = now;
            }

            var rules = _rulesByKey;
            if (!rules.TryGetValue(vk, out var list))
                return;

            foreach (var rule in list)
            {
                if (!ModifiersMatch(rule.Modifiers))
                    continue;

                if (ElapsedMs(_lastHookEventTicks, now) > HookSilentMs)
                    LogRawFallback(rule.Action, now);

                Fire(rule.Action);
                return;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Maps the generic modifier VKs that raw input (and some hook paths)
    /// report onto the left/right VKs the hotkey bindings use.
    /// </summary>
    internal static int NormalizeVk(int vk, bool extended, int scanCode)
    {
        switch (vk)
        {
            case 0x10: // VK_SHIFT
                return scanCode == 0x36 ? HotkeyBindings.VkRshift : HotkeyBindings.VkLshift;
            case 0x11: // VK_CONTROL
                return extended ? HotkeyBindings.VkRcontrol : HotkeyBindings.VkLcontrol;
            case 0x12: // VK_MENU (Alt)
                return extended ? HotkeyBindings.VkRmenu : HotkeyBindings.VkLmenu;
            default:
                return vk;
        }
    }

    private void Fire(VolumeAction action)
    {
        try
        {
            _onAction(action);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Hotkey action failed", ex);
        }
    }

    private void LogRawFallback(VolumeAction action, long now)
    {
        if (ElapsedMs(_lastRawFallbackLogTicks, now) < 60_000)
            return;

        _lastRawFallbackLogTicks = now;
        AppLogger.Info(
            $"Raw input fallback used for {action}: the keyboard hook is silent. " +
            "Run SmartVol as administrator if the game is elevated.");
    }

    private static double ElapsedMs(long sinceTicks, long nowTicks) =>
        (nowTicks - sinceTicks) * 1000.0 / Stopwatch.Frequency;

    private bool ModifiersMatch(int[] required)
    {
        if (_eitherSide)
        {
            var families = new HashSet<int>(required.Select(HotkeyBindings.ModifierFamily));

            // Every required family must have at least one side down, and no
            // other family may be down — side-blind exact match.
            foreach (int family in families)
            {
                if (!IsFamilyDown(family))
                    return false;
            }

            foreach (int mod in HotkeyBindings.AllModifierVks)
            {
                if (IsDown(mod) && !families.Contains(HotkeyBindings.ModifierFamily(mod)))
                    return false;
            }

            return true;
        }

        // Exact match: every required modifier down, no other modifier down.
        // Tracking is fed by the hook and by raw input, and seeded at startup.
        foreach (int mod in required)
        {
            if (!IsDown(mod))
                return false;
        }

        foreach (int mod in HotkeyBindings.AllModifierVks)
        {
            if (!required.Contains(mod) && IsDown(mod))
                return false;
        }

        return true;
    }

    private bool IsFamilyDown(int family)
    {
        foreach (int mod in HotkeyBindings.AllModifierVks)
        {
            if (HotkeyBindings.ModifierFamily(mod) == family && IsDown(mod))
                return true;
        }

        return false;
    }

    private bool IsDown(int vk)
    {
        lock (_keyLock)
        {
            return _downModifiers.Contains(vk);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        int threadId = Volatile.Read(ref _threadId);
        if (threadId != 0)
            NativeMethods.PostThreadMessage((uint)threadId, NativeMethods.WmQuit, IntPtr.Zero, IntPtr.Zero);

        if (_thread.IsAlive && !_thread.Join(1000))
            AppLogger.Error("Input thread did not stop within 1 second");
    }
}
