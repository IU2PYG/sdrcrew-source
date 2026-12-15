#!/usr/bin/env python3
"""Builds SDRCrew.Web and prints every compile error in Rescued/ with the code around it (the generated lines are very long).
   python tools/rtl433-convert/rescued_errors.py [file-substring]"""
import re, subprocess, os, sys
root = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..'))
base = os.path.join(root, 'src', 'SDRCrew.Web', 'Services', 'Rtl433Native', 'Rescued')
flt = sys.argv[1] if len(sys.argv) > 1 else ''
log = subprocess.run(['dotnet', 'build', 'src/SDRCrew.Web', '-c', 'Release', '-p:UseSharedCompilation=false'], capture_output=True, text=True, cwd=root, encoding='utf-8', errors='replace').stdout
seen = set(); cache = {}
for l in log.split('\n'):
    m = re.search(r'Rescued[\\/](\w+)\.cs\((\d+),(\d+)\): error (CS\d+): (.{0,90})', l)
    if not m or flt not in m.group(1): continue
    n, ln, col = m.group(1), int(m.group(2)), int(m.group(3))
    if (n, ln, col) in seen: continue
    seen.add((n, ln, col))
    L = cache.setdefault(n, open(os.path.join(base, n + '.cs'), encoding='utf-8', errors='replace').read().split('\n'))
    print(n, ln, col, m.group(4), m.group(5)[:60], '|', L[ln - 1][max(0, col - 90):col + 50])
print('errors:', len(seen))
