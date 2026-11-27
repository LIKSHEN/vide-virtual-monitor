using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.Pkcs;
using System.Text;
using System.Xml;

namespace Vide
{
    internal enum DriverState { NotInstalled, Disabled, Enabled, Problem }

    internal sealed class DeviceInfo
    {
        public string InstanceId;
        public DriverState State;
        public int ProblemCode;
    }

    internal struct Resolution : IEquatable<Resolution>
    {
        public int Width;
        public int Height;
        public Resolution(int w, int h) { Width = w; Height = h; }
        public override string ToString() { return Width + " x " + Height; }

        public bool Equals(Resolution o) { return Width == o.Width && Height == o.Height; }
        public override bool Equals(object o) { return o is Resolution && Equals((Resolution)o); }
        public override int GetHashCode() { return Width * 31 + Height; }

        /// <summary>Compact form used on the command line and in the custom list, e.g. "2560x1440".</summary>
        public string ToToken() { return Width + "x" + Height; }

        public static bool TryParse(string s, out Resolution r)
        {
            r = new Resolution();
            if (s == null) return false;
            var parts = s.Trim().ToLowerInvariant().Replace(" ", "").Split('x');
            int w, h;
            if (parts.Length != 2 || !int.TryParse(parts[0], out w) || !int.TryParse(parts[1], out h)) return false;
            if (w < 640 || h < 480 || w > 7680 || h > 4320) return false;
            r = new Resolution(w, h);
            return true;
        }

        /// <summary>Parses "1920x1080,2560x1440"; returns null when nothing valid is given.</summary>
        public static List<Resolution> ParseList(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var list = new List<Resolution>();
            foreach (var part in s.Split(','))
            {
                Resolution r;
                if (TryParse(part, out r) && !list.Contains(r)) list.Add(r);
            }
            return list.Count > 0 ? list : null;
        }

        public static string JoinList(IEnumerable<Resolution> list)
        {
            var parts = new List<string>();
            foreach (var r in list) parts.Add(r.ToToken());
            return string.Join(",", parts.ToArray());
        }
    }

    /// <summary>
    /// Manages the signed open-source "Virtual Display Driver" (github.com/VirtualDrivers/Virtual-Display-Driver).
    /// The driver is a root-enumerated IddCx display adapter with hardware ID Root\MttVDD; it reads its
    /// monitor count and resolution list from C:\VirtualDisplayDriver\vdd_settings.xml when the device starts.
    /// </summary>
    internal static class VirtualDisplay
    {
        public const string HardwareId = "Root\\MttVDD";
        public const string SettingsDir = @"C:\VirtualDisplayDriver";
        public static readonly string SettingsFile = Path.Combine(SettingsDir, "vdd_settings.xml");
        public const string DownloadPage = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases";
        public const string WingetId = "VirtualDrivers.Virtual-Display-Driver";

        static Guid DisplayClass = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");

        // ------------------------------------------------------------------ query (no admin)

