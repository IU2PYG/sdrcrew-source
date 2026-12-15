rtl_tcp.exe, rtl_fm.exe, rtl_adsb.exe, rtl_test.exe, rtlsdr.dll (+ pthreadVC2.dll, msvcr100.dll
runtime dependencies) - Windows x64 build.

Source: https://github.com/rtlsdrblog/rtl-sdr-blog
Release used: "RTL-SDR-BLOG Windows Release V1.4.0"
  https://github.com/rtlsdrblog/rtl-sdr-blog/releases/tag/V1.4.0
  (Release.zip -> x64/ folder; only the files this app actually uses were copied here - see
  BundledTools.props/AppPaths.cs. Skipped from the same zip: rtl_sdr.exe, rtl_power.exe,
  rtl_biast.exe, rtl_eeprom.exe and the .lib/.exp dev files, none of which SDRCrew calls.)
License: GNU GPL v2.0 (same as upstream osmocom/rtl-sdr, which this is a maintained fork/superset
  of) - full text: https://github.com/rtlsdrblog/rtl-sdr-blog/blob/master/COPYING

Replaces the earlier "resolve from a separately-installed PothosSDR" approach (2026-09):
PothosSDR's own Windows build is frozen at 2021 and does not support RTL-SDR Blog V4 dongles
(R828D tuner) - this rtl-sdr-blog build does, out of the box, no manual DLL swap needed. It is
also fully self-contained (statically linked libusb - confirmed empirically: ran rtl_test.exe
straight out of the zip, with no other DLLs anywhere near it, and it found and talked to a real
connected dongle), so bundling it here removes a whole separate winget/manual-install step for
users - the Zadig WinUSB driver swap (see AppPaths.cs remarks) is the only prerequisite left, and
that one can't be avoided: it's a Windows driver binding issue, not something any SDR software
choice works around.

To refresh: download the latest Release.zip from the GitHub releases page above, take
rtl_tcp.exe/rtl_fm.exe/rtl_adsb.exe/rtl_test.exe/rtlsdr.dll/pthreadVC2.dll/msvcr100.dll from its
x64/ folder, drop them here (overwrite), bump the version noted above.
