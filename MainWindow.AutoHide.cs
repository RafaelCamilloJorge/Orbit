using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TokenGauge;

/// <summary>
/// "Esconder na borda" (config autoHide): like a dock. While collapsed and not hovered, the widget folds
/// into a small tab of glass with a grip, against the screen edge and centered on where the widget sits;
/// the content fades and slides out behind the edge as it folds. Resting the mouse on the tab unfolds it,
/// then it opens as a normal hover.
///
/// The window shrinks instead of moving off-screen, so it never spills onto a monitor next to that edge.
/// Leaving the open panel folds it straight into the sliver (no stop at the collapsed rings on the way).
/// </summary>
public partial class MainWindow
{
    const double TabW = 16, TabH = 44;                              // the tab left at the edge (DIPs)
    double _collapsedH = 180, _collapsedW = 88;                     // size of the collapsed rings, to center the tab
    static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan RevealDwell = TimeSpan.FromMilliseconds(120); // crossing to the next monitor doesn't open it
    readonly DispatcherTimer _hideTimer = new() { Interval = HideDelay };
    readonly DispatcherTimer _revealTimer = new() { Interval = RevealDwell };
    bool _hidden;
    bool _sliding;
    Action? _afterReveal;

    // fold animation: from / to rectangles (DIPs), progress over time
    Rect _foldFrom, _foldTo;
    TimeSpan _foldStart = TimeSpan.MinValue;
    double _foldMs;
    bool _foldIn;   // true = hiding (ease-in), false = showing (ease-out)
    double _foldBodyW;
    Action? _foldDone;

