"""Turns the telemetry definitions of gr-satellites (GPL-3.0-or-later, Daniel Estevez and contributors) into the data file SDRCrew reads.

    python -I gen.py <gr-satellites>/python <out.json.gz> <test-vectors.json.gz>

Needs construct 2.10 and pyyaml (numpy for two definitions). Only the definition files are loaded, under a stub package: no GNU Radio.
The test vectors are random frames that the original definitions accept, with the values they read: the C# reader must read the same.
"""
import sys, types, importlib, glob, re, json, gzip, random, collections, datetime
import yaml, construct

root = sys.argv[1]
for name, path in (('satellites', root), ('satellites.telemetry', root + '/telemetry'), ('satellites.ccsds', root + '/ccsds')):
    m = types.ModuleType(name)
    m.__path__ = [path]
    sys.modules[name] = m

SKIP = {'ax25', 'csp', 'unknown', 'funcube'}          # headers only, or already read by SDRCrew's own FUNcube parser
ALIAS = {'taurus1': ('by70_1', 'taurus1'), 'smog1': ('smogp', 'smog1'), 'smogp_signalling': ('smogp', 'smogp_signalling')}


class Unsupported(Exception):
    pass


def condition(expr):
    """Comparisons of earlier fields with constants, joined by "and", as data."""
    text = repr(expr)
    path = r"this((?:\['\w+'\])+|(?:\.\w+)+)"
    found = re.findall(path + r"\s*(==|!=)\s*(-?\d+|'\w+')", text)
    rest = re.sub(path + r"\s*(==|!=)\s*(-?\d+|'\w+')", '', text)
    if not found or rest.strip('() &'):
        raise Unsupported('condition ' + text)
    return [{'p': [k for k in keys(p) if k != '_'], 'ne': op == '!=', 'v': v.strip("'")} for p, op, v in found]


def keys(text):
    return re.findall(r"\w+", text)


def switch_key(expr):
    text = repr(expr)
    m = re.fullmatch(r"this((?:\['\w+'\])+|(?:\.\w+)+)", text)
    if not m:
        raise Unsupported('key ' + text)
    return keys(m.group(1))


def int_node(c):
    if isinstance(c, construct.FormatField):
        order, code = c.fmtstr[0], c.fmtstr[1]
        if code in 'fd':
            return {'k': 'f', 'w': c.length, 'le': order == '<'}
        return {'k': 'i', 'w': c.length, 's': code.islower(), 'le': order == '<'}
    if isinstance(c, construct.BytesInteger) and isinstance(c.length, int):
        return {'k': 'i', 'w': c.length, 's': bool(c.signed), 'le': bool(c.swapped)}
    return None


