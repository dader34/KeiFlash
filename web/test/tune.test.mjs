// Holds the Tune settings to the word layout of tl-ecu's annex_tune.py and to the -15 degree floor.
import * as tune from '../keiflash/js/tune.js';
import {APP_BASE, APP_SIZE} from '../keiflash/js/rk.js';

let fail = 0;
const check = (what, ok, got = '') => { console.log((ok ? 'ok    ' : 'FAIL  ') + what + (ok ? '' : '  -- ' + got)); if (!ok) fail++; };
const hex = w => w.map(x => x.toString(16).padStart(8, '0')).join(' ');
const same = (a, b) => Object.keys(tune.DEFAULTS).every(k => a[k] === b[k]);

check('default words match the Python builder', hex(tune.words(tune.DEFAULTS)) === 'a2108cb5 0abfc079', hex(tune.words(tune.DEFAULTS)));
check('default words read back', same(tune.fromWords(...tune.words(tune.DEFAULTS)), tune.DEFAULTS));
const other = {popsMode: 'always', popsDeg: -7.5, popsFrom: 1500, popsTo: 4500, popsCols: 1, cutMode: 'off', pedalPct: 20, pedalPct12: 100, windowMs: 250, retardDeg: 12.5, igniterDeg: -15, limitDeg: -12, limiterOff: false};
check('other settings read back', same(tune.fromWords(...tune.words(other)), other), JSON.stringify(tune.fromWords(...tune.words(other))));
let odd = 0;
for (let p = 0; p <= 100; p++) if (tune.fromWords(...tune.words({...tune.DEFAULTS, pedalPct: p, pedalPct12: 100 - p})).pedalPct !== p) odd++;
check('every pedal percentage reads back', odd === 0, odd);
const wild = tune.fromWords(...tune.words({...tune.DEFAULTS, popsDeg: -40, igniterDeg: -99, limitDeg: -16, retardDeg: 90, windowMs: 5000, popsFrom: 5000, popsTo: 1000, cutMode: 'loud'}));
check('nothing later than -15 deg', wild.popsDeg === -15 && wild.igniterDeg === -15 && wild.limitDeg === -15, JSON.stringify(wild));
check('retard, window, rpm order and mode held in range', wild.retardDeg === 20 && wild.windowMs === 300 && wild.popsFrom === 5000 && wild.popsTo === 5000 && wild.cutMode === 'off', JSON.stringify(wild));
const max = tune.fromWords(0xffffffff, 0xffffffff);
check('words with every bit set still read inside the ranges', max.popsDeg === -15 && max.igniterDeg === -15 && max.limitDeg === -15 && max.retardDeg === 20 && max.windowMs === 300 && max.cutMode === 'off');

const img = new Uint8Array(APP_SIZE).fill(0xff), at = tune.ADDRESS - APP_BASE;
check('an image without the block is not adjustable', tune.read(img) === null);
img.set([0x4b, 0x46, 0x54, 0x32, 0, 0, 0, 0, 0, 0, 0, 0], at);
const out = tune.write(img, other);
check('write changes only the two words', out.every((x, i) => x === img[i] || (i >= at + 4 && i < at + 12)) && same(tune.read(out), other));

// a fake ECM that keeps the two words
const ecm = [0, 0];
const tp = {request: async q => { if (q[2] < 2) ecm[q[2]] = (q[3] << 24 | q[4] << 16 | q[5] << 8 | q[6]) >>> 0;
  return Uint8Array.from([0x63, 0x4c, ...ecm.flatMap(w => [w >>> 24, w >>> 16 & 255, w >>> 8 & 255, w & 255])]); }};
await tune.sendLive(tp, other);
check('live send, then live read', same(await tune.readLive(tp), other));
let threw = false;
try { await tune.sendLive({request: async () => Uint8Array.from([0x63, 0x4c, 0, 0, 0, 0, 0, 0, 0, 0])}, other); } catch (e) { threw = true; }
check('an ECM that does not hold the settings is an error', threw);
{
  const on = tune.words({...tune.DEFAULTS, limiterOff: false}), off = tune.words({...tune.DEFAULTS, limiterOff: true});
  check('speed limiter: one bit of the pops word', on[0] === off[0] && (on[1] ^ off[1]) >>> 0 === 1 << 27
    && tune.fromWords(...off).limiterOff === true && tune.fromWords(...on).limiterOff === false);
}
console.log(fail ? `${fail} failed` : 'all passed');
process.exit(fail ? 1 : 0);
