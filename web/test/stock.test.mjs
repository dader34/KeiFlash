// Holds the browser's rewrite-file code to the stock packs: every sampled decoded file re-scrambles to its original SHA-256.
// STOCK_OUT = folder with index.json.gz, STOCK_DEC = folder of decoded files (the pack builder's dec/).
import {readFileSync} from 'node:fs';
import {gunzipSync} from 'node:zlib';
import {createHash} from 'node:crypto';
import {encode, parse} from '../keiflash/js/rwdfmt.js';

const OUT = process.env.STOCK_OUT, DEC = process.env.STOCK_DEC;
if (!OUT || !DEC) { console.log('skipped: set STOCK_OUT and STOCK_DEC'); process.exit(0); }
const index = JSON.parse(gunzipSync(readFileSync(OUT + '/index.json.gz')));
const all = index.families.flatMap(f => f.files);
const byFmt = {};
for (const f of all) (byFmt[f.fmt] ||= []).push(f);
let ok = 0, bad = 0;
for (const [fmt, files] of Object.entries(byFmt)) {
  const step = Math.max(1, Math.floor(files.length / 150));
  let n = 0, fails = [];
  for (let i = 0; i < files.length; i += step) {
    const f = files[i];
    const src = [f.file + '.gz', f.file + '.GZ', f.file].find(n => { try { readFileSync(DEC + '/' + n, {flag: 'r'}); return true; } catch { return false; } });
    const dec = new Uint8Array(readFileSync(DEC + '/' + src));
    const sha = createHash('sha256').update(encode(dec, f.scheme)).digest('hex');
    if (sha === f.sha256) ok++; else { bad++; fails.push(f.file); }
    n++;
  }
  console.log(`${fails.length ? 'FAIL' : 'ok  '}  ${fmt}: ${n} sampled of ${files.length}${fails.length ? ' -- ' + fails.slice(0, 3).join(', ') : ''}`);
}
console.log(bad ? `${bad} failed` : `all passed (${ok} files)`);
process.exit(bad ? 1 : 0);
