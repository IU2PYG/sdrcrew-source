using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SDRCrew.Web.Services.Satellite
{
    public enum SatKind
    {
        /// <summary>Low orbit: it comes and goes, so it has passes that are predicted from the TLE.</summary>
        Leo,
        /// <summary>Geostationary (or a fixed beam): always there, nothing to predict - capture for a few minutes.</summary>
        Geo,
    }

    /// <summary>One way SatDump can decode a signal: its pipeline and the IQ sample rate that the dongle records for it.</summary>
    public sealed record SatMode(string Id, string Name, string Pipeline, int SampleRate, string Extra = "")
    {
        /// <summary>An RTL-SDR tops out at ~3.2 MS/s: anything wider waits for the Airspy / HackRF / SDRplay sources.</summary>
        public bool NeedsWideSdr => SampleRate > SatCatalog.MaxSampleRate;
    }

    public sealed record SatTarget(string Name, int Norad, double FrequencyMHz, string[] ModeIds, SatKind Kind = SatKind.Leo,
                                   string Hint = "", string HintEn = "", int DefaultMinutes = 0, SDRCrew.Web.Models.DemodMode? ListenMode = null, double PassbandKHz = 0, bool Sstv = false, bool Archive = false, bool Ft4 = false, bool Funcube = false)
    {
        public bool IsGeo => Kind == SatKind.Geo;
        /// <summary>An amateur (HAM) satellite: listened to live on its downlink (no SatDump decoding), with Doppler.</summary>
        public bool IsHam => ListenMode != null;
        /// <summary>"main" (shown first), "other" (collapsed) or "ham".</summary>
        public string Group => Archive ? "archive" : IsHam ? "ham" : SatCatalog.MainNames.Contains(Name) ? "main" : "other";
        public string LocalHint => Loc.T(Hint, string.IsNullOrEmpty(HintEn) ? Hint : HintEn);
    }

    /// <summary>What a Satellite recording is decoded with. Built-in catalog of what an RTL-SDR can actually receive.</summary>
    public static class SatCatalog
    {
        /// <summary>What the receiver chosen for the satellites can do. An RTL-SDR until <see cref="SetSource"/> says otherwise.</summary>
        public static int MaxSampleRate { get; private set; } = 3_200_000;
        public static double MaxFreqMHz { get; private set; } = 1766;
        public static string SourceName { get; private set; } = "RTL-SDR";
        public static bool SourceIsWide { get; private set; }

        public static void SetSource(int deviceIndex)
        {
            var s = SDRCrew.Web.Services.Soapy.SourceLimits.For(deviceIndex);
            MaxSampleRate = (int)s.MaxRateHz; MaxFreqMHz = s.MaxFreqMHz; SourceName = s.Name; SourceIsWide = s.Wide;
        }
        // SatDump 1.2.2 pipeline ids (see its pipelines\*.json). The rates are what the dongle can do
        // (225-300 kS/s or 0.9-3.2 MS/s) and are enough for each signal's bandwidth.
        private static readonly SatMode[] BaseModes =
        {
            new("lrpt72",  "LRPT 72k",  "meteor_m2-x_lrpt",      288_000, "--dc_block --fill_missing true"),
            new("lrpt80",  "LRPT 80k",  "meteor_m2-x_lrpt_80k",  288_000, "--dc_block --fill_missing true"),
            new("elektro_lrit", "LRIT (Elektro-L)", "elektro_lrit", 1_024_000, "--dc_block"),
            new("elektro_hrit", "HRIT (Elektro-L)", "elektro_hrit", 2_400_000, "--dc_block"),
            new("gk2a_lrit",    "LRIT (GK-2A)",     "gk2a_lrit",    1_024_000, "--dc_block"),
            new("goes_hrit",    "HRIT (GOES-R)",    "goes_hrit",    2_400_000, "--dc_block"),
            new("fy4a_lrit",    "LRIT (FengYun-4A)", "fengyun4_a_lrit", 1_024_000, "--dc_block"),
            new("fy4b_lrit",    "LRIT (FengYun-4B)", "fengyun4_b_lrit", 1_024_000, "--dc_block"),
            new("fy4a_hrit",    "HRIT (FengYun-4A)", "fengyun4_a_hrit", 2_400_000, "--dc_block"),
            new("noaa_apt",   "APT",   "noaa_apt",   288_000, "--dc_block"),
            new("noaa_hrpt",  "HRPT",  "noaa_hrpt",  3_000_000, "--dc_block"),
            new("meteor_hrpt","HRPT (Meteor-M)", "meteor_hrpt", 3_000_000, "--dc_block"),
            new("metop_ahrpt","AHRPT (MetOp)", "metop_ahrpt", 3_000_000, "--dc_block"),
            new("metop_ahrpt","AHRPT", "metop_ahrpt",6_000_000, "--dc_block"),
            new("fy3c_ahrpt", "AHRPT", "fengyun3_c_ahrpt", 6_000_000, "--dc_block"),
            new("stdc",   "STD-C (EGC)",   "inmarsat_std_c",    288_000, "--dc_block"),
            new("iridium", "Iridium",       "iridium",           2_400_000, "--dc_block"),
            new("orbcomm", "ORBCOMM",       "orbcomm",           1_024_000, "--dc_block"),
            new("aero6",  "Aero 0.6k",     "inmarsat_aero_6",   288_000, "--dc_block"),
            new("aero12", "Aero 1.2k",     "inmarsat_aero_12",  288_000, "--dc_block"),
            new("aero84", "Aero 8.4k",     "inmarsat_aero_84",  288_000, "--dc_block"),
            new("aero105","Aero 10.5k",    "inmarsat_aero_105", 288_000, "--dc_block"),
        };


        // Scientific / Earth-observation satellites: frequencies are the ones SatDump's own pipelines use (X-band NOAA-20 / JPSS 7812 MHz
        // double-checked online), NORAD ids from CelesTrak. All but a few L-band ones are out of an RTL-SDR's reach: they are listed so
        // the passes can be predicted today and capture switches on once the wide-band SDR sources arrive.
        private static readonly SatMode[] ScienceModes =
        {
            new("aura_db", "X-band DB", "aura_db", 15000000, "--dc_block"),
            new("aqua_db", "X-band DB", "aqua_db", 15000000, "--dc_block"),
            new("terra_db", "X-band DB", "terra_db", 45000000, "--dc_block"),
            new("npp_hrd", "X-band HRD", "npp_hrd", 25000000, "--dc_block"),
            new("jpss_hrd", "X-band HRD", "jpss_hrd", 40000000, "--dc_block"),
            new("landsat_ldcm_link", "X-band", "landsat_ldcm_link", 300000000, "--dc_block"),
            new("cryosat_dump", "X-band dump", "cryosat_dump", 60000000, "--dc_block"),
            new("gcom_w1_link", "X-band", "gcom_w1_link", 20000000, "--dc_block"),
            new("gcom_s_band", "S-band", "gcom_s_band", 6000000, "--dc_block"),
            new("sentinel6_tlm", "S-band TLM", "sentinel6_tlm", 6000000, "--dc_block"),
            new("jason3_link", "S-band", "jason3_link", 3000000, "--dc_block"),
            new("swot_tlm", "S-band TLM", "swot_tlm", 6000000, "--dc_block"),
            new("smap_s_link", "S-band", "smap_s_link", 3000000, "--dc_block"),
            new("saocom_1ab_tlm_dump", "S-band TLM", "saocom_1ab_tlm_dump", 6000000, "--dc_block"),
            new("paz_s_tlm", "S-band TLM", "paz_s_tlm", 6000000, "--dc_block"),
            new("cheops_link", "S-band", "cheops_link", 3000000, "--dc_block"),
            new("timed_dump", "S-band", "timed_dump", 6000000, "--dc_block"),
            new("mats_dump", "S-band", "mats_dump", 6000000, "--dc_block"),
            new("hinode_s_dump", "S-band", "hinode_s_dump", 6000000, "--dc_block"),
            new("dmsp_rtd", "S-band", "dmsp_rtd", 4000000, "--dc_block"),
            new("proba1_dump", "S-band", "proba1_dump", 4000000, "--dc_block"),
            new("proba2_dump", "S-band", "proba2_dump", 4000000, "--dc_block"),
            new("probav_s_dump", "S-band", "probav_s_dump", 4000000, "--dc_block"),
            new("coriolis_db", "S-band", "coriolis_db", 2000000, "--dc_block"),
            new("wsf_m_db", "S-band", "wsf_m_db", 2000000, "--dc_block"),
            new("formosat5_s_dump", "S-band", "formosat5_s_dump", 6000000, "--dc_block"),
            new("umka_1_dump", "S-band", "umka_1_dump", 6000000, "--dc_block"),
            new("bluewalker3_wide", "S-band wide", "bluewalker3_wide", 6000000, "--dc_block"),
            new("saral_l_band", "L-band DB", "saral_l_band", 3000000, "--dc_block"),
            new("oceansat3_argos", "L-band", "oceansat3_argos", 3000000, "--dc_block"),
            new("metop_dump", "X-band dump", "metop_dump", 45000000, "--dc_block"),
        };

        private static SatTarget Sci(string name, int norad, double freqMHz, string pipeline, char band)
        {
            var b = band == 'X' ? "banda X" : band == 'S' ? "banda S" : "banda L";
            var be = band == 'X' ? "X-band" : band == 'S' ? "S-band" : "L-band";
            var f = freqMHz > 0 ? $" {freqMHz.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} MHz" : "";
            return new SatTarget(name, norad, freqMHz, new[] { pipeline }, SatKind.Leo,
                $"Satellite scientifico, {b}{f}: serve parabola con inseguimento e un SDR a banda larga (Airspy/HackRF/SDRplay). Verifica che sia ancora in servizio.",
                $"Scientific satellite, {be}{f}: needs a tracking dish and a wide-band SDR (Airspy/HackRF/SDRplay). Check it is still in service.");
        }

        private static readonly SatTarget[] ScienceTargets =
        {
            Sci("AURA", 28376, 8160.000, "aura_db", 'X'),
            Sci("AQUA", 27424, 8160.000, "aqua_db", 'X'),
            Sci("TERRA", 25994, 8212.500, "terra_db", 'X'),
            Sci("SUOMI NPP", 37849, 7812.000, "npp_hrd", 'X'),
            Sci("NOAA 20 (JPSS-1)", 43013, 7812.000, "jpss_hrd", 'X'),
            Sci("NOAA 21 (JPSS-2)", 54234, 7812.000, "jpss_hrd", 'X'),
            Sci("LANDSAT 8", 39084, 0.000, "landsat_ldcm_link", 'X'),
            Sci("LANDSAT 9", 49260, 0.000, "landsat_ldcm_link", 'X'),
            Sci("CRYOSAT 2", 36508, 0.000, "cryosat_dump", 'X'),
            Sci("GCOM-W1 (SHIZUKU)", 38337, 8245.000, "gcom_w1_link", 'X'),
            Sci("GCOM-C (SHIKISAI)", 43065, 2220.000, "gcom_s_band", 'S'),
            Sci("SENTINEL-6A", 46984, 2256.750, "sentinel6_tlm", 'S'),
            Sci("JASON-3", 41240, 2215.920, "jason3_link", 'S'),
            Sci("SWOT", 54754, 2282.400, "swot_tlm", 'S'),
            Sci("SMAP", 40376, 2274.000, "smap_s_link", 'S'),
            Sci("SAOCOM 1A", 43641, 2255.450, "saocom_1ab_tlm_dump", 'S'),
            Sci("SAOCOM 1B", 46265, 2255.500, "saocom_1ab_tlm_dump", 'S'),
            Sci("PAZ", 43215, 2285.000, "paz_s_tlm", 'S'),
            Sci("CHEOPS", 44874, 2208.500, "cheops_link", 'S'),
            Sci("TIMED", 26998, 2214.970, "timed_dump", 'S'),
            Sci("MATS", 54227, 2214.000, "mats_dump", 'S'),
            Sci("HINODE (SOLAR-B)", 29479, 2256.220, "hinode_s_dump", 'S'),
            Sci("DMSP F17", 29522, 2252.500, "dmsp_rtd", 'S'),
            Sci("DMSP F18", 35951, 2252.500, "dmsp_rtd", 'S'),
            Sci("PROBA-1", 26958, 2235.000, "proba1_dump", 'S'),
            Sci("PROBA-2", 36037, 2235.000, "proba2_dump", 'S'),
            Sci("PROBA-V", 39159, 2235.000, "probav_s_dump", 'S'),
            Sci("CORIOLIS", 27640, 2221.500, "coriolis_db", 'S'),
            Sci("WSF-M", 59481, 2252.500, "wsf_m_db", 'S'),
            Sci("FORMOSAT-5", 42920, 2215.000, "formosat5_s_dump", 'S'),
            Sci("UMKA 1 (RS40S)", 57172, 2402.000, "umka_1_dump", 'S'),
            Sci("BLUEWALKER-3", 53807, 2245.000, "bluewalker3_wide", 'S'),
            Sci("SARAL", 39086, 1698.400, "saral_l_band", 'L'),
            Sci("EOS-6 (OCEANSAT-3)", 54361, 1703.000, "oceansat3_argos", 'L'),
        };

        private static SatMode[]? _modes;
        public static SatMode[] Modes => _modes ??= BaseModes.Concat(ScienceModes).ToArray();
        private static SatTarget[]? _targets;
        public static SatTarget[] Targets => _targets ??= BaseTargets.Concat(ScienceTargets).Concat(HamTargets).Concat(DynamicHam).Concat(_custom).ToArray();

        private static List<SatTarget> _custom = new();
        /// <summary>Satellites the user added from the archive (position and passes only: no frequency).</summary>
        public static IReadOnlyList<SatTarget> CustomTargets => _custom;

        public static void SetCustom(IEnumerable<CustomSat> sats)
        {
            var known = new HashSet<int>(BaseTargets.Concat(ScienceTargets).Concat(HamTargets).Select(t => t.Norad));
            _custom = sats.Where(s => s.Norad > 0 && !known.Contains(s.Norad)).GroupBy(s => s.Norad).Select(g => g.First())
                .Select(s => new SatTarget(string.IsNullOrWhiteSpace(s.Name) ? "NORAD " + s.Norad : s.Name, s.Norad, 0, Array.Empty<string>(), SatKind.Leo,
                    "Satellite dall'archivio: solo posizione e passaggi (nessuna frequenza nota).", "Satellite from the archive: position and passes only (no known frequency).", 0, null, 0, false, true)).ToList();
            _targets = null;
        }

        /// <summary>True if this NORAD id is already one of the built-in satellites.</summary>
        public static bool IsBuiltIn(int norad) => BaseTargets.Concat(ScienceTargets).Concat(HamTargets).Any(t => t.Norad == norad) || DynamicHam.Any(t => t.Norad == norad);

        private static List<SatTarget>? _dyn;
        /// <summary>HAM downlinks from the SatNOGS DB (cached on disk), for satellites that are not in the curated list above.</summary>
        public static IReadOnlyList<SatTarget> DynamicHam => _dyn ??= SatNogsDb.BuildTargets(HamTargets.Select(h => h.Norad).ToHashSet());

        /// <summary>Call after a SatNOGS sync so the catalog picks up the new rows.</summary>
        public static void ReloadDynamicHam() { _dyn = null; _targets = null; }

        public static readonly HashSet<string> MainNames = new()
        {
            "METEOR-M2 3", "METEOR-M2 4", "NOAA 15", "NOAA 18", "NOAA 19", "FENGYUN 3C", "FENGYUN 4A", "FENGYUN 4B",
            "INMARSAT STD-C", "INMARSAT Aero", "ELEKTRO-L 3",
        };

        // Amateur satellites: downlinks as listed on AMSAT's live FM / linear pages (checked 2026-10; passbands of the linear ones are
        // centred). Uplinks are deliberately not kept: this is for listening. Which of them is switched on changes over time.
        private static readonly SatTarget[] HamTargets =
        {
            // ISS: frequencies checked on the ARISS pages on 2026-11-15 (research_notes/ISS_frequenze_verifica.md); the status changes often, so each note says to check ARISS
            Ham("ISS (ZARYA)", 25544, 145.800, FM, "Voce e collegamenti ARISS con le scuole a 145,800 FM (solo ricezione; uplink 144,490 Regioni 2/3, 145,200 Regione 1). Verifica il calendario e lo stato su ARISS.", "ARISS voice and school contacts on 145.800 FM (receive only; uplink 144.490 Regions 2/3, 145.200 Region 1). Check the ARISS calendar and status.", 0, false),
            Ham("ISS (ZARYA) SSTV", 25544, 437.550, FM, "Immagini SSTV (Robot 36) a 437,550 solo durante le serie ARISS: verifica le date su ariss.org (la Serie 35 è dal 9 al 16 novembre 2026). Il vecchio 145,800 PD120 non è più usato.", "SSTV pictures (Robot 36) on 437.550 only during ARISS series: check the dates on ariss.org (Series 35 runs 9-16 November 2026). The old 145.800 PD120 is no longer used.", 0, true),
            Ham("ISS (ZARYA) ripetitore", 25544, 437.800, FM, "Ripetitore FM incrociato NA1SS (Columbus): ascolto a 437,800; l'uplink è 145,990 con tono 67 Hz. Spesso spento durante le attività: verifica lo stato su ARISS.", "NA1SS crossband FM repeater (Columbus): listen on 437.800; uplink is 145.990 with 67 Hz tone. Often off during operations: check ARISS."),
            Ham("ISS (ZARYA) APRS", 25544, 437.825, FM, "APRS RS0ISS a 1200 baud su 437,825 (alias ARISS), in prova/risoluzione problemi. Il vecchio 145,825 non è confermato.", "RS0ISS APRS at 1200 baud on 437.825 (alias ARISS), under testing/troubleshooting. The old 145.825 is not confirmed."),
            Ham("SAUDISAT 1C (SO-50)", 27607, 436.795, FM, "Ripetitore FM (timer di 10 minuti da armare in salita).", "FM repeater (10-minute timer that must be armed on the uplink)."),
            Ham("RADFXSAT (FOX-1B)", 43017, 145.960, FM, "Ripetitore FM. Poca batteria: spesso spento in eclissi.", "FM repeater. Low battery: often off in eclipse."),
            Ham("ASRTU-1 (AO-123)", 61781, 435.400, FM, "Ripetitore FM.", "FM repeater."),
            Ham("LILACSAT-2", 40908, 437.200, FM, "Ripetitore FM senza orario fisso; altrimenti solo il faro di telemetria.", "FM repeater with no set schedule; otherwise only the telemetry beacon."),
            Ham("QMR-KWT-2 (RS95S)", 67291, 436.950, FM, "FM, acceso durante i test; trasmette anche SSTV.", "FM, on during testing; also sends SSTV.", 0, true),
            Ham("TEVEL2-1", 63217, 436.400, FM, "Faro in 9600 bps BPSK (G3RUH); transponder FM a 145,970 su altri orari.", "Beacon at 9600 bps BPSK (G3RUH)."),
            Ham("RS-44 & BREEZE-KM R/B", 44909, 435.640, USB, "Transponder lineare SSB/CW: banda 435,610-435,670, faro CW 435,605.", "Linear SSB/CW transponder: passband 435.610-435.670, CW beacon 435.605.", 30),
            Ham("JAS-2 (FO-29)", 24278, 435.850, USB, "Transponder lineare SSB/CW: banda 435,800-435,900, faro CW 435,795.", "Linear SSB/CW transponder: passband 435.800-435.900, CW beacon 435.795.", 50),
            // FT4 calling frequencies agreed by the satellite community (downlink side; not in SatNOGS). Source: JH1NHK's list as reproduced by FBSAT59.
            Ham("RS-44 · FT4 (chiamata)", 44909, 435.612, USB, "Frequenza di chiamata FT4 della comunità dentro la banda del transponder. Il decodificatore FT4 si attiva da solo.", "Community FT4 calling frequency inside the transponder passband. The FT4 decoder switches on by itself.", 0, false, true),
            Ham("JO-97 · FT4 (chiamata)", 43803, 145.857, USB, "Frequenza di chiamata FT4 della comunità (transponder U/V).", "Community FT4 calling frequency (U/V transponder).", 0, false, true),
            Ham("MO-122 (MESAT-1) · FT4 (chiamata)", 60209, 435.812, USB, "Frequenza di chiamata FT4 della comunità.", "Community FT4 calling frequency.", 0, false, true),
            Ham("AO-73 (FUNcube-1) · FT4 (chiamata)", 39444, 145.952, USB, "Frequenza di chiamata FT4 della comunità (transponder U/V).", "Community FT4 calling frequency (U/V transponder).", 0, false, true),
            Ham("AO-73 (FUNcube-1) · telemetria", 39444, 145.935, USB, "Telemetria BPSK 1200 baud a 145,935 MHz: il decodificatore nativo si attiva da solo e mostra batteria, temperature, sensori di sole, orbita intera e i messaggi per le scuole. Serve il Doppler automatico.", "1200 baud BPSK telemetry at 145.935 MHz: the native decoder switches on by itself and shows battery, temperatures, sun sensors, whole orbit data and the messages for schools. Needs automatic Doppler.", 0, false, false, true),
            Ham("OSCAR 7 (AO-7)", 7530, 145.950, USB, "Modo B lineare: banda 145,925-145,975; funziona solo con luce solare continua.", "Mode B linear: passband 145.925-145.975; only works in continuous sunlight.", 25),
        };

        private const SDRCrew.Web.Models.DemodMode FM = SDRCrew.Web.Models.DemodMode.Nfm, USB = SDRCrew.Web.Models.DemodMode.Usb;

        private static SatTarget Ham(string name, int norad, double mhz, SDRCrew.Web.Models.DemodMode mode, string it, string en, double passKHz = 0, bool sstv = false, bool ft4 = false, bool funcube = false) =>
            new(name, norad, mhz, Array.Empty<string>(), SatKind.Leo, it, en, 0, mode, passKHz, sstv, false, ft4, funcube);

        public static SatMode? Mode(string id) => Modes.FirstOrDefault(m => m.Id == id);

        private static readonly SatTarget[] BaseTargets =
        {
            // --- low orbit, weather images on 137 MHz: both bit rates are tried, whichever gives pictures wins
            new("METEOR-M2 3", 57166, 137.900, new[] { "lrpt72", "lrpt80" }, SatKind.Leo,
                "Immagini meteo LRPT sui 137 MHz. Prova da sola 72k e 80k.", "LRPT weather images on 137 MHz. Tries 72k and 80k on its own."),
            new("METEOR-M2 4", 59051, 137.900, new[] { "lrpt72", "lrpt80" }, SatKind.Leo,
                "Immagini meteo LRPT sui 137 MHz. Prova da sola 72k e 80k.", "LRPT weather images on 137 MHz. Tries 72k and 80k on its own."),

            // --- low orbit, L-band direct broadcast: dish + tracking, and more bandwidth than an RTL-SDR gives (needs Airspy/HackRF/SDRplay)
            new("METOP-B", 38771, 1701.300, new[] { "metop_ahrpt", "metop_dump" }, SatKind.Leo,
                "AHRPT (1701,3 MHz): serve parabola con inseguimento e un SDR a banda larga (Airspy/HackRF/SDRplay).", "AHRPT (1701.3 MHz): needs a tracking dish and a wide-band SDR (Airspy/HackRF/SDRplay)."),
            new("ORBCOMM FM103", 40091, 137.500, new[] { "orbcomm" }, SatKind.Leo,
                "Downlink ORBCOMM 137-138 MHz (4800 baud): pacchetti con checksum, sincronismo, effemeride e posizione del satellite. Basta un'antenna a V/QFH e un RTL-SDR; centro 137,5 MHz copre i canali 137,25-137,75.", "ORBCOMM downlink 137-138 MHz (4800 baud): checksummed packets, sync, ephemeris and satellite position. A V-dipole/QFH and an RTL-SDR are enough; centre 137.5 MHz covers the 137.25-137.75 channels."),
            new("IRIDIUM", 0, 1626.000, new[] { "iridium" }, SatKind.Geo,
                "Iridium (banda L 1616-1626,5 MHz): rivela i burst su tutta la banda registrata, ring alert con satellite, fascio e posizione, broadcast con ora di rete. Serve patch/elica + LNA; un RTL-SDR copre 2,4 MHz alla volta (imposta la frequenza che vedi nello spettro).", "Iridium (L-band 1616-1626.5 MHz): finds the bursts over the whole recorded band, ring alerts with satellite, beam and position, broadcast with network time. Needs a patch/helix + LNA; an RTL-SDR covers 2.4 MHz at a time (set the frequency you see on the spectrum)."),
            new("METOP-C", 43689, 1701.300, new[] { "metop_ahrpt", "metop_dump" }, SatKind.Leo,
                "AHRPT (1701,3 MHz): serve parabola con inseguimento e un SDR a banda larga (Airspy/HackRF/SDRplay).", "AHRPT (1701.3 MHz): needs a tracking dish and a wide-band SDR (Airspy/HackRF/SDRplay)."),
            new("FENGYUN 3C", 39260, 1701.400, new[] { "fy3c_ahrpt" }, SatKind.Leo,
                "AHRPT (1701,4 MHz): serve parabola con inseguimento e un SDR a banda larga.", "AHRPT (1701.4 MHz): needs a tracking dish and a wide-band SDR."),
            new("NOAA 15", 25338, 137.620, new[] { "noaa_apt", "noaa_hrpt" }, SatKind.Leo,
                "Spento ad agosto 2025: nessuna trasmissione (APT 137,62 / HRPT 1702,5 MHz).", "Switched off in August 2025: no transmissions (APT 137.62 / HRPT 1702.5 MHz)."),
            new("NOAA 18", 28654, 137.9125, new[] { "noaa_apt", "noaa_hrpt" }, SatKind.Leo,
                "Spento a giugno 2025: nessuna trasmissione (APT 137,9125 / HRPT 1707 MHz).", "Switched off in June 2025: no transmissions (APT 137.9125 / HRPT 1707 MHz)."),
            new("NOAA 19", 33591, 137.100, new[] { "noaa_apt", "noaa_hrpt" }, SatKind.Leo,
                "Spento ad agosto 2025: nessuna trasmissione (APT 137,1 / HRPT 1698 MHz).", "Switched off in August 2025: no transmissions (APT 137.1 / HRPT 1698 MHz)."),

            // --- geostationary L-band: a dish and an LNA are needed, but the dongle is enough
            new("ELEKTRO-L 3", 44903, 1691.000, new[] { "elektro_lrit", "elektro_hrit" }, SatKind.Geo,
                "Disco completo LRIT. Serve parabola ~65 cm + LNA + filtro 1,69 GHz. Il satellite è in trasferimento verso 14,5°W: verifica che trasmetta.",
                "Full-disk LRIT. Needs a ~65 cm dish + LNA + 1.69 GHz filter. The satellite is drifting to 14.5°W: check it is transmitting.", 15),
            new("GOES 19 (Est)", 60133, 1694.100, new[] { "goes_hrit" }, SatKind.Geo,
                "HRIT GOES-R: visibile solo da Americhe/Atlantico. Serve parabola + LNA.", "GOES-R HRIT: visible from the Americas/Atlantic only. Needs dish + LNA.", 15),
            new("GOES 18 (Ovest)", 51850, 1694.100, new[] { "goes_hrit" }, SatKind.Geo,
                "HRIT GOES-R: visibile solo da Pacifico/Americhe. Serve parabola + LNA.", "GOES-R HRIT: visible from the Pacific/Americas only. Needs dish + LNA.", 15),
            new("GK-2A", 43823, 1692.140, new[] { "gk2a_lrit" }, SatKind.Geo,
                "LRIT coreano (Asia/Pacifico, 128°E).", "Korean LRIT (Asia/Pacific, 128°E).", 15),
            new("FENGYUN 4A", 41882, 1697.000, new[] { "fy4a_lrit" }, SatKind.Geo,
                "LRIT cinese (Asia, 104,7°E).", "Chinese LRIT (Asia, 104.7°E).", 15),
            new("FENGYUN 4B", 48808, 1697.000, new[] { "fy4b_lrit" }, SatKind.Geo,
                "LRIT cinese (Asia).", "Chinese LRIT (Asia).", 15),
            new("FENGYUN 4A HRIT", 41882, 1679.000, new[] { "fy4a_hrit" }, SatKind.Geo,
                "HRIT cinese a 1 Msimbolo/s (Asia, 104,7°E). Serve parabola.", "Chinese HRIT at 1 Msym/s (Asia, 104.7°E). Needs a dish.", 15),

            // --- Inmarsat: the carrier frequency depends on the satellite and region, so it is editable
            new("INMARSAT STD-C", 0, 1537.100, new[] { "stdc" }, SatKind.Geo,
                "Messaggi di sicurezza marittima EGC (canale NCS). Dall'Italia: 1537,10 MHz (satellite a 25°E, Europa/Oceano Indiano). Altre regioni: 1541,45 (Atlantico Est/Pacifico), 1537,70 (Atlantico Ovest). Serve patch/elica + LNA.",
                "Maritime safety EGC messages (NCS channel). From Italy: 1537.10 MHz (satellite at 25°E, Europe/Indian Ocean). Other regions: 1541.45 (Atlantic East/Pacific), 1537.70 (Atlantic West). Needs patch/helix + LNA.", 10),
            new("INMARSAT Aero", 0, 1545.000, new[] { "aero84", "aero105", "aero12", "aero6" }, SatKind.Geo,
                "Dati aeronautici Inmarsat. I canali variano: imposta la frequenza che vedi nello spettro. Prova tutte le velocità.",
                "Inmarsat aeronautical data. Channels vary: set the frequency you see on the spectrum. Tries every rate.", 10),
        };

        public static SatTarget? Find(string name) => Targets.FirstOrDefault(t => t.Name == name);
    }

    /// <summary>A pipeline known to the installed SatDump (read from its own pipelines\*.json).</summary>
    public sealed class SatPipelineInfo : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        /// <summary>The lock mark in <see cref="Display"/> depends on the receiver: tell the lists to read it again.</summary>
        public void RefreshDisplay() { PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Display))); PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Limit))); }
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string Group { get; init; } = "";
        public bool Live { get; init; }
        public double DefaultSampleRate { get; init; }
        public IReadOnlyList<(string Label, double FreqHz)> Frequencies { get; init; } = Array.Empty<(string, double)>();
        /// <summary>The stages SatDump can start from (baseband, soft, cadu, frames...): the keys of the pipeline's "work".</summary>
        public IReadOnlyList<string> Levels { get; init; } = Array.Empty<string>();
        /// <summary>Can an RTL-SDR do it? Null when yes, otherwise why not.</summary>
        public string? Limit
        {
            get
            {
                var src = SatCatalog.SourceName; var wide = SatCatalog.SourceIsWide;
                if (Frequencies.Count > 0 && Frequencies.All(f => f.FreqHz > SatCatalog.MaxFreqMHz * 1e6))
                    return wide ? Loc.T($"Frequenza oltre la portata di {src}.", $"Frequency beyond the range of {src}.")
                                : Loc.T($"Frequenza oltre la portata di {src}: serve un SDR a banda larga (Airspy/HackRF/SDRplay).", $"Frequency beyond {src}: needs a wide-band SDR (Airspy/HackRF/SDRplay).");
                if (DefaultSampleRate > SatCatalog.MaxSampleRate)
                    return wide ? Loc.T($"Serve più banda di quella di {src}.", $"Needs more bandwidth than {src} gives.")
                                : Loc.T($"Serve più banda di quella di {src}: serve un SDR a banda larga (Airspy/HackRF/SDRplay).", $"Needs more bandwidth than {src} gives: needs a wide-band SDR (Airspy/HackRF/SDRplay).");
                return null;
            }
        }
        /// <summary>True when SDRCrew decodes this pipeline with its own receiver; otherwise it still goes through SatDump.</summary>
        public bool IsNative => SatPipelines.IsNative(Id);
        public string Backend => IsNative ? Loc.T("nativo", "native") : "SatDump";
        public string Display => $"{(Limit == null ? "✓" : "🔒")} {Name}  [{Id}]  ({Backend})";
        public override string ToString() => Display;
    }

    public static class SatPipelines
    {
        private static List<SatPipelineInfo>? _cache;

        /// <summary>Pipelines that SDRCrew decodes with its own receivers (no SatDump needed).</summary>
        private static readonly (string Id, string Name, double Rate, double FreqHz)[] OwnReceivers =
        {
            ("noaa_apt", "NOAA APT", 288_000, 137_100_000), ("meteor_m2-x_lrpt", "Meteor-M LRPT 72k", 288_000, 137_900_000), ("meteor_m2-x_lrpt_80k", "Meteor-M LRPT 80k", 288_000, 137_900_000),
            ("noaa_hrpt", "NOAA HRPT", 3_000_000, 1_698_000_000), ("meteor_hrpt", "Meteor-M HRPT", 3_000_000, 1_700_000_000), ("goes_hrit", "GOES-R HRIT", 2_400_000, 1_694_100_000), ("elektro_lrit", "Elektro-L LRIT", 1_024_000, 1_691_000_000), ("elektro_hrit", "Elektro-L HRIT", 2_400_000, 1_691_000_000), ("gk2a_lrit", "GK-2A LRIT", 1_024_000, 1_692_140_000), ("fengyun4_a_lrit", "FengYun-4A LRIT", 1_024_000, 1_697_000_000), ("fengyun4_b_lrit", "FengYun-4B LRIT", 1_024_000, 1_697_000_000), ("fengyun4_a_hrit", "FengYun-4A HRIT", 2_400_000, 1_679_000_000), ("metop_ahrpt", "MetOp AHRPT", 3_000_000, 1_701_300_000), ("orbcomm", "ORBCOMM", 1_024_000, 137_500_000), ("iridium", "Iridium", 2_400_000, 1_626_000_000),
            ("cubesat", "Cubesat · FM audio (WAV)", 48_000, 437_000_000), ("inmarsat_std_c", "Inmarsat STD-C (EGC)", 288_000, 1_541_450_000), ("inmarsat_aero_105", "Inmarsat Aero 10.5k", 288_000, 1_545_000_000), ("inmarsat_aero_84", "Inmarsat Aero 8.4k", 288_000, 1_545_000_000), ("inmarsat_aero_6", "Inmarsat Aero 0.6k", 288_000, 1_545_040_000), ("inmarsat_aero_12", "Inmarsat Aero 1.2k", 288_000, 1_545_035_000),
        };
        /// <summary>The above plus every CCSDS link of SatDump's descriptions (frames through the generic receiver).</summary>
        public static readonly (string Id, string Name, double Rate, double FreqHz)[] Native =
            OwnReceivers.Concat(CcsdsLinks.All.Where(l => OwnReceivers.All(o => o.Id != l.Id)).Select(l => (l.Id, l.Name, l.RecordRate, l.FreqMHz * 1e6))).ToArray();
        /// <summary>The table entry of a pipeline that has no receiver of its own, or null.</summary>
        public static CcsdsLink? GenericLink(string? id) => id == null || OwnReceivers.Any(o => o.Id == id) ? null : CcsdsLinks.Get(id);
        public static bool IsNative(string? id) => id != null && Native.Any(n => n.Id == id);

        /// <summary>Every pipeline of the installed SatDump, sorted by name. Empty until SatDump is installed.</summary>
        public static IReadOnlyList<SatPipelineInfo> Load(bool refresh = false)
        {
            if (_cache != null && !refresh) return _cache;
            var list = new List<SatPipelineInfo>();
            try
            {
                var dir = Path.Combine(SatelliteEngine.SatDumpDir, "pipelines");
                if (Directory.Exists(dir))
                {
                    var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                    foreach (var file in Directory.EnumerateFiles(dir, "*.json").OrderBy(f => f))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(File.ReadAllText(file), opts);
                            foreach (var p in doc.RootElement.EnumerateObject())
                            {
                                if (p.Value.ValueKind != JsonValueKind.Object || !p.Value.TryGetProperty("name", out var nm)) continue;
                                double sr = 0;
                                if (p.Value.TryGetProperty("samplerate", out var s0) && s0.ValueKind == JsonValueKind.Number) sr = s0.GetDouble();
                                else if (p.Value.TryGetProperty("parameters", out var pr) && pr.TryGetProperty("samplerate", out var s1) && s1.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number) sr = v.GetDouble();
                                var freqs = new List<(string, double)>();
                                if (p.Value.TryGetProperty("frequencies", out var fr) && fr.ValueKind == JsonValueKind.Array)
                                    foreach (var f in fr.EnumerateArray())
                                        if (f.ValueKind == JsonValueKind.Array && f.GetArrayLength() >= 2 && f[1].ValueKind == JsonValueKind.Number)
                                            freqs.Add((f[0].GetString() ?? "", f[1].GetDouble()));
                                var levels = new List<string>();
                                if (p.Value.TryGetProperty("work", out var wk) && wk.ValueKind == JsonValueKind.Object)
                                    foreach (var l in wk.EnumerateObject()) levels.Add(l.Name);
                                list.Add(new SatPipelineInfo
                                {
                                    Id = p.Name, Name = nm.GetString() ?? p.Name, Group = Path.GetFileNameWithoutExtension(file),
                                    Live = p.Value.TryGetProperty("live", out var lv) && lv.ValueKind == JsonValueKind.True,
                                    DefaultSampleRate = sr, Frequencies = freqs, Levels = levels,
                                });
                            }
                        }
                        catch { /* one broken file must not hide the others */ }
                    }
                }
            }
            catch { }
            // pipelines decoded by SDRCrew itself are always listed, with or without SatDump
            foreach (var n in Native)
                if (!list.Any(x => x.Id == n.Id)) list.Add(new SatPipelineInfo { Id = n.Id, Name = n.Name, Group = "native", Live = false, DefaultSampleRate = n.Rate, Frequencies = new[] { ("", n.FreqHz) }, Levels = new[] { "baseband" } });
            _cache = list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return _cache;
        }
    }
}
