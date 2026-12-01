/**
 * @file Live values: Honda's data list (22 26xx, about forty values a
 * request) where the ECM answers it, standard OBD values (mode 01) and
 * misfire counts (mode 06) otherwise. Read-only, default session.
 * Ported from KeiFlash's RkDataList and RkObd.
 */
const STOICH = 14.7;
const BLOCK = 54, FLAGS = 6;
export const FAST = [0x2610, 0x2611, 0x2612];

const trim = x => (x - 128) * 100 / 128;

/** Data-list fields: [id, offset, size, key, label, unit, decimals, scale, blank]. */
export const FIELDS = [
  [0x2610, 0, 2, 'rpm', 'Engine speed', 'rpm', 0, x => x / 4],
  [0x2610, 12, 1, 'speed_kmh', 'Road speed', 'km/h', 0, x => x],
  [0x2610, 2, 1, 'throttle_pct', 'Throttle', '%', 1, x => x * 100 / 255],
  [0x2610, 3, 1, 'rel_throttle_pct', 'Throttle, relative', '%', 1, x => x * 100 / 255],
  [0x2610, 13, 1, 'load_pct', 'Load', '%', 0, x => x * 100 / 255],
  [0x2610, 33, 2, 'abs_load_pct', 'Absolute load', '%', 0, x => x * 100 / 255],
  [0x2610, 15, 1, 'timing_deg', 'Spark advance', '°', 1, x => x / 2 - 64],
  [0x2610, 28, 2, 'maf_gs', 'Air flow', 'g/s', 2, x => x / 100],
  [0x2610, 9, 1, 'map_kpa', 'Manifold pressure', 'kPa', 0, x => x],
  [0x2610, 11, 1, 'baro_kpa', 'Barometric pressure', 'kPa', 0, x => x],
  [0x2610, 5, 1, 'coolant_c', 'Coolant', '°C', 0, x => x - 40],
  [0x2610, 7, 1, 'intake_c', 'Intake air', '°C', 0, x => x - 40],
  [0x2610, 16, 1, 'battery_v', 'Battery', 'V', 1, x => x / 10],
  [0x2610, 18, 2, 'inj1_raw', 'Injection duration 1 (raw)', '', 0, x => x],
  [0x2612, 23, 2, 'inj2_raw', 'Injection duration 2 (raw)', '', 0, x => x],
  [0x2611, 14, 2, 'afr1', 'Air-fuel ratio, bank 1', ':1', 2, x => x / 32768 * STOICH],
  [0x2611, 26, 2, 'afr2', 'Air-fuel ratio, bank 2', ':1', 2, x => x / 32768 * STOICH],
  [0x2611, 18, 2, 'afr_target', 'Air-fuel ratio, target', ':1', 2, x => x / 32768 * STOICH, 0],
  [0x2611, 16, 1, 'stft1_pct', 'Short-term trim, bank 1', '%', 1, trim, 0],
  [0x2611, 28, 1, 'stft2_pct', 'Short-term trim, bank 2', '%', 1, trim, 0],
  [0x2611, 17, 1, 'ltft1_pct', 'Long-term trim, bank 1', '%', 1, trim, 0],
  [0x2611, 29, 1, 'ltft2_pct', 'Long-term trim, bank 2', '%', 1, trim, 0],
  [0x2611, 20, 1, 'fuel_status1', 'Fuel loop status, bank 1', '', 0, x => x],
  [0x2611, 32, 1, 'fuel_status2', 'Fuel loop status, bank 2', '', 0, x => x],
  [0x2610, 8, 1, 'map_sensor_v', 'Manifold sensor', 'V', 2, x => x * 5 / 255],
  [0x2610, 4, 1, 'coolant_sensor_v', 'Coolant sensor', 'V', 2, x => x * 5 / 255],
  [0x2610, 6, 1, 'intake_sensor_v', 'Intake air sensor', 'V', 2, x => x * 5 / 255],
].map(([id, offset, size, key, label, unit, dp, scale, blank]) => ({id, offset, size, key, label, unit, dp, scale, blank}));

