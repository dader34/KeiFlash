/**
 * @file KeiFlash web UI: splash, adapter, identify, unlock, read, flash,
 * backups and the console.
 *
 * - A flash outside recovery needs a backup of the connected ECM first, except
 *   when served from this machine (dev).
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
import * as stock from './stock.js';
import * as tune from './tune.js';
import * as fast from './fast.js';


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
  if (name === 'stock' && !DEV) name = 'ecm';
  $$('.rail button').forEach(b => b.dataset.tab === name ? b.setAttribute('aria-current', 'page') : b.removeAttribute('aria-current'));
  $$('.tab').forEach(t => { t.hidden = t.id !== 'tab-' + name; });
  if (name === 'backups') renderBackups();
  if (name === 'logs') renderLogs();
  if (name === 'flash') renderGate();
  if (name === 'stock') renderStock();
  if (name === 'tune') renderTune();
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

/** Served from this machine: Flash is always shown and needs no backup first, and Stock files exist. */
const DEV = ['localhost', '127.0.0.1'].includes(location.hostname);
$('.rail button[data-tab="stock"]').hidden = !DEV;

function syncButtons() {
  const b = !!S.busy, up = !!S.bus;
  // Live, Read and Flash appear once an ECM is identified; Flash always does on this machine
  const known = !!S.ecm, dev = DEV;
  for (const t of ['live', 'read', 'flash', 'tune']) {
    const btn = $(`.rail button[data-tab="${t}"]`);
    // Tune is for the TL 3.7 only
    btn.hidden = t === 'tune' ? !dev && !tuneCar(S.ecm) : !known && !(dev && t === 'flash');
    if (btn.hidden && btn.hasAttribute('aria-current') && !S.busy) tab('ecm');
  }
  $('#btnAdapter').disabled = b;
  $('#btnAdapter').classList.toggle('ghost', up);
  $('#btnIdentify').disabled = b || !up;
  $('#btnCodes').disabled = b || !up || !S.ecm;
  $('#btnRead').disabled = b || !up || !S.ecm?.fam?.level41 || S.ecm?.recovery;
  $('#btnReadStop').disabled = S.busy !== 'read';
  $('#btnLive').disabled = (b && S.busy !== 'live') || !up;
  $$('.preset').forEach(p => { p.disabled = b; });
  $('#btnTuneCar').disabled = b || !up || !S.ecm?.fam?.level41 || S.ecm?.recovery;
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
  S.bus = null; S.ecm = null; S.car = null; TU.live = false;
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
$('#btnCodes').onclick = () => quietly(run('codes', 'ecm', async () => {
  const c = await live.readCodes(tp());
  const say = x => x == null ? 'no answer' : x.length ? x.join(', ') : 'none';
  const line = `trouble codes: stored ${say(c.stored)}; pending ${say(c.pending)}`;
  log(line);
  toast(line);
}));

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
  S.car = null; TU.live = false;
  S.live.bus = 'ok'; S.live.answer = v;           // it just answered: no need to wait for the next check
  items.forEach(i => log(`${hex(i.did, 4)} ${i.name}: ${i.text ?? i.note}`));
  if (recovery) log('recovery mode: the boot block is answering, not a program', 'er');
  else if (fam && !fam.flash) log(fam.level41 ? `${fam.name}: reads and backups use its read key (algorithm 0x${hex(fam.level41.alg)}); flashing is only enabled for the TL 3.7 (RK2) and Civic 1.8 (RNA)`
    : `${fam.name}: identify only; no read key is known for this ECM`);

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
  if (tuneCar(S.ecm) && !recovery) {
    const ecm = S.ecm;
    ecm.tuned = await tuneInstalled(t).catch(() => false);
    if (ecm.tuned) log('this ECM runs the KeiFlash custom tune', 'ok');
    if (S.ecm === ecm) renderTune();
  }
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
  if (S.busy === 'live') {
    // a second click saves at once: the loop can be waiting on a frame the adapter cannot send
    if (S.liveStop) liveSave();
    S.liveStop = true;
    $('#btnLive').textContent = 'Stopping…';
    return;
  }
  if (!S.bus || !S.ecm) return toast('Identify the ECM first.');
  const record = $('#liveRec').checked;
  const internal = $('#liveMem').checked;
  S.liveStop = false;
  S.liveRows = [];
  S.liveLast = {};
  S.liveMeta = null;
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
        onStart: (c, src) => { cols = c; source = src; S.liveMeta = {cols: c, source: src}; liveTiles(c); },
        onRound: (t1, latest) => {
          last = latest; secs = t1; S.liveSecs = t1;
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
      if (record && S.liveRows.length) await liveSave();
      else if (!S.lastLogSaved) $('#liveNote').textContent = 'Stopped.';
      S.lastLogSaved = false;
    }
  }));
};

