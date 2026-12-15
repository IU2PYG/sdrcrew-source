"""Dumps the texts to translate into numbered chunks, so a language can be translated chunk by chunk.

  python tools/i18n/dump.py <out_dir> [chunk_size]

Writes into <out_dir>:
  loc_NNN.txt   lines "index|english text"   (texts from Loc.T(it, en) calls; newlines shown as \\n)
  resx_NNN.txt  lines "Key|english text"     (Strings.en.resx)
  loc_all.json  list of the unique English texts, in index order
  resx_all.json {key: english text}
Translations come back as JSON objects {"index or key": "translated text"} (same \\n convention).
"""
import json
import os
import re
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
BS = chr(92)

out = sys.argv[1]
size = int(sys.argv[2]) if len(sys.argv) > 2 else 70
os.makedirs(out, exist_ok=True)

# --- Loc.T texts: reuse the extractor of extract_loc.py -------------------------------------------
sys.path.insert(0, HERE)
import extract_loc  # noqa: E402

calls = extract_loc.extract(os.path.join(ROOT, 'src'))
seen = {}
pats = {}
for c in calls:
    (pats if c['interp'] else seen).setdefault(c['en'], None)
# English texts of the data tables and L() helpers (appended after the Loc.T ones so existing indexes never move)
import extract_tables  # noqa: E402
import re as _re
for t in extract_tables.extract(os.path.join(ROOT, 'src')):
    if isinstance(t, tuple):
        pats.setdefault(t[1], None)
    elif _re.search('[A-Za-z]{4}', t):
        seen.setdefault(t, None)
texts = list(seen)
patterns = list(pats)
json.dump(texts, open(os.path.join(out, 'loc_all.json'), 'w', encoding='utf-8'), ensure_ascii=False)
json.dump(patterns, open(os.path.join(out, 'pat_all.json'), 'w', encoding='utf-8'), ensure_ascii=False)


def esc(t):
    return t.replace(BS, BS + BS).replace('\r', '').replace('\n', BS + 'n').replace('|', BS + 'p')


def chunks(items, n):
    for i in range(0, len(items), n):
        yield items[i:i + n]


for ci, part in enumerate(chunks(list(enumerate(texts)), size)):
    with open(os.path.join(out, 'loc_%03d.txt' % ci), 'w', encoding='utf-8') as f:
        for idx, t in part:
            f.write('%d|%s\n' % (idx, esc(t)))

for ci, part in enumerate(chunks(list(enumerate(patterns)), size)):
    with open(os.path.join(out, 'pat_%03d.txt' % ci), 'w', encoding='utf-8') as f:
        for idx, t in part:
            f.write('%d|%s' % (idx, esc(t)) + chr(10))

# --- resx ----------------------------------------------------------------------------------------
import html

raw = open(os.path.join(ROOT, 'src', 'SDRCrew.Desktop', 'Resources', 'Strings.en.resx'), encoding='utf-8').read()
items = re.findall(r'<data name="([^"]+)" xml:space="preserve"><value>(.*?)</value>', raw, re.S)
resx = {k: html.unescape(v) for k, v in items}
json.dump(resx, open(os.path.join(out, 'resx_all.json'), 'w', encoding='utf-8'), ensure_ascii=False)
for ci, part in enumerate(chunks(list(resx.items()), size)):
    with open(os.path.join(out, 'resx_%03d.txt' % ci), 'w', encoding='utf-8') as f:
        for k, v in part:
            f.write('%s|%s\n' % (k, esc(v)))

print('loc texts:', len(texts), 'chunks:', (len(texts) + size - 1) // size)
print('interpolated patterns:', len(patterns), 'chunks:', (len(patterns) + size - 1) // size)
print('resx entries:', len(resx), 'chunks:', (len(resx) + size - 1) // size)
