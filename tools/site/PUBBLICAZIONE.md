# Pubblicare il sito di SDRCrew

La cartella `site/` e' il sito completo (italiano in `/`, inglese in `/en/`): HTML e CSS puri, nessuno script, nessun cookie, nessun servizio esterno. Pesa circa 0,5 MB. Non c'e' niente da compilare: basta metterla online.

## Cosa serve da te (gli account li crei tu)
1. Uno spazio web gratuito. Il piu' comodo e' **Cloudflare Pages** (banda illimitata anche gratis; fonti e confronto nella chat del 2026-10-26). In alternativa GitHub Pages, oppure Codeberg Pages (non verificato).
2. Un indirizzo. Gratis hai `qualcosa.pages.dev`; un dominio tuo (`sdrcrew.com`, `.org`...) si compra da un registrar: il nome risultava libero il 2026-10-26 su .com .net .org .info .app .dev .xyz .online .site .tech .io .co.

## Cloudflare Pages (senza GitHub, senza build)
1. Account su cloudflare.com -> Workers & Pages -> Create -> Pages -> **Upload assets**.
2. Dai un nome al progetto (diventa `nome.pages.dev`) e trascina la cartella `site/`.
3. Deploy. Per aggiornare il sito: rigenera (vedi sotto) e ricarica la cartella con "Create deployment".
4. Dominio proprio: scheda **Custom domains** del progetto. Il certificato HTTPS e' automatico.
Il file `_headers` della cartella imposta da solo le intestazioni di sicurezza su Cloudflare e Netlify.

## GitHub Pages / Codeberg Pages
Metti il contenuto di `site/` nel ramo pubblicato di un repository (GitHub: impostazioni -> Pages; Codeberg: repository `pages` o ramo `pages`). Il file `404.html` e' gia' quello giusto. `_headers` viene ignorato.

## Dopo aver scelto l'indirizzo definitivo
Il generatore scrive anche indirizzo canonico, sitemap e anteprima per i social:
```
python tools/site/make_site.py <cartella con le schermate spectrum.png, satellite.png, ais.png, acars.png, shortwave.png> https://tuodominio.it
```
(senza il secondo argomento il sito funziona lo stesso, solo senza canonical e sitemap). Le schermate (WebP, gia' pronte) sono in `site/img/`; per rifarle vedi in fondo.

## Testi da tenere aggiornati
I testi stanno in `tools/site/make_site.py` (dizionario `T`, italiano e inglese insieme). Se aggiungi un ricevitore o una funzione, aggiungila li' e rigenera. Il sito non cita numeri di versione, quindi non invecchia a ogni rilascio: il bottone porta sempre all'ultima versione su Codeberg.

## Come sono fatte le schermate
Sono il programma vero, con segnali e dati dimostrativi (il sito lo dice sotto le schermate):
- **Spettro**: `tools/site/make_fm_iq.py` genera una registrazione IQ sintetica di una banda FM (7 stazioni finte); si aggiunge in Sorgenti -> «Registrazioni come sorgente» (cu8, 2048000, 98 MHz) e si avvia la scheda SDR su quella sorgente.
- **AIS, ACARS**: `SDRCREW_DEMO=1` riempie le schede con navi e messaggi inventati.
- **Satelliti**: passaggi calcolati davvero (locator JN45); **Onde corte**: palinsesto EiBi vero.
- Cattura: `SDRCREW_SHOT=<file.png> SDRCREW_TAB=<scheda>` (con `SDRCREW_AUTOSTART=1` per avviare la ricezione) e un `SDRCREW_DATA_DIR` vuoto che contenga `language.json` = `{"Language":"it"}`, per non toccare le impostazioni vere.

## Dove e' online
- Indirizzo: https://sdrcrew.com (anche www.sdrcrew.com e sdrcrew.pages.dev). Dominio registrato il 2026-10-26 su Aruba (scade il 2027-10-26: rinnovo da fare ad Aruba).
- Hosting: Cloudflare Pages, progetto `sdrcrew`, account Cloudflare di Juri (piano gratuito).
- DNS: i nameserver del dominio sono quelli di Cloudflare (`pablo.ns.cloudflare.com`, `raina.ns.cloudflare.com`, impostati da Aruba -> Gestione DNS e Name Server). I record si gestiscono in Cloudflare, non piu' in Aruba. Il record A di Aruba (parcheggio) e' stato tolto; restano i record mx/ftp/admin importati, che non servono.
- Per aggiornare: rigenera con `python tools/site/make_site.py <schermate> https://sdrcrew.com`, crea lo zip con i percorsi con la barra normale (`/`, non `\`) e in Workers & Pages -> sdrcrew -> Create deployment carica lo zip.
