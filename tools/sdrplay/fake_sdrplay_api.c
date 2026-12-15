/* Stand-in for sdrplay_api.dll, used only to test SdrplayServer without an RSP.
   The structures are written from "SDRplay API Specification v3.15" (not from the proprietary header), so a mistake in the layout
   used by SdrplayNative.cs shows up here as wrong values. It serves one RSP1A ("FAKE0001") and streams a carrier at 100.1 MHz
   (amplitude 8000 of 32767) as the API would: planar short I/Q blocks from a thread at the real sample rate. Every Init/Update is
   logged on stderr with the values read from the parameter block.
   Build: gcc -shared -O2 -o sdrplay_api.dll fake_sdrplay_api.c -lm  (64-bit, MinGW) */
#include <windows.h>
#include <stdio.h>
#include <string.h>
#include <stdlib.h>
#include <math.h>

typedef enum { Success = 0, Fail = 1 } ErrT;
typedef struct { char SerNo[64]; unsigned char hwVer; int tuner; int rspDuoMode; unsigned char valid; double rspDuoSampleFreq; HANDLE dev; } DeviceT;
typedef struct { double fsHz; unsigned char syncUpdate; unsigned char reCal; } FsFreqT;
typedef struct { unsigned int sampleNum; unsigned int period; } SyncUpdateT;
typedef struct { unsigned char resetGainUpdate, resetRfUpdate, resetFsUpdate; } ResetFlagsT;
typedef struct { unsigned char rfNotchEnable, rfDabNotchEnable; } Rsp1aParamsT;
typedef struct { unsigned char extRefOutputEn; } Rsp2ParamsT;
typedef struct { int extRefOutputEn; } RspDuoParamsT;
typedef struct { unsigned char hdrEnable; unsigned char biasTEnable; int antennaSel; unsigned char rfNotchEnable; unsigned char rfDabNotchEnable; } RspDxParamsT;
typedef struct { double ppm; FsFreqT fsFreq; SyncUpdateT syncUpdate; ResetFlagsT resetFlags; int mode; unsigned int samplesPerPkt;
                 Rsp1aParamsT rsp1aParams; Rsp2ParamsT rsp2Params; RspDuoParamsT rspDuoParams; RspDxParamsT rspDxParams; } DevParamsT;
typedef struct { float curr, max, min; } GainValuesT;
typedef struct { int gRdB; unsigned char LNAstate; unsigned char syncUpdate; int minGr; GainValuesT gainVals; } GainT;
typedef struct { double rfHz; unsigned char syncUpdate; } RfFreqT;
typedef struct { unsigned char dcCal; unsigned char speedUp; int trackTime; int refreshRateTime; } DcOffsetTunerT;
typedef struct { int bwType; int ifType; int loMode; GainT gain; RfFreqT rfFreq; DcOffsetTunerT dcOffsetTuner; } TunerParamsT;
typedef struct { unsigned char DCenable, IQenable; } DcOffsetT;
typedef struct { unsigned char enable, decimationFactor, wideBandSignal; } DecimationT;
typedef struct { int enable; int setPoint_dBfs; unsigned short attack_ms, decay_ms, decay_delay_ms, decay_threshold_dB; int syncUpdate; } AgcT;
typedef struct { DcOffsetT dcOffset; DecimationT decimation; AgcT agc; int adsbMode; } ControlParamsT;
typedef struct { unsigned char biasTEnable; } Rsp1aTunerParamsT;
typedef struct { unsigned char biasTEnable; int amPortSel; int antennaSel; unsigned char rfNotchEnable; } Rsp2TunerParamsT;
typedef struct { unsigned char resetGainUpdate, resetRfUpdate; } RspDuoResetSlaveFlagsT;
typedef struct { unsigned char biasTEnable; int tuner1AmPortSel; unsigned char tuner1AmNotchEnable, rfNotchEnable, rfDabNotchEnable; RspDuoResetSlaveFlagsT resetSlaveFlags; } RspDuoTunerParamsT;
typedef struct { int hdrBw; } RspDxTunerParamsT;
typedef struct { TunerParamsT tunerParams; ControlParamsT ctrlParams; Rsp1aTunerParamsT rsp1aTunerParams; Rsp2TunerParamsT rsp2TunerParams; RspDuoTunerParamsT rspDuoTunerParams; RspDxTunerParamsT rspDxTunerParams; } RxChannelParamsT;
typedef struct { DevParamsT *devParams; RxChannelParamsT *rxChannelA; RxChannelParamsT *rxChannelB; } DeviceParamsT;
typedef struct { unsigned int firstSampleNum; int grChanged, rfChanged, fsChanged; unsigned int numSamples; } StreamCbParamsT;
typedef void (*StreamCb)(short *xi, short *xq, StreamCbParamsT *params, unsigned int numSamples, unsigned int reset, void *ctx);
typedef void (*EventCb)(int eventId, int tuner, void *params, void *ctx);
typedef struct { StreamCb a; StreamCb b; EventCb ev; } CallbackFnsT;

