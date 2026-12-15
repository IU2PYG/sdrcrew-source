js8cli.exe - JS8 (JS8Call) decoder, "Digitale" panel of the SDR tab
===================================================================

Source:   JS8Call-improved (https://github.com/JS8Call-improved/JS8Call-improved, master of 2026-10-05), GNU GPL v3 (LICENSE-JS8Call.txt).
          The decoder (JS8_Mode/JS8.cpp, Varicode, DecodedText, JSC dictionary) is used unchanged; js8cli.cpp (this folder) is a small
          command-line driver written for SDRCrew in the pattern of the project's own tools/tracking_diag.cpp:
              js8cli <file.wav 12 kHz mono 16-bit> <submodes: letters of A B C E I> [low_hz high_hz]
          It prints one line per decoded frame:  snr dt freq mode type quality frame | unpacked message.
          "js8cli.exe --synth out.wav [snr_db]" writes a 15 s test period (message TESTTEST1234 at 1000 Hz).

Build:    MSYS2 MINGW64 (gcc 16, Qt 6 base, boost, fftw): build-js8cli.sh in this folder (moc of JS8.h / Varicode.h / JS8.cpp, then g++ -std=gnu++20).
Libraries next to the exe: Qt6Core (LGPL-3, used as a DLL), ICU 78 (libicuuc / libicuin; libicudt78.dll is a TRIMMED data package - converters and
          locales removed, built with icupkg + genccode: only root / en / it locale data are left, enough for Qt's core string handling),
          FFTW3 (GPL), PCRE2, zstd, double-conversion, zlib, libb2 and the MinGW runtime. All are MSYS2 mingw-w64 builds.
Check:    synthetic frames decode down to about -24 dB (2500 Hz reference bandwidth).
