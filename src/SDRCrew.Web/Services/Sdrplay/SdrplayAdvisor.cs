using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace SDRCrew.Web.Services.Sdrplay
{
    /// <summary>One thing the advisor suggests: a wrong setting ("Fix") or a question about the aerial ("Question").</summary>
    public sealed record AdviceAction(string Label, Action Apply, string? ConfirmKey = null);
    public sealed record Advice(string Key, bool IsQuestion, string Title, string Text, IReadOnlyList<AdviceAction> Actions, string KeepLabel);
    public sealed record SdrplayCheck(string Model, long FreqHz, IReadOnlyList<Advice> Items);

    /// <summary>
    /// People who use an RSP often do not know how to set it up, and then say the program does not work. When the receiver starts, this looks at the
    /// settings against the frequency that is being listened to (broadcast and DAB notches on the very band that is wanted, the Hi-Z port above 60 MHz,
    /// bias-T on an aerial that may not want it, a stale ppm, manual gain at full on FM/DAB...) and proposes the right value; and on the models that have
    /// more than one aerial port it asks whether the aerial is really on the port in use. The app shows the answer in a window (Desktop) and applies the
    /// choice; what the user confirmed is remembered, so it is not asked again for the same setup.
    /// </summary>
    public static class SdrplayAdvisor
    {
        public static event Action<SdrplayCheck>? CheckReady;

        private static readonly object Gate = new();
        private static readonly string FilePath = Path.Combine(AppPaths.UserDataDir, "sdrplay_advice.json");
        private static HashSet<string>? _confirmed;
        private static int _busy;

        public static string ModelName(byte hwVer) => hwVer switch
        {
            1 => "RSP1", 255 => "RSP1A", 6 => "RSP1B", 2 => "RSP2", 3 => "RSPduo", 4 => "RSPdx", 7 => "RSPdx-R2", _ => "RSP",
        };

        public enum Band { Mw, Hf, VhfLow, Fm, Air, Vhf, Dab, Uhf, L }

        public static Band BandOf(long hz) => hz switch
        {
            < 1_800_000 => Band.Mw,
            < 30_000_000 => Band.Hf,
            < 87_000_000 => Band.VhfLow,
            < 108_000_000 => Band.Fm,
            < 137_000_000 => Band.Air,
            < 174_000_000 => Band.Vhf,
            < 240_000_000 => Band.Dab,
            < 1_000_000_000 => Band.Uhf,
            _ => Band.L,
        };

        private static string BandName(Band b) => b switch
        {
            Band.Mw => Loc.T("le onde medie", "medium wave"),
            Band.Hf => Loc.T("le onde corte (HF)", "shortwave (HF)"),
            Band.VhfLow => Loc.T("le VHF basse", "low VHF"),
            Band.Fm => Loc.T("la banda FM broadcast", "the FM broadcast band"),
            Band.Air => Loc.T("la banda aeronautica", "the airband"),
            Band.Vhf => Loc.T("le VHF", "VHF"),
            Band.Dab => Loc.T("la banda DAB (174-240 MHz)", "the DAB band (174-240 MHz)"),
            Band.Uhf => Loc.T("le UHF", "UHF"),
            _ => Loc.T("la banda L (oltre 1 GHz)", "L band (above 1 GHz)"),
        };

        private static bool HasNotch(byte hw) => hw is 255 or 6 or 2 or 3 or 4 or 7;
        private static bool HasDabNotch(byte hw) => hw is 255 or 6 or 3 or 4 or 7;
        private static bool HasBiasT(byte hw) => hw is 255 or 6 or 2 or 3 or 4 or 7;
        /// <summary>The index of the Hi-Z port in the antenna list of the model, -1 when it has none.</summary>
        private static int HiZIndex(byte hw) => hw switch { 2 => 2, 3 => 1, _ => -1 };

        private static string AntennaLabel(byte hw, int i)
        {
            var n = SdrplayOptions.AntennaNames(hw);
            return i >= 0 && i < n.Length ? n[i] : "?";
        }

        /// <summary>The check for a receiver that has just started on <paramref name="freqHz"/>; raises <see cref="CheckReady"/> when there is something to say.</summary>
        public static void Check(byte hwVer, long freqHz)
        {
            if (CheckReady == null) return;
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;             // a window is already open
            try
            {
                var items = Evaluate(hwVer, freqHz);
                if (items.Count == 0) { Interlocked.Exchange(ref _busy, 0); return; }
                CheckReady?.Invoke(new SdrplayCheck(ModelName(hwVer), freqHz, items));
            }
            catch { Interlocked.Exchange(ref _busy, 0); }
        }

        /// <summary>
        /// Called by the receiver when the automatic gain has had to push the RF stage almost to its minimum gain on VHF/UHF: with the broadcast notch off the very
        /// strong FM broadcast stations overload the front end, the gain is thrown away and weak signals (aircraft, repeaters, telemetry) disappear in the noise.
        /// A real log from an RSPduo showed exactly this on every tuning from 144 to 460 MHz.
        /// </summary>
        public static void CheckStrongBroadband(byte hwVer, long freqHz, int lnaState, int lnaMax)
        {
            if (CheckReady == null || !HasNotch(hwVer) || SdrplayOptions.BroadcastNotch) return;
            var band = BandOf(freqHz);
            if (band is not (Band.Air or Band.Vhf or Band.Uhf) || IsConfirmed($"strongfm:{band}")) return;
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
            try
            {
                var mhz = (freqHz / 1e6).ToString("0.###", System.Globalization.CultureInfo.CurrentCulture);
                // the notch filters exist on the SMA ports of the RSPduo (Tuner 1 and Tuner 2) but not on its Hi-Z port
                var onHiZ = HiZIndex(hwVer) >= 0 && SdrplayOptions.Antenna == HiZIndex(hwVer);
                var common = Loc.T($"Ascoltando {BandName(band)} ({mhz} MHz) il guadagno automatico ha dovuto abbassare l'amplificatore quasi al minimo (stato {lnaState} su {lnaMax}): di solito sono le radio FM broadcast, molto forti, che sovraccaricano l'ingresso e fanno sparire i segnali deboli. ",
                                   $"While listening to {BandName(band)} ({mhz} MHz) the automatic gain had to lower the amplifier almost to its minimum (state {lnaState} of {lnaMax}): it is usually the very strong FM broadcast stations overloading the input and burying weak signals. ");
                var item = new Advice($"strongfm:{band}", false, Loc.T("Segnali molto forti fuori banda", "Very strong out-of-band signals"),
                    common + (onHiZ
                        ? Loc.T("Il filtro notch FM non esiste sulla presa Hi-Z: usa una delle due prese SMA a 50 ohm (Tuner 1 o Tuner 2), scegli quella nelle opzioni e accendi il notch FM.",
                                "The FM notch filter does not exist on the Hi-Z port: use one of the two 50 ohm SMA ports (Tuner 1 or Tuner 2), pick it in the options and turn the FM notch on.")
                        : Loc.T("Il filtro notch FM taglia solo la banda 88-108 MHz e non danneggia questa frequenza: conviene accenderlo.",
                                "The FM notch filter only cuts the 88-108 MHz band and does not hurt this frequency: it is worth turning on.")),
                    new[] { onHiZ
                        ? new AdviceAction(Loc.T("Ho spostato l'antenna: usa Tuner 1 e accendi il notch FM", "I moved the aerial: use Tuner 1 and turn the FM notch on"), () => { SdrplayOptions.Antenna = 0; SdrplayOptions.BroadcastNotch = true; })
                        : new AdviceAction(Loc.T("Accendi il notch FM", "Turn the FM notch on"), () => SdrplayOptions.BroadcastNotch = true) }, Loc.T("Lascia com'è", "Leave it"));
                CheckReady?.Invoke(new SdrplayCheck(ModelName(hwVer), freqHz, new List<Advice> { item }));
            }
            catch { Interlocked.Exchange(ref _busy, 0); }
        }

        /// <summary>Dev aid: shows a made-up check in the window.</summary>
        public static void RaiseDemo(SdrplayCheck check) { if (Interlocked.CompareExchange(ref _busy, 1, 0) == 0) CheckReady?.Invoke(check); }

        /// <summary>Called by the window when it is closed.</summary>
        public static void Done() => Interlocked.Exchange(ref _busy, 0);

        public static List<Advice> Evaluate(byte hwVer, long freqHz)
        {
            var list = new List<Advice>();
            var band = BandOf(freqHz); var mhz = (freqHz / 1e6).ToString("0.###", System.Globalization.CultureInfo.CurrentCulture);
            var names = SdrplayOptions.AntennaNames(hwVer);
            var antenna = Math.Clamp(SdrplayOptions.Antenna, 0, Math.Max(0, names.Length - 1));
            Advice Fix(string key, string title, string text, string label, Action apply) =>
                new(key, false, title, text, new[] { new AdviceAction(label, apply) }, Loc.T("Lascia com'è", "Leave it"));

            // --- settings that work against the band that is wanted
            if (HasNotch(hwVer) && SdrplayOptions.BroadcastNotch && (band is Band.Mw || band is Band.Fm) && !IsConfirmed($"notch:{band}"))
                list.Add(Fix($"notch:{band}", Loc.T("Filtro notch attivo", "Notch filter is on"),
                    Loc.T($"Il filtro notch broadcast (MW/FM) è acceso, ma stai ascoltando {BandName(band)} ({mhz} MHz): taglia proprio il segnale che vuoi sentire. Va spento.",
                          $"The broadcast notch (MW/FM) is on, but you are listening to {BandName(band)} ({mhz} MHz): it cuts the very signal you want. It should be off."),
                    Loc.T("Spegni il notch", "Turn the notch off"), () => SdrplayOptions.BroadcastNotch = false));
            if (HasDabNotch(hwVer) && SdrplayOptions.DabNotch && band is Band.Dab && !IsConfirmed("dabnotch"))
                list.Add(Fix("dabnotch", Loc.T("Notch DAB attivo", "DAB notch is on"),
                    Loc.T($"Il filtro notch DAB è acceso, ma stai ascoltando la banda DAB ({mhz} MHz): taglia i programmi che cerchi. Va spento.",
                          $"The DAB notch is on, but you are listening to the DAB band ({mhz} MHz): it cuts the programmes you look for. It should be off."),
                    Loc.T("Spegni il notch DAB", "Turn the DAB notch off"), () => SdrplayOptions.DabNotch = false));
            if (HiZIndex(hwVer) >= 0 && antenna == HiZIndex(hwVer) && freqHz > 60_000_000 && !IsConfirmed($"hiz:{band}"))
                list.Add(Fix($"hiz:{band}", Loc.T("Presa Hi-Z sopra i 60 MHz", "Hi-Z port above 60 MHz"),
                    Loc.T($"Hai scelto la presa Hi-Z, che serve per le onde corte e funziona solo fino a circa 60 MHz; stai ascoltando {mhz} MHz. Per questa frequenza va usata una presa a 50 ohm.",
                          $"The Hi-Z port is selected; it is meant for shortwave and works only up to about 60 MHz, and you are listening to {mhz} MHz. For this frequency a 50 ohm port should be used."),
                    Loc.T($"Usa {AntennaLabel(hwVer, 0)}", $"Use {AntennaLabel(hwVer, 0)}"), () => SdrplayOptions.Antenna = 0));
            if (Math.Abs(SdrplayOptions.Ppm) > 5 && !IsConfirmed("ppm"))
                list.Add(Fix("ppm", Loc.T("Correzione ppm", "ppm correction"),
                    Loc.T($"È impostata una correzione di {SdrplayOptions.Ppm:0.#} ppm. Le SDRplay hanno un oscillatore molto preciso: quel valore di solito viene da una vecchia chiavetta RTL-SDR e sposta le frequenze. Il valore giusto è 0.",
                          $"A correction of {SdrplayOptions.Ppm:0.#} ppm is set. SDRplay receivers have a very accurate oscillator: that value usually comes from an old RTL-SDR dongle and shifts the frequencies. The right value is 0."),
                    Loc.T("Metti 0 ppm", "Set 0 ppm"), () => SdrplayOptions.Ppm = 0));
            if (SdrplayStages.Manual && SdrplayStages.Lna <= 1 && band is Band.Fm or Band.Dab or Band.Mw or Band.Air && !IsConfirmed($"gain:{band}"))
                list.Add(Fix($"gain:{band}", Loc.T("Guadagno manuale al massimo", "Manual gain at maximum"),
                    Loc.T($"Il guadagno è manuale e al massimo (stato LNA {SdrplayStages.Lna}), ma su {BandName(band)} i segnali sono forti: il ricevitore va in sovraccarico e si sente rumore o niente. Con il guadagno automatico se la cava da solo.",
                          $"Gain is manual and at maximum (LNA state {SdrplayStages.Lna}), but on {BandName(band)} signals are strong: the receiver overloads and you hear noise or nothing. Automatic gain handles it by itself."),
                    Loc.T("Usa il guadagno automatico", "Use automatic gain"), () => SdrplayStages.Set(false, SdrplayStages.Lna, SdrplayStages.Ifgr, SdrplayStages.SetPointDbfs)));

            // --- questions about the aerial
            if (HasBiasT(hwVer) && SdrplayOptions.BiasT && !IsConfirmed($"biast:{hwVer}:{antenna}"))
                list.Add(new Advice($"biast:{hwVer}:{antenna}", true, Loc.T("Bias-T acceso", "Bias-T is on"),
                    Loc.T("Il bias-T manda 4,7 volt sul cavo d'antenna: serve solo per antenne attive o preamplificatori che lo richiedono. Con un'antenna normale (un filo, una verticale, un dipolo) può dare problemi. Hai davvero un'antenna attiva collegata?",
                          "The bias-T sends 4.7 volts up the aerial cable: it is only for active aerials or preamplifiers that need it. With an ordinary aerial (a wire, a vertical, a dipole) it can cause trouble. Do you really have an active aerial connected?"),
                    new[] { new AdviceAction(Loc.T("No, spegni il bias-T", "No, turn the bias-T off"), () => SdrplayOptions.BiasT = false) },
                    Loc.T("Sì, tienilo acceso", "Yes, keep it on")));
            if (names.Length > 1 && !IsConfirmed($"ant:{hwVer}:{antenna}:{band}"))
            {
                var acts = new List<AdviceAction>();
                for (var i = 0; i < names.Length; i++)
                {
                    if (i == antenna) continue;
                    var idx = i; var label = names[i] + (idx == HiZIndex(hwVer) ? Loc.T(" (onde corte)", " (shortwave)") : "");
                    acts.Add(new AdviceAction(Loc.T($"Uso la presa {label}", $"I use the {label} port"), () => SdrplayOptions.Antenna = idx, $"ant:{hwVer}:{idx}:{band}"));
                }
                var hint = band is Band.Mw or Band.Hf && HiZIndex(hwVer) >= 0
                    ? Loc.T(" Per le onde corte molte antenne a filo funzionano meglio sulla presa Hi-Z.", " For shortwave many wire aerials work better on the Hi-Z port.")
                    : (band is Band.Mw or Band.Hf ? "" : Loc.T(" Sopra i 30 MHz serve una presa a 50 ohm.", " Above 30 MHz a 50 ohm port is needed."));
                list.Add(new Advice($"ant:{hwVer}:{antenna}:{band}", true, Loc.T("Controlla l'antenna", "Check the aerial"),
                    Loc.T($"Il ricevitore ({ModelName(hwVer)}) ha più prese d'antenna e ora sta usando «{names[antenna]}» per ascoltare {BandName(band)} ({mhz} MHz). L'antenna è collegata proprio a quella presa?{hint}",
                          $"The receiver ({ModelName(hwVer)}) has several aerial ports and is now using \"{names[antenna]}\" to listen to {BandName(band)} ({mhz} MHz). Is your aerial plugged into that very port?{hint}"),
                    acts, Loc.T("Sì, è quella giusta", "Yes, that is the right one")));
            }
            return list;
        }

        // ---------------------------------------------------------------- what the user already confirmed
        public static bool IsConfirmed(string key) { lock (Gate) return Confirmed().Contains(key); }

        /// <summary>Remembers that the user answered "leave it" / "it is right" for this advice: it is not shown again for the same setup.</summary>
        public static void Confirm(string key)
        {
            lock (Gate)
            {
                var c = Confirmed(); if (!c.Add(key)) return;
                try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!); File.WriteAllText(FilePath, JsonSerializer.Serialize(c)); } catch { }
            }
        }

        /// <summary>Forget every answer (the user wants to be asked again).</summary>
        public static void ResetAnswers() { lock (Gate) { _confirmed = new HashSet<string>(); try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { } } }

        private static HashSet<string> Confirmed()
        {
            if (_confirmed != null) return _confirmed;
            try { if (File.Exists(FilePath)) _confirmed = JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(FilePath)); } catch { }
            return _confirmed ??= new HashSet<string>();
        }
    }
}
