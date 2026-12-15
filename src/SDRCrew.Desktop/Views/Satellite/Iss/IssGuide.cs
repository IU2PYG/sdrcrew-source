using System.Collections.Generic;
using SDRCrew.Web;

namespace SDRCrew.Desktop.Views.Satellite.Iss
{
    public sealed record IssGuideSection(string Title, IReadOnlyList<string> Paragraphs) { public string Text => string.Join("\n\n", Paragraphs); }
    public sealed record IssProcedure(string Title, IReadOnlyList<string> Steps, string ButtonText, double Mhz) { public string Text => string.Join("\n", Steps); }

    /// <summary>
    /// The reception guide of the ISS tab: plain texts written for this program (no copied material), in Italian and English. Frequencies and statuses are the ones of the ISS table (checked on the ARISS pages
    /// on 15 November 2026); the practical figures (quarter-wave lengths, bandwidth) are standard radio rules of thumb, stated as approximate.
    /// </summary>
    public static class IssGuide
    {
        public static IReadOnlyList<IssGuideSection> Sections() => new[]
        {
            new IssGuideSection(Loc.T("Quale ricevitore", "Which receiver"), new[]
            {
                Loc.T("Per la ISS basta un SDR economico (un dongle RTL-SDR va bene): il segnale è FM a banda stretta ed è forte quando la stazione è alta sull'orizzonte. Si campiona a 1–2,4 Ms/s: il tab HAM sceglie da solo la finestra e il modo. Un ricevitore con filtri migliori (SDRplay, Airspy) aiuta soprattutto dove ci sono segnali forti vicini in frequenza, come ripetitori e paging.",
                      "An inexpensive SDR is enough for the ISS (an RTL-SDR dongle will do): the signal is narrow FM and strong when the station is high above the horizon. Sample at 1–2.4 Ms/s: the HAM tab picks the window and the mode by itself. A receiver with better filtering (SDRplay, Airspy) mainly helps where strong signals sit close in frequency, such as repeaters and paging."),
                Loc.T("Frequenze principali: 145,800 MHz (voce), 437,550 MHz (SSTV), 437,825 MHz (APRS). Vedi la tabella sopra per lo stato di ognuna.", "Main frequencies: 145.800 MHz (voice), 437.550 MHz (SSTV), 437.825 MHz (APRS). See the table above for the status of each."),
            }),
            new IssGuideSection(Loc.T("Antenne", "Antennas"), new[]
            {
                Loc.T("Verticale (stilo a quarto d'onda): la più semplice. A 145,8 MHz il quarto d'onda è circa 49 cm, a 437,5 MHz circa 16 cm. Funziona bene nei passaggi alti; vicino all'orizzonte il segnale è debole.", "Vertical (quarter-wave whip): the simplest. At 145.8 MHz a quarter wave is about 49 cm, at 437.5 MHz about 16 cm. It works well on high passes; near the horizon the signal is weak."),
                Loc.T("Ground plane: lo stesso stilo con 3 o 4 radiali inclinati verso il basso (circa 45°) alla base. Migliora il comportamento e riduce i ritorni sul cavo.", "Ground plane: the same whip with 3 or 4 radials sloping down (about 45°) at the base. It behaves better and reduces currents on the cable."),
                Loc.T("Yagi (3–5 elementi): più guadagno, ma va puntata sulla ISS durante il passaggio, a mano o con un rotore. Utile per il segnale debole in UHF.", "Yagi (3–5 elements): more gain, but it has to be pointed at the ISS during the pass, by hand or with a rotator. Useful for weak UHF signals."),
                Loc.T("Turnstile: due dipoli incrociati alimentati con uno sfasamento di 90°, polarizzazione circolare, guadagno modesto ma copertura di tutto il cielo senza puntare: adatta ai satelliti.", "Turnstile: two crossed dipoles fed 90° apart, circular polarisation, modest gain but all-sky coverage without pointing: well suited to satellites."),
                Loc.T("Polarizzazione: al ricevitore cambia lungo il passaggio perché la stazione si muove e ruota rispetto a te. Un'antenna circolare (turnstile) riduce gli affievolimenti; una verticale semplice funziona comunque.", "Polarisation: at the receiver it changes along the pass because the station moves and turns relative to you. A circular antenna (turnstile) reduces fading; a simple vertical still works."),
            }),
            new IssGuideSection(Loc.T("Cavi e connettori", "Cables and connectors"), new[]
            {
                Loc.T("Usa cavo coassiale da 50 ohm, il più corto possibile: a 437 MHz il cavo sottile (tipo RG-58) perde parecchio già dopo pochi metri; per tratti lunghi serve un cavo a bassa perdita. I dongle hanno di solito un connettore MCX o SMA: servono gli adattatori giusti, e ogni adattatore in più è una perdita e un punto debole in più.",
                      "Use 50 ohm coaxial cable, as short as possible: at 437 MHz thin cable (RG-58 type) already loses a lot after a few metres; for long runs use a low-loss cable. Dongles usually have an MCX or SMA connector: you need the right adapters, and every extra adapter is a loss and a weak point."),
            }),
            new IssGuideSection(Loc.T("LNA e filtri", "LNA and filters"), new[]
            {
                Loc.T("Un amplificatore a basso rumore (LNA) vicino all'antenna aiuta soprattutto a 437 MHz e con cavi lunghi; dopo un cavo lungo serve a poco. Un filtro passa-banda per i 144–146 MHz o per i 430–440 MHz riduce i segnali forti che sovraccaricano il ricevitore. Il «bias-T» (alimentazione sul cavo) si attiva solo se l'LNA lo richiede.",
                      "A low-noise amplifier (LNA) near the antenna helps mainly at 437 MHz and with long cables; after a long cable it does little. A band-pass filter for 144–146 MHz or 430–440 MHz reduces strong signals that overload the receiver. The 'bias-T' (power on the cable) is switched on only if the LNA needs it."),
            }),
            new IssGuideSection(Loc.T("Guadagno", "Gain"), new[]
            {
                Loc.T("Parti dal guadagno automatico o da un valore medio e correggi: se il rumore sale molto e compaiono segnali spuri hai troppo guadagno; se anche la ISS alta è debole, ne serve di più. Quando la ISS è alta il segnale è molto più forte che vicino all'orizzonte, perché la distanza è molto minore.",
                      "Start from automatic gain or a medium value and adjust: if the noise rises a lot and spurious signals appear there is too much gain; if even a high ISS is weak, more is needed. When the ISS is high the signal is much stronger than near the horizon, because the distance is much shorter."),
            }),
            new IssGuideSection(Loc.T("Impostazioni del programma", "Program settings"), new[]
            {
                Loc.T("Il tab HAM imposta modo FM stretta e finestra audio per ogni frequenza della tabella (usa «Invia al ricevitore»). Per la FM stretta la banda audio è di circa 12,5–15 kHz. Controlla che il ppm del dongle sia giusto: un errore di qualche kHz sposta il segnale e il Doppler automatico non lo corregge.",
                      "The HAM tab sets narrow FM and the audio window for each frequency of the table (use 'Send to receiver'). For narrow FM the audio bandwidth is about 12.5–15 kHz. Check that the dongle's ppm is right: an error of a few kHz moves the signal and the automatic Doppler does not correct it."),
            }),
            new IssGuideSection(Loc.T("Doppler", "Doppler"), new[]
            {
                Loc.T("Vedi la sezione Doppler sopra: lo spostamento arriva a circa ±3 kHz a 145,8 MHz e a circa ±10 kHz a 437 MHz. Con la correzione automatica il programma risintonizza ogni secondo; a mano si parte più in alto all'inizio del passaggio e si scende alla fine.",
                      "See the Doppler section above: the shift reaches about ±3 kHz at 145.8 MHz and about ±10 kHz at 437 MHz. With automatic correction the program retunes every second; by hand you start higher at the beginning of the pass and go down towards the end."),
            }),
            new IssGuideSection(Loc.T("Registrare", "Recording"), new[]
            {
                Loc.T("Nel tab HAM puoi registrare l'audio (WAV); per registrare l'intero segnale (IQ) usa il tab Cattura. Annota data e ora UTC e la frequenza: servono per riascoltare o decodificare in seguito.",
                      "In the HAM tab you can record the audio (WAV); to record the whole signal (IQ) use the Capture tab. Note the UTC date and time and the frequency: they are needed to listen again or decode later."),
            }),
        };

