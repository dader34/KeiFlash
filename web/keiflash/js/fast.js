/**
 * @file Fast read and fast write for a TL program that carries the fast
 * flasher (tl-ecu's annex_read.py and annex_write.py): packed reads at bus
 * speed, and a packed write of only the flash blocks that differ, told apart
 * by sums the ECM reports (tl-ecu's annex_sums.py). Without those it writes
 * the whole program.
 *
 * - Fast write needs the engine stopped; the ECM restarts into its boot block.
 * - A `current` given to write must be what the ECM holds: read it from the ECM first.
 * - If a write fails after the erase, the boot block keeps answering: cycle
 *   ECM power and flash the file the normal way.
 */
import {UdsError, hex} from './isotp.js';
import {APP_BASE, APP_SIZE, checksumOk} from './rk.js';

export const PAGE = 0x800;
const QUERY = [0x23, 0x4d, 0, 0, 0, 0, 0];
const SUMS = 0x4b;
const TRIGGER = [0x23, 0x5a, 0xa5, 0x46, 0x57, 0x52, 0x54];
/** Erase blocks of the app area. */
export const BLOCKS = [[0x20000, 0x30000], [0x30000, 0x40000], [0x40000, 0x60000], [0x60000, 0x80000],
  ...Array.from({length: 12}, (_, i) => [0x80000 + 0x20000 * i, 0xa0000 + 0x20000 * i])];
const MATCH_MAX = 66, CHAIN = 48;

/** True when the running program answers the fast flasher's query. */
export async function present(tp) {
  try { const r = await tp.request(QUERY, {timeout: 500}); return !!r && r[0] === 0x63 && r[1] === 0x4d; }
  catch (e) { return false; }
}

/** One packed reply's stream as bytes. */
export function decode(stream) {
  const out = [];
  for (let i = 0; i < stream.length;) {
    const c = stream[i++];
    if (c < 0x80) {
      if (i + c + 1 > stream.length) throw new UdsError('packed read: a literal run overruns the reply');
      for (let k = 0; k <= c; k++) out.push(stream[i++]);
    } else {
      const wide = c & 0x40;
      if (i + (wide ? 2 : 1) > stream.length) throw new UdsError('packed read: a match has no distance');
      const dist = wide ? stream[i] << 8 | stream[i + 1] : stream[i];
      i += wide ? 2 : 1;
      if (dist < 1 || dist > out.length) throw new UdsError('packed read: a match reaches before the reply');
      for (let k = (c & 0x3f) + 3; k > 0; k--) out.push(out[out.length - dist]);
    }
  }
  return out;
}

/**
 * A read request, asked again when frames of the reply were lost on the way in.
 * The repeats ask the ECM to pace its reply.
 */
async function ask(tp, req, what, opts) {
  for (let tries = 0; ; tries++) {
    try { return await tp.must(req, what, opts); }
    catch (e) {
      if (e.nrc !== undefined || !(e instanceof UdsError) || tries >= 3) throw e;
      await new Promise(r => setTimeout(r, 400));     // let the rest of the broken reply pass
      tp.rxGap = 1;
    }
  }
}

/** Up to 0x800 bytes of flash in one request. Needs the level 41 unlock. */
export async function raw(tp, addr, count) {
  const r = await ask(tp, [0x23, 0x23, addr >>> 16 & 255, addr >>> 8 & 255, addr & 255, count >> 8, count & 255], 'fast read');
  if (r.length !== count + 1) throw new UdsError(`fast read at 0x${hex(addr, 6)} returned ${r.length - 1} of ${count} bytes`);
  return r.subarray(1);
}

