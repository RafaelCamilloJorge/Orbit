using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace TokenGauge.Controls;

/// <summary>Something the glyph draws as one orbit.</summary>
public interface IOrbit : INotifyPropertyChanged
{
    string OrbitName { get; }
    /// <summary>0..1, drawn as the dot's angle from the top, clockwise.</summary>
    double OrbitValue { get; }
    Brush OrbitBrush { get; }
}

/// <summary>
/// Orbit's signature: one thin concentric circle per item (outer = first), a dot on each at value × 360°.
/// When <see cref="Activity"/> is set, an extra dot circles the outer orbit slowly (one turn every 6 s).
/// </summary>
public sealed class OrbitGlyph : FrameworkElement
{
    const double DotRadius = 2.25, Gap = 5, TurnSeconds = 6;
    static readonly Brush TrackBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)));
    static readonly Brush EmptyRing = Freeze(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)));

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IEnumerable), typeof(OrbitGlyph), new PropertyMetadata(null, OnItemsChanged));

    public static readonly DependencyProperty ActivityProperty = DependencyProperty.Register(
        nameof(Activity), typeof(Brush), typeof(OrbitGlyph), new PropertyMetadata(null, OnActivityChanged));

    public IEnumerable? Items { get => (IEnumerable?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    /// <summary>null: nothing running. Otherwise the color of the circling dot.</summary>
    public Brush? Activity { get => (Brush?)GetValue(ActivityProperty); set => SetValue(ActivityProperty, value); }

    readonly List<IOrbit> _watched = new();
    double _angle;
    TimeSpan _last;
    bool _spinning;

    public OrbitGlyph()
    {
        Loaded += (_, _) => { Subscribe(); SyncSpin(); };
        Unloaded += (_, _) => { Unsubscribe(); StopSpin(); };
    }

    static void OnItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var g = (OrbitGlyph)d;
        if (e.OldValue is INotifyCollectionChanged oldC) oldC.CollectionChanged -= g.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged newC) newC.CollectionChanged += g.OnCollectionChanged;
        g.Subscribe();
    }

    static void OnActivityChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((OrbitGlyph)d).SyncSpin();

    void OnCollectionChanged(object? s, NotifyCollectionChangedEventArgs e) => Subscribe();

    void Subscribe()
    {
        Unsubscribe();
        if (Items != null)
            foreach (var o in Items.OfType<IOrbit>()) { o.PropertyChanged += OnItemChanged; _watched.Add(o); }
        UpdateTooltip();
        InvalidateVisual();
    }

    void Unsubscribe()
    {
        foreach (var o in _watched) o.PropertyChanged -= OnItemChanged;
        _watched.Clear();
    }

    void OnItemChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IOrbit.OrbitValue) or nameof(IOrbit.OrbitBrush) or nameof(IOrbit.OrbitName))
        {
            UpdateTooltip();
            InvalidateVisual();
        }
    }

    void UpdateTooltip() =>
        ToolTip = _watched.Count == 0 ? null : string.Join("\n", _watched.Select(o => $"{o.OrbitName}: {Math.Round(o.OrbitValue * 100)}% restante"));

    void SyncSpin()
    {
        if (Activity != null && IsLoaded) StartSpin(); else StopSpin();
        InvalidateVisual();
    }

    void StartSpin()
    {
        if (_spinning) return;
        _spinning = true;
        _last = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    void StopSpin()
    {
        if (!_spinning) return;
        _spinning = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    void OnFrame(object? s, EventArgs e)
    {
        var now = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        if (_last != TimeSpan.Zero)
        {
            double dt = (now - _last).TotalSeconds;
            if (dt <= 0) return;
            _angle = (_angle + dt * 360 / TurnSeconds) % 360;
            InvalidateVisual();
        }
        _last = now;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        var c = new Point(ActualWidth / 2, ActualHeight / 2);
        double outer = size / 2 - DotRadius - 0.5;
        if (outer <= 0) return;

        Point P(double r, double deg)
        {
            double rad = (deg - 90) * Math.PI / 180;
            return new Point(c.X + r * Math.Cos(rad), c.Y + r * Math.Sin(rad));
        }

        var pen = new Pen(TrackBrush, 1);
        if (_watched.Count == 0)
        {
            // nothing to show yet: the logo's bare orbits
            dc.DrawEllipse(null, new Pen(EmptyRing, 1), c, outer, outer);
            dc.DrawEllipse(null, pen, c, outer - Gap, outer - Gap);
        }

        double r = outer;
        foreach (var o in _watched)
        {
            if (r < DotRadius * 2) break;
            dc.DrawEllipse(null, pen, c, r, r);
            dc.DrawEllipse(o.OrbitBrush, null, P(r, Math.Clamp(o.OrbitValue, 0, 1) * 360), DotRadius, DotRadius);
            r -= Gap;
        }

        if (Activity != null)
            dc.DrawEllipse(Activity, null, P(outer, _angle), DotRadius, DotRadius);
    }

    static Brush Freeze(Brush b) { b.Freeze(); return b; }
}
