#!/usr/bin/env python3
"""Converts the JAAD (public domain) table interfaces to C# static classes. usage: conv_tables.py <java> <out.cs> <Namespace> <ClassName>"""
import re, sys
src, out, ns, cls = sys.argv[1:5]
t = open(src, encoding='utf-8', errors='replace').read()
t = re.sub(r'^package .*?;|^import .*?;', '', t, flags=re.M)
# strip the interface header/closing
m = re.search(r'interface\s+\w+[^{]*\{', t)
body = t[m.end():t.rindex('}')]
res = []
pos = 0
decl = re.compile(r'(?:public\s+)?(?:static\s+)?(?:final\s+)?(int|float|double|byte|short|long|boolean)((?:\s*\[\s*\])+)\s+(\w+)\s*=\s*\{')
const = re.compile(r'^\s*(?:public\s+)?(?:static\s+)?(?:final\s+)?(int|float|double|long|boolean)\s+(\w+)\s*=\s*([^;{]+);', re.M)
def conv_init(s, i, base, dims):
    """s[i] == '{'; returns (text, next index)"""
    assert s[i] == '{'
    depth = 0; j = i; out_ = []
    # find matching brace
    while True:
        c = s[j]
        if c == '{': depth += 1
        elif c == '}':
            depth -= 1
            if depth == 0: break
        j += 1
    inner = s[i:j+1]
    # rewrite nested braces by depth
    r = []; d = 0
    for ch in inner:
        if ch == '{':
            d += 1
            if d == 1: r.append('{')
            else:
                rem = dims - (d - 1)
                r.append('new ' + base + '[]' * max(rem, 1) + ' {')
        elif ch == '}':
            d -= 1; r.append('}')
        else: r.append(ch)
    return ''.join(r), j + 1
lines = []
i = 0
while True:
    mm = decl.search(body, i)
    if not mm: break
    base, br, name = mm.group(1), mm.group(2), mm.group(3)
    dims = br.count('[')
    text, nxt = conv_init(body, mm.end() - 1, base, dims)
    # statement ends with ;
    k = body.index(';', nxt)
    ctype = base + '[]' * dims
    lines.append(f'        public static readonly {ctype} {name} = {text};\n')
    i = k + 1
# scalar constants outside arrays (only those not inside braces): scan remaining text
rest = []
depth = 0; start = 0
for mm in const.finditer(body):
    # skip matches inside an array initializer: compute brace depth before the match
    pre = body[:mm.start()]
    if pre.count('{') - pre.count('}') != 0: continue
    lines.insert(0, f'        public const {mm.group(1)} {mm.group(2)} = {mm.group(3).strip()};\n')
open(out, 'w', encoding='utf-8').write(f'// Generated from JAAD (public domain AAC decoder) by tools/aac-port/conv_tables.py - do not edit by hand.\nnamespace {ns}\n{{\n    internal static class {cls}\n    {{\n' + ''.join(lines) + '    }\n}\n')
