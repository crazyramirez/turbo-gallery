'use strict';
/* Backend simulado: solo se usa al abrir la interfaz en un navegador normal (para probar el diseño).
   Parámetros: ?state=none|locked|empty  ?n=3000  ?fast=1 */
window.MockBackend = {
  create() {
    const q = new URLSearchParams(location.search);
    const listeners = [];
    const emit = (m) => setTimeout(() => listeners.forEach((f) => f(JSON.parse(JSON.stringify(m)))), 0);
    const N = +(q.get('n') || 2400);
    const fast = q.get('fast') === '1';
    // ?demo=N: fotos de ejemplo en demo/d00.jpg … (solo para capturas; no se incluyen en la app)
    const demo = +(q.get('demo') || 0);
    const items = [];
    let mockDeleted = [];
    let seed = 7;
    const rnd = () => ((seed = (seed * 16807) % 2147483647) / 2147483647);
    const now = Date.now();
    for (let i = 0; i < N; i++) {
      // más densidad en lo reciente
      const age = Math.pow(rnd(), 2.2) * 730 * 864e5;
      const t = now - age - rnd() * 3600e3;
      const r = rnd();
      const k = r < 0.12 ? 'v' : 'p';
      const sh = k === 'p' && r > 0.92;
      const num = String(1000 + i).padStart(4, '0');
      const ext = k === 'v' ? 'MOV' : sh ? 'PNG' : 'HEIC';
      items.push({
        id: 'm' + i, n: `IMG_${num}.${ext}`, f: `${100 + Math.floor(i / 1000)}APPLE`,
        s: k === 'v' ? Math.round(8e6 + rnd() * 380e6) : Math.round(sh ? 6e5 + rnd() * 2e6 : 1.4e6 + rnd() * 3e6),
        t: Math.round(t), k, sh, ed: rnd() < 0.04, fv: rnd() < 0.08, lv: k === 'p' && !sh && rnd() < 0.55 ? 'mv' + i : undefined,
        ls: 2.5e6, th: false, dl: rnd() < 0.15 && age > 40 * 864e5,
      });
    }
    const thumbs = new Set();
    const settings = { dest: 'C:\\Users\\Pruebas\\Pictures\\iPhone', layout: 'ym', naming: 'orig', live: true, heic: 'keep', tile: 150, range: '1m', type: 'all', hideDone: false, sort: 'desc', openWhenDone: false, autoStart: true, tipDismissed: !!demo, customFrom: '', customTo: '' };
    if (demo) { settings.dest = 'C:\\Users\\Ana\\Pictures\\iPhone'; if (q.get('theme')) settings.theme = q.get('theme'); }
    const status = { type: 'status', state: 'scanning', name: demo ? 'iPhone de Ana' : 'iPhone de Pruebas', model: 'iPhone 15 Pro', battery: 76, serial: 'x', lastSync: now - 9 * 864e5 };
    let dlTimer = 0, cancel = false, prevTimer = 0;

    const hue = (id) => { let h = 0; for (const c of id) h = (h * 31 + c.charCodeAt(0)) % 360; return h; };
    function svgFor(id, big) {
      if (demo) return `demo/d${String((+id.slice(1) * 11 + 5) % demo).padStart(2, '0')}.${big ? 'png' : 'jpg'}`;
      const h = hue(id), it = items.find((x) => x.id === id);
      const w = big ? 1600 : 200, hh = big ? 1200 : 200;
      const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${hh}" viewBox="0 0 200 ${big ? 150 : 200}"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="hsl(${h},70%,62%)"/><stop offset="1" stop-color="hsl(${(h + 60) % 360},65%,32%)"/></linearGradient></defs><rect width="200" height="200" fill="url(#g)"/><circle cx="${140 + (h % 30)}" cy="55" r="18" fill="hsl(${(h + 180) % 360},90%,75%)" opacity=".9"/><path d="M0 ${big ? 150 : 200} L60 ${big ? 80 : 110} L100 ${big ? 120 : 160} L140 ${big ? 90 : 120} L200 ${big ? 150 : 200}Z" fill="rgba(0,0,0,.28)"/>${it && it.k === 'v' ? '<circle cx="100" cy="100" r="0" />' : ''}</svg>`;
      return 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(svg);
    }

    function start() {
      emit({ type: 'init', settings, version: demo ? '1.8.2' : '1.0.0 (simulación)' });
      const st = q.get('state');
      if (st === 'none') { emit({ type: 'status', state: 'none' }); return; }
      if (st === 'locked') { emit({ ...status, state: 'locked' }); return; }
      emit({ type: 'status', state: '' });
      setTimeout(() => {
        emit(status);
        if (st === 'empty') { emit({ type: 'scan', active: false, count: 0 }); emit({ ...status, state: 'ready' }); return; }
        const sorted = [...items].sort((a, b) => b.t - a.t);
        let i = 0;
        const step = () => {
          const batch = sorted.slice(i, i + (fast ? 5000 : 260));
          i += batch.length;
          emit({ type: 'items', reset: false, items: batch });
          emit({ type: 'scan', active: i < N, count: i, total: i, folder: Math.floor(i / N * 3), folders: 3 });
          if (i < N) setTimeout(step, fast ? 0 : 160);
          else emit({ ...status, state: 'ready' });
        };
        step();
      }, fast ? 0 : 700);
    }

    function want(visible, ahead) {
      const todo = [...visible, ...ahead.slice(0, 80)].filter((id) => !thumbs.has(id));
      let k = 0;
      const tick = () => {
        const chunk = todo.slice(k, k + 12); k += 12;
        if (!chunk.length) return;
        chunk.forEach((id) => thumbs.add(id));
        emit({ type: 'thumbs', ok: chunk, fail: chunk.filter((id) => id.endsWith('77')) });
        setTimeout(tick, fast ? 0 : 60);
      };
      tick();
    }

    function download(ids) {
      cancel = false;
      const list = ids.map((id) => items.find((x) => x.id === id)).filter(Boolean);
      const total = list.reduce((a, x) => a + x.s + (settings.live && x.lv ? x.ls : 0), 0);
      let i = 0, done = 0, saved = 0, skipped = 0;
      const t0 = Date.now();
      const speed = 32e6;
      clearInterval(dlTimer);
      dlTimer = setInterval(() => {
        if (cancel) { clearInterval(dlTimer); emit({ type: 'dl', phase: 'cancelled', saved, skipped, failed: [], bytes: done, elapsed: Date.now() - t0, dest: settings.dest }); return; }
        let budget = speed * 0.2 * (fast ? 50 : 1);
        while (budget > 0 && i < list.length) {
          const it = list[i];
          const sz = it.s + (settings.live && it.lv ? it.ls : 0);
          budget -= sz; done += sz;
          if (it.dl) skipped++; else saved++;
          it.dl = true;
          emit({ type: 'dlItem', id: it.id });
          i++;
        }
        if (i >= list.length) {
          clearInterval(dlTimer);
          emit({ type: 'dl', phase: 'done', n: list.length, saved, skipped, failed: [], errors: [], bytes: done, elapsed: Date.now() - t0, dest: settings.dest, last: settings.dest + '\\IMG_0001.HEIC', lastSync: Date.now() });
          return;
        }
        emit({ type: 'dl', phase: 'run', i: i + 1, n: list.length, name: list[i].n, bytes: done, total, speed, eta: (total - done) / speed, saved, skipped, failed: 0 });
      }, 200);
    }

    function preview(id) {
      clearInterval(prevTimer);
      if (!id) return;
      let p = 0;
      prevTimer = setInterval(() => {
        p += 0.2;
        if (p < 1) { emit({ type: 'previewProgress', id, pct: p }); return; }
        clearInterval(prevTimer);
        const it = items.find((x) => x.id === id);
        emit({ type: 'preview', id, url: svgFor(id, true), path: 'C:\\temp\\' + id, kind: it && it.k === 'v' ? 'p' : 'p' });
      }, fast ? 1 : 120);
    }

    return {
      on: (fn) => listeners.push(fn),
      thumbUrl: (id) => svgFor(id, false),
      send(type, data = {}) {
        switch (type) {
          case 'ready': start(); break;
          case 'want': want(data.visible, data.ahead); break;
          case 'download': download(data.ids); break;
          case 'cancel': cancel = true; break;
          case 'preview': preview(data.id); break;
          case 'saveSettings': Object.assign(settings, data.settings); break;
          case 'pickFolder': settings.dest = 'D:\\Fotos\\iPhone'; emit({ type: 'init', settings, version: demo ? '1.8.2' : '1.0.0 (simulación)' }); break;
          case 'rescan': status.state = 'scanning'; emit(status); setTimeout(() => { emit({ type: 'scan', active: false, count: N }); emit({ ...status, state: 'ready' }); }, 800); break;
          case 'icloudState': emit({ type: 'icloudAcct', state: 'busy' }); setTimeout(() => emit({ type: 'icloudAcct', state: demo ? 'ok' : 'login', name: 'Ana García', email: 'ana@icloud.com' }), 500); break;
          case 'icloudLogin': emit({ type: 'icloudAcct', state: 'busy' }); setTimeout(() => emit({ type: 'icloudAcct', state: 'ok', name: 'Ana García', email: 'ana@icloud.com' }), 900); break;
          case 'manage': {
            // Simula las fases reales: buscar → conectar → tandas de 10 (~350 ms cada una) → resultado.
            const ids = data.ids || [];
            const list = data.action === 'undelete' ? mockDeleted.map((i) => i.id) : ids;
            const total = list.length, a = data.action, step = Math.max(10, Math.round(total / 20));
            const finish = () => {
              if (a === 'delete') { mockDeleted = items.filter((i) => ids.includes(i.id)); emit({ type: 'remove', ids }); emit({ type: 'managed', action: a, ok: total }); }
              else if (a === 'undelete') { emit({ type: 'items', reset: false, items: mockDeleted }); emit({ type: 'managed', action: a, ok: total }); mockDeleted = []; }
              else { for (const it of items) if (ids.includes(it.id)) it.fv = a === 'fav'; emit({ type: 'managed', action: a, ok: total }); }
            };
            if (a !== 'undelete') emit({ type: 'manageProg', action: a, phase: 'find', done: 0, total });
            setTimeout(() => emit({ type: 'manageProg', action: a, phase: 'login', done: 0, total }), 500);
            let done = 0;
            const tick = () => {
              emit({ type: 'manageProg', action: a, phase: 'run', done, total });
              if (done >= total) return setTimeout(finish, 200);
              done = Math.min(total, done + step);
              setTimeout(tick, 350 + rnd() * 250);
            };
            setTimeout(tick, 1100);
            break;
          }
          case 'icloudLogout': emit({ type: 'icloudAcct', state: 'busy' }); setTimeout(() => emit({ type: 'icloudAcct', state: 'login' }), 700); break;
          case 'checkUpdate': {
            const cur = demo ? '1.7.3' : '1.0.0';
            emit({ type: 'update', state: 'checking', current: cur });
            let pct = 0;
            const tick = setInterval(() => {
              pct += 25;
              if (pct > 100) { clearInterval(tick); emit({ type: 'update', state: 'ready', current: cur, version: '1.8.2' }); }
              else emit({ type: 'update', state: 'downloading', current: cur, version: '1.8.2', pct });
            }, 300);
            break;
          }
          default: console.log('[mock]', type, data);
        }
      },
    };
  },
};
