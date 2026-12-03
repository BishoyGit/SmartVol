using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SmartVol.Services;

/// <summary>Result of an icon lookup, including where it came from (diagnostics).</summary>
public sealed record AppIconResult(ImageSource? Icon, string Source);

/// <summary>
/// Resolves the icon shown for the focused window.
///
/// Order of preference:
///  1. The icon the window itself displays (WM_GETICON / class icon). This is
///     the most accurate source — launchers, Java games, UWP apps and games
///     that ship their icon as a window resource all resolve correctly, and it
///     needs no process access at all.
///  2. The executable's icon, extracted at 256 px (falling back to the shell's
///     large icon, then <see cref="System.Drawing.Icon.ExtractAssociatedIcon"/>),
///     cached in memory and as PNG under %LOCALAPPDATA%\SmartVol\IconCache.
///
/// Failures are cached briefly so a protected/elevated game does not get hammered
/// with access-denied iterations on every hotkey press.
/// </summary>
public sealed class AppIconService
{
    private const int CacheVersion = 2;
    private const int MaxWindowEntries = 128;

    private static readonly double WindowTtlMs = TimeSpan.FromMinutes(10).TotalMilliseconds;
    private static readonly double WindowFailureTtlMs = TimeSpan.FromSeconds(30).TotalMilliseconds;

    private readonly object _lock = new();
    private readonly Dictionary<string, ImageSource?> _exeIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<WindowKey, WindowEntry> _windowIcons = new();
    private readonly Dictionary<LoadKey, Task<AppIconResult>> _loads = new();
    private readonly string _cacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SmartVol", "IconCache");

    private readonly record struct WindowKey(int Pid, long StartTicks, IntPtr Hwnd);

    private readonly record struct LoadKey(int Pid, long StartTicks, IntPtr Hwnd, string? ProcessName);

    private readonly record struct WindowEntry(ImageSource? Icon, double Expires);

    /// <summary>Returns an already resolved icon, or null when nothing is known yet.</summary>
    public ImageSource? GetCached(int pid, long startTicks, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return null;

        var now = NowMs();
        lock (_lock)
        {
            return _windowIcons.TryGetValue(new WindowKey(pid, startTicks, hwnd), out var entry) &&
                   now < entry.Expires
                ? entry.Icon
                : null;
        }
    }

