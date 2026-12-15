# Modi ancora da aggiungere: software, informazioni e registrazioni trovati (2026-10-05)

Ricerca fatta per completare l'elenco dei modi (vedi la memoria di progetto `project_sdr_modes_list`). Per ogni gruppo: cosa serve,
dove si trova, la licenza (se si può includere in SDRCrew) e se si può provare con una registrazione.

## 1. Modi amatoriali: tutto in un programma, fldigi (GPL-3)
- **fldigi** ([w1hkj.com](https://www.w1hkj.com), sorgenti su SourceForge, versione 4.2.13 del 3/8/2026) contiene quasi tutti i modem che mancano:
  MFSK (4, 8, 11, 16, 22, 31, 32, 64, 128), Olivia, Contestia, MT63, Throb/ThrobX, THOR, QPSK31-500, PSK-R, Pactor non incluso.
- Ha una modalità **benchmark** da riga di comando: `fldigi --benchmark-input audio.wav --benchmark-modem ID --benchmark-frequency 1500
  --benchmark-afc 1 --benchmark-output out.txt` (WAV a 8000 Hz) che decodifica un file senza interfaccia. Il programma già compilato per
  Windows non la include: serve compilarlo da sorgente con `--enable-benchmark` (MSYS2: fltk, libsndfile, libsamplerate, portaudio;
  nel sorgente 4.2.13 manca un `std::` in `src/misc/benchmark.cxx` riga 90).
- Uso previsto in SDRCrew: non in tempo reale parola per parola, ma a finestre (registra gli ultimi N secondi, decodifica, mostra il testo).
- Alternative libere solo per un modo: **ragchew** (Rust, GPL-3, github.com/ahenshaw/ragchew) decodifica Olivia da WAV; **go-mt63**
  (Go, MIT, github.com/rhysh/go-mt63) decodifica MT63 con il comando `mt63-decode`.

## 2. ALE (MIL-STD-188-141) e collegamenti HF
- **LinuxALE** (C, GPL-2, github.com/DigitalHERMES/LinuxALE): demodula l'ALE da scheda audio o da registrazioni.
- **openALE** (C++17, MIT, github.com/dl3hc/openALE) e PC-ALE (C++17): implementazioni complete per radioamatori, anche per Windows.
- **MIL-STD-188-110A/B, STANAG 4285/4481/4529, Pactor 2-4, CLOVER, GTOR, CIS, Coquelet, ARQ-E**: non esistono decoder liberi.
  Chi li decodifica usa programmi chiusi: **SORCERER** (N0SYA, gratuito per uso privato, Windows), **MULTIPSK** (F6CTE, freeware, chiuso),
  **Black Cat** (commerciale), **Wavecom/COMINT**. Pactor 1 è decodificabile (come AMTOR), Pactor 2-4 no.

## 3. Maritime e radio d'emergenza
- **GMDSS DSC** (2187,5 / 4207,5 / 6312 / 8414,5 kHz...): fatto in SDRCrew con la libreria **TAOSW.DSC_Decoder** (C#, MIT,
  github.com/alemassimo/TAOSW.DSC_Decoder), provata sui messaggi reali documentati dal progetto.
- **EPIRB 406 MHz**: decoder "dec406" (F1LVT), EpirbPlotter (commerciale); trasmettono solo in emergenza o nei test periodici.
- **Inmarsat STD-C/EGC e Aero** (1,5 GHz, serve un LNA e un'antenna a patch): **inmarsat-sniffer** (C, GPL-3, github.com/alphafox02/inmarsat-sniffer),
  **Scytale-C**, **JAERO** (C++/Qt, MIT, github.com/jontio/JAERO), **xng** (Rust, Apache-2.0, github.com/airframesio/xng).
- **ORBCOMM** (137 MHz): orbcomm-rx (Python, senza licenza), **ORBCOMM-receiver-lite** (C, MIT, github.com/fbieberly/ORBCOMM-receiver-lite).
  Stessa banda e stessa antenna dei Meteor.
- **ARGOS, DGPS (283-325 kHz), SYNOP/SHIP, BIIS, 1382**: nessun decoder libero trovato; SYNOP e SHIP sono testi dentro RTTY/fax/NAVTEX
  (si leggono già con i decoder esistenti).

## 4. Registrazioni di prova
- Campioni reali scaricati e usati (da Wireless Society of Southern Maine, www.qsl.net/ws1sm/): CW veloce, RTTY 45, AMTOR ARQ, PACTOR,
  Packet 300, CLOVER, BPSK31, MT63-500, Throb, MFSK-16, Feld Hell, WeFAX, Olivia 8-500 (file piccoli, tutti da 5 secondi a pochi minuti).
  **Verificati su SDRCrew con questi file veri:** RTTY 45 (testo decodificato), BPSK31 ("Now is the time for a..."), Feld Hell ("...untry. The quic."),
  fax meteo (carta di prova leggibile, decodificata senza tono di avvio).
- **Signal Identification Wiki** ([sigidwiki.com](https://www.sigidwiki.com)): oltre 500 segnali con audio (MP3/WAV) e waterfall,
  anche per i modi professionali (ALE, STANAG, ARQ, Coquelet, CIS...). Esiste l'app offline *Artemis* con tutti i campioni.
- Altri campioni di modi di fldigi: pagine di aiuto di fldigi (www.w1hkj.com/FldigiHelp, per esempio `Modes/Throb1.wav`).
- Il progetto **rs1729/RS** contiene file di esempio di radiosonde RS41 e iMet; **TAOSW.DSC_Decoder** contiene sequenze reali di messaggi DSC.

## 5. Cosa conviene fare, in ordine
1. fldigi in modalità benchmark (compilato da sorgente): sblocca in un colpo MFSK, Olivia, Contestia, MT63, Throb, THOR e QPSK, con campioni veri per provarli.
2. ALE con LinuxALE oppure openALE (da valutare la compilazione per Windows e la lettura da flusso audio).
3. ORBCOMM e Inmarsat: richiedono antenna e (per l'Inmarsat) un LNA a 1,5 GHz.
4. Il resto (STANAG, MIL-STD-110, Pactor 2-4, CLOVER...) solo con programmi chiusi: non integrabili.

## 6. Aggiornamento: cosa è stato fatto con queste risorse
- **fldigi** compilato dai sorgenti (tools/fldigi, vedi README-fldigi.txt) e integrato: MFSK, Olivia, Contestia, MT63, Throb, THOR, QPSK a blocchi di 30 s. Provato su registrazioni vere: MFSK16 (testo completo) e Throb 1; Olivia e MT63 hanno solo clip da 5 secondi (non bastano per una prova completa).
- **Packet HF 300 baud** scritto in C# (riuso di CRC/AX.25 del decoder APRS): provato su segnale sintetico; la registrazione vera è lunga solo 1-2 secondi.
- Restano: ALE, ORBCOMM, Inmarsat (servono antenna/LNA) e i modi per cui esistono solo programmi chiusi.
