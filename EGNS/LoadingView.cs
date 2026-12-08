using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace EGNS
{
    internal sealed class LoadingView : Control
    {
        private readonly Timer timer = new Timer
        {
            Interval = 30
        };
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Font title = new Font("Tahoma", 18F, FontStyle.Bold);
        private readonly Font label = new Font("Tahoma", 9F);
        private readonly string module;

        internal LoadingView(string module)
        {
            this.module = module;
            Dock = DockStyle.Fill;
            BackColor = Color.FromArgb(11, 12, 25);
            ForeColor = Color.White;
            Text = "Preparing workspace…";
            AccessibleName = module + " loading";
            AccessibleRole = AccessibleRole.StatusBar;
            TabStop = false;
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            timer.Tick += Tick;
            timer.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Stop();
                timer.Tick -= Tick;
                timer.Dispose();
                title.Dispose();
                label.Dispose();
            }

            base.Dispose(disposing);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        private void Tick(object sender, EventArgs e)
        {
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = DeviceDpi / 96F;
            float cx = ClientSize.Width / 2F;
            float cy = ClientSize.Height / 2F;
            float size = 30F * scale;
            RectangleF ring = new RectangleF(cx - size / 2F, cy - 61F * scale, size, size);
            using (Pen track = new Pen(Color.FromArgb(34, 36, 59), 3F * scale))
            using (Pen accent = new Pen(Color.FromArgb(111, 118, 184), 3F * scale))
            using (Brush white = new SolidBrush(ForeColor))
            using (Brush muted = new SolidBrush(Color.FromArgb(166, 169, 193)))
            using (StringFormat format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter
            })
            {
                accent.StartCap = LineCap.Round;
                accent.EndCap = LineCap.Round;
                g.DrawEllipse(track, ring);
                g.DrawArc(accent, ring, (clock.ElapsedMilliseconds % 1200) * 0.3F - 90F, 95F);
                g.DrawString("EGNS / " + module, title, white, new RectangleF(12, cy - 10F * scale, Math.Max(1, Width - 24), 36F * scale), format);
                g.DrawString(Text, label, muted, new RectangleF(12, cy + 31F * scale, Math.Max(1, Width - 24), 32F * scale), format);
            }
        }
    }
}
