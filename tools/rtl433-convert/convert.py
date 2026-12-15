#!/usr/bin/env python3
"""Translates the device decoders of rtl_433 (src/devices/*.c, GPL-2.0-or-later) into C# for SDRCrew.Web/Services/Rtl433Native/Auto.

It is a pragmatic translator, not a C compiler: it handles the patterns the decoders use (bit buffer calls, data_make, checksums, C truthiness).
Whatever it cannot translate makes the C# fail to compile; those files are then listed in skip.txt and ported by hand.

  python tools/rtl433-convert/convert.py <rtl_433 src/devices dir> <output dir> [file.c ...]
"""
import os, re, sys

TYPES = {
    'uint8_t': 'byte', 'int8_t': 'sbyte', 'uint16_t': 'ushort', 'int16_t': 'short', 'uint32_t': 'uint', 'int32_t': 'int',
    'uint64_t': 'ulong', 'int64_t': 'long', 'unsigned': 'int', 'int': 'int', 'float': 'float', 'double': 'double',
    'char': 'char', 'size_t': 'int', 'bool': 'bool', 'unsigned char': 'byte', 'unsigned int': 'int', 'short': 'short', 'long': 'long',
}
CAST_TYPES = {'byte', 'sbyte', 'ushort', 'short', 'uint', 'ulong', 'float', 'char'}

MODS = {
    'OOK_PULSE_PWM': 'OokPwm', 'OOK_PULSE_PPM': 'OokPpm', 'OOK_PULSE_PCM': 'OokPcm', 'OOK_PULSE_MANCHESTER_ZEROBIT': 'OokManchesterZeroBit',
    'OOK_PULSE_DMC': 'OokDmc', 'OOK_PULSE_PIWM_RAW': 'OokPiwmRaw', 'OOK_PULSE_PIWM_DC': 'OokPiwmDc', 'OOK_PULSE_NRZS': 'OokNrzs', 'OOK_PULSE_PWM_OSV1': 'OokOsv1', 'OOK_PULSE_RZI': 'OokRzi', 'OOK_PULSE_RZ': 'OokPcm', 'FSK_PULSE_PCM': 'FskPcm', 'FSK_PULSE_PWM': 'FskPwm', 'FSK_PULSE_MANCHESTER_ZEROBIT': 'FskManchesterZeroBit',
}

BB_METHODS = {
    'search': 'Search', 'extract_bytes': 'ExtractBytes', 'manchester_decode': 'ManchesterDecode', 'differential_manchester_decode': 'DifferentialManchesterDecode',
    'invert': 'Invert', 'find_repeated_row': 'FindRepeatedRow', 'find_repeated_prefix': 'FindRepeatedPrefix', 'count_repeats': 'CountRepeats',
    'compare_rows': 'CompareRows', 'add_bit': 'AddBit', 'add_row': 'AddRow', 'add_sync': 'AddSync', 'clear': 'Clear', 'nrzs_decode': 'NrzsDecode', 'nrzm_decode': 'NrzmDecode',
}


def strip_comments(s):
    s = re.sub(r'/\*.*?\*/', lambda m: '\n' * m.group(0).count('\n'), s, flags=re.S)
    s = re.sub(r'//[^\n]*', '', s)
    s = re.sub(r'\\\n', ' ', s)
    return s


def match_paren(s, i, open_c='(', close_c=')'):
    """index of the bracket closing the one at s[i]"""
    d = 0; q = None; j = i
    while j < len(s):
        c = s[j]
        if q:
            if c == '\\': j += 2; continue
            if c == q: q = None
        elif c in '"\'': q = c
        elif c == open_c: d += 1
        elif c == close_c:
            d -= 1
            if d == 0: return j
        j += 1
    return -1


def split_top(s, sep=','):
    out = []; d = 0; q = None; cur = []; i = 0
    while i < len(s):
        c = s[i]
        if q:
            cur.append(c)
            if c == '\\': cur.append(s[i + 1]); i += 2; continue
            if c == q: q = None
        elif c in '"\'': q = c; cur.append(c)
        elif c in '([{': d += 1; cur.append(c)
        elif c in ')]}': d -= 1; cur.append(c)
        elif c == sep and d == 0:
            out.append(''.join(cur)); cur = []
        else: cur.append(c)
        i += 1
    out.append(''.join(cur))
    return out


CMP = re.compile(r'(==|!=|<=|>=|(?<![<>-])<(?![<=])|(?<![<>-])>(?![>=]))')


def has_top_cmp(e):
    d = 0; q = None; i = 0
    while i < len(e):
        c = e[i]
        if q:
            if c == '\\': i += 2; continue
            if c == q: q = None
        elif c in '"\'': q = c
        elif c in '([{': d += 1
        elif c in ')]}': d -= 1
        elif d == 0:
            if e[i:i + 2] in ('==', '!=', '<=', '>='): return True
            if c in '<>' and e[i:i + 2] not in ('<<', '>>') and (i == 0 or e[i - 1] not in '<>-') and not (c == '>' and i > 0 and e[i - 1] == '-'): return True
        i += 1
    return False


