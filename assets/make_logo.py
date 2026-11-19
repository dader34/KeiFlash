#!/usr/bin/env python3
"""Writes rkflasher.svg: an italic RK monogram on a dark tile. The letters are
defined upright and sheared here, so the file has no transforms and renders
the same everywhere.   python3 assets/make_logo.py"""
import math, os, re

SHEAR = math.tan(math.radians(14))
BASE = 734                      # baseline of the letters
R = ("M196 290 H424 Q522 290 522 388 V452 Q522 520 462 542 L548 734 H432 L356 552 H300 V734 H196 Z "
     "M300 386 H398 Q418 386 418 406 V436 Q418 456 398 456 H300 Z")
K = "M584 290 H688 V462 L812 290 H936 L786 492 L948 734 H826 L718 566 L688 606 V734 H584 Z"
BAR_R = "M196 776 H690 V810 H196 Z"
BAR_W = "M714 776 H948 V810 H714 Z"


def absolute(d):
    """H/V/L/M/Q/Z path -> list of (cmd, points) with every point explicit."""
    out, x, y = [], 0.0, 0.0
    for cmd, args in re.findall(r'([MLHVQZ])([^MLHVQZ]*)', d):
        n = [float(v) for v in args.split()]
        if cmd == 'H':
            x = n[0]; out.append(('L', [(x, y)]))
        elif cmd == 'V':
            y = n[0]; out.append(('L', [(x, y)]))
        elif cmd in 'ML':
            x, y = n; out.append((cmd, [(x, y)]))
        elif cmd == 'Q':
            out.append(('Q', [(n[0], n[1]), (n[2], n[3])])); x, y = n[2], n[3]
        else:
            out.append(('Z', []))
    return out


def sheared(d, dx):
    parts = []
    for cmd, pts in absolute(d):
        parts.append(cmd + ' '.join('%.1f %.1f' % (px + (BASE - py) * SHEAR + dx, py) for px, py in pts))
    return ' '.join(parts)


# centre the sheared artwork on the tile
left, right = 196 + (BASE - 810) * SHEAR, 948 + (BASE - 290) * SHEAR
dx = (1024 - (right - left)) / 2 - left
svg = '''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1024 1024">
  <defs>
    <linearGradient id="bg" x1="0" y1="0" x2="0" y2="1">
      <stop offset="0" stop-color="#1b1e24"/>
      <stop offset="1" stop-color="#0a0b0e"/>
    </linearGradient>
  </defs>
  <rect x="32" y="32" width="960" height="960" rx="212" fill="url(#bg)"/>
  <path fill="#f4f5f7" fill-rule="evenodd" d="%s"/>
  <path fill="#e5202c" d="%s"/>
  <path fill="#e5202c" d="%s"/>
  <path fill="#f4f5f7" d="%s"/>
</svg>
''' % (sheared(R, dx), sheared(K, dx), sheared(BAR_R, dx), sheared(BAR_W, dx))
open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'rkflasher.svg'), 'w').write(svg)
