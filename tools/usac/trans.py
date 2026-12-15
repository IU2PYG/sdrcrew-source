import sys
def bits(au,p,n):
    v=0
    for i in range(n): v=(v<<1)|((au[(p+i)>>3]>>(7-((p+i)&7)))&1)
    return v
for name in sys.argv[1:]:
    raw=open("C:/fl/usaccore_work/enc/%s.raw"%name,"rb").read(); cfg=0; sizes=[]
    for l in open("C:/fl/usaccore_work/enc/%s.meta"%name).read().split("\n"):
        if l.startswith("-dec_info_init:"): cfg=int(l.split(":")[1])
        if l.startswith("-ia_mp4_stsz_size:"): sizes.append(int(l.split(":")[1]))
    pos=cfg; seq=[]
    for s in sizes:
        au=raw[pos:pos+s]; pos+=s
        if bits(au,2,1)==1: seq.append("L")
        else: seq.append("S%d"%bits(au,20,2))   # fd: ws after indep,ext,core,tns,gg8,nf8
    pairs={}
    for a,b in zip(seq,seq[1:]):
        if a!=b or True:
            if a[0]!=b[0] or (a[0]=="S" and False): pairs[(a,b)]=pairs.get((a,b),0)+1
    print(name,len(seq),"LPD",seq.count("L"),"transitions",pairs)
