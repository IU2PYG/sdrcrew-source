import json
T = []
def A(s): T.append(s)

A(r"""### SUMMARY
OTH-SW è un radar cinese over-the-horizon. È noto per operare con frequenze di ripetizione degli impulsi di 43 Hz e 86 Hz.
### DETAILS
**OTH-SW** è un radar cinese over the horizon. È noto per operare con frequenze di ripetizione degli impulsi di 43&nbsp;Hz e 86&nbsp;Hz""")

A(r"""### SUMMARY
CDMA-One, noto anche come IS-95, è stato il primo standard cellulare in assoluto basato sull'accesso multiplo a divisione di codice (CDMA). È il predecessore dello standard 1xRTT (CDMA2000/IS-2000), con cui è retrocompatibile.
### DETAILS
IS-95, comunemente noto con il nome commerciale cdmaOne, è una tecnologia cellulare digitale 2G [Review on Generations in Mobile Cellular Technology](https://citeseerx.ist.psu.edu/document?repid=rep1&type=pdf&doi=56333e725d31a4ae30541aa565d5f3f5bc003d98). C. S. Patil, R. R. Karhe, M. A. Aher; Shri Gulabrao Deokar College of Engineering Department of Electronics and Telecommunication Engineering. October 2012. Accessed 10 October 2023. Pubblicato nel 1995 da una collaborazione tra Qualcomm, Motorola e AT&T (poi Lucent), IS-95 è stata la prima importante tecnologia cellulare a usare tecniche a spettro espanso per aumentare l'efficienza spettrale, la densità di utenti e la robustezza del segnale. IS-95 usa lo spettro espanso a sequenza diretta (DSSS) per espandere un segnale da 1,2-9,6 kbps o 14,4 kbps su una larghezza di banda molto ampia, e usa la correlazione per identificare il segnale di una stazione tramite il codice assegnato e recuperare il traffico, realizzando così l'accesso multiplo a divisione di codice (CDMA). Il CDMA permette alle celle di condividere le frequenze, consentendo di costruire sistemi più densi di quanto fosse possibile con AMPS [IS-95, cdmaOne](https://www.electronics-notes.com/articles/connectivity/cdmaone-cdma2000/is95-cdmaone-technology-basics.php). Electronics Notes. Accessed 10 October 2023.. cdmaOne competeva con GSM con GPRS, una tecnologia 2G equivalente.

IS-95 esiste in due versioni in gran parte compatibili: la IS-95A pubblicata inizialmente e la successiva IS-95B, a cui si riferisce il nome cdmaOne. IS-95A offriva una velocità dati di 14,4 kbps, mentre IS-95B permetteva l'aggregazione di otto canali CDMA per ottenere 115,2 kbps. Poiché il livello fisico di IS-95A e IS-95B è identico, l'infrastruttura non è stata modificata per aggiornare le stazioni base da IS-95A a IS-95B [Evolution of Wireless Data Services: IS-95 to cdma2000](https://citeseerx.ist.psu.edu/document?repid=rep1&type=pdf&doi=defa6861796ccd03a3a294d88f2cbe92db90f17a). Douglas N. Knisely, Sarath Kumar, Subhasis Laha, Sanjiv Nanda; Lucent Technologies. October 1998. Accessed 10 October 2023.. IS-95B supporta inoltre la banda PCS a 1900 MHz, mentre IS-95A era specificato solo per la banda cellulare a 800 MHz [A Walk Through To IS-95A, IS-95B, CDMA2000, And Call Processing](https://www.geocities.ws/rahulschauhan/CDMAPrimer.htm), version 2. Rahul Chauhan. 20 June 2003. Accessed 10 October 2023..

I canali separati, modulati con codici separati, nei downlink cdmaOne vengono sintetizzati via software e sommati tra loro, creando un unico segnale largo 1,228 MHz che contiene più codici. La struttura dei codici di cdmaOne permette 64 canali per stazione base. Alcuni canali hanno scopi particolari, come la sincronizzazione del ricevitore e l'identificazione della stazione base. Nei sistemi cdmaOne il controllo di potenza è necessario sia sul downlink sia sull'uplink, per evitare che i singoli canali occupino troppe risorse. Sul downlink della stazione base, il processo di somma dei canali svolge anche il compito di assegnare a ciascun canale una certa quantità di potenza del trasmettitore. Sugli uplink trasmessi dagli abbonati, un meccanismo di controllo di potenza regola la potenza del trasmettitore dell'abbonato per mantenerla in un intervallo desiderabile quando viene ricevuta dalla stazione base. Questo processo di controllo di potenza risolve il problema near-far a cui sono soggetti i sistemi CDMA.
IS-2000, commercializzato da Qualcomm come CDMA2000 e standardizzato dall'ITU come IMT-MC, è retrocompatibile con i terminali IS-95, anche se dipende dalla configurazione radio (RC) della rete. RC1 e RC2 supportano IS-95, ma da RC3 a RC7 no[https://fcc.report/FCC-ID/OVFKWC-KX9/609589].
La maggior parte delle reti cdmaOne è stata aggiornata a CDMA2000 o spenta del tutto. LTE (4G) e 5G NR stanno sostituendo le tecnologie 2G e soprattutto 3G in Nord America [T-Mobile, Verizon, AT&T, and Sprint 2G/3G/4G LTE network shutdown dates: the sunset!](https://www.phonearena.com/news/t-mobile-verizon-att-sprint-2g-3g-4g-lte-network-shut-down-date_id134159). Daniel Petrov; PhoneArena. 22 February 2022. Accessed 10 October 2023. e in Europa [2G / 3G Network Shutdown Status and Challenges](https://www.smartviser.com/post/2g-3gnetworkshutdown). Susie Siouti; SmartViser. 9 June 2022; updated 28 April 2023. Accessed 10 October 2023.. Le reti CDMA sono particolarmente colpite dalla diminuzione delle torri cellulari disponibili. Poiché i segnali cdmaOne provenienti dal sito cellulare non utilizzato da un ricevitore appaiono come rumore, cdmaOne perde capacità man mano che più abbonati cercano di usare una singola cella, e quindi serve una quantità minima di infrastruttura per evitare la congestione [On the Optimal Base-Station Density for CDMA Cellular Networks](https://ti.rwth-aachen.de/publications/output.php?id=56&table=article&type=pdf). Stephen Hanly, Rudolf Mathar. 8 August 2002. Accessed 10 October 2023..""")

A(r"""### SUMMARY
Una tecnologia introdotta originariamente in LTE (eMBMS) che permette di trasmettere in modo efficiente lo stesso contenuto a un gran numero di utenti contemporaneamente, cioè in broadcast o multicast anziché in unicast individuale. Nel 5G la sua evoluzione viene usata per il cosiddetto LTE‑based 5G Terrestrial Broadcast.
### DETAILS
**È una tecnologia introdotta originariamente in LTE (eMBMS) che permette di trasmettere in modo efficiente lo stesso contenuto a un gran numero di utenti contemporaneamente** — cioè in broadcast o multicast anziché in unicast individuale. Nel 5G la sua evoluzione viene usata per il cosiddetto LTE‑based 5G Terrestrial Broadcast.""")

A(r"""### SUMMARY
Una variante di POCSAG/FLEX con modulazione FSK audio basata sui toni Bell 202. Si trova tipicamente come uplink/downlink verso i trasmettitori delle reti di pager.
### DETAILS
Il POCSAG può essere modulato con toni FSK audio per garantire che i modem audio possano codificarlo correttamente. Queste varianti usano mark e space in stile Bell 202 per modulare il segnale.
La larghezza di banda del segnale POCSAG originale determina quanto sia intensa la deviazione di modulazione...

negli stati del New England: usano 1000 e 2300 Hz.
Nel Midwest esistono anche il Bell 202 e una variante nota come "1300-2100". 1300-2100 serve per POCSAG a larghezza di banda estremamente ridotta...
In alcune modulazioni può avvenire anche l'inversione di fase, che produce una leggera differenza nel suono...""")

A(r"""### SUMMARY
Amplitude Modulation Signalling System (AMSS) è una tecnologia di radiotext e dati basata su DRM per le trasmissioni in AM, analoga all'RDS usato per la FM. Trasmette come sottoportante, modulando in fase la frequenza portante.
### DETAILS
**Amplitude Modulation Signalling System (AMSS)** è una tecnologia di radiotext e dati basata su [DRM](https://www.sigidwiki.com/wiki/Digital_Radio_Mondiale_%28DRM%29) per le trasmissioni in AM, analoga all'[RDS](https://www.sigidwiki.com/wiki/Radio_Data_System_%28RDS%29) usato per la [radio FM](https://www.sigidwiki.com/wiki/FM_Broadcast_Radio). Questo sistema è stato standardizzato da ETSI con ETSI TS 102 386 (basato su ITU BS.706)

AMSS è progettato per facilitare la transizione dalla radio analogica a quella digitale. Permette di fornire agli ascoltatori analogici alcune funzioni limitate di informazione sul servizio (per esempio la risintonizzazione assistita), per far loro assaggiare i miglioramenti completi offerti dalla trasmissione digitale (per esempio una qualità audio molto migliore). Inoltre aiuta i ricevitori [DRM](https://www.sigidwiki.com/wiki/Digital_Radio_Mondiale_%28DRM%29) dotati di decodificatori AM con AMSS a trovare le trasmissioni [DRM](https://www.sigidwiki.com/wiki/Digital_Radio_Mondiale_%28DRM%29) dello stesso servizio nella stessa area, o quando il ricevitore viene spostato in una nuova area.""")

A(r"""### SUMMARY
ARQ-M4-242 (noto anche come TDM 242, TDM-4, 192-TDM e ARQ-56) è un sistema telex multiplato a divisione di tempo a quattro canali. È la versione dello standard CCIR 242. Usato nei servizi aeronautici, marittimi e punto-punto.
### DETAILS
**ARQ-M4-242** (noto anche come TDM 242, TDM-2, 96-TDM e ARQ-28) è un sistema telex multiplato a divisione di tempo a quattro canali. È la versione dello standard CCIR 242. Usato nei servizi aeronautici, marittimi e punto-punto. Questo modo è stato usato dalle ambasciate cinesi, vietnamite e spagnole, oltre che da alcune stazioni delle forze militari francesi.

ARQ-M sta per Automatic Repeat reQuest, Multiplex e, come tale, ha un multiplex a divisione di tempo di due canali che usa la codifica ITA-3 a 7 bit. Spostamento FSK di 170 Hz.

Usa 87 Bd, 96 Bd, 172 Bd, 192 Bd o 200 Bd.""")

