// SDRCrew anonymous usage counter - Cloudflare Worker + KV.
// POST /ping  {id, version, lang, region, devices[]}  -> stores one small record per random id (no IP kept; the country comes
//                                                         from Cloudflare's own header and only its two letters are saved).
// Technical logs (text, kind=log) go to the D1 database (binding DB, see schema.sql: the free plan allows 100,000 writes a day against KV's 1,000);
// the I/Q snippets of the alpha builds stay in KV. D1 rows older than 30 days are deleted now and then; a database is capped at 500 MB on the free plan.
// GET  /stats?token=...  -> totals: users, active in 7/30 days, by country, language, version, device. Token = STATS_TOKEN secret.
const DAY = 86400000;
const LOG_MAX = 1500000;   // a D1 row can hold 2 MB: a bigger log goes to KV like before

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (request.method === 'POST' && url.pathname === '/ping') {
      let b;
      try { b = await request.json(); } catch { return new Response('bad', { status: 400 }); }
      if (typeof b.id !== 'string' || !/^[0-9a-f]{32}$/.test(b.id)) return new Response('bad', { status: 400 });
      const key = 'u:' + b.id;
      const old = await env.STATS.get(key, 'json');
      const now = Date.now();
      const rec = {
        first: old?.first ?? now,
        last: now,
        version: String(b.version ?? '').slice(0, 20),
        lang: ['it', 'en', 'fr', 'de', 'es', 'pt'].includes(b.lang) ? b.lang : 'it',
        region: String(b.region ?? '').slice(0, 2).toUpperCase(),
        country: request.cf?.country ?? '',
        devices: (Array.isArray(b.devices) ? b.devices : []).slice(0, 8).map(x => String(x).slice(0, 60)),
      };
      await env.STATS.put(key, JSON.stringify(rec));
      return new Response('ok');
    }
    // Diagnostic uploads from alpha testers who agreed to it (SDRplay RSPduo investigation): POST /diag?id=<32 hex>&kind=<log|iq-raw|iq-out>&session=<32 hex>
    // keeps the body 30 days. GET /diag?token=... lists them, GET /diag/<key>?token=... downloads one. Token = DIAG_TOKEN secret.
    if (request.method === 'POST' && url.pathname === '/diag') {
      const id = url.searchParams.get('id') ?? '', kind = url.searchParams.get('kind') ?? '', session = url.searchParams.get('session') ?? '';
      if (!/^[0-9a-f]{32}$/.test(id) || !/^[0-9a-f]{32}$/.test(session) || !/^(log|iq-raw|iq-out)$/.test(kind)) return new Response('bad', { status: 400 });
      const body = await request.arrayBuffer();
      if (body.byteLength === 0 || body.byteLength > 12 * 1024 * 1024) return new Response('size', { status: 413 });
      if (kind === 'log' && env.DB && body.byteLength <= LOG_MAX) {
        const text = new TextDecoder().decode(body);
        await env.DB.prepare('INSERT INTO diag_logs (ts, id, session, kind, bytes, country, body) VALUES (?, ?, ?, ?, ?, ?, ?)')
          .bind(Date.now(), id, session, kind, body.byteLength, request.cf?.country ?? '', text).run();
        if (Math.random() < 0.02) await env.DB.prepare('DELETE FROM diag_logs WHERE ts < ?').bind(Date.now() - 30 * DAY).run();
        return new Response('ok');
      }
      const key = 'd:' + new Date().toISOString().replace(/[:.]/g, '-') + ':' + id.slice(0, 8) + ':' + kind;
      await env.STATS.put(key, body, { expirationTtl: 30 * DAY / 1000, metadata: { id, session, kind, bytes: body.byteLength, country: request.cf?.country ?? '' } });
      return new Response('ok');
    }
    if (request.method === 'GET' && url.pathname.startsWith('/diag')) {
      if (!env.DIAG_TOKEN || url.searchParams.get('token') !== env.DIAG_TOKEN) return new Response('no', { status: 403 });
      if (url.pathname === '/diag') {
        const out = []; let cursor;
        do {
          const page = await env.STATS.list({ prefix: 'd:', cursor });
          for (const k of page.keys) out.push({ key: k.name, ...k.metadata });
          cursor = page.list_complete ? undefined : page.cursor;
        } while (cursor);
        if (env.DB) {
          const rows = await env.DB.prepare('SELECT rowid AS n, ts, id, session, kind, bytes, country FROM diag_logs ORDER BY ts').all();
          for (const r of rows.results ?? []) out.push({ key: 'l:' + new Date(r.ts).toISOString().replace(/[:.]/g, '-') + ':' + r.id.slice(0, 8) + ':' + r.kind + ':' + r.n, id: r.id, session: r.session, kind: r.kind, bytes: r.bytes, country: r.country });
        }
        return new Response(JSON.stringify(out, null, 1), { headers: { 'content-type': 'application/json' } });
      }
      const dkey = decodeURIComponent(url.pathname.slice(6));
      if (dkey.startsWith('l:') && env.DB) {
        const n = parseInt(dkey.slice(dkey.lastIndexOf(':') + 1), 10);
        const row = Number.isInteger(n) ? await env.DB.prepare('SELECT body FROM diag_logs WHERE rowid = ?').bind(n).first() : null;
        return row ? new Response(row.body, { headers: { 'content-type': 'text/plain; charset=utf-8' } }) : new Response('none', { status: 404 });
      }
      const v = await env.STATS.get(decodeURIComponent(url.pathname.slice(6)), 'arrayBuffer');
      return v ? new Response(v) : new Response('none', { status: 404 });
    }
    if (request.method === 'GET' && url.pathname === '/stats') {
      if (!env.STATS_TOKEN || url.searchParams.get('token') !== env.STATS_TOKEN) return new Response('no', { status: 403 });
      const out = { users: 0, active7: 0, active30: 0, country: {}, lang: {}, version: {}, device: {} };
      const now = Date.now();
      let cursor;
      do {
        const page = await env.STATS.list({ prefix: 'u:', cursor });
        for (const k of page.keys) {
          const r = await env.STATS.get(k.name, 'json');
          if (!r) continue;
          out.users++;
          if (now - r.last < 7 * DAY) out.active7++;
          if (now - r.last < 30 * DAY) out.active30++;
          const bump = (m, v) => { if (v) m[v] = (m[v] ?? 0) + 1; };
          bump(out.country, r.country || r.region);
          bump(out.lang, r.lang);
          bump(out.version, r.version);
          for (const d of new Set(r.devices ?? [])) bump(out.device, d);
        }
        cursor = page.list_complete ? undefined : page.cursor;
      } while (cursor);
      return new Response(JSON.stringify(out, null, 2), { headers: { 'content-type': 'application/json' } });
    }
    return new Response('SDRCrew', { status: 404 });
  },
};
