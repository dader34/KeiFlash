#!/usr/bin/env python3
"""Writes the KeiFlash logo: a pixel-art K on a sakura-red seal, with a blossom
breaking the frame. Same drawing as the web app's js/logo.js.
Outputs keiflash.svg, keiflash-256.png, keiflash-512.png and keiflash.icns.

    python3 assets/make_logo.py
"""
import math, os, shutil, subprocess, tempfile
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
C = dict(shadow='#6e1a41', seal='#d23c7c', dark='#a72a5f', light='#ea6a9f', frame='#fff4f8',
         k='#fff9fb', kShade='#f7c7da', petal='#ffe3ee', petalShade='#ffb3cf', heart='#e8457f')
N = 24


def draw():
    g = {}

    def put(x, y, c):
        if 0 <= x < N + 2 and 0 <= y < N + 2:
            g[(x, y)] = c

    def corner(x, y, a, b):
        return x < a + 2 and y < b + 2 and x + y < a + b + 2

    def seal(x, y):
        return (1 <= x <= 22 and 1 <= y <= 22 and not corner(x, y, 1, 1) and not corner(23 - x, y, 1, 1)
                and not corner(x, 23 - y, 1, 1) and not corner(23 - x, 23 - y, 1, 1))

    for y in range(N):
        for x in range(N):
            if seal(x, y):
                put(x + 1, y + 1, C['shadow'])
    for y in range(N):
        for x in range(N):
            if not seal(x, y):
                continue
            edge_b, edge_r, edge_t = not seal(x, y + 1), not seal(x + 1, y), not seal(x, y - 1)
            put(x, y, C['dark'] if edge_b or edge_r else C['light'] if edge_t else C['seal'])
    for i in range(4, 20):
        put(i, 3, C['frame']); put(i, 20, C['frame']); put(3, i, C['frame']); put(20, i, C['frame'])
    for x, y in ((3, 3), (20, 3), (3, 20), (20, 20)):
        put(x, y, C['seal'])

    def k(x, y):
        put(x, y, C['k'])
        if g.get((x + 1, y + 1)) != C['k']:
            put(x + 1, y + 1, C['kShade'])

    for y in range(6, 18):
        for x in range(7, 10):
            put(x, y, C['k'])
    for y in range(7, 19):
        put(10, y, C['kShade'])
    for t in range(7):
        for w in range(3):
            k(10 + t + w, 12 - t)
    for t in range(6):
        for w in range(3):
            k(11 + t + w, 12 + t)
    for y in range(6, 18):
        for x in range(7, 10):
            put(x, y, C['k'])

    bx, by, R, bloom = 20, 4, 4.7, {}
    for y in range(-6, 7):
        for x in range(-6, 7):
            r, a = math.hypot(x, y), math.atan2(y, x) + math.pi / 2
            lobe = abs(math.cos(a * 2.5))
            notch = lobe > 0.93 and r > R * 0.78
            if r <= R * (0.5 + 0.5 * lobe) and not notch:
                bloom[(bx + x, by + y)] = C['heart'] if r < 1.2 else C['petalShade'] if r < 2.2 else C['petal']
    for (x, y) in bloom:
        for dx, dy in ((1, 0), (-1, 0), (0, 1), (0, -1)):
            if (x + dx, y + dy) not in bloom:
                put(x + dx, y + dy, C['shadow'])
    for (x, y), c in bloom.items():
        put(x, y, c)
    return g


def png(g, size):
    """The grid centred on a transparent square, each pixel a crisp block."""
    cell = size // 30
    off = (size - cell * 26) // 2
    img = Image.new('RGBA', (size, size), (0, 0, 0, 0))
    for (x, y), c in g.items():
        img.paste(Image.new('RGBA', (cell, cell), c), (off + x * cell, off + y * cell))
    return img


g = draw()
rects = ''.join('<rect x="%d" y="%d" width="1.02" height="1.02" fill="%s"/>' % (x, y, c) for (x, y), c in g.items())
open(os.path.join(HERE, 'keiflash.svg'), 'w').write(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="-2 -2 30 30" shape-rendering="crispEdges">%s</svg>\n' % rects)
png(g, 256).save(os.path.join(HERE, 'keiflash-256.png'))
png(g, 512).save(os.path.join(HERE, 'keiflash-512.png'))

tmp = tempfile.mkdtemp()
iconset = os.path.join(tmp, 'keiflash.iconset')
os.mkdir(iconset)
for s in (16, 32, 128, 256, 512):
    png(g, max(s, 30) if s >= 30 else 32).resize((s, s), Image.NEAREST).save(os.path.join(iconset, 'icon_%dx%d.png' % (s, s)))
    png(g, s * 2 if s * 2 >= 30 else 32).resize((s * 2, s * 2), Image.NEAREST).save(os.path.join(iconset, 'icon_%dx%d@2x.png' % (s, s)))
png(g, 1024).save(os.path.join(iconset, 'icon_512x512@2x.png'))
subprocess.run(['iconutil', '-c', 'icns', iconset, '-o', os.path.join(HERE, 'keiflash.icns')], check=True)
shutil.rmtree(tmp)
print('wrote keiflash.svg, keiflash-256.png, keiflash-512.png, keiflash.icns')
