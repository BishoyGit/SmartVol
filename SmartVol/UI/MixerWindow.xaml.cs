using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SmartVol.Services;

// WinForms is enabled project-wide (tray icon), so System.Drawing and
// System.Windows.Forms are in scope too and several names would be ambiguous.
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace SmartVol.UI;

/// <summary>
/// The tray mixer panel: master volume for the current output device plus a
/// live list of every app that is producing sound, each with the device it
/// renders to and its own volume/mute control.
///
/// Design notes:
///  * the panel is created once and only hidden, so reopening is instant;
///  * capture runs on a worker thread and is serialized (one in flight), the
///    UI only applies immutable snapshots;
///  * rows are keyed by device+process and updated in place, so refreshing
///    never resets the scroll position or interrupts a slider drag;
///  * a refresh timer only runs while the panel is visible, and a row that
///    stops playing lingers dimmed for a few seconds to avoid flicker between
///    tracks.
/// </summary>
public partial class MixerWindow : Window
{
    private static readonly double InactiveGraceTicks = 6.0 * Stopwatch.Frequency;

    private readonly MixerService _mixer;
    private readonly AppIconService _icons;
    private readonly AudioService _audio;
    private readonly Action _onSettings;

    private readonly ObservableCollection<MixerRow> _rows = [];
    private readonly HashSet<int> _iconLoading = [];

    /// <summary>Resolved icon per process, so a row recreated for another device gets it immediately.</summary>
    private readonly Dictionary<int, ImageSource?> _resolvedIcons = [];
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _meterTimer;

    private MixerSnapshot? _snapshot;
    private string? _masterDeviceId;
    private bool _refreshing;
    private bool _refreshQueued;
    private bool _applyingMaster;
    private bool _positioning;
    private long _lastMasterSetTicks;
    private long _shownTicks;
    private long _hiddenTicks;
    private double _masterLevel;
    private bool _masterScrubbing;
    private string _speakingSignature = string.Empty;
    private ContextMenu? _deviceMenu;

