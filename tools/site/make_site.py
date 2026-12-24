# Genera il sito statico di SDRCrew (cartella site/) in italiano e inglese dallo stesso contenuto.
# Uso:  python tools/site/make_site.py <cartella con le schermate ais.png e shortwave.png> [<url del sito, es. https://sdrcrew.pages.dev>]
# Le immagini (logo, schermate, anteprima per i social) sono create in site/img. Nessuna dipendenza esterna nel sito: niente script, niente font da internet.
import os, sys, html
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SITE = os.path.join(ROOT, 'site')
SHOTS = sys.argv[1] if len(sys.argv) > 1 else None
BASE = (sys.argv[2] if len(sys.argv) > 2 else '').rstrip('/')

SHOT_ORDER = ['spectrum', 'satellite', 'ais', 'acars', 'shortwave']
AVAILABLE = []
RELEASES = 'https://codeberg.org/IU2PYG/sdrcrew-releases/releases'
KOFI, BLOG, QRZ = 'https://ko-fi.com/iu2pyg', 'https://iu2pyg.blogspot.com/', 'https://www.qrz.com/db/IU2PYG'
YOUTUBE = 'https://www.youtube.com/@SDRCrewHAM'

# ------------------------------------------------------------------ contenuto
T = {
 'it': dict(
  lang='it', title='SDRCrew - ricevitore SDR gratuito per Windows', other='en', other_label='English', home='',
  desc='SDRCrew è un programma gratuito per Windows che ascolta e decodifica con una chiavetta SDR: radio, onde corte, aerei, navi, satelliti, radiosonde e modi digitali. Solo ricezione.',
  nav=[('#cosa', 'Cosa fa'), ('#schermate', 'Schermate'), ('#hardware', 'Ricevitori'), ('#scarica', 'Scarica'), ('#contatti', 'Contatti')],
  tagline='Un solo programma per ascoltare tutto quello che una chiavetta SDR riesce a ricevere, con l\'intelligenza artificiale sul tuo PC.',
  lead='Aerei, navi, satelliti, palloni meteo, radio, onde corte, radioamatori e modi digitali in un\'unica finestra, in italiano, inglese, francese, tedesco, spagnolo e portoghese. Gratuito, solo ricezione, fatto da un radioamatore per i radioamatori.',
  cta='Scarica per Windows', cta2='Che cosa riceve',
  facts=['Gratuito', 'Windows 10 e 11', 'Italiano, inglese, francese, tedesco, spagnolo e portoghese', 'Aggiornamenti automatici'],
  what_h='Che cosa riceve',
  what_p='Ogni scheda del programma è un ricevitore pronto: scegli la scheda, premi play, il programma pensa a dongle, frequenza e decodifica.',
  groups=[
   ('Radio e onde corte', ['Spettro con cascata e ascolto in AM, FM, SSB e CW', 'Radio FM con nome stazione e RadioText (RDS)', 'DAB e DAB+ con scansione dei multiplex', 'Onde corte con il palinsesto EiBi delle stazioni in onda', 'DRM, Citizen Band, scanner con memorie', 'Ricevitori KiwiSDR in rete come se fossero qui']),
   ('Aerei e mare', ['ADS-B su mappa e codici dei radar secondari (Mode A/C)', 'ACARS, VDL2 e HFDL: i messaggi degli aerei, con mappa, scia e rotta del volo', 'AIS: le navi su mappa, con un\'icona per ogni tipo', 'VOR e ILS: radiale, identificativo in Morse, asse pista']),
   ('Satelliti e meteo', ['Passaggi, ascolto e decodifica dei satelliti meteo con SatDump', 'Satelliti radioamatoriali: Doppler, SSTV, FT4, SSDV e CW dei fari', 'Radiosonde dei palloni meteo: ricerca automatica, mappa, punto di atterraggio, SondeHub', 'Meteor scatter: gli echi delle meteore sul radar GRAVES']),
   ('Intelligenza artificiale e comodità', ['Comandi vocali: sintonizza, avvia, ferma, identifica', 'Trascrizione della voce e riduzione del rumore con IA, tutto sul tuo PC', 'Identifica segnale: lo misura e lo cerca in un archivio di circa 580 segnali', 'Decoder CW neurale accanto a quello classico', 'Ascolto dal telefono, anche da fuori casa, senza installare app', 'Diario di ciò che hai ricevuto']),
   ('Modi digitali e dati', ['FT8, FT4, WSPR, JS8, SSTV, RTTY, PSK e altri in una finestra a parte', 'DMR, D-STAR e C4FM con elenco dei ripetitori', 'TETRA non cifrato, pager, contatori e sensori a 433/868 MHz', 'Registrazioni, time machine e invio di allarmi a un indirizzo web o MQTT']),
  ],
  shots_h='Il programma in azione', shots_p='Tema scuro o chiaro, frequenza grande, S-meter, mappe, tutto in una finestra. Clicca su una schermata per vederla a grandezza naturale.',
  caps={'spectrum': 'Spettro e waterfall: la banda FM con ascolto in un clic', 'ais': "AIS: le navi su mappa, con un'icona per ogni tipo", 'shortwave': 'Onde corte: le stazioni in onda in questo momento', 'acars': 'ACARS: i messaggi degli aerei', 'satellite': 'Satelliti: prossimi passaggi e traiettoria', 'lora': 'LoRa: pacchetti ricevuti'},
  demo_note='Schermate con segnali e dati dimostrativi.',
  hw_h='Ricevitori', hw_p="Nato per le chiavette RTL-SDR, funziona anche con altri ricevitori: scegli quello che hai nell'elenco «Dongle» di ogni scheda.",
  hw=[('RTL-SDR (anche V3 e V4)', 'Supportato', 'ok'), ('Airspy e Airspy HF+', 'Supportato', 'ok'), ('HackRF', 'Supportato', 'ok'), ('SDRplay RSP (API 3.15)', 'Supportato', 'ok'), ('Perseus (USB)', 'Supportato', 'ok'), ('Ricevitori di rete (rtl_tcp) e registrazioni IQ', 'Supportato', 'ok'), ('Qualsiasi radio SoapySDR (bladeRF, LimeSDR, Pluto...)', 'Supportato', 'ok')],
  hw_note='Su Windows la chiavetta ha bisogno del driver WinUSB (si installa con il programma Zadig); nella scheda Info il controllo dei ricevitori spiega cosa manca.',
  dl_h='Scarica e installa', dl_steps=['Scarica l\'installatore dall\'ultima versione.', 'Eseguilo: se serve, scarica da solo il runtime .NET 8.', 'Collega la chiavetta e, se Windows non la usa, installa il driver WinUSB con Zadig.', 'Apri una scheda, premi play. Gli aggiornamenti successivi arrivano da soli.'],
  dl_btn='Vai alle versioni', dl_note='Il file si chiama SDRCrew-win-Setup.exe. Windows può mostrare un avviso di SmartScreen perché il programma non è firmato digitalmente: è normale per un progetto personale.',
  honest_h='', honest_p='',
  legal='SDRCrew è solo ricezione. Ascolta solo ciò che la legge del tuo Paese ti consente di ascoltare. Include o usa componenti di terze parti (tra cui SatDump, libperseus-sdr e cloudflared): l\'elenco con le licenze è nella scheda Info del programma. SDRCrew è software libero con licenza GNU GPL v3.',
  ct_h='Contatti e novità', ct_p='Segnalazioni e richieste si mandano dalla scheda Info del programma (anche in forma anonima). Le novità di ogni versione sono sul blog.',
  ct=[('Canale YouTube', YOUTUBE), ('Blog con le novità', BLOG), ('Versioni da scaricare', RELEASES), ('IU2PYG su QRZ', QRZ), ('Offrimi un caffè su Ko-fi', KOFI)],
  thanks="Un ringraziamento a Marco di AresValley, autore di Artemis, e alla Signal Identification Wiki: l'archivio della scheda «Identifica segnale» viene dal loro lavoro, e Marco ne ha approvato l'uso e il logo.",
  foot='73 de IU2PYG', foot2='Sito statico, senza cookie né statistiche.',
  xmas_h='Buon Natale da SDRCrew!', xmas_alt='Auguri di Natale di SDRCrew',
  xmas_p='A tutti voi che ascoltate, provate e ci scrivete: buon Natale e felice anno nuovo! Le richieste di modifiche e di nuove funzioni sono sempre ben accette: dite cosa manca, cosa non va e cosa vorreste vedere.',
  news_h='Novità: SDRCrew 3.4, riscritto con codice nostro',
  news_p='Stiamo riscrivendo tutto il software con codice nostro, togliendo i programmi esterni: voce digitale, TETRA, DRM, tutti i modi digitali radioamatoriali, i sensori 433/868 MHz e molti decodificatori satellitari sono ora nativi. Il prossimo obiettivo è renderlo compatibile anche con Linux e Mac (per ora è solo per Windows). La 3.4 sostituisce la 3.3.11 e le versioni di prova.',
  news_alt='Banner di SDRCrew 3.4: tutto riscritto con codice nostro', news_btn='Scarica la 3.4'),
 'en': dict(
  lang='en', title='SDRCrew - free SDR receiver for Windows', other='it', other_label='Italiano', home='en/',
  desc='SDRCrew is a free Windows program that listens and decodes with an SDR dongle: radio, shortwave, aircraft, ships, satellites, radiosondes and digital modes. Receive only.',
  nav=[('#what', 'What it does'), ('#screens', 'Screenshots'), ('#hardware', 'Receivers'), ('#download', 'Download'), ('#contact', 'Contact')],
  tagline='One program to listen to everything an SDR dongle can receive.',
  lead='Aircraft, ships, satellites, weather balloons, radio, shortwave, ham radio and digital modes in a single window, in Italian, English, French, German, Spanish and Portuguese. Free, receive only, made by a ham for hams.',
  cta='Download for Windows', cta2='What it receives',
  facts=['Free', 'Windows 10 and 11', 'Italian, English, French, German, Spanish and Portuguese', 'Automatic updates'],
  what_h='What it receives',
  what_p='Every tab of the program is a ready receiver: pick the tab, press play, and the program takes care of the dongle, the frequency and the decoding.',
  groups=[
   ('Radio and shortwave', ['Spectrum with waterfall and listening in AM, FM, SSB and CW', 'FM radio with station name and RadioText (RDS)', 'DAB and DAB+ with multiplex scanning', 'Shortwave with the EiBi schedule of the stations on air', 'DRM, Citizen Band, scanner with memories', 'KiwiSDR receivers on the network as if they were here']),
   ('Aircraft and sea', ['ADS-B on a map and secondary radar codes (Mode A/C)', 'ACARS, VDL2 and HFDL: the messages of aircraft, with map, trail and flight route', 'AIS: ships on a map, with an icon for each type', 'VOR and ILS: radial, Morse identifier, runway centreline']),
   ('Satellites and weather', ['Passes, listening and decoding of weather satellites with SatDump', 'Amateur satellites: Doppler, SSTV, FT4, SSDV and CW beacons', 'Weather-balloon radiosondes: automatic search, map, landing point, SondeHub', 'Meteor scatter: meteor echoes on the GRAVES radar']),
   ('Artificial intelligence and comfort', ['Voice commands: tune, start, stop, identify', 'Speech to text and AI noise reduction, all on your PC', 'Identify signal: measures it and looks it up in an archive of about 580 signals', 'Neural CW decoder next to the classic one', 'Listen from your phone, even away from home, with no app to install', 'A Diary of what you received']),
   ('Digital modes and data', ['FT8, FT4, WSPR, JS8, SSTV, RTTY, PSK and more in a separate window', 'DMR, D-STAR and C4FM with a repeater list', 'Unencrypted TETRA, pagers, meters and sensors at 433/868 MHz', 'Recordings, time machine and alerts sent to a web address or MQTT']),
  ],
  shots_h='The program in action', shots_p='Dark or light theme, big frequency, S-meter, maps, all in one window. Click a screenshot to see it full size.',
  caps={'spectrum': 'Spectrum and waterfall: the FM band, listen with one click', 'ais': 'AIS: ships on a map, with an icon for each type', 'shortwave': 'Shortwave: the stations on air right now', 'acars': 'ACARS: the messages of aircraft', 'satellite': 'Satellites: next passes and trajectory', 'lora': 'LoRa: received packets'},
  demo_note='Screenshots with demonstration signals and data.',
  hw_h='Receivers', hw_p='Born for RTL-SDR dongles, it also works with other receivers: pick yours in the "Dongle" list of every tab.',
  hw=[('RTL-SDR (V3 and V4 too)', 'Supported', 'ok'), ('Airspy and Airspy HF+', 'Supported', 'ok'), ('HackRF', 'Supported', 'ok'), ('SDRplay RSP (API 3.15)', 'Supported', 'ok'), ('Perseus (USB)', 'Supported', 'ok'), ('Network receivers (rtl_tcp) and IQ recordings', 'Supported', 'ok'), ('Any SoapySDR radio (bladeRF, LimeSDR, Pluto...)', 'Supported', 'ok')],
  hw_note='On Windows the dongle needs the WinUSB driver (installed with the Zadig program); in the Info tab the receiver check says what is missing.',
  dl_h='Download and install', dl_steps=['Download the installer from the latest release.', 'Run it: if needed it fetches the .NET 8 runtime by itself.', 'Plug the dongle in and, if Windows does not use it, install the WinUSB driver with Zadig.', 'Open a tab, press play. Later updates arrive by themselves.'],
  dl_btn='Go to the releases', dl_note='The file is called SDRCrew-win-Setup.exe. Windows may show a SmartScreen warning because the program is not digitally signed: that is normal for a personal project.',
  honest_h='', honest_p='',
  legal='SDRCrew is receive only. Listen only to what the law of your country allows. It includes or uses third-party components (among them SatDump, libperseus-sdr and cloudflared): the list with their licences is in the program\'s Info tab. SDRCrew is free software under the GNU GPL v3.',
  ct_h='Contact and news', ct_p='Reports and requests are sent from the program\'s Info tab (even anonymously). The news of every version is on the blog.',
  ct=[('YouTube channel', YOUTUBE), ('Blog with the news', BLOG), ('Releases to download', RELEASES), ('IU2PYG on QRZ', QRZ), ('Buy me a coffee on Ko-fi', KOFI)],
  thanks="Thanks to Marco of AresValley, author of Artemis, and to the Signal Identification Wiki: the database of the Identify signal tab comes from their work, and Marco approved the use of the data and the logo.",
  foot='73 de IU2PYG', foot2='A static site, with no cookies and no statistics.',
  xmas_h='Merry Christmas from SDRCrew!', xmas_alt='SDRCrew Christmas greeting',
  xmas_p='To all of you who listen, test and write to us: Merry Christmas and a happy new year! Requests for changes and new features are always welcome: tell us what is missing, what does not work and what you would like to see.',
  news_h='News: SDRCrew 3.4, rewritten in our own code',
  news_p='We are rewriting the whole software in our own code, removing external programs: digital voice, TETRA, DRM, all the amateur digital modes, the 433/868 MHz sensors and many satellite decoders are now native. The next goal is to make it compatible with Linux and Mac too (for now it is Windows only). 3.4 replaces 3.3.11 and the test builds.',
  news_alt='SDRCrew 3.4 banner: everything rewritten in our own code', news_btn='Download 3.4'),
}

