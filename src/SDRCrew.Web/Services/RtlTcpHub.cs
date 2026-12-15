using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services
{
    // Keeps ONE RtlDeviceServer (an in-process rtl_tcp-compatible server on top of librtlsdr) per
    // dongle, open for the whole life of the app. Modules (spectrum, DAB, digital voice, scanners)
    // connect to it as rtl_tcp clients, set the frequency/sample rate/gain they need, and just
    // disconnect when done - the USB device is never closed between them, so switching module is a
    // retune instead of a USB close/reopen (which needed a multi-second settle and sometimes
    // failed with "usb_open error -3").
    public sealed class RtlTcpHub
    {
        public static RtlTcpHub Instance { get; } = new();

        private readonly object _lock = new();
        private readonly Dictionary<int, IRtlServer> _servers = new();

        // When set (the desktop app does), each dongle is served by a helper process built from this start info instead
        // of in-process - see RtlHubHost for why. Left null (e.g. hosting the web app alone) = in-process server.
        public static Func<int, System.Diagnostics.ProcessStartInfo>? HelperProcessFactory { get; set; }

        private const int TunerInitAttempts = 3;
        // Escape hatch for a dongle that prints harmless I2C noise but works: SDRCREW_IGNORE_TUNER_INIT=1.
        private static readonly bool IgnoreTunerInitFailure = Environment.GetEnvironmentVariable("SDRCREW_IGNORE_TUNER_INIT") == "1";

        // Test hook: SDRCREW_SIMULATE_TUNER_INIT_FAIL=1 behaves as if every open reported a failed tuner initialisation.
        private static readonly bool SimulateTunerInitFailure = Environment.GetEnvironmentVariable("SDRCREW_SIMULATE_TUNER_INIT_FAIL") == "1";

        private RtlTcpHub()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, __) => ShutdownAll();
        }

        /// <summary>True when the server of this receiver can deliver 16-bit samples (IqWide): our own servers for the RSP, the Perseus and the SoapySDR receivers
        /// that have more than 8 bits (an Airspy). Not the HackRF (8 bits already, and its wide-band path decimates 8-bit blocks), not the RTL-SDR.</summary>
        public bool SupportsWide(int deviceIndex)
        {
            if (Soapy.SoapyDevices.IsSoapyIndex(deviceIndex)) return Soapy.SoapyDevices.DriverFor(deviceIndex) != "hackrf";
            if (Sources.ExtraSources.IsExtraIndex(deviceIndex)) return Sources.ExtraSources.IsPerseus(deviceIndex);
            return false;
        }

        // Returns the local TCP port of the always-open server for this dongle, opening the
        // device only if it isn't open already (first use, or after it was unplugged/released).
        public async Task<int> EnsureAsync(int deviceIndex)
        {
            if (Soapy.SoapyDevices.IsPlaceholder(deviceIndex))
                throw new InvalidOperationException(Loc.T(
                    $"{Soapy.SoapyDevices.PlaceholderName(deviceIndex)} non è collegato o Windows non lo gestisce con il driver giusto. Collegalo, controlla il driver (Airspy e HackRF: WinUSB con Zadig; SDRplay: l'API SDRplay da sdrplay.com) e premi «Controlla i ricevitori» nella scheda Info.",
                    $"{Soapy.SoapyDevices.PlaceholderName(deviceIndex)} is not connected, or Windows does not drive it with the right driver. Plug it in, check the driver (Airspy and HackRF: WinUSB with Zadig; SDRplay: the SDRplay API from sdrplay.com) and press \"Check the receivers\" in the Info tab."));
            IRtlServer? stale = null;
            lock (_lock)
            {
                if (_servers.TryGetValue(deviceIndex, out var existing))
                {
                    if (existing.IsAlive) return existing.Port;
                    _servers.Remove(deviceIndex);
                    stale = existing;
                }
            }
            stale?.Dispose();

            // Opening the device takes ~1s of USB traffic - keep it off the caller's thread.
            IRtlServer server;
            if (Soapy.SoapyDevices.IsSoapyIndex(deviceIndex))
            {
                // Airspy / HackRF / SDRplay: served in-process through SoapySDR, with the same rtl_tcp protocol
                server = await Task.Run<IRtlServer>(() =>
                {
                    // the SDRplay RSPs are driven through the SDRplay API itself
                    if (Soapy.SoapyDevices.DriverFor(deviceIndex) == "sdrplay" || Soapy.SoapyDevices.ArgsFor(deviceIndex) is { } a && a.StartsWith("driver=sdrplay"))
                    {
                        var args = Soapy.SoapyDevices.ArgsFor(deviceIndex) ?? "";
                        var serial = args.Contains("serial=") ? args[(args.IndexOf("serial=") + 7)..] : "";
                        return Sdrplay.SdrplayServer.Open(deviceIndex, serial, Soapy.SoapyDevices.LabelFor(deviceIndex) ?? "SDRplay");
                    }
                    return Soapy.SoapySdrServer.Open(deviceIndex);
                });
                lock (_lock) { _servers[deviceIndex] = server; }
                return server.Port;
            }
            if (Sources.ExtraSources.IsExtraIndex(deviceIndex))
            {
                // recordings, rtl_tcp servers on the network, the Perseus: served like a dongle (see Sources/)
                var extra = await OpenExtraAsync(deviceIndex);
                lock (_lock) { _servers[deviceIndex] = extra; }
                return extra.Port;
            }
            // No RTL-SDR with this index is plugged in (a PC with only an SDRplay or Airspy, and a module that still asks for 0):
            // fail at once instead of retrying the open for 12 s, three times over
            if (RtlSdrNative.IsAvailable && RtlSdrNative.rtlsdr_get_device_count() <= (uint)deviceIndex)
                throw new InvalidOperationException(Loc.T("Nessuna chiavetta RTL-SDR collegata con questo numero: scegli la sorgente giusta nella scheda.", "No RTL-SDR dongle plugged in with this number: pick the right source in the tab."));
            if (HelperProcessFactory is { } factory)
            {
                // A dongle whose tuner does not initialise (USB I2C writes failing) opens "successfully" but then delivers
                // garbage: every measurement, calibration and station list made through it would be wrong. A fresh open
                // sometimes clears a transient stall, so retry a few times before refusing with a clear error.
                RtlHubProcess? opened = null;
                for (var attempt = 1; attempt <= TunerInitAttempts; attempt++)
                {
                    var candidate = await RtlHubProcess.StartAsync(deviceIndex, factory(deviceIndex));
                    if (!(candidate.TunerInitFailed || SimulateTunerInitFailure) || IgnoreTunerInitFailure) { opened = candidate; break; }
                    Console.WriteLine($"[rtl hub {deviceIndex}] inizializzazione del sintonizzatore fallita (tentativo {attempt}/{TunerInitAttempts})");
                    candidate.Dispose();
                    if (attempt < TunerInitAttempts) await Task.Delay(TimeSpan.FromSeconds(2));
                }
                if (opened == null)
                    throw new DongleUnstableException(Loc.T("Il sintonizzatore della chiavetta non si inizializza (errore USB): scollega e ricollega la chiavetta, meglio a un'altra porta USB collegata direttamente al PC.", "The dongle's tuner does not initialise (USB error): unplug and replug the dongle, preferably into another USB port connected directly to the PC."));
                server = opened;
            }
            else server = await Task.Run(() => RtlDeviceServer.Open(deviceIndex));
            lock (_lock) { _servers[deviceIndex] = server; }
            return server.Port;
        }

        private static async Task<IRtlServer> OpenExtraAsync(int index)
        {
            if (Sources.ExtraSources.IsPerseus(index))
            {
                var cfg = Sources.ExtraSources.Load();
                var host = PlatformPaths.BundledTool("perseus", "perseus-host");
                var extioOk = !string.IsNullOrWhiteSpace(cfg.PerseusExtioPath) && System.IO.File.Exists(cfg.PerseusExtioPath);
                // first the direct way (USB, WinUSB driver, nothing to set up); the ExtIO plug-in is the fallback for whoever chose one
                // When the receiver is seen on USB the direct way is the only one: if it fails, its own error is what the user needs
                // (falling back to the plug-in on a receiver that was just half opened hid it behind a plug-in that hangs)
                if (await Task.Run(Perseus.PerseusServer.IsPresent))
                {
                    try { return await Task.Run(() => Perseus.PerseusServer.Open(cfg.PerseusSwapIq)); }
                    catch (Exception ex) { AppLog.Write("Perseus", "apertura diretta fallita: " + ex.Message); throw; }
                }
                if (!extioOk)
                    throw new InvalidOperationException(Loc.T(
                        "Perseus non trovato sulla USB. Collega la scheda (serve il driver WinUSB, quello del software Perseus V5 di Microtelecom). Se usi il plugin ExtIO, scegli il file ExtIO_Perseus.dll nella scheda Sorgenti.",
                        "Perseus not found on USB. Plug the receiver in (it needs the WinUSB driver, the one of Microtelecom's Perseus V5 software). If you use the ExtIO plug-in, pick the ExtIO_Perseus.dll file in the Sources tab."));
                if (!System.IO.File.Exists(host))
                    throw new System.IO.FileNotFoundException(Loc.T("Programma di appoggio del Perseus non trovato (installazione danneggiata?).", "Perseus helper program not found (damaged installation?)."), host);
                var psi = new System.Diagnostics.ProcessStartInfo(host) { WorkingDirectory = System.IO.Path.GetDirectoryName(host)! };
                psi.ArgumentList.Add(cfg.PerseusExtioPath);
                if (cfg.PerseusSwapIq) psi.ArgumentList.Add("--swap-iq");
                return await RtlHubProcess.StartAsync(index, psi, Loc.T("Perseus: ", "Perseus: "));
            }
            var s = Sources.ExtraSources.Get(index) ?? throw new InvalidOperationException(Loc.T("Sorgente non trovata.", "Source not found."));
            if (Sources.ExtraSources.IsFile(index)) return Sources.FileIqServer.Open(s);
            if (s.Kind == Sources.ExtraKind.NetworkSpyServer) return await Sources.SpyServerIqServer.OpenAsync(s.Host, s.Port, s.Name);
            return await Sources.RemoteRtlServer.OpenAsync(s.Host, s.Port, s.Name);
        }

        /// <summary>The latest level measured on the dongle's IQ stream, or null when nothing is streaming (older than 2 s).</summary>
        public HubReading? GetReading(int deviceIndex)
        {
            lock (_lock)
            {
                if (!_servers.TryGetValue(deviceIndex, out var s) || !s.IsAlive) return null;
                var r = s.Reading;
                return r != null && (DateTime.UtcNow - r.AtUtc).TotalSeconds < 2 ? r : null;
            }
        }

        /// <summary>Sends a line to the helper process of a dongle ("gui" asks the Perseus plug-in to show its window). False if there is none.</summary>
        public bool SendHelperCommand(int deviceIndex, string line)
        {
            lock (_lock) { return _servers.TryGetValue(deviceIndex, out var s) && s is RtlHubProcess p && p.SendLine(line); }
        }

        /// <summary>
        /// The time machine: saves the last <paramref name="seconds"/> of the signal that the dongle is delivering to a SigMF recording
        /// (<paramref name="dataPath"/> is the .sigmf-data file). It needs the time machine to be on (Sources tab) and a tab listening on the dongle.
        /// </summary>
        public async Task<long> SaveTimeMachineAsync(double seconds, string dataPath, int? deviceIndex = null)
        {
            RtlHubProcess? target = null;
            lock (_lock)
                foreach (var kv in _servers)
                    if (kv.Value is RtlHubProcess p && p.IsAlive && (deviceIndex == null || deviceIndex == kv.Key)) { target = p; break; }
            if (target == null) throw new InvalidOperationException(Loc.T("Nessun dongle è in ascolto: avvia prima una scheda di ricezione.", "No dongle is listening: start a receiving tab first."));
            return await target.SaveRingAsync(seconds, dataPath);
        }

        public bool IsAlive(int deviceIndex)
        {
            lock (_lock) { return _servers.TryGetValue(deviceIndex, out var s) && s.IsAlive; }
        }

        // Dongles the hub currently holds open - external tools (rtl_test, rtl_fm...) can't open these.
        public IReadOnlySet<int> HeldDevices
        {
            get
            {
                lock (_lock) { return _servers.Where(kv => kv.Value.IsAlive).Select(kv => kv.Key).ToHashSet(); }
            }
        }

        // For the few modules that still open the USB device themselves (rtl_fm, rtl_adsb, rtl_433):
        // the hub has to let go of the dongle first or they can't open it.
        public void Shutdown(int deviceIndex)
        {
            IRtlServer? server;
            lock (_lock)
            {
                if (!_servers.Remove(deviceIndex, out server)) return;
            }
            server.Dispose();
        }

        public void ShutdownAll()
        {
            List<IRtlServer> all;
            lock (_lock)
            {
                all = _servers.Values.ToList();
                _servers.Clear();
            }
            foreach (var s in all) s.Dispose();
            try { Sdrplay.SdrplayNative.CloseApi(); } catch { }      // the SDRplay API wants sdrplay_api_Close as its last call
        }
    }
}
