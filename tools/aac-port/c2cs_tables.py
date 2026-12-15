#!/usr/bin/env python3
"""Converts the constant tables of shine (LGPL-2) to a C# class. usage: c2cs_tables.py outfile (reads a checkout of the shine sources: edit the path below)"""
import re, sys
out = sys.argv[1]
ctype = {'int': 'int', 'int32_t': 'int', 'uint32_t': 'uint', 'int16_t': 'short', 'HUFFBITS': 'ushort', 'unsigned char': 'byte'}
res = []
def conv(body, dims, ty):
    # body: text inside outermost braces
    if dims == 1:
        return '{' + body + '}'
    r = []; d = 0; i = 0
    s = '{' + body + '}'
    for ch in s:
        if ch == '{':
            d += 1; r.append('{' if d == 1 else 'new ' + ty + '[] {')
        elif ch == '}': d -= 1; r.append('}')
        else: r.append(ch)
    return ''.join(r)
def grab(path, rename=None):
    t = open(path, encoding='utf-8').read()
    t = re.sub(r'/\*.*?\*/', '', t, flags=re.S)
    for m in re.finditer(r'(?:static\s+)?const\s+(unsigned char|uint32_t|int32_t|int16_t|HUFFBITS|int)\s+(\w+)((?:\[[^\]]*\])+)\s*=\s*\{', t):
        ty = ctype[m.group(1)]; name = m.group(2); dims = m.group(3).count('[')
        if name == 'shine_enwindow' or name == 'shine_huffman_table': continue
        i = m.end() - 1; depth = 0; j = i
        while True:
            if t[j] == '{': depth += 1
            elif t[j] == '}':
                depth -= 1
                if depth == 0: break
            j += 1
        body = t[i + 1:j]
        body = re.sub(r'(\d)u\b', r'\1', body)
        # large uint literals stay valid; int literal over int range for steptab_fraction handled by uint type
        res.append(f'        public static readonly {ty}{"[]" * dims} {name} = {conv(body, dims, ty + "[]" * (dims - 2) if dims > 2 else ty)};\n')
grab('C:/Users/Juri/AppData/Local/Temp/shine/precomputed_tables.c'); grab('C:/Users/Juri/AppData/Local/Temp/shine/huffman.c'); grab('C:/Users/Juri/AppData/Local/Temp/shine/tables.c')
# enwindow: SHINE_EW10(a..j) -> ints
t = open('C:/Users/Juri/AppData/Local/Temp/shine/tables.c', encoding='utf-8').read()
m = re.search(r'shine_enwindow\[\]\s*=\s*\{(.*?)\};', t, flags=re.S)
nums = re.findall(r'-?\d+\.\d+', m.group(1))
vals = [int(float(x) * 0x7fffffff) if float(x) >= 0 else -int(-float(x) * 0x7fffffff) for x in nums]
res.append('        public static readonly int[] shine_enwindow = {' + ','.join(map(str, vals)) + '};\n')
open(out, 'w', encoding='utf-8').write('// Generated from shine (LGPL-2.0, https://github.com/toots/shine) tables by tools/aac-port/c2cs_tables.py - do not edit by hand.\nnamespace SDRCrew.Web.Services.Codec\n{\n    internal static class ShineTables\n    {\n' + ''.join(res) + '    }\n}\n')
print(len(vals), 'enwindow values')
