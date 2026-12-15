/* logging shim: faad2_drm.dll for Dream. Real faad2 (DRM) with renamed entry points + a wrapper that dumps every frame it is given. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>
#include <neaacdec.h>

extern char NeAACDecInitDRM_real(NeAACDecHandle *h, unsigned long samplerate, unsigned char channels);
extern void *NeAACDecDecode_real(NeAACDecHandle h, NeAACDecFrameInfo *info, unsigned char *buffer, unsigned long buffer_size);

static FILE *g_dump;

__declspec(dllexport) char NeAACDecInitDRM(NeAACDecHandle *h, unsigned long samplerate, unsigned char channels)
{
    const char *p = getenv("FAAD_DUMP");
    if (p) {
        if (!g_dump) g_dump = fopen(p, "ab");
        fprintf(stderr, "SHIM InitDRM rate %lu channels-mode %d -> %s\n", samplerate, channels, p);
        if (g_dump) { /* init record: len 0xFFFF, then mode, rate (3 bytes) */
            uint8_t hdr[8] = { 0xFF, 0xFF, 0, (uint8_t)channels, (uint8_t)(samplerate & 255), (uint8_t)(samplerate >> 8 & 255), (uint8_t)(samplerate >> 16 & 255), 0 };
            fwrite(hdr, 1, 8, g_dump);
        }
    }
    return NeAACDecInitDRM_real(h, samplerate, channels);
}

__declspec(dllexport) void *NeAACDecDecode(NeAACDecHandle h, NeAACDecFrameInfo *info, unsigned char *buffer, unsigned long buffer_size)
{
    if (g_dump && buffer_size >= 1) {
        uint16_t len = (uint16_t)(buffer_size - 1);
        fwrite(&len, 2, 1, g_dump); fwrite(buffer, 1, buffer_size, g_dump); fflush(g_dump);
    }
    return NeAACDecDecode_real(h, info, buffer, buffer_size);
}
