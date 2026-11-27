using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Vide
{
    // "Second screen only" is deliberately left out: on an invisible virtual monitor it would leave
    // you with a black laptop screen.
    internal enum Projection { PcScreenOnly, Duplicate, Extend }

    /// <summary>Finds the virtual monitor among the desktop's displays and drives Win+P style projection.</summary>
    internal static class Displays
    {
        /// <summary>GDI device name of the virtual monitor (e.g. \\.\DISPLAY3), or null when it is not part of the desktop.</summary>
        public static string FindVirtualDeviceName()
        {
            var dd = NewDevice();
            for (int i = 0; Native.EnumDisplayDevices(null, i, ref dd, 0); i++, dd = NewDevice())
            {
                if ((dd.StateFlags & Native.DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;
                if (IsVirtual(dd)) return dd.DeviceName;
            }
            return null;
        }

        static bool IsVirtual(Native.DISPLAY_DEVICE dd)
        {
            string s = (dd.DeviceString ?? "") + "|" + (dd.DeviceID ?? "");
            return s.IndexOf("Virtual Display Driver", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("MttVDD", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static Native.DISPLAY_DEVICE NewDevice()
        {
            var dd = new Native.DISPLAY_DEVICE();
            dd.cb = Marshal.SizeOf(typeof(Native.DISPLAY_DEVICE));
            return dd;
        }

        /// <summary>The virtual monitor as a WinForms Screen (bounds are in physical pixels; the app is per-monitor DPI aware).</summary>
        public static Screen FindVirtualScreen()
        {
            string name = FindVirtualDeviceName();
            if (name == null) return null;
            foreach (var s in Screen.AllScreens)
                if (string.Equals(s.DeviceName, name, StringComparison.OrdinalIgnoreCase)) return s;
            return null;
        }

        /// <summary>Resolution of the main (non-virtual) screen, used for the "match my laptop" option.</summary>
        public static Resolution NativeResolution()
        {
            string virt = FindVirtualDeviceName();
            Screen pick = Screen.PrimaryScreen;
            if (virt != null && string.Equals(pick.DeviceName, virt, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var s in Screen.AllScreens)
                    if (!string.Equals(s.DeviceName, virt, StringComparison.OrdinalIgnoreCase)) { pick = s; break; }
            }
            var dm = NewMode();
            if (Native.EnumDisplaySettings(pick.DeviceName, Native.ENUM_CURRENT_SETTINGS, ref dm))
                return new Resolution(dm.dmPelsWidth, dm.dmPelsHeight);
            return new Resolution(pick.Bounds.Width, pick.Bounds.Height);
        }

        /// <summary>Common monitor sizes offered by default (all 60 Hz).</summary>
        static readonly Resolution[] Presets =
        {
            new Resolution(1280, 720),   // HD 720p - lightest for video calls
            new Resolution(1366, 768),
            new Resolution(1600, 900),
            new Resolution(1920, 1080),  // Full HD - best default for sharing
            new Resolution(1920, 1200),
            new Resolution(2560, 1440),
            new Resolution(2560, 1600),
            new Resolution(3840, 2160),  // 4K
        };

        static string CustomFile
        {
            get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Vide\custom-resolutions.txt"); }
        }

        /// <summary>Presets + the laptop's own resolution + the user's custom ones, smallest first, no duplicates.</summary>
        public static List<Resolution> OfferedResolutions()
        {
            var list = new List<Resolution>(Presets);
            list.Add(NativeResolution());
            list.AddRange(CustomResolutions());
            return Normalize(list);
        }

        public static List<Resolution> Normalize(IEnumerable<Resolution> items)
        {
            var list = new List<Resolution>();
            foreach (var r in items)
                if (r.Width > 0 && r.Height > 0 && !list.Contains(r)) list.Add(r);
            list.Sort(delegate(Resolution a, Resolution b)
            {
                int c = ((long)a.Width * a.Height).CompareTo((long)b.Width * b.Height);
                return c != 0 ? c : a.Width.CompareTo(b.Width);
            });
            return list;
        }

        public static List<Resolution> CustomResolutions()
        {
            var list = new List<Resolution>();
            try
            {
                if (System.IO.File.Exists(CustomFile))
                    foreach (var line in System.IO.File.ReadAllLines(CustomFile))
                    {
                        Resolution r;
                        if (Resolution.TryParse(line, out r)) list.Add(r);
                    }
            }
            catch { }
            return list;
        }

        public static void AddCustomResolution(Resolution r)
        {
            var list = CustomResolutions();
            if (list.Contains(r)) return;
            list.Add(r);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CustomFile));
            var lines = new List<string>();
            foreach (var c in list) lines.Add(c.ToToken());
            System.IO.File.WriteAllLines(CustomFile, lines.ToArray());
        }

        /// <summary>Friendly name shown next to a resolution in the list.</summary>
        public static string Describe(Resolution r, Resolution native)
        {
            string name;
            if (r.Width == 1280 && r.Height == 720) name = "HD 720p";
            else if (r.Width == 1600 && r.Height == 900) name = "HD+";
            else if (r.Width == 1920 && r.Height == 1080) name = "Full HD";
            else if (r.Width == 1920 && r.Height == 1200) name = "WUXGA";
            else if (r.Width == 2560 && r.Height == 1440) name = "QHD";
            else if (r.Width == 2560 && r.Height == 1600) name = "WQXGA";
            else if (r.Width == 3840 && r.Height == 2160) name = "4K UHD";
            else name = null;
            bool isNative = r.Width == native.Width && r.Height == native.Height;
            if (isNative) name = name == null ? "your laptop" : name + ", your laptop";
            return name == null ? r.ToString() : r + "  (" + name + ")";
        }

        /// <summary>Resolutions Windows can currently set on this monitor (i.e. what the driver has loaded).</summary>
        public static List<Resolution> AvailableModes(string deviceName)
        {
            var list = new List<Resolution>();
            var dm = NewMode();
            for (int i = 0; deviceName != null && Native.EnumDisplaySettings(deviceName, i, ref dm); i++)
            {
                var r = new Resolution(dm.dmPelsWidth, dm.dmPelsHeight);
                if (!list.Contains(r)) list.Add(r);
            }
            return list;
        }

        public static Resolution? CurrentResolution(string deviceName)
        {
            var dm = NewMode();
            if (deviceName != null && Native.EnumDisplaySettings(deviceName, Native.ENUM_CURRENT_SETTINGS, ref dm))
                return new Resolution(dm.dmPelsWidth, dm.dmPelsHeight);
            return null;
        }

        public static void SetResolution(string deviceName, Resolution r)
        {
            var dm = NewMode();
            if (!Native.EnumDisplaySettings(deviceName, Native.ENUM_CURRENT_SETTINGS, ref dm))
                throw new InvalidOperationException("Could not read the virtual monitor's current mode.");
            dm.dmPelsWidth = r.Width;
            dm.dmPelsHeight = r.Height;
            dm.dmFields = Native.DM_PELSWIDTH | Native.DM_PELSHEIGHT;
            int rc = Native.ChangeDisplaySettingsEx(deviceName, ref dm, IntPtr.Zero, Native.CDS_UPDATEREGISTRY, IntPtr.Zero);
            if (rc != Native.DISP_CHANGE_SUCCESSFUL)
                throw new InvalidOperationException("Windows refused " + r + " for the virtual monitor (code " + rc + ").");
        }

        static Native.DEVMODE NewMode()
        {
            var dm = new Native.DEVMODE();
            dm.dmSize = (short)Marshal.SizeOf(typeof(Native.DEVMODE));
            return dm;
        }

        /// <summary>Same as picking an option in the Win+P panel.</summary>
        public static void Project(Projection p)
        {
            uint topo;
            switch (p)
            {
                case Projection.PcScreenOnly: topo = Native.SDC_TOPOLOGY_INTERNAL; break;
                case Projection.Duplicate: topo = Native.SDC_TOPOLOGY_CLONE; break;
                default: topo = Native.SDC_TOPOLOGY_EXTEND; break;
            }
            int rc = Native.SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, Native.SDC_APPLY | topo);
            if (rc != 0) throw new InvalidOperationException("Windows could not switch the projection mode (code " + rc + ").");
        }
    }
}
