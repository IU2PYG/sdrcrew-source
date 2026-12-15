using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SDRCrew.Web.Services
{
    // Minimal P/Invoke surface over the bundled rtl-sdr-blog librtlsdr (rtlsdr.dll, see
    // tools/rtl-sdr/README-rtl-sdr.txt) - only what RtlDeviceServer needs. Resolved from the same
    // folder as AppPaths.RtlTcpExe/RtlFmExe; libusb is statically linked into this build, so no
    // separate libusb-1.0.dll to load.
    internal static unsafe class RtlSdrNative
    {
        private const string Lib = "rtlsdr";

        static RtlSdrNative()
        {
            NativeResolver.Register(Lib, Load);
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string path);

        private static IntPtr Load()
        {
            // the bundled build (rtl-sdr folder), then the places of the system (Linux: /usr/lib…, macOS: Homebrew)
            var path = NativeLocator.Find("rtlsdr", "rtl-sdr");
            if (path == null)
            {
                // last try: the system's own loader (a library installed in a place we do not know, LD_LIBRARY_PATH, DYLD_LIBRARY_PATH)
                foreach (var n in NativeLocator.FileNames("rtlsdr")) if (NativeLibrary.TryLoad(n, out var h)) return h;
                return IntPtr.Zero;
            }
            // Windows: so rtlsdr.dll finds pthreadVC2.dll/msvcr100.dll next to it
            if (OperatingSystem.IsWindows()) { var dir = Path.GetDirectoryName(path); if (!string.IsNullOrEmpty(dir)) SetDllDirectory(dir); }
            return NativeLibrary.Load(path);
        }

        public static bool IsAvailable
        {
            get
            {
                try { rtlsdr_get_device_count(); return true; }
                catch (DllNotFoundException) { return false; }
                catch (EntryPointNotFoundException) { return false; }
            }
        }

        [DllImport(Lib)] public static extern uint rtlsdr_get_device_count();
        [DllImport(Lib)] public static extern IntPtr rtlsdr_get_device_name(uint index);
        [DllImport(Lib)] public static extern int rtlsdr_get_device_usb_strings(uint index, byte[] manufact, byte[] product, byte[] serial);
        [DllImport(Lib)] public static extern int rtlsdr_open(out IntPtr dev, uint index);
        [DllImport(Lib)] public static extern int rtlsdr_close(IntPtr dev);
        [DllImport(Lib)] public static extern int rtlsdr_set_center_freq(IntPtr dev, uint freq);
        [DllImport(Lib)] public static extern int rtlsdr_set_sample_rate(IntPtr dev, uint rate);
        [DllImport(Lib)] public static extern int rtlsdr_set_freq_correction(IntPtr dev, int ppm);
        [DllImport(Lib)] public static extern int rtlsdr_set_tuner_gain_mode(IntPtr dev, int manual);
        [DllImport(Lib)] public static extern int rtlsdr_set_tuner_gain(IntPtr dev, int gainTenthsDb);
        [DllImport(Lib)] public static extern int rtlsdr_set_agc_mode(IntPtr dev, int on);
        [DllImport(Lib)] public static extern int rtlsdr_set_direct_sampling(IntPtr dev, int on);
        [DllImport(Lib)] public static extern int rtlsdr_set_offset_tuning(IntPtr dev, int on);
        [DllImport(Lib)] public static extern int rtlsdr_set_bias_tee(IntPtr dev, int on);
        [DllImport(Lib)] public static extern int rtlsdr_set_and_get_tuner_bandwidth(IntPtr dev, uint bw, out uint appliedBw, int apply);
        [DllImport(Lib)] public static extern int rtlsdr_get_tuner_type(IntPtr dev);
        [DllImport(Lib)] public static extern int rtlsdr_get_tuner_gains(IntPtr dev, int* gains);
        [DllImport(Lib)] public static extern int rtlsdr_reset_buffer(IntPtr dev);
        [DllImport(Lib)] public static extern int rtlsdr_read_sync(IntPtr dev, byte* buf, int len, out int nRead);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ReadAsyncCallback(byte* buf, uint len, IntPtr ctx);
        [DllImport(Lib)] public static extern int rtlsdr_read_async(IntPtr dev, ReadAsyncCallback cb, IntPtr ctx, uint bufNum, uint bufLen);
        public static int GainCount(IntPtr dev) => rtlsdr_get_tuner_gains(dev, null);

        // "Manufacturer, Product, SN: serial" - opens the device transiently, so it fails (null)
        // while something else (e.g. the hub) has it open.
        public static string? UsbDescription(uint index)
        {
            var m = new byte[256]; var p = new byte[256]; var sn = new byte[256];
            if (rtlsdr_get_device_usb_strings(index, m, p, sn) != 0) return null;
            static string Str(byte[] b) { var n = Array.IndexOf(b, (byte)0); return System.Text.Encoding.ASCII.GetString(b, 0, n < 0 ? b.Length : n); }
            return $"{Str(m)}, {Str(p)}, SN: {Str(sn)}";
        }

        /// <summary>The USB strings of a dongle: "manufacturer, product, SN: serial" and the serial alone; null when they cannot be read (device open elsewhere).</summary>
        public static (string Description, string Serial)? UsbStrings(uint index)
        {
            var m = new byte[256]; var p = new byte[256]; var sn = new byte[256];
            if (rtlsdr_get_device_usb_strings(index, m, p, sn) != 0) return null;
            static string Str(byte[] b) { var n = Array.IndexOf(b, (byte)0); return System.Text.Encoding.ASCII.GetString(b, 0, n < 0 ? b.Length : n); }
            return ($"{Str(m)}, {Str(p)}, SN: {Str(sn)}", Str(sn));
        }

        public static string? DeviceName(uint index)
        {
            var p = rtlsdr_get_device_name(index);
            return p == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(p);
        }
    }
}
