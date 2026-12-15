# SDRCrew con il Perseus: istruzioni per chi ha il Perseus

**Stato: non provato con un Perseus vero.** Ci sono due strade, entrambe provate solo con sostituti. Chi ha il Perseus ci aiuta a verificarle: sotto c'e' cosa fare e cosa mandare indietro.

## Strada 1 (la piu' semplice): collegare e basta
SDRCrew legge il Perseus direttamente dalla USB (libreria aperta libperseus-sdr di Microtelecom, dentro il programma): non servono plugin, ne' `perseususb.dll`, ne' la licenza del software V5.
1. Windows 10 o 11 a 64 bit, SDRCrew **2.8.2 o piu' recente**.
2. Il Perseus collegato via USB, con il **driver WinUSB**: e' quello installato dal software Perseus V5 di Microtelecom (se il V5 funziona sul PC, il driver c'e'). **Nessun altro programma** deve usare il Perseus.
3. Nelle schede di ricezione (**Spettro**, **Onde corte**, **DRM**, **Banda cittadina**, **HFDL**...) apri l'elenco **Dongle** e scegli **Perseus  (USB)**, poi ▶. Se non compare, chiudi e riapri la scheda.
4. La prima volta il programma carica da solo firmware e FPGA nel Perseus (4-5 secondi di attesa): e' normale.

Se compare un errore, copialo e mandalo a chi sviluppa SDRCrew. Messaggi:
- `Perseus non trovato sulla USB` cavo, alimentazione, o un altro programma lo sta usando.
- `Perseus trovato ma Windows non lo lascia aprire (libusb_open error -12)` manca il driver WinUSB: installa il software Perseus V5 oppure usa il programma Zadig scegliendo WinUSB per il Perseus.
- `Impossibile caricare il firmware nel Perseus` scollega e ricollega la scheda e riprova.

## Strada 2 (di riserva): il plugin ExtIO
Serve solo se la strada 1 non funziona. Richiede il **driver Microtelecom piu' vecchio** (quello che mette `perseususb.dll` in Windows) e il file `ExtIO_Perseus.dll` a 32 bit (lo usano SDR# e HDSDR; di solito e' nella loro cartella). Si sceglie nella scheda **Sorgenti**.

