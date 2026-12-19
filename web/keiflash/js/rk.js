/**
 * @file Honda RK-family ECM protocol: identify, security levels 41 and 01,
 * read by address, rewrite-file decoding and the HDS flash sequence.
 * Ported from KeiFlash (RkIdentify, RkSecurity, RkRead, RkRwd, RkFlashImage,
 * RkRomChecksum, RkFlash).
 *
 * - Nothing is erased before `31 01 FF 00`; every check runs before it.
 * - After the erase the boot block still answers: the same file can be flashed again.
 * - Never retry a wrong 27 key: the ECM wants a power cycle after NRC 35.
 */
import {IsoTp, UdsError, hex} from './isotp.js';
import {keysFor41} from './keys41.js';

export const ECUS = [0x0e, 0x10, 0x11];
export const FLASH_END = 0x200000;
export const APP_BASE = 0x20000, APP_SIZE = 0x1e0000;
export const VERSION_OFFSET = 0x1d1d00 - APP_BASE;

const sleep = ms => new Promise(r => setTimeout(r, ms));
const ascii = b => String.fromCharCode(...b);
const trimV = s => s.replace(/^[\0 .]+|[\0 .]+$/g, '');

// ---------------------------------------------------------------- families

const RK2_41 = {k1: 0x693cf077, k2: 0x68b758f9, r1: 3, r2: 3, add: 0, alg: 0x0d};

/** Per family: whether it reads (its level-41 keys) and flashes, and its flash map. */
export const FAMILIES = [
  {prefix: '37805-RK2', name: 'Acura TL 3.7 (RK2)', flash: true, level41: RK2_41, readEnd: 0x200000, bootEnd: 0x20000, split: 0x60000},
  {prefix: '37805-RK1', name: 'Acura TL 3.5 (RK1)', flash: false},
  {prefix: '37805-RNA', name: 'Honda Civic 1.8 (RNA)', flash: true, writeEnable: true, readEnd: 0x100000, bootEnd: 0x8000,
    level41: {k1: 0xae0d23ff, k2: 0x406558b3, r1: 2, r2: 0, add: 0, alg: 0x01}},
];

/**
 * A reported version's family: flashing only where proven on hardware (FAMILIES);
 * reading wherever a read key was extracted and proven from Honda's own files (keys41.js).
 */
export function family(version) {
  if (!version) return null;
  const v = trimV(version), prefix = v.slice(0, 9).toUpperCase();
  const known = FAMILIES.find(x => prefix === x.prefix), k = keysFor41(prefix);
  if (known) return k && !known.level41 ? {...known, level41: k, readEnd: k.readEnd, bootEnd: k.bootEnd} : known;
  if (k) return {prefix, name: `${k.models ? 'Honda ' + k.models : 'Honda ECM'} (${prefix.slice(6)})`, flash: false,
    level41: k, readEnd: k.readEnd, bootEnd: k.bootEnd};
  return {prefix, name: 'an ECM this app does not know', flash: false};
}

// ---------------------------------------------------------------- identify

/** Plain ASCII, or the ECM's length-prefixed form (VIN, F110), else hex. */
export function formatDid(v) {
  const pad = b => b === 0 || b === 0x20 || b === 0xff, pr = b => b >= 0x20 && b < 0x7f;
  if (v.length >= 2 && v[0] >= 1 && v[0] <= v.length - 1
      && v.slice(1, 1 + v[0]).every(pr) && v.slice(1 + v[0]).every(pad))
    return ascii(v.slice(1, 1 + v[0])).trim();
  let n = v.length;
  while (n && pad(v[n - 1])) n--;
  const t = v.slice(0, n);
  if (t.length && t.every(pr)) return ascii(t).trim();
  return v.length ? Array.from(v, x => hex(x)).join(' ') : '(empty)';
}