A(r"""### SUMMARY
I telecomandi Audi trasmettono brevi burst radio cifrati che portano al veicolo i dati di autenticazione. Questi burst attivano azioni come lo sblocco delle porte, l'apertura del bagagliaio o l'abilitazione dell'avviamento del motore. I sistemi Audi moderni si integrano anche con l'accesso keyless, in cui l'auto interroga la presenza della chiave quando il conducente si avvicina.
### DETAILS
I telecomandi Audi trasmettono brevi burst radio cifrati che portano al veicolo i dati di autenticazione. Questi burst attivano azioni come lo sblocco delle porte, l'apertura del bagagliaio o l'abilitazione dell'avviamento del motore. I sistemi Audi moderni si integrano anche con l'accesso keyless, in cui l'auto interroga la presenza della chiave quando il conducente si avvicina.""")

A(r"""### SUMMARY
Automatic Link Set-up (ALIS) è un sistema di collegamento automatico usato dai modem Rohde & Schwarz.
### DETAILS
**Automatic Link Set-up (ALIS)** è un sistema di collegamento automatico usato dai modem [Rohde & Schwarz](https://www.rohde-schwarz.com/en/home_48230.html). Usato nello stesso modo dell'ALE. Usa principalmente FSK a 228,66 Bd (variabile da 30 a 650 Bd) e uno spostamento FSK di 170 Hz. ALIS usa inoltre ARQ / PRP per la correzione degli errori. È stata realizzata una versione migliorata di ALIS, chiamata [ALIS-2](https://www.sigidwiki.com/wiki/Improved_Automatic_Link_Set-up_%28ALIS-2%29)

ALIS è descritto nel rapporto 551-2 dell'ITU "Reports of the CCIR 1990 - Fixed Services at Frequencies below about 30 MHz".""")

A(r"""### SUMMARY
Beta è la designazione di un servizio di segnale orario trasmesso da più stazioni VLF russe.
### DETAILS
**Beta** è la designazione di un servizio russo di segnale orario in VLF, controllato dall'All-Russian Scientific Research Institute for Physical-Engineering and Radiotechnical Metrology e gestito dalla Marina russa. Viene trasmesso più volte al giorno da 6 stazioni trasmittenti che si alternano nella trasmissione del segnale, e una sola stazione trasmette alla volta.

I sei trasmettitori Beta sono: [LINK](https://en.wikipedia.org/wiki/Beta_(time_signal)) [LINK](http://www.vlf.it/russianvlf/russianvlf.htm)

- **RJH63**, Krasnodar, Russia

- **RJH69**, Vilyeyka, vicino a Molodechno, Bielorussia

- **RJH77**, Archangelsk, Russia

- **RJH86**, Bishkek, Kirghizistan

- **RJH90**, Nizhny Novgorod, Russia

- **RAB99**, Khabarovsk, Russia

La potenza di uscita del trasmettitore è stata stimata in 1000 kW ma, a causa della bassa efficienza delle antenne elettricamente corte, la potenza irradiata può essere intorno ai 30-50 kW EIRP.""")

A(r"""### SUMMARY
BR-6028 è un modem VFT (Voice Frequency Telegraph) a diversità di frequenza e di tempo che usa 7 canali dati. A volte è noto anche come BARRIE, USA-7 o 6028.
### DETAILS
**BR-6028** è un modem VFT (Voice Frequency Telegraph) a diversità di frequenza e di tempo che usa 7 canali dati. Questo segnale era supportato dal modem BR Communications 6029C e dal modem MD-1142/UGC.

Consiste di più canali su un'unica larghezza di banda audio con un tono pilota a ~560 Hz. Usato dalle forze armate statunitensi e canadesi, oltre che da molte forze in tutto il mondo, in una speciale specifica BR-6028 in cui il segnale di ciascun canale porta le stesse informazioni ma ritardate di un secondo rispetto al precedente (cosa visibile nell'immagine della modalità ASCII). Questo aiuta la correzione degli errori. Inoltre, i canali che sono fortemente influenzati dalle condizioni di propagazione possono essere disattivati del tutto, per cui si possono vedere segnali con meno di 7 canali.

Inoltre, alcune segnalazioni hanno confermato che una variante di BR-6028 è stata usata da alcuni paesi con il Canale 2 completamente disattivato e tutti gli altri attivi.

BR-6028 usa diversi modi di modulazione. Il più comune è l'[RTTY](https://www.sigidwiki.com/wiki/Radio_Teletype_%28RTTY%29). BR-6028 è stato osservato anche con [ASCII](https://www.sigidwiki.com/wiki/ASCII), [ARQ-E](https://www.sigidwiki.com/wiki/ARQ-E%28E3%29) e Link-14.

Il modo RTTY usa tra 45 e 100 Bd, con 170 Hz di spostamento su ciascun canale. Il modo ASCII usa tra 30 e 110 Bd, con 150 Hz di spostamento su ciascun canale. L'ARQ-E è stato segnalato a 46,15 Bd con un ciclo di ripetizione di 4 caratteri, e il Link-14 a 75 Bd.

**Non si sono visti log di BR-6028 dal 2012.**""")

A(r"""### SUMMARY
CCITT è un sistema selcall a 5 toni per radio VHF/UHF.
### DETAILS
**CCITT** è un sistema selcall a 15 toni per radio VHF/UHF. CCITT sta per Consultative Committee for International Telephony and Telegraphy, che oggi è diventato l'ITU-T.

Il selcall (selective calling, chiamata selettiva) è un tipo di protocollo di squelch usato nei sistemi di radiocomunicazione, in cui le trasmissioni includono un breve burst di toni audio in sequenza. I ricevitori impostati per rispondere alla sequenza di toni trasmessa aprono lo squelch, mentre gli altri restano silenziati.

CCITT ha una durata di 100 ms per ogni tono. Ogni tono corrisponde a un numero o a una lettera, come indicato nella tabella sottostante. CCITT ha 15 toni tra cui scegliere, ma invia un burst di al massimo 5 toni. I burst vengono trasmessi subito prima di una trasmissione radio.""")

A(r"""### SUMMARY
Chinese 4+4, noto anche come 4+4 o PRC 4+4, è un modo di trasmissione multiportante. È usato dai servizi diplomatici cinesi, con la maggior parte del traffico proveniente da Pechino, Cina.
### DETAILS
**Chinese 4+4**, noto anche come **4+4** o **PRC 4+4**, è un modo di trasmissione multiportante. È usato dai servizi diplomatici cinesi, con la maggior parte del traffico proveniente da Pechino, Cina.""")

A(r"""### SUMMARY
Tre segnali FSK a 144 Bd in una larghezza di banda VFT di 3100 Hz. Pare sia stato dismesso.
### DETAILS
Tre segnali FSK a 144 Bd in una larghezza di banda VFT (Voice-Frequency Telegraphy) di 3100 Hz. Pare sia stato dismesso.

VFT (Voice-Frequency Telegraphy), cioè una tecnica che usa l'intera gamma delle frequenze vocali 300-3400 Hz per inviare più trasmissioni simultaneamente su un unico canale radio di larghezza di banda vocale, in modo da sfruttare l'intera larghezza di banda del canale.""")

A(r"""### SUMMARY
Nuovo modem MFSK russo che usa 68 MFSK (5 toni alla volta) e un inserto 8-PSK a 9000 Bd ogni secondo, largo 10 kHz. Questo segnale si trova spesso associato a CIS-3000, dove CIS-3000 funge da ALE per questo segnale e per CIS-128. È usato dai servizi diplomatici russi ed è noto con il nome non ufficiale "Perelivt".
### DETAILS
Noto anche come **Perelivt**, è un modem MFSK russo relativamente nuovo che usa 68 MFSK (5 toni per simbolo) e un inserto 8-PSK a 9000 Bd ogni secondo, largo 10 kHz. Questo segnale è usato dai servizi diplomatici russi e si trova spesso associato a CIS-3000, dove [CIS-3000](https://www.sigidwiki.com/wiki/CIS-3000) funge da ALE per questo segnale e per [CIS-128](https://www.sigidwiki.com/wiki/CIS-128). È stato visto anche precedere una selcall [Mazielka (X06)](https://www.sigidwiki.com/wiki/Mazielka_%28X06%29). Potrebbero essere inviati dallo stesso modem.

L'MFSK usa 68 toni a 100 Bd o 50 Bd. La parte MFSK dura 960 ms e l'inserto PSK dura 40 ms, per cui un singolo frame dura esattamente 1 secondo. L'inserto 8-PSK trasmette a 9000 Bd, quindi ogni volta che avviene l'inserto PSK vengono trasmessi circa 1440 bit.

Si dice anche che il numero di toni sia 64 o 66, a seconda della fonte. Non è noto se esistano diverse varianti o modi operativi di questo segnale.""")

A(r"""### SUMMARY
CIS-128 è un modo OFDM che usa 128 canali, con un canale "spento" al centro, per cui il segnale è diviso in due parti da 64 canali.
### DETAILS
**CIS-128** è un modo OFDM che usa 128 canali, con un canale "spento" al centro, per cui il segnale è diviso in due parti da 64 canali. Questo modo è stato osservato con QAM e PSK di vari tipi. Finora sono stati visti QAM-16, QAM-4 e QPSK. Ha una velocità di simbolo di circa 21 Bd su ciascun sottocanale. È stato osservato con [CIS-3000](https://www.sigidwiki.com/wiki/CIS-3000) che precede la trasmissione.

Visto anche in un modo a banda larga da 6 kHz, con velocità di simbolo doppia ma mantenendo sempre 128 canali e il canale centrale spento.""")

A(r"""### SUMMARY
CIS-40.5 (noto anche come T-206) è un segnale FSK usato negli apparati di comunicazione militari russi. Usato come canale telegrafico, cifrato.
### DETAILS
**CIS-40.5** (noto anche come T-206) è un segnale FSK usato negli apparati di comunicazione militari russi. Usato come canale telegrafico, cifrato.

CIS-40.5 si identifica per lo spostamento di 500 Hz tra le portanti FSK e per la sua velocità di 40,5 Bd (a seconda della qualità del campione, ~40 Hz).""")