/** Flash lo..hi by packed reads; shorter when `stop()` turns true. Needs the level 41 unlock. `progress(done, total)`. */
export async function read(tp, lo, hi, {progress, stop} = {}) {
  const out = new Uint8Array(hi - lo);
  let at = lo, keep = performance.now() + 2000;
  while (at < hi) {
    if (stop?.()) { tp.rxGap = 0; return out.slice(0, at - lo); }
    if (performance.now() >= keep) { await tp.send([0x3e, 0x80]); keep = performance.now() + 2000; }
    const n = Math.min(hi - at, 0xffff);
    const r = await ask(tp, [0x23, 0x2c, at >>> 16 & 255, at >>> 8 & 255, at & 255, n >> 8, n & 255], 'packed read', {timeout: 3000});
    const data = decode(r.subarray(3)), said = r[1] << 8 | r[2];
    if (!said || data.length !== said || said > n) throw new UdsError(`packed read at 0x${hex(at, 6)}: the reply does not decode to its length`);
    out.set(data, at - lo);
    at += said;
    progress?.(at - lo, hi - lo);
  }
  tp.rxGap = 0;
  return out;
}

/** The sum the ECM reports for a stretch of the program, as text. */
export function blockSum(bytes) {
  const d = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  let a = 0, b = 0;
  for (let i = 0; i < bytes.length; i += 4) { a = (a + d.getUint32(i)) >>> 0; b = (b + a) >>> 0; }
  return hex(a, 8) + hex(b, 8);
}
const blankSums = {};
const blankSum = size => blankSums[size] ||= blockSum(new Uint8Array(size).fill(0xff));

/** The ECM's sum of each erase block, or null when the running program cannot give them. Needs the level 41 unlock. */
export async function sums(tp) {
  const out = [];
  try {
    for (const [lo, hi] of BLOCKS) {
      const r = await ask(tp, [0x23, SUMS, lo >> 16, hi >> 16, 0, 0, 0], 'block sum', {timeout: 1000});
      if (!r || r.length !== 10 || r[1] !== SUMS) return null;
      out.push(blockText(r));
    }
  } catch (e) { return null; }
  finally { tp.rxGap = 0; }
  return out;
}
const blockText = r => hex((r[2] << 24 | r[3] << 16 | r[4] << 8 | r[5]) >>> 0, 8) + hex((r[6] << 24 | r[7] << 16 | r[8] << 8 | r[9]) >>> 0, 8);

/**
 * Which blocks to erase and which pages to send: {erase: [[lo, hi]], write: [[addr, pageCount]], pages, blocks, erased}.
 * `current` is the program the ECM holds, `car` its block sums; with neither, every block.
 * A block the ECM reports blank is written without an erase.
 */
export function plan(target, current, car) {
  const differs = ([lo, hi]) => { for (let i = lo - APP_BASE; i < hi - APP_BASE; i++) if (target[i] !== current[i]) return true; return false; };
  const same = ([lo, hi], i) => car ? car[i] === blockSum(target.subarray(lo - APP_BASE, hi - APP_BASE)) : !!current && !differs([lo, hi]);
  const changed = BLOCKS.filter((b, i) => !same(b, i)), erase = [], write = [];
  let wipe = changed.filter(b => !car || car[BLOCKS.indexOf(b)] !== blankSum(b[1] - b[0]));
  if (!wipe.length) wipe = changed;                // always an erase, so a broken write restarts in the boot block
  for (const [lo, hi] of wipe)
    if (erase.length && erase[erase.length - 1][1] === lo) erase[erase.length - 1][1] = hi; else erase.push([lo, hi]);
  let pages = 0;
  for (const [lo, hi] of changed) {
    for (let a = lo; a < hi; a += PAGE) {
      let blank = true;
      for (let i = a - APP_BASE; i < a - APP_BASE + PAGE; i++) if (target[i] !== 0xff) { blank = false; break; }
      if (blank) continue;
      const last = write[write.length - 1];
      if (last && last[0] + PAGE * last[1] === a) last[1]++; else write.push([a, 1]);
      pages++;
    }
  }
  return {erase, write, pages, blocks: changed.length, erased: wipe.length};
}

