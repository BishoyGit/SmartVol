using System.Windows;
using System.Windows.Media;

using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace SmartVol.UI;

/// <summary>
/// Thin peak meter drawn under a volume slider; fills from 0 to
/// <see cref="Level"/> (0..1). It is a bare FrameworkElement on purpose: a timer
/// can update it 25 times a second and only this visual is re-rendered, not the
/// row around it.
/// </summary>
public sealed class LevelBar : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty =
        DependencyProperty.Register(
            nameof(Level),
            typeof(double),
            typeof(LevelBar),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush Fill = CreateFill();

    public double Level
    {
        get => (double)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        double level = Math.Clamp(Level, 0.0, 1.0);
        double width = ActualWidth * level;
        double height = ActualHeight;

        if (width < 1.0 || height <= 0.0)
            return;

        double radius = height / 2.0;
        drawingContext.DrawRoundedRectangle(
            Fill, null, new Rect(0, 0, width, height), radius, radius);
    }

    private static Brush CreateFill()
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
        };
        gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0x99, 0x10, 0xB9, 0x81), 0));
        gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0xE6, 0x6E, 0xE7, 0xB7), 1));
        gradient.Freeze();
        return gradient;
    }
}

/// <summary>
/// Meter value attached to a Slider, so the shared slider template can draw a
/// <see cref="LevelBar"/> without every slider having to declare one.
/// </summary>
public static class SliderMeter
{
    public static readonly DependencyProperty LevelProperty =
        DependencyProperty.RegisterAttached(
            "Level",
            typeof(double),
            typeof(SliderMeter),
            new PropertyMetadata(0.0));

    public static void SetLevel(DependencyObject element, double value) =>
        element.SetValue(LevelProperty, value);

    public static double GetLevel(DependencyObject element) =>
        (double)element.GetValue(LevelProperty);
}