A(r"""### SUMMARY
CLOVER-II è l'evoluzione di CLOVER-I, con 4 impulsi di tono e una velocità dati massima di 750 bps. Noto anche come Q-CLOVER e QUAD-CLOVER.
### DETAILS
**CLOVER-II** è l'evoluzione di [CLOVER-I](https://www.sigidwiki.com/wiki/CLOVER-I), con 4 impulsi di tono e una velocità dati massima di 750 bps. Noto anche come Q-CLOVER e QUAD-CLOVER. La velocità di simbolo è sempre 31,25 Bd. CLOVER-II è stato il risultato del lavoro di Ray Petit W7GHM e di [HAL Communications](http://www.halcomm.com/), tra cui PCI-4000, P38 e DSP-4100. Il modo è stato rilasciato alla fine del 1992 sui transceiver HAL. L'ultima unità HAL a supportare Clover II è stata la DSP4100. Bosnia e Irlanda sono stati grandi utilizzatori di Clover II.

CLOVER-II usa 4 sottoportanti a impulsi di tono larghe 125 Hz, ciascuna sfalsata di 8 ms rispetto al tono base, in modo che ogni 32 ms tutti e quattro gli impulsi di tono completino il loro ciclo. CLOVER-II usa la modulazione a spostamento di fase (PSK) o di fase-ampiezza (QAM circolare).

Per CLOVER-II sono definiti 4 canali da 500 Hz.

- Canale 1: frequenza centrale 750 Hz
- Canale 2: frequenza centrale 1250 Hz
- Canale 3: frequenza centrale 1750 Hz
- Canale 4: frequenza centrale 2250 Hz

Il canale 4 è il canale predefinito di fabbrica.

Ci sono 6 modi di modulazione principali.

| Mode | Description | Data Rate | ARQ/FEC Support |
| --- | --- | --- | --- |
| 16P4A | Modulazione a 16 fasi e 4 ampiezze (64-QAM) | 750 bps max | ARQ & FEC |
| 8P2A | Modulazione a 8 fasi e 2 ampiezze (16-QAM) | 500 bps max | ARQ & FEC |
| 8PSM | Modulazione a spostamento di fase a 8 fasi (8-PSK) | 375 bps max | ARQ & FEC |
| QPSM | Quadrature Phase-Shift Keying (QPSK) | 250 bps max | ARQ & FEC |
| BPSM | BPSK Binary Phase-Shift Keying (QPSK) | 125 bps max | ARQ & FEC |
| 2DPSM | BPSK con ridondanza a 2 canali | 62,5 bps max | FEC |""")

A(r"""### SUMMARY
Contestia, sviluppato da Nick Fedoseev (UT2UZ) nel 2005, è un modo digitale derivato da Olivia. Mira a offrire un compromesso tra velocità e prestazioni.
### DETAILS
**Contestia**, sviluppato da Nick Fedoseev (UT2UZ) nel 2005, è un modo digitale derivato da [Olivia](https://www.sigidwiki.com/wiki/Olivia). Mira a offrire un compromesso tra velocità e prestazioni.

Contestia si comporta molto bene con segnali deboli. Decodifica sotto il livello del rumore, ma Olivia lo supera comunque in questo campo di circa 1,5 - 3 dB a seconda della configurazione. Nonostante ciò, Contestia è due volte più veloce di Olivia a parità di condizioni (per esempio Contestia 8/250 è due volte più veloce di Olivia 8/250). Contestia usa una dimensione di blocco di 32 dove Olivia usa 64. Contestia usa inoltre un alfabeto modificato codificato a 6 bit.""")

A(r"""### SUMMARY
D-STAR è un protocollo vocale digitale usato dai radioamatori. A volte viene instradato via internet per le comunicazioni internazionali.
### DETAILS
**D-STAR** è un protocollo vocale digitale usato dai radioamatori. A volte viene instradato via internet per le comunicazioni internazionali.""")

A(r"""### SUMMARY
Il GPS differenziale (DGPS), noto anche come M823 DGPS e SC-104 DGPS, è un segnale di correzione supplementare usato dai ricevitori GPS per aumentare la precisione del posizionamento basato su GPS.
### DETAILS
Il **GPS differenziale (DGPS)**, noto anche come M823 DGPS e SC-104 DGPS, è un segnale di correzione supplementare usato dai ricevitori GPS per aumentare la precisione del posizionamento basato su GPS.

Il DGPS esisteva in due formati, MSK e QPSK. Il QPSK era usato nelle bande a frequenza più alta (1-3 MHz) ma la stragrande maggioranza di esse ha smesso di trasmettere, mentre i sistemi basati su MSK nella regione 284 kHz-325 kHz sono numerosi e in espansione.

Il DGPS MSK usa il Minimum Shift Keying (MSK) e ha velocità tipiche di 100 Bd o 200 Bd. Il segnale DGPS a 100 Bd ha circa 150 Hz di larghezza di banda e 50 Hz di spostamento, mentre il segnale DGPS a 200 Bd ha circa 250 Hz di larghezza di banda con 100 Hz di spostamento. Alcune segnalazioni suggeriscono che alcune stazioni DGPS operino a 300 Bd con uno spostamento di 200 Hz.

Il DGPS QPSK usava il Quadrature Phase Shift Keying (QPSK) e aveva ~330 Bd con 450 Hz di larghezza di banda.

Nota: il DGPS è stato ufficialmente dismesso negli Stati Uniti dal 30 giugno 2020. Per maggiori informazioni vedi la pagina [DGPS Discontinuance](https://www.navcen.uscg.gov/?pageName=DGPSDiscontinuance) sul sito della US Coast Guard.""")

A(r"""### SUMMARY
Metodo per trasmettere immagini digitali via radio, simile a [[WinDRM]] o [[KG-STV]]
### DETAILS
'''Una serie di problemi riscontrati con il sistema NBTV OFDM ha portato allo sviluppo di questo modo NBTV digitale. Innanzitutto, il segnale OFDM è molto difficile da sintonizzare, soprattutto per i principianti, e richiede un'estrema precisione e stabilità del transceiver. Inoltre, le immagini tendono a essere rumorose e i singoli frame possono essere rovinati dagli effetti di multipath, specialmente sulle bande più basse.

L'approccio adottato per il modo NBTV digitale è completamente diverso, sotto molti aspetti:

 Usa programmi separati per modem e codec nel trasmettitore e nel ricevitore
 Tra i moduli del programma si usa la comunicazione TCP/IP
 Il modem è un PSK a singolo tono ad alta velocità, simile allo STANAG 4285 della NATO
 È incluso un sistema di equalizzazione per compensare le variazioni del percorso ionosferico
 Si usano la compressione delle immagini wavelet e la correzione degli errori in avanti
 Offre una ricezione delle immagini completamente priva di rumore e di errori, anche sugli 80 m

Quindi niente potrebbe essere più diverso! La trasmissione consiste in un flusso di pacchetti, ciascuno contenente i dati di un piccolo numero di linee dell'immagine. La quantità di dati nel pacchetto varia in base alla complessità dell'immagine, al livello di compressione e al livello di correzione degli errori in avanti incluso, ma la dimensione del pacchetto è costante: 256 simboli più un'intestazione di 80 simboli.

Modulazione
L'NBTV digitale usa una tecnica di modulazione molto usata dai modem radio HF ad alta velocità. Una singola portante a 1500 Hz modulata in fase viene usata per inviare sia la sincronizzazione del pacchetto sia il payload. Con la modulazione BPSK, una sequenza binaria pseudocasuale (PN) apre ogni pacchetto e serve a identificare un punto esatto della trasmissione a partire dal quale i dati possono essere sincronizzati. Nel ricevitore si usa un cross-correlatore per individuare l'unico punto dell'intero messaggio in cui la sequenza coincide con la copia locale della sequenza. Il cross-correlatore lavora con uno schema noto da cercare ed è uno strumento molto potente e sensibile.

Questi modem radio usano la tecnica della sequenza PN per permettere di decodificare con precisione dati complessi ad alta velocità: l'informazione di ranging determinata dal cross-correlatore viene usata per correggere la temporizzazione dei dati ricevuti e ridurre gli errori indotti dalla ionosfera, usando un dispositivo di elaborazione del segnale chiamato 'equalizzatore'. L'equalizzatore corregge anche gli errori Doppler che influenzano la fase della portante, rendendo pratico l'uso dell'8-PSK.

L'NBTV digitale usa una sequenza PN a 31 bit presa dallo STANAG 4285, con una probabilità su due miliardi che un punteggio perfetto sia causato dal rumore. Usa 80 simboli (intervalli di tempo di modulazione) per inviare questa sequenza circa 2,5 volte. Ogni pacchetto è contenuto in un frame di 336 simboli. 256 simboli sono usati per i dati dell'immagine e le informazioni FEC. Poiché per i dati si usa il 4-PSK, ogni pacchetto potrebbe contenere 512 bit di dati immagine, ovvero una velocità dati grezza di 3047 bps. I simboli dei dati sono rimescolati secondo uno schema 8-PSK per migliorare la resistenza ai fading selettivi.

 Come il sistema STANAG 4285, anche l'NBTV digitale PSK a singolo tono può operare a 2400 baud, usando una frequenza di sottoportante di 1800 Hz. La larghezza di banda corrispondente (poco sotto i 3 kHz)
 è eccessiva per la maggior parte dei transceiver HF, ma del tutto adatta al VHF, e offre un utile miglioramento di velocità. Tuttavia, per far rientrare il segnale nella FI di un normale transceiver radioamatoriale,
 di solito si opera a 2000 baud con una sottoportante di 1500 Hz.

Modem
La sezione modem del trasmettitore o del ricevitore converte rispettivamente i dati digitali in audio PSK per il trasmettitore, oppure l'audio ricevuto in dati digitali. Il modem del ricevitore deve anche gestire la sincronizzazione e l'equalizzazione.

Ogni pacchetto trasmesso inizia con una sequenza pseudocasuale (PN) BPSK (la stessa sequenza dello STANAG 4285), che serve a sincronizzare la temporizzazione del ricevitore con l'inizio del pacchetto e fa anche da punto di misura per il software di equalizzazione del ricevitore, che misura e compensa l'offset e la deriva di frequenza, e per altro codice che compensa gli errori di temporizzazione. Il rilevamento della sequenza PN avviene con un cross-correlatore. Questa tecnica è estremamente sensibile, per cui, per quanto debole sia il segnale, la sincronizzazione del pacchetto è sicura.

Il payload del pacchetto viene trasmesso in 4-PSK, per garantire un'alta velocità dati. Con un modem a 2000 baud ci sono quasi sei pacchetti al secondo.

Codec
Poiché un sistema digitale è intrinsecamente molto meno efficiente in termini di larghezza di banda di uno analogico, per ottenere anche solo una frequenza di frame ragionevole occorre un notevole sforzo per ridurre al minimo la quantità di dati trasmessi. Si usano due strategie di codifica e decodifica (codec): una tecnica di interpolazione dei pixel e una tecnica di compressione wavelet.

Il sistema NBTV digitale offre una certa flessibilità nella dimensione dell'immagine:

 48 x 48 pixel ingrandita
 64 x 64 pixel
 96 x 96 pixel ingrandita
 128 x 128 pixel
 256 x 256 pixel

Le immagini 48 x 48 e 96 x 96 sono versioni ingrandite della dimensione immediatamente superiore.

Interpolazione
Tutte le immagini trasmesse sono quadrate (1:1) come rapporto dei pixel ma, per le tecniche di interpolazione usate, vengono generate da immagini con rapporto 4:3 e danno luogo a immagini ricevute di nuovo nel convenzionale formato orizzontale 4:3. Questo dà una compressione intrinseca a 3/4 dei dati originali. Le immagini vengono sempre visualizzate nella stessa dimensione, ma ovviamente variano in risoluzione. L'immagine in cima a questa pagina mostra il pannello di visualizzazione del ricevitore, con un'immagine di 64 x 64 pixel. L'immagine è stata ricevuta su un percorso di 500 km sugli 80 m di notte ed è completamente priva di rumore.

Compressione
Gli algoritmi standard di compressione delle immagini come JPEG, JP2 e MPEG sono progettati per risoluzioni molto più elevate di quelle usate qui e non funzionano bene con immagini così piccole (a bassa risoluzione). È stata quindi sviluppata una serie speciale di algoritmi di compressione 'Wavelet', ottimizzati per le immagini piccole. Le trasformate wavelet funzionano alla massima efficienza con immagini larghe e alte 2n (una potenza di due), cosa resa possibile dall'interpolazione al rapporto 1:1 e dalla scelta delle dimensioni delle immagini. Sono offerte tre trasformate alternative:

 Haar
 Daubechies D4
 Cohen-Daubechies-Feaveau 9/7 CDF97 (predefinita)

L'ultima è quella predefinita e in generale dà le immagini migliori. Haar è utile per immagini ad alto contrasto, come il testo. Poiché il software del trasmettitore mostra in tempo reale l'effetto della dimensione dell'immagine e della compressione, è facile scegliere la più adatta per ogni immagine. La wavelet CDF97 è usata nel sistema di compressione di immagini JPEG2000, ma è stata adattata per questa particolare applicazione. La compressione wavelet, come qualsiasi sistema di compressione di immagini, si limita a ridurre il numero di bit per pixel e richiede un ulteriore 'impacchettamento' dei bit per ottenere alti rapporti di compressione. Per comprimere i dati si usa la codifica aritmetica.'''""")

