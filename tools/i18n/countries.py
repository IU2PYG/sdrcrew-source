"""Lists the distinct English country names the program can show (callsign prefixes + AIS flag table) that have no
translation in Translations/<code>.json.   python tools/i18n/countries.py <code> <out.txt>"""
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
code, out = sys.argv[1], sys.argv[2]
names = set()
for line in open(os.path.join(ROOT, 'data', 'cty_prefixes.csv'), encoding='utf-8'):
    line = line.rstrip('\n')
    if ',' in line:
        names.add(line.split(',', 1)[1])
ais = open(os.path.join(ROOT, 'src', 'SDRCrew.Web', 'Services', 'Ais', 'AisDecoder.cs'), encoding='utf-8').read()
for m in re.finditer(r'\[\d+\]\s*=\s*"([^"]+)"', ais):
    names.add(m.group(1))
tp = os.path.join(ROOT, 'src', 'SDRCrew.Web', 'Translations', code + '.json')
have = json.load(open(tp, encoding='utf-8')) if os.path.exists(tp) else {}
missing = sorted(n for n in names if n not in have)
json.dump(missing, open(out + '.json', 'w', encoding='utf-8'), ensure_ascii=False)
with open(out, 'w', encoding='utf-8') as f:
    for i, n in enumerate(missing):
        f.write('%d|%s\n' % (i, n))
print(len(names), 'country names;', len(missing), 'without a', code, 'translation')
