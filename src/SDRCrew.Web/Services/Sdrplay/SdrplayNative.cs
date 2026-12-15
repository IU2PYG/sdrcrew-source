using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace SDRCrew.Web.Services.Sdrplay
{
    // Direct P/Invoke over the SDRplay API 3.15 (sdrplay_api.dll, installed by the user from sdrplay.com: proprietary, not bundled).
    // The structures follow "SDRplay API Specification v3.15" field by field; a SoapySDR module built for an older API
    // (the bundled one was from 2021, API 3.07) reads these structures with another layout, which is why SDRplay is driven here.
    internal static unsafe class SdrplayNative
    {
        public const float SupportedApi = 3.15f;

        public const int Success = 0, ServiceNotResponding = 14, StartPending = 15;
        public const uint Update_Dev_Fs = 0x1, Update_Dev_Ppm = 0x2, Update_Tuner_Gr = 0x8000, Update_Tuner_Frf = 0x20000, Update_Tuner_BwType = 0x40000, Update_Ctrl_Agc = 0x1000000, Update_Ctrl_OverloadMsgAck = 0x4000000;
        public const int Tuner_Neither = 0, Tuner_A = 1, Tuner_B = 2;
        public const int RspDuoMode_Single_Tuner = 1, RspDuoMode_Master = 4;
        public const int AgcDisable = 0, Agc50Hz = 2, AgcCtrlEn = 4;       // 4 = "latest AGC scheme": uses the attack / decay / set point fields
        public const int IfZero = 0;
        public const int Event_GainChange = 0, Event_PowerOverloadChange = 1, Event_DeviceRemoved = 2, Event_DeviceFailure = 4;

        [StructLayout(LayoutKind.Sequential)]
        public struct DeviceT
        {
            public fixed byte SerNo[64];
            public byte hwVer;
            public int tuner;
            public int rspDuoMode;
            public byte valid;
            public double rspDuoSampleFreq;
            public IntPtr dev;
        }

        [StructLayout(LayoutKind.Sequential)] public struct FsFreqT { public double fsHz; public byte syncUpdate; public byte reCal; }
        [StructLayout(LayoutKind.Sequential)] public struct SyncUpdateT { public uint sampleNum; public uint period; }
        [StructLayout(LayoutKind.Sequential)] public struct ResetFlagsT { public byte resetGainUpdate, resetRfUpdate, resetFsUpdate; }
        [StructLayout(LayoutKind.Sequential)] public struct Rsp1aParamsT { public byte rfNotchEnable, rfDabNotchEnable; }
        [StructLayout(LayoutKind.Sequential)] public struct Rsp2ParamsT { public byte extRefOutputEn; }
        [StructLayout(LayoutKind.Sequential)] public struct RspDuoParamsT { public int extRefOutputEn; }
        [StructLayout(LayoutKind.Sequential)] public struct RspDxParamsT { public byte hdrEnable, biasTEnable; public int antennaSel; public byte rfNotchEnable, rfDabNotchEnable; }

        [StructLayout(LayoutKind.Sequential)]
        public struct DevParamsT
        {
            public double ppm;
            public FsFreqT fsFreq;
            public SyncUpdateT syncUpdate;
            public ResetFlagsT resetFlags;
            public int mode;
            public uint samplesPerPkt;
            public Rsp1aParamsT rsp1aParams;
            public Rsp2ParamsT rsp2Params;
            public RspDuoParamsT rspDuoParams;
            public RspDxParamsT rspDxParams;
        }

        [StructLayout(LayoutKind.Sequential)] public struct GainValuesT { public float curr, max, min; }
        [StructLayout(LayoutKind.Sequential)] public struct GainT { public int gRdB; public byte LNAstate; public byte syncUpdate; public int minGr; public GainValuesT gainVals; }
        [StructLayout(LayoutKind.Sequential)] public struct RfFreqT { public double rfHz; public byte syncUpdate; }
        [StructLayout(LayoutKind.Sequential)] public struct DcOffsetTunerT { public byte dcCal, speedUp; public int trackTime, refreshRateTime; }

        [StructLayout(LayoutKind.Sequential)]
        public struct TunerParamsT
        {
            public int bwType, ifType, loMode;
            public GainT gain;
            public RfFreqT rfFreq;
            public DcOffsetTunerT dcOffsetTuner;
        }

        [StructLayout(LayoutKind.Sequential)] public struct DcOffsetT { public byte DCenable, IQenable; }
        [StructLayout(LayoutKind.Sequential)] public struct DecimationT { public byte enable, decimationFactor, wideBandSignal; }
        [StructLayout(LayoutKind.Sequential)] public struct AgcT { public int enable; public int setPoint_dBfs; public ushort attack_ms, decay_ms, decay_delay_ms, decay_threshold_dB; public int syncUpdate; }
        [StructLayout(LayoutKind.Sequential)] public struct ControlParamsT { public DcOffsetT dcOffset; public DecimationT decimation; public AgcT agc; public int adsbMode; }
        [StructLayout(LayoutKind.Sequential)] public struct Rsp1aTunerParamsT { public byte biasTEnable; }
        [StructLayout(LayoutKind.Sequential)] public struct Rsp2TunerParamsT { public byte biasTEnable; public int amPortSel; public int antennaSel; public byte rfNotchEnable; }
        [StructLayout(LayoutKind.Sequential)] public struct RspDuoResetSlaveFlagsT { public byte resetGainUpdate, resetRfUpdate; }
        [StructLayout(LayoutKind.Sequential)] public struct RspDuoTunerParamsT { public byte biasTEnable; public int tuner1AmPortSel; public byte tuner1AmNotchEnable, rfNotchEnable, rfDabNotchEnable; public RspDuoResetSlaveFlagsT resetSlaveFlags; }
        [StructLayout(LayoutKind.Sequential)] public struct RspDxTunerParamsT { public int hdrBw; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RxChannelParamsT
        {
            public TunerParamsT tunerParams;
            public ControlParamsT ctrlParams;
            public Rsp1aTunerParamsT rsp1aTunerParams;
            public Rsp2TunerParamsT rsp2TunerParams;
            public RspDuoTunerParamsT rspDuoTunerParams;
            public RspDxTunerParamsT rspDxTunerParams;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DeviceParamsT { public DevParamsT* devParams; public RxChannelParamsT* rxChannelA; public RxChannelParamsT* rxChannelB; }

        [StructLayout(LayoutKind.Sequential)] public struct StreamCbParamsT { public uint firstSampleNum; public int grChanged, rfChanged, fsChanged; public uint numSamples; }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void StreamCallback(short* xi, short* xq, StreamCbParamsT* p, uint numSamples, uint reset, IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void EventCallback(int eventId, int tuner, IntPtr p, IntPtr ctx);

        [StructLayout(LayoutKind.Sequential)] public struct CallbackFnsT { public IntPtr StreamA, StreamB, Event; }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnVoid();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnApiVersion(float* v);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnGetDevices(DeviceT* devs, uint* num, uint max);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnDevice(DeviceT* dev);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnGetParams(IntPtr dev, DeviceParamsT** p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnInit(IntPtr dev, CallbackFnsT* cb, IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnHandle(IntPtr dev);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnUpdate(IntPtr dev, int tuner, uint reason, uint reasonExt1);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr FnErrStr(int err);

        private static IntPtr _lib;
        private static FnVoid? _open, _close, _lock, _unlock;
        private static FnApiVersion? _apiVersion;
        private static FnGetDevices? _getDevices;
        private static FnDevice? _select, _release;
        private static FnGetParams? _getParams;
        private static FnInit? _init;
        private static FnHandle? _uninit;
        private static FnUpdate? _update;
        private static FnErrStr? _errStr;
        private static bool _opened;
        private static string? _loadError;
        private static readonly object Gate = new();
        public static string? LoadedFrom { get; private set; }
        public static float ApiVersion { get; private set; }

        /// <summary>Where the SDRplay API installer puts sdrplay_api.dll (registry key of the service, then the default folders). SDRPLAY_API_DIR overrides (tests).</summary>
        public static IEnumerable<string> Candidates()
        {
            var env = Environment.GetEnvironmentVariable("SDRPLAY_API_DIR");
            if (!OperatingSystem.IsWindows())
            {
                // Linux and macOS: the installer of the manufacturer puts libsdrplay_api in /usr/local/lib (the file keeps its version: .so.3 / .dylib)
                var names = NativeLocator.FileNames("sdrplay_api").Concat(new[] { "libsdrplay_api.so.3", "libsdrplay_api.so.3.15" }).ToArray();
                var dirs = new List<string>(); if (!string.IsNullOrWhiteSpace(env)) dirs.Add(env); dirs.AddRange(NativeLocator.SearchDirs());
                foreach (var d in dirs) foreach (var n in names) yield return Path.Combine(d, n);
                yield break;
            }
            if (!string.IsNullOrWhiteSpace(env)) { yield return Path.Combine(env, "sdrplay_api.dll"); yield return Path.Combine(env, "x64", "sdrplay_api.dll"); }
            string? dir = null;
            try { dir = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\SDRplay\Service\API", "Install_Dir", null) as string; } catch { }
            if (!string.IsNullOrWhiteSpace(dir)) yield return Path.Combine(dir, "x64", "sdrplay_api.dll");
            foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetEnvironmentVariable("ProgramW6432") ?? "" })
                if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, "SDRplay", "API", "x64", "sdrplay_api.dll");
        }

        public static string? FindDll()
        {
            foreach (var c in Candidates()) if (File.Exists(c)) return c;
            return null;
        }

        /// <summary>Loads the API, checks its version and opens it (once for the life of the process). Returns null if all is well, else the reason.</summary>
        public static string? EnsureOpen()
        {
            lock (Gate)
            {
                if (_opened) return null;
                if (_loadError != null && _lib == IntPtr.Zero && FindDll() == null) return _loadError;
                if (_lib == IntPtr.Zero)
                {
                    var path = FindDll();
                    if (path == null)
                        return _loadError = Loc.T("API SDRplay non installata: scaricala e installala da sdrplay.com (SDRplay API / Driver), poi riavvia SDRCrew.", "SDRplay API not installed: download and install it from sdrplay.com (SDRplay API / Driver), then restart SDRCrew.");
                    try
                    {
                        _lib = NativeLibrary.Load(path);
                        T Get<T>(string n) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_lib, n));
                        _open = Get<FnVoid>("sdrplay_api_Open"); _close = Get<FnVoid>("sdrplay_api_Close"); _lock = Get<FnVoid>("sdrplay_api_LockDeviceApi"); _unlock = Get<FnVoid>("sdrplay_api_UnlockDeviceApi");
                        _apiVersion = Get<FnApiVersion>("sdrplay_api_ApiVersion"); _getDevices = Get<FnGetDevices>("sdrplay_api_GetDevices");
                        _select = Get<FnDevice>("sdrplay_api_SelectDevice"); _release = Get<FnDevice>("sdrplay_api_ReleaseDevice");
                        _getParams = Get<FnGetParams>("sdrplay_api_GetDeviceParams"); _init = Get<FnInit>("sdrplay_api_Init");
                        _uninit = Get<FnHandle>("sdrplay_api_Uninit"); _update = Get<FnUpdate>("sdrplay_api_Update"); _errStr = Get<FnErrStr>("sdrplay_api_GetErrorString");
                        LoadedFrom = path;
                    }
                    catch (Exception ex)
                    {
                        _lib = IntPtr.Zero;
                        return _loadError = Loc.T("Impossibile caricare l'API SDRplay (", "Cannot load the SDRplay API (") + path + "): " + ex.Message;
                    }
                }
                var rc = _open!();
                if (rc != Success)
                    return Loc.T("Il servizio SDRplay non risponde (", "The SDRplay service does not answer (") + ErrorText(rc) + Loc.T("). Riavvia il servizio «SDRplay API Service» da Servizi di Windows, o reinstalla l'API.", "). Restart the \"SDRplay API Service\" from Windows Services, or reinstall the API.");
                float v = 0;
                rc = _apiVersion!(&v);
                ApiVersion = v;
                if (rc != Success || Math.Abs(v - SupportedApi) > 0.005f)
                {
                    // the structures below are those of 3.15: another version would be read with a wrong layout
                    return Loc.T($"API SDRplay versione {v:0.00}: SDRCrew richiede la {SupportedApi:0.00}. Installa l'ultima da sdrplay.com.", $"SDRplay API version {v:0.00}: SDRCrew needs {SupportedApi:0.00}. Install the latest from sdrplay.com.");
                }
                _opened = true;
                return null;
            }
        }

        /// <summary>The specification wants sdrplay_api_Close to be the last call, or the service can be left in an unknown state.</summary>
        public static void CloseApi()
        {
            lock (Gate)
            {
                if (!_opened) return;
                try { _close?.Invoke(); } catch { }
                _opened = false;
            }
        }

        public static string ErrorText(int err)
        {
            try { var p = _errStr?.Invoke(err) ?? IntPtr.Zero; if (p != IntPtr.Zero) return Marshal.PtrToStringAnsi(p) ?? err.ToString(); } catch { }
            return err.ToString();
        }

        public static string ModelName(byte hwVer) => hwVer switch
        {
            1 => "RSP1", 255 => "RSP1A", 2 => "RSP2", 3 => "RSPduo", 4 => "RSPdx", 6 => "RSP1B", 7 => "RSPdx-R2", _ => "RSP",
        };

        public static byte HwVerOf(string model) => model switch
        {
            "RSP1" => 1, "RSP1A" => 255, "RSP2" => 2, "RSPduo" => 3, "RSPdx" => 4, "RSP1B" => 6, "RSPdx-R2" => 7, _ => 0,
        };

        public static string Serial(DeviceT* d) => Marshal.PtrToStringAnsi((IntPtr)d->SerNo) ?? "";

        /// <summary>The RSPs attached and free: (serial, model).</summary>
        public static List<(string Serial, string Model)> List(out string? problem)
        {
            var res = new List<(string, string)>();
            problem = EnsureOpen();
            if (problem != null) return res;
            lock (Gate)
            {
                _lock!();
                try
                {
                    var devs = stackalloc DeviceT[16]; uint n = 0;
                    var rc = _getDevices!(devs, &n, 16);
                    if (rc != Success) { problem = ErrorText(rc); return res; }
                    for (var i = 0; i < n && i < 16; i++) res.Add((Serial(devs + i), ModelName(devs[i].hwVer)));
                }
                finally { _unlock!(); }
            }
            return res;
        }

        /// <summary>Selects the RSP with this serial and returns its handle and parameter block.</summary>
        public static string? Select(string serial, out DeviceT device, out DeviceParamsT* parms, int duoTuner = Tuner_A)
        {
            device = default; parms = null;
            var problem = EnsureOpen();
            if (problem != null) return problem;
            lock (Gate)
            {
                _lock!();
                try
                {
                    var devs = stackalloc DeviceT[16]; uint n = 0;
                    var rc = _getDevices!(devs, &n, 16);
                    if (rc != Success) return ErrorText(rc);
                    DeviceT* pick = null;
                    for (var i = 0; i < n && i < 16; i++) if (Serial(devs + i) == serial) { pick = devs + i; break; }
                    if (pick == null) return Loc.T("Ricevitore SDRplay non trovato (occupato da un altro programma, come SDRuno o SDRconnect?).", "SDRplay receiver not found (is it used by another program, like SDRuno or SDRconnect?).");
                    if (pick->hwVer == 3)       // RSPduo: single tuner A, if the master side is free
                    {
                        if ((pick->rspDuoMode & RspDuoMode_Master) == 0) return Loc.T("L'RSPduo è già usato come «slave» da un altro programma.", "The RSPduo is already used as a slave by another program.");
                        pick->tuner = duoTuner; pick->rspDuoMode = RspDuoMode_Single_Tuner;
                    }
                    rc = _select!(pick);
                    if (rc != Success) return Loc.T("Impossibile aprire l'SDRplay: ", "Cannot open the SDRplay: ") + ErrorText(rc);
                    device = *pick;
                    DeviceParamsT* p = null;
                    rc = _getParams!(pick->dev, &p);
                    if (rc != Success || p == null) { _release!(pick); return Loc.T("Parametri dell'SDRplay non disponibili: ", "SDRplay parameters not available: ") + ErrorText(rc); }
                    parms = p;
                    return null;
                }
                finally { _unlock!(); }
            }
        }

        public static int Init(IntPtr dev, CallbackFnsT* cb) => _init!(dev, cb, IntPtr.Zero);
        public static int Uninit(IntPtr dev) => _uninit!(dev);
        public static int Update(IntPtr dev, int tuner, uint reason) => _update!(dev, tuner, reason, 0);
        public static int UpdateExt(IntPtr dev, int tuner, uint reason, uint reasonExt1) => _update!(dev, tuner, reason, reasonExt1);

        // update reasons for the antenna power and the notch filters (sdrplay_api_dev.h, API 3.15)
        public const uint Update_Rsp1a_BiasT = 0x10, Update_Rsp1a_RfNotch = 0x20, Update_Rsp1a_RfDabNotch = 0x40;
        public const uint Update_Rsp2_BiasT = 0x80, Update_Rsp2_RfNotch = 0x400;
        public const uint Update_RspDuo_BiasT = 0x08000000, Update_RspDuo_RfNotch = 0x40000000, Update_RspDuo_RfDabNotch = 0x80000000;
        public const uint Update_Ext1_RspDx_BiasT = 0x2, Update_Ext1_RspDx_RfNotch = 0x8, Update_Ext1_RspDx_RfDabNotch = 0x10;
        public const uint Update_Rsp2_AmPortSelect = 0x100, Update_Rsp2_AntennaControl = 0x200, Update_Rsp2_ExtRefControl = 0x800, Update_RspDuo_ExtRefControl = 0x1000, Update_RspDuo_AmPortSelect = 0x10000000;
        public const uint Update_Ext1_RspDx_AntennaControl = 0x4;
        public const int Rsp2_Antenna_A = 5, Rsp2_Antenna_B = 6;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSwapTuner(IntPtr dev, int* currentTuner, int tuner1AmPortSel);
        /// <summary>RSPduo in single-tuner mode: switch the active tuner (sdrplay_api_SwapRspDuoActiveTuner); tuner1AmPortSel 1 = Hi-Z port of tuner 1, 0 = 50 ohm.</summary>
        public static int SwapDuoTuner(IntPtr dev, ref int tuner, int amPort)
        {
            var fn = Marshal.GetDelegateForFunctionPointer<FnSwapTuner>(NativeLibrary.GetExport(_lib, "sdrplay_api_SwapRspDuoActiveTuner"));
            int t = tuner;
            var rc = fn(dev, &t, amPort);
            tuner = t;
            return rc;
        }
        public static void Release(ref DeviceT d) { fixed (DeviceT* p = &d) _release!(p); }
    }
}
