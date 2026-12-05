using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TokenGauge.Controls;

/// <summary>
/// The collapsed widget's circle, drawn as an orbit: a thin track, the traveled arc from the top
/// (clockwise) in <see cref="Arc"/>, and a dot in <see cref="Accent"/> at the value.
/// With <see cref="ShowDot"/> off it is just the empty orbit (used around icons).
/// </summary>
public sealed class Ring : FrameworkElement
{
    const double DotRadius = 3;
    static readonly Brush DefaultTrack = Freeze(new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)));
    static readonly Brush DefaultArc = Freeze(new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(Ring), new PropertyMetadata(0d, OnValueChanged));

    static readonly DependencyProperty DisplayValueProperty = DependencyProperty.Register(
        "DisplayValue", typeof(double), typeof(Ring),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(Ring),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ArcProperty = DependencyProperty.Register(
        nameof(Arc), typeof(Brush), typeof(Ring),
        new FrameworkPropertyMetadata(DefaultArc, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
        nameof(Track), typeof(Brush), typeof(Ring),
        new FrameworkPropertyMetadata(DefaultTrack, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(Ring),
        new FrameworkPropertyMetadata(1.5d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowDotProperty = DependencyProperty.Register(
        nameof(ShowDot), typeof(bool), typeof(Ring),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>0..1</summary>
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    /// <summary>The dot.</summary>
    public Brush Accent { get => (Brush)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    /// <summary>The traveled part of the orbit.</summary>
    public Brush Arc { get => (Brush)GetValue(ArcProperty); set => SetValue(ArcProperty, value); }
    public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
    public bool ShowDot { get => (bool)GetValue(ShowDotProperty); set => SetValue(ShowDotProperty, value); }

    static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ring = (Ring)d;
        var to = Math.Clamp((double)e.NewValue, 0, 1);
        ring.BeginAnimation(DisplayValueProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(600))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    protected override void OnRender(DrawingContext dc)
    {
        double t = StrokeThickness;
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size <= DotRadius * 2 + t) return;

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        double r = size / 2 - DotRadius - 0.5;

        dc.DrawEllipse(null, new Pen(Track, t), center, r, r);
        if (!ShowDot) return;

        double v = (double)GetValue(DisplayValueProperty);
        Point P(double deg)
        {
            double rad = (deg - 90) * Math.PI / 180;
            return new Point(center.X + r * Math.Cos(rad), center.Y + r * Math.Sin(rad));
        }

        var pen = new Pen(Arc, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (v >= 0.999)
        {
            dc.DrawEllipse(null, pen, center, r, r);
        }
        else if (v > 0.002)
        {
            double angle = v * 360;
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(P(0), false, false);
                ctx.ArcTo(P(angle), new Size(r, r), 0, angle > 180, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            dc.DrawGeometry(null, pen, g);
        }
        dc.DrawEllipse(Accent, null, P(Math.Min(v, 1) * 360), DotRadius, DotRadius);
    }

    static Brush Freeze(Brush b) { b.Freeze(); return b; }
}