    public MixerWindow(
        MixerService mixer,
        AppIconService icons,
        AudioService audio,
        Action onSettings)
    {
        InitializeComponent();

        _mixer = mixer;
        _icons = icons;
        _audio = audio;
        _onSettings = onSettings;

        AppList.ItemsSource = _rows;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _refreshTimer.Tick += (_, _) => Refresh();

        // 25 fps is plenty for a volume meter and keeps the UI thread free; the
        // bar has its own attack/decay ballistics so it still reads smoothly.
        _meterTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _meterTimer.Tick += (_, _) => UpdateMeters();

        Deactivated += OnDeactivated;
        SizeChanged += OnSizeChanged;

        // The master slider has no row view-model, so its scrub state is tracked
        // here. handledEventsToo: the scrub behaviour marks the event handled.
        MasterSlider.AddHandler(
            UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnMasterScrubDown), true);
        MasterSlider.AddHandler(
            UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnMasterScrubUp), true);
        MasterSlider.LostMouseCapture += OnMasterLostCapture;
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            _refreshTimer.Stop();
            _meterTimer.Stop();
        }
        catch
        {
            // Ignore.
        }

        base.OnClosed(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // No Alt+Tab entry and no taskbar button: the panel behaves like a tray
        // flyout, not like a normal window.
        IntPtr handle = new WindowInteropHelper(this).Handle;
        int style = NativeMethods.GetWindowLong(handle, NativeMethods.GwlExStyle);
        NativeMethods.SetWindowLong(handle, NativeMethods.GwlExStyle, style | NativeMethods.WsExToolWindow);
    }

    // ------------------------------------------------------------ lifecycle

    /// <summary>Shows the panel below the tray, or hides it when already open.</summary>
    public void ShowPanel()
    {
        long now = Stopwatch.GetTimestamp();

        if (IsVisible)
        {
            HidePanel();
            return;
        }

        // A click on the tray icon first deactivates (and thus hides) the panel
        // and then raises the tray click; treat that pair as a single toggle.
        if (_hiddenTicks != 0 && now - _hiddenTicks < 0.35 * Stopwatch.Frequency)
            return;

        try
        {
            _shownTicks = now;
            Show();
            UpdateLayout();
            PositionAboveTray();
            Activate();
            _refreshTimer.Start();
            _meterTimer.Start();
            Refresh();
            AppLogger.Info("Mixer panel opened");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Mixer panel open failed", ex);
        }
    }

    public void HidePanel()
    {
        try
        {
            _refreshTimer.Stop();
            _meterTimer.Stop();
            _masterLevel = 0;
            _masterScrubbing = false;
            SliderMeter.SetLevel(MasterSlider, 0);
            foreach (MixerRow row in _rows)
                row.ResetLevel();

            _hiddenTicks = Stopwatch.GetTimestamp();
            if (IsVisible)
                Hide();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Mixer panel hide failed", ex);
        }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        // Ignore the transient deactivation that happens while the panel is
        // being shown/activated for the first time.
        if (Stopwatch.GetTimestamp() - _shownTicks < 0.25 * Stopwatch.Frequency)
            return;

        // The device picker is a popup; interacting with it must not dismiss
        // the panel underneath it.
        if (_deviceMenu is { IsOpen: true })
            return;

        if (IsVisible)
            HidePanel();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // SizeToContent changes the height as apps appear; keep the panel
        // anchored to the bottom-right corner instead of growing off-screen.
        if (IsVisible && !_positioning)
            PositionAboveTray();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HidePanel();
            e.Handled = true;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => HidePanel();

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        HidePanel();
        try
        {
            _onSettings();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Mixer: opening settings failed", ex);
        }
    }

    // ------------------------------------------------------------ refresh

    /// <summary>Captures and repaints the panel; safe to call while hidden (no-op).</summary>
    public void Refresh()
    {
        if (!IsVisible)
            return;

        if (_refreshing)
        {
            _refreshQueued = true;
            return;
        }

        _refreshing = true;
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        try
        {
            MixerSnapshot snapshot = await Task.Run(_mixer.Capture).ConfigureAwait(false);

            // Marshal explicitly instead of relying on a captured synchronization
            // context: the panel must only ever touch WPF objects on its own
            // dispatcher thread, whatever thread started the refresh.
            await Dispatcher.InvokeAsync(() => Apply(snapshot));
        }
        catch (Exception ex)
        {
            AppLogger.Error("Mixer refresh failed", ex);
        }
        finally
        {
            _refreshing = false;
            if (_refreshQueued)
            {
                _refreshQueued = false;
                Refresh();
            }
        }
    }

    private void Apply(MixerSnapshot snapshot)
    {
        _snapshot = snapshot;
        long now = Stopwatch.GetTimestamp();

        ApplyMaster(snapshot);
        ApplyRows(snapshot, now);

        int other = snapshot.Apps.Count(app => !app.IsCurrentOutput);
        int total = snapshot.Apps.Count;
        AppsSummaryText.Text = total == 0
            ? string.Empty
            : other == 0
                ? $"{total} app{(total == 1 ? string.Empty : "s")}"
                : $"{total} apps · {other} on another device";
    }

    private void ApplyMaster(MixerSnapshot snapshot)
    {
        MixerDevice? device = snapshot.Devices.FirstOrDefault(d => d.IsDefault)
                              ?? snapshot.Devices.FirstOrDefault();

        if (device == null)
        {
            _masterDeviceId = null;
            DeviceNameText.Text = "No output device";
            MasterSlider.IsEnabled = false;
            MasterMuteButton.IsEnabled = false;
            return;
        }

        _masterDeviceId = device.Id;
        DeviceNameText.Text = device.FriendlyName;
        MasterSlider.IsEnabled = true;
        MasterMuteButton.IsEnabled = true;

        bool userTouched = _masterScrubbing ||
                           (_lastMasterSetTicks != 0 &&
                            now() - _lastMasterSetTicks < 0.8 * Stopwatch.Frequency);

        _applyingMaster = true;
        try
        {
            if (!userTouched)
            {
                MasterSlider.Value = Math.Round(device.Volume * 100.0);
                MasterMuteButton.IsChecked = device.Muted;
            }

            MasterPercentText.Text = $"{(int)Math.Round(MasterSlider.Value)}%";
        }
        finally
        {
            _applyingMaster = false;
        }
    }

    private void ApplyRows(MixerSnapshot snapshot, long nowTicks)
    {
        var existing = new Dictionary<string, MixerRow>(_rows.Count, StringComparer.Ordinal);
        foreach (MixerRow row in _rows)
            existing[row.Key] = row;

        var present = new HashSet<string>(StringComparer.Ordinal);
        var desired = new List<MixerRow>(snapshot.Apps.Count + 2);

        foreach (MixerApp app in snapshot.Apps)
        {
            present.Add(app.Key);

            if (!existing.TryGetValue(app.Key, out MixerRow? row))
            {
                row = new MixerRow(app);
                row.VolumeChanged = OnRowVolumeChanged;
                row.MuteChanged = OnRowMuteChanged;
                existing[app.Key] = row;
            }

            row.Update(app, nowTicks);
            desired.Add(row);
        }

        // Keep rows that just stopped producing audio for a short grace period,
        // so a track change does not make the list jump. The grace is skipped when
        // the same app already has a row in this snapshot (after switching the
        // output device Windows moves the session), otherwise the app would show
        // up twice for those seconds.
        var namesInSnapshot = new HashSet<string>(
            snapshot.Apps.Where(app => !app.IsSystemSounds).Select(app => app.DisplayName),
            StringComparer.CurrentCultureIgnoreCase);

        foreach (MixerRow row in _rows)
        {
            if (present.Contains(row.Key))
                continue;

            bool supersededElsewhere = !row.IsSystemSounds && namesInSnapshot.Contains(row.DisplayName);
            if (supersededElsewhere)
                continue;

            if (nowTicks - row.LastActiveTicks <= InactiveGraceTicks)
            {
                row.MarkInactive();
                desired.Add(row);
            }
        }

        // Never reorder or remove rows while the user is holding a slider: a row
        // that moves under the pointer would feel like the thumb jumping away.
        bool frozen = _rows.Any(row => row.IsScrubbing);

        if (!frozen)
        {
            desired.Sort(MixerRow.Compare);

            // Reconcile in place: moves instead of a collection reset keep the
            // scroll offset and the animated sliders stable.
            ReconcileOrder(desired);

            bool empty = _rows.Count == 0;
            EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            AppList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }

        foreach (MixerRow row in desired)
            EnsureIcon(row);
    }

    // ------------------------------------------------------------ meters

    /// <summary>
    /// Reads the instantaneous peak of every visible app (and of the output
    /// device) and feeds it to the bars. Runs only while the panel is open.
    /// </summary>
    private void UpdateMeters()
    {
        if (!IsVisible)
        {
            _meterTimer.Stop();
            return;
        }

        foreach (MixerRow row in _rows)
            row.SetLevel(ToMeterLevel(_mixer.GetPeak(row.Key)));

        // Keep the list ordered by who is actually making sound. The refresh timer
        // investigates sessions every 1.2 s, but a voice that starts talking should
        // move up immediately.
        string speaking = string.Concat(_rows.Select(row => row.IsSpeaking ? '1' : '0'));
        if (speaking != _speakingSignature)
        {
            _speakingSignature = speaking;
            ReorderBySpeaking();
        }

        if (_masterDeviceId == null)
            return;

        _masterLevel = NextMeterLevel(_masterLevel, ToMeterLevel(_mixer.GetDevicePeak(_masterDeviceId)));
        SliderMeter.SetLevel(MasterSlider, _masterLevel);
    }

    /// <summary>Re-sorts the live list so speaking rows rise and quiet ones drop.</summary>
    private void ReorderBySpeaking()
    {
        // Never move a row under the user's pointer.
        if (_rows.Any(row => row.IsScrubbing))
            return;

        var ordered = _rows.ToList();
        ordered.Sort(MixerRow.Compare);
        ReconcileOrder(ordered);
    }

    /// <summary>Applies an order to the observable collection with moves only.</summary>
    private void ReconcileOrder(List<MixerRow> desired)
    {
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < _rows.Count && ReferenceEquals(_rows[i], desired[i]))
                continue;

            int index = _rows.IndexOf(desired[i]);
            if (index < 0)
                _rows.Insert(i, desired[i]);
            else
                _rows.Move(index, i);
        }

        while (_rows.Count > desired.Count)
            _rows.RemoveAt(_rows.Count - 1);
    }

    /// <summary>
    /// Maps a linear peak amplitude to the 0..1 meter scale on a decibel curve
    /// spanning -50 dB … 0 dB. A linear bar made ordinary music look silent:
    /// a healthy -20 dBFS signal is only 0.1 of full scale, while -50 dB is
    /// already inaudible. On this curve -20 dB fills 60% of the bar.
    /// </summary>
    private static double ToMeterLevel(double peak)
    {
        const double floorDb = -50.0;

        if (peak <= 1e-5)
            return 0.0;

        double db = 20.0 * Math.Log10(peak);
        return Math.Clamp((db - floorDb) / -floorDb, 0.0, 1.0);
    }

    /// <summary>Instant attack, eased release – looks like a VU meter and hides jitter.</summary>
    private static double NextMeterLevel(double current, double peak)
    {
        double next = Math.Max(Math.Clamp(peak, 0.0, 1.0), current * 0.7);
        return next < 0.01 ? 0.0 : next;
    }

    // ------------------------------------------------------------ icons

    private void EnsureIcon(MixerRow row)
    {
        if (row.HasIcon)
            return;

        // Switching the output device recreates the row (its key contains the
        // device id). Reuse the already resolved icon instead of loading it again,
        // otherwise the new row drops back to the initials tile.
        if (_resolvedIcons.TryGetValue(row.ProcessId, out ImageSource? known))
        {
            row.SetIcon(known);
            return;
        }

        if (!_iconLoading.Add(row.ProcessId))
            return;

        _ = LoadIconAsync(row);
    }

    private async Task LoadIconAsync(MixerRow row)
    {
        try
        {
            ImageSource? icon;

            if (row.IsSystemSounds)
            {
                icon = _audio.SystemVolumeIcon;
            }
            else
            {
                AppIconResult result = await _icons
                    .GetOrLoadAsync(row.ProcessId, row.ProcessStartTicks, IntPtr.Zero, row.ProcessName)
                    .ConfigureAwait(true);
                icon = result.Icon;
            }

            row.SetIcon(icon);

            // Cache even a failure: one attempt per process is enough, and the
            // icon service already throttles its own failures.
            _resolvedIcons[row.ProcessId] = icon;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Mixer: icon load failed for \"{row.DisplayName}\"", ex);
        }
        finally
        {
            _iconLoading.Remove(row.ProcessId);
        }
    }

    // ------------------------------------------------------------ user actions

    private void OnMasterScrubDown(object sender, MouseButtonEventArgs e)
    {
        _masterScrubbing = true;
        _lastMasterSetTicks = now();
    }

    private void OnMasterScrubUp(object sender, MouseButtonEventArgs e) => _masterScrubbing = false;

    private void OnMasterLostCapture(object sender, MouseEventArgs e) => _masterScrubbing = false;

    private void OnMasterSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_applyingMaster || _masterDeviceId == null)
            return;

        _lastMasterSetTicks = now();
        MasterPercentText.Text = $"{(int)Math.Round(e.NewValue)}%";
        _mixer.TrySetDeviceVolume(_masterDeviceId, (float)(e.NewValue / 100.0), out _);
    }

    private void OnMasterMuteClick(object sender, RoutedEventArgs e)
    {
        if (_applyingMaster || _masterDeviceId == null)
            return;

        _lastMasterSetTicks = now();
        _mixer.TrySetDeviceMuted(_masterDeviceId, MasterMuteButton.IsChecked == true);
    }

    private void OnDeviceButtonClick(object sender, RoutedEventArgs e)
    {
        MixerSnapshot? snapshot = _snapshot;
        if (snapshot == null || snapshot.Devices.Count == 0)
            return;

        _deviceMenu?.IsOpen = false;

        var menu = new ContextMenu
        {
            PlacementTarget = DeviceButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        foreach (MixerDevice device in snapshot.Devices)
        {
            var item = new MenuItem
            {
                Header = device.FriendlyName,
                IsCheckable = true,
                IsChecked = device.IsDefault,
                Tag = device.Id,
            };
            item.Click += OnDeviceMenuItemClick;
            menu.Items.Add(item);
        }

        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_deviceMenu, menu))
                _deviceMenu = null;

            // Choosing a device keeps the panel up; walking away hides it.
            if (IsVisible && !IsActive)
                HidePanel();
        };

        _deviceMenu = menu;
        menu.IsOpen = true;
    }

    private void OnDeviceMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string deviceId })
            return;

        try
        {
            _audio.SetDefaultDevice(deviceId);
            AppLogger.Info($"Mixer: output switched to {deviceId}");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Mixer: switching the output device failed", ex);
            return;
        }

        // The panel's own caption should follow immediately, even before the
        // next automatic capture.
        if (_snapshot != null)
        {
            var devices = _snapshot.Devices
                .Select(d => d with { IsDefault = string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase) })
                .ToList();
            _snapshot = _snapshot with { Devices = devices, CurrentOutputId = deviceId };
            ApplyMaster(_snapshot);
        }

        Refresh();
    }

    private void OnRowVolumeChanged(MixerRow row)
    {
        float value = (float)(row.Volume / 100.0);

        if (!_mixer.TrySetAppVolume(row.Key, value, out float applied))
        {
            // The app may have started between two captures; refresh soon so the
            // row is backed by a live session collection.
            _refreshQueued = true;
            return;
        }

        double actual = applied * 100.0;
        if (!row.IsScrubbing && Math.Abs(actual - row.Volume) > 0.5)
        {
            row.Suppress = true;
            row.Volume = actual;
            row.Suppress = false;
        }
    }

    private void OnRowMuteChanged(MixerRow row)
    {
        if (!_mixer.TrySetAppMuted(row.Key, row.Muted))
            _refreshQueued = true;
    }

    // ------------------------------------------------------------ placement

    /// <summary>
    /// Bottom-right of the monitor under the mouse (i.e. where the tray is),
    /// positioned in physical pixels so mixed-DPI setups stay correct.
    /// </summary>
    private void PositionAboveTray()
    {
        if (_positioning)
            return;

        _positioning = true;
        try
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
                return;

            NativeMethods.RECT work;
            if (NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
            {
                IntPtr monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MonitorDefaultToNearest);
                var info = new NativeMethods.MONITORINFO
                {
                    cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>(),
                };

                work = monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info)
                    ? info.rcWork
                    : FallbackWorkArea();
            }
            else
            {
                work = FallbackWorkArea();
            }

            if (!NativeMethods.GetWindowRect(handle, out NativeMethods.RECT bounds) ||
                bounds.Width <= 0 || bounds.Height <= 0)
                return;

            double scale = 1.0;
            PresentationSource? source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
                scale = source.CompositionTarget.TransformToDevice.M11;

            int margin = (int)Math.Round(10 * scale);
            int x = work.Right - bounds.Width - margin;
            int y = work.Bottom - bounds.Height - margin;

            if (x < work.Left)
                x = work.Left;
            if (y < work.Top)
                y = work.Top;

            NativeMethods.SetWindowPos(
                handle, NativeMethods.HwndTopmost, x, y, 0, 0,
                NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Mixer positioning failed", ex);
        }
        finally
        {
            _positioning = false;
        }
    }

    private static NativeMethods.RECT FallbackWorkArea()
    {
        System.Drawing.Rectangle area =
            System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea
            ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);

        return new NativeMethods.RECT
        {
            Left = area.Left,
            Top = area.Top,
            Right = area.Right,
            Bottom = area.Bottom,
        };
    }

    private static long now() => Stopwatch.GetTimestamp();
}