export async function readVersion(tp, timeout = 1500, confirm = false) {
  const r = await tp.request([0x22, 0xf1, 0x81], {timeout, confirm});
  if (!r) return null;
  if (r[1] !== 0xf1 || r[2] !== 0x81) throw new UdsError('unexpected reply to 22 F1 81');
  return ascii(r.slice(3, 19)).replace(/[\0\s]+$/, '');
}

/** Asks 0x0E, 0x10, 0x11 in turn; the first that answers is the ECM. */
export async function probe(bus, trace, log) {
  let first = true;
  for (const ecu of ECUS) {
    const tp = new IsoTp(bus, ecu, trace);
    try {
      const v = await readVersion(tp, 1500, first);
      first = false;
      if (v != null) { log?.(`identified 18DA${hex(ecu)}F1: ${v}`); return {ecu, version: v}; }
    } catch (e) {
      if (e.nrc == null) throw e;
      log?.(`18DA${hex(ecu)}F1 answers, but ${e.message}`);
      return {ecu, version: null, error: e.message};
    }
  }
  return null;
}

export const IDENTIFIERS = [[0xf181, 'Calibration ID'], [0xf190, 'VIN'], [0xf110, 'ECU identification']];

export async function readIdentifiers(tp) {
  const out = [];
  for (const [did, name] of IDENTIFIERS) {
    try {
      const r = await tp.request([0x22, did >> 8, did & 0xff]);
      out.push(r ? {did, name, value: r.slice(3), text: formatDid(r.slice(3))} : {did, name, note: 'no answer'});
    } catch (e) { out.push({did, name, note: e.message}); }
  }
  return out;
}

/**
 * The boot block is answering instead of a program: F110 refused, and 27 41
 * refused as unsupported. Only asked when F110 already points that way.
 */
export async function inRecovery(tp, items) {
  const hw = items.find(i => i.did === 0xf110);
  if (!hw || hw.value || hw.note === 'no answer') return false;
  await tp.send([0x10, 0x03]);
  await tp.receive(1500);
  try {
    await tp.request([0x27, 0x41]);               // a program offers a seed
    return false;
  } catch (e) {
    return [0x12, 0x7f, 0x11].includes(e.nrc);
  }
}

// ---------------------------------------------------------------- security

const rol = (x, n) => n ? ((x << n) | (x >>> (32 - n))) >>> 0 : x >>> 0;
const ror = (x, n) => n ? ((x >>> n) | (x << (32 - n))) >>> 0 : x >>> 0;

/** Level 41 key: (rol(s+K1) ^ ror(s+K2) ^ s.hi*s.lo) + adder. */
export function key41(seed, p = RK2_41) {
  const a = rol((seed + p.k1) >>> 0, p.r1);
  const b = ror((seed + p.k2) >>> 0, p.r2);
  const c = Math.imul(seed >>> 16, seed & 0xffff) >>> 0;
  return ((a ^ b ^ c) + p.add) >>> 0;
}

/** Level 01 key: ((s + k0) & 0xFFFF) ^ ((s * k1) mod k2), unsigned. */
export function key01(seed, [k0, k1, k2]) {
  const left = (seed + k0) & 0xffff;
  const prod = seed * k1;                          // < 2^32, exact in a double
  const right = k2 ? prod % k2 : prod & 0xffff;
  return (left ^ right) & 0xffff;
}

export async function session(tp, s) {
  const r = await tp.must([0x10, s], '10 ' + hex(s));
  if ((r[1] & 0x7f) !== s) throw new UdsError('unexpected reply to 10 ' + hex(s));
}

