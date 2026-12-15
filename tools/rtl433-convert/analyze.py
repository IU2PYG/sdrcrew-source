import os, re, subprocess, sys, glob, collections
root = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..'))
src = os.path.join(root, 'research_notes', 'src_rtl_433', 'src', 'devices')
out = os.path.join(root, 'src', 'SDRCrew.Web', 'Services', 'Rtl433Native', 'Auto')
manual = set(open(os.path.join(os.path.dirname(__file__), 'manual.txt')).read().split())
def run(cmd): return subprocess.run(cmd, capture_output=True, text=True, cwd=root).stdout
for f in glob.glob(os.path.join(out, '*.cs')): os.remove(f)
files = [f for f in sorted(os.listdir(src)) if f.endswith('.c') and f[:-2] not in manual]
print(run([sys.executable, os.path.join(root, 'tools', 'rtl433-convert', 'convert.py'), src, out] + files).split('\n')[0])
open(os.path.join(out, 'AutoRegistry.cs'), 'w').write('namespace SDRCrew.Web.Services.Rtl433Native.Auto { internal static class AutoRegistry { internal static void Register(System.Collections.Generic.List<DeviceDef> l) { } } }\n')
for rnd in range(4):
    log = run(['dotnet', 'build', 'src/SDRCrew.Web', '-c', 'Release', '-p:UseSharedCompilation=false'])
    syn = set(f for f, c in re.findall(r'Auto.(\w+)\.cs\(\d+,\d+\): error CS(\d+)', log) if int(c) in {1001,1002,1003,1010,1011,1012,1013,1014,1015,1016,1017,1018,1019,1020,1021,1022,1023,1024,1025,1026,1027,1028,1029,1031,1032,1033,1034,1035,1036,1037,1038,1039,1040,1041,1043,1044,1056,1057,1513,1514,1515,1517,1519,1520,1525,1526,1528,1547,1552,1553,1585,1586,1597})
    if not syn: break
    for b in syn:
        p2 = os.path.join(out, b + '.cs')
        if os.path.exists(p2): os.remove(p2)
    print('dropped (syntax)', len(syn))
errs = re.findall(r'Auto.(\w+)\.cs\((\d+),(\d+)\): error (CS\d+): ([^\[]*)', log)
byfile = collections.OrderedDict()
for f, l, c, code, msg in errs: byfile.setdefault(f, []).append((int(l), int(c), code, msg.strip()))
print('files with errors', len(byfile), 'of', len(glob.glob(os.path.join(out, 'Dev_*.cs')) or glob.glob(os.path.join(out, '*.cs'))))
cnt = collections.Counter()
for f, es in byfile.items(): cnt[(es[0][2], es[0][3][:80])] += 1
for k, v in cnt.most_common(25): print(v, k)
open(os.path.join(os.path.dirname(__file__), 'errors.txt'), 'w').write('\n'.join('%s %s' % (f, es[0]) for f, es in byfile.items()))