const u16 = d => d[0] << 8 | d[1];

/** Standard values: [pid, key, label, unit, decimals, decode, slow], or a mode 06 misfire count. */
export const OBD = [
  [0x0c, 'rpm', 'Engine speed', 'rpm', 0, d => u16(d) / 4],
  [0x0d, 'speed_kmh', 'Road speed', 'km/h', 0, d => d[0]],
  [0x49, 'pedal_pct', 'Pedal', '%', 0, d => d[0] * 100 / 255],
  [0x11, 'throttle_pct', 'Throttle', '%', 0, d => d[0] * 100 / 255],
  [0x4c, 'throttle_cmd_pct', 'Throttle commanded', '%', 0, d => d[0] * 100 / 255],
  [0x04, 'load_pct', 'Load', '%', 0, d => d[0] * 100 / 255],
  [0x43, 'abs_load_pct', 'Absolute load', '%', 0, d => u16(d) * 100 / 255],
  [0x0e, 'timing_deg', 'Spark advance', '°', 1, d => d[0] / 2 - 64],
  [0x10, 'maf_gs', 'Air flow', 'g/s', 2, d => u16(d) / 100],
  [0x0b, 'map_kpa', 'Manifold pressure', 'kPa', 0, d => d[0]],
  [0x34, 'afr1', 'Air-fuel ratio, bank 1', ':1', 2, d => u16(d) / 32768 * STOICH],
  [0x38, 'afr2', 'Air-fuel ratio, bank 2', ':1', 2, d => u16(d) / 32768 * STOICH],
  [0x44, 'afr_target', 'Air-fuel ratio, target', ':1', 2, d => u16(d) / 32768 * STOICH],
  [0x06, 'stft1_pct', 'Short-term trim, bank 1', '%', 1, d => d[0] * 100 / 128 - 100],
  [0x08, 'stft2_pct', 'Short-term trim, bank 2', '%', 1, d => d[0] * 100 / 128 - 100],
  [0x07, 'ltft1_pct', 'Long-term trim, bank 1', '%', 1, d => d[0] * 100 / 128 - 100, true],
  [0x09, 'ltft2_pct', 'Long-term trim, bank 2', '%', 1, d => d[0] * 100 / 128 - 100, true],
  [0x15, 'o2_rear1_v', 'Rear oxygen sensor, bank 1', 'V', 2, d => d[0] / 200, true],
  [0x19, 'o2_rear2_v', 'Rear oxygen sensor, bank 2', 'V', 2, d => d[0] / 200, true],
  [0x05, 'coolant_c', 'Coolant', '°C', 0, d => d[0] - 40, true],
  [0x0f, 'intake_c', 'Intake air', '°C', 0, d => d[0] - 40, true],
  [0x3c, 'cat1_c', 'Catalyst, bank 1', '°C', 0, d => u16(d) / 10 - 40, true],
  [0x3d, 'cat2_c', 'Catalyst, bank 2', '°C', 0, d => u16(d) / 10 - 40, true],
  [0x33, 'baro_kpa', 'Barometric pressure', 'kPa', 0, d => d[0], true],
  [0x2c, 'egr_cmd_pct', 'EGR commanded', '%', 0, d => d[0] * 100 / 255, true],
  [0x2e, 'purge_pct', 'Purge commanded', '%', 0, d => d[0] * 100 / 255, true],
  [0x2f, 'fuel_level_pct', 'Fuel level', '%', 0, d => d[0] * 100 / 255, true],
  [0x42, 'battery_v', 'Battery', 'V', 1, d => u16(d) / 1000, true],
  [0x1f, 'run_s', 'Run time', 's', 0, d => u16(d), true],
].map(([pid, key, label, unit, dp, decode, slow]) => ({pid, key, label, unit, dp, decode, slow: !!slow}))
  .concat([1, 2, 3, 4, 5, 6].map(n => ({key: 'misfire' + n, label: `Misfires, cylinder ${n}`, unit: '', dp: 0, slow: true, monitor: 0xa1 + n, test: 0x0c})));