static DeviceParamsT g_params; static DevParamsT g_dev; static RxChannelParamsT g_chA, g_chB;
static CallbackFnsT g_cb; static void *g_ctx; static volatile int g_run; static HANDLE g_thread; static int g_selected;

#define LOG(...) do { fprintf(stderr, "[fake sdrplay] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)

__declspec(dllexport) ErrT sdrplay_api_Open(void) { LOG("Open  sizeof Device=%d DevParams=%d RxChannel=%d Tuner=%d", (int)sizeof(DeviceT), (int)sizeof(DevParamsT), (int)sizeof(RxChannelParamsT), (int)sizeof(TunerParamsT)); return Success; }
__declspec(dllexport) ErrT sdrplay_api_Close(void) { return Success; }
__declspec(dllexport) ErrT sdrplay_api_ApiVersion(float *v) { *v = getenv("FAKE_SDRPLAY_VERSION") ? (float)atof(getenv("FAKE_SDRPLAY_VERSION")) : 3.15f; return Success; }
__declspec(dllexport) ErrT sdrplay_api_LockDeviceApi(void) { return Success; }
__declspec(dllexport) ErrT sdrplay_api_UnlockDeviceApi(void) { return Success; }
__declspec(dllexport) const char *sdrplay_api_GetErrorString(int e) { return e == 0 ? "sdrplay_api_Success" : e == 14 ? "sdrplay_api_ServiceNotResponding" : "sdrplay_api_Fail"; }

__declspec(dllexport) ErrT sdrplay_api_GetDevices(DeviceT *devs, unsigned int *num, unsigned int max)
{
    *num = 0;
    if (g_selected || max < 1) return Success;
    memset(&devs[0], 0, sizeof(DeviceT));
    strcpy(devs[0].SerNo, "FAKE0001"); devs[0].hwVer = 255; devs[0].tuner = 1; devs[0].valid = 1;
    *num = 1; return Success;
}

__declspec(dllexport) ErrT sdrplay_api_SelectDevice(DeviceT *d)
{
    memset(&g_dev, 0, sizeof g_dev); memset(&g_chA, 0, sizeof g_chA); memset(&g_chB, 0, sizeof g_chB);
    g_dev.fsFreq.fsHz = 2000000.0;
    g_chA.tunerParams.bwType = 200; g_chA.tunerParams.ifType = 0; g_chA.tunerParams.loMode = 1; g_chA.tunerParams.gain.gRdB = 50;
    g_chA.tunerParams.rfFreq.rfHz = 200000000.0; g_chA.ctrlParams.agc.enable = 2; g_chA.ctrlParams.agc.setPoint_dBfs = -60;
    g_params.devParams = &g_dev; g_params.rxChannelA = &g_chA; g_params.rxChannelB = NULL;
    d->dev = (HANDLE)(size_t)0x5150; g_selected = 1; LOG("Select %s", d->SerNo); return Success;
}
__declspec(dllexport) ErrT sdrplay_api_ReleaseDevice(DeviceT *d) { g_selected = 0; LOG("Release"); return Success; }
__declspec(dllexport) ErrT sdrplay_api_GetDeviceParams(HANDLE dev, DeviceParamsT **p) { *p = &g_params; return Success; }

