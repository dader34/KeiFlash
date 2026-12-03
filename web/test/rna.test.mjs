// Holds the Civic 1.8 (RNA) path to KeiFlash's rules: rewrite file and bare image both flashable at 0x8000+0xF8000.
import {readFileSync, existsSync} from 'node:fs';
import {loadImage, keysFor, family} from '../keiflash/js/rk.js';

const rwd = process.env.KEIFLASH_RNA_RWD, bin = process.env.KEIFLASH_RNA_BIN;
let fail = 0;
const check = (what, ok, got = '') => { console.log((ok ? 'ok    ' : 'FAIL  ') + what + (ok ? '' : '  -- ' + got)); if (!ok) fail++; };
check('RNA family reads and flashes', family('37805-RNA-A680').flash && family('37805-RNA-A680').readEnd === 0x100000);
check('RK1 reads with its proven key but does not flash', !family('37805-RK1-A100').flash && family('37805-RK1-A100').level41?.alg === 0x0d);
check('R70 reads with key set 0x19, no flashing', !family('37805-R70-A830').flash && family('37805-R70-A830').level41?.alg === 0x19 && family('37805-R70-A830').readEnd === 0x200000);
check('an ECM with no proven key stays identify-only', !family('37805-5J6-A010').flash && !family('37805-5J6-A010').level41);
if (rwd && existsSync(rwd)) {
  const img = await loadImage(rwd, readFileSync(rwd));
  check(`rewrite file: 0x${img.start.toString(16)}+0x${img.size.toString(16)}, ECU 0x${img.ecu.toString(16)}, no problems`,
    img.start === 0x8000 && img.size === 0xf8000 && img.ecu === 0x11 && !img.problems.length, img.problems.join('; '));
  check('rewrite file: A640 key set 0090 8304 3584', JSON.stringify(keysFor(img, '37805-RNA-A640')) === JSON.stringify([0x90, 0x8304, 0x3584]));
  check('rewrite file: installs ' + img.installs, /^37805-RNA-/.test(img.installs));
}
if (bin && existsSync(bin)) {
  const b = await loadImage(bin, readFileSync(bin));
  check(`bare image ${b.installs}: no problems, applies to A680`, !b.problems.length && !!keysFor(b, '37805-RNA-A680'), b.problems.join('; '));
}
console.log(fail ? `${fail} failed` : 'all passed');
process.exit(fail ? 1 : 0);
