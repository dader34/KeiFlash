/**
 * @file The pixel-art cherry blossom scene behind the app: a dithered pink
 * sky, a far mountain, two flowering branches and falling petals, drawn small
 * in the window's own shape and scaled up without smoothing.
 */

let W = 320, H = 180;

/** Sizes the scene to the window's shape, 180 pixels on its short side. */
function fit() {
  const a = innerWidth / Math.max(1, innerHeight);
  if (a >= 1) { H = 180; W = Math.min(480, Math.round(180 * a)); }
  else { W = 180; H = Math.min(480, Math.round(180 / a)); }
}

const PAL = {
  sky: ['#fde9f1', '#fbdcea', '#f8cfe2', '#f4c1d9'],
  mist: '#f9e3ee',
  mount: ['#e9c3dc', '#dcb0cf', '#cf9fc3'],
  snow: ['#fff8fb', '#f6e6ef'],
  hill: ['#f2b9d2', '#e8a6c3'],
  bark: ['#5b2a35', '#7a3a47', '#3f1c25'],
  petal: ['#ffd6e6', '#ffb3cf', '#ff8fb8', '#f06fa2', '#ffffff'],
  heart: '#c8326b',
};

// Seeded random, so the branches look the same on every load
let seed = 7;
const rnd = () => (seed = seed * 16807 % 2147483647) / 2147483647;

const BAYER = [[0, 8, 2, 10], [12, 4, 14, 6], [3, 11, 1, 9], [15, 7, 13, 5]];

const rgb = hex => [1, 3, 5].map(i => parseInt(hex.slice(i, i + 2), 16));

function sky(ctx) {
  const cols = PAL.sky.map(rgb), bands = cols.length, img = ctx.createImageData(W, H), d = img.data;
  for (let y = 0, i = 0; y < H; y++) {
    const t = y / H * (bands - 1);
    const lo = Math.floor(t), f = t - lo;
    for (let x = 0; x < W; x++, i += 4) {
      const c = cols[f * 16 > BAYER[y & 3][x & 3] ? Math.min(lo + 1, bands - 1) : lo];
      d[i] = c[0]; d[i + 1] = c[1]; d[i + 2] = c[2]; d[i + 3] = 255;
    }
  }
  ctx.putImageData(img, 0, 0);
}

function mountain(ctx) {
  const peak = 196, top = 62, base = 136;
  // drawn for 320x180: keep it right of centre, standing on the bottom edge
  ctx.save();
  ctx.translate(Math.round(W * 0.61) - peak, H - 180);
  for (let x = 90; x < 310; x++) {
    const d = Math.abs(x - peak), slope = d < 10 ? d * 0.5 : 5 + (d - 10) * 0.62;
    const y0 = Math.round(top + slope + Math.sin(x * 0.21) * 0.8);
    for (let y = y0; y < base; y++) {
      const shade = x > peak ? (y - y0 < 3 ? 1 : 2) : (y - y0 < 2 ? 0 : 1);
      const snow = y < top + 15 + Math.sin(x * 0.7) * 2.2;
      ctx.fillStyle = snow ? PAL.snow[x > peak ? 1 : 0] : PAL.mount[shade];
      if (!snow && (x + y) % 2 === 0 && y > base - 18) ctx.fillStyle = PAL.mist;
      ctx.fillRect(x, y, 1, 1);
    }
  }
  ctx.restore();
  for (let x = 0; x < W; x++) {
    const y0 = H - 180 + Math.round(146 + Math.sin(x * 0.035) * 6 + Math.sin(x * 0.11) * 2);
    for (let y = y0; y < H; y++) {
      ctx.fillStyle = PAL.hill[(y - y0 < 2 || (x + y) % 3 === 0) ? 0 : 1];
      ctx.fillRect(x, y, 1, 1);
    }
  }
}

function line(ctx, x0, y0, x1, y1, w, col) {
  const n = Math.max(Math.abs(x1 - x0), Math.abs(y1 - y0));
  for (let i = 0; i <= n; i++) {
    const x = Math.round(x0 + (x1 - x0) * i / n), y = Math.round(y0 + (y1 - y0) * i / n);
    ctx.fillStyle = col;
    ctx.fillRect(x - (w >> 1), y - (w >> 1), w, w);
  }
}

/** A branch as a list of segments, each one thinner, ending in twigs. */
function branch(x, y, ang, len, w, out, depth = 0) {
  const x1 = x + Math.cos(ang) * len, y1 = y + Math.sin(ang) * len;
  out.segs.push([x, y, x1, y1, w]);
  if (depth > 1) out.tips.push([x1, y1]);
  if (w <= 1 || depth > 5) { out.tips.push([x1, y1]); return; }
  const kids = depth < 2 ? 2 : 1 + (rnd() > 0.45 ? 1 : 0);
  for (let k = 0; k < kids; k++)
    branch(x1, y1, ang + (rnd() - 0.5) * 1.1 + (k ? 0.45 : -0.25), len * (0.62 + rnd() * 0.2), w - 1, out, depth + 1);
}

