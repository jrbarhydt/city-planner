"""Build the menu's art sheet: line icons, panel frames, buttons, switches and small pictures.

Run from anywhere (paths resolve from this file); needs Pillow, numpy and Chrome:
    python tools/make_ui_sheet.py

Writes:
    art/ui-sheet.png    the sheet, built into the mod's DLL
    src/ArtSheet.cs     where each piece is in the sheet
"""
import os
import re
import subprocess
import tempfile
from pathlib import Path

import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
CHROME = os.environ.get("CHROME", r"C:/Program Files/Google/Chrome/Application/chrome.exe")
W, H = 1024, 800

# Lines on a 24 px grid; after "|", the solid parts.
ICONS = {
    "road": 'M8 3L4 21M16 3l4 18|M11.200 4h1.600v4h-1.600zM11.200 10.500h1.600v4h-1.600zM11 17h2v4h-2z',
    "canal": 'M3 5v13h3M21 5v13h-3M6 10c2-1.600 4 1.600 6 0s4 1.600 6 0M6 14.500c2-1.600 4 1.600 6 0s4 1.600 6 0|M2 3h4v3H2zM18 3h4v3h-4z',
    "bridge": 'M2 9h20M5 20v-5a7 7 0 0 1 14 0v5M2 13v7M22 13v7|M2 8h20v3H2z',
    "plot": 'M4 5h16v14H4z|M2.500 3.500h3v3h-3zM18.500 3.500h3v3h-3zM2.500 17.500h3v3h-3zM18.500 17.500h3v3h-3zM9 9h6v6H9z',
    "straight": 'M5 19L19 5|M3 17h4v4H3zM17 3h4v4h-4z',
    "curved": 'M5 18c0-9 5-12 13-12|M3 17h4v4H3zM17 4h4v4h-4z',
    "width": 'M4 4v16M20 4v16M7 12h10M10 9l-3 3 3 3M14 9l3 3-3 3',
    "autowidth": 'M4 4v16M20 4v16M12 8v8M8 12h8|M12 7l5 5-5 5-5-5z',
    "graded": 'M3 19L21 7M3 21h18|M3 19l18-12v14H3z',
    "hug": 'M2 16c3-7 6-7 8-3s5 4 7-1 3-4 5-3M2 20c3-7 6-7 8-3s5 4 7-1 3-4 5-3',
    "autobridge": 'M3 11h18M6 20v-3a6 6 0 0 1 12 0v3|M12 1l1.400 3.100L16.500 5.500l-3.100 1.400L12 10l-1.400-3.100L7.500 5.500l3.100-1.400z',
    "ravine": 'M2 8h5l3 12h4l3-12h5|M7 5h10v2.500H7z',
    "depth": 'M4 4h16M12 7v13M8 16l4 4 4-4',
    "details": 'M4 6h9M17 6h3M4 12h3M11 12h9M4 18h10M18 18h2|M13 3.500h4v5h-4zM7 9.500h4v5H7zM14 15.500h4v5h-4z',
    "sealed": 'M4 5v14h16V5M7 12c2-1.500 3 1.500 5 0s3 1.500 5 0|M3 3h3v5H3zM18 3h3v5h-3z',
    "open": 'M2 6h20M2 18h20M4 12h15M15 8.500l4 3.500-4 3.500',
    "rect": 'M4 6h16v12H4z',
    "polygon": 'M12 3l9 7-4 11H6L3 9z',
    "offset": 'M3 20h18M12 16V4M8 8l4-4 4 4',
    "gate": 'M4 21V7h4v14M16 21V7h4v14M8 10a4 4 0 0 1 8 0',
    "map2d": 'M3 6l6-3 6 3 6-3v15l-6 3-6-3-6 3zM9 3v15M15 6v15',
    "view3d": 'M12 2.500l8.500 4.800v9.400L12 21.500l-8.500-4.800V7.300zM3.500 7.300L12 12l8.500-4.700M12 12v9.500',
    "plus": 'M12 4v16M4 12h16',
    "minus": 'M4 12h16',
    "fit": 'M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5|M10 10h4v4h-4z',
    "refresh": 'M19.500 12a7.500 7.500 0 1 1-2.400-5.500M17.500 2v5h-5',
    "grid": 'M4 4h16v16H4zM4 9.300h16M4 14.600h16M9.300 4v16M14.600 4v16',
    "contours": 'M3 13c0-6 5-9 10-8s8 4 8 8-4 7-9 7-9-3-9-7zM7.500 13c0-3 2.500-5 5-4.500s4 2 4 4.500-2 3.500-4.500 3.500-4.500-1-4.500-3.500z',
    "camera": 'M3 7h5l2-3h4l2 3h5v12H3zM8.500 13a3.500 3.500 0 1 0 7 0 3.500 3.500 0 1 0-7 0',
    "topdown": 'M4 20h16M12 3v12M8 11l4 4 4-4',
    "angled": 'M4 20h16M6 4l9 10M15 8v6H9',
    "topo": 'M2 19L9 6l4 7 2-3 7 9z|M9 6l2.500 4.400-2.500 1.600-2.400-1.600z',
    "slope": 'M3 20h18L21 5z|M12 20v-7.500l9-7.500v15z',
    "elevation": 'M5 20V4M5 20h16M9 20v-5M13 20V11M17 20V7',
    "resources": 'M12 3l7 6-7 12L5 9zM5 9h14M9.500 9L12 21M14.500 9L12 21',
    "network": 'M6 6l12 4M6 6l3 12M18 10L9 18|M4 4h4v4H4zM16 8h4v4h-4zM7 16h4v4H7z',
    "trees": 'M12 21v-5M12 3l6 7h-3l4 6H5l4-6H6z',
    "landmarks": 'M6 21V3M6 4h12l-3 4 3 4H6',
    "crops": 'M12 21V8M12 12c-4 0-6-2-6-6 4 0 6 2 6 6zM12 16c4 0 6-2 6-6-4 0-6 2-6 6z',
    "rocks": 'M3 19l3-8 5-4 4 3 2 1 4 8zM11 7l1 7M6 11l6 3 5-3',
    "hazards": 'M12 3l10 18H2z|M11 9h2v6h-2zM11 16.500h2v2h-2z',
    "flame": 'M12 2c1 5 6 6 6 12a6 6 0 0 1-12 0c0-3 2-4 2-7 2 1 3 2 3 4 1-2 1-5 1-9z|M12 14c2 1.500 2 5 0 5s-2-3.500 0-5z',
    "bench": 'M3 9h18M5 9v11M19 9v11M5 15h14|M8 4h8v5H8z',
    "chest": 'M3 10h18v10H3zM3 10c0-4 2-5 4-5h10c2 0 4 1 4 5|M10.500 9h3v5h-3z',
    "bed": 'M3 19v-6h18v6M3 16h18M5 13V7h14v6|M7 9.500h4v3H7z',
    "undo": 'M8 5L4 9l4 4M4 9h9a6 6 0 0 1 0 12H9',
    "clear": 'M14 3l-3 8M7 11h9l2 10H5zM9 21l1-5M13.500 21l-.5-5',
    "undobuild": 'M7 3L3 7l4 4M3 7h7M12 12l8 8|M10 9l5-5 6 6-3 3-3-1-2 2z',
    "hammer": 'M13 11L4 20|M9.500 7L14 2.500l7.500 7-3.500 3.500-3-1.500-2 2z',
    "trash": 'M4 6h16M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7M14 10v7',
    "edit": 'M4 20l1-5L16 4l4 4L9 19zM13 7l4 4',
    "check": 'M4 12l5 6L20 5',
    "close": 'M5 5l14 14M19 5L5 19',
    "star": 'M12 3l2.700 6 6.300.700-4.700 4.300 1.300 6.500L12 17.300 6.400 20.500 7.700 14 3 9.700 9.300 9z',
    "starfull": '|M12 3l2.700 6 6.300.700-4.700 4.300 1.300 6.500L12 17.300 6.400 20.500 7.700 14 3 9.700 9.300 9z',
    "recent": 'M12 3a9 9 0 1 0 9 9 9 9 0 0 0-9-9zM12 7v5l4 2',
    "clearance": 'M3 5h18M3 20c3-2 6 2 9 0s6 2 9 0M12 8v8M9 13l3 3 3-3M9 11l3-3 3 3',
    "arch": 'M3 20C5 4 19 4 21 20M12 8V3M9.500 5L12 2.500 14.500 5',
    "piers": 'M2 6h20M6 6v15M18 6v15M8.500 14h7',
    "vault": 'M2 4h20v4M2 8V4M2 20c0-16 10-16 10 0 0-16 10-16 10 0',
    "warnt": 'M12 3l10 18H2z|M11 9h2v6h-2zM11 16.500h2v2h-2z',
    "craft": 'M4 20h16M7 20v-5h10v5M3 10h18l-3 5H6z|M12 1.500l1.200 2.600 2.600 1.200-2.600 1.200L12 9l-1.200-2.500-2.600-1.200 2.600-1.200z',
    "bag": 'M5 8h14l1 13H4zM8.500 8V6a3.500 3.500 0 0 1 7 0v2|M10 12h4v3h-4z',
    "house": 'M3 11l9-8 9 8M5 10v11h14V10|M10 14h4v7h-4z',
    "down": 'M5 9l7 7 7-7',
    "left": 'M15 5l-7 7 7 7',
    "right": 'M9 5l7 7-7 7',
    "layers": 'M12 3l9 5-9 5-9-5zM3 12.500l9 5 9-5M3 17l9 5 9-5',
    "plan": 'M5 3h14v18H5zM8.500 8h7M8.500 12h7M8.500 16h4',
    "info": 'M12 3l9 9-9 9-9-9zM12 11v5|M11 7.500h2v2h-2z',
    "pointer": 'M6 3l12 10-6 .800 3.500 6-2.500 1.500-3.500-6L6 19z',
    "save": 'M4 4h13l3 3v13H4zM8 20v-7h8v7|M8 4h7v5H8z',
    "search": 'M10 3.500a6.500 6.500 0 1 0 .01 0zM15 15l6 6',
    "copy": 'M8 8h12v12H8zM16 8V4H4v12h4',
    "center": 'M12 3v18|M4 9h16v6H4z',
    "mirror": 'M12 3v18M9 7v10H3zM15 7v10h6z',
    "fill": 'M3 20.500h18M12 11v6M9 14.500l3 3 3-3|M5 4h14v5H5z',
    "space": 'M3 20.500h18M12 13V4.500M8.500 8L12 4.500 15.500 8|M5 15h14v3H5z',
    "ground": 'M3 19h18M3 22h18|M6 8h12v9H6z',
    "stairs": 'M3 20h5v-5h5v-5h5V5h3',
    "variant": 'M9 9h12v12H9z|M3 3h12v4H7v8H3z',
    "pin": 'M12 15v7M8 3h8M9 3v6l-3 3.500V15h12v-2.500L15 9V3|M9 3h6v6l3 3.500V15H6v-2.500L9 9z',
    "lock": 'M8 11V7.500a4 4 0 0 1 8 0V11|M5 10.500h14V21H5z',
    "unlock": 'M5 11h14v9.500H5zM8 11V6.500a4 4 0 0 1 7.700-1.500|M11 14h2v4h-2z',
    "names": 'M3 3h9l9.500 9.500-9 9L3 12z|M6 6h3.500v3.500H6z',
    "terrain": 'M2 19l7-12 4 6 3-4 6 10zM7 11l2 2 2-1',
    "raise": 'M2 20c5 0 5-8 10-8s5 8 10 8M12 9V2M9 5l3-3 3 3',
    "lower": 'M2 12c5 0 5 8 10 8s5-8 10-8M12 3v11M9 11l3 3 3-3',
    "level": 'M2 14h20M5 14v5M19 14v5M12 3v7M9 7l3 3 3-3',
    "smooth": 'M2 15c4-8 7 3 11-3s5 0 9-3M2 20h20',
    "restore": 'M4 12a8 8 0 1 0 3-6M4 3v5h5',
    "ramp": 'M3 19h18V6zM8 11l7-5M12 5l3 1-1 3',
    "area": 'M4 7l9-3 7 6-3 9-11 1zM8 11h7M8 15h6',
    "bank": 'M2 8h8l8 10h4',
    "balance": 'M12 4v16M7 20h10M4 7h16M4 7l-2 6h5zM20 7l-3 6h5z',
    "height": 'M4 21h16M12 17V4M8 8l4-4 4 4',
    "pick": 'M4 20l1-4 9-9 3 3-9 9zM13 5l2-2 6 6-2 2',
    "strength": 'M4 20v-5M10 20v-9M16 20V6M21 20V3',
    "size": 'M4 12a8 8 0 1 0 16 0a8 8 0 1 0-16 0M8 12h8M10 9.500L7.500 12l2.500 2.500M14 9.500l2.500 2.500-2.500 2.500',
    "edge": 'M2 19h5c5 0 5-13 10-13h5',
    "shape": 'M3 3h9v9H3zM11 16a5 5 0 1 0 10 0a5 5 0 1 0-10 0',
    "fullscreen": 'M9 3H3v6M15 3h6v6M9 21H3v-6M15 21h6v-6',
    "shrink": 'M3 9h6V3M21 9h-6V3M3 15h6v6M21 15h-6v6',
}