/** Extended session, then 27 41 / 27 42. Returns the seed (0 = already granted). */
export async function unlock41(tp, p = RK2_41, log) {
  await session(tp, 0x03);
  const r = await tp.must([0x27, 0x41], '27 41');
  if (r.length !== 7 || r[1] !== 0x41) throw new UdsError('unexpected reply to 27 41');
  const seed = (r[2] << 24 | r[3] << 16 | r[4] << 8 | r[5]) >>> 0;
  if (seed === 0) { log?.('security 41 already granted (zero seed)'); return 0; }
  if (r[6] !== p.alg) throw new UdsError(`the ECM named key algorithm ${hex(r[6])}, expected ${hex(p.alg)}: a key family this app does not know. Nothing was sent.`);
  const k = key41(seed, p);
  try {
    await tp.must([0x27, 0x42, k >>> 24, k >>> 16 & 255, k >>> 8 & 255, k & 255, r[6]], '27 42');
  } catch (e) {
    if (e.nrc === 0x35) throw new UdsError(`${e.message}. This ECM's key has been changed (a tuned ECM does this). Cycle its power before asking again.`, 0x35);
    throw e;
  }
  log?.(`security 41: seed ${hex(seed, 8)}, key ${hex(k, 8)} accepted`);
  return seed;
}

async function unlock01(tp, keys, log) {
  const r = await tp.must([0x27, 0x01], '27 01');
  if (r.length !== 4) throw new UdsError('unexpected reply to 27 01');
  const seed = r[2] << 8 | r[3];
  if (seed === 0) { log?.('security 01 already granted (zero seed)'); return; }
  const k = key01(seed, keys);
  try { await tp.must([0x27, 0x02, k >> 8, k & 255], '27 02'); }
  catch (e) {
    if (e.nrc === 0x35) throw new UdsError(e.message + '. Nothing was written; cycle ECM power before retrying.', 0x35);
    throw e;
  }
  log?.(`security 01: seed ${hex(seed, 4)}, key ${hex(k, 4)}`);
}

// ---------------------------------------------------------------- read

/** One 23 14 read of 1-4 bytes; re-sends on silence, up to 5 tries. */
export async function readMemory(tp, addr, count) {
  const req = [0x23, 0x14, addr >>> 24, addr >>> 16 & 255, addr >>> 8 & 255, addr & 255, count];
  for (let attempt = 1; ; attempt++) {
    const r = await tp.request(req, {timeout: 1000, pending: 10000});
    if (r && r.length >= 2) return r.slice(1, 1 + Math.min(count, r.length - 1));
    if (attempt >= 5) throw new UdsError(`no reply to the read at 0x${hex(addr, 8)} after 5 attempts`);
  }
}

/**
 * Reads start..end in 4-byte requests with tester-present every 2 s.
 * `progress(done, total, chunk)`; `stop()` true cancels and returns the partial image.
 */
export async function dump(tp, start, end, {progress, stop} = {}) {
  const total = end - start, out = new Uint8Array(total);
  let done = 0, nextKeep = performance.now() + 2000;
  while (done < total) {
    if (stop?.()) return {data: out.slice(0, done), stopped: true};
    if (performance.now() >= nextKeep) { await tp.send([0x3e, 0x80]); nextKeep = performance.now() + 2000; }
    const n = Math.min(4, total - done);
    const b = await readMemory(tp, start + done, n);
    out.set(b, done);
    done += b.length || n;
    progress?.(done, total);
  }
  return {data: out, stopped: false};
}

export async function sha256(data) {
  const h = await crypto.subtle.digest('SHA-256', data);
  return Array.from(new Uint8Array(h), x => x.toString(16).padStart(2, '0')).join('');
}

// ---------------------------------------------------------------- checksum

/** Word sums of the two zero-sum halves of the app image. */
export function sums(img) {
  const out = [];
  for (const [a, b] of [[APP_BASE, 0x60000], [0x60000, APP_BASE + APP_SIZE]]) {
    let s = 0;
    for (let i = a - APP_BASE; i < b - APP_BASE; i += 2) s = (s + (img[i] << 8 | img[i + 1])) & 0xffff;
    out.push(s);
  }
  return out;
}
export const checksumOk = img => img.length === APP_SIZE && sums(img).every(s => s === 0);
const BALANCE = [0x60000 - 6 - APP_BASE, APP_SIZE - 6];

