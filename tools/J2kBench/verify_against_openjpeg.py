import subprocess, numpy as np, itertools, sys, io
from PIL import Image
exe='C:/Users/Juri/AppData/Local/Temp/claude/9c6d55a825cd9fb7/6f479965-887f-4f04-8263-b3cde60b1029/scratchpad/j2kbench/J2kBench.dll'
rng=np.random.default_rng(7)
def photo(w,h):
    yy,xx=np.mgrid[0:h,0:w]
    return (128+70*np.sin(xx/13.0+yy/29.0)+40*np.cos(yy/7.0)+rng.normal(0,8,(h,w))).clip(0,255)
def test(name,arr,mode,**kw):
    im=Image.fromarray(arr) if mode is None else Image.fromarray(arr,mode)
    buf=io.BytesIO(); 
    try: im.save(buf,format='JPEG2000',**kw)
    except Exception as e: print(name,'encode failed',e); return
    open('m.j2k','wb').write(buf.getvalue())
    ref=np.array(Image.open(io.BytesIO(buf.getvalue())))
    r=subprocess.run(['dotnet',exe,'m.j2k','m.raw'],capture_output=True,text=True)
    if r.returncode!=0: print(name,'DECODER ERROR',r.stderr.strip().split('\n')[0][:200]); return
    a=np.fromfile('m.raw',dtype=np.uint16)
    try:
        if ref.ndim==2: a=a.reshape(ref.shape)
        else: a=a.reshape(ref.shape[2],ref.shape[0],ref.shape[1]).transpose(1,2,0)
    except Exception as e: print(name,'shape mismatch',a.shape,ref.shape); return
    d=np.abs(a.astype(np.int64)-ref.astype(np.int64)); 
    print(f'{name:55s} max {int(d.max()):5d} exact {float((d==0).mean()):.4f}',flush=True)
g=photo(257,173).astype(np.uint8)
rgb=np.stack([photo(190,150),photo(190,150)*0.8+20,photo(190,150)*0.5+50],2).clip(0,255).astype(np.uint8)
for prog in ('LRCP','RLCP','RPCL','PCRL','CPRL'):
    test(f'rev prog {prog}',g,'L',irreversible=False,progression=prog,num_resolutions=4)
test('rev tiles 64x64',g,'L',irreversible=False,tile_size=(64,64),num_resolutions=3)
test('rev tiles 100x80 RPCL',g,'L',irreversible=False,tile_size=(100,80),progression='RPCL',num_resolutions=3)
test('rev precincts 64',g,'L',irreversible=False,precinct_size=(64,64),num_resolutions=4)
test('rev precincts 32 RPCL',g,'L',irreversible=False,precinct_size=(32,32),progression='RPCL',num_resolutions=4)
test('rev cblk 32x32',g,'L',irreversible=False,cblk_size=(32,32))
test('rev cblk 16x64',g,'L',irreversible=False,cblk_size=(16,64))
test('rev 3 layers',g,'L',irreversible=False,quality_mode='rates',quality_layers=[30,10,1])
test('irr 3 layers dB',g,'L',irreversible=True,quality_mode='dB',quality_layers=[30,38,45])
test('rev 1 resolution',g,'L',irreversible=False,num_resolutions=1)
test('rev 6 resolutions',g,'L',irreversible=False,num_resolutions=6)
test('rev RGB (RCT)',rgb,'RGB',irreversible=False)
test('irr RGB (ICT)',rgb,'RGB',irreversible=True,quality_mode='dB',quality_layers=[45])
for st in (0x01,0x02,0x04,0x08,0x10,0x20,0x3f,0x05,0x0c):
    test(f'rev cblk style {st:02x}',g,'L',irreversible=False,codeblock_style=st)
g16=(photo(200,150)*250).astype(np.uint16)
test('rev 16 bit',g16,None,irreversible=False)
test('irr 16 bit',g16,None,irreversible=True,quality_mode='dB',quality_layers=[60])
test('tiny 5x3',g[:3,:5],'L',irreversible=False,num_resolutions=2)
test('tiny 1x1',g[:1,:1],'L',irreversible=False,num_resolutions=1)
test('odd 31x17 irr',g[:17,:31],'L',irreversible=True,quality_mode='dB',quality_layers=[50],num_resolutions=3)
