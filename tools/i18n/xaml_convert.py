"""One-off conversion: replaces Italian-only literal texts of some XAML attributes with {loc:T It='..', En='..'}.
The English wording of each text is in the table below (file -> {italian: english}). Run once from the repo root:
  python tools/i18n/xaml_convert.py src/SDRCrew.Desktop
New XAML texts should be written with {loc:T ...} from the start."""
import html
import os
import re
import sys

NS = 'xmlns:loc="clr-namespace:SDRCrew.Desktop.Infrastructure"'

MAP = {
    'Views/Adsb/AdsbView.xaml': {
        "Risposte dei transponder ai radar secondari, anche di aerei che non trasmettono ADS-B. Il segnale non dice se è un'identità (squawk) o una quota: a destra la quota che il codice darebbe se fosse Mode C. Si vedono solo le risposte forti, quindi gli aerei vicini. 7500, 7600 e 7700 sono i codici di emergenza.":
        "Transponder replies to secondary radars, including from aircraft that do not transmit ADS-B. The signal does not say whether it is an identity (squawk) or an altitude: on the right, the altitude the code would give if it were Mode C. Only strong replies are seen, so nearby aircraft. 7500, 7600 and 7700 are the emergency codes.",
        "Codice": "Code", "Significato": "Meaning", "Se fosse una quota": "If it were an altitude", "Risposte": "Replies", "Visto": "Seen",
    },
    'Views/Ais/AisView.xaml': {
        "Uscita NMEA": "NMEA output",
        "Ogni messaggio ricevuto viene anche mandato, nel formato standard NMEA (!AIVDM), a un indirizzo UDP: serve per contribuire ad AISHub, MarineTraffic e simili, o per leggere le navi in OpenCPN e in altri programmi di navigazione.":
        "Every message received is also sent, in the standard NMEA format (!AIVDM), to a UDP address: it is used to contribute to AISHub, MarineTraffic and the like, or to read the vessels in OpenCPN and other navigation programs.",
        "Invia i messaggi in UDP": "Send the messages by UDP",
        "Indirizzo (host o IP)": "Address (host or IP)",
        "Porta": "Port", "Copia": "Copy", "Ultimi messaggi": "Latest messages",
        "Segnali abbastanza forti da essere provati come messaggio AIS, anche se poi non si decodificano. Se qui il numero resta a zero non arriva nulla (antenna, guadagno, frequenza); se sale ma i messaggi no, il segnale c'è ma è troppo debole o disturbato.":
        "Signals strong enough to be tried as an AIS message, even if they then fail to decode. If the number here stays at zero nothing arrives (antenna, gain, frequency); if it rises but the messages do not, the signal is there but too weak or disturbed.",
        "Errore frequenza": "Frequency error",
        "Errore di frequenza del dongle, stimato dai segnali ricevuti e corretto in automatico. Se è grande (oltre 3-4 kHz) conviene correggere il valore ppm del dongle.":
        "Dongle frequency error, estimated from the received signals and corrected automatically. If it is large (over 3-4 kHz) you should correct the dongle's ppm value.",
        "Prova con segnale simulato": "Test with a simulated signal",
        "Fa passare navi finte nel ricevitore vero, come se arrivassero dalla chiavetta: serve a vedere che il programma funziona anche dove non ci sono navi":
        "Feeds made-up vessels into the real receiver, as if they came from the dongle: it shows that the program works even where there are no ships",
    },
    'Views/Meteor/MeteorView.xaml': {
        "Echi delle meteore sul radar francese GRAVES (143,050 MHz): quante ne cadono all'ora":
        "Meteor echoes on the French GRAVES radar (143.050 MHz): how many fall per hour",
        "ULTIMA ORA": "LAST HOUR", "OGGI (UTC)": "TODAY (UTC)", "RITMO": "RATE",
        "ECHI PER ORA, ULTIME 24 ORE": "ECHOES PER HOUR, LAST 24 HOURS",
        "Svuota": "Clear", "ULTIMI ECHI": "LATEST ECHOES",
        "Ora": "Time", "Durata": "Duration", "Forza": "Strength", "Frequenza": "Frequency", "Tipo": "Type",
        "CANALE": "CHANNEL",
        "Frequenza del trasmettitore (MHz)": "Transmitter frequency (MHz)",
        "Soglia di rilevamento": "Detection threshold",
        "Più bassa = si contano anche gli echi deboli, ma salgono i falsi allarmi.": "Lower = weak echoes are counted too, but false alarms go up.",
        "Come funziona: GRAVES è un radar francese (zona di Digione) che trasmette sempre una portante a 143,050 MHz puntata verso l'alto, quindi in condizioni normali dall'Italia non si sente. Quando una meteora entra nell'atmosfera lascia una scia di aria ionizzata che per un attimo riflette quel segnale verso di te: compare una striscia luminosa vicino alla portante, di solito lunga da una frazione di secondo a qualche secondo. Un'eco molto lunga (decine di secondi) è di solito un aereo. Il programma impara il rumore di ogni frequenza e segnala solo ciò che compare. La frequenza dell'eco include l'effetto Doppler e l'errore del dongle: con un ppm ben tarato la portante sta a zero. Serve un'antenna per i 144 MHz (anche un semplice dipolo va bene). Gli echi vengono salvati in un file CSV in AppData\\SDRCrew\\meteor.":
        "How it works: GRAVES is a French radar (near Dijon) that always transmits a carrier at 143.050 MHz pointed upwards, so in normal conditions it cannot be heard from Italy. When a meteor enters the atmosphere it leaves a trail of ionised air that for a moment reflects that signal towards you: a bright streak appears near the carrier, usually lasting from a fraction of a second to a few seconds. A very long echo (tens of seconds) is usually an aircraft. The program learns the noise of every frequency and reports only what stands out. The echo frequency includes the Doppler effect and the dongle's error: with a well-calibrated ppm the carrier sits at zero. You need an antenna for 144 MHz (even a simple dipole will do). Echoes are saved in a CSV file in AppData\\SDRCrew\\meteor.",
    },
    'Views/Milsat/MilsatView.xaml': {"⏸ Pausa": "⏸ Pause", "▶ Riprendi": "▶ Resume"},
    'Views/Rtl433/Rtl433View.xaml': {
        "Contatori di acqua, gas e calore (Wireless M-Bus): scegli 868.95M@1200k (modi T e C, i più diffusi) oppure 868.3M@1000k (modo S). La parte dopo la @ è la velocità di campionamento.":
        "Water, gas and heat meters (Wireless M-Bus): choose 868.95M@1200k (modes T and C, the most common) or 868.3M@1000k (mode S). The part after the @ is the sample rate.",
    },
}


def q(s):
    """text for inside '...' of a markup extension, then escaped for an XML attribute"""
    s = s.replace('\\', '\\\\').replace("'", "\\'")
    return s.replace('&', '&amp;').replace('<', '&lt;').replace('"', '&quot;')


root = sys.argv[1]
total = 0
for rel, pairs in MAP.items():
    p = os.path.join(root, rel)
    s = open(p, encoding='utf-8').read()
    n = 0

    def attr(m):
        global n
        name, raw = m.group(1), m.group(2)
        v = html.unescape(raw)
        if v in pairs:
            n += 1
            return '%s="{loc:T It=\'%s\', En=\'%s\'}"' % (name, q(v), q(pairs[v]))
        return m.group(0)

    s2 = re.sub(r'\b(Text|Content|ToolTip|Header|Title|Label)="([^"{][^"]*)"', attr, s)
    if n and NS not in s2:
        s2 = re.sub(r'(xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml")', r'\1\n             ' + NS, s2, count=1)
    open(p, 'w', encoding='utf-8', newline='').write(s2)
    print(rel, n, 'of', len(pairs))
    total += n
print('converted', total)
