# OFDM reference transmitter (test tool, not shipped)

`ofdmtx.cpp` is the transmit path of fldigi 4.1.23 `psk.cxx` (OFDM 500F/750F/2000F/2000; Dave Freese W1HKJ and KL4YFD, GPL-3), copied as it is with the
GUI and sound card removed, so the native C# receiver/transmitter (`Services/Modes/Psk8*.cs`) can be checked against the original.

Why 4.1.23: fldigi 4.2.x (the bundled `tools/fldigi/fldigi.exe` is 4.2.13) has the OFDM modes commented out in `init_modem` ("pending development
work by KL4YFD"): selecting modem 88-92 silently starts PSK31. 4.1.23 (Debian orig tarball, deb.debian.org/debian/pool/main/f/fldigi) is the last
release where they work. OFDM 3500 does not read its own transmitter even there, and its top carrier (3750 Hz) is out of reach of the 8 kHz audio: not offered.

Build (MSYS2 mingw64; sources from the 4.1.23 tarball, `S` = its `src` folder):

    touch config.h
    g++ -O2 -std=gnu++11 -I. -I$S/include -fpermissive -w -o ofdmtx.exe ofdmtx.cpp $S/filters/viterbi.cxx $S/mfsk/interleave.cxx $S/mfsk/mfskvaricode.cxx

Use: `ofdmtx <88|89|90|91> <centre Hz> "text" out.wav [pilot_dB|none]` (16 kHz mono WAV; 88 = 500F, 89 = 750F, 90 = 2000F, 91 = 2000).

To read audio with the real receiver build fldigi 4.1.23 with `./configure --enable-benchmark --without-hamlib --without-pulseaudio --disable-nls`,
`make LIBS=-lwinmm CFLAGS='-O2 -std=gnu11'` (and drop `nanosleep` from `compat/mingw.[ch]`, `std::ofstream` in `misc/benchmark.cxx`), then
`fldigi.exe --home-dir <existing folder> --benchmark-modem <id> --benchmark-frequency 1500 --benchmark-afc 1 --benchmark-squelch 0 --benchmark-squelch-level 0 --benchmark-input in.wav --benchmark-output out.txt`.

`tests/SDRCrew.Web.Tests/TestData/ofdm/*.wav` are made with `ofdmtx` ("CQ CQ DE IU2PYG OFDM TEST 73 THE QUICK BROWN FOX"). Our transmitter is
sample for sample the same waveform (correlation 1.0000 on every symbol block), the native receiver reads them, and the real 4.1.23 receiver reads ours.
