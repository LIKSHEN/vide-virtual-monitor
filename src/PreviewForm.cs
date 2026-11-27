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
        readonly CheckBox smooth = new CheckBox();
        readonly Label info = new Label();

        // Shared with the capture thread
        readonly object frameLock = new object();
        FrameBuffer front;                    // latest scaled frame, painted by the UI (guarded by frameLock)
        volatile bool paused;                 // minimized/hidden: capture nothing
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
            // 30 fps by default: what meeting apps send is lower anyway, and 60 costs roughly twice the CPU.
            smooth.Text = "60 fps";
            smooth.ForeColor = Color.White;
            smooth.AutoSize = true;
            smooth.Margin = new Padding(12, 3, 0, 0);
            smooth.Checked = LoadSmoothSetting();
            frameIntervalMs = smooth.Checked ? 16 : 33;
            smooth.CheckedChanged += delegate
            {
                frameIntervalMs = smooth.Checked ? 16 : 33;
                SaveSmoothSetting(smooth.Checked);
            };
            new ToolTip().SetToolTip(smooth, "Smoother preview, about twice the CPU. Meeting apps usually send fewer frames than this.");
            info.ForeColor = Color.Silver;
            info.AutoSize = true;
            info.Margin = new Padding(16, 4, 0, 0);
            bar.Controls.Add(clickThrough);
            bar.Controls.Add(smooth);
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

        // A minimized preview costs nothing: the capture thread idles until it is visible again.
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            paused = WindowState == FormWindowState.Minimized || !Visible;
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            paused = WindowState == FormWindowState.Minimized || !Visible;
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

        volatile int frameIntervalMs = 33; // 33 = 30 fps, 16 = 60 fps (the virtual monitor's refresh rate)

        static string SettingFile
        {
            get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Vide\preview-60fps.txt"); }
        }

        static bool LoadSmoothSetting()
        {
            try { return System.IO.File.Exists(SettingFile) && System.IO.File.ReadAllText(SettingFile).Trim() == "1"; }
            catch { return false; }
        }

        static void SaveSmoothSetting(bool on)
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingFile));
                System.IO.File.WriteAllText(SettingFile, on ? "1" : "0");
            }
            catch { }
        }

        void CaptureLoop()
        {
            FrameBuffer full = null, back = null;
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
                    if (paused || dev == null || src.IsEmpty || tgt.Width < 2 || tgt.Height < 2)
                    {
                        // Release the GPU duplication while idle so it costs nothing at all.
                        if (paused && dda != null) { dda.Dispose(); dda = null; }
                        Thread.Sleep(200);
                        continue;
                    }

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
                        // The GPU halves the frame until it is just above the preview size; only that comes back.
                        int hr = dda.Acquire(33, tgt, ref full);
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

                    // Pace to 30 or 60 fps. The GPU keeps collecting changes meanwhile,
                    // so the next frame is always the latest.
                    int wait = frameIntervalMs - (int)paced.ElapsedMilliseconds;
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
        static void Compose(FrameBuffer full, Rectangle src, Size tgt, Native.CURSORINFO ci, ref FrameBuffer back)
        {
            back = FrameBuffer.Ensure(back, tgt.Width, tgt.Height);
            IntPtr hDst = back.Dc;
            if (full.Width == tgt.Width && full.Height == tgt.Height)
            {
                Native.BitBlt(hDst, 0, 0, tgt.Width, tgt.Height, full.Dc, 0, 0, Native.SRCCOPY);
            }
            else
            {
                // The source is now at most ~2x the target (the GPU did the rest), so this is cheap.
                Native.SetStretchBltMode(hDst, Native.HALFTONE);
                Native.SetBrushOrgEx(hDst, 0, 0, IntPtr.Zero);
                Native.StretchBlt(hDst, 0, 0, tgt.Width, tgt.Height, full.Dc, 0, 0, full.Width, full.Height, Native.SRCCOPY);
            }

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
                // One GDI copy straight from the frame's DC: no System.Drawing.Bitmap conversion.
                IntPtr hdc = e.Graphics.GetHdc();
                try
                {
                    if (front.Width == r.Width && front.Height == r.Height)
                        Native.BitBlt(hdc, r.X, r.Y, r.Width, r.Height, front.Dc, 0, 0, Native.SRCCOPY);
                    else // only while resizing, until the next frame arrives
                        Native.StretchBlt(hdc, r.X, r.Y, r.Width, r.Height, front.Dc, 0, 0, front.Width, front.Height, Native.SRCCOPY);
                }
                finally { e.Graphics.ReleaseHdc(hdc); }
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
