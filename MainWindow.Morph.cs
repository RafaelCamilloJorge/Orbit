using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TokenGauge;

/// <summary>
/// Opening and closing: instead of jumping to the new size, the glass grows (or retracts) from the docked
/// edge on a spring, frame by frame, and the content is revealed as it goes. The window is moved and
/// resized in one call per frame so the docked edge stays perfectly still.
///
/// Also the sections: their order comes from config.json, and the first one on screen has no divider.
/// </summary>
public partial class MainWindow
{
    // spring state (DIPs): current size, velocity, target
    bool _morphing;
    double _mw, _mh, _vw, _vh, _tw, _th;
    double _chromeW, _bodyW;
    double _zeta = 0.8, _omega = 11;
    TimeSpan _lastFrame;

    FrameworkElement[] AllSections => new FrameworkElement[] { SecLimits, SecDev, SecBatteries, SecAgenda, SecHome };

    // ── sections ────────────────────────────────────────────────────────────

    void SetupSections()
    {
        var dpd = DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(UIElement));
        foreach (var s in AllSections) dpd.AddValueChanged(s, (_, _) => UpdateSectionChrome());
    }

    void ApplySectionOrder()
    {
        var byKey = AllSections.ToDictionary(s => (string)s.Tag);
        var order = _cfg.SectionOrder();
        var current = Body.Children.OfType<FrameworkElement>().Where(byKey.ContainsValue).Select(s => (string)s.Tag);
        if (!current.SequenceEqual(order))
        {
            foreach (var s in byKey.Values) Body.Children.Remove(s);
            int at = Body.Children.IndexOf(HeaderRow) + 1;
            foreach (var key in order) Body.Children.Insert(at++, byKey[key]);
        }
        UpdateSectionChrome();
    }

    /// <summary>The first section on screen gets no divider above it (and less space when expanded).</summary>
    void UpdateSectionChrome()
    {
        bool first = true;
        foreach (UIElement child in Body.Children)
        {
            if (child is not StackPanel sec || !AllSections.Contains(sec) || sec.Children.Count == 0) continue;
            bool shown = sec.Visibility == Visibility.Visible;
            if (sec.Children[0] is ContentControl header) header.Tag = first && shown ? "first" : null;
            if (shown) first = false;
        }
    }

    // ── open / close ────────────────────────────────────────────────────────

    void OnExpandedChanged()
    {
        ApplyFlow(); // at the top: a row when closed, the usual column when open
        // folded at the edge ("esconder na borda"): nothing to animate, the reveal measures the new size
        if (_hidden) return;
        bool opening = _vm.IsExpanded;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (_opts.SnapshotPath != null || hwnd == IntPtr.Zero || !IsLoaded || ActualWidth <= 0)
        {
            PlayGlass(opening);
            return;
        }

        // The bindings have already switched the content; layout hasn't run yet, so this is still the old size.
        double oldW = ActualWidth, oldH = ActualHeight;
        double chromeW = oldW - Card.ActualWidth, chromeH = oldH - Card.ActualHeight;

        // Keep the content glued to the docked edge and the top while the glass is smaller than it.
        Body.HorizontalAlignment = HorizontalAlignment.Left;
        Body.VerticalAlignment = VerticalAlignment.Top;
        _chromeW = chromeW + Card.Padding.Left + Card.Padding.Right;

        if (!_morphing)
        {
            // freeze the window at its current size before layout can snap it to the new content
            _mw = oldW; _mh = oldH; _vw = 0; _vh = 0;
            _tw = oldW; _th = oldH;
            SizeToContent = SizeToContent.Manual;
            Width = oldW; Height = oldH;
            _lastFrame = TimeSpan.Zero;
            _morphing = true;
            CompositionTarget.Rendering += MorphFrame;
        }

        // Opening: a soft spring that overshoots a hair, like a drop spreading. Closing: quicker, no bounce.
        (_zeta, _omega) = opening ? (0.78, 10.5) : (1.0, 14.0);

        // IsCollapsed and friends are raised right after IsExpanded: measure once all of them have switched.
        Dispatcher.BeginInvoke(() =>
        {
            Body.Margin = new Thickness(0);
            Card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _tw = Math.Ceiling(Card.DesiredSize.Width + chromeW);
            _th = Math.Ceiling(Card.DesiredSize.Height + chromeH);
            _bodyW = Body.DesiredSize.Width;
            PinBody();
            PlayGlass(_vm.IsExpanded);
        }, System.Windows.Threading.DispatcherPriority.Send);
    }

    void MorphFrame(object? sender, EventArgs e)
    {
        var now = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        if (_lastFrame == TimeSpan.Zero) { _lastFrame = now; return; }
        double dt = (now - _lastFrame).TotalSeconds;
        if (dt <= 0) return; // Rendering can fire more than once per frame
        _lastFrame = now;
        dt = Math.Min(dt, 1 / 30.0);

        // damped spring, a few small steps per frame so it stays stable
        const int steps = 4;
        double h = dt / steps, k = _omega * _omega, c = 2 * _zeta * _omega;
        for (int i = 0; i < steps; i++)
        {
            _vw += (-k * (_mw - _tw) - c * _vw) * h; _mw += _vw * h;
            _vh += (-k * (_mh - _th) - c * _vh) * h; _mh += _vh * h;
        }

        bool done = Math.Abs(_mw - _tw) < 0.4 && Math.Abs(_mh - _th) < 0.4 && Math.Abs(_vw) < 6 && Math.Abs(_vh) < 6;
        if (done) { _mw = _tw; _mh = _th; }
        PlaceWindow(Math.Max(40, _mw), Math.Max(40, _mh));
        PinBody();
        if (done) EndMorph();
    }

    /// <summary>Docked right, the content's right edge follows the glass's right edge (the left part is
    /// what's hidden while it grows). A negative left margin does that exactly, every frame.</summary>
    void PinBody()
    {
        double inner = Math.Max(0, _mw) - _chromeW;
        // at the top the glass grows from its center, so the content stays centered on it
        if (_vm.DockTop) { Body.Margin = new Thickness(Math.Min(0, (inner - _bodyW) / 2), 0, 0, 0); return; }
        if (!_vm.DockRight) { Body.Margin = new Thickness(0); return; }
        Body.Margin = new Thickness(Math.Min(0, inner - _bodyW), 0, 0, 0);
    }

    void EndMorph()
    {
        if (!_morphing) return;
        CompositionTarget.Rendering -= MorphFrame;
        _morphing = false;
        Body.Margin = new Thickness(0);
        Body.HorizontalAlignment = HorizontalAlignment.Stretch;
        SizeToContent = SizeToContent.WidthAndHeight;
        Reanchor();
        UpdateGlassRegion();
    }

    /// <summary>Moves and resizes in one go, docked edge fixed (a separate Left and Width would make it wobble).</summary>
    void PlaceWindow(double w, double h)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var o = DockedOrigin(w, h);
        double left = o.X, top = o.Y;

        var dpi = VisualTreeHelper.GetDpi(this);
        int x = (int)Math.Round(left * dpi.DpiScaleX), y = (int)Math.Round(top * dpi.DpiScaleY);
        // keep the docked edge on an exact pixel: round the far edge, then derive the width from it
        int right = (int)Math.Round((left + w) * dpi.DpiScaleX), bottom = (int)Math.Round((top + h) * dpi.DpiScaleY);
        if (_vm.DockRight && !_vm.DockTop) x = right - (int)Math.Round(w * dpi.DpiScaleX);
        SetWindowPos(hwnd, IntPtr.Zero, x, y, right - x, bottom - y, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