    /// <summary>
    /// Loads (or joins an in-flight load of) the icon for the given window.
    /// Never throws; a failure is reported as an <see cref="AppIconResult"/>
    /// with a null icon and a descriptive source.
    /// </summary>
    public Task<AppIconResult> GetOrLoadAsync(int pid, long startTicks, IntPtr hwnd, string? processName)
    {
        var key = new LoadKey(pid, startTicks, hwnd, processName);
        lock (_lock)
        {
            if (_loads.TryGetValue(key, out var running))
                return running;

            var load = Task.Run(() => Load(pid, startTicks, hwnd, processName));
            _loads[key] = load;
            _ = load.ContinueWith(
                completed =>
                {
                    lock (_lock)
                    {
                        if (_loads.TryGetValue(key, out var current) && ReferenceEquals(current, completed))
                            _loads.Remove(key);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return load;
        }
    }

    private AppIconResult Load(int pid, long startTicks, IntPtr hwnd, string? processName)
    {
        try
        {
            var key = new WindowKey(pid, startTicks, hwnd);
            var now = NowMs();

            if (hwnd != IntPtr.Zero)
            {
                lock (_lock)
                {
                    if (_windowIcons.TryGetValue(key, out var entry) && now < entry.Expires)
                        return new AppIconResult(entry.Icon, entry.Icon != null ? "window-cache" : "none");
                }

                IntPtr handle = GetWindowIconHandle(hwnd);
                if (handle != IntPtr.Zero)
                {
                    var windowIcon = FromHIcon(handle, 0);
                    if (windowIcon != null)
                    {
                        StoreWindowIcon(key, windowIcon, now, WindowTtlMs);
                        return new AppIconResult(windowIcon, "window");
                    }
                }
            }

            bool accessDenied;
            string? exePath = ResolveExecutablePath(pid, startTicks, out accessDenied);
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var exeIcon = GetExeIcon(exePath);
                if (exeIcon != null)
                {
                    StoreWindowIcon(key, exeIcon, now, WindowTtlMs);
                    return new AppIconResult(exeIcon, "exe");
                }
            }

            StoreWindowIcon(key, null, now, WindowFailureTtlMs);
            string source = accessDenied ? "exe-access-denied" : "none";
            if (accessDenied)
            {
                AppLogger.Info(
                    $"Icon unavailable for pid={pid} ({processName}): the process is elevated or " +
                    "protected. Run SmartVol as administrator to read its icon.");
            }

            return new AppIconResult(null, source);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Failed to load app icon for pid={pid}", ex);
            return new AppIconResult(null, "error");
        }
    }

    private void StoreWindowIcon(WindowKey key, ImageSource? icon, double now, double ttlMs)
    {
        lock (_lock)
        {
            if (_windowIcons.Count >= MaxWindowEntries)
            {
                foreach (var stale in _windowIcons.Where(pair => pair.Value.Expires <= now).ToList())
                    _windowIcons.Remove(stale.Key);

                if (_windowIcons.Count >= MaxWindowEntries)
                    _windowIcons.Clear();
            }

            _windowIcons[key] = new WindowEntry(icon, now + ttlMs);
        }
    }

    /// <summary>The icon the window displays, including child windows (UWP/launchers).</summary>
    private static IntPtr GetWindowIconHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr icon = QueryWindowIcon(hwnd);
        if (icon != IntPtr.Zero)
            return icon;

        var children = new List<IntPtr>(4);
        try
        {
            NativeMethods.EnumChildWindows(hwnd, (child, _) =>
            {
                children.Add(child);
                return children.Count < 4;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            AppLogger.Error("EnumChildWindows failed while resolving an icon", ex);
        }

        foreach (IntPtr child in children)
        {
            icon = QueryWindowIcon(child);
            if (icon != IntPtr.Zero)
                return icon;
        }

        return IntPtr.Zero;
    }

    private static IntPtr QueryWindowIcon(IntPtr hwnd)
    {
        foreach (int which in new[] { NativeMethods.IconBig, NativeMethods.IconSmall2, NativeMethods.IconSmall })
        {
            try
            {
                if (NativeMethods.SendMessageTimeout(
                        hwnd, NativeMethods.WmGetIcon, new IntPtr(which), IntPtr.Zero,
                        NativeMethods.SmtoAbortIfHung, 120, out IntPtr result) != IntPtr.Zero &&
                    result != IntPtr.Zero)
                    return result;
            }
            catch (Exception ex)
            {
                AppLogger.Error("WM_GETICON query failed", ex);
            }
        }

        try
        {
            IntPtr classIcon = NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GclpHicon);
            if (classIcon != IntPtr.Zero)
                return classIcon;

            return NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GclpHiconSm);
        }
        catch (EntryPointNotFoundException)
        {
            // 32-bit process: the Ptr entry points do not exist. Fall through.
            return IntPtr.Zero;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Class icon query failed", ex);
            return IntPtr.Zero;
        }
    }

    private static string? ResolveExecutablePath(int pid, long expectedStartTicks, out bool accessDenied)
    {
        accessDenied = false;
        if (pid <= 0)
            return null;

        try
        {
            using var process = Process.GetProcessById(pid);
            if (expectedStartTicks != 0)
            {
                try
                {
                    if (process.StartTime.ToUniversalTime().Ticks != expectedStartTicks)
                        return null;
                }
                catch
                {
                    // Protected processes can hide their start time.
                }
            }

            try
            {
                string? path = process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // Only a limited path query may be allowed — try that next.
            }
        }
        catch (ArgumentException)
        {
            return null; // process exited
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Could not open process pid={pid} for its icon", ex);
        }

        return QueryImagePath(pid, out accessDenied);
    }

    private static string? QueryImagePath(int pid, out bool accessDenied)
    {
        accessDenied = false;
        try
        {
            using var handle = NativeMethods.OpenProcess(
                NativeMethods.ProcessQueryLimitedInformation, false, pid);
            if (handle.IsInvalid)
            {
                accessDenied = Marshal.GetLastWin32Error() == NativeMethods.ErrorAccessDenied;
                return null;
            }

            var buffer = new StringBuilder(1024);
            uint size = (uint)buffer.Capacity;
            if (!NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size))
            {
                accessDenied = Marshal.GetLastWin32Error() == NativeMethods.ErrorAccessDenied;
                return null;
            }

            return buffer.ToString();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Image path query failed for pid={pid}", ex);
            return null;
        }
    }