/** Rebalances both regions' checksum words; returns {image, changed}. */
export function fixBoth(img) {
  const o = img.slice(), changed = [];
  BALANCE.forEach((i, r) => {
    const cur = o[i] << 8 | o[i + 1];
    const bal = (0 - ((sums(o)[r] - cur) & 0xffff)) & 0xffff;
    if (bal !== cur) changed.push(`0x${hex(i + APP_BASE, 6)}: ${hex(cur, 4)} → ${hex(bal, 4)}`);
    o[i] = bal >> 8; o[i + 1] = bal & 255;
  });
  return {image: o, changed};
}

// ---------------------------------------------------------------- rewrite files

export async function gunzip(buf) {
  const s = new Blob([buf]).stream().pipeThrough(new DecompressionStream('gzip'));
  return new Uint8Array(await new Response(s).arrayBuffer());
}

const be32 = (b, i) => (b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]) >>> 0;
const be16 = (b, i) => b[i] << 8 | b[i + 1];

export function parseRwd(d) {
  if (d.length < 3 || d[0] !== 0x5a || d[1] !== 0x0d || d[2] !== 0x0a) throw new Error('not a Honda 0x5A rewrite file');
  let i = 3;
  const need = n => { if (i + n > d.length) throw new Error('the rewrite file ends early'); };
  const groups = [];
  for (let g = 0; g < 6; g++) {
    need(1);
    const items = [], count = d[i++];
    for (let k = 0; k < count; k++) { need(1); const len = d[i++]; need(len); items.push(d.slice(i, i + len)); i += len; }
    groups.push(items);
  }
  need(8);
  const start = be32(d, i), size = be32(d, i + 4);
  i += 8;
  need(size + 4);
  const firmware = d.slice(i, i + size);
  i += size;
  const checksum = be32(d, i);
  i += 4;
  if (i !== d.length) throw new Error(`the rewrite file has ${d.length - i} trailing bytes`);
  return {groups, start, size, firmware, checksum};
}

const OPS = '^&|+-*/r';
// [ops, key order] every stock file uses, most common first; anything else is searched
const KNOWN = [['^+-', [2, 1, 0]], ['+^-', [0, 1, 2]], ['r^r', [2, 1, 0]], ['+^+', [0, 1, 2]], ['++^', [2, 1, 0]],
  ['^^-', [2, 1, 0]], ['r^^', [0, 1, 2]], ['+^-', [2, 0, 1]], ['+-^', [0, 2, 1]], ['-+^', [2, 0, 1]]];
const calc = (op, a, b) => op === '^' ? a ^ b : op === '&' ? a & b : op === '|' ? a | b : op === '+' ? a + b
  : op === '-' ? a - b : op === '*' ? a * b : op === 'r' ? b - a : b === 0 ? null : Math.floor(a / b);

export function decoderTable(ka, kb, kc, ops) {
  const t = new Uint8Array(256);
  for (let e = 0; e < 256; e++) {
    let v = calc(ops[0], e, ka); if (v == null) return null;
    v = calc(ops[1], v, kb); if (v == null) return null;
    v = calc(ops[2], v, kc); if (v == null) return null;
    t[e] = v & 0xff;
  }
  return t;
}

const translate = (data, t) => { const o = new Uint8Array(data.length); for (let i = 0; i < data.length; i++) o[i] = t[data[i]]; return o; };

function indexOf(hay, needle) {
  const f = needle[0], n = needle.length;
  for (let i = hay.indexOf(f); i >= 0 && i + n <= hay.length; i = hay.indexOf(f, i + 1)) {
    let j = 1;
    while (j < n && hay[i + j] === needle[j]) j++;
    if (j === n) return i;
  }
  return -1;
}

