'use strict';
/* Turbo Gallery — interfaz. Habla con el backend C# por WebView2 (o con mock.js en un navegador). */

const $ = (s, el = document) => el.querySelector(s);
const el = (tag, cls, html) => { const e = document.createElement(tag); if (cls) e.className = cls; if (html != null) e.innerHTML = html; return e; };
const icon = (id) => `<svg><use href="#${id}"/></svg>`;

const webview = window.chrome && window.chrome.webview;
// Mac: la ventana nativa (Photino/WKWebView) habla con texto por window.external.
const photino = !webview && window.external && typeof window.external.sendMessage === 'function';
const thumbUrl = (id, hq) => `thumbs/${id}${hq ? '_hq' : ''}.jpg`;
const api = webview
  ? {
      send: (type, data = {}) => webview.postMessage({ type, ...data }),
      on: (fn) => webview.addEventListener('message', (e) => fn(e.data)),
      thumbUrl,
    }
  : photino
  ? {
      send: (type, data = {}) => window.external.sendMessage(JSON.stringify({ type, ...data })),
      on: (fn) => window.external.receiveMessage((s) => fn(JSON.parse(s))),
      thumbUrl,
    }
  : window.MockBackend.create();
/** Sistema del backend ('win' o 'mac'): cambia algunos textos y opciones. */
let PLATFORM = 'win';
const isMac = () => PLATFORM === 'mac';
const openWith = () => (isMac() ? 'Abrir con la app del Mac' : 'Abrir con Windows');
function applyPlatform(p) {
  PLATFORM = p || 'win';
  document.documentElement.dataset.os = PLATFORM;
  $('#lbOpen span').textContent = openWith();
  const od = $('#setOpenDone').closest('.row-switch').querySelector('small');
  od.textContent = isMac() ? 'Muestra las fotos en el Finder' : 'Muestra las fotos en el Explorador';
  $('#setAuto').closest('.row-switch').querySelector('small').textContent = isMac()
    ? 'Se queda en la barra de menús y se abre sola al enchufarlo'
    : 'Se queda junto al reloj y se abre sola al enchufarlo';
}