/** Saves the rows recorded so far to Logs and empties the recording. */
async function liveSave() {
  const all = S.liveRows, m = S.liveMeta;
  if (!all.length || !m) return;
  S.liveRows = [];
  S.lastLogSaved = true;
  try {
    S.lastLog = await saveLog({when: new Date().toISOString(), version: S.ecm?.version || '', vin: S.ecm?.vin || '',
      ecu: S.ecm?.ecu, source: m.source, seconds: S.liveSecs || 0, rows: all.length, columns: m.cols, csv: live.csv(m.cols, all)});
    $('#btnLiveSave').hidden = false;
    $('#liveNote').textContent = `Stopped · ${all.length.toLocaleString()} rows saved to Logs`;
    log(`live: stopped, ${all.length} rows saved to Logs`);
  } catch (e) {
    $('#liveNote').textContent = 'Stopped · the recording could not be saved: ' + e.message;
    log('live: recording not saved: ' + e.message, 'er');
  }
}

$('#btnLiveSave').onclick = () => { tab('logs'); if (S.lastLog) openLog(S.lastLog); };

// ---------------------------------------------------------------- stock files

const SYSTEMS = {engine: s => /PGM-FI/.test(s), trans: s => /A\/T|CVT|TCM|DCT/.test(s) && !/PGM-FI/.test(s)};
let SK = null;   // {index, catalog, models: {model: Set(years)}}

async function stockReady() {
  if (SK) return SK;
  $('#skList').innerHTML = '<p class="note">Loading the catalogue…</p>';
  const [index, catalog] = await Promise.all([stock.loadIndex(), stock.loadCatalog()]);
  const models = {};
  for (const p of catalog) (models[p.model] ||= new Set()).add(p.year);
  SK = {index, catalog, models};
  const files = index.families.reduce((n, f) => n + f.files.length, 0);
  $('#skIntro').textContent = `${files.toLocaleString()} of Honda's original rewrite files in ${index.families.length} families, with Honda's own catalogue of ${catalog.length.toLocaleString()} programs. Find one by VIN, by car, or by part number.`;
  $('#skModel').innerHTML = '<option value="">Any model</option>' + Object.keys(models).sort().map(m => `<option>${esc(m)}</option>`).join('');
  fillYears();
  return SK;
}

function fillYears() {
  const m = $('#skModel').value, ys = m ? [...SK.models[m]] : [...new Set(SK.catalog.map(p => p.year))];
  const keep = $('#skYear').value;
  $('#skYear').innerHTML = '<option value="">Any year</option>' + ys.filter(Boolean).sort((a, b) => b - a).map(y => `<option>${y}</option>`).join('');
  if (ys.includes(+keep)) $('#skYear').value = keep;
}

async function renderStock() {
  if (!DEV) return;
  try { await stockReady(); }
  catch (e) { $('#skList').innerHTML = `<p class="note">The stock files did not load (${esc(e.message)}).</p>`; return; }
  const model = $('#skModel').value, year = +$('#skYear').value || 0, sys = $('#skSys').value;
  const q = $('#skQ').value.trim().toUpperCase(), engine = $('#skVin').dataset.engine || '';
  const vinTrans = $('#skVin').dataset.trans || '', vinPetrol = $('#skVin').dataset.fuel === 'petrol';
  const ver = (S.ecm?.version || '').replace(/[\0 .]+$/, '');
  const fits = p => !!ver && (p.updates.includes(ver) || p.id === ver);
  let rows = SK.catalog.filter(p => (!model || p.model === model) && (!year || p.year === year)
    && (!sys || p.systems.some(SYSTEMS[sys])) && (!q || p.id.includes(q) || p.file.toUpperCase().includes(q))
    && (!engine || !p.engine || p.engine === engine)
    && (!vinTrans || !p.trans || (vinTrans === 'MT') === (p.trans === 'MT'))
    && (!vinPetrol || !p.systems.length || p.systems.some(x => !/Diesel/.test(x))));
  // files that are in the packs but not in Honda's catalogue still turn up by part number
  const listed = new Set(SK.catalog.map(p => p.id)), extra = [];
  if (q.length >= 4)
    for (const [v, [fam, f]] of SK.index.byVersion) if (!listed.has(v) && v.includes(q)) extra.push({id: v, year: 0, model: '', engine: '', trans: '', emission: '', systems: [], fixes: '', file: f.file, updates: f.versions.slice(0, -1)});
  const exact = p => !!engine && p.engine === engine;
  rows = rows.concat(extra).sort((a, b) => fits(b) - fits(a) || exact(b) - exact(a) || b.year - a.year || b.id.localeCompare(a.id));
  const shown = rows.slice(0, 200);
  $('#skCount').textContent = !model && !year && !q && !engine && !ver ? 'Pick a model and year, enter a VIN, or type a part number.'
    : `${rows.length.toLocaleString()} program${rows.length === 1 ? '' : 's'}${rows.length > 200 ? ', first 200 shown' : ''}${ver ? ` · rows that update this ECM (${ver}) come first` : ''}.`;
  if (!model && !year && !q && !engine && !ver) { $('#skList').innerHTML = ''; return; }
  $('#skList').innerHTML = shown.map(p => {
    const have = SK.index.byVersion.get(p.id), sysTxt = p.systems.join(', ');
    return `<div class="skrow${fits(p) ? ' fit' : ''}">
      <div><b>${esc(p.id)}</b>${sysTxt ? `<span class="chip2">${esc(sysTxt)}</span>` : ''}
        <small>${[p.year || '', p.model, p.engine, p.trans, p.emission, p.updates.length ? `updates ${p.updates.length} version${p.updates.length === 1 ? '' : 's'}` : ''].filter(Boolean).map(esc).join(' · ')}${fits(p) ? ' · <b style="font-size:13px">updates this ECM</b>' : ''}</small>
        ${p.fixes ? `<div class="fix" title="Click to show all">${esc(p.fixes)}</div>` : ''}</div>
      <div class="btns">${have ? `<button class="px sm" data-use="${esc(p.id)}">Use</button><button class="px sm ghost" data-save="${esc(p.id)}">Save .rwd</button>` : '<span class="na">Not in the stock set</span>'}</div></div>`;
  }).join('') || '<p class="note">Nothing matches.</p>';
}

