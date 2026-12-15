using System.Collections.Generic;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Views.Satellite
{
    /// <summary>One line of the in-app guide: what can be received, on which frequency, with which dongle and antenna.</summary>
    public sealed record SatGuideRow(string Signal, string Freq, string Dongle, string Antenna, string Note, int Level)
    {
        /// <summary>0 = easy (an RTL-SDR and a simple antenna), 1 = needs an LNA or a dish, 2 = needs a wide-band SDR / a tracking dish.</summary>
        public string LevelText => Level switch { 0 => Loc.T("Facile", "Easy"), 1 => Loc.T("Impegnativo", "Demanding"), _ => Loc.T("Solo con SDR a banda larga", "Wide-band SDR only") };
        public string LevelDot => Level switch { 0 => "●", 1 => "●", _ => "●" };
        public string LevelColor => Level switch { 0 => "#2ECC71", 1 => "#F5A623", _ => "#E74C3C" };
    }

    /// <summary>The table of the guide. Frequencies and sample rates match the catalog; antenna advice is indicative.</summary>
    public static class SatGuide
    {
        public static IReadOnlyList<SatGuideRow> Rows => new[]
        {
            new SatGuideRow("Meteor-M2 3/4 (LRPT)", "137,1 – 137,9 MHz", "RTL-SDR", Loc.T("Dipolo a V o QFH con vista libera del cielo; LNA 137 MHz e filtro opzionali", "V-dipole or QFH with a clear sky view; 137 MHz LNA and filter optional"),
                Loc.T("Il più facile: immagini a colori, passaggi di ~14 minuti.", "The easiest: colour pictures, ~14-minute passes."), 0),
            new SatGuideRow("NOAA APT", "137,1 – 137,9 MHz", "RTL-SDR", Loc.T("Come i Meteor", "Same as the Meteors"),
                Loc.T("Nel catalogo NOAA 18 (giugno 2025) e NOAA 19 (agosto 2025) risultano spenti: verifica prima che trasmettano.", "In the catalog NOAA 18 (June 2025) and NOAA 19 (August 2025) are switched off: check they transmit first."), 0),
            new SatGuideRow(Loc.T("Satelliti radioamatoriali FM e lineari (HAM)", "Amateur FM and linear satellites (HAM)"), "145 / 435 MHz", "RTL-SDR",
                Loc.T("Yagi a mano o a 2 elementi, anche un'antenna a stilo per i passaggi alti; ascolto con Doppler automatico", "Hand-held or 2-element Yagi, even a whip for high passes; listening with automatic Doppler"),
                Loc.T("Transponder lineari, FM, FT4.", "Linear and FM transponders, FT4."), 0),
            new SatGuideRow(Loc.T("ISS: voce, SSTV e APRS", "ISS: voice, SSTV and APRS"), "145,800 / 437,550 / 437,825 MHz", "RTL-SDR", Loc.T("Stilo o dipolo, anche in finestra", "Whip or dipole, even at a window"),
                Loc.T("Voce e scuole 145,800; SSTV Robot 36 a 437,550 solo durante le serie; APRS 1200 baud a 437,825 (in prova); ripetitore 437,800 (uplink 145,990, PL 67). Frequenze verificate il 15/11/2026: controlla ARISS.", "Voice and schools 145.800; SSTV Robot 36 on 437.550 only during series; APRS 1200 baud on 437.825 (testing); repeater 437.800 (uplink 145.990, PL 67). Checked on 2026-11-15: check ARISS."), 0),
            new SatGuideRow(Loc.T("Cubesat: telemetria e SSDV (1200 / 9600 baud)", "Cubesats: telemetry and SSDV (1200 / 9600 baud)"), "435 – 437 MHz", "RTL-SDR",
                Loc.T("Yagi a 435 MHz, meglio con LNA; correggi il Doppler", "435 MHz Yagi, better with an LNA; correct the Doppler"),
                Loc.T("I 9600 baud (G3RUH) sono decodificati dal segnale IQ: serve una sintonia precisa.", "9600 baud (G3RUH) is decoded from the IQ signal: accurate tuning is needed."), 1),
            new SatGuideRow(Loc.T("Milsat UHF (satelliti geostazionari)", "UHF Milsat (geostationary)"), "243 – 270 MHz", "RTL-SDR",
                Loc.T("Elica o yagi a 260 MHz in polarizzazione circolare destra, puntata al satellite, con LNA", "260 MHz helix or yagi, right-hand circular, pointed at the satellite, with an LNA"),
                Loc.T("Molti canali sono cifrati o vuoti. La scheda indica quali satelliti vedi dal tuo locator.", "Many channels are encrypted or idle. The tab shows which satellites you can see from your locator."), 1),
            new SatGuideRow("Elektro-L, GK-2A, FengYun-4 (LRIT)", "1,69 GHz", "RTL-SDR", Loc.T("Parabola ~65 cm o più, LNA e filtro a 1,69 GHz, puntata al satellite", "Dish ~65 cm or more, LNA and 1.69 GHz filter, pointed at the satellite"),
                Loc.T("Visibilità dipende dalla tua posizione: GOES solo da Americhe/Atlantico. Non ancora provato dal vivo.", "Visibility depends on your position: GOES only from the Americas/Atlantic. Not yet tested live."), 1),
            new SatGuideRow("Inmarsat STD-C, Aero", "1,54 GHz", "RTL-SDR", Loc.T("Patch o elica con LNA, puntata al satellite (dall'Italia ~25°E)", "Patch or helix with an LNA, pointed at the satellite (from Italy ~25°E)"),
                Loc.T("STD-C: messaggi di sicurezza marittima. Non ancora provato dal vivo.", "STD-C: maritime safety messages. Not yet tested live."), 1),
            new SatGuideRow("NOAA HRPT", "~1,7 GHz", Loc.T("RTL-SDR al limite (3 MS/s)", "RTL-SDR at its limit (3 MS/s)"), Loc.T("Parabola con inseguimento", "Tracking dish"),
                Loc.T("A 3 MS/s un RTL-SDR è instabile. Nel catalogo i NOAA risultano spenti.", "At 3 MS/s an RTL-SDR is unstable. The catalog lists NOAA as switched off."), 2),
            new SatGuideRow(Loc.T("MetOp, FengYun-3 (AHRPT)", "MetOp, FengYun-3 (AHRPT)"), "~1,7 GHz", "Airspy / HackRF / SDRplay", Loc.T("Parabola con inseguimento e LNA", "Tracking dish and LNA"),
                Loc.T("Servono 6 MS/s: non fattibile con un RTL-SDR. Con Airspy, HackRF o SDRplay si sblocca da sola (supporto non ancora provato su un dispositivo reale).", "Needs 6 MS/s: not possible with an RTL-SDR. It unlocks by itself with an Airspy, HackRF or SDRplay (support not yet tested on a real device)."), 2),
            new SatGuideRow(Loc.T("Banda X e banda S (Aqua, Terra, NOAA-20/21, Jason-3…)", "X and S band (Aqua, Terra, NOAA-20/21, Jason-3…)"), "2 – 8 GHz", "Airspy / HackRF / SDRplay", Loc.T("Parabola con inseguimento e convertitore", "Tracking dish and downconverter"),
                Loc.T("La banda S (2,2 GHz) è raggiungibile solo con un HackRF; la banda X (8 GHz) oltre la portata di tutti, serve un convertitore. Le pipeline di SatDump sono nella scheda Cattura.", "S band (2.2 GHz) is reachable only with a HackRF; X band (8 GHz) is beyond all of them and needs a downconverter. SatDump pipelines are in the Capture tab."), 2),
        };
    }
}
