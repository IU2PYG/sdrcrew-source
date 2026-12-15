/* Stand-in for libperseus-sdr.dll (same exports, no USB): a carrier at 7.150 MHz as 24-bit I/Q, paced at the chosen rate.
   Used only to test PerseusServer without a receiver.   gcc -shared -O2 -o libperseus-sdr.dll fake_libperseus.c -lm */
#include <windows.h>
#include <stdio.h>
#include <math.h>
#include <string.h>
typedef int (*cbfn)(void *buf, int size, void *extra);
static int g_rate = 2000000; static double g_f = 0; static volatile int g_run; static HANDLE g_th; static cbfn g_cb; static void *g_ex; static int g_opened;
#define LOG(...) do { fprintf(stderr, "[fake perseus] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)
__declspec(dllexport) void perseus_set_debug(int l) {}
__declspec(dllexport) int perseus_init(void) { return getenv("FAKE_PERSEUS_NONE") ? 0 : 1; }
__declspec(dllexport) int perseus_exit(void) { return 0; }
__declspec(dllexport) void *perseus_open(int n) { if (getenv("FAKE_PERSEUS_NODRIVER")) return NULL; g_opened = 1; return (void *)0x1234; }
__declspec(dllexport) int perseus_close(void *d) { LOG("close"); return 0; }
__declspec(dllexport) int perseus_firmware_download(void *d, char *f) { LOG("firmware"); return 0; }
__declspec(dllexport) int perseus_get_product_id(void *d, unsigned char *id) { memset(id, 0, 12); id[0] = 0x6B; id[1] = 0x03; return 0; } /* sn 875 */
__declspec(dllexport) int perseus_set_attenuator_in_db(void *d, int db) { LOG("attenuator %d dB", db); return 0; }
__declspec(dllexport) int perseus_set_adc(void *d, int dither, int pre) { LOG("adc dither=%d preamp=%d", dither, pre); return 0; }
__declspec(dllexport) int perseus_set_ddc_center_freq(void *d, double f, int presel) { g_f = f; LOG("freq %.0f presel=%d", f, presel); return 0; }
__declspec(dllexport) int perseus_set_sampling_rate(void *d, int r) { g_rate = r; LOG("rate %d", r); return 0; }
__declspec(dllexport) char *perseus_errorstr(void) { return getenv("FAKE_PERSEUS_NODRIVER") ? "libusb_open error -12" : "no error"; }
static DWORD WINAPI Pump(LPVOID a)
{
    unsigned char buf[12288]; double ph = 0; LARGE_INTEGER f, t0, t; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&t0); double produced = 0;
    while (g_run) {
        double step = 2 * 3.14159265358979 * (7150000.0 - g_f) / g_rate; int n = sizeof(buf) / 6;
        for (int i = 0; i < n; i++) {
            int iv = (int)(2000000 * cos(ph)), qv = (int)(2000000 * sin(ph)); ph += step;
            buf[6*i] = iv & 255; buf[6*i+1] = (iv >> 8) & 255; buf[6*i+2] = (iv >> 16) & 255;
            buf[6*i+3] = qv & 255; buf[6*i+4] = (qv >> 8) & 255; buf[6*i+5] = (qv >> 16) & 255; }
        g_cb(buf, sizeof(buf), g_ex); produced += n; QueryPerformanceCounter(&t);
        double ahead = produced / g_rate - (double)(t.QuadPart - t0.QuadPart) / f.QuadPart; if (ahead > 0) Sleep((DWORD)(ahead * 1000)); }
    return 0;
}
__declspec(dllexport) int perseus_start_async_input(void *d, unsigned size, cbfn cb, void *ex) { LOG("start size=%u", size); g_cb = cb; g_ex = ex; g_run = 1; g_th = CreateThread(NULL, 0, Pump, NULL, 0, NULL); return 0; }
__declspec(dllexport) int perseus_stop_async_input(void *d) { g_run = 0; if (g_th) { WaitForSingleObject(g_th, 2000); g_th = NULL; } LOG("stop"); return 0; }