const clearVin = () => { const v = $('#skVin').dataset; v.engine = v.trans = v.fuel = ''; };
$('#skModel').onchange = () => { fillYears(); clearVin(); renderStock(); };
$('#skYear').onchange = () => { clearVin(); renderStock(); };
$('#skSys').onchange = () => renderStock();
$('#skQ').oninput = () => renderStock();
$('#skVinForm').onsubmit = async e => {
  e.preventDefault();
  if (!DEV) return;
  const vin = $('#skVin').value.trim().toUpperCase();
  if (!/^[A-HJ-NPR-Z0-9]{17}$/.test(vin)) return toast('A VIN is 17 letters and digits (no I, O or Q).');
  $('#skVinNote').textContent = 'Asking NHTSA…';
  try {
    await stockReady();
    const r = await fetch(`https://vpic.nhtsa.dot.gov/api/vehicles/DecodeVinValues/${vin}?format=json`);
    const v = (await r.json()).Results[0];
    const model = Object.keys(SK.models).find(m => m.toLowerCase() === String(v.Model).toLowerCase());
    if (!/HONDA|ACURA/i.test(v.Make) || !model) {
      $('#skVinNote').textContent = `${v.ModelYear || ''} ${v.Make || ''} ${v.Model || ''}: not a model Honda's catalogue covers.`.trim();
      return;
    }
    $('#skModel').value = model; fillYears();
    $('#skYear').value = v.ModelYear;
    Object.assign($('#skVin').dataset, {engine: v.EngineModel || '', trans: /manual/i.test(v.TransmissionStyle) ? 'MT' : v.TransmissionStyle ? 'AT' : '',
      fuel: /gasoline/i.test(v.FuelTypePrimary) ? 'petrol' : ''});
    $('#skVinNote').textContent = `${v.ModelYear} ${v.Make} ${v.Model}${v.Trim ? ' ' + v.Trim : ''}${v.EngineModel ? ' · engine ' + v.EngineModel : ''}${v.TransmissionStyle ? ' · ' + v.TransmissionStyle : ''}`;
    renderStock();
  } catch (err) { $('#skVinNote').textContent = 'The VIN lookup failed: ' + err.message; }
};
$('#skList').onclick = async e => {
  const fix = e.target.closest('.fix');
  if (fix) return fix.classList.toggle('open');
  const b = e.target.closest('[data-use],[data-save]');
  if (!b || S.busy) return;
  const [fam, entry] = SK.index.byVersion.get(b.dataset.use || b.dataset.save);
  const label = b.textContent;
  b.disabled = true;
  try {
    const rwd = await stock.rebuild(fam, entry, f => { b.textContent = Math.round(f * 100) + ' %'; });
    if (b.dataset.save) download(new Blob([rwd]), entry.file);
    else { await openFile(new File([rwd], entry.file)); tab('flash'); }
  } catch (err) { toast(err.message); log(err.message, 'er'); }
  finally { b.disabled = false; b.textContent = label; }
};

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
    const opts = {progress: meter('r'), stop: () => S.stop};
    if (await fast.present(t)) {
      log('the running program carries the fast reader');
      try {
        const data = await fast.read(t, r.start, r.end, opts);
        res = {data, stopped: data.length < r.end - r.start};
      } catch (e) {
        if (e.nrc === 0x33) throw e;
        log(`fast read failed (${e.message}): reading the normal way`, 'er');
      }
    }
    res ||= await rk.dump(t, r.start, r.end, opts);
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
  TU.s = null;
  renderImage();
  renderGate();
  renderTune();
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
      add(!!b || DEV, 'Backup of this ECM', b ? `${new Date(b.when).toLocaleString()} · ${b.version}`
        : DEV ? 'skipped: dev build (served from this machine)' : `No full read of ${ecm.vin ? 'VIN ' + ecm.vin : 'this ECM'} yet (about 9 min)`,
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
      : b || ecm.recovery || DEV ? ['ok', 'Backup of this ECM', b ? new Date(b.when).toLocaleString() : ecm.recovery ? 'not needed in recovery' : 'skipped: dev build'] : ['bad', 'Backup of this ECM', 'Read → Whole ECM'],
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

/** While Tune is live: reads the shift lever flags the tune acts on, a few times a second. */
function leverWatch() {
  const el = $('#tuSport'), on = TU.live && !!S.bus && !!S.ecm?.tuned;
  if (!on) { el.hidden = true; return; }
  if (S.busy || watchP) return;
  watchP = (async () => {
    const b = await rk.readMemory(tp(), 0x4000b145, 3);          // in D, (unused), in S
    const s = b[2] !== 0, d = b[0] !== 0;
    el.hidden = false;
    el.className = 'sport' + (s ? ' on' : '');
    el.textContent = s ? 'Shift lever: S. "In Sport" settings are active.' : `Shift lever: ${d ? 'D' : 'not in D or S'}. "In Sport" settings are waiting for S.`;
  })().catch(() => { el.hidden = true; }).finally(() => { watchP = null; });
}
setInterval(leverWatch, 400);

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
    const wen = !!rk.family(img.installs)?.writeEnable;
    try {
      if (wen && S.bus.canWriteEnable) { await S.bus.writeEnable(true); log('5 V on OBD pin 12 (write enable)'); }
      else if (wen) log('this ECM only accepts a flash with 5 V on OBD pin 12; this adapter cannot switch it', 'er');
      const step = s => {
        current = s; stage(s);
        if (s === 'write') {
          $('#flashProg .pbar').classList.add('run');
          S.progLine = log('writing 0.0 %', 'prog');
        } else S.progLine = null;
      };
      // fast flash whenever the running program has the fast flasher
      const quick = !recovery && img.plain.length === rk.APP_SIZE && !!S.ecm.fam?.level41 && await fast.present(t);
      const r = quick ? await fastFlash(t, img, step, prog) : await rk.flash(t, img, {recovery, log, progress: prog, step});
      $('#flashProg .pbar').classList.remove('run');
      if (r.same) {
        $$('.stage').forEach(el => { el.className = 'stage done'; });
        $('#fDone').textContent = 'Nothing to write';
        result('#flashResult', true, 'Already up to date', 'The ECM already holds exactly this file.');
        return;
      }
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
      S.car = {plain: img.plain, sums: sumsOf(img.plain)};
      if (S.ecm && TU.ref) {
        S.ecm.tuned = img.plain.length === rk.APP_SIZE && tune.sameBuild(img.plain, TU.ref.plain);
        // the app wrote it, so later sessions need only the quick check before going live
        const known = JSON.parse(localStorage.getItem('kf-tune-checked') || '{}'), who = S.ecm.vin || 'ecu' + S.ecm.ecu;
        if (S.ecm.tuned) known[who] = TU.ref.sha; else delete known[who];
        localStorage.setItem('kf-tune-checked', JSON.stringify(known));
        TU.s = null; renderTune();
      }
      log('ECM flash complete: ' + v, 'ok');
    } catch (e) {
      S.progLine = null;
      $('#flashProg .pbar').classList.remove('run');
      stage(current, true);
      result('#flashResult', false, 'Flash stopped', esc(e.message) + (e.recover ? `<br><br><b>${esc(e.recover)}</b>` : ''));
      throw e;
    } finally {
      if (wen) await S.bus.writeEnable(false).catch(() => {});
    }
  }));
}

