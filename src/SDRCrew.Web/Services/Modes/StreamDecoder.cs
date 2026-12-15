using System;
using System.Collections.Generic;
using System.Linq;

namespace SDRCrew.Web.Services.Modes
{
    /// <summary>
    /// A decoder for a continuous (not time-slotted) signal mode - RTTY, CW, PSK31, selcall tones... - fed with the 8 kHz
    /// mono audio of the SDR tab (the same USB-demodulated stream the speaker plays).
    /// </summary>
    public interface IStreamDecoder : IDisposable
    {
        /// <summary>Decoded characters, as they come (not necessarily whole lines).</summary>
        event Action<string>? Text;
        /// <summary>A short status line ("RTTY 45.45 Bd, shift 170 Hz"), raised when it changes.</summary>
        event Action<string>? Info;
        void Feed(ReadOnlySpan<short> pcm8k);
    }

    public sealed record ModeInfo(string Id, string Group, string Name, string DescriptionIt, string DescriptionEn, bool IsImage = false)
    {
        public string Description => Loc.T(DescriptionIt, DescriptionEn);
        public override string ToString() => Name;
    }

    public static class ModeCatalog
    {
        public const int InputRate = 8000;

        public static readonly IReadOnlyList<ModeInfo> All = BuildAll();

        private static List<ModeInfo> BuildAll()
        {
            var list = new List<ModeInfo>
        {
            // --- teleprinter / FSK
            new("rtty45", "FSK", "RTTY 45", "Telescrivente a 45,45 baud (radioamatori), spostamento rilevato da solo.", "Radioteletype at 45.45 baud (amateur), shift detected automatically."),
            new("rtty50", "FSK", "RTTY 50", "Telescrivente a 50 baud (servizi commerciali e meteo).", "Radioteletype at 50 baud (commercial and weather services)."),
            new("rtty75", "FSK", "RTTY 75", "Telescrivente a 75 baud.", "Radioteletype at 75 baud."),
            new("rtty100", "FSK", "RTTY 100", "Telescrivente a 100 baud.", "Radioteletype at 100 baud."),
            new("rtty110", "FSK", "RTTY 110", "Telescrivente a 110 baud.", "Radioteletype at 110 baud."),
            new("rtty150", "FSK", "RTTY 150", "Telescrivente a 150 baud.", "Radioteletype at 150 baud."),
            new("rtty200", "FSK", "RTTY 200", "Telescrivente a 200 baud.", "Radioteletype at 200 baud."),
            new("navtex", "FSK", "NAVTEX / SITOR-B", "Avvisi ai naviganti (NAVTEX 518 kHz), SITOR-B e AMTOR-FEC: 100 baud, spostamento 170 Hz.", "Navigational warnings (NAVTEX 518 kHz), SITOR-B and AMTOR-FEC: 100 baud, 170 Hz shift."),
            new("dsc", "FSK", "GMDSS DSC", "Chiamata selettiva digitale marittima (soccorso e chiamata) a 100 baud: 2187,5 / 4207,5 / 6312 / 8414,5 kHz e altre. Le chiamate sono tradotte (paese dell'MMSI, natura del pericolo, categoria) e quelle con posizione compaiono sulla mappa.", "Maritime digital selective calling (distress and calling) at 100 baud: 2187.5 / 4207.5 / 6312 / 8414.5 kHz and others. Calls are translated (MMSI country, nature of distress, category) and those with a position appear on the map."),
            new("amtorarq", "FSK", "AMTOR-A / SITOR-A (ARQ)", "AMTOR/SITOR in ARQ (le due stazioni si alternano): si legge la stazione che trasmette, 100 baud, spostamento 170-200 Hz.", "AMTOR/SITOR in ARQ (the two stations take turns): the sending station is read, 100 baud, 170-200 Hz shift."),
            // --- utility / "numbers" stations (protocols after Rivet by Ian Wraith, GPLv3, and Priyom.org)
            new("crowd36", "MFSK", "CROWD36", "Traffico diplomatico/spionistico russo: 34 toni a passo 40 Hz da 1410 Hz, 40 baud, alfabeto tipo Baudot. Aggancia i toni di sincronismo e legge il testo.", "Russian diplomatic/intelligence traffic: 34 tones 40 Hz apart from 1410 Hz, 40 baud, Baudot-like alphabet. Locks on the sync tones and reads the text."),
            new("xpa10", "MFSK", "XPA 10 baud", "Modo XPA a 10 baud (traffico russo): toni a passo 40 Hz da 520 a 1280 Hz, gruppi di cifre.", "XPA mode at 10 baud (Russian traffic): tones 40 Hz apart from 520 to 1280 Hz, groups of digits."),
            new("xpa20", "MFSK", "XPA 20 baud", "Modo XPA a 20 baud (traffico russo): stessi toni, il doppio piu' veloce.", "XPA mode at 20 baud (Russian traffic): same tones, twice as fast."),
            new("xpa2", "MFSK", "XPA2", "Modo XPA2 (7,8125 baud): toni a passo di 15 Hz da 978 a 1212 Hz, gruppi di cifre; riconosce il segnale invertito.", "XPA2 mode (7.8125 baud): tones about 15 Hz apart from 978 to 1212 Hz, groups of digits; detects an inverted signal."),
            new("cis3650", "FSK", "CIS 36-50", "Marina russa: 50 baud, spostamento 200 Hz. Mostra sincronismo, chiave di sessione e il testo cifrato in esadecimale.", "Russian navy: 50 baud, 200 Hz shift. Shows the sync, the session key and the encrypted text in hex."),
            new("f01", "FSK", "F01 (FSK 200/500)", "Traffico russo: 200 baud, spostamento 500 Hz, Baudot con soli numeri.", "Russian traffic: 200 baud, 500 Hz shift, Baudot with figures only."),
            new("f06", "FSK", "F06 (FSK 200/1000)", "Blocchi da 288 bit a 200 baud, spostamento 1000 Hz, con CRC: gruppi di cifre. Passa da solo a F06a se serve.", "288-bit blocks at 200 baud, 1000 Hz shift, with CRC: groups of digits. Switches to F06a by itself when needed."),
            new("f06a", "FSK", "F06a (testo ASCII)", "Come F06 ma i blocchi portano file: nome, dimensione e contenuto in ASCII (passa a binario se non e' testo).", "Like F06 but the blocks carry files: name, size and the content as ASCII (falls back to binary if it is not text)."),
            new("f06abin", "FSK", "F06a (binario)", "F06a con il contenuto dei file mostrato in esadecimale.", "F06a with the file contents shown in hex."),
            new("dscvhf", "FSK", "GMDSS DSC VHF (canale 70)", "Chiamata selettiva digitale marittima in VHF sul canale 70 (156,525 MHz, FM): 1200 baud, toni 1300 e 2100 Hz. Stesso formato del DSC in onde corte, con le stesse schede e la stessa mappa.", "Maritime digital selective calling on VHF channel 70 (156.525 MHz, FM): 1200 baud, 1300 and 2100 Hz tones. Same format as HF DSC, with the same cards and map."),
            new("ccir493", "FSK", "CCIR 493-4 (selettiva)", "Chiamata selettiva HF ITU-R M.493 a 100 baud: e' lo stesso formato del DSC marittimo, letto dal decodificatore DSC.", "HF selective calling ITU-R M.493 at 100 baud: the same format as maritime DSC, read by the DSC decoder."),
            new("fskraw50", "FSK", "FSK grezzo 50 baud", "Per studiare segnali FSK sconosciuti: mostra i bit (1 = tono alto) a 50 baud, spostamento rilevato da solo.", "To study unknown FSK signals: shows the bits (1 = high tone) at 50 baud, shift detected automatically."),
            new("fskraw75", "FSK", "FSK grezzo 75 baud", "Bit grezzi a 75 baud.", "Raw bits at 75 baud."),
            new("fskraw100", "FSK", "FSK grezzo 100 baud", "Bit grezzi a 100 baud.", "Raw bits at 100 baud."),
            new("fskraw150", "FSK", "FSK grezzo 150 baud", "Bit grezzi a 150 baud.", "Raw bits at 150 baud."),
            new("fskraw200", "FSK", "FSK grezzo 200 baud", "Bit grezzi a 200 baud.", "Raw bits at 200 baud."),
            new("fskraw300", "FSK", "FSK grezzo 300 baud", "Bit grezzi a 300 baud.", "Raw bits at 300 baud."),
            new("stanag4285", "PSK", "STANAG 4285", "Modem NATO a tono singolo (PSK 2400 baud su 1800 Hz, USB, banda 600-3000 Hz). Aggancia le trame, equalizza, riconosce BPSK/QPSK/8PSK e mostra i dati in esadecimale, o come testo quando il contenuto e' leggibile: riconosce da solo ITA2 5N1 e ASCII 7/8 bit (senza parita', pari, dispari), con bit in ordine diretto o inverso e polarita' normale o invertita, e ASCII a 8 bit senza start/stop. Gran parte del traffico e' cifrata: si legge soprattutto agganciamento, qualita' e traffico nullo. Il STANAG 4481 PSK (trasmissioni navali da terra a nave, 75-300 bit/s) e' lo stesso segnale con codice e interleaver della 4285: lo decodifica questo modo.", "NATO single-tone modem (PSK, 2400 baud on 1800 Hz, USB, 600-3000 Hz band). It locks on the frames, equalises, recognises BPSK/QPSK/8PSK and shows the data as hex, or as text when the content is readable: it detects ITA2 5N1 and 7/8-bit ASCII (no, even or odd parity), bits in either order and either polarity, and 8-bit ASCII without start/stop bits. Much of the traffic is encrypted: what you mostly see is lock, quality and null traffic. STANAG 4481 PSK (naval shore-to-ship broadcasts, 75-300 bit/s) is the same waveform with the 4285 code and interleaver: this mode decodes it."),
            new("mil110a", "PSK", "MIL-STD-188-110A", "Modem militare seriale a tono singolo (8PSK 2400 baud su 1800 Hz, USB, banda 600-3000 Hz). Cerca il preambolo, legge velocita' e interleaver (D1/D2), equalizza con i simboli noti, decodifica codice convoluzionale e interleaver (da 2400 a 150 bit/s; 4800 senza codice) e mostra i dati come testo quando e' leggibile o in esadecimale. Non ancora: 75 bit/s e voce digitale 2400. Si aggancia solo al preambolo, quindi va aperto prima dell'inizio della trasmissione.", "Serial single-tone military modem (8PSK, 2400 baud on 1800 Hz, USB, 600-3000 Hz band). It finds the preamble, reads rate and interleaver (D1/D2), equalises on the known symbols, decodes the convolutional code and interleaver (2400 to 150 bit/s; 4800 uncoded) and shows the data as text when readable, or as hex. Not yet: 75 bit/s and 2400 digital voice. It only locks on the preamble, so it has to be open before the transmission starts."),
            new("dgps", "FSK", "DGPS (radiofari marini)", "Correzioni differenziali GPS dai radiofari marini (283,5-325 kHz, MSK 50/100/200 bit/s, formato RTCM SC-104 v2 / ITU-R M.823). Si ascolta in SSB (USB) con una radio o con il campionamento diretto: il portante audio e la velocita' si cercano da soli. Mostra tipo di messaggio, stazione, Z-count e salute; per i tipi 1/9 le correzioni di ogni satellite, per il tipo 3 la posizione della stazione di riferimento, per il 7 l'elenco dei radiofari vicini, per il 16 il testo.", "GPS differential corrections from marine radiobeacons (283.5-325 kHz, MSK 50/100/200 bit/s, RTCM SC-104 v2 / ITU-R M.823 format). Listen in SSB (USB) with a radio or direct sampling: the audio carrier and the rate are found automatically. It shows message type, station, Z-count and health; for types 1/9 the corrections of every satellite, for type 3 the reference station position, for 7 the list of nearby beacons, for 16 the text."),
            new("mpt1327", "FSK", "MPT 1327 (trunking)", "Segnalazione dei sistemi radio trunked MPT 1327 (canale di controllo e traffico, FFSK 1200 bit/s su toni 1200/1800 Hz). Ascoltare l'audio di un ricevitore FM stretta (NBFM) sul canale di controllo. Riconosce codeword da 64 bit con controllo BCH, sincronismo SYNC/SYNT, e mostra l'identita' del sistema (SYS), gli inviti Aloha (ALH), le assegnazioni di canale (GTC: chi chiama chi, canale, fonia o dati), ACK, richieste e ahoy, MAINT, CLEAR, MOVE e BCAST, con le identita' come prefisso-ident. Le righe uguali di seguito sono raggruppate. Non decodifica i messaggi dati lunghi (JOB/TASK), che mostra in esadecimale.", "MPT 1327 trunked radio signalling (control and traffic channel, FFSK 1200 bit/s on 1200/1800 Hz tones). Listen to the audio of a narrow-FM receiver on the control channel. It recognises 64-bit codewords with BCH check and SYNC/SYNT synchronisation, and shows the system identity (SYS), Aloha invitations (ALH), channel allocations (GTC: who calls whom, channel, speech or data), ACK, requests and ahoys, MAINT, CLEAR, MOVE and BCAST, with identities as prefix-ident. Identical lines in a row are grouped. It does not decode long data messages (JOB/TASK), which it shows in hex."),
            new("mdc1200", "FSK", "MDC-1200 (ID radio Motorola)", "Segnalazione MDC-1200 delle radio Motorola e compatibili (FFSK 1200 bit/s, toni 1200/1800 Hz): l'ID dell'apparato che trasmette all'inizio o alla fine della pressione del PTT, e altri comandi. Ascoltare l'audio di un ricevitore FM stretta (NBFM) del canale di lavoro. Mostra operazione, argomento e ID a 4 cifre esadecimali (argomento 80 = ID all'inizio della trasmissione, 00 = alla fine). Legge i pacchetti da 7 byte con controllo CRC; i pacchetti estesi non sono letti.", "MDC-1200 signalling of Motorola and compatible radios (FFSK 1200 bit/s, 1200/1800 Hz tones): the ID of the transmitting unit at the start or end of a push-to-talk, and other commands. Listen to the narrow-FM (NBFM) audio of the working channel. It shows operation, argument and the 4-digit hex ID (argument 80 = ID at the start of the transmission, 00 = at the end). It reads the 7-byte packets with CRC check; extended packets are not read."),
            new("smartnet", "FSK", "Motorola SmartNet (canale di controllo) - sperimentale", "SPERIMENTALE. Canale di controllo Motorola Type II / SmartNet / SmartZone (FSK 3600 bit/s). Serve l'audio del discriminatore di un ricevitore FM stretta, non filtrato. Il formato non e' pubblicato: trama da 84 bit (sincronismo 0xAC + 76 bit codificati) ricavata da due registrazioni vere; una trama e' accettata solo se le sue 38 relazioni di codice tornano. Mostra indirizzo, flag gruppo/singolo e comando di ogni OSW; sotto 0x2F8 il comando e' il canale vocale (indicativo), gli altri valori sono mostrati cosi' come sono, senza interpretazione.", "EXPERIMENTAL. Motorola Type II / SmartNet / SmartZone control channel (FSK 3600 bit/s). It needs the unfiltered discriminator audio of a narrow-FM receiver. The format is not published: the 84-bit frame (0xAC sync + 76 coded bits) was worked out from two real recordings; a frame is accepted only if its 38 code relations hold. It shows address, group/single flag and command of every OSW; below 0x2F8 the command is the voice channel (indicative), the other values are shown as they are, without interpretation."),
            new("analyzer", "ANALYSIS", "Analisi del segnale", "Per i modi senza decoder libero (STANAG 4285, MIL-STD-110, PACTOR 2/3, CLOVER...): misura banda, toni e velocità di simbolo e dice a cosa assomiglia. Non decodifica.", "For modes with no free decoder (STANAG 4285, MIL-STD-110, PACTOR 2/3, CLOVER...): measures bandwidth, tones and symbol rate and says what it looks like. It does not decode."),
            new("ale", "FSK", "ALE (2G)", "Collegamenti automatici delle radio HF militari/civili (MIL-STD-188-141): 8 toni, 125 baud. Sintonizza la frequenza del canale in USB.", "Automatic Link Establishment of military/civil HF radios (MIL-STD-188-141): 8 tones, 125 baud. Tune the channel dial frequency in USB."),
            new("packet300", "FSK", "Packet HF 300", "Packet radio AX.25 sulle onde corte (300 baud, spostamento 200 Hz).", "HF packet radio, AX.25 (300 baud, 200 Hz shift)."),
            // --- phase shift keying
            new("bpsk31", "PSK", "BPSK31", "PSK31, il modo più diffuso tra i radioamatori (31,25 baud).", "PSK31, the most popular amateur keyboard mode (31.25 baud)."),
            new("bpsk63", "PSK", "BPSK63", "PSK a 62,5 baud.", "PSK at 62.5 baud."),
            new("bpsk125", "PSK", "BPSK125", "PSK a 125 baud.", "PSK at 125 baud."),
            new("bpsk250", "PSK", "BPSK250", "PSK a 250 baud.", "PSK at 250 baud."),
            // --- pictures
            new("fax576", "IMAGE", "WEFAX 576", "Fax meteo HF (120 righe al minuto, IOC 576): sintonizza 1,9 kHz sotto la frequenza della portante, in USB.", "HF weather fax (120 lines per minute, IOC 576): tune 1.9 kHz below the carrier frequency, USB.", true),
            new("fax288", "IMAGE", "WEFAX 288", "Fax meteo HF a risoluzione ridotta (IOC 288): sintonizza 1,9 kHz sotto la portante, in USB.", "HF weather fax at reduced resolution (IOC 288): tune 1.9 kHz below the carrier, USB.", true),
            new("ascii45", "FSK", "ASCII 45", "Testo ASCII asincrono a 45,45 baud (7 bit).", "Asynchronous ASCII text at 45.45 baud (7 bits)."),
            new("ascii50", "FSK", "ASCII 50", "Testo ASCII asincrono a 50 baud.", "Asynchronous ASCII text at 50 baud."),
            new("ascii75", "FSK", "ASCII 75", "Testo ASCII asincrono a 75 baud.", "Asynchronous ASCII text at 75 baud."),
            new("ascii110", "FSK", "ASCII 110", "Testo ASCII asincrono a 110 baud.", "Asynchronous ASCII text at 110 baud."),
            new("ascii150", "FSK", "ASCII 150", "Testo ASCII asincrono a 150 baud.", "Asynchronous ASCII text at 150 baud."),
            new("ascii200", "FSK", "ASCII 200", "Testo ASCII asincrono a 200 baud.", "Asynchronous ASCII text at 200 baud."),
            new("ascii300", "FSK", "ASCII 300", "Testo ASCII asincrono a 300 baud.", "Asynchronous ASCII text at 300 baud."),
            new("hell", "IMAGE", "Feld Hell", "Hellschreiber: il testo arriva come immagine (17,5 colonne al secondo); lo leggi da solo.", "Hellschreiber: the text arrives as a picture (17.5 columns per second); you read it yourself.", true),
            new("hellslow", "IMAGE", "Slow Hell", "Hellschreiber lento (2,19 colonne al secondo).", "Slow Hellschreiber (2.19 columns per second).", true),
            new("fskhell245", "IMAGE", "FSK Hell 245", "Hellschreiber in FSK a 245 baud (e il modo Hell80, provato su una registrazione vera).", "FSK Hellschreiber at 245 baud (also the Hell80 mode, tried on a real recording).", true),
            new("fskhell105", "IMAGE", "FSK / FM Hell 105", "Hellschreiber in FSK a 122,5 baud (FM Hell e FSK Hell 105): provato su due registrazioni vere.", "FSK Hellschreiber at 122.5 baud (FM Hell and FSK Hell 105): tried on two real recordings.", true),
            new("domino4", "MFSK", "DominoEX 4", "DominoEX 4 (3,9 baud): 18 toni, molto lento e robusto.", "DominoEX 4 (3.9 baud): 18 tones, very slow and robust."),
            new("domino5", "MFSK", "DominoEX 5", "DominoEX 5 (5,4 baud).", "DominoEX 5 (5.4 baud)."),
            new("domino8", "MFSK", "DominoEX 8", "DominoEX 8 (7,8 baud).", "DominoEX 8 (7.8 baud)."),
            new("domino11", "MFSK", "DominoEX 11", "DominoEX 11 (10,8 baud), il più usato.", "DominoEX 11 (10.8 baud), the most used."),
            new("domino16", "MFSK", "DominoEX 16", "DominoEX 16 (15,6 baud).", "DominoEX 16 (15.6 baud)."),
            new("domino22", "MFSK", "DominoEX 22", "DominoEX 22 (21,5 baud).", "DominoEX 22 (21.5 baud)."),
            // --- morse
            new("cw", "CW", "CW", "Codice Morse: trova da solo il tono e la velocità.", "Morse code: finds the tone and the speed by itself."),
            new("cwai", "CW", Loc.T("CW neurale", "Neural CW"), "Codice Morse letto da una rete neurale (DeepCW, licenza MIT): regge meglio rumore e battuta irregolare. Tono tra 400 e 1200 Hz, ritardo di qualche secondo.", "Morse code read by a neural network (DeepCW, MIT licence): copes better with noise and uneven keying. Tone between 400 and 1200 Hz, a few seconds of delay."),
            new("cwboth", "CW", Loc.T("CW classico + neurale", "CW classic + neural"), "Lo stesso segnale CW letto da due decodificatori: a sinistra il classico, a destra la rete neurale. Per confrontarli.", "The same CW signal read by two decoders: the classic one on the left, the neural network on the right. To compare them."),
            // --- selective calls, tones and FSK utility modes
            new("selcal", "SELCALL", "SELCAL (aerei)", "Chiamata selettiva degli aerei sulle frequenze HF (quattro lettere, due coppie di toni).", "Aircraft selective call on HF channels (four letters, two pairs of tones)."),
            new("dtmf", "SELCALL", "DTMF", "Toni delle tastiere telefoniche (0-9, A-D, *, #).", "Telephone keypad tones (0-9, A-D, *, #)."),
            new("dtmffast", "SELCALL", "DTMF veloce", "DTMF con toni brevi (20 ms e piu' lunghi) che il DTMF normale non legge; puo' perdere la prima cifra.", "DTMF with short tones (20 ms and up) that the normal DTMF decoder misses; it may lose the first digit."),
            new("zvei1", "SELCALL", "ZVEI 1", "Chiamata selettiva a cinque toni ZVEI 1.", "Five-tone selective call ZVEI 1."),
            new("zvei2", "SELCALL", "ZVEI 2", "Chiamata selettiva a cinque toni ZVEI 2.", "Five-tone selective call ZVEI 2."),
            new("zvei3", "SELCALL", "ZVEI 3", "Chiamata selettiva a cinque toni ZVEI 3.", "Five-tone selective call ZVEI 3."),
            new("dzvei", "SELCALL", "DZVEI", "Chiamata selettiva a cinque toni DZVEI.", "Five-tone selective call DZVEI."),
            new("pzvei", "SELCALL", "PZVEI", "Chiamata selettiva a cinque toni PZVEI.", "Five-tone selective call PZVEI."),
            new("ccir", "SELCALL", "CCIR", "Chiamata selettiva a cinque toni CCIR.", "Five-tone selective call CCIR."),
            new("eea", "SELCALL", "EEA", "Chiamata selettiva a cinque toni EEA.", "Five-tone selective call EEA."),
            new("eia", "SELCALL", "EIA", "Chiamata selettiva a cinque toni EIA.", "Five-tone selective call EIA."),
            // --- native sequential-tone systems (FiveToneDecoder)
            new("ccir2", "SELCALL", "CCIR-2 (CCIR-7)", "Chiamata selettiva a cinque toni CCIR-2 (detta anche CCIR-7): gli stessi toni del CCIR-1 ma 70 ms per tono.", "Five-tone selective call CCIR-2 (also called CCIR-7): the CCIR-1 tones at 70 ms per tone."),
            new("pccir", "SELCALL", "PCCIR", "Chiamata selettiva a cinque toni PCCIR (toni delle cifre come il CCIR-1; cambiano solo i toni di gruppo e di ripristino, che non si leggono).", "Five-tone selective call PCCIR (digit tones as CCIR-1; only the group and reset tones differ and are not read)."),
            new("pdzvei", "SELCALL", "PDZVEI", "Chiamata selettiva a cinque toni PDZVEI (toni delle cifre come il DZVEI; cambiano solo i toni di gruppo).", "Five-tone selective call PDZVEI (digit tones as DZVEI; only the group tones differ)."),
            new("euro", "SELCALL", "EURO", "Chiamata selettiva EURO (sistema europeo, 100 ms per tono, fino a sette toni).", "EURO selective call (European system, 100 ms per tone, up to seven tones)."),
            new("natel", "SELCALL", "NATEL", "Chiamata selettiva NATEL (rete svizzera, 70 ms per tono).", "NATEL selective call (Swiss network, 70 ms per tone)."),
            new("modat", "SELCALL", "MODAT", "Chiamata selettiva MODAT (Motorola, 40 ms per tono).", "MODAT selective call (Motorola, 40 ms per tone)."),
            new("ccitt", "SELCALL", "CCITT", "Chiamata selettiva CCITT a 15 toni (100 ms per tono).", "CCITT 15-tone selective call (100 ms per tone)."),
            new("vdew", "SELCALL", "VDEW", "Chiamata selettiva VDEW (aziende elettriche tedesche, 100 ms per tono).", "VDEW selective call (German electricity utilities, 100 ms per tone)."),
            new("reachhi", "SELCALL", "REACH HI", "Chiamata selettiva REACH, serie alta (radice undicesima di due, 40 ms per tono, cinque o sei toni).", "REACH selective call, high set (11th root of 2, 40 ms per tone, five or six tones)."),
            new("reachlo", "SELCALL", "REACH LO", "Chiamata selettiva REACH, serie bassa (radice undicesima di due, 40 ms per tono, cinque o sei toni).", "REACH selective call, low set (11th root of 2, 40 ms per tone, five or six tones)."),
            new("eas", "SELCALL", "NWR SAME / EAS", "Allarmi meteo e di emergenza americani (NOAA Weather Radio, EAS).", "US weather and emergency alerts (NOAA Weather Radio, EAS)."),
            new("ufsk1200", "FSK", "UFSK 1200", "Dati a 1200 baud (FSK universale).", "1200 baud data (universal FSK)."),
            new("fmssk", "FSK", "FMS-FSK", "Telegrammi dei servizi tedeschi di emergenza (FMS).", "German emergency-services telegrams (FMS)."),
            new("clipfsk", "FSK", "CLIP FSK", "Identificativo del chiamante telefonico (CLIP).", "Telephone caller identification (CLIP)."),
            };
            list.AddRange(FldigiDecoder.Modes.Select(m => new ModeInfo(m.Id, m.Group, m.Name, m.DescriptionIt, m.DescriptionEn)));
            return list;
        }

