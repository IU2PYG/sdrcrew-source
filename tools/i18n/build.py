"""Builds the files of one language from the translated chunks and checks them.

  python tools/i18n/build.py <code> <dir>

<dir> holds what dump.py wrote (loc_all.json, resx_all.json) plus the translated chunks
  <code>_loc_NNN.json   {"index": "translated text"}
  <code>_resx_NNN.json  {"Key": "translated text"}
(newlines written as \\n, the | sign as \\p, exactly as in the dumped chunks).

Writes src/SDRCrew.Web/Translations/<code>.json (English text -> translated) and
src/SDRCrew.Desktop/Resources/Strings.<code>.resx (copy of Strings.en.resx with the translated values).
A text with no translation keeps its English text. Placeholders ({0}, {1:N0}) and \\n counts must match."""
import glob
import html
import json
import os
import re
import sys

BS = chr(92)
HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
code, d = sys.argv[1], sys.argv[2]


def unesc(t):
    out = []
    i = 0
    while i < len(t):
        if t[i] == BS and i + 1 < len(t):
            n = t[i + 1]
            out.append({'n': '\n', 'p': '|', BS: BS}.get(n, BS + n))
            i += 2
        else:
            out.append(t[i])
            i += 1
    return ''.join(out)


NBSP = ' '


def typo(t):
    """French typography: non-breaking space before : ; ? ! and inside « »."""
    if code != 'fr':
        return t
    t = re.sub(r' ([:;?!»])', NBSP + r'\1', t)
    t = t.replace('« ', '«' + NBSP)
    return t


def load(pattern):
    merged = {}
    for f in sorted(glob.glob(os.path.join(d, pattern))):
        merged.update(json.load(open(f, encoding='utf-8')))
    return merged


def ph(t):
    return sorted(re.findall(r'\{\d+(?::[^}]*)?\}', t))


problems = []

# --- Loc.T table ---------------------------------------------------------------------------------
texts = json.load(open(os.path.join(d, 'loc_all.json'), encoding='utf-8'))
loc = load(code + '_loc_*.json')
table = {}
for k, v in loc.items():
    en = texts[int(k)]
    tr = typo(unesc(v))
    if ph(en) != ph(tr):
        problems.append(('loc', k, 'placeholders', en[:60], tr[:60]))
        continue
    if en.count('\n') != tr.count('\n'):
        problems.append(('loc', k, 'newlines', en[:60], tr[:60]))
    table[en] = tr
# --- interpolated patterns: key = English template with {} for each value; the translation may write {} (in order) or {0}, {1} ---
pat_en = json.load(open(os.path.join(d, 'pat_all.json'), encoding='utf-8')) if os.path.exists(os.path.join(d, 'pat_all.json')) else []
pat_tr = load(code + '_pat_*.json')
npat = 0
for k, v in pat_tr.items():
    en = pat_en[int(k)]
    tr = typo(unesc(v))
    holes = en.count('{}')
    if re.search(r'\{\d+\}', tr):
        nums = sorted(int(x) for x in re.findall(r'\{(\d+)\}', tr))
        if sorted(set(nums)) != list(range(holes)):
            problems.append(('pat', k, 'hole numbers', en[:60], tr[:60]))
            continue
    else:
        if tr.count('{}') != holes:
            problems.append(('pat', k, 'holes', en[:60], tr[:60]))
            continue
        it = iter(range(holes))
        tr = re.sub(r'\{\}', lambda m: '{%d}' % next(it), tr)
    table[en] = tr
    npat += 1
print('patterns:', npat, 'of', len(pat_en))

out_json = os.path.join(ROOT, 'src', 'SDRCrew.Web', 'Translations', code + '.json')
os.makedirs(os.path.dirname(out_json), exist_ok=True)
json.dump(table, open(out_json, 'w', encoding='utf-8'), ensure_ascii=False, indent=0, sort_keys=True)
print('Loc table:', len(table), 'of', len(texts), 'texts translated ->', out_json)

# --- resx ----------------------------------------------------------------------------------------
resx_en = json.load(open(os.path.join(d, 'resx_all.json'), encoding='utf-8'))
resx_tr = {k: typo(unesc(v)) for k, v in load(code + '_resx_*.json').items()}
for k, tr in list(resx_tr.items()):
    en = resx_en.get(k)
    if en is None:
        problems.append(('resx', k, 'unknown key', '', ''))
        del resx_tr[k]
    elif ph(en) != ph(tr):
        problems.append(('resx', k, 'placeholders', en[:60], tr[:60]))
        del resx_tr[k]
    elif en.count('\n') != tr.count('\n'):
        problems.append(('resx', k, 'newlines', en[:60], tr[:60]))

src = os.path.join(ROOT, 'src', 'SDRCrew.Desktop', 'Resources', 'Strings.en.resx')
raw = open(src, encoding='utf-8').read()


def repl(m):
    key = m.group(1)
    val = resx_tr.get(key)
    if val is None:
        return m.group(0)
    body = html.escape(val, quote=False)
    return '<data name="%s" xml:space="preserve"><value>%s</value>' % (key, body)


new = re.sub(r'<data name="([^"]+)" xml:space="preserve"><value>(.*?)</value>', repl, raw, flags=re.S)
dst = os.path.join(ROOT, 'src', 'SDRCrew.Desktop', 'Resources', 'Strings.%s.resx' % code)
open(dst, 'w', encoding='utf-8', newline='').write(new)
print('resx:', len(resx_tr), 'of', len(resx_en), 'entries translated ->', dst)

missing = [k for k in resx_en if k not in resx_tr]
print('resx still in English:', len(missing))
print('loc still in English:', len(texts) - len(table))
for p in problems[:25]:
    print('PROBLEM', p)
print(len(problems), 'problems')