A(r"""### SUMMARY
DisplayPort è uno standard digitale usato per trasportare dati video e audio verso i monitor dei computer. Quando è in uso emette interferenze RF nella gamma 300-400 MHz.
### DETAILS
""")

A(r"""### SUMMARY
Duga (in russo: Дуга́) radar sovietico over-the-horizon, ora dismesso
### DETAILS
Duga (in russo: Дуга́), chiamato STEEL YARD o STEEL WORK dalla North Atlantic Treaty Organization, era un sistema radar sovietico over-the-horizon usato come parte della rete di radar di preallarme del sistema di difesa missilistica sovietico. Il sistema operò da luglio 1976 a dicembre 1989. Furono schierati due radar Duga operativi, uno vicino a Chernobyl e Chernihiv nella RSS Ucraina (oggi Ucraina), l'altro nella Siberia orientale. I sistemi Duga erano estremamente potenti, in alcuni casi oltre 10 MW, e trasmettevano nelle bande radio delle onde corte. Comparivano senza preavviso, trasmettendo un secco rumore di battito ripetitivo a 10 Hz, che portò gli ascoltatori delle onde corte a soprannominarlo Russian Woodpecker (il picchio russo).""")

A(r"""### SUMMARY
Europäische Funk-Rundsteuerung (EFR) Teleswitch (European Radio Ripple Control GmbH (ERA) Teleswitch) è un sistema di gestione dell'energia che funziona via radio a onde lunghe. Usa due trasmettitori in Germania e uno in Ungheria. Noto anche come DCF39, DCF49 e HGA22.
### DETAILS
**Europäische Funk-Rundsteuerung (EFR) Teleswitch** (European Radio Ripple Control GmbH (ERA) Teleswitch) è un sistema di gestione dell'energia che funziona via radio a onde lunghe. Il sistema è gestito da European Radio Ripple Control GmbH.

Usa due trasmettitori in Germania e uno in Ungheria, e copre gran parte dell'Europa centrale. Noto anche come DCF39, DCF49 e HGA22, i trasmettitori della rete.

Usa modulazione FSK con 340 Hz di spostamento a 200 bps ASCII""")

A(r"""### SUMMARY
Ethernet Over Powerline è un modo alternativo di portare i cavi ethernet tramite una serie di adattatori che si inseriscono nelle prese e possono essere collegati direttamente al router, invece di far passare i cavi da un capo all'altro di un edificio. Crea la modulazione Pulse-Amplitude usata da ethernet, sulle onde RF, e può raggiungere una larghezza di banda di 60 MHz a seconda di certe condizioni. Può causare enormi interferenze in HF e nella VHF bassa.
### DETAILS
Ethernet over powerline è un metodo per usare il cablaggio della rete elettrica per le reti locali. Può causare gravi interferenze in HF, nella VHF bassa e possibilmente nelle gamme di frequenza MF e LF.""")

A(r"""### SUMMARY
Fast Low-latency Access with Seamless Handoff Orthogonal Frequency Division Multiplexing (FLASH-OFDM) è una tecnologia di accesso dati mobile sviluppata da Flarion.
### DETAILS
**Fast low-latency access with seamless handoff orthogonal frequency division multiplexing** (FLASH-OFDM) usa MC-CDMA, una modulazione che combina le caratteristiche di OFDM e CDMA, introdotta intorno al 2005. In particolare, il tipo di tecnologia MC-CDMA usato è detto FH-OFDMA. La rete FLASH-OFDM è un sistema di comunicazioni mobili basato su IP sviluppato da Flarion. Questa rete è stata realizzata nella banda dei 450 MHz in alcune regioni d'Europa tra cui Finlandia, Slovacchia e Germania, in sostituzione dei segnali NMT-450 e C-Net C450, prima di essere definitivamente spenta intorno al 2015. Alcuni servizi FLASH-OFDM sono esistiti negli Stati Uniti per un breve periodo (2009).

Flarion pubblicizzava FLASH-OFDM con velocità di 1 Mbps in downlink in uno spettro FDD di 1,25 MHz, con picchi di burst in downlink di 3,2 Mbps, e 300-500 kbps in uplink con picchi di burst in uplink di 900 kbps.

MC-CDMA è un termine generico che descrive i sistemi con caratteristiche sia multiportante, come l'OFDM, sia CDMA. FLASH-OFDM usa il salto di frequenza veloce all'interno di un canale OFDM (FH-OFDMA), in cui a ogni utente viene assegnato un tono diverso a ogni simbolo.""")

A(r"""### SUMMARY
FSK441 è un modo di comunicazione meteor scatter ad alta velocità. FSK441 usa una velocità di 441 Bd.
### DETAILS
**FSK441** è un modo di comunicazione meteor scatter ad alta velocità. FSK441 usa una velocità di 441 Bd.
Distanza massima di propagazione: 2.250 km

La trasmissione in FSK441 è pensata per trasmettere lo stesso messaggio più e più volte, per dare ai segnali la possibilità di rimbalzare su un buon meteorite che attraversa l'atmosfera.

Quando si riceve FSK441 da operatori lontani, i segnali arrivano con burst di lunghezza e intensità variabili. Alcuni possono durare fino a 10 secondi, altri appena poche centinaia di millisecondi.

FSK441 è generalmente usato sulle bande radioamatoriali dei 2 metri e dei 70 centimetri.""")

A(r"""### SUMMARY
Golay-Teleprinting Over Radio (G-TOR) è uno standard FSK proprietario sviluppato da Kantronics Inc. e usato da radioamatori, forze armate (Irish Air Corps/Navy, esercito messicano) e agenzie governative (ICRC).
### DETAILS
**Golay-Teleprinting Over Radio (G-TOR)** è uno standard proprietario sviluppato da Kantronics Inc. e usato da radioamatori, forze armate (Irish Air Corps/Navy, esercito messicano) e agenzie governative (ICRC). G-TOR opera a una velocità di canale radio di 100, 200 o 300 Bd. La qualità del canale radio determina la velocità effettiva adattata. L'Irlanda è stata una grande utilizzatrice di G-TOR.

G-TOR è un protocollo quasi tre volte più veloce del [PACTOR](https://www.sigidwiki.com/wiki/PACTOR_I) e incorpora funzioni come la correzione degli errori in avanti Golay, l'interleaving a frame completo, la compressione dati Huffman al volo (con run-length encoding), gli acknowledgment fuzzy (per la tolleranza agli errori), un lungo ciclo ARQ di 2,4 secondi e una velocità di trasmissione basata sulla qualità del collegamento. Tutto ciò si combina per minimizzare gli effetti del rumore atmosferico, dando un modo robusto.

G-TOR si è basato in parte sui concetti descritti nella serie di documenti MIL-STD-188-100 e su un protocollo ideato da M.Golay, usato dalla sonda spaziale Voyager per inviare sulla Terra le immagini di Saturno e Giove.

G-TOR cerca di eseguire tutte le trasmissioni a 300 baud, ma scende a 200 baud se si incontrano difficoltà e infine a 100 baud.""")

A(r"""### SUMMARY
Proviene dai satelliti geostazionari GOES 16 e GOES 17. Ritrasmette informazioni sui livelli dell'acqua, sui fulmini e altre informazioni.
### DETAILS
""")

A(r"""### SUMMARY
Il GRAW DFM-09 effettua misure di temperatura, umidità, pressione atmosferica, direzione e velocità del vento.
### DETAILS
'''Dal sito dell'azienda:

Il modernissimo DFM-09 è una delle radiosonde più leggere e più piccole sul mercato ed è anche una delle radiosonde più usate al mondo. È stato progettato per la misura precisa e affidabile di temperatura, umidità, pressione atmosferica, direzione e velocità del vento. È facile da usare, il che lo rende lo strumento ideale per i sondaggi quotidiani.
'''""")