### Dettagli della strada 2
## Cosa serve
- Windows 10 o 11 a 64 bit.
- Il Perseus collegato via USB e funzionante: deve già andare con SDR#, HDSDR o il programma di Microtelecom. Se con quelli non va, qui non può andare.
- Il **driver Microtelecom** installato (da microtelecom.it, è quello che mette `perseususb.dll` in Windows).
- Il file del plugin **`ExtIO_Perseus.dll`** (a **32 bit**: è quello che usano SDR# e HDSDR per il Perseus). Di solito è dentro la cartella di SDR# o di HDSDR. Non possiamo includerlo noi: è di Microtelecom.
- SDRCrew **2.8.0 o più recente** (la prova non è ancora in una versione pubblicata: chi ti ha dato questo file ti dirà quando esce).
- **Nessun altro programma** deve usare il Perseus mentre provi (chiudi SDR#, HDSDR, ecc.).

## Prima prova (2 minuti)
1. Apri SDRCrew e vai alla scheda **Sorgenti** (gruppo «Altro» a sinistra).
2. Nel riquadro **PERSEUS** premi **Sfoglia…** e scegli `ExtIO_Perseus.dll`.
3. Premi **Prova il Perseus (8 secondi)** e aspetta. Compare un testo: **copialo tutto e mandalo a chi sviluppa SDRCrew** (anche se è un errore: è proprio quello che serve).

Se va bene il testo finisce con `TEST OK: the plug-in delivers data` e dice quanti campioni al secondo arrivano (circa 2 MS/s se il Perseus è a 2 MHz di banda). Le righe in più (`InitHW`, `OpenHW`, `SetHWLO`…) servono a capire cosa risponde il plugin.

Messaggi possibili:
- `the file is not a 32-bit DLL…` hai scelto un file a 64 bit: serve quello a 32 bit.
- `a DLL that the plug-in needs is missing…` manca il driver Microtelecom (`perseususb.dll`).
- `perseususb.dll not found…` manca il driver Microtelecom: il plugin da solo non basta, il programma si ferma subito con questo messaggio (prima restava appeso con una finestra invisibile).
- `InitHW says the receiver is not there…` il Perseus non è collegato, o il driver non lo vede.
- `OpenHW failed… another program may be using it` chiudi gli altri programmi che usano il Perseus.

## Usarlo
1. Nella scheda **Spettro** (o **Onde corte**, **DRM**, **Banda cittadina**, **HFDL**…) apri l'elenco **Dongle** e scegli **Perseus  (ExtIO)**. Se non lo vedi, riapri la scheda dopo aver aggiunto il file (o riavvia SDRCrew).
2. Premi ▶ e sintonizza una frequenza in HF, per esempio 7.100 MHz.
3. Per scegliere la **frequenza di campionamento**, l'attenuatore, il preselettore, il dither: scheda **Sorgenti** → **Impostazioni del Perseus** (apre la finestra del plugin; il Perseus dev'essere in uso da una scheda).

Cose da sapere:
- Il Perseus copre da circa 10 kHz a 40 MHz: le schede per i satelliti, la DAB, l'AIS, ecc. (VHF/UHF) non servono con lui.
- SDRCrew converte il segnale in 8 bit con un guadagno digitale lento: l'indicazione dell'S-meter è solo indicativa, non calibrata.
- Il «ppm» del dongle non si applica al Perseus (ha un oscillatore preciso).

## Se qualcosa non va, mandami
1. Il testo della **Prova** (sopra).
2. Cosa hai fatto e cosa hai visto (per esempio «si apre ma lo spettro è vuoto», «lo spettro è specchiato»).
3. Da SDRCrew: scheda **Info** → **Segnala un problema**: manda a chi sviluppa il registro del programma.

Una cosa che possiamo vedere subito: se lo spettro risulta **specchiato** (le stazioni stanno dal lato sbagliato del centro) il plugin consegna I e Q scambiati: si corregge con un'opzione, basta dirlo.

---

# SDRCrew with the Perseus: instructions for a Perseus owner (short)

**Status: not tested with a real Perseus.** Needed: Windows 10/11 64-bit, the Perseus working with SDR#/HDSDR, the Microtelecom driver installed, and the 32-bit `ExtIO_Perseus.dll` (from the SDR#/HDSDR folder). In SDRCrew 2.8.0 or newer open the **Sources** tab (group "Other") → **PERSEUS** → **Browse…** to the DLL → **Test the Perseus (8 seconds)** and send the text it shows to the developer. Then pick **Perseus (ExtIO)** in the **Dongle** list of the Spectrum tab, press ▶ and tune an HF frequency. Sample rate, attenuator and preselector are set from **Perseus settings** in the Sources tab. Close any other program using the Perseus first. If something fails, send the Test text and use **Info → Report a problem**.

## Come funziona (per chi sviluppa)
`ExtIO_Perseus.dll` è a 32 bit (carica `perseususb.dll`, anch'esso a 32 bit) e SDRCrew è a 64 bit, quindi non può caricarla. `perseus/perseus-host.exe` (sorgente: `tools/perseus/perseus-host.cs`, C# 5, compilato con il compilatore di Windows, x86) la carica, chiama `InitHW`, `OpenHW`, `SetCallback`, `SetHWLO`, `StartHW` e serve il flusso con il protocollo rtl_tcp: sposta digitalmente il segnale se la radio non arriva alla frequenza chiesta, ricampiona alla velocità chiesta dalla scheda e manda IQ a 8 bit. L'hub lo avvia come gli altri dongle (`READY <porta>` / `ERROR <testo>` su stdout, `quit` o `gui` su stdin). Tipi di campione dell'ExtIO gestiti: 16, 24, 32 bit e float. Provato con un plugin finto a 32 e 64 bit (`tools/perseus/fake_extio.c`): frequenze, ricampionamento, sintonia fuori passo e messaggi d'errore.