/** What the ECM's decoder makes of one page's stream; `image` is the app as flash holds it below the page. */
export function unpack(stream, image, lo) {
  const out = new Uint8Array(PAGE);
  let n = 0;
  for (let i = 0; i < stream.length && n < PAGE;) {
    const c = stream[i++];
    if (c < 0x80) { for (let k = 0; k <= c && n < PAGE; k++) out[n++] = stream[i++]; continue; }
    const wide = c & 0x40, dist = wide ? stream[i] << 8 | stream[i + 1] : stream[i];
    i += wide ? 2 : 1;
    for (let k = (c & 0x3f) + 3; k > 0 && n < PAGE; k--, n++) out[n] = n - dist >= 0 ? out[n - dist] : image[lo + n - dist];
  }
  return n === PAGE ? out : null;
}

/** Packs pages of `target`; a match may reach back into the flash below its page. */
export class Packer {
  constructor(target) {
    const t = this.t = target, n = t.length;
    this.prev = new Int32Array(n).fill(-1);          // the nearest lower position with the same three bytes' hash
    const head = new Int32Array(1 << 18).fill(-1);
    for (let i = 0; i + 2 < n; i++) {
      const h = this.hash(i);
      this.prev[i] = head[h]; head[h] = i;
    }
  }

  hash(i) { const t = this.t; return (Math.imul(t[i] << 16 | t[i + 1] << 8 | t[i + 2], 0x9e3779b1) >>> 14); }

  /** Longest match at p with a one-byte distance, and longest of all: [l2, d2, l3, d3]. */
  matches(lo, p, hi) {
    const t = this.t;
    let l2 = 0, d2 = 0, l3 = 0, d3 = 0, tried = 0;
    for (let q = this.prev[p]; q >= 0 && tried < CHAIN; q = this.prev[q]) {
      const d = p - q;
      if (d > 0xffff) break;
      const lim = Math.min(MATCH_MAX, hi - p, q >= lo ? MATCH_MAX : lo - q);
      if (lim < 3 || t[q] !== t[p] || t[q + 1] !== t[p + 1] || t[q + 2] !== t[p + 2]) continue;
      let n = 3;
      while (n < lim && t[q + n] === t[p + n]) n++;
      tried++;
      if (d < 0x100 && n > l2) { l2 = n; d2 = d; }
      if (n > l3) { l3 = n; d3 = d; }
      if (l2 === MATCH_MAX) break;
    }
    return [l2, d2, l3, d3];
  }

  /** The 36 payload for the page at flash address `addr`: the cheapest stream, or the page when packing does not shrink it. */
  pack(addr) {
    const t = this.t, lo = addr - APP_BASE, hi = lo + PAGE, BIG = 1 << 30;
    const T = new Int32Array(PAGE + 1), A = new Int32Array(PAGE + 1), M = new Int32Array(PAGE + 1).fill(BIG);
    const len = new Uint8Array(PAGE), dist = new Uint16Array(PAGE);
    M[PAGE] = 0;
    for (let i = PAGE - 1; i >= 0; i--) {
      let best = BIG;
      if (PAGE - i >= 3) {
        const [l2, d2, l3, d3] = this.matches(lo, lo + i, hi);
        for (let n = 3; n <= l2; n++) if (2 + T[i + n] < best) { best = 2 + T[i + n]; len[i] = n; dist[i] = d2; }
        for (let n = Math.max(3, l2 + 1); n <= l3; n++) if (3 + T[i + n] < best) { best = 3 + T[i + n]; len[i] = n; dist[i] = d3; }
      }
      M[i] = best;
      A[i] = Math.min(M[i], 1 + A[i + 1]);
      T[i] = Math.min(M[i], 2 + A[i + 1]);
    }
    const out = [];
    let header = -1;
    for (let i = 0; i < PAGE;) {
      const inRun = header >= 0 && out[header] < 0x7f;
      if (M[i] <= (inRun ? 1 : 2) + A[i + 1]) {
        const n = len[i], d = dist[i];
        if (d < 0x100) out.push(0x80 | (n - 3), d); else out.push(0xc0 | (n - 3), d >> 8, d & 255);
        i += n; header = -1;
        continue;
      }
      if (inRun) out[header]++; else { header = out.length; out.push(0); }
      out.push(t[lo + i++]);
    }
    const page = t.subarray(lo, hi);
    if (out.length >= PAGE) return page;
    const stream = Uint8Array.from(out), back = unpack(stream, t, lo);
    if (!back || back.some((x, k) => x !== page[k])) throw new Error(`page 0x${hex(addr, 6)} does not survive packing`);
    return stream;
  }
}