        /// <summary>Finds the virtual display device; returns null when the driver has never been installed.</summary>
        public static DeviceInfo Find()
        {
            // Flags 0 (not DIGCF_PRESENT) so we also see devices that exist but are not running.
            IntPtr set = Native.SetupDiGetClassDevs(ref DisplayClass, null, IntPtr.Zero, 0);
            if (set == Native.INVALID_HANDLE_VALUE) return null;
            try
            {
                DeviceInfo best = null;
                var data = new Native.SP_DEVINFO_DATA();
                data.cbSize = Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA));
                for (int i = 0; Native.SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    if (!HasHardwareId(set, ref data, HardwareId)) continue;

                    var sb = new StringBuilder(512);
                    int req;
                    Native.SetupDiGetDeviceInstanceId(set, ref data, sb, sb.Capacity, out req);

                    var info = new DeviceInfo { InstanceId = sb.ToString() };
                    int status, problem;
                    int cr = Native.CM_Get_DevNode_Status(out status, out problem, data.DevInst, 0);
                    if (cr != Native.CR_SUCCESS)
                    {
                        // Registered but not present (e.g. phantom after a removal). Treat as disabled.
                        info.State = DriverState.Disabled;
                    }
                    else if ((status & Native.DN_HAS_PROBLEM) != 0)
                    {
                        info.ProblemCode = problem;
                        info.State = problem == Native.CM_PROB_DISABLED ? DriverState.Disabled : DriverState.Problem;
                    }
                    else
                    {
                        info.State = DriverState.Enabled;
                    }

                    // Prefer a present, healthy device if several exist.
                    if (best == null || Rank(info.State) > Rank(best.State)) best = info;
                }
                return best;
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }
        }

        static int Rank(DriverState s)
        {
            switch (s) { case DriverState.Enabled: return 3; case DriverState.Disabled: return 2; case DriverState.Problem: return 1; }
            return 0;
        }

        static bool HasHardwareId(IntPtr set, ref Native.SP_DEVINFO_DATA data, string wanted)
        {
            var buf = new byte[2048];
            int type, req;
            if (!Native.SetupDiGetDeviceRegistryProperty(set, ref data, Native.SPDRP_HARDWAREID, out type, buf, buf.Length, out req))
                return false;
            string multi = Encoding.Unicode.GetString(buf, 0, Math.Min(req, buf.Length));
            foreach (var id in multi.Split('\0'))
                if (string.Equals(id, wanted, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Reads who signed the driver catalog so the user can see it before installing.</summary>
        public static string DescribeCatalogSigner(string infPath)
        {
            string cat = Path.ChangeExtension(infPath, ".cat");
            if (!File.Exists(cat)) return "No .cat catalog next to the .inf (Windows will refuse an unsigned driver).";
            try
            {
                var cms = new SignedCms();
                cms.Decode(File.ReadAllBytes(cat));
                cms.CheckSignature(true); // verifies the signature itself; Windows checks the trust chain at install time
                if (cms.SignerInfos.Count == 0) return "Catalog has no signer.";
                var cert = cms.SignerInfos[0].Certificate;
                return cert == null ? "Signed (signer certificate not embedded)." : cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
            }
            catch (Exception ex) { return "Could not read signature: " + ex.Message; }
        }

        /// <summary>
        /// Finds the MttVDD .inf for this PC's CPU inside a folder (an extracted release zip or the winget package).
        /// The architecture is read from the INF's [Standard.NTamd64] / [Standard.NTARM64] section, because the
        /// release folders are not reliably named (the x64 driver ships in a folder called "x86").
        /// </summary>
        public static string FindInf(string folder)
        {
            if (folder == null || !Directory.Exists(folder)) return null;
            string arch = (Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432")
                          ?? Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") ?? "").ToUpperInvariant();
            string section = arch.Contains("ARM") ? "[Standard.NTARM64]" : "[Standard.NTamd64]";
            try
            {
                foreach (var f in Directory.GetFiles(folder, "*.inf", SearchOption.AllDirectories))
                {
                    try
                    {
                        string text = File.ReadAllText(f);
                        if (text.IndexOf("Root\\MttVDD", StringComparison.OrdinalIgnoreCase) >= 0
                            && text.IndexOf(section, StringComparison.OrdinalIgnoreCase) >= 0)
                            return f;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// The winget package ("VDD Control", a portable zip) only downloads files; it does not install the
        /// driver. Its SignedDrivers folder holds the signed driver, which Vide then installs itself.
        /// </summary>
        public static string FindWingetInf()
        {
            string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages");
            if (!Directory.Exists(packages)) return null;
            foreach (var dir in Directory.GetDirectories(packages, "VirtualDrivers.Virtual-Display-Driver*"))
            {
                string inf = FindInf(dir);
                if (inf != null) return inf;
            }
            return null;
        }

        // ------------------------------------------------------------------ actions (run elevated)

        public static void Install(string infPath, IList<Resolution> resolutions)
        {
            infPath = Path.GetFullPath(infPath);
            if (!File.Exists(infPath)) throw new FileNotFoundException("Driver .inf not found", infPath);

            // Settings first, so the driver picks them up the very first time it starts.
            string shipped = Path.Combine(Path.GetDirectoryName(infPath), "vdd_settings.xml");
            WriteSettings(resolutions, File.Exists(shipped) ? shipped : null);

            if (Find() == null)
            {
                Guid classGuid;
                var className = new StringBuilder(64);
                int req;
                if (!Native.SetupDiGetINFClass(infPath, out classGuid, className, className.Capacity, out req))
                    throw Win32("Reading the driver .inf failed");

                IntPtr set = Native.SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
                if (set == Native.INVALID_HANDLE_VALUE) throw Win32("SetupDiCreateDeviceInfoList failed");
                try
                {
                    var data = new Native.SP_DEVINFO_DATA();
                    data.cbSize = Marshal.SizeOf(typeof(Native.SP_DEVINFO_DATA));
                    if (!Native.SetupDiCreateDeviceInfo(set, className.ToString(), ref classGuid, null, IntPtr.Zero, Native.DICD_GENERATE_ID, ref data))
                        throw Win32("Creating the virtual device failed");

                    byte[] hwid = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
                    if (!Native.SetupDiSetDeviceRegistryProperty(set, ref data, Native.SPDRP_HARDWAREID, hwid, hwid.Length))
                        throw Win32("Setting the hardware ID failed");

                    if (!Native.SetupDiCallClassInstaller(Native.DIF_REGISTERDEVICE, set, ref data))
                        throw Win32("Registering the virtual device failed");
                }
                finally { Native.SetupDiDestroyDeviceInfoList(set); }
            }

            bool reboot;
            if (!Native.UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, infPath, Native.INSTALLFLAG_FORCE, out reboot))
                throw Win32("Installing the driver failed (is it the signed release build for this CPU?)");
        }

        public static void Enable(IList<Resolution> resolutions)
        {
            var dev = Require();
            WriteSettings(resolutions, null);
            if (dev.State == DriverState.Enabled) Pnputil("/restart-device", dev.InstanceId);
            else Pnputil("/enable-device", dev.InstanceId);
        }

        public static void Disable()
        {
            Pnputil("/disable-device", Require().InstanceId);
        }

        public static void Uninstall()
        {
            Pnputil("/remove-device", Require().InstanceId);
        }

        static DeviceInfo Require()
        {
            var dev = Find();
            if (dev == null) throw new InvalidOperationException("The virtual display driver is not installed.");
            return dev;
        }

        static void Pnputil(string verb, string instanceId)
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"),
                verb + " \"" + instanceId + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                // 3010 = success, reboot required
                if (p.ExitCode != 0 && p.ExitCode != 3010)
                    throw new InvalidOperationException("pnputil " + verb + " failed (" + p.ExitCode + "):\r\n" + output.Trim());
            }
        }

        /// <summary>
        /// Writes vdd_settings.xml with one monitor and our resolution list, keeping every other
        /// setting from an existing file (or from the one shipped in the driver package).
        /// </summary>
        public static void WriteSettings(IList<Resolution> resolutions, string templatePath)
        {
            Directory.CreateDirectory(SettingsDir);
            var doc = new XmlDocument();
            string source = File.Exists(SettingsFile) ? SettingsFile : templatePath;
            if (source != null)
            {
                try { doc.Load(source); } catch { doc = new XmlDocument(); }
            }
            if (doc.DocumentElement == null || doc.DocumentElement.Name != "vdd_settings")
            {
                doc = new XmlDocument();
                doc.AppendChild(doc.CreateXmlDeclaration("1.0", "utf-8", null));
                doc.AppendChild(doc.CreateElement("vdd_settings"));
            }
            XmlElement root = doc.DocumentElement;

            XmlElement monitors = Child(doc, root, "monitors");
            Child(doc, monitors, "count").InnerText = "1";

            XmlElement list = Child(doc, root, "resolutions");
            list.RemoveAll();
            foreach (var r in resolutions)
            {
                XmlElement e = doc.CreateElement("resolution");
                Add(doc, e, "width", r.Width.ToString());
                Add(doc, e, "height", r.Height.ToString());
                Add(doc, e, "refresh_rate", "60");
                list.AppendChild(e);
            }

            var settings = new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) };
            using (var w = XmlWriter.Create(SettingsFile, settings)) doc.Save(w);
        }

        static XmlElement Child(XmlDocument doc, XmlElement parent, string name)
        {
            var e = parent[name];
            if (e == null) { e = doc.CreateElement(name); parent.AppendChild(e); }
            return e;
        }

        static void Add(XmlDocument doc, XmlElement parent, string name, string value)
        {
            var e = doc.CreateElement(name);
            e.InnerText = value;
            parent.AppendChild(e);
        }

        static Exception Win32(string what)
        {
            int err = Marshal.GetLastWin32Error();
            return new InvalidOperationException(what + ": " + new System.ComponentModel.Win32Exception(err).Message + " (0x" + err.ToString("X") + ")");
        }
    }
}
