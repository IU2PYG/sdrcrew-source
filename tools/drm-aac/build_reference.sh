#!/bin/bash
# Builds the reference tools for DrmAacDecoderTests (offline; not needed to run the tests):
#   ref.exe          decodes a frame file (u16 length, u8 crc, data ...) with faad2 built with DRM support, writes i32 error, i32 channels, i32 samples, float pcm per frame
#   faad2_drm.dll    faad2 with DRM support that also logs every frame it is given (FAAD_DUMP=<file>); drop it next to Dream's dream.exe (Dream loads faad2_drm.dll) to
#                    capture the frames of recordings that Dream can decode. splitlogs.py cuts such logs into segments and runs ref.exe on them.
# Needs MSYS2 mingw64 gcc and a faad2 checkout (https://github.com/knik0/faad2). Paths below are the layout of the machine this was written on; adjust them.
export PATH=/c/msys64/mingw64/bin:$PATH TMP=/c/fl/tmp TEMP=/c/fl/tmp TMPDIR=/c/fl/tmp
FAAD=/c/fl/faad2
OUT=/c/fl/aacdrm
HERE=$(cd "$(dirname "$0")" && pwd)
mkdir -p $OUT/obj $OUT/shim/obj
for f in $FAAD/libfaad/*.c; do
  b=$(basename $f .c)
  gcc -pipe -O2 -DDRM_SUPPORT -DPACKAGE_VERSION='"2.11"' -I$FAAD/libfaad -I$FAAD/include -c $f -o $OUT/obj/$b.o || echo FAIL $b
  extra=""; [ "$b" = decoder ] && extra="-DNeAACDecInitDRM=NeAACDecInitDRM_real -DNeAACDecDecode=NeAACDecDecode_real"
  gcc -pipe -O2 -DDRM_SUPPORT -DPACKAGE_VERSION='"2.11"' $extra -I$FAAD/libfaad -I$FAAD/include -c $f -o $OUT/shim/obj/$b.o || echo FAIL $b
done
gcc -pipe -O2 -I$FAAD/include $HERE/ref.c $OUT/obj/*.o -o $OUT/ref.exe -lm
gcc -pipe -O2 -I$FAAD/include -c $HERE/faad_shim.c -o $OUT/shim/obj/shim.o
gcc -shared -o $OUT/shim/faad2_drm.dll $OUT/shim/obj/*.o -lm -Wl,--export-all-symbols
ls -la $OUT/ref.exe $OUT/shim/faad2_drm.dll
