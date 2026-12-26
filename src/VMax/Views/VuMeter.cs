using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VMax.Views;

/// <summary>
/// Segmented LED VU meter (green / yellow / red), vertical for mixer strips
/// and horizontal for the Program stereo meter. Level is linear 0..1+.
/// </summary>
public sealed class VuMeter : FrameworkElement
{
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
        nameof(Level), typeof(double), typeof(VuMeter),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(VuMeter),
        new FrameworkPropertyMetadata(Orientation.Vertical,
            FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush GreenBrush = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly Brush YellowBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly Brush RedBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
    private static readonly Brush OffBrush = new SolidColorBrush(Color.FromRgb(0x1E, 0x24, 0x32));

    static VuMeter()
    {
        GreenBrush.Freeze();
        YellowBrush.Freeze();
        RedBrush.Freeze();
        OffBrush.Freeze();
    }

    public double Level
    {
        get => (double)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        bool vertical = Orientation == Orientation.Vertical;
        int segments = vertical ? 24 : 32;
        double level = Math.Clamp(Level, 0, 1.2);
        const double gap = 2;

        for (int i = 0; i < segments; i++)
        {
            double fraction = (i + 1.0) / segments;
            // Map linear peak to a meter scale with more resolution at the top:
            // -40 dB .. 0 dB across the segments.
            double threshold = Math.Pow(10, (-40 + fraction * 40) / 20.0);
            bool lit = level >= threshold;
            Brush brush = !lit ? OffBrush
                : fraction > 0.92 ? RedBrush
                : fraction > 0.78 ? YellowBrush
                : GreenBrush;

            Rect rect;
            if (vertical)
            {
                double segHeight = (height - gap * (segments - 1)) / segments;
                double y = height - (i + 1) * segHeight - i * gap;
                rect = new Rect(0, y, width, Math.Max(1, segHeight));
            }
            else
            {
                double segWidth = (width - gap * (segments - 1)) / segments;
                double x = i * (segWidth + gap);
                rect = new Rect(x, 0, Math.Max(1, segWidth), height);
            }
            dc.DrawRoundedRectangle(brush, null, rect, 1, 1);
        }
    }
}