/** Finds the substitution table whose output contains a listed part number. */
function descramble(fw, keys, versions) {
  const tried = new Set(), needles = versions.map(v => Uint8Array.from(v, ch => ch.charCodeAt(0)));
  const perms = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]], cands = [...KNOWN];
  for (const order of perms) for (const a of OPS) for (const b of OPS) for (const c of OPS) cands.push([a + b + c, order]);
  for (const [ops, order] of cands) {
    const t = decoderTable(keys[order[0]], keys[order[1]], keys[order[2]], ops);
    if (!t) continue;
    const sig = t.join(',');
    if (tried.has(sig)) continue;
    tried.add(sig);
    const plain = translate(fw, t);
    if (needles.some(nd => indexOf(plain, nd) >= 0)) return {plain, table: t, ops, order};
  }
  return null;
}

const invert = t => { const e = new Uint8Array(256); for (let i = 0; i < 256; i++) e[t[i]] = i; return e; };

const RK2_FW_KEYS = [0xec, 0x2d, 0xaa], RK2_SEC = [0x1234, 0xaa55, 0x1111];
const RNA_FW_KEYS = [0x41, 0x36, 0x36], RNA_SEC = [0x0090, 0x8304, 0x3584];
export const RNA_START = 0x8000, RNA_SIZE = 0xf8000;
const byteSum = b => { let t = 0; for (let i = 0; i < b.length; i++) t += b[i]; return t & 0xff; };
const isRna = img => img.start === RNA_START && img.size === RNA_SIZE;            // the whole 0x8000+0xF8000 layout: bytes sum to zero
const isRk = img => img.start === APP_BASE && img.size === APP_SIZE && (img.kind === 'bin' || img.ops === '^^-');

/** A bare Civic 1.8 image (0x8000 up); its bytes must already sum to zero. */
function rnaBin(img, plain) {
  const at = indexOf(plain, Uint8Array.from('37805-RNA-', c => c.charCodeAt(0)));
  const v = at < 0 ? '' : ascii(plain.slice(at, at + 14));
  if (!/^37805-RNA-[A-Z0-9]{4}$/.test(v)) throw new Error('no 37805-RNA version string in the image: not a Civic 1.8 image');
  if (byteSum(plain)) throw new Error(`the image's bytes sum to 0x${hex(byteSum(plain))}; a Civic image must sum to zero`);
  Object.assign(img, {kind: 'bin', family: v.slice(0, 10), ecu: 0x11, versions: [v], keys: [RNA_SEC], fwKeys: RNA_FW_KEYS.slice(),
    start: RNA_START, size: RNA_SIZE, plain});
  img.decode = decoderTable(img.fwKeys[2], img.fwKeys[1], img.fwKeys[0], '^+-');
  img.encode = invert(img.decode);
  img.payload = translate(plain, img.encode);
}

/**
 * A flashable image from a rewrite file (.rwd / .gz) or a bare RK2 bin
 * (app image or full 2 MB dump). Checksum words of a bin are rebalanced.
 */
