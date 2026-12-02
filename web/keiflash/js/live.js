/**
 * @file Live values: Honda's data list (22 26xx, about forty values a
 * request) where the ECM answers it, standard OBD values (mode 01) and
 * misfire counts (mode 06) otherwise. Read-only, default session.
 * Optional internal values come from RAM (23 14) after the level 41 unlock;
 * their addresses fit only programs built from A960's code.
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

/** Programs built from A960's code, so with its RAM layout. */
export const MEM_PROGRAMS = ['37805-RK2-A960', '37805-RK2-X950', '37805-RK2-A130'];

/** RAM values: [key, label, unit, decimals, address, size, signed, scale, group]. Group 'trans' is read every round. */
export const MEM = [
  ['at_state', 'Shift state', '', 0, 0x40009819, 1, false, 1, 'trans'],
  ['at_state_gear', 'Shift state, gear', '', 0, 0x4000981a, 1, false, 1, 'trans'],
  ['at_phase', 'Shift phase', '', 0, 0x40009856, 1, false, 1, 'trans'],
  ['at_gear', 'Gear, commanded', '', 0, 0x4000985b, 1, false, 1, 'trans'],
  ['at_gear_target', 'Gear, target', '', 0, 0x4000986a, 1, false, 1, 'trans'],
  ['at_gear_pos', 'Gear, measured', '', 2, 0x40007000, 2, false, 1 / 8192, 'trans'],
  ['at_input_rpm', 'Input shaft speed', 'rpm', 0, 0x40008f86, 2, true, 1, 'trans'],
  ['at_press_a', 'Clutch pressure A', '', 0, 0x4000906e, 2, true, 1, 'trans'],
  ['at_press_b', 'Clutch pressure B', '', 0, 0x40009074, 2, true, 1, 'trans'],
  ['at_press_c', 'Clutch pressure C', '', 0, 0x4000907a, 2, true, 1, 'trans'],
  ['at_press_d', 'Clutch pressure D', '', 0, 0x40009080, 2, true, 1, 'trans'],
  // fuel-cut reasons (A960 list at 0x1BA2E0) and what moves the rev limit, read every round
  ['cut_rev', 'Fuel cut: rev limiter', '', 0, 0x4000a1af, 1, false, 1, 'trans'],
  ['cut_decel', 'Fuel cut: deceleration', '', 0, 0x40009ceb, 1, false, 1, 'trans'],
  ['cut_speed', 'Fuel cut: speed limit', '', 0, 0x4000a1bb, 1, false, 1, 'trans'],
  ['cut_a207', 'Fuel cut: reason A207', '', 0, 0x4000a207, 1, false, 1, 'trans'],
  ['cut_a1f9', 'Fuel cut: reason A1F9', '', 0, 0x4000a1f9, 1, false, 1, 'trans'],
  ['rev_over', 'Rev limit exceeded', '', 0, 0x40005aea, 1, false, 1, 'trans'],
  ['rev_mode', 'Rev limit mode (cam request)', '', 0, 0x4000aad0, 1, false, 1, 'trans'],
  ['cam_state', 'Cam switch state', '', 0, 0x4000aad2, 1, false, 1, 'trans'],
  ['rev_cut_rpm', 'Rev limit, cut', 'rpm', 0, 0x40008f3c, 2, true, 1, 'trans'],
  ['rev_resume_rpm', 'Rev limit, resume', 'rpm', 0, 0x40008f3e, 2, true, 1, 'trans'],
  ['decel_torque', 'Torque for decel cut', '', 0, 0x400083b8, 2, true, 1, 'trans'],
  ...[1, 2, 3, 4, 5, 6].map(n => [`spark${n}`, `Spark, cylinder ${n}`, '°', 1, 0x4000ab42 + 2 * n, 2, true, 0.1, 'spark']),
  ...[1, 2, 3, 4, 5, 6].map(n => [`spark_adj${n}`, `Spark adjustment, cylinder ${n}`, '°', 1, 0x4000b02e + 2 * n, 2, true, 0.1, 'spark']),
  ['spark_common', 'Spark before cylinder terms', '°', 1, 0x400085c6, 2, true, 0.1, 'spark'],
  ['retard_a', 'Spark retard A', '°', 1, 0x40008d5a, 2, true, 0.1, 'spark'],
  ['retard_b', 'Spark retard B', '°', 1, 0x40008d7a, 2, true, 0.1, 'spark'],
].map(([key, label, unit, dp, addr, size, signed, scale, group]) => ({key, label, unit, dp, addr, size, signed, scale, group}));