A(r"""### SUMMARY
HD Radio è un formato radiofonico digitale proprietario trasmesso in Nord America, di solito come bande laterali di portanti analogiche. Questa è l'implementazione di HD Radio in banda FM.
### DETAILS
[HD Radio (AM)](https://www.sigidwiki.com/wiki/HD_Radio_%28AM%29) | [HD Radio (FM)](https://www.sigidwiki.com/wiki/HD_Radio_%28FM%29)

**iBiquity HD Radio** è un formato radiofonico digitale proprietario trasmesso in Nord America, di solito come bande laterali di portanti analogiche. Questa è l'implementazione di HD Radio in banda FM. Questo sistema esiste sia sulle bande [FM](https://www.sigidwiki.com/wiki/FM_Broadcast_Radio) sia su quelle [AM](https://www.sigidwiki.com/wiki/Amplitude_Modulation_%28AM%29). Il sistema è stato sviluppato da iBiquity, che è stata acquisita da DTS nel 2016.""")

A(r"""### SUMMARY
L'osservatorio HIPAS (HIgh Power Auroral Stimulation) era una struttura di ricerca costruita per studiare la ionosfera e la sua influenza sulle radiocomunicazioni. Si trovava a 25 miglia a est di Fairbanks, Alaska, nell'area del Fairbanks North Star Borough.
### DETAILS
- 1986-2007
- Gestito dall'University of California, Los Angeles
- A volte usava anche il [LIDAR](https://www.sigidwiki.com/wiki/LIDAR) (frequenza sconosciuta)""")

A(r"""### SUMMARY
HyperFix era un sistema di radionavigazione sviluppato da Racal. Era usato da imbarcazioni e navi. È stato in gran parte abbandonato a favore del GPS differenziale.
### DETAILS
**HyperFix** era un sistema di radionavigazione sviluppato da Racal. Era usato da imbarcazioni e navi. È stato in gran parte abbandonato a favore del GPS differenziale

3 modi:
- Iperbolico
- Circolare
- Combinato""")

A(r"""### SUMMARY
Le interferenze RF di un piano a induzione vicino possono a volte essere scambiate per una vera trasmissione LF o VLF.
### DETAILS
Le interferenze RF di un piano a induzione possono a volte comparire nella gamma LF o VLF, dove possono sembrare una vera trasmissione. È improbabile che irradi in modo molto efficiente, quindi quando lo si incontra la sorgente è probabilmente vicina.

Questo esempio proviene da un piano a induzione AEG. Mostra il tipico comportamento del controllo di potenza. Ai livelli di potenza più bassi la potenza è controllata tramite il duty cycle on/off. Ai livelli di potenza più alti la potenza è apparentemente controllata variando la frequenza, il che probabilmente cambia la corrente in un circuito risonante.


**Attenzione:** posizionare un'antenna sopra o molto vicino a un piano a induzione può danneggiare il ricevitore. Se vuoi analizzare il tuo piano a induzione, tieni l'antenna a una distanza di sicurezza.""")

A(r"""### SUMMARY
ISDB-T (Integrated Services Digital Broadcasting – Terrestrial) è un nuovo tipo di sistema di trasmissione digitale per fornire servizi audio, video e multimediali. Il sistema ISDB-T è stato standardizzato dall'Association of Radio Industries and Businesses (ARIB) in Giappone. ISDB-T usa un metodo di modulazione detto Band Segmented Transmission (BST) OFDM.
### DETAILS
[Category:Requested](https://www.sigidwiki.com/wiki/Category%3ARequested)""")

A(r"""### SUMMARY
D-AMPS, noto anche come IS-54 e IS-136, è uno standard di telefonia mobile di seconda generazione (2G) che si sviluppa a partire dall'AMPS analogico, uno standard 1G. Questo sistema è noto colloquialmente anche come TDMA.
### DETAILS
**Digital Advanced Mobile Phone System (D-AMPS)**, noto anche come IS-54 e IS-136, è uno standard di telefonia mobile di seconda generazione (2G). D-AMPS, che è uno sviluppo dello standard 1G analogico AMPS, ha permesso una transizione graduale da AMPS usando i canali e le bande esistenti.

D-AMPS usa la modulazione π/4 DQPSK. In D-AMPS viene usata la stessa canalizzazione FDMA di AMPS; tuttavia, ogni canale da 30 kHz è diviso in tre intervalli di tempo con TDMA, consentendo 3 utenti per portante e aumentando il numero di utenti possibili sul sistema.

IS-136 è uno sviluppo di IS-54 che aggiunge un canale di controllo digitale TDMA (DCCH) aggiuntivo, che usa π/4 DQPSK, al contrario dell'FSK usato nel canale di controllo di IS-54 e dell'AMPS analogico. Inoltre IS-136 include altre funzioni, tra cui sicurezza e SMS.

IS-54 era progettato solo per la banda cellulare AMPS (850 MHz), mentre IS-136 può operare sia sulla banda cellulare (850 MHz) sia su quella PCS (1900 MHz). Negli anni '90, fino ai primi anni 2000, AT&T Wireless e altri operatori wireless nordamericani usavano IS-136 per il 2G e lo commercializzavano come "Digital PCS".""")

A(r"""### SUMMARY
Segnale dati che si ritiene provenga dalle forze armate/dalla marina giapponesi
### DETAILS
Segnale dati che si ritiene provenga dalle forze armate/dalla marina giapponesi. Anche se vengono usati 8 canali, in realtà si tratta di due canali FSK duplicati con Orthogonal Frequency-Division Multiplexing (OFDM) sugli altri 6 canali, per un'elevata ridondanza.

Il segnale è formato da due canali FSK-2 indipendenti che vengono raddoppiati secondo uno schema incrociato. Tutti e quattro i canali usano il codice Manchester e, con uno sfasamento temporale tra i due canali, sono formati usando OFDM.""")

A(r"""### SUMMARY
JT65 è un protocollo di comunicazione per QSO radioamatoriali sviluppato da [https://en.wikipedia.org/wiki/Joseph_Hooton_Taylor_Jr Joe Taylor, K1JT]. JT65 ha 3 sottomodi: JT65A, JT65B e JT65C. Il sottomodo più popolare di JT65 è JT65A. JT65 prende il '65' dai 65 toni che usa.
### DETAILS
**JT65** è un protocollo di comunicazione per QSO radioamatoriali sviluppato da [Joe Taylor, K1JT](https://en.wikipedia.org/wiki/Joseph_Hooton_Taylor_Jr). JT65 ha 3 sottomodi: JT65A, JT65B e JT65C. Il sottomodo più popolare di JT65 è JT65A. JT65 prende il '65' dai 65 toni che usa.

Ogni trasmissione inizia a t = 1 s dopo l'inizio di un minuto UTC e termina a t = 47,8 s. Ogni trasmissione deve iniziare entro i primi 4 secondi del minuto per poter essere decodificata. Più stazioni trasmettono sulla stessa portante usando sia metodi FDM sia TDM. Le stazioni che iniziano il collegamento scelgono il minuto pari o dispari per trasmettere, e le stazioni che rispondono trasmettono nel minuto opposto.

Un tono di sincronismo (basso) segna il limite inferiore del segnale di ciascuna stazione. Il tono di sincronizzazione è a 1270,5 Hz. La stazione che inizia il collegamento è responsabile della scelta di un offset che non entri in conflitto con il segnale di un'altra stazione. JT65 usa 126 intervalli di tempo contigui, ciascuno lungo 0,372 s (4096 campioni a 11025 campioni al secondo). In ogni intervallo la forma d'onda è una sinusoide ad ampiezza costante a una di 65 frequenze predefinite, e i cambi di frequenza tra gli intervalli avvengono in modo continuo in fase.""")

A(r"""### SUMMARY
Il dispositivo di sicurezza della trasmissione KY57/58/68 è progettato per proteggere la trasmissione di voce o dati sotto forma di toni audio.  Usa la modulazione CVSD come Securenet.
### DETAILS
[LINK](https://www.prc68.com/I/KY57.shtml)""")

A(r"""### SUMMARY
Logic Trunked Radio è un formato radio trunked analogico sviluppato da EF Johnson Company.
### DETAILS
A differenza della maggior parte dei formati radio trunked, comprese le varianti analogiche come Passport, MPT1327 ecc., LTR non ha un canale di controllo. Tuttavia, ogni ripetitore ha il proprio controller e deve fare rapporto a un controller master.""")

A(r"""### SUMMARY
Band 88 FDD
### DETAILS
""")

A(r"""### SUMMARY
MD-674, noto anche come Wireline FSK, è un modem FSK militare statunitense molto vecchio, degli anni '60. Usa 85 Hz di spostamento FSK. Sono state registrate velocità di 50 Bd, 75 Bd, 100 Bd e 150 Bd. Non si vede più oggi.
### DETAILS
MD-674, noto anche come Wireline FSK, è un modem FSK militare statunitense molto vecchio, degli anni '60. Usa 85 Hz di spostamento FSK. Sono state registrate velocità di 50 Bd, 75 Bd, 100 Bd e 150 Bd. Non si vede più oggi.

Il modem MD-674 è progettato per uscire su un circuito filare VFT a 4 canali, quindi il suo uso non è nella trasmissione wireless ma nelle trasmissioni cablate su circuiti telefonici. L'[MD-522](https://www.sigidwiki.com/wiki/MD-522) è la versione wireless di questo segnale, progettata per trasmettere con un trasmettitore e un ricevitore a radiofrequenza.""")

A(r"""### SUMMARY
Popolare analizzatore d'antenna tra i radioamatori e simili. La potenza di uscita è di soli ~20 mW, quindi se lo si sente la sorgente è vicina. Altri modelli MFJ possono essere simili.
### DETAILS
La linea di analizzatori d'antenna di MFJ è estremamente popolare, in parte per la sua semplicità e facilità d'uso. Una funzione è la possibilità di collegare un'antenna e farsi un'idea approssimativa della sua frequenza centrale e della larghezza di banda utilizzabile, tra le altre cose. Questo rende necessaria l'iniezione di un piccolo segnale per effettuare queste misure, che può essere udito nelle vicinanze.""")

