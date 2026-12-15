SoapySDR runtime for Airspy and HackRF receivers
==========================================================

What it is
  SDRCrew serves an Airspy or a HackRF to its modules through SoapySDR (see
  src/SDRCrew.Web/Services/Soapy/): the code in SDRCrew speaks SoapySDR's C API and the hardware drivers
  are the SoapySDR modules below. The RTL-SDR does not use this path (it has its own, see tools/rtl-sdr).

Provenance
  Everything here was copied, unmodified, from the PothosSDR 2021.07.25 (vc16, x64) installation
  (https://github.com/pothosware/PothosSDR): SoapySDR 0.8.1 and the modules built for it. The licences of every
  component are in licenses\ and are shipped with the program.

Files
  SoapySDR.dll                    SoapySDR 0.8.1 (Boost Software License 1.0)
  modules\airspySupport.dll       SoapyAirspy (MIT)
  modules\airspyhfSupport.dll     SoapyAirspyHF (MIT)
  modules\HackRFSupport.dll       SoapyHackRF (MIT)
  airspy.dll, airspyhf.dll        libairspy, libairspyhf (BSD)
  hackrf.dll                      libhackrf (BSD)
  libusb-1.0.dll                  libusb (LGPL 2.1, loaded dynamically; source: https://libusb.info)
  pthreadVC2.dll                  POSIX threads for Windows (LGPL 2.1)
  vcruntime140.dll, vcruntime140_1.dll, msvcp140.dll
                                  Microsoft Visual C++ runtime (redistributable files), copied from System32 so a PC without the
                                  "Visual C++ Redistributable" can still load SoapySDR and the modules (they are built with MSVC)

SDRplay
  Not through SoapySDR any more: the 2021 SoapySDRPlay3 module was built for SDRplay API 3.07 and reads the current API (3.15) with
  other structures. SDRCrew drives the RSPs with the API directly (src/SDRCrew.Web/Services/Sdrplay/), following the 3.15 specification.
  sdrplay_api.dll and the SDRplay API service are proprietary and installed by the user ("SDRplay API" setup, https://www.sdrplay.com/downloads/).

Not bundled
  Windows driver: an Airspy and a HackRF need WinUSB (Zadig) like the RTL-SDR does, unless their own installer has done it.

Status
  Written and tested without the hardware: the Soapy path (listing, hub, rtl_tcp server, resampler, level normalisation) was run
  with an RTL-SDR through SoapySDR's own rtlsdr module (SDRCREW_SOAPY_DRIVERS=rtlsdr). The SDRplay driver was run against a stand-in
  sdrplay_api.dll built from the structures of the specification. Nothing has been tried on a real Airspy, HackRF or SDRplay.
