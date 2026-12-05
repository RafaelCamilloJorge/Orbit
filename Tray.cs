using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace TokenGauge;

static class TrayIcon
{
    public static Icon Create()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var track = new Pen(Color.FromArgb(80, 255, 255, 255), 4);
            g.DrawEllipse(track, 4, 4, 24, 24);
            using var a = new Pen(Color.FromArgb(217, 119, 87), 4) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(a, 4, 4, 24, 24, -90, 170);
            using var b = new Pen(Color.FromArgb(16, 163, 127), 4) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(b, 4, 4, 24, 24, 110, 110);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}

sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    static readonly Color Fg = Color.FromArgb(236, 236, 242);

    public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Fg : Color.FromArgb(120, 120, 130);
        base.OnRenderItemText(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = e.ImageRectangle;
        using var pen = new Pen(Fg, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, new[]
        {
            new PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f),
            new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f),
            new PointF(r.Left + r.Width * 0.80f, r.Top + r.Height * 0.30f),
        });
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        static readonly Color Bg = Color.FromArgb(26, 26, 32);
        static readonly Color Hover = Color.FromArgb(48, 48, 58);
        static readonly Color Line = Color.FromArgb(58, 58, 68);

        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Line;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Bg;
        public override Color CheckBackground => Bg;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
    }
}
