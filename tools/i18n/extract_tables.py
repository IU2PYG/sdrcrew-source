"""English texts that live in data tables instead of Loc.T("it", "en") calls: record constructors with an Italian and an
English argument, helpers like Add(..., "it", "en"), and the L(it, en) helpers of a few classes. Returns the English texts."""
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import extract_loc as X  # noqa: E402


def _split_args(s, i):
    """i is just after '('; returns (list of (start, end) of top-level args, index of the closing ')')."""
    args = []
    depth = 0
    start = i
    j = i
    while j < len(s):
        c = s[j]
        if c in '"\'':
            j = X._skip_code_string(s, j)
            continue
        if c == '$' and j + 1 < len(s) and s[j + 1] == '"':
            j = X._skip_code_string(s, j + 1)
            continue
        if c in '([{':
            depth += 1
        elif c in ')]}':
            if depth == 0:
                args.append((start, j))
                return args, j
            depth -= 1
        elif c == ',' and depth == 0:
            args.append((start, j))
            start = j + 1
        j += 1
    return args, j


def _lit(s, a):
    r = X._parse_expr(s, a[0])
    if r and X._skip_ws(s, r[1]) >= a[1]:
        return r[0], r[2]
    return None


def _file_rules():
    def credits(args):
        if len(args) == 5 and args[1] and args[2] and args[4] is not None:
            return [2]
        if len(args) == 3 and args[0] and args[1]:
            return [1]
        return []

    def milsat(args):
        if len(args) == 6 and args[4] and args[5]:
            return [5]
        if len(args) == 3 and all(args):
            return [2]
        return []

    def stream(args):
        return [4] if len(args) >= 5 and args[3] and args[4] else []

    def hub(args):
        return [2, 4] if len(args) == 6 and args[1] and args[2] and args[3] and args[4] else []

    def decoders(args):
        return [2] if len(args) == 3 and all(args) else []

    return {
        'CreditsData.cs': credits,
        'MilsatCatalog.cs': milsat,
        'StreamDecoder.cs': stream,
        'ModelHub.cs': hub,
        'SigIdDecoders.cs': decoders,
    }


def extract(src_root):
    out = []
    rules = _file_rules()
    for d, _, files in os.walk(src_root):
        if '/obj' in d.replace(BS, '/') or '/bin' in d.replace(BS, '/'):
            continue
        for f in sorted(files):
            if f.endswith('.xaml'):
                import xaml_texts
                xs = open(os.path.join(d, f), encoding='utf-8').read()
                out.extend(en for _, en in xaml_texts.pairs(xs))
                continue
            if not f.endswith('.cs'):
                continue
            p = os.path.join(d, f)
            s = open(p, encoding='utf-8-sig').read()
            if f in rules:
                for m in re.finditer(r'\bnew\s*(?:[A-Za-z_][\w<>]*)?\s*\(', s):
                    argr, _ = _split_args(s, m.end())
                    lits = [_lit(s, a) for a in argr]
                    for idx in rules[f]([x for x in lits]):
                        if lits[idx] and not lits[idx][1]:
                            out.append(lits[idx][0])
            if f == 'FldigiDecoder.cs':
                for m in re.finditer(r'\bAdd\(', s):
                    argr, _ = _split_args(s, m.end())
                    if len(argr) == 7:
                        lits = [_lit(s, a) for a in argr]
                        if lits[6] and not lits[6][1]:
                            out.append(lits[6][0])
            if f == 'CommandParser.cs':
                for m in re.finditer(r'DemodMode\.\w+,\s*"((?:[^"\\]|\\.)*)",\s*"((?:[^"\\]|\\.)*)"\)', s):
                    out.append(m.group(2))
            if f in ('AprsSymbols.cs', 'Rtl433Models.cs'):
                for m in re.finditer(r'\["((?:[^"\\]|\\.)*)"\]\s*=\s*"((?:[^"\\]|\\.)*)"', s):
                    out.append(m.group(2))
            if f in ('AisTexts.cs', 'AcarsExplainer.cs'):
                for m in re.finditer(r'\bL\(', s):
                    a = X._parse_expr(s, m.end())
                    if not a:
                        continue
                    i = X._skip_ws(s, a[1])
                    if i < len(s) and s[i] == ',':
                        b = X._parse_expr(s, i + 1)
                        if b:
                            out.append(('T', b[0]) if b[2] else b[0])
    return out


BS = chr(92)

if __name__ == '__main__':
    r = extract(sys.argv[1])
    plain = [x for x in r if isinstance(x, str)]
    pats = [x[1] for x in r if isinstance(x, tuple)]
    print(len(plain), 'plain;', len(set(plain)), 'distinct;', len(pats), 'interpolated')
    for t in sorted(set(plain))[:12]:
        print('  ', repr(t)[:100])
