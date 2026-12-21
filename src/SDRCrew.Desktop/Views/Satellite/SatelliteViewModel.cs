using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Threading;
using SDRCrew.Desktop.Infrastructure;
using SDRCrew.Web;
using SDRCrew.Web.Models;
using SDRCrew.Web.Services;
using SDRCrew.Web.Services.Satellite;
using Res = SDRCrew.Desktop.Resources;
using SDRCrew.Desktop.Controls;

namespace SDRCrew.Desktop.Views.Satellite
{
    public class SatPassItem : ObservableObject
    {
        public SatPassItem(SatPass p) { Pass = p; }

        /// <summary>Time to the start of the pass: "2:05:33", "12:04" (minutes:seconds under an hour), "1 g 03 h" from a day on; empty once it has begun.</summary>
        public static string CountdownOf(TimeSpan left)
        {
            if (left <= TimeSpan.Zero) return "";
            if (left.TotalDays >= 1) return $"{(int)left.TotalDays} {Loc.T("g", "d")} {left.Hours:00} h";
            if (left.TotalHours >= 1) return $"{(int)left.TotalHours}:{left.Minutes:00}:{left.Seconds:00}";
            return $"{left.Minutes:00}:{left.Seconds:00}";
        }

        public string CountdownText => CountdownOf(Pass.StartUtc - DateTime.UtcNow);

        /// <summary>Called every second: the countdown and the state ("now") change by themselves.</summary>
        public void Refresh() { OnPropertyChanged(nameof(CountdownText)); OnPropertyChanged(nameof(StateText)); }
        public SatPass Pass { get; }
        public string Name => Pass.Target.Name.Split(" · ")[0];
        public string StartText => Pass.StartLocal.ToString("ddd dd/MM HH:mm", CultureInfo.CurrentCulture);
        public string DurationText => $"{(int)Pass.Duration.TotalMinutes} min";
        public string ElevationText => Pass.MaxElevationDeg.ToString("0", CultureInfo.InvariantCulture) + "°";
        public string QualityKey => Pass.MaxElevationDeg >= 60 ? "Excellent" : Pass.MaxElevationDeg >= 40 ? "Good" : Pass.MaxElevationDeg >= 20 ? "Fair" : "Low";
        public string DirectionText => $"{Compass(Pass.StartAzimuthDeg)} → {Compass(Pass.EndAzimuthDeg)}";
        public string StateText => Pass.State switch
        {
            "recording" => Res.Strings.Sat_StateRecording,
            "decoding" => Res.Strings.Sat_StateDecoding,
            "done" => Res.Strings.Sat_StateDone,
            "failed" => Res.Strings.Sat_StateFailed,
            "skipped" => Res.Strings.Sat_StateSkipped,
            _ => Pass.EndUtc < DateTime.UtcNow ? "" : Pass.StartUtc <= DateTime.UtcNow ? Res.Strings.Sat_StateNow : "",
        };
        public static string Compass(double az) => new[] { "N", "NE", "E", "SE", "S", "SW", "W", "NW" }[(int)Math.Round(az / 45.0) % 8];
    }

    public class SatRecordingItem
    {
        public SatRecordingItem(SatRecording r) { Recording = r; }
        public SatRecording Recording { get; }
        public string Title => Recording.Name.Replace('_', ' ');
        public string Subtitle => string.Format(CultureInfo.InvariantCulture, Res.Strings.Sat_ImagesCount, Recording.Images.Count)
                                  + (Recording.Files.Count > 0 ? " + " + Recording.Files.Count + " " + Loc.T("file", "files") : "")
                                  + (Recording.HasRaw ? " · IQ" : "");
    }

