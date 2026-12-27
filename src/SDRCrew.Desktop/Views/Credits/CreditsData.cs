using System.Collections.Generic;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Views.Credits
{
    /// <summary>One piece of other people's work that SDRCrew uses: what it does for us, under which licence, and where it lives.</summary>
    public sealed record CreditItem(string Name, string RoleIt, string RoleEn, string Licence, string Url)
    {
        public string Role => Loc.T(RoleIt, RoleEn);
    }

    public sealed record CreditGroup(string TitleIt, string TitleEn, IReadOnlyList<CreditItem> Items)
    {
        public string Title => Loc.T(TitleIt, TitleEn);
    }

    /// <summary>The list shown in the Credits tab. Keep it in step with src/BundledTools.props and the NuGet packages when something is added.</summary>
    public static class CreditsData
    {
        public static readonly IReadOnlyList<CreditGroup> Groups = new[]
        {
            new CreditGroup("Ricevitori e driver", "Receivers and drivers", new CreditItem[]
            {
                new("RTL-SDR Blog drivers (librtlsdr, rtl_tcp, rtl_fm, rtl_adsb)", "Driver e programmi per le chiavette RTL-SDR", "Drivers and tools for RTL-SDR dongles", "GPL-2.0", "https://github.com/rtlsdrblog/rtl-sdr-blog"),
                new("Osmocom rtl-sdr", "Il progetto originale da cui derivano i driver RTL-SDR", "The original project the RTL-SDR drivers come from", "GPL-2.0", "https://osmocom.org/projects/rtl-sdr"),
                new("SoapySDR e PothosSDR", "Livello comune per Airspy e HackRF", "Common layer for Airspy and HackRF", "Boost", "https://github.com/pothosware/SoapySDR"),
                new("Airspy (airspy, airspyhf)", "Librerie per i ricevitori Airspy", "Libraries for Airspy receivers", "BSD", "https://github.com/airspy"),
                new("HackRF (libhackrf)", "Libreria per il HackRF One", "Library for the HackRF One", "BSD / GPL-2.0", "https://github.com/greatscottgadgets/hackrf"),
                new("SDRplay API", "Interfaccia per i ricevitori SDRplay", "Interface for SDRplay receivers", "SDRplay Ltd", "https://www.sdrplay.com/api/"),
                new("RSPTCPServer (SDRplay)", "Tabelle del guadagno degli RSP (GPL-3)", "RSP gain tables (GPL-3)", "SDRplay Ltd, F4FHH Nicolas", "https://github.com/SDRplay/RSPTCPServer"),
                new("libperseus-sdr (Microtelecom)", "Libreria aperta per il ricevitore Perseus", "Open library for the Perseus receiver", "LGPL-2.1+", "https://github.com/Microtelecom/libperseus-sdr"),
                new("libusb", "Comunicazione USB con i ricevitori", "USB communication with the receivers", "LGPL-2.1", "https://libusb.info"),
            }),
            new CreditGroup("Decodifica dei segnali", "Signal decoders", new CreditItem[]
            {
                new("welle.io", "DAB: identificazione del trasmettitore (TII), portata in C#; autore della parte usata: Matthias P. Braendli", "DAB: transmitter identification (TII), ported to C#; author of the part used: Matthias P. Braendli", "GPL-2.0+", "https://github.com/AlbrechtL/welle.io"),
                new("AbracaDABra", "DAB: titolo e artista (DL Plus), carosello MOT e guida programmi (loghi delle stazioni), seguendo il suo codice; autore: Petr Kopecký", "DAB: title and artist (DL Plus), MOT carousel and programme information (station logos), following its code; author: Petr Kopecký", "MIT", "https://github.com/KejPi/AbracaDABra"),
                new("rtl_433", "Sensori e telecomandi a 433/868 MHz (rilevatore di impulsi, slicer e decoder di oltre 300 modelli, portati in C# nel \"decoder nativo\": Oregon Scientific, Fine Offset, LaCrosse, Bresser, Hideki, Ambient Weather, Nexus, Prologue, TFA, Oil...; autori: Benjamin Larsson, Christian W. Zuckschwerdt, Tommy Vestermark e molti altri)", "433/868 MHz sensors and remotes (pulse detector, slicers and decoders for more than 300 models, ported to C# in the \"native decoder\": Oregon Scientific, Fine Offset, LaCrosse, Bresser, Hideki, Ambient Weather, Nexus, Prologue, TFA, Oil...; authors: Benjamin Larsson, Christian W. Zuckschwerdt, Tommy Vestermark and many others)", "GPL-2.0 o successive", "https://github.com/merbanan/rtl_433"),
                new("DSD-neo", "Ricezione DMR, D-STAR, P25, NXDN, YSF, M17, dPMR e decodificatori P25 fase 2, EDACS, ProVoice, X2-TDMA e messaggi dati DMR portati in C# (voce digitale nativa); autori: arancormonk, DSD Author, lwvmobile, SP5WWP", "DMR, D-STAR, P25, NXDN, YSF, M17 and dPMR reception; P25 phase 2, EDACS, ProVoice, X2-TDMA and DMR data decoders ported to C# (native digital voice); authors: arancormonk, DSD Author, lwvmobile, SP5WWP", "GPL-3.0 o successive / ISC", "https://github.com/arancormonk/dsd-neo"),
                new("mbelib", "Algoritmi dei vocoder AMBE e IMBE, portati in C# (voce digitale nativa: DMR, P25, NXDN, YSF, D-STAR)", "AMBE and IMBE vocoder algorithms, ported to C# (native digital voice: DMR, P25, NXDN, YSF, D-STAR)", "ISC", "https://github.com/szechyjs/mbelib"),
                new("Codec 2", "Vocoder di M17, decodifica portata in C#", "M17 vocoder, decoder ported to C#", "LGPL-2.1", "https://github.com/drowe67/codec2"),
                new("M17 Project", "Specifica del protocollo M17 e registrazioni di riferimento", "M17 protocol specification and reference recordings", "GFDL-1.3", "https://m17project.org"),
                new("GopherTrunk", "Registrazioni di prova e vettori di verifica per la voce digitale", "Test recordings and check vectors for digital voice", "Apache-2.0", "https://github.com/MattCheramie/GopherTrunk"),
                new("libacars", "Tabelle e formati dei messaggi FANS-1/A (ADS-C, CPDLC) e ATN usati come descrizione", "Message tables and formats of FANS-1/A (ADS-C, CPDLC) and ATN, used as the description", "MIT", "https://github.com/szpajder/libacars"),
                new("fldigi", "QPSK, PSK-R, 8PSK, OFDM (KL4YFD), MT63, Throb, THOR, DominoEX, MFSK, Olivia/Contestia, IFKP, FSQ e SCAMP sono ora codice nostro, portato dai suoi ricevitori", "QPSK, PSK-R, 8PSK, OFDM (KL4YFD), MT63, Throb, THOR, DominoEX, MFSK, Olivia/Contestia, IFKP, FSQ and SCAMP are now our own code, ported from its receivers", "GPL-3.0", "https://www.w1hkj.com"),
                new("Pawel Jalocha SP9VRC (MT63)", "Il modem MT63 (64 portanti, Walsh + interleaver), portato in C# da quello incluso in fldigi", "The MT63 modem (64 carriers, Walsh + interleaver), ported to C# from the one carried in fldigi", "GPL-3.0", "https://www.w1hkj.com"),
                new("Daniel Marks KW4TI (SCAMP)", "Il modo SCAMP (protocollo e ricevitore in fldigi), portato in C#", "The SCAMP mode (protocol and receiver in fldigi), ported to C#", "zlib / GPL-3.0", "https://github.com/profdc9/RFBitBanger"),
                new("Pawel Jalocha SP9VRC (libreria MFSK/Olivia)", "Da qui viene il ricevitore e il codice di Olivia e Contestia, portati in C#", "Source of the Olivia and Contestia receiver and code, ported to C#", "GPL-3.0", "https://www.w1hkj.com"),
                new("Nico Palermo IV3NWV (qracodes)", "Il codice QRA e il metodo del Q65, portati in C#", "The QRA code and the method of Q65, ported to C#", "GPL-3.0 o successive", "https://github.com/saitohirga/WSJT-X"),
                new("lq_lib (Luis Quesada, HB9IPH)", "Modi LQ8, LQ4, LQ2 e LQ16: protocollo e formato dei messaggi", "LQ8, LQ4, LQ2 and LQ16 modes: protocol and message format", "MIT", "https://github.com/lquesada/lq_lib"),
                new("ft8_lib (Karlis Goba, YL3JG)", "Base del decodificatore FT8/FT4 nativo", "Basis of the native FT8/FT4 decoder", "MIT", "https://github.com/kgoba/ft8_lib"),
                new("WSJT-Z (jt9)", "Programma di riferimento dei modi WSJT: FT8, FT4, FT2, JT65, MSK144, Q65, WSPR e JS8 sono ora tutti decodificati da codice nostro (il programma resta solo come ripiego)", "Reference program for the WSJT modes: FT8, FT4, FT2, JT65, MSK144, Q65, WSPR and JS8 are now all decoded by our own code (the program stays only as a fallback)", "GPL-3.0", "https://github.com/sq9fve/wsjt-z"),
                new("WSJT-X (Joe Taylor K1JT e collaboratori)", "Il programma da cui nascono i modi WSJT", "The program the WSJT modes come from", "GPL-3.0", "https://wsjt.sourceforge.io"),
                new("JS8Call-improved", "Formato dei messaggi JS8 e dizionario JSC (il decodificatore è nostro)", "JS8 message format and JSC dictionary (the decoder is our own)", "GPL-3.0", "https://github.com/JS8Call-improved/JS8Call-improved"),
                new("Dream 2.2", "Tabelle e struttura del ricevitore DRM nativo (Digital Radio Mondiale)", "Tables and structure of the native DRM (Digital Radio Mondiale) receiver", "GPL-2.0+", "https://sourceforge.net/projects/drm/"),
                new("FAAD2", "Decodifica audio AAC per il DRM", "AAC audio decoding for DRM", "GPL-2.0", "https://github.com/knik0/faad2"),
                new("tetra-rtlsdr (CEMAXECUTER)", "Demodulatore TETRA", "TETRA demodulator", "GPL-3.0", "https://github.com/alphafox02/tetra-rtlsdr"),
                new("osmo-tetra-sq5bpf (SQ5BPF)", "Decodifica di rete e celle TETRA", "TETRA network and cell decoding", "GPL", "https://github.com/sq5bpf/osmo-tetra-sq5bpf-2"),
                new("liquid-dsp", "Elaborazione del segnale per TETRA", "Signal processing for TETRA", "MIT", "https://github.com/jgaeddert/liquid-dsp"),
                new("ETSI EN 300 395-2", "Codec vocale TETRA di riferimento", "TETRA reference speech codec", "ETSI", "https://www.etsi.org/deliver/etsi_en/300300_300399/30039502/"),
                new("LoraReceiverStandalone", "Riferimento di prova del demodulatore LoRa nativo (non incluso)", "Test reference of the native LoRa demodulator (not bundled)", "GPL-3.0 (dichiarata)", "https://github.com/Rosey-Computer-Science/RLT-SDR-LoRa-HAB-Uploader"),
                new("gr-lora_sdr", "Algoritmi LoRa descritti (articolo di Tapparel et al.) seguiti dal demodulatore nativo", "LoRa algorithms as published (Tapparel et al.) followed by the native demodulator", "GPL-3.0", "https://github.com/tapparelj/gr-lora_sdr"),
                new("rs1729/RS", "Radiosonde: descrizione dei formati (tutti i decoder sono nativi)", "Radiosondes: format descriptions (all decoders are native)", "GPL-3.0", "https://github.com/rs1729/RS"),
                new("TAOSW.DSC_Decoder", "Decodifica DSC marittima (GMDSS)", "Maritime DSC (GMDSS) decoding", "MIT", "https://github.com/alemassimo/TAOSW.DSC_Decoder"),
                new("SatDump", "Riferimento per formati e frequenze dei satelliti", "Reference for satellite formats and frequencies", "GPL-3.0", "https://www.satdump.org"),
                new("EUMETSAT Public Wavelet Transform Decompression Library", "Decompressione delle immagini HRIT di Elektro-L e Meteosat (porting in C#)", "Decompression of Elektro-L and Meteosat HRIT pictures (C# port)", "Apache-2.0", "https://gitlab.eumetsat.int/open-source/PublicDecompWT"),
            }),
            new CreditGroup("Intelligenza artificiale", "Artificial intelligence", new CreditItem[]
            {
                new("onnx-community (Whisper ONNX)", "Conversione del modello Whisper in formato ONNX a 8 bit (scaricata dall'app)", "8-bit ONNX conversion of the Whisper model (downloaded by the app)", "Apache-2.0", "https://huggingface.co/onnx-community/whisper-base"),
                new("OpenAI Whisper", "Il modello linguistico per la trascrizione della voce e i comandi vocali (eseguito dal nostro codice)", "The language model for speech transcription and voice commands (run by our own code)", "MIT", "https://github.com/openai/whisper"),
                new("RNNoise (Xiph.Org, Jean-Marc Valin)", "Riduzione del rumore con rete neurale", "Neural-network noise reduction", "BSD", "https://github.com/xiph/rnnoise"),
                new("DeepCW (e04)", "Decodifica neurale del CW", "Neural CW decoding", "MIT", "https://github.com/e04/deepcw-engine"),
                new("Real-ESRGAN (Xintao Wang et al.)", "Miglioramento delle immagini SSTV (modello scaricato a richiesta)", "SSTV picture enhancement (model downloaded on request)", "BSD-3-Clause", "https://github.com/xinntao/Real-ESRGAN"),
                new("LaMa (advimman; ONNX di Carve)", "Completamento delle righe rovinate delle immagini SSTV (modello scaricato a richiesta)", "Repainting damaged rows of SSTV pictures (model downloaded on request)", "Apache-2.0", "https://github.com/advimman/lama"),
                new("ONNX Runtime (Microsoft)", "Esecuzione dei modelli neurali", "Running the neural models", "MIT", "https://onnxruntime.ai"),
            }),
            new CreditGroup("Librerie e strumenti", "Libraries and tools", new CreditItem[]
            {
                new(".NET e WPF (Microsoft)", "La base del programma", "The foundation of the program", "MIT", "https://dotnet.microsoft.com"),
                new("ModernWpfUI (Kinnara)", "Aspetto moderno dell'interfaccia", "Modern look of the interface", "MIT", "https://github.com/Kinnara/ModernWpf"),
                new("NAudio (Mark Heath)", "Audio: riproduzione, registrazione e microfono", "Audio: playback, recording and microphone", "MIT", "https://github.com/naudio/NAudio"),
                new("Velopack", "Installazione e aggiornamenti automatici", "Installer and automatic updates", "MIT", "https://velopack.io"),
                new("One_Sgp4", "Calcolo delle orbite dei satelliti", "Satellite orbit calculation", "", "https://www.nuget.org/packages/One_Sgp4"),
                new("JAAD (Java AAC decoder)", "Tabelle Huffman AAC e base del decodificatore SBR / Parametric Stereo, portati in C# (il decodificatore AAC-LC e' nostro)", "AAC Huffman tables and the basis of the SBR / Parametric Stereo decoder, ported to C# (the AAC-LC decoder is our own)", "Dominio pubblico / Public domain", "https://github.com/DV8FromTheWorld/JAADec"),
                new("shine (encoder MP3)", "Base del codificatore MP3 nativo, portato in C#", "Basis of the native MP3 encoder, ported to C#", "LGPL-2.0", "https://github.com/toots/shine"),
                new("FFTW", "Trasformate di Fourier veloci", "Fast Fourier transforms", "GPL-2.0+", "https://www.fftw.org"),
                new("SQLite", "Lettura del database dei segnali", "Reading the signal database", "Dominio pubblico / Public domain", "https://www.sqlite.org"),
            }),
            new CreditGroup("Dati e servizi", "Data and services", new CreditItem[]
            {
                new("Signal Identification Wiki", "Archivio dei segnali radio e dei loro campioni", "Archive of radio signals and their samples", "", "https://www.sigidwiki.com"),
                new("Artemis-Database (AresValley)", "Il database del wiki, pronto da scaricare", "The wiki's database, ready to download", "", "https://github.com/AresValley/Artemis-Database"),
                new("DXSummit", "Spot del DX cluster", "DX cluster spots", "", "https://dxsummit.fi"),
                new("N0NBH (hamqsl.com)", "Dati solari e condizioni delle bande", "Solar data and band conditions", "", "https://www.hamqsl.com/solar.html"),
                new("NOAA SWPC", "Indice Kp e previsione", "Kp index and forecast", "", "https://www.swpc.noaa.gov"),
                new("WA7BNM Contest Calendar (Bruce Horn)", "Calendario dei contest", "Contest calendar", "", "https://www.contestcalendar.com"),
                new("NG3K ADXO (Bill Feidt)", "Calendario delle spedizioni DX", "Announced DX operations", "", "https://www.ng3k.com/Misc/adxo.html"),
                new("DX-World, ARRL, Amateur Radio Newsline, OnAllBands, SWLing Post, Mount Shortwave", "Notizie DX (titoli e link)", "DX news (headlines and links)", "", "https://www.dx-world.net"),
                new("eQSL.cc", "Invio delle eQSL", "eQSL sending", "", "https://www.eqsl.cc"),
                new("EiBi", "Programmi delle emittenti in onde corte", "Shortwave broadcast schedules", "", "http://www.eibispace.de"),
                new("Country Files (cty.dat, Jim Reisert AD1C)", "Paese di ogni nominativo", "Country of every callsign", "Free", "https://www.country-files.com"),
                new("Flagcdn", "Bandiere dei paesi", "Country flags", "Free", "https://flagcdn.com"),
                new("OpenStreetMap contributors", "Mappe", "Maps", "ODbL", "https://www.openstreetmap.org/copyright"),
                new("OpenTopoMap (SRTM)", "Mappe in rilievo", "Relief maps", "CC-BY-SA", "https://opentopomap.org"),
                new("EOX Sentinel-2 cloudless (Copernicus)", "Mappe satellitari", "Satellite maps", "CC BY 4.0", "https://s2maps.eu"),
                new("KiwiSDR (John Seamons, ZL4VO)", "Ricevitori remoti collegati via internet", "Remote receivers on the internet", "", "https://kiwisdr.com"),
                new("SondeHub", "Rete di tracciamento delle radiosonde", "Radiosonde tracking network", "", "https://sondehub.org"),
                new("CelesTrak e SatNOGS", "Elementi orbitali e archivio dei satelliti", "Orbital elements and satellite archive", "", "https://celestrak.org"),
                new("Foto dei satelliti (Wikimedia Commons, NASA, ESA, NOAA)", "Foto, modelli e illustrazioni nelle schede dei satelliti, ciascuna con autore e licenza sotto l'immagine (pubblico dominio, CC0, CC BY, CC BY-SA)", "Photos, models and illustrations in the satellite cards, each with author and licence under the image (public domain, CC0, CC BY, CC BY-SA)", "PD / CC0 / CC BY / CC BY-SA", "https://commons.wikimedia.org"),
                new("SatNOGS DB", "Frequenze dei satelliti radioamatoriali (downlink, uplink, modo)", "Amateur satellite frequencies (downlink, uplink, mode)", "CC BY-SA 4.0", "https://db.satnogs.org"),
                new("AMSAT", "Stato operativo dei satelliti radioamatoriali", "Operational status of amateur satellites", "", "https://www.amsat.org/status/"),
                new("ARISS (calendario e frequenze della ISS)", "Calendario pubblico dei collegamenti con le scuole e delle serie SSTV; frequenze della ISS", "Public calendar of school contacts and SSTV series; ISS frequencies", "", "https://www.ariss.org/"),
                new("AMSAT (programma ARISS)", "Programma e risultati degli eventi radio della ISS", "Schedule and outcomes of the ISS radio events", "", "https://www.amsat.org/"),
                new("NASA (foto della ISS)", "Foto della Stazione Spaziale nella scheda ISS, con credito; il programma non è affiliato alla NASA", "Photos of the Space Station in the ISS tab, credited; the program is not affiliated with NASA", "Public domain (US)", "https://images.nasa.gov/"),
                new("NASA, ESA, JAXA, CSA, Roscosmos (storia e moduli)", "Fonti dei dati su equipaggio, storia e moduli della ISS (elenco curato a mano e datato)", "Sources for the crew, history and modules of the ISS (hand-curated, dated list)", "", "https://www.nasa.gov/international-space-station/"),
            }),
        };
    }
}
