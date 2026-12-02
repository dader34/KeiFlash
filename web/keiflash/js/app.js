/**
 * @file KeiFlash web UI: splash, adapter, identify, unlock, read, flash,
 * backups and the console.
 *
 * - A flash outside recovery needs a backup of the connected ECM first.
 * - The flash starts only from a two-second hold; there is no stop once it runs.
 */
import {GsUsb, DEVICES} from './gsusb.js';
import {IsoTp, hex, bytes} from './isotp.js';
import * as rk from './rk.js';
import {saveBackup, listBackups, getBackup, deleteBackup, backupFor, originals, renameBackup, saveLog, listLogs, getLog, deleteLog, renameLog} from './store.js';
import {startSakura} from './sakura.js';
import {logoSvg, setFavicon} from './logo.js';
import {icon} from './icons.js';
import * as live from './live.js';


const $ = s => document.querySelector(s);
const $$ = s => [...document.querySelectorAll(s)];
const esc = s => String(s).replace(/[&<>"']/g, c => ({'&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'}[c]));
const kb = n => n >= 1048576 ? (n / 1048576).toFixed(2) + ' MB' : n >= 1024 ? (n / 1024).toFixed(0) + ' KB' : n + ' B';
const dur = s => !isFinite(s) ? '–' : s >= 3600 ? `${Math.floor(s / 3600)} h ${Math.round(s % 3600 / 60)} min` : s >= 60 ? `${Math.floor(s / 60)} min ${Math.round(s % 60)} s` : `${Math.round(s)} s`;

const S = {bus: null, ecm: null, busy: null, img: null, preset: 2, stop: false, read: null, tx: 0, rx: 0,
  live: {plugged: false, bus: null, answer: undefined}};

// ---------------------------------------------------------------- splash
$('#splashLogo').insertAdjacentHTML('beforeend', logoSvg('', 'KeiFlash'));
$('#barLogo').innerHTML = logoSvg('', 'KeiFlash');
setFavicon();
$$('.rail button').forEach(b => { b.querySelector('.k').innerHTML = icon(b.dataset.tab); });
$('#dropIcon').innerHTML = icon('flash');

const scene = startSakura($('#scene'));
function enter() {
  if (!$('#app').hidden) return;
  scene.burst();
  $('#splash').classList.add('out');
  document.body.classList.add('in');
  setTimeout(() => { $('#splash').hidden = true; $('#app').hidden = false; $('#app').classList.add('show'); }, 550);
  if (!navigator.usb) {
    chip('#chipAdapter', 'bad', 'No WebUSB');
    toast('This browser has no WebUSB. Open KeiFlash in Chrome or Edge, served from localhost.');
  }
}
$('#enter').onclick = enter;
addEventListener('keydown', e => { if (e.key === 'Enter' && $('#app').hidden) enter(); });

// ---------------------------------------------------------------- log

const LINES = [];
const con = $('#console');
function log(text, kind = '') {
  const t = new Date().toLocaleTimeString([], {hour12: false});
  LINES.push(`${t}  ${text}`);
  if (LINES.length > 50000) LINES.splice(0, 10000);
  const d = document.createElement('div');
  d.className = kind;
  d.innerHTML = `<span class="t">${t}</span>  ${esc(text)}`;
  con.appendChild(d);
  while (con.childElementCount > 1500) con.firstChild.remove();
  con.scrollTop = con.scrollHeight;
  if (kind !== 'tx' && kind !== 'rx') $('#stLast').textContent = text;
  return d;
}
const trace = (dir, p) => { if ($('#wire').checked) log(`${dir} ${bytes(p.length > 40 ? p.subarray(0, 40) : p)}${p.length > 40 ? ` … (${p.length} B)` : ''}`, dir === '>' ? 'tx' : 'rx'); };
$('#btnClearLog').onclick = () => { con.textContent = ''; LINES.length = 0; };
$('#btnSaveLog').onclick = () => download(new Blob([LINES.join('\n') + '\n']), `keiflash-${stamp()}.log`);

let toastT;
function toast(msg) {
  const t = $('#toast');
  t.textContent = msg; t.hidden = false;
  clearTimeout(toastT);
  toastT = setTimeout(() => { t.hidden = true; }, 5200);
}

function chip(sel, state, text) {
  const c = $(sel);
  c.className = 'chip' + (state ? ' ' + state : '');
  c.querySelector('span').textContent = text;
}

const stamp = () => new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-');
function download(blob, name) {
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = name;
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 4000);
}

// ---------------------------------------------------------------- tabs

function tab(name) {
  $$('.rail button').forEach(b => b.dataset.tab === name ? b.setAttribute('aria-current', 'page') : b.removeAttribute('aria-current'));
  $$('.tab').forEach(t => { t.hidden = t.id !== 'tab-' + name; });
  if (name === 'backups') renderBackups();
  if (name === 'logs') renderLogs();
  if (name === 'flash') renderGate();
}
$$('.rail button').forEach(b => { b.onclick = () => tab(b.dataset.tab); });

// ---------------------------------------------------------------- busy

let wake = null;
async function holdWake() { try { wake = await navigator.wakeLock?.request('screen'); } catch (e) { /* not granted */ } }
document.addEventListener('visibilitychange', () => {
  if (!S.busy) return;
  if (document.hidden) S.hiddenDuring = true;
  else { holdWake(); if (S.hiddenDuring) toast(`Keep KeiFlash in front while it ${S.busy === 'flash' ? 'flashes' : 'reads'}: background tabs run slower.`); }
});
addEventListener('beforeunload', e => { if (S.busy) { e.preventDefault(); e.returnValue = ''; } });

async function run(name, railTab, fn, {quiet = false} = {}) {
  if (S.busy) { toast(`Busy: ${S.busy} is running.`); return; }
  S.busy = name; S.hiddenDuring = false;
  if (watchP) await watchP;
  document.body.dataset.busy = name;
  $$('.rail button').forEach(b => b.classList.toggle('busy', b.dataset.tab === railTab));
  syncButtons();
  await holdWake();
  try { return await fn(); }
  catch (e) {
    log((e.message || String(e)) + (e.recover ? ' ' + e.recover : ''), 'er');
    if (!quiet) toast(e.message || String(e));
    throw e;
  } finally {
    S.busy = null;
    delete document.body.dataset.busy;
    $$('.rail button').forEach(b => b.classList.remove('busy'));
    try { await wake?.release(); } catch (e) { /* gone */ }
    wake = null;
    syncButtons();
  }
}
const quietly = p => p?.catch?.(() => {});

function syncButtons() {
  const b = !!S.busy, up = !!S.bus;
  $('#btnAdapter').disabled = b;
  $('#btnAdapter').classList.toggle('ghost', up);
  $('#btnIdentify').disabled = b || !up;
  $('#btnRead').disabled = b || !up || !S.ecm?.fam?.level41 || S.ecm?.recovery;
  $('#btnReadStop').disabled = S.busy !== 'read';
  $('#btnLive').disabled = (b && S.busy !== 'live') || !up;
  $$('.preset').forEach(p => { p.disabled = b; });
  renderGate();
}

// ---------------------------------------------------------------- adapter

/** Opens `dev` at 500 kbit/s and shows it as the adapter. */
async function openAdapter(dev) {
  chip('#chipAdapter', 'busy', 'Opening');
  const bus = new GsUsb(dev);
  try { await bus.open(500000); }
  catch (e) { chip('#chipAdapter', 'bad', 'Adapter'); throw e; }
  bus.onFrame = dir => { if (dir === 'tx') S.tx++; else S.rx++; meters(); };
  bus.onLost = () => dropBus('the adapter stopped answering');
  S.bus = bus;
  const t = bus.timing;
  chip('#chipAdapter', 'ok', bus.name);
  $('#btnAdapter').textContent = 'Disconnect';
  setKv('#link', [bus.name + ` · ${hex(dev.vendorId, 4)}:${hex(dev.productId, 4)}`, '500 kbit/s', '—', '—']);
  log(`adapter ${bus.name}: clock ${bus.bt.fclk} Hz, brp ${t.brp}, tseg1 ${t.prop + t.ph1}, tseg2 ${t.ph2}`, 'ok');
}

$('#btnAdapter').onclick = async () => {
  let opened = false;
  await quietly(run('adapter', 'ecm', async () => {
    if (S.bus) { S.manualOff = true; await S.bus.close(); dropBus('disconnected'); return; }
    if (!navigator.usb) throw new Error('This browser has no WebUSB. Use Chrome or Edge on localhost.');
    let dev;
    try { dev = await navigator.usb.requestDevice({filters: DEVICES}); }
    catch (e) { if (e.name === 'NotFoundError') return; throw e; }
    S.manualOff = false;
    await openAdapter(dev);
    opened = true;
  }));
  if (opened) quietly(run('identify', 'ecm', identify));
};

/** Reconnects an adapter this browser already knows, unless it was disconnected by hand. */
async function autoConnect() {
  if (S.bus || S.busy || S.manualOff || !navigator.usb) return;
  const devs = await navigator.usb.getDevices().catch(() => []);
  const dev = devs.find(d => DEVICES.some(x => x.vendorId === d.vendorId && x.productId === d.productId));
  if (!dev) return;
  S.busy = 'adapter';
  try { await openAdapter(dev); log('reconnected to the known adapter'); }
  catch (e) { log('known adapter not opened: ' + e.message); chip('#chipAdapter', '', 'Adapter'); }
  finally { S.busy = null; syncButtons(); }
  if (S.bus) quietly(run('identify', 'ecm', identify, {quiet: true}));
}

navigator.usb?.addEventListener('disconnect', e => { if (S.bus && e.device === S.bus.dev) dropBus('the adapter was unplugged'); });

function dropBus(why) {
  S.live.bus = null; S.live.answer = undefined;
  if (S.bus) S.bus.running = false;
  S.bus = null; S.ecm = null;
  renderImage();
  chip('#chipAdapter', '', 'Adapter'); chip('#chipEcm', '', 'ECM');  $('#btnAdapter').textContent = 'Connect adapter';
  setKv('#link', ['—', '—', '—', '—']);
  log('adapter ' + why);
  syncButtons();
}

let meterQ = false;
function meters() {
  if (meterQ) return;
  meterQ = true;
  requestAnimationFrame(() => {
    meterQ = false;
    $('#stTx').textContent = 'TX ' + S.tx.toLocaleString();
    $('#stRx').textContent = 'RX ' + S.rx.toLocaleString();
    $('#stErr').textContent = 'ERR ' + (S.bus?.errors || 0);
  });
}

function setKv(sel, vals) { $$(sel + ' dd').forEach((d, i) => { d.textContent = vals[i] ?? '—'; }); }

// ---------------------------------------------------------------- identify / unlock

const tp = () => new IsoTp(S.bus, S.ecm?.ecu ?? 0x0e, trace);

$('#btnIdentify').onclick = () => quietly(run('identify', 'ecm', identify));

async function identify() {
  chip('#chipEcm', 'busy', 'Asking');
  const found = await rk.probe(S.bus, trace, log);
  if (!found) {
    chip('#chipEcm', 'bad', 'No answer');
    throw new Error('The bus is up but no ECM answered at 0x0E, 0x10 or 0x11. Is the ignition on?');
  }
  const t = new IsoTp(S.bus, found.ecu, trace);
  const items = await rk.readIdentifiers(t);
  const v = items.find(i => i.did === 0xf181)?.text || found.version || '';
  const vin = items.find(i => i.did === 0xf190)?.text || null;
  const hw = items.find(i => i.did === 0xf110)?.text || null;
  const recovery = await rk.inRecovery(t, items);
  const fam = rk.family(v);
  S.ecm = {ecu: found.ecu, version: v, vin, hw, recovery, fam};
  S.live.bus = 'ok'; S.live.answer = v;           // it just answered: no need to wait for the next check
  items.forEach(i => log(`${hex(i.did, 4)} ${i.name}: ${i.text ?? i.note}`));
  if (recovery) log('recovery mode: the boot block is answering, not a program', 'er');
  else if (fam && !fam.flash) log(`${fam.name}: identify only; reading and flashing are built for the TL 3.7 (RK2) and Civic 1.8 (RNA)`);

  const plate = $('#plate');
  $('#plPn').textContent = v || 'No version';
  $('#plPn').classList.toggle('empty', !v);
  $('#plAddr').textContent = `Address 0x${hex(found.ecu)}`;
  $('#plFam').textContent = recovery ? 'Recovery mode: boot block answering' : fam?.name || '';
  $('#plVin').textContent = vin ? 'VIN ' + vin : '';
  plate.classList.remove('got'); void plate.offsetWidth; plate.classList.add('got');
  setKv('#ids', items.map(i => i.text ?? i.note));
  const kv = $$('#link dd');
  kv[2].textContent = `0x${hex(found.ecu)} · 18DA${hex(found.ecu)}F1`;
  kv[3].textContent = recovery ? 'Recovery (boot block)' : 'Program running';
  chip('#chipEcm', recovery ? 'warn' : 'ok', v || 'ECM');
  renderPresets();
  renderImage();
  syncButtons();
}


// ---------------------------------------------------------------- confirm

/** A short in-page confirm; resolves true on Start. */
function ask(title, text, yes = 'Start') {
  const m = $('#modal');
  $('#mTitle').textContent = title;
  $('#mText').textContent = text;
  $('#mYes').textContent = yes;
  m.hidden = false;
  $('#mYes').focus();
  return new Promise(res => {
    const done = v => { m.hidden = true; removeEventListener('keydown', key); res(v); };
    const key = e => { if (e.key === 'Escape') done(false); };
    addEventListener('keydown', key);
    $('#mYes').onclick = () => done(true);
    $('#mNo').onclick = () => done(false);
    m.onclick = e => { if (e.target === m) done(false); };
  });
}

/** Confirms a read of `r`, then starts it and shows the console. */
async function startRead(r, opts) {
  if (!r) return toast('That range is not inside the flash map.');
  const size = r.end - r.start;
  if (!await ask('Start reading the ECM?', `This reads ${kb(size)} now and takes about ${dur(size / 3900)}. Keep the ignition on.`, 'Start read')) return;
  tab('console');
  await quietly(run('read', 'read', () => readRange(r, opts)));
}

// ---------------------------------------------------------------- live

const BIG = ['rpm', 'speed_kmh', 'coolant_c', 'afr1'];

function liveEmpty(text) {
  $('#tiles').innerHTML = `<div class="none"><b>${icon('live')}</b>${esc(text)}</div>`;
}

// Speed and temperature units: imperial unless the user picked metric (click the tile)
const UNITS = (() => { try { return {speed: 'mph', temp: 'F', ...JSON.parse(localStorage.getItem('kf-units') || '{}')}; } catch (e) { return {speed: 'mph', temp: 'F'}; } })();
const kind = c => c.unit === 'km/h' ? 'speed' : c.unit === '°C' ? 'temp' : null;

/** A value in the chosen units: [text, unit]. */
function inUnits(c, x) {
  const k = kind(c);
  if (k === 'speed' && UNITS.speed === 'mph') return [x == null ? '—' : (x * 0.621371).toFixed(c.dp), 'mph'];
  if (k === 'temp' && UNITS.temp === 'F') return [x == null ? '—' : (x * 9 / 5 + 32).toFixed(c.dp), '°F'];
  return [live.show(c, x), c.unit];
}

function liveTiles(columns) {
  S.liveCols = columns;
  const order = [...columns].sort((a, b) => (BIG.includes(b.key) - BIG.includes(a.key)) || (BIG.indexOf(a.key) - BIG.indexOf(b.key)));
  $('#tiles').innerHTML = order.map(c => `<div class="tile${BIG.includes(c.key) ? ' big' : ''}${kind(c) ? ' unit' : ''}" data-k="${c.key}"${kind(c) ? ' title="Click to switch units"' : ''}>
    <span>${esc(c.label)}</span><b>—</b><i>${esc(inUnits(c, null)[1])}</i></div>`).join('');
  liveShow();
}

/** Writes the latest values into the tiles. */
function liveShow() {
  for (const c of S.liveCols || []) {
    const el = $(`.tile[data-k="${c.key}"]`);
    if (!el) continue;
    const [v, u] = inUnits(c, (S.liveLast || {})[c.key]);
    el.querySelector('b').textContent = v;
    el.querySelector('i').textContent = u;
  }
}

$('#tiles').onclick = e => {
  const t = e.target.closest('.tile.unit');
  const c = t && (S.liveCols || []).find(x => x.key === t.dataset.k);
  if (!c) return;
  const k = kind(c);
  UNITS[k] = k === 'speed' ? (UNITS.speed === 'mph' ? 'kmh' : 'mph') : (UNITS.temp === 'F' ? 'C' : 'F');
  try { localStorage.setItem('kf-units', JSON.stringify(UNITS)); } catch (err) { /* private window */ }
  liveShow();
};

$('#btnLive').onclick = () => {
  if (S.busy === 'live') { S.liveStop = true; $('#btnLive').textContent = 'Stopping…'; return; }
  if (!S.bus || !S.ecm) return toast('Identify the ECM first.');
  const record = $('#liveRec').checked;
  const internal = $('#liveMem').checked;
  S.liveStop = false;
  S.liveRows = [];
  S.liveLast = {};
  $('#btnLiveSave').hidden = true;
  quietly(run('live', 'live', async () => {
    $('#btnLive').textContent = 'Stop';
    $('#liveRec').disabled = true;
    $('#liveMem').disabled = true;
    liveEmpty('Asking the ECM which values it answers…');
    const t = new IsoTp(S.bus, S.ecm.ecu, trace);
    let cols = [], q = false, last = {}, secs = 0, source = '';
    try {
      await live.liveLoop(t, {
        dataList: S.ecm.fam?.prefix === '37805-RK2',
        memory: internal ? {values: live.memFor(S.ecm.version), unlock: () => rk.unlock41(t, S.ecm.fam?.level41, log)} : null,
        stop: () => S.liveStop || !S.bus,
        log,
        onStart: (c, src) => { cols = c; source = src; liveTiles(c); },
        onRound: (t1, latest) => {
          last = latest; secs = t1;
          if (record && S.liveRows.length < 500000) S.liveRows.push([t1, {...latest}]);
          if (q) return;
          q = true;
          requestAnimationFrame(() => {
            q = false;
            S.liveLast = last;
            liveShow();
            const m = Math.floor(secs / 60), s2 = String(Math.floor(secs % 60)).padStart(2, '0');
            $('#liveNote').textContent = `${source} · ${record ? `recording, ${S.liveRows.length.toLocaleString()} rows` : 'not recording'} · ${m}:${s2}`;
          });
        },
      });
    } finally {
      $('#btnLive').textContent = 'Start';
      $('#liveRec').disabled = false;
      $('#liveMem').disabled = false;
      S.liveCols = cols;
      if (record && S.liveRows.length) {
        const rows = S.liveRows.length;
        try {
          S.lastLog = await saveLog({when: new Date().toISOString(), version: S.ecm?.version || '', vin: S.ecm?.vin || '',
            ecu: S.ecm?.ecu, source, seconds: secs, rows, columns: cols, csv: live.csv(cols, S.liveRows)});
          $('#btnLiveSave').hidden = false;
          $('#liveNote').textContent = `Stopped · ${rows.toLocaleString()} rows saved to Logs`;
          log(`live: stopped, ${rows} rows saved to Logs`);
        } catch (e) {
          $('#liveNote').textContent = 'Stopped · the recording could not be saved: ' + e.message;
          log('live: recording not saved: ' + e.message, 'er');
        }
        S.liveRows = [];
      } else $('#liveNote').textContent = 'Stopped.';
    }
  }));
};

$('#btnLiveSave').onclick = () => { tab('logs'); if (S.lastLog) openLog(S.lastLog); };

// ---------------------------------------------------------------- logs

const mmss = t => `${Math.floor(t / 60)}:${String(Math.floor(t % 60)).padStart(2, '0')}`;
const logTitle = l => l.name || `${l.version || 'ECM'} · ${new Date(l.when).toLocaleString()}`;

async function renderLogs() {
  const list = await listLogs().catch(() => []);
  const el = $('#llist');
  if (!list.length) { el.innerHTML = `<div class="none"><b>${icon('logs')}</b>No recordings yet. Record on the Live tab and stop: it is saved here.</div>`; return; }
  el.innerHTML = list.map(l => `<div class="brow">
    <div class="bname" data-lid="${l.id}"><b>${esc(logTitle(l))}</b><small>${l.name ? esc(new Date(l.when).toLocaleString()) + ' · ' : ''}${mmss(l.seconds || 0)} · ${(l.rows || 0).toLocaleString()} rows · ${esc(l.source || '')}${l.vin ? ' · VIN ' + esc(l.vin) : ''}</small></div>
    <div><small>${l.columns?.length || 0} value${l.columns?.length === 1 ? '' : 's'}</small><code>${kb(l.size)}</code></div>
    <div class="btns"><button class="px sm" data-lview="${l.id}">View</button><button class="px sm ghost" data-lcsv="${l.id}">Save .csv</button><button class="px sm ghost" data-lren="${l.id}">Rename</button><button class="px sm ghost" data-ldel="${l.id}">Delete</button></div></div>`).join('');
}

/** A recording's CSV as {t: number[], v: {key: number[]}}. */
function parseCsv(text) {
  const lines = text.trim().split('\n'), keys = lines[0].split(',').slice(1);
  const t = [], v = Object.fromEntries(keys.map(k => [k, []]));
  for (let i = 1; i < lines.length; i++) {
    const c = lines[i].split(',');
    t.push(+c[0]);
    keys.forEach((k, j) => v[k].push(c[j + 1] === '' ? null : +c[j + 1]));
  }
  return {t, v};
}

let viewing = null, chartRo = null;
async function openLog(id) {
  const l = await getLog(id);
  if (!l) return toast('That recording is gone.');
  const data = parseCsv(l.csv);
  const cols = (l.columns || []).filter(c => data.v[c.key]?.some(x => x != null));
  viewing = {l, data, cols};
  $('#viewer').hidden = false;
  $('#vTitle').textContent = logTitle(l);
  $('#vSub').textContent = `${mmss(l.seconds || 0)} · ${(l.rows || 0).toLocaleString()} rows · ${l.source || ''}`;
  const sel = $('#vKey');
  sel.innerHTML = cols.map(c => `<option value="${c.key}">${esc(c.label)}${c.unit ? ' (' + esc(c.unit) + ')' : ''}</option>`).join('');
  sel.value = cols.find(c => c.key === 'rpm') ? 'rpm' : cols[0]?.key || '';
  drawChart();
  $('#viewer').scrollIntoView({block: 'start', behavior: 'smooth'});
}
$('#vKey').onchange = () => drawChart();
$('#vClose').onclick = () => { $('#viewer').hidden = true; viewing = null; };

function drawChart() {
  const box = $('#vChart');
  if (!viewing) return;
  const {data, cols} = viewing, key = $('#vKey').value, col = cols.find(c => c.key === key);
  const ys = data.v[key] || [], pts = [];
  data.t.forEach((t, i) => { if (ys[i] != null) pts.push([t, ys[i]]); });
  if (!col || !pts.length) { box.innerHTML = ''; $('#vStats').textContent = 'No values recorded for this one.'; return; }
  const vals = pts.map(p => p[1]), lo = Math.min(...vals), hi = Math.max(...vals), avg = vals.reduce((a, b) => a + b, 0) / vals.length;
  $('#vStats').innerHTML = `<span>Min<b>${live.show(col, lo)}</b></span><span>Average<b>${live.show(col, avg)}</b></span><span>Max<b>${live.show(col, hi)}</b></span>${col.unit ? `<span>${esc(col.unit)}</span>` : ''}`;
  const draw = () => {
    const W = box.clientWidth, H = box.clientHeight, L = 52, R = 12, T = 10, B = 26;
    const t0 = pts[0][0], t1 = Math.max(pts[pts.length - 1][0], t0 + 1);
    const pad = (hi - lo) * 0.08 || Math.abs(hi) * 0.1 || 1, y0 = lo - pad, y1 = hi + pad;
    const X = t => L + (t - t0) / (t1 - t0) * (W - L - R), Y = v => T + (1 - (v - y0) / (y1 - y0)) * (H - T - B);
    const step = Math.max(1, Math.floor(pts.length / (W * 1.5)));
    let d = '';
    for (let i = 0; i < pts.length; i += step) d += (d ? 'L' : 'M') + X(pts[i][0]).toFixed(1) + ' ' + Y(pts[i][1]).toFixed(1);
    const raw = (y1 - y0) / 4, mag = 10 ** Math.floor(Math.log10(raw)), f = raw / mag;
    const stepY = (f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : 10) * mag, yt = [];
    for (let v = Math.ceil(y0 / stepY) * stepY; v <= y1; v += stepY) yt.push(v);
    const xt = [0, 1, 2, 3, 4].map(i => t0 + (t1 - t0) * i / 4);
    box.innerHTML = `<svg viewBox="0 0 ${W} ${H}" role="img" aria-label="${esc(col.label)} over time">
      ${yt.map(v => `<line x1="${L}" x2="${W - R}" y1="${Y(v)}" y2="${Y(v)}" stroke="#f1cadb"/><text x="${L - 8}" y="${Y(v) + 4}" text-anchor="end">${live.show(col, v)}</text>`).join('')}
      ${xt.map(t => `<text x="${X(t)}" y="${H - 6}" text-anchor="middle">${mmss(t)}</text>`).join('')}
      <path d="${d}" fill="none" stroke="#ef5b9c" stroke-width="2" stroke-linejoin="round"/></svg>`;
  };
  chartRo?.disconnect();
  chartRo = new ResizeObserver(draw);
  chartRo.observe(box);
}

$('#llist').onclick = async e => {
  const g = a => e.target.closest(`[${a}]`);
  if (g('data-lview')) return openLog(+g('data-lview').dataset.lview);
  if (g('data-lcsv')) {
    const l = await getLog(+g('data-lcsv').dataset.lcsv);
    const base = l.name ? l.name.replace(/[^\w.\- ]+/g, '_') : `live-${l.version || 'ecm'}-${l.when.slice(0, 19).replace(/[:T]/g, '-')}`;
    return download(new Blob([l.csv], {type: 'text/csv'}), base + '.csv');
  }
  if (g('data-lren')) {
    const id = +g('data-lren').dataset.lren, cell = $(`.bname[data-lid="${id}"]`), l = await getLog(id);
    cell.innerHTML = `<div class="rename"><input type="text" maxlength="80" value="${esc(l.name || logTitle(l))}" aria-label="Recording name">
      <button class="px sm" data-lsave="${id}">Save</button><button class="px sm ghost" data-lcancel>Cancel</button></div>`;
    const inp = cell.querySelector('input');
    inp.focus(); inp.select();
    inp.onkeydown = k => { if (k.key === 'Enter') cell.querySelector('[data-lsave]').click(); if (k.key === 'Escape') renderLogs(); };
    return;
  }
  if (g('data-lsave')) {
    const id = +g('data-lsave').dataset.lsave;
    try { await renameLog(id, $(`.bname[data-lid="${id}"] input`).value); } catch (err) { toast(err.message); }
    renderLogs();
    if (viewing?.l.id === id) openLog(id);
    return;
  }
  if (g('data-lcancel')) return renderLogs();
  const del = g('data-ldel');
  if (del) {
    if (del.dataset.armed) {
      const id = +del.dataset.ldel;
      await deleteLog(id);
      if (viewing?.l.id === id) $('#vClose').click();
      log('recording deleted');
      return renderLogs();
    }
    del.dataset.armed = '1';
    del.textContent = 'Confirm delete';
    setTimeout(() => { if (del.isConnected) { delete del.dataset.armed; del.textContent = 'Delete'; } }, 3000);
  }
};

// ---------------------------------------------------------------- read

/** The connected ECM's flash map, or the TL's before one is identified. */
const flashMap = () => S.ecm?.fam?.readEnd ? S.ecm.fam : rk.FAMILIES[0];

function presets() {
  const f = flashMap(), end = f.readEnd;
  return [
    {name: 'Boot block', start: 0, end: f.bootEnd},
    {name: 'Program + calibration', start: f.bootEnd, end},
    {name: 'Whole ECM', start: 0, end},
    {name: 'Custom', custom: true},
  ];
}
function renderPresets() {
  $('#presets').innerHTML = presets().map((p, i) => `<button class="preset" data-i="${i}" aria-pressed="${i === S.preset}">
    <b>${esc(p.name)}</b>${p.custom ? '<span>Your own range</span>' : `<span>${kb(p.end - p.start)} · about ${dur((p.end - p.start) / 3900)}</span>`}</button>`).join('');
  pick(S.preset);
}
function pick(i) {
  S.preset = i;
  const p = presets()[i];
  $$('.range').forEach(l => { l.hidden = !p.custom; });
  if (!p.custom) {
    $('#rStart').value = '0x' + hex(p.start, 6);
    $('#rEnd').value = '0x' + hex(p.end, 6);
  } else $('#rStart').focus();
  $$('.preset').forEach(b => b.setAttribute('aria-pressed', +b.dataset.i === i));
}
$('#presets').onclick = e => { const b = e.target.closest('.preset'); if (b && !S.busy) pick(+b.dataset.i); };

function range() {
  const a = parseInt($('#rStart').value, 16), b = parseInt($('#rEnd').value, 16);
  const end = flashMap().readEnd;
  if (!(a >= 0) || !(b > a) || b > end) return null;
  return {start: a, end: b};
}

function meter(prefix) {
  const t0 = performance.now();
  let q = false, last = 0;
  return (done, total) => {
    last = done;
    if (q) return;
    q = true;
    requestAnimationFrame(() => {
      q = false;
      const s = (performance.now() - t0) / 1000, rate = last / Math.max(s, 0.001);
      $(`#${prefix === 'r' ? 'read' : 'flash'}Prog .pbar i`).style.width = (last / total * 100).toFixed(2) + '%';
      $(`#${prefix}Done`).textContent = `${(last / total * 100).toFixed(1)} %  ·  ${kb(last)} of ${kb(total)}`;
      $(`#${prefix}Rate`).textContent = `${Math.round(rate).toLocaleString()} B/s`;
      $(`#${prefix}Eta`).textContent = `${dur((total - last) / rate)} left`;
      if (S.progLine) {
        const line = `${prefix === 'r' ? 'reading' : 'writing'} ${(last / total * 100).toFixed(1)} %  ·  ${kb(last)} of ${kb(total)}  ·  ${Math.round(rate).toLocaleString()} B/s  ·  ${dur((total - last) / rate)} left`;
        S.progLine.lastChild.textContent = '  ' + line;
        $('#stLast').textContent = line;
      }
    });
  };
}

$('#btnReadStop').onclick = () => { S.stop = true; log('stopping after the current request…'); };

$('#btnRead').onclick = () => startRead(range());

async function readRange(r, {asBackup = false} = {}) {
  if (!r) throw new Error('That range is not inside the flash map.');
  S.stop = false;
  $('#readResult').hidden = true;
  $('#readProg .pbar').classList.add('run');
  const t = tp();
  await rk.unlock41(t, S.ecm.fam.level41, log);
  log(`reading 0x${hex(r.start, 6)}–0x${hex(r.end - 1, 6)} (${kb(r.end - r.start)})`);
  S.progLine = log('reading 0.0 %', 'prog');
  const t0 = performance.now();
  let res;
  try {
    res = await rk.dump(t, r.start, r.end, {progress: meter('r'), stop: () => S.stop});
  } finally {
    S.progLine = null;
    $('#readProg .pbar').classList.remove('run');
  }
  const secs = (performance.now() - t0) / 1000;
  const sha = await rk.sha256(res.data);
  const whole = !res.stopped && r.start === 0 && r.end === flashMap().readEnd;
  log(`${res.stopped ? 'stopped' : 'read'} ${res.data.length.toLocaleString()} bytes in ${dur(secs)} · sha256 ${sha}`, 'ok');
  const name = `${S.ecm.version || 'ecm'}${S.ecm.vin ? '-' + S.ecm.vin : ''}-${hex(r.start, 6)}-${hex(r.start + res.data.length - 1, 6)}.bin`;
  S.read = {data: res.data, name};
  let saved = '';
  if (whole) {
    await saveBackup({data: res.data, ecu: S.ecm.ecu, vin: S.ecm.vin, version: S.ecm.version, sha, start: 0});
    saved = 'Saved as this ECM\'s backup.';
    log('backup saved in this browser', 'ok');
  }
  const box = $('#readResult');
  box.hidden = false;
  box.className = 'result' + (res.stopped ? ' bad' : '');
  box.innerHTML = `<h3>${res.stopped ? 'Stopped' : 'Read complete'}</h3>
    <p>${res.data.length.toLocaleString()} bytes in ${dur(secs)}. ${saved}</p><p><code>sha256 ${sha}</code></p>
    <div class="btns"><button class="px sm" id="btnSaveRead">Save ${esc(name)}</button></div>`;
  $('#btnSaveRead').onclick = () => download(new Blob([S.read.data]), S.read.name);
  if (asBackup) return whole;
  syncButtons();
  return whole;
}

// ---------------------------------------------------------------- flash

const drop = $('#drop');
$('#file').onchange = e => e.target.files[0] && openFile(e.target.files[0]);
drop.addEventListener('dragover', e => { e.preventDefault(); drop.classList.add('over'); });
drop.addEventListener('dragleave', () => drop.classList.remove('over'));
drop.addEventListener('drop', e => { e.preventDefault(); drop.classList.remove('over'); if (e.dataTransfer.files[0]) openFile(e.dataTransfer.files[0]); });

async function openFile(f) {
  if (S.busy) return toast('Busy: wait for the current job.');
  try {
    log(`opening ${f.name} (${kb(f.size)})`);
    S.img = await rk.loadImage(f.name, await f.arrayBuffer());
    S.img.notes.forEach(n => log(n));
    log(`${f.name}: installs ${S.img.installs}, ${S.img.problems.length ? 'refused: ' + S.img.problems.join('; ') : 'checks passed'}`, S.img.problems.length ? 'er' : 'ok');
  } catch (e) {
    S.img = null;
    log(`${f.name}: ${e.message}`, 'er');
    toast(e.message);
  }
  $('#flashResult').hidden = true;
  renderImage();
  renderGate();
}

function renderImage() {
  const img = S.img, body = $('#flashBody');
  body.hidden = !img;
  if (!img) return;
  const ecmV = S.ecm?.version?.replace(/[\0 .]+$/, '');
  $('#imgCard').innerHTML = `
    <div class="imgtop"><span class="v">${esc(img.installs)}</span><span class="tag2">${img.kind === 'rwd' ? 'Rewrite file' : 'Bin image'}</span></div>
    <p class="note" style="margin:0 0 6px">${esc(img.name)}</p>
    <h3 style="margin-top:14px">Applies to</h3>
    <div class="vers">${img.kind === 'bin' ? `<span class="${ecmV?.startsWith(img.family) ? 'hit' : ''}">${esc(img.family)}* (any of this family)</span>`
      : img.versions.map(v => `<span class="${v === ecmV ? 'hit' : ''}">${esc(v)}</span>`).join('')}</div>
    <dl class="kv">
      <dt>Checksums</dt><dd>${img.problems.some(p => /checksum|sum/.test(p)) ? 'Wrong' : 'Corrected'}</dd>
    </dl>
    ${img.notes.length ? `<p class="note">${img.notes.map(esc).join('<br>')}</p>` : ''}
    ${img.problems.length ? `<div class="problems"><b>Refused:</b> ${img.problems.map(esc).join('; ')}</div>` : ''}`;
  const rec = !!S.ecm?.recovery;
  $('#tkRecWrap').hidden = !rec;
  if (rec) $('#tkRecovery').checked = true;
}

let gateState = {ok: false};
async function renderGate() {
  const g = $('#gate'), img = S.img, ecm = S.ecm;
  await renderReady();
  if (!g || !img) { $('#btnHold').disabled = true; return; }
  const recovery = !!ecm?.recovery && $('#tkRecovery').checked;
  const items = [];
  const add = (ok, text, sub = '', extra = '') => items.push({ok, text, sub, extra});
  add(!!S.bus, 'Adapter connected', S.bus ? S.bus.name : 'Connect it in the title bar');
  add(!!ecm && S.live.answer != null, 'ECM identified and answering', !ecm ? 'ECM tab → Identify' : S.live.answer == null ? 'silent right now: ignition on?' : `${ecm.version || 'no version'} at 0x${hex(ecm.ecu)}`);
  add(!img.problems.length, 'File passes its checks', img.problems[0] || 'checksums, scramble round-trip, app region');
  if (ecm) {
    add(img.ecu === ecm.ecu, 'Same ECU address', `file 0x${hex(img.ecu)}, ECM 0x${hex(ecm.ecu)}`);
    if (recovery) add(true, 'Version check skipped', 'recovery: the boot block reports its own version');
    else add(!!rk.keysFor(img, ecm.version), 'File applies to this ECM', `ECM reports ${ecm.version || 'nothing'}`);
    if (!recovery && ecm.fam && !ecm.fam.flash) add(false, 'Supported family', `${ecm.fam.name}: flashing is built for the TL 3.7 (RK2) and Civic 1.8 (RNA)`);
    if (!recovery) {
      const b = await backupFor(ecm.ecu, ecm.vin, ecm.fam?.readEnd);
      add(!!b, 'Backup of this ECM', b ? `${new Date(b.when).toLocaleString()} · ${b.version}` : `No full read of ${ecm.vin ? 'VIN ' + ecm.vin : 'this ECM'} yet (about 9 min)`,
        b || S.busy ? '' : '<button class="px sm ghost" id="btnBackupNow">Read backup now</button>');
    }
  }
  const ticks = $('#tkPower').checked && $('#tkEngine').checked;
  add(ticks, 'Power and ignition confirmed', 'tick both boxes below');
  g.innerHTML = items.map(i => `<li class="${i.ok ? 'ok' : 'bad'}"><span>${esc(i.text)}<small>${esc(i.sub)}</small>${i.extra}</span></li>`).join('');
  const bn = $('#btnBackupNow');
  if (bn) bn.onclick = () => startRead({start: 0, end: flashMap().readEnd}, {asBackup: true});
  gateState = {ok: items.every(i => i.ok) && !S.busy, recovery};
  $('#btnHold').disabled = !gateState.ok;
  $('#holdNote').textContent = gateState.ok ? 'Press and hold for two seconds. It cannot be stopped once it starts.' : 'Every line above must be green.';
}
['#tkPower', '#tkEngine', '#tkRecovery'].forEach(s => { $(s).onchange = renderGate; });

/** The ECM tab's short version of the flash checklist. */
async function renderReady() {
  const ecm = S.ecm, L = S.live, b = ecm && !ecm.recovery ? await backupFor(ecm.ecu, ecm.vin, ecm.fam?.readEnd) : null;
  const rows = [
    S.bus ? ['ok', 'Adapter connected', S.bus.name]
      : L.plugged ? ['warn', 'Adapter plugged in', 'Click Connect adapter, top right'] : ['bad', 'Adapter not connected', 'Plug in the CANable, then Connect adapter'],
    !S.bus ? ['', 'CAN bus', 'Checked once the adapter is connected']
      : L.bus === 'ok' ? ['ok', 'CAN bus', 'Frames are acknowledged']
      : L.bus === 'noack' ? ['bad', 'CAN bus', 'Nothing acknowledges: check the cable, 12 V and ignition'] : ['', 'CAN bus', 'Checking…'],
    !S.bus || L.bus !== 'ok' ? ['', 'ECM answering', ecm ? `last seen as ${ecm.version}` : 'Checked once the bus is up']
      : L.answer == null ? ['bad', 'ECM answering', 'Silent at 0x' + hex(ecm?.ecu ?? 0x0e) + ': is the ignition on?']
      : ecm ? ['ok', 'ECM answering', `${ecm.version} at 0x${hex(ecm.ecu)}`] : ['warn', 'ECM answering', 'Identifying…'],
    !ecm ? ['', 'Supported for flashing', 'Checked after identify']
      : ecm.recovery || ecm.fam?.flash ? ['ok', 'Supported for flashing', ecm.recovery ? 'recovery mode' : ecm.fam.name] : ['bad', 'Supported for flashing', ecm.fam?.name || 'unknown family'],
    !ecm ? ['', 'Backup of this ECM', 'Checked after identify']
      : b || ecm.recovery ? ['ok', 'Backup of this ECM', b ? new Date(b.when).toLocaleString() : 'not needed in recovery'] : ['bad', 'Backup of this ECM', 'Read → Whole ECM'],
    S.img && !S.img.problems.length ? ['ok', 'File loaded', S.img.installs]
      : S.img ? ['bad', 'File loaded', 'the file was refused'] : ['', 'File loaded', 'Flash → drop a file'],
  ];
  $('#readyTitle').textContent = rows.every(r => r[0] === 'ok') ? 'Ready to flash' : 'Not ready to flash';
  $('#readyList').innerHTML = rows.map(([st, t, sub]) => `<li class="${st}"><span>${esc(t)}<small>${esc(sub)}</small></span></li>`).join('');
}

// ---------------------------------------------------------------- live status

let watchP = null, watchBusy = false;

/** Asks the ECM for its version while nothing else runs; keeps the checklist current. */
function watch() {
  if (!S.bus || S.busy || watchP) return;
  watchP = (async () => {
    const L = S.live, bus = S.bus;
    // after an unacknowledged frame the adapter keeps retrying it: wait for its echo instead of adding more
    if (L.bus === 'noack' && !(bus.lastEchoAt > L.since)) return;
    L.since = performance.now();
    const t = new IsoTp(bus, S.ecm?.ecu ?? 0x0e, null);
    let v = null, st = 'ok';
    try { v = await rk.readVersion(t, 700, true); }
    catch (e) { if (e.noAck) st = 'noack'; else if (e.nrc != null) v = S.ecm?.version ?? ''; }
    const was = `${L.bus}|${L.answer}`;
    L.bus = st; L.answer = st === 'ok' ? v : undefined;
    if (`${L.bus}|${L.answer}` !== was) {
      if (st === 'noack') log('CAN bus: nothing acknowledges', 'er');
      else if (v == null) log('ECM silent');
      else log('ECM answering');
      chip('#chipEcm', st !== 'ok' || v == null ? (S.ecm ? 'bad' : '') : 'ok', v || (S.ecm ? 'Silent' : 'ECM'));
    }
    if (st === 'ok' && v && (!S.ecm || rk.family(v)?.prefix !== S.ecm.fam?.prefix || v !== S.ecm.version)) watchBusy = true;
    renderGate();
  })().catch(() => {}).finally(() => {
    watchP = null;
    if (watchBusy) { watchBusy = false; if (!S.busy) quietly(run('identify', 'ecm', identify)); }
  });
}
setInterval(watch, 2500);

async function plugged() {
  const devs = await navigator.usb?.getDevices?.().catch(() => []) || [];
  S.live.plugged = devs.some(d => DEVICES.some(x => x.vendorId === d.vendorId && x.productId === d.productId));
  renderGate();
  autoConnect();
}
navigator.usb?.addEventListener('connect', () => { S.manualOff = false; plugged(); });
navigator.usb?.addEventListener('disconnect', () => setTimeout(plugged, 50));
plugged();

// hold to flash
const hold = $('#btnHold');
let holdT = null, holdStart = 0;
function holdDown(e) {
  if (hold.disabled || holdT) return;
  e?.preventDefault();
  holdStart = performance.now();
  const step = () => {
    const f = Math.min(1, (performance.now() - holdStart) / 2000);
    hold.querySelector('.fill').style.width = f * 100 + '%';
    if (f >= 1) { holdUp(true); confirmFlash(); return; }
    holdT = requestAnimationFrame(step);
  };
  holdT = requestAnimationFrame(step);
}
function holdUp(done) {
  if (holdT) cancelAnimationFrame(holdT);
  holdT = null;
  if (done !== true) hold.querySelector('.fill').style.width = '0';
}
hold.addEventListener('pointerdown', holdDown);
['pointerup', 'pointerleave', 'pointercancel'].forEach(ev => hold.addEventListener(ev, holdUp));
hold.addEventListener('keydown', e => { if ((e.key === ' ' || e.key === 'Enter') && !e.repeat) holdDown(e); });
hold.addEventListener('keyup', e => { if (e.key === ' ' || e.key === 'Enter') holdUp(); });

const STAGES = [['check', '1', 'Check'], ['unlock', '2', 'Unlock'], ['erase', '3', 'Erase'], ['write', '4', 'Write'], ['verify', '5', 'Verify'], ['restart', '6', 'Restart'], ['confirm', '7', 'Confirm']];
function stage(name, failed) {
  const i = STAGES.findIndex(s => s[0] === name);
  $$('.stage').forEach((el, k) => {
    el.className = 'stage' + (k < i ? ' done' : k === i ? (failed ? ' fail' : ' now') : '');
  });
}

/** The last word before a flash: a short confirm, then the console. */
async function confirmFlash() {
  const img = S.img;
  hold.querySelector('.fill').style.width = '0';
  if (!await ask('Flash the ECM?', `This erases the ECM and writes ${img.installs} (${kb(img.size)}). Keep the ignition on and the cable in until it says complete.`, 'Flash')) return;
  tab('console');
  startFlash();
}

function startFlash() {
  const img = S.img, recovery = gateState.recovery;
  quietly(run('flash', 'flash', async () => {
    $('#stages').hidden = false;
    $('#stages').innerHTML = STAGES.map(s => `<div class="stage"><b>${s[1]}</b>${s[2]}</div>`).join('');
    $('#flashProg').hidden = false;
    $('#flashResult').hidden = true;
    $('#flashProg .pbar i').style.width = '0';
    $('#fDone').textContent = 'Starting'; $('#fRate').textContent = ''; $('#fEta').textContent = '';
    log(`flash: ${img.name} → ${img.installs}${recovery ? ' (recovery)' : ''}`, 'ok');
    let current = 'check';
    const t = new IsoTp(S.bus, S.ecm.ecu, trace);
    const prog = meter('f');
    try {
      const r = await rk.flash(t, img, {recovery, log, progress: prog, step: s => {
        current = s; stage(s);
        if (s === 'write') {
          $('#flashProg .pbar').classList.add('run');
          S.progLine = log('writing 0.0 %', 'prog');
        } else S.progLine = null;
      }});
      $('#flashProg .pbar').classList.remove('run');
      current = 'confirm'; stage('confirm');
      if (!r.restarting) toast('Cycle ECM power now (off, then on). Waiting up to a minute for its version.');
      $('#fDone').textContent = r.restarting ? 'ECM restarting, waiting for its version' : 'Cycle ECM power, waiting for its version';
      const v = await rk.confirmVersion(t, img, {log});
      stage('done');
      $$('.stage').forEach(el => { el.className = 'stage done'; });
      S.ecm.version = v; S.ecm.recovery = false; S.ecm.fam = rk.family(v);
      $('#plPn').textContent = v; chip('#chipEcm', 'ok', v);
      $('#fDone').textContent = 'Complete';
      result('#flashResult', true, 'Flash complete', `The ECM reports <b>${esc(v)}</b>.`);
      log('ECM flash complete: ' + v, 'ok');
    } catch (e) {
      S.progLine = null;
      $('#flashProg .pbar').classList.remove('run');
      stage(current, true);
      result('#flashResult', false, 'Flash stopped', esc(e.message) + (e.recover ? `<br><br><b>${esc(e.recover)}</b>` : ''));
      throw e;
    }
  }));
}

function result(sel, ok, title, html) {
  const b = $(sel);
  b.hidden = false;
  b.className = 'result' + (ok ? '' : ' bad');
  b.innerHTML = `<h3>${esc(title)}</h3><p>${html}</p>`;
}

// ---------------------------------------------------------------- backups

async function renderBackups() {
  const list = await listBackups().catch(() => []);
  const el = $('#blist');
  if (!list.length) { el.innerHTML = `<div class="none"><b>${icon('backups')}</b>No backups yet. A whole-ECM read is kept here by itself.</div>`; return; }
  const keep = originals(list);
  el.innerHTML = list.map(b => `<div class="brow">
    <div class="bname" data-id="${b.id}"><b>${esc(b.name || b.version || 'Unknown version')}${keep.has(b.id) ? ' <span class="tag2">Original</span>' : ''}</b><small>${b.name ? esc(b.version || '') + ' · ' : ''}${new Date(b.when).toLocaleString()} · address 0x${hex(b.ecu)}${b.vin ? ' · VIN ' + esc(b.vin) : ''}</small></div>
    <div><small>${kb(b.size)}</small><code>${esc(b.sha.slice(0, 32))}…</code></div>
    <div class="btns"><button class="px sm" data-dl="${b.id}">Save .bin</button><button class="px sm ghost" data-ren="${b.id}">Rename</button>${keep.has(b.id) ? '' : `<button class="px sm ghost" data-del="${b.id}">Delete</button>`}</div></div>`).join('');
}
$('#blist').onclick = async e => {
  const dl = e.target.closest('[data-dl]'), del = e.target.closest('[data-del]'), ren = e.target.closest('[data-ren]');
  if (dl) {
    const b = await getBackup(+dl.dataset.dl);
    const base = b.name ? b.name.replace(/[^\w.\- ]+/g, '_') : `backup-${b.version || 'ecm'}${b.vin ? '-' + b.vin : ''}-${b.when.slice(0, 10)}`;
    download(new Blob([b.data]), base + '.bin');
  } else if (ren) {
    const id = +ren.dataset.ren, cell = $(`.bname[data-id="${id}"]`), b = await getBackup(id);
    cell.innerHTML = `<div class="rename"><input type="text" maxlength="80" value="${esc(b.name || b.version || '')}" aria-label="Backup name">
      <button class="px sm" data-save="${id}">Save</button><button class="px sm ghost" data-cancel>Cancel</button></div>`;
    const inp = cell.querySelector('input');
    inp.focus(); inp.select();
    inp.onkeydown = k => { if (k.key === 'Enter') cell.querySelector('[data-save]').click(); if (k.key === 'Escape') renderBackups(); };
  } else if (e.target.closest('[data-save]')) {
    const id = +e.target.closest('[data-save]').dataset.save, v = $(`.bname[data-id="${id}"] input`).value;
    try { await renameBackup(id, v); log('backup renamed: ' + (v.trim() || 'default name')); } catch (err) { toast(err.message); }
    renderBackups();
  } else if (e.target.closest('[data-cancel]')) {
    renderBackups();
  } else if (del) {
    if (del.dataset.armed) {
      try { await deleteBackup(+del.dataset.del); log('backup deleted'); } catch (err) { toast(err.message); }
      renderBackups(); renderGate(); return;
    }
    del.dataset.armed = '1';
    del.textContent = 'Confirm delete';
    setTimeout(() => { if (del.isConnected) { delete del.dataset.armed; del.textContent = 'Delete'; } }, 3000);
  }
};

// ---------------------------------------------------------------- start

renderPresets();
liveEmpty('Identify the ECM, then press Start.');
syncButtons();
log('KeiFlash web ready. Connect the adapter to begin.');
