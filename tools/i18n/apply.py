"""Merges translations of the texts listed by missing.py into src/SDRCrew.Web/Translations/<code>.json.

  python tools/i18n/apply.py <code> <dir>

<dir> holds miss_all.json (from missing.py) and <code>_miss_NNN.json files {"index": "translation"}. Placeholders and
line breaks are checked like in build.py; in a pattern every {} (hole) may be written as {} in order or as {0}, {1}..."""
import glob
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
BS = chr(92)
NBSP = ' '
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


def typo(t):
    if code != 'fr':
        return t
    t = re.sub(r' ([:;?!»])', NBSP + r'\1', t)
    return t.replace('« ', '«' + NBSP)


def ph(t):
    return sorted(re.findall(r'\{\d+(?::[^}]*)?\}', t))


miss = json.load(open(os.path.join(d, 'miss_all.json'), encoding='utf-8'))
tr_all = {}
for f in sorted(glob.glob(os.path.join(d, code + '_miss_*.json'))):
    tr_all.update(json.load(open(f, encoding='utf-8')))

path = os.path.join(ROOT, 'src', 'SDRCrew.Web', 'Translations', code + '.json')
table = json.load(open(path, encoding='utf-8')) if os.path.exists(path) else {}
added = 0
problems = []
for k, v in tr_all.items():
    m = miss[int(k)]
    en = m['en']
    tr = typo(unesc(v))
    if m['kind'] == 'plain':
        if ph(en) != ph(tr) or en.count('\n') != tr.count('\n'):
            problems.append((k, en[:60], tr[:60]))
            continue
    else:
        holes = en.count('{}')
        if re.search(r'\{\d+\}', tr):
            if sorted(set(int(x) for x in re.findall(r'\{(\d+)\}', tr))) != list(range(holes)):
                problems.append((k, en[:60], tr[:60]))
                continue
        else:
            if tr.count('{}') != holes:
                problems.append((k, en[:60], tr[:60]))
                continue
            it = iter(range(holes))
            tr = re.sub(r'\{\}', lambda mm: '{%d}' % next(it), tr)
    table[en] = tr
    added += 1
json.dump(table, open(path, 'w', encoding='utf-8'), ensure_ascii=False, indent=0, sort_keys=True)
print('added', added, 'of', len(miss), '; table now has', len(table), 'entries')
for p in problems[:25]:
    print('PROBLEM', p)
print(len(problems), 'problems;', len(miss) - len(tr_all), 'still missing')