def tobool(e):
    """a C condition as a C# bool"""
    e = e.strip()
    if not e: return 'true'
    parts = split_logic(e, '||')
    if len(parts) > 1: return ' || '.join(tobool(p) for p in parts)
    parts = split_logic(e, '&&')
    if len(parts) > 1: return ' && '.join(tobool(p) for p in parts)
    if e.startswith('!') and not e.startswith('!='):
        inner = e[1:].strip()
        if inner.startswith('(') and match_paren(inner, 0) == len(inner) - 1: return '!(' + tobool(inner[1:-1]) + ')'
        if re.fullmatch(r'[\w\.\[\]]+', inner) or re.fullmatch(r'[\w\.]+\(.*\)', inner): return '(' + inner + ') == 0' if not inner.startswith('str') else inner
        return '(' + inner + ') == 0'
    if e.startswith('(') and match_paren(e, 0) == len(e) - 1: return '(' + tobool(e[1:-1]) + ')'
    if has_top_cmp(e): return e
    if e in ('true', 'false'): return e
    return '((' + e + ') != 0)'


def split_logic(e, op):
    out = []; d = 0; q = None; cur = ''; i = 0
    while i < len(e):
        c = e[i]
        if q:
            cur += c
            if c == '\\': cur += e[i + 1]; i += 2; continue
            if c == q: q = None
        elif c in '"\'': q = c; cur += c
        elif c in '([{': d += 1; cur += c
        elif c in ')]}': d -= 1; cur += c
        elif d == 0 and e[i:i + 2] == op: out.append(cur); cur = ''; i += 2; continue
        else: cur += c
        i += 1
    out.append(cur)
    return out if len(out) > 1 else [e]


CS_KEYWORDS = ('byte class event string object base params ref out in is as lock checked fixed operator namespace internal decimal delegate implicit explicit '
               'foreach using virtual override abstract sealed readonly stackalloc unchecked unsafe finally try catch throw new this typeof uint ulong ushort sbyte '
               'value var dynamic async await record init when with').split()


def rename_keywords(s):
    out = []; i = 0; n = len(s); pat = re.compile(r'[A-Za-z_]\w*')
    while i < n:
        c = s[i]
        if c in ('"', "'"):
            j = i + 1
            while j < n and s[j] != c:
                j += 2 if s[j] == chr(92) else 1
            out.append(s[i:j + 1]); i = j + 1
        elif c.isalpha() or c == '_':
            m = pat.match(s, i); w = m.group(0)
            out.append('k_' + w if w in CS_KEYWORDS else w); i = m.end()
        else:
            out.append(c); i += 1
    return ''.join(out)


class Fn:
    pass


