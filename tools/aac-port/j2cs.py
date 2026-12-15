#!/usr/bin/env python3
"""Mechanical Java -> C# conversion of the JAAD (public domain) SBR / PS sources. usage: j2cs.py in.java out.cs Class [usingstatic,...]"""
import re, sys
src, out, cls = sys.argv[1:4]
extra = sys.argv[4].split(',') if len(sys.argv) > 4 and sys.argv[4] else []
t = open(src, encoding='utf-8', errors='replace').read()
t = re.sub(r'^\s*package .*?;', '', t, flags=re.M)
t = re.sub(r'^\s*import .*?;', '', t, flags=re.M)
t = re.sub(r'/\*\*.*?\*/', '', t, flags=re.S)
t = re.sub(r'@Override', '', t)
t = re.sub(r'\bthrows\s+\w+(\s*,\s*\w+)*', '', t)
t = re.sub(r'\bfinal\s+', '', t)
t = re.sub(r'\bboolean\b', 'bool', t)
t = re.sub(r'\bBitStream\b', 'SbrBits', t)
# class header
t = re.sub(r'\b(public\s+)?(abstract\s+)?class\s+(\w+)\s+(extends\s+\w+\s+)?(implements\s+[\w,\s.]+)?\{', lambda m: f'internal sealed class {m.group(3)}\n    {{', t, count=1)
t = re.sub(r'\binterface\b', 'class', t)
# multi dimensional allocations: new T[a][b]... (all dims sized) -> Jag.New<T>(a, b, ...)
def alloc(m):
    typ = m.group(1); dims = re.findall(r'\[([^\[\]]+)\]', m.group(2))
    return f'Jag.New<{typ}>({", ".join(dims)})'
t = re.sub(r'new\s+(int|float|double|bool|byte|long|short)((?:\s*\[[^\[\]]+\]){2,4})(?!\s*\[\s*\])', alloc, t)
t = re.sub(r'\bArrays\.fill\b', 'J.Fill', t)
t = re.sub(r'\bArrays\.copyOf\b', 'J.CopyOf', t)
t = re.sub(r'\bSystem\.arraycopy\b', 'Array.Copy', t)
for a, b in [('sqrt', 'Sqrt'), ('max', 'Max'), ('min', 'Min'), ('abs', 'Abs'), ('pow', 'Pow'), ('cos', 'Cos'), ('sin', 'Sin'), ('log', 'Log'), ('exp', 'Exp'),
             ('floor', 'Floor'), ('ceil', 'Ceiling'), ('atan2', 'Atan2'), ('log10', 'Log10'), ('tan', 'Tan'), ('atan', 'Atan'), ('acos', 'Acos')]:
    t = re.sub(r'\bMath\.' + a + r'\(', 'Math.' + b + '(', t)
t = re.sub(r'\bMath\.round\(', 'J.Round(', t)
t = re.sub(r'\.length\b', '.Length', t)
t = re.sub(r'\.clone\(\)', '.Clone()', t)
t = re.sub(r'\bLOGGER\.[a-z]+\([^;]*\);', '', t)
head = '// Generated from JAAD (public domain AAC decoder) by tools/aac-port/j2cs.py, then fixed by hand where C# differs.\nusing System;\nusing System.Collections.Generic;\n' + ''.join(f'using static SDRCrew.Web.Services.Aac.{e};\n' for e in extra) + 'namespace SDRCrew.Web.Services.Aac\n{\n'
open(out, 'w', encoding='utf-8').write(head + t + '\n}\n')