const sumsOf = plain => bytes(plain.subarray(0x3fff8, 0x40000)) + ' ' + bytes(plain.subarray(rk.APP_SIZE - 8));

/** The program the ECM holds, by fast read; reused while the ECM's checksum words stay the same. Needs the level 41 unlock. */
async function carImage(t, progress) {
  const sums = await carSums(t);
  if (S.car?.sums === sums) return S.car.plain;
  log('reading the program the ECM holds');
  const t0 = performance.now(), plain = await fast.read(t, rk.APP_BASE, rk.FLASH_END, {progress});
  log(`read ${kb(plain.length)} in ${dur((performance.now() - t0) / 1000)}`);
  S.car = {plain, sums};
  return plain;
}

/** The ECM's two checksum words with their neighbours, as text. Needs the level 41 unlock. */
const carSums = async t => bytes(await fast.raw(t, 0x5fff8, 8)) + ' ' + bytes(await fast.raw(t, rk.FLASH_END - 8, 8));

/** Writes the flash blocks that differ, packed, through the fast flasher of the program the ECM is running. */
async function fastFlash(t, img, step, prog) {
  step('check');
  step('unlock');
  await rk.unlock41(t, S.ecm.fam.level41, log);
  const car = await fast.sums(t);
  if (car) log('the ECM reported what each flash block holds: writing only the blocks that differ');
  const p = await fast.write(t, img.plain, null, {car, log, step, progress: (d, n) => prog(d * fast.PAGE, n * fast.PAGE)});
  if (!p) return {same: true};
  step('restart');
  return {restarting: await rk.restart(t, log)};
}

