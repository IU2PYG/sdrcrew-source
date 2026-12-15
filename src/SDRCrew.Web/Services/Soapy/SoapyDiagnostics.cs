using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SDRCrew.Web.Services.Soapy
{
    /// <summary>
    /// Explains why an Airspy, HackRF or SDRplay does not show up: is SoapySDR there, did its modules load, does Windows see the
    /// device on USB and with which driver, is the SDRplay API installed. Shown in the Info tab.
    /// </summary>
    public static class SoapyDiagnostics
    {
        // USB ids of the receivers (vendor 1D50 = OpenMoko, used by Airspy and HackRF; 1DF7 = SDRplay)
        private static readonly (string Pid, string Name)[] UsbIds =
        {
            ("1D50&PID_60A1", "Airspy"), ("1D50&PID_6089", "HackRF One"), ("1D50&PID_604B", "HackRF Jawbreaker"), ("1D50&PID_6066", "HackRF (Rad1o/other)"),
            ("1D50&PID_6061", "Airspy HF+ (old)"), ("1D50&PID_60A2", "Airspy HF+"), ("1DF7", "SDRplay RSP"),
        };

        public static async Task<string> RunAsync()
        {
            var sb = new StringBuilder();
            void Line(string it, string en) => sb.AppendLine(Loc.T(it, en));

            // --- SoapySDR itself
            var avail = SoapyNative.IsAvailable;
            // the file is there but will not load: on a PC without the Visual C++ runtime that is the usual reason
            var filePresent = File.Exists(Path.Combine(AppContext.BaseDirectory, "soapysdr", "SoapySDR.dll"));
            Line(avail ? $"✔ SoapySDR caricato da: {SoapyNative.LoadedFrom ?? "?"}"
                       : filePresent ? "✘ SoapySDR c'è ma Windows non riesce a caricarlo: installa il «Visual C++ Redistributable» x64 (https://aka.ms/vs/17/release/vc_redist.x64.exe) e riavvia SDRCrew."
                                     : "✘ SoapySDR non trovato (cartella soapysdr accanto al programma): reinstalla SDRCrew.",
                 avail ? $"✔ SoapySDR loaded from: {SoapyNative.LoadedFrom ?? "?"}"
                       : filePresent ? "✘ SoapySDR is there but Windows cannot load it: install the x64 \"Visual C++ Redistributable\" (https://aka.ms/vs/17/release/vc_redist.x64.exe) and restart SDRCrew."
                                     : "✘ SoapySDR not found (soapysdr folder next to the program): reinstall SDRCrew.");
            if (avail)
            {
                try { SoapyNative.EnsureModules(); } catch { }
                foreach (var m in SoapyNative.ModuleLog) sb.AppendLine("   " + m);

                // --- what SoapySDR finds (every driver, not only the ones the app offers)
                List<string> found;
                try { found = await Task.Run(SoapyDevices.EnumerateAll); }
                catch (Exception ex) { found = new List<string> { "errore: " + ex.Message }; }
                if (found.Count == 0) Line("• SoapySDR non vede nessun ricevitore.", "• SoapySDR sees no receiver.");
                else { Line("• Ricevitori visti da SoapySDR:", "• Receivers SoapySDR sees:"); foreach (var f in found) sb.AppendLine("   - " + f); }
            }

            // --- what Windows sees on USB, and with which driver
            sb.AppendLine();
            var usb = await Task.Run(UsbDevices);
            if (usb.Count == 0)
                Line("• Windows non vede nessun Airspy, HackRF o SDRplay sulla USB: controlla cavo e porta (meglio una porta diretta del PC).",
                     "• Windows sees no Airspy, HackRF or SDRplay on USB: check the cable and the port (a port straight on the PC is best).");
            else
            {
                Line("• Sulla USB Windows vede:", "• On USB Windows sees:");
                foreach (var (name, service, status) in usb)
                {
                    var isAirspy = name.Contains("Airspy", StringComparison.OrdinalIgnoreCase);
                    var ok = service.Equals("WinUSB", StringComparison.OrdinalIgnoreCase) || service.StartsWith("libusb", StringComparison.OrdinalIgnoreCase) || name.Contains("SDRplay", StringComparison.OrdinalIgnoreCase)
                        || (isAirspy && status.Equals("OK", StringComparison.OrdinalIgnoreCase));      // Airspy: Windows needs no driver of its own (airspy.com), nothing to warn about while the device is OK
                    var hint = ok ? "" : name.Contains("HackRF", StringComparison.OrdinalIgnoreCase)
                        ? Loc.T("← HackRF One: driver WinUSB (programma Zadig, https://zadig.akeo.ie). HackRF Pro: il suo driver USB (dpinst.exe del pacchetto del produttore), non Zadig; la libreria inclusa è del 2021 e potrebbe non conoscere l'HackRF Pro",
                                "← HackRF One: WinUSB driver (Zadig program, https://zadig.akeo.ie). HackRF Pro: its own USB driver (dpinst.exe from the maker's package), not Zadig; the bundled library is from 2021 and may not know the HackRF Pro")
                        : isAirspy ? Loc.T("← il dispositivo non è «OK»: prova un'altra porta USB; se compare come «LPC» controlla il ponticello interno (posizione normale 2-3); come ultima prova WinUSB con Zadig",
                                           "← the device is not \"OK\": try another USB port; if it shows as \"LPC\" check the inner jumper (normal position 2-3); as a last resort WinUSB with Zadig")
                        : Loc.T("← serve WinUSB (programma Zadig, https://zadig.akeo.ie)", "← needs WinUSB (Zadig program, https://zadig.akeo.ie)");
                    sb.AppendLine($"   - {name} · driver: {(service.Length > 0 ? service : "?")} · {status} {hint}");
                }
            }

            // --- the SDRplay API (proprietary, installed by the user)
            sb.AppendLine();
            var api = Sdrplay.SdrplayNative.FindDll();
            if (api == null)
                Line("• API SDRplay non trovata: per un SDRplay serve installarla da sdrplay.com (SDRplay API/Driver, versione 3.15).",
                     "• SDRplay API not found: for an SDRplay install it from sdrplay.com (SDRplay API/driver, version 3.15).");
            else
            {
                var (problem, rsps) = await Task.Run(() => { var l = Sdrplay.SdrplayNative.List(out var p); return (p, l); });
                if (problem != null) sb.AppendLine("✘ API SDRplay (" + api + "): " + problem);
                else
                {
                    Line($"✔ API SDRplay {Sdrplay.SdrplayNative.ApiVersion:0.00} installata ({api}), servizio in funzione",
                         $"✔ SDRplay API {Sdrplay.SdrplayNative.ApiVersion:0.00} installed ({api}), service running");
                    if (rsps.Count == 0) Line("   nessun RSP libero (collegato? usato da SDRuno o SDRconnect?)", "   no free RSP (plugged in? used by SDRuno or SDRconnect?)");
                    foreach (var (serial, model) in rsps) sb.AppendLine($"   - {model} · {serial}");
                }
            }

            sb.AppendLine();
            Line("Dopo aver cambiato driver o collegato il ricevitore, premi di nuovo «Controlla». Gli RTL-SDR non passano da qui.",
                 "After changing a driver or plugging the receiver in, press \"Check\" again. RTL-SDR dongles do not go through here.");
            return sb.ToString();
        }

        /// <summary>The receivers of <see cref="UsbIds"/> that Windows knows, with their driver (service) and state.</summary>
        private static List<(string Name, string Service, string Status)> UsbDevices()
        {
            var result = new List<(string, string, string)>();
            try
            {
                var pattern = string.Join("|", UsbIds.Select(u => "VID_" + u.Pid));
                var psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_PnPEntity | Where-Object { $_.DeviceID -match '" + pattern + "' } | ForEach-Object { $_.Name + '|' + $_.Service + '|' + $_.Status + '|' + $_.DeviceID }\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using var p = Process.Start(psi);
                if (p == null) return result;
                var text = p.StandardOutput.ReadToEnd();
                p.WaitForExit(15000);
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var f = line.Split('|');
                    if (f.Length < 4) continue;
                    var id = UsbIds.FirstOrDefault(u => f[3].Contains("VID_" + u.Pid, StringComparison.OrdinalIgnoreCase));
                    result.Add((string.IsNullOrEmpty(f[0]) ? (id.Name ?? "?") : f[0] + (id.Name != null && !f[0].Contains(id.Name, StringComparison.OrdinalIgnoreCase) ? $" ({id.Name})" : ""), f[1], f[2]));
                }
            }
            catch { }
            return result;
        }
    }
}
