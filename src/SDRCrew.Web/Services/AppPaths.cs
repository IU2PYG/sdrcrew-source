using System;
using System.IO;

namespace SDRCrew.Web.Services
{
    // Resolves the external tool binaries this app orchestrates as child processes.
    //
    // rtl_433.exe is bundled (see SDRCrew.Web.csproj) - static build, no dependencies.
    //
    // rtl_tcp / rtl_fm / rtl_adsb / rtl_test / rtlsdr.dll are bundled too (2026-09, see
    // tools/rtl-sdr/README-rtl-sdr.txt for provenance/licence): the rtl-sdr-blog build of
    // librtlsdr, self-contained (statically linked libusb, confirmed empirically). Replaced an
    // earlier design that resolved these from a separately-installed PothosSDR - that build is
    // frozen at 2021 and doesn't support RTL-SDR Blog V4 dongles (R828D tuner); this one does.
    //
    // IMPORTANT (Windows-only quirk): a fresh RTL2832U dongle plugged into Windows binds to
    // the stock TV-tuner driver, not WinUSB - librtlsdr (and therefore every tool below) can
    // enumerate it but fails to open it ("usb_open error -3") until the driver is swapped with
    // Zadig (https://zadig.akeo.ie, choose the RTL2832U interface, driver = WinUSB). This is a
    // one-time manual step, and the one prerequisite bundling rtl-sdr-blog above couldn't remove
    // - it's a Windows driver binding issue, not something any SDR software choice works around.
    // DeviceEnumerator surfaces the failure so the UI can point at it.
    public static class AppPaths
    {
        // fldigi (MFSK, Olivia, Contestia, MT63, Throb, THOR, QPSK), GPL-3, built from the official sources with the command-line benchmark option: see tools/fldigi/README-fldigi.txt
        public static string FldigiExe => PlatformPaths.BundledTool("fldigi", "fldigi");
        public static string UserDataDir => PlatformPaths.UserDataDir;

    }
}