// ---------------- formato ----------------
const nf = new Intl.NumberFormat('es-ES');
const fmtDay = new Intl.DateTimeFormat('es-ES', { weekday: 'long', day: 'numeric', month: 'long' });
const fmtDayY = new Intl.DateTimeFormat('es-ES', { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' });
const fmtMonth = new Intl.DateTimeFormat('es-ES', { month: 'long', year: 'numeric' });
const fmtFull = new Intl.DateTimeFormat('es-ES', { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric', hour: '2-digit', minute: '2-digit' });
const fmtShort = new Intl.DateTimeFormat('es-ES', { day: 'numeric', month: 'short' });
const cap = (s) => s.charAt(0).toUpperCase() + s.slice(1);
function bytes(b) {
  if (b >= 1073741824) return (b / 1073741824).toLocaleString('es-ES', { maximumFractionDigits: 1 }) + ' GB';
  if (b >= 1048576) return (b / 1048576).toLocaleString('es-ES', { maximumFractionDigits: b >= 104857600 ? 0 : 1 }) + ' MB';
  return Math.max(1, Math.round(b / 1024)) + ' KB';
}
function dur(sec) {
  sec = Math.max(0, Math.round(sec));
  if (sec < 60) return `${sec} s`;
  const m = Math.floor(sec / 60), s = sec % 60;
  if (m < 60) return s && m < 10 ? `${m} min ${s} s` : `${m} min`;
  const h = Math.floor(m / 60);
  return `${h} h ${m % 60} min`;
}
function ago(ms) {
  const d = (Date.now() - ms) / 1000;
  if (d < 90) return 'hace un momento';
  if (d < 3600) return `hace ${Math.round(d / 60)} min`;
  if (d < 86400) return `hace ${Math.round(d / 3600)} h`;
  const days = Math.round(d / 86400);
  return days === 1 ? 'ayer' : `hace ${days} días`;
}
const plural = (n, one, many) => `${nf.format(n)} ${n === 1 ? one : many}`;
const startOfDay = (t) => { const d = new Date(t); d.setHours(0, 0, 0, 0); return d.getTime(); };
const dayKey = (t) => { const d = new Date(t); return d.getFullYear() * 10000 + (d.getMonth() + 1) * 100 + d.getDate(); };

// ---------------- estado ----------------
const S = {
  settings: { tile: 150, range: '1m', type: 'all', hideDone: false, sort: 'desc', layout: 'ym', naming: 'orig', heic: 'keep', live: true, autoStart: true, openWhenDone: false, tipDismissed: false, theme: 'auto', customFrom: '', customTo: '', dest: '' },
  status: { state: '' },
  busy: new Set(),   // fotos que se están borrando ahora
  map: new Map(),
  all: [],
  view: [],
  groups: [],
  sel: new Set(),
  thumbs: new Set(),
  hq: new Set(),
  cloud: { state: 'off', n: 0 },
  fail: new Set(),
  counts: {},
  scan: { active: false },
  dl: null,
  anchor: -1,
  dirty: { items: true, filter: true, layout: true },
};

const RANGES = [
  { id: 'last', label: 'Desde la última descarga' },
  { id: '24h', label: '24 h' },
  { id: '48h', label: '48 h' },
  { id: '1w', label: '1 semana' },
  { id: '2w', label: '2 semanas' },
  { id: '1m', label: '1 mes' },
  { id: '3m', label: '3 meses' },
  { id: '6m', label: '6 meses' },
  { id: '1y', label: '1 año' },
  { id: 'all', label: 'Desde siempre' },
  { id: 'custom', label: 'Fechas…' },
];
const RANGE_NAMES = { last: 'desde tu última descarga', '24h': 'en las últimas 24 horas', '48h': 'en las últimas 48 horas', '1w': 'en la última semana', '2w': 'en las últimas 2 semanas', '1m': 'en el último mes', '3m': 'en los últimos 3 meses', '6m': 'en los últimos 6 meses', '1y': 'en el último año', all: 'en el iPhone', custom: 'entre esas fechas' };

function bounds(id) {
  const now = Date.now();
  const back = (m) => { const d = new Date(); d.setMonth(d.getMonth() - m); return d.getTime(); };
  switch (id) {
    case 'last': return [S.status.lastSync || 0, Infinity];
    case '24h': return [now - 864e5, Infinity];
    case '48h': return [now - 2 * 864e5, Infinity];
    case '1w': return [now - 7 * 864e5, Infinity];
    case '2w': return [now - 14 * 864e5, Infinity];
    case '1m': return [back(1), Infinity];
    case '3m': return [back(3), Infinity];
    case '6m': return [back(6), Infinity];
    case '1y': return [back(12), Infinity];
    case 'custom': {
      const f = S.settings.customFrom ? new Date(S.settings.customFrom + 'T00:00:00').getTime() : -Infinity;
      const t = S.settings.customTo ? new Date(S.settings.customTo + 'T23:59:59.999').getTime() : Infinity;
      return [f, t];
    }
    default: return [-Infinity, Infinity];
  }
}
const typeOk = (it, type) => type === 'all' || (type === 'p' ? it.k === 'p' : type === 'v' ? it.k === 'v' : type === 'fav' ? !!it.fv : it.sh);
/** Solo en iCloud (fototeca del iPhone): se ve, pero no baja por cable. */
const isIc = (it) => it.src === 'ic';
// Lo de iCloud baja igual que lo del iPhone (con la sesión de iCloud de la app).
const canDl = () => true;
const itemBytes = (it) => it.s + (S.settings.live && it.lv ? it.ls || 0 : 0);

// ---------------- DOM ----------------
const scroller = $('#scroller'), canvas = $('#canvas'), marquee = $('#marquee'), emptyEl = $('#empty');

let raf = 0;
function schedule(what) {
  if (what) S.dirty[what] = true;
  if (!raf) raf = requestAnimationFrame(update);
}
function update() {
  raf = 0;
  const d = S.dirty;
  if (d.items) {
    // Una foto que está en el iPhone y también en iCloud se muestra una sola vez (la del iPhone).
    const all = [...S.map.values()], onPhone = new Map();
    for (const it of all) if (!it.src) { const k = it.n.toUpperCase(); if (!onPhone.has(k)) onPhone.set(k, []); onPhone.get(k).push(it.t); }
    S.all = all.filter((it) => !(it.src && (onPhone.get(it.n.toUpperCase()) || []).some((t) => Math.abs(t - it.t) < 36 * 3600e3)))
      .sort((a, b) => b.t - a.t);
    d.items = false; d.filter = true; d.counts = true;
  }
  if (d.counts) { computeCounts(); renderRanges(); d.counts = false; }
  if (d.filter) { filter(); d.filter = false; d.layout = true; }
  if (d.layout) { layout(); d.layout = false; }
  render();
  updateBar();
  updateEmpty();
}

function filter() {
  const [from, to] = bounds(S.settings.range);
  const { type, hideDone } = S.settings;
  const v = [];
  for (const it of S.all) {
    if (it.t < from || it.t > to) continue;
    if (!typeOk(it, type)) continue;
    if (hideDone && it.dl && !S.dl) continue;
    if (S.settings.showCloud === false && isIc(it)) continue;
    v.push(it);
  }
  if (S.settings.sort === 'asc') v.reverse();
  S.view = v;
  // La selección se queda solo con lo que se ve.
  if (S.sel.size) {
    const vis = new Set(v.map((i) => i.id));
    for (const id of S.sel) if (!vis.has(id)) S.sel.delete(id);
  }
  // Grupos por día
  const g = [];
  let cur = null;
  v.forEach((it, i) => {
    const k = dayKey(it.t);
    if (!cur || cur.key !== k) { cur = { key: k, t: it.t, start: i, end: i, bytes: 0, n: 0 }; g.push(cur); }
    cur.end = i + 1; cur.bytes += itemBytes(it); cur.n++;
  });
  S.groups = g;
  S.anchor = -1;
}

function computeCounts() {
  const { type, hideDone } = S.settings;
  const c = {};
  const b = RANGES.map((r) => [r.id, bounds(r.id)]);
  for (const [id] of b) c[id] = 0;
  for (const it of S.all) {
    if (!typeOk(it, type)) continue;
    if (hideDone && it.dl) continue;
    if (S.settings.showCloud === false && isIc(it)) continue;
    for (const [id, [f, t]] of b) if (it.t >= f && it.t <= t) c[id]++;
  }
  S.counts = c;
}

function renderRanges() {
  const box = $('#ranges');
  const connected = ['scanning', 'ready'].includes(S.status.state);
  box.innerHTML = '';
  for (const r of RANGES) {
    if (r.id === 'last' && !S.status.lastSync) continue;
    const b = el('button', 'chip');
    b.dataset.range = r.id;
    let label = r.label;
    if (r.id === 'custom' && S.settings.range === 'custom' && (S.settings.customFrom || S.settings.customTo)) {
      const f = S.settings.customFrom ? fmtShort.format(new Date(S.settings.customFrom + 'T12:00')) : '…';
      const t = S.settings.customTo ? fmtShort.format(new Date(S.settings.customTo + 'T12:00')) : 'hoy';
      label = `${f} – ${t}`;
    }
    const n = S.counts[r.id] || 0;
    b.innerHTML = (r.id === 'custom' ? icon('i-cal') : '') + `<span>${label}</span>` + (hasLib() && r.id !== 'custom' ? `<span class="n">${nf.format(n)}</span>` : '');
    if (r.id === 'last') { b.classList.add('new'); b.title = 'Lo que hiciste o guardaste después de tu última descarga: ' + new Date(S.status.lastSync).toLocaleString('es-ES'); }
    if (hasLib() && n === 0 && r.id !== 'custom' && r.id !== 'all') b.classList.add('zero');
    if (S.settings.range === r.id) b.classList.add('on');
    box.appendChild(b);
  }
}
$('#ranges').addEventListener('click', (e) => {
  const b = e.target.closest('.chip'); if (!b) return;
  setRange(b.dataset.range);
});
function setRange(id) {
  S.settings.range = id;
  $('#custom').hidden = id !== 'custom';
  if (id === 'custom' && !S.settings.customFrom) {
    const d = new Date(); d.setMonth(d.getMonth() - 1);
    S.settings.customFrom = d.toISOString().slice(0, 10);
    $('#cFrom').value = S.settings.customFrom;
  }
  save(); scroller.scrollTop = 0;
  schedule('counts'); schedule('filter');
}
$('#cFrom').addEventListener('change', (e) => { S.settings.customFrom = e.target.value; save(); schedule('counts'); schedule('filter'); });
$('#cTo').addEventListener('change', (e) => { S.settings.customTo = e.target.value; save(); schedule('counts'); schedule('filter'); });

$('#types').addEventListener('click', (e) => {
  const b = e.target.closest('button'); if (!b) return;
  S.settings.type = b.dataset.type; syncControls(); save(); scroller.scrollTop = 0;
  schedule('counts'); schedule('filter');
});
$('#showCloud').addEventListener('change', (e) => { S.settings.showCloud = e.target.checked; save(); schedule('counts'); schedule('filter'); });
$('#hideDone').addEventListener('change', (e) => { S.settings.hideDone = e.target.checked; save(); schedule('counts'); schedule('filter'); });
$('#btnSort').addEventListener('click', () => { S.settings.sort = S.settings.sort === 'asc' ? 'desc' : 'asc'; syncControls(); save(); scroller.scrollTop = 0; schedule('filter'); });
$('#tile').addEventListener('input', (e) => {
  // Mantiene a la vista la misma zona al cambiar el tamaño.
  const ratio = scroller.scrollTop / Math.max(1, L.height);
  S.settings.tile = +e.target.value; layout(); scroller.scrollTop = ratio * L.height; render(); save();
});

// ---------------- apariencia ----------------
const darkMq = matchMedia('(prefers-color-scheme: dark)');
let lastMode = '';
function applyTheme() {
  const t = S.settings.theme || 'auto';
  const mode = t === 'auto' ? (darkMq.matches ? 'dark' : 'light') : t;
  document.documentElement.dataset.mode = mode;
  if (mode !== lastMode) { lastMode = mode; api.send('theme', { dark: mode === 'dark' }); }
}
darkMq.addEventListener('change', applyTheme);

function syncControls() {
  const s = S.settings;
  for (const b of $('#types').children) b.classList.toggle('on', b.dataset.type === s.type);
  $('#hideDone').checked = !!s.hideDone;
  $('#showCloud').checked = s.showCloud !== false;
  $('#sortLabel').textContent = s.sort === 'asc' ? 'Antiguas primero' : 'Recientes primero';
  $('#tile').value = s.tile;
  $('#custom').hidden = s.range !== 'custom';
  $('#cFrom').value = s.customFrom || '';
  $('#cTo').value = s.customTo || '';
  $('#destPath').textContent = s.dest || '';
  $('#btnDest').title = 'Cambiar carpeta de destino\n' + (s.dest || '');
  $('#setDest').textContent = s.dest || '';
  for (const box of document.querySelectorAll('.choices, .theme-pick')) {
    const key = box.dataset.setting;
    for (const r of box.querySelectorAll('input')) r.checked = r.value === s[key];
  }
  applyTheme();
  $('#setLive').checked = !!s.live;
  $('#setOrig').checked = !!s.origToo;
  $('#setICloud').checked = s.icloud !== false;
  $('#setAuto').checked = s.autoStart !== false;
  $('#setOpenDone').checked = !!s.openWhenDone;
  $('#setUpdate').checked = s.autoUpdate !== false;
}

let saveT = 0;
function save() {
  clearTimeout(saveT);
  saveT = setTimeout(() => {
    const { win, ...rest } = S.settings;
    api.send('saveSettings', { settings: rest });
  }, 250);
}

// ---------------- rejilla virtual ----------------
const PAD = 28, GAP = 4, HEAD = 52, GROUP_GAP = 14;
let L = { rows: [], height: 0, cols: 1, size: 150 };
function layout() {
  const W = Math.max(200, scroller.clientWidth - PAD * 2);
  const target = S.settings.tile;
  const cols = Math.max(2, Math.floor((W + GAP) / (target + GAP)));
  const size = Math.floor((W - GAP * (cols - 1)) / cols);
  const rows = [];
  let y = 0;
  for (const g of S.groups) {
    rows.push({ h: true, y, g, hh: HEAD });
    y += HEAD;
    for (let i = g.start; i < g.end; i += cols) {
      rows.push({ h: false, y, g, start: i, end: Math.min(g.end, i + cols), hh: size });
      y += size + GAP;
    }
    y += GROUP_GAP;
  }
  L = { rows, height: y + 30, cols, size };
  canvas.style.height = L.height + 'px';
  // El corazón de favorita crece y mengua con la miniatura.
  canvas.style.setProperty('--fav', Math.round(Math.min(48, Math.max(18, size * 0.14))) + 'px');
}

function firstRow(y) {
  const r = L.rows;
  let lo = 0, hi = r.length - 1, ans = r.length;
  while (lo <= hi) {
    const m = (lo + hi) >> 1;
    if (r[m].y + r[m].hh >= y) { ans = m; hi = m - 1; } else lo = m + 1;
  }
  return ans;
}

const thumbSrc = (id) => api.thumbUrl(id, S.hq.has(id));
const isConnected = () => ['scanning', 'ready'].includes(S.status.state);
// Hay algo que enseñar: el iPhone conectado o fotos de iCloud.
const hasLib = () => isConnected() || S.map.size > 0;

// La miniatura del iPhone viene sin girar. El giro real (EXIF) llega al leer la foto;
// mientras tanto se deduce de las fotos vecinas hechas en los mismos segundos.
const ROT = { 3: '180deg', 4: '180deg', 5: '270deg', 6: '90deg', 7: '90deg', 8: '270deg' };
function orientOf(it, i) {
  if (it.o) return it.o;
  if (it.k !== 'p' || it.sh || i == null) return 0;
  let prev = null, next = null;
  for (let j = i - 1; j >= Math.max(0, i - 8); j--) { const n = S.view[j]; if (n.k === 'p' && !n.sh && n.o) { prev = n; break; } }
  for (let j = i + 1; j < Math.min(S.view.length, i + 9); j++) { const n = S.view[j]; if (n.k === 'p' && !n.sh && n.o) { next = n; break; } }
  const near = (n, s) => n && Math.abs(n.t - it.t) < s * 1000;
  if (near(prev, 90) && near(next, 90)) return prev.o === next.o ? prev.o : 0;
  const one = near(prev, 30) ? prev : near(next, 30) ? next : null;
  return one ? one.o : 0;
}
// Vista ampliada: la miniatura de fondo, girada y con el hueco ajustado (ancho ↔ alto).
function lbRot(it) {
  const r = S.hq.has(it.id) ? '' : (ROT[orientOf(it, S.view.indexOf(it))] || '');
  const st = lbThumb.style;
  st.rotate = r;
  if (r === '90deg' || r === '270deg') {
    const box = lbThumb.parentElement.getBoundingClientRect();
    st.width = box.height + 'px'; st.height = box.width + 'px';
    st.left = (box.width - box.height) / 2 + 'px'; st.top = (box.height - box.width) / 2 + 'px';
  } else { st.width = st.height = st.left = st.top = ''; }
}
function applyRot(img, it, i) {
  const r = S.hq.has(it.id) ? '' : (ROT[orientOf(it, i)] || '');
  if (img.style.rotate !== r) img.style.rotate = r;
}
const live = new Map();   // clave -> elemento
const pool = { t: [], h: [] };
function tileEl() {
  const e = pool.t.pop();
  if (e) return e;
  const t = el('div', 'tile');
  t.innerHTML = `<div class="ph"></div><img alt="" decoding="async" draggable="false"><span class="chk">${icon('i-check')}</span>` +
    `<span class="badge b-cloud" title="En iCloud (no está en el iPhone)">${icon('i-cloud')}</span><span class="badge b-live" title="Live Photo">${icon('i-live')}</span><span class="badge b-vid">${icon('i-play')}<span></span></span><span class="b-fav" title="Favorita en el iPhone">${icon('i-heart')}</span>` +
    `<span class="badge b-dl" title="Ya está en el PC">${icon('i-check')}</span><button class="zbtn" title="Ver en grande">${icon('i-expand')}</button><span class="t-busy"></span>`;
  const img = t.children[1];
  img.addEventListener('load', () => t.classList.add('loaded'));
  img.addEventListener('error', () => { if (img.getAttribute('src')) { t.classList.add('fail'); } });
  return t;
}
function headEl() {
  return pool.h.pop() || el('div', 'ghead', '<span class="gl"></span><span class="gs"></span><span class="gc"></span><button class="gsel"></button>');
}

let lastWant = '';
function render() {
  const top = scroller.scrollTop, vh = scroller.clientHeight;
  const over = Math.max(400, vh * 0.6);
  const seen = new Set();
  const visible = [];   // { id, d }: d = distancia al centro de la pantalla
  const hqWant = [];
  // ¿Hacia dónde se mueve? Lo que viene en esa dirección se pide antes.
  const dir = top > (render.lastTop ?? top) ? 1 : top < (render.lastTop ?? top) ? -1 : (render.dir || 1);
  render.lastTop = top; render.dir = dir;
  const cy = top + vh / 2, cx = scroller.clientWidth / 2;
  let firstIdx = -1, lastIdx = -1;
  const { size, cols } = L;
  for (let r = firstRow(top - over); r < L.rows.length; r++) {
    const row = L.rows[r];
    if (row.y > top + vh + over) break;
    const inView = row.y + row.hh >= top && row.y <= top + vh;
    if (row.h) {
      const key = 'h' + row.g.key;
      seen.add(key);
      let h = live.get(key);
      if (!h) { h = headEl(); live.set(key, h); canvas.appendChild(h); }
      h.style.transform = `translateY(${row.y}px)`;
      fillHead(h, row.g);
      continue;
    }
    for (let i = row.start; i < row.end; i++) {
      const it = S.view[i];
      seen.add(it.id);
      let t = live.get(it.id);
      if (!t) { t = tileEl(); live.set(it.id, t); canvas.appendChild(t); t.dataset.id = ''; }
      const c = i - row.start;
      t.style.cssText = `width:${size}px;height:${size}px;transform:translate(${PAD + c * (size + GAP)}px,${row.y}px)`;
      fillTile(t, it, i);
      if (inView) {
        if (firstIdx < 0) firstIdx = i;
        lastIdx = i;
        if (!S.thumbs.has(it.id) && !S.hq.has(it.id) && !S.fail.has(it.id))
          visible.push({ id: it.id, d: Math.abs(row.y + size / 2 - cy) + 0.3 * Math.abs(PAD + c * (size + GAP) + size / 2 - cx) });
        if (it.k === 'p' && !S.hq.has(it.id) && L.size > 120) hqWant.push(it.id);
      }
    }
  }
  for (const [k, e] of live) {
    if (seen.has(k)) continue;
    live.delete(k);
    e.remove();
    if (e.classList.contains('ghead')) pool.h.push(e); else { const img = e.children[1]; img.removeAttribute('src'); e.className = 'tile'; pool.t.push(e); }
  }
  // Miniaturas: primero lo visible desde el centro (donde se mira) hacia fuera,
  // luego lo que viene en la dirección del movimiento y después lo del otro lado.
  const visIds = visible.sort((a, b) => a.d - b.d).map((x) => x.id);
  const ahead = [];
  if (lastIdx >= 0) {
    const down = () => { for (let i = lastIdx + 1, n = 0; i < S.view.length && n < 260; i++) { const id = S.view[i].id; if (!S.thumbs.has(id) && !S.fail.has(id)) { ahead.push(id); n++; } } };
    const up = () => { for (let i = firstIdx - 1, n = 0; i >= 0 && n < (dir < 0 ? 260 : 80); i--) { const id = S.view[i].id; if (!S.thumbs.has(id) && !S.fail.has(id)) { ahead.push(id); n++; } } };
    if (dir < 0) { up(); down(); } else { down(); up(); }
  }
  // Versión nítida también para las fotos que vienen justo después.
  const hqAhead = [];
  if (lastIdx >= 0 && L.size > 120) for (let i = lastIdx + 1; i < S.view.length && hqAhead.length < 60; i++) { const it = S.view[i]; if (it.k === 'p' && !S.hq.has(it.id)) hqAhead.push(it.id); }
  const key = visIds.join(',') + '|' + hqWant.join(',') + '|' + ahead.length + (ahead[0] || '');
  if (key !== lastWant) {
    lastWant = key;
    clearTimeout(render.wt);
    render.wt = setTimeout(() => api.send('want', { visible: visIds, ahead, hq: hqWant, hqAhead }), 40);
  }
}

function fillHead(h, g) {
  const now = Date.now();
  const diff = Math.round((startOfDay(now) - startOfDay(g.t)) / 864e5);
  const sameYear = new Date(g.t).getFullYear() === new Date().getFullYear();
  const full = cap((sameYear ? fmtDay : fmtDayY).format(new Date(g.t)));
  const label = diff === 0 ? 'Hoy' : diff === 1 ? 'Ayer' : full;
  const sub = diff <= 1 ? fmtDay.format(new Date(g.t)) : '';
  let all = true;
  for (let i = g.start; i < g.end; i++) if (!S.sel.has(S.view[i].id)) { all = false; break; }
  const [gl, gs, gc, gsel] = h.children;
  if (gl.textContent !== label) gl.textContent = label;
  gs.textContent = sub;
  gc.textContent = `· ${plural(g.n, 'elemento', 'elementos')} · ${bytes(g.bytes)}`;
  gsel.textContent = all ? 'Quitar' : 'Seleccionar';
  h.dataset.g = g.key;
}

function fillTile(t, it, i) {
  t.dataset.i = i;
  const sel = S.sel.has(it.id);
  if (t.dataset.id !== it.id) {
    t.dataset.id = it.id;
    t.dataset.ext = (it.n.split('.').pop() || '').toUpperCase();
    t.classList.remove('loaded', 'fail');
    const img = t.children[1];
    if (S.thumbs.has(it.id) || S.hq.has(it.id)) img.src = thumbSrc(it.id); else img.removeAttribute('src');
    t.querySelector('.b-vid span').textContent = it.k === 'v' ? bytes(it.s) : '';
    t.title = `${it.n} · ${bytes(itemBytes(it))}\n${cap(fmtFull.format(new Date(it.t)))}`;
  }
  applyRot(t.children[1], it, i);
  if (S.fail.has(it.id)) t.classList.add('fail');
  t.classList.toggle('sel', sel);
  t.classList.toggle('video', it.k === 'v');
  t.classList.toggle('live', !!it.lv);
  t.classList.toggle('cloud', it.src === 'c' || isIc(it));
  t.classList.toggle('fav', !!it.fv);
  t.classList.toggle('dl', !!it.dl);
  t.classList.toggle('busy', S.busy.has(it.id));
}

function refreshTile(id) {
  const t = live.get(id);
  if (!t) return;
  const it = S.map.get(id);
  if (!it) return;
  if (S.thumbs.has(id) || S.hq.has(id)) {
    const img = t.children[1], want = thumbSrc(id);
    if (img.getAttribute('src') !== want) {
      if (S.hq.has(id) && img.getAttribute('src')) {
        // Cambiar a la nítida sin parpadeo ni medio giro: girar cuando ya esté descodificada.
        const pre = new Image(); pre.src = want;
        pre.decode().catch(() => {}).then(() => { if (t.dataset.id === id) { img.src = want; applyRot(img, it, +t.dataset.i); } });
      } else img.src = want;
    }
  }
  applyRot(t.children[1], it, +t.dataset.i);
  if (S.fail.has(id)) t.classList.add('fail');
  t.classList.toggle('dl', !!it.dl);
}

new ResizeObserver(() => { const ratio = scroller.scrollTop / Math.max(1, L.height); layout(); scroller.scrollTop = ratio * L.height; render(); }).observe(scroller);

// burbuja con el mes al desplazarse
const bubble = $('#bubble');
let bubbleT = 0;
scroller.addEventListener('scroll', () => {
  render();
  const r = L.rows[firstRow(scroller.scrollTop + 10)];
  if (r && L.height > scroller.clientHeight * 2) {
    bubble.textContent = cap(fmtMonth.format(new Date(r.g.t)));
    const pct = scroller.scrollTop / Math.max(1, L.height - scroller.clientHeight);
    bubble.style.top = (12 + pct * (scroller.clientHeight - 50)) + 'px';
    bubble.classList.add('show');
    clearTimeout(bubbleT);
    bubbleT = setTimeout(() => bubble.classList.remove('show'), 900);
  }
}, { passive: true });

// ---------------- selección ----------------
function hit(x, y) {
  const r = L.rows[firstRow(y)];
  if (!r || r.h || y < r.y || y > r.y + L.size) return -1;
  const c = Math.floor((x - PAD) / (L.size + GAP));
  if (c < 0 || c >= L.cols) return -1;
  if (x - PAD - c * (L.size + GAP) > L.size) return -1;
  const i = r.start + c;
  return i < r.end ? i : -1;
}
function inRect(x1, y1, x2, y2) {
  const out = [];
  for (let r = firstRow(y1); r < L.rows.length; r++) {
    const row = L.rows[r];
    if (row.y > y2) break;
    if (row.h) continue;
    for (let i = row.start; i < row.end; i++) {
      const tx = PAD + (i - row.start) * (L.size + GAP);
      if (tx + L.size >= x1 && tx <= x2) out.push(i);
    }
  }
  return out;
}

let drag = null;
canvas.addEventListener('pointerdown', (e) => {
  if (e.button !== 0) return;
  if (e.target.closest('button')) return;
  const rc = canvas.getBoundingClientRect();
  const x = e.clientX - rc.left, y = e.clientY - rc.top;
  const idx = hit(x, y);
  drag = { x, y, cx: e.clientX, cy: e.clientY, idx, moved: false, shift: e.shiftKey, ctrl: e.ctrlKey, base: new Set(S.sel),
    mode: idx >= 0 && S.sel.has(S.view[idx].id) ? 'remove' : 'add', id: e.pointerId };
  canvas.setPointerCapture(e.pointerId);
});
canvas.addEventListener('pointermove', (e) => {
  if (!drag) return;
  drag.cx = e.clientX; drag.cy = e.clientY;
  if (!drag.moved && Math.hypot(e.clientX - (drag.x + canvas.getBoundingClientRect().left), e.clientY - (drag.y + canvas.getBoundingClientRect().top)) < 7) return;
  if (!drag.moved) { drag.moved = true; scroller.classList.add('selecting'); autoScroll(); }
  dragUpdate();
});
function dragUpdate() {
  const rc = canvas.getBoundingClientRect();
  const x = drag.cx - rc.left, y = drag.cy - rc.top;
  const x1 = Math.min(x, drag.x), x2 = Math.max(x, drag.x), y1 = Math.min(y, drag.y), y2 = Math.max(y, drag.y);
  marquee.hidden = false;
  marquee.style.cssText = `left:${x1}px;top:${y1}px;width:${x2 - x1}px;height:${y2 - y1}px`;
  const sel = new Set(drag.base);
  for (const i of inRect(x1, y1, x2, y2)) { const id = S.view[i].id; if (drag.mode === 'add') sel.add(id); else sel.delete(id); }
  S.sel = sel;
  render(); updateBar();
}
function autoScroll() {
  if (!drag || !drag.moved) return;
  const r = scroller.getBoundingClientRect();
  let dy = 0;
  if (drag.cy < r.top + 50) dy = -Math.min(40, (r.top + 50 - drag.cy) / 2 + 4);
  else if (drag.cy > r.bottom - 50) dy = Math.min(40, (drag.cy - r.bottom + 50) / 2 + 4);
  if (dy) { scroller.scrollTop += dy; dragUpdate(); }
  requestAnimationFrame(autoScroll);
}
canvas.addEventListener('pointerup', (e) => {
  if (!drag) return;
  const d = drag; drag = null;
  marquee.hidden = true;
  scroller.classList.remove('selecting');
  if (d.moved || d.idx < 0) return;
  const id = S.view[d.idx].id;
  if (d.shift && S.anchor >= 0) {
    const [a, b] = [Math.min(S.anchor, d.idx), Math.max(S.anchor, d.idx)];
    for (let i = a; i <= b; i++) S.sel.add(S.view[i].id);
  } else if (S.sel.has(id)) S.sel.delete(id); else S.sel.add(id);
  S.anchor = d.idx;
  render(); updateBar();
});
canvas.addEventListener('pointercancel', () => { drag = null; marquee.hidden = true; scroller.classList.remove('selecting'); });
canvas.addEventListener('dblclick', (e) => {
  const rc = canvas.getBoundingClientRect();
  const i = hit(e.clientX - rc.left, e.clientY - rc.top);
  if (i >= 0) openLb(i);
});
canvas.addEventListener('click', (e) => {
  const z = e.target.closest('.zbtn');
  if (z) { openLb(+z.parentElement.dataset.i); return; }
  const gs = e.target.closest('.gsel');
  if (gs) {
    const g = S.groups.find((x) => String(x.key) === gs.parentElement.dataset.g);
    if (!g) return;
    let all = true;
    for (let i = g.start; i < g.end; i++) if (!S.sel.has(S.view[i].id)) { all = false; break; }
    for (let i = g.start; i < g.end; i++) all ? S.sel.delete(S.view[i].id) : S.sel.add(S.view[i].id);
    render(); updateBar();
  }
});

function selectAll() { for (const it of S.view) S.sel.add(it.id); render(); updateBar(); }
function selectNone() { S.sel.clear(); S.anchor = -1; render(); updateBar(); }
$('#btnAll').addEventListener('click', selectAll);
$('#btnNone').addEventListener('click', selectNone);

// ---------------- barra inferior ----------------
function selectionIds() { return (S.sel.size ? S.view.filter((i) => S.sel.has(i.id)) : S.view).filter(canDl).map((i) => i.id); }
function itemsBytes() { let t = 0; for (const it of S.view) t += itemBytes(it); return t; }
function updateBar() {
  const connected = hasLib();
  let n = 0, b = 0, nc = 0;
  if (S.sel.size) { for (const it of S.view) if (S.sel.has(it.id)) { if (canDl(it)) { n++; b += itemBytes(it); } else nc++; } }
  const total = S.view.length;
  let tb = 0, td = 0, tc = 0;
  for (const it of S.view) { if (canDl(it)) { td++; if (!S.sel.size) tb += itemBytes(it); } else tc++; }
  let ni = 0, ti = 0;
  for (const it of S.view) if (isIc(it) && canDl(it)) { if (!S.sel.size) ti++; else if (S.sel.has(it.id)) ni++; }
  const icNote = (k) => k ? ` <span class="muted">· ${nf.format(k)} solo en iCloud</span>` : '';
  const sc = $('#selCount');
  if (!connected) sc.innerHTML = '<span class="muted">Conecta tu iPhone para empezar</span>';
  else if (S.sel.size) sc.innerHTML = `<b>${nf.format(n)}</b> ${n === 1 ? 'seleccionada' : 'seleccionadas'} <span class="muted">· ${bytes(b)}</span>` + icNote(ni);
  else sc.innerHTML = total ? (td ? `<b>${nf.format(td)}</b> ${td === 1 ? 'elemento' : 'elementos'} <span class="muted">· ${bytes(tb)}</span>` : '<span class="muted">Nada en el iPhone</span>') + icNote(ti) : '<span class="muted">Nada que mostrar con estos filtros</span>';
  $('#bar').hidden = !connected && !S.dl;
  const TYPE_TITLES = { all: 'Biblioteca', p: 'Fotos', v: 'Vídeos', fav: 'Favoritas', sh: 'Capturas' };
  $('#viewTitle').textContent = connected ? TYPE_TITLES[S.settings.type] || 'Biblioteca' : 'Turbo Gallery';
  const rn = S.settings.range === 'all' ? '' : RANGE_NAMES[S.settings.range] || '';
  $('#viewSub').innerHTML = connected ? (total
    ? `<b>${nf.format(total)}</b> ${total === 1 ? 'elemento' : 'elementos'} ${rn}` + (tc ? ` · ${nf.format(td)} en el iPhone · ${nf.format(tc)} solo en iCloud` : ` · ${bytes(tb || itemsBytes())}`)
    : `Nada ${rn} con estos filtros`) : '';
  $('#btnAll').hidden = !connected || !total || n === total;
  $('#btnAll').textContent = S.sel.size ? `Seleccionar las ${nf.format(total)}` : 'Seleccionar todo';
  $('#btnNone').hidden = !S.sel.size;
  const sm = S.sel.size && connected ? selectedItems().filter(canManage) : [];
  $('#btnDel').hidden = $('#btnFav').hidden = !sm.length;
  $('#btnDel').textContent = sm.length ? `Borrar ${nf.format(sm.length)}` : 'Borrar';
  $('#btnFav').textContent = sm.length && sm.every((i) => i.fv) ? 'Quitar favorita' : 'Marcar favorita';
  const btn = $('#btnDownload');
  const dn = S.sel.size ? n : td;
  btn.disabled = !connected || !dn || !!(S.dl && S.dl.phase === 'run');
  btn.title = (S.sel.size ? ni : ti) ? 'Lo que está solo en iCloud se baja de iCloud con tu sesión (si no la has iniciado en la app, te la pedirá)' : '';
  $('#dlLabel').textContent = S.sel.size ? (n ? `Descargar ${nf.format(n)}` : 'Están en iCloud') : td ? `Descargar ${td === 1 ? 'la única' : 'las ' + nf.format(td)}` : tc ? 'Están en iCloud' : 'Descargar';
  $('#icloudRow').hidden = !S.all.some(isIc);
}
$('#btnDownload').addEventListener('click', () => startDownload(selectionIds()));
$('#btnDest').addEventListener('click', () => api.send('pickFolder'));

function startDownload(ids) {
  if (!ids.length || (S.dl && S.dl.phase === 'run')) return;
  S.dl = { phase: 'run', i: 0, n: ids.length, bytes: 0, total: 0, ids };
  showProgress();
  const ic = ids.reduce((k, id) => k + (isIc(S.map.get(id) || {}) ? 1 : 0), 0);
  api.send('download', { ids, ic });
}

function showProgress() {
  const d = S.dl;
  if (d) $('#bar').hidden = false;
  $('#barMain').hidden = !!d;
  $('#barProg').hidden = !d;
  if (!d) return;
  const bar = $('.prog-bar');
  bar.classList.toggle('done', d.phase === 'done');
  bar.classList.toggle('err', d.phase === 'error' || d.phase === 'cancelled');
  const acts = $('#pActions');
  if (d.phase === 'run') {
    const pct = d.total ? d.bytes / d.total : d.n ? d.i / d.n : 0;
    $('#pBar').style.width = (pct * 100).toFixed(1) + '%';
    $('#pTitle').textContent = d.i ? `Descargando ${nf.format(d.i)} de ${nf.format(d.n)}` : 'Preparando…';
    $('#pName').textContent = d.name || '';
    const parts = [];
    if (d.total) parts.push(`${bytes(d.bytes)} de ${bytes(d.total)}`);
    if (d.speed > 0) parts.push(`${bytes(d.speed)}/s`);
    if (d.eta > 0 && d.bytes > 0) parts.push(`quedan ${dur(d.eta)}`);
    if (d.skipped) parts.push(`${nf.format(d.skipped)} ya estaban`);
    $('#pSub').textContent = parts.join(' · ');
    if (!acts.dataset.run) { acts.dataset.run = '1'; acts.innerHTML = '<button class="ghost danger" id="btnCancel">Cancelar</button>'; $('#btnCancel').onclick = () => { api.send('cancel'); $('#btnCancel').disabled = true; $('#btnCancel').textContent = 'Cancelando…'; }; }
    return;
  }
  acts.dataset.run = '';
  $('#pBar').style.width = '100%';
  if (d.phase === 'done') {
    const failed = (d.failed || []).length;
    $('#pTitle').textContent = failed ? `Terminado con ${plural(failed, 'error', 'errores')}` : '¡Listo!';
    const bits = [];
    if (d.saved) bits.push(`${plural(d.saved, 'archivo nuevo', 'archivos nuevos')}`);
    if (d.skipped) bits.push(`${nf.format(d.skipped)} ya ${d.skipped === 1 ? 'estaba' : 'estaban'} en el PC`);
    if (!d.saved && !d.skipped && !failed) bits.push('nada que copiar');
    $('#pName').textContent = bits.join(' · ');
    $('#pSub').textContent = `${bytes(d.bytes || 0)} en ${dur((d.elapsed || 0) / 1000)} · ${d.dest || ''}`;
    acts.innerHTML = (failed ? '<button class="ghost" id="pRetry">Reintentar fallidas</button>' : '') +
      '<button class="ghost" id="pOpen">' + icon('i-folder') + 'Abrir carpeta</button><button class="ghost" id="pClose">Cerrar</button>';
    if (failed) $('#pRetry').onclick = () => startDownload(d.failed);
  } else {
    $('#pTitle').textContent = d.phase === 'cancelled' ? 'Descarga cancelada' : 'No se pudo completar';
    $('#pName').textContent = d.msg || (d.saved ? `Se guardaron ${plural(d.saved, 'archivo', 'archivos')} antes de parar` : '');
    $('#pSub').textContent = d.phase === 'cancelled' ? 'Lo ya copiado se queda en el PC; si vuelves a descargar, seguirá por donde iba.' : '';
    acts.innerHTML = '<button class="ghost" id="pOpen">' + icon('i-folder') + 'Abrir carpeta</button><button class="ghost" id="pClose">Cerrar</button>';
  }
  $('#pOpen').onclick = () => d.last ? api.send('reveal', { path: d.last }) : api.send('openFolder', { path: d.dest || S.settings.dest });
  $('#pClose').onclick = closeProgress;
}
function closeProgress() { S.dl = null; showProgress(); schedule('filter'); }

// ---------------- estados ----------------
function phoneArt(extra = '') {
  return `<div class="illus">${extra}<svg viewBox="0 0 150 150"><defs><linearGradient id="pg" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#2d3038"/><stop offset="1" stop-color="#1a1b20"/></linearGradient><linearGradient id="sg" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#0a84ff"/><stop offset="1" stop-color="#5e5ce6"/></linearGradient></defs>
  <rect x="47" y="16" width="56" height="104" rx="13" fill="url(#pg)" stroke="#4a4e58" stroke-width="2"/><rect x="52" y="22" width="46" height="92" rx="9" fill="url(#sg)" opacity=".9"/>
  <rect x="64" y="20" width="22" height="5" rx="2.5" fill="#0e0f12"/><path d="M67 75l8-10 6 7 4-4 7 9H58z" fill="#fff" opacity=".85"/><circle cx="84" cy="54" r="4.5" fill="#ffd60a"/>
  <path d="M75 120v14" stroke="#9ba1ab" stroke-width="4" stroke-linecap="round"/><rect x="68" y="131" width="14" height="13" rx="3" fill="#cfd3da"/></svg></div>`;
}
function updateEmpty() {
  const st = S.status.state;
  let html = '', over = false;
  if (!isConnected() && S.map.size) { /* sin iPhone: se ven las de iCloud */ if (!S.view.length) { over = true; html = `<div class="card"><h1>Nada en este rango</h1><p>Prueba con un rango más amplio.</p></div>`; } }
  else if (!st) html = `<div class="card"><div class="spinner"></div><p style="margin-top:16px">Buscando tu iPhone…</p></div>`;
  else if (st === 'none') html = `<div class="card">${phoneArt('<span class="pulse-ring"></span><span class="pulse-ring b"></span>')}<h1>Conecta tu iPhone</h1><p>En cuanto lo enchufes aparecerán aquí tus fotos y vídeos.</p>
    <div class="steps"><div class="step"><b>1</b><span>Conéctalo a ${isMac() ? 'este Mac' : 'este PC'} con el cable USB.</span></div><div class="step"><b>2</b><span>Desbloquéalo con tu código o Face ID.</span></div><div class="step"><b>3</b><span>Si pregunta <b style="all:unset;font-weight:600;color:#fff">«¿Confiar en este ordenador?»</b>, pulsa Confiar.</span></div></div>
    <div class="note">${isMac() ? '¿No lo detecta? Prueba otro cable o puerto USB, y comprueba que aparece en el Finder.' : '¿No lo detecta? Instala la app gratuita <b>Dispositivos Apple</b> (o iTunes) desde Microsoft Store y prueba otro cable o puerto USB.'}</div></div>`;
  else if (st === 'driver') html = `<div class="card">${phoneArt()}<h1>Windows no consigue abrir el iPhone</h1><p>El iPhone está enchufado, pero el controlador de Apple no arranca (pasa a veces al conectarlo bloqueado o si el cable da un tirón).</p>
    <div class="steps"><div class="step"><b>1</b><span>Desenchufa el cable del iPhone.</span></div><div class="step"><b>2</b><span>Desbloquéalo y déjalo en la pantalla de inicio.</span></div><div class="step"><b>3</b><span>Vuelve a enchufarlo, mejor directo al PC (sin hub). Si pregunta, pulsa Confiar.</span></div></div>
    <div class="note">Si sigue igual: reinicia el iPhone o prueba otro cable o puerto USB.</div></div>`;
  else if (st === 'locked') html = `<div class="card">${phoneArt('<span class="pulse-ring"></span>')}<h1>Desbloquea tu iPhone</h1><p><b>${esc(S.status.name || 'Tu iPhone')}</b> está conectado, pero hace falta tu permiso para ver las fotos.</p>
    <div class="steps"><div class="step"><b>1</b><span>Desbloquea la pantalla del iPhone.</span></div><div class="step"><b>2</b><span>Pulsa <b style="all:unset;font-weight:600;color:#fff">Confiar</b> en el aviso (o <b style="all:unset;font-weight:600;color:#fff">Permitir</b>) y escribe tu código.</span></div></div><div class="note">Seguirá sola en cuanto lo permitas. ¿No sale ningún aviso? Desenchufa el cable, espera 5 segundos y vuelve a enchufarlo con el iPhone desbloqueado. Si aun así no entra, reinicia el iPhone (apagar y encender).</div></div>`;
  else if (!S.all.length) {
    html = S.scan.active || st === 'scanning'
      ? `<div class="card"><div class="spinner"></div><h1>Leyendo tu carrete…</h1><p>Las fotos irán apareciendo en unos segundos.</p></div>`
      : `<div class="card">${phoneArt()}<h1>No hay fotos en el iPhone</h1><p>El carrete está vacío o las fotos están solo en iCloud. Activa «Descargar y conservar originales» en Ajustes › Fotos si quieres copiarlas por cable.</p></div>`;
  } else if (!S.view.length) {
    over = true;
    const label = RANGE_NAMES[S.settings.range] || '';
    const sugg = ['1m', '3m', 'all'].filter((r) => r !== S.settings.range && (S.counts[r] || 0) > 0).slice(0, 2);
    // ¿Lo más reciente del iPhone es anterior al rango? Decirlo claro (p. ej. un iPhone viejo).
    const newest = S.all.find((it) => typeOk(it, S.settings.type));
    const [from] = bounds(S.settings.range);
    const old = newest && newest.t < from && !S.scan.active;
    const when = old ? cap(new Intl.DateTimeFormat('es-ES', { month: 'long', year: 'numeric' }).format(new Date(newest.t))) : '';
    if (old && !sugg.includes('all')) sugg.unshift('all');
    const reading = S.scan.active ? `<p class="muted" style="margin-top:8px">Sigue leyendo el iPhone (carpeta ${S.scan.folder || 0} de ${S.scan.folders || '…'}): lo que encuentre irá saliendo aquí.</p>` : '';
    html = old
      ? `<div class="card"><h1>Nada ${label}</h1><p>Lo más reciente que hay en este iPhone es de <b>${when}</b>.${S.cloud && S.cloud.state !== 'ready' ? ' Lo posterior estará solo en iCloud: míralo con el botón <b>iCloud</b> de arriba.' : ''}</p>${reading}
      <div class="btn-row">${sugg.map((r) => `<button class="ghost" data-go="${r}">${RANGES.find((x) => x.id === r).label} · ${nf.format(S.counts[r])}</button>`).join('')}</div></div>`
      : `<div class="card"><h1>Nada ${label}</h1><p>${S.settings.hideDone ? 'Puede que ya lo hayas descargado todo. ' : ''}Prueba con un rango más amplio.</p>${reading}
      <div class="btn-row">${sugg.map((r) => `<button class="ghost" data-go="${r}">${RANGES.find((x) => x.id === r).label} · ${nf.format(S.counts[r])}</button>`).join('')}${S.settings.hideDone ? '<button class="ghost" data-show="1">Ver también las descargadas</button>' : ''}</div></div>`;
  }
  emptyEl.hidden = !html;
  emptyEl.classList.toggle('over', over);
  if (emptyEl.dataset.html !== html) { emptyEl.dataset.html = html; emptyEl.innerHTML = html; }
}
emptyEl.addEventListener('click', (e) => {
  const g = e.target.closest('[data-go]'); if (g) setRange(g.dataset.go);
  if (e.target.closest('[data-show]')) { S.settings.hideDone = false; syncControls(); save(); schedule('counts'); schedule('filter'); }
});
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));

function updateHeader() {
  const s = S.status;
  const dot = $('#devDot');
  dot.className = 'dot' + (s.state === 'ready' || s.state === 'scanning' ? ' on' : s.state === 'locked' || s.state === 'driver' ? ' wait' : '');
  const connected = s.state === 'ready' || s.state === 'scanning';
  if (!connected && S.map.size) {
    // Sin iPhone pero con Fotos de iCloud: se trabaja con ellas.
    dot.className = 'dot' + (s.state === 'locked' || s.state === 'driver' ? ' wait' : '');
    $('#devName').textContent = 'Fotos de iCloud';
    $('#devSub').textContent = s.state === 'locked' ? 'iPhone esperando permiso (desbloquéalo y pulsa Confiar)'
      : s.state === 'driver' ? 'iPhone enchufado sin acceso: desenchúfalo y vuelve a enchufarlo' : 'iPhone no conectado';
    $('#btnRescan').hidden = false;
    $('#filters').hidden = false;
    document.body.classList.remove('nolib');
    $('#tip').hidden = true;
    return;
  }
  $('#devName').textContent = connected || s.state === 'locked' ? (s.name || 'iPhone') : s.state === 'none' ? 'Ningún iPhone conectado' : s.state === 'driver' ? 'iPhone enchufado · sin acceso' : 'Buscando iPhone…';
  let sub = '';
  if (connected || s.state === 'locked') {
    const bits = [];
    if (s.model && s.model !== s.name) bits.push(esc(s.model));
    if (s.battery >= 0) {
      const c = s.battery <= 20 ? 'var(--danger)' : s.battery <= 40 ? 'var(--warn)' : 'var(--ok)';
      bits.push(`<span class="bat"><span class="bat-ico"><svg><use href="#i-bat"/></svg><i style="width:${(s.battery / 100 * 18.6).toFixed(1)}px;background:${c}"></i></span>${s.battery}%</span>`);
    }
    if (s.state === 'locked') bits.push('Esperando permiso');
    else if (s.lastSync) bits.push(`Última descarga ${ago(s.lastSync)}`);
    else if (connected && s.firstSeen && Date.now() - s.firstSeen > 10 * 60000) bits.push('Aún sin descargas');
    else if (connected) bits.push(isMac() ? 'Primera vez en este Mac' : 'Primera vez en este PC');
    sub = bits.join('<span style="opacity:.4">·</span>');
  }
  $('#devSub').innerHTML = sub;
  document.body.classList.toggle('nolib', !connected && !S.map.size);
  $('#btnRescan').hidden = !connected;
  $('#filters').hidden = !connected;
  $('#tip').hidden = !connected || S.settings.tipDismissed;
}
function updateScan() {
  const sc = S.scan;
  const box = $('#scan');
  box.hidden = !sc.active;
  $('#btnRescan').classList.toggle('spin', !!sc.active);
  if (!sc.active) return;
  $('#scanText').textContent = `Leyendo el iPhone… ${nf.format(sc.count || 0)} ${sc.count === 1 ? 'elemento' : 'elementos'}` + (sc.folders ? ` · carpeta ${Math.min(sc.folder + 1, sc.folders)} de ${sc.folders}` : '');
  const bar = $('#scanBar');
  if (sc.folders) { bar.classList.remove('indet'); bar.style.width = (Math.max(0.04, sc.folder / sc.folders) * 100) + '%'; } else bar.classList.add('indet');
}
$('#btnRescan').addEventListener('click', () => api.send('rescan'));
// Los originales de lo que está solo en iCloud se bajan desde la vista iCloud (icloud.com dentro de la app).
const openICloud = () => api.send('openICloud');
$('#lbIc').addEventListener('click', () => { closeLb(); openICloud(); });
$('#selCount').addEventListener('click', (e) => { if (e.target.closest('.ic-go')) openICloud(); });
$('#tipOk').addEventListener('click', () => { S.settings.tipDismissed = true; save(); updateHeader(); });

// ---------------- ajustes ----------------
function openDrawer(open) {
  $('#drawer').classList.toggle('open', open);
  $('#drawer').setAttribute('aria-hidden', String(!open));
  $('#scrim').hidden = !open;
}
$('#btnSettings').addEventListener('click', () => { openDrawer(true); api.send('icloudState'); });
$('#btnICloud').addEventListener('click', () => api.send('openICloud'));

// ---------------- gestionar (borrar y favoritas, en iCloud) ----------------
// Con Fotos de iCloud, el iPhone e iCloud son la misma fototeca: se borra o se marca en iCloud y llega al iPhone.
const canManage = (it) => it.src !== 'c';
let pendingDel = null;   // { lbId } si se borró desde el visor
function ask(title, text, yes) {
  return new Promise((res) => {
    $('#askTitle').textContent = title; $('#askText').textContent = text; $('#askYes').textContent = yes;
    $('#ask').hidden = false; $('#askYes').focus();
    const done = (v) => { $('#ask').hidden = true; $('#askYes').onclick = $('#askNo').onclick = null; document.removeEventListener('keydown', key, true); res(v); };
    const key = (e) => { if (e.key === 'Escape') { e.stopPropagation(); done(false); } else if (e.key === 'Enter') { e.stopPropagation(); e.preventDefault(); done(true); } };
    document.addEventListener('keydown', key, true);
    $('#askYes').onclick = () => done(true); $('#askNo').onclick = () => done(false);
  });
}
async function deleteItems(list, fromLb) {
  list = list.filter(canManage);
  if (!list.length) return;
  if (MG.running) { toast('Espera a que termine lo que está en marcha.'); return; }
  const n = list.length, one = n === 1;
  const ok = await ask(one ? '¿Borrar esta foto?' : `¿Borrar ${nf.format(n)} fotos?`,
    `${one ? 'Irá' : 'Irán'} a «Eliminado recientemente» de iCloud y ${one ? 'desaparecerá' : 'desaparecerán'} del iPhone y de tus otros dispositivos. Podrás ${one ? 'recuperarla' : 'recuperarlas'} durante 30 días: aquí con «Deshacer» o en la app Fotos.`,
    one ? 'Borrar' : `Borrar ${nf.format(n)}`);
  if (!ok) return;
  pendingDel = fromLb ? { lbId: list[0].id, idx: LB.idx } : null;
  MG.lastDel = list.map((i) => i.id);
  for (const it of list) S.busy.add(it.id);
  render();
  mgStart('delete', list);
  api.send('manage', { action: 'delete', ids: list.map((i) => i.id) });
}
function favItems(list) {
  list = list.filter(canManage);
  if (!list.length) return;
  if (MG.running) { toast('Espera a que termine lo que está en marcha.'); return; }
  const on = !list.every((i) => i.fv);
  for (const it of list) it.fv = on;   // al instante; si falla, se corrige con la respuesta
  render(); if (!lb.hidden) openLbMeta();
  if (list.length >= 10) mgStart(on ? 'fav' : 'unfav', list); else MG.running = true;
  api.send('manage', { action: on ? 'fav' : 'unfav', ids: list.map((i) => i.id) });
}
function undoDelete() {
  if (MG.running) return;
  mgStart('undelete', MG.lastDel.map((id) => ({ id })));
  api.send('manage', { action: 'undelete', ids: [] });
}
function selectedItems() { return S.view.filter((i) => S.sel.has(i.id)); }
$('#btnDel').addEventListener('click', () => deleteItems(selectedItems(), false));
$('#btnFav').addEventListener('click', () => favItems(selectedItems()));
$('#lbDel').addEventListener('click', () => { const it = S.view[LB.idx]; if (it) deleteItems([it], true); });
$('#lbFav').addEventListener('click', () => { const it = S.view[LB.idx]; if (it) favItems([it]); });

// Panel de progreso: fases find (buscar en la fototeca) → login (conectar con iCloud) → run (n de total) → ok | err.
const MG = { running: false, action: '', total: 0, done: 0, thumbs: [], ti: 0, tRun: 0, hideT: 0, lastDel: [] };
const mg = $('#mg');
const MG_TXT = {
  delete:   { run: (n) => n === 1 ? 'Borrando la foto' : `Borrando ${nf.format(n)} fotos`, sub: 'Moviéndolas a «Eliminado recientemente» de iCloud',
              ok: (n) => n === 1 ? 'Foto borrada' : `${nf.format(n)} fotos borradas`, okSub: 'Están en «Eliminado recientemente»: 30 días para recuperarlas.' },
  undelete: { run: (n) => n === 1 ? 'Recuperando la foto' : `Recuperando ${nf.format(n)} fotos`, sub: 'Devolviéndolas a tu fototeca',
              ok: (n) => n === 1 ? 'Foto recuperada' : `${nf.format(n)} fotos recuperadas`, okSub: 'Vuelven a estar en el iPhone y en iCloud.' },
  fav:      { run: (n) => `Marcando ${nf.format(n)} favoritas`, sub: 'Guardando el cambio en iCloud',
              ok: (n) => `${nf.format(n)} ${n === 1 ? 'favorita marcada' : 'favoritas marcadas'}`, okSub: 'Lo verás también en el iPhone.' },
  unfav:    { run: (n) => `Quitando ${nf.format(n)} favoritas`, sub: 'Guardando el cambio en iCloud',
              ok: (n) => `${nf.format(n)} ${n === 1 ? 'favorita quitada' : 'favoritas quitadas'}`, okSub: 'Lo verás también en el iPhone.' },
};
const hasThumb = (id) => id && (S.thumbs.has(id) || S.hq.has(id));
function mgCard(id) {
  const c = el('div', 'mg-card');
  if (hasThumb(id)) c.style.backgroundImage = `url("${thumbSrc(id)}")`;
  return c;
}
function mgPlace() {   // justo encima de la barra de abajo (o abajo del todo en el visor)
  const bar = $('#bar'), r = bar && lb.hidden ? bar.getBoundingClientRect() : null;
  mg.style.bottom = (r && r.height ? Math.max(24, innerHeight - r.top + 12) : 28) + 'px';
}
addEventListener('resize', () => { if (!mg.hidden) mgPlace(); });
function mgStart(action, list) {
  clearTimeout(MG.hideT);
  Object.assign(MG, { running: true, action, total: list.length, done: 0, tRun: 0, ti: 0,
    thumbs: list.map((i) => i.id).filter(hasThumb) });
  const st = $('#mgStack'); st.innerHTML = '';
  for (let k = 0; k < Math.min(3, Math.max(1, MG.thumbs.length)); k++) st.prepend(mgCard(MG.thumbs[MG.ti++]));
  mg.classList.remove('out'); mg.hidden = false; mg.dataset.action = action;
  $('#mgActs').innerHTML = ''; $('#mgFill').style.width = '0%';
  mgPhase('find');
}
function mgPhase(phase, done = 0, total = 0) {
  if (mg.hidden || !MG.running) return;
  mgPlace();
  const T = MG_TXT[MG.action];
  if (total) MG.total = total;
  mg.dataset.state = phase;
  $('#mgTitle').textContent = T.run(MG.total);
  if (phase === 'find') { $('#mgSub').textContent = 'Buscando las fotos en tu fototeca…'; $('#mgCount').textContent = ''; }
  else if (phase === 'login') { $('#mgSub').textContent = 'Conectando con iCloud…'; $('#mgCount').textContent = ''; }
  else if (phase === 'run') {
    if (!MG.tRun) MG.tRun = Date.now();
    const prev = MG.done; MG.done = done;
    const pct = MG.total ? Math.round(done / MG.total * 100) : 0;
    $('#mgFill').style.width = Math.max(3, pct) + '%';
    $('#mgCount').textContent = MG.total > 1 ? `${nf.format(done)} de ${nf.format(MG.total)} · ${pct} %` : '';
    let eta = '';
    if (done > 0 && done < MG.total) {
      const left = (Date.now() - MG.tRun) / done * (MG.total - done) / 1000;
      eta = left < 5 ? 'casi está' : left < 60 ? `quedan unos ${Math.ceil(left / 5) * 5} s` : `quedan unos ${Math.ceil(left / 60)} min`;
    }
    $('#mgSub').innerHTML = `${T.sub}${eta ? ` <span class="dim">· ${eta}</span>` : ''}`;
    if (done > prev) mgFlick();
  }
}
function mgFlick() {   // la foto de delante «cae» y entra la siguiente
  const st = $('#mgStack'), front = st.lastElementChild;
  if (!front || front.classList.contains('drop')) return;
  front.classList.add('drop');
  setTimeout(() => {
    front.remove();
    if (MG.running && MG.done < MG.total) st.prepend(mgCard(MG.thumbs.length ? MG.thumbs[MG.ti++ % MG.thumbs.length] : null));
  }, 420);
}
function mgEnd(ok, title, sub, acts = [], wait = 6500) {
  MG.running = false;
  if (mg.hidden) return;
  if (ok) $('#mgFill').style.width = '100%';
  setTimeout(() => {   // deja ver la barra llena un instante
    mg.dataset.state = ok ? 'ok' : 'err';
    $('#mgTitle').textContent = title; $('#mgSub').textContent = sub; $('#mgCount').textContent = '';
    const a = $('#mgActs'); a.innerHTML = '';
    for (const [label, fn] of acts) { const b = el('button', 'link', label); b.onclick = () => { mgHide(true); fn(); }; a.appendChild(b); }
    const x = el('button', 'mg-x', icon('i-x')); x.title = 'Cerrar'; x.onclick = () => mgHide(); a.appendChild(x);
    mgArm(wait);
  }, ok ? 350 : 0);
}
function mgArm(wait) { clearTimeout(MG.hideT); MG.hideT = setTimeout(mgHide, wait); }
mg.addEventListener('mouseenter', () => { if (!MG.running) clearTimeout(MG.hideT); });
mg.addEventListener('mouseleave', () => { if (!MG.running && !mg.hidden && (mg.dataset.state === 'ok' || mg.dataset.state === 'err')) mgArm(3500); });
function mgHide(now) {
  clearTimeout(MG.hideT);
  if (mg.hidden || MG.running) return;
  if (now) { mg.hidden = true; return; }
  mg.classList.add('out');
  setTimeout(() => { if (!MG.running) { mg.hidden = true; mg.classList.remove('out'); } }, 280);
}
function mgClearBusy() { if (S.busy.size) { S.busy.clear(); render(); } }

function managed(m) {
  const n = m.ok || 0, T = MG_TXT[m.action];
  const miss = m.missing ? ` ${nf.format(m.missing)} ${m.missing === 1 ? 'no está' : 'no están'} aún en iCloud: no se ${m.missing === 1 ? 'ha' : 'han'} tocado.` : '';
  if (m.action === 'delete') {
    mgClearBusy();
    if (n) {
      mgEnd(true, T.ok(n), (m.failed ? `${nf.format(m.failed)} no se pudieron borrar. ` : '') + T.okSub + miss, [['Deshacer', undoDelete]], m.failed || miss ? 10000 : 6500);
      if (pendingDel && !lb.hidden) setTimeout(() => { const i = Math.min(pendingDel.idx, S.view.length - 1); pendingDel = null; i >= 0 ? openLb(i) : closeLb(); }, 250);
    } else mgEnd(false, 'No se ha borrado nada', (m.error || 'iCloud no respondió.') + miss, [], 10000);
    return;
  }
  if (m.action === 'undelete') {
    if (n) mgEnd(true, T.ok(n), (m.failed ? `${nf.format(m.failed)} no se pudieron recuperar. ` : '') + T.okSub, [], 5000);
    else mgEnd(false, 'No se ha recuperado nada', m.error || 'iCloud no respondió.', [], 10000);
    return;
  }
  // favoritas
  if (!n || m.failed) api.send('rescan', {});   // vuelve al estado real
  if (!mg.hidden && MG.running && MG.action === m.action) {
    if (n) mgEnd(true, T.ok(n), (m.failed ? `${nf.format(m.failed)} no se pudieron cambiar. ` : '') + T.okSub + miss, [], 4500);
    else mgEnd(false, 'No se ha cambiado nada', (m.error || 'iCloud no respondió.') + miss, [], 10000);
    return;
  }
  MG.running = false;
  if (m.error) toast(m.error + (m.missing ? ` (${nf.format(m.missing)} sin iCloud)` : ''), 'err');
  else if (miss) toast(miss.trim(), 'err');
}

// ---------------- cuenta de iCloud ----------------
let logoutArmed = 0;
function showAcct(m) {
  const busy = m.state === 'busy';
  $('#icAcctName').textContent = m.state === 'ok' ? (m.name || 'Sesión iniciada') : 'iCloud';
  $('#icAcctInfo').textContent = {
    busy: 'Comprobando…',
    ok: m.email ? `Sesión iniciada · ${m.email}` : 'Sesión iniciada',
    login: 'Sin sesión: inicia sesión para bajar lo que solo está en iCloud',
    noweb: 'Tu cuenta no permite el acceso por web (Protección avanzada de datos)',
    error: 'No se pudo comprobar (¿sin conexión?)',
  }[m.state] || '';
  $('#icAcct').classList.toggle('on', m.state === 'ok');
  $('#icLogin').hidden = busy || m.state === 'ok';
  $('#icLogin').textContent = m.state === 'error' ? 'Reintentar' : 'Iniciar sesión';
  $('#icLogout').hidden = busy || m.state !== 'ok';
  resetLogout();
}
function resetLogout() { logoutArmed = 0; $('#icLogout').textContent = 'Cerrar sesión'; $('#icLogout').classList.remove('danger'); }
$('#icLogin').addEventListener('click', () => api.send($('#icLogin').textContent === 'Reintentar' ? 'icloudState' : 'icloudLogin'));
$('#icLogout').addEventListener('click', () => {
  // Dos pasos para no cerrar la sesión sin querer.
  if (Date.now() - logoutArmed > 4000) {
    logoutArmed = Date.now();
    $('#icLogout').textContent = 'Confirmar';
    $('#icLogout').classList.add('danger');
    setTimeout(() => { if (Date.now() - logoutArmed >= 4000) resetLogout(); }, 4100);
    return;
  }
  api.send('icloudLogout');
});
$('#drawerClose').addEventListener('click', () => openDrawer(false));
$('#scrim').addEventListener('click', () => openDrawer(false));
$('#setPick').addEventListener('click', () => api.send('pickFolder'));
$('#setOpen').addEventListener('click', () => api.send('openFolder', { path: S.settings.dest }));
for (const box of document.querySelectorAll('.choices, .theme-pick')) {
  box.addEventListener('change', (e) => { S.settings[box.dataset.setting] = e.target.value; save(); if (box.dataset.setting === 'theme') applyTheme(); });
}
$('#setOrig').addEventListener('change', (e) => { S.settings.origToo = e.target.checked; save(); });
$('#setICloud').addEventListener('change', (e) => { S.settings.icloud = e.target.checked; save(); });
$('#icloudPick').addEventListener('click', () => api.send('pickICloud'));
$('#icloudGet').addEventListener('click', () => api.send('getICloud'));
function updateCloudUi() {
  const c = S.cloud;
  $('#icloudInfo').textContent = c.state === 'off' ? 'Desactivado'
    : c.state === 'missing' ? 'No está en este PC (no hace falta: lo de iCloud se baja con tu cuenta de iCloud).'
    : c.state === 'scanning' ? `Leyendo ${c.dir}…`
    : `${nf.format(c.n || 0)} fotos y vídeos · ${c.dir}`;
  $('#icloudGet').hidden = true;
}
$('#setLive').addEventListener('change', (e) => { S.settings.live = e.target.checked; save(); schedule('filter'); });
$('#setAuto').addEventListener('change', (e) => { S.settings.autoStart = e.target.checked; save(); toast(e.target.checked ? 'Se abrirá sola cuando conectes el iPhone.' : 'Ya no se abrirá sola al conectar el iPhone.'); });
$('#setOpenDone').addEventListener('change', (e) => { S.settings.openWhenDone = e.target.checked; save(); });
$('#setUpdate').addEventListener('change', (e) => { S.settings.autoUpdate = e.target.checked; save(); if (e.target.checked) api.send('checkUpdate'); });
$('#btnCheckUpd').addEventListener('click', () => api.send('checkUpdate'));
const installUpdate = () => api.send('installUpdate');
$('#btnInstallUpd').addEventListener('click', installUpdate);
$('#btnUpdate').addEventListener('click', installUpdate);

// ---------------- actualizaciones (releases de GitHub) ----------------
let updToastFor = '';
function showUpdate(m) {
  const info = $('#updInfo'), cur = m.current ? `Versión ${m.current}` : '';
  const ready = m.state === 'ready';
  $('#btnInstallUpd').hidden = !ready;
  $('#btnCheckUpd').hidden = ready || m.state === 'checking' || m.state === 'downloading';
  $('#btnUpdate').hidden = !ready;
  $('#updLabel').textContent = ready ? `Actualizar a ${m.version}` : 'Actualizar';
  info.textContent = {
    checking: `${cur} · buscando…`,
    none: `${cur} · es la última`,
    downloading: `${cur} · bajando la ${m.version}… ${m.pct || 0} %`,
    ready: `${cur} · la ${m.version} está lista`,
    error: `${cur} · ${m.error || 'no se pudo comprobar'}`,
  }[m.state] || cur;
  if (m.busy) toast('Hay una descarga en marcha: la app se actualizará cuando termine o al volver a abrirla.');
  if (ready && updToastFor !== m.version) {
    updToastFor = m.version;
    toast(`Nueva versión ${m.version} lista.`, 'ok', [['Reiniciar y actualizar', installUpdate]]);
  }
}

// ---------------- visor ----------------
const LB = { idx: -1, ready: null };
const lb = $('#lb'), lbImg = $('#lbImg'), lbVid = $('#lbVid'), lbThumb = $('#lbThumb');
function openLb(i) {
  if (i < 0 || i >= S.view.length) return;
  LB.idx = i; LB.ready = null;
  const it = S.view[i];
  lb.hidden = false;
  openLbMeta();
  $('#lbDl').hidden = !canDl(it);
  $('#lbIc').hidden = true;
  lbVid.pause(); lbVid.removeAttribute('src'); lbVid.hidden = true;
  lbImg.hidden = true; lbImg.removeAttribute('src');
  if (S.thumbs.has(it.id) || S.hq.has(it.id)) { lbThumb.src = thumbSrc(it.id); lbThumb.hidden = false; lbRot(it); } else lbThumb.hidden = true;
  $('#lbErr').hidden = true;
  setLbLoad(-1, it.k === 'v' ? 'Cargando vídeo…' : 'Cargando foto en alta calidad…');
  $('#lbPrev').disabled = i === 0;
  $('#lbNext').disabled = i === S.view.length - 1;
  $('#lbOpen').disabled = true;
  syncLbSel();
  api.send('preview', { id: it.id });
}
function setLbLoad(pct, text) {
  const l = $('#lbLoad');
  if (pct === null) { l.hidden = true; return; }
  l.hidden = false;
  l.classList.toggle('indet', pct < 0);
  $('#lbArc').style.strokeDashoffset = pct < 0 ? '' : String(100.5 * (1 - pct));
  if (text) $('#lbLoadText').textContent = text;
}
function openLbMeta() {
  const it = S.view[LB.idx]; if (!it) return;
  $('#lbTitle').innerHTML = (it.fv ? `<span class="lb-fav" title="Favorita">${icon('i-heart')}</span>` : '') + esc(it.n);
  const bits = [cap(fmtFull.format(new Date(it.t))), bytes(itemBytes(it))];
  if (it.fv) bits.push('Favorita');
  if (it.lv) bits.push('Live Photo');
  if (it.ed) bits.push('Editada');
  if (it.dl) bits.push(isMac() ? 'Ya está en el Mac' : 'Ya está en el PC');
  if (isIc(it)) bits.push('En iCloud');
  $('#lbMeta').textContent = bits.join(' · ');
  const f = $('#lbFav');
  f.hidden = $('#lbDel').hidden = !canManage(it);
  f.classList.toggle('fav-pill', !!it.fv);
  f.querySelector('use').setAttribute('href', it.fv ? '#i-heart' : '#i-heart-o');
  f.querySelector('span').textContent = it.fv ? 'Favorita' : 'Marcar favorita';
}
function syncLbSel() {
  const it = S.view[LB.idx]; if (!it) return;
  const on = S.sel.has(it.id);
  $('#lbSel').classList.toggle('on', on);
  $('#lbSel span').textContent = on ? 'Seleccionada' : 'Seleccionar';
}
function closeLb() {
  if (lb.hidden) return;
  lb.hidden = true; LB.idx = -1;
  lbVid.pause(); lbVid.removeAttribute('src'); lbVid.load();
  api.send('preview', { id: null });
}
$('#lbClose').addEventListener('click', closeLb);
$('#lbPrev').addEventListener('click', () => openLb(LB.idx - 1));
$('#lbNext').addEventListener('click', () => openLb(LB.idx + 1));
$('#lbSel').addEventListener('click', () => { const it = S.view[LB.idx]; if (!it) return; S.sel.has(it.id) ? S.sel.delete(it.id) : S.sel.add(it.id); syncLbSel(); render(); updateBar(); });
$('#lbDl').addEventListener('click', () => { const it = S.view[LB.idx]; if (it) { startDownload([it.id]); closeLb(); } });
$('#lbOpen').addEventListener('click', () => { if (LB.ready) api.send('openPath', { path: LB.ready }); });
lbImg.addEventListener('load', () => { lbImg.hidden = false; setLbLoad(null); });
lbVid.addEventListener('loadeddata', () => { setLbLoad(null); lbThumb.hidden = true; });
lbVid.addEventListener('error', () => {
  if (!lbVid.getAttribute('src')) return;
  setLbLoad(null); lbVid.hidden = true;
  const e = $('#lbErr'); e.hidden = false;
  e.innerHTML = 'Este vídeo no se puede reproducir aquí (probablemente HEVC).<br><button class="pill" style="margin-top:12px" id="lbErrOpen">' + icon('i-open') + '<span>' + openWith() + '</span></button>';
  $('#lbErrOpen').onclick = () => LB.ready && api.send('openPath', { path: LB.ready });
});
$('#lbStage').addEventListener('click', (e) => { if (e.target === $('#lbStage') || e.target === lbThumb) closeLb(); });

// ---------------- teclado ----------------
document.addEventListener('keydown', (e) => {
  if (e.target.matches('input[type=date]')) return;
  if (!lb.hidden) {
    if (e.key === 'Escape') closeLb();
    else if (e.key === 'ArrowLeft') openLb(LB.idx - 1);
    else if (e.key === 'ArrowRight') openLb(LB.idx + 1);
    else if (e.key === ' ') { e.preventDefault(); $('#lbSel').click(); }
    else if (e.key === 'Delete') $('#lbDel').click();
    return;
  }
  if ($('#drawer').classList.contains('open')) { if (e.key === 'Escape') openDrawer(false); return; }
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'a') { e.preventDefault(); selectAll(); }
  else if (e.key === 'Escape') selectNone();
  else if (e.key === 'Delete' && S.sel.size && hasLib()) deleteItems(selectedItems(), false);
  else if (e.key === 'Enter' && !$('#btnDownload').disabled) startDownload(selectionIds());
  else if (e.key === ' ') {
    e.preventDefault();
    const i = S.anchor >= 0 ? S.anchor : S.view.findIndex((x) => S.sel.has(x.id));
    openLb(i >= 0 ? i : 0);
  }
});

// ---------------- avisos ----------------
function toast(text, kind = '', actions = []) {
  const t = el('div', 'toast ' + kind);
  const ic = kind === 'ok' ? 'i-check' : kind === 'err' ? 'i-x' : 'i-photo';
  t.innerHTML = `<span class="t-ico">${icon(ic)}</span><span class="t-body"></span>`;
  t.querySelector('.t-body').textContent = text;
  for (const [label, fn] of actions) { const b = el('button', 'link', esc(label)); b.onclick = () => { fn(); t.remove(); }; t.querySelector('.t-body').appendChild(b); }
  $('#toasts').appendChild(t);
  setTimeout(() => { t.classList.add('out'); setTimeout(() => t.remove(), 300); }, kind === 'err' ? 9000 : 4500);
}

// ---------------- mensajes del backend ----------------
api.on((m) => {
  switch (m.type) {
    case 'update': showUpdate(m); break;
    case 'icloudAcct': showAcct(m); break;
    case 'managed': managed(m); break;
    case 'manageProg': if (MG.running && MG.action === m.action) mgPhase(m.phase, m.done, m.total); break;
    case 'init':
      Object.assign(S.settings, m.settings || {});
      applyPlatform(m.platform);
      $('#version').textContent = `Turbo Gallery · versión ${m.version || ''}`;
      $('#appVer').textContent = m.version ? 'v' + m.version : '';
      syncControls(); schedule('counts'); schedule('filter'); updateHeader();
      break;
    case 'status': {
      const prev = S.status.state;
      S.status = m;
      if (m.state !== 'scanning' && m.state !== 'ready') {
        // Se van las fotos del iPhone; las de iCloud se quedan.
        let gone = 0;
        for (const [id, it] of S.map) if (!it.src) { S.map.delete(id); S.sel.delete(id); gone++; }
        if (gone) schedule('items');
        closeLb();
      }
      if (prev === 'none' && (m.state === 'scanning')) toast(`${m.name || 'iPhone'} conectado`, 'ok');
      updateHeader(); schedule('counts'); updateEmpty(); updateBar();
      break;
    }
    case 'cloud':
      S.cloud = m; updateCloudUi(); updateHeader(); updateEmpty();
      break;
    case 'items':
      if (m.reset) { S.map.clear(); }
      for (const it of m.items) { S.map.set(it.id, it); if (it.th) S.thumbs.add(it.id); if (it.hq) S.hq.add(it.id); }
      schedule('items');
      break;
    case 'remove':
      for (const id of m.ids) { S.map.delete(id); S.sel.delete(id); }
      schedule('items');
      break;
    case 'partial':
      toast(`El iPhone solo está enseñando ${nf.format(m.now)} de las ${nf.format(m.prev)} fotos de la última vez. Pasa a veces justo después de reiniciarlo: abre la app Fotos en el iPhone, espera unos segundos y desenchufa y vuelve a enchufar el cable.`, 'err', [['Volver a leer', () => api.send('rescan', {})]]);
      break;
    case 'scan':
      S.scan = m; updateScan();
      if (!m.active) schedule('items');
      break;
    case 'thumbs':
      for (const id of m.ok) { S.thumbs.add(id); refreshTile(id); }
      for (const id of m.fail) { S.fail.add(id); refreshTile(id); }
      if (m.or) {
        for (const [id, o] of Object.entries(m.or)) { const it = S.map.get(id); if (it) it.o = o; }
        // Un giro nuevo puede servir de pista para las vecinas que aún no lo tienen.
        for (const t of live.values()) { const it = S.map.get(t.dataset.id); if (it) applyRot(t.children[1], it, +t.dataset.i); }
      }
      for (const id of m.hq || []) { S.hq.add(id); refreshTile(id); }
      if (!lb.hidden && LB.idx >= 0 && m.ok.includes(S.view[LB.idx]?.id) && lbThumb.hidden) { lbThumb.src = thumbSrc(S.view[LB.idx].id); lbThumb.hidden = false; lbRot(S.view[LB.idx]); }
      break;
    case 'dlItem': {
      const it = S.map.get(m.id);
      if (it) { it.dl = true; refreshTile(m.id); }
      break;
    }
    case 'dl': {
      if (m.phase === 'run') {
        S.dl = { ...(S.dl || {}), ...m };
        showProgress(); updateBar();
        break;
      }
      if (m.phase === 'error' && !(S.dl && S.dl.phase === 'run')) { toast(m.msg, 'err'); closeProgress(); break; }
      S.dl = { ...(S.dl || {}), ...m };
      if (m.lastSync) S.status.lastSync = m.lastSync;
      showProgress(); updateBar(); updateHeader();
      if (m.phase === 'done') {
        S.sel.clear(); schedule('counts'); schedule('filter');
        const failed = (m.failed || []).length;
        if (failed) toast(`${plural(failed, 'archivo no se pudo', 'archivos no se pudieron')} copiar. ${m.errors && m.errors[0] ? m.errors[0] : ''}`, 'err', [['Reintentar', () => startDownload(m.failed)]]);
        else toast(m.saved ? `${plural(m.saved, 'archivo guardado', 'archivos guardados')} en tu PC` : 'Todo eso ya estaba en el PC', 'ok', [['Abrir carpeta', () => m.last ? api.send('reveal', { path: m.last }) : api.send('openFolder', { path: m.dest })]]);
        if (S.settings.openWhenDone && m.saved) api.send('openFolder', { path: m.dest });
      } else if (m.phase === 'error') toast(m.msg, 'err');
      break;
    }
    case 'previewProgress':
      if (S.view[LB.idx]?.id === m.id) setLbLoad(m.pct, `${Math.round(m.pct * 100)} %`);
      break;
    case 'preview': {
      const it = S.view[LB.idx];
      if (!it || it.id !== m.id) break;
      if (m.error) { setLbLoad(null); const e = $('#lbErr'); e.hidden = false; e.textContent = m.error; break; }
      LB.ready = m.path; $('#lbOpen').disabled = !m.path;
      setLbLoad(-1, 'Abriendo…');
      if (m.kind === 'v') { lbVid.hidden = false; lbVid.src = m.url; lbVid.play().catch(() => {}); }
      else lbImg.src = m.url;
      break;
    }
  }
});

syncControls();
renderRanges();
updateHeader();
updateEmpty();
updateBar();
layout();
api.send('ready');
