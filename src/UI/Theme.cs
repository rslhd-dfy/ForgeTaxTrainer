using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ForgeTaxTrainer.UI
{
    internal static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(18, 20, 26);
        public static readonly Color Panel = Color.FromArgb(28, 31, 39);
        public static readonly Color PanelHi = Color.FromArgb(38, 42, 53);
        public static readonly Color Line = Color.FromArgb(52, 57, 70);
        public static readonly Color Text = Color.FromArgb(232, 235, 243);
        public static readonly Color Dim = Color.FromArgb(138, 145, 163);
        public static readonly Color Accent = Color.FromArgb(255, 122, 69);
        public static readonly Color AccentDim = Color.FromArgb(120, 62, 36);
        public static readonly Color Ok = Color.FromArgb(86, 204, 140);
        public static readonly Color Warn = Color.FromArgb(240, 186, 86);
        public static readonly Color Bad = Color.FromArgb(226, 92, 92);

        public static readonly Font TitleFont = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
        public static readonly Font Font = new Font("Microsoft YaHei UI", 9f);
        public static readonly Font SmallFont = new Font("Microsoft YaHei UI", 8f);
        public static readonly Font MonoFont = new Font("Consolas", 8.5f);

        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = Math.Max(1, radius * 2);
            if (radius <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d - 1, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d - 1, r.Bottom - d - 1, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d - 1, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Rectangle r, int radius, Color c)
        {
            using (var path = RoundRect(r, radius))
            using (var b = new SolidBrush(c))
                g.FillPath(b, path);
        }

        public static void DrawRound(Graphics g, Rectangle r, int radius, Color c, float w = 1f)
        {
            using (var path = RoundRect(r, radius))
            using (var p = new Pen(c, w))
                g.DrawPath(p, path);
        }

        public static void DrawText(Graphics g, string s, Font f, Color c, Rectangle r,
            ContentAlignment align = ContentAlignment.MiddleLeft, bool ellipsis = false)
        {
            var sf = new StringFormat
            {
                Alignment = align == ContentAlignment.MiddleCenter || align == ContentAlignment.TopCenter || align == ContentAlignment.BottomCenter
                    ? StringAlignment.Center
                    : (align == ContentAlignment.MiddleRight || align == ContentAlignment.TopRight || align == ContentAlignment.BottomRight ? StringAlignment.Far : StringAlignment.Near),
                LineAlignment = align == ContentAlignment.TopLeft || align == ContentAlignment.TopCenter || align == ContentAlignment.TopRight
                    ? StringAlignment.Near
                    : (align == ContentAlignment.BottomLeft || align == ContentAlignment.BottomCenter || align == ContentAlignment.BottomRight ? StringAlignment.Far : StringAlignment.Center),
                Trimming = ellipsis ? StringTrimming.EllipsisCharacter : StringTrimming.None,
                FormatFlags = ellipsis ? StringFormatFlags.NoWrap : 0
            };
            using (var b = new SolidBrush(c))
                g.DrawString(s, f, b, r, sf);
            sf.Dispose();
        }
    }
}
