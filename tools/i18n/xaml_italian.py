"""Lists the literal texts of the XAML files that look Italian (they would show Italian in every language).
  python tools/i18n/xaml_italian.py <src dir>"""
import html
import os
import re
import sys

ITALIAN = re.compile(r"\b(di|del|della|delle|dei|degli|il|lo|la|le|gli|un|una|che|per|con|sono|è|ed|non|più|come|solo|ogni|messaggi|segnali|"
                     r"Cerca|Ultimi|Ultima|Frequenza|Durata|Forza|Ora|Tipo|Codice|Significato|Risposte|Visto|Svuota|Pausa|Riprendi|Porta|Copia|"
                     r"Soglia|Invia|Indirizzo|Prova|Echi|ECHI|CANALE|ULTIM[AEIO]|OGGI|RITMO|Uscita|Errore|Lettura|Livello|Stazioni|STAZIONI)\b")
ATTR = re.compile(r'\b(Text|Content|ToolTip|Header|Title|Label|Watermark|PlaceholderText)="([^"{][^"]*)"')
sys.stdout.reconfigure(encoding='utf-8')
root = sys.argv[1]
for d, _, files in os.walk(root):
    if '/obj' in d.replace(chr(92), '/') or '/bin' in d.replace(chr(92), '/'):
        continue
    for f in sorted(files):
        if not f.endswith('.xaml'):
            continue
        p = os.path.join(d, f)
        s = open(p, encoding='utf-8').read()
        for m in ATTR.finditer(s):
            v = html.unescape(m.group(2))
            if ITALIAN.search(v) and re.search('[A-Za-zà-ù]{4,}', v):
                line = s.count('\n', 0, m.start()) + 1
                print('%s:%d|%s|%s' % (os.path.relpath(p, root), line, m.group(1), v))
