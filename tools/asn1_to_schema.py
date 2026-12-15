#!/usr/bin/env python3
"""Converts ASN.1 module text (ICAO Doc 9705 reference definitions: ULCS/ACSE, context management, CPDLC) into the JSON type table read by
Services/Vdl/Native/FansCpdlc.cs (the same format as data/fans_cpdlc.json 'schema').  Only the constructs those modules use are supported.
usage: asn1_to_schema.py out.json module1.asn module2.asn ...
"""
import re, sys, json

def strip_comments(t):
    out = []
    for line in t.split('\n'):
        res = ''; i = 0
        while i < len(line):
            if line.startswith('--', i):
                j = line.find('--', i + 2)
                if j < 0: break
                i = j + 2; continue
            res += line[i]; i += 1
        out.append(res)
    return '\n'.join(out)

TOK = re.compile(r'"[^"]*"|\'[^\']*\'[BH]?|::=|\.\.\.|\.\.|[A-Za-z][A-Za-z0-9\-]*|&[A-Za-z][A-Za-z0-9\-]*|-?\d+|[{}()\[\],|:;.<^]')

class P:
    def __init__(self, text):
        self.t = TOK.findall(strip_comments(text)); self.i = 0
        self.types = {}; self.consts = {}; self.anon = 0
    def peek(self, k=0): return self.t[self.i + k] if self.i + k < len(self.t) else None
    def next(self): v = self.t[self.i]; self.i += 1; return v
    def accept(self, v):
        if self.peek() == v: self.i += 1; return True
        return False
    def expect(self, v):
        if self.peek() != v: raise SyntaxError('expected %s got %s near %s' % (v, self.peek(), ' '.join(self.t[self.i-8:self.i+4])))
        self.i += 1

    # ---- module level
    def module(self):
        # skip to ::= BEGIN
        while not (self.peek() == '::=' and self.peek(1) == 'BEGIN'): self.i += 1
        self.i += 2
        if self.peek() == 'EXPORTS': self.skip_to(';')
        if self.peek() == 'IMPORTS': self.skip_to(';')
        while self.peek() is not None and self.peek() != 'END':
            self.assignment()
        if self.peek() == 'END': self.i += 1

    def skip_to(self, sym):
        while self.next() != sym: pass

    def skip_braces(self):
        depth = 0
        while True:
            v = self.next()
            if v == '{': depth += 1
            elif v == '}':
                depth -= 1
                if depth == 0: return

    def assignment(self):
        name = self.next()
        if name[0].islower():
            # value assignment: name Type ::= value
            if self.peek() == 'INTEGER' and self.peek(1) == '::=':
                self.i += 2
                v = self.next()
                try: self.consts[name] = int(v)
                except ValueError: pass
                return
            # skip to ::= then value
            while self.next() != '::=': pass
            if self.peek() == '{': self.skip_braces()
            else: self.next()
            return
        if self.peek() == '{':          # parameterized type: unsupported
            raise SyntaxError('parameterized type ' + name)
        if self.peek() != '::=':        # object / object set assignment: "Name CLASS ::= value": not needed
            while self.next() != '::=': pass
            if self.peek() == '{': self.skip_braces()
            else: self.next()
            return
        self.expect('::=')
        if self.peek() in ('TYPE-IDENTIFIER', 'CLASS'):
            self.next()
            if self.peek() == '{': self.skip_braces()
            return
        node = self.type_(name)
        self.types[name] = node

    # ---- types
    def tags(self):
        while self.peek() == '[':
            while self.next() != ']': pass
            if self.peek() in ('IMPLICIT', 'EXPLICIT'): self.next()

    def type_(self, ctx):
        self.tags()
        v = self.peek()
        if v == 'SEQUENCE' or v == 'SET':
            self.next()
            size = None
            if self.peek() == 'SIZE':
                size = self.constraint_size()
            if self.peek() == 'OF':
                self.next(); n = self.type_(ctx + '.item'); return self.fin({'k': 'SEQUENCE_OF', 's': size, 'm': [self.member_of(n, ctx + '.item', '')]}, size=size)
            if self.peek() == '(':
                size = self.constraint_size_paren()
                self.expect('OF'); n = self.type_(ctx + '.item'); return self.fin({'k': 'SEQUENCE_OF', 'm': [self.member_of(n, ctx + '.item', '')]}, size=size)
            return self.sequence(ctx)
        if v == 'CHOICE': self.next(); return self.choice(ctx)
        if v == 'ENUMERATED': self.next(); return self.enum()
        if v == 'INTEGER':
            self.next()
            if self.peek() == '{': self.skip_braces()
            return self.with_constraint({'k': 'NativeInteger'})
        if v == 'BOOLEAN': self.next(); return {'k': 'BOOLEAN'}
        if v == 'NULL': self.next(); return {'k': 'NULL'}
        if v == 'OBJECT': self.next(); self.expect('IDENTIFIER'); return {'k': 'OID'}
        if v == 'OCTET': self.next(); self.expect('STRING'); return self.with_constraint({'k': 'OCTET_STRING'})
        if v == 'BIT':
            self.next(); self.expect('STRING')
            if self.peek() == '{': self.skip_braces()
            return self.with_constraint({'k': 'BIT_STRING'})
        if v in ('IA5String', 'NumericString', 'VisibleString', 'PrintableString'):
            self.next(); return self.with_constraint({'k': v})
        if v == 'ABSTRACT-SYNTAX':
            self.next(); self.expect('.'); self.next()
            if self.peek() == '(': self.skip_parens()
            return {'k': 'OPEN'}
        if v is not None and v[0].isupper():
            self.next()
            if self.peek() == '.': # Module.Type
                self.next(); v = self.next()
            node = {'k': 'REF', 't': v}
            return self.with_constraint(node)
        raise SyntaxError('unexpected type token %s near %s' % (v, ' '.join(self.t[self.i-8:self.i+4])))

    def fin(self, node, size=None):
        if size: node['s'] = size
        elif 's' in node and node['s'] is None: del node['s']
        return node

    def skip_parens(self):
        depth = 0
        while True:
            v = self.next()
            if v == '(': depth += 1
            elif v == ')':
                depth -= 1
                if depth == 0: return

    def num(self, v):
        if v in self.consts: return self.consts[v]
        if v in ('MIN', 'MAX'): return None
        return int(v)

    def range_(self):
        # lo..hi | value ; returns (lo, hi, ext)
        lo = self.next()
        if lo == '(' : # nested
            r = self.range_(); self.expect(')'); return r
        if self.peek() == '..':
            self.next(); hi = self.next()
            return self.num(lo), self.num(hi)
        return self.num(lo), self.num(lo)

    def constraint_size(self):
        self.expect('SIZE'); return self.size_body()

    def constraint_size_paren(self):
        self.expect('('); self.expect('SIZE'); r = self.size_body(); self.expect(')'); return r

    def more_ranges(self):
        ext = False
        while self.peek() in (',', '|'):
            self.next()
            if self.accept('...'): ext = True
            else: self.range_()
        return ext

    def size_body(self):
        self.expect('(')
        lo, hi = self.range_(); ext = self.more_ranges()
        self.expect(')')
        return self.mk(lo, hi, ext)

    @staticmethod
    def bits_for(lo, hi):
        rng = hi - lo + 1; b = 0
        while (1 << b) < rng: b += 1
        return b

    def mk(self, lo, hi, ext):
        c = {'lo': lo if lo is not None else 0, 'hi': hi if hi is not None else -1, 'bits': 0}
        if hi is None: c['unbounded'] = True
        else: c['bits'] = self.bits_for(lo, hi)
        if ext: c['ext'] = True
        return c

    def with_constraint(self, node):
        while self.peek() == '(':
            self.next()
            self.constraint_body(node)
            self.expect(')')
        return node

    def constraint_body(self, node):
        v = self.peek()
        if v == 'SIZE':
            self.next(); node['s'] = self.size_body_after(); return
        if v == 'FROM':
            self.next(); self.expect('('); chars = set()
            while self.peek() != ')':
                t = self.next()
                if t == '|': continue
                if t.startswith('"'):
                    a = t[1:-1]
                    if self.peek() == '..':
                        self.next(); b = self.next()[1:-1]
                        for c in range(ord(a), ord(b) + 1): chars.add(chr(c))
                    else:
                        chars.update(a)
            self.next()
            node['a'] = ''.join(sorted(chars)); return
        if v == 'CONSTRAINED':
            self.next(); self.expect('BY'); self.skip_braces(); return
        if v == 'WITH':
            # WITH COMPONENTS {...}: ignore
            while self.peek() != ')':
                if self.peek() == '{': self.skip_braces()
                else: self.next()
            return
        lo, hi = self.range_(); ext = self.more_ranges()
        node['v'] = self.mk(lo, hi, ext)

    def size_body_after(self):
        self.expect('('); lo, hi = self.range_(); ext = self.more_ranges()
        self.expect(')')
        return self.mk(lo, hi, ext)

    def enum(self):
        self.expect('{'); items = []; ext = False; cur = 0
        while True:
            t = self.next()
            if t == '}': break
            if t == ',': continue
            if t == '...': ext = True; continue
            name = t
            if self.peek() == '(':
                self.next(); val = self.next(); self.expect(')'); cur = self.num(val)
            if not ext: items.append((cur, name))
            cur += 1
        n = len(items); b = 0
        while (1 << b) < n: b += 1
        node = {'k': 'NativeEnumerated', 'v': {'lo': 0, 'hi': n - 1, 'bits': b, **({'ext': True} if ext else {})}, 'e': sorted(items), 'ex': ext}
        return node

    def member_of(self, node, ctx, name):
        # reduce an inline type into a member reference
        m = {'n': name}
        if node['k'] == 'REF':
            m['t'] = node['t']
            if 'v' in node: m['v'] = node['v']
            if 's' in node: m['s'] = node['s']
            if 'a' in node: m['a'] = node['a']
        else:
            tn = ctx.replace(' ', '_')
            self.types[tn] = node; m['t'] = tn
        return m

    def sequence(self, ctx):
        self.expect('{')
        members = []; opt = []; ext_markers = []; idx = 0
        while True:
            t = self.peek()
            if t == '}': self.next(); break
            if t == ',': self.next(); continue
            if t == '...':
                self.next(); ext_markers.append(len(members)); continue
            if t == '[' and self.peek(1) == '[':      # extension addition group
                self.next(); self.next(); continue
            if t == ']' and self.peek(1) == ']':
                self.next(); self.next(); continue
            if t == 'COMPONENTS': raise SyntaxError('COMPONENTS OF in ' + ctx)
            name = self.next()
            ty = self.type_(ctx + '.' + name)
            m = self.member_of(ty, ctx + '.' + name, name)
            if self.accept('OPTIONAL'): opt.append(len(members))
            elif self.accept('DEFAULT'):
                opt.append(len(members))        # a DEFAULT member is also preceded by a presence bit
                if self.peek() == '{': self.skip_braces()
                else: self.next()
            members.append(m)
        node = {'k': 'SEQUENCE', 'm': members}
        if opt: node['o'] = opt
        if ext_markers:
            start = ext_markers[0]; stop = ext_markers[1] if len(ext_markers) > 1 else len(members)
            node['x'] = [start - 1, stop]       # same convention as asn1c: last root member before the marker, first root member after the additions
        return node

    def choice(self, ctx):
        self.expect('{')
        members = []; ext = False; root = None
        while True:
            t = self.peek()
            if t == '}': self.next(); break
            if t == ',': self.next(); continue
            if t == '...':
                self.next(); ext = True
                if root is None: root = len(members)
                continue
            name = self.next()
            ty = self.type_(ctx + '.' + name)
            members.append(self.member_of(ty, ctx + '.' + name, name))
        n = root if root is not None else len(members)
        b = 0
        while (1 << b) < n: b += 1
        node = {'k': 'CHOICE', 'm': members, 'v': {'lo': 0, 'hi': n - 1, 'bits': b, **({'ext': True} if ext else {})}}
        return node