/**
 * Writes `target` over `current` (both app images) through the fast flasher.
 * The caller has the level 41 unlock and restarts the ECM afterwards.
 * `step(name)`: erase, write, verify; `progress(pagesDone, pages)`. Resolves to the plan, or null when nothing differs.
 */
export async function write(tp, target, current, {log, step, progress, car} = {}) {
  if (target.length !== APP_SIZE || !checksumOk(target)) throw new Error('fast write: the image is not a TL app image with balanced checksums');
  if (current && current.length !== APP_SIZE) throw new Error('fast write: the read of the ECM is not a whole app image');
  const p = plan(target, current, car);
  if (!p.blocks) { log?.('fast write: the ECM already holds this image'); return null; }
  const packer = new Packer(target);
  log?.(`fast write: ${p.blocks} of ${BLOCKS.length} flash blocks differ, ${p.erased} to erase, ${p.pages} page(s) to send`);

  await tp.send(TRIGGER);
  let up = false;
  for (const end = performance.now() + 6000; performance.now() < end && !up;) {
    const r = await tp.receive(Math.max(1, end - performance.now()));
    up = !!r && r[0] === 0x50 && r[1] === 0x02;
  }
  if (!up) throw new UdsError('the ECM did not enter its fast flasher. Nothing was erased. The engine must be stopped.');

  let erased = false;
  try {
    await tp.must([0x2e, 0xf1, 0x00, 0x01, 0x00], '2E F1 00');
    step?.('erase');
    let armed = false;
    try { await tp.must([0x31, 0x01, 0xff, 0x00], 'arming', {timeout: 10000, pending: 120000}); }
    catch (e) { if (e.nrc !== 0x72) throw e; armed = true; }
    if (!armed) { erased = true; throw new UdsError('the boot block did not take the fast flasher and has erased the whole program'); }
    erased = true;
    for (const [lo, hi] of p.erase)
      await tp.must([0x31, 0x01, 0xff, 0x00, lo >> 16, lo >> 8 & 255, lo & 255, hi >> 16, hi >> 8 & 255, hi & 255], 'erase', {timeout: 10000, pending: 120000});
    log?.('erased');
    await tp.must([0x2e, 0xf1, 0x01, 0, 0, 0], '2E F1 01');

    step?.('write');
    let done = 0, sent = 0;
    for (const [addr, count] of p.write) {
      const size = PAGE * count;
      const r = await tp.must([0x34, 0x11, 0x44, 0, addr >> 16, addr >> 8 & 255, addr & 255, 0, size >> 16, size >> 8 & 255, size & 255], 'request download');
      if (r[1] !== 0x20) throw new UdsError('unexpected reply to 34');
      for (let i = 0; i < count; i++) {
        const body = packer.pack(addr + PAGE * i), n = (i + 1) & 0xff, block = new Uint8Array(2 + body.length);
        block[0] = 0x36; block[1] = n; block.set(body, 2);
        const ack = await tp.must(block, `page 0x${hex(addr + PAGE * i, 6)}`, {timeout: 5000});
        if (ack[1] !== n) throw new UdsError(`page 0x${hex(addr + PAGE * i, 6)} acknowledged as ${ack[1]}`);
        sent += body.length;
        progress?.(++done, p.pages);
      }
    }
    log?.(`sent ${sent.toLocaleString()} bytes for ${(p.pages * PAGE).toLocaleString()} bytes of flash`);

    step?.('verify');
    await tp.must([0x37], 'transfer exit');
    await tp.must([0x31, 0x01, 0xff, 0x01], 'verify', {timeout: 10000, pending: 120000});
    log?.('verify accepted');
  } catch (e) {
    e.recover = erased ? 'Part of the program is erased. The boot block is untouched and keeps answering: cycle ECM power, then flash the same file again (it will use the normal flash).'
      : 'Nothing was erased. Cycle ECM power to leave the flasher before trying again.';
    throw e;
  }
  return p;
}
