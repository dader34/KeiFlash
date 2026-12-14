/**
 * @file Every Honda rewrite-file format the stock set holds: 0x5A (engines and
 * most modules), 0x58 (transmissions), 0x59 (MICU) and the older 0x30/0x31
 * text format. parse() finds the firmware regions; the headers and framing
 * around them are never scrambled, so it works on a decoded file too.
 */

const OPS = {
  '^': (a, k) => a ^ k, '+': (a, k) => (a + k) & 255, '-': (a, k) => (a - k) & 255,
  'r': (a, k) => (k - a) & 255, '*': (a, k) => (a * k) & 255,
};

/** The decode table for a scheme ([ops, key order]) and the file's three keys. */
export function table([ops, order], keys) {
  const k = order.map(i => keys[i]), t = new Uint8Array(256);
  for (let e = 0; e < 256; e++) t[e] = OPS[ops[2]](OPS[ops[1]](OPS[ops[0]](e, k[0]), k[1]), k[2]);
  return t;
}

export function invert(t) {
  const e = new Uint8Array(256);
  for (let i = 0; i < 256; i++) e[t[i]] = i;
  return e;
}

const u32 = (d, i) => (d[i] << 24 | d[i + 1] << 16 | d[i + 2] << 8 | d[i + 3]) >>> 0;

function groups(d, i, n) {
  const gs = [];
  for (let g = 0; g < n; g++) {
    const c = d[i++], items = [];
    for (let k = 0; k < c; k++) { const l = d[i]; items.push(d.subarray(i + 1, i + 1 + l)); i += 1 + l; }
    gs.push(items);
  }
  return [gs, i];
}

function segments(d, i) {
  const regions = [], segs = [];
  while (i + 8 <= d.length - 4) {
    const s = u32(d, i), z = u32(d, i + 4);
    if (!z || i + 8 + z > d.length - 4) break;
    regions.push([i + 8, z]); segs.push([s, z]); i += 8 + z;
  }
  return [regions, segs, i];
}

const CRLF = (d, i) => { for (let j = i; j < d.length - 1; j++) if (d[j] === 13 && d[j + 1] === 10) return j; return -1; };
const text = b => String.fromCharCode(...b);

function textHeader(d) {
  let i = CRLF(d, 0) + 2;
  const g = {};
  for (;;) {
    const j = CRLF(d, i), sent = j >= 0 ? d.subarray(i, j) : new Uint8Array();
    if (sent.length !== 1 || sent[0] < 0x20 || sent[0] > 0x7e || /[A-Za-z0-9]/.test(String.fromCharCode(sent[0]))) break;
    i = j + 2;
    const vals = [];
    for (;;) {
      const k = CRLF(d, i), v = d.subarray(i, k);
      i = k + 2;
      if (v.length === 1 && v[0] === sent[0]) break;
      vals.push(v);
    }
    g[String.fromCharCode(sent[0])] = vals;
  }
  return [g, i];
}

/** {fmt, keys, versions, ecu, regions: [[offset, length]], segs: [[start, size]]}; throws when it does not add up. */
export function parse(d) {
  let fmt, keys, versions, ecu, regions, segs, end;
  if (d[1] === 13 && d[2] === 10 && d[0] === 0x5a) {
    const [gs, i] = groups(d, 3, 6);
    [regions, segs, end] = segments(d, i);
    fmt = '5a'; keys = gs[5][0]; versions = gs[3]; ecu = gs[2][0]?.[0];
  } else if (d[1] === 13 && d[2] === 10 && (d[0] === 0x58 || d[0] === 0x59)) {
    let gs, ok = false;
    for (const [n, flag] of [[8, 1], [6, 0], [6, 1], [7, 0], [7, 1]]) {
      try {
        let i;
        [gs, i] = groups(d, 3, n);
        [regions, segs, end] = segments(d, i + flag);
        if (segs.length && end === d.length - 4) { ok = true; break; }
      } catch (e) { /* try the next layout */ }
    }
    if (!ok) throw new Error('unknown 0x' + d[0].toString(16) + ' layout');
    fmt = d[0].toString(16); keys = gs[gs.length - 1][0]; versions = gs[3]; ecu = gs[2][0]?.[0];
  } else if ((d[0] === 0x31 || d[0] === 0x30) && d[1] === 13 && d[2] === 10) {
    const [g, at] = textHeader(d);
    keys = g['&'] ? Uint8Array.from(text(g['&'][0]).match(/../g), h => parseInt(h, 16)) : null;
    const rec = g['%'] ? parseInt(text(g['%'][0]), 16) : 0;
    if (!rec) throw new Error('no record size');
    regions = [];
    let i = at;
    while (i + 2 + rec <= d.length - 4) { regions.push([i + 2, rec]); i += 2 + rec; }
    end = i; segs = [[0, regions.length * rec]];
    fmt = 'text'; versions = g['/'] || []; ecu = g['?'] ? parseInt(text(g['?'][0]), 16) : null;
  } else throw new Error('not a rewrite file this app reads');
  if (end !== d.length - 4 || !keys || keys.length !== 3 || !regions.length) throw new Error('the file layout does not add up');
  return {fmt, keys: Array.from(keys), versions: versions.map(v => text(v).replace(/\0+$/, '')).filter(Boolean), ecu, regions, segs};
}

/** Re-scrambles a decoded file into the original. */
export function encode(decoded, scheme) {
  const info = parse(decoded), enc = invert(table(scheme, info.keys)), out = decoded.slice();
  for (const [o, n] of info.regions) for (let i = o; i < o + n; i++) out[i] = enc[decoded[i]];
  return out;
}
