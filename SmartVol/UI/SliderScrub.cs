using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseEventHandler = System.Windows.Input.MouseEventHandler;
using Point = System.Windows.Point;

namespace SmartVol.UI;

/// <summary>Implemented by view-models that care whether their slider is being scrubbed.</summary>
public interface IScrubAware
{
    void SetScrubbing(bool scrubbing);
}

/// <summary>
/// Mixer-style scrubbing for sliders.
///
/// Pressing anywhere on the track jumps the value to that point, captures the
/// mouse and keeps following the pointer until release — the native
/// <c>IsMoveToPointEnabled</c> only jumps once, so the thumb had to be grabbed
/// to keep sliding. Presses that land on the thumb keep the native thumb drag.
///
/// <see cref="Active"/> is raised while scrubbing so the thumb template can show
/// the same highlight as a normal thumb drag.
/// </summary>
public static class SliderScrub
{
    private sealed class State
    {
        public bool Dragging;

        public MouseButtonEventHandler? Down;

        public MouseEventHandler? Move;

        public MouseButtonEventHandler? Up;
    }

    private static readonly ConditionalWeakTable<Slider, State> States = new();

    public static readonly DependencyProperty EnabledProperty =
        DependencyProperty.RegisterAttached(
            "Enabled",
            typeof(bool),
            typeof(SliderScrub),
            new PropertyMetadata(false, OnEnabledChanged));

    public static readonly DependencyProperty ActiveProperty =
        DependencyProperty.RegisterAttached(
            "Active",
            typeof(bool),
            typeof(SliderScrub),
            new PropertyMetadata(false));

    public static void SetEnabled(DependencyObject element, bool value) =>
        element.SetValue(EnabledProperty, value);

    public static bool GetEnabled(DependencyObject element) =>
        (bool)element.GetValue(EnabledProperty);

    public static void SetActive(DependencyObject element, bool value) =>
        element.SetValue(ActiveProperty, value);

    public static bool GetActive(DependencyObject element) =>
        (bool)element.GetValue(ActiveProperty);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider)
            return;

        State state = States.GetOrCreateValue(slider);

        if ((bool)e.NewValue)
        {
            if (state.Down != null)
                return;

            state.Down = OnMouseDown;
            state.Move = OnMouseMove;
            state.Up = OnMouseUp;

            slider.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, state.Down, true);
            slider.AddHandler(UIElement.PreviewMouseMoveEvent, state.Move, true);
            slider.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, state.Up, true);
            slider.LostMouseCapture += OnLostMouseCapture;
        }
        else
        {
            if (state.Down == null)
                return;

            slider.RemoveHandler(UIElement.PreviewMouseLeftButtonDownEvent, state.Down);
            slider.RemoveHandler(UIElement.PreviewMouseMoveEvent, state.Move);
            slider.RemoveHandler(UIElement.PreviewMouseLeftButtonUpEvent, state.Up);
            slider.LostMouseCapture -= OnLostMouseCapture;
            state.Down = null;
            state.Dragging = false;
            SetActive(slider, false);
        }
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider || e.ChangedButton != MouseButton.Left)
            return;

        if (TrackOf(slider) is not { } track)
            return;

        // Pressing the thumb keeps the native thumb drag (and its highlight).
        if (track.Thumb is { IsMouseOver: true })
            return;

        State state = States.GetOrCreateValue(slider);
        state.Dragging = true;

        if (!slider.IsMouseCaptured)
            slider.CaptureMouse();

        SetActive(slider, true);
        NotifyScrubbing(slider, true);

        Apply(slider, track, e.GetPosition(track));
        e.Handled = true;
    }

    private static void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Slider slider || !slider.IsMouseCaptured)
            return;

        if (!States.TryGetValue(slider, out State? state) || !state.Dragging)
            return;

        if (TrackOf(slider) is not { } track)
            return;

        Apply(slider, track, e.GetPosition(track));
        e.Handled = true;
    }

    private static void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider)
            EndScrub(slider);
    }

    private static void OnLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (sender is Slider slider)
            EndScrub(slider);
    }

    private static void EndScrub(Slider slider)
    {
        if (States.TryGetValue(slider, out State? state))
            state.Dragging = false;

        SetActive(slider, false);
        NotifyScrubbing(slider, false);

        if (slider.IsMouseCaptured)
            slider.ReleaseMouseCapture();
    }

    private static void NotifyScrubbing(Slider slider, bool scrubbing)
    {
        if (slider.DataContext is IScrubAware aware)
            aware.SetScrubbing(scrubbing);
    }

    private static Track? TrackOf(Slider slider) =>
        slider.Template?.FindName("PART_Track", slider) as Track;

    private static void Apply(Slider slider, Track track, Point point)
    {
        double value = track.ValueFromPoint(point);
        slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
    }
}