    public class SatImageItem
    {
        public SatImageItem(string path) { Path = path; IsImage = path.EndsWith(".png", StringComparison.OrdinalIgnoreCase); }
        public string Path { get; }
        public bool IsImage { get; }
        // "MSU-MR (Filled) · msu_mr_rgb_MCIR": the folder says which of the products the picture belongs to
        public string Name
        {
            get
            {
                var file = IsImage ? System.IO.Path.GetFileNameWithoutExtension(Path) : "📄 " + System.IO.Path.GetFileName(Path);
                var dir = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Path) ?? "");
                return string.IsNullOrEmpty(dir) || dir == "decoded" ? file : dir + " · " + file;
            }
        }

        /// <summary>How good a first picture this is: the gap-filled composites first, then MCIR / MSA / the false-colour ones.</summary>
        public int Score
        {
            get
            {
                var p = Path.ToUpperInvariant(); var s = 0;
                if (!IsImage) return -1;
                if (p.Contains("FILLED")) s += 100;
                if (p.Contains("MCIR")) s += 40; else if (p.Contains("MSA")) s += 30; else if (p.Contains("221") || p.Contains("124") || p.Contains("RGB")) s += 20;
                if (p.Contains("CH") && !p.Contains("RGB")) s -= 10;        // single channels last
                return s;
            }
        }
    }

    public class SatPositionItem : ObservableObject
    {
        private bool _highlighted;
        /// <summary>This is the satellite whose track is lit on the map.</summary>
        public bool Highlighted { get => _highlighted; set => Set(ref _highlighted, value); }

        public SatPositionItem(SatPosition p)
        {
            Name = p.Name;
            Above = p.ElevationDeg >= 0;
            AzEl = $"{p.AzimuthDeg:0}° {SatPassItem.Compass(p.AzimuthDeg)}   {p.ElevationDeg:0}°";
            Range = $"{p.RangeKm:0} km";
            Doppler = $"{p.DopplerHz / 1000.0:+0.00;-0.00} kHz";
        }
        public string Name { get; }
        public bool Above { get; }
        public string AzEl { get; }
        public string Range { get; }
        public string Doppler { get; }
    }

    public sealed record SatModeOption(string Id, string Name);

    /// <summary>One satellite of the catalog in the settings column / capture tab: frequency, mode, whether it is followed.</summary>
    public class SatTargetItem : ObservableObject
    {
        private readonly SatelliteEngine _engine;
        private readonly SatSettings _s;
        private readonly Action _save;
        private readonly Action _changed;
        private string _freqText;
        private SatModeOption? _mode;

        public SatTargetItem(SatTarget t, SatelliteEngine engine, SatSettings s, Action save, Action changed)
        {
            Target = t; _engine = engine; _s = s; _save = save; _changed = changed;
            _freqText = engine.FrequencyOf(t).ToString("0.###", CultureInfo.InvariantCulture);
            if (t.ModeIds.Length > 1) Modes.Add(new SatModeOption("auto", Loc.T("Automatico", "Automatic")));
            foreach (var id in t.ModeIds) { var m = SatCatalog.Mode(id); if (m != null) Modes.Add(new SatModeOption(m.Id, m.Name)); }
            var choice = engine.ModeChoiceOf(t);
            _mode = Modes.FirstOrDefault(m => m.Id == choice) ?? Modes.FirstOrDefault();
        }

        public SatTarget Target { get; }
        public string Name => Target.Name;
        public string Hint => (Locked ? "🔒 " : "") + Target.LocalHint;
        public bool IsGeo => Target.IsGeo;
        public string ModeText => Target.ListenMode == SDRCrew.Web.Models.DemodMode.Usb ? "USB/CW" : "FM";
        public string DownlinkText => FreqText + " MHz · " + ModeText;

        /// <summary>When the next pass of this (followed) satellite is, or why there is none to show.</summary>
        public string NextPassText
        {
            get
            {
                if (!Followed) return Loc.T("non seguito", "not followed");
                var p = _engine.Passes.FirstOrDefault(x => x.Target.Norad == Target.Norad && x.EndUtc > DateTime.UtcNow);
                if (p == null) return "—";
                return (p.StartUtc <= DateTime.UtcNow ? Loc.T("adesso", "now") : p.StartLocal.ToString("ddd dd/MM HH:mm", CultureInfo.CurrentCulture)) + $" · {p.MaxElevationDeg:0}°";
            }
        }
        public void RefreshPass() { OnPropertyChanged(nameof(NextPassText)); OnPropertyChanged(nameof(TleText)); OnPropertyChanged(nameof(TleKey)); }

        /// <summary>How fresh this satellite's orbital elements are: excellent under 6 h, good under 24 h, fair under 72 h, poor after.</summary>
        public string TleKey
        {
            get
            {
                var age = SatelliteEngine.TleAge(Target);
                if (age == null) return "None";
                return age.Value.TotalHours < 6 ? "Excellent" : age.Value.TotalHours < 24 ? "Good" : age.Value.TotalHours < 72 ? "Fair" : "Poor";
            }
        }
        public string TleText
        {
            get
            {
                var age = SatelliteEngine.TleAge(Target);
                if (age == null) return Target.Norad > 0 ? Loc.T("TLE: non ancora scaricati", "TLE: not downloaded yet") : "";
                var a = age.Value.TotalHours < 48 ? $"{(int)age.Value.TotalHours} h" : $"{(int)age.Value.TotalDays} {Loc.T("giorni", "days")}";
                var q = TleKey switch { "Excellent" => Loc.T("ottimo", "excellent"), "Good" => Loc.T("buono", "good"), "Fair" => Loc.T("discreto", "fair"), _ => Loc.T("scarso", "poor") };
                return $"TLE: {a} ({q})";
            }
        }

        private AmsatState _amsat;
        public AmsatState Amsat { get => _amsat; set { if (_amsat != value) { _amsat = value; OnPropertyChanged(); OnPropertyChanged(nameof(AmsatText)); OnPropertyChanged(nameof(AmsatKey)); } } }
        public string AmsatKey => _amsat.ToString();
        public string AmsatText => _amsat switch
        {
            AmsatState.Active => Loc.T("attivo (AMSAT)", "active (AMSAT)"),
            AmsatState.Recent => Loc.T("attivo di recente", "active recently"),
            AmsatState.Tlm => Loc.T("solo faro/telemetria", "beacon/telemetry only"),
            AmsatState.NotHeard => Loc.T("non sentito", "not heard"),
            _ => Loc.T("stato sconosciuto", "status unknown"),
        };
        public void ApplyAmsat(string satName, string mode) => Amsat = SatNogsDb.StateOf(satName, "", mode);
        public void RefreshLock() => OnPropertyChanged(nameof(Locked));
        public bool Locked => _engine.FrequencyOf(Target) > SatCatalog.MaxFreqMHz || Target.ModeIds.Select(SatCatalog.Mode).All(m => m != null && m.NeedsWideSdr);
        public ObservableCollection<SatModeOption> Modes { get; } = new();

        /// <summary>HAM list star: kept by downlink name in the settings.</summary>
        public bool IsFavorite
        {
            get => _s.HamFavorites.Contains(Target.Name);
            set
            {
                if (value == IsFavorite) return;
                if (value) _s.HamFavorites.Add(Target.Name); else _s.HamFavorites.Remove(Target.Name);
                _save(); OnPropertyChanged(); OnPropertyChanged(nameof(SortKey));
            }
        }
        /// <summary>Favourites first, then followed satellites, then the rest, each by name.</summary>
        public string SortKey => (IsFavorite ? "0" : Followed ? "1" : "2") + Target.Name;

        public bool HasModeChoice => Modes.Count > 1;

        public bool Followed
        {
            get => _s.Targets.Contains(Target.Norad);
            set
            {
                if (value == Followed) return;
                if (value) _s.Targets.Add(Target.Norad); else _s.Targets.Remove(Target.Norad);
                _save(); OnPropertyChanged(); OnPropertyChanged(nameof(NextPassText)); OnPropertyChanged(nameof(SortKey)); _changed();
            }
        }

        public string FreqText
        {
            get => _freqText;
            set
            {
                if (!Set(ref _freqText, value ?? "")) return;
                if (double.TryParse(_freqText.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f >= 24 && f <= 1766)
                { _s.FreqMHz[Target.Name] = f; _save(); }
            }
        }

        public SatModeOption? SelectedMode
        {
            get => _mode;
            set { if (Set(ref _mode, value) && value != null) { _s.ModeChoice[Target.Name] = value.Id; _save(); } }
        }
    }

    /// <summary>All the fixed texts of the tab that are not in the resource files, in the language the user picked.</summary>
    public sealed class SatTexts
    {
        public string TabPasses => Loc.T("Passaggi", "Passes");
        public string TabHam => "HAM";
        public string OtherSats => Loc.T("Altri satelliti (scientifici, MetOp, GOES...)", "Other satellites (scientific, MetOp, GOES...)");
        public string HamTitle => Loc.T("Satelliti radioamatoriali (HAM)", "Amateur satellites (HAM)");
        public string HamIntro => Loc.T("Ascolto dal vivo della discesa di ripetitori FM e transponder lineari, con correzione automatica del Doppler mentre il satellite è sopra l'orizzonte.",
                                        "Live listening to the downlink of FM repeaters and linear transponders, with automatic Doppler correction while the satellite is above the horizon.");
        public string NotifyPassesText => Loc.T("Avvisa prima, all'inizio e alla fine di ogni passaggio dei satelliti seguiti", "Alert before, at the start and at the end of every pass of followed satellites");
        public string NotifyLead => Loc.T("Anticipo dell'avviso (minuti)", "Alert lead time (minutes)");
        public string ExportCsv => Loc.T("Esporta CSV", "Export CSV");
        public string ExportAdif => Loc.T("Esporta ADIF", "Export ADIF");
        public string HamBand => Loc.T("Posizione nella banda del transponder", "Position in the transponder passband");
        public string HamCenter => Loc.T("Centro", "Centre");
        public string HamSstv => Loc.T("Decodifica SSTV (immagini)", "Decode SSTV (pictures)");
        public string HamSstvFolder => Loc.T("Apri la cartella delle immagini", "Open the pictures folder");
        public string HamFav => Loc.T("Preferito", "Favourite");
        public string HamSsdv => Loc.T("Decodifica SSDV a 1200 baud (immagini JPEG a pacchetti, AX.25 AFSK)", "Decode 1200 baud SSDV (JPEG pictures in packets, AX.25 AFSK)");
        public string HamSatFrames => Loc.T("Altri cubesat (Lucky-7, FOSSASAT-2, AAUSAT-4, SMOG-P, ESEO…): riconosce la trama da solo", "Other cubesats (Lucky-7, FOSSASAT-2, AAUSAT-4, SMOG-P, ESEO…): recognises the frame by itself");
        public string HamSatFramesTip => Loc.T("Prova tutti i formati di trama noti sullo stesso segnale IQ (FSK 500-9600 baud) e mostra solo i pacchetti con CRC o Reed-Solomon valido. Il canale deve essere largo circa 15 kHz: sintonizza il downlink con il Doppler automatico attivo.", "Tries every known frame format on the same IQ signal (FSK 500-9600 baud) and shows only packets whose CRC or Reed-Solomon check passed. The channel must be about 15 kHz wide: tune the downlink with automatic Doppler on.");
        public string HamPacket9600 => Loc.T("Pacchetti AX.25 a 9600 baud (G3RUH: telemetria e SSDV dei cubesat)", "9600 baud AX.25 packets (G3RUH: cubesat telemetry and SSDV)");
        public string HamFuncube => Loc.T("Telemetria FUNcube (BPSK 1200 baud, decodifica nativa)", "FUNcube telemetry (1200 baud BPSK, native decoder)");
        public string HamFuncubeTip => Loc.T("Decodifica dal segnale IQ: batteria, temperature, sensori di sole, orbita intera e messaggi. Sintonizza 145,935 MHz con il Doppler automatico attivo; un passaggio alto dà circa 100 frame.", "Decodes from the IQ signal: battery, temperatures, sun sensors, whole orbit data and messages. Tune 145.935 MHz with automatic Doppler on; a high pass gives about 100 frames.");
        public string HamPacket9600Tip => Loc.T("Decodifica dal segnale IQ, non dall'audio. Il canale deve essere largo circa 15 kHz: sintonizza il downlink 9k6 con il Doppler automatico attivo.", "Decodes from the IQ signal, not from the audio. The channel must be about 15 kHz wide: tune a 9k6 downlink with automatic Doppler on.");
        public string HamSsdvFile => Loc.T("Apri file SSDV…", "Open SSDV file…");
        public string Pointing => Loc.T("Puntamento antenna…", "Antenna pointing…");
        public string Launches => Loc.T("Prossimi lanci…", "Next launches…");
        public string LaunchesTip => Loc.T("Calendario dei prossimi lanci (data, razzo, sito, stato) da Launch Library 2", "Schedule of the next launches (date, rocket, site, status) from Launch Library 2");
        public string SpaceWeather => Loc.T("Meteo spaziale…", "Space weather…");
        public string SpaceWeatherTip => Loc.T("Indice Kp, vento solare, brillamenti e cosa significano per le onde corte e per i segnali dei satelliti (dati NOAA)", "Kp index, solar wind, flares and what they mean for shortwave and for satellite signals (NOAA data)");
        public string PointingShort => Loc.T("Punta", "Aim");
        public string Info => Loc.T("Scheda", "Card");
        public string InfoTip => Loc.T("Scheda del satellite: chi lo gestisce, quando e da dove e' stato lanciato, cosa fa, foto.", "Satellite card: who runs it, when and where it was launched, what it does, a photo.");
        public string PointingTip => Loc.T("Dove puntare l'antenna e indicatore del segnale in tempo reale con tono.", "Where to aim the antenna, with a live signal meter and tone.");
        public string VerifyFreq => Loc.T("Verifica", "Check");
        public string VerifyFreqTip => Loc.T("Ascolta 10 secondi sulla frequenza e mostra le portanti trovate sullo spettro (distanza dalla frequenza dell'elenco), per correggere la frequenza se il satellite si è spostato.", "Listens for 10 seconds on the frequency and shows the carriers found on the spectrum (offset from the listed frequency), to correct the frequency if the satellite has drifted.");
        public string HamRecord => Loc.T("Registra l'audio (WAV)", "Record the audio (WAV)");
        public string HamRecordings => Loc.T("Registrazioni audio", "Audio recordings");
        public string HamPlay => Loc.T("Ascolta / ferma", "Play / stop");
        public string HamCw => Loc.T("Decodifica CW (fari dei satelliti)", "Decode CW (satellite beacons)");
        public string HamCwTip => Loc.T("Legge in morse l'audio ascoltato: il tono si aggancia da solo (300-1500 Hz) e la velocità si adatta. I fari dei cubesat mandano spesso la telemetria in CW; con segnali deboli o con Doppler non seguito escono caratteri sbagliati.", "Reads the audio you listen to as Morse: the tone locks by itself (300-1500 Hz) and the speed adapts. Cubesat beacons often send telemetry in CW; weak signals or unfollowed Doppler give wrong characters.");
        public string HamFt4 => Loc.T("Decodifica FT4 (comunicazioni dei satelliti, orologio del PC esatto)", "Decode FT4 (satellite QSOs, PC clock must be exact)");
        public string HamSearch => Loc.T("Cerca satellite o frequenza", "Search satellite or frequency");
        public string HamOnlyFollowed => Loc.T("Solo seguiti", "Followed only");
        public string HamOnlyFavorites => Loc.T("Solo preferiti ★", "Favourites only ★");
        public string HamOnlyActive => Loc.T("Solo attivi (AMSAT)", "Active only (AMSAT)");
        public string HamUpdate => Loc.T("Aggiorna elenco (SatNOGS + AMSAT)", "Update list (SatNOGS + AMSAT)");
        public string HamSource => Loc.T("Elenco dal database SatNOGS DB e stato dal sito AMSAT.", "List from the SatNOGS DB and status from the AMSAT site.");
        public string HamFollow => Loc.T("Segui", "Follow");
        public string HamNext => Loc.T("Prossimo passaggio", "Next pass");
        public string HamNominal => Loc.T("Discesa nominale", "Nominal downlink");
        public string HamTuned => Loc.T("Sintonizzato (con Doppler)", "Tuned (with Doppler)");
        public string HamAuto => Loc.T("Correggi il Doppler in automatico", "Correct Doppler automatically");
        public string HamPos => Loc.T("Posizione", "Position");
        public string HamNote => Loc.T("Nota", "Note");
        public string Squelch => Loc.T("Squelch", "Squelch");
        public string Volume => Loc.T("Volume", "Volume");
        public string Mute => Loc.T("Muto", "Mute");
        public string TabCapture => Loc.T("Cattura", "Capture");
        public string TabFile => Loc.T("Da file", "From file");
        public string TabResults => Loc.T("Risultati", "Results");
        public string TabGuide => Loc.T("Guida", "Guide");
        public string GuideTitle => Loc.T("Cosa ricevere, con quale dongle e quale antenna", "What to receive, with which dongle and antenna");
        public string GuideIntro => Loc.T("Le antenne sono indicative: la qualità dell'impianto conta più del dongle. Le righe con «non ancora provato dal vivo» non sono state verificate con un segnale reale.", "Antennas are indicative: the quality of the set-up matters more than the dongle. Rows saying \"not yet tested live\" have not been checked with a real signal.");
        public System.Collections.Generic.IReadOnlyList<SatGuideRow> GuideRows => SatGuide.Rows;
        public string Gallery => Loc.T("Galleria", "Gallery");
        public string Project => Loc.T("Proietta su mappa", "Project on map");
        public string ProjMercator => Loc.T("Mercatore", "Mercator");
        public string ProjStereo => Loc.T("Stereografica", "Stereographic");
        public string ProjGlobe => Loc.T("Globo", "Globe");
        public string ProjNativeTip => Loc.T("Rimette la mappa nella proiezione scelta (calcolo nostro, senza SatDump). Vale per le mappe (APT, HRPT, AHRPT, VIRR) e per le immagini dei satelliti geostazionari.", "Re-projects the map into the chosen projection (our own code, no SatDump). Works on maps (APT, HRPT, AHRPT, VIRR) and on pictures from geostationary satellites.");
        public string OpenGeoTiff => Loc.T("GeoTIFF", "GeoTIFF");
        public string OpenGeoTiffTip => Loc.T("Mostra il file GeoTIFF di questa mappa (si apre in QGIS al posto giusto).", "Shows the GeoTIFF file of this map (opens in QGIS in the right place).");
        public string HorizonsLabel => Loc.T("Punta il rotore su un corpo celeste (JPL Horizons)", "Point the rotator at a celestial body (JPL Horizons)");
        public string HorizonsGo => Loc.T("Punta", "Point");
        public string HorizonsStop => Loc.T("Ferma", "Stop");
        public string HorizonsTip => Loc.T("Luna, Sole, pianeti e sonde spaziali: la posizione arriva da JPL Horizons (serve internet), ogni 5 secondi al rotore. Serve il rotore attivo e il locatore della stazione.", "Moon, Sun, planets and space probes: the position comes from JPL Horizons (needs internet) and goes to the rotator every 5 seconds. Needs the rotator enabled and the station locator.");
        public string ProjectTip => Loc.T("Rimette l'immagine sulla carta del mondo con le coste e i confini (SatDump). Serve un passaggio con immagini a colori.", "Puts the picture on a world map with coasts and borders (SatDump). Needs a pass with composite pictures.");
        public string ContinuousTitle => Loc.T("Decodifica continua", "Continuous decoding");
        public string Continuous => Loc.T("Continua finché non premo Stop", "Keep going until I press Stop");
        public string ContinuousTip => Loc.T("Registra a segmenti: ognuno si decodifica mentre registra il successivo. Il campo «Durata» diventa la lunghezza del segmento (1-60 minuti).", "Records in segments: each is decoded while the next one records. The Duration field becomes the segment length (1-60 minutes).");
        public string MinFreeGB => Loc.T("Spazio libero minimo sul disco (GB)", "Minimum free disk space (GB)");
        public string MinFreeGBTip => Loc.T("Se lo spazio libero scende sotto questo valore la registrazione si ferma da sola.", "If free space drops below this value the recording stops by itself.");
        public string GalleryTip => Loc.T("Mostra una miniatura per ogni passaggio", "Shows one thumbnail per pass");
        public string DeleteBlank => Loc.T("Elimina i passaggi vuoti", "Delete blank passes");
        public string AutoDeleteBlank => Loc.T("Elimina da solo i passaggi vuoti", "Delete blank passes automatically");
        public string AutoDeleteBlankTip => Loc.T("Dopo la decodifica, se tutte le immagini sono nere o piatte il passaggio viene eliminato (non succede se conservi il file grezzo).", "After decoding, if every picture is black or flat the pass is deleted (not when you keep the raw file).");
        public string Now => Loc.T("Adesso nel cielo", "In the sky now");
        public string SkyPlot => Loc.T("Traiettoria (passaggio selezionato)", "Trajectory (selected pass)");
        public string GroundTrack => Loc.T("Traccia a terra (prossimi 100 minuti)", "Ground track (next 100 minutes)");
        public string ColSat => Loc.T("Satellite", "Satellite");
        public string ColAzEl => Loc.T("Azimut / Elev.", "Azimuth / Elev.");
        public string ColRange => Loc.T("Distanza", "Range");
        public string ColDoppler => Loc.T("Doppler", "Doppler");
        public string FollowSection => Loc.T("Satelliti seguiti (orbita bassa)", "Followed satellites (low orbit)").ToUpper();
        public string FreqMHz => Loc.T("Frequenza MHz", "Frequency MHz");
        public string Mode => Loc.T("Modo", "Mode");
        public string TleSection => Loc.T("Dati orbitali e SatDump", "Orbital data and SatDump").ToUpper();
        public string TleRefresh => Loc.T("Aggiorna TLE", "Update TLEs");
        public string OpenSatDump => Loc.T("Apri SatDump", "Open SatDump");
        public string OpenSatDumpTip => Loc.T("Apre la finestra di SatDump (visualizzatore, proiezioni, tutti i suoi strumenti).", "Opens the SatDump window (viewer, projections, all its tools).");
        public string RotatorSection => Loc.T("Rotore d'antenna (rotctld)", "Antenna rotator (rotctld)").ToUpper();
        public string RotatorEnable => Loc.T("Segui il satellite con il rotore", "Point the rotator at the satellite");
        public string RotatorHost => Loc.T("Indirizzo rotctld", "rotctld address");
        public string RotatorPort => Loc.T("Porta", "Port");
        public string RotatorTip => Loc.T("Hamlib rotctld: durante un passaggio registrato manda Az/El ogni secondo.", "Hamlib rotctld: sends Az/El every second during a recorded pass.");
        public string CaptureTitle => Loc.T("Satelliti geostazionari e fasci fissi", "Geostationary satellites and fixed beams");
        public string CaptureIntro => Loc.T("Non hanno passaggi: scegli il satellite e cattura per qualche minuto. Servono una parabola e un LNA (banda L). La frequenza si può correggere.",
                                            "They have no passes: pick the satellite and capture for a few minutes. A dish and an LNA are needed (L band). The frequency can be corrected.");
        public string CaptureNow => Loc.T("Cattura", "Capture");
        public string Minutes => Loc.T("Durata (minuti)", "Duration (minutes)");
        public string FreeTitle => Loc.T("Cattura libera: qualsiasi pipeline di SatDump", "Free capture: any SatDump pipeline");
        public string FreeIntro => Loc.T("Scegli una delle pipeline di SatDump, la frequenza e il campionamento: il dongle registra e SatDump decodifica.",
                                         "Pick one of SatDump's pipelines, the frequency and the sample rate: the dongle records and SatDump decodes.");
        public string Pipeline => Loc.T("Pipeline", "Pipeline");
        public string SampleRate => Loc.T("Campionamento (S/s)", "Sample rate (S/s)");
        public string ExtraArgs => Loc.T("Opzioni extra di SatDump", "Extra SatDump options");
        public string FileTitle => Loc.T("Elabora un file", "Process a file");
        public string FileIntro => Loc.T("Decodifica una registrazione fatta con altri programmi (baseband IQ, WAV) o riparte da uno stadio intermedio (soft, cadu, frames).",
                                         "Decode a recording made elsewhere (baseband IQ, WAV) or restart from an intermediate stage (soft, cadu, frames).");
        public string File => Loc.T("File di ingresso", "Input file");
        public string Browse => Loc.T("Sfoglia…", "Browse…");
        public string Level => Loc.T("Stadio di partenza", "Start stage");
        public string Format => Loc.T("Formato del baseband", "Baseband format");
        public string DcBlock => Loc.T("Blocco DC", "DC block");
        public string IqSwap => Loc.T("Scambia I/Q", "Swap I/Q");
        public string FreqShift => Loc.T("Spostamento (Hz)", "Frequency shift (Hz)");
        public string Process => Loc.T("Elabora", "Process");
        public string Delete => Loc.T("Elimina", "Delete");
        public string SaveImage => Loc.T("Salva…", "Save…");
        public string Redecode => Loc.T("Decodifica di nuovo con", "Decode again with");
        public string Zoom => Loc.T("Zoom", "Zoom");
        public string Fit => Loc.T("Adatta", "Fit");
        public string RotatorLiveTip => Loc.T("Stato del rotore", "Rotator status");
        public string IqLevelTip => Loc.T("Livello del segnale grezzo (0 = dongle spento, ~127 = saturo)", "Raw signal level (0 = dead dongle, ~127 = saturated)");
        public string DiskNote => Loc.T("Attenzione: il segnale grezzo occupa 2 byte per campione (a 2,4 MS/s sono ~290 MB al minuto).", "Mind the disk: the raw signal takes 2 bytes per sample (about 290 MB a minute at 2.4 MS/s).");
    }

    public class SatelliteViewModel : ObservableObject
    {
        private readonly ModuleManager _manager;
        private readonly SatelliteEngine _engine;
        private readonly DeviceEnumerator _enumerator;
        private readonly Dispatcher _dispatcher;
        private readonly SatSettings _settings;
        private readonly AdsbSettingsStore _adsbStore = new();
        private readonly DispatcherTimer _clock;

        private DeviceInfo? _selectedDevice;
        private string _locator, _minElText, _ppmText, _log = "";
        private int _gainIndex;
        private bool _downloading;
        private double _downloadProgress;
        private SatRecordingItem? _selectedRecording;
        private SatImageItem? _selectedImage;
        private BitmapImage? _image;
        private string _textContent = "";
        private SatPassItem? _selectedPass;
        private DateTime _lastTrackBuild = DateTime.MinValue;
        private bool _zoomFit = true;
        private double _zoom = 100;

        // capture / file forms
        private string _geoMinutesText;
        private SatPipelineInfo? _freePipeline, _filePipeline, _redecodePipeline;
        private string _freeFreqText = "", _freeRateText = "1024000", _freeMinutesText = "10", _freeExtra = "";
        private string _filePath = "", _fileLevel = "baseband", _fileRateText = "288000", _fileFormat = "cu8", _fileShiftText = "0", _fileExtra = "";
        private bool _fileDcBlock = true, _fileIqSwap;
        private string _rotHost, _rotPortText;

        public SatTexts Txt { get; } = new();

        public SatelliteViewModel(ModuleManager manager, DeviceEnumerator enumerator, Dispatcher dispatcher)
        {
            _manager = manager;
            _engine = manager.Satellite;
            _enumerator = enumerator;
            _dispatcher = dispatcher;
            _settings = _engine.SettingsStore.Load();
            _locator = _adsbStore.Load().ReceiverLocator ?? "";
            SDRCrew.Web.Services.StationLocator.Changed += v => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => { if (_locator != v) Locator = v; });
            _minElText = _settings.MinElevationDeg.ToString(CultureInfo.InvariantCulture);
            _ppmText = _settings.PpmError.ToString(CultureInfo.InvariantCulture);
            _gainIndex = NearestGainIndex(_settings.GainTenthsDb);
            _geoMinutesText = _settings.GeoMinutes.ToString(CultureInfo.InvariantCulture);
            _rotHost = _settings.RotatorHost; _rotPortText = _settings.RotatorPort.ToString(CultureInfo.InvariantCulture);
            if (MaidenheadLocator.TryParse(_locator, out var la, out var lo)) _engine.SetObserver(la, lo);

            RefreshCommand = new RelayCommand(() => _ = UserRefreshAsync());
            ExportCsvCommand = new RelayCommand(ExportCsv, () => Passes.Count > 0);
            ExportAdifCommand = new RelayCommand(ExportAdif);
            DownloadCommand = new RelayCommand(() => _ = DownloadAsync(), () => !_downloading && !SatelliteEngine.SatDumpInstalled);
            RecordNowCommand = new RelayCommand(() => _ = RecordNowAsync(), () => !_engine.IsRecording);
            StopCommand = new RelayCommand(() => _engine.StopRecording(), () => _engine.IsRecording || _engine.IsContinuous);
            OpenFolderCommand = new RelayCommand(OpenFolder, () => _selectedRecording != null);
            TleCommand = new RelayCommand(() => _ = UserRefreshTlesAsync());
            OpenSatDumpCommand = new RelayCommand(() => _ = OpenSatDumpAsync());
            InfoCommand = new RelayCommand(p => { if (p is SatTargetItem it) new SatInfoWindow(it.Target).Show(); });
            LaunchesCommand = new RelayCommand(_ => new LaunchesWindow().Show());
            SpaceWeatherCommand = new RelayCommand(_ => new SpaceWeatherWindow().Show());
            PointingCommand = new RelayCommand(p => new PointingWindow(_engine, _locator, (p as SatTargetItem)?.Target).Show());
            VerifyFreqCommand = new RelayCommand(p => { if (p is SatTargetItem it) _ = VerifyFreqAsync(it); }, p => !IsLive);
            CaptureCommand = new RelayCommand(p => { if (p is SatTargetItem it) _ = CaptureAsync(it); }, p => !IsLive);
            FreeCaptureCommand = new RelayCommand(() => _ = FreeCaptureAsync(), () => !IsLive && _freePipeline != null && _freePipeline.Limit == null);
            BrowseCommand = new RelayCommand(Browse);
            ProcessFileCommand = new RelayCommand(() => _ = ProcessFileAsync(), () => !IsLive && _filePipeline != null && File.Exists(_filePath));
            DeleteRecordingCommand = new RelayCommand(DeleteRecording, () => _selectedRecording != null && !IsLive);
            DeleteBlankCommand = new RelayCommand(() => _ = DeleteBlankAsync(), () => !IsLive && Recordings.Count > 0);
            SaveImageCommand = new RelayCommand(SaveImage, () => _selectedImage != null);
            ProjectMercatorCommand = new RelayCommand(() => _ = ProjectNativeAsync(SDRCrew.Web.Services.Satellite.MapProjection.Kind.Mercator), CanProjectNative);
            ProjectStereoCommand = new RelayCommand(() => _ = ProjectNativeAsync(SDRCrew.Web.Services.Satellite.MapProjection.Kind.Stereographic), CanProjectNative);
            ProjectGlobeCommand = new RelayCommand(() => _ = ProjectNativeAsync(SDRCrew.Web.Services.Satellite.MapProjection.Kind.Orthographic), CanProjectNative);
            OpenGeoTiffCommand = new RelayCommand(RevealGeoTiff, () => _selectedImage != null && SatelliteEngine.GeoTiffOf(_selectedImage.Path) != null);
            PointRotatorCommand = new RelayCommand(() => { if (_horizonsBody != null) { MaidenheadLocator.TryParse(_locator, out var la, out var lo); _engine.SetObserver(la, lo); _engine.StartRotatorForBody(_horizonsBody); } OnPropertyChanged(nameof(RotatorInfo)); }, () => _horizonsBody != null);
            StartRadioCommand = new RelayCommand(StartRadio, () => Ham?.Selected != null);
            StopRadioCommand = new RelayCommand(() => { _engine.StopRadioDoppler(); OnPropertyChanged(nameof(RadioInfo)); });
            StopRotatorCommand = new RelayCommand(() => { _engine.StopRotator(); OnPropertyChanged(nameof(RotatorInfo)); });
            ToggleHighlightCommand = new RelayCommand(o => { var n = o as string; HighlightedSatellite = string.IsNullOrEmpty(n) || n == _highlightedSat ? null : n; });
            ProjectCommand = new RelayCommand(() => _ = ProjectAsync(), () => !_projecting && !IsLive && _selectedImage is { IsImage: true } && SatelliteEngine.SatDumpInstalled);
            RedecodeCommand = new RelayCommand(() => _ = RedecodeAsync(), () => !IsLive && _selectedRecording?.Recording.HasRaw == true && _redecodePipeline != null);

            _engine.StatusChanged += () => _dispatcher.BeginInvoke(OnStatusChanged);
            _engine.FftFrame += v => _dispatcher.BeginInvoke(() => AddFftFrame(v));
            _engine.PassesChanged += () => _dispatcher.BeginInvoke(RebuildPasses);
            _engine.LogLine += l => _dispatcher.BeginInvoke(() => { Log = (_log.Length > 0 ? _log + "\n" : "") + l; });
            _engine.RecordingReady += r => _ = OnRecordingReadyAsync(r);
            foreach (var l in _engine.Log) _log += (_log.Length > 0 ? "\n" : "") + l;

            foreach (var t in SatCatalog.Targets)
            {
                var item = new SatTargetItem(t, _engine, _settings, Save, () => { _lastTrackBuild = DateTime.MinValue; if (PriorityItems != null) RebuildPriority(); if (HasPosition) _ = RefreshAsync(); });
                if (t.Archive) { LeoTargets.Add(item); ArchiveTargets.Add(item); continue; }
                (t.IsGeo ? GeoTargets : LeoTargets).Add(item);
                if (t.IsGeo) (t.Group == "main" ? MainGeo : OtherGeo).Add(item);
                else (t.Group == "ham" ? HamTargets : t.Group == "main" ? MainTargets : OtherTargets).Add(item);
            }
            LoadPipelines();

            Ham = new HamViewModel(manager, _engine, _settings, Save, () => (MaidenheadLocator.TryParse(_locator, out var hla, out var hlo), hla, hlo))
            { DeviceIndex = () => _selectedDevice?.Index ?? _settings.DeviceIndex };
            Iss = new Iss.IssViewModel(_engine, () => (MaidenheadLocator.TryParse(_locator, out var ila, out var ilo), ila, ilo));
            Iss.ListenRequested = mhz =>
            {
                var it = HamTargets.FirstOrDefault(h => h.Target.Norad == 25544 && Math.Abs(h.Target.FrequencyMHz - mhz) < 0.0006); if (it == null) return false;
                Ham.Selected = it; RequestTab?.Invoke(1); return true;
            };
            Iss.Ham = Ham; Iss.OpenHamTab = () => RequestTab?.Invoke(1);
            Iss.GetAutoDoppler = () => Ham.AutoDoppler; Iss.SetAutoDoppler = v => Ham.AutoDoppler = v;
            Ham.Selected = HamTargets.FirstOrDefault();
            HamView = System.Windows.Data.CollectionViewSource.GetDefaultView(HamTargets);
            HamView.Filter = HamFilter;
            if (HamView is System.Windows.Data.ListCollectionView lcv)
            {
                lcv.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(SatTargetItem.SortKey), System.ComponentModel.ListSortDirection.Ascending));
                lcv.IsLiveSorting = true;
                lcv.LiveSortingProperties.Add(nameof(SatTargetItem.SortKey));
            }
            foreach (var h in HamTargets) h.ApplyAmsat(h.Name.Split(" · ")[0], h.Target.ListenMode == SDRCrew.Web.Models.DemodMode.Nfm ? "FM" : h.Target.ListenMode == SDRCrew.Web.Models.DemodMode.Usb ? "USB" : "CW");
            Ham.Selected = HamView.Cast<SatTargetItem>().FirstOrDefault();
            HamSyncCommand = new RelayCommand(() => _ = SyncHamAsync(true));
            PriorityUpCommand = new RelayCommand(p => { if (p is SatTargetItem it) MovePriority(it, -1); });
            PriorityDownCommand = new RelayCommand(p => { if (p is SatTargetItem it) MovePriority(it, +1); });
            RebuildPriority();
            ArchiveAddCommand = new RelayCommand(p => { if (p is ArchiveHit h) AddArchive(h); });
            ArchiveRemoveCommand = new RelayCommand(p => { if (p is SatTargetItem it) RemoveArchive(it); });
            _ = Task.Run(async () =>
            {
                try { if (SatArchive.Stale) await SatArchive.SyncAsync(); } catch { }
                _dispatcher.Invoke(SearchArchive);
            });
            SearchArchive();
            if (SatNogsDb.SatNogsStale || SatNogsDb.AmsatStale) _ = Task.Run(() => SyncHamAsync(false));
            else RebuildHamTargets();

            _ = LoadDevicesAsync();
            ReloadRecordings();
            RebuildPasses();
            if (HasPosition) _ = RefreshAsync();
            _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, __) => Tick(), dispatcher);
            _clock.Start();
        }

        public ObservableCollection<DeviceInfo> Devices { get; } = new();
        public ObservableCollection<SatPassItem> Passes { get; } = new();
        public ObservableCollection<SatRecordingItem> Recordings { get; } = new();
        public ObservableCollection<SatImageItem> Images { get; } = new();
        private System.Collections.Generic.IEnumerable<SatTargetItem> AllTargetItems() => MainTargets.Concat(OtherTargets).Concat(HamTargets).Concat(ArchiveTargets).Concat(MainGeo).Concat(OtherGeo).Concat(LeoTargets).Concat(GeoTargets);
        public ObservableCollection<SatTargetItem> LeoTargets { get; } = new();
        public ObservableCollection<SatTargetItem> GeoTargets { get; } = new();
        public ObservableCollection<SatTargetItem> MainTargets { get; } = new();
        public ObservableCollection<SatTargetItem> OtherTargets { get; } = new();
        public ObservableCollection<SatTargetItem> HamTargets { get; } = new();
        public ObservableCollection<SatTargetItem> ArchiveTargets { get; } = new();
        public ObservableCollection<ArchiveHit> ArchiveResults { get; } = new();
        public ICommand ArchiveAddCommand { get; private set; } = null!;
        public ICommand ArchiveRemoveCommand { get; private set; } = null!;
        private string _archiveQuery = "", _archiveInfo = "";
        public string ArchiveQuery { get => _archiveQuery; set { if (Set(ref _archiveQuery, value ?? "")) SearchArchive(); } }
        public string ArchiveInfo { get => _archiveInfo; private set => Set(ref _archiveInfo, value); }
        public bool ArchiveHasResults => ArchiveResults.Count > 0;
        public string ArchiveTitle => Loc.T("Altri satelliti dall'archivio", "More satellites from the archive").ToUpper();
        public string ArchiveHint => Loc.T("Cerca per nome o per numero NORAD e aggiungi un satellite: comparirà sul cielo, sulla mappa e nei passaggi (senza frequenza né registrazione).",
                                           "Search by name or NORAD number and add a satellite: it will show on the sky plot, the map and the pass list (no frequency, no recording).");
        public string ArchiveAdd => Loc.T("Aggiungi", "Add");

        private void SearchArchive()
        {
            ArchiveResults.Clear();
            foreach (var h in SatArchive.Search(_archiveQuery)) ArchiveResults.Add(h);
            OnPropertyChanged(nameof(ArchiveHasResults));
            ArchiveInfo = !SatArchive.HasNames ? Loc.T("Archivio in scarico…", "Downloading the archive…")
                        : _archiveQuery.Trim().Length >= 2 && ArchiveResults.Count == 0 ? Loc.T("Nessun satellite trovato.", "No satellite found.")
                        : Loc.T($"{SatArchive.Count} satelliti nell'archivio", $"{SatArchive.Count} satellites in the archive") + (SatDumpTles.FilePath != null ? Loc.T(" · orbite anche da SatDump", " · orbits also from SatDump") : "");
        }

        private void AddArchive(ArchiveHit hit)
        {
            if (!_engine.AddCustom(hit.Norad, hit.Name)) { Notify(Loc.T("Questo satellite è già nell'elenco principale.", "This satellite is already in the main list.")); return; }
            var tg = SatCatalog.CustomTargets.FirstOrDefault(c => c.Norad == hit.Norad);
            if (tg == null || ArchiveTargets.Any(x => x.Target.Norad == hit.Norad)) return;
            var item = new SatTargetItem(tg, _engine, _settings, Save, () => { _lastTrackBuild = DateTime.MinValue; if (HasPosition) _ = RefreshAsync(); });
            LeoTargets.Add(item); ArchiveTargets.Add(item);
            _lastTrackBuild = DateTime.MinValue;
            if (HasPosition) _ = RefreshAsync();
        }

        private void RemoveArchive(SatTargetItem item)
        {
            _engine.RemoveCustom(item.Target.Norad);
            LeoTargets.Remove(item); ArchiveTargets.Remove(item);
            _lastTrackBuild = DateTime.MinValue;
            if (HasPosition) _ = RefreshAsync();
        }
        public ObservableCollection<SatTargetItem> MainGeo { get; } = new();
        public ObservableCollection<SatTargetItem> OtherGeo { get; } = new();
        public HamViewModel Ham { get; private set; } = null!;
        public Iss.IssViewModel Iss { get; private set; } = null!;
        public ObservableCollection<SatTargetItem> PriorityItems { get; } = new();
        public ICommand PriorityUpCommand { get; private set; } = null!;
        public ICommand PriorityDownCommand { get; private set; } = null!;
        public string PriorityTitle => Loc.T("Priorità dell'autotrack", "Autotrack priority").ToUpper();
        public string PriorityHint => Loc.T("Se due passaggi si sovrappongono, registro prima quello più in alto nell'elenco. Se il satellite in corso scende sotto i 10° e un altro è già salito sopra i 10°, passo all'altro.",
                                            "When two passes overlap, the one higher in the list is recorded first. If the current satellite drops under 10° and another is already above 10°, it switches.");

        private void RebuildPriority()
        {
            var followed = LeoTargets.Where(x => x.Followed && !x.Target.IsHam && !x.Target.Archive).GroupBy(x => x.Target.Norad).Select(g => g.First()).OrderBy(x => _engine.PriorityOf(x.Target.Norad)).ToList();
            PriorityItems.Clear();
            foreach (var x in followed) PriorityItems.Add(x);
        }

        private void MovePriority(SatTargetItem item, int dir)
        {
            var order = PriorityItems.Select(x => x.Target.Norad).ToList();
            var i = order.IndexOf(item.Target.Norad);
            var j = i + dir;
            if (i < 0 || j < 0 || j >= order.Count) return;
            (order[i], order[j]) = (order[j], order[i]);
            _settings.PriorityOrder = order; Save();
            RebuildPriority();
        }
        public System.ComponentModel.ICollectionView HamView { get; private set; } = null!;
        private string _hamSearch = "";
        private bool _hamOnlyFollowed, _hamOnlyActive, _hamOnlyFavorites;
        private DateTime _lastHamSync = DateTime.MinValue;
        public ICommand HamSyncCommand { get; private set; } = null!;
        public string HamSyncInfo
        {
            get
            {
                var a = SatNogsDb.LastSatNogsSync; var b = SatNogsDb.LastAmsatSync;
                string F(DateTime? d) => d is { } x ? (DateTime.UtcNow - x).TotalHours < 48 ? $"{(int)(DateTime.UtcNow - x).TotalHours} h" : $"{(int)(DateTime.UtcNow - x).TotalDays} {Loc.T("giorni", "days")}" : "—";
                return $"{HamTargets.Count} {Loc.T("canali", "channels")} · SatNOGS: {F(a)} · AMSAT: {F(b)}";
            }
        }
        public string HamSearchText { get => _hamSearch; set { if (Set(ref _hamSearch, value ?? "")) HamView.Refresh(); } }
        public bool HamOnlyFollowed { get => _hamOnlyFollowed; set { if (Set(ref _hamOnlyFollowed, value)) HamView.Refresh(); } }
        public bool HamOnlyFavorites { get => _hamOnlyFavorites; set { if (Set(ref _hamOnlyFavorites, value)) HamView.Refresh(); } }
        public bool HamOnlyActive { get => _hamOnlyActive; set { if (Set(ref _hamOnlyActive, value)) HamView.Refresh(); } }

        private bool HamFilter(object o)
        {
            if (o is not SatTargetItem it) return false;
            if (_hamOnlyFollowed && !it.Followed) return false;
            if (_hamOnlyFavorites && !it.IsFavorite) return false;
            if (_hamOnlyActive && it.Amsat is not (AmsatState.Active or AmsatState.Recent)) return false;
            if (_hamSearch.Length == 0) return true;
            var q = _hamSearch.Trim();
            return it.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || it.DownlinkText.Contains(q, StringComparison.OrdinalIgnoreCase);
        }

        private void RebuildHamTargets()
        {
            var selectedName = Ham?.Selected?.Target.Name;
            foreach (var old in LeoTargets.Where(x => x.Target.IsHam).ToList()) LeoTargets.Remove(old);
            HamTargets.Clear();
            foreach (var tg in SatCatalog.Targets.Where(x => x.IsHam))
            {
                var item = new SatTargetItem(tg, _engine, _settings, Save, () => { _lastTrackBuild = DateTime.MinValue; if (PriorityItems != null) RebuildPriority(); if (HasPosition) _ = RefreshAsync(); });
                item.ApplyAmsat(tg.Name.Split(" · ")[0], tg.ListenMode == SDRCrew.Web.Models.DemodMode.Nfm ? "FM" : tg.ListenMode == SDRCrew.Web.Models.DemodMode.Usb ? "USB" : tg.ListenMode == SDRCrew.Web.Models.DemodMode.Lsb ? "LSB" : "CW");
                LeoTargets.Add(item);
                HamTargets.Add(item);
            }
            if (Ham != null) Ham.Selected = HamTargets.FirstOrDefault(x => x.Target.Name == selectedName) ?? HamView?.Cast<SatTargetItem>().FirstOrDefault() ?? HamTargets.FirstOrDefault();
            HamView?.Refresh();
            OnPropertyChanged(nameof(HamSyncInfo));
        }

        // Pull SatNOGS (frequencies) and AMSAT (status); quietly at start-up when stale, with a message when the user asks.
        private async Task SyncHamAsync(bool userAsked)
        {
            if (userAsked && DateTime.UtcNow - _lastHamSync < RefreshCooldown)
            { Notify(Loc.T("I dati sono già stati aggiornati.", "The data is already up to date.")); return; }
            string? err = null; var n = 0;
            try { if (userAsked || SatNogsDb.SatNogsStale) { n = await SatNogsDb.SyncSatNogsAsync(); SatCatalog.ReloadDynamicHam(); } }
            catch (Exception ex) { err = "SatNOGS: " + ex.Message; }
            try { if (userAsked || SatNogsDb.AmsatStale) await SatNogsDb.SyncAmsatAsync(); }
            catch (Exception ex) { err ??= "AMSAT: " + ex.Message; }
            _dispatcher.Invoke(() =>
            {
                RebuildHamTargets();
                _engine_Log(err == null ? Loc.T($"Elenco HAM aggiornato: {HamTargets.Count} canali.", $"HAM list updated: {HamTargets.Count} channels.") : Loc.T("Aggiornamento HAM non riuscito: ", "HAM update failed: ") + err);
            });
            if (userAsked)
            {
                if (err == null) { _lastHamSync = DateTime.UtcNow; Notify(Loc.T("Dati aggiornati con successo.", "Data updated successfully.")); }
                else Notify(Loc.T("Aggiornamento non riuscito: ", "Update failed: ") + err);
            }
        }

        private void _engine_Log(string s) => Log = (_log.Length > 0 ? _log + "\n" : "") + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + s;
        public ObservableCollection<SatPositionItem> Positions { get; } = new();
        public ObservableCollection<SatPipelineInfo> Pipelines { get; } = new();
        public ObservableCollection<string> FileLevels { get; } = new();
        public string[] BasebandFormats { get; } = { "cu8", "cs8", "cs16", "cf32", "wav8", "wav16", "ziq", "cadu", "raw16" };

        public ICommand RefreshCommand { get; }
        public ICommand ExportCsvCommand { get; }
        public ICommand ExportAdifCommand { get; }
        public ICommand DownloadCommand { get; }
        public ICommand RecordNowCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand OpenFolderCommand { get; }
        public ICommand TleCommand { get; }
        public ICommand OpenSatDumpCommand { get; }
        public ICommand CaptureCommand { get; }
        public ICommand VerifyFreqCommand { get; }
        public ICommand PointingCommand { get; }
        public ICommand SpaceWeatherCommand { get; }
        public ICommand LaunchesCommand { get; }
        public ICommand InfoCommand { get; }
        public ICommand FreeCaptureCommand { get; }
        public ICommand BrowseCommand { get; }
        public ICommand ProcessFileCommand { get; }
        public ICommand DeleteRecordingCommand { get; }
        public ICommand DeleteBlankCommand { get; }
        public ICommand ProjectCommand { get; }
        public ICommand ProjectMercatorCommand { get; }
        public ICommand ProjectStereoCommand { get; }
        public ICommand ProjectGlobeCommand { get; }
        public ICommand OpenGeoTiffCommand { get; }
        public ICommand PointRotatorCommand { get; }
        public ICommand StopRotatorCommand { get; }
        public ICommand StartRadioCommand { get; }
        public ICommand StopRadioCommand { get; }
        public IReadOnlyList<SDRCrew.Web.Services.Satellite.HorizonsClient.Body> HorizonsBodies => SDRCrew.Web.Services.Satellite.HorizonsClient.Catalog;
        public SDRCrew.Web.Services.Satellite.HorizonsClient.Body? SelectedHorizonsBody { get => _horizonsBody; set => Set(ref _horizonsBody, value); }
        private SDRCrew.Web.Services.Satellite.HorizonsClient.Body? _horizonsBody = SDRCrew.Web.Services.Satellite.HorizonsClient.Catalog[0];
        public string RotatorInfo => _engine.RotatorStatus;
        private bool CanProjectNative() => !_projecting && _selectedImage != null && SatelliteEngine.GeoTiffOf(_selectedImage.Path) != null;

        private async Task ProjectNativeAsync(SDRCrew.Web.Services.Satellite.MapProjection.Kind kind)
        {
            if (_selectedImage == null || _projecting) return;
            _projecting = true; CommandManager.InvalidateRequerySuggested();
            try
            {
                var made = await _engine.ProjectNativeAsync(_selectedImage.Path, kind);
                _dispatcher.Invoke(() => { ReloadRecordings(); if (made != null) SelectedImage = Images.FirstOrDefault(i => string.Equals(i.Path, made, StringComparison.OrdinalIgnoreCase)) ?? _selectedImage; });
            }
            finally { _projecting = false; CommandManager.InvalidateRequerySuggested(); }
        }

        private void RevealGeoTiff()
        {
            var tif = _selectedImage == null ? null : SatelliteEngine.GeoTiffOf(_selectedImage.Path); if (tif == null) return;
            try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + tif + "\"") { UseShellExecute = true }); } catch { }
        }
        private bool _projecting;

        private async Task ProjectAsync()
        {
            if (_selectedImage == null || _projecting) return;
            _projecting = true; CommandManager.InvalidateRequerySuggested();
            try
            {
                var made = await _engine.ProjectAsync(_selectedImage.Path);
                _dispatcher.Invoke(() =>
                {
                    ReloadRecordings();
                    if (made != null) SelectedImage = Images.FirstOrDefault(i => string.Equals(i.Path, made, StringComparison.OrdinalIgnoreCase)) ?? _selectedImage;
                });
            }
            finally { _projecting = false; CommandManager.InvalidateRequerySuggested(); }
        }
        private bool _continuousCapture;
        public bool ContinuousCapture { get => _continuousCapture; set => Set(ref _continuousCapture, value); }
        public string MinFreeGBText
        {
            get => _settings.MinFreeGB.ToString(CultureInfo.InvariantCulture);
            set { if (int.TryParse((value ?? "").Trim(), out var v)) { _settings.MinFreeGB = Math.Clamp(v, 1, 1000); Save(); } OnPropertyChanged(); }
        }
        public bool AutoDeleteBlank { get => _settings.AutoDeleteBlank; set { _settings.AutoDeleteBlank = value; Save(); OnPropertyChanged(); } }

        // ---- gallery of the passes
        public ObservableCollection<SatGalleryItem> GalleryItems { get; } = new();
        private bool _showGallery;
        private int _galleryVersion;
        public bool ShowGallery
        {
            get => _showGallery;
            set { if (Set(ref _showGallery, value) && value) _ = BuildGalleryAsync(); }
        }
        public SatGalleryItem? SelectedGalleryItem
        {
            get => null;
            set { if (value == null) return; SelectedRecording = value.Item; ShowGallery = false; OnPropertyChanged(); }
        }

        private async Task BuildGalleryAsync()
        {
            var version = ++_galleryVersion;
            var items = Recordings.ToList();
            GalleryItems.Clear();
            foreach (var it in items)
            {
                if (version != _galleryVersion || !_showGallery) return;
                var (thumb, blank) = await Task.Run(() =>
                {
                    var best = SatImageCheck.BestImage(it);
                    return best != null && File.Exists(best) ? SatImageCheck.Load(best, 260) : ((BitmapSource?)null, false);
                });
                if (version != _galleryVersion) return;
                GalleryItems.Add(new SatGalleryItem(it, thumb, blank));
            }
        }

        private async Task OnRecordingReadyAsync(SatRecording rec)
        {
            if (_settings.AutoDeleteBlank && !rec.HasRaw && !_settings.KeepRaw)
            {
                var blank = await Task.Run(() => SatImageCheck.IsEmpty(new SatRecordingItem(rec)));
                if (blank)
                {
                    SatelliteEngine.DeleteRecording(rec);
                    _dispatcher.BeginInvoke(() => Log = (_log.Length > 0 ? _log + "\n" : "") + Loc.T("Passaggio vuoto (immagini nere o piatte): eliminato.", "Blank pass (black or flat pictures): deleted."));
                }
            }
            _dispatcher.BeginInvoke(ReloadRecordings);
        }

        private async Task DeleteBlankAsync()
        {
            var all = Recordings.ToList();
            var blank = await Task.Run(() => all.Where(SatImageCheck.IsEmpty).ToList());
            if (blank.Count == 0)
            { AppMessageBox.Show(Application.Current?.MainWindow, Loc.T("Nessun passaggio vuoto.", "No blank passes."), "SatDump", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            var rawCount = blank.Count(b => b.Recording.HasRaw);
            var msg = Loc.T($"Eliminare {blank.Count} passaggi vuoti (senza immagini o con immagini nere/piatte)?", $"Delete {blank.Count} blank passes (no pictures, or black/flat ones)?")
                      + (rawCount > 0 ? "\n" + Loc.T($"{rawCount} hanno ancora il file grezzo IQ e andrà perso.", $"{rawCount} still have the raw IQ file, which will be lost.") : "");
            if (AppMessageBox.Show(Application.Current?.MainWindow, msg, "SatDump", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            foreach (var b in blank) SatelliteEngine.DeleteRecording(b.Recording);
            ReloadRecordings();
            if (_showGallery) _ = BuildGalleryAsync();
        }
        public ICommand SaveImageCommand { get; }
        public ICommand RedecodeCommand { get; }

        public bool IsRecording => _engine.IsRecording;
        public bool SatDumpInstalled => SatelliteEngine.SatDumpInstalled;
        public bool NeedsSatDump => !SatelliteEngine.SatDumpInstalled;
        public string SatDumpBannerTitle => Loc.T("SatDump è opzionale: i decodificatori nativi di SDRCrew funzionano senza", "SatDump is optional: SDRCrew's native decoders work without it");
        public string SatDumpBannerText => Loc.T("APT, LRPT, HRPT (NOAA e Meteor), HRIT GOES, Inmarsat STD-C e Aero 10,5k, più AX.25/AX100/U482C/Mobitex, sono decodificati da SDRCrew stesso. Serve SatDump (programma libero, non incluso nell'installatore, circa 48 MB) solo per i modi non ancora nativi: te lo propongo io quando serve.",
            "APT, LRPT, HRPT (NOAA and Meteor), GOES HRIT, Inmarsat STD-C and Aero 10.5k, plus AX.25/AX100/U482C/Mobitex, are decoded by SDRCrew itself. SatDump (free software, not part of the installer, about 48 MB) is needed only for modes that are not native yet: I offer it when needed.");
        public bool Downloading { get => _downloading; private set { Set(ref _downloading, value); OnPropertyChanged(nameof(NeedsDownloadButton)); } }
        public bool NeedsDownloadButton => !SatelliteEngine.SatDumpInstalled && !_downloading;
        public double DownloadProgress { get => _downloadProgress; private set => Set(ref _downloadProgress, value); }
        public string Log { get => _log; private set => Set(ref _log, value); }

        public string StatusLabel
        {
            get
            {
                if (_engine.IsRecording) return string.Format(CultureInfo.InvariantCulture, Res.Strings.Sat_StatusRecording, _engine.CurrentName, FormatBytes(_engine.RecordedBytes), Math.Max(0, (int)(_engine.RecordingEndUtc - DateTime.UtcNow).TotalSeconds))
                                                + (string.IsNullOrEmpty(_engine.RotatorStatus) ? "" : " · " + _engine.RotatorStatus);
                if (_engine.IsDecoding) return string.IsNullOrEmpty(_engine.DecodeProgress) ? Res.Strings.Sat_StatusDecoding : Res.Strings.Sat_StatusDecoding.TrimEnd('…', '.') + " · " + _engine.DecodeProgress;
                if (_engine.LastError != null) return string.Format(CultureInfo.InvariantCulture, Res.Strings.Common_ErrorPrefix, _engine.LastError);
                return _engine.IsArmed ? Res.Strings.Sat_StatusArmed : Res.Strings.Common_NotStarted;
            }
        }

        public bool IsLive => _engine.IsRecording || _engine.IsDecoding;
        public bool IsLiveDecode => _engine.IsLiveDecode;
        public string LockLabel => !_engine.IsLiveDecode ? "" : (_engine.Locked == true ? Loc.T("AGGANCIATO", "LOCKED") : _engine.Locked == false ? Loc.T("cerco il segnale", "searching") : Loc.T("avvio…", "starting…"))
                                                                  + (string.IsNullOrEmpty(_engine.LockText) || _engine.Locked == null ? "" : " · " + _engine.LockText);
        public string LockKey => _engine.Locked == true ? "Locked" : "Searching";
        public bool LiveDecode { get => _settings.LiveDecode; set { if (_settings.LiveDecode == value) return; _settings.LiveDecode = value; Save(); OnPropertyChanged(); } }
        public string LiveDecodeText => Loc.T("Decodifica dal vivo durante il passaggio (Meteor). Se conservi il file grezzo, si registra e si decodifica dopo.", "Decode live during the pass (Meteor). If you keep the raw file, it records first and decodes afterwards.");
        public bool IsDecoding => _engine.IsDecoding;
        public double IqLevel => _engine.IsRecording ? _engine.IqLevel : 0;
        public bool ShowIqLevel => _engine.IsRecording;
        // 0..1 over the recording; the decoding phase has no measurable end, so the bar turns indeterminate.
        public double PassProgress
        {
            get
            {
                if (!_engine.IsRecording) return 0;
                var total = (_engine.RecordingEndUtc - _engine.RecordingStartUtc).TotalSeconds;
                return total <= 0 ? 0 : Math.Clamp((DateTime.UtcNow - _engine.RecordingStartUtc).TotalSeconds / total, 0, 1);
            }
        }

        private static string FormatBytes(long b) => b > 1 << 20 ? (b / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MB" : (b / 1024).ToString(CultureInfo.InvariantCulture) + " KB";

        public bool HasPosition => MaidenheadLocator.TryParse(_locator, out _, out _);
        public bool NoPosition => !HasPosition;
        public string LocatorBannerTitle => Loc.T("Scrivi il tuo locatore per vedere i passaggi dei satelliti", "Enter your locator to see the satellite passes");
        public string LocatorBannerText => Loc.T("I passaggi si calcolano dalla tua posizione: senza locatore l'elenco resta vuoto. Basta scriverlo qui una volta (vale per tutto il programma, anche per ADS-B, Sonde e Mappa; lo trovi anche nelle Impostazioni).",
            "Passes are computed from your position: without a locator the list stays empty. Write it here once (it is used by the whole program, ADS-B, Sondes and Map too; it is also in Settings).");
        public string LocatorBannerExample => Loc.T("es. JN45QR", "e.g. JN45QR");
        public string PositionHint => HasPosition ? "" : Res.Strings.Sat_NeedLocator;
        public bool NoPasses => Passes.Count == 0;

        public string Locator
        {
            get => _locator;
            set
            {
                if (!Set(ref _locator, (value ?? "").Trim().ToUpperInvariant())) return;
                if (HasPosition)
                {
                    var a = _adsbStore.Load(); a.ReceiverLocator = _locator; _adsbStore.Save(a);
                    MaidenheadLocator.TryParse(_locator, out var la, out var lo); _engine.SetObserver(la, lo);
                    _lastTrackBuild = DateTime.MinValue;
                    _ = RefreshAsync();
                }
                OnPropertyChanged(nameof(HasPosition)); OnPropertyChanged(nameof(NoPosition)); OnPropertyChanged(nameof(PositionHint));
            }
        }

        /// <summary>The satellites that need more than the chosen receiver gives show a lock: tell the catalog which receiver this is.</summary>
        private void ApplySourceLimits()
        {
            SatCatalog.SetSource(_selectedDevice?.Index ?? _settings.DeviceIndex);
            foreach (var p in Pipelines) p.RefreshDisplay(); OnPropertyChanged(nameof(FreeHint));
            foreach (var t in AllTargetItems()) t.RefreshLock();
            CommandManager.InvalidateRequerySuggested();
        }

        public DeviceInfo? SelectedDevice
        {
            get => _selectedDevice;
            set { if (Set(ref _selectedDevice, value) && value != null) { _settings.DeviceIndex = value.Index; Save(); ApplySourceLimits(); } }
        }

        public string MinElevationText
        {
            get => _minElText;
            set { if (Set(ref _minElText, value ?? "") && int.TryParse(_minElText.Trim(), out var v)) { _settings.MinElevationDeg = Math.Clamp(v, 0, 80); Save(); } }
        }

        public bool TunerAgc
        {
            get => _settings.GainAuto;
            set
            {
                if (_settings.GainAuto == value) return;
                _settings.GainAuto = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GainEnabled));
                Save();
            }
        }

        public bool GainEnabled => !TunerAgc;
        public int GainMax => SpectrumEngine.TunerGainStepsTenthsDb.Length - 1;

        public int GainIndex
        {
            get => _gainIndex;
            set
            {
                if (!Set(ref _gainIndex, Math.Clamp(value, 0, GainMax))) return;
                _settings.GainTenthsDb = SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex];
                OnPropertyChanged(nameof(GainLabel));
                Save();
            }
        }

        public string GainLabel => (SpectrumEngine.TunerGainStepsTenthsDb[_gainIndex] / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " dB";

        public bool RtlAgc
        {
            get => _settings.RtlAgc;
            set { if (_settings.RtlAgc != value) { _settings.RtlAgc = value; OnPropertyChanged(); Save(); } }
        }

        private static int NearestGainIndex(int tenths)
        {
            var steps = SpectrumEngine.TunerGainStepsTenthsDb;
            var best = 0; var bestDiff = int.MaxValue;
            for (var i = 0; i < steps.Length; i++)
            {
                var diff = Math.Abs(steps[i] - tenths);
                if (diff < bestDiff) { bestDiff = diff; best = i; }
            }
            return best;
        }

        public string PpmText
        {
            get => _ppmText;
            set { if (Set(ref _ppmText, value ?? "") && int.TryParse(_ppmText.Trim(), out var p)) { _settings.PpmError = Math.Clamp(p, -200, 200); Save(); } }
        }

        public bool AutoRecord
        {
            get => _engine.IsArmed;
            set
            {
                if (value == _engine.IsArmed) return;
                if (value)
                {
                    if (!MaidenheadLocator.TryParse(_locator, out var lat, out var lon))
                    {
                        AppLog.Write("Satellite", Loc.T($"Registrazione automatica non attivata: locatore «{_locator}» non valido (serve per calcolare i passaggi).", $"Automatic recording not turned on: locator \"{_locator}\" is not valid (it is needed to compute the passes)."));
                        OnPropertyChanged(nameof(AutoRecord)); return;
                    }
                    _settings.AutoRecord = true; Save(); _engine.Arm(lat, lon);
                }
                else { _settings.AutoRecord = false; Save(); _engine.Disarm(); }
                OnPropertyChanged(nameof(AutoRecord));
            }
        }

        public bool NotifyPasses { get => _settings.NotifyPasses; set { if (_settings.NotifyPasses == value) return; _settings.NotifyPasses = value; Save(); OnPropertyChanged(); } }
        public string NotifyLeadText
        {
            get => _settings.NotifyLeadMinutes.ToString(CultureInfo.InvariantCulture);
            set { if (int.TryParse((value ?? "").Trim(), out var v)) { _settings.NotifyLeadMinutes = Math.Clamp(v, 1, 60); Save(); } OnPropertyChanged(); }
        }

        public bool SatNogsUpload { get => _settings.SatNogsUpload; set { _settings.SatNogsUpload = value; Save(); OnPropertyChanged(); } }
        public string SatNogsStation { get => _settings.SatNogsStation; set { _settings.SatNogsStation = (value ?? "").Trim(); Save(); OnPropertyChanged(); } }
        public string SatNogsToken { get => _settings.SatNogsToken; set { _settings.SatNogsToken = (value ?? "").Trim(); Save(); OnPropertyChanged(); } }
        public string SatNogsText => Loc.T("Invia i pacchetti ricevuti a SatNOGS DB", "Send received packets to SatNOGS DB");
        public string SatNogsTip => Loc.T("Facoltativo, spento di default. Condivide con SatNOGS DB i pacchetti AX.25 decodificati dalle registrazioni IQ (satelliti senza decodificatore SatDump), con il nome stazione e la tua posizione. Non provato con il server vero. Il token è facoltativo.", "Optional, off by default. Shares with SatNOGS DB the AX.25 packets decoded from IQ recordings (satellites with no SatDump decoder), with the station name and your position. Not tested against the live server. The token is optional.");
        public string SatNogsStationLabel => Loc.T("Stazione", "Station");
        public bool KeepRaw { get => _settings.KeepRaw; set { _settings.KeepRaw = value; Save(); OnPropertyChanged(); } }

        // ---- rotator
        public bool RotatorEnabled { get => _settings.RotatorEnabled; set { _settings.RotatorEnabled = value; Save(); OnPropertyChanged(); } }
        public string RotatorHost { get => _rotHost; set { if (Set(ref _rotHost, value ?? "")) { _settings.RotatorHost = _rotHost.Trim(); Save(); } } }
        public string RotatorPortText { get => _rotPortText; set { if (Set(ref _rotPortText, value ?? "") && int.TryParse(_rotPortText.Trim(), out var p)) { _settings.RotatorPort = Math.Clamp(p, 1, 65535); Save(); } } }

        // ---- radio (rigctld): frequency, mode, tone and Doppler of the satellite selected in the HAM list
        public string RadioHost { get => _settings.RadioHost; set { _settings.RadioHost = (value ?? "").Trim(); Save(); OnPropertyChanged(); } }
        public string RadioPortText { get => _settings.RadioPort.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse((value ?? "").Trim(), out var p)) { _settings.RadioPort = Math.Clamp(p, 1, 65535); Save(); } OnPropertyChanged(); } }
        public bool Radio2Enabled { get => _settings.Radio2Enabled; set { _settings.Radio2Enabled = value; Save(); OnPropertyChanged(); } }
        public string Radio2Host { get => _settings.Radio2Host; set { _settings.Radio2Host = (value ?? "").Trim(); Save(); OnPropertyChanged(); } }
        public string Radio2PortText { get => _settings.Radio2Port.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse((value ?? "").Trim(), out var p)) { _settings.Radio2Port = Math.Clamp(p, 1, 65535); Save(); } OnPropertyChanged(); } }
        public string[] RadioModes { get; } = { "", "FM", "USB", "LSB", "CW", "PKTUSB", "PKTFM" };
        public string RadioMode { get => _settings.RadioMode; set { _settings.RadioMode = value ?? ""; Save(); OnPropertyChanged(); } }
        public string RadioCtcssText
        {
            get => _settings.RadioCtcssHz > 0 ? _settings.RadioCtcssHz.ToString("0.#", CultureInfo.InvariantCulture) : "";
            set { _settings.RadioCtcssHz = double.TryParse((value ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v is > 30 and < 300 ? v : 0; Save(); OnPropertyChanged(); }
        }
        private bool _radioInvert;
        public bool RadioInvert { get => _radioInvert; set { Set(ref _radioInvert, value); } }
        public string RadioOffsetText
        {
            get => _engine.RadioOffsetKHz.ToString("0.###", CultureInfo.InvariantCulture);
            set { if (double.TryParse((value ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) _engine.RadioOffsetKHz = Math.Clamp(v, -100, 100); OnPropertyChanged(); }
        }
        public string RadioInfo => _engine.RadioStatus + (_engine.StationPass is { } sp ? " · " + sp.Target.Name : "");
        public bool StationAuto
        {
            get => _engine.StationRunning;
            set
            {
                if (value == _engine.StationRunning) return;
                if (value) { MaidenheadLocator.TryParse(_locator, out var la, out var lo); _engine.StartStation(la, lo); } else _engine.StopStation();
                _settings.StationAuto = value; Save(); OnPropertyChanged(); OnPropertyChanged(nameof(RadioInfo));
            }
        }
        public string StationMinElText { get => _settings.StationMinElevation.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse((value ?? "").Trim(), out var v)) { _settings.StationMinElevation = Math.Clamp(v, 0, 80); Save(); } OnPropertyChanged(); } }
        public bool AdifUdpEnabled { get => _settings.AdifUdpEnabled; set { _settings.AdifUdpEnabled = value; Save(); OnPropertyChanged(); } }
        public string AdifUdpHost { get => _settings.AdifUdpHost; set { _settings.AdifUdpHost = (value ?? "").Trim(); Save(); OnPropertyChanged(); } }
        public string AdifUdpPortText { get => _settings.AdifUdpPort.ToString(CultureInfo.InvariantCulture); set { if (int.TryParse((value ?? "").Trim(), out var v)) { _settings.AdifUdpPort = Math.Clamp(v, 1, 65535); Save(); } OnPropertyChanged(); } }
        public string AdifUdpLabel => Loc.T("Invia ogni passaggio al registro (ADIF via UDP)", "Send every pass to the logbook (ADIF over UDP)");
        public string AdifUdpTip => Loc.T("Ogni registrazione salvata parte come record ADIF verso il programma di registro (indirizzo e porta qui sotto, porta 12060 per N1MM+). Sono osservazioni di ascolto, non collegamenti: LoTW non le accetta.", "Every saved recording is sent as an ADIF record to the logbook program (address and port below, port 12060 for N1MM+). They are listening observations, not contacts: LoTW does not accept them.");
        public string StationAutoLabel => Loc.T("Stazione automatica: segui da solo i passaggi HAM", "Automatic station: follow the HAM passes by itself");
        public string StationAutoTip => Loc.T("A ogni passaggio HAM abbastanza alto la radio e il rotore si agganciano da soli, uno dopo l'altro, e ti avvisa a inizio e fine. L'ordine è quello della lista di priorità. Servono la posizione e, per il rotore, il rotore attivo nella sua sezione.", "On every HAM pass that is high enough the radio and the rotator lock on by themselves, one after the other, with an alert at start and end. The order is that of the priority list. Needs the station position and, for the rotator, the rotator enabled in its section.");
        public string StationMinElLabel => Loc.T("Elevazione massima minima (°)", "Minimum maximum elevation (°)");
        private void StartRadio()
        {
            if (Ham?.Selected is not { } sel) return;
            MaidenheadLocator.TryParse(_locator, out var la, out var lo); _engine.SetObserver(la, lo);
            RadioInvert = _engine.StartRadioFor(sel.Target);
            OnPropertyChanged(nameof(RadioInfo));
        }
        public string RadioSection => Loc.T("Radio (rigctld)", "Radio (rigctld)").ToUpper();
        public string RadioIntro => Loc.T("Imposta frequenza, modo e tono della radio e segue il Doppler del satellite scelto nell'elenco HAM. Non trasmette: imposta solo le frequenze, il PTT è tuo. Serve Hamlib rigctld.", "Sets the radio's frequency, mode and tone and follows the Doppler of the satellite chosen in the HAM list. It never transmits: it only sets frequencies, the PTT is yours. Needs Hamlib rigctld.");
        public string RadioHostLabel => Loc.T("Indirizzo rigctld", "rigctld address");
        public string RadioModeLabel => Loc.T("Modo (vuoto = non cambiare)", "Mode (empty = leave as is)");
        public string RadioCtcssLabel => Loc.T("Tono CTCSS in salita (Hz)", "Uplink CTCSS tone (Hz)");
        public string RadioOffsetLabel => Loc.T("Spostamento nel transponder (kHz)", "Offset inside the transponder (kHz)");
        public string RadioOffsetTip => Loc.T("Per i transponder lineari: la salita si sposta insieme alla discesa (in senso opposto se il transponder è invertente). Si può cambiare mentre la radio segue.", "For linear transponders: the uplink moves with the downlink (the other way when the transponder inverts). Can be changed while the radio follows.");
        public string Radio2Label => Loc.T("Seconda radio per la salita", "Second radio for the uplink");
        public string RadioStart => Loc.T("Segui", "Follow");
        public string RadioStop => Loc.T("Ferma", "Stop");

        // ---- tle info
        public string TleInfo
        {
            get
            {
                var ages = SatCatalog.Targets.Where(t => !t.IsGeo).Select(SatelliteEngine.TleAge).Where(a => a != null).Select(a => a!.Value).ToList();
                if (ages.Count == 0) return Loc.T("TLE non ancora scaricati.", "TLEs not downloaded yet.");
                var oldest = ages.Max();
                var src = SatelliteEngine.TleSources();
                return Loc.T($"TLE aggiornati {FormatAge(oldest)} fa", $"TLEs updated {FormatAge(oldest)} ago") + (src.Length > 0 ? Loc.T($" (fonte: {src}).", $" (source: {src}).") : ".");
            }
        }
        private static string FormatAge(TimeSpan a) => a.TotalHours < 48 ? $"{(int)a.TotalHours} h" : $"{(int)a.TotalDays} {Loc.T("giorni", "days")}";

        public string SatDumpInfo => SatelliteEngine.SatDumpInstalled
            ? $"SatDump {SatelliteEngine.SatDumpVersion} · {Pipelines.Count} pipeline"
            : "";

        // ---- passes + tracking
        public SatPassItem? SelectedPass
        {
            get => _selectedPass;
            // choosing a pass in the list also lights the ground track of its satellite on the map (a click on the map or on the position list moves the light elsewhere)
            set { if (Set(ref _selectedPass, value)) { BuildSkyTrack(); if (value != null) HighlightedSatellite = value.Pass.Target.Name; } }
        }

        private IReadOnlyList<(double Az, double El)>? _skyTrack;
        public IReadOnlyList<(double Az, double El)>? SkyTrack { get => _skyTrack; private set => Set(ref _skyTrack, value); }
        private IReadOnlyList<SatMarker>? _skyMarkers;
        public IReadOnlyList<SatMarker>? SkyMarkers { get => _skyMarkers; private set => Set(ref _skyMarkers, value); }
        private IReadOnlyList<string>? _mapTrackNames;
        /// <summary>The names of the satellites of <see cref="MapTracks"/>, in the same order.</summary>
        public IReadOnlyList<string>? MapTrackNames { get => _mapTrackNames; private set => Set(ref _mapTrackNames, value); }
        private string? _highlightedSat;
        /// <summary>The satellite whose ground track is lit on the map (a click on its marker, its track or its row in the list); null = none.</summary>
        public string? HighlightedSatellite
        {
            get => _highlightedSat;
            set { if (!Set(ref _highlightedSat, value)) return; foreach (var i in Positions) i.Highlighted = value != null && i.Name == value; }
        }
        public ICommand ToggleHighlightCommand { get; private set; } = null!;
        private IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>>? _mapTracks;
        public IReadOnlyList<IReadOnlyList<(double Lat, double Lon)>>? MapTracks { get => _mapTracks; private set => Set(ref _mapTracks, value); }
        private IReadOnlyList<SatMarker>? _mapMarkers;
        public IReadOnlyList<SatMarker>? MapMarkers { get => _mapMarkers; private set => Set(ref _mapMarkers, value); }
        private IReadOnlyList<(DateTime Utc, double El)>? _elevTrack;
        public IReadOnlyList<(DateTime Utc, double El)>? ElevationTrack { get => _elevTrack; private set => Set(ref _elevTrack, value); }
        private IReadOnlyList<TimelinePass>? _timeline;
        public IReadOnlyList<TimelinePass>? Timeline { get => _timeline; private set { if (Set(ref _timeline, value)) OnPropertyChanged(nameof(TimelineHeight)); } }
        public double TimelineHeight => Math.Max(90, (_timeline?.Select(p => p.Name).Distinct().Count() ?? 0) * 22 + 22);
        private bool _showTimeline;
        public bool ShowTimeline { get => _showTimeline; set { if (Set(ref _showTimeline, value)) OnPropertyChanged(nameof(ShowMap)); } }
        public bool ShowMap => !_showTimeline && !_showWaterfall;
        // ---- waterfall of the signal being received (live decode or recording)
        private const int WfW = 512, WfH = 170;
        private readonly uint[] _wfPixels = new uint[WfW * WfH];
        private double _wfFloor = double.NaN;
        private DateTime _wfLast = DateTime.MinValue;
        public System.Windows.Media.Imaging.WriteableBitmap Waterfall { get; } = new(WfW, WfH, 96, 96, PixelFormats.Bgra32, null);
        private bool _showWaterfall;
        public bool ShowWaterfall { get => _showWaterfall; set { if (Set(ref _showWaterfall, value)) { OnPropertyChanged(nameof(ShowMap)); OnPropertyChanged(nameof(WaterfallIdle)); } } }
        public bool WaterfallIdle => _showWaterfall && !_engine.IsRecording;
        public string WaterfallViewText => Loc.T("Onda a cascata", "Waterfall");
        public string WaterfallIdleText => Loc.T("L'onda a cascata si accende durante la ricezione di un passaggio.", "The waterfall comes on while a pass is being received.");

        private static uint Palette(double x)
        {
            x = Math.Clamp(x, 0, 1);
            // black -> blue -> cyan -> yellow -> white
            double r, g, b;
            if (x < 0.25) { r = 0; g = 0; b = x / 0.25 * 0.6; }
            else if (x < 0.5) { var k = (x - 0.25) / 0.25; r = 0; g = k; b = 0.6 + 0.4 * k; }
            else if (x < 0.75) { var k = (x - 0.5) / 0.25; r = k; g = 1; b = 1 - k; }
            else { var k = (x - 0.75) / 0.25; r = 1; g = 1; b = k; }
            return 0xFF000000u | ((uint)(r * 255) << 16) | ((uint)(g * 255) << 8) | (uint)(b * 255);
        }

        private void AddFftFrame(float[] vals)
        {
            if (vals.Length == 0) return;
            var mean = 0.0; foreach (var v in vals) mean += v; mean /= vals.Length;
            _wfFloor = double.IsNaN(_wfFloor) ? mean : _wfFloor * 0.95 + mean * 0.05;
            Array.Copy(_wfPixels, 0, _wfPixels, WfW, WfW * (WfH - 1));          // scroll down one row
            for (var x = 0; x < WfW; x++)
            {
                var src = x * vals.Length / WfW;
                _wfPixels[x] = Palette((vals[src] - _wfFloor + 5) / 20.0);
            }
            if (DateTime.UtcNow - _wfLast < TimeSpan.FromMilliseconds(120)) return;
            _wfLast = DateTime.UtcNow;
            Waterfall.WritePixels(new Int32Rect(0, 0, WfW, WfH), _wfPixels, WfW * 4, 0);
        }

        public string MapViewText => Loc.T("Mappa", "Map");
        public string TimelineViewText => Loc.T("Passaggi di gruppo (prossime 16 ore)", "Group passes (next 16 hours)");
        public string? WorldMapPath => SatelliteEngine.WorldMapPath;
        public double HomeLat => MaidenheadLocator.TryParse(_locator, out var la, out _) ? la : double.NaN;
        public double HomeLon => MaidenheadLocator.TryParse(_locator, out _, out var lo) ? lo : double.NaN;
        public bool NoPositions => Positions.Count == 0;

        private void BuildSkyTrack()
        {
            if (!MaidenheadLocator.TryParse(_locator, out var lat, out var lon)) { SkyTrack = null; ElevationTrack = null; return; }
            var pass = _selectedPass?.Pass ?? _engine.Passes.FirstOrDefault(p => p.EndUtc > DateTime.UtcNow);
            SkyTrack = pass == null ? null : _engine.PassTrack(pass, lat, lon);
            ElevationTrack = pass == null ? null : _engine.PassElevations(pass, lat, lon);
        }

        private void UpdatePositions()
        {
            if (!MaidenheadLocator.TryParse(_locator, out var lat, out var lon)) { Positions.Clear(); OnPropertyChanged(nameof(NoPositions)); return; }
            var now = DateTime.UtcNow;
            var items = new List<SatPositionItem>(); var sky = new List<SatMarker>(); var map = new List<SatMarker>();
            foreach (var it in LeoTargets.Where(t => t.Followed).GroupBy(t => t.Target.Norad).Select(g => g.First()))
            {
                var pos = _engine.GetPosition(it.Target, lat, lon, now, _engine.FrequencyOf(it.Target));
                if (pos == null) continue;
                items.Add(new SatPositionItem(pos) { Highlighted = _highlightedSat != null && pos.Name == _highlightedSat });
                sky.Add(new SatMarker(pos.Name, pos.AzimuthDeg, pos.ElevationDeg, pos.ElevationDeg >= 0));
                map.Add(new SatMarker(pos.Name, pos.LatDeg, pos.LonDeg, pos.ElevationDeg >= 0));
            }
            Positions.Clear();
            foreach (var i in items) Positions.Add(i);
            OnPropertyChanged(nameof(NoPositions));
            SkyMarkers = sky; MapMarkers = map;

            if (DateTime.UtcNow - _lastTrackBuild > TimeSpan.FromSeconds(60))
            {
                _lastTrackBuild = DateTime.UtcNow;
                // a track and the name it belongs to travel together, so a track dropped for being too short does not shift the names of the others
                var built = LeoTargets.Where(t => t.Followed).GroupBy(t => t.Target.Norad).Select(g => g.First()).Select(t => (Name: t.Target.Name, Track: _engine.GroundTrack(t.Target, now, 100))).Where(x => x.Track.Count > 1).ToList();
                MapTracks = built.Select(x => x.Track).ToList(); MapTrackNames = built.Select(x => x.Name).ToList();
                // the lit satellite is no longer followed: nothing to light
                if (_highlightedSat != null && !built.Any(x => x.Name == _highlightedSat) && !items.Any(i => i.Name == _highlightedSat)) HighlightedSatellite = null;
                BuildSkyTrack();
                OnPropertyChanged(nameof(HomeLat)); OnPropertyChanged(nameof(HomeLon)); OnPropertyChanged(nameof(WorldMapPath));
            }
        }

        // ---- results viewer
        public SatRecordingItem? SelectedRecording
        {
            get => _selectedRecording;
            set
            {
                if (!Set(ref _selectedRecording, value)) return;
                Images.Clear();
                if (value != null)
                {
                    foreach (var i in value.Recording.Images) Images.Add(new SatImageItem(i));
                    foreach (var f in value.Recording.Files) Images.Add(new SatImageItem(f));
                    _redecodePipeline = Pipelines.FirstOrDefault(p => p.Id == value.Recording.Pipeline) ?? _redecodePipeline;
                    OnPropertyChanged(nameof(RedecodePipeline));
                }
                SelectedImage = Images.OrderByDescending(i => i.Score).FirstOrDefault();
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public SatImageItem? SelectedImage
        {
            get => _selectedImage;
            set
            {
                if (!Set(ref _selectedImage, value)) return;
                _image = null; _textContent = "";
                if (value != null && File.Exists(value.Path))
                {
                    if (value.IsImage)
                    {
                        try
                        {
                            var b = new BitmapImage();
                            b.BeginInit(); b.CacheOption = BitmapCacheOption.OnLoad; b.UriSource = new Uri(value.Path); b.EndInit(); b.Freeze();
                            _image = b;
                        }
                        catch { }
                    }
                    else
                    {
                        try
                        {
                            using var fs = new FileStream(value.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            var buf = new byte[Math.Min(fs.Length, 300_000)]; var n = fs.Read(buf, 0, buf.Length);
                            _textContent = Encoding.UTF8.GetString(buf, 0, n) + (fs.Length > buf.Length ? "\n…" : "");
                        }
                        catch (Exception ex) { _textContent = ex.Message; }
                    }
                }
                OnPropertyChanged(nameof(Image)); OnPropertyChanged(nameof(HasImage)); OnPropertyChanged(nameof(TextContent)); OnPropertyChanged(nameof(HasText));
                OnPropertyChanged(nameof(ImageWidth));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public BitmapImage? Image => _image;
        public bool HasImage => _image != null;
        public string TextContent => _textContent;
        public bool HasText => _selectedImage != null && !_selectedImage.IsImage;
        public bool NoRecordings => Recordings.Count == 0;
        public bool ZoomFit { get => _zoomFit; set { if (Set(ref _zoomFit, value)) { OnPropertyChanged(nameof(ImageWidth)); OnPropertyChanged(nameof(HScroll)); } } }
        public double Zoom { get => _zoom; set { if (Set(ref _zoom, Math.Clamp(value, 10, 400))) { if (_zoomFit) _zoomFit = false; OnPropertyChanged(nameof(ZoomFit)); OnPropertyChanged(nameof(ImageWidth)); OnPropertyChanged(nameof(HScroll)); } } }
        public double ImageWidth => _zoomFit || _image == null ? double.NaN : _image.PixelWidth * _zoom / 100.0;
        public ScrollBarVisibility HScroll => _zoomFit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

        // ---- capture tab
        public string GeoMinutesText
        {
            get => _geoMinutesText;
            set { if (Set(ref _geoMinutesText, value ?? "") && int.TryParse(_geoMinutesText.Trim(), out var v)) { _settings.GeoMinutes = Math.Clamp(v, 1, 240); Save(); } }
        }

        public SatPipelineInfo? FreePipeline
        {
            get => _freePipeline;
            set
            {
                if (!Set(ref _freePipeline, value) || value == null) return;
                var f = value.Frequencies.FirstOrDefault(x => x.FreqHz > 0 && x.FreqHz <= 1766e6);
                FreeFreqText = f.FreqHz > 0 ? (f.FreqHz / 1e6).ToString("0.###", CultureInfo.InvariantCulture) : "";
                FreeRateText = ((int)(value.DefaultSampleRate > 0 && value.DefaultSampleRate <= 2_400_000 ? value.DefaultSampleRate : 2_400_000)).ToString(CultureInfo.InvariantCulture);
                OnPropertyChanged(nameof(FreeHint));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public string FreeHint
        {
            get
            {
                if (_freePipeline == null) return "";
                var parts = new List<string>();
                if (_freePipeline.Limit != null) parts.Add("🔒 " + _freePipeline.Limit);
                if (_freePipeline.Frequencies.Count > 0)
                    parts.Add(Loc.T("Frequenze note: ", "Known frequencies: ") + string.Join(", ", _freePipeline.Frequencies.Select(f => $"{f.Label} {f.FreqHz / 1e6:0.###} MHz")));
                return string.Join("  ", parts);
            }
        }

        public string FreeFreqText { get => _freeFreqText; set => Set(ref _freeFreqText, value ?? ""); }
        public string FreeRateText { get => _freeRateText; set => Set(ref _freeRateText, value ?? ""); }
        public string FreeMinutesText { get => _freeMinutesText; set => Set(ref _freeMinutesText, value ?? ""); }
        public string FreeExtra { get => _freeExtra; set => Set(ref _freeExtra, value ?? ""); }

        // ---- file tab
        public SatPipelineInfo? FilePipeline
        {
            get => _filePipeline;
            set
            {
                if (!Set(ref _filePipeline, value) || value == null) return;
                FileLevels.Clear();
                foreach (var l in value.Levels.Where(l => l != "products")) FileLevels.Add(l);
                if (value.Levels.Contains("products")) FileLevels.Add("products");
                FileLevel = FileLevels.Contains("baseband") ? "baseband" : FileLevels.FirstOrDefault() ?? "baseband";
                if (value.DefaultSampleRate > 0) FileRateText = ((long)value.DefaultSampleRate).ToString(CultureInfo.InvariantCulture);
                CommandManager.InvalidateRequerySuggested();
            }
        }
        public SatPipelineInfo? RedecodePipeline { get => _redecodePipeline; set { if (Set(ref _redecodePipeline, value)) CommandManager.InvalidateRequerySuggested(); } }
        public string FilePath { get => _filePath; set { if (Set(ref _filePath, value ?? "")) CommandManager.InvalidateRequerySuggested(); } }
        public string FileLevel { get => _fileLevel; set => Set(ref _fileLevel, value ?? "baseband"); }
        public bool FileIsBaseband => true;
        public string FileRateText { get => _fileRateText; set => Set(ref _fileRateText, value ?? ""); }
        public string FileFormat { get => _fileFormat; set => Set(ref _fileFormat, value ?? "cu8"); }
        public bool FileDcBlock { get => _fileDcBlock; set => Set(ref _fileDcBlock, value); }
        public bool FileIqSwap { get => _fileIqSwap; set => Set(ref _fileIqSwap, value); }
        public string FileShiftText { get => _fileShiftText; set => Set(ref _fileShiftText, value ?? "0"); }
        public string FileExtra { get => _fileExtra; set => Set(ref _fileExtra, value ?? ""); }

        private void LoadPipelines()
        {
            Pipelines.Clear();
            foreach (var p in SatPipelines.Load()) Pipelines.Add(p);
            _freePipeline ??= Pipelines.FirstOrDefault(p => p.Id == "inmarsat_std_c") ?? Pipelines.FirstOrDefault();
            if (_freePipeline != null) FreePipeline = Pipelines.First(p => p.Id == _freePipeline.Id);
            _filePipeline = null;
            FilePipeline = Pipelines.FirstOrDefault(p => p.Id == "meteor_m2-x_lrpt") ?? Pipelines.FirstOrDefault();
            _redecodePipeline = Pipelines.FirstOrDefault(p => p.Id == "meteor_m2-x_lrpt_80k") ?? Pipelines.FirstOrDefault();
            OnPropertyChanged(nameof(RedecodePipeline)); OnPropertyChanged(nameof(SatDumpInfo));
        }

        // ---- actions
        private void Save() => _engine.SettingsStore.Save(_settings);

        /// <summary>Passes tab: share of the height for the list + trajectory above the map; kept between runs.</summary>
        public double PassesSplit { get => Math.Clamp(_settings.PassesSplit, 0.2, 0.7); set { _settings.PassesSplit = Math.Clamp(value, 0.2, 0.7); Save(); } }

        private DateTime _lastUserRefresh = DateTime.MinValue, _lastUserTleRefresh = DateTime.MinValue;
        private static readonly TimeSpan RefreshCooldown = TimeSpan.FromMinutes(10);

        private static void Notify(string text) =>
            AppMessageBox.Show(Application.Current?.MainWindow, text, "SatDump", MessageBoxButton.OK, MessageBoxImage.Information);

        // The Update buttons say what happened: done, or "already up to date" when pressed again soon after.
        /// <summary>Raised when something needs the position and there is none: the view opens the Source card and puts the cursor in the locator field.</summary>
        public event Action? LocatorNeeded;
        /// <summary>Asks the view to show another sub-tab (0 passes, 1 HAM, ...): used by the ISS tab to hand a frequency to the HAM tab.</summary>
        public event Action<int>? RequestTab;

        private async Task UserRefreshAsync()
        {
            if (!HasPosition) { LocatorNeeded?.Invoke(); Notify(Res.Strings.Sat_NeedLocator); return; }
            if (DateTime.UtcNow - _lastUserRefresh < RefreshCooldown) { Notify(Loc.T("I dati sono già stati aggiornati.", "The data is already up to date.")); return; }
            await RefreshAsync();
            _lastUserRefresh = DateTime.UtcNow;
            Notify(Loc.T("Dati aggiornati con successo.", "Data updated successfully."));
        }

        private async Task UserRefreshTlesAsync()
        {
            if (DateTime.UtcNow - _lastUserTleRefresh < RefreshCooldown) { Notify(Loc.T("I dati sono già stati aggiornati.", "The data is already up to date.")); return; }
            await RefreshTlesAsync();
            _lastUserTleRefresh = DateTime.UtcNow; _lastUserRefresh = DateTime.UtcNow;
            Notify(Loc.T("Dati aggiornati con successo.", "Data updated successfully."));
        }

        private async Task RefreshAsync()
        {
            if (!MaidenheadLocator.TryParse(_locator, out var lat, out var lon)) return;
            try { await _engine.RefreshPassesAsync(lat, lon); }
            catch (Exception ex) { Log = (_log.Length > 0 ? _log + "\n" : "") + ex.Message; }
            _dispatcher.Invoke(() => { _lastTrackBuild = DateTime.MinValue; OnPropertyChanged(nameof(TleInfo)); });
        }

        private async Task RefreshTlesAsync()
        {
            try { await _engine.RefreshTlesAsync(); } catch (Exception ex) { Log = (_log.Length > 0 ? _log + "\n" : "") + ex.Message; }
            await RefreshAsync();
        }

        private void RebuildPasses()
        {
            var keep = _selectedPass?.Pass;
            Passes.Clear();
            foreach (var p in _engine.Passes) Passes.Add(new SatPassItem(p));
            OnPropertyChanged(nameof(NoPasses));
            BuildSkyTrack();
            foreach (var h in LeoTargets) h.RefreshPass();
            Timeline = _engine.Passes.Where(p => p.EndUtc > DateTime.UtcNow.AddMinutes(-20))
                .Select(p => new TimelinePass(p.Target.Name.Split(" · ")[0], p.StartUtc, p.EndUtc, p.MaxElevationDeg)).ToList();
        }

        /// <summary>The recordings kept on disk as an ADIF 3 log (one record per recording, PROP_MODE=SAT) for a logbook program.</summary>
        private void ExportAdif()
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "satelliti_" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".adi", Filter = "ADIF (*.adi)|*.adi" };
            if (dlg.ShowDialog() != true) return;
            try { var n = _engine.ExportAdif(dlg.FileName); Notify(Loc.T($"File salvato: {n} registrazioni.", $"File saved: {n} recordings.")); }
            catch (Exception ex) { Notify(ex.Message); }
        }

        private void ExportCsv()
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "passaggi_satelliti_" + DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv", Filter = "CSV (*.csv)|*.csv" };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("Satellite;NORAD;Inizio (locale);Inizio (UTC);Fine (UTC);Durata (min);Elevazione max (gradi);Azimut inizio (gradi);Azimut fine (gradi);Stato");
                foreach (var p in _engine.Passes)
                {
                    var inv = CultureInfo.InvariantCulture;
                    sb.Append(p.Target.Name.Split(" · ")[0]).Append(';').Append(p.Target.Norad).Append(';')
                      .Append(p.StartLocal.ToString("yyyy-MM-dd HH:mm:ss", inv)).Append(';').Append(p.StartUtc.ToString("yyyy-MM-dd HH:mm:ss", inv)).Append(';')
                      .Append(p.EndUtc.ToString("yyyy-MM-dd HH:mm:ss", inv)).Append(';').Append(p.Duration.TotalMinutes.ToString("0.0", inv)).Append(';')
                      .Append(p.MaxElevationDeg.ToString("0", inv)).Append(';').Append(p.StartAzimuthDeg.ToString("0", inv)).Append(';').Append(p.EndAzimuthDeg.ToString("0", inv)).Append(';')
                      .AppendLine(p.State);
                }
                File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
                Notify(Loc.T("File salvato.", "File saved."));
            }
            catch (Exception ex) { Notify(ex.Message); }
        }

        /// <summary>SatDump is not part of the installer. Any action that needs it comes here first: if it is missing the user is asked once, and it is downloaded and installed on the spot.</summary>
        private async Task<bool> EnsureSatDumpAsync(string? pipeline = null)
        {
            if (SatelliteEngine.SatDumpInstalled || SatPipelines.IsNative(pipeline)) return true;
            if (_downloading) return false;
            var yes = AppMessageBox.Show(Application.Current?.MainWindow,
                Loc.T("Per questa funzione serve SatDump, un programma libero che non è incluso nell'installatore.\n\nLo scarico e lo installo adesso? Sono circa 48 MB (150 MB installato) e si fa una volta sola: poi riprendo da dove eri.",
                      "This function needs SatDump, a free program that is not part of the installer.\n\nDownload and install it now? It is about 48 MB (150 MB installed), done only once: then I carry on from where you were."),
                "SatDump", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            if (!yes) return false;
            await DownloadAsync();
            return SatelliteEngine.SatDumpInstalled;
        }

        private async Task OpenSatDumpAsync()
        {
            if (!await EnsureSatDumpAsync()) return;
            if (!_engine.OpenInSatDump())
                AppMessageBox.Show(Application.Current?.MainWindow, Loc.T("Non riesco ad aprire SatDump.", "Cannot open SatDump."), "SatDump", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private async Task DownloadAsync()
        {
            Downloading = true; DownloadProgress = 0;
            try { await _engine.DownloadSatDumpAsync(new Progress<double>(v => DownloadProgress = v)); }
            catch (Exception ex) { AppMessageBox.Show(Application.Current?.MainWindow, string.Format(CultureInfo.InvariantCulture, Res.Strings.Sat_DownloadError, ex.Message), "SatDump", MessageBoxButton.OK, MessageBoxImage.Warning); }
            Downloading = false;
            LoadPipelines();
            OnStatusChanged();
        }

        private async Task RecordNowAsync()
        {
            // the selected pass, else the pass in progress, else the next one: recording starts now and runs to its end
            var pass = (_selectedPass?.Pass) ?? _engine.Passes.FirstOrDefault(p => p.EndUtc > DateTime.UtcNow);
            // a satellite with no SatDump pipeline is recorded as raw IQ and decoded natively: it does not need SatDump
            if (pass != null && pass.Target.ModeIds.Length > 0 && !pass.Target.ModeIds.All(m => m == "noaa_apt" || m == "lrpt72" || m == "lrpt80" || m == "noaa_hrpt" || m == "meteor_hrpt" || m == "goes_hrit" || m == "elektro_lrit" || m == "elektro_hrit" || m == "gk2a_lrit" || m == "fy4a_lrit" || m == "fy4b_lrit" || m == "fy4a_hrit" || m == "metop_ahrpt" || m == "fy3c_ahrpt" || m == "orbcomm" || m == "iridium" || m == "stdc" || m == "aero105" || m == "aero6" || m == "aero12") && !await EnsureSatDumpAsync()) return;
            if (pass == null)
            {
                AppLog.Write("Satellite", Loc.T("Pulsante Registra: nessun passaggio disponibile (scegli un satellite seguito e aggiorna i passaggi, oppure imposta il locatore).", "Record button: no pass available (pick a followed satellite and refresh the passes, or set the locator)."));
                return;
            }
            AppLog.Write("Satellite", Loc.T($"Pulsante Registra: {pass.Target.Name}, inizio {pass.StartUtc:HH:mm} UTC, fine {pass.EndUtc:HH:mm} UTC.", $"Record button: {pass.Target.Name}, start {pass.StartUtc:HH:mm} UTC, end {pass.EndUtc:HH:mm} UTC."));
            await _engine.RecordPassAsync(pass);
        }

        private async Task VerifyFreqAsync(SatTargetItem it)
        {
            AppLog.Write("Satellite", Loc.T($"Pulsante Verifica: {it.Target.Name}.", $"Check button: {it.Target.Name}."));
            await _engine.VerifyFrequencyAsync(it.Target, 10);
        }

        private async Task CaptureAsync(SatTargetItem it)
        {
            if (!it.Target.ModeIds.All(m => SatPipelines.IsNative(SatCatalog.Mode(m)?.Pipeline)) && !await EnsureSatDumpAsync()) return;
            AppLog.Write("Satellite", Loc.T($"Pulsante Cattura: {it.Target.Name}" + (_continuousCapture ? ", in continuo." : $", {_settings.GeoMinutes} min."), $"Capture button: {it.Target.Name}" + (_continuousCapture ? ", continuous." : $", {_settings.GeoMinutes} min.")));
            if (_continuousCapture) await _engine.CaptureContinuousAsync(it.Target, _settings.GeoMinutes);
            else await _engine.CaptureAsync(it.Target, _settings.GeoMinutes);
        }

        private async Task FreeCaptureAsync()
        {
            if (_freePipeline == null) return;
            if (!await EnsureSatDumpAsync(_freePipeline.Id)) return;
            if (!double.TryParse(_freeFreqText.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) || f < SDRCrew.Web.Services.Soapy.SourceLimits.For(_selectedDevice?.Index ?? _settings.DeviceIndex).MinFreqMHz || f > SatCatalog.MaxFreqMHz)
            { AppMessageBox.Show(Application.Current?.MainWindow, Loc.T($"Frequenza non valida: {SatCatalog.SourceName} copre circa {SDRCrew.Web.Services.Soapy.SourceLimits.For(_selectedDevice?.Index ?? _settings.DeviceIndex).MinFreqMHz:0.###}-{SatCatalog.MaxFreqMHz:0.###} MHz.", $"Invalid frequency: {SatCatalog.SourceName} covers about {SDRCrew.Web.Services.Soapy.SourceLimits.For(_selectedDevice?.Index ?? _settings.DeviceIndex).MinFreqMHz:0.###}-{SatCatalog.MaxFreqMHz:0.###} MHz."), "SatDump", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!int.TryParse(_freeRateText.Trim(), out var rate) || rate < 225_000 || rate > SatCatalog.MaxSampleRate)
            { AppMessageBox.Show(Application.Current?.MainWindow, Loc.T($"Campionamento non valido (225000-{SatCatalog.MaxSampleRate} S/s per {SatCatalog.SourceName}).", $"Invalid sample rate (225000-{SatCatalog.MaxSampleRate} S/s for {SatCatalog.SourceName})."), "SatDump", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!int.TryParse(_freeMinutesText.Trim(), out var min) || min < 1) min = 10;
            AppLog.Write("Satellite", Loc.T($"Cattura libera: {_freePipeline.Name}, {f:0.###} MHz, {rate} S/s, {min} min" + (_continuousCapture ? ", in continuo." : "."), $"Free capture: {_freePipeline.Name}, {f:0.###} MHz, {rate} S/s, {min} min" + (_continuousCapture ? ", continuous." : ".")));
            if (_continuousCapture) await _engine.CaptureFreeContinuousAsync(_freePipeline, f, rate, min, _freeExtra);
            else await _engine.CaptureFreeAsync(_freePipeline, f, rate, Math.Min(min, 240), _freeExtra);
        }

        private void Browse()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = Loc.T("Registrazioni e dati|*.cu8;*.cs8;*.cs16;*.cf32;*.wav;*.ziq;*.s8;*.raw;*.bin;*.cadu;*.soft;*.frm;*.tip;*.tif;*.raw16;*.nc;*.hdf;*.h5;*.nat;*.bz2;*.dat|Tutti i file|*.*", "Recordings and data|*.cu8;*.cs8;*.cs16;*.cf32;*.wav;*.ziq;*.s8;*.raw;*.bin;*.cadu;*.soft;*.frm;*.tip;*.tif;*.raw16;*.nc;*.hdf;*.h5;*.nat;*.bz2;*.dat|All files|*.*"),
            };
            if (dlg.ShowDialog() != true) return;
            FilePath = dlg.FileName;
            // guess the format from the extension
            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            FileFormat = ext switch { ".cu8" => "cu8", ".cs8" or ".s8" => "cs8", ".cs16" => "cs16", ".cf32" => "cf32", ".ziq" => "ziq", ".wav" => "wav16", ".cadu" or ".frm" or ".tip" or ".nc" or ".hdf" or ".h5" or ".nat" or ".bz2" => "cadu", ".raw16" => "raw16", _ => _fileFormat };
        }

        private async Task ProcessFileAsync()
        {
            if (_filePipeline == null) return;
            if (_fileFormat is not ("cadu" or "raw16") && !await EnsureSatDumpAsync(_filePipeline.Id)) return;
            var extra = new StringBuilder();
            if (_fileLevel == "baseband")
            {
                if (_fileDcBlock) extra.Append("--dc_block ");
                if (_fileIqSwap) extra.Append("--iq_swap ");
                if (int.TryParse(_fileShiftText.Trim(), out var sh) && sh != 0) extra.Append("--freq_shift ").Append(sh).Append(' ');
            }
            extra.Append(_fileExtra);
            int.TryParse(_fileRateText.Trim(), out var rate);
            await _engine.ProcessFileAsync(_filePipeline, _fileLevel, _filePath, rate > 0 ? rate : 288_000, _fileFormat, extra.ToString().Trim());
            ReloadRecordings();
        }

        private async Task RedecodeAsync()
        {
            if (_selectedRecording == null || _redecodePipeline == null) return;
            var rec = _selectedRecording.Recording;
            await _engine.RedecodeAsync(rec, _redecodePipeline, "--dc_block");
            ReloadRecordings();
        }

        private void DeleteRecording()
        {
            if (_selectedRecording == null) return;
            if (AppMessageBox.Show(Application.Current?.MainWindow, Loc.T("Eliminare questa registrazione e le sue immagini?", "Delete this recording and its images?"), "SatDump", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            SatelliteEngine.DeleteRecording(_selectedRecording.Recording);
            ReloadRecordings();
        }

        private void SaveImage()
        {
            if (_selectedImage == null || !File.Exists(_selectedImage.Path)) return;
            var ext = Path.GetExtension(_selectedImage.Path);
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = Path.GetFileName(_selectedImage.Path), Filter = $"*{ext}|*{ext}" };
            if (dlg.ShowDialog() != true) return;
            try { File.Copy(_selectedImage.Path, dlg.FileName, true); } catch (Exception ex) { Log = (_log.Length > 0 ? _log + "\n" : "") + ex.Message; }
        }

        private void OpenFolder()
        {
            if (_selectedRecording == null) return;
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_selectedRecording.Recording.Folder}\"") { UseShellExecute = true }); } catch { }
        }

        private void ReloadRecordings()
        {
            _dispatcher.Invoke(() =>
            {
                var keep = _selectedRecording?.Recording.Folder;
                Recordings.Clear();
                foreach (var r in SatelliteEngine.LoadRecordings()) Recordings.Add(new SatRecordingItem(r));
                OnPropertyChanged(nameof(NoRecordings));
                if (keep != null) SelectedRecording = Recordings.FirstOrDefault(r => r.Recording.Folder == keep);
            });
        }

        private int _tickCount;
        private void Tick()
        {
            OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(RotatorInfo));
            Ham?.Tick();
            if (_engine.IsRecording || _engine.IsDecoding) { OnPropertyChanged(nameof(IsLiveDecode)); OnPropertyChanged(nameof(LockLabel)); OnPropertyChanged(nameof(LockKey)); OnPropertyChanged(nameof(IsLive)); OnPropertyChanged(nameof(IsDecoding)); OnPropertyChanged(nameof(PassProgress)); OnPropertyChanged(nameof(IqLevel)); OnPropertyChanged(nameof(ShowIqLevel)); }
            if (_tickCount++ % 2 == 0) UpdatePositions();
            foreach (var p in Passes) p.Refresh();
            OnPropertyChanged(nameof(NextPassCountdown)); OnPropertyChanged(nameof(HasNextPass));
        }

        private SatPassItem? NextPassItem => Passes.Where(p => p.Pass.EndUtc > DateTime.UtcNow).OrderBy(p => p.Pass.StartUtc).FirstOrDefault();
        public bool HasNextPass => NextPassItem != null;
        /// <summary>"Next: METEOR-M2 3 in 2:05:33 (max 50°)", or while a pass is on, how long it still lasts.</summary>
        public string NextPassCountdown
        {
            get
            {
                if (NextPassItem is not { } n) return "";
                var now = DateTime.UtcNow;
                if (n.Pass.StartUtc <= now) return Loc.T($"{n.Name}: passaggio in corso, finisce fra {SatPassItem.CountdownOf(n.Pass.EndUtc - now)}", $"{n.Name}: pass in progress, ends in {SatPassItem.CountdownOf(n.Pass.EndUtc - now)}");
                return Loc.T($"Prossimo: {n.Name} fra {SatPassItem.CountdownOf(n.Pass.StartUtc - now)} (max {n.ElevationText})", $"Next: {n.Name} in {SatPassItem.CountdownOf(n.Pass.StartUtc - now)} (max {n.ElevationText})");
            }
        }

        private void OnStatusChanged()
        {
            OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(IsLive)); OnPropertyChanged(nameof(IsRecording)); OnPropertyChanged(nameof(ShowIqLevel));
            OnPropertyChanged(nameof(IsLiveDecode)); OnPropertyChanged(nameof(LockLabel)); OnPropertyChanged(nameof(LockKey)); OnPropertyChanged(nameof(WaterfallIdle));
            OnPropertyChanged(nameof(AutoRecord)); OnPropertyChanged(nameof(SatDumpInstalled)); OnPropertyChanged(nameof(NeedsSatDump)); OnPropertyChanged(nameof(NeedsDownloadButton));
            OnPropertyChanged(nameof(TleInfo)); OnPropertyChanged(nameof(RadioInfo));
            CommandManager.InvalidateRequerySuggested();
            if (!_engine.IsRecording) _ = LoadDevicesAsync();
        }

        private async Task LoadDevicesAsync()
        {
            var busy = _manager.GetAssignments().Keys.ToHashSet();
            busy.UnionWith(RtlTcpHub.Instance.HeldDevices);
            var list = await _enumerator.EnumerateAsync(busy);
            _dispatcher.Invoke(() =>
            {
                Devices.Clear();
                foreach (var d in list) Devices.Add(d);
                _selectedDevice = DevicePicker.Pick(Devices, _settings.DeviceIndex);
                // The list now shows another dongle than the saved index (e.g. the second dongle was unplugged): the engine reads the
                // saved index, so without this the tab shows a dongle that exists while the recording asks for one that does not.
                if (_selectedDevice != null && _selectedDevice.Index != _settings.DeviceIndex) { _settings.DeviceIndex = _selectedDevice.Index; Save(); }
                OnPropertyChanged(nameof(SelectedDevice));
                ApplySourceLimits();
            });
        }
    }
}