function result(sel, ok, title, html) {
  const b = $(sel);
  b.hidden = false;
  b.className = 'result' + (ok ? '' : ' bad');
  b.innerHTML = `<h3>${esc(title)}</h3><p>${html}</p>`;
}

// ---------------------------------------------------------------- tune

const deg = v => `${v.toFixed(1)}°`, pct = v => `${v} %`, rpm = v => `${v.toLocaleString()} rpm`;
const MODE_NAMES = {off: 'Off', sport: 'In Sport', always: 'Always'};
/** The stage a value is closest to. */
const stageOf = (stages, v) => stages.reduce((best, st, i) => Math.abs(st[0] - v) < Math.abs(stages[best][0] - v) ? i : best, 0);
const STAGED = {};
const TUNE_CARDS = [
  {title: 'Pops and bangs', mode: 'popsMode', about: 'Crackles from the exhaust when you lift off the throttle. "In Sport" also covers Park.',
    presets: {Mild: {popsDeg: -6, popsFrom: 2000, popsTo: 6900, popsCols: 1}, Medium: {popsDeg: -10, popsFrom: 1300, popsTo: 6900, popsCols: 2},
      Loud: {popsDeg: -15, popsFrom: 500, popsTo: 6900, popsCols: 2}},
    rows: [
      ['popsDeg', 'Loudness', null, '', false, [[-6, 'Quiet'], [-10, 'Medium'], [-15, 'Loud']]],
      ['popsFrom', 'Starts at', rpm, 'No pops below this engine speed.'],
      ['popsTo', 'Stops at', rpm, 'No pops above this engine speed.'],
      ['popsCols', 'Light throttle', v => v === 1 ? 'Off' : 'On', 'On: pops carry on while you barely touch the pedal. Off: only with your foot fully off.'],
    ]},
  {title: 'Ignition cut shifts', mode: 'cutMode', about: 'A pop from the exhaust on each upshift, when you are on the throttle.',
    presets: {Soft: {windowMs: 100, retardDeg: 4, igniterDeg: -5, limitDeg: -5}, Medium: {windowMs: 160, retardDeg: 8, igniterDeg: -10, limitDeg: -5},
      Hard: {windowMs: 220, retardDeg: 12, igniterDeg: -15, limitDeg: -10}},
    rows: [
      ['pedalPct12', 'Throttle needed, 1st to 2nd', pct, 'Below this much pedal the shift stays quiet.'],
      ['pedalPct', 'Throttle needed, other shifts', pct, ''],
      ['windowMs', 'Length', null, 'How long the pop can last. It ends sooner if the shift finishes first.', false, [[100, 'Short'], [160, 'Medium'], [220, 'Long']]],
      ['retardDeg', 'Strength', null, 'How much the engine is held back during the shift. More is louder and feels firmer.', false, [[4, 'Soft'], [8, 'Medium'], [12, 'Hard']]],
      ['igniterDeg', 'Bang timing', deg, 'Spark of the cylinder that sets off the bang. Further right is later and louder.', true],
      ['limitDeg', 'Latest spark allowed', deg, 'The other cylinders never fire later than this during the shift.', true],
    ]},
];
/** Spark angles: the slider runs from 0° on the left to the latest spark on the right. */
const LATER = new Set(['popsDeg', 'limitDeg', 'igniterDeg']);
/** True for an automatic TL 3.7 ECM: the manual ones (address 0x10, files A0xx and A1xx) run a different calibration. */
function tuneCar(ecm) {
  return ecm?.fam?.prefix === '37805-RK2' && ecm.ecu !== 0x10 && !/RK2-[AX][01]\d\d/.test(ecm.version || '');
}
const TUNE_IMAGE = 'tune/rk2-a960-adjustable.bin.gz';
const TU = {s: null, dirty: false, writing: null, live: false, sending: null, queued: false, ref: null, refP: null};

/** KeiFlash's own adjustable image: the only build Tune edits and tunes live. */
function tuneRef() {
  return TU.refP ||= (async () => {
    const r = await fetch(TUNE_IMAGE, {cache: 'no-cache'});      // always the current build, never a stale copy
    if (!r.ok) throw new Error(`the built-in A960 image did not load (HTTP ${r.status})`);
    const img = await rk.loadImage(TUNE_IMAGE.split('/').pop().replace(/\.gz$/, ''), await r.arrayBuffer());
    TU.ref = {plain: img.plain.slice(), sha: img.sha, img};
    return TU.ref;
  })().catch(e => { TU.refP = null; log('tune: ' + e.message, 'er'); throw e; });
}

