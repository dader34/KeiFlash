/**
 * @file Pops, ignition cut shift and speed limiter settings of a live-adjustable TL image
 * (built by tl-ecu's tools/annex_tune.py). The settings are two packed words.
 * A diagnostic request changes them while the engine runs, and the ECM keeps
 * them in battery-backed memory; the image holds the values it starts from
 * when it has none saved.
 *
 * - Spark is never set later than FLOOR_DEG.
 * - Call the image loader's setPlain with the result of write, so the checksums balance.
 */
import {APP_BASE, APP_SIZE} from './rk.js';
import {UdsError} from './isotp.js';

export const ADDRESS = 0x1e2000, SIZE = 12;
export const FLOOR_DEG = -15;
export const MODES = ['off', 'sport', 'always'];
const MAGIC = 0x4b465432;
const LIVE = 0x4c;
const RPM_MIN = 500, RPM_MAX = 6900, NO_TOP = 127;     // an rpm at either end of its slider means no limit on that side

export const DEFAULTS = {popsMode: 'sport', popsDeg: -15, popsFrom: RPM_MIN, popsTo: RPM_MAX, popsCols: 2,
  cutMode: 'sport', pedalPct: 35, pedalPct12: 55, windowMs: 160, retardDeg: 8, igniterDeg: -10, limitDeg: -5, limiterOff: true};

/** Allowed range of each number: [lowest, highest, step]. */
export const RANGES = {popsDeg: [FLOOR_DEG, 0, 0.5], popsFrom: [RPM_MIN, RPM_MAX, 100], popsTo: [RPM_MIN, RPM_MAX, 100], popsCols: [1, 2, 1],
  pedalPct: [0, 100, 1], pedalPct12: [0, 100, 1], windowMs: [40, 300, 10], retardDeg: [0, 20, 0.5],
  igniterDeg: [FLOOR_DEG, 0, 0.5], limitDeg: [FLOOR_DEG, 0, 0.5]};

/** `s` with every number inside its range, on its step, and the rpm range in order. */
export function clamp(s) {
  const o = {...DEFAULTS, ...s};
  for (const [k, [lo, hi, step]] of Object.entries(RANGES)) o[k] = Math.min(hi, Math.max(lo, Math.round(o[k] / step) * step));
  if (o.popsFrom > o.popsTo) o.popsTo = o.popsFrom;
  for (const k of ['popsMode', 'cutMode']) if (!MODES.includes(o[k])) o[k] = 'off';
  o.limiterOff = !!o.limiterOff;
  return o;
}

/** The two words the ECM reads: [shift, pops]. */
export function words(settings) {
  const s = clamp(settings), late = v => Math.round(-v * 2), pedal = v => Math.min(127, Math.round(v * 1.275));
  const cut = MODES.indexOf(s.cutMode) | pedal(s.pedalPct) << 2 | pedal(s.pedalPct12) << 9
    | (s.windowMs / 10) << 16 | Math.round(s.retardDeg * 2) << 21 | late(s.igniterDeg) << 27;
  const pops = MODES.indexOf(s.popsMode) | late(s.popsDeg) << 2 | (s.popsFrom <= RPM_MIN ? 0 : s.popsFrom / 100) << 7
    | (s.popsTo >= RPM_MAX ? NO_TOP : s.popsTo / 100) << 14 | (s.popsCols - 1) << 21 | late(s.limitDeg) << 22 | s.limiterOff << 27;
  return [cut >>> 0, pops >>> 0];
}

/** The settings two words stand for. */
export function fromWords(cut, pops) {
  const f = (w, at, bits) => w >>> at & (1 << bits) - 1, pct = v => Math.round(v / 1.275);
  return clamp({
    cutMode: MODES[f(cut, 0, 2)], pedalPct: pct(f(cut, 2, 7)), pedalPct12: pct(f(cut, 9, 7)), windowMs: f(cut, 16, 5) * 10,
    retardDeg: f(cut, 21, 6) / 2, igniterDeg: -f(cut, 27, 5) / 2,
    popsMode: MODES[f(pops, 0, 2)], popsDeg: -f(pops, 2, 5) / 2, popsFrom: f(pops, 7, 7) * 100, popsTo: f(pops, 14, 7) * 100,
    popsCols: f(pops, 21, 1) + 1, limitDeg: -f(pops, 22, 5) / 2, limiterOff: !!f(pops, 27, 1)});
}

const view = b => new DataView(b.buffer, b.byteOffset, b.byteLength);

/** The settings an app image starts with, or null when the image is not adjustable. */
export function read(plain) {
  const d = view(plain), at = ADDRESS - APP_BASE;
  return plain.length >= at + SIZE && d.getUint32(at) === MAGIC ? fromWords(d.getUint32(at + 4), d.getUint32(at + 8)) : null;
}

/** A copy of the app image that starts with `settings`. */
export function write(plain, settings) {
  if (!read(plain)) throw new Error('this image has no adjustable settings');
  const out = plain.slice(), d = view(out), [cut, pops] = words(settings);
  d.setUint32(ADDRESS - APP_BASE + 4, cut); d.setUint32(ADDRESS - APP_BASE + 8, pops);
  return out;
}

/** The flash page that holds the live-settings code. */
export const CODE = [0x1e1800, 0x800];

/** True when two app images are the same build: equal everywhere but the settings words and the checksum words. */
export function sameBuild(a, b) {
  if (a.length !== APP_SIZE || b.length !== APP_SIZE) return false;
  const at = ADDRESS - APP_BASE;
  const skip = i => (i >= at + 4 && i < at + SIZE) || i === 0x3fffa || i === 0x3fffb || i === APP_SIZE - 6 || i === APP_SIZE - 5;
  for (let i = 0; i < APP_SIZE; i++) if (a[i] !== b[i] && !skip(i)) return false;
  return true;
}

async function live(tp, index, word) {
  const r = await tp.request([0x23, LIVE, index, word >>> 24, word >>> 16 & 255, word >>> 8 & 255, word & 255], {timeout: 1000});
  if (!r || r.length !== 10 || r[1] !== LIVE) throw new UdsError('no answer to the live settings request');
  const d = view(r);
  return [d.getUint32(2), d.getUint32(6)];
}

/** The settings the ECM is running now. Needs the level 41 unlock. */
export const readLive = async tp => fromWords(...await live(tp, 2, 0));

/** Makes the ECM run and keep `settings`; throws when it does not hold them. */
export async function sendLive(tp, settings) {
  const [cut, pops] = words(settings);
  await live(tp, 0, cut);
  const now = await live(tp, 1, pops);
  if (now[0] !== cut || now[1] !== pops) throw new UdsError('the ECM did not take the settings');
}
