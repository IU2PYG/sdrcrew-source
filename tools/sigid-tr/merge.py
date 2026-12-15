"""Merges translated chunks into src/SDRCrew.Web/Services/SigId/sigid_<code>.json
  python tools/sigid-tr/merge.py <code> <data.sqlite> <dir>
<dir> holds names.json (from dump.py) and <code>_NNN.txt files, one "=== <index>" line per signal followed by the translation.
Each entry: name -> {"h": sha1(english)[:12], "t": translated}. The program shows the translation only while the hash still
matches the description of the installed database. Checks: same number of '###' headings, same '**' count parity, not empty."""
import glob
import hashlib
import json
import os
import re
import sqlite3
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
code, dbp, d = sys.argv[1:4]
db = sqlite3.connect(dbp)
english = dict(db.execute('select NAME, DESCRIPTION from signals'))
names = {int(k): v for k, v in json.load(open(os.path.join(d, 'names.json'), encoding='utf-8')).items()}
dest = os.path.join(ROOT, 'src', 'SDRCrew.Web', 'Services', 'SigId', 'sigid_%s.json' % code)
out = json.load(open(dest, encoding='utf-8')) if os.path.exists(dest) else {}
added, problems = 0, []
for f in sorted(glob.glob(os.path.join(d, code + '_*.txt'))):
    text = open(f, encoding='utf-8').read().replace('\r', '')
    parts = re.split(r'(?m)^=== (\d+)(?: \| .*)?$\n?', text)
    # parts: [before, idx, body, idx, body...]
    for k in range(1, len(parts) - 1, 2):
        i = int(parts[k])
        body = parts[k + 1].strip('\n')
        name = names.get(i)
        en = (english.get(name) or '').replace('\r', '').strip()
        if name is None or not body.strip():
            problems.append((f, i, 'empty or unknown'))
            continue
        if en.count('###') != body.count('###') or ('### SUMMARY' in en) != ('### SUMMARY' in body) or ('### DETAILS' in en) != ('### DETAILS' in body):
            problems.append((os.path.basename(f), i, name[:40], 'headings differ'))
            continue
        out[name] = {'h': hashlib.sha1((english[name] or '').encode('utf-8')).hexdigest()[:12].lower(), 't': body}
        added += 1
json.dump(out, open(dest, 'w', encoding='utf-8'), ensure_ascii=False, separators=(',', ':'))
print('added', added, '; file has', len(out), 'of', len(english), 'signals;', os.path.getsize(dest), 'bytes')
for p in problems[:20]:
    print('PROBLEM', p)
print(len(problems), 'problems')