/// <summary>One app/device row in the mixer list.</summary>
public sealed class MixerRow : INotifyPropertyChanged, IScrubAware
{
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x38, 0xBD, 0xF8),
        Color.FromRgb(0xA7, 0x8B, 0xFA),
        Color.FromRgb(0xFB, 0x71, 0x85),
        Color.FromRgb(0xFB, 0xBF, 0x24),
        Color.FromRgb(0x34, 0xD3, 0x99),
        Color.FromRgb(0xF4, 0x72, 0xB6),
    ];

    private static readonly SolidColorBrush[] BadgeBackgrounds = CreateBrushes(alpha: 0x2E);
    private static readonly SolidColorBrush[] BadgeForegrounds = CreateBrushes(alpha: 0xFF);
    private static readonly SolidColorBrush[] InitialBackgrounds = CreateBrushes(alpha: 0x59);

    private string _displayName = string.Empty;
    private double _volume;
    private bool _muted;
    private bool _isActive = true;
    private ImageSource? _icon;
    private double _level;
    private long _lastSoundTicks;

    public MixerRow(MixerApp app)
    {
        Key = app.Key;
        DeviceId = app.DeviceId;
        DeviceName = app.DeviceName;
        IsCurrentOutput = app.IsCurrentOutput;
        ProcessId = app.ProcessId;
        ProcessName = app.ProcessName;
        ProcessStartTicks = app.ProcessStartTicks;
        IsSystemSounds = app.IsSystemSounds;
        LastActiveTicks = Stopwatch.GetTimestamp();

        int color = ColorIndex(app.DeviceName);
        BadgeBrush = BadgeBackgrounds[color];
        BadgeForeground = BadgeForegrounds[color];

        int tint = ColorIndex(app.DisplayName);
        InitialsBrush = InitialBackgrounds[tint];
        Initials = InitialsOf(app.DisplayName);

        _displayName = app.DisplayName;
        _volume = Math.Round(app.Volume * 100.0, 1);
        _muted = app.Muted;
        _isActive = app.IsActive;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; }

    public string DeviceId { get; }

    public string DeviceName { get; }

    public bool IsCurrentOutput { get; private set; }

    public int ProcessId { get; }

    public string ProcessName { get; }

    public long ProcessStartTicks { get; }

    public bool IsSystemSounds { get; }

    public long LastActiveTicks { get; private set; }

    /// <summary>Set while the panel pushes model values into the controls.</summary>
    public bool Suppress { get; set; }

    /// <summary>True while the user is scrubbing this row's slider.</summary>
    public bool IsScrubbing { get; private set; }

    public void SetScrubbing(bool scrubbing)
    {
        IsScrubbing = scrubbing;

        // Start the "don't overwrite me" window at press time, not at the first
        // value change, so a refresh cannot snap the thumb back under the finger.
        if (scrubbing)
            _lastUserSetTicks = Stopwatch.GetTimestamp();
    }

    public Action<MixerRow>? VolumeChanged { get; set; }

    public Action<MixerRow>? MuteChanged { get; set; }

    public string DisplayName
    {
        get => _displayName;
        private set
        {
            if (_displayName == value)
                return;
            _displayName = value;
            Initials = InitialsOf(value);
            OnPropertyChanged();
        }
    }

    public string Initials { get; private set; } = "?";

    public Brush InitialsBrush { get; }

    public Brush BadgeBrush { get; }

    public Brush BadgeForeground { get; }

    public string BadgeText => DeviceName;

    public Visibility BadgeVisibility => IsCurrentOutput ? Visibility.Collapsed : Visibility.Visible;

    public ImageSource? Icon => _icon;

    public bool HasIcon => _icon != null;

    public double Volume
    {
        get => _volume;
        set
        {
            if (double.IsNaN(value))
                return;

            value = Math.Clamp(value, 0.0, 100.0);
            if (Math.Abs(value - _volume) < 0.01)
                return;

            _volume = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PercentText));

            if (Suppress)
                return;

            _lastUserSetTicks = Stopwatch.GetTimestamp();
            VolumeChanged?.Invoke(this);
        }
    }

    public string PercentText => $"{(int)Math.Round(_volume)}%";

    public bool Muted
    {
        get => _muted;
        set
        {
            if (_muted == value)
                return;

            _muted = value;
            OnPropertyChanged();

            if (Suppress)
                return;

            _lastUserSetTicks = Stopwatch.GetTimestamp();
            MuteChanged?.Invoke(this);
        }
    }

    public bool IsActive
    {
        get => _isActive;
        private set
        {
            if (_isActive == value)
                return;
            _isActive = value;
            OnPropertyChanged();
        }
    }

    private long _lastUserSetTicks;

    public void Update(MixerApp app, long nowTicks)
    {
        IsCurrentOutput = app.IsCurrentOutput;
        OnPropertyChanged(nameof(BadgeVisibility));

        if (app.IsActive)
            LastActiveTicks = nowTicks;

        IsActive = app.IsActive;
        DisplayName = app.DisplayName;

        // Never fight the user's finger while they are dragging a slider.
        bool userTouched = IsScrubbing ||
                           (_lastUserSetTicks != 0 &&
                            nowTicks - _lastUserSetTicks < 0.9 * Stopwatch.Frequency);
        if (userTouched)
            return;

        Suppress = true;
        try
        {
            Volume = Math.Round(app.Volume * 100.0, 1);
            Muted = app.Muted;
        }
        finally
        {
            Suppress = false;
        }
    }

    /// <summary>
    /// Dims a row whose app stopped playing. <see cref="LastActiveTicks"/> is
    /// deliberately left alone so the grace period still expires.
    /// </summary>
    public void MarkInactive() => IsActive = false;

    /// <summary>Live output level for the bar (0..1).</summary>
    public double Level => _level;

    /// <summary>Level above which a row counts as "making sound" for sorting.</summary>
    private const double SpeakingThreshold = 0.08;

    /// <summary>
    /// True while the app is audibly outputting something (within the last
    /// second). This is what lifts rows to the top, including apps that render
    /// to a device other than the selected output.
    /// </summary>
    public bool IsSpeaking =>
        _lastSoundTicks != 0 &&
        Stopwatch.GetTimestamp() - _lastSoundTicks < 1.2 * Stopwatch.Frequency;

    /// <summary>Feeds a new 0..1 meter level in with instant attack / eased release.</summary>
    public void SetLevel(double peak)
    {
        double next = Math.Max(Math.Clamp(peak, 0.0, 1.0), _level * 0.7);
        if (next < 0.01)
            next = 0.0;

        // Must run before the "no visible change" early-out: a steady tone does
        // not change the bar, but it must keep the row flagged as speaking.
        if (next >= SpeakingThreshold)
            _lastSoundTicks = Stopwatch.GetTimestamp();

        if (Math.Abs(next - _level) < 0.005)
            return;

        _level = next;
        OnPropertyChanged(nameof(Level));
    }

    public void ResetLevel()
    {
        if (_level == 0.0)
            return;

        _level = 0.0;
        OnPropertyChanged(nameof(Level));
    }

    public void SetIcon(ImageSource? icon)
    {
        if (ReferenceEquals(_icon, icon))
            return;

        _icon = icon;
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(HasIcon));
    }

    public static int Compare(MixerRow a, MixerRow b)
    {
        // Anything currently producing sound floats to the top, even when it
        // renders to a different endpoint than the selected output.
        int result = b.IsSpeaking.CompareTo(a.IsSpeaking);
        if (result != 0)
            return result;

        result = b.IsCurrentOutput.CompareTo(a.IsCurrentOutput);
        if (result != 0)
            return result;

        result = b.IsActive.CompareTo(a.IsActive);
        if (result != 0)
            return result;

        result = string.Compare(a.DeviceName, b.DeviceName, StringComparison.CurrentCultureIgnoreCase);
        if (result != 0)
            return result;

        return string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static int ColorIndex(string value)
    {
        unchecked
        {
            uint hash = 2166136261;
            foreach (char c in value)
            {
                hash ^= c;
                hash *= 16777619;
            }

            return (int)(hash % (uint)Palette.Length);
        }
    }

    private static SolidColorBrush[] CreateBrushes(byte alpha)
    {
        var brushes = new SolidColorBrush[Palette.Length];
        for (int i = 0; i < Palette.Length; i++)
        {
            Color c = Palette[i];
            var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
            brush.Freeze();
            brushes[i] = brush;
        }

        return brushes;
    }

    private static string InitialsOf(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "?";

        string[] words = name.Split(
            [' ', '-', '_', ':', '.', '(', ')'],
            StringSplitOptions.RemoveEmptyEntries);

        if (words.Length == 0)
            return "?";

        if (words.Length == 1)
            return words[0].Length >= 2
                ? words[0][..2].ToUpperInvariant()
                : words[0].ToUpperInvariant();

        return string.Concat(char.ToUpperInvariant(words[0][0]), char.ToUpperInvariant(words[1][0]));
    }
}
