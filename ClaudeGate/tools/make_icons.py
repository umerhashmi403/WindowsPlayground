"""Draw the extension icons and the store logo.

    pip install cairocffi
    python3 tools/make_icons.py

Writes extension/icons/icon{16,32,48,128}.png and docs/store/logo300.png.
The design: a speech bubble with a gate bar across it, on a dark blue tile.
"""
import math
import os
import sys

import cairocffi as cairo

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)

BLUE = (0x1F / 255, 0x4B / 255, 0x8F / 255)
WHITE = (1, 1, 1)
AMBER = (0xF2 / 255, 0xA9 / 255, 0x00 / 255)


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

    # Tile
    rounded_rect(ctx, 4, 4, 120, 120, 26)
    ctx.set_source_rgb(*BLUE)
    ctx.fill()

    # Speech bubble
    rounded_rect(ctx, 22, 26, 84, 60, 16)
    ctx.move_to(40, 84)
    ctx.line_to(34, 104)
    ctx.line_to(60, 84)
    ctx.close_path()
    ctx.set_source_rgb(*WHITE)
    ctx.fill()

    # Text lines inside the bubble
    ctx.set_source_rgb(*BLUE)
    for y in (46, 64):
        rounded_rect(ctx, 34, y - 4, 60, 8, 4)
        ctx.fill()

    # Gate bar across the bubble
    ctx.save()
    ctx.translate(64, 56)
    ctx.rotate(-math.pi / 4)
    rounded_rect(ctx, -54, -7, 108, 14, 7)
    ctx.set_source_rgb(*BLUE)
    ctx.set_line_width(8)
    ctx.stroke_preserve()
    ctx.set_source_rgb(*AMBER)
    ctx.fill()
    ctx.restore()

    os.makedirs(os.path.dirname(path), exist_ok=True)
    surf.write_to_png(path)


def main():
    for s in (16, 32, 48, 128):
        draw(s, os.path.join(ROOT, 'extension', 'icons', f'icon{s}.png'))
    draw(300, os.path.join(ROOT, 'docs', 'store', 'logo300.png'))
    print('icons written')


if __name__ == '__main__':
    sys.exit(main())
