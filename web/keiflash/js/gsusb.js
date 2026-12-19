/**
 * @file candleLight (gs_usb) CAN adapter over WebUSB: bit timing, start/stop,
 * frame send and receive. Only one program can hold the adapter at a time.
 */

export const DEVICES = [{vendorId: 0x1d50, productId: 0x606f}, {vendorId: 0x1209, productId: 0x2323}];
const REQ = {HOST_FORMAT: 0, BITTIMING: 1, MODE: 2, BT_CONST: 4, PIN12: 0x80};
const PIN12_REPEAT_MS = 3000;   // the adapter drops pin 12 by itself 10 s after the last request
const EFF = 0x80000000, ERR = 0x20000000, RX_ECHO = 0xffffffff;
const IN_FLIGHT = 16;           // receive transfers kept queued, so replies are picked up without a gap
// Frames handed to the adapter before it confirms one as sent. Without this a
// 2 kB transfer-data block (293 frames) overflows the adapter's queue, frames
// are dropped silently and the ECM never answers.
const TX_WINDOW = 10;
const TX_RELEASE_MS = 1000;     // a frame never confirmed frees its place after this

const u32 = (...v) => {
  const b = new Uint8Array(4 * v.length), dv = new DataView(b.buffer);
  v.forEach((x, i) => dv.setUint32(4 * i, x >>> 0, true));
  return b;
};

/** Exact bitrate with the sample point nearest 87.5 %, within the adapter's limits. */
export function bitTiming(rate, c) {
  let best = null, err = 9;
  for (let tq = 25; tq >= 8; tq--) {
    if (c.fclk % (rate * tq)) continue;
    const brp = c.fclk / (rate * tq);
    if (brp < c.brpMin || brp > c.brpMax || (c.brpInc > 1 && brp % c.brpInc)) continue;
    const ph2 = Math.max(c.tseg2Min, Math.round(tq * 0.125)), t1 = tq - 1 - ph2;
    if (t1 < c.tseg1Min || t1 > c.tseg1Max || ph2 > c.tseg2Max) continue;
    const e = Math.abs((1 + t1) / tq - 0.875);
    if (e < err) { err = e; best = {prop: 1, ph1: t1 - 1, ph2, sjw: 1, brp, tq}; }
  }
  if (!best) throw new Error(`no exact ${rate} bit/s timing on a ${c.fclk} Hz adapter clock`);
  return best;
}

export class GsUsb {
  constructor(dev) {
    this.dev = dev;
    this.waiters = [];
    this.queue = [];
    this.echo = 0;
    this.echoWait = new Map();
    this.txBusy = 0;
    this.txWaiters = [];
    this.errors = 0;
    this.onFrame = null;        // (dir, id, data) for the activity lights
  }

  get name() { return this.dev.productName || 'gs_usb adapter'; }

  /** Claims the adapter and starts the bus at `bitrate`. */
  async open(bitrate = 500000) {
    const d = this.dev;
    try {
      await d.open();
      if (d.configuration === null) await d.selectConfiguration(1);
      await d.claimInterface(0);
    } catch (e) {
      try { await d.close(); } catch (x) { /* already closed */ }
      if (/claim|busy|access|unable/i.test(e.message))
        throw new Error('Another program has the adapter. Disconnect in KeiFlash (or close it), then try again.');
      throw e;
    }
    const eps = d.configuration.interfaces[0].alternate.endpoints;
    this.epIn = eps.find(e => e.direction === 'in' && e.type === 'bulk').endpointNumber;
    this.epOut = eps.find(e => e.direction === 'out' && e.type === 'bulk').endpointNumber;
    await this.ctrlOut(REQ.HOST_FORMAT, 1, u32(0xbeef));
    const c = await this.ctrlIn(REQ.BT_CONST, 40);
    const v = i => c.getUint32(i, true);
    this.bt = {fclk: v(4), tseg1Min: v(8), tseg1Max: v(12), tseg2Min: v(16), tseg2Max: v(20),
      sjwMax: v(24), brpMin: v(28), brpMax: v(32), brpInc: v(36)};
    await this.setBitrate(bitrate);
    this.canWriteEnable = await this.dev.controlTransferIn(
      {requestType: 'vendor', recipient: 'interface', request: REQ.PIN12, value: 0, index: 0}, 1)
      .then(r => r.status === 'ok' && r.data.byteLength === 1, () => false);
    this.running = true;
    this.reader();
    await new Promise(r => setTimeout(r, 200));     // drop whatever an earlier session left queued
    this.queue = [];
  }

  async setBitrate(rate) {
    this.timing = bitTiming(rate, this.bt);
    const t = this.timing;
    await this.ctrlOut(REQ.MODE, 0, u32(0, 0));
    await this.ctrlOut(REQ.BITTIMING, 0, u32(t.prop, t.ph1, t.ph2, t.sjw, t.brp));
    await this.ctrlOut(REQ.MODE, 0, u32(1, 0));
    this.bitrate = rate;
  }

  async ctrlOut(request, value, data) {
    const r = await this.dev.controlTransferOut({requestType: 'vendor', recipient: 'interface', request, value, index: 0}, data);
    if (r.status !== 'ok') throw new Error(`adapter request ${request}: ${r.status}`);
  }

