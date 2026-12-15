using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SDRCrew.Web.Models;

namespace SDRCrew.Web.Services.Diary
{
    /// <summary>Level: "ok", "info", "warn" or "bad".</summary>
    public sealed record DiagnosticFinding(string Level, string Text);

    /// <summary>
    /// "Why do I hear nothing?": looks at what the program knows right now (receivers found, which tabs are receiving, squelch, gain,
    /// direct sampling, recent errors in the log) and lists what is probably wrong, most important first. Plain rules, no network.
    /// </summary>
    public static class ListeningDiagnostics
    {
        public static async Task<List<DiagnosticFinding>> RunAsync(ModuleManager manager, DeviceEnumerator enumerator)
        {
            var f = new List<DiagnosticFinding>();

            // 1. receivers
            List<DeviceInfo> devices;
            try { devices = await enumerator.EnumerateAsync(); } catch { devices = new List<DeviceInfo>(); }
            var real = devices.Where(d => d.Index < 60 || d.Index >= 100).ToList();
            if (real.Count == 0)
                f.Add(new("bad", Loc.T("Non trovo nessun ricevitore. Controlla che la chiavetta sia infilata (meglio una porta USB diretta, non un hub) e guarda la scheda Info: lì c'è il controllo dei driver.",
                                       "I cannot find any receiver. Check that the dongle is plugged in (a direct USB port is better than a hub) and look at the Info tab: it has the driver check.")));
            else
            {
                f.Add(new("ok", Loc.T($"Ricevitori trovati: {real.Count} ({string.Join(", ", real.Select(d => d.Name).Take(3))}).", $"Receivers found: {real.Count} ({string.Join(", ", real.Select(d => d.Name).Take(3))}).")));
                var unusable = real.Where(d => !d.Usable && d.ActiveModule == null).ToList();
                if (unusable.Count > 0)
                    f.Add(new("warn", Loc.T($"{unusable.Count} ricevitore/i si vede ma non si apre ({string.Join(", ", unusable.Select(d => d.Name).Take(2))}): di solito manca il driver giusto (Zadig) o lo usa un altro programma. Vedi la scheda Info.",
                                            $"{unusable.Count} receiver(s) show up but cannot be opened ({string.Join(", ", unusable.Select(d => d.Name).Take(2))}): usually the right driver (Zadig) is missing or another program is using it. See the Info tab.")));
            }

            // 2. who is receiving
            var active = Enum.GetValues<ModuleKind>().Where(k => manager.ActiveDevice(k) >= 0).ToList();
            if (active.Count == 0)
                f.Add(new("warn", Loc.T("Nessuna scheda sta ricevendo: premi ▶ (Avvia) nella scheda che vuoi usare.", "No tab is receiving: press ▶ (Start) in the tab you want to use.")));
            else
                f.Add(new("ok", Loc.T("In ricezione: ", "Receiving: ") + string.Join(", ", active)));

            // 3. the audio receivers, tab by tab
            foreach (var (kind, name, e) in new[] { (ModuleKind.Spectrum, "SDR", manager.Spectrum), (ModuleKind.CitizenBand, "Citizen Band", manager.CitizenBand),
                                                    (ModuleKind.Shortwave, Loc.T("Onde corte", "Shortwave"), manager.Shortwave), (ModuleKind.Milsat, "Milsat", manager.Milsat) })
            {
                if (manager.ActiveDevice(kind) < 0) continue;
                var mhz = e.CenterFrequencyHz / 1e6;
                if (e.SquelchPercent > 0 && !e.SquelchIsOpen)
                    f.Add(new("warn", Loc.T($"{name}: lo squelch è chiuso (livello {e.SquelchPercent}): l'audio resta muto finché il segnale non lo supera. Abbassalo per sentire anche il rumore.",
                                            $"{name}: the squelch is closed (level {e.SquelchPercent}): the audio stays silent until the signal passes it. Lower it to hear the noise too.")));
                if (mhz > 0 && mhz < 24 && e.DirectSamplingMode == 0)
                    f.Add(new("warn", Loc.T($"{name}: sei su {mhz:0.000} MHz (onde corte) ma il campionamento diretto è spento: un RTL-SDR normale sotto i ~24 MHz non riceve senza «Direct sampling» (o il V4 con il suo convertitore).",
                                            $"{name}: you are on {mhz:0.000} MHz (shortwave) but direct sampling is off: a plain RTL-SDR cannot receive below ~24 MHz without \"Direct sampling\" (or a V4 with its converter).")));
                if (!e.GainAuto && e.ManualGainTenthsDb < 150)
                    f.Add(new("warn", Loc.T($"{name}: il guadagno manuale è basso ({e.ManualGainTenthsDb / 10.0:0.0} dB): prova ad alzarlo o a mettere il guadagno automatico.",
                                            $"{name}: the manual gain is low ({e.ManualGainTenthsDb / 10.0:0.0} dB): try raising it or switching to automatic gain.")));
                if (Math.Abs(e.FrequencyCorrectionPpm) > 100)
                    f.Add(new("warn", Loc.T($"{name}: la correzione di frequenza è di {e.FrequencyCorrectionPpm} ppm, valore insolito: se non l'hai impostata tu, rimettila a 0.",
                                            $"{name}: the frequency correction is {e.FrequencyCorrectionPpm} ppm, an unusual value: if you did not set it, put it back to 0.")));
                if (e.ChannelPowerDbfs < -85 && e.SquelchIsOpen)
                    f.Add(new("info", Loc.T($"{name}: sul canale c'è pochissimo segnale ({e.ChannelPowerDbfs:0} dBFS): potrebbe essere solo la frequenza sbagliata, l'antenna scollegata o una banda vuota in questo momento.",
                                            $"{name}: there is almost no signal on the channel ({e.ChannelPowerDbfs:0} dBFS): it may just be the wrong frequency, a disconnected antenna or an empty band right now.")));
            }

            // 4. errors in the program's log
            var errors = AppLog.GetText().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Contains("[err]") || l.Contains("errore", StringComparison.OrdinalIgnoreCase)
                                                                                          || l.Contains("error", StringComparison.OrdinalIgnoreCase) || l.Contains("failed", StringComparison.OrdinalIgnoreCase))
                .Reverse().Select(l => l.Length > 200 ? l[..200] + "…" : l).Distinct().Take(3).ToList();
            foreach (var l in errors) f.Add(new("warn", Loc.T("Dal registro del programma: ", "From the program's log: ") + l));

            // 5. what was last received
            var last = Diary.Read(DateTime.UtcNow.AddHours(-24)).LastOrDefault();
            if (last != null) f.Add(new("info", Loc.T($"Ultimo evento nel Diario: {last.Title} ({(DateTime.UtcNow - last.UtcTime).TotalMinutes:0} minuti fa).", $"Last event in the Diary: {last.Title} ({(DateTime.UtcNow - last.UtcTime).TotalMinutes:0} minutes ago).")));

            if (!f.Any(x => x.Level is "bad" or "warn"))
                f.Add(new("ok", Loc.T("Non vedo problemi evidenti nel programma. Controlla il volume di Windows e l'uscita audio scelta, l'antenna e che la frequenza sia quella giusta.",
                                      "I see no obvious problem in the program. Check the Windows volume and the chosen audio output, the antenna, and that the frequency is the right one.")));
            return f.OrderBy(x => x.Level switch { "bad" => 0, "warn" => 1, "info" => 2, _ => 3 }).ToList();
        }
    }
}
