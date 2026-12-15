import sys
for name in sys.argv[1:]:
    raw=open("C:/fl/usaccore_work/enc/%s.raw"%name,"rb").read()
    cfg=0; sizes=[]
    for l in open("C:/fl/usaccore_work/enc/%s.meta"%name).read().split("\n"):
        if l.startswith("-dec_info_init:"): cfg=int(l.split(":")[1])
        if l.startswith("-ia_mp4_stsz_size:"): sizes.append(int(l.split(":")[1]))
    pos=cfg; seq=""
    for s in sizes:
        au=raw[pos:pos+s]; pos+=s
        seq += str((au[0]>>5)&1)
    print(name, len(sizes), "LPD frames", seq.count("1"), "FD", seq.count("0"), seq[:100])