/** One request; the reply, or null on silence or refusal. */
async function ask(tp, req, timeout) {
  try { return await tp.request(req, {timeout, pending: 2000}); } catch (e) { return null; }
}

/** The data-list blocks by identifier, or null when the ECM does not answer the data list. */
export async function readBlocks(tp, timeout = 300) {
  const r = await ask(tp, [0x22, ...FAST.flatMap(id => [id >> 8, id & 255])], timeout);
  const each = 2 + BLOCK;
  if (!r || r.length !== 1 + each * FAST.length) return null;
  const out = {};
  for (let i = 0; i < FAST.length; i++) {
    const at = 1 + each * i;
    if ((r[at] << 8 | r[at + 1]) !== FAST[i]) return null;
    out[FAST[i]] = r.slice(at + 2, at + each);
  }
  return out;
}

/** The values in a set of blocks; fields with nothing to report are left out. */
export function decodeBlocks(blocks) {
  const v = {};
  for (const f of FIELDS) {
    const b = blocks[f.id];
    if (!b) continue;
    let raw = 0;
    for (let i = 0; i < f.size; i++) raw = raw * 256 + b[FLAGS + f.offset + i];
    if (raw !== f.blank) v[f.key] = f.scale(raw);
  }
  return v;
}

/** One standard value, or null when the ECM does not answer it. */
export async function readObd(tp, o, timeout = 120) {
  if (o.monitor) {
    const r = await ask(tp, [0x06, o.monitor], Math.max(timeout, 300));
    if (!r) return null;
    for (let at = 1; at + 9 <= r.length; at += 9)
      if (r[at] === o.monitor && r[at + 1] === o.test) return r[at + 3] << 8 | r[at + 4];
    return null;
  }
  const r = await ask(tp, [0x01, o.pid], timeout);
  if (!r || r.length < 3 || r[1] !== o.pid) return null;
  try { const x = o.decode(r.slice(2)); return Number.isFinite(x) ? x : null; } catch (e) { return null; }
}

/**
 * Reads until `stop()`: the data list every round (TL 3.7 only), standard values
 * beside it one round in ten. `onStart(columns, source)` once, `onRound(seconds, latest)` each round.
 */
export async function liveLoop(tp, {dataList, stop, onStart, onRound, log}) {
  const blocks = dataList ? await readBlocks(tp) : null;
  const fromList = new Set(blocks ? FIELDS.map(f => f.key) : []);
  const have = [];
  for (const o of OBD) {
    if (stop()) return;
    if (fromList.has(o.key)) continue;
    if (await readObd(tp, o, 200) != null) have.push(o);
  }
  if (!blocks && !have.length) throw new Error('the ECM answered none of the live values');
  const columns = [...(blocks ? FIELDS : []), ...have].map(c => ({key: c.key, label: c.label, unit: c.unit, dp: c.dp}));
  const source = blocks ? 'data list' : 'standard values';
  log?.(`live: ${source}, ${columns.length} values (${have.length ? have.length + ' standard' : 'no standard'} extras)`);
  onStart(columns, source);
  const latest = {}, t0 = performance.now();
  for (let round = 0; !stop(); round++) {
    if (blocks) {
      const raw = await readBlocks(tp);
      if (raw) {
        for (const f of FIELDS) delete latest[f.key];        // nothing to report goes blank, not stale
        Object.assign(latest, decodeBlocks(raw));
      }
    }
    for (const o of have) {
      if (stop()) break;
      if ((o.slow || blocks) && round % 10) continue;
      const x = await readObd(tp, o);
      if (x != null) latest[o.key] = x;
    }
    onRound((performance.now() - t0) / 1000, latest);
  }
}

/** A recording as CSV: time, then every column. */
export function csv(columns, rows) {
  const head = 't,' + columns.map(c => c.key).join(',');
  return [head, ...rows.map(([t, v]) => t.toFixed(3) + ',' + columns.map(c => v[c.key] == null ? '' : v[c.key].toFixed(c.dp)).join(','))].join('\n') + '\n';
}

export const show = (c, x) => x == null ? '—' : x.toFixed(c.dp);
