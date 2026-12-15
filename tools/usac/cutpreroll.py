import sys
src, meta, out, outmeta = sys.argv[1:5]
raw = open(src, "rb").read()
lines = open(meta).read().split("\n")
cfg = 0
sizes = []
for l in lines:
    if l.startswith("-dec_info_init:"): cfg = int(l.split(":")[1])
    if l.startswith("-ia_mp4_stsz_size:"): sizes.append(int(l.split(":")[1]))
pos = cfg + sizes[0]          # skip the first access unit (it carries the audio pre-roll)
body = raw[pos:]
open(out, "wb").write(raw[:cfg] + body)
with open(outmeta, "w") as f:
    f.write("-dec_info_init:%d\n-ia_mp4_stsz_entries:%d\n" % (cfg, len(sizes) - 1))
    for s in sizes[1:]:
        f.write("-ia_mp4_stsz_size:%d\n" % s)
print("cut: config", cfg, "bytes,", len(sizes) - 1, "access units")
