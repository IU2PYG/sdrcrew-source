using System;
using System.IO;
using System.Runtime.InteropServices;
using SDRCrew.Web.Services.Rtl433;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>
    /// Software or hardware rendering of the WPF windows. The program has always drawn with the processor (software), because on some
    /// computers hardware-rendered windows stay blank; that works everywhere but costs a lot of processor time on a slow PC. The user can
    /// choose the video card in the settings (a small file in the data folder); holding Shift while the program starts forces the safe
    /// software mode, so a wrong choice can always be undone.
    /// </summary>
    public static class RenderModeSettings
    {
        private static string FilePath => Path.Combine(Rtl433SettingsStore.AppDataDir, "render_mode.txt");

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        public static bool WantsHardware
        {
            get { try { return File.Exists(FilePath) && File.ReadAllText(FilePath).Trim() == "hardware"; } catch { return false; } }
            set { try { File.WriteAllText(FilePath, value ? "hardware" : "software"); } catch { /* best effort */ } }
        }

        /// <summary>For the start-up: the saved choice, unless Shift is held.</summary>
        public static bool UseHardwareNow()
        {
            try
            {
                const int VK_SHIFT = 0x10;
                if ((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0) return false;
            }
            catch { /* no keyboard state: go on */ }
            return WantsHardware;
        }
    }
}