/** The RAM values for a reported program version, or null when its layout is not known. */
export function memFor(version) {
  const v = (version || '').replace(/[\0 .]+$/, '');
  return MEM_PROGRAMS.some(p => v.startsWith(p)) ? MEM : null;
}

/** Groups values into as few reads as possible: at most 4 bytes each, the service's limit. */
export function memPlan(values) {
  const out = [];
  for (const v of [...values].sort((a, b) => a.addr - b.addr)) {
    const last = out[out.length - 1];
    if (last && v.addr >= last.addr && v.addr + v.size - last.addr <= 4) {
      last.members.push([v, v.addr - last.addr]);
      last.len = Math.max(last.len, v.addr + v.size - last.addr);
    } else out.push({addr: v.addr, len: v.size, members: [[v, 0]]});
  }
  return out;
}

/** The values in one read's data bytes; values past a short reply are left out. */
export function memDecode(block, data) {
  const got = {};
  for (const [v, at] of block.members) {
    if (!data || at + v.size > data.length) continue;
    let raw = 0;
    for (let i = 0; i < v.size; i++) raw = raw * 256 + data[at + i];
    if (v.signed && raw >= 2 ** (8 * v.size - 1)) raw -= 2 ** (8 * v.size);
    got[v.key] = raw * v.scale;
  }
  return got;
}

/** One pass over a plan, one try per read; a read the ECM refuses or misses is skipped. */
export async function readMem(tp, plan, timeout = 250) {
  const got = {};
  for (const b of plan) {
    const r = await ask(tp, [0x23, 0x14, b.addr >>> 24, b.addr >>> 16 & 255, b.addr >>> 8 & 255, b.addr & 255, b.len], timeout);
    if (r && r.length >= 2 && r[0] === 0x63) Object.assign(got, memDecode(b, r.slice(1)));
  }
  return got;
}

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
 * Unlocks level 41 and checks the first read. Returns the read plans
 * {fast, slow}, or {note} saying why internal values are off.
 */
async function startMemory(tp, {values, unlock}, log) {
  if (!values) return {note: 'internal values not mapped for this program'};
  try { await unlock(); } catch (e) {
    log?.(`live: internal values off, unlock refused (${e.message})`);
    return {note: 'internal values: unlock refused', unlocked: true};
  }
  const fast = memPlan(values.filter(v => v.group === 'trans'));
  const slow = memPlan(values.filter(v => v.group !== 'trans'));
  if (!Object.keys(await readMem(tp, fast)).length) return {note: 'internal values: memory reads refused', unlocked: true};
  return {fast, slow, unlocked: true};
}

/**
 * Reads until `stop()`: the data list every round (TL 3.7 only), standard values
 * beside it one round in ten, and with `memory` ({values, unlock}) the RAM values:
 * shift values every round, spark values one round in three.
 * `onStart(columns, source)` once, `onRound(seconds, latest)` each round.
 */
export async function liveLoop(tp, {dataList, memory, stop, onStart, onRound, log}) {
  const blocks = dataList ? await readBlocks(tp) : null;
  const fromList = new Set(blocks ? FIELDS.map(f => f.key) : []);
  const have = [];
  for (const o of OBD) {
    if (stop()) return;
    if (fromList.has(o.key)) continue;
    if (await readObd(tp, o, 200) != null) have.push(o);
  }
  if (!blocks && !have.length) throw new Error('the ECM answered none of the live values');
  const mem = memory ? await startMemory(tp, memory, log) : null;
  try {
    const memCols = mem?.fast ? memory.values : [];
    const columns = [...(blocks ? FIELDS : []), ...have, ...memCols].map(c => ({key: c.key, label: c.label, unit: c.unit, dp: c.dp}));
    const source = (blocks ? 'data list' : 'standard values') + (mem?.fast ? ' + internal values' : mem?.note ? ` (${mem.note})` : '');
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
      if (mem?.fast && !stop()) Object.assign(latest, await readMem(tp, round % 3 ? mem.fast : [...mem.fast, ...mem.slow]));
      onRound((performance.now() - t0) / 1000, latest);
    }
  } finally {
    // back to the default session, which also drops the level 41 grant
    if (mem?.unlocked) await ask(tp, [0x10, 0x01], 500);
  }
}

/** A recording as CSV: time, then every column. */
export function csv(columns, rows) {
  const head = 't,' + columns.map(c => c.key).join(',');
  return [head, ...rows.map(([t, v]) => t.toFixed(3) + ',' + columns.map(c => v[c.key] == null ? '' : v[c.key].toFixed(c.dp)).join(','))].join('\n') + '\n';
}

export const show = (c, x) => x == null ? '—' : x.toFixed(c.dp);
