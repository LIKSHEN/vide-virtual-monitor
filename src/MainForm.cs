using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Vide
{
    internal sealed class MainForm : Form
    {
        static Icon appIcon;
        public static Icon AppIcon { get { if (appIcon == null) appIcon = MakeIcon(); return appIcon; } }

        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();
        readonly Label status = new Label();
        readonly Label detail = new Label();
        readonly ComboBox resolution = new ComboBox();
        readonly bool startHidden;
        bool exiting;
        PreviewForm preview;
        Process winget; // running "winget install" console, if any
        EventWaitHandle exitEvent;

        Button btnWinget, btnFolder, btnDownload, btnUninstall, btnOn, btnOff, btnApplyRes,
               btnExtend, btnDuplicate, btnPcOnly, btnWinP, btnSettings, btnPreview;
        ToolStripMenuItem miOn, miOff, miExtend, miDuplicate, miPcOnly, miPreview;

        public MainForm(bool startInTray)
        {
            startHidden = startInTray;
            Text = "Vide - Virtual Desktop Extend";
            Icon = AppIcon;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            StartPosition = FormStartPosition.CenterScreen;

            BuildUi();
            BuildTray();

            refresh.Interval = 3000;
            refresh.Tick += delegate { UpdateState(); };
            refresh.Start();
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            ListenForExitRequest();
        }

        /// <summary>
        /// build.ps1 sets this named event so the running copy exits cleanly (tray icon removed)
        /// before the exe is rebuilt. The virtual monitor is unaffected: the driver keeps it on.
        /// </summary>
        void ListenForExitRequest()
        {
            exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ExitEventName); // field: keep alive
            ThreadPool.RegisterWaitForSingleObject(exitEvent, delegate
            {
                try { BeginInvoke(new Action(ExitApp)); } catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, true);
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (IsHandleCreated) BeginInvoke(new Action(UpdateState));
        }

        // ------------------------------------------------------------------ UI

        void BuildUi()
        {
            var root = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                Padding = new Padding(12),
                Dock = DockStyle.Fill
            };

            status.AutoSize = true;
            status.Font = new Font("Segoe UI Semibold", 12f);
            status.Margin = new Padding(3, 0, 3, 2);
            detail.AutoSize = true;
            detail.MaximumSize = new Size(560, 0);
            detail.ForeColor = Color.DimGray;
            detail.Margin = new Padding(3, 0, 3, 10);
            root.Controls.Add(status);
            root.Controls.Add(detail);

            btnWinget = Btn("Install with winget", delegate { InstallWithWinget(); });
            btnFolder = Btn("Install from folder...", delegate { InstallFromFolder(); });
            btnDownload = Btn("Download page", delegate { Open(VirtualDisplay.DownloadPage); });
            btnUninstall = Btn("Uninstall", delegate { Uninstall(); });
            root.Controls.Add(Group("1. Virtual display driver (one-time setup)", btnWinget, btnFolder, btnDownload, btnUninstall));

            btnOn = Btn("Turn ON", delegate { TurnOn(); });
            btnOff = Btn("Turn OFF", delegate { TurnOff(); });
            resolution.DropDownStyle = ComboBoxStyle.DropDownList;
            resolution.FormattingEnabled = true;
            resolution.Width = 240;
            resolution.MaxDropDownItems = 14;
            resolution.Margin = new Padding(12, 5, 3, 3);
            var native = Displays.NativeResolution();
            resolution.Format += delegate(object s, ListControlConvertEventArgs e)
            {
                if (e.ListItem is Resolution) e.Value = Displays.Describe((Resolution)e.ListItem, native);
            };
            FillResolutions(new Resolution(1920, 1080));
            resolution.SelectionChangeCommitted += delegate
            {
                if (resolution.SelectedItem as string == CustomItem) AskCustomResolution();
                else lastPicked = resolution.SelectedIndex;
            };
            btnApplyRes = Btn("Apply", delegate { ApplyResolution(true); });
            root.Controls.Add(Group("2. Virtual monitor", btnOn, btnOff, resolution, btnApplyRes));

            btnExtend = Btn("Extend", delegate { Project(Projection.Extend); });
            btnDuplicate = Btn("Duplicate", delegate { Project(Projection.Duplicate); });
            btnPcOnly = Btn("PC screen only", delegate { Project(Projection.PcScreenOnly); });
            btnWinP = Btn("Win+P panel", delegate { PressWinP(); });
            btnSettings = Btn("Display settings", delegate { Open("ms-settings:display"); });
            root.Controls.Add(Group("3. Project (same as Win+P)", btnExtend, btnDuplicate, btnPcOnly, btnWinP, btnSettings));

            btnPreview = Btn("Open preview", delegate { ShowPreview(); });
            var tip = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(400, 0),
                Margin = new Padding(12, 3, 3, 3),
                ForeColor = Color.DimGray,
                Text = "Share \"Screen 2\" / the virtual display in Teams, Zoom or Meet. " +
                       "Send a window over with Win+Shift+Left/Right, or drag it off the edge of your screen."
            };
            root.Controls.Add(Group("4. Share", btnPreview, tip));

            Controls.Add(root);
        }

        static Button Btn(string text, EventHandler onClick)
        {
            var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 2, 6, 2) };
            b.Click += onClick;
            return b;
        }

        static GroupBox Group(string title, params Control[] controls)
        {
            var flow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, WrapContents = false };
            flow.Controls.AddRange(controls);
            var g = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Padding = new Padding(8, 6, 8, 6), Margin = new Padding(3, 3, 3, 8) };
            g.Controls.Add(flow);
            return g;
        }

        void BuildTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Show Vide", null, delegate { ShowMain(); });
            menu.Items.Add(new ToolStripSeparator());
            miOn = new ToolStripMenuItem("Turn virtual monitor ON", null, delegate { TurnOn(); });
            miOff = new ToolStripMenuItem("Turn virtual monitor OFF", null, delegate { TurnOff(); });
            miExtend = new ToolStripMenuItem("Extend", null, delegate { Project(Projection.Extend); });
            miDuplicate = new ToolStripMenuItem("Duplicate", null, delegate { Project(Projection.Duplicate); });
            miPcOnly = new ToolStripMenuItem("PC screen only", null, delegate { Project(Projection.PcScreenOnly); });
            miPreview = new ToolStripMenuItem("Preview virtual screen", null, delegate { ShowPreview(); });
            menu.Items.AddRange(new ToolStripItem[] { miOn, miOff, new ToolStripSeparator(), miExtend, miDuplicate, miPcOnly, new ToolStripSeparator(), miPreview, new ToolStripSeparator() });
            menu.Items.Add("Exit", null, delegate { ExitApp(); });
            menu.Opening += delegate { UpdateState(); };

            tray.Icon = AppIcon;
            tray.Text = "Vide - Virtual Desktop Extend";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowMain(); };
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden && !IsHandleCreated) { CreateHandle(); value = false; UpdateState(); }
            base.SetVisibleCore(value);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            UpdateState();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                tray.ShowBalloonTip(2500, "Vide is still running", "Right-click the tray icon to turn the virtual monitor on/off or exit.", ToolTipIcon.Info);
                return;
            }
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        void ShowMain()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        void ExitApp()
        {
            exiting = true;
            if (preview != null && !preview.IsDisposed) preview.Close();
            Close();
        }

        // ------------------------------------------------------------------ state

        void UpdateState()
        {
            DeviceInfo dev;
            try { dev = VirtualDisplay.Find(); } catch { dev = null; }
            string virt = Displays.FindVirtualDeviceName();

            bool installed = dev != null;
            bool enabled = installed && dev.State == DriverState.Enabled;

            bool downloaded = false;
            if (!installed && winget == null)
            {
                try { downloaded = VirtualDisplay.FindWingetInf() != null; } catch { }
            }
            btnWinget.Text = downloaded ? "Install driver (downloaded)" : "Install with winget";

            if (!installed && winget != null)
            {
                status.Text = "Downloading with winget...";
                status.ForeColor = Color.SteelBlue;
                detail.Text = "Follow the winget console window. When it closes, Vide installs the driver automatically.";
            }
            else if (!installed && downloaded)
            {
                status.Text = "Driver downloaded, not installed yet";
                status.ForeColor = Color.DarkGoldenrod;
                detail.Text = "winget only downloads the driver files. Click \"Install driver (downloaded)\" to install it.";
            }
            else if (!installed)
            {
                status.Text = "Driver not installed";
                status.ForeColor = Color.DarkGoldenrod;
                detail.Text = "One-time setup: click \"Install with winget\", or download the signed driver zip from the " +
                              "Download page, extract it, and use \"Install from folder...\".";
            }
            else if (dev.State == DriverState.Problem)
            {
                status.Text = "Driver has a problem (code " + dev.ProblemCode + ")";
                status.ForeColor = Color.Firebrick;
                detail.Text = "Try Turn OFF then Turn ON, or reinstall. Code 52 means Windows rejected the signature (use the official signed release).";
            }
            else if (!enabled)
            {
                status.Text = "Virtual monitor is OFF";
                status.ForeColor = Color.DimGray;
                detail.Text = "Click Turn ON to plug in the virtual monitor. Win+P will then offer Extend.";
            }
            else if (virt == null)
            {
                status.Text = "Virtual monitor is ON (not extended)";
                status.ForeColor = Color.DarkOrange;
                detail.Text = "The monitor is plugged in but not part of your desktop. Click Extend (or press Win+P > Extend).";
            }
            else
            {
                var res = Displays.CurrentResolution(virt);
                status.Text = "Extended to virtual monitor";
                status.ForeColor = Color.ForestGreen;
                detail.Text = virt.Replace(@"\\.\", "") + (res.HasValue ? "  " + res.Value : "") +
                              ". Share this screen in your meeting app; use Open preview to see it.";
            }

            btnWinget.Enabled = !installed && winget == null;
            btnFolder.Enabled = !installed;
            btnUninstall.Enabled = installed;
            btnOn.Enabled = miOn.Enabled = installed && (!enabled || dev.State == DriverState.Problem);
            btnOff.Enabled = miOff.Enabled = installed && dev.State != DriverState.Disabled;
            resolution.Enabled = btnApplyRes.Enabled = virt != null;
            if (virt != null) SyncResolutionSelection(virt);
            btnExtend.Enabled = miExtend.Enabled = enabled && virt == null;
            btnDuplicate.Enabled = miDuplicate.Enabled = enabled;
            btnPcOnly.Enabled = miPcOnly.Enabled = virt != null;
            btnPreview.Enabled = miPreview.Enabled = virt != null;

            string tip = "Vide - " + status.Text;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        // ------------------------------------------------------------------ actions

        /// <summary>
        /// winget's package is a portable zip: it only downloads the signed driver files. When winget
        /// finishes, Vide finds the driver in the package folder and installs it.
        /// </summary>
        void InstallWithWinget()
        {
            string inf = VirtualDisplay.FindWingetInf();
            if (inf != null) { InstallInf(inf); return; } // already downloaded earlier

            if (winget != null) { Error("winget is still running - finish it in its console window first."); return; }
            if (MessageBox.Show(this,
                    "This opens a console that runs:\r\n\r\n  winget install --id=" + VirtualDisplay.WingetId + " -e\r\n\r\n" +
                    "winget downloads the signed driver from its GitHub release. When it finishes, Vide installs " +
                    "the driver for you (Windows will ask for administrator permission).",
                    "Install with winget", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            try
            {
                // The console closes by itself on success and stays open (pause) if winget reports an error.
                var psi = new ProcessStartInfo("cmd.exe",
                    "/c winget install --id=" + VirtualDisplay.WingetId + " -e || pause") { UseShellExecute = true };
                winget = Process.Start(psi);
                winget.EnableRaisingEvents = true;
                winget.SynchronizingObject = this;
                winget.Exited += OnWingetExited;
            }
            catch (Exception ex) { winget = null; Error(ex.Message); }
            UpdateState();
        }

        void OnWingetExited(object sender, EventArgs e)
        {
            winget.Dispose();
            winget = null;
            UpdateState();
            string inf = VirtualDisplay.FindWingetInf();
            if (inf == null)
            {
                Error("winget finished, but the driver files were not found in its package folder.\r\n" +
                      "Use \"Download page\" and \"Install from folder...\" instead.");
                return;
            }
            ShowMain();
            InstallInf(inf);
        }

        void InstallFromFolder()
        {
            string folder;
            using (var dlg = new FolderBrowserDialog { Description = "Pick the folder you extracted the signed driver zip into (it contains MttVDD.inf)." })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                folder = dlg.SelectedPath;
            }
            string inf = VirtualDisplay.FindInf(folder);
            if (inf == null) { Error("No Virtual Display Driver .inf for this PC's processor was found in that folder."); return; }
            InstallInf(inf);
        }

        void InstallInf(string inf)
        {
            string signer = VirtualDisplay.DescribeCatalogSigner(inf);
            if (MessageBox.Show(this, "Install this driver?\r\n\r\n" + inf + "\r\n\r\nSigned by: " + signer +
                    "\r\n\r\nWindows will ask for administrator permission.", "Install driver",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            if (RunAdmin("install", inf)) AfterDeviceStarted();
        }

        void Uninstall()
        {
            if (MessageBox.Show(this, "Remove the virtual display device from this PC?\r\nYou can install it again later.",
                    "Uninstall", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            if (preview != null && !preview.IsDisposed) preview.Close();
            RunAdmin("uninstall", null);
        }

        void TurnOn()
        {
            if (RunAdmin("enable", null)) AfterDeviceStarted();
        }

        void TurnOff()
        {
            if (preview != null && !preview.IsDisposed) preview.Close();
            RunAdmin("disable", null);
        }

        /// <summary>Waits for Windows to see the new monitor, then extends the desktop onto it.</summary>
        void AfterDeviceStarted()
        {
            UseWaitCursor = true;
            try
            {
                if (WaitFor(delegate { return Displays.FindVirtualDeviceName() != null; }, 6000) == false)
                {
                    try { Displays.Project(Projection.Extend); } catch { }
                    WaitFor(delegate { return Displays.FindVirtualDeviceName() != null; }, 6000);
                }
                if (Displays.FindVirtualDeviceName() != null)
                {
                    ApplyResolution(false);
                    tray.ShowBalloonTip(3000, "Virtual monitor ready", "Your desktop is extended. Share the second screen in your meeting app.", ToolTipIcon.Info);
                }
            }
            finally { UseWaitCursor = false; UpdateState(); }
        }

        static bool WaitFor(Func<bool> condition, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                Application.DoEvents();
                Thread.Sleep(250);
            }
            return condition();
        }

        // ------------------------------------------------------------------ resolutions

        const string CustomItem = "Custom...";
        int lastPicked = -1;            // combo index to go back to if Custom... is cancelled
        Resolution? lastSeenResolution; // follow changes made elsewhere (e.g. Windows Settings)

        void FillResolutions(Resolution select)
        {
            resolution.BeginUpdate();
            resolution.Items.Clear();
            foreach (var r in Displays.OfferedResolutions()) resolution.Items.Add(r);
            resolution.Items.Add(CustomItem);
            resolution.EndUpdate();
            SelectResolution(select);
        }

        void SelectResolution(Resolution r)
        {
            int i = resolution.Items.IndexOf(r);
            if (i < 0) { Displays.AddCustomResolution(r); FillResolutions(r); return; } // e.g. set in Windows Settings
            resolution.SelectedIndex = i;
            lastPicked = i;
        }

        /// <summary>Keeps the list showing the monitor's real resolution when it changes outside Vide.</summary>
        void SyncResolutionSelection(string virt)
        {
            var cur = Displays.CurrentResolution(virt);
            if (!cur.HasValue || Nullable.Equals(cur, lastSeenResolution)) return;
            lastSeenResolution = cur;
            if (!resolution.DroppedDown) SelectResolution(cur.Value);
        }

        void AskCustomResolution()
        {
            Resolution r;
            if (CustomResolutionDialog.Ask(this, out r))
            {
                Displays.AddCustomResolution(r);
                FillResolutions(r);
                ApplyResolution(true);
            }
            else if (lastPicked >= 0) resolution.SelectedIndex = lastPicked;
        }

        void ApplyResolution(bool interactive)
        {
            string virt = Displays.FindVirtualDeviceName();
            if (virt == null || !(resolution.SelectedItem is Resolution)) return;
            var want = (Resolution)resolution.SelectedItem;
            var cur = Displays.CurrentResolution(virt);
            if (cur.HasValue && cur.Value.Equals(want)) return;

            // The driver only offers the resolutions in vdd_settings.xml, read when it starts.
            if (!Displays.AvailableModes(virt).Contains(want))
            {
                if (!interactive) return;
                if (MessageBox.Show(this,
                        want + " is not loaded in the virtual display driver yet.\r\n\r\n" +
                        "Reload the virtual monitor now to add it? Windows will ask for administrator permission, " +
                        "and windows on the virtual screen move to your laptop screen for a moment.",
                        "Add resolution", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                if (!RunAdmin("enable", null)) return; // writes the full list and restarts the device
                AfterDeviceStarted();
                virt = Displays.FindVirtualDeviceName();
                if (virt == null) return;
                string dev = virt;
                if (!WaitFor(delegate { return Displays.AvailableModes(dev).Contains(want); }, 5000))
                {
                    Error("The driver still does not offer " + want + ". It may be larger than your graphics can handle.");
                    return;
                }
            }

            try { Displays.SetResolution(virt, want); }
            catch (Exception ex) { if (interactive) Error(ex.Message); }
            UpdateState();
        }

        void Project(Projection p)
        {
            try { Displays.Project(p); }
            catch (Exception ex) { Error(ex.Message); }
            WaitFor(delegate { return false; }, 800); // let Windows settle before re-reading
            if (p == Projection.Extend) ApplyResolution(false);
            UpdateState();
        }

        static void PressWinP()
        {
            Native.keybd_event(Native.VK_LWIN, 0, 0, IntPtr.Zero);
            Native.keybd_event((byte)'P', 0, 0, IntPtr.Zero);
            Native.keybd_event((byte)'P', 0, Native.KEYEVENTF_KEYUP, IntPtr.Zero);
            Native.keybd_event(Native.VK_LWIN, 0, Native.KEYEVENTF_KEYUP, IntPtr.Zero);
        }

        void ShowPreview()
        {
            if (preview == null || preview.IsDisposed) preview = new PreviewForm();
            preview.Show();
            preview.Activate();
        }

        bool RunAdmin(string command, string arg)
        {
            UseWaitCursor = true;
            string err;
            try { err = Program.Elevate(command, arg); }
            finally { UseWaitCursor = false; }
            UpdateState();
            if (err != null) { Error(err); return false; }
            return true;
        }

        void Error(string message)
        {
            MessageBox.Show(Visible ? this : null, message, "Vide", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        static void Open(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
        }

        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var back = new SolidBrush(Color.FromArgb(120, 140, 255)))
                    using (var dash = new Pen(Color.FromArgb(120, 140, 255), 2f) { DashStyle = DashStyle.Dash })
                    using (var front = new SolidBrush(Color.FromArgb(30, 120, 220)))
                    using (var screen = new SolidBrush(Color.White))
                    {
                        g.DrawRectangle(dash, 13, 3, 17, 12);           // the virtual (dashed) monitor
                        g.FillRectangle(front, 2, 12, 20, 14);          // the real monitor
                        g.FillRectangle(screen, 4, 14, 16, 10);
                        g.FillRectangle(front, 9, 26, 6, 3);
                        g.FillRectangle(back, 6, 28, 12, 2);
                    }
                }
                // Created once for the app's lifetime, so the handle is intentionally never destroyed.
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }
}
