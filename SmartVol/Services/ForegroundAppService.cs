using System.Diagnostics;
using System.Text;

namespace SmartVol.Services;

public sealed record ForegroundApp(
    int Pid,
    long ProcessStartTimeUtcTicks,
    string ProcessName,
    string WindowTitle,
    IntPtr Hwnd)
{
    /// <summary>"chrome.exe" → "Chrome" (used by the overlay).</summary>
    public string DisplayName
    {
        get
        {
            string name = ProcessName;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];

            return name.Length switch
            {
                0 => "Unknown app",
                1 => name.ToUpperInvariant(),
                _ => char.ToUpperInvariant(name[0]) + name[1..],
            };
        }
    }
}

public sealed record ForegroundWindowSnapshot(IntPtr Handle, int Pid);

internal static class ForegroundAppService
{
    public static ForegroundWindowSnapshot? CaptureForegroundWindow()
    {
        try
        {
            IntPtr hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return null;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0)
                return null;

            return new ForegroundWindowSnapshot(hwnd, (int)pid);
        }
        catch (Exception ex)
        {
            AppLogger.Error("CaptureForegroundWindow failed", ex);
            return null;
        }
    }

    public static ForegroundApp? GetForeground(ForegroundWindowSnapshot snapshot)
    {
        if (snapshot.Pid == 0)
            return null;

        string title = GetWindowTitle(snapshot.Handle);

        try
        {
            using var process = Process.GetProcessById(snapshot.Pid);
            string name = process.ProcessName + ".exe";
            long startTimeTicks = 0;
            try
            {
                startTimeTicks = process.StartTime.ToUniversalTime().Ticks;
            }
            catch
            {
                // Protected processes may hide their start time.
            }

            return new ForegroundApp(snapshot.Pid, startTimeTicks, name, title, snapshot.Handle);
        }
        catch
        {
            // Process exited between the foreground query and the lookup.
            return null;
        }
    }

    /// <summary>True for desktop/shell windows where "per-app volume" is meaningless.</summary>
    public static bool IsDesktopWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return true;

        try
        {
            var className = new StringBuilder(256);
            if (NativeMethods.GetClassName(hwnd, className, className.Capacity) <= 0)
                return false;

            return className.ToString() switch
            {
                "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" => true,
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        try
        {
            var sb = new StringBuilder(512);
            return NativeMethods.GetWindowText(hwnd, sb, sb.Capacity) > 0
                ? sb.ToString()
                : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
