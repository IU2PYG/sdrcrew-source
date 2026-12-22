namespace SDRCrew.Desktop.Infrastructure
{
    // The page a phone opens (served at "/" by RemoteListen). Self-contained: no external scripts or fonts.
    // WebSocket frames from the PC: text JSON ({"rate":N} audio rate, {"st":{...}} receiver status, {"dv":{...}} DMR status) and binary frames whose
    // first byte is the type: 0 = 20 ms of mu-law mono audio, 1 = waterfall row [centre Hz int64][rate int32][512 bins].
    // The phone sends text JSON commands ({"cmd":"tune","v":14074000}, "nudge", "mode" with "s", "step", "squelch", "start", "stop",
    // "bw" 0-1000 on the log bandwidth slider, "agc" 0/1, "gain" index, "nb" / "dnr" / "ai" 0-10, "notch" 0/1, "nhz"; "dv..." for the DMR tab).
    // "watch" (a module id, "dec" or "") picks the list sent once a second ({"mod":{...}} / {"dec":{...}}); "mstart"/"mstop"/"mpause"/"mresume"/"mact"/"mtune"/"mscan"
    // drive the other receivers, "decmode"/"decdig"/"dectext"/"decclear" the decoders. SSTV pictures come over HTTP from /sstv.
    // Everything else (memories, band list, signal seek, memory scan, zoom, audio recording, language) lives in the page.
    internal static class RemoteListenPage
    {
        public const string Html = """
<!doctype html>
<html lang="it"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<meta name="theme-color" content="#0b1118">
<meta name="apple-mobile-web-app-capable" content="yes"><meta name="mobile-web-app-capable" content="yes">
<title>SDRCrew</title>
<style>
:root{--bg:#0b1118;--bg2:#101a24;--fg:#e8eef4;--mut:#8697a8;--acc:#27d3a0;--acc2:#1a9d78;--card:#141f2b;--card2:#1a2837;--bad:#e0605a;--line:#243344;--warn:#f0b429;color-scheme:dark}
@media (prefers-color-scheme:light){:root{--bg:#eef2f6;--bg2:#e2e9f0;--fg:#14202b;--mut:#5b6b7a;--card:#fff;--card2:#f1f5f9;--line:#d5dce3;--acc:#0f9d73;--acc2:#0b7a59;color-scheme:light}}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
html,body{margin:0}[hidden]{display:none!important}
body{min-height:100vh;background:radial-gradient(1200px 500px at 50% -120px,var(--bg2),var(--bg));color:var(--fg);font:16px/1.35 system-ui,-apple-system,"Segoe UI",sans-serif;padding-bottom:calc(76px + env(safe-area-inset-bottom))}
header{position:sticky;top:0;z-index:5;display:flex;align-items:center;gap:10px;padding:6px 12px;padding-top:calc(6px + env(safe-area-inset-top));background:var(--bg);background:color-mix(in srgb,var(--bg) 88%,transparent);backdrop-filter:blur(10px);border-bottom:1px solid var(--line)}
header h1{font-size:18px;margin:0;letter-spacing:.3px;flex:1}header h1 b{color:var(--acc)}
.dot{width:10px;height:10px;border-radius:50%;background:var(--mut)}.dot.ok{background:var(--acc);box-shadow:0 0 8px var(--acc)}.dot.bad{background:var(--bad)}
#st{color:var(--mut);font-size:13px;max-width:46vw;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
main{max-width:560px;margin:0 auto;padding:8px 8px 4px}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:10px;margin-bottom:8px}
.card h2{margin:0 0 10px;font-size:13px;font-weight:600;letter-spacing:.8px;text-transform:uppercase;color:var(--mut)}
input,select{width:100%;padding:12px;font-size:17px;border-radius:12px;border:1px solid var(--line);background:var(--card2);color:var(--fg);min-width:0}
input[type=range]{padding:0;height:34px;border:0;background:transparent;accent-color:var(--acc)}
input[type=checkbox]{width:22px;height:22px;accent-color:var(--acc)}
#code{font-size:26px;letter-spacing:4px;text-transform:uppercase;text-align:center;padding:16px}
button{padding:13px 8px;font-size:16px;font-weight:500;border:0;border-radius:12px;background:var(--acc);color:#06241b;min-width:0;cursor:pointer;transition:transform .08s,background .15s}
button:active{transform:scale(.96)}
button.sec{background:var(--card2);color:var(--fg);border:1px solid var(--line)}button.on{background:var(--acc);color:#06241b;border-color:var(--acc)}
button.off{background:var(--bad);color:#fff}button.big{width:100%;padding:16px;font-size:18px;margin-top:14px}
button:disabled{opacity:.45}
.row button,.grid4 button,.grid6 button{white-space:nowrap;overflow:hidden;text-overflow:ellipsis;font-size:15px}.grid4{display:grid;grid-template-columns:repeat(4,1fr);gap:6px;margin-top:8px}.grid4 button{padding:10px 2px;font-size:14px}.grid6{display:grid;grid-template-columns:repeat(6,1fr);gap:5px;margin-top:8px}.grid6 button{padding:9px 0;font-size:13px;border-radius:10px}button.mini{padding:4px 10px;font-size:15px;border-radius:9px}.dvbox{margin-top:8px;padding:8px 10px;background:var(--card2);border-radius:10px;font-size:14px}.dvbox b{display:block;margin-bottom:6px;font-weight:600}.dvbox label{margin-top:0;font-size:13px}.audio{padding:8px 10px}.audio .lvl{margin-top:6px}.row{display:flex;gap:8px;margin-top:8px}.row>*{flex:1}.row>.fix{flex:0 0 auto}
.meta{display:flex;justify-content:space-between;gap:8px;color:var(--mut);font-size:14px;margin-top:6px;align-items:center}
.seg{display:flex;background:var(--card2);border:1px solid var(--line);border-radius:12px;padding:3px;margin-bottom:8px}
.seg button{flex:1;background:transparent;color:var(--mut);border:0;padding:7px}.seg button.on{background:var(--acc);color:#06241b}
/* big frequency, digit by digit: tap the upper half of a digit to go up, the lower half to go down */
.freq{display:flex;justify-content:center;align-items:baseline;font-variant-numeric:tabular-nums;font-size:clamp(26px,8.8vw,42px);font-weight:600;letter-spacing:0;user-select:none;-webkit-user-select:none;touch-action:manipulation;padding:2px 0}
.freq .d{position:relative;padding:0 .02em;border-radius:6px;cursor:pointer}.freq .d.z{color:var(--line)}
.freq .d:active{background:var(--card2)}
.freq .d::before,.freq .d::after{position:absolute;left:0;right:0;text-align:center;font-size:11px;line-height:1;color:var(--acc);opacity:0}
.freq .d::before{content:"▲";top:-9px}.freq .d::after{content:"▼";bottom:-9px}
.freq .d.up::before,.freq .d.dn::after{opacity:1}
.freq .sep{color:var(--mut);padding:0 .01em;font-weight:400}.freq small{font-size:15px;color:var(--mut);font-weight:400;margin-left:8px;align-self:center}
.freqhint{text-align:center;color:var(--mut);font-size:12px;margin-top:6px}
.chips{display:flex;gap:6px;overflow-x:auto;padding:2px 0 4px;scrollbar-width:none;margin-top:8px}.chips::-webkit-scrollbar{display:none}
.chips button{flex:0 0 auto;padding:9px 14px;font-size:14px;border-radius:999px}
/* S-meter */
.sm{position:relative;height:18px;border-radius:9px;background:var(--card2);border:1px solid var(--line);overflow:hidden;margin-top:8px}.sm b{position:absolute;right:8px;top:0;line-height:16px;font-size:12px;font-weight:600;color:var(--fg);text-shadow:0 0 3px var(--bg)}
.sm i{position:absolute;left:0;top:0;bottom:0;width:0;background:linear-gradient(90deg,var(--acc2),var(--acc) 60%,var(--warn) 78%,var(--bad));border-radius:8px;transition:width .12s}
.sm u{position:absolute;top:0;bottom:0;width:2px;background:#fff;opacity:.8;left:0;transition:left .12s}
.smt{display:flex;justify-content:space-between;color:var(--mut);font-size:10px;margin-top:3px;padding:0 1px}
.led{display:inline-flex;align-items:center;gap:6px}.led:before{content:"";width:9px;height:9px;border-radius:50%;background:var(--line)}.led.on:before{background:var(--acc);box-shadow:0 0 8px var(--acc)}
.big2{font-size:18px;font-weight:600;color:var(--fg)}
/* spectrum */
#specw{position:relative;border-radius:12px;overflow:hidden;background:#000;touch-action:pan-y;cursor:crosshair}
#specw canvas{display:block;width:100%}#sp{height:64px;border-bottom:1px solid #1e2b38}#wf{height:104px}#specw{margin-top:8px}
#pb{position:absolute;top:0;bottom:0;background:rgba(255,255,255,.13);border-left:1px solid rgba(255,255,255,.35);border-right:1px solid rgba(255,255,255,.35);pointer-events:none}
#vfo{position:absolute;top:0;bottom:0;width:2px;background:#ff5252;opacity:.95;pointer-events:none;margin-left:-1px}
#wfhint{position:absolute;inset:0;display:none;align-items:center;justify-content:center;text-align:center;padding:10px;color:#9fb0c3;font-size:14px;pointer-events:none;background:rgba(0,0,0,.45)}
.axis{display:flex;justify-content:space-between;align-items:center;gap:4px;color:var(--mut);font-size:11px;margin-top:4px}
.zoom{display:flex;gap:6px}.zoom button{padding:3px 8px;font-size:12px;border-radius:7px}
.lab{display:flex;justify-content:space-between;gap:8px}.lab b{color:var(--fg);font-weight:600;white-space:nowrap}
label{display:block;margin-top:14px;color:var(--mut);font-size:14px}label.chk{display:flex;align-items:center;gap:10px;color:var(--fg)}
details{margin-top:14px;border-top:1px solid var(--line);padding-top:10px}summary{cursor:pointer;color:var(--mut);padding:6px 0}
.rds{display:flex;justify-content:space-between;gap:8px;margin-top:8px;padding:6px 10px;background:var(--card2);border-radius:10px;font-size:14px}.rds b{color:var(--acc)}
.mem{display:flex;align-items:center;gap:10px;padding:10px 0;border-top:1px solid var(--line)}.mem:first-child{border-top:0}
.mem .nm{flex:1;min-width:0}.mem .nm b{display:block;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.mem .nm span{color:var(--mut);font-size:13px}
.mem button{padding:9px 12px;font-size:14px;flex:0 0 auto}.mem.cur .nm b{color:var(--acc)}
.call{display:flex;justify-content:space-between;gap:10px;padding:10px 0;border-top:1px solid var(--line);font-size:15px;align-items:center}.call:first-child{border-top:0}
.call .w{min-width:0}.call .w b{display:block;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.call .w span{color:var(--mut);font-size:13px}
.call.live b{color:var(--acc)}.call.live:before{content:"";width:10px;height:10px;border-radius:50%;background:var(--acc);animation:pulse 1s infinite;flex:none}
@keyframes pulse{0%{box-shadow:0 0 0 0 rgba(39,211,160,.7)}100%{box-shadow:0 0 0 10px rgba(39,211,160,0)}}
.tg{background:var(--card2);border:1px solid var(--line);border-radius:999px;padding:3px 10px;font-size:13px;color:var(--mut);white-space:nowrap}
.ev{display:flex;justify-content:space-between;gap:8px;font-size:15px}.ev b{overflow:hidden;text-overflow:ellipsis}.ev span{color:var(--mut);white-space:nowrap}
nav{position:fixed;left:0;right:0;bottom:0;z-index:6;display:flex;gap:4px;padding:6px 10px calc(6px + env(safe-area-inset-bottom));background:var(--bg);background:color-mix(in srgb,var(--bg) 92%,transparent);backdrop-filter:blur(12px);border-top:1px solid var(--line)}
nav button{flex:1;min-width:0;background:transparent;color:var(--mut);display:flex;flex-direction:column;align-items:center;gap:2px;font-size:12px;padding:8px 4px;border-radius:12px}
nav button svg{width:24px;height:24px;stroke:currentColor;fill:none;stroke-width:1.8;stroke-linecap:round;stroke-linejoin:round}
nav button.on{color:var(--acc);background:var(--card2)}
#toast{position:fixed;left:50%;bottom:calc(90px + env(safe-area-inset-bottom));transform:translateX(-50%) translateY(20px);background:var(--card2);border:1px solid var(--line);color:var(--fg);padding:10px 16px;border-radius:999px;opacity:0;pointer-events:none;transition:.25s;z-index:9;font-size:14px;max-width:90vw;text-align:center}
#toast.show{opacity:1;transform:translateX(-50%) translateY(0)}
.rec{animation:blink 1s infinite}@keyframes blink{50%{opacity:.55}}
.lvl{height:5px;border-radius:3px;background:var(--card2);overflow:hidden;margin-top:8px}.lvl i{display:block;height:100%;width:0;background:var(--acc);transition:width .08s}
.hint{color:var(--mut);font-size:13px;margin-top:8px}
.tiles{display:grid;grid-template-columns:repeat(3,1fr);gap:8px}.tiles button{position:relative;display:flex;flex-direction:column;align-items:center;gap:4px;padding:14px 4px;font-size:13px;background:var(--card);color:var(--fg);border:1px solid var(--line)}
.tiles button i{font-style:normal;font-size:28px;line-height:1.1}.tiles button.run{border-color:var(--acc)}.tiles button.run:after{content:"";position:absolute;top:8px;right:8px;width:9px;height:9px;border-radius:50%;background:var(--acc);box-shadow:0 0 8px var(--acc)}
.mhead{display:flex;align-items:center;gap:10px}.mhead button{flex:0 0 auto;padding:9px 14px}.mhead b{flex:1;font-size:18px;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
#radar{display:block;width:100%;background:#06101a;border-radius:12px;margin-top:8px}
.it{display:flex;align-items:center;gap:10px;padding:9px 0;border-top:1px solid var(--line)}.it:first-child{border-top:0}.it .w{flex:1;min-width:0;overflow-wrap:anywhere}.it .w b{display:block;font-size:15px}.it .w span{color:var(--mut);font-size:13px}
.it .r{color:var(--mut);font-size:12px;text-align:right;white-space:nowrap}.it.on b{color:var(--acc)}.it button{flex:0 0 auto;padding:9px 13px}
.out{white-space:pre-wrap;overflow-wrap:anywhere;font:13px/1.4 ui-monospace,Consolas,monospace;background:var(--card2);border-radius:10px;padding:8px;max-height:46vh;overflow:auto;margin-top:8px;min-height:80px}
.gal{display:grid;grid-template-columns:repeat(2,1fr);gap:8px;margin-top:8px}.gal a{color:var(--mut);font-size:12px;text-decoration:none}.gal img{width:100%;border-radius:10px;display:block;background:#000}
.devw{margin-top:8px}.devw .hint{margin-top:2px;font-size:12px}
.prog{height:6px;border-radius:3px;background:var(--card2);overflow:hidden;margin-top:8px}.prog i{display:block;height:100%;background:var(--acc)}
</style></head><body>
<header><span class="dot" id="dot"></span><h1>SDR<b>Crew</b></h1><span id="st">—</span></header>
<main>
<div class="card" id="login">
 <h2 id="t_login">Ascolto dalla stazione</h2>
 <input id="code" maxlength="8" placeholder="CODE" autocomplete="off" autocapitalize="characters">
 <button class="big" id="go">Ascolta</button>
 <label><select id="lang0"></select></label>
</div>

<div id="live" hidden>
 <div class="seg" id="src"><button data-v="sdr">SDR</button><button data-v="dv">DMR</button></div>

 <!-- ===== Listen ===== -->
 <section id="tab_listen">
  <div id="sdrv">
   <div class="card">
    <div class="freq" id="freq"></div>
    <div class="meta"><span class="big2" id="mode">—</span><span class="led" id="sql"></span><span id="snr"></span><button class="sec mini" id="kbd">⌨</button></div>
    <div class="row" id="krow" hidden><input id="fin" inputmode="decimal" placeholder="MHz, 145.500"><button id="fgo" class="fix" style="width:80px">Vai</button></div>
    <div class="sm"><i id="sbar"></i><u id="speak"></u><b id="sm">—</b></div>
    <div class="rds" id="rdsrow" hidden><b id="rds"></b><span id="rdst"></span></div>
    <div class="grid6" id="modes"></div>
    <div class="grid4"><button class="sec" id="seekd">◀</button><button class="sec" data-n="-1">−</button><button class="sec" data-n="1">+</button><button class="sec" id="seeku">▶</button></div>
    <div id="specw"><canvas id="sp" width="512" height="96"></canvas><canvas id="wf" width="512" height="150"></canvas><div id="pb"></div><div id="vfo"></div><div id="wfhint"></div></div>
    <div class="axis"><span id="ax0"></span><span id="ax1"></span><span id="ax2"></span><span class="zoom" id="zoom"></span></div>
    <div class="devw" id="devsdr" hidden><select data-dev="sdr"></select><div class="hint"></div></div>
    <div class="row"><button id="pwr" class="sec">Avvia ricezione</button><button id="dvtog" class="sec">Voce digitale</button></div>
    <div class="dvbox" id="dvbox" hidden><b id="dvst"></b><label class="chk"><input id="adv" type="checkbox"><span id="l_adv">Ascolta anche l’audio analogico</span></label></div>
   </div>
  </div>

  <div id="dvv" hidden>
   <div class="card">
    <div class="freq" id="dfreq"></div>
    <div class="meta"><span class="led" id="dled"></span><span id="dst"></span></div>
    <div class="row"><button class="sec" data-d="-25000">−25</button><button class="sec" data-d="-12500">−12,5</button><button class="sec" data-d="12500">+12,5</button><button class="sec" data-d="25000">+25</button></div>
    <div class="row"><input id="dfin" inputmode="decimal" placeholder="MHz, 438.500"><button id="dgo" class="fix" style="width:90px">Vai</button></div>
    <div class="devw" id="devdv" hidden><select data-dev="dv"></select><div class="hint"></div></div>
    <div class="row"><button id="dpwr" class="sec">Avvia ricezione</button></div>
    <div class="hint" id="dnote"></div>
   </div>
   <div class="card">
    <div class="ev"><b id="dev"></b><span id="devt"></span></div>
    <div id="dcalls"></div>
   </div>
  </div>

 </section>

 <!-- ===== Decoders ===== -->
 <section id="tab_dec" hidden>
  <div class="card">
   <div class="seg" id="dmode"><button data-m="dig">FT8 / JS8</button><button data-m="text">CW · RTTY</button><button data-m="sstv">SSTV</button></div>
   <div class="meta" style="margin-top:0"><span class="big2" id="decf"></span><button class="sec" id="decpwr" style="padding:8px 14px"></button></div>
   <div class="row" id="digw"><select id="digsel"></select></div>
   <div class="row" id="txtw" hidden><select id="txtsel"></select><button class="sec fix" id="decclr" style="width:56px">⌫</button></div>
   <div class="devw" id="devdec" hidden><select data-dev="sdr"></select><div class="hint"></div></div>
   <div class="chips" id="dbands"></div>
   <div class="row"><button id="dectog"></button></div>
   <div class="hint" id="decst"></div>
  </div>
  <div class="card"><div id="declist"></div><div class="out" id="out1" hidden></div><div class="out" id="out2" hidden></div><div class="prog" id="prog" hidden><i></i></div><div class="gal" id="gal"></div><div class="hint" id="decempty"></div></div>
 </section>

 <!-- ===== Other receivers ===== -->
 <section id="tab_mods" hidden>
  <div id="mgrid"><div class="tiles" id="tiles"></div><div class="hint" id="modnote"></div></div>
  <div id="mone" hidden>
   <div class="card">
    <div class="mhead"><button class="sec" id="mback">‹</button><b id="mtitle"></b><button id="mpwr"></button></div>
    <div class="hint" id="mstat"></div>
    <div class="devw" id="devmod" hidden><select data-dev="mod"></select><div class="hint"></div></div>
    <div class="row" id="scanrow" hidden><button class="sec" id="spause"></button><button class="sec" id="sresume"></button></div>
    <div id="tetw" hidden><div class="row"><input id="tfin" inputmode="decimal"><button id="tgo" class="fix" style="width:80px"></button></div><div class="row"><button class="sec" id="tsc"></button></div></div>
    <input id="mfind" style="margin-top:8px">
    <canvas id="radar" width="512" height="400" hidden></canvas>
   </div>
   <div class="card"><div id="mrows"></div></div>
  </div>
 </section>

  <div class="card audio">
   <div class="row" style="margin-top:0"><button class="sec fix" id="mute" style="flex:0 0 48px">🔊</button><input id="vol" type="range" min="0" max="1" step="0.01" value="0.8"><button class="sec fix" id="rec" style="flex:0 0 48px">⏺</button></div>
   <div class="lvl"><i id="lvl"></i></div>
  </div>

 <!-- ===== Memories ===== -->
 <section id="tab_mem" hidden>
  <div class="card" id="bandsc"><h2 id="t_bands">Bande</h2><div class="chips" id="bands" style="flex-wrap:wrap;overflow:visible"></div></div>
  <div class="card">
   <h2 id="t_mem">Le mie memorie</h2>
   <div class="row" style="margin-top:0"><input id="mname" placeholder="Nome" maxlength="24"><button id="msave" class="fix" style="width:110px">Salva</button></div>
   <div class="hint" id="mhint"></div>
   <div id="mlist"></div>
   <div class="row"><button class="sec" id="mscan">Scansiona memorie</button></div>
   <div class="hint" id="scanhint"></div>
  </div>
 </section>

 <!-- ===== Settings ===== -->
 <section id="tab_set" hidden>
  <div id="sdrset">
   <div class="card">
    <h2 id="t_rx">Ricevitore</h2>
    <label><span id="l_step">Passo (kHz)</span><select id="step"></select></label>
    <label><span class="lab"><span id="l_bw">Larghezza di banda</span><b id="bwv"></b></span><input id="bw" type="range" min="0" max="1000" step="1" value="500"></label>
    <label><span class="lab"><span id="l_sq">Squelch</span><b id="sqv"></b></span><input id="sq" type="range" min="0" max="100" step="1" value="0"></label>
    <label class="chk"><input id="agc" type="checkbox"><span id="l_agc">Guadagno automatico (AGC del sintonizzatore)</span></label>
    <label><span class="lab"><span id="l_gain">Guadagno RF</span><b id="gv"></b></span><input id="gain" type="range" min="0" max="28" step="1" value="0"></label>
   </div>
   <div class="card">
    <h2 id="t_filt">Filtri</h2>
    <label style="margin-top:0"><span class="lab"><span id="l_nb">Noise blanker (disturbi a impulsi)</span><b id="nbv"></b></span><input id="nb" type="range" min="0" max="10" step="1" value="0"></label>
    <label><span class="lab"><span id="l_dnr">DNR (riduzione del rumore)</span><b id="dnrv"></b></span><input id="dnr" type="range" min="0" max="10" step="1" value="0"></label>
    <label id="aiw"><span class="lab"><span id="l_ai">AI (antirumore neurale, non per la FM broadcast)</span><b id="aiv"></b></span><input id="ai" type="range" min="0" max="10" step="1" value="0"></label>
    <label class="chk"><input id="notch" type="checkbox"><span id="l_notch">Notch (toglie un fischio)</span></label>
    <label><span class="lab"><span id="l_nhz">Frequenza del notch</span><b id="nhzv"></b></span><input id="nhz" type="range" min="100" max="3000" step="10" value="1000"></label>
    <details id="more"><summary id="l_dongle">Chiavetta</summary>
     <div id="smw"><label><span id="l_smode">Modo di campionamento</span><select id="smode"></select></label>
     <label class="chk"><input id="offset" type="checkbox"><span id="l_offset">Offset tuning</span></label>
     <label class="chk"><input id="rtlagc" type="checkbox"><span id="l_rtlagc">AGC del chip RTL</span></label></div>
    </details>
   </div>
  </div>
  <div id="dvset" hidden>
   <div class="card">
    <h2 id="t_dgain">Guadagno</h2>
    <label class="chk" style="margin-top:0"><input id="dagc" type="checkbox"><span id="l_dagc">Guadagno automatico</span></label>
    <label><span class="lab"><span id="l_dgain">Guadagno RF</span><b id="dgv"></b></span><input id="dgain" type="range" min="0" max="28" step="1" value="0"></label>
    <div class="hint" id="dgnote"></div>
   </div>
  </div>
  <div class="card">
   <h2 id="t_app">App</h2>
   <label style="margin-top:0"><span id="l_lang">Lingua</span><select id="lang"></select></label>
   <div class="row"><button id="stop" class="off">Esci</button></div>
  </div>
 </section>
</div>
</main>
<nav id="nav" hidden>
 <button data-t="listen" class="on"><svg viewBox="0 0 24 24"><path d="M3 12a9 9 0 0 1 18 0"/><path d="M6 12a6 6 0 0 1 12 0"/><circle cx="12" cy="12" r="1.5"/><path d="M12 14v7"/></svg><span id="n_listen">Ascolto</span></button>
 <button data-t="dec"><svg viewBox="0 0 24 24"><path d="M4 6h16M4 12h10M4 18h13"/></svg><span id="n_dec">Decodifica</span></button>
 <button data-t="mods"><svg viewBox="0 0 24 24"><path d="M4 4h7v7H4zM13 4h7v7h-7zM4 13h7v7H4zM13 13h7v7h-7z"/></svg><span id="n_mods">Altro</span></button>
 <button data-t="mem"><svg viewBox="0 0 24 24"><path d="M6 3h12v18l-6-4-6 4z"/></svg><span id="n_mem">Memorie</span></button>
 <button data-t="set"><svg viewBox="0 0 24 24"><path d="M4 7h10M18 7h2M4 17h2M10 17h10"/><circle cx="16" cy="7" r="2"/><circle cx="8" cy="17" r="2"/></svg><span id="n_set">Regolazioni</span></button>
</nav>
<div id="toast"></div>
<script>
const $=id=>document.getElementById(id);
/* ---------------------------------------------------------------- languages */
const T={
it:{t_login:'Ascolto dalla stazione',dvTog:'Voce digitale',l_adv:'Ascolta anche l’audio analogico',go:'Ascolta',n_listen:'Ascolto',n_mem:'Memorie',n_set:'Regolazioni',openSpec:'Apri la scheda Spettro sul PC',tapHint:'tocca o trascina per sintonizzare',stopped:'Ricezione ferma: premi «Avvia ricezione»',start:'Avvia ricezione',stopRx:'Ferma ricezione',gob:'Vai',
 t_audio:'Audio',t_bands:'Bande',t_mem:'Le mie memorie',mname:'Nome',msave:'Salva',mhint:'Salva la frequenza e il modo che stai ascoltando.',noMem:'Nessuna memoria salvata.',scan:'Scansiona memorie',scanStop:'Ferma scansione',scanHint:'La scansione si ferma quando lo squelch si apre. Imposta lo squelch in Regolazioni.',scanNeed:'Salva almeno due memorie',
 t_rx:'Ricevitore',l_step:'Passo (kHz)',l_bw:'Larghezza di banda',l_sq:'Squelch',l_agc:'Guadagno automatico (AGC del sintonizzatore)',l_gain:'Guadagno RF',t_filt:'Filtri',l_nb:'Noise blanker (disturbi a impulsi)',l_dnr:'DNR (riduzione del rumore)',l_ai:'AI (antirumore neurale, non per la FM broadcast)',l_notch:'Notch (toglie un fischio)',l_nhz:'Frequenza del notch',l_dongle:'Chiavetta',l_smode:'Modo di campionamento',l_offset:'Offset tuning',l_rtlagc:'AGC del chip RTL',
 t_dgain:'Guadagno',l_dagc:'Guadagno automatico',l_dgain:'Guadagno RF',dgnote:'Il guadagno si applica alla prossima partenza della ricezione.',t_app:'App',l_lang:'Lingua',exit:'Esci',
 off:'off',auto:'auto',conn:'collegato',lost:'connessione persa, riprovo…',badcode:'codice errato, troppi tentativi o PC non raggiungibile',
 dvOpen:'Premi «Avvia ricezione»: apro la scheda DMR sul PC',listening:'in ascolto',stoppedS:'ferma',waitTx:'In attesa di una trasmissione',dnote:'Cambiare frequenza con la ricezione attiva la riavvia (un paio di secondi).',
 freqHint:'tocca sopra/sotto una cifra per cambiarla',signal:'segnale',silence:'silenzio',seekNone:'Nessun segnale trovato in questo tratto',recStart:'Registrazione avviata',recSaved:'Registrazione salvata',saved:'Memoria salvata',
 bFm:'FM radio',bAir:'Aerei',bMar:'Marittimo VHF',bPmr:'PMR446',b2m:'Radioamatori 2 m',b70:'Radioamatori 70 cm',bCb:'CB 27 MHz',bApt:'Meteo APT 137',bRail:'Servizi 160 MHz'},
en:{t_login:'Listen to your station',dvTog:'Digital voice',l_adv:'Also listen to the analogue audio',go:'Listen',n_listen:'Listen',n_mem:'Memories',n_set:'Settings',openSpec:'Open the Spectrum tab on the PC',tapHint:'tap or drag to tune',stopped:'Receiver stopped: press “Start receiving”',start:'Start receiving',stopRx:'Stop receiving',gob:'Go',
 t_audio:'Audio',t_bands:'Bands',t_mem:'My memories',mname:'Name',msave:'Save',mhint:'Saves the frequency and mode you are listening to.',noMem:'No memories saved.',scan:'Scan memories',scanStop:'Stop scanning',scanHint:'Scanning stops when the squelch opens. Set the squelch in Settings.',scanNeed:'Save at least two memories',
 t_rx:'Receiver',l_step:'Step (kHz)',l_bw:'Bandwidth',l_sq:'Squelch',l_agc:'Automatic gain (tuner AGC)',l_gain:'RF gain',t_filt:'Filters',l_nb:'Noise blanker (impulse noise)',l_dnr:'DNR (noise reduction)',l_ai:'AI (neural noise reduction, not for FM broadcast)',l_notch:'Notch (removes a whistle)',l_nhz:'Notch frequency',l_dongle:'Dongle',l_smode:'Sampling mode',l_offset:'Offset tuning',l_rtlagc:'RTL chip AGC',
 t_dgain:'Gain',l_dagc:'Automatic gain',l_dgain:'RF gain',dgnote:'The gain applies the next time reception starts.',t_app:'App',l_lang:'Language',exit:'Quit',
 off:'off',auto:'auto',conn:'connected',lost:'connection lost, retrying…',badcode:'wrong code, too many attempts or PC unreachable',
 dvOpen:'Press “Start receiving”: I open the DMR tab on the PC',listening:'listening',stoppedS:'stopped',waitTx:'Waiting for a transmission',dnote:'Changing frequency while receiving restarts it (a couple of seconds).',
 freqHint:'tap above/below a digit to change it',signal:'signal',silence:'silence',seekNone:'No signal found in this stretch',recStart:'Recording started',recSaved:'Recording saved',saved:'Memory saved',
 bFm:'FM radio',bAir:'Aircraft',bMar:'Marine VHF',bPmr:'PMR446',b2m:'Ham 2 m',b70:'Ham 70 cm',bCb:'CB 27 MHz',bApt:'Weather APT 137',bRail:'Services 160 MHz'},
fr:{t_login:'Écoute depuis la station',dvTog:'Voix numérique',l_adv:'Écouter aussi l’audio analogique',go:'Écouter',n_listen:'Écoute',n_mem:'Mémoires',n_set:'Réglages',openSpec:'Ouvrez l’onglet Spectre sur le PC',tapHint:'touchez ou glissez pour accorder',stopped:'Réception arrêtée : appuyez sur « Démarrer »',start:'Démarrer la réception',stopRx:'Arrêter la réception',gob:'Aller',
 t_audio:'Audio',t_bands:'Bandes',t_mem:'Mes mémoires',mname:'Nom',msave:'Enregistrer',mhint:'Enregistre la fréquence et le mode écoutés.',noMem:'Aucune mémoire enregistrée.',scan:'Balayer les mémoires',scanStop:'Arrêter le balayage',scanHint:'Le balayage s’arrête quand le squelch s’ouvre. Réglez-le dans Réglages.',scanNeed:'Enregistrez au moins deux mémoires',
 t_rx:'Récepteur',l_step:'Pas (kHz)',l_bw:'Largeur de bande',l_sq:'Squelch',l_agc:'Gain automatique (AGC du tuner)',l_gain:'Gain RF',t_filt:'Filtres',l_nb:'Noise blanker (bruit impulsionnel)',l_dnr:'DNR (réduction du bruit)',l_ai:'IA (anti-bruit neuronal, pas pour la FM)',l_notch:'Notch (supprime un sifflement)',l_nhz:'Fréquence du notch',l_dongle:'Clé',l_smode:'Mode d’échantillonnage',l_offset:'Offset tuning',l_rtlagc:'AGC de la puce RTL',
 t_dgain:'Gain',l_dagc:'Gain automatique',l_dgain:'Gain RF',dgnote:'Le gain s’applique au prochain démarrage.',t_app:'Application',l_lang:'Langue',exit:'Quitter',
 off:'off',auto:'auto',conn:'connecté',lost:'connexion perdue, nouvel essai…',badcode:'code erroné, trop d’essais ou PC injoignable',
 dvOpen:'Appuyez sur « Démarrer » : j’ouvre l’onglet DMR sur le PC',listening:'à l’écoute',stoppedS:'arrêtée',waitTx:'En attente d’une émission',dnote:'Changer de fréquence pendant la réception la redémarre (quelques secondes).',
 freqHint:'touchez le haut/bas d’un chiffre pour le changer',signal:'signal',silence:'silence',seekNone:'Aucun signal sur ce tronçon',recStart:'Enregistrement démarré',recSaved:'Enregistrement sauvegardé',saved:'Mémoire enregistrée',
 bFm:'Radio FM',bAir:'Aviation',bMar:'Marine VHF',bPmr:'PMR446',b2m:'Radioamateur 2 m',b70:'Radioamateur 70 cm',bCb:'CB 27 MHz',bApt:'Météo APT 137',bRail:'Services 160 MHz'},
de:{t_login:'Von der Station hören',dvTog:'Digitale Sprache',l_adv:'Auch analoges Audio hören',go:'Hören',n_listen:'Hören',n_mem:'Speicher',n_set:'Einstellungen',openSpec:'Spektrum-Reiter am PC öffnen',tapHint:'tippen oder ziehen zum Abstimmen',stopped:'Empfang gestoppt: „Empfang starten“ drücken',start:'Empfang starten',stopRx:'Empfang stoppen',gob:'Los',
 t_audio:'Audio',t_bands:'Bänder',t_mem:'Meine Speicher',mname:'Name',msave:'Speichern',mhint:'Speichert Frequenz und Modus, die Sie hören.',noMem:'Keine Speicher gespeichert.',scan:'Speicher durchsuchen',scanStop:'Suchlauf stoppen',scanHint:'Der Suchlauf hält an, wenn die Rauschsperre öffnet. Einstellung unter Einstellungen.',scanNeed:'Mindestens zwei Speicher speichern',
 t_rx:'Empfänger',l_step:'Schritt (kHz)',l_bw:'Bandbreite',l_sq:'Rauschsperre',l_agc:'Automatische Verstärkung (Tuner-AGC)',l_gain:'HF-Verstärkung',t_filt:'Filter',l_nb:'Noise Blanker (Impulsstörungen)',l_dnr:'DNR (Rauschminderung)',l_ai:'KI (neuronale Rauschminderung, nicht für UKW)',l_notch:'Notch (entfernt einen Pfeifton)',l_nhz:'Notch-Frequenz',l_dongle:'Stick',l_smode:'Abtastmodus',l_offset:'Offset-Tuning',l_rtlagc:'AGC des RTL-Chips',
 t_dgain:'Verstärkung',l_dagc:'Automatische Verstärkung',l_dgain:'HF-Verstärkung',dgnote:'Die Verstärkung gilt beim nächsten Empfangsstart.',t_app:'App',l_lang:'Sprache',exit:'Beenden',
 off:'aus',auto:'auto',conn:'verbunden',lost:'Verbindung verloren, neuer Versuch…',badcode:'falscher Code, zu viele Versuche oder PC nicht erreichbar',
 dvOpen:'„Empfang starten“ drücken: ich öffne den DMR-Reiter am PC',listening:'hört zu',stoppedS:'gestoppt',waitTx:'Warte auf eine Aussendung',dnote:'Frequenzwechsel während des Empfangs startet ihn neu (ein paar Sekunden).',
 freqHint:'Tippen Sie über/unter eine Ziffer, um sie zu ändern',signal:'Signal',silence:'Ruhe',seekNone:'Kein Signal in diesem Bereich',recStart:'Aufnahme gestartet',recSaved:'Aufnahme gespeichert',saved:'Speicher gespeichert',
 bFm:'UKW-Radio',bAir:'Flugfunk',bMar:'Seefunk VHF',bPmr:'PMR446',b2m:'Amateurfunk 2 m',b70:'Amateurfunk 70 cm',bCb:'CB 27 MHz',bApt:'Wetter APT 137',bRail:'Dienste 160 MHz'},
es:{t_login:'Escuchar desde la estación',dvTog:'Voz digital',l_adv:'Escuchar también el audio analógico',go:'Escuchar',n_listen:'Escucha',n_mem:'Memorias',n_set:'Ajustes',openSpec:'Abre la pestaña Espectro en el PC',tapHint:'toca o arrastra para sintonizar',stopped:'Recepción parada: pulsa «Iniciar recepción»',start:'Iniciar recepción',stopRx:'Parar recepción',gob:'Ir',
 t_audio:'Audio',t_bands:'Bandas',t_mem:'Mis memorias',mname:'Nombre',msave:'Guardar',mhint:'Guarda la frecuencia y el modo que escuchas.',noMem:'No hay memorias guardadas.',scan:'Escanear memorias',scanStop:'Parar escaneo',scanHint:'El escaneo se detiene cuando se abre el squelch. Ajústalo en Ajustes.',scanNeed:'Guarda al menos dos memorias',
 t_rx:'Receptor',l_step:'Paso (kHz)',l_bw:'Ancho de banda',l_sq:'Squelch',l_agc:'Ganancia automática (AGC del sintonizador)',l_gain:'Ganancia RF',t_filt:'Filtros',l_nb:'Noise blanker (ruido de impulsos)',l_dnr:'DNR (reducción de ruido)',l_ai:'IA (antirruido neuronal, no para FM)',l_notch:'Notch (quita un silbido)',l_nhz:'Frecuencia del notch',l_dongle:'Llave',l_smode:'Modo de muestreo',l_offset:'Offset tuning',l_rtlagc:'AGC del chip RTL',
 t_dgain:'Ganancia',l_dagc:'Ganancia automática',l_dgain:'Ganancia RF',dgnote:'La ganancia se aplica en el próximo arranque.',t_app:'App',l_lang:'Idioma',exit:'Salir',
 off:'off',auto:'auto',conn:'conectado',lost:'conexión perdida, reintentando…',badcode:'código erróneo, demasiados intentos o PC inaccesible',
 dvOpen:'Pulsa «Iniciar recepción»: abro la pestaña DMR en el PC',listening:'escuchando',stoppedS:'parada',waitTx:'Esperando una transmisión',dnote:'Cambiar de frecuencia durante la recepción la reinicia (un par de segundos).',
 freqHint:'toca arriba/abajo de un dígito para cambiarlo',signal:'señal',silence:'silencio',seekNone:'No hay señal en este tramo',recStart:'Grabación iniciada',recSaved:'Grabación guardada',saved:'Memoria guardada',
 bFm:'Radio FM',bAir:'Aviones',bMar:'Marítimo VHF',bPmr:'PMR446',b2m:'Radioaficionados 2 m',b70:'Radioaficionados 70 cm',bCb:'CB 27 MHz',bApt:'Meteo APT 137',bRail:'Servicios 160 MHz'},
pt:{t_login:'Ouvir a partir da estação',dvTog:'Voz digital',l_adv:'Ouvir também o áudio analógico',go:'Ouvir',n_listen:'Escuta',n_mem:'Memórias',n_set:'Ajustes',openSpec:'Abra o separador Espetro no PC',tapHint:'toque ou arraste para sintonizar',stopped:'Receção parada: prima «Iniciar receção»',start:'Iniciar receção',stopRx:'Parar receção',gob:'Ir',
 t_audio:'Áudio',t_bands:'Bandas',t_mem:'As minhas memórias',mname:'Nome',msave:'Guardar',mhint:'Guarda a frequência e o modo que está a ouvir.',noMem:'Nenhuma memória guardada.',scan:'Varrer memórias',scanStop:'Parar varrimento',scanHint:'O varrimento pára quando o squelch abre. Ajuste-o em Ajustes.',scanNeed:'Guarde pelo menos duas memórias',
 t_rx:'Recetor',l_step:'Passo (kHz)',l_bw:'Largura de banda',l_sq:'Squelch',l_agc:'Ganho automático (AGC do sintonizador)',l_gain:'Ganho RF',t_filt:'Filtros',l_nb:'Noise blanker (ruído de impulsos)',l_dnr:'DNR (redução de ruído)',l_ai:'IA (anti-ruído neuronal, não para FM)',l_notch:'Notch (retira um assobio)',l_nhz:'Frequência do notch',l_dongle:'Dongle',l_smode:'Modo de amostragem',l_offset:'Offset tuning',l_rtlagc:'AGC do chip RTL',
 t_dgain:'Ganho',l_dagc:'Ganho automático',l_dgain:'Ganho RF',dgnote:'O ganho aplica-se no próximo arranque.',t_app:'App',l_lang:'Idioma',exit:'Sair',
 off:'off',auto:'auto',conn:'ligado',lost:'ligação perdida, a tentar de novo…',badcode:'código errado, demasiadas tentativas ou PC inacessível',
 dvOpen:'Prima «Iniciar receção»: abro o separador DMR no PC',listening:'a ouvir',stoppedS:'parada',waitTx:'À espera de uma transmissão',dnote:'Mudar de frequência durante a receção reinicia-a (alguns segundos).',
 freqHint:'toque por cima/baixo de um dígito para o alterar',signal:'sinal',silence:'silêncio',seekNone:'Nenhum sinal neste troço',recStart:'Gravação iniciada',recSaved:'Gravação guardada',saved:'Memória guardada',
 bFm:'Rádio FM',bAir:'Aviões',bMar:'Marítimo VHF',bPmr:'PMR446',b2m:'Radioamador 2 m',b70:'Radioamador 70 cm',bCb:'CB 27 MHz',bApt:'Meteo APT 137',bRail:'Serviços 160 MHz'}};
const MT={it:{n_dec:'Decodifica',n_mods:'Altro',mStart:'Avvia',mStop:'Ferma',mPause:'Pausa',mResume:'Riprendi',mEmpty:'Ancora niente.',mNote:'Avviando un servizio si ferma quello che usa la stessa chiavetta.',mFind:'Cerca…',mLoad:'Carico…',dStart:'Avvia decodifica',dStop:'Ferma decodifica',dNote:'Usa il ricevitore SDR: avvia la ricezione e scegli la frequenza.',dEmpty:'Nessun messaggio decodificato. FT8 vuole l’orologio del PC preciso entro 1 secondo.',tDab:'Radio DAB',tScanner:'Scanner',tAdsb:'Aerei',tAis:'Navi',tAprs:'APRS',tRtl:'Sensori 433',tPager:'Cercapersone',tAcars:'ACARS',tVdl:'VDL2',tHfdl:'HFDL',tSonde:'Radiosonde',tSat:'Satelliti'},en:{n_dec:'Decode',n_mods:'More',mStart:'Start',mStop:'Stop',mPause:'Pause',mResume:'Resume',mEmpty:'Nothing yet.',mNote:'Starting one service stops the one using the same dongle.',mFind:'Search…',mLoad:'Loading…',dStart:'Start decoding',dStop:'Stop decoding',dNote:'Uses the SDR receiver: start reception and pick the frequency.',dEmpty:'No messages decoded. FT8 needs the PC clock accurate to 1 second.',tDab:'DAB radio',tScanner:'Scanner',tAdsb:'Aircraft',tAis:'Ships',tAprs:'APRS',tRtl:'433 sensors',tPager:'Pagers',tAcars:'ACARS',tVdl:'VDL2',tHfdl:'HFDL',tSonde:'Radiosondes',tSat:'Satellites'},fr:{n_dec:'Décodage',n_mods:'Plus',mStart:'Démarrer',mStop:'Arrêter',mPause:'Pause',mResume:'Reprendre',mEmpty:'Rien pour l’instant.',mNote:'Démarrer un service arrête celui qui utilise la même clé.',mFind:'Chercher…',mLoad:'Chargement…',dStart:'Démarrer le décodage',dStop:'Arrêter le décodage',dNote:'Utilise le récepteur SDR : démarrez la réception et choisissez la fréquence.',dEmpty:'Aucun message décodé. FT8 exige une horloge du PC précise à 1 seconde.',tDab:'Radio DAB',tScanner:'Scanner',tAdsb:'Avions',tAis:'Navires',tAprs:'APRS',tRtl:'Capteurs 433',tPager:'Radiomessagerie',tAcars:'ACARS',tVdl:'VDL2',tHfdl:'HFDL',tSonde:'Radiosondes',tSat:'Satellites'},de:{n_dec:'Dekodieren',n_mods:'Mehr',mStart:'Starten',mStop:'Stoppen',mPause:'Pause',mResume:'Weiter',mEmpty:'Noch nichts.',mNote:'Ein Dienst stoppt den, der denselben Stick benutzt.',mFind:'Suchen…',mLoad:'Lädt…',dStart:'Dekodierung starten',dStop:'Dekodierung stoppen',dNote:'Nutzt den SDR-Empfänger: Empfang starten und Frequenz wählen.',dEmpty:'Keine Nachrichten dekodiert. FT8 braucht eine auf 1 Sekunde genaue PC-Uhr.',tDab:'DAB-Radio',tScanner:'Scanner',tAdsb:'Flugzeuge',tAis:'Schiffe',tAprs:'APRS',tRtl:'433-Sensoren',tPager:'Funkrufe',tAcars:'ACARS',tVdl:'VDL2',tHfdl:'HFDL',tSonde:'Radiosonden',tSat:'Satelliten'},es:{n_dec:'Decodificar',n_mods:'Más',mStart:'Iniciar',mStop:'Detener',mPause:'Pausa',mResume:'Reanudar',mEmpty:'Todavía nada.',mNote:'Al iniciar un servicio se detiene el que usa el mismo dongle.',mFind:'Buscar…',mLoad:'Cargando…',dStart:'Iniciar decodificación',dStop:'Detener decodificación',dNote:'Usa el receptor SDR: inicia la recepción y elige la frecuencia.',dEmpty:'Ningún mensaje decodificado. FT8 necesita el reloj del PC exacto a 1 segundo.',tDab:'Radio DAB',tScanner:'Escáner',tAdsb:'Aviones',tAis:'Barcos',tAprs:'APRS',tRtl:'Sensores 433',tPager:'Buscapersonas',tAcars:'ACARS',tVdl:'VDL2',tHfdl:'HFDL',tSonde:'Radiosondas',tSat:'Satélites'},pt:{n_dec:'Descodificar',n_mods:'Mais',mStart:'Iniciar',mStop:'Parar',mPause:'Pausa',mResume:'Retomar',mEmpty:'Ainda nada.',mNote:'Ao iniciar um serviço para-se o que usa a mesma pen.',mFind:'Procurar…',mLoad:'A carregar…',dStart:'Iniciar descodificação',dStop:'Parar descodificação',dNote:'Usa o recetor SDR: inicie a receção e escolha a frequência.',dEmpty:'Nenhuma mensagem descodificada. FT8 precisa do relógio do PC certo a 1 segundo.',tDab:'Rádio DAB',tScanner:'Scanner',tAdsb:'Aviões',tAis:'Navios',tAprs:'APRS',tRtl:'Sensores 433',tPager:'Pagers',tAcars:'ACARS',tVdl:'VDL2',tHfdl:'HFDL',tSonde:'Radiossondas',tSat:'Satélites'}};
for(const k in MT)Object.assign(T[k],MT[k],{tTetra:'TETRA'});
const DT={it:'Ferma la ricezione per cambiare chiavetta.',en:'Stop reception to change dongle.',fr:'Arrêtez la réception pour changer de clé.',de:'Zum Wechseln des Sticks den Empfang stoppen.',es:'Detén la recepción para cambiar de dongle.',pt:'Pare a receção para mudar de pen.'};
/* the dongle picker: shown only when there is something to choose, locked while that receiver is running */
function showDev(id,dev,running){
  const w=$(id),l=dev&&dev.list;w.hidden=!l||l.length<2;if(w.hidden)return;
  const s=w.firstChild,key=JSON.stringify(l);
  if(s.dataset.k!==key){s.dataset.k=key;s.textContent='';for(const d of l){const o=document.createElement('option');o.value=d.i;o.textContent='🔌 '+d.n;s.appendChild(o)}}
  if(document.activeElement!==s)s.value=dev.sel;s.disabled=!!running;w.lastChild.textContent=running?(DT[L]||DT.en):'';
}
const LN={it:'Italiano',en:'English',fr:'Français',de:'Deutsch',es:'Español',pt:'Português'};
let L=localStorage.getItem('sdrcrew-lang')||(navigator.language||'it').slice(0,2).toLowerCase();if(!T[L])L='en';
const tr=k=>(T[L][k]??T.en[k]??k);
function applyLang(){
  document.documentElement.lang=L;
  for(const k in T[L]){const e=$(k);if(e&&!/^(freqHint|dvOpen|stopped|start|stopRx|off|auto|conn|lost|badcode|listening|stoppedS|waitTx|signal|silence|seekNone|recStart|recSaved|saved|scanNeed|noMem|openSpec|tapHint|mname|msave|gob|go|exit)$/.test(k))e.textContent=T[L][k]}
  $('go').textContent=tr('go');$('stop').textContent=tr('exit');$('msave').textContent=tr('msave');$('fgo').textContent=tr('gob');$('dgo').textContent=tr('gob');
  $('mname').placeholder=tr('mname');$('dvtog').textContent=tr('dvTog');$('wfhint').textContent=tr('stopped');
  $('mhint').textContent=tr('mhint');$('scanhint').textContent=tr('scanHint');$('dnote').textContent=tr('dnote');$('dgnote').textContent=tr('dgnote');
  $('mscan').textContent=scanning?tr('scanStop'):tr('scan');$('dev').textContent=D.ev||tr('waitTx');
  for(const id of ['lang','lang0']){const s=$(id);s.textContent='';for(const k in LN){const o=document.createElement('option');o.value=k;o.textContent=LN[k];s.appendChild(o)}s.value=L}
  buildBands();renderMem();show();showDv();
  $('modnote').textContent=tr('mNote');$('mfind').placeholder=tr('mFind');$('spause').textContent=tr('mPause');$('sresume').textContent=tr('mResume');
  $('decempty').textContent='';buildTiles();M=null;mKey='';decKey='';showMod();showDec();
}
/* ---------------------------------------------------------------- state */
const mu=new Float32Array(256);for(let u=0;u<256;u++){const v=~u&255,s=v&128,e=(v>>4)&7,m=v&15;let x=(((m<<3)+0x84)<<e)-0x84;mu[u]=(s?-x:x)/32768}
const MODES=['Cw','Lsb','Usb','Am','Nfm','Wfm'],STEPS=[100,500,1000,5000,6250,8330,9000,10000,12500,20000,25000,50000,100000,200000];
const BANDS=[['bFm',98000000,'Wfm'],['bAir',125000000,'Am'],['bMar',156800000,'Nfm'],['bPmr',446006250,'Nfm'],['b2m',145500000,'Nfm'],['b70',433500000,'Nfm'],['bCb',27185000,'Am'],['bApt',137100000,'Nfm'],['bRail',161000000,'Nfm']];
let ws,ctx,gain,rate=8000,next=0,lock,wanted=false,retry,S={},D={},WC={center:0,rate:2048000},view=null,tab='listen';
let muted=false,recChunks=null,recN=0,scanning=false,scanIdx=0,lastOpen=0,scanTimer=null,zoom=1,dragging=false,fv=null,peakHold=null;
const held={};
$('code').value=localStorage.getItem('sdrcrew-code')||'';
for(const m of MODES){const b=document.createElement('button');b.className='sec';b.textContent=m.toUpperCase();b.dataset.m=m;b.onclick=()=>send({cmd:'mode',s:m});$('modes').appendChild(b)}
for(const s of STEPS){const o=document.createElement('option');o.value=s;o.textContent=(s/1000).toString();$('step').appendChild(o)}
for(const z of [1,2,4,8]){const b=document.createElement('button');b.className='sec';b.textContent=z+'×';b.dataset.z=z;b.onclick=()=>{zoom=z;fv=null;zbtn();drawSpec()};$('zoom').appendChild(b)}
function zbtn(){for(const b of $('zoom').children)b.className=(+b.dataset.z===zoom)?'on':'sec'}zbtn();
function send(o){if(ws&&ws.readyState===1)ws.send(JSON.stringify(o))}
function note(t,ok){$('st').textContent=t;$('dot').className='dot'+(ok===true?' ok':ok===false?' bad':'')}
let toastT;function toast(t){const e=$('toast');e.textContent=t;e.classList.add('show');clearTimeout(toastT);toastT=setTimeout(()=>e.classList.remove('show'),2200)}
function fmtC(hz){return hz>=1e6?(+(hz/1e6).toFixed(3))+'M':hz>=1000?(+(hz/1000).toFixed(2))+'k':hz+''}
function fmt(hz){return hz>=1e6?(+(hz/1e6).toFixed(4))+' MHz':hz>=1000?(+(hz/1000).toFixed(3))+' kHz':hz+' Hz'}
function lv(v){return v?String(v):tr('off')}
function setv(id,v,f){const e=$(id);if(v===undefined)return;if(!held[id])e.value=v;$(({sq:'sqv',bw:'bwv',gain:'gv',nb:'nbv',dnr:'dnrv',ai:'aiv',nhz:'nhzv'})[id]).textContent=f(+e.value)}
/* ---------------------------------------------------------------- frequency display: one span per digit */
function renderFreq(el,hz,cb){
  hz=Math.max(0,Math.round(hz||0));let s=String(hz);const n=Math.max(9,s.length);s=s.padStart(n,'0');
  el.textContent='';let started=false;
  for(let i=0;i<n;i++){
    const p=n-1-i;if(i>0&&p%3===2){const sp=document.createElement('span');sp.className='sep';sp.textContent='.';el.appendChild(sp)}
    const d=document.createElement('span');d.className='d';d.textContent=s[i];d.dataset.p=p;
    if(s[i]!=='0')started=true;if(!started&&p>=6)d.classList.add('z');
    d.onpointerdown=e=>{const r=d.getBoundingClientRect(),up=(e.clientY-r.top)<r.height/2;d.classList.add(up?'up':'dn');cb((up?1:-1)*Math.pow(10,p));if(navigator.vibrate)navigator.vibrate(8);setTimeout(()=>d.classList.remove('up','dn'),160)};
    el.appendChild(d)}
  const u=document.createElement('small');u.textContent='MHz';el.appendChild(u);
}
/* ---------------------------------------------------------------- SDR status */
function sval(t){const m=/S\s*(\d)(?:\s*\+\s*(\d+))?/i.exec(t||'');if(!m)return 0;const s=+m[1],p=+(m[2]||0);return s<9?s*0.0667:0.6+Math.min(60,p)/60*0.4}
let smPk=0,smPkT=0;
function show(){
  showDev('devsdr',S.dev,S.running);showDev('devdec',S.dev,S.running);
  if(!S.radio){$('freq').textContent='';$('freq').dataset.hz='';const m=document.createElement('small');m.textContent=tr('openSpec');$('freq').appendChild(m);return}
  if($('freq').dataset.hz!==String(S.hz)||!$('freq').firstChild||$('freq').firstChild.tagName==='SMALL'){renderFreq($('freq'),S.hz,v=>send({cmd:'nudge',v}));$('freq').dataset.hz=S.hz}
  $('mode').textContent=(S.mode||'').toUpperCase();$('sm').textContent=S.s||'';$('snr').textContent=S.snr||'';
  $('sql').className='led'+(S.open?' on':'');$('sql').textContent=S.open?tr('signal'):tr('silence');
  const sv=sval(S.s);$('sbar').style.width=(sv*100)+'%';const now=Date.now();if(sv>=smPk||now-smPkT>1500){smPk=sv;smPkT=now}$('speak').style.left='calc('+(smPk*100)+'% - 2px)';
  for(const b of $('modes').children)b.className=b.dataset.m===S.mode?'on':'sec';
  if(document.activeElement!==$('step'))$('step').value=S.step;
  setv('sq',S.squelch,v=>v?Math.round(v*0.3)+' dB':tr('off'));
  setv('bw',S.bws,v=>fmt(Math.round(100*Math.pow(2500,v/1000)/50)*50));
  $('smw').hidden=!S.smok;
  if(S.smodes&&$('smode').length!==S.smodes.length){$('smode').textContent='';S.smodes.forEach((t,i)=>{const o=document.createElement('option');o.value=i;o.textContent=t;$('smode').appendChild(o)})}
  if(document.activeElement!==$('smode'))$('smode').value=S.sm;
  $('offset').checked=!!S.offset;$('rtlagc').checked=!!S.rtlagc;$('agc').checked=!!S.agc;
  $('gain').max=S.gm||28;$('gain').disabled=!!S.agc;setv('gain',S.gi,()=>S.agc?tr('auto'):S.gl);
  setv('nb',S.nb,lv);setv('dnr',S.dnr,lv);setv('ai',S.ai,lv);$('aiw').hidden=!S.aiok;
  $('notch').checked=!!S.notch;setv('nhz',S.nhz,v=>v+' Hz');
  $('rdsrow').hidden=!(S.rds||S.rdst);$('rds').textContent=(S.rds||'').trim();$('rdst').textContent=(S.rdst||'').trim();
  $('pwr').textContent=S.running?tr('stopRx'):tr('start');$('pwr').className=S.running?'off':'sec';
  $('wfhint').style.display=S.running?'none':'flex';
  document.querySelectorAll('[data-n]').forEach(b=>{const k=+b.dataset.n;b.textContent=(k<0?'−':'+')+fmtC(Math.abs(k)*(S.step||1000))});
  $('dvtog').className=S.dvon?'on':'sec';$('dvbox').hidden=!S.dvon;$('dvst').textContent=S.dvst||'';$('adv').checked=!!S.adv;
  $('bands').querySelectorAll('button').forEach(b=>b.className=(Math.abs((S.hz||0)-(+b.dataset.f))<1e5&&view==='sdr')?'on':'sec');
  drawSpec();renderMem();
  if(scanning)scanTick(true);
}
/* ---------------------------------------------------------------- DMR status */
function showDv(){
  showDev('devdv',D.dev,D.running);
  if(!D.ready){$('dfreq').textContent='';$('dfreq').dataset.hz='';const m=document.createElement('small');m.textContent=tr('dvOpen');$('dfreq').appendChild(m);$('dpwr').textContent=tr('start');$('dpwr').className='sec';$('dled').className='led';$('dled').textContent='';return}
  if($('dfreq').dataset.hz!==String(D.hz)||!$('dfreq').firstChild||$('dfreq').firstChild.tagName==='SMALL'){renderFreq($('dfreq'),D.hz,v=>send({cmd:'dvnudge',v}));$('dfreq').dataset.hz=D.hz}
  $('dst').textContent=D.running?tr('listening'):tr('stoppedS');$('dled').className='led'+(D.running?' on':'');$('dled').textContent='';
  $('dpwr').textContent=D.running?tr('stopRx'):tr('start');$('dpwr').className=D.running?'off':'sec';
  $('dev').textContent=D.ev||tr('waitTx');$('devt').textContent=D.evt||'';
  const box=$('dcalls');box.textContent='';
  for(const c of D.calls||[]){const r=document.createElement('div');r.className='call'+(c.live?' live':'');
    const w=document.createElement('div');w.className='w';const a=document.createElement('b');a.textContent=c.who||('ID '+c.id);const m=document.createElement('span');m.textContent=c.t+' · '+c.d;w.appendChild(a);w.appendChild(m);r.appendChild(w);
    if(c.tg){const t=document.createElement('span');t.className='tg';t.textContent=/^\d+$/.test(String(c.tg))?'TG '+c.tg:c.tg;r.appendChild(t)}box.appendChild(r)}
  $('dagc').checked=!!D.agc;$('dgain').max=D.gm||28;$('dgain').disabled=!!D.agc;
  if(!held.dgain)$('dgain').value=D.gi;$('dgv').textContent=D.agc?tr('auto'):D.gl;
}
/* ---------------------------------------------------------------- spectrum + waterfall */
const ROWS=150,rows=[];let last=null;
function pal(t){t=Math.max(0,Math.min(1,t));let r,g,b;
  if(t<.25){r=0;g=0;b=Math.round(255*t/.25*0.7)}else if(t<.5){const u=(t-.25)/.25;r=0;g=Math.round(255*u);b=180+Math.round(75*u)}
  else if(t<.75){const u=(t-.5)/.25;r=Math.round(255*u);g=255;b=Math.round(255*(1-u))}else{const u=(t-.75)/.25;r=255;g=Math.round(255*(1-u));b=0}
  return [r,g,b]}
const LUT=[];for(let v=0;v<256;v++)LUT.push(pal(0.16+(v-60)/115));
function viewRange(){
  const span=WC.rate/zoom,c=(dragging&&fv!==null)?fv:(S.hz||WC.center);
  let lo=c-span/2;lo=Math.max(WC.center-WC.rate/2,Math.min(lo,WC.center+WC.rate/2-span));return [lo,lo+span]
}
function row(d){
  const dv=new DataView(d.buffer,d.byteOffset);const c=Number(dv.getBigInt64(1,true)),r=dv.getInt32(9,true);WC.center=c;WC.rate=r;
  const bins=new Uint8Array(d.subarray(13));last=bins;rows.unshift({c,r,b:bins});if(rows.length>ROWS)rows.pop();drawSpec();
}
function drawSpec(){
  if(!last)return;
  const [lo,hi]=viewRange(),W=512,wf=$('wf'),g=wf.getContext('2d'),im=g.createImageData(W,ROWS);
  for(let y=0;y<rows.length;y++){const R=rows[y],n=R.b.length,base=R.c-R.r/2;
    for(let x=0;x<W;x++){const hz=lo+(x+.5)/W*(hi-lo),i=Math.floor((hz-base)/R.r*n),o=(y*W+x)*4;
      if(i<0||i>=n){im.data[o+3]=255;continue}const p=LUT[R.b[i]];im.data[o]=p[0];im.data[o+1]=p[1];im.data[o+2]=p[2];im.data[o+3]=255}}
  g.putImageData(im,0,0);
  /* line plot of the latest row, with a slowly falling peak line */
  const sp=$('sp'),h=sp.height,q=sp.getContext('2d');q.clearRect(0,0,W,h);
  const n=last.length,base=WC.center-WC.rate/2,pts=new Float32Array(W);
  if(!peakHold||peakHold.length!==W)peakHold=new Float32Array(W);
  for(let x=0;x<W;x++){const hz0=lo+x/W*(hi-lo),hz1=lo+(x+1)/W*(hi-lo);let i0=Math.floor((hz0-base)/WC.rate*n),i1=Math.max(i0,Math.floor((hz1-base)/WC.rate*n)),m=0;
    for(let i=Math.max(0,i0);i<=Math.min(n-1,i1);i++)if(last[i]>m)m=last[i];pts[x]=m;peakHold[x]=Math.max(m,peakHold[x]*0.985)}
  const Y=v=>h-4-Math.max(0,Math.min(1,(v-40)/150))*(h-8);
  q.strokeStyle='rgba(255,255,255,.07)';q.lineWidth=1;for(let k=1;k<4;k++){q.beginPath();q.moveTo(0,k*h/4);q.lineTo(W,k*h/4);q.stroke()}
  q.beginPath();q.moveTo(0,h);for(let x=0;x<W;x++)q.lineTo(x,Y(pts[x]));q.lineTo(W,h);q.closePath();
  const gr=q.createLinearGradient(0,0,0,h);gr.addColorStop(0,'rgba(39,211,160,.75)');gr.addColorStop(1,'rgba(39,211,160,.05)');q.fillStyle=gr;q.fill();
  q.beginPath();for(let x=0;x<W;x++){x?q.lineTo(x,Y(pts[x])):q.moveTo(x,Y(pts[x]))}q.strokeStyle='#27d3a0';q.lineWidth=1.4;q.stroke();
  q.beginPath();for(let x=0;x<W;x++){x?q.lineTo(x,Y(peakHold[x])):q.moveTo(x,Y(peakHold[x]))}q.strokeStyle='rgba(240,180,41,.6)';q.lineWidth=1;q.stroke();
  /* VFO, passband and axis */
  if(S.hz){const fx=(S.hz-lo)/(hi-lo);$('vfo').style.display=(fx<0||fx>1)?'none':'block';$('vfo').style.left=(fx*100)+'%';
    const bw=S.bw||3000;let a=S.hz-bw/2,b=S.hz+bw/2;if(S.mode==='Usb'){a=S.hz;b=S.hz+bw}else if(S.mode==='Lsb'){a=S.hz-bw;b=S.hz}
    const l=Math.max(0,(a-lo)/(hi-lo)),r=Math.min(1,(b-lo)/(hi-lo));$('pb').style.display=r>l?'block':'none';$('pb').style.left=(l*100)+'%';$('pb').style.width=Math.max(0.4,(r-l)*100)+'%'}
  $('ax0').textContent=(lo/1e6).toFixed(zoom>2?3:2);$('ax1').textContent=((lo+hi)/2e6).toFixed(zoom>2?3:2)+' MHz';$('ax2').textContent=(hi/1e6).toFixed(zoom>2?3:2);
}
/* tune by touching or dragging the spectrum */
function specHz(e){const r=$('specw').getBoundingClientRect(),x=Math.max(0,Math.min(1,(e.clientX-r.left)/r.width)),[lo,hi]=viewRange(),st=S.step||1000;return Math.round((lo+x*(hi-lo))/st)*st}
let lastSend=0;
$('specw').addEventListener('pointerdown',e=>{if(!S.radio)return;dragging=true;fv=S.hz||WC.center;$('specw').setPointerCapture(e.pointerId);const hz=specHz(e);send({cmd:'tune',v:hz});lastSend=Date.now()});
$('specw').addEventListener('pointermove',e=>{if(!dragging)return;if(Date.now()-lastSend>110){send({cmd:'tune',v:specHz(e)});lastSend=Date.now()}});
const endDrag=e=>{if(!dragging)return;const hz=specHz(e);dragging=false;fv=null;send({cmd:'tune',v:hz})};
$('specw').addEventListener('pointerup',endDrag);$('specw').addEventListener('pointercancel',()=>{dragging=false;fv=null});
/* ---------------------------------------------------------------- seek the next signal in the visible capture */
function seek(dir){
  if(!last||!S.hz){toast(tr('seekNone'));return}
  const n=last.length,base=WC.center-WC.rate/2,i0=Math.floor((S.hz-base)/WC.rate*n),binHz=WC.rate/n,skip=Math.ceil(Math.max(S.bw||3000,12500)/binHz/2)+2,TH=60+3*9;
  for(let i=i0+dir*skip;i>=3&&i<n-3;i+=dir){
    if(last[i]<TH)continue;let a=i,pk=i;while(a>=0&&a<n&&last[a]>=TH-9){if(last[a]>last[pk])pk=a;a+=dir}
    const hz=Math.round((base+(pk+.5)/n*WC.rate)/(S.step||1000))*(S.step||1000);send({cmd:'tune',v:hz});return}
  toast(tr('seekNone'));
}
$('seeku').onclick=()=>seek(1);$('seekd').onclick=()=>seek(-1);
/* ---------------------------------------------------------------- memories and bands */
function mems(){try{return JSON.parse(localStorage.getItem('sdrcrew-mem')||'[]')}catch(e){return[]}}
function saveMems(m){try{localStorage.setItem('sdrcrew-mem',JSON.stringify(m))}catch(e){}}
function buildBands(){const b=$('bands');b.textContent='';for(const [k,f,m] of BANDS){const x=document.createElement('button');x.className='sec';x.textContent=tr(k);x.dataset.f=f;x.onclick=()=>{send({cmd:'tune',v:f});send({cmd:'mode',s:m});tabTo('listen')};b.appendChild(x)}}
let memKey='';
function renderMem(){
  const key=JSON.stringify([mems(),view,view==='sdr'?S.hz:D.hz,L]);if(key===memKey)return;memKey=key;
  const box=$('mlist');box.textContent='';const m=mems().filter(x=>x.src===view);
  if(!m.length){const p=document.createElement('div');p.className='hint';p.textContent=tr('noMem');box.appendChild(p)}
  mems().forEach((x,idx)=>{if(x.src!==view)return;const r=document.createElement('div');r.className='mem'+((view==='sdr'?S.hz:D.hz)===x.f?' cur':'');
    const nm=document.createElement('div');nm.className='nm';const b=document.createElement('b');b.textContent=x.n;const s=document.createElement('span');s.textContent=(x.f/1e6).toFixed(6)+' MHz'+(x.m?' · '+x.m.toUpperCase():'');nm.appendChild(b);nm.appendChild(s);
    const go=document.createElement('button');go.textContent='▶';go.onclick=()=>recall(x);const del=document.createElement('button');del.className='sec';del.textContent='✕';del.onclick=()=>{const a=mems();a.splice(idx,1);saveMems(a);renderMem()};
    r.appendChild(nm);r.appendChild(go);r.appendChild(del);box.appendChild(r)});
  $('bandsc').hidden=view!=='sdr';
}
function recall(x){if(x.src==='dv'){send({cmd:'dvtune',v:x.f})}else{send({cmd:'tune',v:x.f});if(x.m)send({cmd:'mode',s:x.m})}}
$('msave').onclick=()=>{
  const f=view==='dv'?D.hz:S.hz;if(!f)return;const a=mems();const nm=$('mname').value.trim()||((f/1e6).toFixed(4)+' MHz');
  a.push({n:nm,f,m:view==='dv'?'':(S.mode||'').toLowerCase(),src:view});saveMems(a);$('mname').value='';renderMem();toast(tr('saved'));
};
function scanTick(fromStatus){
  const list=mems().filter(x=>x.src==='sdr');if(list.length<2){stopScan();toast(tr('scanNeed'));return}
  const now=Date.now();if(S.open){lastOpen=now;return}
  if(fromStatus&&now-lastOpen<2500)return;
  if(now-(scanTick.t||0)<1400)return;scanTick.t=now;scanIdx=(scanIdx+1)%list.length;recall(list[scanIdx]);
}
function stopScan(){scanning=false;clearInterval(scanTimer);$('mscan').textContent=tr('scan');$('mscan').className='sec'}
$('mscan').onclick=()=>{if(scanning){stopScan();return}scanning=true;lastOpen=Date.now();scanIdx=-1;scanTimer=setInterval(()=>scanTick(false),700);$('mscan').textContent=tr('scanStop');$('mscan').className='off'};
/* ---------------------------------------------------------------- other receivers */
const MODS=[['dab','📻','tDab'],['scanner','🔎','tScanner'],['adsb','✈️','tAdsb'],['ais','🚢','tAis'],['aprs','📍','tAprs'],['rtl433','🌡️','tRtl'],['pager','📟','tPager'],['acars','🛫','tAcars'],['vdl2','📡','tVdl'],['hfdl','🌍','tHfdl'],['sonde','🎈','tSonde'],['sat','🛰️','tSat'],['tetra','🚓','tTetra']];
let RUN={},M=null,mod=null,mKey='';
const el=(t,c,x)=>{const e=document.createElement(t);if(c)e.className=c;if(x!==undefined)e.textContent=x;return e};
function buildTiles(){const box=$('tiles');box.textContent='';for(const [id,ic,k] of MODS){const b=el('button');b.dataset.id=id;b.appendChild(el('i','',ic));b.appendChild(el('span','',tr(k)));b.onclick=()=>openMod(id);box.appendChild(b)}showRun()}
function showRun(){for(const b of $('tiles').children)b.className=RUN[b.dataset.id]?'run':''}
function watch(){send({cmd:'watch',s:tab==='dec'?'dec':(tab==='mods'&&mod?mod:'')})}
function openMod(id){mod=id;M=null;mKey='';$('mfind').value='';showMod();watch();window.scrollTo(0,0)}
function showMod(){
  $('mgrid').hidden=!!mod;$('mone').hidden=!mod;audioCard();if(!mod)return;
  const d=MODS.find(x=>x[0]===mod);$('mtitle').textContent=d[1]+' '+tr(d[2]);
  const on=M?M.running:RUN[mod];showDev('devmod',M&&M.dev,on);$('mpwr').textContent=on?tr('mStop'):tr('mStart');$('mpwr').className=on?'off':'';
  $('mstat').textContent=M?M.status:tr('mLoad');$('scanrow').hidden=mod!=='scanner';
  const tt=mod==='tetra'&&M?M.tet:null;$('tetw').hidden=!tt;
  if(tt){$('tfin').placeholder='MHz, '+tt.freq;$('tgo').textContent=tr('gob');$('tsc').textContent=tt.scan;$('tsc').className=tt.scanning?'off':'sec';$('tsc').disabled=!!M.running}
  const f=$('mfind').value.trim().toLowerCase(),all=M?M.rows:[],rows=f?all.filter(r=>(r.t+' '+r.s+' '+r.r).toLowerCase().includes(f)):all;
  drawRadar(rows);
  const key=JSON.stringify([rows,mod,!!M]);if(key===mKey)return;mKey=key;
  const box=$('mrows');box.textContent='';if(M&&!rows.length)box.appendChild(el('div','hint',tr('mEmpty')));
  for(const r of rows){const it=el('div','it'+(r.on?' on':'')),w=el('div','w');w.appendChild(el('b','',r.t));w.appendChild(el('span','',r.s));if(r.img){const m=el('img');m.src='/sstv?code='+encodeURIComponent($('code').value.trim())+'&n='+encodeURIComponent(r.img);m.style.cssText='width:100%;border-radius:10px;margin-top:6px;display:block;background:#000';w.appendChild(m)}it.appendChild(w);it.appendChild(el('span','r',r.r));
    if(r.a){const b=el('button','',r.on?'⏹':'▶');b.onclick=()=>send({cmd:'mact',s:mod,k:r.k});it.appendChild(b)}box.appendChild(it)}
}
function drawRadar(rows){
  const c=$('radar'),pts=rows.filter(r=>r.lat!=null&&r.lon!=null);c.hidden=!pts.length;if(!pts.length)return;
  const g=c.getContext('2d'),W=c.width,H=c.height;g.clearRect(0,0,W,H);
  let la=M.lat,lo=M.lon;if(la==null){la=pts.reduce((a,p)=>a+p.lat,0)/pts.length;lo=pts.reduce((a,p)=>a+p.lon,0)/pts.length}
  const k=Math.cos(la*Math.PI/180),xy=pts.map(p=>[(p.lon-lo)*111.2*k,(p.lat-la)*111.2,p]);
  const ds=xy.map(p=>Math.hypot(p[0],p[1])).sort((a,b)=>a-b),far=ds[ds.length>5?Math.floor((ds.length-1)*.9):ds.length-1]*1.15;
  const R=[1,2,5,10,20,50,100,200,500,1000,2000,5000,10000].find(v=>v>=far)||20000,px=(H/2-14)/R;
  g.strokeStyle='#1f3448';g.fillStyle='#6d859c';g.font='13px sans-serif';g.textAlign='left';
  for(const q of [.25,.5,.75,1]){g.beginPath();g.arc(W/2,H/2,R*q*px,0,7);g.stroke();if(q>=.5)g.fillText(+(R*q).toFixed(2)+' km',W/2+4,H/2-R*q*px+14)}
  g.beginPath();g.moveTo(W/2,8);g.lineTo(W/2,H-8);g.moveTo(8,H/2);g.lineTo(W-8,H/2);g.stroke();g.fillText('N',W/2-14,18);
  if(M.lat!=null){g.fillStyle='#ff5252';g.fillRect(W/2-4,H/2-4,8,8)}
  for(const [x,y,p] of xy){const X=W/2+x*px,Y=H/2-y*px;g.fillStyle=p.on?'#f0b429':'#27d3a0';g.beginPath();g.arc(X,Y,4.5,0,7);g.fill();if(xy.length<=25){g.fillStyle='#cfe0ee';g.fillText(p.t.slice(0,14),X+7,Y+4)}}
}
for(const s of document.querySelectorAll('[data-dev]'))s.onchange=()=>{send({cmd:'device',s:s.dataset.dev==='mod'?mod:s.dataset.dev,v:+s.value});s.blur()};
$('mback').onclick=()=>{mod=null;M=null;showMod();watch()};
$('mpwr').onclick=()=>send({cmd:(M?M.running:RUN[mod])?'mstop':'mstart',s:mod});
$('spause').onclick=()=>send({cmd:'mpause',s:'scanner'});$('sresume').onclick=()=>send({cmd:'mresume',s:'scanner'});
$('mfind').oninput=showMod;
function tgo(){const v=$('tfin').value.replace(',','.').trim();if(!(parseFloat(v)>0))return;send({cmd:'mtune',s:'tetra',k:v});$('tfin').value='';$('tfin').blur()}
$('tgo').onclick=tgo;$('tfin').onkeydown=e=>{if(e.key==='Enter')tgo()};$('tsc').onclick=()=>send({cmd:'mscan',s:'tetra'});
/* ---------------------------------------------------------------- decoders */
let DEC=null,decKey='',galKey='';
function showDec(){
  const mine=DEC&&DEC.mode!=='off';
  if(mine)decView=DEC.mode;
  for(const b of $('dmode').children)b.className=b.dataset.m===decView?'on':'';
  $('digw').hidden=decView!=='dig';$('txtw').hidden=decView!=='text';$('dbands').hidden=decView==='text';
  $('decf').textContent=S.hz?fmt(S.hz)+' '+(S.mode||'').toUpperCase():'';
  $('decpwr').textContent=S.running?tr('stopRx'):tr('start');$('decpwr').className=S.running?'off':'sec';
  const on=mine&&DEC.mode===decView;$('dectog').textContent=on?tr('dStop'):tr('dStart');$('dectog').className=on?'off':'';
  $('decst').textContent=on?(DEC.status||''):tr('dNote');
  if(DEC){if(document.activeElement!==$('digsel'))$('digsel').value=DEC.dig;if(document.activeElement!==$('txtsel'))$('txtsel').value=DEC.text}
  const list=on&&decView==='dig'?DEC.rows:[];
  const key=JSON.stringify([list,DEC&&DEC.bands,S.hz]);
  if(key!==decKey){decKey=key;const box=$('declist');box.textContent='';
    for(const r of list){const it=el('div','it'),w=el('div','w');w.appendChild(el('b','',r.m));w.appendChild(el('span','',[r.t,r.c].filter(x=>x).join(' · ')));it.appendChild(w);it.appendChild(el('span','r',(r.snr>0?'+':'')+r.snr+' dB · '+r.f+' Hz'));box.appendChild(it)}
    const bb=$('dbands');bb.textContent='';for(const b of (DEC&&DEC.bands)||[]){const x=el('button',Math.abs((S.hz||0)-b.f)<600?'on':'sec',b.n);x.onclick=()=>send({cmd:'tune',v:b.f});bb.appendChild(x)}}
  for(const [id,t] of [['out1',on?DEC.out1:''],['out2',on?DEC.out2:'']]){const o=$(id);o.hidden=!(on&&decView==='text'&&(id==='out1'||t));if(o.textContent!==t){const end=o.scrollHeight-o.scrollTop-o.clientHeight<30;o.textContent=t||'';if(end)o.scrollTop=o.scrollHeight}}
  $('prog').hidden=!(on&&decView==='sstv'&&DEC.prog>=0);if(!$('prog').hidden)$('prog').firstChild.style.width=Math.round(DEC.prog*(DEC.prog<=1?100:1))+'%';
  const img=decView==='sstv'&&DEC?DEC.img:[],gk=JSON.stringify(img);
  if(gk!==galKey){galKey=gk;const g=$('gal');g.textContent='';for(const i of img){const a=el('a');a.href='/sstv?code='+encodeURIComponent($('code').value.trim())+'&n='+encodeURIComponent(i.n);a.target='_blank';const m=el('img');m.src=a.href;m.alt=i.l;a.appendChild(m);a.appendChild(el('span','',i.l));g.appendChild(a)}}
  $('decempty').textContent=on&&decView==='dig'&&!list.length?tr('dEmpty'):'';
}
let decView='dig';
for(const b of $('dmode').children)b.onclick=()=>{decView=b.dataset.m;if(DEC&&DEC.mode!=='off'){DEC.mode=decView;send({cmd:'decmode',s:decView})}decKey='';showDec()};
$('dectog').onclick=()=>send({cmd:'decmode',s:DEC&&DEC.mode===decView?'off':decView});
$('decpwr').onclick=()=>send({cmd:S.running?'stop':'start'});
$('digsel').onchange=()=>send({cmd:'decdig',s:$('digsel').value});
$('txtsel').onchange=()=>send({cmd:'dectext',s:$('txtsel').value});
$('decclr').onclick=()=>send({cmd:'decclear'});
function decLists(d){
  const a=$('digsel');a.textContent='';for(const x of d.dig){const o=el('option','',x.toUpperCase());o.value=x;a.appendChild(o)}
  const t=$('txtsel');t.textContent='';const gr={};for(const m of d.text){if(!gr[m.g]){gr[m.g]=el('optgroup');gr[m.g].label=m.g;t.appendChild(gr[m.g])}const o=el('option','',m.n);o.value=m.id;gr[m.g].appendChild(o)}
  showDec();
}
function audioCard(){const c=document.querySelector('.card.audio');c.hidden=!(tab==='listen'||tab==='dec'||(tab==='mods'&&(mod==='dab'||mod==='scanner'||mod==='tetra')))}
/* ---------------------------------------------------------------- navigation */
function tabTo(t){tab=t;for(const id of ['listen','dec','mods','mem','set'])$('tab_'+id).hidden=id!==t;$('src').hidden=t==='dec'||t==='mods';audioCard();watch();showDec();for(const b of $('nav').children)b.className=b.dataset.t===t?'on':'';renderMem();window.scrollTo(0,0)}
for(const b of $('nav').children)b.onclick=()=>tabTo(b.dataset.t);
function pick(v){view=v;try{localStorage.setItem('sdrcrew-view',v)}catch(e){}
  $('sdrv').hidden=v!=='sdr';$('dvv').hidden=v!=='dv';$('sdrset').hidden=v!=='sdr';$('dvset').hidden=v!=='dv';
  for(const b of $('src').children)b.className=b.dataset.v===v?'on':'';renderMem()}
function autoview(){
  if(view!==null||(S.running===undefined&&D.running===undefined))return;
  let v=null;try{v=localStorage.getItem('sdrcrew-view')}catch(e){}
  if(D.running&&!S.running)v='dv';else if(S.running&&!D.running)v='sdr';
  pick(v||'sdr')}
for(const b of $('src').children)b.onclick=()=>pick(b.dataset.v);
/* ---------------------------------------------------------------- connection and audio */
function start(){
  const code=$('code').value.trim().toUpperCase();if(!code)return;
  localStorage.setItem('sdrcrew-code',code);wanted=true;
  ctx=ctx||new (window.AudioContext||window.webkitAudioContext)();ctx.resume();
  gain=ctx.createGain();gain.gain.value=muted?0:+$('vol').value;gain.connect(ctx.destination);
  $('login').hidden=true;$('live').hidden=false;$('nav').hidden=false;connect(code);
  if(navigator.wakeLock)navigator.wakeLock.request('screen').then(l=>lock=l).catch(()=>{});
}
function connect(code){
  ws=new WebSocket((location.protocol==='https:'?'wss://':'ws://')+location.host+'/ws?code='+encodeURIComponent(code));
  ws.binaryType='arraybuffer';next=0;
  ws.onopen=()=>{ws._ok=true;note(tr('conn'),true);watch()};
  ws.onmessage=e=>{
    if(typeof e.data==='string'){const o=JSON.parse(e.data);if(o.rate)rate=o.rate;if(o.run){RUN=o.run;showRun()}if(o.mod&&o.mod.id===mod){M=o.mod;showMod()}if(o.declists)decLists(o.declists);if(o.dec){DEC=o.dec;showDec()}if(o.st){S=o.st;show();autoview()}if(o.dv){D=o.dv;showDv();autoview();if(view==='dv')renderMem()}return}
    const b=new Uint8Array(e.data);if(b[0]===1){row(b);return}
    const f=new Float32Array(b.length-1);let pk=0;
    for(let i=1;i<b.length;i++){const v=mu[b[i]];f[i-1]=v;const a=Math.abs(v);if(a>pk)pk=a}
    $('lvl').style.width=Math.min(100,pk*140)+'%';
    if(recChunks){const q=new Int16Array(f.length);for(let i=0;i<f.length;i++)q[i]=Math.max(-32768,Math.min(32767,Math.round(f[i]*32767)));recChunks.push(q);recN+=q.length}
    const buf=ctx.createBuffer(1,f.length,rate);buf.copyToChannel(f,0);
    const src=ctx.createBufferSource();src.buffer=buf;src.connect(gain);
    const now=ctx.currentTime;
    if(next<now+0.02||next>now+1.2)next=now+0.25;
    src.start(next);next+=buf.duration;
  };
  ws.onclose=()=>{
    if(!wanted)return;
    if(!ws._ok){stop();note(tr('badcode'),false);return}   // never retry a refused code: the PC locks out repeated failures
    note(tr('lost'),false);
    retry=setTimeout(()=>connect(code),2000);
  };
}
function stop(){wanted=false;clearTimeout(retry);stopScan();if(recChunks)saveRec();if(ws)ws.close();if(lock)lock.release();$('live').hidden=true;$('nav').hidden=true;$('login').hidden=false;note('—')}
$('go').onclick=start;$('stop').onclick=stop;$('code').onkeydown=e=>{if(e.key==='Enter')start()};
$('vol').oninput=()=>{muted=false;$('mute').textContent='🔊';if(gain)gain.gain.value=+$('vol').value};
$('mute').onclick=()=>{muted=!muted;$('mute').textContent=muted?'🔇':'🔊';if(gain)gain.gain.value=muted?0:+$('vol').value};
function saveRec(){
  const n=recN,pcm=recChunks;recChunks=null;recN=0;$('rec').className='sec fix';$('rec').textContent='⏺';if(n<rate)return;
  const buf=new ArrayBuffer(44+n*2),v=new DataView(buf),w=(o,s)=>{for(let i=0;i<s.length;i++)v.setUint8(o+i,s.charCodeAt(i))};
  w(0,'RIFF');v.setUint32(4,36+n*2,true);w(8,'WAVEfmt ');v.setUint32(16,16,true);v.setUint16(20,1,true);v.setUint16(22,1,true);v.setUint32(24,rate,true);v.setUint32(28,rate*2,true);v.setUint16(32,2,true);v.setUint16(34,16,true);w(36,'data');v.setUint32(40,n*2,true);
  let o=44;for(const c of pcm){for(let i=0;i<c.length;i++,o+=2)v.setInt16(o,c[i],true)}
  const a=document.createElement('a');a.href=URL.createObjectURL(new Blob([buf],{type:'audio/wav'}));
  const d=new Date(),p=x=>String(x).padStart(2,'0');a.download='sdrcrew-'+((view==='dv'?D.hz:S.hz)/1e6).toFixed(3)+'MHz-'+d.getFullYear()+p(d.getMonth()+1)+p(d.getDate())+'-'+p(d.getHours())+p(d.getMinutes())+p(d.getSeconds())+'.wav';
  document.body.appendChild(a);a.click();setTimeout(()=>{URL.revokeObjectURL(a.href);a.remove()},4000);toast(tr('recSaved'));
}
$('rec').onclick=()=>{if(recChunks){saveRec();return}recChunks=[];recN=0;$('rec').className='off fix rec';$('rec').textContent='⏹';toast(tr('recStart'))};
/* ---------------------------------------------------------------- controls */
for(const [id,cmd] of [['sq','squelch'],['bw','bw'],['gain','gain'],['nb','nb'],['dnr','dnr'],['ai','ai'],['nhz','nhz']]){
  const e=$(id);
  e.addEventListener('pointerdown',()=>held[id]=true);
  const rel=()=>{held[id]=false};e.addEventListener('pointerup',rel);e.addEventListener('pointercancel',rel);
  e.oninput=()=>{held[id]=true;show()};
  e.onchange=()=>{send({cmd,v:+e.value});setTimeout(rel,600)};
}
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
function go(){const t=$('fin').value.replace(',','.').trim();const v=parseFloat(t);if(!(v>0))return;send({cmd:'tune',v:Math.round(v*(v<1000?1e6:1))});$('fin').value='';$('krow').hidden=true}
$('kbd').onclick=()=>{const r=$('krow');r.hidden=!r.hidden;if(!r.hidden)$('fin').focus()};
$('dvtog').onclick=()=>send({cmd:'digital',v:S.dvon?0:1});
$('adv').onchange=()=>send({cmd:'analogdv',v:$('adv').checked?1:0});
$('fgo').onclick=go;$('fin').onkeydown=e=>{if(e.key==='Enter')go()};
for(const id of ['lang','lang0'])$(id).onchange=e=>{L=e.target.value;localStorage.setItem('sdrcrew-lang',L);applyLang()};
applyLang();
</script></body></html>
""";
    }
}
