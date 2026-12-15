"""Finds every Loc.T("italian", "english") call in the C# sources and returns the literal texts.

Plain texts are looked up by their exact English text. Texts built with C# interpolation ($"... {value} ...") are
returned as templates where every {value} hole becomes "{}": at run time they are matched with a pattern (Loc.cs).
Calls whose arguments are not string literals (variables, method calls) cannot be extracted and stay English."""
import os
import re

BS = chr(92)


def _skip_ws(s, i):
    while i < len(s) and s[i] in ' \t\r\n':
        i += 1
    return i


def _skip_code_string(s, i):
    """i is at a quote of a normal or verbatim string/char literal inside a hole; return index after it."""
    q = s[i]
    j = i + 1
    while j < len(s):
        if s[j] == BS:
            j += 2
            continue
        if s[j] == q:
            return j + 1
        j += 1
    return j


def _skip_hole(s, i):
    """i is just after '{' of an interpolation hole; return index of the matching '}'."""
    depth = 1
    j = i
    while j < len(s):
        c = s[j]
        if c in '"\'':
            j = _skip_code_string(s, j)
            continue
        if c == '$' and j + 1 < len(s) and s[j + 1] == '"':
            j = _skip_code_string(s, j + 1)
            continue
        if c == '{':
            depth += 1
        elif c == '}':
            depth -= 1
            if depth == 0:
                return j
        j += 1
    return j


def _parse_string(s, i):
    """Parse one C# string literal at i. Returns (text, end, interpolated) or None.
    For an interpolated string every hole is written as '{}' in text."""
    interp = False
    verb = False
    j = i
    while j < len(s) and s[j] in '$@':
        if s[j] == '$':
            interp = True
        else:
            verb = True
        j += 1
    if j >= len(s) or s[j] != '"':
        return None
    j += 1
    out = []
    while j < len(s):
        c = s[j]
        if interp and c == '{':
            if j + 1 < len(s) and s[j + 1] == '{':
                out.append('{')
                j += 2
                continue
            end = _skip_hole(s, j + 1)
            out.append('{}')
            j = end + 1
            continue
        if interp and c == '}' and j + 1 < len(s) and s[j + 1] == '}':
            out.append('}')
            j += 2
            continue
        if verb:
            if c == '"':
                if j + 1 < len(s) and s[j + 1] == '"':
                    out.append('"')
                    j += 2
                    continue
                return (''.join(out), j + 1, interp)
            out.append(c)
            j += 1
        else:
            if c == BS:
                n = s[j + 1]
                m = {'n': '\n', 't': '\t', '"': '"', BS: BS, "'": "'", 'r': '\r'}
                if n == 'u':
                    out.append(chr(int(s[j + 2:j + 6], 16)))
                    j += 6
                    continue
                out.append(m.get(n, n))
                j += 2
                continue
            if c == '"':
                return (''.join(out), j + 1, interp)
            out.append(c)
            j += 1
    return None


def _parse_expr(s, i):
    """A string literal, or several joined with '+'."""
    parts = []
    interp = False
    while True:
        i = _skip_ws(s, i)
        r = _parse_string(s, i)
        if not r:
            return None
        parts.append(r[0])
        i = r[1]
        interp = interp or r[2]
        i2 = _skip_ws(s, i)
        if i2 < len(s) and s[i2] == '+':
            i = i2 + 1
            continue
        return (''.join(parts), i, interp)


def extract(src_root):
    calls = []
    for d, _, files in os.walk(src_root):
        if (BS + 'obj') in d or (BS + 'bin') in d or '/obj' in d or '/bin' in d:
            continue
        for f in sorted(files):
            if not f.endswith('.cs'):
                continue
            p = os.path.join(d, f)
            s = open(p, encoding='utf-8-sig').read()
            for m in re.finditer(r'\bLoc\.T\(', s):
                a = _parse_expr(s, m.end())
                if not a:
                    continue
                i = _skip_ws(s, a[1])
                if i >= len(s) or s[i] != ',':
                    continue
                b = _parse_expr(s, i + 1)
                if not b:
                    continue
                calls.append({'file': os.path.relpath(p, src_root), 'it': a[0], 'en': b[0], 'interp': b[2]})
    return calls


if __name__ == '__main__':
    import sys
    c = extract(sys.argv[1])
    tpl = {x['en'] for x in c if x['interp']}
    print(len(c), 'calls;', len(tpl), 'distinct interpolated templates;', sum(len(t) for t in tpl), 'characters')