        public static ModeInfo? Find(string id) => All.FirstOrDefault(m => m.Id == id);

        public static IStreamDecoder? Create(string id) => id switch
        {
            "rtty45" => new RttyDecoder(45.45),
            "rtty50" => new RttyDecoder(50),
            "rtty75" => new RttyDecoder(75),
            "rtty100" => new RttyDecoder(100),
            "rtty110" => new RttyDecoder(110),
            "rtty150" => new RttyDecoder(150),
            "rtty200" => new RttyDecoder(200),
            "crowd36" => new Crowd36Decoder(),
            "xpa10" => new XpaDecoder(10),
            "xpa20" => new XpaDecoder(20),
            "xpa2" => new Xpa2Decoder(),
            "cis3650" => new Cis3650Decoder(),
            "f01" => new RttyDecoder(200, false, new[] { 500.0 }, true, "F01"),
            "f06" => new F06Decoder(false, true),
            "f06a" => new F06Decoder(true, true),
            "f06abin" => new F06Decoder(true, false),
            "ccir493" => new DscDecoder(),
            "fskraw50" => new RawFskDecoder(50),
            "fskraw75" => new RawFskDecoder(75),
            "fskraw100" => new RawFskDecoder(100),
            "fskraw150" => new RawFskDecoder(150),
            "fskraw200" => new RawFskDecoder(200),
            "fskraw300" => new RawFskDecoder(300),
            "stanag4285" => new Stanag4285Decoder(),
            "mil110a" => new Mil110aDecoder(),
            "dgps" => new DgpsDecoder(),
            "mpt1327" => new MptDecoder(),
            "mdc1200" => new MdcDecoder(),
            "smartnet" => new SmartNetDecoder(),
            "navtex" => new NavtexDecoder(),
            "dsc" => new DscDecoder(),
            "dscvhf" => new DscDecoder(true),
            "packet300" => new PacketDecoder(),
            "ale" => new AleDecoder(),
            "analyzer" => new SignalAnalyzer(),
            "amtorarq" => new AmtorArqDecoder(),
            "bpsk31" => new PskDecoder(31.25),
            "bpsk63" => new PskDecoder(62.5),
            "bpsk125" => new PskDecoder(125),
            "bpsk250" => new PskDecoder(250),
            // QPSK31-250: our own receiver (rate 1/2 K=5 code); QPSK500 still goes through fldigi
            "qpsk31" => new PskDecoder(31.25, true),
            "qpsk63" => new PskDecoder(62.5, true),
            "qpsk125" => new PskDecoder(125, true),
            "qpsk250" => new PskDecoder(250, true),
            // PSK63F, PSK125R, PSK250R (BPSK with FEC and interleaver): our own receiver
            "bpsk63f" => new PskDecoder(62.5, false, 0),
            "pskr125" => new PskDecoder(125, false, 40),
            "pskr250" => new PskDecoder(250, false, 80),
            "ifkp" => new IfkpDecoder(),
            "fsq" => new FsqDecoder(),
            "pskr500" => new PskDecoder(500, false, 160),
            "pskr1000" => new PskDecoder(1000, false, 160),
            "qpsk500" => new PskDecoder(500, true),
            "bpsk500" => new PskDecoder(500),
            "bpsk1000" => new PskDecoder(1000),
            "fax576" => new FaxDecoder(false),
            "fax288" => new FaxDecoder(true),
            "ascii45" => new RttyDecoder(45.45, true),
            "ascii50" => new RttyDecoder(50, true),
            "ascii75" => new RttyDecoder(75, true),
            "ascii110" => new RttyDecoder(110, true),
            "ascii150" => new RttyDecoder(150, true),
            "ascii200" => new RttyDecoder(200, true),
            "ascii300" => new RttyDecoder(300, true),
            "hell" => new HellDecoder(245, false),
            "hellslow" => new HellDecoder(30.625, false),
            "fskhell245" => new HellDecoder(245, true),
            "fskhell105" => new HellDecoder(122.5, true),
            "domino4" => new DominoDecoder("DominoEX 4", 8000.0 / 2048, 2 * 8000.0 / 2048),
            "domino5" => new DominoDecoder("DominoEX 5", 11025.0 / 2048, 2 * 11025.0 / 2048),
            "domino11" => new DominoDecoder("DominoEX 11", 11025.0 / 1024, 11025.0 / 1024),
            "cw" => new CwDecoder(),
            "cwai" => new CwNeuralDecoder(),
            "cwboth" => new CwBothDecoder(),
            "selcal" => new SelcalDecoder(),
            "dtmf" => new DtmfFastDecoder(),
            "dtmffast" => new DtmfFastDecoder(),
            "zvei1" => new FiveToneDecoder(FiveToneSystem.Zvei1),
            "zvei2" => new FiveToneDecoder(FiveToneSystem.Zvei2),
            "zvei3" => new FiveToneDecoder(FiveToneSystem.Zvei3),
            "dzvei" => new FiveToneDecoder(FiveToneSystem.Dzvei),
            "pzvei" => new FiveToneDecoder(FiveToneSystem.Pzvei),
            "ccir" => new FiveToneDecoder(FiveToneSystem.Ccir),
            "eea" => new FiveToneDecoder(FiveToneSystem.Eea),
            "eia" => new FiveToneDecoder(FiveToneSystem.Eia),
            "ccir2" => new FiveToneDecoder(FiveToneSystem.Ccir2),
            "pccir" => new FiveToneDecoder(FiveToneSystem.Pccir),
            "pdzvei" => new FiveToneDecoder(FiveToneSystem.Pdzvei),
            "euro" => new FiveToneDecoder(FiveToneSystem.Euro),
            "natel" => new FiveToneDecoder(FiveToneSystem.Natel),
            "modat" => new FiveToneDecoder(FiveToneSystem.Modat),
            "ccitt" => new FiveToneDecoder(FiveToneSystem.Ccitt),
            "vdew" => new FiveToneDecoder(FiveToneSystem.Vdew),
            "reachhi" => new FiveToneDecoder(FiveToneSystem.ReachHigh),
            "reachlo" => new FiveToneDecoder(FiveToneSystem.ReachLow),
            "eas" => new EasSameDecoder(),
            "ufsk1200" => new Ufsk1200Decoder(),
            "fmssk" => new FmsDecoder(),
            "clipfsk" => new ClipDecoder(),
            // MFSK 4-128: our own receiver (continuous text)
            _ when MfskParams.Find(id) is { } mp => new MfskDecoder(mp),
            // Olivia and Contestia: our own receiver as well
            _ when OliviaParams.Find(id) is { } op => new OliviaDecoder(op),
            // DominoEX 8-88 and THOR 4-22: fldigi's own receiver ported to C#
            _ when IfkParams.Find(id) is { } ip => new IfkDecoder(ip),
            // Throb and ThrobX: our own receiver
            _ when ThrobParams.Find(id) is { } tp => new ThrobDecoder(tp),
            // 8PSK125 ... 8PSK1200F and OFDM 500F/750F/2000F/2000: our own receiver, a port of fldigi's
            _ when Psk8Params.Find(id) is { } p8 => new Psk8Decoder(p8),
            // SCAMP (KW4TI): our own receiver, a port of the one in fldigi 4.2.x
            _ when ScampParams.Find(id) is { } sp => new ScampDecoder(sp),
            // MT63: our own receiver, a port of Pawel Jalocha's modem as carried in fldigi
            _ when Mt63Params.Find(id) is { } mp63 => new Mt63StreamDecoder(mp63),
            _ => null,
        };
    }

