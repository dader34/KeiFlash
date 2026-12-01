// Holds the browser protocol code to KeiFlash's known answers and decoded images.
import {readFileSync, readdirSync} from 'node:fs';
import {createHash} from 'node:crypto';
import {key41, key01, loadImage, checksumOk, keysFor, formatDid} from '../keiflash/js/rk.js';

let fail = 0;
const check = (what, ok, got = '') => { console.log((ok ? 'ok    ' : 'FAIL  ') + what + (ok ? '' : '  -- ' + got)); if (!ok) fail++; };

check('key41(0x12345678) = F2F142F5', key41(0x12345678) === 0xf2f142f5, key41(0x12345678).toString(16));
check('key41 bench seed 60636595 = B21ECF28', key41(0x60636595) === 0xb21ecf28, key41(0x60636595).toString(16));
check('key01 is 16-bit', key01(0xffff, [0x1234, 0xaa55, 0x1111]) <= 0xffff);
check('formatDid length-prefixed VIN', formatDid(Uint8Array.from([17, ...Buffer.from('19UUA9F56DA001211'), 0, 0])) === '19UUA9F56DA001211');

const DATA = (process.env.TL_ECU_DATA || new URL('../../../tl-ecu/data/', import.meta.url).pathname).replace(/\/?$/, '/');
const rwds = readdirSync(DATA).filter(f => /^37805-RK2-.*\.rwd\.gz$/i.test(f));
for (const f of rwds) {
  const bin = f.replace(/\.rwd\.gz$/i, '.bin');
  let want;
  try { want = readFileSync(DATA + bin); } catch { continue; }
  const img = await loadImage(f, readFileSync(DATA + f));
  const same = Buffer.compare(Buffer.from(img.plain), want) === 0;
  check(`${f}: decodes to ${bin}, checksum ${checksumOk(img.plain) ? 'ok' : 'bad'}, no problems, installs ${img.installs}`,
    same && img.problems.length === 0, same ? img.problems.join('; ') : 'image differs');
}
const a960 = readFileSync(DATA + '37805-RK2-A960-M5.bin');
const img = await loadImage('a960.bin', a960);
check('bare A960 bin: version read from the image', img.installs === '37805-RK2-A960', img.installs);
check('bare A960 bin: applies to an A950 ECM (same family)', !!keysFor(img, '37805-RK2-A950'));
check('bare A960 bin: refused for RK1', !keysFor(img, '37805-RK1-A100'));
const rwdImg = await loadImage('a960.rwd.gz', readFileSync(DATA + '37805-RK2-A960-M5.RWD.gz'));
check('bare bin payload equals the RWD payload (same scramble keys)', Buffer.compare(Buffer.from(img.payload), Buffer.from(rwdImg.payload)) === 0);
const bad = a960.slice(); bad[0x100000] ^= 1;
const fixed = await loadImage('bad.bin', bad);
check('a tuned bin gets its checksum words rebalanced', fixed.problems.length === 0 && fixed.notes.some(n => n.includes('checksum')), fixed.notes.join('; '));
console.log(fail ? `${fail} failed` : 'all passed');
process.exit(fail ? 1 : 0);
