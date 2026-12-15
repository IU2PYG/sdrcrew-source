"""Lists the texts that have no translation yet in a language, so a language can be completed after the code changed.

  python tools/i18n/missing.py <code> <out_dir> [chunk_size]

Looks at the texts the source has now (Loc.T calls, data tables, interpolated patterns) and at the keys of
src/SDRCrew.Web/Translations/<code>.json. Writes <out_dir>/miss_all.json (list of {"kind", "en"}) and miss_NNN.txt
chunks ("index|text", same escaping as dump.py). Translate them into <code>_miss_NNN.json {"index": "translation"} and
run apply.py. Resource strings (Strings.resx) are keyed by name and checked by build.py instead."""
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, HERE)
import extract_loc  # noqa: E402
import extract_tables  # noqa: E402

BS = chr(92)
code, out = sys.argv[1], sys.argv[2]
size = int(sys.argv[3]) if len(sys.argv) > 3 else 70
os.makedirs(out, exist_ok=True)

table_path = os.path.join(ROOT, 'src', 'SDRCrew.Web', 'Translations', code + '.json')
have = json.load(open(table_path, encoding='utf-8')) if os.path.exists(table_path) else {}

texts = {}
pats = {}
for c in extract_loc.extract(os.path.join(ROOT, 'src')):
    (pats if c['interp'] else texts).setdefault(c['en'], None)
for t in extract_tables.extract(os.path.join(ROOT, 'src')):
    if isinstance(t, tuple):
        pats.setdefault(t[1], None)
    elif re.search('[A-Za-z]{4}', t):
        texts.setdefault(t, None)

missing = [{'kind': 'plain', 'en': t} for t in texts if t not in have and t != 'en-US']
missing += [{'kind': 'pat', 'en': t} for t in pats if t not in have]
json.dump(missing, open(os.path.join(out, 'miss_all.json'), 'w', encoding='utf-8'), ensure_ascii=False)


def esc(t):
    return t.replace(BS, BS + BS).replace('\r', '').replace('\n', BS + 'n').replace('|', BS + 'p')


for ci in range(0, len(missing), size):
    with open(os.path.join(out, 'miss_%03d.txt' % (ci // size)), 'w', encoding='utf-8') as f:
        for i in range(ci, min(ci + size, len(missing))):
            f.write('%d|%s' % (i, esc(missing[i]['en'])) + chr(10))
print(len(missing), 'texts without a', code, 'translation (', sum(1 for m in missing if m['kind'] == 'pat'), 'patterns )')