/** Puts a fresh copy of the built-in image in Flash and Tune. */
async function tuneBuiltIn() {
  const ref = await tuneRef();
  if (S.busy === 'flash') return;
  S.img = {...ref.img, plain: ref.plain.slice(), notes: [], problems: []};
  await rk.setPlain(S.img, S.img.plain);
  TU.s = null;
  log(`tune: loaded the built-in A960 image (${S.img.installs})`, 'ok');
  renderImage(); renderGate(); renderTune();
}

/** True when the running program carries KeiFlash's live-settings code. A quick look; going live checks the whole program. */
async function tuneInstalled(t) {
  if (!await fast.present(t)) return false;
  const ref = await tuneRef(), at = tune.CODE[0] - rk.APP_BASE;
  await rk.unlock41(t, S.ecm.fam.level41);
  const code = await fast.raw(t, ...tune.CODE);
  if (!code.every((x, i) => x === ref.plain[at + i])) return false;
  // the rest of the program too, where the ECM can sum it; settings and checksum words differ per car
  const car = await fast.sums(t);
  const own = ([lo, hi]) => [tune.ADDRESS, 0x5fffa, rk.FLASH_END - 6].some(x => x >= lo && x < hi);
  return !car || fast.BLOCKS.every((b, i) => own(b) || car[i] === fast.blockSum(ref.plain.subarray(b[0] - rk.APP_BASE, b[1] - rk.APP_BASE)));
}

/** Shows the loaded file's settings as sliders, or says what file is needed. */
function renderTune() {
  const img = S.img;
  if (!TU.ref) quietly(tuneRef().then(() => renderTune()));
  else if (!img && !TU.loading) {
    TU.loading = true;
    quietly(tuneBuiltIn().finally(() => { TU.loading = false; }));
  }
  // a connected car gets the sliders only once it runs the custom tune
  const install = !!S.ecm && !S.ecm.recovery && S.ecm.tuned !== true;
  $('#tuInstall').hidden = !install;
  if (install) {
    $('#tuBody').hidden = $('#tuTools').hidden = $('#tuEmpty').hidden = true;
    $('#tuInstallIcon').innerHTML = icon('tune');
    $('#tuInstallText').textContent = 'This car does not have the custom tune yet. Install it to set up pops and bangs and ignition cut shifts.';
    $('#tuNote').textContent = 'Pops and ignition cut shift settings.';
    $('#btnTuneInstall').disabled = !TU.ref || !!S.busy;
    return;
  }
  const ours = !!img && !!TU.ref && img.kind === 'bin' && tune.sameBuild(img.plain, TU.ref.plain);
  const s = ours ? tune.read(img.plain) : null;
  $('#tuBody').hidden = $('#tuTools').hidden = !s;
  $('#tuEmpty').hidden = !!s;
  if (!s) {
    TU.s = null;
    $('#tuEmptyIcon').innerHTML = icon('tune');
    $('#tuEmptyText').textContent = !TU.ref || !img ? 'Loading the built-in A960 image…'
      : `${img.name} is not KeiFlash's own tuning image, or has been changed since. Tune only works on that image, so a change made elsewhere is never overwritten.`;
    $('#btnTuneOpen').hidden = !TU.ref;
    $('#tuNote').textContent = 'Pops and ignition cut shift settings.';
    return;
  }
  if (!TU.s) { TU.s = s; TU.dirty = false; }
  $('#tuNote').textContent = `Pops and ignition cut shift settings of ${img.name}.`;
  const row = rows => rows.map(([k, label, , hint, , stages]) => { const [lo, hi, step] = tune.RANGES[k], f = LATER.has(k); return `<div class="srow${stages ? ' staged' : ''}">
      <label for="tu-${k}">${label}</label><output id="tuo-${k}" for="tu-${k}"></output>
      ${stages ? `<input type="range" id="tu-${k}" data-k="${k}" min="0" max="${stages.length - 1}" step="1">`
        : `<input type="range" id="tu-${k}" data-k="${k}" min="${f ? -hi : lo}" max="${f ? -lo : hi}" step="${step}">`}
      ${hint ? `<small>${hint}</small>` : ''}</div>`; }).join('');
  $('#tuBody').innerHTML = TUNE_CARDS.map(c => `<div class="card${TU.s[c.mode] === 'off' ? ' off' : ''}" data-card="${c.mode}">
    <div class="tunehead"><h3>${c.title}</h3><div class="seg" role="group" aria-label="${c.title}: when">${tune.MODES.map(m =>
      `<button data-mode="${c.mode}" data-v="${m}" aria-pressed="${TU.s[c.mode] === m}">${MODE_NAMES[m]}</button>`).join('')}</div></div>
    <p class="note tuneabout">${c.about}</p>
    <div class="chipsrow"><span>Preset</span>${Object.keys(c.presets).map(n => `<button data-preset="${n}" data-card-of="${c.mode}">${n}</button>`).join('')}<i data-custom="${c.mode}">Custom</i></div>
    ${row(c.rows.filter(r => !r[4]))}
    ${c.rows.some(r => r[4]) ? `<details class="adv"><summary>Advanced</summary>${row(c.rows.filter(r => r[4]))}</details>` : ''}
  </div>`).join('') + `<div class="card wide">
    <label class="tick"><input type="checkbox" id="tuLimiter"> Remove the speed limiter</label>
    <p class="note tuneabout" id="tuLimiterNote"></p>
  </div><p class="note tunefoot" id="tuFoot"></p>`;
  tuneShow();
}