    private ImageSource? GetExeIcon(string exePath)
    {
        FileInfo file;
        try
        {
            file = new FileInfo(exePath);
        }
        catch
        {
            return null;
        }

        if (!file.Exists)
            return null;

        string cacheKey = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        lock (_lock)
        {
            if (_exeIcons.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        string cacheFile = CacheFileFor(cacheKey);
        ImageSource? icon = File.Exists(cacheFile) ? LoadCachedIcon(cacheFile) : null;
        if (icon == null)
        {
            icon = ExtractExeIcon(file.FullName);
            if (icon != null)
                SaveCachedIcon(icon, cacheFile);
        }

        lock (_lock)
        {
            if (_exeIcons.Count >= 256)
                _exeIcons.Clear();
            _exeIcons[cacheKey] = icon;
        }

        return icon;
    }

    /// <summary>
    /// Extracts the best available icon: jumbo 256 px frame, then the shell's
    /// large icon, then the classic associated-icon API.
    /// </summary>
    private static ImageSource? ExtractExeIcon(string path)
    {
        try
        {
            var handles = new IntPtr[1];
            uint extracted = NativeMethods.PrivateExtractIcons(path, 0, 256, 256, handles, null, 1, 0);
            if (extracted > 0 && handles[0] != IntPtr.Zero)
            {
                try
                {
                    var image = FromHIcon(handles[0], 256);
                    if (image != null)
                        return image;
                }
                finally
                {
                    NativeMethods.DestroyIcon(handles[0]);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"PrivateExtractIcons failed for {path}", ex);
        }

        try
        {
            var info = new NativeMethods.SHFILEINFO();
            IntPtr result = NativeMethods.SHGetFileInfo(
                path, 0, ref info, (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>(),
                NativeMethods.ShgfiIcon | NativeMethods.ShgfiLargeIcon);
            if (result != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                try
                {
                    var image = FromHIcon(info.hIcon, 0);
                    if (image != null)
                        return image;
                }
                finally
                {
                    NativeMethods.DestroyIcon(info.hIcon);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"SHGetFileInfo failed for {path}", ex);
        }

        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon != null)
                return FromHIcon(icon.Handle, 0);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"ExtractAssociatedIcon failed for {path}", ex);
        }

        return null;
    }

    private static ImageSource? FromHIcon(IntPtr hIcon, int size)
    {
        if (hIcon == IntPtr.Zero)
            return null;

        try
        {
            var options = size > 0
                ? BitmapSizeOptions.FromWidthAndHeight(size, size)
                : BitmapSizeOptions.FromEmptyOptions();
            var source = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, options);
            source.Freeze();
            return source;
        }
        catch (Exception ex)
        {
            AppLogger.Error("HICON conversion failed", ex);
            return null;
        }
    }

    private string CacheFileFor(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(_cacheDirectory, $"v{CacheVersion}-{Convert.ToHexString(hash)}.png");
    }

    private static ImageSource? LoadCachedIcon(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Failed to read cached app icon {path}", ex);
            return null;
        }
    }

    private void SaveCachedIcon(ImageSource image, string path)
    {
        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create((BitmapSource)image));
                encoder.Save(stream);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Failed to cache app icon {path}", ex);
        }
        finally
        {
            if (tempPath != null && File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    AppLogger.Error($"Failed to remove temporary icon cache file {tempPath}", ex);
                }
            }
        }
    }

    private static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
}