CSS = '''
:root{--bg:#0b1020;--bg2:#121a2e;--card:#16203a;--line:#26324f;--text:#e8ecf6;--muted:#9aa7c4;--accent:#ffa31a;--accent2:#28c8ff;--ok:#3ecf8e;--warn:#e6b422;--on-accent:#1a1100}
@media (prefers-color-scheme:light){:root:not([data-theme="dark"]){--bg:#f5f7fb;--bg2:#e9eef7;--card:#ffffff;--line:#d5dcea;--text:#16203a;--muted:#55627f;--accent:#c76a00;--accent2:#0a78a8;--ok:#14804f;--warn:#8a6a00;--on-accent:#ffffff}}
*{box-sizing:border-box}html{scroll-behavior:smooth}
body{margin:0;background:var(--bg);color:var(--text);font:16px/1.6 "Segoe UI",system-ui,-apple-system,Roboto,sans-serif}
a{color:var(--accent2)}a:hover{color:var(--accent)}
.wrap{max-width:1080px;margin:0 auto;padding:0 20px}
header.top{position:sticky;top:0;z-index:5;background:color-mix(in srgb,var(--bg) 92%,transparent);backdrop-filter:blur(8px);border-bottom:1px solid var(--line)}
header.top .wrap{display:flex;align-items:center;gap:18px;min-height:58px;flex-wrap:wrap}
.brand{display:flex;align-items:center;gap:10px;font-weight:700;font-size:18px;color:var(--text);text-decoration:none}
.brand img{width:30px;height:30px}
nav.main{display:flex;gap:16px;flex-wrap:wrap;margin-left:auto}
nav.main a{color:var(--muted);text-decoration:none;font-size:15px}nav.main a:hover{color:var(--text)}
.lang{border:1px solid var(--line);border-radius:999px;padding:3px 12px;font-size:14px;text-decoration:none;color:var(--text)}
.hero{padding:64px 0 40px;background:radial-gradient(1000px 420px at 70% -10%,color-mix(in srgb,var(--accent2) 18%,transparent),transparent),radial-gradient(800px 380px at 10% 0%,color-mix(in srgb,var(--accent) 14%,transparent),transparent)}
.hero .wrap{display:block}.herotext{max-width:760px}
.heroshot-unused{width:100%;height:auto;aspect-ratio:1;max-width:230px;justify-self:center;border-radius:22%;box-shadow:0 0 0 1px var(--line),0 14px 40px rgba(0,0,0,.35)}
h1{font-size:clamp(30px,5vw,48px);line-height:1.15;margin:0 0 14px}
h1 span{color:var(--accent)}
.lead{font-size:18px;color:var(--muted);max-width:60ch}
.btns{display:flex;gap:12px;flex-wrap:wrap;margin:24px 0 18px}
.btn{display:inline-block;padding:12px 22px;border-radius:10px;font-weight:600;text-decoration:none;border:1px solid var(--line);color:var(--text);background:var(--card)}
.btn.primary{background:var(--accent);border-color:var(--accent);color:var(--on-accent)}
.btn.primary:hover{filter:brightness(1.08);color:var(--on-accent)}
.facts{display:flex;gap:10px;flex-wrap:wrap;padding:0;margin:0;list-style:none}
.facts li{font-size:14px;color:var(--muted);border:1px solid var(--line);border-radius:999px;padding:3px 12px}
section{padding:52px 0;scroll-margin-top:64px}
section.alt{background:var(--bg2)}
section.news .shot{margin-bottom:20px}
h2{font-size:28px;margin:0 0 8px}
.sub{color:var(--muted);max-width:70ch;margin:0 0 26px}
.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(240px,1fr));gap:16px}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:18px 20px}
.card h3{margin:0 0 10px;font-size:18px;color:var(--accent)}
.card ul{margin:0;padding-left:18px;color:var(--text)}.card li{margin:6px 0}
.shots{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,420px),1fr));gap:18px}
a.shot{display:block;margin:0;text-decoration:none;color:var(--muted);background:var(--card);border:1px solid var(--line);border-radius:14px;overflow:hidden;transition:transform .15s}a.shot:hover{transform:translateY(-3px)}a.shot img{display:block;width:100%;height:auto}a.shot span{display:block;padding:10px 14px;font-size:14px}a.shot.big{margin-top:34px;border-radius:16px;box-shadow:0 24px 70px rgba(0,0,0,.45),0 0 0 1px var(--line);max-width:1000px}figure{margin:0;background:var(--card);border:1px solid var(--line);border-radius:14px;overflow:hidden}
figure img{display:block;width:100%;height:auto}
figcaption{padding:10px 14px;color:var(--muted);font-size:14px}
table{width:100%;border-collapse:collapse;background:var(--card);border:1px solid var(--line);border-radius:12px;overflow:hidden}
td,th{text-align:left;padding:11px 16px;border-bottom:1px solid var(--line)}tr:last-child td{border-bottom:0}
.tag{font-size:13px;font-weight:600;border-radius:999px;padding:2px 10px;border:1px solid currentColor}
.tag.ok{color:var(--ok)}.tag.warn{color:var(--warn)}
ol.steps{padding-left:22px}ol.steps li{margin:8px 0}
.note{color:var(--muted);font-size:14px}
.links{display:flex;gap:12px;flex-wrap:wrap;margin-top:12px}
.thanks{display:flex;gap:12px;align-items:center}.thanks img{flex:none}
footer{border-top:1px solid var(--line);padding:30px 0;color:var(--muted);font-size:14px}
footer .wrap{display:flex;gap:16px;justify-content:space-between;flex-wrap:wrap}
@media (max-width:760px){header.top{position:static}header.top .wrap{padding-top:8px;padding-bottom:8px;gap:8px 12px}.brand{order:1}.lang{order:2;margin-left:auto}nav.main{order:3;margin-left:0;width:100%;gap:16px;flex-wrap:nowrap;overflow-x:auto;white-space:nowrap;padding-bottom:4px}section{padding:38px 0}}
'''


