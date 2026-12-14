// Holds the fast flasher client to its wire format: packed pages decode to themselves, plans cover exactly the changed blocks.
import * as fast from '../keiflash/js/fast.js';
import {APP_BASE, APP_SIZE, fixBoth} from '../keiflash/js/rk.js';

let fail = 0;
const check = (what, ok, got = '') => { console.log((ok ? 'ok    ' : 'FAIL  ') + what + (ok ? '' : '  -- ' + got)); if (!ok) fail++; };

// an image with repeating, random and blank areas
let seed = 7;
const rnd = () => (seed = Math.imul(seed, 1103515245) + 12345 >>> 0) >>> 24;
const base = new Uint8Array(APP_SIZE).fill(0xff);
for (let i = 0; i < 0x30000; i++) base[i] = i % 97 < 60 ? i * 7 & 255 : rnd();
for (let i = 0x1c0000; i < 0x1c4000; i++) base[i] = rnd();
for (let i = 0x1c4000; i < 0x1c8000; i++) base[i] = base[i - 0x3000];
const cur = fixBoth(base).image, tgt0 = cur.slice();
tgt0[0x1c0010] ^= 0x55;
const tgt = fixBoth(tgt0).image;

const p = fast.plan(tgt, cur);
check('one changed byte: its block and the checksum block', JSON.stringify(p.erase) === JSON.stringify([[0x1e0000, 0x200000]]) && p.blocks === 1, JSON.stringify(p.erase));
check('blank pages are not sent', p.pages === 17, p.pages);
check('same image: nothing to do', fast.plan(cur, cur).erase.length === 0);
const full = fast.plan(tgt, null);
check('unknown ECM contents: every block', full.blocks === 16 && full.erase.length === 1 && full.erase[0][0] === 0x20000 && full.erase[0][1] === 0x200000);

const pk = new fast.Packer(tgt);
let bad = 0, sent = 0, pages = 0;
for (const [addr, count] of full.write)
  for (let i = 0; i < count; i++) {
    const a = addr + fast.PAGE * i, body = pk.pack(a), page = tgt.subarray(a - APP_BASE, a - APP_BASE + fast.PAGE);
    const back = body.length === fast.PAGE ? body : fast.unpack(body, tgt, a - APP_BASE);
    if (!back || back.some((x, k) => x !== page[k])) bad++;
    sent += body.length; pages++;
  }
check('every page unpacks to itself', bad === 0, bad);
check('packing shrinks the image', sent < pages * fast.PAGE * 0.8, `${sent} of ${pages * fast.PAGE}`);
check('a copied area packs against the flash below it', pk.pack(0x1c4000 + APP_BASE).length < 200, pk.pack(0x1c4000 + APP_BASE).length);

check('packed read decodes', fast.decode([2, 65, 66, 67, 0x80 | 1, 3, 0xc0, 0, 2]).join() === [65, 66, 67, 65, 66, 67, 65, 67, 65, 67].join());
let threw = false;
try { fast.decode([0x80, 5]); } catch (e) { threw = true; }
check('a match before the start is an error', threw);

// a fake kernel: checks the request order and unpacks each page
const flash = cur.slice(), seen = [];
let dl = null, n = 0;
const tp = {
  send: async q => { seen.push('trigger'); tp.queue = [Uint8Array.from([0x50, 0x02])]; },
  receive: async () => tp.queue?.shift() || null,
  must: async q => {
    const sid = q[0];
    if (sid === 0x31 && q[3] === 0 && q.length === 4) { const e = new Error('7F 31 72'); e.nrc = 0x72; seen.push('arm'); throw e; }
    if (sid === 0x31 && q[3] === 0) { const lo = q[4] << 16 | q[5] << 8 | q[6], hi = q[7] << 16 | q[8] << 8 | q[9]; flash.fill(0xff, lo - APP_BASE, hi - APP_BASE); seen.push('erase'); }
    if (sid === 0x34) { dl = q[4] << 16 | q[5] << 8 | q[6]; n = 0; return Uint8Array.from([0x74, 0x20, 0x08, 0x02]); }
    if (sid === 0x36) {
      const body = q.subarray(2), at = dl - APP_BASE + fast.PAGE * n++;
      flash.set(body.length === fast.PAGE ? body : fast.unpack(body, flash, at), at);
      return Uint8Array.from([0x76, q[1]]);
    }
    if (sid === 0x31 && q[3] === 1) seen.push('verify');
    return Uint8Array.from([sid + 0x40, q[1], q[2]]);
  },
};
const done = await fast.write(tp, tgt, cur, {});
check('fast write: flash ends up as the target', flash.every((x, i) => x === tgt[i]) && done.pages === 17);
check('order: trigger, arm, erase, verify', seen.join() === 'trigger,arm,erase,verify', seen.join());
check('same image: no trigger', await fast.write({send: async () => { throw new Error('sent'); }}, cur, cur, {}) === null);
// block sums: what the ECM reports for each erase block
const BL = [[0x20000, 0x30000], [0x30000, 0x40000], [0x40000, 0x60000], [0x60000, 0x80000], ...Array.from({length: 12}, (_, i) => [0x80000 + 0x20000 * i, 0xa0000 + 0x20000 * i])];
const sumsOf = img => BL.map(([lo, hi]) => fast.blockSum(img.subarray(lo - APP_BASE, hi - APP_BASE)));
check('block sum matches the ECM code', fast.blockSum(Uint8Array.from({length: 1024}, (_, i) => i & 255)) === '7F808100A5A66B80');
const ps = fast.plan(tgt, null, sumsOf(cur));
check('sums: the same plan as comparing the bytes', JSON.stringify(ps.erase) === JSON.stringify(p.erase) && ps.pages === p.pages && ps.blocks === 1);
check('sums: same image, nothing to do', fast.plan(cur, null, sumsOf(cur)).blocks === 0);
{
  const car = cur.slice(); car.fill(0xff, 0x80000 - APP_BASE, 0xa0000 - APP_BASE);
  const t2 = tgt.slice(); t2[0x80010 - APP_BASE] = 0x12;
  const pb = fast.plan(fixBoth(t2).image, null, sumsOf(car));
  check('sums: a blank block is written without an erase', pb.blocks === 2 && pb.erased === 1 && JSON.stringify(pb.erase) === JSON.stringify([[0x1e0000, 0x200000]]) && pb.write.some(w => w[0] === 0x80000), JSON.stringify(pb));
  const only = car.slice(); only.fill(0xff);
  check('sums: never a write without an erase', (pe => pe.blocks > 0 && pe.erased === pe.blocks)(fast.plan(tgt, null, sumsOf(only))));
}
{
  const ecm = {must: async q => { const [a, b] = [q[2] << 16, q[3] << 16], s = fast.blockSum(cur.subarray(a - APP_BASE, b - APP_BASE));
    return Uint8Array.from([0x63, 0x4b, ...s.match(/../g).map(x => parseInt(x, 16))]); }};
  check('sums read from the ECM', JSON.stringify(await fast.sums(ecm)) === JSON.stringify(sumsOf(cur)));
  check('an ECM without block sums: null', await fast.sums({must: async () => { const e = new Error('7F 23 31'); e.nrc = 0x31; throw e; }}) === null);
}
console.log(fail ? `${fail} failed` : 'all passed');
process.exit(fail ? 1 : 0);