    void SetupAutoHide()
    {
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); TryHide(); };
        _revealTimer.Tick += (_, _) =>
        {
            _revealTimer.Stop();
            if (_hidden && PointerNear()) Reveal(_afterReveal);
        };
        Card.MouseLeave += (_, _) => _revealTimer.Stop();
        SyncAutoHide();
    }

    /// <summary>After a settings change: fold if it was just turned on, unfold if it was turned off.</summary>
    void SyncAutoHide()
    {
        if (!AutoHideAllowed) { _hideTimer.Stop(); if (_hidden) Reveal(null); }
        else ScheduleHide();
    }

    bool AutoHideAllowed => _cfg.AutoHide && _vm.Compact && _opts.SnapshotPath == null;

    void ScheduleHide()
    {
        if (!AutoHideAllowed || _hidden) return;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    /// <summary>Mouse entered while hidden: unfold after a short dwell, then run <paramref name="then"/>.</summary>
    void RequestReveal(Action then)
    {
        _afterReveal = then;
        _revealTimer.Stop();
        _revealTimer.Start();
    }

    /// <param name="fromOpen">The open panel is closing: fold it as it is, and switch to the rings once hidden.</param>
    void TryHide(bool fromOpen = false)
    {
        if (!AutoHideAllowed || _hidden || !IsVisible || ActualWidth <= 0) return;
        // Not now: hovered, open, mid-animation or a menu is up. Look again a little later.
        if (PointerNear() || (_vm.IsExpanded && !fromOpen) || _morphing || _sliding || _menu?.Visible == true)
        {
            ScheduleHide();
            return;
        }

        if (!_vm.IsExpanded) { _collapsedH = ActualHeight; _collapsedW = ActualWidth; }
        var from = new Rect(Left, Top, ActualWidth, ActualHeight);
        var to = TabRect();

        _hidden = true;
        _foldBodyW = Body.ActualWidth;
        SizeToContent = SizeToContent.Manual;
        Width = from.Width; Height = from.Height;
        Body.HorizontalAlignment = HorizontalAlignment.Left;
        FadeTab(show: true);
        Fold(from, to, 200, hiding: true, () =>
        {
            UpdateGlassRegion();
            if (!fromOpen) return;
            _vm.IsExpanded = false;
            // center the tab on the collapsed rings, not on the panel that just folded
            Dispatcher.BeginInvoke(() =>
            {
                if (!_hidden || _sliding) return;
                Card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _collapsedH = Math.Ceiling(Card.DesiredSize.Height);
                _collapsedW = Math.Ceiling(Card.DesiredSize.Width);
                var r = TabRect();
                PlaceRect(r.Left, r.Top, r.Width, r.Height);
                UpdateGlassRegion();
            }, DispatcherPriority.Loaded);
        });
    }

    /// <summary>Where the tab sits: against the edge, centered on the collapsed widget's place.</summary>
    Rect TabRect()
    {
        var wa = GetWorkArea();
        var o = DockedOrigin(_collapsedW, _collapsedH);
        if (_vm.DockTop)
        {
            // lying along the top edge: wide and short
            double x = Math.Clamp(o.X + (_collapsedW - TabH) / 2, wa.Left, wa.Right - TabH);
            return new Rect(x, wa.Top, TabH, TabW);
        }
        double y = Math.Clamp(o.Y + (_collapsedH - TabH) / 2, wa.Top, wa.Bottom - TabH);
        return _vm.DockRight ? new Rect(wa.Right - TabW, y, TabW, TabH) : new Rect(wa.Left, y, TabW, TabH);
    }

    /// <summary>Grip in, content out while hiding; the other way round while showing.</summary>
    void FadeTab(bool show)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Animate(Handle, OpacityProperty, Handle.Opacity, show ? 1 : 0, show ? 220 : 90, ease, show ? 60 : 0);
        Animate(BodyClip, OpacityProperty, BodyClip.Opacity, show ? 0 : 1, show ? 120 : 200, ease, show ? 0 : 60);
    }

    [StructLayout(LayoutKind.Sequential)] struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint p);

    /// <summary>
    /// Is the mouse on the widget, or in the gap between the glass and the screen edge?
    /// Card.IsMouseOver alone misses that gap: with the mouse parked against the edge it would fold,
    /// the sliver would land under the mouse and unfold it again, over and over.
    /// </summary>
    bool PointerNear()
    {
        if (Card.IsMouseOver) return true;
        if (!GetCursorPos(out var c) || ActualWidth <= 0) return false;
        var pt = new Point(c.X, c.Y);
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            pt = target.TransformFromDevice.Transform(pt);
        var wa = GetWorkArea();
        if (_vm.DockTop)
            return pt.X >= Left - 2 && pt.X <= Left + ActualWidth + 2 && pt.Y >= wa.Top - 1 && pt.Y <= Top + ActualHeight + 2;
        if (pt.Y < Top - 2 || pt.Y > Top + ActualHeight + 2) return false;
        return _vm.DockRight
            ? pt.X >= Left - 2 && pt.X <= wa.Right + 1
            : pt.X <= Left + ActualWidth + 2 && pt.X >= wa.Left - 1;
    }

    void Reveal(Action? then)
    {
        _revealTimer.Stop();
        if (!_hidden) { then?.Invoke(); return; }
        _hidden = false;

        // where the collapsed widget belongs, measured now (the content may have changed while hidden)
        Card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double w = Math.Ceiling(Card.DesiredSize.Width), h = Math.Ceiling(Card.DesiredSize.Height);
        _foldBodyW = Body.DesiredSize.Width;
        _collapsedH = h; _collapsedW = w;
        var o = DockedOrigin(w, h);
        double left = o.X, top = o.Y;
        var from = new Rect(Left, Top, ActualWidth, ActualHeight);

        FadeTab(show: false);
        Fold(from, new Rect(left, top, w, h), 220, hiding: false, () =>
        {
            Body.Margin = new Thickness(0);
            Body.HorizontalAlignment = HorizontalAlignment.Stretch;
            SizeToContent = SizeToContent.WidthAndHeight;
            Reanchor();
            UpdateGlassRegion();
            then?.Invoke();
            ScheduleHide(); // folds again once the mouse is really gone, even if it never touched the glass
        });
    }

    void Fold(Rect from, Rect to, double ms, bool hiding, Action done)
    {
        if (_sliding) CompositionTarget.Rendering -= FoldFrame;
        _foldFrom = from; _foldTo = to; _foldMs = ms; _foldIn = hiding; _foldDone = done;
        _foldStart = TimeSpan.MinValue;
        _sliding = true;
        CompositionTarget.Rendering += FoldFrame;
    }

    void FoldFrame(object? sender, EventArgs e)
    {
        var now = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        if (_foldStart == TimeSpan.MinValue) _foldStart = now;
        double p = Math.Clamp((now - _foldStart).TotalMilliseconds / _foldMs, 0, 1);
        // cubic ease-out both ways: it starts moving at once, so folding away feels instant
        double t = 1 - Math.Pow(1 - p, 3);

        double l = Lerp(_foldFrom.Left, _foldTo.Left, t), r = Lerp(_foldFrom.Right, _foldTo.Right, t);
        double top = Lerp(_foldFrom.Top, _foldTo.Top, t), h = Lerp(_foldFrom.Height, _foldTo.Height, t);
        PlaceRect(l, top, Math.Max(1, r - l), h);

        // Docked right, the content rides on the glass's left edge and slides out to the right;
        // docked left, it rides on the right edge and slides out to the left.
        if (!_vm.DockRight && !_vm.DockTop)
        {
            double inner = (r - l) - Card.Padding.Left - Card.Padding.Right;
            Body.Margin = new Thickness(Math.Min(0, inner - _foldBodyW), 0, 0, 0);
        }
        else Body.Margin = new Thickness(0);

        if (p >= 1)
        {
            CompositionTarget.Rendering -= FoldFrame;
            _sliding = false;
            var done = _foldDone;
            _foldDone = null;
            done?.Invoke();
        }
    }

    static double Lerp(double a, double b, double t) => a + (b - a) * t;

    /// <summary>One move-and-resize per frame, in device pixels, so the edge against the screen never wobbles.</summary>
    void PlaceRect(double left, double top, double w, double h)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        int x = (int)Math.Round(left * dpi.DpiScaleX), y = (int)Math.Round(top * dpi.DpiScaleY);
        int right = (int)Math.Round((left + w) * dpi.DpiScaleX), bottom = (int)Math.Round((top + h) * dpi.DpiScaleY);
        SetWindowPos(hwnd, IntPtr.Zero, x, y, right - x, bottom - y, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

}