/** Readouts, slider fills and the footer line for the current settings. */
function tuneShow() {
  if (!TU.s || !$('#tuFoot')) return;
  for (const c of TUNE_CARDS) {
    $(`[data-card="${c.mode}"]`).classList.toggle('off', TU.s[c.mode] === 'off');
    $$(`[data-mode="${c.mode}"]`).forEach(b => b.setAttribute('aria-pressed', b.dataset.v === TU.s[c.mode]));
    const match = Object.entries(c.presets).find(([, p]) => Object.entries(p).every(([k, v]) => TU.s[k] === v))?.[0];
    $$(`[data-card-of="${c.mode}"]`).forEach(b => b.setAttribute('aria-pressed', b.dataset.preset === match));
    $(`[data-custom="${c.mode}"]`).hidden = !!match;
    for (const [k, , fmt, , , stages] of c.rows) {
      const el = $('#tu-' + k), [lo, hi] = tune.RANGES[k];
      if (stages) {
        const i = stageOf(stages, TU.s[k]);
        el.value = i;
        el.style.setProperty('--p', i / (stages.length - 1) * 100 + '%');
        $('#tuo-' + k).textContent = stages[i][1];
        continue;
      }
      const p = (TU.s[k] - lo) / (hi - lo);
      el.value = LATER.has(k) ? -TU.s[k] : TU.s[k];
      el.style.setProperty('--p', (LATER.has(k) ? 1 - p : p) * 100 + '%');
      $('#tuo-' + k).textContent = fmt(TU.s[k]);
    }
  }
  $('#tuLimiter').checked = TU.s.limiterOff;
  $('#tuLimiterNote').textContent = TU.s.limiterOff ? 'No top speed limit.' : 'Stock: the engine is held back at about 129 mph (207 km/h).';
  const live = TU.live && !!S.bus, foot = $('#tuFoot'), car = $('#btnTuneCar');
  car.textContent = live ? 'Live: on' : 'Go live';
  car.classList.toggle('ghost', !live);
  foot.classList.toggle('dirty', TU.dirty && !live);
  foot.textContent = live ? 'Live: the car runs these settings now and keeps them when it is switched off.'
    : TU.dirty ? 'Changed in the loaded file. The car keeps its old settings until you go live or flash.'
    : 'These are the settings in the file. Spark never goes later than −15°.';
}

/** Takes one changed value, keeps the rpm range in order, and writes the settings into the loaded file. */
function tuneSet(k, v, commit) {
  const s = {...TU.s, [k]: v};
  if (k === 'popsFrom' && s.popsFrom > s.popsTo) s.popsTo = s.popsFrom;
  if (k === 'popsTo' && s.popsTo < s.popsFrom) s.popsFrom = s.popsTo;
  TU.s = tune.clamp(s);
  TU.dirty = true;
  tuneShow();
  if (commit) tuneCommit();
}

/** Writes the settings into the loaded image, one write at a time. */
function tuneWrite() {
  const img = S.img, s = TU.s;
  TU.writing = (TU.writing || Promise.resolve()).then(async () => {
    if (S.img !== img || S.busy === 'flash') return;
    try { await rk.setPlain(img, tune.write(img.plain, s)); } catch (e) { toast(e.message); log('tune: ' + e.message, 'er'); return; }
    renderImage(); renderGate();
  });
  return TU.writing;
}

/** The ECM with its level 41 read access, asked again when it has lapsed. */
async function tuneAsk(fn) {
  const t = tp();
  try { return await fn(t); }
  catch (e) {
    if (e.nrc !== 0x33) throw e;
    await rk.unlock41(t, S.ecm.fam.level41);
    return await fn(t);
  }
}

