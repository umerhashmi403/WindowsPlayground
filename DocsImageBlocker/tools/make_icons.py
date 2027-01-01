"""Draw the extension icons and the store logo.

    pip install cairocffi
    python3 tools/make_icons.py

Writes extension/icons/icon{16,32,48,128}.png and docs/store/logo300.png.
The design is what the extension does: lines of text, and a solid box where the
picture was. No page shape and no Google color, so it can't pass for the Google
Docs icon.
"""
import math
import os

import cairocffi as cairo

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

TEAL = (0x0F / 255, 0x5C / 255, 0x5C / 255)
WHITE = (1, 1, 1)
AMBER = (0xF5 / 255, 0xB2 / 255, 0x1A / 255)


def rounded_rect(ctx, x, y, w, h, r):
    ctx.new_sub_path()
    ctx.arc(x + w - r, y + r, r, -math.pi / 2, 0)
    ctx.arc(x + w - r, y + h - r, r, 0, math.pi / 2)
    ctx.arc(x + r, y + h - r, r, math.pi / 2, math.pi)
    ctx.arc(x + r, y + r, r, math.pi, 3 * math.pi / 2)
    ctx.close_path()


def draw(size, path):
    surf = cairo.ImageSurface(cairo.FORMAT_ARGB32, size, size)
    ctx = cairo.Context(surf)
    ctx.scale(size / 128.0, size / 128.0)

    rounded_rect(ctx, 4, 4, 120, 120, 26)       # tile
    ctx.set_source_rgb(*TEAL)
    ctx.fill()
    ctx.set_source_rgb(*WHITE)                  # lines of text
    for y, w in ((20, 80), (97, 52)):
        rounded_rect(ctx, 24, y, w, 11, 5.5)
        ctx.fill()
    rounded_rect(ctx, 24, 42, 80, 44, 8)        # the box over the picture
    ctx.set_source_rgb(*AMBER)
    ctx.fill()

    os.makedirs(os.path.dirname(path), exist_ok=True)
    surf.write_to_png(path)


if __name__ == '__main__':
    for s in (16, 32, 48, 128):
        draw(s, os.path.join(ROOT, 'extension', 'icons', f'icon{s}.png'))
    draw(300, os.path.join(ROOT, 'docs', 'store', 'logo300.png'))
    print('icons written')