class Conv:
    def __init__(self, name):
        self.scalar_buf = set()
        self.cls = 'Dev_' + re.sub(r'\W', '_', name)
        self.consts = []
        self.funcs = []
        self.devices = []
        self.byte_arrays = set()
        self.var_types = {}

    # ------------------------------------------------------------------ expressions
    def expr(self, e, cond=False):
        e = self.expr0(e, cond)
        if not cond: e = self.ternary(e)
        return e

    def ternary(self, e):
        if '?' not in e: return e
        out = []; i = 0; n = len(e)
        while i < n:
            c = e[i]
            if c in ('"', "'"):
                j = i + 1
                while j < n and e[j] != c: j += 2 if e[j] == chr(92) else 1
                out.append(e[i:j + 1]); i = j + 1
            elif c in '([':
                j = match_paren(e, i, c, ')' if c == '(' else ']')
                if j < 0: out.append(c); i += 1; continue
                inner = ', '.join(self.ternary_top(x.strip()) if '?' in x else x.strip() for x in split_top(e[i + 1:j]))
                out.append(c + inner + (')' if c == '(' else ']')); i = j + 1
            else: out.append(c); i += 1
        return self.ternary_top(''.join(out))

    def ternary_top(self, e):
        d = 0; q = None; i = 0; qi = -1
        while i < len(e):
            c = e[i]
            if q:
                if c == chr(92): i += 2; continue
                if c == q: q = None
            elif c in ('"', "'"): q = c
            elif c in '([{': d += 1
            elif c in ')]}': d -= 1
            elif c == '?' and d == 0: qi = i; break
            i += 1
        if qi < 0: return e
        d = 0; q = None; i = qi + 1; ci = -1; nest = 0
        while i < len(e):
            c = e[i]
            if q:
                if c == chr(92): i += 2; continue
                if c == q: q = None
            elif c in ('"', "'"): q = c
            elif c in '([{': d += 1
            elif c in ')]}': d -= 1
            elif c == '?' and d == 0: nest += 1
            elif c == ':' and d == 0:
                if nest == 0: ci = i; break
                nest -= 1
            i += 1
        if ci < 0: return e
        return '(' + tobool(e[:qi]) + ' ? ' + self.ternary_top(e[qi + 1:ci].strip()) + ' : ' + self.ternary_top(e[ci + 1:].strip()) + ')'

    def val(self, e):
        """an expression used as a number: comparisons and logic become 0 / 1"""
        x = self.expr(e)
        if '?' in x: return x
        core = x.strip()
        while core.startswith('(') and match_paren(core, 0) == len(core) - 1: core = core[1:-1].strip()
        if core != x.strip() and (has_top_cmp(core) or len(split_logic(core, '&&')) > 1 or len(split_logic(core, '||')) > 1): x = core
        if has_top_cmp(x) or len(split_logic(x, '&&')) > 1 or len(split_logic(x, '||')) > 1:
            if not x.strip().startswith('(') or match_paren(x.strip(), 0) != len(x.strip()) - 1 or True:
                return '(' + tobool(x) + ' ? 1 : 0)'
        return x

    def expr0(self, e, cond=False):
        e = e.strip()
        e = re.sub(r'\bbitbuffer->', 'bitbuffer.', e)
        e = e.replace('->', '.')
        e = re.sub(r'\.bb\b', '.Bb', e); e = re.sub(r'\.bits_per_row\b', '.BitsPerRow', e); e = re.sub(r'\.num_rows\b', '.NumRows', e)
        e = re.sub(r'\.syncs_before_row\b', '.SyncsBeforeRow', e)
        # bitbuffer_xxx(&b, ...) -> b.Xxx(...)
        def bbm(m):
            name = BB_METHODS.get(m.group(1))
            if not name: return m.group(0)
            return m.group(2) + '.' + name + '(' + (m.group(3) or '')
        e = re.sub(r'\bbitbuffer_(\w+)\(\s*&?(\w+)\s*(?:,\s*)?', lambda m: (BB_METHODS.get(m.group(1)) and m.group(2) + '.' + BB_METHODS[m.group(1)] + '(') or m.group(0), e)
        e = e.replace('bitbuffer.Invert()', 'bitbuffer.Invert()')
        e = re.sub(r'\(\s*(u?int(?:8|16|32|64)_t)\s*\)', lambda m: '(' + TYPES[m.group(1)] + ')', e)
        e = re.sub(r'\(\s*unsigned(?: int)?\s*\)', '(int)', e)
        e = re.sub(r'\(\s*(?:unsigned )?char\s*\)', '(byte)', e)
        e = re.sub(r'\(\s*size_t\s*\)', '(int)', e)
        e = re.sub(r'\(\s*(?:long long unsigned|unsigned long long|unsigned long)\s*\)', '(ulong)', e)
        e = re.sub(r'\(\s*(?:long long|long)\s*\)', '(long)', e)
        e = re.sub(r'\(\s*(u?int(?:8|16|32|64)_t)\s*\[\s*\]\s*\)\s*\{([^}]*)\}', lambda m: 'new %s[] {%s}' % (TYPES[m.group(1)], m.group(2)), e)
        e = re.sub(r'&(\w+)\[(.+?)\]', r'\1.AsSpan(\2)', e)
        e = re.sub(r'(?<=[,(])\s*&(\w+)\b(?!\s*[\[(])', r' \1', e)
        e = re.sub(r'\bsizeof\s*\(\s*(\w+)\s*\)', lambda m: m.group(1) + '.Length', e)
        e = re.sub(r'\bsizeof\s+(\w+)', lambda m: m.group(1) + '.Length', e)
        e = re.sub(r'\bNULL\b', 'null', e)
        e = re.sub(r'!!\s*(\w+(?:\[[^\]]*\])?)', r'(\1 != 0 ? 1 : 0)', e)
        if not cond:
            e = re.sub(r'(?<![=!<>])!(?!=)\s*(\w+(?:\[[^\]]*\])?(?:\.\w+)*)', r'(\1 == 0 ? 1 : 0)', e)
            e = re.sub(r'(?<![=!<>])!\s*\(([^()]*(?:\([^()]*\)[^()]*)*)\)', lambda m: '((' + m.group(1) + ') == 0 ? 1 : 0)', e)
        for nm in sorted(self.byte_arrays, key=len, reverse=True):
            e = re.sub(r'(?<![\w\.\]])%s\s*\+\s*([\w\(\)\*\+\-/ ]+?)(?=[,\)])' % re.escape(nm), lambda m: nm + '.AsSpan(' + m.group(1).strip() + ')', e)
        return e

    def bool_in(self, e):
        return tobool(self.expr(e, True))

    # ------------------------------------------------------------------ data_make
    def data_make(self, args):
        a = split_top(args)
        a = [x.strip() for x in a if x.strip() != '']
        parts = []; i = 0
        while i < len(a) and a[i] != 'NULL':
            key = a[i]; i += 2                                      # key, label
            cond = None; fmt = None
            while i < len(a) and a[i] in ('DATA_COND', 'DATA_FORMAT'):
                if a[i] == 'DATA_COND': cond = a[i + 1]; i += 2
                else: fmt = a[i + 1]; i += 2
            typ = a[i]; val = a[i + 1] if i + 1 < len(a) else '0'; i += 2
            if typ == 'DATA_ARRAY': raise ValueError('data array')
            v = self.expr(val)
            if typ == 'DATA_DOUBLE': v = '(double)(' + v + ')'
            elif typ == 'DATA_INT' and fmt and re.search(r'%0?\d*[xX]', fmt):
                m = re.search(r'%(0?)(\d*)([xX])', fmt)
                v = '(' + v + ').ToString("' + m.group(3) + (m.group(2) or '') + '")'
            elif typ == 'DATA_INT' and not re.match(r'^[\w\.\[\]\+\-\*/\(\) ]+$', v): v = '(' + v + ')'
            if typ == 'DATA_FORMAT': raise ValueError('data format as type')
            if cond is not None: parts.append('.AC(' + self.bool_in(cond) + ', ' + key + ', ' + v + ')')
            else: parts.append('.A(' + key + ', ' + v + ')')
        return 'new Rtl433Message()' + ''.join(parts)

    # ------------------------------------------------------------------ statements
    def printf_expr(self, fmt, args):
        """snprintf formats to a C# string expression"""
        fmt = fmt.strip()
        if not (fmt.startswith('"') and fmt.endswith('"')): raise ValueError('format')
        body = fmt[1:-1]; pieces = []; pos = 0; ai = 0
        for m in re.finditer(r'%(-?)(0?)(\d*)(?:\.(\d+))?(l|ll|z)?([dioxXusfcg%])', body):
            lit = body[pos:m.start()]
            if lit: pieces.append('"' + lit.replace('\\', '\\\\').replace('"', '\\"') + '"')
            pos = m.end(); c = m.group(6)
            if c == '%': pieces.append('"%"'); continue
            arg = self.expr(args[ai]); ai += 1; w = int(m.group(3) or 0)
            if c in 'xX': pieces.append('((' + ('ulong' if m.group(5) in ('l', 'll') else 'int') + ')(' + arg + ')).ToString("' + c + (str(w) if w else '') + '")')
            elif c in 'di' or c == 'u': pieces.append('((long)(' + arg + ')).ToString("' + ('D' + str(w) if m.group(2) == '0' and w else 'D') + '")' if w and m.group(2) == '0' else ('(' + arg + ').ToString().PadLeft(' + str(w) + ')' if w else '(' + arg + ').ToString()'))
            elif c == 's': pieces.append('(' + arg + ')')
            elif c == 'c': pieces.append('((char)(' + arg + ')).ToString()')
            else: pieces.append('((double)(' + arg + ')).ToString("F' + (m.group(4) or '6') + '", System.Globalization.CultureInfo.InvariantCulture)')
        lit = body[pos:]
        if lit: pieces.append('"' + lit.replace('\\', '\\\\').replace('"', '\\"') + '"')
        return ' + '.join(pieces) if pieces else '""'

    def decl(self, stmt):
        """a C declaration statement, or None"""
        m = re.match(r'^(?:static\s+)?(?:const\s+)?((?:unsigned\s+)?(?:u?int(?:8|16|32|64)_t|unsigned(?:\s+(?:int|char))?|int|float|double|char|size_t|bool|long|short))\s+(?:const\s+)?(.+)$', stmt, re.S)
        if not m: return None
        t = TYPES.get(re.sub(r'\s+', ' ', m.group(1)), None)
        if t is None: return None
        rest = m.group(2)
        out = []
        for d in split_top(rest):
            d = d.strip()
            mm = re.match(r'^(\*\s*)?(?:const\s+)?(?:\*\s*)?(\w+)\s*(\[(.*?)\])?\s*(?:=\s*(.*))?$', d, re.S)
            if not mm: return None
            ptr, name, brk, dim, init = mm.group(1) is not None or d.lstrip().startswith('*'), mm.group(2), mm.group(3), mm.group(4), mm.group(5)
            self.var_types[name] = t
            if t == 'char' and brk is not None and ptr and init is not None and init.strip().startswith('{'):
                self.var_types[name] = 'string[]'
                items = [self.expr(x) for x in split_top(init.strip()[1:-1]) if x.strip()]
                out.append('string[] %s = { %s };' % (name, ', '.join(items))); continue
            if t == 'char' and (brk is not None or ptr):
                self.var_types[name] = 'string'
                iv = self.expr(init) if init is not None and not init.strip().startswith('{') else '""'
                if init is not None and init.strip().startswith('{'):
                    its = [x.strip() for x in split_top(init.strip()[1:-1]) if x.strip()]
                    if its and all(re.fullmatch(r"'(\.|[^'\])'", x) for x in its):     # char buf[N] = {'a', 'b', ...}: a string of those characters
                        iv = '"' + ''.join(x[1:-1] for x in its) + '"'
                out.append('string %s = %s;' % (name, iv)); continue
            if brk is not None:
                self.var_types[name] = t + '[]'
                self.byte_arrays.add(name) if t == 'byte' else None
                if init is not None and init.strip().startswith('{'):
                    inner = init.strip()
                    if inner in ('{0}', '{ 0 }', '{}'): out.append('var %s = new %s[%s];' % (name, t, self.expr(dim) if dim else '1'))
                    else:
                        items = [self.expr(x) for x in split_top(inner[1:-1]) if x.strip()]
                        if t in CAST_TYPES: items = ['(%s)(%s)' % (t, x) for x in items]
                        out.append('%s[] %s = { %s };' % (t, name, ', '.join(items)))
                else: out.append('var %s = new %s[%s];' % (name, t, self.expr(dim) if dim else '1'))
            elif ptr:
                self.var_types[name] = t + '[]'
                self.byte_arrays.add(name) if t == 'byte' else None
                if init is None: out.append('%s[] %s = null;' % (t, name))
                else:
                    e = self.expr(init)
                    if 'AsSpan' in e: out.append('var %s = %s;' % (name, e))
                    else: out.append('%s[] %s = %s;' % (t, name, e))
            else:
                if init is None: out.append('%s %s = default;' % (t, name))
                else:
                    e = self.val(init)
                    if t == 'int' and re.search(r'\((?:uint|ulong|long)\)', e): e = '(int)(%s)' % e
                    if t in CAST_TYPES: e = '(%s)(%s)' % (t, e)
                    out.append('%s %s = %s;' % (t, name, e))
        return ' '.join(out)

    def stmt(self, s):
        s = s.strip()
        if not s: return ''
        if re.match(r'^(typedef|struct|enum|union)', s): raise ValueError('local type')
        if re.match(r'^\(void\)', s): return ''
        if re.match(r'^decoder_log', s) or re.match(r'^print_log', s) or re.match(r'^bitrow_', s) or s.startswith('decoder_logf'): return ''
        if re.match(r'^data_t\s*\*', s):
            m = re.match(r'^data_t\s*\*\s*(\w+)\s*(?:=\s*(.*))?$', s, re.S)
            if m and m.group(2):
                rhs = m.group(2).strip()
                if rhs.startswith('data_make'): return 'Rtl433Message %s = %s;' % (m.group(1), self.data_make(rhs[rhs.index('(') + 1:rhs.rindex(')')]))
                if rhs == 'NULL': return 'Rtl433Message %s = null;' % m.group(1)
            return 'Rtl433Message %s = null;' % re.match(r'^data_t\s*\*\s*(\w+)', s).group(1)
        m = re.match(r'^bitbuffer_t\s+(\w+)\s*=\s*\{[^}]*\}$', s)
        if m: return 'var %s = new BitBuffer();' % m.group(1)
        m = re.match(r'^bitbuffer_t\s+(\w+)$', s)
        if m: return 'var %s = new BitBuffer();' % m.group(1)
        m = re.match(r'^(\w+)\s*=\s*data_make\((.*)\)$', s, re.S)
        if m: return '%s = %s;' % (m.group(1), self.data_make(m.group(2)))
        m = re.match(r'^(\w+)\s*=\s*data_(int|str|dbl|double|hex)\((.*)\)$', s, re.S)
        if m:
            kind = m.group(2); parts = split_top(m.group(3))
            if kind == 'hex': return ''                      # raw message dumps are not part of the decoded values
            if len(parts) != 5 or parts[0].strip() != m.group(1): raise ValueError('data_append helpers')
            return '%s.A(%s, %s);' % (m.group(1), parts[1].strip(), self.val(parts[4]))
        m = re.match(r'^decoder_output_data\(\s*decoder\s*,\s*(\w+)\s*\)$', s)
        if m: return 'Emit(%s);' % m.group(1)
        m = re.match(r'^strcat\(\s*(\w+)\s*,\s*(.*)\)$', s, re.S)
        if m: return '%s += %s;' % (m.group(1), self.expr(m.group(2)))
        m = re.match(r'^sprintf\(\s*(\w+)\s*,\s*(.*)\)$', s, re.S)
        if m:
            parts = split_top(m.group(2)); return '%s = %s;' % (m.group(1), self.printf_expr(parts[0], parts[1:]))
        m = re.match(r'^snprintf\(\s*(\w+)\s*,\s*[^,]+,\s*(.*)\)$', s, re.S)
        if m:
            parts = split_top(m.group(2)); return '%s = %s;' % (m.group(1), self.printf_expr(parts[0], parts[1:]))
        m = re.match(r'^memcpy\((.*)\)$', s, re.S)
        if m:
            p = [self.expr(x) for x in split_top(m.group(1))]; return 'Memcpy(%s, %s, %s);' % (p[0], p[1], p[2])
        m = re.match(r'^memset\((.*)\)$', s, re.S)
        if m:
            p = [self.expr(x) for x in split_top(m.group(1))]; return 'Memset(%s, %s, %s);' % (p[0], p[1], p[2])
        if s.startswith('return'):
            return 'return %s;' % self.ret(s[6:].strip())
        d = self.decl(s)
        if d is not None: return d
        m = re.match(r'^(\w+)\[([^\]]*)\]\s*(\|=|&=|\^=|\+=|-=)\s*(.*)$', s, re.S)
        if m and m.group(1) in self.byte_arrays:
            return '%s[%s] %s (byte)(%s);' % (m.group(1), self.expr(m.group(2)), m.group(3), self.val(m.group(4)))
        m = re.match(r'^(\w+)\s*(\|=|&=|\^=|\+=|-=)\s*(.*)$', s, re.S)
        if m and self.var_types.get(m.group(1)) in ('uint', 'ulong', 'ushort', 'byte', 'sbyte', 'short'):
            t = self.var_types[m.group(1)]; return '%s %s (%s)(%s);' % (m.group(1), m.group(2), t, self.val(m.group(3)))
        # assignment to a narrow integer: cast
        m = re.match(r'^(\w+)(\[[^\]]*\])?\s*=\s*(?!=)(.*)$', s, re.S)
        if m:
            name, idx, rhs = m.group(1), m.group(2), self.val(m.group(3))
            t = 'byte' if (idx and name in self.byte_arrays) else (self.var_types.get(name) if not idx else None)
            if t in CAST_TYPES and not re.match(r'^\(%s\)' % t, rhs): return '%s%s = (%s)(%s);' % (name, idx or '', t, rhs)
            return '%s%s = %s;' % (name, idx or '', rhs)
        return self.expr(s) + ';'

    def ret(self, e):
        return self.val(e) if e else ''

    # ------------------------------------------------------------------ blocks
    def block(self, text):
        """translates a function body (without the outer braces)"""
        out = []; i = 0; n = len(text)
        while i < n:
            while i < n and text[i] in ' \t\r\n': i += 1
            if i >= n: break
            rest = text[i:]
            m = re.match(r'(if|while)\s*\(', rest)
            if m:
                p = i + m.end() - 1; q = match_paren(text, p)
                cond = text[p + 1:q]; j = q + 1
                while j < n and text[j] in ' \t\r\n': j += 1
                body, j = self.body_of(text, j)
                out.append('%s (%s) %s' % (m.group(1), self.bool_in(cond), body))
                i = j
                if m.group(1) == 'if':
                    # else chain
                    while True:
                        k = i
                        while k < n and text[k] in ' \t\r\n': k += 1
                        if text[k:k + 4] == 'else' and not text[k + 4:k + 5].isalnum():
                            k += 4
                            while k < n and text[k] in ' \t\r\n': k += 1
                            if text[k:k + 2] == 'if' and re.match(r'if\s*\(', text[k:]):
                                p2 = text.index('(', k); q2 = match_paren(text, p2); cond2 = text[p2 + 1:q2]; j2 = q2 + 1
                                while j2 < n and text[j2] in ' \t\r\n': j2 += 1
                                body2, j2 = self.body_of(text, j2)
                                out.append('else if (%s) %s' % (self.bool_in(cond2), body2)); i = j2
                            else:
                                body2, j2 = self.body_of(text, k)
                                out.append('else ' + body2); i = j2; break
                        else: break
                continue
            m = re.match(r'for\s*\(', rest)
            if m:
                p = i + m.end() - 1; q = match_paren(text, p)
                parts = split_top(text[p + 1:q], ';')
                init, cond, step = (parts + ['', '', ''])[:3]
                ini = self.stmt(init).rstrip(';') if init.strip() else ''
                j = q + 1
                while j < n and text[j] in ' \t\r\n': j += 1
                body, j = self.body_of(text, j)
                out.append('for (%s; %s; %s) %s' % (ini, self.bool_in(cond) if cond.strip() else '', self.expr(step), body)); i = j; continue
            m = re.match(r'do\b', rest)
            if m:
                body, j = self.body_of(text, i + 2)
                k = j
                while k < n and text[k] in ' \t\r\n': k += 1
                mm = re.match(r'while\s*\(', text[k:]); p = k + mm.end() - 1; q = match_paren(text, p); e = text.index(';', q)
                out.append('do %s while (%s);' % (body, self.bool_in(text[p + 1:q]))); i = e + 1; continue
            m = re.match(r'switch\s*\(', rest)
            if m:
                p = i + m.end() - 1; q = match_paren(text, p); j = q + 1
                while j < n and text[j] in ' \t\r\n': j += 1
                bend = match_paren(text, j, '{', '}')
                out.append('switch (%s) { %s }' % (self.expr(text[p + 1:q]), self.switch_body(text[j + 1:bend]))); i = bend + 1; continue
            if text[i] == '{':
                bend = match_paren(text, i, '{', '}')
                out.append('{ ' + self.block(text[i + 1:bend]) + ' }'); i = bend + 1; continue
            if text[i] == ';': i += 1; continue
            # a simple statement up to ';' at top level
            d = 0; q = None; j = i
            while j < n:
                c = text[j]
                if q:
                    if c == '\\': j += 2; continue
                    if c == q: q = None
                elif c in '"\'': q = c
                elif c in '([{': d += 1
                elif c in ')]}': d -= 1
                elif c == ';' and d == 0: break
                j += 1
            s = text[i:j]
            if re.match(r'^(break|continue)$', s.strip()): out.append(s.strip() + ';')
            elif re.match(r'^goto\b', s.strip()) or re.match(r'^\w+:$', s.strip()): raise ValueError('goto')
            else: out.append(self.stmt(s))
            i = j + 1
        return ' '.join(x for x in out if x)

    def body_of(self, text, j):
        n = len(text)
        if j < n and text[j] == '{':
            e = match_paren(text, j, '{', '}')
            return '{ ' + self.block(text[j + 1:e]) + ' }', e + 1
        # single statement
        d = 0; q = None; k = j
        while k < n:
            c = text[k]
            if q:
                if c == '\\': k += 2; continue
                if c == q: q = None
            elif c in '"\'': q = c
            elif c in '([{': d += 1
            elif c in ')]}': d -= 1
            elif c == ';' and d == 0: break
            k += 1
        sub = text[j:k + 1]
        if re.match(r'\s*(if|for|while|do|switch)\b', sub):
            # nested control statement as a body: find its extent by translating from j to the end of that statement
            tmp = self.block(text[j:])        # translate the rest and let the caller continue after: approximate by taking one statement
            raise ValueError('nested control without braces')
        return '{ ' + self.block(sub) + ' }', k + 1

    def switch_body(self, text):
        out = []
        parts = re.split(r'\b(case\s+[^:]+:|default\s*:)', text)
        labels = []; i = 1
        while i < len(parts):
            lab = parts[i].strip(); body = parts[i + 1] if i + 1 < len(parts) else ''
            labels.append(lab)
            if body.strip():
                tr = self.block(body)
                ends = re.search(r'(break|return[^;]*|continue);\s*(\})?\s*$', tr) is not None
                out.append(' '.join(labels) + ' { ' + tr + ('' if ends else ' break;') + ' }' if False else ' '.join(labels) + ' ' + tr + ('' if ends else ' break;'))
                labels = []
            i += 2
        if labels: out.append(' '.join(labels) + ' break;')
        return ' '.join(out)

    # ------------------------------------------------------------------ file level
    def run(self, src):
        s = rename_keywords(strip_comments(src))
        for m in re.finditer(r'^#define\s+(\w+)\s+([-\w\.\(\)\+\*/ <>x|&~]+)\s*$', s, re.M):
            v = m.group(2).strip()
            if re.match(r'^[-\w\.\(\)\+\*/ <>|&~]+$', v) and not re.match(r'^\w+\(', v):
                try:
                    if re.fullmatch(r'-?(0x[0-9a-fA-F]+|\d+)', v): self.consts.append('private const int %s = %s;' % (m.group(1), v))
                    elif re.fullmatch(r'-?\d+\.\d*f?|-?\d*\.\d+f?', v): self.consts.append('private const double %s = %s;' % (m.group(1), v.rstrip('f')))
                    elif re.fullmatch(r'[\w\s\(\)\+\-\*/<>|&~]+', v) and 'sizeof' not in v: self.consts.append('private const int %s = %s;' % (m.group(1), v))
                except Exception: pass
        s = re.sub(r'^#.*$', '', s, flags=re.M)
        # top-level items
        i = 0; n = len(s)
        gl = re.compile(r'(?:^|(?<=[;}]))\s*((?:static\s+)?(?:const\s+)?(?:unsigned\s+)?(?:u?int(?:8|16|32|64)_t|int|unsigned|char|float|double)\s+(?:const\s+)?\*?\s*(?:const\s+)?\w+\s*(?:\[[^\]]*\])?\s*=\s*)')
        while i < n:
            mg = gl.search(s, i)
            # r_device
            m = re.compile(r'r_device\s+const\s+(\w+)\s*=\s*\{').match(s, i) or re.compile(r'r_device\s+(\w+)\s*=\s*\{').match(s, i)
            if not m:
                m2 = re.compile(r'(?:r_device\s+const|r_device)\s+(\w+)\s*=\s*\{').search(s, i)
                f = re.compile(r'(?:^|\n)\s*((?:static\s+)?(?:inline\s+)?[\w\s\*]+?)\b(\w+)\s*\(([^;{}()]*(?:\([^)]*\)[^;{}()]*)*)\)\s*\{').search(s, i)
                cands = [x for x in (m2, f, mg) if x]
                if not cands: break
                nxt = min(cands, key=lambda x: x.start())
                if nxt is mg:
                    st = mg.start(1); depth = 0; j = mg.end(1)
                    while j < n:
                        c = s[j]
                        if c in '({[': depth += 1
                        elif c in ')}]': depth -= 1
                        elif c == ';' and depth == 0: break
                        j += 1
                    self.global_decl(s[st:j].strip()); i = j + 1; continue
                if nxt is m2:
                    k = m2.end() - 1; e = match_paren(s, k, '{', '}')
                    self.device(m2.group(1), s[k + 1:e]); i = e + 1; continue
                ret_t, name, params = nxt.group(1).strip(), nxt.group(2), nxt.group(3)
                if name in ('if', 'for', 'while', 'switch') or '=' in ret_t:
                    i = nxt.end(); continue
                k = nxt.end() - 1; e = match_paren(s, k, '{', '}')
                self.function(ret_t, name, params, s[k + 1:e]); i = e + 1; continue
            k = m.end() - 1; e = match_paren(s, k, '{', '}')
            self.device(m.group(1), s[k + 1:e]); i = e + 1

    def scalar_buffers(self, body):
        """byte variables whose address is passed (&x) are one-element arrays here"""
        names = set(re.findall(r'(?<=[,(])\s*&(\w+)\s*(?=[,)])', body))
        out = set()
        for n_ in names:
            if re.search(r'(?:uint8_t|unsigned char)\s+(?:const\s+)?%s\s*(?:=[^;]*)?;' % re.escape(n_), body): out.add(n_)
        return out

    def function(self, ret_t, name, params, body):
        self.scalar_buf = self.scalar_buffers(body)
        for n_ in self.scalar_buf:
            body = re.sub(r'(?<=[,(])(\s*)&%s' % re.escape(n_), r'@@%s@@' % n_, body)
            body = re.sub(r'(uint8_t|unsigned char)\s+(const\s+)?%s\s*(=\s*([^;]*))?;' % re.escape(n_), lambda m: 'uint8_t %s[8]%s;' % (n_, ' = {' + m.group(4) + '}' if m.group(4) else ''), body, count=1)
            body = re.sub(r'(?<![\w@])%s(?!\s*\[)(?!@@)' % re.escape(n_), n_ + '[0]', body)
            body = body.replace('@@%s@@' % n_, n_).replace('%s[0][8]' % n_, '%s[8]' % n_)

        ret_t = re.sub(r'\bstatic\b|\binline\b|\bconst\b', '', ret_t).strip()
        if 'bitbuffer_t' not in params and 'r_device' not in params and 'data_t' not in params:
            # plain helper (checksums, conversions): same signature in C#
            ps = []
            for p in split_top(params):
                p = p.strip()
                if p in ('', 'void'): continue
                mm = re.match(r'^(?:const\s+)?(.+?)\s*(\*)?\s*(?:const\s+)?(\w+)\s*(\[\s*\d*\s*\])?$', p)
                if not mm: raise ValueError('param ' + p)
                t = TYPES.get(re.sub(r'\s+', ' ', mm.group(1).replace('const', '').strip()))
                if t is None: raise ValueError('param type ' + p)
                if mm.group(2) or mm.group(4): ps.append('ReadOnlySpan<%s> %s' % (t, mm.group(3))); self.byte_arrays.add(mm.group(3)) if t == 'byte' else None
                else: ps.append('%s %s' % (t, mm.group(3))); self.var_types[mm.group(3)] = t
            rt = 'string' if re.fullmatch(r'char\s*\*', ret_t) else TYPES.get(re.sub(r'\s+', ' ', ret_t))
            if rt is None and ret_t != 'void': raise ValueError('return type ' + ret_t)
            f = Fn(); f.name = name
            self.var_types_snapshot = dict(self.var_types)
            f.text = 'private static %s %s(%s) { %s }' % (rt or 'void', name, ', '.join(ps), self.block(body))
            self.funcs.append(f); return
        if ret_t.strip() not in ('int', 'void'): raise ValueError('callback return ' + ret_t)
        ps = []
        for p in split_top(params):
            p = p.strip()
            if re.match(r'^r_device\s*\*', p): continue
            if re.match(r'^bitbuffer_t\s*\*\s*\w+$', p): ps.append('BitBuffer ' + p.split('*')[-1].strip()); continue
            mm = re.match(r'^(?:const\s+)?(.+?)\s*(\*)?\s*(?:const\s+)?(\w+)\s*(\[\s*\d*\s*\])?$', p)
            if not mm: raise ValueError('param ' + p)
            t = TYPES.get(re.sub(r'\s+', ' ', mm.group(1).replace('const', '').strip()))
            if t is None: raise ValueError('param type ' + p)
            if mm.group(2) or mm.group(4): ps.append('%s[] %s' % (t, mm.group(3))); self.byte_arrays.add(mm.group(3)) if t == 'byte' else None
            else: ps.append('%s %s' % (t, mm.group(3))); self.var_types[mm.group(3)] = t
        f = Fn(); f.name = name
        f.text = 'private static %s %s(%s) { %s }' % ('int' if ret_t.strip() == 'int' else 'void', name, ', '.join(ps), self.block(body))
        # decoder_log-only statements leave nothing; calls to other decoders: drop the 'decoder' argument
        f.text = re.sub(r'\b(\w+)\(\s*decoder\s*,\s*', r'\1(', f.text)
        f.text = re.sub(r'\b(\w+)\(\s*decoder\s*\)', r'\1()', f.text)
        self.funcs.append(f)

    def global_decl(self, text):
        try:
            d = self.decl(text)
        except Exception:
            return
        if not d: return
        for part in re.split(r'(?<=;) ', d):
            part = part.strip()
            if not part or part.startswith('var '): continue
            self.consts.append('private static readonly ' + part)

    def device(self, var, body):
        d = {}
        for m in re.finditer(r'\.(\w+)\s*=\s*', body):
            key = m.group(1); st = m.end()
            # value up to the next top-level comma
            depth = 0; q = None; j = st
            while j < len(body):
                c = body[j]
                if q:
                    if c == '\\': j += 2; continue
                    if c == q: q = None
                elif c in '"\'': q = c
                elif c in '([{': depth += 1
                elif c in ')]}': depth -= 1
                elif c == ',' and depth == 0: break
                j += 1
            d[key] = body[st:j].strip()
        mod = d.get('modulation', '')
        self.devices.append((var, d, MODS.get(mod)))

    def emit(self):
        out = []
        out.append('// <auto-generated> translated from rtl_433 src/devices (GPL-2.0-or-later) by tools/rtl433-convert/convert.py; authors in the Credits tab </auto-generated>')
        out.append('using System;\nusing System.Collections.Generic;\nusing static SDRCrew.Web.Services.Rtl433Native.CHelpers;\n')
        out.append('namespace SDRCrew.Web.Services.Rtl433Native.Auto\n{')
        out.append('    internal static class %s\n    {' % self.cls)
        for c in self.consts: out.append('        ' + c)
        for f in self.funcs: out.append('        ' + f.text)
        out.append('        internal static void Register(List<DeviceDef> l)\n        {')
        for var, d, mod in self.devices:
            if mod is None or 'decode_fn' not in d: continue
            fn = d['decode_fn'].lstrip('&').strip()
            def num(k):
                v = d.get(k)
                return None if v is None else re.sub(r'\b(\d+\.?\d*)f?\b', r'\1', v).replace('f', '') if False else v
            args = ['Name = "%s"' % (d.get('name', var).strip().strip('"').replace('\\', '\\\\').replace('"', '\\"') if d.get('name') else var), 'Modulation = Modulation.' + mod]
            for k, prop in (('short_width', 'Short'), ('long_width', 'Long'), ('reset_limit', 'Reset'), ('gap_limit', 'Gap'), ('sync_width', 'Sync'), ('tolerance', 'Tolerance')):
                if k in d and d[k] not in ('0',): args.append('%s = (float)(%s)' % (prop, re.sub(r'\bUINT\w+', '0', d[k])))
            if d.get('disabled', '0') not in ('0', ''): args.append('Disabled = true')
            args.append('Decode = bb => Run(bb, %s)' % fn)
            out.append('            l.Add(new DeviceDef { %s });' % ', '.join(args))
        out.append('        }\n    }\n}')
        return '\n'.join(out) + '\n'


def convert(path):
    src = open(path, encoding='utf-8', errors='ignore').read()
    c = Conv(os.path.splitext(os.path.basename(path))[0])
    c.run(src)
    return c


if __name__ == '__main__':
    srcdir, outdir = sys.argv[1], sys.argv[2]
    files = sys.argv[3:] or sorted(f for f in os.listdir(srcdir) if f.endswith('.c'))
    os.makedirs(outdir, exist_ok=True)
    ok = 0; bad = []
    for f in files:
        try:
            c = convert(os.path.join(srcdir, f))
            if not any(m and 'decode_fn' in d for _, d, m in c.devices): bad.append((f, 'no supported device')); continue
            open(os.path.join(outdir, re.sub(r'\W', '_', os.path.splitext(f)[0]) + '.cs'), 'w', encoding='utf-8', newline='\n').write(re.sub(r"(\w+)\[0\] != '\\0'", r'\1.Length > 0', c.emit())); ok += 1
        except Exception as ex:
            bad.append((f, repr(ex)))
    print('converted', ok, 'failed', len(bad))
    for f, why in bad: print('  ', f, why)
