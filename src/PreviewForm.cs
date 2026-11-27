using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Vide
{
    /// <summary>
    /// Live mirror of the invisible virtual monitor, so you can see exactly what viewers see.
    /// With "Click-through" on, clicks and scrolling in the mirror are sent to the virtual screen.
    /// </summary>
    internal sealed class PreviewForm : Form
    {
        readonly Timer timer = new Timer();
        readonly CanvasPanel canvas = new CanvasPanel();
        readonly CheckBox clickThrough = new CheckBox();
        readonly Label info = new Label();
        Bitmap frame;
        Rectangle source; // virtual monitor bounds in desktop (physical pixel) coordinates

        sealed class CanvasPanel : Panel
        {
            public CanvasPanel()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
                // Every click raises MouseClick, so two quick clicks become a real double-click on the target.
                SetStyle(ControlStyles.StandardDoubleClick, false);
            }
        }

        public PreviewForm()
        {
            Text = "Vide - virtual screen preview";
            Icon = MainForm.AppIcon;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(800, 480);
            MinimumSize = new Size(320, 220);
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(24, 24, 24);

            var bar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                Padding = new Padding(6, 4, 6, 4),
                BackColor = Color.FromArgb(40, 40, 40),
                WrapContents = false
            };
            clickThrough.Text = "Click-through (clicks && scroll go to the virtual screen)";
            clickThrough.ForeColor = Color.White;
            clickThrough.AutoSize = true;
            clickThrough.Checked = true;
            info.ForeColor = Color.Silver;
            info.AutoSize = true;
            info.Margin = new Padding(16, 4, 0, 0);
            bar.Controls.Add(clickThrough);
            bar.Controls.Add(info);

            canvas.Dock = DockStyle.Fill;
            canvas.BackColor = Color.Black;
            canvas.Paint += OnCanvasPaint;
            canvas.MouseClick += OnCanvasClick;
            canvas.MouseWheel += OnCanvasWheel;
            canvas.MouseEnter += delegate { canvas.Focus(); };

            Controls.Add(canvas);
            Controls.Add(bar);

            timer.Interval = 66; // ~15 fps is plenty for a mirror and cheap on CPU
            timer.Tick += delegate { CaptureFrame(); };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // Open on the real screen, bottom-right, never on the virtual one.
            var virt = Displays.FindVirtualScreen();
            Screen home = Screen.PrimaryScreen;
            if (virt != null && home.DeviceName == virt.DeviceName)
                foreach (var s in Screen.AllScreens) if (s.DeviceName != virt.DeviceName) { home = s; break; }
            var wa = home.WorkingArea;
            int w = Math.Min(Width, wa.Width / 2), h = Math.Min(Height, wa.Height / 2);
            Bounds = new Rectangle(wa.Right - w - 16, wa.Bottom - h - 16, w, h);
            timer.Start();
            CaptureFrame();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            if (frame != null) frame.Dispose();
            base.OnFormClosed(e);
        }

        void CaptureFrame()
        {
            var virt = Displays.FindVirtualScreen();
            if (virt == null)
            {
                source = Rectangle.Empty;
                info.Text = "Virtual monitor is not part of the desktop - choose Extend.";
                canvas.Invalidate();
                return;
            }
            source = virt.Bounds;
            info.Text = virt.DeviceName.Replace(@"\\.\", "") + "  " + source.Width + " x " + source.Height + "  - this is what viewers see";

            if (frame == null || frame.Width != source.Width || frame.Height != source.Height)
            {
                if (frame != null) frame.Dispose();
                frame = new Bitmap(source.Width, source.Height);
            }

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
                using (var g = Graphics.FromImage(frame))
                {
                    IntPtr dst = g.GetHdc();
                    try
                    {
                        Native.BitBlt(dst, 0, 0, source.Width, source.Height, screenDc, source.X, source.Y, Native.SRCCOPY | Native.CAPTUREBLT);
                        DrawCursor(dst);
                    }
                    finally { g.ReleaseHdc(dst); }
                }
            }
            finally { Native.ReleaseDC(IntPtr.Zero, screenDc); }
            canvas.Invalidate();
        }

        void DrawCursor(IntPtr hdc)
        {
            var ci = new Native.CURSORINFO();
            ci.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.CURSORINFO));
            if (!Native.GetCursorInfo(ref ci) || (ci.flags & Native.CURSOR_SHOWING) == 0) return;
            if (!source.Contains(ci.ptScreenPos.X, ci.ptScreenPos.Y)) return;
            Native.ICONINFO ii;
            int hx = 0, hy = 0;
            if (Native.GetIconInfo(ci.hCursor, out ii))
            {
                hx = ii.xHotspot; hy = ii.yHotspot;
                if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
                if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
            }
            Native.DrawIcon(hdc, ci.ptScreenPos.X - source.X - hx, ci.ptScreenPos.Y - source.Y - hy, ci.hCursor);
        }

        /// <summary>Where the frame is drawn inside the canvas (letterboxed, aspect preserved).</summary>
        Rectangle ImageRect()
        {
            if (source.IsEmpty) return Rectangle.Empty;
            var c = canvas.ClientSize;
            double scale = Math.Min((double)c.Width / source.Width, (double)c.Height / source.Height);
            int w = (int)(source.Width * scale), h = (int)(source.Height * scale);
            return new Rectangle((c.Width - w) / 2, (c.Height - h) / 2, w, h);
        }

        void OnCanvasPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.Clear(Color.Black);
            if (frame == null || source.IsEmpty)
            {
                TextRenderer.DrawText(e.Graphics, "No virtual screen to show yet.", Font, canvas.ClientRectangle, Color.Gray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            var r = ImageRect();
            e.Graphics.DrawImage(frame, r);
            using (var pen = new Pen(Color.FromArgb(220, 60, 60), 2)) e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        }

        bool MapToVirtual(Point p, out Point target)
        {
            target = Point.Empty;
            var r = ImageRect();
            if (r.IsEmpty || !r.Contains(p)) return false;
            target = new Point(
                source.X + (int)((p.X - r.X) * (double)source.Width / r.Width),
                source.Y + (int)((p.Y - r.Y) * (double)source.Height / r.Height));
            return true;
        }

        void OnCanvasClick(object sender, MouseEventArgs e)
        {
            Point t;
            if (!clickThrough.Checked || !MapToVirtual(e.Location, out t)) return;
            int down, up;
            if (e.Button == MouseButtons.Right) { down = Native.MOUSEEVENTF_RIGHTDOWN; up = Native.MOUSEEVENTF_RIGHTUP; }
            else if (e.Button == MouseButtons.Middle) { down = Native.MOUSEEVENTF_MIDDLEDOWN; up = Native.MOUSEEVENTF_MIDDLEUP; }
            else { down = Native.MOUSEEVENTF_LEFTDOWN; up = Native.MOUSEEVENTF_LEFTUP; }
            SendAt(t, down, 0);
            SendAt(t, up, 0);
            CaptureFrame();
        }

        void OnCanvasWheel(object sender, MouseEventArgs e)
        {
            Point t;
            if (!clickThrough.Checked || !MapToVirtual(e.Location, out t)) return;
            SendAt(t, Native.MOUSEEVENTF_WHEEL, e.Delta);
        }

        /// <summary>Jumps the pointer to the virtual screen, performs the action there, and brings it straight back.</summary>
        static void SendAt(Point target, int flags, int data)
        {
            // Everything goes through the same input queue (absolute moves + button), so the click
            // is guaranteed to land on the target before the pointer returns.
            Native.POINT back;
            Native.GetCursorPos(out back);
            Native.mouse_event(MoveFlags | flags, AbsX(target.X), AbsY(target.Y), data, IntPtr.Zero);
            Native.mouse_event(MoveFlags, AbsX(back.X), AbsY(back.Y), 0, IntPtr.Zero);
        }

        const int MoveFlags = 0x0001 /*MOVE*/ | 0x8000 /*ABSOLUTE*/ | 0x4000 /*VIRTUALDESK*/;

        static int AbsX(int x)
        {
            var vs = SystemInformation.VirtualScreen;
            return (int)Math.Round((x - vs.Left) * 65535.0 / Math.Max(1, vs.Width - 1));
        }

        static int AbsY(int y)
        {
            var vs = SystemInformation.VirtualScreen;
            return (int)Math.Round((y - vs.Top) * 65535.0 / Math.Max(1, vs.Height - 1));
        }
    }
}
