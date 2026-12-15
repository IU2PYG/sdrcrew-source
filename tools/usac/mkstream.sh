# usage: mkstream.sh <name> <inwav> <extra encoder args...>
# encodes with the Ittiam encoder, cuts the audio pre-roll access unit away (name_cut.raw/.meta), decodes the cut stream with the instrumented decoder
export PATH=/c/msys64/mingw64/bin:/c/msys64/usr/bin:$PATH
export TMP=C:/fl/tmp TEMP=C:/fl/tmp TMPDIR=C:/fl/tmp
name=$1; inwav=$2; shift 2
cd /c/fl/usaccore_work/enc
rm -f $name.aac $name.txt $name.pcm.f32 $name.bits.txt $name.dec.wav
../build/xaacenc.exe -ifile:$inwav -ofile:$name.aac -aot:42 "$@" > $name.enc.log 2>&1
ls -la $name.aac $name.txt
python -I /c/Users/Juri/AppData/Local/Temp/claude/9c6d55a825cd9fb7/7bc773da-04fd-463a-87ea-b24efaac5741/scratchpad/cutpreroll.py $name.aac $name.txt $name.raw $name.meta
rm -f ../dump/core_pcm.f32 ../dump/au_bits.txt ../dump/qspec.i32
../build/xaacdec.exe -ifile:$name.raw -imeta:$name.meta -ofile:$name.dec.wav -mp4:1 > $name.dec.log 2>&1
tail -2 $name.dec.log | cut -c1-200
cp ../dump/core_pcm.f32 $name.pcm.f32
cp ../dump/au_bits.txt $name.bits.txt
ls -la $name.pcm.f32 $name.bits.txt
