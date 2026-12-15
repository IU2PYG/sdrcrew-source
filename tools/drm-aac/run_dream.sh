#!/bin/bash
# run Dream (with the logging faad shim) on every recording and input mode, 90 s each, in parallel
export PATH=/c/msys64/mingw64/bin:$PATH
cd /c/fl/aacdrm/dreamrun
mkdir -p runs
S=/f/Source/SdrHub/research_notes/samples/drm
run() {  # file mode tag
  f="$1"; c="$2"; tag="$3"
  d=runs/${tag}_c${c}; mkdir -p $d; cp dream.exe faad2_drm.dll $d/
  ( cd $d; FAAD_DUMP="C:\\fl\\aacdrm\\dreamrun\\runs\\${tag}_c${c}\\frames.bin" timeout 100 ./dream.exe -f "$(cygpath -w "$f")" -c $c > out.txt 2> err.txt )
}
for f in $S/bad/*.wav $S/good/*.wav $S/test/Test_Mode_A*.wav; do
  b=$(basename $f .wav)
  for c in 4 5; do run "$f" $c "$b" & done
  while [ $(jobs -r | wc -l) -ge 10 ]; do sleep 2; done
done
for f in $S/more/*.wav; do
  b=$(basename $f .wav)
  for c in 0; do run "$f" $c "$b" & done
  while [ $(jobs -r | wc -l) -ge 10 ]; do sleep 2; done
done
wait
echo ALLDONE