    /// <summary>Runs one <see cref="IStreamDecoder"/> at a time on the SDR tab's audio.</summary>
    public sealed class StreamDecoderEngine : IDisposable
    {
        private readonly object _lock = new();
        private IStreamDecoder? _decoder;
        private string? _id;
        private DecodedTextLog? _log, _log2;
        private short[] _buf = new short[4096];

        public event Action<string>? Text;
        public event Action<string>? Info;
        public event Action<string>? SecondText;
        public event Action<int>? ImageStarted;
        public event Action<byte[]>? LineDecoded;
        public event Action? ImageEnded;

        public bool IsRunning => _decoder != null;
        public string? ModeId => _id;

        public void Start(string id)
        {
            lock (_lock)
            {
                Stop_NoLock();
                var d = ModeCatalog.Create(id);
                if (d == null) return;
                var log = new DecodedTextLog(id);
                DecodedTextLog? log2 = null;
                _log = log;
                d.Text += t => { log.Write(t); Text?.Invoke(t); };
                d.Info += i => Info?.Invoke(i);
                if (d is IDualTextDecoder dual) { log2 = new DecodedTextLog(id, "_B"); _log2 = log2; dual.SecondText += t => { log2.Write(t); SecondText?.Invoke(t); }; }
                if (d is IImageDecoder img)
                {
                    img.ImageStarted += w => ImageStarted?.Invoke(w);
                    img.LineDecoded += l => LineDecoded?.Invoke(l);
                    img.ImageEnded += () => ImageEnded?.Invoke();
                }
                _decoder = d; _id = id;
            }
        }

        public void SetMode(string id)
        {
            if (_id == id) return;
            if (_decoder != null) Start(id);
            else _id = id;
        }

        public void Stop() { lock (_lock) Stop_NoLock(); }

        private void Stop_NoLock()
        {
            try { _decoder?.Dispose(); } catch { }
            _decoder = null;
            _log?.Dispose(); _log = null;
            _log2?.Dispose(); _log2 = null;
        }

        /// <summary>8 kHz, 16-bit, little-endian, mono PCM.</summary>
        public void Feed(ReadOnlySpan<byte> pcm)
        {
            lock (_lock)
            {
                if (_decoder == null || pcm.Length < 2) return;
                var n = pcm.Length / 2;
                if (_buf.Length < n) _buf = new short[n];
                for (var i = 0; i < n; i++) _buf[i] = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));
                _decoder.Feed(_buf.AsSpan(0, n));
            }
        }

        public void Dispose() => Stop();
    }
}