A(r"""### SUMMARY
MMP-4800 era un protocollo MDT (Mobile Data Terminal) sviluppato dall'azienda canadese Mobile Data International (MDI) nel 1982 per i suoi Mobile Data Terminal. Usato dalla sicurezza pubblica e dalle industrie commerciali. Dismesso.
### DETAILS
**MMP-4800** era un protocollo MDT (Mobile Data Terminal) sviluppato dall'azienda canadese Mobile Data International (MDI) nel 1982. Usato dalla sicurezza pubblica e dalle industrie commerciali. Dismesso.

Trasmetteva a 4800 bps, aveva funzionalità bidirezionale e occupava un canale vocale UHF/VHF da 25 kHz, oppure una banda laterale da 12,5 kHz.

Tra gli utenti c'erano la Polizia svedese, i Vigili del fuoco di Phoenix e altre aziende commerciali.

Quando MDI fu acquistata da Motorola nel 1988, Motorola decise di abbandonare il protocollo MMP-4800 di MDI a favore del proprio protocollo [MDC-4800](https://www.sigidwiki.com/wiki/MDC-4800).""")

A(r"""### SUMMARY
Motorola MOSCAD è la versione FSK di Motorola dello SCADA per l'acquisizione dati.
### DETAILS
#REDIRECT [Supervisory Control And Data Acquisition (SCADA)](https://www.sigidwiki.com/wiki/Supervisory_Control_And_Data_Acquisition_%28SCADA%29)

Dato che esistono circa un miliardo di forme di SCADA, che vanno da brevi burst AFSK al PSK e oltre, questo è anche un esempio del modo in cui Motorola realizza lo SCADA.""")

A(r"""### SUMMARY
MSF è una stazione di segnale orario ad Anthorn, Regno Unito, che trasmette il riferimento orario nazionale del Regno Unito
### DETAILS
**MSF**, in precedenza noto anche come **Rugby clock**, è una stazione di segnale orario ad Anthorn, Regno Unito. Trasmette il riferimento orario nazionale del Regno Unito, mantenuto dal National Physical Laboratory (NPL). La potenza trasmessa è di circa 15 kW EIRP. Il segnale è utilizzabile in gran parte dell'Europa settentrionale e occidentale, mentre la ricezione fuori dall'Europa può essere più difficile. Le informazioni di ora e data sono codificate nella lunghezza dei marcatori dei secondi a on-off keying.

Il segnale MSF può essere confuso con [WWVB](https://www.sigidwiki.com/wiki/WWVB) e [JJY-60](https://www.sigidwiki.com/wiki/JJY). Può essere identificato usando un decodificatore oppure, se non ne è disponibile uno, la posizione del ricevitore spesso fornisce un indizio su quale segnale sia stato sentito.""")

A(r"""### SUMMARY
Narrow-Bandwidth Television (NBTV).
### DETAILS
**Narrow-Bandwidth Television (NBTV)** è un modo TV analogico open source sviluppato per i radioamatori dalla Narrow-bandwidth Television Association.""")

A(r"""### SUMMARY
Chiave auto con apertura wireless a rolling code.
### DETAILS
Chiave auto con apertura wireless a rolling code.""")

A(r"""### SUMMARY
Collegamento FSK diplomatico nordcoreano, uso diplomatico in radioteletype. Noto anche come DPRK-FSK, KRE-FSK, DPRK-ARQ e KEGURI. Ha un modo a flusso FEC e un modo ARQ a burst.
### DETAILS
**Collegamento FSK diplomatico nordcoreano**, uso diplomatico in radioteletype. Noto anche come DPRK-FSK, KRE-FSK, DPRK-ARQ e KEGURI. Ha un modo a flusso FEC e un modo ARQ a burst.

Il modo ARQ FSK ha due velocità, 600 Bd e 1200 Bd, ed entrambe hanno uno spostamento di 600 Hz. Il modo FSK a 600 Bd ha una lunghezza di pacchetto di 217 ms (323 ms di pausa), con 130 bit per pacchetto. Il modo a 1200 Bd ha una lunghezza di pacchetto di 210 ms (290 ms di pausa) con 264 bit per pacchetto.

Il modo FEC FSK a flusso continuo usa 600 Bd e 600 Hz di spostamento. È stata osservata anche una variante invertita.""")

A(r"""### SUMMARY
OFDM NBTV è una tecnica analogica, anzi è anche un vero design Fuzzy. La tecnica di trasmissione usata è piuttosto diversa dalla TV convenzionale
### DETAILS
'''OFDM NBTV è una tecnica analogica, anzi è anche un vero design Fuzzy. La tecnica di trasmissione usata è piuttosto diversa dalla TV convenzionale: ogni linea viene trasmessa separatamente, ma tutte le linee vengono inviate nello stesso momento, su una frequenza leggermente diversa. Poiché trasmettitore e ricevitore operano esattamente alla stessa velocità, controllata dalla scheda audio del computer, non servono impulsi di sincronismo per allineare l'immagine; anzi non c'è alcun meccanismo di sincronizzazione automatica: semplicemente non è necessario.

La modulazione su ciascuna delle molte portanti è una FM molto stretta (pochi Hz), per la migliore reiezione del rumore, e la larghezza di banda complessiva di trasmissione è di soli 2 kHz, per cui si possono usare un trasmettitore e un ricevitore SSB.
Questi modi sono Fuzzy Modes, il che significa che, anche se il computer campiona le immagini per la trasmissione e la visualizzazione, i segnali sono sostanzialmente di natura analogica e al ricevitore le immagini vengono presentate senza decisioni di decodifica o interpretazione da parte del computer: vengono interpretate a occhio e dal cervello al ricevitore. Ciò significa che i segnali sono intrinsecamente molto immuni al rumore e restano utilizzabili nonostante interferenze ed effetti di propagazione, finché non sfumano nel rumore.

Il design è molto versatile e si possono usare fotografie fisse (come una presentazione di diapositive), immagini GIF animate, filmati AVI e molti tipi diversi di video dal vivo, comprese 'web cam', schede di acquisizione video, fotocamere digitali, schermate di altri software e persino TV dal vivo (fast scan), anche se in questo caso viene trasmesso solo un frame su molti. Una tecnica 'drag-and-drop' rende tutto questo molto facile.

Limitazioni

A causa della bassa larghezza di banda, non è possibile inviare immagini in movimento in tempo reale. Ogni frame dell'immagine richiede da uno a nove secondi per essere trasmesso, a seconda del modo usato. Tuttavia il segnale ricevuto può essere registrato e poi riprodotto più velocemente per un effetto molto realistico. Si usano file in formato .AVI standard e i trasmettitori possono anche ritrasmettere registrazioni precedenti. Le immagini possono anche essere post-elaborate per la riduzione del rumore e un effetto di movimento fluido. La qualità delle immagini in movimento è tale che non si crederebbe mai che le immagini contengano solo 48 o 72 linee!

Sulle bande HF più basse, specialmente con condizioni NVIS (forte fading e ricezione multipath), le prestazioni peggiorano perché rumore e strisce colorate invadono l'immagine. Il modo colore 96 x 72 pixel è il più colpito. Tuttavia, sulle bande più alte e in VHF le immagini sono superbe.

Un'altra limitazione è che i requisiti di sintonia sono piuttosto rigidi: NON si può usare un apparato a VFO, semplicemente non è abbastanza stabile. La maggior parte dei moderni transceiver sintetizzati va bene se usata con cura. La sintonia deve essere entro 1 Hz dalla trasmissione. In VHF il segreto è usare transceiver FM, evitando così completamente il problema.

I modi OFDM NBTV

In totale ci sono cinque modi, due in bianco e nero e tre a colori. C'è una certa compatibilità tra i modi B&N e quelli a colori, per cui si capisce presto quale viene trasmesso. Ci sono due diverse risoluzioni d'immagine: 48 x 48 pixel a bassa risoluzione (più veloce e più robusta) e 96 x 72 pixel a risoluzione modesta, che ovviamente è più lenta ma dà più dettaglio all'immagine. È prevista una speciale versione compressa solo a colori 96 x 72 pixel: offre una frequenza di frame doppia rispetto al normale modo a colori 96 x 72, ma è adatta solo alle bande più alte e al VHF. L'immagine a destra qui sotto mostra una tipica ricezione a colori 48 x 48.

 48 x 48 bassa risoluzione B&N e colore RGB per condizioni NVIS
 96 x 72 risoluzione modesta B&N e colore RGB per l'uso in HF
 96 x 72 risoluzione modesta colore RGGB compresso per VHF '''""")

A(r"""### SUMMARY
Segnale telefonico mobile digitalizzato via satellite Orbcomm intercettato sulle Hawaii, prima di un passaggio di NOAA 19.
### DETAILS
Vedi anche: [Orbcomm](https://www.sigidwiki.com/wiki/Orbcomm)""")

A(r"""### SUMMARY
PACTOR IV è l'iterazione più recente della serie PACTOR, evoluzione di PACTOR I-III. È da 1,5 a 3 volte più veloce di PACTOR III e ha 10 livelli di velocità.
### DETAILS
Serie PACTOR: [PACTOR I](https://www.sigidwiki.com/wiki/PACTOR_I) - [PACTOR II](https://www.sigidwiki.com/wiki/PACTOR_II) - [PACTOR III](https://www.sigidwiki.com/wiki/PACTOR_III) - [PACTOR IV](https://www.sigidwiki.com/wiki/PACTOR_IV)

**PACTOR IV** è l'iterazione più recente della serie PACTOR, evoluzione di PACTOR I-III. È da 1,5 a 3 volte più veloce di PACTOR III e ha 10 livelli di velocità.

È uno standard proprietario sviluppato da SCS GmbH & Co. KG, Hanau, Germania. Questo modo è usato esclusivamente nella serie di modem dati per onde corte P4dragon di SCS. I modem della serie P4dragon sono tutti retrocompatibili con PACTOR I-III e, come PACTOR II e III, usano il SELCALL di PACTOR I per stabilire i collegamenti con altri modem.

PACTOR è usato da molti gruppi, tra cui [Sailmail](http://www.sailmail.com/), con cui i naviganti inviano e ricevono e-mail. È usato anche dai radioamatori, da agenzie governative e diplomatiche e persino da ONG.

| PACTOR IV's 10 Speed Modes | PACTOR IV's 10 Speed Modes | PACTOR IV's 10 Speed Modes | PACTOR IV's 10 Speed Modes |
| --- | --- | --- | --- |
| Speedlevel | Modulation | Gross rate | Net rate [bps] |
| 1 | 2-Tone-Chirp | 113 | 46,9 |
| 2 | DQPSK, Spread-16 | 225 | 85,32 |
| 3 | DQPSK, Spread-16 | 225 | 147,2 |
| 4 | DQPSK, Spread-8 | 450 | 300,8 |
| 5 | BPSK | 1800 | 433,1 |
| 6 | BPSK | 1800 | 1096,5 |
| 7 | QPSK | 3600 | 2199,5 |
| 8 | 8-PSK | 5400 | 3304,5 |
| 9 | 16-QAM | 7200 | 4407,5 |
| 10 | 32-QAM | 9000 | 5512,5 |""")