def adapted(c):
    """A custom adapter over a plain number: found out from what it returns."""
    inner = convert(c.subcon)
    if inner['k'] not in ('i', 'b'):
        raise Unsupported('adapter over ' + inner['k'])
    bits = inner['w'] if inner['k'] == 'b' else inner['w'] * 8
    signed = inner.get('s', False)
    low = -(1 << (bits - 1)) if signed else 0
    high = (1 << (bits - 1)) - 1 if signed else (1 << bits) - 1

    def value(x):
        v = c._decode(x, construct.Container(), '')
        if isinstance(v, bool) or not isinstance(v, (int, float)):
            raise Unsupported('adapter result')
        return float(v)

    try:
        points = [low + (high - low) * i // 16 for i in range(17)] + [x for x in (1, 2, 3, 5, 100) if x <= high]
        values = [value(x) for x in points]
        a, b = value(0), value(1) - value(0)
        if all(abs(a + b * x - v) <= 1e-7 * max(1, abs(v)) for x, v in zip(points, values)):
            return dict(inner, a=a, m=b)
        if bits <= 8:
            return dict(inner, t=[value(x) for x in range(low, high + 1)], t0=low)
    except Unsupported:
        raise
    except Exception as e:
        raise Unsupported('adapter ' + type(c).__name__ + ': ' + type(e).__name__)
    raise Unsupported('adapter ' + type(c).__name__)


def convert(c):
    t = type(c).__name__
    n = int_node(c)
    if n:
        return n
    if isinstance(c, construct.Renamed):
        return convert(c.subcon)
    if isinstance(c, construct.Struct):
        fields = []
        for s in c.subcons:
            try:
                node = convert(s)
            except Unsupported as e:
                skipped[str(e).split(':')[0]] += 1
                fields.append({'n': s.name or '', 'k': 'stop'})
                break
            if s.name:
                node['n'] = s.name
            fields.append(node)
        return {'k': 's', 'f': fields}
    if t == 'BitsInteger':
        if not isinstance(c.length, int):
            raise Unsupported('variable bit length')
        return {'k': 'b', 'w': c.length, 's': bool(c.signed), 'le': bool(c.swapped)}
    if t == 'Transformed':
        # a BitStruct (or a single bit-packed value) gathered from whole bytes
        inner = convert(c.subcon)
        if c.decodefunc.__name__ == 'bytes2bits':
            return {'k': 'bits', 'x': inner}
        raise Unsupported('transform ' + c.decodefunc.__name__)
    if t == 'Restreamed':
        if c.decoder.__name__ == 'bytes2bits':
            return {'k': 'bits', 'x': convert(c.subcon)}
        raise Unsupported('restream ' + c.decoder.__name__)
    if t == 'Array':
        if not isinstance(c.count, int):
            raise Unsupported('variable array')
        return {'k': 'a', 'c': c.count, 'x': convert(c.subcon)}
    if t == 'Padded':
        if not isinstance(c.length, int):
            raise Unsupported('variable padding')
        if isinstance(c.subcon, type(construct.Pass)):
            return {'k': 'p', 'w': c.length}
        return {'k': 'pad', 'w': c.length, 'x': convert(c.subcon)}
    if t == 'Bytes':
        if not isinstance(c.length, int):
            raise Unsupported('variable bytes')
        return {'k': 'p', 'w': c.length}
    if t == 'Const':
        inner = c.subcon
        data = inner.build(c.value) if not isinstance(c.value, bytes) else c.value
        return {'k': 'const', 'v': data.hex()}
    if t == 'Flag':
        return {'k': 'flag'}
    if t == 'Enum':
        inner = convert(c.subcon)
        inner['e'] = {str(int(k)): str(v) for k, v in c.decmapping.items()}
        return inner
    if t in ('Hex', 'HexDump', 'Default', 'Rebuild'):
        return convert(c.subcon)
    if t in ('Computed', 'NoneType') or c is construct.Pass:
        return {'k': 'p', 'w': 0}
    if t in ('LinearAdapter', 'AffineAdapter'):
        inner = convert(c.subcon)
        if inner['k'] not in ('i', 'b', 'f') or 'a' in inner:
            raise Unsupported('scaled ' + inner['k'])
        return dict(inner, a=-c.a / c.c, m=1 / c.c)
    if t == 'PolynomialAdapter':
        inner = convert(c.subcon)
        if inner['k'] not in ('i', 'b', 'f') or 'a' in inner:
            raise Unsupported('polynomial ' + inner['k'])
        return dict(inner, poly=list(c.c))
    if t == 'UNIXTimestampAdapter':
        return dict(convert(c.subcon), time=True)
    if t == 'IfThenElse':
        node = {'k': 'if', 'c': condition(c.condfunc), 'x': convert(c.thensubcon)}
        if c.elsesubcon is not construct.Pass:
            node['y'] = convert(c.elsesubcon)
        return node
    if t == 'Switch':
        cases = {}
        for k, v in c.cases.items():
            key = int(k) if isinstance(k, int) else str(k)
            cases[str(key)] = convert(v)
        node = {'k': 'sw', 'p': switch_key(c.keyfunc), 'cases': cases}
        if c.default is not construct.Pass:
            node['y'] = convert(c.default)
        return node
    if t == 'Select':
        return {'k': 'sel', 'alt': [convert(s) for s in c.subcons]}
    if t == 'RepeatUntil':
        # the address list of an AX.25 header: elements until the one whose "extension" bit is set
        import inspect
        try:
            source = inspect.getsource(c.predicate)
        except (OSError, TypeError):
            source = ''
        if 'ssid.extension' not in source:
            raise Unsupported('RepeatUntil')
        return {'k': 'until', 'p': ['ssid', 'extension'], 'x': convert(c.subcon)}
    if t in ('GreedyBytes', 'GreedyRange', 'NullStripped', 'FixedSized', 'StringEncoded', 'CallsignAdapter'):
        if t == 'CallsignAdapter' and isinstance(getattr(c, 'subcon', None), construct.Bytes):
            return {'k': 'p', 'w': c.subcon.length}
        if t == 'StringEncoded':
            return convert(c.subcon)
        raise Unsupported(t)
    if isinstance(c, construct.Adapter):
        return adapted(c)
    raise Unsupported(t)


# ---- test vectors: bytes built along the layout, then read with the original definition ----

class Writer:
    def __init__(self, rng):
        self.rng, self.bits, self.values = rng, [], {}

    def put(self, width, value):
        self.bits += [(value >> (width - 1 - i)) & 1 for i in range(width)]

    def data(self):
        b = self.bits + [0] * (-len(self.bits) % 8)
        return bytes(int(''.join(map(str, b[i:i + 8])), 2) for i in range(0, len(b), 8))


def forced(node, path, want):
    """Keys that conditions and switches look at, so that a random frame takes a known branch."""
    key = tuple(path)
    return want.get(key)


def selectors(node, path, found):
    k = node['k']
    if k == 's':
        for f in node['f']:
            selectors(f, path + [f.get('n', '')], found)
    elif k in ('a', 'pad', 'bits', 'until'):
        selectors(node['x'], path, found)
    elif k == 'if':
        for c in node['c']:
            found.append((tuple(c['p']), c['v']))
        selectors(node['x'], path, found)
        if 'y' in node:
            selectors(node['y'], path, found)
    elif k == 'sw':
        for c in node['cases']:
            found.append((tuple(node['p']), c))
        for v in list(node['cases'].values()) + ([node['y']] if 'y' in node else []):
            selectors(v, path, found)
    elif k == 'sel':
        for v in node['alt']:
            selectors(v, path, found)


def seek(ctx, p):
    """The field whose path ends with p, wherever it sits."""
    v = lookup(ctx, p)
    if v is None and isinstance(ctx, dict):
        for child in ctx.values():
            if isinstance(child, dict):
                v = seek(child, p)
                if v is not None:
                    break
    return v


def lookup(ctx, p):
    for k in p:
        if not isinstance(ctx, dict) or k not in ctx:
            return None
        ctx = ctx[k]
    return ctx


def write(node, w, ctx, path, want, rng):
    k = node['k']
    if k == 's':
        inner = {}
        if 'n' in node:
            ctx[node['n']] = inner
        else:
            inner = ctx
        for f in node['f']:
            if f['k'] == 'stop':
                w.cut = True
                return False
            if write(f, w, inner, path + [f.get('n', '')], want, rng) is False:
                return False
    elif k in ('i', 'b'):
        width = node['w'] if (k == 'b' or w.in_bits) else node['w'] * 8
        v = rng.randrange(1_600_000_000, 1_800_000_000) if node.get('time') else rng.randrange(1 << min(width, 62))
        target = None
        for p, value in want.items():
            if list(p) == [x for x in path if x][-len(p):]:
                target = value
        if target is not None:
            if re.fullmatch(r'-?\d+', str(target)):
                v = int(target)
            else:
                named = [int(n) for n, s in node.get('e', {}).items() if s == target]
                v = named[0] if named else v
        raw = v & ((1 << width) - 1)
        if k == 'i' and node['le']:
            raw = int.from_bytes(raw.to_bytes(node['w'], 'big'), 'little')
        if k == 'b' and node['le']:
            raw = int.from_bytes(raw.to_bytes(width // 8, 'big'), 'little')
        w.put(width, raw)
        if 'n' in node:
            ctx[node['n']] = node.get('e', {}).get(str(v), v)
    elif k == 'f':
        value = construct.FormatField('<' if node['le'] else '>', 'f' if node['w'] == 4 else 'd').build(rng.uniform(-1000, 1000))
        for b in value:
            w.put(8, b)
    elif k == 'flag':
        value = rng.randrange(2)
        for p, forcedvalue in want.items():
            if list(p) == [x for x in path if x][-len(p):] and str(forcedvalue) in ('0', '1'):
                value = int(forcedvalue)
        w.put(1 if w.in_bits else 8, value)
        if 'n' in node:
            ctx[node['n']] = value
    elif k == 'p':
        for _ in range(node['w']):
            w.put(1 if w.in_bits else 8, 0 if w.in_bits else rng.randrange(65, 91))
    elif k == 'const':
        for b in bytes.fromhex(node['v']):
            w.put(8, b)
    elif k == 'bits':
        w.in_bits += 1
        r = write(node['x'], w, ctx, path, want, rng)
        w.in_bits -= 1
        return r
    elif k == 'a':
        for _ in range(node['c']):
            if write(node['x'], w, {}, path, want, rng) is False:
                return False
    elif k == 'until':
        count = rng.randrange(1, 4)
        for i in range(count):
            element = dict(want)
            element[('extension',)] = 1 if i == count - 1 else 0
            if write(node['x'], w, {}, path, element, rng) is False:
                return False
    elif k == 'pad':
        start = len(w.bits)
        write(node['x'], w, ctx, path, want, rng)
        unit = 1 if w.in_bits else 8
        while len(w.bits) - start < node['w'] * unit:
            w.put(unit, 0)
    elif k == 'if':
        hit = all((str(seek(ctx_root[0], c['p'])) == c['v']) != c['ne'] for c in node['c'])
        branch = node['x'] if hit else node.get('y')
        if branch:
            if 'n' in node:
                branch = dict(branch, n=node['n'])
            return write(branch, w, ctx, path, want, rng)
    elif k == 'sw':
        branch = node['cases'].get(str(seek(ctx_root[0], node['p'])), node.get('y'))
        if branch:
            if 'n' in node:
                branch = dict(branch, n=node['n'])
            return write(branch, w, ctx, path, want, rng)
    elif k == 'sel':
        branch = rng.choice(node['alt'])
        if 'n' in node:
            branch = dict(branch, n=node['n'])
        return write(branch, w, ctx, path, want, rng)
    return True


ctx_root = [None]


def flatten(value, prefix, out):
    if isinstance(value, dict):
        for k, v in value.items():
            if not str(k).startswith('_'):
                flatten(v, prefix + [str(k)], out)
    elif isinstance(value, list):
        for i, v in enumerate(value):
            flatten(v, prefix + [str(i + 1)], out)
    elif isinstance(value, bool):
        out['.'.join(prefix)] = int(value)
    elif isinstance(value, (int, float)):
        out['.'.join(prefix)] = float(value)
    elif isinstance(value, datetime.datetime):
        out['.'.join(prefix)] = value.timestamp()
    elif isinstance(value, str):
        out['.'.join(prefix)] = str(value)


# ---- everything together ----

norads = collections.defaultdict(set)
for p in sorted(glob.glob(root + '/satyaml/*.yml')):
    text = open(p, encoding='utf-8').read()
    y = yaml.safe_load(text)
    for t in set(re.findall(r'telemetry:\s*(\w+)', text)):
        if y.get('norad'):
            norads[t].add(int(y['norad']))

skipped = collections.Counter()
errors = {}
layouts, vectors, failed = {}, [], []
for name in sorted(norads):
    if name in SKIP:
        continue
    module, attribute = ALIAS.get(name, (name, name))
    try:
        definition = getattr(importlib.import_module('satellites.telemetry.' + module), attribute)
        if not isinstance(definition, construct.Construct):
            raise Unsupported('not a construct')
        layout = convert(definition)
    except Exception as e:
        failed.append((name, type(e).__name__, str(e)[:80]))
        continue
    layouts[name] = {'norad': sorted(norads[name]), 'layout': layout}

    rng = random.Random(name)
    found = []
    selectors(layout, [], found)
    branches = sorted(set(found)) or [None]
    kept = 0
    for branch in branches * 3:
        want = dict([branch]) if branch else {}
        for p, v in found:
            want.setdefault(p, v)
        w = Writer(rng)
        w.in_bits = 0
        w.cut = False
        context = {}
        ctx_root[0] = context
        try:
            write(layout, w, context, [], want, rng)
            data = w.data()
            if w.cut:
                data += bytes(rng.randrange(256) for _ in range(700))
            values = {}
            flatten(definition.parse(data), [], values)
        except Exception as e:
            errors[name] = type(e).__name__ + ' ' + str(e).replace('\n', ' ')[:150]
            continue
        if values:
            vectors.append({'p': name, 'hex': data.hex(), 'v': values})
            kept += 1
        if kept >= 24:
            break

unchecked = sorted(set(layouts) - {v['p'] for v in vectors})
for name in unchecked:
    print('  left out, no test frame:', name, errors.get(name))
    del layouts[name]

with open(sys.argv[2], 'wb') as f:
    f.write(gzip.compress(json.dumps(layouts, separators=(',', ':')).encode(), 9, mtime=0))
with open(sys.argv[3], 'wb') as f:
    f.write(gzip.compress(json.dumps(vectors, separators=(',', ':')).encode(), 9, mtime=0))
print(len(layouts), 'layouts,', sum(len(l['norad']) for l in layouts.values()), 'satellites,', len(vectors), 'vectors')
print('failed:', failed)

print('cut at:', dict(skipped))