function flower(ctx, x, y, big) {
  const p = PAL.petal, c = big ? p[1 + Math.floor(rnd() * 2)] : p[Math.floor(rnd() * 3)];
  const edge = big ? p[3] : p[2];
  const pts = big ? [[0, -2], [-2, -1], [2, -1], [-1, 1], [1, 1], [0, -1], [-1, 0], [1, 0], [0, 1], [-1, -1], [1, -1]]
    : [[0, -1], [-1, 0], [1, 0], [0, 1]];
  for (const [dx, dy] of pts) { ctx.fillStyle = c; ctx.fillRect(x + dx, y + dy, 1, 1); }
  if (big) for (const [dx, dy] of [[-2, 0], [2, 0], [0, 2], [-1, 2], [1, 2]]) { ctx.fillStyle = edge; ctx.fillRect(x + dx, y + dy, 1, 1); }
  ctx.fillStyle = big ? PAL.heart : p[4];
  ctx.fillRect(x, y, 1, 1);
}

function tree(ctx, x, y, ang, len, w) {
  const out = {segs: [], tips: []};
  branch(x, y, ang, len, w, out);
  for (const [a, b, c, d, t] of out.segs) {
    line(ctx, a, b + 1, c, d + 1, t, PAL.bark[2]);
    line(ctx, a, b, c, d, t, PAL.bark[0]);
    if (t > 2) line(ctx, a, b - 1, c, d - 1, 1, PAL.bark[1]);
  }
  for (const [tx, ty] of out.tips)
    for (let i = 0; i < 9; i++) {
      const r = 3 + rnd() * 9, a = rnd() * 6.28;
      flower(ctx, Math.round(tx + Math.cos(a) * r), Math.round(ty + Math.sin(a) * r * 0.8), rnd() > 0.35);
    }
  return out.tips;
}

/** Starts the scene on `canvas`; returns {burst()} for the enter transition. */
export function startSakura(canvas) {
  const ctx = canvas.getContext('2d');
  const base = document.createElement('canvas'), b = base.getContext('2d');
  let tips = [];
  canvas.width = 0;
  const build = () => {
    const w = W, h = H;
    fit();
    if (canvas.width === W && canvas.height === H) return;
    for (const p of petals) { p.x *= W / w; p.y *= H / h; }
    canvas.width = base.width = W;
    canvas.height = base.height = H;
    sky(b);
    mountain(b);
    seed = 7;
    tips = [
      ...tree(b, -6, 6, 0.32, 46, 6),
      ...tree(b, -4, 44, 0.05, 30, 4),
      ...tree(b, W + 6, H - 10, Math.PI + 0.35, 44, 6),
      ...tree(b, W + 4, H - 46, Math.PI + 0.08, 26, 4),
    ];
    ctx.drawImage(base, 0, 0);
  };
  const still = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const petals = [];
  build();
  const spawn = (x, y, fast) => petals.push({
    x: x ?? rnd() * W * 1.2 - 20, y: y ?? -4 - rnd() * 40,
    vx: (fast ? 1.6 + rnd() * 2.2 : 0.15 + rnd() * 0.35), vy: fast ? (rnd() - 0.5) * 1.4 : 0.22 + rnd() * 0.3,
    ph: rnd() * 6.28, sp: 0.02 + rnd() * 0.04, c: Math.floor(rnd() * 4), life: fast ? 160 : Infinity,
  });
  for (let i = 0; i < 46; i++) { spawn(); petals[i].y = rnd() * H; }

  const sprite = [[[0, 0], [1, 0], [0, 1]], [[0, 0], [1, 0], [1, 1], [2, 1]], [[0, 0], [0, 1], [1, 1]], [[1, 0], [0, 1], [1, 1], [2, 0]]];

  let t = 0;
  function frame() {
    ctx.drawImage(base, 0, 0);
    t++;
    if (t % 40 === 0 && petals.length < 70) {
      const [tx, ty] = tips[Math.floor(rnd() * tips.length)];
      spawn(tx, ty);
    }
    for (let i = petals.length - 1; i >= 0; i--) {
      const p = petals[i];
      p.ph += p.sp;
      p.x += p.vx + Math.sin(p.ph) * 0.35;
      p.y += p.vy + Math.cos(p.ph * 0.7) * 0.12;
      if (--p.life <= 0 || p.y > H + 4 || p.x > W + 6) {
        petals.splice(i, 1);
        if (petals.length < 46) spawn();
        continue;
      }
      const s = sprite[Math.floor(p.ph * 1.3) & 3];
      ctx.fillStyle = PAL.petal[p.c + 1] || PAL.petal[1];
      for (const [dx, dy] of s) ctx.fillRect(Math.round(p.x) + dx, Math.round(p.y) + dy, 1, 1);
    }
    if (!still) requestAnimationFrame(frame);
  }
  frame();
  // redraw with the window, once a frame at most
  let again = false;
  addEventListener('resize', () => {
    if (again) return;
    again = true;
    requestAnimationFrame(() => { again = false; build(); if (still) frame(); });
  });

  return {
    burst() {
      for (let i = 0; i < 140; i++) spawn(-10 - rnd() * 60, rnd() * H, true);
      if (still) frame();
    },
  };
}