A(r"""### SUMMARY
PLUTO II è un radar Over The Horizon situato nella Sovereign Base Area appena fuori dalla RAF Akrotiri a Cipro. PLUTO II è molto attivo in Europa.
### DETAILS
**PLUTO II** è un radar Over The Horizon situato nella UK Sovereign Base Area appena fuori dalla base della [RAF Akrotiri](http://en.wikipedia.org/wiki/RAF_Akrotiri) a Cipro. Usa FMCW (Frequency Modulated Continuous Wave). PLUTO è stato osservato con velocità di sweep di 25 e 50 sweep/sec, a volte anche 12,5 sweep/sec.

50 sweep/sec con 20 kHz di larghezza di banda è il modo più usato. 25 sweep/sec con 20 kHz di larghezza di banda è usato abbastanza spesso quando le condizioni di propagazione sono buone, specialmente sulle frequenze più alte. Il modo a 12,5 sweep/sec è raro e di solito è usato con 40 kHz di larghezza di banda. Possono esistere altre velocità di sweep, larghezze di banda e loro combinazioni.

Come alcuni altri radar OTH, PLUTO II può far funzionare più fasci contemporaneamente su più frequenze.

PLUTO II può essere confuso con il [radar 29B6 'Kontayner'](https://www.sigidwiki.com/wiki/29B6_%27Kontayner%27_OTH_Radar) ma si distingue per la larghezza di banda maggiore, la diversa velocità di sweep e il suono più "morbido". L'analisi del segnale rivelerà il funzionamento FMCW.""")

A(r"""### SUMMARY
Un radar primario (PSR, Primary Surveillance Radar) è un sensore radar convenzionale che illumina una vasta porzione di spazio con un'onda elettromagnetica e riceve le onde riflesse dai bersagli presenti in quello spazio.
### DETAILS
Un radar primario (PSR, Primary Surveillance Radar) è un sensore radar convenzionale che illumina una vasta porzione di spazio con un'onda elettromagnetica e riceve le onde riflesse dai bersagli presenti in quello spazio. Il termine si riferisce quindi a un sistema radar usato per rilevare e localizzare bersagli potenzialmente non cooperativi. È specifico del campo del controllo del traffico aereo, dove si contrappone al radar secondario, che riceve informazioni aggiuntive dal transponder del bersaglio.""")

A(r"""### SUMMARY
Segnale usato per i giocattoli radiocomandati (RC).
### DETAILS
Segnale usato per i giocattoli radiocomandati (RC).""")

A(r"""### SUMMARY
RAC-ARQ, noto anche come MEROD e RACAL-ARQ, è un sistema di telescrivente di Racal, usato nei dispositivi MEROD. MEROD sta per Message Entry and Read Out Device. Non si vede dal 2010.
### DETAILS
**RAC-ARQ**, noto anche come MEROD e RACAL-ARQ, è un sistema di telescrivente di Racal, usato nei dispositivi MEROD. MEROD sta per Message Entry and Read Out Device. Non si vede dal 2010.""")

A(r"""### SUMMARY
RSDN-20, noto anche come Alpha, è un sistema russo di radionavigazione iperbolica. Si presume sia usato per navi, sommergibili e aerei russi nell'emisfero settentrionale, forse in tutto il mondo.
### DETAILS
**Radioteknicheskaya Sistema Dal'ney Navigatsii**, noto anche come **RSDN-20** e con la designazione **Alpha**, è un sistema russo di radionavigazione iperbolica. Si presume sia usato per navi, sommergibili e aerei russi nell'emisfero settentrionale, forse in tutto il mondo. Queste trasmissioni sono tra quelle di frequenza più bassa di origine umana al mondo. Il nome russo significa "sistema radiotecnico di navigazione a lungo raggio". Si dice che il sistema RSDN-20 abbia una portata di 10000 km e un errore di posizione da 2,5 a 7 km.

I trasmettitori RSDN-20 si trovano a Novosibirsk, Krasnodar e Khabarovsk in Russia. Esistono altri due trasmettitori a Revda e Seyda, ma non sono più operativi.""")

A(r"""### SUMMARY
L'identificazione a radiofrequenza (RFID) usa campi elettromagnetici per identificare e tracciare automaticamente etichette (tag) applicate agli oggetti. I tag contengono informazioni memorizzate elettronicamente. I tag passivi raccolgono energia dalle onde radio di interrogazione di un lettore RFID vicino.
### DETAILS
L'identificazione a radiofrequenza (RFID) usa campi elettromagnetici per identificare e tracciare automaticamente etichette (tag) applicate agli oggetti. I tag contengono informazioni memorizzate elettronicamente. I tag passivi raccolgono energia dalle onde radio di interrogazione di un lettore RFID vicino. I tag attivi hanno una fonte di alimentazione locale, come una batteria, e possono operare a centinaia di metri dal lettore RFID. A differenza di un codice a barre, il tag non deve trovarsi nella linea di vista del lettore, quindi può essere incorporato nell'oggetto tracciato. L'RFID è un metodo per l'Automatic Identification and Data Capture (AIDC).""")

A(r"""### SUMMARY
Noto anche come F06, è un sistema di trasmissione unidirezionale con correzione degli errori, usato da una delle agenzie di intelligence russe per consegnare messaggi ai propri agenti all'estero secondo orari fissi.
### DETAILS
Questo modo è noto anche con la designazione **F06** e in passato anche come **FSK 42d** [LINK](http://www.signalshed.com/docs/ENIGMA%202000%20Active%20Stations%20List%20V1.3.pdf.) È un sistema di trasmissione unidirezionale con correzione degli errori, usato da una delle agenzie di intelligence russe per consegnare messaggi ai propri agenti all'estero secondo orari fissi.

Di questo sistema sono noti due sottomodi: **F06** e **F06a**. F06 trasporta messaggi composti da gruppi di 5 cifre, mentre F06a trasporta un file con nome. Il contenuto di questi messaggi e file è cifrato, ma i dati di intestazione come il numero di serie del messaggio, la lunghezza, l'ID del destinatario e la data possono essere decodificati. Non tutte le trasmissioni contengono messaggi reali, e alcune trasmissioni possono contenere più di un messaggio.

Questo modo trasmette secondo orari fissi, costituiti da tre trasmissioni distanziate di 10 minuti per F06 e di 15 minuti per F06a. Ogni trasmissione successiva avviene su una frequenza da 500 kHz a 3 MHz più alta o più bassa, di solito più bassa. Ogni trasmissione dura 6-8 minuti, ripetendo i dati in continuazione, e ogni ripetizione è seguita da 256 bit a zero.""")

A(r"""### SUMMARY
Il modem MFSK MHF-50 di Saab Grintek Technologies in Sudafrica è un modem dati che usa RTTY, 2-FSK e 33-MFSK per trasmettere i dati
### DETAILS
Il **modem MFSK MHF-50** di Saab Grintek Technologies in Sudafrica è un modem dati che usa RTTY, 2-FSK e 33-MFSK per trasmettere i dati. Il formato unico del segnale lo rende facile da identificare. Il preambolo consiste in un RTTY a 50 Bd con 170 Hz di spostamento seguito da un tono lungo, poi da un avvio 2-FSK con 390 Hz di spostamento e 54,4 Bd. Poi la parte principale dei dati del segnale è un segnale 33-MFSK largo 2200 Hz, con una sequenza di 3 toni a segnare la fine della trasmissione.

Il principale utilizzatore di questo modem è la Marina sudafricana.""")

A(r"""### SUMMARY
SECOR 4 (''COSPAR ID: 1965-027B'') era un satellite della serie SEquential COllation of Range e a volte è attivo quando i suoi pannelli ricevono energia solare sufficiente. Non è costante, probabilmente a causa di un moto di rotolamento o rotazione.
### DETAILS
**SECOR 4** (NORAD 01315) è uno dei tanti "satelliti zombie" che di tanto in tanto si riaccendono e iniziano a trasmettere il proprio segnale di telemetria.

"Il Geodetic SECOR (*Sequential Collation of Range*) era un sistema di rilevamento geodetico in ogni condizione meteorologica, rimasto in uso operativo per diversi anni, che stabilì una rete globale di rilevamento. Usava le posizioni successive di satelliti artificiali nello spazio per determinare con esattezza le posizioni sulla superficie terrestre su lunghe distanze. Il sistema era composto da un satellite e quattro stazioni a terra. Tre in punti geografici le cui coordinate erano state rilevate con precisione e la quarta in una posizione sconosciuta. Onde radio venivano inviate dalle stazioni a terra al satellite e restituite. La posizione del satellite in ogni momento era fissata dalle distanze misurate dalle tre stazioni note. Usando queste posizioni del satellite stabilite con precisione come base, le distanze dal satellite alla stazione sconosciuta venivano usate per calcolare la posizione della stazione sconosciuta. Il Geodetic SECOR permette di portare continenti e isole all'interno della stessa griglia geodetica globale. Ogni stazione a terra era interamente trasportabile e conteneva tre unità: un riparo per la radiofrequenza, un riparo per la gestione dei dati e un riparo per lo stoccaggio. Fu sviluppata un'apparecchiatura più leggera, a stato solido, per sostituire le unità iniziali. Il satellite aveva una massa di 18 kg e conteneva un transponder, un sistema di telemetria per monitorare temperatura e tensioni operative, e un'unità di alimentazione composta da pannelli solari e batterie." -""")

A(r"""### SUMMARY
SIGFOX è un sistema di rete wireless IoT che utilizza la specifica ETSI per le Low Throughput Networks (LTN) e la modulazione Ultra Narrow-Band (UNB).
### DETAILS
**SIGFOX** è un sistema di rete wireless IoT che utilizza la specifica ETSI per le Low Throughput Networks (LTN) e la modulazione Ultra Narrow-Band (UNB).""")

A(r"""### SUMMARY
Modo di trasmissione dati sviluppato da SkySweep Technologies in Finlandia. Probabilmente usato dal MFA finlandese
### DETAILS
SkyOFDM è un modem ad alta velocità basato sulle tecnologie OFDM e turbo coding. Offre diverse velocità (300-9600 bps) e due diverse opzioni di interleaving (corto e lungo). Ci sono inoltre due opzioni di larghezza di banda: 2000 Hz (OFDM 22 toni) e 2400 Hz (OFDM 28 toni).

Almeno due volte il segnale è stato localizzato nella Finlandia meridionale.""")

