using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ForgeTaxTrainer.UI
{
    /// <summary>Rounded flat button.</summary>
    internal sealed class UiButton : Control
    {
        private bool _hover, _down;
        public bool Accent;
        public event EventHandler Clicked;

        public UiButton(string text, bool accent = false)
        {
            Text = text; Accent = accent;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Font = Theme.Font;
            Height = 30;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            _down = false; Invalidate();
            if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) Clicked?.Invoke(this, EventArgs.Empty);
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color bg = Accent
                ? (_down ? Color.FromArgb(200, 88, 45) : (_hover ? Color.FromArgb(255, 138, 88) : Theme.Accent))
                : (_down ? Color.FromArgb(48, 54, 68) : (_hover ? Color.FromArgb(42, 47, 59) : Theme.PanelHi));
            if (!Enabled) bg = Theme.Panel;
            Theme.FillRound(g, r, 6, bg);
            Theme.DrawRound(g, r, 6, Accent ? Color.FromArgb(180, 92, 52) : Theme.Line);
            Theme.DrawText(g, Text, Font, Enabled ? (Accent ? Color.White : Theme.Text) : Theme.Dim, r, ContentAlignment.MiddleCenter);
        }
    }

    /// <summary>Horizontal slider with label and value readout.</summary>
    internal sealed class UiSlider : Control
    {
        private bool _drag;
        public double Min, Max, Value;
        public int Decimals = 2;
        public string Suffix = "";
        public event EventHandler ValueChanged;
        public new string Text { get => _label; set { _label = value; Invalidate(); } }
        private string _label = "";

        public UiSlider(double min, double max, double value)
        {
            Min = min; Max = max; Value = value;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Theme.Bg;
            Height = 48;
        }

        private Rectangle TrackRect => new Rectangle(0, Height - 22, Width, 22);

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (TrackRect.Contains(e.Location)) { _drag = true; SetFromMouse(e.X); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_drag) SetFromMouse(e.X);
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) { _drag = false; base.OnMouseUp(e); }
        protected override void OnMouseLeave(EventArgs e) { Invalidate(); base.OnMouseLeave(e); }

        private void SetFromMouse(int x)
        {
            int pad = 8;
            double t = (double)(x - pad) / Math.Max(1, Width - pad * 2);
            t = Math.Max(0, Math.Min(1, t));
            Value = Min + (Max - Min) * t;
            ValueChanged?.Invoke(this, EventArgs.Empty);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.DrawText(g, _label, Theme.Font, Theme.Dim, new Rectangle(0, 0, Width - 70, 20));
            Theme.DrawText(g, FormatValue(), Theme.Font, Theme.Text, new Rectangle(Width - 90, 0, 90, 20), ContentAlignment.MiddleRight);

            int pad = 8;
            var track = new Rectangle(pad, Height - 17, Width - pad * 2, 6);
            Theme.FillRound(g, track, 3, Theme.PanelHi);
            double t = (Max - Min) < 1e-9 ? 0 : (Value - Min) / (Max - Min);
            int fillW = (int)(track.Width * t);
            if (fillW > 2) Theme.FillRound(g, new Rectangle(track.X, track.Y, fillW, track.Height), 3, Theme.Accent);

            int kx = track.X + fillW;
            var knob = new Rectangle(kx - 6, track.Y - 4, 12, 14);
            Theme.FillRound(g, knob, 6, Color.FromArgb(245, 246, 250));
            Theme.DrawRound(g, knob, 6, Theme.AccentDim);
        }

        private string FormatValue()
        {
            string s = Value.ToString("F" + Decimals);
            if (Suffix == "x") s += "x";
            else if (Suffix.Length > 0) s += Suffix;
            return s;
        }
    }

    /// <summary>Label + switch.</summary>
    internal sealed class UiToggle : Control
    {
        public bool Checked;
        public event EventHandler Changed;

        public UiToggle(string text, bool value = false)
        {
            Text = text; Checked = value;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Theme.Bg;
            Height = 28;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Checked = !Checked;
            Changed?.Invoke(this, EventArgs.Empty);
            Invalidate();
            base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.DrawText(g, Text, Theme.Font, Checked ? Theme.Text : Theme.Dim, new Rectangle(0, 0, Width - 50, Height));
            var track = new Rectangle(Width - 44, (Height - 18) / 2, 40, 18);
            Theme.FillRound(g, track, 9, Checked ? Theme.AccentDim : Theme.PanelHi);
            Theme.DrawRound(g, track, 9, Checked ? Theme.Accent : Theme.Line);
            int knobX = Checked ? track.Right - 17 : track.X + 1;
            Theme.FillRound(g, new Rectangle(knobX, track.Y + 2, 14, 14), 7, Checked ? Theme.Accent : Color.FromArgb(150, 155, 170));
        }
    }

    /// <summary>Flat dark text input with a label on the left.</summary>
    internal sealed class UiInput : Control
    {
        private readonly TextBox _box;
        public string Label;
        public int LabelWidth = 112;
        public event EventHandler Submitted;

        public UiInput(string label, int width)
        {
            Label = label;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Theme.Bg;
            _box = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Theme.PanelHi,
                ForeColor = Theme.Text,
                Font = Theme.MonoFont,
                AutoSize = false
            };
            _box.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) Submitted?.Invoke(this, EventArgs.Empty); };
            Controls.Add(_box);
            Height = 30;
            Width = width;
        }

        public string Value
        {
            get => _box?.Text ?? "";
            set { if (_box != null) _box.Text = value; }
        }

        public new string Text { get => _box?.Text ?? ""; set { if (_box != null) _box.Text = value; } }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (_box == null) return;
            _box.SetBounds(LabelWidth + 4, (Height - 20) / 2, Math.Max(20, Width - LabelWidth - 8), 20);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Theme.DrawText(g, Label, Theme.Font, Theme.Dim, new Rectangle(0, 0, LabelWidth, Height));
            var box = new Rectangle(LabelWidth, 2, Width - LabelWidth - 1, Height - 5);
            Theme.FillRound(g, box, 5, Theme.PanelHi);
            Theme.DrawRound(g, box, 5, _box != null && _box.Focused ? Theme.Accent : Theme.Line);
        }
    }
}
