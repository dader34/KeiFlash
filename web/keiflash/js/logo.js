/**
 * @file The KeiFlash logo: a pixel-art K on a sakura-red seal (hanko), with a
 * blossom breaking the frame. Drawn on a 26x26 grid as crisp SVG rects.
 */

const C = {
  shadow: '#6e1a41', seal: '#d23c7c', dark: '#a72a5f', light: '#ea6a9f',
  frame: '#fff4f8', k: '#fff9fb', kShade: '#f7c7da',
  petal: '#ffe3ee', petalShade: '#ffb3cf', heart: '#e8457f',
};
const N = 24;

function draw() {
  const g = new Map();
  const put = (x, y, c) => { if (x >= 0 && y >= 0 && x < N + 2 && y < N + 2) g.set(`${x},${y}`, c); };
  const corner = (x, y, a, b) => (x < a + 2 && y < b + 2 && x + y < a + b + 2);
  const inSeal = (x, y) => x >= 1 && y >= 1 && x <= 22 && y <= 22
    && !corner(x, y, 1, 1) && !corner(23 - x, y, 1, 1) && !corner(x, 23 - y, 1, 1) && !corner(23 - x, 23 - y, 1, 1);

  for (let y = 0; y < N; y++) for (let x = 0; x < N; x++) if (inSeal(x, y)) put(x + 1, y + 1, C.shadow);
  for (let y = 0; y < N; y++) for (let x = 0; x < N; x++) {
    if (!inSeal(x, y)) continue;
    const edgeB = !inSeal(x, y + 1), edgeR = !inSeal(x + 1, y), edgeT = !inSeal(x, y - 1);
    put(x, y, edgeB || edgeR ? C.dark : edgeT ? C.light : C.seal);
  }
  // inner frame, with a gap where the blossom sits
  for (let i = 4; i <= 19; i++) {
    put(i, 3, C.frame); put(i, 20, C.frame); put(3, i, C.frame); put(20, i, C.frame);
  }
  put(3, 3, C.seal); put(20, 3, C.seal); put(3, 20, C.seal); put(20, 20, C.seal);

  // K: stem, upper arm, lower leg, with a soft shade on the right edges
  const k = (x, y) => { put(x, y, C.k); if (!g.has(`${x + 1},${y + 1}`) || g.get(`${x + 1},${y + 1}`) !== C.k) put(x + 1, y + 1, C.kShade); };
  for (let y = 6; y <= 17; y++) for (let x = 7; x <= 9; x++) put(x, y, C.k);
  for (let y = 7; y <= 18; y++) put(10, y, C.kShade);
  for (let t = 0; t <= 6; t++) for (let w = 0; w < 3; w++) k(10 + t + w, 12 - t);
  for (let t = 0; t <= 5; t++) for (let w = 0; w < 3; w++) k(11 + t + w, 12 + t);
  for (let y = 6; y <= 17; y++) for (let x = 7; x <= 9; x++) put(x, y, C.k);

  // five-petal blossom breaking the frame's top-right corner, outlined
  const bx = 20, by = 4, R = 4.7, bloom = new Map();
  for (let y = -6; y <= 6; y++) for (let x = -6; x <= 6; x++) {
    const r = Math.hypot(x, y), a = Math.atan2(y, x) + Math.PI / 2;
    const lobe = Math.abs(Math.cos(a * 2.5));
    const notch = lobe > 0.93 && r > R * 0.78;
    if (r <= R * (0.5 + 0.5 * lobe) && !notch) bloom.set(`${bx + x},${by + y}`, r < 1.2 ? C.heart : r < 2.2 ? C.petalShade : C.petal);
  }
  for (const key of bloom.keys()) {
    const [x, y] = key.split(',').map(Number);
    for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1]])
      if (!bloom.has(`${x + dx},${y + dy}`)) put(x + dx, y + dy, C.shadow);
  }
  for (const [key, c] of bloom) { const [x, y] = key.split(',').map(Number); put(x, y, c); }
  return g;
}

let cache = null;
/** The logo as an SVG string; `label` names it for screen readers. */
export function logoSvg(cls = '', label = 'KeiFlash') {
  if (!cache) {
    const rects = [...draw()].map(([k, c]) => { const [x, y] = k.split(','); return `<rect x="${x}" y="${y}" width="1.02" height="1.02" fill="${c}"/>`; }).join('');
    cache = `<svg viewBox="0 0 26 26" shape-rendering="crispEdges">${rects}</svg>`;
  }
  return cache.replace('<svg ', `<svg class="${cls}" role="img" aria-label="${label}" `);
}

/** Uses the logo as the page's icon. */
export function setFavicon() {
  const l = document.createElement('link');
  l.rel = 'icon';
  l.href = 'data:image/svg+xml,' + encodeURIComponent(logoSvg('', 'KeiFlash').replace('<svg ', '<svg xmlns="http://www.w3.org/2000/svg" '));
  document.head.appendChild(l);
}
