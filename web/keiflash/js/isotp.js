/**
 * @file ISO-TP (ISO 15765-2) over 29-bit 18DAxxF1 addressing, frames padded
 * with 00, and the UDS request/reply helper built on it.
 */

export const TESTER = 0xf1;
export const txId = ecu => (0x18da0000 | ecu << 8 | TESTER) >>> 0;
export const rxId = ecu => (0x18da0000 | TESTER << 8 | ecu) >>> 0;

export const NRC = {
  0x10: 'general reject', 0x11: 'service not supported', 0x12: 'sub-function not supported',
  0x13: 'wrong message length', 0x22: 'conditions not correct', 0x24: 'request sequence error',
  0x31: 'request out of range', 0x33: 'security access denied', 0x35: 'invalid key',
  0x36: 'exceeded number of attempts', 0x37: 'required time delay not expired',
  0x70: 'upload/download not accepted', 0x71: 'transfer data suspended',
  0x72: 'general programming failure', 0x73: 'wrong block sequence counter', 0x78: 'response pending',
  0x7e: 'sub-function not supported in this session', 0x7f: 'service not supported in this session',
};

export const hex = (n, w = 2) => (n >>> 0).toString(16).toUpperCase().padStart(w, '0');
export const bytes = a => Array.from(a, x => hex(x)).join(' ');

export class UdsError extends Error {
  constructor(msg, nrc) { super(msg); this.nrc = nrc; }
}

/** A tick that is not clamped like setTimeout, for sub-millisecond frame gaps. */
const tick = (() => {
  const ch = new MessageChannel(), q = [];
  ch.port1.onmessage = () => q.shift()?.();
  return () => new Promise(r => { q.push(r); ch.port2.postMessage(0); });
})();

async function gap(ms) {
  const until = performance.now() + ms;
  while (performance.now() < until) await tick();
}

export class IsoTp {
  constructor(bus, ecu, trace) {
    this.bus = bus;
    this.ecu = ecu;
    this.tx = txId(ecu);
    this.rx = rxId(ecu);
    this.trace = trace;
    this.match = f => f.ext && f.id === this.rx;
  }

  frame(a) { const b = new Uint8Array(8); b.set(a); return b; }

  /** Sends one payload; segmented payloads wait for the ECM's flow control. */
  async send(p, {confirm = false} = {}) {
    p = Uint8Array.from(p);
    this.trace?.('>', p);
    this.bus.drop(this.match);
    const n = p.length;
    if (n <= 7) {
      const ok = await this.bus.send(this.tx, this.frame([n, ...p]), {confirm});
      if (!ok) throw Object.assign(new UdsError('Nothing on the bus acknowledged the request. Check 12 V and ignition at the ECM, and try unplugging and plugging back in your usb cable.'), {noAck: true});
      return;
    }
    if (n > 0xfff) throw new UdsError('payload too long for ISO-TP: ' + n);
    await this.bus.send(this.tx, this.frame([0x10 | n >> 8, n & 0xff, ...p.subarray(0, 6)]));
    let pos = 6, seq = 1, left = 0, st = 0, need = true;
    const sent = [];
    while (pos < n) {
      if (need) {
        await Promise.all(sent.splice(0));
        let waits = 0;
        for (;;) {
          const fc = await this.bus.recv(this.match, 2000);
          if (!fc) throw new UdsError('no flow control from the ECM');
          if (fc.data[0] >> 4 !== 3) continue;
          const s = fc.data[0] & 15;
          if (s === 1) { if (++waits > 50) throw new UdsError('the ECM keeps asking to wait'); continue; }
          if (s === 2) throw new UdsError('the ECM reports a buffer overflow');
          left = fc.data[1] || 0;
          const b = fc.data[2] || 0;
          st = b <= 0x7f ? b : b >= 0xf1 && b <= 0xf9 ? (b - 0xf0) / 10 : 0;
          break;
        }
        need = false;
      }
      const len = Math.min(7, n - pos);
      const cf = new Uint8Array(len + 1);
      cf[0] = 0x20 | seq;
      cf.set(p.subarray(pos, pos + len), 1);
      sent.push(this.bus.send(this.tx, this.frame(cf)));
      if (sent.length >= 16) await Promise.all(sent.splice(0, 8));
      pos += 7;
      seq = (seq + 1) & 15;
      if (st > 0) { await Promise.all(sent.splice(0)); await gap(st); }
      if (left > 0 && --left === 0 && pos < n) need = true;
    }
    await Promise.all(sent);
  }

  /** One reassembled payload, or null after `ms` of silence. */
  async receive(ms) {
    const f = await this.bus.recv(this.match, ms);
    if (!f) return null;
    const d = f.data, kind = d[0] >> 4;
    let p;
    if (kind === 0) p = d.slice(1, 1 + (d[0] & 15));
    else if (kind === 1) {
      const total = (d[0] & 15) << 8 | d[1];
      const buf = new Uint8Array(Math.max(total, 6));
      buf.set(d.subarray(2, 8));
      let have = 6, seq = 1;
      // rxGap: milliseconds the ECM is asked to leave between the frames of a long reply
      await this.bus.send(this.tx, this.frame([0x30, 0x00, Math.min(127, this.rxGap || 0)]));
      while (have < total) {
        const c = await this.bus.recv(this.match, 1000);
        if (!c) throw new UdsError(`the reply stopped after ${have} of ${total} bytes`);
        if (c.data[0] >> 4 !== 2) continue;
        if ((c.data[0] & 15) !== seq) throw new UdsError(`frames out of order (${c.data[0] & 15}, expected ${seq})`);
        const len = Math.min(7, total - have);
        buf.set(c.data.subarray(1, 1 + len), have);
        have += len;
        seq = (seq + 1) & 15;
      }
      p = buf.slice(0, total);
    } else return this.receive(ms);
    this.trace?.('<', p);
    return p;
  }

  /**
   * Sends a request and returns its positive reply. Waits through "pending"
   * (7F sid 78) up to `pending` ms, throws UdsError on a refusal, returns
   * null on silence.
   */
  async request(payload, {timeout = 1500, pending = 30000, confirm = false} = {}) {
    const sid = payload[0];
    await this.send(payload, {confirm});
    const start = performance.now();
    for (;;) {
      const r = await this.receive(timeout);
      if (!r) return null;
      if (r[0] === 0x7e && sid !== 0x3e) continue;         // a late tester-present answer
      if (r[0] === 0x7f && r[1] === sid) {
        if (r[2] === 0x78) {
          if (performance.now() - start > pending) throw new UdsError(`${hex(sid)} still pending after ${pending / 1000} s`);
          continue;
        }
        throw new UdsError(`ECM refused ${hex(sid)}: NRC ${hex(r[2])} (${NRC[r[2]] || 'unknown'})`, r[2]);
      }
      if (r[0] !== (sid | 0x40)) continue;                 // a reply to something else
      return r;
    }
  }

  /** Like request, but silence is an error. */
  async must(payload, what, opts) {
    const r = await this.request(payload, opts);
    if (!r) throw new UdsError('no reply to ' + what);
    return r;
  }
}
