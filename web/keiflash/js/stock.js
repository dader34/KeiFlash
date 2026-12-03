/**
 * @file Honda's stock rewrite files, from the keiflash-stock dataset (packs/v2).
 * Each family is one solid .xz of its files with the firmware decoded; a file
 * is streamed out of its pack, re-scrambled and checked against its SHA-256.
 * catalog.json.gz is Honda's rewrite catalogue: model, year, engine, what fixes what.
 */
import {encode} from './rwdfmt.js';

const HF = 'https://huggingface.co/datasets/scrindle/keiflash-stock/resolve/main/packs/v2/';
/** Where the packs are; `?stock=<url>` on the page overrides it for testing. */
export const BASE = new URLSearchParams(location.search).get('stock') || HF;
const CACHE = 'keiflash-stock-v2';

/** A response from the browser's cache, or fetched and kept there. */
async function fetchCached(url) {
  const c = typeof caches !== 'undefined' ? await caches.open(CACHE).catch(() => null) : null;
  const hit = c && await c.match(url);
  if (hit) return hit;
  const r = await fetch(url);
  if (!r.ok) throw new Error(`${url.split('/').pop()}: HTTP ${r.status}`);
  if (c) await c.put(url, r.clone()).catch(() => {});
  return r;
}

async function gzJson(url) {
  const r = await fetchCached(url);
  return JSON.parse(await new Response(r.body.pipeThrough(new DecompressionStream('gzip'))).text());
}

let index = null, catalog = null;

/** {families: [{family, pack, bytes, files: [{file, fmt, scheme, at, len, sha256, versions, ecu, segs}]}]}. */
export async function loadIndex() {
  if (!index) {
    index = await gzJson(BASE + 'index.json.gz');
    index.byVersion = new Map();
    for (const fam of index.families)
      for (const f of fam.files) {
        const v = f.versions[f.versions.length - 1];
        if (v && !index.byVersion.has(v)) index.byVersion.set(v, [fam, f]);
      }
  }
  return index;
}

/** Honda's catalogue as objects: {id, year, model, engine, trans, emission, systems, fixes, file, updates}. */
export async function loadCatalog() {
  if (!catalog) {
    const c = await gzJson(BASE + 'catalog.json.gz');
    catalog = c.programs.map(p => Object.fromEntries(c.columns.map((k, i) => [k, p[i]])));
  }
  return catalog;
}

let xzReady = null;
function loadXz() {
  if (globalThis.xzwasm) return Promise.resolve();
  return xzReady ||= new Promise((res, rej) => {
    const s = document.createElement('script');
    s.src = 'vendor/xzwasm.min.js';
    s.onload = res;
    s.onerror = () => rej(new Error('the xz decoder did not load'));
    document.head.appendChild(s);
  });
}

/** One decoded file out of its family's pack; only that file is kept in memory. */
async function extract(fam, entry, onProgress) {
  await loadXz();
  const r = await fetchCached(BASE + fam.pack);
  const rd = new globalThis.xzwasm.XzReadableStream(r.body).getReader();
  const out = new Uint8Array(entry.len), end = entry.at + entry.len;
  let pos = 0;
  while (pos < end) {
    const {done, value} = await rd.read();
    if (done) break;
    const a = Math.max(pos, entry.at), b = Math.min(pos + value.length, end);
    if (b > a) out.set(value.subarray(a - pos, b - pos), a - entry.at);   // copy now: the decoder reuses its buffer
    pos += value.length;
    onProgress?.(Math.min(1, pos / end));
  }
  rd.cancel().catch(() => {});
  if (pos < end) throw new Error(`${fam.pack} ended early`);
  return out;
}

/** The original rewrite file, checked against its SHA-256. */
export async function rebuild(fam, entry, onProgress) {
  const rwd = encode(await extract(fam, entry, onProgress), entry.scheme);
  const sha = Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256', rwd)), b => b.toString(16).padStart(2, '0')).join('');
  if (sha !== entry.sha256) throw new Error(`${entry.file} did not rebuild to its original bytes; not used`);
  return rwd;
}
