import sys

class R:
    def __init__(s, b): s.b = b; s.p = 0
    def bits(s, n):
        v = 0
        for _ in range(n):
            v = (v << 1) | ((s.b[s.p >> 3] >> (7 - (s.p & 7))) & 1); s.p += 1
        return v
    def esc(s, a, b, c):
        v = s.bits(a)
        if v == (1 << a) - 1:
            w = s.bits(b); v += w
            if w == (1 << b) - 1: v += s.bits(c)
        return v


def parse(asc, verbose=True):
    r = R(asc)
    aot = r.bits(5)
    if aot == 31: aot = 32 + r.bits(6)
    sfi = r.bits(4)
    rate = r.bits(24) if sfi == 15 else sfi
    ch = r.bits(4)
    info = {"aot": aot, "sfi": sfi, "rate": rate, "ch": ch}
    usi = r.bits(5)
    if usi == 31: info["usacrate"] = r.bits(24)
    csfl = r.bits(3); info["csfl"] = csfl
    ccidx = r.bits(5); info["ccidx"] = ccidx
    n = r.esc(4, 8, 16) + 1; info["numElements"] = n
    els = []
    sbr = csfl in (2, 3, 4)
    for i in range(n):
        t = r.bits(2)
        if t in (0, 1):
            tw = r.bits(1); nf = r.bits(1)
            e = {"type": ["SCE", "CPE"][t], "tw": tw, "nf": nf}
            if sbr:
                r.bits(3); r.bits(4); r.bits(4); x1 = r.bits(1); x2 = r.bits(1)
                if x1: r.bits(5)
                if x2: r.bits(6)
                if t == 1:
                    sci = r.bits(2); e["sci"] = sci
                    if sci > 0: raise Exception("mps config not parsed")
            if t == 1 and not sbr:
                pass
            els.append(e)
        elif t == 3:
            et = r.esc(4, 8, 16); ln = r.esc(4, 8, 16); dl = r.bits(1)
            if dl: r.esc(8, 16, 0)
            fr = r.bits(1)
            r.p += 8 * ln
            els.append({"type": "EXT", "et": et, "len": ln})
        else:
            els.append({"type": "LFE"}); r.bits(0)
    info["elements"] = els
    info["ext_flag_pos"] = r.p
    info["ext_flag"] = r.bits(1)
    return info


if __name__ == "__main__":
    path = sys.argv[1]
    meta = open(sys.argv[2]).read().split("\n")
    cfg = int([l for l in meta if l.startswith("-dec_info_init")][0].split(":")[1])
    raw = open(path, "rb").read()
    print(parse(raw[:cfg]))
