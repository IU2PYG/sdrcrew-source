/* Reference harness: decodes DRM AAC frames with libfaad (built with DRM support).
 * input : repeated records  u16le len, u8 crc, u8 data[len]
 * output: repeated records  i32 error, i32 channels, i32 samples(total), float pcm[samples]
 * usage : ref in.bin out.bin chanmode(1 mono,2 stereo,3 sbr mono,4 sbr stereo,5 sbr ps) aacrate
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>
#include <neaacdec.h>

int main(int argc, char **argv)
{
    if (argc < 5) { fprintf(stderr, "usage\n"); return 1; }
    FILE *fi = fopen(argv[1], "rb"), *fo = fopen(argv[2], "wb");
    int mode = atoi(argv[3]); unsigned long rate = (unsigned long)atol(argv[4]);
    NeAACDecHandle h = NeAACDecOpen();
    if (NeAACDecInitDRM(&h, rate, (unsigned char)mode)) { fprintf(stderr, "init failed\n"); return 2; }
    NeAACDecConfigurationPtr c = NeAACDecGetCurrentConfiguration(h);
    c->outputFormat = FAAD_FMT_FLOAT;
    if (!NeAACDecSetConfiguration(h, c)) { fprintf(stderr, "setconf failed\n"); return 3; }
    unsigned char buf[65536];
    int n = 0;
    for (;;) {
        unsigned char lb[2];
        if (fread(lb, 1, 2, fi) != 2) break;
        int len = lb[0] | (lb[1] << 8);
        if (fread(buf, 1, len + 1, fi) != (size_t)(len + 1)) break;
        /* buf: crc then data */
        NeAACDecFrameInfo info; memset(&info, 0, sizeof info);
        float *pcm = (float *)NeAACDecDecode(h, &info, buf, len + 1);
        int32_t ns = (!info.error && pcm) ? (int32_t)info.samples : 0;
        int32_t hdr[3] = { info.error, info.channels, ns };
        fwrite(hdr, 4, 3, fo);
        if (ns) fwrite(pcm, 4, ns, fo);
        n++;
    }
    fprintf(stderr, "%d frames\n", n);
    fclose(fo);
    return 0;
}
