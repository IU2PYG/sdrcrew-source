# MT63 reference harness (test tool, not shipped)

`harness.cpp` wraps the ORIGINAL MT63 code of fldigi (Pawel Jalocha SP9VRC, GPL-3) so the native C# modem
(`Services/Modes/Mt63Modem.cs`) can be checked against it. fldigi's own `--benchmark` mode cannot be used for
MT63: it hands the whole WAV to `rx_process` in one call and MT63's delay line silently drops anything larger
than ~4000 complex samples, so it prints nothing.

Build (MSYS2 mingw64, any g++):

    # fetch from https://github.com/w1hkj/fldigi (src/mt63/*.cxx, *.dat and src/include/dsp.h, mt63base.h, mt63.h)
    touch config.h
    # two edits to the copy of dsp.h / use of the harness, both for the original's uninitialised memory:
    #   dspSeq::EnsureSpace: "new type[ReqSpace * sizeof(type)]()"  (zeroed; the original leaves the filter history as heap garbage)
    #   the harness calls MT63tx::Preset twice (the first call reads FFT.Size before it is set; fldigi calls Preset again in tx_init)
    g++ -O2 -std=gnu++11 -I. -fpermissive -w -o mt63ref.exe harness.cpp dsp.cxx mt63base.cxx

Use:

    mt63ref tx <500|1000|2000> <0=short|1=long> <centre Hz> "text" out.wav [idle symbols]
    mt63ref rx <500|1000|2000> <0|1> <centre Hz> in.wav [integration 16|32]    # one line per symbol: lock,char,fecSnr,freqOffset

`tests/SDRCrew.Web.Tests/TestData/mt63/*.wav` are transmissions made with `mt63ref tx` ("CQ CQ DE IU2PYG MT63 TEST 73").
The native receiver's per-symbol trace (lock, character, S/N, offset) is identical to `mt63ref rx` on all of them
(only the frequency offset printed before the first lock differs, where the original reads uninitialised variables).
