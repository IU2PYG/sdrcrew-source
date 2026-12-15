using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SDRCrew.Web.Services.Perseus
{
    // P/Invoke over libperseus-sdr (Microtelecom, LGPL-2.1+; source and build notes in tools/perseus-native). The library talks to the receiver
    // through libusb (WinUSB on Windows), loads the firmware of its USB chip and the FPGA image itself (both are inside the DLL), and delivers
    // 24-bit I/Q: no ExtIO plug-in, no perseususb.dll, no 32-bit helper and no V5 licence are needed. The receiver only has to be bound to
    // WinUSB (what the Perseus V5 software's driver does).
    internal static unsafe class PerseusNative
    {
        private delegate int FnInit(); private delegate int FnExit(); private delegate IntPtr FnOpen(int n); private delegate int FnClose(IntPtr d);
        private delegate int FnFirmware(IntPtr d, IntPtr name); private delegate int FnProdId(IntPtr d, byte* id);
        private delegate int FnInt(IntPtr d, int a); private delegate int FnInt2(IntPtr d, int a, int b); private delegate int FnFreq(IntPtr d, double f, int presel);
        private delegate int FnStart(IntPtr d, uint size, IntPtr cb, IntPtr extra); private delegate int FnStop(IntPtr d);
        private delegate IntPtr FnErr(); private delegate void FnDebug(int l); private delegate int FnRates(IntPtr d, int* buf, uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int InputCallback(IntPtr buf, int size, IntPtr extra);

        public static readonly object Gate = new();
        private static IntPtr _lib;
        private static string? _loadError;
        private static FnInit? _init; private static FnExit? _exit; private static FnOpen? _open; private static FnClose? _close; private static FnFirmware? _firmware;
        private static FnProdId? _prodId; private static FnInt? _setAtt; private static FnInt2? _setAdc; private static FnFreq? _setFreq; private static FnInt? _setRate;
        private static FnStart? _start; private static FnStop? _stop; private static FnErr? _errStr; private static FnDebug? _debug; private static FnRates? _getRates;
        /// <summary>True while a receiver is open: the library keeps global state, so nothing else may call init/exit then.</summary>
        public static bool InUse { get; set; }

        /// <summary>The sample rates the receiver reported when it was opened (null until then).</summary>
        public static int[]? Rates { get; private set; }

        public static string Folder => Path.Combine(AppContext.BaseDirectory, "perseus");

        /// <summary>Loads the DLL (once). Null if all is well, else the reason.</summary>
        public static string? EnsureLoaded()
        {
            lock (Gate)
            {
                if (_lib != IntPtr.Zero) return null;
                var dll = Path.Combine(Folder, "libperseus-sdr.dll");
                if (!File.Exists(dll)) return _loadError = Loc.T("libperseus-sdr.dll non trovata (installazione danneggiata?).", "libperseus-sdr.dll not found (damaged installation?).");
                try
                {
                    var usb = Path.Combine(Folder, "libusb-1.0.dll");
                    if (File.Exists(usb)) NativeLibrary.Load(usb);               // its dependency first, by full path
                    _lib = NativeLibrary.Load(dll);
                    T Get<T>(string n) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_lib, n));
                    _init = Get<FnInit>("perseus_init"); _exit = Get<FnExit>("perseus_exit"); _open = Get<FnOpen>("perseus_open"); _close = Get<FnClose>("perseus_close");
                    _firmware = Get<FnFirmware>("perseus_firmware_download"); _prodId = Get<FnProdId>("perseus_get_product_id");
                    _setAtt = Get<FnInt>("perseus_set_attenuator_in_db"); _setAdc = Get<FnInt2>("perseus_set_adc"); _setFreq = Get<FnFreq>("perseus_set_ddc_center_freq");
                    _setRate = Get<FnInt>("perseus_set_sampling_rate"); _start = Get<FnStart>("perseus_start_async_input"); _stop = Get<FnStop>("perseus_stop_async_input");
                    _errStr = Get<FnErr>("perseus_errorstr"); _debug = Get<FnDebug>("perseus_set_debug");
                    try { _getRates = Get<FnRates>("perseus_get_sampling_rates"); } catch { _getRates = null; }   // older builds of the library lack it
                    _debug(0);
                    return null;
                }
                catch (Exception ex) { _lib = IntPtr.Zero; return _loadError = Loc.T("Impossibile caricare libperseus-sdr.dll: ", "Cannot load libperseus-sdr.dll: ") + ex.Message; }
            }
        }

        public static string LastError() { try { var p = _errStr?.Invoke() ?? IntPtr.Zero; return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p) ?? ""; } catch { return ""; } }

        /// <summary>How many Perseus receivers are on the USB bus right now (nothing is opened). -1: the library is not usable.</summary>
        public static int Count()
        {
            if (EnsureLoaded() != null) return -1;
            lock (Gate)
            {
                if (InUse) return 1;
                try { var n = _init!(); _exit!(); return Math.Max(n, 0); } catch { return -1; }
            }
        }

        /// <summary>Opens the first receiver and loads firmware and FPGA. Returns null and the handle, or the reason in <paramref name="error"/>.</summary>
        public static IntPtr Open(out string error, out int serial)
        {
            // The firmware step sometimes fails on the first try (the device still re-enumerating after the previous program or run:
            // "failed to read device eeprom") and works at once on the next: try again a couple of times before giving up
            var h = OpenOnce(out error, out serial, out var firmwareFailed);
            for (var attempt = 2; h == IntPtr.Zero && firmwareFailed && attempt <= 3; attempt++)
            {
                AppLog.Write("Perseus", $"firmware: {error} - nuovo tentativo {attempt}/3");
                System.Threading.Thread.Sleep(1500);
                h = OpenOnce(out error, out serial, out firmwareFailed);
            }
            return h;
        }

        private static IntPtr OpenOnce(out string error, out int serial, out bool firmwareFailed)
        {
            error = ""; serial = 0; firmwareFailed = false;
            var load = EnsureLoaded(); if (load != null) { error = load; return IntPtr.Zero; }
            lock (Gate)
            {
                var n = _init!();
                if (n <= 0)
                {
                    _exit!();
                    error = Loc.T("Perseus non trovato sulla USB: controlla il cavo e l'alimentazione, e che non lo stia usando un altro programma.", "Perseus not found on USB: check the cable and the power, and that no other program is using it.");
                    return IntPtr.Zero;
                }
                var h = _open!(0);
                if (h == IntPtr.Zero)
                {
                    var why = LastError(); _exit!();
                    error = Loc.T("Perseus trovato ma Windows non lo lascia aprire (", "Perseus found but Windows does not let it open (") + why + Loc.T("). Serve il driver WinUSB: è quello installato dal software Perseus V5 di Microtelecom; altrimenti il programma Zadig, scegliendo WinUSB per il Perseus.", "). It needs the WinUSB driver: the one installed by Microtelecom's Perseus V5 software; otherwise the Zadig program, choosing WinUSB for the Perseus.");
                    return IntPtr.Zero;
                }
                var rc = _firmware!(h, IntPtr.Zero);
                if (rc < 0)
                {
                    var why = LastError(); _close!(h); _exit!();
                    error = Loc.T("Impossibile caricare il firmware nel Perseus (", "Cannot load the firmware into the Perseus (") + why + ")";
                    firmwareFailed = true;
                    return IntPtr.Zero;
                }
                byte* id = stackalloc byte[12];
                if (_prodId!(h, id) == 0) serial = id[0] | (id[1] << 8);
                // the sample rates this receiver offers come from the library itself (one FPGA image each), as SDR++ and SDRangel do:
                // a list written down by hand could ask for a rate the library silently maps to another one
                try
                {
                    if (_getRates != null)
                    {
                        var buf = stackalloc int[32];
                        for (var i = 0; i < 32; i++) buf[i] = 0;
                        if (_getRates(h, buf, 32) == 0)
                        {
                            var list = new System.Collections.Generic.List<int>();
                            for (var i = 0; i < 32 && buf[i] > 0; i++) list.Add(buf[i]);
                            if (list.Count > 0) { list.Sort(); Rates = list.ToArray(); }
                        }
                    }
                }
                catch { /* keep the built-in list */ }
                InUse = true;
                return h;
            }
        }

        public static void Close(IntPtr h)
        {
            lock (Gate)
            {
                try { _close!(h); } catch { }
                try { _exit!(); } catch { }
                InUse = false;
            }
        }

        public static int SetRate(IntPtr h, int rate) => _setRate!(h, rate);
        public static int SetAdc(IntPtr h, bool dither, bool preamp) => _setAdc!(h, dither ? 1 : 0, preamp ? 1 : 0);
        public static int SetAttenuator(IntPtr h, int db) => _setAtt!(h, db);
        public static int SetFrequency(IntPtr h, double hz, bool preselector) => _setFreq!(h, hz, preselector ? 1 : 0);
        public static int Start(IntPtr h, InputCallback cb) => _start!(h, 12288, Marshal.GetFunctionPointerForDelegate(cb), IntPtr.Zero);
        public static int Stop(IntPtr h) => _stop!(h);
    }
}
