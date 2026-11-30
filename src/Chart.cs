using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Round
{
    internal static class Style
    {
        internal static bool Dark;
        internal static readonly Color Header = Color.FromArgb(28, 44, 65), Accent = Color.FromArgb(21, 95, 170);
        internal static Color Canvas { get { return Dark ? Color.FromArgb(17, 24, 34) : Color.FromArgb(242, 245, 248); } }
        internal static Color Surface { get { return Dark ? Color.FromArgb(29, 40, 54) : Color.White; } }
        internal static Color Ink { get { return Dark ? Color.FromArgb(236, 241, 247) : Header; } }
        internal static Color Muted { get { return Dark ? Color.FromArgb(177, 194, 210) : Color.FromArgb(80, 99, 117); } }
        internal static Color ButtonFace { get { return Dark ? Color.FromArgb(48, 65, 84) : Color.FromArgb(231, 238, 244); } }
        internal static readonly Color[] Colors = {
            Color.FromArgb(32, 106, 178), Color.FromArgb(24, 147, 143), Color.FromArgb(222, 150, 57),
            Color.FromArgb(128, 100, 170), Color.FromArgb(202, 103, 91), Color.FromArgb(105, 146, 70),
            Color.FromArgb(92, 149, 188), Color.FromArgb(163, 111, 140) };
        internal static readonly Color Rest = Color.FromArgb(177, 189, 201), Unknown = Color.FromArgb(112, 124, 139);
        internal static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");
        private static readonly Dictionary<KeyValuePair<float, bool>, Font> fonts = new Dictionary<KeyValuePair<float, bool>, Font>();
        // I font sono condivisi e restano validi per tutta la durata del processo: non vanno rilasciati da chi li usa.
        internal static Font Font(float size, bool bold)
        {
            var key = new KeyValuePair<float, bool>(size, bold);
            Font font;
            if (!fonts.TryGetValue(key, out font))
                fonts[key] = font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point);
            return font;
        }
        internal static string Num(long value) { return value.ToString("N0", Italian); }
        internal static string Size(long value)
        {
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" };
            double n = value;
            int unit = 0;
            while (n >= 1024 && unit < units.Length - 1) { n /= 1024; unit++; }
            return n.ToString(unit == 0 ? "N0" : "0.##", Italian) + " " + units[unit];
        }
        internal static string Percent(long n, long total)
        {
            double p = total == 0 ? 0 : 100.0 * n / total;
            return p > 0 && p < 0.1 ? "<0,1%" : p.ToString("0.#", Italian) + "%";
        }
    }

    internal sealed class Slice
    {
        internal Entry Item;
        internal string Label;
        internal Entry Source;
        internal long Bytes;
        internal Color Color;
        internal Slice(string label, long bytes, Color color, Entry item)
        { Label = label; Bytes = bytes; Color = color; Item = item; }
    }

    internal sealed class Ring : Control
    {
        private List<Slice> parts = new List<Slice>();
        private long total;
        internal long CenterBytes;
        internal string Caption = "occupati";
        internal Action<Slice> Choose;
        internal Func<Entry, string> Describe;
        private readonly Dictionary<Entry, int> indices = new Dictionary<Entry, int>();
        private RectangleF circle;
        private int hover = -1;
        private double rangeStart, rangeLength = 1;
        private readonly ToolTip hint = new ToolTip();
        private struct Arc
        {
            internal double Sweep;
            internal Color Color;
        }
        private Arc[] to = new Arc[0];
        private double[] glow = new double[0];
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Timer frames = new Timer { Interval = 16 };
        private readonly Font numberFont = Style.Font(19, true), compactFont = Style.Font(13, true), captionFont = Style.Font(9, false);
        private double lastFrame;
        private bool scanning, motion;

        [DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
        private static bool MotionAllowed()
        {
            int enabled;
            return !SystemParametersInfo(0x1042, 0, out enabled, 0) || enabled != 0; // SPI_GETCLIENTAREAANIMATION
        }
        internal Ring()
        {
            DoubleBuffered = true; ResizeRedraw = true; BackColor = Color.White; AccessibleName = "Diagramma dello spazio";
            frames.Tick += delegate { Advance(); };
        }
        private static Color Mix(Color a, Color b, double amount)
        {
            return Color.FromArgb((int)Math.Round(a.R + (b.R - a.R) * amount),
                (int)Math.Round(a.G + (b.G - a.G) * amount), (int)Math.Round(a.B + (b.B - a.B) * amount));
        }
        internal void SetData(List<Slice> next, long bytes)
        {
            long visualTotal = 0;
            foreach (Slice slice in next) visualTotal += Math.Max(1, slice.Bytes);
            indices.Clear();
            to = new Arc[next.Count];
            glow = new double[next.Count];
            for (int i = 0; i < next.Count; i++)
            {
                Slice slice = next[i];
                indices[slice.Source] = i;
                to[i] = new Arc { Sweep = Math.Max(1, slice.Bytes) * 360.0 / visualTotal, Color = slice.Color };
            }
            parts = next; total = bytes;
            hover = -1; Cursor = Cursors.Default; hint.SetToolTip(this, null);
            motion = MotionAllowed();
            Invalidate();
        }
        internal void SetScanning(bool value)
        {
            if (value) SetHover(-1);
            scanning = value; motion = MotionAllowed();
            if (scanning && motion) frames.Start();
            Invalidate();
        }
        private void Advance()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            double step = motion ? 1 - Math.Exp(-(now - lastFrame) / 50.0) : 1;
            bool active = scanning && motion;
            for (int i = 0; i < glow.Length; i++)
            {
                double target = hover < 0 ? 0 : i == hover ? 1 : -1;
                glow[i] += (target - glow[i]) * step;
                if (Math.Abs(target - glow[i]) < .01) glow[i] = target;
                else active = true;
            }
            lastFrame = now;
            if (!active) frames.Stop();
            Invalidate();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float d = Math.Min(Width - 30, Height - 14);
            if (d < 20) return;
            d = Math.Min(d, 680);
            circle = new RectangleF((Width - d) / 2, (Height - d) / 2, d, d);
            using (var empty = new SolidBrush(Style.Canvas)) g.FillEllipse(empty, circle);
            double angle = -90;
            for (int i = 0; i < to.Length; i++)
            {
                Arc arc = to[i];
                double sweep = arc.Sweep;
                if (to.Length <= 2048 || sweep * d >= 8 || i == hover)
                {
                    double light = glow[i];
                    bool partial = i == hover && rangeLength < 1;
                    Color c = partial ? Mix(arc.Color, Color.Black, .65 * Math.Abs(light)) : Shade(arc.Color, light);
                    using (var brush = new SolidBrush(c))
                        if (sweep >= 359.99999) g.FillEllipse(brush, circle);
                        else g.FillPie(brush, circle.X, circle.Y, d, d, (float)angle, (float)sweep);
                    if (partial)
                    {
                        using (var brush = new SolidBrush(Shade(arc.Color, light)))
                            g.FillPie(brush, circle.X, circle.Y, d, d, (float)(angle + sweep * rangeStart), (float)(sweep * rangeLength));
                    }
                    // Un punto sul bordo rende individuabili anche le quote inferiori a un pixel.
                    if (i == hover && sweep * rangeLength < 1 && light > 0)
                    {
                        double radians = (angle + sweep * (rangeStart + rangeLength / 2)) * Math.PI / 180;
                        float x = circle.X + d / 2 + (float)Math.Cos(radians) * (d / 2 + 3);
                        float y = circle.Y + d / 2 + (float)Math.Sin(radians) * (d / 2 + 3);
                        using (var marker = new SolidBrush(Shade(arc.Color, light))) g.FillEllipse(marker, x - 2, y - 2, 4, 4);
                    }
                }
                angle += sweep;
            }
            float rim = d * .13f;
            var inner = RectangleF.Inflate(circle, -rim, -rim);
            using (var middle = new SolidBrush(BackColor)) g.FillEllipse(middle, inner);
            if (scanning)
            {
                var track = RectangleF.Inflate(circle, 4, 4);
                using (var pen = new Pen(Color.FromArgb(24, 147, 143), 2.5f))
                {
                    pen.StartCap = pen.EndCap = LineCap.Round;
                    float start = motion ? (float)(clock.Elapsed.TotalMilliseconds * .23 % 360) : -90;
                    g.DrawArc(pen, track, start, 65);
                }
            }
            using (var ink = new SolidBrush(Style.Ink))
            using (var muted = new SolidBrush(Style.Muted))
            using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                float x = circle.X + d/2, y = circle.Y + d/2;
                g.DrawString(Style.Size(CenterBytes), d < 200 ? compactFont : numberFont, ink, x, Caption.Length == 0 ? y : y - 9, center);
                g.DrawString(Caption, captionFont, muted, x, y + 16, center);
            }
        }
        private int Hit(Point p)
        {
            if (parts.Count == 0 || circle.Width <= 0) return -1;
            double x = (p.X - circle.X) / circle.Width - .5, y = (p.Y - circle.Y) / circle.Height - .5;
            double r = Math.Sqrt(x*x + y*y);
            if (r < .37 || r > .5) return -1;
            double angle = (Math.Atan2(y,x) * 180 / Math.PI + 450) % 360, end = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                end += to[i].Sweep;
                if (angle < end) return i;
            }
            return -1;
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            SetHover(Hit(e.Location));
        }
        private static Color Shade(Color color, double light)
        {
            return light >= 0 ? Mix(color, Color.White, .40 * light) : Mix(color, Color.Black, -.66 * light);
        }
        internal void Highlight(Entry item)
        {
            int index;
            SetHover(item != null && indices.TryGetValue(item, out index) ? index : -1);
        }
        private void SetHover(int i, double start = 0, double length = 1)
        {
            if (i == hover && rangeStart == start && rangeLength == length) return;
            hover = i;
            rangeStart = start; rangeLength = length;
            hint.SetToolTip(this, i < 0 ? null : parts[i].Label + "   " + Style.Num(parts[i].Bytes) + " B  ·  " + Style.Percent(parts[i].Bytes, total) + Environment.NewLine + (Describe == null ? null : Describe(parts[i].Source)));
            Cursor = i >= 0 && parts[i].Item != null ? Cursors.Hand : Cursors.Default;
            if (!frames.Enabled) lastFrame = clock.Elapsed.TotalMilliseconds;
            frames.Start();
        }
        protected override void OnMouseLeave(EventArgs e) { SetHover(-1); base.OnMouseLeave(e); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            int i = Hit(e.Location);
            if (e.Button == MouseButtons.Left && i >= 0 && Choose != null) Choose(parts[i]);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { frames.Dispose(); hint.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