A(r"""### SUMMARY
SP-14 (XP) era un modo MFSK a 14 toni con origini nell'intelligence e nel Ministero degli Esteri russi. Noto anche come NUM-13. Inattivo dal 2005, sostituito da XPA.
### DETAILS
**SP-14 (XP)** era un modo MFSK a 13 toni con origini nell'intelligence e nel Ministero degli Esteri russi. Noto anche come NUM-13. Inattivo dal 2005, sostituito da [XPA](https://www.sigidwiki.com/wiki/CIS_20-MFSK_XPA).

XP fu in uso dal 1993 al 2005. Ha un'introduzione a 1 baud, che include un ID di 3 cifre e il numero di messaggi da inviare, poi due toni a 7,5 Bd che si alternano 20 volte, prima che inizino a essere inviati a 7,5 Bd i gruppi numerici di 5 cifre. Proprio come XPA, c'è un distinto tono di sincronismo sul tono più basso del segnale MFSK, ripetuto ogni 5 toni MFSK, che indica uno spazio. Alla fine della trasmissione, i toni a 319 Hz e 511 Hz si alternano 20 volte, a indicare la fine della trasmissione. La larghezza di banda del segnale AM era di circa 1200 Hz, ma la larghezza di banda della singola banda laterale era di circa 250 Hz.

XP aveva anche alcune varianti, XPH, XPM e XPL. XPH usava toni più alti, XPM toni medi e XPL toni bassi. Le registrazioni più comuni erano su XPH, con pochissime su XPM e XPL.""")

A(r"""### SUMMARY
STANAG 4539 o MIL-STD-188-110B/C Appendice C è un segnale seriale PSK/QAM HDR (110B) / MDR (110C) che può raggiungere velocità fino a 9600 bps (12800 bps senza interleaving).
### DETAILS
**STANAG 4539** o **MIL-STD-188-110B/C Appendice C** è un segnale seriale PSK/QAM HDR (110B) / MDR (110C) che può raggiungere velocità fino a 9600 bps (12800 bps senza interleaving). In 110B era designato come High Data Rate, ma in 110C questo modo è stato ricategorizzato come Medium Data Rate. È ufficialmente designato come "HF data waveforms for data rates above 2400 bps in 3 kHz channels."

Ha un funzionamento e parametri simili al modo obbligatorio [MIL-STD-188-110 Serial](https://www.sigidwiki.com/wiki/MIL-STD-188-110_Serial), ma usa modulazioni diverse e velocità più alte. Inoltre, ogni velocità tranne 12800 bps ha 6 diversi modi di interleaving. Ultra Short, Very Short, Short, Medium, Long e Very Long.

| Data Rate (bps) | Bits per Symbol (Modulation) | FEC Encoding Rate |
| --- | --- | --- |
| 12800 bps | 6 (64QAM) | None |
| 9600 bps | 6 (64QAM) | 3/4 |
| 8000 bps | 5 (32QAM) | 3/4 |
| 6400 bps | 4 (16QAM) | 3/4 |
| 4800 bps | 3 (8PSK) | 3/4 |
| 3200 bps | 2 (QPSK) | 3/4 |""")

A(r"""### SUMMARY
TDF, noto anche come ALS162, è un segnale orario trasmesso sulla ex portante della stazione radio AM a onde lunghe '''France Inter''' della Francia a 162 kHz.
### DETAILS
**TDF**, noto anche come **ALS162**, è un segnale orario trasmesso sulla ex portante della stazione radio AM a onde lunghe **France Inter** della Francia a 162 kHz. La portante è modulata in fase per 0,1 secondi ogni secondo, tranne il 59° secondo di ogni minuto. I dati codificati in questo segnale sono simili a quelli del [DCF77](https://www.sigidwiki.com/wiki/DCF77), tranne i bit 13 e 14, che vengono impostati per i giorni festivi.

Dal 1° gennaio 2017 il canale radio LW di France Inter è cessato, ma la portante del segnale orario TDF rimane a 162 kHz.""")

A(r"""### SUMMARY
Marcatore di canale di una stazione militare russa soprannominata "The Alarm". "The Alarm" è una rete di comando militare russa al servizio del Distretto Militare Occidentale. Finora, a parte i conteggi di prova, non è stata sentita con alcun traffico reale.
### DETAILS
[LINK](https://priyom.org/military-stations/russia/the-alarm)""")

A(r"""### SUMMARY
Chiave auto con apertura wireless a rolling code.
### DETAILS
Chiave auto con apertura wireless a rolling code.""")

A(r"""### SUMMARY
UK AM Data System (UK-AMDS) è stato sviluppato da BBC Research and Development nel 1984 come metodo per trasmettere dati a basso bitrate sulla portante AM in onde lunghe di BBC Radio 4. Elementi di questo sistema sono stati adottati nell'AMSS di ETSI.
### DETAILS
**UK AM Data System (UK-AMDS)** è stato sviluppato da BBC Research and Development nel 1984 come metodo per trasmettere dati a basso bitrate sulla portante AM in onde lunghe di BBC Radio 4. Elementi di questo sistema sono stati adottati nell'[AMSS](https://www.sigidwiki.com/wiki/Amplitude_Modulation_Signalling_System_%28AMSS%29) di ETSI.""")

A(r"""### SUMMARY
VARA HF è un modo a scheda audio usato per scambiare traffico (soprattutto traffico Winlink) sulle bande HF
### DETAILS
**VARA HF** è un modem a scheda audio, come ARDOP, che si trova comunemente sulle bande HF a scambiare traffico (Winlink). Il creatore di VARA è EA5HVK.

La versione gratuita di VARA HF permette trasferimenti solo fino a ~180 bps, mentre la versione a pagamento (70 USD) può permettere trasferimenti fino a una velocità massima teorica di ~8490 bps.

Velocità:

| | Vara HF 2750Hz (Tactical) | Vara HF 2750Hz (Tactical) | Vara HF 2750Hz (Tactical) | Vara HF 2750Hz (Tactical) | Vara HF 2300Hz (Standard) | Vara HF 2300Hz (Standard) | Vara HF 2300Hz (Standard) | Vara HF 2300Hz (Standard) | Vara HF 500Hz (Narrow) | Vara HF 500Hz (Narrow) | Vara HF 500Hz (Narrow) | Vara HF 500Hz (Narrow) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Level | Symbol rate | Carriers | Mod | Net Rate bps | Symbol rate | Carriers | Mod | Net Rate bps | Symbol rate | Carriers | Mod | Net Rate bps |
| 1 | 23 | 40 | FSK | 18 | 23 | 32 | FSK | 18 | 23 | 11 | FSK | 18 |
| 2 | 47 | 20 | FSK | 41 | 47 | 16 | FSK | 41 | 47 | 11 | FSK | 41 |
| 3 | 47 | 20 | FSK | 82 | 47 | 16 | FSK | 82 | 47 | 11 | FSK | 61 |
| 4 | 94 | 20 | FSK | 175 | 94 | 16 | FSK | 175 | 94 | 2 | BPSK | 88 |
| 5 | 94 | 3 | 4PSK | 270 | 94 | 3 | 4PSK | 270 | 94 | 2 | 4PSK | 177 |
| 6 | 94 | 4 | 4PSK | 363 | 94 | 4 | 4PSK | 363 | 94 | 3 | 4PSK | 270 |
| 7 | 94 | 6 | 4PSK | 549 | 94 | 6 | 4PSK | 549 | 42 | 11 | 4PSK | 441 |
| 8 | 94 | 8 | 4PSK | 735 | 94 | 8 | 4PSK | 735 | 42 | 11 | 4PSK | 588 |
| 9 | 94 | 10 | 4PSK | 922 | 94 | 10 | 4PSK | 922 | 42 | 11 | 4PSK | 705 |
| 10 | 94 | 13 | 4PSK | 1203 | 42 | 49 | 4PSK | 2011 | 42 | 11 | 8PSK | 884 |
| 11 | 42 | 59 | 4PSK | 2423 | 42 | 49 | 4PSK | 2682 | 42 | 11 | 8PSK | 1060 |
| 12 | 42 | 59 | 4PSK | 3230 | 42 | 49 | 4PSK | 3219 | 42 | 11 | 16QAM | 1286 |
| 13 | 42 | 59 | 4PSK | 3877 | 42 | 49 | 8PSK | 4025 | 42 | 11 | 32QAM | 1543 |
| 14 | 42 | 59 | 8PSK | 4848 | 42 | 49 | 8PSK | 4830 | | | | |
| 15 | 42 | 59 | 8PSK | 5817 | 42 | 49 | 16QAM | 5872 | | | | |
| 16 | 42 | 59 | 16QAM | 7074 | 42 | 49 | 32QAM | 7050 | | | | |
| 17 | 42 | 59 | 32QAM | 8489 | | | | | | | | |""")

A(r"""### SUMMARY
MCT-201 è un trasmettitore wireless PowerCode miniaturizzato a ciondolo di Visonic. È progettato per applicazioni di emergenza e di controllo nei sistemi di sicurezza wireless e nei sistemi di domotica e telecomando.
### DETAILS
**MCT-201** è un trasmettitore wireless PowerCode miniaturizzato a ciondolo di Visonic. È progettato per applicazioni di emergenza e di controllo nei sistemi di sicurezza wireless e nei sistemi di domotica e telecomando.""")

A(r"""### SUMMARY

### DETAILS
[:File:WHS.wav](https://www.sigidwiki.com/wiki/%3AFile%3AWHS.wav)""")

A(r"""### SUMMARY
Lo Yugoslavian 16-Tone Modem, noto anche come YUG-Diplo 16-Tone, è un modem OFDM PSK a 16 toni usato nell'ex Jugoslavia per uso diplomatico. Non più usato oggi.
### DETAILS
Lo **Yugoslavian 16-Tone Modem**, noto anche come YUG-Diplo 16-Tone, è un modem OFDM PSK a 16 toni usato nell'ex Jugoslavia per uso diplomatico. Non più usato oggi.""")

src = json.load(open(r'F:\Source\SdrHub\tools\sigid-it\in\part1.json', encoding='utf-8'))
assert len(src) == len(T), (len(src), len(T))
out = [{"name": s["name"], "it": t} for s, t in zip(src, T)]
json.dump(out, open(r'F:\Source\SdrHub\tools\sigid-it\out\part1.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
