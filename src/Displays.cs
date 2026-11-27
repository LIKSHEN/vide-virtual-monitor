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

        /// <summary>1920x1080 plus the laptop's own resolution (if different).</summary>
        public static List<Resolution> OfferedResolutions()
        {
            var list = new List<Resolution> { new Resolution(1920, 1080) };
            var native = NativeResolution();
            if (native.Width > 0 && !(native.Width == 1920 && native.Height == 1080)) list.Add(native);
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