        public static IReadOnlyList<IssProcedure> Procedures() => new[]
        {
            new IssProcedure(Loc.T("1 · Ascoltare la voce (collegamenti con le scuole)", "1 · Listening to voice (school contacts)"), new[]
            {
                Loc.T("1. Guarda il calendario: la voce si sente solo durante un collegamento ARISS o quando l'equipaggio è in radio.", "1. Look at the calendar: voice is heard only during an ARISS contact or when the crew is on the air."),
                Loc.T("2. Collega un'antenna per i 145 MHz (uno stilo verticale va bene) e scegli un posto con l'orizzonte libero.", "2. Connect a 145 MHz antenna (a vertical whip will do) and pick a place with a clear horizon."),
                Loc.T("3. Premi il pulsante qui sotto: il tab HAM sceglie 145,800 MHz in FM.", "3. Press the button below: the HAM tab selects 145.800 MHz FM."),
                Loc.T("4. Nel tab HAM spunta «Correggi il Doppler in automatico».", "4. In the HAM tab tick 'Correct Doppler automatically'."),
                Loc.T("5. Due o tre minuti prima dell'inizio del passaggio premi «Ascolta» e resta in ascolto fino alla fine. Durante un collegamento con una scuola non si chiama la ISS (e questo programma non trasmette).", "5. Two or three minutes before the pass starts press 'Listen' and stay on until the end. During a school contact nobody calls the ISS (and this program does not transmit)."),
            }, Loc.T("Prepara 145,800 MHz nel tab HAM", "Set up 145.800 MHz in the HAM tab"), 145.800),
            new IssProcedure(Loc.T("2 · Ricevere i pacchetti APRS", "2 · Receiving APRS packets"), new[]
            {
                Loc.T("1. Serve un'antenna per i 437 MHz (stilo da circa 16 cm o una Yagi; un LNA aiuta). Lo stato di questa frequenza è «in prova»: può non esserci attività.", "1. You need a 437 MHz antenna (a whip of about 16 cm or a Yagi; an LNA helps). The status of this frequency is 'testing': there may be no activity."),
                Loc.T("2. Premi il pulsante qui sotto: il tab HAM sceglie 437,825 MHz.", "2. Press the button below: the HAM tab selects 437.825 MHz."),
                Loc.T("3. Nel tab HAM spunta «Decodifica SSDV a 1200 baud (… AX.25 AFSK)»: è la casella che abilita la decodifica dei pacchetti AX.25 a 1200 baud.", "3. In the HAM tab tick 'Decode 1200 baud SSDV (… AX.25 AFSK)': that is the box that enables decoding of 1200 baud AX.25 packets."),
                Loc.T("4. Spunta il Doppler automatico e premi «Ascolta» all'inizio del passaggio.", "4. Tick automatic Doppler and press 'Listen' at the start of the pass."),
                Loc.T("5. I pacchetti decodificati compaiono nell'elenco «Pacchetti APRS» più sotto.", "5. Decoded packets appear in the 'APRS packets' list further down."),
            }, Loc.T("Prepara 437,825 MHz nel tab HAM", "Set up 437.825 MHz in the HAM tab"), 437.825),
            new IssProcedure(Loc.T("3 · Ricevere le immagini SSTV", "3 · Receiving SSTV pictures"), new[]
            {
                Loc.T("1. Guarda le date delle serie nel calendario: fuori dalle serie non c'è nulla da ricevere.", "1. Check the dates of the series in the calendar: outside a series there is nothing to receive."),
                Loc.T("2. Antenna per i 437 MHz, come per l'APRS.", "2. A 437 MHz antenna, as for APRS."),
                Loc.T("3. Premi il pulsante qui sotto: il tab HAM sceglie 437,550 MHz (Robot 36).", "3. Press the button below: the HAM tab selects 437.550 MHz (Robot 36)."),
                Loc.T("4. Nel tab HAM controlla che «Decodifica SSTV (immagini)» sia spuntata (di solito lo è già scegliendo questa frequenza) e spunta il Doppler automatico.", "4. In the HAM tab check that 'Decode SSTV (pictures)' is ticked (it usually already is when this frequency is chosen) and tick automatic Doppler."),
                Loc.T("5. Premi «Ascolta» all'inizio del passaggio. Secondo ARISS un'immagine dura circa 36 secondi e ne arriva una ogni 2 minuti circa. L'anteprima appare qui sotto e l'immagine viene salvata nella galleria.", "5. Press 'Listen' at the start of the pass. According to ARISS a picture takes about 36 seconds and one arrives about every 2 minutes. The preview appears below and the picture is saved to the gallery."),
            }, Loc.T("Prepara 437,550 MHz nel tab HAM", "Set up 437.550 MHz in the HAM tab"), 437.550),
            new IssProcedure(Loc.T("4 · Seguire il passaggio", "4 · Following the pass"), new[]
            {
                Loc.T("1. In «Posizione in tempo reale» vedi elevazione e azimut: sopra i 10° il segnale è utile, sopra i 30° di solito è forte.", "1. 'Live position' shows elevation and azimuth: above 10° the signal is useful, above 30° it is usually strong."),
                Loc.T("2. Nella sezione Doppler la frequenza «Da sintonizzare ora» è quella giusta in quel momento; il grafico mostra l'andamento del passaggio.", "2. In the Doppler section the 'Tune to now' frequency is the right one at that moment; the graph shows the course of the pass."),
                Loc.T("3. Se non senti nulla con la ISS alta, controlla antenna, cavo e guadagno; senza attività annunciata il silenzio è normale.", "3. If you hear nothing with the ISS high, check antenna, cable and gain; with no announced activity silence is normal."),
            }, Loc.T("Apri il tab HAM", "Open the HAM tab"), 0),
            new IssProcedure(Loc.T("5 · Registrare e archiviare", "5 · Recording and archiving"), new[]
            {
                Loc.T("1. Nel tab HAM spunta «Registra l'audio (WAV)»: le registrazioni compaiono nella lista del tab HAM.", "1. In the HAM tab tick 'Record the audio (WAV)': recordings appear in the HAM tab list."),
                Loc.T("2. Per registrare tutto il segnale (IQ) usa il tab Cattura.", "2. To record the whole signal (IQ) use the Capture tab."),
                Loc.T("3. Le immagini SSTV decodificate vanno nella galleria: qui sotto trovi le più recenti e il pulsante per aprire la cartella.", "3. Decoded SSTV pictures go to the gallery: the most recent ones are below, with a button to open the folder."),
            }, Loc.T("Apri il tab HAM", "Open the HAM tab"), 0),
        };

