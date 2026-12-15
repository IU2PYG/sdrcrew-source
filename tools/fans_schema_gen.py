import re,json,glob,os
S={}
def parse_constr(txt):
    # returns dict from asn_per_constraints_t body
    m=re.search(r'=\s*\{\s*\{\s*(APC_[A-Z_| ]+?)\s*,\s*(-?\d+),\s*(-?\d+),\s*(-?\d+),\s*(-?\d+)\s*\}[^{}]*?,\s*\{\s*(APC_[A-Z_| ]+?)\s*,\s*(-?\d+),\s*(-?\d+),\s*(-?\d+),\s*(-?\d+)\s*\}',txt,re.S)
    if not m: return None
    g=m.groups()
    def c(f,b,e,lo,hi):
        k=f.replace(' ','')
        r={}
        if 'UNCONSTRAINED' in k: return None
        r['lo']=int(lo); r['hi']=int(hi); r['bits']=int(b)
        if 'EXTENSIBLE' in k: r['ext']=True
        return r
    return {'val':c(*g[0:5]),'size':c(*g[5:10])}
def read(fn):
    return open(fn,encoding='utf-8',errors='replace').read()
for fn in sorted(glob.glob('src/FANS*.c')):
    name=os.path.basename(fn)[:-2]
    t=read(fn)
    node={}
    # base kind
    m=re.search(r'td->uper_decoder\s*=\s*asn_DEF_(\w+)\.uper_decoder',t)
    if m: base=m.group(1)
    else:
        dm=re.search(r'asn_TYPE_descriptor_t asn_DEF_%s = \{(.*?)\};'%name,t,re.S)
        base=None
        if dm:
            u=re.search(r'(\w+)_decode_uper',dm.group(1))
            base=u.group(1) if u else None
    node['kind']=base
    # constraints: type-level
    cm=re.search(r'asn_PER_type_%s_constr_\d+\s+GCC_NOTUSED\s*(=\s*\{.*?\});'%name,t,re.S)
    if cm:
        pc=parse_constr(cm.group(1))
        if pc:
            if pc['val']: node['val']=pc['val']
            if pc['size']: node['size']=pc['size']
        # permitted alphabet?
    # char map
    am=re.search(r'permitted_alphabet_table_\d+\[256\]\s*=\s*\{(.*?)\};',t,re.S)
    if am:
        nums=[int(x) for x in re.findall(r'\d+',re.sub(r'/\*.*?\*/','',am.group(1),flags=re.S))]
        chars=sorted((v,i) for i,v in enumerate(nums) if v)
        node['alphabet']=''.join(chr(i) for v,i in chars)
    # members
    mb=re.search(r'static asn_TYPE_member_t asn_MBR_%s_\d+\[\] = \{(.*?)\n\};'%name,t,re.S)
    if mb:
        body=mb.group(1)
        members=[]
        for blk in re.findall(r'\{\s*ATF_(\w+),\s*(\d+),.*?\n\t\t\},?',body,re.S):
            pass
        for m2 in re.finditer(r'\{\s*(ATF_\w+),\s*(\d+),\s*(?:offsetof\([^)]*\)|0),(.*?)\n\t\t\}',body,re.S):
            flags,idx,rest=m2.groups()
            tm=re.search(r'&asn_DEF_(\w+),',rest)
            nm=re.findall(r'"([^"]*)"',rest)
            pm=re.search(r'&asn_PER_memb_(\w+)_constr_\d+',rest)
            mem={'name':nm[-1] if nm else '','type':tm.group(1) if tm else None,'ptr':flags!='ATF_NOFLAGS'}
            if pm:
                cm2=re.search(r'asn_PER_memb_%s_constr_\d+\s+GCC_NOTUSED\s*(=\s*\{.*?\});'%re.escape(pm.group(1)),t,re.S)
                if cm2:
                    pc=parse_constr(cm2.group(1))
                    if pc:
                        if pc['val']: mem['val']=pc['val']
                        if pc['size']: mem['size']=pc['size']
            members.append(mem)
        node['members']=members
    om=re.search(r'asn_MAP_%s_oms_\d+\[\]\s*=\s*\{([^}]*)\}'%name,t)
    if om: node['oms']=[int(x) for x in re.findall(r'\d+',om.group(1))]
    sp=re.search(r'(-?\d+),\s*/\* Start extensions \*/\s*(-?\d+)\s*/\* Stop extensions \*/',t)
    if sp: node['extStart']=int(sp.group(1)); node['extStop']=int(sp.group(2))
    # choice specifics: check extensible via constraint ext flag (already in val) ; also  "1 /* Extensible */"
    if re.search(r'\d\s*/\* Extensible \*/',t): node['chExt']=bool(re.search(r'1\s*/\* Extensible \*/',t))
    # enum values
    ev=re.findall(r'\{\s*(-?\d+),\s*\d+,\s*"([^"]+)"\s*\}',t)
    if ev and node['kind']=='NativeEnumerated':
        node['enum']=sorted([(int(a),b) for a,b in ev])
        node['enumExt']=bool(re.search(r'1,\s*/\* Enumeration is extensible \*/',t))
        node['enumRoot']=None
        m3=re.search(r'asn_SPC_%s_specs_\d+\s*=\s*\{(.*?)\};'%name,t,re.S)
    S[name]=node
json.dump(S,open('schema_raw.json','w'),indent=0)
from collections import Counter
print(Counter(n['kind'] for n in S.values()))
print([k for k,v in S.items() if v['kind'] is None][:10])

# resolve aliases
changed=True
while changed:
    changed=False
    for k,v in S.items():
        if v['kind'] in S and v['kind']!=k:
            base=S[v['kind']]
            if base['kind'] in S: continue
            nv=dict(base)
            for kk in ('val','size'):
                if kk in v: nv[kk]=v[kk]
            S[k]=nv; changed=True
# slim output
out={}
for k,v in S.items():
    o={'k':v['kind']}
    if 'val' in v: o['v']=v['val']
    if 'size' in v: o['s']=v['size']
    if 'alphabet' in v: o['a']=v['alphabet']
    if 'members' in v:
        o['m']=[{kk:vv for kk,vv in {'n':m['name'],'t':m['type'],'v':m.get('val'),'s':m.get('size')}.items() if vv is not None} for m in v['members']]
    if 'oms' in v: o['o']=v['oms']
    if v.get('extStart',-1)>=0: o['x']=[v['extStart'],v['extStop']]
    if 'enum' in v: o['e']=v['enum']; o['ex']=v['enumExt']
    out[k]=o
json.dump(out,open('fans_schema.json','w'),separators=(',',':'))
print(len(out),os.path.getsize('fans_schema.json'))
print([k for k,v in out.items() if v['k'] in out])
print([ (k,v['k']) for k,v in out.items() if v['k']=='SEQUENCE_OF' and 'm' not in v])