def page(c):
    L = c['lang']
    pre = '../' if L == 'en' else ''
    canon = f"{BASE}/{c['home']}" if BASE else ''
    alt_it = f"{BASE}/" if BASE else ''
    alt_en = f"{BASE}/en/" if BASE else ''
    e = html.escape
    nav = ''.join(f'<a href="{h}">{e(t)}</a>' for h, t in c['nav'])
    groups = ''.join(f'<div class="card"><h3>{e(t)}</h3><ul>' + ''.join(f'<li>{e(i)}</li>' for i in items) + '</ul></div>' for t, items in c['groups'])
    hw = ''.join(f'<tr><td>{e(n)}</td><td><span class="tag {k}">{e(s)}</span></td></tr>' for n, s, k in c['hw'])
    steps = ''.join(f'<li>{e(s)}</li>' for s in c['dl_steps'])
    cts = ''.join(f'<a class="btn" href="{u}" rel="noopener">{e(t)}</a>' for t, u in c['ct'])
    facts = ''.join(f'<li>{e(f)}</li>' for f in c['facts'])
    ids = [h[1:] for h, _ in c['nav']]
    other_href = ('../' if L == 'en' else 'en/')
    def fig(n, hero=False):
        cap = c['caps'][n]
        return f'<a class="shot{" big" if hero else ""}" href="{pre}img/{n}.webp" target="_blank" rel="noopener"><img src="{pre}img/{n}.webp" alt="{e(cap)}" width="1384" height="860"{"" if hero else " loading=\"lazy\""}>' + ('' if hero else f'<span>{e(cap)}</span>') + '</a>'
    hero_shot = fig(AVAILABLE[0], True) if AVAILABLE else ''
    gallery = ''.join(fig(n) for n in AVAILABLE[1:])
    hreflang = (f'<link rel="canonical" href="{canon}"><link rel="alternate" hreflang="it" href="{alt_it}"><link rel="alternate" hreflang="en" href="{alt_en}"><link rel="alternate" hreflang="x-default" href="{alt_it}">' if BASE else '')
    og_img = f'{BASE}/img/og.png' if BASE else f'{pre}img/og.png'
    return f'''<!doctype html>
<html lang="{L}">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>{e(c['title'])}</title>
<meta name="description" content="{e(c['desc'])}">
<meta name="color-scheme" content="dark light">
<meta property="og:type" content="website"><meta property="og:title" content="{e(c['title'])}"><meta property="og:description" content="{e(c['desc'])}"><meta property="og:image" content="{og_img}">
<meta name="twitter:card" content="summary_large_image">
{hreflang}
<link rel="icon" type="image/png" href="{pre}img/favicon.png">
<link rel="stylesheet" href="{pre}css/style.css">
</head>
<body>
<header class="top"><div class="wrap">
<a class="brand" href="#top"><img src="{pre}img/logo.png" alt="" width="30" height="30">SDRCrew</a>
<nav class="main">{nav}</nav>
<a class="lang" href="{other_href}" hreflang="{c['other']}" lang="{c['other']}">{e(c['other_label'])}</a>
</div></header>
<main id="top">
<div class="hero"><div class="wrap">
<div class="herotext">
<h1>SDR<span>Crew</span></h1>
<p style="font-size:22px;margin:0 0 10px">{e(c['tagline'])}</p>
<p class="lead">{e(c['lead'])}</p>
<div class="btns"><a class="btn primary" href="{RELEASES}" rel="noopener">{e(c['cta'])}</a><a class="btn" href="#{ids[1]}">{e(c['shots_h'])}</a></div>
<ul class="facts">{facts}</ul>
</div>
{hero_shot}
</div></div>
<section class="news"><div class="wrap"><a class="shot" href="{pre}img/auguri-natale.webp" target="_blank" rel="noopener"><img src="{pre}img/auguri-natale.webp" alt="{e(c['xmas_alt'])}" width="1600" height="900" loading="lazy"></a><h2>{e(c['xmas_h'])}</h2><p class="sub">{e(c['xmas_p'])}</p></div></section>
<section class="news"><div class="wrap"><a class="shot" href="{pre}img/novita-3-4.webp" target="_blank" rel="noopener"><img src="{pre}img/novita-3-4.webp" alt="{e(c['news_alt'])}" width="1600" height="900" loading="lazy"></a><h2>{e(c['news_h'])}</h2><p class="sub">{e(c['news_p'])}</p><div class="btns"><a class="btn primary" href="{RELEASES}" rel="noopener">{e(c['news_btn'])}</a></div></div></section>
<section id="{ids[0]}"><div class="wrap"><h2>{e(c['what_h'])}</h2><p class="sub">{e(c['what_p'])}</p><div class="grid">{groups}</div></div></section>
<section class="alt" id="{ids[1]}"><div class="wrap"><h2>{e(c['shots_h'])}</h2><p class="sub">{e(c['shots_p'])}</p>
<div class="shots">{gallery}</div><p class="note">{e(c['demo_note'])}</p></div></section>
<section id="{ids[2]}"><div class="wrap"><h2>{e(c['hw_h'])}</h2><p class="sub">{e(c['hw_p'])}</p><table>{hw}</table><p class="note">{e(c['hw_note'])}</p></div></section>
<section class="alt" id="{ids[3]}"><div class="wrap"><h2>{e(c['dl_h'])}</h2><ol class="steps">{steps}</ol>
<div class="btns"><a class="btn primary" href="{RELEASES}" rel="noopener">{e(c['dl_btn'])}</a></div><p class="note">{e(c['dl_note'])}</p>
<p class="note">{e(c['legal'])}</p>
<p class="note thanks"><a href="https://github.com/AresValley/Artemis-Database" rel="noopener"><img src="{pre}img/artemis.png" alt="Artemis" width="28" height="28"></a><span>{e(c['thanks'])}</span></p></div></section>
<section id="{ids[4]}"><div class="wrap"><h2>{e(c['ct_h'])}</h2><p class="sub">{e(c['ct_p'])}</p><div class="links">{cts}</div></div></section>
</main>
<footer><div class="wrap"><span>{e(c['foot'])}</span><span>{e(c['foot2'])}</span></div></footer>
</body>
</html>
'''


