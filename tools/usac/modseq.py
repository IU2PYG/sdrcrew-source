import sys
src, meta, out, outmeta = sys.argv[1:5]
raw = bytearray(open(src, "rb").read())
cfg = 0
sizes = []
for l in open(meta).read().split("\n"):
    if l.startswith("-dec_info_init:"): cfg = int(l.split(":")[1])
    if l.startswith("-ia_mp4_stsz_size:"): sizes.append(int(l.split(":")[1]))
pos = cfg
prev = 0
changed = 0
force_stop = False
seqs = []
for s in sizes:
    au = raw[pos:pos + s]
    # indep(1) ext_present(1) core_mode(1) tns_data_present(1) global_gain(8) noise(3+5) -> window_sequence at bit 20
    assert (au[0] >> 6) & 1 == 0, "extension element present"
    ws = (au[2] >> 2) & 3          # bits 20,21
    if force_stop and ws == 0:
        au[2] = (au[2] & ~0x0C) | (3 << 2); raw[pos:pos + s] = au; ws = 3; changed += 1
    force_stop = False
    if ws == 3 and prev in (1, 2):
        force_stop = True
        au[2] = (au[2] & ~0x0C) | (1 << 2)
        raw[pos:pos + s] = au
        ws = 1
        changed += 1
    prev = ws
    seqs.append(ws)
    pos += s
open(out, "wb").write(raw)
open(outmeta, "w").write(open(meta).read())
print("changed", changed, "frames; sequences", "".join(map(str, seqs[:60])))
