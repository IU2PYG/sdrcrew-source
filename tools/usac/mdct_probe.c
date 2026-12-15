#include <stdio.h>
#include <string.h>
#include <math.h>
typedef int WORD32;
extern void ixheaacd_acelp_mdct(WORD32 *ptr_in, WORD32 *ptr_out, WORD32 *preshift, WORD32 length, WORD32 *ptr_scratch);
int main(int argc, char **argv) {
  int N = 64;
  static WORD32 in[1024], out[1024], scratch[2048];
  FILE *f = fopen("C:/fl/usaccore_work/dump/mdct_probe.txt", "w");
  for (int n = 0; n < N; n++) {
    memset(in, 0, sizeof(in)); memset(out, 0, sizeof(out)); memset(scratch, 0, sizeof(scratch));
    in[n] = 1 << 20;
    WORD32 pre = 0;
    ixheaacd_acelp_mdct(in, out, &pre, N, scratch);
    fprintf(f, "%d %d", n, pre);
    for (int k = 0; k < N; k++) fprintf(f, " %d", out[k]);
    fprintf(f, "\n");
  }
  fclose(f);
  return 0;
}
