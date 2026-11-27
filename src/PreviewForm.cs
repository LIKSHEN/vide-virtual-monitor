using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Windows.Forms;

namespace Vide
{
    /// <summary>
    /// Live mirror of the invisible virtual monitor, so you can see exactly what viewers see.
    /// With "Click-through" on, clicks and scrolling in the mirror are sent to the virtual screen.
    ///
    /// Frames come from a background thread: GPU Desktop Duplication (only wakes when the screen changes),
    /// falling back to GDI BitBlt. The thread also scales each frame to the preview size, so the UI
    /// thread only draws a ready-made picture and stays responsive.
    /// </summary>
    internal sealed class PreviewForm : Form
    {
        readonly System.Windows.Forms.Timer lookupTimer = new System.Windows.Forms.Timer();
        readonly CanvasPanel canvas = new CanvasPanel();
        readonly CheckBox clickThrough = new CheckBox();
        readonly Label info = new Label();

        // Shared with the capture thread
        readonly object frameLock = new object();
        Bitmap front;                         // latest scaled frame, painted by the UI (guarded by frameLock)
        volatile string sourceDevice;         // e.g. \\.\DISPLAY39, null when no virtual screen
        Rectangle source;                     // virtual monitor bounds (desktop pixels), guarded by frameLock
        Size target;                          // size to scale frames to, guarded by frameLock
        volatile bool running;
        volatile string mode = "";
        int framesComposed;
        Thread captureThread;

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
            canvas.Resize += delegate { UpdateTarget(); };

            Controls.Add(canvas);
            Controls.Add(bar);

            // Looking up the monitor is comparatively slow, so do it once a second, not per frame.
            lookupTimer.Interval = 1000;
            lookupTimer.Tick += delegate { LookupSource(); };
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

