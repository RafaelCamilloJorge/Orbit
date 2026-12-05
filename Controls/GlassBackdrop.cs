using System;
using System.Runtime.InteropServices;

namespace TokenGauge.Controls;

/// <summary>
/// Real see-through glass on Windows: DWM blurs whatever is behind the window (live, as it moves),
/// and the window region clips that blur to the card's rounded shape.
/// WPF then paints a light tint, the lensing rim and the highlights on top.
/// </summary>
public static class GlassBackdrop
{
    enum AccentState
    {
        Disabled = 0,
        BlurBehind = 3,          // light gaussian blur, no noise: closest to a clear lens
        AcrylicBlurBehind = 4,   // heavier frosted blur
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AccentPolicy
    {
        public AccentState AccentState;
        public int AccentFlags;
        public uint GradientColor; // AABBGGRR
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowCompositionAttribData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    const int WCA_ACCENT_POLICY = 19;

    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttribData data);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

    /// <summary>Turns the live blur on or off. Returns false if Windows refused.</summary>
    public static bool SetBlur(IntPtr hwnd, bool on, bool frosted = false)
    {
        if (hwnd == IntPtr.Zero) return false;
        var policy = new AccentPolicy
        {
            AccentState = !on ? AccentState.Disabled : frosted ? AccentState.AcrylicBlurBehind : AccentState.BlurBehind,
            // Acrylic needs a tint with some alpha or it renders black; blur-behind ignores it.
            GradientColor = frosted ? 0x10141414u : 0u,
        };
        int size = Marshal.SizeOf<AccentPolicy>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WindowCompositionAttribData { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DwmBlurBehind
    {
        public int Flags;
        public bool Enable;
        public IntPtr RgnBlur;
        public bool TransitionOnMaximized;
    }

    const int DWM_BB_ENABLE = 1, DWM_BB_BLURREGION = 2;
    [DllImport("dwmapi.dll")] static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref DwmBlurBehind bb);

    /// <summary>Clips the window to a rounded rectangle (device pixels) and limits the DWM blur to the same shape:
    /// the window region alone clips our pixels but not the blur, which would show as a square behind the corners.</summary>
    public static void SetRoundedRegion(IntPtr hwnd, int x, int y, int width, int height, int radius)
    {
        if (hwnd == IntPtr.Zero || width <= 0 || height <= 0) return;

        var blurRgn = CreateRoundRectRgn(x, y, x + width + 1, y + height + 1, radius * 2, radius * 2);
        if (blurRgn != IntPtr.Zero)
        {
            var bb = new DwmBlurBehind { Flags = DWM_BB_ENABLE | DWM_BB_BLURREGION, Enable = true, RgnBlur = blurRgn };
            DwmEnableBlurBehindWindow(hwnd, ref bb);
            DeleteObject(blurRgn); // DWM copies it
        }

        var rgn = CreateRoundRectRgn(x, y, x + width + 1, y + height + 1, radius * 2, radius * 2);
        if (rgn == IntPtr.Zero) return;
        if (SetWindowRgn(hwnd, rgn, true) == 0) DeleteObject(rgn); // on success the system owns the region
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Margins { public int Left, Right, Top, Bottom; }
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins m);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    const int DWMWA_NCRENDERING_POLICY = 2, DWMNCRP_DISABLED = 1;
    const int DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_DONOTROUND = 1;
    const int DWMWA_BORDER_COLOR = 34, DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

    /// <summary>
    /// For a normal (non-layered) WPF window: let DWM compose the client area with alpha, so transparent WPF pixels
    /// show the blur behind. Unlike layered windows, here the window region clips the blur too.
    /// Call with the HwndSource's CompositionTarget.BackgroundColor already set to Transparent.
    /// </summary>
    public static void PrepareTransparentClient(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var m = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref m);
        int v = DWMNCRP_DISABLED;
        DwmSetWindowAttribute(hwnd, DWMWA_NCRENDERING_POLICY, ref v, sizeof(int)); // no system shadow/frame around the popup
        v = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref v, sizeof(int));
        v = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref v, sizeof(int));
    }

    const int DWMWCP_ROUND = 2;

    /// <summary>
    /// Windows 11 ignores the window region for the accent blur, so a custom region leaves a blurred square
    /// behind the rounded corners. DWM's own corner rounding does clip the blur, so in "liquid" mode the window
    /// drops its region and lets DWM round it (fixed ~8 px radius) instead.
    /// </summary>
    public static void UseSystemRounding(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetWindowRgn(hwnd, IntPtr.Zero, true);
        var bb = new DwmBlurBehind { Flags = DWM_BB_ENABLE, Enable = false };
        DwmEnableBlurBehindWindow(hwnd, ref bb);
        int v = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref v, sizeof(int));
    }

    public static void ClearRegion(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) SetWindowRgn(hwnd, IntPtr.Zero, true);
    }
}