pieces = {}      # name: (x, y, w, h)
white = []       # pieces that get their colour in the game
svg = []


def put(name, x, y, w, h, body, view=None, tint=True):
    pieces[name] = (x, y, w, h)
    if tint:
        white.append(name)
    vw, vh = view or (w, h)
    svg.append(f'<svg x="{x}" y="{y}" width="{w}" height="{h}" viewBox="0 0 {vw} {vh}" preserveAspectRatio="none">{body}</svg>')


def four(corner):
    """One corner drawing, mirrored into all four corners of a 100 px square."""
    return (f'{corner}<g transform="matrix(-1 0 0 1 100 0)">{corner}</g>'
            f'<g transform="matrix(1 0 0 -1 0 100)">{corner}</g><g transform="matrix(-1 0 0 -1 100 100)">{corner}</g>')


for i, (name, d) in enumerate(ICONS.items()):
    lines, _, solid = d.partition("|")
    body = f'<path d="{lines}" fill="none" stroke="#fff" stroke-width="1.7"/>' if lines else ""
    body += f'<path d="{solid}" fill="#fff"/>' if solid else ""
    # Four rows at the top; what doesn't fit goes beside the person.
    at = (2 + (i % 19) * 52, 2 + (i // 19) * 52) if i < 76 else (172 + (i - 76) % 16 * 52, 640 + (i - 76) // 16 * 52)
    put("icon_" + name, *at, 48, 48, body, (24, 24))

put("frame", 0, 212, 200, 200, four(
    '<g fill="none" stroke="#fff"><path d="M50 6H27l-7 7h-7v7l-7 7V50" stroke-width="1.7"/>'
    '<path d="M50 10.5H31M10.5 50V31" stroke-width=".8" opacity=".6"/><path d="M14 6h8M6 14v8" stroke-width="1.4"/>'
    '<path d="M7.5 2.5l5 5-5 5-5-5z" fill="#fff" stroke="none"/><path d="M19 19l3 0-3 3z" fill="#fff" stroke="none"/></g>'), (100, 100))
put("frame_quiet", 204, 212, 200, 200, four(
    '<path d="M50 6H6V50" fill="none" stroke="#fff" stroke-width="1.3"/><path d="M6 2l4 4-4 4-4-4z" fill="#fff"/>'), (100, 100))
rings = "".join(f'<circle cx="150" cy="150" r="{r}"/>' for r in (40, 70, 74, 110, 146, 149))
put("rings", 408, 212, 300, 300,
    f'<g fill="none" stroke="#fff">{rings}<path d="M150 0V300M0 150H300M44 44L256 256M256 44L44 256"/></g>')


def stone(name, y, top, bottom, shape, line, inner, extra=""):
    put(name, 712, y, 200, 96,
        f'<defs><linearGradient id="{name}" x2="0" y2="1"><stop stop-color="{top}"/><stop offset="1" stop-color="{bottom}"/></linearGradient></defs>'
        f'<path d="{shape}" fill="url(#{name})" stroke="{line}" stroke-width="1.6"/>{inner}{extra}', (100, 48), tint=False)


stone("button_main", 212, "#806a45", "#453b45", "M14 2H86L98 24 86 46H14L2 24z", "#ffcb8b",
      '<path d="M17 6H83M17 42H83" stroke="#ffcb8b" stroke-opacity=".45"/>',
      '<path d="M14 18l5 6-5 6-5-6zM86 18l5 6-5 6-5-6z" fill="#ffcb8b"/>')
stone("button", 312, "#525362", "#3a3b4a", "M1.5 1.5H98.5V46.5H1.5z", "#8f8b76",
      '<path d="M5 5H95V43H5z" fill="none" stroke="#fffbec" stroke-opacity=".12"/>')
stone("button_danger", 412, "#5d3a45", "#3c2c39", "M1.5 1.5H98.5V46.5H1.5z", "#c8595c",
      '<path d="M5 5H95V43H5z" fill="none" stroke="#ffaeae" stroke-opacity=".14"/>')

for name, x, track, line, knob, kx in (("switch_on", 0, "#7a6238", "#dfbd7c", "#ffe3b4", 42), ("switch_off", 116, "#202431", "#73757f", "#8d8f98", 14)):
    put(name, x, 416, 112, 52,
        f'<path d="M8 4H48L55 13 48 22H8L1 13z" fill="{track}" stroke="{line}" stroke-width="1.5"/>'
        f'<path d="M{kx} 2l11 11-11 11-11-11z" fill="{knob}" stroke="#222634" stroke-width="1.5"/>', (56, 26), tint=False)
road = ICONS["road"].split("|")
put("logo", 232, 416, 88, 88,
    '<path d="M22 2l20 20-20 20L2 22z" fill="#2e3042" stroke="#ffcb8b" stroke-width="1.7"/><g transform="translate(10 10)">'
    f'<path d="{road[0]}" fill="none" stroke="#ffcb8b" stroke-width="1.7"/><path d="{road[1]}" fill="#ffcb8b"/></g>', (44, 44), tint=False)
put("compass", 324, 416, 84, 84,
    '<path d="M21 1.500L40.500 21 21 40.500 1.500 21z" fill="#1b202d" fill-opacity=".85" stroke="#ffcb8b" stroke-width="1.5"/>', (42, 42), tint=False)
put("diamond", 80, 632, 24, 24, '<path d="M12 1l11 11-11 11L1 12z" fill="#fff"/>')
put("person", 112, 632, 48, 144,
    '<circle cx="12" cy="7" r="6"/><path d="M4 15.500H20L18.500 41H17.500V72H6.500V41H5.500z"/>'.replace("/>", ' fill="#fff"/>'), (24, 72))
put("fade_down", 2, 632, 8, 64, '<defs><linearGradient id="fd" x2="0" y2="1"><stop stop-color="#fff" stop-opacity="0"/><stop offset="1" stop-color="#fff"/></linearGradient></defs><rect x="-1" width="10" height="64" fill="url(#fd)"/>')
put("fade_right", 12, 632, 64, 8, '<defs><linearGradient id="fr"><stop stop-color="#fff"/><stop offset="1" stop-color="#fff" stop-opacity="0"/></linearGradient></defs><rect y="-1" width="64" height="10" fill="url(#fr)"/>')

with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
    page = Path(tmp) / "sheet.html"
    page.write_text(f'<!DOCTYPE html><style>*{{margin:0;padding:0}}svg{{display:block}}</style><svg width="{W}" height="{H}">{"".join(svg)}</svg>', "utf-8")
    shot = Path(tmp) / "sheet.png"
    subprocess.run([CHROME, "--headless=new", "--disable-gpu", "--hide-scrollbars", "--no-first-run", f"--user-data-dir={tmp}/profile",
                    "--default-background-color=00000000", f"--window-size={W},{H + 200}", f"--screenshot={shot}", page.as_uri()],
                   check=True, timeout=60, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    sheet = np.array(Image.open(shot).convert("RGBA"))[:H, :W].copy()

# The four map views' small pictures: one made-up hill, coloured the way each view colours the map.
pw, ph = 250, 106
rng = np.random.default_rng(11)
yy, xx = np.mgrid[0:ph, 0:pw] / 60.0
hill = np.zeros((ph, pw))
for octave in range(1, 5):
    for _ in range(4):
        ang, phase = rng.uniform(0, 2 * np.pi, 2)
        f = octave * 1.15
        hill += np.sin((xx * np.cos(ang) + yy * np.sin(ang)) * f + phase) / octave ** 1.6
hill = (hill - hill.min()) / (hill.max() - hill.min())
gy, gx = np.gradient(hill)
light = np.clip(0.86 - (gx + gy) * 14, 0.45, 1.25)[..., None]
contour = (np.abs((hill * 14) % 1 - 0.5) > 0.44)[..., None]
steep = np.clip(np.hypot(gx, gy) / 0.034, 0, 1)


def ramp(t, stops):
    pos = [p for p, _ in stops]
    return np.stack([np.interp(t, pos, [c[i] for _, c in stops]) for i in range(3)], -1)


pictures = {
    "view_topo": ramp(hill, [(0, (74, 104, 70)), (0.5, (112, 128, 80)), (1, (156, 136, 100))]),
    "view_slope": ramp(steep, [(0, (68, 176, 96)), (0.4, (200, 190, 74)), (0.7, (232, 152, 62)), (1, (188, 46, 52))]),
    "view_elevation": ramp(hill, [(0, (48, 98, 146)), (0.25, (72, 154, 112)), (0.5, (164, 192, 92)), (0.75, (214, 140, 86)), (1, (238, 232, 224))]),
    "view_resources": ramp(hill, [(0, (74, 78, 86)), (1, (118, 120, 124))]),
}
spots = [((50, 40), 13, (248, 184, 54)), ((120, 74), 17, (118, 214, 88)), ((190, 34), 11, (68, 232, 244)), ((216, 80), 9, (246, 96, 42))]
for (cx, cy), r, c in spots:
    y, x = np.mgrid[0:ph, 0:pw]
    pictures["view_resources"][np.hypot((x - cx) / 1.5, y - cy) + 3 * np.sin(x / 4.0) < r] = c
for i, (name, rgb) in enumerate(pictures.items()):
    x, y = i * (pw + 4), 516
    rgb = np.where(contour, rgb * 0.72, rgb) * light
    sheet[y:y + ph, x:x + pw] = np.dstack([np.clip(rgb, 0, 255), np.full((ph, pw), 255)]).astype(np.uint8)
    pieces[name] = (x, y, pw, ph)

# Clear pixels keep a colour too: the game blends neighbouring pixels when it scales the sheet, and black ones would show as a dark rim.
for name in white:
    x, y, w, h = pieces[name]
    sheet[max(0, y - 2):y + h + 2, max(0, x - 2):x + w + 2, :3] = 255
for name in ("button_main", "button", "button_danger", "switch_on", "switch_off", "logo", "compass"):
    x, y, w, h = pieces[name]
    part = sheet[y:y + h, x:x + w]
    for _ in range(3):
        for axis in (0, 1):
            for step in (1, -1):
                near = np.roll(part, step, axis)
                take = (part[..., 3] == 0) & (part[..., :3].sum(-1) == 0)
                part[take, :3] = near[take, :3]

(ROOT / "art").mkdir(exist_ok=True)
Image.fromarray(sheet).save(ROOT / "art" / "ui-sheet.png", optimize=True)


def title(name):
    return re.sub(r"(?:^|_)([a-z0-9])", lambda m: m.group(1).upper(), name)


art = "".join(f"    public static readonly ArtPiece {title(n)} = new({', '.join(map(str, r))});\n" for n, r in pieces.items() if not n.startswith("icon_"))
icon = "".join(f"    public static readonly ArtPiece {title(n[5:])} = new({', '.join(map(str, r))});\n" for n, r in pieces.items() if n.startswith("icon_"))
(ROOT / "src" / "ArtSheet.cs").write_text(f"""namespace CityPlanner;

// Made by tools/make_ui_sheet.py: change it there.

/// <summary>A piece of art/ui-sheet.png, in its pixels.</summary>
internal readonly record struct ArtPiece(int X, int Y, int W, int H);

internal static class ArtSheet
{{
    public const int Width = {W};
    public const int Height = {H};

{art}}}

internal static class Icon
{{
{icon}}}
""", "utf-8", newline="\n")
print(len(pieces), "pieces")
