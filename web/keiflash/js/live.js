/**
 * @file Live values: Honda's data list (22 26xx, about forty values a
 * request) where the ECM answers it, standard OBD values (mode 01) and
 * misfire counts (mode 06) otherwise. Read-only, default session.
 * Optional internal values come from RAM (23 14) after the level 41 unlock;
 * their addresses fit only programs built from A960's code.
 * Ported from KeiFlash's RkDataList and RkObd.
 */
const STOICH = 14.7;
const SLOW = [0x2660, 0x2661, 0x2201, 0x2220];      // read every fifth round
const SLOW_EVERY = 5;
// transmission blocks (22xx) are shorter than engine blocks (26xx)
const flagsOf = id => id >> 8 === 0x22 ? 4 : 6;
const sizeOf = id => id >> 8 === 0x22 ? 36 : 54;
const bit = m => x => x & m ? 1 : 0;
export const FAST = [0x2610, 0x2611, 0x2612];
export const KNOCK = 0x2662;

const trim = x => (x - 128) * 100 / 128;

/** Data-list fields: [id, offset, size, key, label, unit, decimals, scale, blank]. */
export const FIELDS = [
  [0x2610, 0, 2, 'rpm', 'Engine speed', 'rpm', 0, x => x / 4],
  [0x2610, 12, 1, 'speed_kmh', 'Road speed', 'km/h', 0, x => x],
  [0x2610, 2, 1, 'throttle_pct', 'Throttle plate', '%', 1, x => x * 100 / 255],
  [0x2610, 3, 1, 'rel_throttle_pct', 'Throttle plate, above closed', '%', 1, x => x * 100 / 255],
  [0x2610, 13, 1, 'load_pct', 'Load', '%', 0, x => x * 100 / 255],
  [0x2610, 33, 2, 'abs_load_pct', 'Absolute load', '%', 0, x => x * 100 / 255],
  [0x2610, 15, 1, 'timing_deg', 'Spark advance', '°', 1, x => x / 2 - 64],
  [0x2610, 28, 2, 'maf_gs', 'Air flow', 'g/s', 2, x => x / 100],
  [0x2610, 9, 1, 'map_kpa', 'Manifold pressure', 'kPa', 0, x => x],
  [0x2610, 11, 1, 'baro_kpa', 'Barometric pressure', 'kPa', 0, x => x],
  [0x2610, 5, 1, 'coolant_c', 'Coolant', '°C', 0, x => x - 40],
  [0x2610, 7, 1, 'intake_c', 'Intake air', '°C', 0, x => x - 40],
  [0x2610, 16, 1, 'battery_v', 'Battery', 'V', 1, x => x / 10],
  [0x2610, 18, 2, 'inj_ms', 'Injection time', 'ms', 2, x => x * 0.004],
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
  [KNOCK, 2, 1, 'knock_retard', 'Knock retard', '°', 1, x => x / 2],
  [KNOCK, 4, 1, 'knock_control', 'Knock control', '', 2, x => x / 128],
  [KNOCK, 0, 1, 'knock_level', 'Knock sensor level (raw)', '', 0, x => x],
  [0x2611, 12, 2, 'af_ma1', 'Air-fuel sensor current, bank 1', 'mA', 2, x => x / 256 - 128],
  [0x2611, 24, 2, 'af_ma2', 'Air-fuel sensor current, bank 2', 'mA', 2, x => x / 256 - 128],
  [0x2611, 21, 1, 'rear_o2_v1', 'Rear oxygen sensor, bank 1', 'V', 2, x => x * 5 / 255],
  [0x2611, 33, 1, 'rear_o2_v2', 'Rear oxygen sensor, bank 2', 'V', 2, x => x * 5 / 255],
  [0x2610, 27, 1, 'maf_v', 'Air flow sensor', 'V', 2, x => x * 5 / 255],
  [0x2610, 17, 1, 'alt_pct', 'Alternator load', '%', 0, x => x * 100 / 256],
  [0x2612, 6, 2, 'throttle_deg', 'Throttle angle', '°', 1, x => x * 0.005],
  [0x2612, 8, 2, 'throttle_target_deg', 'Throttle angle, target', '°', 1, x => x * 0.005],
  [0x2612, 15, 1, 'vtec_sol', 'VTEC solenoid', '', 0, bit(0x04)],
  [0x2612, 15, 1, 'vtec_press', 'VTEC oil pressure switch', '', 0, bit(0x08)],
  [0x2201, 22, 1, 'atf_c', 'Transmission fluid', '°C', 0, x => x - 40],
  [0x2220, 3, 1, 'lockup_sol', 'Lock-up solenoid', '', 0, bit(0x40)],
  [0x2220, 10, 1, 'conv_ratio_pct', 'Converter speed ratio', '%', 0, x => x],
  [0x2220, 11, 1, 'gear_ratio', 'Gear ratio', '', 2, x => x / 32, 255],
  [0x2220, 4, 1, 'at_sol_a_cmd', 'Pressure solenoid A, commanded', 'A', 2, x => x * 0.005],
  [0x2220, 5, 1, 'at_sol_a_act', 'Pressure solenoid A, actual', 'A', 2, x => x * 0.005],
  [0x2220, 6, 1, 'at_sol_b_cmd', 'Pressure solenoid B, commanded', 'A', 2, x => x * 0.005],
  [0x2220, 7, 1, 'at_sol_b_act', 'Pressure solenoid B, actual', 'A', 2, x => x * 0.005],
  [0x2220, 8, 1, 'at_sol_c_cmd', 'Pressure solenoid C, commanded', 'A', 2, x => x * 0.005],
  [0x2220, 9, 1, 'at_sol_c_act', 'Pressure solenoid C, actual', 'A', 2, x => x * 0.005],
  [0x2660, 16, 1, 'fuel_cut', 'Fuel cut', '', 0, bit(0x08)],
  [0x2660, 22, 1, 'knock_sensor_ok', 'Knock sensor OK', '', 0, bit(0x40)],
  [0x2661, 23, 2, 'idle_target_rpm', 'Idle speed, target', 'rpm', 0, x => x / 4],
  [0x2661, 11, 1, 'elec_load_a', 'Electrical load', 'A', 1, x => x / 2],
  [0x2661, 40, 1, 'fan_low', 'Radiator fan, low', '', 0, bit(0x08)],
  [0x2661, 40, 1, 'fan_high', 'Radiator fan, high', '', 0, bit(0x10)],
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
  ['at_trq_req_a', 'Shift torque request A', '', 0, 0x400099c0, 1, false, 1, 'trans'],
  ['at_trq_req_b', 'Shift torque request B', '', 0, 0x400099c1, 1, false, 1, 'trans'],
  ['at_trq_factor', 'Shift torque factor', '%', 0, 0x40008e3e, 2, true, 100 / 256, 'trans'],
  ['pedal_foot_pct', 'Pedal, your foot', '%', 1, 0x40008922, 2, true, 0.005, 'trans'],
  ['pedal_gate_pct', 'Pedal sensor, as ignition cut shifts see it', '%', 0, 0x4000960d, 1, false, 100 / 255, 'trans'],
  ['lever_p', 'Shift lever in P', '', 0, 0x4000b142, 1, false, 1, 'spark'],
  ['lever_d', 'Shift lever in D', '', 0, 0x4000b145, 1, false, 1, 'spark'],
  ['lever_s', 'Shift lever in S', '', 0, 0x4000b147, 1, false, 1, 'spark'],
  ['at_eng_torque', 'Engine torque seen by transmission', '%', 0, 0x4000968e, 1, false, 100 / 240, 'trans'],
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
  // knock: a firing counts as knock when the signal is above its threshold; each event raises the factor
  ['knock_signal', 'Knock signal, last firing', '', 0, 0x40008e36, 2, true, 1, 'trans'],
  ['knock_thresh_a', 'Knock threshold A', '', 0, 0x40008e32, 2, true, 1, 'trans'],
  ['knock_thresh_b', 'Knock threshold B', '', 0, 0x40008e30, 2, true, 1, 'trans'],
  ['knock_window', 'Knock threshold in use (0, 2, 4 = A)', '', 0, 0x400097b4, 1, false, 1, 'trans'],
  ['knock_active', 'Knock detection running', '', 0, 0x4000a31c, 1, false, 1, 'trans'],
  ['knock_event', 'Knock event', '', 0, 0x4000a31d, 1, false, 1, 'trans'],
  ['knock_hit', 'Knock on last firing', '', 0, 0x4000a31f, 1, false, 1, 'trans'],
  ['knock_factor', 'Knock factor, learned', '', 3, 0x400071b2, 2, false, 1 / 32768, 'trans'],
  ['knock_factor_min', 'Knock factor, lower limit', '', 3, 0x400071b6, 2, false, 1 / 32768, 'spark'],
  ['knock_factor_max', 'Knock factor, upper limit', '', 3, 0x400071b8, 2, false, 1 / 32768, 'spark'],
  ['knock_hold', 'Knock factor held', '', 0, 0x4000a320, 1, false, 1, 'spark'],
  ['knock_table_deg', 'Knock retard at factor 1.0', '°', 1, 0x40008b2a, 2, true, 0.1, 'spark'],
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
export async function readBlocks(tp, timeout = 300, ids = FAST) {
  const r = await ask(tp, [0x22, ...ids.flatMap(id => [id >> 8, id & 255])], timeout);
  if (!r || r.length !== 1 + ids.reduce((n, id) => n + 2 + sizeOf(id), 0)) return null;
  const out = {};
  let at = 1;
  for (const id of ids) {
    if ((r[at] << 8 | r[at + 1]) !== id) return null;
    out[id] = r.slice(at + 2, at + 2 + sizeOf(id));
    at += 2 + sizeOf(id);
  }
  return out;
}

/** The values in a set of blocks; fields with nothing to report are left out. */
export function decodeBlocks(blocks, fields = FIELDS) {
  const v = {};
  for (const f of fields) {
    const b = blocks[f.id];
    if (!b) continue;
    let raw = 0;
    for (let i = 0; i < f.size; i++) raw = raw * 256 + b[flagsOf(f.id) + f.offset + i];
    if (raw !== f.blank) v[f.key] = f.scale(raw);
  }
  return v;
}

/** The trouble codes in a mode 03 or 07 reply, as text; null when it is not that mode's answer. */
export function parseCodes(reply, mode) {
  if (!reply || reply[0] !== 0x40 + mode) return null;
  const out = [];
  for (let at = reply.length % 2 ? 1 : 2; at + 1 < reply.length; at += 2) {   // a count byte follows the mode on CAN
    const hi = reply[at], lo = reply[at + 1];
    if (hi || lo) out.push('PCBU'[hi >> 6] + (hi >> 4 & 3) + (hi & 15).toString(16).toUpperCase() + lo.toString(16).toUpperCase().padStart(2, '0'));
  }
  return out;
}

/** Stored and pending trouble codes; a list is null when the ECM did not answer that request. */
export async function readCodes(tp) {
  return {stored: parseCodes(await ask(tp, [0x03], 600), 3), pending: parseCodes(await ask(tp, [0x07], 600), 7)};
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
  // the knock block rides along where the ECM answers four blocks in one request
  let ids = [...FAST, KNOCK];
  let blocks = dataList ? await readBlocks(tp, 400, ids) : null;
  if (dataList && !blocks) { ids = FAST; blocks = await readBlocks(tp); }
  const slow = blocks && await readBlocks(tp, 400, SLOW) ? SLOW : [];
  const fastFields = FIELDS.filter(f => ids.includes(f.id));
  const listFields = FIELDS.filter(f => ids.includes(f.id) || slow.includes(f.id));
  const fromList = new Set(blocks ? listFields.map(f => f.key) : []);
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
    const columns = [...(blocks ? listFields : []), ...have, ...memCols].map(c => ({key: c.key, label: c.label, unit: c.unit, dp: c.dp}));
    const source = (blocks ? 'data list' : 'standard values') + (mem?.fast ? ' + internal values' : mem?.note ? ` (${mem.note})` : '');
    log?.(`live: ${source}, ${columns.length} values (${have.length ? have.length + ' standard' : 'no standard'} extras)`);
    onStart(columns, source);
    const latest = {}, t0 = performance.now();
    for (let round = 0; !stop(); round++) {
      if (blocks) {
        const raw = await readBlocks(tp, 300, ids);
        if (raw) {
          for (const f of fastFields) delete latest[f.key];    // nothing to report goes blank, not stale
          Object.assign(latest, decodeBlocks(raw));
        }
        if (slow.length && round % SLOW_EVERY === 0 && !stop()) {
          const more = await readBlocks(tp, 300, slow);
          if (more) Object.assign(latest, decodeBlocks(more));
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