        public static string SstvIntro => Loc.T("L'SSTV (televisione a scansione lenta) invia un'immagine fissa come suono: ogni riga è una sequenza di toni tra 1200 e 2300 Hz, che il programma ricostruisce dal suono demodulato in FM. Dall'aprile 2026 le serie ARISS usano il modo Robot 36 a 437,550 MHz; fino al 2025 si usava il PD120 a 145,800 MHz. Il decoder del programma (lo stesso del tab SDR) riconosce il modo dal codice che precede l'immagine.",
            "SSTV (slow-scan television) sends a still picture as sound: each line is a sequence of tones between 1200 and 2300 Hz, which the program rebuilds from the FM-demodulated audio. Since April 2026 the ARISS series use the Robot 36 mode on 437.550 MHz; until 2025 PD120 on 145.800 MHz was used. The program's decoder (the same as in the SDR tab) recognises the mode from the code that precedes the picture.");
        public static string SstvNote => Loc.T("Le immagini storiche delle serie ARISS non sono incluse: non è stata verificata la licenza di ridistribuzione. Qui sotto compaiono solo le immagini decodificate dal tuo programma (la cartella è la stessa del tab SDR, quindi ci sono anche quelle di altre frequenze).", "Historical pictures of the ARISS series are not included: the redistribution licence has not been checked. Only the pictures decoded by your own program appear below (the folder is the same as in the SDR tab, so pictures from other frequencies are there too).");
        public static string AprsIntro => Loc.T("L'APRS invia piccoli pacchetti AX.25 a 1200 baud (AFSK in FM). L'ISS ha un digipeater, cioè un ripetitore di pacchetti, con nominativo RS0ISS (modulo russo Zvezda) e alias ARISS: ripete i pacchetti degli altri radioamatori. Si vedono posizioni, messaggi e telemetria; i nominativi sono quelli degli operatori a terra. Frequenza 437,825 MHz, attualmente «in prova»: il digipeater può essere spento senza preavviso.",
            "APRS sends small AX.25 packets at 1200 baud (AFSK over FM). The ISS has a digipeater, i.e. a packet repeater, with the callsign RS0ISS (Russian Zvezda module) and alias ARISS: it repeats other radio amateurs' packets. You see positions, messages and telemetry; the callsigns are those of the operators on the ground. Frequency 437.825 MHz, currently 'testing': the digipeater can be switched off without notice.");
        public static string AprsNote => Loc.T("I pacchetti compaiono solo se sei in ascolto e hai spuntato la decodifica a 1200 baud nel tab HAM. Ogni riga è un pacchetto ricevuto, con l'ora locale.", "Packets appear only while you are listening with the 1200 baud decoding ticked in the HAM tab. Each line is one received packet, with the local time.");
    }
}
