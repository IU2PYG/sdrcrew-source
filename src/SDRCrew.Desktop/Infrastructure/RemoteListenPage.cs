namespace SDRCrew.Desktop.Infrastructure
{
    // The page a phone opens (served at "/" by RemoteListen). Self-contained: no external scripts or fonts.
    // WebSocket frames from the PC: text JSON ({"rate":N} audio rate, {"st":{...}} receiver status) and binary frames whose
    // first byte is the type: 0 = 20 ms of mu-law mono audio, 1 = waterfall row [centre Hz int64][rate int32][512 bins].
    // The phone sends text JSON commands ({"cmd":"tune","v":14074000}, "nudge", "mode" with "s", "step", "squelch", "start", "stop",
    // "bw" 0-1000 on the log bandwidth slider, "agc" 0/1, "gain" index, "nb" / "dnr" / "ai" 0-10, "notch" 0/1, "nhz").
    internal static class RemoteListenPage
    {
        public const string Html = """
<!doctype html>
<html lang="it"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<title>SDRCrew</title>
<style>
:root{--bg:#0f1419;--fg:#e6edf3;--mut:#8b98a5;--acc:#2f9e6f;--card:#1a222b;--bad:#d2584f;--line:#2b3744}
@media (prefers-color-scheme:light){:root{--bg:#f4f6f8;--fg:#14202b;--mut:#5b6b7a;--card:#fff;--line:#d5dce3}}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
body{margin:0;min-height:100vh;background:var(--bg);color:var(--fg);font:16px system-ui,sans-serif}
main{max-width:520px;margin:0 auto;padding:14px 14px 28px}
h1{font-size:18px;margin:0 0 10px;display:flex;justify-content:space-between;align-items:center}
h1 small{font-weight:400;color:var(--mut);font-size:13px}
.card{background:var(--card);border-radius:14px;padding:14px;margin-bottom:12px}
input,select{width:100%;padding:12px;font-size:17px;border-radius:10px;border:1px solid var(--line);background:transparent;color:var(--fg)}
#code{font-size:22px;letter-spacing:3px;text-transform:uppercase;text-align:center}
button{padding:13px 8px;font-size:16px;border:0;border-radius:10px;background:var(--acc);color:#fff;min-width:0}
button.sec{background:var(--line);color:var(--fg)}button.on{background:var(--acc);color:#fff}button.off{background:var(--bad)}
#login button{width:100%;margin-top:14px;padding:16px;font-size:18px}
#freq{font-size:38px;font-weight:600;text-align:center;font-variant-numeric:tabular-nums;letter-spacing:1px;padding:4px 0}
#freq small{font-size:16px;color:var(--mut);font-weight:400}
.row{display:flex;gap:6px;margin-top:8px}.row>*{flex:1}
.meta{display:flex;justify-content:space-between;color:var(--mut);font-size:14px;margin-top:6px}
.modes button{padding:11px 0;font-size:15px}
#wfw{position:relative;border-radius:10px;overflow:hidden;background:#000;touch-action:manipulation}
canvas{display:block;width:100%;height:170px}
#wfhint{position:absolute;inset:0;display:none;align-items:center;justify-content:center;text-align:center;padding:10px;color:#9fb0c3;font-size:14px;pointer-events:none}
#vfo{position:absolute;top:0;bottom:0;width:2px;background:#ff5252;opacity:.9;pointer-events:none}
.meter{height:8px;border-radius:4px;background:var(--line);overflow:hidden;margin:10px 0 2px}.meter i{display:block;height:100%;width:0;background:var(--acc)}
label{display:block;margin-top:12px;color:var(--mut);font-size:14px}input[type=range]{padding:0;height:30px;border:0}
#st{color:var(--mut);font-size:14px}
.lab{display:flex;justify-content:space-between;gap:8px}.lab b{color:var(--fg);font-weight:600;white-space:nowrap}
label.chk{display:flex;align-items:center;gap:10px;color:var(--fg)}label.chk input{width:22px;height:22px;flex:none}
details{margin-top:12px;border-top:1px solid var(--line);padding-top:10px}summary{cursor:pointer;color:var(--mut);padding:6px 0}
#rds{color:var(--fg)}
#src{margin:0 0 12px}
#dfreq{font-size:34px;font-weight:600;text-align:center;font-variant-numeric:tabular-nums;padding:4px 0}#dfreq small{font-size:16px;color:var(--mut);font-weight:400}
.call{display:flex;justify-content:space-between;gap:8px;padding:7px 0;border-top:1px solid var(--line);font-size:14px}.call:first-child{border-top:0}
.call i{font-style:normal;color:var(--mut);font-size:13px;white-space:nowrap}.call.live b{color:var(--acc)}
</style></head><body><main>
<h1>SDRCrew <small id="st">—</small></h1>

<div class="card" id="login">
 <p style="margin:0 0 12px;color:var(--mut)">Ascolto dalla stazione</p>
 <input id="code" maxlength="8" placeholder="CODICE" autocomplete="off" autocapitalize="characters">
 <button id="go">Ascolta</button>
</div>

<div id="live" hidden>
 <div class="row" id="src"><button class="sec" data-v="sdr">SDR</button><button class="sec" data-v="dv">DMR</button></div>
 <div id="sdrv">
 <div class="card">
  <div id="freq">—</div>
  <div class="meta"><span id="mode">—</span><span id="sm">—</span><span id="snr"></span></div>
  <div class="meter"><i id="lvl"></i></div>
  <div class="meta" id="rdsrow" hidden><b id="rds"></b><span id="rdst"></span></div>
  <div class="row"><button class="sec" data-n="-10">−10</button><button class="sec" data-n="-1">−1</button><button class="sec" data-n="1">+1</button><button class="sec" data-n="10">+10</button></div>
  <div class="row"><input id="fin" inputmode="decimal" placeholder="MHz, es. 145.500"><button id="fgo" style="flex:0 0 90px">Vai</button></div>
 </div>

 <div class="card">
  <div id="wfw"><canvas id="wf" width="512" height="170"></canvas><div id="vfo"></div><div id="wfhint">Ricezione ferma: premi «Avvia ricezione»</div></div>
  <div class="meta"><span>tocca per sintonizzare</span><span id="span"></span></div>
 </div>

 <div class="card">
  <div class="row modes" id="modes"></div>
  <div class="row"><label style="flex:1;margin:8px 0 0">Passo (kHz)<select id="step"></select></label></div>
  <label><span class="lab">Larghezza di banda<b id="bwv"></b></span><input id="bw" type="range" min="0" max="1000" step="1" value="500"></label>
  <label><span class="lab">Squelch<b id="sqv"></b></span><input id="sq" type="range" min="0" max="100" step="1" value="0"></label>
  <details id="more"><summary>Chiavetta, guadagno e filtri</summary>
   <div id="smw"><label>Modo di campionamento<select id="smode"></select></label>
   <label class="chk"><input id="offset" type="checkbox"> Offset tuning</label>
   <label class="chk"><input id="rtlagc" type="checkbox"> AGC del chip RTL</label></div>
   <label class="chk"><input id="agc" type="checkbox"> Guadagno automatico (AGC del sintonizzatore)</label>
   <label><span class="lab">Guadagno RF<b id="gv"></b></span><input id="gain" type="range" min="0" max="28" step="1" value="0"></label>
   <label><span class="lab">Noise blanker (disturbi a impulsi)<b id="nbv"></b></span><input id="nb" type="range" min="0" max="10" step="1" value="0"></label>
   <label><span class="lab">DNR (riduzione del rumore)<b id="dnrv"></b></span><input id="dnr" type="range" min="0" max="10" step="1" value="0"></label>
   <label id="aiw"><span class="lab">AI (antirumore neurale, non per la FM broadcast)<b id="aiv"></b></span><input id="ai" type="range" min="0" max="10" step="1" value="0"></label>
   <label class="chk"><input id="notch" type="checkbox"> Notch (toglie un fischio)</label>
   <label><span class="lab">Frequenza del notch<b id="nhzv"></b></span><input id="nhz" type="range" min="100" max="3000" step="10" value="1000"></label>
  </details>
  <div class="row"><button id="pwr" class="sec">Avvia ricezione</button></div>
 </div>
 </div>

 <div id="dvv" hidden>
  <div class="card">
   <div id="dfreq">—</div>
   <div class="meta"><span></span><span id="dst"></span></div>
   <div class="row"><button class="sec" data-d="-25000">−25</button><button class="sec" data-d="-12500">−12,5</button><button class="sec" data-d="12500">+12,5</button><button class="sec" data-d="25000">+25</button></div>
   <div class="row"><input id="dfin" inputmode="decimal" placeholder="MHz, es. 438.500"><button id="dgo" style="flex:0 0 90px">Vai</button></div>
   <div class="row"><button id="dpwr" class="sec">Avvia ricezione</button></div>
   <div class="meta" style="display:block" id="dnote">Cambiare frequenza con la ricezione attiva la riavvia (un paio di secondi).</div>
  </div>
  <div class="card">
   <div class="meta" style="margin:0 0 6px"><b id="dev">In attesa di una trasmissione</b><span id="devt"></span></div>
   <div id="dcalls"></div>
  </div>
  <div class="card"><details><summary>Guadagno</summary>
   <label class="chk"><input id="dagc" type="checkbox"> Guadagno automatico</label>
   <label><span class="lab">Guadagno RF<b id="dgv"></b></span><input id="dgain" type="range" min="0" max="28" step="1" value="0"></label>
   <div class="meta" style="display:block">Il guadagno si applica alla prossima partenza della ricezione.</div>
  </details></div>
 </div>

 <div class="card">
  <label style="margin-top:0">Volume<input id="vol" type="range" min="0" max="1" step="0.01" value="0.8"></label>
  <div class="row"><button id="stop" class="off">Esci</button></div>
 </div>
</div>
</main>
<script>
const $=id=>document.getElementById(id);
const mu=new Float32Array(256);for(let u=0;u<256;u++){const v=~u&255,s=v&128,e=(v>>4)&7,m=v&15;let x=(((m<<3)+0x84)<<e)-0x84;mu[u]=(s?-x:x)/32768}
const MODES=['Cw','Lsb','Usb','Am','Nfm','Wfm'],STEPS=[100,500,1000,5000,6250,8330,9000,10000,12500,20000,25000,50000,100000,200000];
let ws,ctx,gain,rate=8000,next=0,lock,wanted=false,retry,S={},WC={center:0,rate:2048000},nf=null;
$('code').value=localStorage.getItem('sdrcrew-code')||'';
for(const m of MODES){const b=document.createElement('button');b.className='sec';b.textContent=m.toUpperCase();b.dataset.m=m;b.onclick=()=>send({cmd:'mode',s:m});$('modes').appendChild(b)}
for(const s of STEPS){const o=document.createElement('option');o.value=s;o.textContent=(s/1000).toString();$('step').appendChild(o)}
function send(o){if(ws&&ws.readyState===1)ws.send(JSON.stringify(o))}
function note(t){$('st').textContent=t}
function show(){
  if(!S.radio){$('freq').innerHTML='<small>Apri la scheda Spettro sul PC</small>';return}
  const mhz=(S.hz/1e6).toFixed(6);$('freq').innerHTML=mhz.slice(0,-3)+'<small>'+mhz.slice(-3)+' MHz</small>';
  $('mode').textContent=(S.mode||'').toUpperCase();$('sm').textContent=S.s||'';$('snr').textContent=S.snr||'';
  for(const b of $('modes').children)b.className=b.dataset.m===S.mode?'on':'sec';
  if(document.activeElement!==$('step'))$('step').value=S.step;
  setv('sq',S.squelch,v=>v?Math.round(v*0.3)+' dB':'off');
  setv('bw',S.bws,v=>fmt(Math.round(100*Math.pow(2500,v/1000)/50)*50));
  $('smw').hidden=!S.smok;
  if(S.smodes&&$('smode').length!==S.smodes.length){$('smode').textContent='';S.smodes.forEach((t,i)=>{const o=document.createElement('option');o.value=i;o.textContent=t;$('smode').appendChild(o)})}
  if(document.activeElement!==$('smode'))$('smode').value=S.sm;
  $('offset').checked=!!S.offset;$('rtlagc').checked=!!S.rtlagc;
  $('agc').checked=!!S.agc;
  $('gain').max=S.gm||28;$('gain').disabled=!!S.agc;setv('gain',S.gi,()=>S.agc?'auto':S.gl);
  setv('nb',S.nb,lv);setv('dnr',S.dnr,lv);setv('ai',S.ai,lv);$('aiw').hidden=!S.aiok;
  $('notch').checked=!!S.notch;setv('nhz',S.nhz,v=>v+' Hz');
  $('rdsrow').hidden=!(S.rds||S.rdst);$('rds').textContent=(S.rds||'').trim();$('rdst').textContent=(S.rdst||'').trim();
  $('pwr').textContent=S.running?'Ferma ricezione':'Avvia ricezione';
  $('wfhint').style.display=S.running?'none':'flex';
  // the step buttons say what they do with the chosen step: -10 steps, -1 step, +1 step, +10 steps
  const st=S.step||1000;
  document.querySelectorAll('[data-n]').forEach(b=>{const k=+b.dataset.n;b.textContent=(k<0?'−':'+')+fmt(Math.abs(k)*st)});
  vfo();
}
/* two receivers: SDR (spectrum tab) and DMR (digital voice tab); the page starts on the one that is running */
let view=null,D={};
function pick(v){view=v;try{localStorage.setItem('sdrcrew-view',v)}catch(e){}
  $('sdrv').hidden=v!=='sdr';$('dvv').hidden=v!=='dv';
  for(const b of $('src').children)b.className=b.dataset.v===v?'on':'sec'}
function autoview(){
  if(view!==null||(S.running===undefined&&D.running===undefined))return;
  let v=null;try{v=localStorage.getItem('sdrcrew-view')}catch(e){}
  if(D.running&&!S.running)v='dv';else if(S.running&&!D.running)v='sdr';
  pick(v||'sdr')}
function showDv(){
  if(!D.ready){$('dfreq').innerHTML='<small>Premi «Avvia ricezione»: apro la scheda DMR sul PC</small>';$('dpwr').textContent='Avvia ricezione';return}
  const mhz=(D.hz/1e6).toFixed(6);$('dfreq').innerHTML=mhz.slice(0,-3)+'<small>'+mhz.slice(-3)+' MHz</small>';
  $('dst').textContent=D.running?'in ascolto':'ferma';
  $('dpwr').textContent=D.running?'Ferma ricezione':'Avvia ricezione';
  $('dev').textContent=D.ev||'';$('devt').textContent=D.evt||'';
  const box=$('dcalls');box.textContent='';
  for(const c of D.calls||[]){const r=document.createElement('div');r.className='call'+(c.live?' live':'');
    const a=document.createElement('b');a.textContent=c.who||('ID '+c.id);const m=document.createElement('i');m.textContent=c.t+' · '+(c.tg?'TG '+c.tg+' · ':'')+c.d;
    r.appendChild(a);r.appendChild(m);box.appendChild(r)}
  $('dagc').checked=!!D.agc;$('dgain').max=D.gm||28;$('dgain').disabled=!!D.agc;
  if(!held.dgain)$('dgain').value=D.gi;$('dgv').textContent=D.agc?'auto':D.gl;
}
/* a slider follows the PC's value unless the finger is on it; its label is shown next to the name */
const held={};
function lv(v){return v?String(v):'off'}
function setv(id,v,f){const e=$(id);if(v===undefined)return;if(!held[id])e.value=v;$(({sq:'sqv',bw:'bwv',gain:'gv',nb:'nbv',dnr:'dnrv',ai:'aiv',nhz:'nhzv'})[id]).textContent=f(+e.value)}
function fmt(hz){return hz>=1e6?(+(hz/1e6).toFixed(4))+' MHz':hz>=1000?(+(hz/1000).toFixed(3))+' kHz':hz+' Hz'}
function vfo(){
  if(!S.hz||!WC.rate)return;const x=(S.hz-WC.center)/WC.rate+0.5;
  $('vfo').style.display=(x<0||x>1)?'none':'block';$('vfo').style.left=(x*100)+'%';
  $('span').textContent=(WC.rate/1e6).toFixed(2)+' MHz';
}
function pal(t){t=Math.max(0,Math.min(1,t));let r,g,b;
  if(t<.25){r=0;g=0;b=Math.round(255*t/.25*0.7)}else if(t<.5){const u=(t-.25)/.25;r=0;g=Math.round(255*u);b=180+Math.round(75*u)}
  else if(t<.75){const u=(t-.5)/.25;r=Math.round(255*u);g=255;b=Math.round(255*(1-u))}else{const u=(t-.75)/.25;r=255;g=Math.round(255*(1-u));b=0}
  return [r,g,b]}
function row(d){
  const dv=new DataView(d.buffer,d.byteOffset);WC.center=Number(dv.getBigInt64(1,true));WC.rate=dv.getInt32(9,true);
  const n=d.length-13,c=$('wf'),g=c.getContext('2d');
  /* colour: the noise floor sits at a dark blue (not black), a signal 40 dB above it reaches yellow */
  const vals=Array.from(d.subarray(13)),sorted=vals.slice().sort((a,b)=>a-b),med=sorted[n>>1];
  nf=nf===null?med:nf*0.9+med*0.1;
  g.drawImage(c,0,1);const im=g.createImageData(n,1);
  for(let i=0;i<n;i++){const t=0.16+(vals[i]-nf)/115,p=pal(t);im.data[i*4]=p[0];im.data[i*4+1]=p[1];im.data[i*4+2]=p[2];im.data[i*4+3]=255}
  g.putImageData(im,0,0);vfo();
}
function start(){
  const code=$('code').value.trim().toUpperCase();if(!code)return;
  localStorage.setItem('sdrcrew-code',code);wanted=true;
  ctx=ctx||new (window.AudioContext||window.webkitAudioContext)();ctx.resume();
  gain=ctx.createGain();gain.gain.value=+$('vol').value;gain.connect(ctx.destination);
  $('login').hidden=true;$('live').hidden=false;connect(code);
  if(navigator.wakeLock)navigator.wakeLock.request('screen').then(l=>lock=l).catch(()=>{});
}
function connect(code){
  ws=new WebSocket((location.protocol==='https:'?'wss://':'ws://')+location.host+'/ws?code='+encodeURIComponent(code));
  ws.binaryType='arraybuffer';next=0;
  ws.onopen=()=>{ws._ok=true;note('collegato')};
  ws.onmessage=e=>{
    if(typeof e.data==='string'){const o=JSON.parse(e.data);if(o.rate)rate=o.rate;if(o.st){S=o.st;show();autoview()}if(o.dv){D=o.dv;showDv();autoview()}return}
    const b=new Uint8Array(e.data);if(b[0]===1){row(b);return}
    const f=new Float32Array(b.length-1);let pk=0;
    for(let i=1;i<b.length;i++){const v=mu[b[i]];f[i-1]=v;const a=Math.abs(v);if(a>pk)pk=a}
    $('lvl').style.width=Math.min(100,pk*140)+'%';
    const buf=ctx.createBuffer(1,f.length,rate);buf.copyToChannel(f,0);
    const src=ctx.createBufferSource();src.buffer=buf;src.connect(gain);
    const now=ctx.currentTime;
    if(next<now+0.02||next>now+1.2)next=now+0.25;
    src.start(next);next+=buf.duration;
  };
  ws.onclose=()=>{
    if(!wanted)return;
    if(!ws._ok){stop();note('codice errato, troppi tentativi o PC non raggiungibile');return}   // never retry a refused code: the PC locks out repeated failures
    note('connessione persa, riprovo…');
    retry=setTimeout(()=>connect(code),2000);
  };
}
function stop(){wanted=false;clearTimeout(retry);if(ws)ws.close();if(lock)lock.release();$('live').hidden=true;$('login').hidden=false;note('—')}
$('go').onclick=start;$('stop').onclick=stop;$('code').onkeydown=e=>{if(e.key==='Enter')start()};
$('vol').oninput=()=>{if(gain)gain.gain.value=+$('vol').value};
for(const [id,cmd] of [['sq','squelch'],['bw','bw'],['gain','gain'],['nb','nb'],['dnr','dnr'],['ai','ai'],['nhz','nhz']]){
  const e=$(id);
  e.addEventListener('pointerdown',()=>held[id]=true);
  const rel=()=>{held[id]=false};e.addEventListener('pointerup',rel);e.addEventListener('pointercancel',rel);
  e.oninput=()=>{held[id]=true;show()};
  e.onchange=()=>{send({cmd,v:+e.value});setTimeout(rel,600)};
}
for(const b of $('src').children)b.onclick=()=>pick(b.dataset.v);
document.querySelectorAll('[data-d]').forEach(b=>b.onclick=()=>send({cmd:'dvnudge',v:+b.dataset.d}));
$('dpwr').onclick=()=>send({cmd:D.running?'dvstop':'dvstart'});
function dgo(){const v=parseFloat($('dfin').value.replace(',','.').trim());if(!(v>0))return;send({cmd:'dvtune',v:Math.round(v*(v<1000?1e6:1))});$('dfin').value=''}
$('dgo').onclick=dgo;$('dfin').onkeydown=e=>{if(e.key==='Enter')dgo()};
$('dagc').onchange=()=>send({cmd:'dvagc',v:$('dagc').checked?1:0});
{const e=$('dgain');e.addEventListener('pointerdown',()=>held.dgain=true);const rel=()=>{held.dgain=false};e.addEventListener('pointerup',rel);e.addEventListener('pointercancel',rel);
 e.oninput=()=>{held.dgain=true;$('dgv').textContent=e.value};e.onchange=()=>{send({cmd:'dvgain',v:+e.value});setTimeout(rel,600)}}
$('agc').onchange=()=>send({cmd:'agc',v:$('agc').checked?1:0});
$('smode').onchange=()=>send({cmd:'smode',v:+$('smode').value});
$('offset').onchange=()=>send({cmd:'offset',v:$('offset').checked?1:0});
$('rtlagc').onchange=()=>send({cmd:'rtlagc',v:$('rtlagc').checked?1:0});
$('notch').onchange=()=>send({cmd:'notch',v:$('notch').checked?1:0});
$('step').onchange=()=>send({cmd:'step',v:+$('step').value});
$('pwr').onclick=()=>send({cmd:S.running?'stop':'start'});
document.querySelectorAll('[data-n]').forEach(b=>b.onclick=()=>send({cmd:'nudge',v:(+b.dataset.n)*(S.step||1000)}));
function go(){const t=$('fin').value.replace(',','.').trim();const v=parseFloat(t);if(!(v>0))return;send({cmd:'tune',v:Math.round(v*(v<1000?1e6:1))});$('fin').value=''}
$('fgo').onclick=go;$('fin').onkeydown=e=>{if(e.key==='Enter')go()};
$('wfw').onclick=e=>{
  const r=$('wfw').getBoundingClientRect(),x=(e.clientX-r.left)/r.width;
  let hz=WC.center+(x-0.5)*WC.rate;const st=S.step||1000;hz=Math.round(hz/st)*st;send({cmd:'tune',v:hz});
};
</script></body></html>
""";
    }
}
