using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Acars;
using SDRCrew.Web.Services.Hfdl;
using SDRCrew.Web.Services.Vdl;
using SDRCrew.Web.Services.Scanner;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>
    /// One plain sentence for the top bar saying what the program is doing right now: one clause per receiver that is running
    /// (tab, frequency or band, and what it has caught so far), or "waiting for commands" when nothing is running.
    /// </summary>
    public static class StatusSummary
    {
        /// <summary>Tabs that own their receiver themselves (TETRA) add their sentence here: it returns null while they do nothing.</summary>
        public static readonly List<Func<string?>> Providers = new();

        public static string Build(ModuleManager m)
        {
            var parts = new List<string>();
            foreach (var kind in Enum.GetValues<ModuleKind>())
            {
                if (kind == ModuleKind.Satellite || m.ActiveDevice(kind) < 0) continue;
                try { parts.Add(Describe(m, kind)); }
                catch { parts.Add(Loc.T("In ricezione sulla scheda ", "Receiving on the ") + MainWindow.ModuleName(kind)); }
            }
            foreach (var p in Providers.ToArray())
            {
                try { if (p() is { Length: > 0 } s) parts.Add(s); } catch { /* a tab that is closing */ }
            }
            try { if (Satellites(m.Satellite) is { } sat) parts.Add(sat); } catch { }

            // Receivers that are not the USB dongle (KiwiSDR over the internet): said first, and the dongle's own state after them
            var remote = new List<string>();
            foreach (var p in Remote.ToArray())
            {
                try { if (p() is { Length: > 0 } s) remote.Add(s); } catch { }
            }
            if (remote.Count > 0 && parts.Count == 0)
                parts.Add(Loc.T("Chiavetta USB: nessuna ricezione avviata, in attesa di comandi", "USB dongle: no reception started, waiting for commands"));
            parts.InsertRange(0, remote);
            return parts.Count == 0
                ? Loc.T("In attesa di comandi: nessuna ricezione avviata", "Waiting for commands: no reception started")
                : string.Join("     •     ", parts);
        }

        /// <summary>Like <see cref="Providers"/>, for receivers that do not use the local dongle.</summary>
        public static readonly List<Func<string?>> Remote = new();

        private static CultureInfo Ci => new(Loc.T("it-IT", "en-US"));

        // 144800000 -> "144,8000 MHz"; below 30 MHz in kHz ("7.074,00 kHz")
        private static string Hz(long hz) => hz >= 30_000_000 ? (hz / 1e6).ToString("N4", Ci) + " MHz" : (hz / 1e3).ToString("N2", Ci) + " kHz";
        private static string Mhz(double mhz) => mhz.ToString("N3", Ci) + " MHz";

        // The channels a tab listens to: one frequency, or "from A to B MHz (N channels)"
        private static string Channels(IReadOnlyList<double> mhz)
        {
            if (mhz.Count == 0) return "";
            if (mhz.Count == 1) return Mhz(mhz[0]);
            return Loc.T($"da {mhz.Min().ToString("N3", Ci)} a {mhz.Max().ToString("N3", Ci)} MHz ({mhz.Count} canali)",
                         $"from {mhz.Min().ToString("N3", Ci)} to {mhz.Max().ToString("N3", Ci)} MHz ({mhz.Count} channels)");
        }

        // Satellites: recording now, or armed and waiting for the next followed pass (null when the tab is doing nothing)
        private static string? Satellites(SDRCrew.Web.Services.Satellite.SatelliteEngine sat)
        {
            if (sat.IsRecording)
            {
                var left = sat.RecordingEndUtc - DateTime.UtcNow;
                var tail = left > TimeSpan.Zero ? Loc.T($" - ancora {(int)left.TotalMinutes}:{left.Seconds:00} minuti", $" - {(int)left.TotalMinutes}:{left.Seconds:00} minutes left") : "";
                return Loc.T($"Registrazione in corso: {sat.CurrentName}{tail}", $"Recording in progress: {sat.CurrentName}{tail}");
            }
            if (sat.IsContinuous) return Loc.T("Registrazione continua in corso", "Continuous recording in progress");
            if (sat.IsDecoding) return Loc.T("Decodifica della registrazione del satellite in corso", "Decoding the satellite recording");
            if (!sat.IsArmed) return null;
            var now = DateTime.UtcNow;
            var next = sat.Passes.Where(p => p.State == "" && !p.Target.IsHam && !p.Target.Archive && p.StartUtc > now).OrderBy(p => p.StartUtc).FirstOrDefault();
            if (next == null) return Loc.T("Registrazione programmata: in attesa del prossimo passaggio di un satellite", "Scheduled recording: waiting for the next satellite pass");
            var wait = next.StartUtc - now;
            var hm = $"{(int)wait.TotalHours}:{wait.Minutes:00}";
            return Loc.T($"Registrazione programmata: in attesa del passaggio del satellite {next.Target.Name} tra {hm} (ore:minuti)",
                         $"Scheduled recording: waiting for the pass of satellite {next.Target.Name} in {hm} (hours:minutes)");
        }

        private static string Describe(ModuleManager m, ModuleKind kind)
        {
            var name = MainWindow.ModuleName(kind);
            switch (kind)
            {
                case ModuleKind.Spectrum: return Tuned(m.Spectrum, name);
                case ModuleKind.Shortwave: return Tuned(m.Shortwave, name);
                case ModuleKind.CitizenBand: return Tuned(m.CitizenBand, name);
                case ModuleKind.Milsat: return Tuned(m.Milsat, name);
                case ModuleKind.Ham: return Tuned(m.Ham, name);
                case ModuleKind.Adsb:
                    return Loc.T($"Ricezione ADS-B (traffico aereo a 1090 MHz) - {m.Adsb.FramesDecoded} pacchetti ricevuti, aerei {m.Adsb.AircraftCount}",
                                 $"Receiving ADS-B (air traffic on 1090 MHz) - {m.Adsb.FramesDecoded} packets received, aircraft {m.Adsb.AircraftCount}");
                case ModuleKind.Ais:
                    return Loc.T($"Ricezione segnali AIS su 161,975 e 162,025 MHz - {m.Ais.FramesDecoded} pacchetti ricevuti - {m.Ais.VesselCount} navi identificate",
                                 $"Receiving AIS signals on 161.975 and 162.025 MHz - {m.Ais.FramesDecoded} packets received - {m.Ais.VesselCount} ships identified");
                case ModuleKind.Hfdl:
                {
                    var s = m.Hfdl.SettingsStore.Load();
                    var band = HfdlBand.All[Math.Clamp(s.BandIndex, 0, HfdlBand.All.Count - 1)].Name;
                    return Loc.T($"Ricezione pacchetti HFDL su {band} - {m.Hfdl.FrameCount} pacchetti ricevuti, aerei {m.Hfdl.AircraftCount}",
                                 $"Receiving HFDL packets on {band} - {m.Hfdl.FrameCount} packets received, aircraft {m.Hfdl.AircraftCount}");
                }
                case ModuleKind.Acars:
                {
                    var ch = Channels(AcarsEngine.ChannelsFor(m.Acars.SettingsStore.Load()));
                    return Loc.T($"Ricezione messaggi ACARS degli aerei su {ch} - {m.Acars.MessagesDecoded} messaggi ricevuti",
                                 $"Receiving ACARS aircraft messages on {ch} - {m.Acars.MessagesDecoded} messages received");
                }
                case ModuleKind.Vdl2:
                {
                    var ch = Channels(VdlEngine.ChannelsFor(m.Vdl.SettingsStore.Load()));
                    return Loc.T($"Ricezione dati digitali degli aerei VDL2 su {ch} - {m.Vdl.MessagesDecoded} messaggi ricevuti",
                                 $"Receiving VDL2 aircraft data on {ch} - {m.Vdl.MessagesDecoded} messages received");
                }
                case ModuleKind.Aprs:
                {
                    var f = Mhz(m.Aprs.SettingsStore.Load().FrequencyMHz);
                    return Loc.T($"Ricezione APRS su {f} - {m.Aprs.FrameCount} pacchetti ricevuti", $"Receiving APRS on {f} - {m.Aprs.FrameCount} packets received");
                }
                case ModuleKind.Pager:
                {
                    var f = Mhz(m.Pager.SettingsStore.Load().FrequencyMHz);
                    return Loc.T($"Ricezione dei cercapersone (POCSAG/FLEX) su {f} - {m.Pager.MessageCount} messaggi ricevuti",
                                 $"Receiving pagers (POCSAG/FLEX) on {f} - {m.Pager.MessageCount} messages received");
                }
                case ModuleKind.Sonde:
                {
                    var f = Mhz(m.Sonde.CurrentMHz > 0 ? m.Sonde.CurrentMHz : m.Sonde.SettingsStore.Load().FrequencyMHz);
                    return Loc.T($"Ricezione delle radiosonde meteo su {f} - {m.Sonde.FrameCount} pacchetti ricevuti",
                                 $"Receiving weather radiosondes on {f} - {m.Sonde.FrameCount} packets received");
                }
                case ModuleKind.Vor:
                {
                    var f = Mhz(m.Vor.SettingsStore.Load().FrequencyMHz);
                    return Loc.T($"Ricezione VOR/ILS (radioassistenze alla navigazione aerea) su {f}", $"Receiving VOR/ILS (air navigation aids) on {f}");
                }
                case ModuleKind.Meteor:
                {
                    var f = Mhz(m.Meteor.SettingsStore.Load().FrequencyMHz);
                    return Loc.T($"In ascolto dei meteoriti con il radar GRAVES su {f}", $"Listening for meteors with the GRAVES radar on {f}");
                }
                case ModuleKind.Lora:
                {
                    var s = m.Lora.SettingsStore.Load();
                    var what = s.Preset == SDRCrew.Web.Services.Lora.LoraPreset.AutoScan ? Loc.T("scansione automatica delle bande", "automatic band scan") : (SDRCrew.Web.Services.Lora.LoraBandPlan.For(s.Preset)?.Label ?? s.CustomFrequenciesMHz + " MHz");
                    return Loc.T($"Ricezione LoRa: {what}", $"Receiving LoRa: {what}");
                }
                case ModuleKind.Drm:
                {
                    var f = m.Drm.SettingsStore.Load().FrequencyKHz.ToString("N0", Ci) + " kHz";
                    return Loc.T($"Ricezione DRM (radio digitale in onde corte) su {f}", $"Receiving DRM (digital shortwave radio) on {f}");
                }
                case ModuleKind.Rtl433:
                {
                    var f = m.Rtl433.SettingsStore.Load().Frequency;
                    return Loc.T($"Ricezione sensori e telecomandi su {f}", $"Receiving sensors and remotes on {f}");
                }
                case ModuleKind.Radio:
                {
                    var hz = m.Radio.FrequencyHz;
                    return hz > 0 ? Loc.T($"In ascolto sulla scheda Radio FM, frequenza {Hz(hz)}", $"Listening on the FM Radio tab, frequency {Hz(hz)}")
                                  : Loc.T("In ascolto sulla scheda Radio FM", "Listening on the FM Radio tab");
                }
                case ModuleKind.Dab:
                    if (m.Dab.IsRunning)
                    {
                        var ch = m.Dab.ChannelLabel; var f = m.Dab.CenterFrequencyHz > 0 ? " (" + Hz(m.Dab.CenterFrequencyHz) + ")" : "";
                        return Loc.T($"Ricezione radio digitale DAB sul canale {ch}{f}", $"Receiving DAB digital radio on channel {ch}{f}");
                    }
                    return Loc.T("Ricerca dei multiplex DAB: scansione di tutti i canali della banda III", "Searching for DAB multiplexes: scanning every band III channel");
                case ModuleKind.DigitalVoice: return DigitalVoice(m);
                case ModuleKind.Scanner: return ScannerLine(m.Scanner);
                default: return Loc.T("In ricezione sulla scheda ", "Receiving on the ") + name;
            }
        }

        // The DMR tab has three jobs: a frequency sweep, a scan of the known repeaters, or listening on one frequency
        private static string DigitalVoice(ModuleManager m)
        {
            var sweep = m.DvFreqScanner;
            if (sweep.IsRunning)
            {
                var range = Loc.T($"da {Hz(sweep.StartHz)} a {Hz(sweep.EndHz)}, passo {(sweep.StepHz / 1e3).ToString("N2", Ci)} kHz", $"from {Hz(sweep.StartHz)} to {Hz(sweep.EndHz)}, step {(sweep.StepHz / 1e3).ToString("N2", Ci)} kHz");
                var now = sweep.CurrentHz > 0 ? Loc.T($" - ascolto della portante a {Hz(sweep.CurrentHz)}", $" - listening to the carrier at {Hz(sweep.CurrentHz)}") : Loc.T(" - misura della potenza sui canali", " - measuring power on the channels");
                return Loc.T($"Sweep di frequenza DMR / D-STAR / C4FM {range}{now}", $"DMR / D-STAR / C4FM frequency sweep {range}{now}");
            }
            if (m.DvScanner.IsRunning)
            {
                var sc = m.DvScanner;
                var now = sc.CurrentHz > 0 ? Loc.T($" - ora su {Hz(sc.CurrentHz)} ({sc.CurrentMode} {sc.CurrentCallsign})".TrimEnd(), $" - now on {Hz(sc.CurrentHz)} ({sc.CurrentMode} {sc.CurrentCallsign})".TrimEnd()) : "";
                return Loc.T($"Scansione dei ripetitori DMR / D-STAR / C4FM noti{now}", $"Scanning the known DMR / D-STAR / C4FM repeaters{now}");
            }
            var hz = m.DigitalVoice.FrequencyHz;
            return hz > 0 ? Loc.T($"Ascolto della voce digitale (DMR / D-STAR / C4FM) a {Hz(hz)}", $"Listening to digital voice (DMR / D-STAR / C4FM) at {Hz(hz)}")
                          : Loc.T("Ascolto della voce digitale (DMR / D-STAR / C4FM)", "Listening to digital voice (DMR / D-STAR / C4FM)");
        }

        // The scanner: sweeping its list (with the range), or stopped on a channel that carries a signal
        private static string ScannerLine(ScannerEngine sc)
        {
            var cur = sc.CurrentHz;
            var chan = cur > 0 ? Hz(cur) + (sc.CurrentName.Length > 0 ? " (" + sc.CurrentName + ")" : "") : "";
            switch (sc.CurrentState)
            {
                case ScannerState.Receiving or ScannerState.Verifying or ScannerState.WaitResume when cur > 0:
                    return Loc.T($"Scanner fermo su {chan}: ricezione di una trasmissione", $"Scanner stopped on {chan}: receiving a transmission");
                case ScannerState.Paused when cur > 0:
                    return Loc.T($"Scanner in pausa su {chan}", $"Scanner paused on {chan}");
            }
            var n = sc.ScanCount;
            var span = Loc.T($"da {Hz(sc.ScanMinHz)} a {Hz(sc.ScanMaxHz)}", $"from {Hz(sc.ScanMinHz)} to {Hz(sc.ScanMaxHz)}");
            if (sc.IsToneScan) return Loc.T($"Scanner in ricerca dei toni (CTCSS/DCS) su {Hz(sc.ScanMinHz)}", $"Scanner looking for tones (CTCSS/DCS) on {Hz(sc.ScanMinHz)}");
            if (n == 1) return Loc.T($"Scanner in ascolto su {Hz(sc.ScanMinHz)}", $"Scanner listening on {Hz(sc.ScanMinHz)}");
            if (sc.ScanMemoryCount == n) return Loc.T($"Scansione delle memorie salvate: {n} memorie {span}", $"Scanning the saved memories: {n} memories {span}");
            var prio = sc.ScanMemoryCount > 0 ? Loc.T($" (più {sc.ScanMemoryCount} memorie prioritarie)", $" (plus {sc.ScanMemoryCount} priority memories)") : "";
            return sc.ScanIsRange ? Loc.T($"Scansione dell'intervallo {span} ({n} canali){prio}", $"Scanning the range {span} ({n} channels){prio}")
                                  : Loc.T($"Scansione dell'elenco di {n} frequenze {span}{prio}", $"Scanning the list of {n} frequencies {span}{prio}");
        }

        // A tuned receiver (SDR, shortwave, CB, Milsat, ham): "Receiving on the SDR tab, frequency 7.074,00 kHz in USB"
        private static string Tuned(SpectrumEngine e, string tab)
        {
            var freq = Hz(e.CenterFrequencyHz);
            var mode = e.AudioMode == DemodMode.AmSync ? "AM sync" : e.AudioMode.ToString().ToUpperInvariant();
            return Loc.T($"In ricezione sulla scheda {tab}, frequenza {freq} in {mode}", $"Receiving on the {tab} tab, frequency {freq} in {mode}");
        }
    }
}