def resolve(types):
    # turn REF nodes (plain aliases) into copies of the referenced node, merging constraints
    changed = True
    while changed:
        changed = False
        for k, v in list(types.items()):
            if v['k'] == 'REF' and v['t'] in types and types[v['t']]['k'] != 'REF':
                base = dict(types[v['t']])
                for kk in ('v', 's', 'a'):
                    if kk in v: base[kk] = v[kk]
                types[k] = base; changed = True
    return types

if __name__ == '__main__':
    out = sys.argv[1]; p = P('')
    for fn in sys.argv[2:]:
        txt = strip_comments(open(fn, encoding='utf-8', errors='replace').read())
        # split into modules: each "... DEFINITIONS ... ::= BEGIN ... END"
        for m in re.finditer(r'DEFINITIONS(.*?)::=\s*BEGIN(.*?)\bEND\b', txt, re.S):
            body = 'X ::= BEGIN ' + m.group(2) + ' END'
            q = P(body); q.types = p.types; q.consts = p.consts
            try:
                q.module()
            except Exception as e:
                print('ERROR in', fn, e); raise
    types = resolve(p.types)
    json.dump(types, open(out, 'w'), separators=(',', ':'))
    from collections import Counter
    print(len(types), Counter(v['k'] for v in types.values()))
