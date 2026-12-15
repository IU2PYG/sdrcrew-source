fldigi 4.2.13 (w1hkj.com), GPL-3, used by SDRCrew for MFSK, Olivia, Contestia, MT63, Throb, THOR and QPSK.

The official Windows installer does not include the command-line "benchmark" mode that SDRCrew needs (decode a WAV file without the
interface), so this binary is built from the official sources (https://sourceforge.net/projects/fldigi/files/fldigi/fldigi-4.2.13.tar.gz) in MSYS2 MINGW64:

  pacman -S mingw-w64-x86_64-{toolchain,fltk,libsndfile,libsamplerate,portaudio,libpng,libjpeg-turbo} make autoconf automake
  ./configure --enable-benchmark --without-hamlib --without-pulseaudio --without-asound --disable-nls
  (source fix: src/misc/benchmark.cxx line 90, "ofstream" -> "std::ofstream"; debug lines added that print to stderr)
  cd src && make LIBS=-lwinmm && strip fldigi.exe

The DLLs next to it are the MSYS2 libraries the exe needs (listed with ldd). Full source: the tarball above (GPL-3 licence text: COPYING there).
SDRCrew calls it as: fldigi.exe --home-dir <existing folder> --benchmark-modem <id> --benchmark-frequency <Hz> --benchmark-afc 1
  --benchmark-squelch 1 --benchmark-squelch-level 10 --benchmark-input in.wav --benchmark-output out.txt   (8 kHz mono 16-bit WAV)
Modem ids are fldigi's enum in src/include/globals.h (see Services/Modes/FldigiDecoder.cs).
The home folder MUST exist beforehand or fldigi hangs.
