using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace Vide
{
    internal static class Program
    {
        /// <summary>Signalled by build.ps1 to make a running Vide exit cleanly before its exe is replaced.</summary>
        public const string ExitEventName = @"Local\Vide.VirtualDesktopExtend.Exit";

        [STAThread]
        static int Main(string[] args)
        {
            // Elevated helper mode: "vide.exe --elevated <resultFile> <command> [arg] [--res=1920x1080,2560x1440]"
            if (args.Length >= 3 && args[0] == "--elevated")
            {
                string arg = null, res = null;
                for (int i = 3; i < args.Length; i++)
                {
                    if (args[i].StartsWith("--res=")) res = args[i].Substring(6);
                    else arg = args[i];
                }
                return RunElevatedCommand(args[1], args[2], arg, res);
            }

            bool created;
            using (var mutex = new Mutex(true, "Vide.VirtualDesktopExtend.SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("Vide is already running - look for its icon in the system tray.", "Vide",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(args.Length > 0 && args[0] == "--tray"));
            }
            return 0;
        }

        static int RunElevatedCommand(string resultFile, string command, string arg, string resList)
        {
            try
            {
                // The UI passes its list (presets + laptop + custom); fall back to computing it here.
                var res = Resolution.ParseList(resList) ?? Displays.OfferedResolutions();
                switch (command)
                {
                    case "install": VirtualDisplay.Install(arg, res); break;
                    case "enable": VirtualDisplay.Enable(res); break;
                    case "disable": VirtualDisplay.Disable(); break;
                    case "uninstall": VirtualDisplay.Uninstall(); break;
                    default: throw new ArgumentException("Unknown command " + command);
                }
                File.WriteAllText(resultFile, "OK");
                return 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(resultFile, ex.Message); } catch { }
                return 1;
            }
        }

        /// <summary>
        /// Re-launches this exe as administrator for one command (driver install / enable / disable).
        /// Returns null on success, otherwise an error message. Shows the normal UAC prompt.
        /// </summary>
        public static string Elevate(string command, string arg)
        {
            string resultFile = Path.Combine(Path.GetTempPath(), "vide-" + Guid.NewGuid().ToString("N") + ".txt");
            var psi = new ProcessStartInfo(Application.ExecutablePath)
            {
                Arguments = "--elevated \"" + resultFile + "\" " + command + (arg != null ? " \"" + arg + "\"" : "") +
                            " --res=" + Resolution.JoinList(Displays.OfferedResolutions()),
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    while (!p.WaitForExit(100)) Application.DoEvents();
                }
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223) return "Cancelled - administrator permission is needed for this step.";
                return ex.Message;
            }
            string result = File.Exists(resultFile) ? File.ReadAllText(resultFile) : "The administrator helper did not report back.";
            try { File.Delete(resultFile); } catch { }
            return result == "OK" ? null : result;
        }
    }
}
