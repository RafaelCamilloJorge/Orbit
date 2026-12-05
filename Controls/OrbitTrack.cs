using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TokenGauge.Controls;

/// <summary>
/// Progress as a point on a thin line: a 1 px track, the traveled part in <see cref="Arc"/>,
/// and a 5 px dot in <see cref="Dot"/> at the value. The dot glides to new values (300 ms, ease-out).
/// </summary>
public sealed class OrbitTrack : FrameworkElement
{
    const double DotSize = 5;

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(OrbitTrack), new PropertyMetadata(0d, OnValueChanged));

    static readonly DependencyProperty DisplayValueProperty = DependencyProperty.Register(
        "DisplayValue", typeof(double), typeof(OrbitTrack),
        new FrameworkPropertyMetadata(-1d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DotProperty = DependencyProperty.Register(
        nameof(Dot), typeof(Brush), typeof(OrbitTrack),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ArcProperty = DependencyProperty.Register(
        nameof(Arc), typeof(Brush), typeof(OrbitTrack),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
        nameof(Track), typeof(Brush), typeof(OrbitTrack),
        new FrameworkPropertyMetadata(Brushes.DimGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PaceProperty = DependencyProperty.Register(
        nameof(Pace), typeof(double), typeof(OrbitTrack),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>0..1, NaN = none: a small hollow mark where the dot would be at an even pace.
    /// The dot left of it means "using faster than the window renews".</summary>
    public double Pace { get => (double)GetValue(PaceProperty); set => SetValue(PaceProperty, value); }

    /// <summary>0..1</summary>
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public Brush Dot { get => (Brush)GetValue(DotProperty); set => SetValue(DotProperty, value); }
    public Brush Arc { get => (Brush)GetValue(ArcProperty); set => SetValue(ArcProperty, value); }
    public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    public OrbitTrack()
    {
        Height = DotSize;
        SnapsToDevicePixels = false;
    }

    static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var t = (OrbitTrack)d;
        var to = Math.Clamp((double)e.NewValue, 0, 1);
        // first value: no animation from zero, just show it
        if ((double)t.GetValue(DisplayValueProperty) < 0)
        {
            t.SetValue(DisplayValueProperty, to);
            return;
        }
        t.BeginAnimation(DisplayValueProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(300))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    protected override Size MeasureOverride(Size available) => new(0, DotSize);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        if (w <= DotSize) return;
        double v = Math.Clamp((double)GetValue(DisplayValueProperty), 0, 1);
        double r = DotSize / 2;
        double y = Math.Round(ActualHeight / 2 * 2) / 2; // keep the 1 px line on a half pixel so it stays crisp
        double x = r + v * (w - DotSize);

        var guide = new GuidelineSet(null, new[] { y - 0.5, y + 0.5 });
        dc.PushGuidelineSet(guide);
        dc.DrawRectangle(Track, null, new Rect(0, y - 0.5, w, 1));
        if (x > 0) dc.DrawRectangle(Arc, null, new Rect(0, y - 0.5, x, 1));
        dc.Pop();
        double pace = Pace;
        if (!double.IsNaN(pace))
        {
            double px = r + Math.Clamp(pace, 0, 1) * (w - DotSize);
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)), 1), new Point(px, ActualHeight / 2), 2, 2);
        }
        dc.DrawEllipse(Dot, null, new Point(x, ActualHeight / 2), r, r);
    }
}
