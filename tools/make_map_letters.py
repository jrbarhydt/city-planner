"""Makes art/map-letters.bin: the shapes of the letters for the names on the map, which the mod draws along the roads itself.

python tools/make_map_letters.py AlegreyaSans-Bold.ttf    (needs fontTools; a .woff2 needs brotli too)

The font is Alegreya Sans, https://github.com/huertatipografica/Alegreya-Sans, under the SIL Open Font License
(art/map-letters-OFL.txt). In the file, in thousandths of the letters' size, y up, all little-endian:
  uint16 how many letters, int16 height of a capital
  each: uint16 which character, int16 how far to the next one, uint8 how many outlines
        each outline: uint16 how many points, each point: int16 x, int16 y, uint8 1 = on the outline, 0 = pulls the curve
"""
import struct
import sys
from pathlib import Path

from fontTools.pens.recordingPen import DecomposingRecordingPen
from fontTools.ttLib import TTFont

RANGES = [(0x20, 0x7e), (0xa0, 0x17f), (0x218, 0x21b), (0x386, 0x3ce), (0x400, 0x45f), (0x490, 0x491), (0x1e80, 0x1e85),
          (0x1e9e, 0x1e9e), (0x1ea0, 0x1ef9), (0x2013, 0x2014), (0x2018, 0x201e), (0x2022, 0x2022), (0x2026, 0x2026)]

font = TTFont(sys.argv[1])
unit = 1000 / font["head"].unitsPerEm
glyphs, cmap = font.getGlyphSet(), font.getBestCmap()


def n(v):
    return round(v * unit)


def outlines(name):
    pen = DecomposingRecordingPen(glyphs)
    glyphs[name].draw(pen)
    made, now = [], []
    for op, args in pen.value:
        if op == "moveTo":
            now = [(*args[0], 1)]
        elif op == "lineTo":
            now.append((*args[0], 1))
        elif op == "qCurveTo":
            if args[-1] is None:  # an outline of nothing but curves
                now = [(*p, 0) for p in args[:-1]]
            else:
                now += [(*p, 0) for p in args[:-1]] + [(*args[-1], 1)]
        elif op in ("closePath", "endPath"):
            made.append(now)
        else:
            raise SystemExit(f"{name}: {op}: only TrueType outlines")
    return made


chars = [c for a, b in RANGES for c in range(a, b + 1) if c in cmap]
out = bytearray(struct.pack("<Hh", len(chars), n(font["OS/2"].sCapHeight)))
for c in chars:
    shape = outlines(cmap[c])
    out += struct.pack("<HhB", c, n(glyphs[cmap[c]].width), len(shape))
    for line in shape:
        out += struct.pack("<H", len(line))
        for x, y, on in line:
            out += struct.pack("<hhB", n(x), n(y), on)
to = Path(__file__).parent.parent / "art" / "map-letters.bin"
to.write_bytes(out)
print(f"{to}: {len(chars)} letters, {len(out)} bytes")