  async ctrlIn(request, len) {
    const r = await this.dev.controlTransferIn({requestType: 'vendor', recipient: 'interface', request, value: 0, index: 0}, len);
    if (r.status !== 'ok' || r.data.byteLength < len) throw new Error('the adapter did not report its bit-timing limits');
    return r.data;
  }

  async reader() {
    const pending = [];
    for (let i = 0; i < IN_FLIGHT; i++) pending.push(this.dev.transferIn(this.epIn, 64));
    while (this.running) {
      let r;
      try { r = await pending.shift(); } catch (e) { if (this.running) this.lost(e); return; }
      if (this.running) pending.push(this.dev.transferIn(this.epIn, 64).catch(e => { throw e; }));
      if (r.status !== 'ok' || !r.data || r.data.byteLength < 20) continue;
      this.take(r.data);
    }
  }

  take(dv) {
    const echo = dv.getUint32(0, true), id = dv.getUint32(4, true), dlc = dv.getUint8(8);
    if (echo !== RX_ECHO) {                         // one of ours, sent and acknowledged on the bus
      this.lastEchoAt = performance.now();
      const w = this.echoWait.get(echo);
      if (w) { this.echoWait.delete(echo); w(true); }
      return;
    }
    if (id & ERR) { this.errors++; return; }
    const ext = !!(id & EFF);
    const f = {id: id & (ext ? 0x1fffffff : 0x7ff), ext,
      data: new Uint8Array(dv.buffer, dv.byteOffset + 12, Math.min(dlc, 8)).slice()};
    this.onFrame?.('rx', f.id, f.data);
    const w = this.waiters.findIndex(x => x.match(f));
    if (w >= 0) { const x = this.waiters.splice(w, 1)[0]; clearTimeout(x.t); x.res(f); return; }
    this.queue.push(f);
    if (this.queue.length > 400) this.queue.splice(0, 200);
  }

  lost(e) {
    this.running = false;
    this.onLost?.(e);
  }

  /**
   * Queues one frame. With `confirm`, resolves false when nothing on the bus
   * acknowledged it within 250 ms.
   */
  async send(id, data, {ext = true, confirm = false} = {}) {
    // a freed place goes straight to the oldest waiting frame, so frames leave in the order sent
    if (this.txBusy >= TX_WINDOW) await new Promise(r => this.txWaiters.push(r));
    else this.txBusy++;
    let freed = false;
    const free = () => {
      if (freed) return;
      freed = true;
      const next = this.txWaiters.shift();
      if (next) next(); else this.txBusy--;
    };
    // echo ids never repeat within a session, so a lost echo cannot be mistaken for a later frame's
    const e = this.echo = (this.echo + 1) % 0x7fffffff;
    const b = new Uint8Array(20), dv = new DataView(b.buffer);
    dv.setUint32(0, e, true);
    dv.setUint32(4, (id | (ext ? EFF : 0)) >>> 0, true);
    b[8] = data.length;
    b.set(data, 12);
    let acked = null;
    const unwait = () => this.echoWait.delete(e);
    if (confirm) acked = new Promise(res => {
      this.echoWait.set(e, ok => { free(); res(ok); });
      setTimeout(() => { if (unwait()) { free(); res(false); } }, 250);
    });
    else {
      this.echoWait.set(e, free);
      setTimeout(() => { if (unwait()) free(); }, TX_RELEASE_MS);
    }
    const out = this.dev.transferOut(this.epOut, b);
    this.onFrame?.('tx', id, data);
    if (!confirm) return out.then(() => true);
    const stuck = new Promise(res => setTimeout(() => res('stuck'), 1000));
    if (await Promise.race([out, stuck]) === 'stuck') { if (unwait()) free(); return false; }
    return acked;
  }

  /** The next frame `match` accepts, or null after `ms`. */
  recv(match, ms) {
    const i = this.queue.findIndex(match);
    if (i >= 0) return Promise.resolve(this.queue.splice(i, 1)[0]);
    return new Promise(res => {
      const x = {match, res};
      x.t = setTimeout(() => { const k = this.waiters.indexOf(x); if (k >= 0) this.waiters.splice(k, 1); res(null); }, ms);
      this.waiters.push(x);
    });
  }

  drop(match) { this.queue = this.queue.filter(f => !match(f)); }

  /** Holds 5 V on OBD pin 12 (Honda write enable) until called with false. Only on adapters that can switch it. */
  async writeEnable(on) {
    clearInterval(this.pin12Timer);
    this.pin12Timer = null;
    if (!this.canWriteEnable) return;
    await this.ctrlOut(REQ.PIN12, on ? 1 : 0);
    if (on) this.pin12Timer = setInterval(() => this.ctrlOut(REQ.PIN12, 1).catch(() => {}), PIN12_REPEAT_MS);
  }

  async close() {
    try { await this.writeEnable(false); } catch (e) { /* unplugged */ }
    this.running = false;
    try { await this.ctrlOut(REQ.MODE, 0, u32(0, 0)); } catch (e) { /* unplugged */ }
    try { await this.dev.releaseInterface(0); } catch (e) { /* unplugged */ }
    try { await this.dev.close(); } catch (e) { /* unplugged */ }
  }
}
