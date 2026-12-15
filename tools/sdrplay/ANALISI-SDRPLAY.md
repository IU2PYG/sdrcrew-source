# Analisi del driver SDRplay (scritta il 2026-11-06)

Scopo: capire fino in fondo come funziona l'API SDRplay e cosa fa il nostro codice (`SdrplayServer.cs`, `SdrplayNative.cs`), prima di toccare ancora il guadagno. Non abbiamo un RSP: tutto cio' che segue e' ricavato da documenti e da codice altrui, ed e' **non provato su un ricevitore vero** finche' non lo prova un utente.

## Fonti lette (e dove sono)
- **Specifica ufficiale SDRplay API 3.15** (41 pagine, aprile 2026): <https://sdrplay.com/wp-content/uploads/2026/04/SDRplay_API_Specification_v3.15.pdf> (l'indirizzo vecchio `www.sdrplay.com/docs/...` da' 404; quello giusto e' nella pagina <https://sdrplay.com/hardware-api/>). Copia di lavoro e testo estratto: `tools/sdrplay/spec/` (non nel repository: documento di SDRplay).
- **SoapySDRPlay3** (Pothosware, il modulo che usano gqrx, CubicSDR, dumphfdl...): <https://github.com/pothosware/SoapySDRPlay3>
- **SDR++**, modulo `sdrplay_source`: <https://github.com/AlexandreRouma/SDRPlusPlus>
- **SDRangel**, plugin `sdrplayv3`: <https://github.com/f4exb/sdrangel>
- **Risposte del supporto SDRplay** riportate in <https://github.com/szpajder/dumphfdl/discussions/25> (16-21 febbraio 2022).
- **Il server rtl_tcp ufficiale di SDRplay**, `RSPTCPServer` (GPL-3, aggiornato a gennaio 2025 per l'API 3.15): <https://github.com/SDRplay/RSPTCPServer>. E' esattamente lo stesso lavoro che facciamo noi (RSP dietro il protocollo rtl_tcp), scritto dal costruttore: la fonte piu' autorevole per la mappa del guadagno.
- **Documenti ufficiali SDRplay** trovati tramite ricerca (alcuni link diretti sono morti, i testi sono riassunti dai risultati): nota applicativa «AGC in SDRuno» DOC592 rev 2104.1, nota tecnica «AGC Reference Note», guida «SDRconnect Networking (VID639)», specifica WebSocket di SDRconnect 1.0.3 (<https://sdrplay.com/wp-content/uploads/2026/08/SDRconnect_WebSocket_API.pdf>, letta) e note di rilascio di SDRconnect (<https://sdrplay.com/wp-content/uploads/2026/08/SDRconnect_Release_Notes.pdf>, lette).
- Copie dei sorgenti altrui in `tools/sdrplay/ref/` (solo per consultazione, **non** nel repository, licenze diverse; non copiamo codice).
- NON letti: il forum SDRplay (Cloudflare lo blocca: non si aggira), il documento «AGC in SDRuno» (indirizzo morto, 404). Quindi la regola interna dell'AGC non e' documentata da una fonte ufficiale che abbiamo potuto leggere.

## Come funziona l'API (dalla specifica 3.15)
- Sequenza: `Open` → `ApiVersion` (deve coincidere con la 3.15 dell'header) → `LockDeviceApi` → `GetDevices` → `SelectDevice` → `UnlockDeviceApi` → `GetDeviceParams` → si impostano i parametri → `Init` (parte il flusso, thread nell'API) → durante il flusso: cambiare i campi e chiamare `Update(motivo)` → `Uninit` → `ReleaseDevice` → **`Close`** (l'ultima chiamata deve essere `Close`, altrimenti «il servizio puo' restare in uno stato sconosciuto»).
- L'API e' un **servizio di Windows** («SDRplay API Service») piu' una DLL che parla col servizio: DLL e servizio devono essere della stessa versione.
- Struttura: `deviceParams` → `devParams` (frequenza di campionamento, ppm, filtri notch per modello) + `rxChannelA/B` (`tunerParams`: banda, IF, guadagno, frequenza; `ctrlParams`: DC/IQ, decimazione, **AGC**; parametri per modello).
- **Guadagno = riduzione di guadagno**, in due stadi che si sommano:
  - `gain.LNAstate` = riduzione dell'LNA (radiofrequenza, RFGR). Stato 0 = **massimo guadagno**, poi sempre meno. Quanti stati e quanti dB cambiano per modello e per banda (tabella sotto).
  - `gain.gRdB` = riduzione di frequenza intermedia (IFGR): **20-59 dB** con `minGr` normale (20); con `minGr = EXTENDED` (0) arriva a 0. Predefinito 50.
  - `gain.gainVals.curr/max/min` = guadagno di sistema calibrato (valore di uscita).
- **AGC** (`ctrlParams.agc`): `enable` (0 spento, 1 = 100 Hz, 2 = 50 Hz, 3 = 5 Hz, **4 = `CTRL_EN`, «latest AGC scheme»**), `setPoint_dBfs` (predefinito -60; valido -72...-20 sotto 8,064 MS/s), `attack_ms`, `decay_ms`, `decay_delay_ms`, `decay_threshold_dB` (predefiniti 0). Predefinito dell'API: `AGC_50HZ`.
- **Eventi** (`EventCallback`): `GainChange`=0 (porta `gRdB`, `lnaGRdB` = riduzione LNA **in dB, non lo stato**, e `currGain` calibrato), `PowerOverloadChange`=1 (Detected=0 / Corrected=1: **va confermato** con `Update(Ctrl_OverloadMsgAck)`), `DeviceRemoved`=2, `RspDuoModeChange`=3, `DeviceFailure`=4.
- Gli `Update` **non sono istantanei** (Soapy: il callback di flusso segnala `grChanged/rfChanged/fsChanged` quando il cambio e' avvenuto).
- Campionamento: 2-10 MS/s. **Risoluzione ADC dell'RSP1A: 14 bit da 2 a 6,048 MS/s, 12 da 6,048 a 8,064, 10 da 8,064 a 9,216, 8 sopra** (SDRplay, citato nella discussione dumphfdl). Per questo conviene restare sotto 6 MS/s: noi stiamo a 2-3,2.
- Modelli: id 1 = RSP1, **255 = RSP1A**, 2 = RSP2, 3 = RSPduo, 4 = RSPdx, 6 = RSP1B, 7 = RSPdxR2. RSP1B usa le strutture dell'RSP1A, RSPdxR2 quelle dell'RSPdx.

### Tabella della riduzione dell'LNA (dB per stato), specifica 3.15, sezione 5
| Banda (MHz) | Stati | Riduzione LNA in dB, dallo stato 0 in su |
|---|---|---|
| **RSP1A**, 0-60 | 7 | 0, 6, 12, 18, 37, 42, 61 |
| **RSP1A**, 60-420 (FM e DAB sono qui) | 10 | 0, 6, 12, 18, 20, 26, 32, 38, 57, 62 |
| **RSP1A**, 420-1000 | 10 | 0, 7, 13, 19, 20, 27, 33, 39, 45, 64 |
| **RSP1A**, 1000-2000 | 9 | 0, 6, 12, 20, 26, 32, 38, 43, 62 |
RSP1B uguale, con 0-50 / 50-60 separate. **Attenzione:** nel PDF alcuni valori hanno una nota a pie' di tabella («include anche la riduzione del mixer») stampata attaccata al numero (per esempio «612» = 61 con nota 2); i numeri qui sopra sono letti cosi' e vanno ricontrollati sul PDF prima di usarli nel codice. Altri modelli: RSP1 4 stati, RSP2 9 (6 a 420 MHz, 5 sulla porta HiZ), RSPduo come RSP1A, **RSPdx fino a 28 stati** (3 dB a passo circa). I numeri esatti stanno nella specifica, sezione 5, e vanno **letti dalla tabella, non calcolati**.

## Cosa fa il nostro codice (letto riga per riga)
1. **Strutture e costanti** (`SdrplayNative.cs`): confrontate campo per campo con la specifica (ordine, tipi, allineamento). Nessuna differenza trovata: `DeviceT`, `DevParamsT`, `GainT`, `TunerParamsT`, `AgcT`, `ControlParamsT`, `RxChannelParamsT`, `DeviceParamsT`, eventi, codici di aggiornamento (`Tuner_Gr` 0x8000, `Tuner_Frf` 0x20000, `Tuner_BwType` 0x40000, `Ctrl_Agc` 0x1000000, `Ctrl_OverloadMsgAck` 0x4000000), id dei modelli. Limite: la specifica da' i tipi dei campi ma non gli offset, quindi la prova definitiva dell'impaginazione resta un RSP vero; la nostra DLL finta usa le stesse strutture e non dimostra nulla in piu'.
2. **Avvio del flusso**: parametri impostati prima di `Init`: va bene (Soapy fa lo stesso; SDR++ fa `Init` e poi gli `Update`). Frequenza di campionamento = quella chiesta (minimo 2 MS/s), banda 1,536 MHz sotto 5 MS/s, IF zero. DC e squilibrio IQ restano attivi (predefinito).
3. **Guadagno automatico** (`ApplyGain`): `agc.enable = Agc50Hz` (il vecchio schema), `LNAstate = 0` sempre (massimo guadagno), `setPoint_dBfs = -30`.
4. **Guadagno manuale**: dal cursore 0-49,6 dB (scala RTL): `LNAstate` 0 (>66 %), 2 (>33 %), 4 (resto); `gRdB = 59 - frac*39`, cioe' da 59 a 20. Riduzione totale in banda 60-420 MHz: cursore al massimo = 0 + 20 = **20 dB**; cursore a 0 = 20 + 59 = **79 dB** (0-60 MHz: 37 + 59 = **96 dB**).
5. **Eventi**: il sovraccarico viene solo confermato. `GainChange` e' ignorato. (Dalla 3.1.2 locale c'e' il log.)
6. **Conversione**: campioni `short` divisi per 32768 e portati a 8 bit da `Quantize`, un AGC digitale lento che tiene l'rms a un valore fisso: il livello «basso» non e' un livello vero ma la normalizzazione che compensa.
7. **Non facciamo mai `sdrplay_api_Close`.**

## Cosa fanno gli altri (stessa API)
| | AGC | Impostazione AGC | Stato LNA di partenza | Eventi |
|---|---|---|---|---|
| **Noi** | `AGC_50HZ` (vecchio) | setpoint -30, il resto a 0 | 0 fisso, mai cambiato | solo conferma overload |
| **SoapySDRPlay3** | **`AGC_CTRL_EN`** | setpoint -30, attacco/decadimento a 0 (predefiniti) | 0 nel codice; l'elenco opzioni propone `rfgain_sel`=4 | conferma overload; `GainChange` commentato |
| **SDR++** | **`AGC_CTRL_EN`** (predefinito acceso/spento: spento) | setpoint -30, attacco 500 ms, decadimento 500 ms, ritardo 200 ms, soglia 5 dB | **9** (massima riduzione) | nessuno (callback vuoto) |
| **SDRangel** | **`AGC_CTRL_EN`** | predefiniti dell'API | 0, IF in AGC; manuale con `minGr` esteso | — |

| **RSPTCPServer ufficiale SDRplay** | `AGC_CTRL_EN` (modo esteso) / `AGC_100HZ` (modo rtl_tcp automatico) | setpoint -30, **500 / 500 / 200 / 5** | **4**, con tabelle per modello e banda | `GainChange` (log), conferma overload, `Close` |

Tutti usano `CTRL_EN` (tranne il modo rtl_tcp automatico del server ufficiale, che usa 100 Hz): noi siamo gli unici sul vecchio schema a 50 Hz, con tempi a 0 e l'LNA fisso a 0.

## Cosa dice il supporto SDRplay (discussione dumphfdl, 2022)
- Il setpoint dell'AGC riguarda **solo l'AGC di FI**; consigliato **-20...-30 dBFS** (sotto -30 si spreca dinamica, molto piu' alto rischia intermodulazione e sovraccarico). Noi: -30, in regola.
- «Consigliamo di **lasciare acceso l'AGC di FI**. Guardate l'IFGR: se si avvicina a **59, aumentate l'RFGR di un passo**; se sta molto sotto, diminuitelo.» Cioe' il compito dell'LNA e' dell'utente (o del programma), non dell'AGC.
- Un utente esperto (RSP1A, HFDL, HF): senza AGC, RFGR 0 e IFGR 54 funziona «quasi sempre»; se IFGR 59 non basta si alza l'RFGR di un passo. Valori per l'HF con antenna sua: non valgono per FM.
- Altre fonti trovate (forum, non lette per intero, vecchie): l'AGC regola solo il guadagno di FI; il «sovraccarico» e' un avviso per dire di ridurre il guadagno; lo stato dell'LNA pesa molto sulla cifra di rumore, la riduzione di FI molto meno.

## Seconda ricerca (stesso giorno): cosa fa il costruttore
**1. Il server rtl_tcp di SDRplay** (`rsp_tcp.c`, 72 KB) risolve il nostro stesso problema. Cosa fa:
- Valori di partenza: `DEFAULT_LNA_STATE 4`, `DEFAULT_GAIN_REDUCTION 40`, `DEFAULT_AGC_STATE 1` (acceso), `DEFAULT_AGC_SETPOINT -30`, banda 1,536 MHz, 2 MS/s. **Stato LNA di partenza 4, non 0.** (Anche Soapy propone `rfgain_sel`=4; l'esempio ufficiale nella specifica usa LNA 5 e gRdB 40.)
- AGC acceso = **`AGC_CTRL_EN` con setpoint -30, attacco 500 ms, decadimento 500 ms, ritardo di decadimento 200 ms, soglia di decadimento 5 dB.** Gli stessi valori che dichiara la guida ufficiale di SDRconnect e che usa SDR++. Quindi sono i valori ufficiali, non una scelta da fare «con una prova».
- Nella modalita' rtl_tcp «automatica» (comando 0x03 = 0) usa `AGC_100HZ` e **tiene lo stato LNA corrente** (4 di partenza o quello dell'ultimo gradino scelto), non lo porta a 0.
- **Mappa del guadagno RTL → RSP**: i 29 gradini del guadagno RTL (gli stessi del nostro cursore: `TunerGainStepsTenthsDb` ha 29 voci, 0...49,6 dB) diventano coppie (stato LNA, riduzione di FI) con tabelle **per modello e per banda** (AM <60 MHz, VHF 60-120, banda 3 120-250, X 250-420, UHF 420-1000, L 1000-2000, porta HiZ). Esempio RSP1A, banda VHF (FM): indice 0 → LNA 9 + FI 59; 6 → 8 + 42; 12 → 6 + 46; 16 → 4 + 43; 20 → 1 + 43; 21 → 0 + 45; 28 (massimo) → LNA 0 + FI 20. Riduzione totale con la tabella dell'LNA: **121 dB** al minimo, circa 70 a meta' cursore, **20 dB** al massimo. Il nostro cursore: 79 al minimo, circa 52 a meta': **a meta' cursore siamo circa 18 dB piu' «caldi»** del costruttore, e al minimo 42 dB meno schermati. Altro indizio coerente con «funziona solo a 0».
- Impostazioni di flusso: **IF zero, banda 1,536 MHz, DC e squilibrio IQ attivi, nessuna decimazione sopra 2 MS/s** (sotto i 2 MS/s usa la decimazione dell'API con `wideBandSignal`=1; noi ricampioniamo da 2 MS/s: equivalente). I filtri notch li accende solo se richiesto (`-N`), predefinito spento. Le nostre scelte di flusso coincidono con quelle del costruttore.
- Dopo ogni cambio di guadagno aspetta (fino a un timeout) che il flusso segnali `grChanged` prima di proseguire.
- Il `GainChange` lo stampa solo se `gRdB < 200` (valori >= 200 sono segnaposto da ignorare).
- Alla perdita dell'RSP: `Uninit`, `ReleaseDevice`, **`Close`**.
- Conversione a 8 bit con scorrimento fisso (nessun AGC digitale): il programma stesso dichiara come «da fare» il miglioramento della riquantizzazione a 8 bit.
**2. Nota applicativa ufficiale «AGC in SDRuno»** (da riassunti, PDF non leggibile): l'AGC di FI riduce **prima** il guadagno di FI; quando compare l'avviso di sovraccarico sui segnali molto forti **e' l'utente a ridurre il guadagno RF**; setpoint -30 dBFS «conservativo, va bene con molte stazioni nella banda», si puo' scendere a -20 dBFS per avere 10 dB di margine in piu' prima che agisca l'AGC; attacco corto = reazione rapida a un aumento di potenza (riduce il guadagno), decadimento corto = reazione rapida a una diminuzione (lo aumenta); ritardo e soglia di decadimento evitano l'oscillazione.
**3. SDRconnect (l'app attuale del costruttore)**: la specifica WebSocket espone `lna_state`, `lna_state_min`, `lna_state_max` (guadagno RF **manuale**) e un booleano `overload`; nessun LNA automatico. Le note di rilascio: «IFAGC always starts enabled regardless of UI setting» (corretto), e un cursore RF con le tacche. Quindi anche il programma ufficiale lascia l'LNA all'utente e gli mostra il sovraccarico.

## Conclusioni
**Fatto accertato dalla specifica:** l'LNA non lo muove nessuno se non lo muoviamo noi, e noi lo teniamo a 0 (massimo guadagno) in automatico. In una banda dove stanno decine di stazioni forti (FM, DAB) e' esattamente la condizione in cui il supporto dice di aumentare l'RFGR.

**Ipotesi piu' solida (non provata su un RSP):** il «fruscio e livello basso» dell'utente in FM/DAB con l'AGC automatico e' sovraccarico dell'LNA/mixer (intermodulazione) con l'AGC di FI che abbassa il guadagno; «va solo a 0» perche' a 0 mettiamo 79 dB di riduzione totale e il sovraccarico sparisce, mentre in automatico non ce n'e' quasi nessuna. Spiega anche DAB che trova le emittenti ma non decodifica un ensemble (il DAB vuole un segnale pulito) e le bande marine che vanno bene solo con 0.

**Altre differenze da correggere:**
1. Vecchio schema AGC (`Agc50Hz`) contro `CTRL_EN` che usano tutti: passare a `CTRL_EN` (la specifica lo chiama «ultimo schema»). Tempi: **500 / 500 / 200 / 5** (attacco, decadimento, ritardo, soglia), gli stessi del server rtl_tcp e di SDRconnect ufficiali.
2. Mappa del cursore manuale sbagliata nel principio: 3 stati su 10 e un cursore da RTL. Va rifatta sulle tabelle del modello e della banda.
3. Mai `Close` alla chiusura.
4. Il filtro notch spento nella 3.1.1: la specifica dice che il predefinito e' **gia' spento** (0), quindi quella correzione non cambiava nulla (innocua, ma non era la causa). L'elenco delle opzioni di Soapy dichiara «true» come valore proposto, ma il suo codice non li imposta se nessuno lo chiede (controllato in `Settings.cpp`): vale quindi il predefinito dell'API, spento. Il sospetto della 3.1.0 era sbagliato.
5. Setpoint -30: era gia' giusto.

**Cose che NON so e che nessuno qui puo' sapere senza un RSP:** se `CTRL_EN` con tempi a 0 si comporta bene; di quanto l'LNA debba salire in FM per un utente concreto; se il valore di riferimento «IFGR vicino a 59» e' la soglia giusta per scalare l'LNA; il comportamento dell'RSPdx (28 stati) e dell'RSPduo.

## Piano (da fare in questo ordine, uno alla volta, con la prova dell'utente tra un passo e l'altro)
1. (fatto in locale, 3.1.2) Log ogni 30 s di LNA, IFGR, guadagno totale, AGC, setpoint, sovraccarichi. **Aggiungere** l'evento `GainChange` (gRdB, riduzione LNA in dB, guadagno calibrato) al log, con limite di frequenza.
2. Passare l'automatico a `AGC_CTRL_EN` (setpoint -30, tempi predefiniti) e **scalare l'LNA**: a ogni `Overload_Detected` un passo in piu' di riduzione; se l'IFGR (dal `GainChange`) sta vicino a 59 per qualche secondo, un passo in piu'; se sta lontano da 59 per molto tempo, un passo in meno; isteresi per non oscillare; tetto per banda dalla tabella; mai sotto lo stato iniziale.
3. Stato LNA di partenza **4** (valore del costruttore) per le bande dove l'RSP1A/1B/duo ha 10 stati; per gli altri modelli usare il corrispondente indice della tabella ufficiale.
4. **Cursore manuale: usare la mappa del costruttore** (29 gradini → LNA + FI per modello e banda, dal `rsp_tcp.c` ufficiale, GPL-3 come noi: si puo' riprendere con la citazione), al posto della nostra formula a 3 stati. Poi scheda `SdrplayStages`/`SdrplayGainCard`: stato LNA (con i dB della tabella del modello), IFGR, AGC si/no, setpoint, notch, bias-T.
5. `Close` alla chiusura del programma.
6. Eventuale scelta di `minGr` esteso, `DebugEnable` per un log dell'API a richiesta.

Ogni passo si dichiara «non provato» finche' un utente con un RSP non conferma.

## Stato dei lavori (2026-11-06, dopo la ricerca)
Fatto in `SdrplayServer.cs` (3.1.2, non rilasciata), **provato solo con la DLL finta** (`tools/sdrplay/fake_sdrplay_api.c`, che ora manda anche gli eventi `GainChange` e sovraccarico) e il programma di prova `tools/sdrplay/test/GainTest`:
1. AGC `AGC_CTRL_EN`, setpoint -30, tempi 500/500/200/5 (letti correttamente dalla DLL finta).
2. Automatico: LNA di partenza 4 (limitato al massimo della banda), cambio di banda → ripartenza.
3. Manuale: mappa del costruttore a 29 gradini (`SdrplayGainTables.cs`, generata da `rsp_tcp.c`, GPL-3, citazione nel file); verificata: passo 0 → LNA 9 + FI 59, passo 28 → LNA 0 + FI 20 (RSP1A, banda VHF).
4. Automatico: scalata dell'LNA: +1 se la riduzione di FI (dal `GainChange`) resta ≥ 55 dB per 1,5 s o c'e' un sovraccarico; -1 se resta ≤ 28 dB per 30 s (ma non prima di 2 minuti da un +1); mai due cambi a meno di 1,5 s; tetto = massimo della banda.
5. `GainChange` e sovraccarichi nel log, con il conteggio degli eventi ogni 30 s (se i `GainChange` non arrivano, il log lo dira').
6. `sdrplay_api_Close` alla chiusura del programma.
**Non provato su un RSP vero:** se i `GainChange` arrivano ogni volta che l'AGC cambia la riduzione di FI; se le soglie 55 / 28 e i tempi sono quelli giusti; il comportamento reale del `CTRL_EN`; RSPdx, RSPduo, RSP2, RSP1.