export async function loadImage(name, buf) {
  let d = new Uint8Array(buf);
  if (/\.gz$/i.test(name) || (d[0] === 0x1f && d[1] === 0x8b)) d = await gunzip(d);
  const img = {name, notes: []};
  if (d[0] === 0x5a && d[1] === 0x0d && d[2] === 0x0a) {
    const rwd = parseRwd(d);
    if (!rwd.groups[2][0]?.length) throw new Error("the file's ECU address group is empty");
    img.kind = 'rwd';
    img.ecu = rwd.groups[2][0][0];
    img.versions = rwd.groups[3].map(x => trimV(ascii(x))).filter(Boolean);
    if (!img.versions.length) throw new Error("the file lists no source versions");
    img.keys = rwd.groups[4].map(x => [be16(x, 0), be16(x, 2), be16(x, 4)]);
    if (img.keys.length !== img.versions.length) throw new Error(`the file has ${img.keys.length} key sets for ${img.versions.length} versions`);
    if (rwd.groups[5][0]?.length !== 3) throw new Error("the file's scramble keys must be 3 bytes");
    img.fwKeys = Array.from(rwd.groups[5][0]);
    img.start = rwd.start; img.size = rwd.size;
    const found = descramble(rwd.firmware, img.fwKeys, img.versions);
    if (!found) throw new Error('no scramble table decodes this file');
    img.plain = found.plain; img.decode = found.table; img.encode = invert(found.table);
    img.ops = found.ops;
    img.payload = rwd.firmware;
    let sum = 0;                                            // Honda's own file check: the bytes before the last four, summed
    for (let i = 0; i < d.length - 4; i++) sum = (sum + d[i]) >>> 0;
    img.fileSumOk = sum === (d[d.length - 4] | d[d.length - 3] << 8 | d[d.length - 2] << 16 | d[d.length - 1] << 24) >>> 0;
  } else if (d.length === RNA_SIZE || d.length === RNA_START + RNA_SIZE) {
    if (d.length > RNA_SIZE) img.notes.push('full dump: the boot block (below 0x8000) is never written');
    rnaBin(img, d.length > RNA_SIZE ? d.slice(RNA_START) : d);
  } else {
    let plain;
    if (d.length === APP_SIZE) plain = d;
    else if (d.length === APP_BASE + APP_SIZE) { plain = d.slice(APP_BASE); img.notes.push('full dump: the boot block (below 0x20000) is never written'); }
    else throw new Error(`a bin must be a TL app image (0x${hex(APP_SIZE)}) or 2 MB dump, or a Civic image (0x${hex(RNA_SIZE)}) or 1 MB dump; this one is 0x${hex(d.length)} bytes`);
    const v = ascii(plain.slice(VERSION_OFFSET, VERSION_OFFSET + 14));
    if (!/^[0-9]{5}-[A-Z0-9]{3}-[A-Z0-9]{4}$/.test(v)) throw new Error('no version string in the image: not an RK2 app image');
    img.kind = 'bin';
    img.family = v.slice(0, 10);
    img.ecu = 0x0e;
    img.versions = [v];
    img.keys = [RK2_SEC];
    img.fwKeys = RK2_FW_KEYS.slice();
    img.start = APP_BASE; img.size = APP_SIZE;
    img.decode = decoderTable(img.fwKeys[2], img.fwKeys[1], img.fwKeys[0], '^^-');
    img.encode = invert(img.decode);
    if (!checksumOk(plain)) {
      const f = fixBoth(plain);
      plain = f.image;
      img.notes.push('ROM checksum words corrected: ' + f.changed.join(', '));
    }
    img.plain = plain;
    img.payload = translate(plain, img.encode);
  }
  img.installs = img.kind === 'bin' ? img.versions[0] : img.versions[img.versions.length - 1];
  img.problems = problems(img);
  img.sha = await sha256(img.plain);
  return img;
}

/** Replaces a TL bin image's contents: balances the checksum words and rebuilds what the flash sends. */
export async function setPlain(img, plain) {
  img.plain = fixBoth(plain).image;
  img.payload = translate(img.plain, img.encode);
  img.problems = problems(img);
  img.sha = await sha256(img.plain);
  return img;
}