            LookupSource();
            running = true;
            captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "Vide preview capture" };
            captureThread.Start();
            lookupTimer.Start();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            lookupTimer.Stop();
            running = false;
            if (captureThread != null) captureThread.Join(1000);
            lock (frameLock) { if (front != null) { front.Dispose(); front = null; } }
            base.OnFormClosed(e);
        }

        void LookupSource()
        {
            var virt = Displays.FindVirtualScreen();
            int fps = Interlocked.Exchange(ref framesComposed, 0);
            if (virt == null)
            {
                sourceDevice = null;
                lock (frameLock) source = Rectangle.Empty;
                info.Text = "Virtual monitor is not part of the desktop - choose Extend.";
                canvas.Invalidate();
                return;
            }
            lock (frameLock) source = virt.Bounds;
            sourceDevice = virt.DeviceName;
            UpdateTarget();
            info.Text = virt.DeviceName.Replace(@"\\.\", "") + "  " + virt.Bounds.Width + " x " + virt.Bounds.Height +
                        "  |  " + fps + " fps " + mode + "  |  this is what viewers see";
        }

        void UpdateTarget()
        {
            var r = ImageRect();
            lock (frameLock) target = r.Size;
        }

        // ------------------------------------------------------------------ capture thread

        const int FrameIntervalMs = 33;

        void CaptureLoop()
        {
            FrameBuffer full = null;
            Bitmap back = null;
            DesktopDuplication dda = null;
            string ddaDevice = null;
            DateTime retryGpuAt = DateTime.MinValue;
            Point lastCursor = new Point(int.MinValue, 0);
            Size lastTarget = Size.Empty;
            var paced = System.Diagnostics.Stopwatch.StartNew();
            Native.timeBeginPeriod(1);

            try
            {
                while (running)
                {
                    string dev = sourceDevice;
                    Rectangle src;
                    Size tgt;
                    lock (frameLock) { src = source; tgt = target; }
                    if (dev == null || src.IsEmpty || tgt.Width < 2 || tgt.Height < 2) { Thread.Sleep(200); continue; }

                    // (Re)create the GPU duplication when the monitor changes; fall back to GDI if it is unavailable.
                    if (dda != null && ddaDevice != dev) { dda.Dispose(); dda = null; }
                    if (dda == null && DateTime.UtcNow >= retryGpuAt)
                    {
                        try { dda = new DesktopDuplication(dev); ddaDevice = dev; mode = "(GPU)"; }
                        catch { retryGpuAt = DateTime.UtcNow.AddSeconds(3); mode = "(GDI)"; }
                    }

                    bool changed = false;
                    if (dda != null)
                    {
                        int hr = dda.Acquire(33, ref full);
                        if (hr == 0) changed = true;
                        else if (hr != DesktopDuplication.WaitTimeout)
                        {
                            // Access lost (resolution change, UAC prompt, ...): rebuild shortly.
                            dda.Dispose(); dda = null;
                            Thread.Sleep(200);
                            continue;
                        }
                    }
                    else
                    {
                        GdiCapture(src, ref full);
                        changed = true;
                    }
                    if (full == null) continue;

                    var ci = new Native.CURSORINFO();
                    ci.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.CURSORINFO));
                    Native.GetCursorInfo(ref ci);
                    var cursor = new Point(ci.ptScreenPos.X, ci.ptScreenPos.Y);
                    bool cursorChanged = cursor != lastCursor && (src.Contains(cursor) || src.Contains(lastCursor));
                    if (!changed && !cursorChanged && tgt == lastTarget) continue;
                    lastCursor = cursor;
                    lastTarget = tgt;

                    Compose(full, src, tgt, ci, ref back);
                    lock (frameLock) { var t = front; front = back; back = t; }
                    Interlocked.Increment(ref framesComposed);
                    try { canvas.BeginInvoke(new Action(canvas.Invalidate)); }
                    catch (InvalidOperationException) { } // window closing

                    // Cap at ~30 fps: smooth enough for a preview and half the CPU of 60.
                    // The GPU keeps collecting changes meanwhile, so the next frame is always the latest.
                    int wait = FrameIntervalMs - (int)paced.ElapsedMilliseconds;
                    if (wait > 0) Thread.Sleep(wait);
                    paced.Restart();
                }
            }
            finally
            {
                Native.timeEndPeriod(1);
                if (dda != null) dda.Dispose();
                if (full != null) full.Dispose();
                if (back != null) back.Dispose();
            }
        }

        static void GdiCapture(Rectangle src, ref FrameBuffer full)
        {
            full = FrameBuffer.Ensure(full, src.Width, src.Height);
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try { Native.BitBlt(full.Dc, 0, 0, src.Width, src.Height, screenDc, src.X, src.Y, Native.SRCCOPY); }
            finally { Native.ReleaseDC(IntPtr.Zero, screenDc); }
            Thread.Sleep(10); // GDI capture is CPU-bound; leave the UI some air
        }

        /// <summary>Scales the full frame to the preview size (smooth HALFTONE) and draws the mouse pointer on top.</summary>
        static void Compose(FrameBuffer full, Rectangle src, Size tgt, Native.CURSORINFO ci, ref Bitmap back)
        {
            if (back == null || back.Size != tgt)
            {
                if (back != null) back.Dispose();
                back = new Bitmap(tgt.Width, tgt.Height, PixelFormat.Format32bppRgb);
            }
            using (var g = Graphics.FromImage(back))
            {
                // Writing into a Bitmap through GetHdc works (it is copied back on ReleaseHdc); only reading does not.
                IntPtr hDst = g.GetHdc();
                try
                {
                    Native.SetStretchBltMode(hDst, Native.HALFTONE);
                    Native.SetBrushOrgEx(hDst, 0, 0, IntPtr.Zero);
                    Native.StretchBlt(hDst, 0, 0, tgt.Width, tgt.Height, full.Dc, 0, 0, full.Width, full.Height, Native.SRCCOPY);

                    if ((ci.flags & Native.CURSOR_SHOWING) != 0 && src.Contains(ci.ptScreenPos.X, ci.ptScreenPos.Y))
                    {
                        int hx = 0, hy = 0;
                        Native.ICONINFO ii;
                        if (Native.GetIconInfo(ci.hCursor, out ii))
                        {
                            hx = ii.xHotspot; hy = ii.yHotspot;
                            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
                            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
                        }
                        int x = (int)((ci.ptScreenPos.X - src.X) * (double)tgt.Width / src.Width) - hx;
                        int y = (int)((ci.ptScreenPos.Y - src.Y) * (double)tgt.Height / src.Height) - hy;
                        Native.DrawIcon(hDst, x, y, ci.hCursor);
                    }
                }
                finally { g.ReleaseHdc(hDst); }
            }
        }

        // ------------------------------------------------------------------ painting & input (UI thread)

        /// <summary>Where the frame is drawn inside the canvas (letterboxed, aspect preserved).</summary>
        Rectangle ImageRect()
        {
            Rectangle src;
            lock (frameLock) src = source;
            if (src.IsEmpty) return Rectangle.Empty;
            var c = canvas.ClientSize;
            double scale = Math.Min((double)c.Width / src.Width, (double)c.Height / src.Height);
            int w = (int)(src.Width * scale), h = (int)(src.Height * scale);
            return new Rectangle((c.Width - w) / 2, (c.Height - h) / 2, w, h);
        }

        void OnCanvasPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.Clear(Color.Black);
            var r = ImageRect();
            lock (frameLock)
            {
                if (front == null || r.IsEmpty)
                {
                    TextRenderer.DrawText(e.Graphics, "No virtual screen to show yet.", Font, canvas.ClientRectangle, Color.Gray,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    return;
                }
                if (front.Size == r.Size) e.Graphics.DrawImageUnscaled(front, r.X, r.Y);
                else e.Graphics.DrawImage(front, r); // only while resizing, until the next frame arrives
            }
            using (var pen = new Pen(Color.FromArgb(220, 60, 60), 2)) e.Graphics.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        }

        bool MapToVirtual(Point p, out Point target)
        {
            target = Point.Empty;
            Rectangle src;
            lock (frameLock) src = source;
            var r = ImageRect();
            if (r.IsEmpty || !r.Contains(p)) return false;
            target = new Point(
                src.X + (int)((p.X - r.X) * (double)src.Width / r.Width),
                src.Y + (int)((p.Y - r.Y) * (double)src.Height / r.Height));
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