static DWORD WINAPI Pump(LPVOID arg)
{
    short xi[4096], xq[4096]; double phase = 0; unsigned int first = 0; LARGE_INTEGER f, t0, t; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&t0);
    double produced = 0;
    while (g_run)
    {
        double fs = g_dev.fsFreq.fsHz, off = 100100000.0 - g_chA.tunerParams.rfFreq.rfHz;
        double step = 2 * 3.14159265358979 * off / fs;
        for (int i = 0; i < 4096; i++) { xi[i] = (short)(8000 * cos(phase)); xq[i] = (short)(8000 * sin(phase)); phase += step; }
        StreamCbParamsT p = { first, 0, 0, 0, 4096 }; first += 4096;
        g_cb.a(xi, xq, &p, 4096, 0, g_ctx);
        /* events a real RSP sends: GainChange (IF gain reduction the AGC chose) about every 200 ms, and one overload at FAKE_OVERLOAD_AT seconds.
           FAKE_IFGR is the reduction at LNA state 4; each LNA step up lowers it by 6 dB (a stand-in for the AGC giving the gain back). */
        {
            static double lastEv = 0, ovAt = -1; static int ovSent = 0, ovCorr = 0; double now = (double)(t.QuadPart - t0.QuadPart) / f.QuadPart;
            QueryPerformanceCounter(&t); now = (double)(t.QuadPart - t0.QuadPart) / f.QuadPart;
            if (ovAt < -0.5) ovAt = getenv("FAKE_OVERLOAD_AT") ? atof(getenv("FAKE_OVERLOAD_AT")) : -2;
            if (now - lastEv >= 0.2 && g_cb.ev)
            {
                int base = getenv("FAKE_IFGR") ? atoi(getenv("FAKE_IFGR")) : 40; int gr = base - 6 * ((int)g_chA.tunerParams.gain.LNAstate - 4); if (gr < 20) gr = 20; if (gr > 59) gr = 59;
                struct { unsigned int gRdB, lnaGRdB; double currGain; } gp = { (unsigned int)gr, 20, 45.5 };
                g_cb.ev(0, 1, &gp, g_ctx); lastEv = now;
            }
            if (ovAt >= 0 && !ovSent && now >= ovAt) { int ov = 0; g_cb.ev(1, 1, &ov, g_ctx); ovSent = 1; }
            if (ovSent && !ovCorr && now >= ovAt + 1.0) { int ov = 1; g_cb.ev(1, 1, &ov, g_ctx); ovCorr = 1; }
        }
        produced += 4096;
        QueryPerformanceCounter(&t);
        double ahead = produced / fs - (double)(t.QuadPart - t0.QuadPart) / f.QuadPart;
        if (ahead > 0) Sleep((DWORD)(ahead * 1000));
    }
    return 0;
}

__declspec(dllexport) ErrT sdrplay_api_Init(HANDLE dev, CallbackFnsT *cb, void *ctx)
{
    LOG("Init fs=%.0f rf=%.0f bw=%d if=%d gRdB=%d LNA=%d agc=%d sp=%d att=%d dec=%d dly=%d thr=%d", g_dev.fsFreq.fsHz, g_chA.tunerParams.rfFreq.rfHz, g_chA.tunerParams.bwType, g_chA.tunerParams.ifType, g_chA.tunerParams.gain.gRdB, g_chA.tunerParams.gain.LNAstate, g_chA.ctrlParams.agc.enable, g_chA.ctrlParams.agc.setPoint_dBfs, g_chA.ctrlParams.agc.attack_ms, g_chA.ctrlParams.agc.decay_ms, g_chA.ctrlParams.agc.decay_delay_ms, g_chA.ctrlParams.agc.decay_threshold_dB);
    if (!cb || !cb->a || !cb->b || !cb->ev) return Fail;
    g_cb = *cb; g_ctx = ctx; g_run = 1; g_thread = CreateThread(NULL, 0, Pump, NULL, 0, NULL); return Success;
}
__declspec(dllexport) ErrT sdrplay_api_Uninit(HANDLE dev) { g_run = 0; if (g_thread) { WaitForSingleObject(g_thread, 2000); g_thread = NULL; } LOG("Uninit"); return Success; }
__declspec(dllexport) ErrT sdrplay_api_Update(HANDLE dev, int tuner, unsigned int reason, unsigned int ext1)
{
    LOG("Update reason=%08X tuner=%d fs=%.0f rf=%.0f bw=%d gRdB=%d LNA=%d agc=%d sp=%d att=%d dec=%d dly=%d thr=%d", reason, tuner, g_dev.fsFreq.fsHz, g_chA.tunerParams.rfFreq.rfHz, g_chA.tunerParams.bwType, g_chA.tunerParams.gain.gRdB, g_chA.tunerParams.gain.LNAstate, g_chA.ctrlParams.agc.enable, g_chA.ctrlParams.agc.setPoint_dBfs, g_chA.ctrlParams.agc.attack_ms, g_chA.ctrlParams.agc.decay_ms, g_chA.ctrlParams.agc.decay_delay_ms, g_chA.ctrlParams.agc.decay_threshold_dB);
    return Success;
}