/** Everything that must hold before a byte goes out. Empty means flashable. */
export function problems(img) {
  const bad = [];
  const back = translate(img.payload, img.decode);
  const trip = back.length === img.plain.length && back.every((x, i) => x === img.plain[i]);
  if (isRna(img)) {
    if (img.plain.length !== img.size) bad.push('the image length does not match its header');
    else if (byteSum(img.plain)) bad.push(`byte checksum: the image sums to 0x${hex(byteSum(img.plain))}; it must be zero`);
    if (!trip) bad.push('the scramble does not round-trip');
    return bad;
  }
  if (!isRk(img)) {
    // a layout whose image checksum this app does not check: only Honda's unmodified file is accepted
    if (img.plain.length !== img.size) bad.push('the image length does not match its header');
    if (img.kind !== 'rwd' || !img.fileSumOk) bad.push(`the image checksum for 0x${hex(img.start)}+0x${hex(img.size)} is not known here, and the file's own sum does not match`);
    if (!trip) bad.push('the scramble does not round-trip');
    return bad;
  }
  if (img.plain.length !== img.size) bad.push('the image length does not match its header');
  else if (!checksumOk(img.plain)) {
    const s = sums(img.plain);
    bad.push(`word checksum: regions sum to 0x${hex(s[0], 4)} / 0x${hex(s[1], 4)}; both must be zero`);
  }
  if (!trip) bad.push('the scramble does not round-trip');
  return bad;
}

/** The reflash keys for the version the ECM reports, or null when the file does not apply. */
export function keysFor(img, version) {
  const v = trimV(version || '');
  if (img.kind === 'bin') return v.startsWith(img.family) ? img.keys[0] : null;
  const i = img.versions.indexOf(v);
  return i < 0 ? null : img.keys[i];
}

// ---------------------------------------------------------------- flash

/**
 * Honda's rewrite sequence, request for request as HDS runs it. `step(name)`
 * marks progress through the stages; `progress(done, total)` during transfer.
 */
export async function flash(tp, img, {recovery = false, log, step, progress, stop} = {}) {
  if (img.problems.length) throw new Error('image refused before touching the ECM: ' + img.problems.join('; '));
  let keys;
  step?.('check');
  if (!recovery) {
    const v = await readVersion(tp);
    if (v == null) throw new UdsError('no version answer from the ECM');
    keys = keysFor(img, v);
    if (!keys) throw new UdsError(`the ECM reports ${v}, which is not in this file's list (${img.versions.join(', ')})`);
    log?.(`ECM version ${v}`);
  } else {
    keys = img.keys[img.keys.length - 1];
    log?.('recovery: version check skipped, keys of ' + img.versions[img.versions.length - 1]);
  }

  const quiet = async (p, what) => {                 // sent, never answered, 100 ms each
    log?.(what + ' sent');
    await tp.send(p);
    const until = performance.now() + 100;
    while (performance.now() < until) {
      const r = await tp.receive(Math.max(1, until - performance.now()));
      if (r) log?.(`${what} answered ${Array.from(r, x => hex(x)).join(' ')} (not read by HDS), continuing`);
    }
  };

  step?.('unlock');
  await quiet([0x10, 0x83], '10 83');
  const t0 = performance.now();
  for (;;) {
    try { await unlock01(tp, keys, log); break; }
    catch (e) { if (e.nrc !== 0x37 || performance.now() - t0 > 13000) throw e; await sleep(500); }
  }
  await quiet([0x85, 0x82], '85 82');
  await quiet([0x28, 0x83, 0x03], '28 83 03');

  let opened = false, erased = false;
  try {
    await tp.must([0x10, 0x02], 'programming session');
    opened = true;
    log?.('programming session open');
    const f100 = await tp.must([0x2e, 0xf1, 0x00, 0x01, 0x00], '2E F1 00');
    if (f100[1] !== 0xf1 || f100[2] !== 0x00) throw new UdsError('unexpected reply to 2E F1 00');
    if (stop?.()) throw new UdsError('stopped before the erase. Nothing was erased.');

    step?.('erase');
    log?.('erasing');
    erased = true;
    await tp.must([0x31, 0x01, 0xff, 0x00], 'erase', {timeout: 10000, pending: 120000});
    log?.('erased');

    await tp.must([0x2e, 0xf1, 0x01, ...img.fwKeys], 'scramble keys');
    const s = img.start, z = img.size;
    const r = await tp.must([0x34, 0x00, 0x44, s >>> 24, s >>> 16 & 255, s >>> 8 & 255, s & 255,
      z >>> 24, z >>> 16 & 255, z >>> 8 & 255, z & 255], 'request download');
    const lf = r[1] >> 4;
    if (!lf) throw new UdsError('unexpected reply to 34');
    let max = 0;
    for (let i = 0; i < lf; i++) max = max * 256 + r[2 + i];
    const chunk = Math.min(max, 0xfff) - 2;
    log?.(`download accepted: 0x${hex(s)}+0x${hex(z)}, ${chunk} bytes per block`);

    step?.('write');
    const t1 = performance.now();
    let count = 0, n = 0;
    for (let pos = 0; pos < img.payload.length; pos += chunk) {
      count = (count + 1) & 0xff;
      n++;
      const take = Math.min(chunk, img.payload.length - pos);
      const block = new Uint8Array(2 + take);
      block[0] = 0x36; block[1] = count;
      block.set(img.payload.subarray(pos, pos + take), 2);
      // A block the ECM did not answer is sent again with the same number: the
      // boot block re-acknowledges a repeated number without writing it twice
      // (A960 boot block 0x1E8B8), and writes it if the first copy never arrived whole.
      let ack = null;
      for (let attempt = 1; attempt <= 3 && !ack; attempt++) {
        ack = await tp.request(block, {timeout: 5000});
        if (!ack && attempt < 3) log?.(`block ${n} (number ${count}): no reply, sending it again`);
      }
      if (!ack) throw new UdsError(`no reply to block ${n} (number ${count}) after 3 tries`);
      if (ack[1] !== count) throw new UdsError(`block ${n} (number ${count}) acknowledged as ${ack[1]}`);
      progress?.(pos + take, img.payload.length);
    }
    log?.(`transferred ${img.payload.length.toLocaleString()} bytes in ${((performance.now() - t1) / 1000).toFixed(1)} s`);

    step?.('verify');
    await tp.must([0x37], 'transfer exit');
    log?.('transfer exit accepted; verifying');
    await sleep(800);
    await tp.must([0x31, 0x01, 0xff, 0x01], 'verify', {timeout: 10000, pending: 120000});
    log?.('verify accepted');
  } catch (e) {
    if (erased) e.recover = 'The ECM may be erased. Its boot block is untouched and keeps answering: leave it powered (or cycle its power), then flash the same file again.';
    else if (opened) e.recover = 'Nothing was erased: the ECM still holds its image. Cycle ECM power to leave the programming session before trying again.';
    throw e;
  }

  step?.('restart');
  return {restarting: await restart(tp, log)};
}