/** Sends the current settings to the running ECM; changes made meanwhile go out in one more send. */
function tuneLive() {
  if (TU.sending) { TU.queued = true; return TU.sending; }
  TU.sending = (async () => {
    do {
      TU.queued = false;
      const s = TU.s;
      try { await run('tune', 'tune', () => tuneAsk(t => tune.sendLive(t, s)), {quiet: true}); }
      catch (e) { TU.live = false; toast('Live update stopped: ' + (e.message || e)); break; }
      if (S.busy) { TU.live = false; toast('Live update stopped: the adapter is busy with another job.'); break; }
    } while (TU.queued);
    TU.sending = null;
    tuneShow();
  })();
  return TU.sending;
}

/** A finished change: into the file, and to the car when live. */
function tuneCommit() {
  tuneWrite();
  if (TU.live && S.bus) tuneLive();
}

for (const c of TUNE_CARDS) for (const r of c.rows) if (r[5]) STAGED[r[0]] = r[5];
const slid = (e, commit) => {
  const k = e.target.dataset.k;
  if (k) tuneSet(k, STAGED[k] ? STAGED[k][+e.target.value][0] : LATER.has(k) ? -e.target.value : +e.target.value, commit);
};
$('#tuBody').addEventListener('input', e => { if (e.target.id !== 'tuLimiter') slid(e, false); });
$('#tuBody').addEventListener('change', e => {
  if (e.target.id !== 'tuLimiter') return slid(e, true);
  tuneSet('limiterOff', e.target.checked, true);
});
$('#tuBody').addEventListener('click', e => {
  const b = e.target.closest('[data-mode]'), p = e.target.closest('[data-preset]');
  if (b) tuneSet(b.dataset.mode, b.dataset.v, true);
  if (p) {
    TU.s = tune.clamp({...TU.s, ...TUNE_CARDS.find(c => c.mode === p.dataset.cardOf).presets[p.dataset.preset]});
    TU.dirty = true; tuneShow(); tuneCommit();
  }
});
$('#btnTuneOpen').onclick = () => quietly(tuneBuiltIn());
$('#btnTuneInstall').onclick = () => quietly(tuneBuiltIn().then(() => tab('flash')));
$('#btnTuneFlash').onclick = async () => { await TU.writing; tab('flash'); };
$('#btnTuneDefaults').onclick = () => { TU.s = {...tune.DEFAULTS}; TU.dirty = true; tuneShow(); tuneCommit(); log('tune: default settings'); };
$('#btnTuneSave').onclick = async () => {
  await TU.writing;
  download(new Blob([S.img.plain]), S.img.name.replace(/\.bin$/i, '').replace(/-tune-[\d-]+$/, '') + `-tune-${stamp()}.bin`);
};
/**
 * True when the ECM runs KeiFlash's own tuning image. The first time for a car the whole
 * program is read and compared; after that its live code and checksum words are.
 */
async function tuneGenuine(t) {
  const ref = await tuneRef(), note = text => { const f = $('#tuFoot'); if (f) f.textContent = text; };
  let code, block;
  try {
    code = await fast.raw(t, ...tune.CODE);
    block = await fast.raw(t, tune.ADDRESS, tune.SIZE);
  } catch (e) { if (e.nrc === 0x33) throw e; return false; }
  const at = tune.CODE[0] - rk.APP_BASE;
  if (code.some((x, i) => x !== ref.plain[at + i])) return false;
  const flashed = ref.plain.slice();
  flashed.set(block, tune.ADDRESS - rk.APP_BASE);
  const known = JSON.parse(localStorage.getItem('kf-tune-checked') || '{}'), who = S.ecm.vin || 'ecu' + S.ecm.ecu;
  if (known[who] === ref.sha && !S.car) {
    const sums = bytes(await fast.raw(t, 0x5fff8, 8)) + ' ' + bytes(await fast.raw(t, rk.FLASH_END - 8, 8));
    if (sums === sumsOf(rk.fixBoth(flashed).image)) return true;
  }
  note('Checking the program in the car…');
  const car = await carImage(t, (d, n) => note(`Checking the program in the car… ${(d / n * 100).toFixed(0)} %`));
  if (!tune.sameBuild(car, ref.plain)) return false;
  known[who] = ref.sha;
  localStorage.setItem('kf-tune-checked', JSON.stringify(known));
  return true;
}

/** Go live: check the car runs our image, take over the settings it runs now, then send every change. */
$('#btnTuneCar').onclick = () => {
  if (TU.live) { TU.live = false; tuneShow(); log('tune: live updates off'); return; }
  quietly(run('tune', 'tune', async () => {
    try {
      const ok = await tuneAsk(t => tuneGenuine(t));
      if (!ok) throw new Error('The car is not running KeiFlash\'s tuning image, or its program was changed since. Live tuning stays off so nothing of yours is overwritten. Flash the image loaded here to use it.');
      TU.s = await tuneAsk(t => tune.readLive(t));
    } finally { tuneShow(); }
    TU.live = true; TU.dirty = false;
    tuneShow(); await tuneWrite();
    log('tune: live, showing the settings the ECM is running', 'ok');
    toast('Live. The sliders now show what the car is running.');
  }));
};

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
