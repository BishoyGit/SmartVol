using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SmartVol.Services;

namespace SmartVol.UI;

/// <summary>
/// Small always-on-top volume HUD.
///
/// Games are the difficult case: they are frequently topmost themselves, are
/// running full screen and must not lose focus. Therefore the overlay
///  * is a no-activate, click-through tool window (the game keeps input),
///  * re-asserts HWND_TOPMOST on every show and every 400 ms while visible, so
///    a game that raises itself above the HUD cannot hide it, and
///  * is positioned in physical pixels with SetWindowPos, which stays correct
///    on mixed-DPI multi-monitor setups (unlike WPF DIP math).
/// </summary>
public partial class OverlayWindow : Window
{
    private static readonly SolidColorBrush SubtitleBrush =
        new(System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA));
    private static readonly SolidColorBrush WarningBrush =
        new(System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24));

    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _topmostTimer;
    private bool _fading;
    private int? _currentAppPid;
    private IntPtr _handle;
    private string _placementSignature = string.Empty;
    private long _lastPlacementLogTicks;

    static OverlayWindow()
    {
        SubtitleBrush.Freeze();
        WarningBrush.Freeze();
    }

    public OverlayWindow()
    {
        InitializeComponent();

        _hideTimer = new DispatcherTimer();
        _hideTimer.Tick += (_, _) => BeginHide();

        _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _topmostTimer.Tick += (_, _) => KeepOnTop();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _handle = new WindowInteropHelper(this).Handle;

        // No Alt+Tab entry, never activates, and mouse clicks pass straight to
        // the game underneath (an OSD must not swallow a click).
        int style = NativeMethods.GetWindowLong(_handle, NativeMethods.GwlExStyle);
        NativeMethods.SetWindowLong(
            _handle,
            NativeMethods.GwlExStyle,
            style | NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate | NativeMethods.WsExTransparent);

        AppLogger.Info(
            $"Overlay window ready (hwnd=0x{_handle:X}, layered={((style & NativeMethods.WsExLayered) != 0)})");
    }

    public void ShowAppVolume(
        int processId, string appName, string windowTitle, ImageSource? icon,
        double fraction, bool muted, AppConfig config) =>
        Show(
            appName,
            string.IsNullOrWhiteSpace(windowTitle) ? "Per-app volume" : windowTitle,
            muted ? "Muted in the volume mixer" : null,
            icon, fraction, config, processId);

    public void ShowNoSession(
        int processId, string appName, string windowTitle, ImageSource? icon, AppConfig config) =>
        Show(
            appName,
            string.IsNullOrWhiteSpace(windowTitle) ? string.Empty : windowTitle,
            "No audio session for this window",
            icon, 0, config, processId);

    public void ShowSystemVolume(double fraction, ImageSource? icon, AppConfig config) =>
        Show("System Volume", "Global output", null, icon, fraction, config);

    public void SetAppIcon(int processId, ImageSource icon)
    {
        if (IsVisible && _currentAppPid == processId)
            SetIcon(icon, AppNameText.Text);
    }

    private void Show(
        string title,
        string subtitle,
        string? status,
        ImageSource? icon,
        double fraction,
        AppConfig config,
        int? processId = null)
    {
        try
        {
            bool appChanged = _currentAppPid != processId;
            _currentAppPid = processId;

            if (_fading)
            {
                BeginAnimation(OpacityProperty, null);
                _fading = false;
            }

            _hideTimer.Stop();
            _hideTimer.Interval = TimeSpan.FromMilliseconds(config.OverlayDurationMs);

            bool wasVisible = IsVisible;
            if (!wasVisible)
            {
                Opacity = 0;
                Show(); // ShowActivated=false: never steals focus (e.g. from games)
            }

            PositionOnActiveMonitor();
            KeepOnTop();
            _topmostTimer.Start();

            AppNameText.Text = string.IsNullOrWhiteSpace(title) ? "Unknown app" : title;
            SubtitleText.Text = string.IsNullOrWhiteSpace(status)
                ? subtitle
                : string.IsNullOrWhiteSpace(subtitle) ? status : status + " · " + subtitle;
            SubtitleText.Foreground = status != null ? WarningBrush : SubtitleBrush;

            if (icon != null || appChanged || AppIconImg.Source == null)
                SetIcon(icon, AppNameText.Text);

            double clamped = Math.Clamp(fraction, 0, 1);
            PercentText.Text = status != null && status.StartsWith("No audio session", StringComparison.Ordinal)
                ? "—"
                : ((int)Math.Round(clamped * 100)) + "%";

            double trackWidth = ProgressTrack.ActualWidth > 0 ? ProgressTrack.ActualWidth : 360;
            VolumeFill.Width = Math.Max(0, trackWidth * clamped);

            if (wasVisible)
                Opacity = config.OverlayOpacity;
            else
                BeginAnimation(OpacityProperty, new DoubleAnimation(
                    0, config.OverlayOpacity, TimeSpan.FromMilliseconds(120)));

            _hideTimer.Start();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Overlay show failed", ex);
        }
    }

    private void SetIcon(ImageSource? icon, string appName)
    {
        if (icon != null)
        {
            AppIconImg.Source = icon;
            AppIconImg.Visibility = Visibility.Visible;
            AppIconInitials.Visibility = Visibility.Collapsed;
            return;
        }

        AppIconImg.Source = null;
        AppIconImg.Visibility = Visibility.Collapsed;
        AppIconInitials.Text = InitialsOf(appName);
        AppIconInitials.Visibility = Visibility.Visible;
    }

    private static string InitialsOf(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "?";

        var words = name
            .Split(new[] { ' ', '-', '_', ':', '.' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(word => !word.Equals("the", StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();

        if (words.Count == 0)
            return "?";

        return string.Concat(words.Select(word => char.ToUpperInvariant(word[0])));
    }

    private void BeginHide()
    {
        _hideTimer.Stop();
        _topmostTimer.Stop();

        if (!IsVisible || _fading)
            return;

        _fading = true;
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(200));
        fade.Completed += (_, _) =>
        {
            _fading = false;
            try
            {
                Hide();
            }
            catch (Exception ex)
            {
                AppLogger.Error("Overlay hide failed", ex);
            }
        };
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// Moves the window (in physical pixels) to the bottom-center of the
    /// monitor that owns the foreground window, and raises it above any
    /// topmost game window in the same call.
    /// </summary>
    private void PositionOnActiveMonitor()
    {
        try
        {
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            IntPtr monitor = NativeMethods.MonitorFromWindow(
                foreground != IntPtr.Zero ? foreground : _handle,
                NativeMethods.MonitorDefaultToNearest);

            var monitorInfo = new NativeMethods.MONITORINFO
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>(),
            };

            NativeMethods.RECT work;
            if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref monitorInfo))
            {
                work = monitorInfo.rcWork;
            }
            else
            {
                var screen = System.Windows.Forms.Screen.PrimaryScreen;
                var area = screen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
                work = new NativeMethods.RECT
                {
                    Left = area.Left,
                    Top = area.Top,
                    Right = area.Right,
                    Bottom = area.Bottom,
                };
            }

            int width = 400;
            int height = 142;
            if (NativeMethods.GetWindowRect(_handle, out var bounds) &&
                bounds.Width > 0 && bounds.Height > 0)
            {
                width = bounds.Width;
                height = bounds.Height;
            }

            double scale = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
                scale = source.CompositionTarget.TransformToDevice.M11;

            int bottomMargin = (int)Math.Round(110 * scale);
            int x = work.Left + ((work.Width - width) / 2);
            int y = work.Bottom - height - bottomMargin;
            if (y < work.Top)
                y = work.Top + ((work.Height - height) / 2);

            NativeMethods.SetWindowPos(
                _handle, NativeMethods.HwndTopmost, x, y, 0, 0,
                NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder);

            string signature = $"{_currentAppPid}|{monitor}|{x},{y}";
            long now = Stopwatch.GetTimestamp();
            if (signature != _placementSignature ||
                (now - _lastPlacementLogTicks) * 1000.0 / Stopwatch.Frequency > 10_000)
            {
                _placementSignature = signature;
                _lastPlacementLogTicks = now;
                string target = _currentAppPid is int pid ? $"pid={pid}" : "system volume";
                AppLogger.Info(
                    $"Overlay placed at {x},{y} ({width}x{height} px) on monitor work area " +
                    $"[{work.Left},{work.Top}..{work.Right},{work.Bottom}] for {target}");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Overlay positioning failed", ex);
        }
    }

    /// <summary>Keeps the HUD above a game that raises itself to topmost.</summary>
    private void KeepOnTop()
    {
        if (!IsVisible || _handle == IntPtr.Zero)
        {
            _topmostTimer.Stop();
            return;
        }

        try
        {
            NativeMethods.SetWindowPos(
                _handle, NativeMethods.HwndTopmost, 0, 0, 0, 0,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoSize |
                NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Overlay topmost re-assert failed", ex);
            _topmostTimer.Stop();
        }
    }
}
