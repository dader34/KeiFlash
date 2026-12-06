// Holds the live-data decoding to KeiFlash's field layout: offsets past the six flag bytes, blanks left out.
import {decodeBlocks, readBlocks, readObd, parseCodes, OBD, csv, FAST} from '../keiflash/js/live.js';

let fail = 0;
const check = (what, ok, got = '') => { console.log((ok ? 'ok    ' : 'FAIL  ') + what + (ok ? '' : '  -- ' + got)); if (!ok) fail++; };
const block = () => new Uint8Array(54);
const b10 = block(), b11 = block(), b12 = block();
b10[6 + 0] = 12000 >> 8; b10[6 + 1] = 12000 & 255;        // rpm raw 12000 -> 3000
b10[6 + 5] = 130;                                          // coolant 90 C
b11[6 + 14] = 0x80; b11[6 + 15] = 0x00;                    // afr1 = 14.7
b11[6 + 16] = 0;                                           // stft1 blank
const v = decodeBlocks({0x2610: b10, 0x2611: b11, 0x2612: b12});
check('rpm 3000', v.rpm === 3000, v.rpm);
check('coolant 90 °C', v.coolant_c === 90, v.coolant_c);
check('afr1 14.70', Math.abs(v.afr1 - 14.7) < 1e-9, v.afr1);
check('blank short-term trim left out', !('stft1_pct' in v));

// a fake ECM: the 22 26xx reply is 1 + 3 x 56 bytes; 01 0C answers 41 0C 2E E0 (3000 rpm)
const reply = Uint8Array.from([0x62, ...FAST.flatMap((id, i) => [id >> 8, id & 255, ...[b10, b11, b12][i]])]);
const tp = {request: async req => req[0] === 0x22 ? reply : req[0] === 0x01 && req[1] === 0x0c ? Uint8Array.from([0x41, 0x0c, 0x2e, 0xe0]) : null};
const blocks = await readBlocks(tp);
check('data list reply parsed into three blocks', blocks && Object.keys(blocks).length === 3);
check('standard rpm 3000', await readObd(tp, OBD.find(o => o.key === 'rpm')) === 3000);
check('silent value is null', await readObd(tp, OBD.find(o => o.key === 'coolant_c')) === null);
const text = csv([{key: 'rpm', dp: 0}, {key: 'afr1', dp: 2}], [[0.1, {rpm: 3000, afr1: 14.7}], [0.2, {rpm: 3010}]]);
check('csv rows', text === 't,rpm,afr1\n0.100,3000,14.70\n0.200,3010,\n', JSON.stringify(text));
check('codes with a count byte', parseCodes([0x43, 2, 0x01, 0x71, 0x04, 0x20], 3)?.join() === 'P0171,P0420');
check('no codes', parseCodes([0x43, 0], 3)?.length === 0 && parseCodes([0x7f, 3, 0x11], 3) === null);
console.log(fail ? `${fail} failed` : 'all passed');
process.exit(fail ? 1 : 0);