/** Asks the boot block to restart into the program; false when it did not take the request. */
export async function restart(tp, log) {
  let restarting = false;
  try {
    await tp.send([0x11, 0x01]);
    const end = performance.now() + 1000;
    while (performance.now() < end) {
      const a = await tp.receive(Math.max(1, end - performance.now()));
      if (!a) break;
      if (a[0] === 0x51) { restarting = true; break; }
      if (a[0] === 0x7f && a[1] === 0x11 && a[2] !== 0x78) break;
    }
  } catch (e) { /* restart is optional */ }
  log?.(restarting ? 'ECM restarting' : 'the ECM did not take the restart request: cycle its power now');
  return restarting;
}

/** After a write: the version, once a second up to 60 times, must be the file's. */
export async function confirmVersion(tp, img, {log, stop} = {}) {
  for (let i = 0; i < 60; i++) {
    if (stop?.()) throw new UdsError('stopped waiting for the version');
    let v = null;
    try { v = await readVersion(tp, 1000); } catch (e) { /* still in its boot block */ }
    if (v != null) {
      if (trimV(v) !== img.installs) throw new UdsError(`the ECM reports ${v} after the write; the file installs ${img.installs}`);
      log?.('ECM reports ' + v);
      return v;
    }
    await sleep(1000);
  }
  throw new UdsError('no version answer in 60 tries: the ECM is not running the new image');
}
