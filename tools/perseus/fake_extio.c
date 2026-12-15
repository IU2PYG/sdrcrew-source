// A stand-in for ExtIO_Perseus.dll, only to test perseus-host without a Perseus (built 64-bit with MinGW: tests/not shipped).
// 24-bit samples (type 4), 2 MS/s, a carrier at 7.100 MHz absolute; the LO moves in 10 kHz steps like a receiver that cannot tune exactly.
#include <windows.h>
#include <math.h>
#include <stdlib.h>
#include <string.h>
typedef void (__stdcall *CB)(int cnt, int status, float iq, void *data);
static CB cb; static volatile long lo = 7000000; static volatile int running = 0; static HANDLE th;
#define SR 2000000
#define SIGHZ 7100000.0
static DWORD WINAPI worker(LPVOID p) {
    double ph = 0; unsigned char *buf = (unsigned char *)malloc(60000 * 6);
    LARGE_INTEGER f, t0, t; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&t0); long long made = 0;
    while (running) {
        QueryPerformanceCounter(&t); double el = (double)(t.QuadPart - t0.QuadPart) / f.QuadPart; long long due = (long long)(el * SR);
        int n = (int)(due - made); if (n < 5000) { Sleep(2); continue; } if (n > 60000) n = 60000;
        double w = 2 * 3.14159265358979 * (SIGHZ - (double)lo) / SR;
        for (int i = 0; i < n; i++) {
            int ri = (int)(cos(ph) * 0.1 * 8388607), qi = (int)(sin(ph) * 0.1 * 8388607); ph += w;
            buf[6*i] = ri & 255; buf[6*i+1] = (ri >> 8) & 255; buf[6*i+2] = (ri >> 16) & 255;
            buf[6*i+3] = qi & 255; buf[6*i+4] = (qi >> 8) & 255; buf[6*i+5] = (qi >> 16) & 255;
        }
        made += n; if (cb) cb(n, 0, 0.0f, buf);
    }
    free(buf); return 0;
}
__declspec(dllexport) BOOL __stdcall InitHW(char *name, char *model, int *type) { strcpy(name, "FakePerseus"); strcpy(model, "test"); *type = 4; return TRUE; }
__declspec(dllexport) BOOL __stdcall OpenHW(void) { return TRUE; }
__declspec(dllexport) void __stdcall CloseHW(void) {}
__declspec(dllexport) int __stdcall StartHW(long freq) { lo = (freq / 10000) * 10000; running = 1; th = CreateThread(NULL, 0, worker, NULL, 0, NULL); return 20000; }
__declspec(dllexport) void __stdcall StopHW(void) { running = 0; if (th) { WaitForSingleObject(th, 2000); CloseHandle(th); th = NULL; } }
__declspec(dllexport) void __stdcall SetCallback(CB c) { cb = c; }
__declspec(dllexport) int __stdcall SetHWLO(long f) { lo = (f / 10000) * 10000; return 0; }
__declspec(dllexport) long __stdcall GetHWLO(void) { return lo; }
__declspec(dllexport) long __stdcall GetHWSR(void) { return SR; }
__declspec(dllexport) int __stdcall GetStatus(void) { return 0; }
__declspec(dllexport) void __stdcall ShowGUI(void) {}
__declspec(dllexport) void __stdcall HideGUI(void) {}
