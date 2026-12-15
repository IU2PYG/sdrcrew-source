import re, subprocess, os, sys, collections
root = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..'))
out = os.path.join(root, 'src', 'SDRCrew.Web', 'Services', 'Rtl433Native', 'Auto')
log = subprocess.run(['dotnet', 'build', 'src/SDRCrew.Web', '-c', 'Release', '-p:UseSharedCompilation=false'], capture_output=True, text=True, cwd=root).stdout
want = sys.argv[1] if len(sys.argv) > 1 else 'CS1'
seen = collections.Counter(); n = int(sys.argv[2]) if len(sys.argv) > 2 else 10
for m in re.finditer(r'Auto.(\w+)\.cs\((\d+),(\d+)\): error (CS\d+): ([^\[]*)', log):
    f, l, c, code, msg = m.group(1), int(m.group(2)), int(m.group(3)), m.group(4), m.group(5)
    if not code.startswith(want) or seen[f] >= 1 or sum(seen.values()) >= n: continue
    seen[f] += 1
    t = open(os.path.join(out, f + '.cs'), encoding='utf-8').read().split('\n')[l - 1]
    print(f, code, msg[:80].strip(), '\n    ...' + t[max(0, c - 110):c + 50])