def images():
    os.makedirs(os.path.join(SITE, 'img'), exist_ok=True)
    ico = Image.open(os.path.join(ROOT, 'src', 'SDRCrew.Desktop', 'Assets', 'app.ico'))
    ico.size = (256, 256)
    logo = ico.convert('RGBA'); logo.save(os.path.join(SITE, 'img', 'logo.png'), optimize=True)
    logo.resize((64, 64), Image.LANCZOS).save(os.path.join(SITE, 'img', 'favicon.png'), optimize=True)
    if SHOTS:
        for n in SHOT_ORDER:
            f = os.path.join(SHOTS, n + '.png')
            if os.path.exists(f):
                Image.open(f).convert('RGB').crop((0, 0, 1384, 860)).save(os.path.join(SITE, 'img', n + '.webp'), quality=88, method=6)
    # anteprima per i social, 1200x630
    W, H = 1200, 630
    og = Image.new('RGB', (W, H), (11, 16, 32)); d = ImageDraw.Draw(og)
    for y in range(H):
        d.line([(0, y), (W, y)], fill=(11 + y // 40, 16 + y // 30, 32 + y // 12))
    f = lambda n, s: ImageFont.truetype('C:/Windows/Fonts/' + n, s)
    og.paste(logo.resize((200, 200), Image.LANCZOS), (90, 150), logo.resize((200, 200), Image.LANCZOS))
    d.text((330, 160), 'SDR', font=f('segoeuib.ttf', 120), fill=(232, 236, 246))
    d.text((330 + d.textlength('SDR', font=f('segoeuib.ttf', 120)), 160), 'Crew', font=f('segoeuib.ttf', 120), fill=(255, 163, 26))
    d.text((335, 320), 'Free SDR receiver for Windows', font=f('segoeui.ttf', 44), fill=(154, 167, 196))
    d.text((335, 380), 'Ricevitore SDR gratuito per Windows', font=f('segoeui.ttf', 44), fill=(154, 167, 196))
    og.save(os.path.join(SITE, 'img', 'og.png'), optimize=True)


def main():
    global AVAILABLE
    os.makedirs(os.path.join(SITE, 'img'), exist_ok=True)
    images()
    AVAILABLE = [n for n in SHOT_ORDER if os.path.exists(os.path.join(SITE, 'img', n + '.webp'))]
    os.makedirs(os.path.join(SITE, 'css'), exist_ok=True); os.makedirs(os.path.join(SITE, 'en'), exist_ok=True)
    open(os.path.join(SITE, 'css', 'style.css'), 'w', encoding='utf8', newline='\n').write(CSS.strip() + '\n')
    open(os.path.join(SITE, 'index.html'), 'w', encoding='utf8', newline='\n').write(page(T['it']))
    open(os.path.join(SITE, 'en', 'index.html'), 'w', encoding='utf8', newline='\n').write(page(T['en']))
    p404 = '<!doctype html><html lang="it"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>404 - SDRCrew</title><link rel="stylesheet" href="/css/style.css"></head><body><div class="wrap" style="padding:80px 20px"><h1>404</h1><p class="lead">Pagina non trovata / Page not found.</p><div class="btns"><a class="btn primary" href="/">SDRCrew</a><a class="btn" href="/en/">English</a></div></div></body></html>\n'
    open(os.path.join(SITE, '404.html'), 'w', encoding='utf8', newline='\n').write(p404)
    open(os.path.join(SITE, 'robots.txt'), 'w', newline='\n').write('User-agent: *\nAllow: /\n' + (f'Sitemap: {BASE}/sitemap.xml\n' if BASE else ''))
    if BASE:
        open(os.path.join(SITE, 'sitemap.xml'), 'w', newline='\n').write(f'<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9"><url><loc>{BASE}/</loc></url><url><loc>{BASE}/en/</loc></url></urlset>\n')
    # intestazioni di sicurezza per Cloudflare Pages / Netlify (ignorate dagli altri servizi)
    open(os.path.join(SITE, '_headers'), 'w', newline='\n').write('/*\n  X-Content-Type-Options: nosniff\n  Referrer-Policy: strict-origin-when-cross-origin\n  X-Frame-Options: DENY\n  Content-Security-Policy: default-src \'self\'; img-src \'self\' data:; style-src \'self\'; base-uri \'none\'; form-action \'none\'\n/img/*\n  Cache-Control: public, max-age=604800\n')
    print('ok', SITE, AVAILABLE)


main()
