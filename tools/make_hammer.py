"""Build the Planner Hammer 3D glTF model and its PBR textures.

Run from the city-planner folder (or anywhere; paths resolve from this file):
    python tools/make_hammer.py

Writes:
    assets/src/planner_hammer.gltf      4-material rigid glTF 2.0 mesh (+Y up, grip at origin)
    textures/hammer_gold.png            antique burnished gold & bronze atlas (512x512)
    textures/hammer_gold_n.png          deep scrollwork, lattice & hammered normal map (green up)
    textures/hammer_gold_mr.png         high-contrast metallicRoughness (G=roughness, B=metallic)
    textures/hammer_iron.png            forged dark iron striking face albedo (512x512)
    textures/hammer_iron_n.png          hammered & scratched iron normal map
    textures/hammer_iron_mr.png         iron metallicRoughness
    textures/hammer_walnut.png          carved dark walnut wood albedo (512x512)
    textures/hammer_walnut_n.png        wood grain & carved groove normal map
    textures/hammer_walnut_mr.png       wood metallicRoughness
    textures/hammer_gem.png             luminous turquoise crystal albedo (256x256)
    textures/hammer_gem_n.png           subtle crystalline facet normal map
    textures/hammer_gem_mr.png          polished gem metallicRoughness
    textures/hammer_gem_e.png           turquoise gem & socket-ring emissive map
"""
import base64
import json
import math
import struct
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

MOD_DIR = Path(__file__).resolve().parent.parent


# --- Math & Mesh Builders ---

def v_sub(a, b):
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def v_cross(a, b):
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def v_norm(v):
    l = math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2])
    return (v[0] / l, v[1] / l, v[2] / l) if l > 1e-9 else (0.0, 1.0, 0.0)


def remap_uv(u, v, uv_rect):
    u0, v0, u1, v1 = uv_rect
    return (u0 + u * (u1 - u0), v0 + v * (v1 - v0))


class MeshPart:
    def __init__(self, name):
        self.name = name
        self.pos = []
        self.nrm = []
        self.uv = []
        self.idx = []

    def add_quad_flat(self, p0, p1, p2, p3, uv0=(0, 0), uv1=(1, 0), uv2=(1, 1), uv3=(0, 1)):
        n = v_norm(v_cross(v_sub(p1, p0), v_sub(p2, p0)))
        b = len(self.pos)
        for p, t in ((p0, uv0), (p1, uv1), (p2, uv2), (p3, uv3)):
            self.pos.append(p)
            self.nrm.append(n)
            self.uv.append(t)
        self.idx.extend([b, b + 1, b + 2, b, b + 2, b + 3])

    def add_tri_flat(self, p0, p1, p2, uv0=(0, 0), uv1=(1, 0), uv2=(0.5, 1)):
        n = v_norm(v_cross(v_sub(p1, p0), v_sub(p2, p0)))
        b = len(self.pos)
        for p, t in ((p0, uv0), (p1, uv1), (p2, uv2)):
            self.pos.append(p)
            self.nrm.append(n)
            self.uv.append(t)
        self.idx.extend([b, b + 1, b + 2])

    def add_quad_outward(self, p0, p1, p2, p3, outward_hint, uv0=(0, 0), uv1=(1, 0), uv2=(1, 1), uv3=(0, 1)):
        n = v_cross(v_sub(p1, p0), v_sub(p2, p0))
        if n[0] * outward_hint[0] + n[1] * outward_hint[1] + n[2] * outward_hint[2] < 0:
            self.add_quad_flat(p0, p3, p2, p1, uv0, uv3, uv2, uv1)
        else:
            self.add_quad_flat(p0, p1, p2, p3, uv0, uv1, uv2, uv3)

    def add_tri_outward(self, p0, p1, p2, outward_hint, uv0=(0, 0), uv1=(1, 0), uv2=(0.5, 1)):
        n = v_cross(v_sub(p1, p0), v_sub(p2, p0))
        if n[0] * outward_hint[0] + n[1] * outward_hint[1] + n[2] * outward_hint[2] < 0:
            self.add_tri_flat(p0, p2, p1, uv0, uv2, uv1)
        else:
            self.add_tri_flat(p0, p1, p2, uv0, uv1, uv2)

    def add_box(self, cx, cy, cz, hx, hy, hz, uv_rect=(0.0, 0.0, 1.0, 1.0), side_x_rect=None):
        faces = [
            ((1, 0, 0), (0, 0, -1), (0, 1, 0)),
            ((-1, 0, 0), (0, 0, 1), (0, 1, 0)),
            ((0, 0, 1), (1, 0, 0), (0, 1, 0)),
            ((0, 0, -1), (-1, 0, 0), (0, 1, 0)),
            ((0, 1, 0), (1, 0, 0), (0, 0, -1)),
            ((0, -1, 0), (1, 0, 0), (0, 0, 1)),
        ]
        c = (cx, cy, cz)
        h = (hx, hy, hz)
        for n, t, b_vec in faces:
            rect = side_x_rect if (side_x_rect is not None and abs(n[0]) > 0.5) else uv_rect
            pts = []
            uvs = []
            for su, sv in ((-1, -1), (1, -1), (1, 1), (-1, 1)):
                pts.append(tuple(c[i] + h[i] * (n[i] + su * t[i] + sv * b_vec[i]) for i in range(3)))
                uvs.append(remap_uv(0.5 + su * 0.5, 0.5 - sv * 0.5, rect))
            self.add_quad_flat(pts[0], pts[1], pts[2], pts[3], uvs[0], uvs[1], uvs[2], uvs[3])

    def add_beveled_boss(self, side_x, cy, cz, outer_r, inner_r, depth, uv_rect=(0.5, 0.5, 1.0, 1.0)):
        """Raised faceted diamond boss on +/-X cheek of the central hammer block."""
        s = 1.0 if side_x >= 0 else -1.0
        x0 = side_x
        x1 = side_x + s * depth
        outer = [
            (x0, cy, cz - outer_r),
            (x0, cy + outer_r, cz),
            (x0, cy, cz + outer_r),
            (x0, cy - outer_r, cz),
        ]
        inner = [
            (x1, cy, cz - inner_r),
            (x1, cy + inner_r, cz),
            (x1, cy, cz + inner_r),
            (x1, cy - inner_r, cz),
        ]
        for i in range(4):
            j = (i + 1) % 4
            mid_y = 0.5 * (outer[i][1] + outer[j][1]) - cy
            mid_z = 0.5 * (outer[i][2] + outer[j][2]) - cz
            hint = (s * 0.5, mid_y, mid_z)
            self.add_quad_outward(
                outer[i], outer[j], inner[j], inner[i], hint,
                remap_uv(0.15, 0.15, uv_rect), remap_uv(0.85, 0.15, uv_rect),
                remap_uv(0.75, 0.85, uv_rect), remap_uv(0.25, 0.85, uv_rect),
            )
        tip = (x1 + s * depth * 0.55, cy, cz)
        for i in range(4):
            j = (i + 1) % 4
            self.add_tri_outward(
                inner[i], inner[j], tip, (s, 0.0, 0.0),
                remap_uv(0.3, 0.3, uv_rect), remap_uv(0.7, 0.3, uv_rect), remap_uv(0.5, 0.7, uv_rect),
            )

    def add_lathe_y(self, profile, segs=16, flute_amp=0.0, flute_count=8, flute_y_range=None,
                    smooth=True, cap_bottom=True, cap_top=True, uv_rect=(0.0, 0.0, 1.0, 1.0)):
        """Revolve (y, radius) profile around the Y axis."""
        rings = []
        y_min = profile[0][0]
        y_max = profile[-1][0]
        y_span = max(1e-6, y_max - y_min)
        for y, r in profile:
            ring = []
            for k in range(segs + 1):
                ang = 2.0 * math.pi * k / segs
                rr = r
                if flute_amp > 0.0 and flute_y_range is not None:
                    fy0, fy1 = flute_y_range
                    if fy0 <= y <= fy1:
                        t = math.sin(math.pi * (y - fy0) / (fy1 - fy0))
                        rr += flute_amp * t * math.cos(flute_count * ang)
                u, v = remap_uv(k / segs, (y - y_min) / y_span, uv_rect)
                ring.append((rr * math.cos(ang), y, rr * math.sin(ang), u, v))
            rings.append(ring)

        if smooth:
            base = len(self.pos)
            n_r = len(rings)
            stride = segs + 1
            for ri in range(n_r):
                for ki in range(stride):
                    x, y, z, u, v = rings[ri][ki]
                    ang = 2.0 * math.pi * ki / segs
                    r_prev = rings[max(0, ri - 1)][ki]
                    r_next = rings[min(n_r - 1, ri + 1)][ki]
                    dy = r_next[1] - r_prev[1]
                    dr = math.hypot(r_next[0], r_next[2]) - math.hypot(r_prev[0], r_prev[2])
                    nx = dy * math.cos(ang)
                    ny = -dr
                    nz = dy * math.sin(ang)
                    if r_next[1] < r_prev[1]:
                        nx, ny, nz = -nx, -ny, -nz
                    self.pos.append((x, y, z))
                    self.nrm.append(v_norm((nx, ny, nz)))
                    self.uv.append((u, v))
            for ri in range(n_r - 1):
                for ki in range(segs):
                    a = base + ri * stride + ki
                    b = a + 1
                    c = a + stride + 1
                    d = a + stride
                    self.idx.extend([a, d, c, a, c, b])
        else:
            for ri in range(len(rings) - 1):
                for ki in range(segs):
                    p0 = rings[ri][ki][:3]
                    p1 = rings[ri][ki + 1][:3]
                    p2 = rings[ri + 1][ki + 1][:3]
                    p3 = rings[ri + 1][ki][:3]
                    uv0 = rings[ri][ki][3:]
                    uv1 = rings[ri][ki + 1][3:]
                    uv2 = rings[ri + 1][ki + 1][3:]
                    uv3 = rings[ri + 1][ki][3:]
                    self.add_quad_flat(p0, p3, p2, p1, uv0, uv3, uv2, uv1)

        if cap_bottom and profile[0][1] > 1e-5:
            cy = profile[0][0]
            center = (0.0, cy, 0.0)
            for ki in range(segs):
                p0 = rings[0][ki][:3]
                p1 = rings[0][ki + 1][:3]
                self.add_tri_outward(
                    center, p0, p1, (0.0, -1.0, 0.0),
                    remap_uv(0.5, 0.5, uv_rect),
                    remap_uv(0.5 + 0.45 * math.cos(2 * math.pi * ki / segs), 0.5 + 0.45 * math.sin(2 * math.pi * ki / segs), uv_rect),
                    remap_uv(0.5 + 0.45 * math.cos(2 * math.pi * (ki + 1) / segs), 0.5 + 0.45 * math.sin(2 * math.pi * (ki + 1) / segs), uv_rect),
                )
        if cap_top and profile[-1][1] > 1e-5:
            cy = profile[-1][0]
            center = (0.0, cy, 0.0)
            for ki in range(segs):
                p0 = rings[-1][ki][:3]
                p1 = rings[-1][ki + 1][:3]
                self.add_tri_outward(
                    center, p1, p0, (0.0, 1.0, 0.0),
                    remap_uv(0.5, 0.5, uv_rect),
                    remap_uv(0.5 + 0.45 * math.cos(2 * math.pi * (ki + 1) / segs), 0.5 + 0.45 * math.sin(2 * math.pi * (ki + 1) / segs), uv_rect),
                    remap_uv(0.5 + 0.45 * math.cos(2 * math.pi * ki / segs), 0.5 + 0.45 * math.sin(2 * math.pi * ki / segs), uv_rect),
                )

    def add_octagonal_head_z(self, cy, z_profile, segs=8, phase=math.pi / 8.0,
                             cap_neg=True, cap_pos=True, ring_uv_rects=None, cap_uv_rect=(0.0, 0.0, 1.0, 1.0)):
        """Faceted octagonal prism along the Z axis centered at (0, cy, z)."""
        rings = []
        z0 = z_profile[0][0]
        z1 = z_profile[-1][0]
        z_span = max(1e-6, abs(z1 - z0))
        for z, rx, ry in z_profile:
            ring = []
            for k in range(segs + 1):
                ang = phase + 2.0 * math.pi * k / segs
                ring.append((rx * math.cos(ang), cy + ry * math.sin(ang), z, k / segs, (z - z0) / z_span))
            rings.append(ring)

        for ri in range(len(rings) - 1):
            rect = ring_uv_rects[ri] if ring_uv_rects is not None else cap_uv_rect
            for ki in range(segs):
                p0 = rings[ri][ki][:3]
                p1 = rings[ri][ki + 1][:3]
                p2 = rings[ri + 1][ki + 1][:3]
                p3 = rings[ri + 1][ki][:3]
                u0, u1 = ki / segs, (ki + 1) / segs
                uv0 = remap_uv(u0, 0.0, rect)
                uv1 = remap_uv(u1, 0.0, rect)
                uv2 = remap_uv(u1, 1.0, rect)
                uv3 = remap_uv(u0, 1.0, rect)
                mx = 0.25 * (p0[0] + p1[0] + p2[0] + p3[0])
                my = 0.25 * (p0[1] + p1[1] + p2[1] + p3[1]) - cy
                self.add_quad_outward(p0, p1, p2, p3, (mx, my, 0.0), uv0, uv1, uv2, uv3)

        if cap_neg and z_profile[0][1] > 1e-5:
            cz = z_profile[0][0]
            center = (0.0, cy, cz)
            for ki in range(segs):
                p0 = rings[0][ki][:3]
                p1 = rings[0][ki + 1][:3]
                a0 = phase + 2.0 * math.pi * ki / segs
                a1 = phase + 2.0 * math.pi * (ki + 1) / segs
                self.add_tri_outward(
                    center, p1, p0, (0.0, 0.0, -1.0),
                    remap_uv(0.5, 0.5, cap_uv_rect),
                    remap_uv(0.5 + 0.45 * math.cos(a1), 0.5 + 0.45 * math.sin(a1), cap_uv_rect),
                    remap_uv(0.5 + 0.45 * math.cos(a0), 0.5 + 0.45 * math.sin(a0), cap_uv_rect),
                )
        if cap_pos and z_profile[-1][1] > 1e-5:
            cz = z_profile[-1][0]
            center = (0.0, cy, cz)
            for ki in range(segs):
                p0 = rings[-1][ki][:3]
                p1 = rings[-1][ki + 1][:3]
                a0 = phase + 2.0 * math.pi * ki / segs
                a1 = phase + 2.0 * math.pi * (ki + 1) / segs
                self.add_tri_outward(
                    center, p0, p1, (0.0, 0.0, 1.0),
                    remap_uv(0.5, 0.5, cap_uv_rect),
                    remap_uv(0.5 + 0.45 * math.cos(a0), 0.5 + 0.45 * math.sin(a0), cap_uv_rect),
                    remap_uv(0.5 + 0.45 * math.cos(a1), 0.5 + 0.45 * math.sin(a1), cap_uv_rect),
                )

    def add_dome(self, cx, cy, cz, rx, ry, rz, lat_segs=8, lon_segs=16, flip_y=False):
        """Smooth elliptical cabochon dome (pointing +Y, or -Y if flip_y=True)."""
        base = len(self.pos)
        sign = -1.0 if flip_y else 1.0
        stride = lon_segs + 1
        for i in range(lat_segs + 1):
            phi = (math.pi * 0.5) * (i / lat_segs)
            cp = math.cos(phi)
            sp = math.sin(phi)
            for j in range(stride):
                theta = 2.0 * math.pi * j / lon_segs
                ct = math.cos(theta)
                st = math.sin(theta)
                px = cx + rx * cp * ct
                py = cy + sign * ry * sp
                pz = cz + rz * cp * st
                nx = cp * ct / max(rx, 1e-5)
                ny = sign * sp / max(ry, 1e-5)
                nz = cp * st / max(rz, 1e-5)
                self.pos.append((px, py, pz))
                self.nrm.append(v_norm((nx, ny, nz)))
                self.uv.append((0.5 + 0.45 * cp * ct, 0.5 + 0.45 * cp * st))
        for i in range(lat_segs):
            for j in range(lon_segs):
                a = base + i * stride + j
                b = a + 1
                c = a + stride + 1
                d = a + stride
                if not flip_y:
                    self.idx.extend([a, d, c, a, c, b])
                else:
                    self.idx.extend([a, c, d, a, b, c])

    def add_torus_y(self, cy, major_r, minor_r, major_segs=24, minor_segs=10):
        """Smooth circular glowing ring around the Y axis at height cy."""
        base = len(self.pos)
        stride = minor_segs + 1
        for i in range(major_segs + 1):
            u = i / major_segs
            theta = 2.0 * math.pi * u
            ct, st = math.cos(theta), math.sin(theta)
            for j in range(stride):
                v = j / minor_segs
                phi = 2.0 * math.pi * v
                cp, sp = math.cos(phi), math.sin(phi)
                rr = major_r + minor_r * cp
                px = rr * ct
                py = cy + minor_r * sp
                pz = rr * st
                nx = cp * ct
                ny = sp
                nz = cp * st
                self.pos.append((px, py, pz))
                self.nrm.append(v_norm((nx, ny, nz)))
                # Map ring cleanly onto the bright inner core of the gem texture
                self.uv.append((0.5 + 0.28 * math.cos(theta), 0.5 + 0.28 * math.sin(theta)))
        for i in range(major_segs):
            for j in range(minor_segs):
                a = base + i * stride + j
                b = a + 1
                c = a + stride + 1
                d = a + stride
                self.idx.extend([a, c, d, a, b, c])


def build_hammer_parts():
    gold = MeshPart("gold_head")
    iron = MeshPart("iron_face")
    wood = MeshPart("walnut_shaft")
    gem = MeshPart("teal_gem")

    # Gold texture atlas quadrants (512x512):
    #   UV_SCROLL : top-left (0.0..0.5, 0.0..0.5)     ornate scrollwork medallion cheek panel
    #   UV_LATTICE: top-right (0.5..1.0, 0.0..0.5)    carved braided diamond-lattice neck band
    #   UV_HAMMER : bottom-left (0.0..0.5, 0.5..1.0)  hand-hammered worn gold facets & edge wear
    #   UV_FLUTE  : bottom-right (0.5..1.0, 0.5..1.0) fluted brass collar & pommel trim
    UV_SCROLL = (0.01, 0.01, 0.49, 0.49)
    UV_LATTICE = (0.51, 0.01, 0.99, 0.49)
    UV_HAMMER = (0.01, 0.51, 0.49, 0.99)
    UV_FLUTE = (0.51, 0.51, 0.99, 0.99)

    head_cy = 0.326

    # 1. Central ornate gilded block (cheeks use UV_SCROLL, top/bottom use UV_HAMMER)
    gold.add_box(0.0, head_cy, 0.0, 0.062, 0.066, 0.055, uv_rect=UV_HAMMER, side_x_rect=UV_SCROLL)
    for s in (-1.0, 1.0):
        # Outer square border frame slightly proud of the block
        gold.add_box(s * 0.0635, head_cy + 0.056, 0.0, 0.005, 0.009, 0.053, uv_rect=UV_HAMMER)
        gold.add_box(s * 0.0635, head_cy - 0.056, 0.0, 0.005, 0.009, 0.053, uv_rect=UV_HAMMER)
        gold.add_box(s * 0.0635, head_cy, 0.046, 0.005, 0.053, 0.008, uv_rect=UV_HAMMER)
        gold.add_box(s * 0.0635, head_cy, -0.046, 0.005, 0.053, 0.008, uv_rect=UV_HAMMER)
        # Raised faceted diamond boss medallion on each cheek
        gold.add_beveled_boss(s * 0.062, head_cy, 0.0, 0.036, 0.018, 0.011, uv_rect=UV_HAMMER)

    # 2. Octagonal gilded side barrels & chunky beveled striking heads along +/-Z
    z_profile = [
        (-0.128, 0.058, 0.060),  # 0: front chamfer edge (-Z)
        (-0.120, 0.072, 0.074),  # 1: full octagonal head rim
        (-0.094, 0.072, 0.074),  # 2: back of striking cap
        (-0.086, 0.060, 0.062),  # 3: step into engraved collar band
        (-0.054, 0.058, 0.060),  # 4: meets central block
    ]
    # Segment 0-1: chamfer (hammered), 1-2: outer head (hammered), 2-3: step (hammered), 3-4: neck band (lattice!)
    gold.add_octagonal_head_z(
        head_cy, z_profile, segs=8, cap_neg=True, cap_pos=False,
        ring_uv_rects=[UV_HAMMER, UV_HAMMER, UV_HAMMER, UV_LATTICE],
        cap_uv_rect=UV_HAMMER,
    )

    z_profile_pos = [(-z, rx, ry) for (z, rx, ry) in reversed(z_profile)]
    gold.add_octagonal_head_z(
        head_cy, z_profile_pos, segs=8, cap_neg=False, cap_pos=True,
        ring_uv_rects=[UV_LATTICE, UV_HAMMER, UV_HAMMER, UV_HAMMER],
        cap_uv_rect=UV_HAMMER,
    )

    # 3. Recessed dark forged iron striking plates on +Z and -Z ends
    iron_neg = [
        (-0.133, 0.050, 0.052),
        (-0.126, 0.056, 0.058),
    ]
    iron.add_octagonal_head_z(head_cy, iron_neg, segs=8, cap_neg=True, cap_pos=False)
    iron_pos = [(-z, rx, ry) for (z, rx, ry) in reversed(iron_neg)]
    iron.add_octagonal_head_z(head_cy, iron_pos, segs=8, cap_neg=False, cap_pos=True)

    # 4. Turned gold neck collar framing the glowing socket ring (Y = 0.218..0.262)
    # Lower gold rim below the glowing socket ring
    collar_lower = [
        (0.216, 0.031),
        (0.221, 0.038),
        (0.230, 0.039),
        (0.234, 0.033),
    ]
    gold.add_lathe_y(collar_lower, segs=18, smooth=True, uv_rect=UV_FLUTE)
    # Upper gold socket flange tucked right against the underside of the head block
    collar_upper = [
        (0.249, 0.034),
        (0.253, 0.043),
        (0.260, 0.046),
        (0.263, 0.042),
    ]
    gold.add_lathe_y(collar_upper, segs=18, smooth=True, uv_rect=UV_FLUTE)

    # 5. Raised gold bezel on crown (+Y) cradling the turquoise cabochon gem
    bezel_profile = [
        (0.391, 0.042),
        (0.398, 0.041),
        (0.405, 0.037),
        (0.407, 0.033),
    ]
    b_start = len(gold.pos)
    gold.add_lathe_y(bezel_profile, segs=18, smooth=True, cap_bottom=False, cap_top=True, uv_rect=UV_FLUTE)
    for i in range(b_start, len(gold.pos)):
        x, y, z = gold.pos[i]
        gold.pos[i] = (x * 0.88, y, z * 1.15)

    # 6. Ornate turned gold pommel cap at bottom of handle (Y = -0.222..-0.170)
    pommel_profile = [
        (-0.222, 0.022),
        (-0.218, 0.030),
        (-0.208, 0.036),
        (-0.197, 0.033),
        (-0.190, 0.037),
        (-0.181, 0.031),
        (-0.170, 0.024),
    ]
    gold.add_lathe_y(pommel_profile, segs=18, smooth=True, uv_rect=UV_FLUTE)

    # 7. Carved dark walnut wooden shaft (Y = -0.176..+0.222, grip at Y=0)
    shaft_profile = [
        (-0.176, 0.023),
        (-0.145, 0.0215),
        (-0.095, 0.0205),
        (-0.040, 0.0210),
        (0.015, 0.0220),
        (0.060, 0.0235),
        (0.074, 0.0280),  # sculpted mid-grip collar bead
        (0.088, 0.0245),
        (0.115, 0.0265),
        (0.155, 0.0325),  # flared carved upper swell
        (0.190, 0.0345),
        (0.208, 0.0330),
        (0.222, 0.0300),
    ]
    wood.add_lathe_y(
        shaft_profile,
        segs=18,
        flute_amp=0.0026,
        flute_count=8,
        flute_y_range=(0.092, 0.208),
        smooth=True,
    )

    # 8. Luminous turquoise-teal crystal elements:
    #    - Crown cabochon dome (+Y top of head)
    #    - Glowing circular socket ring wrapping around the underside socket (-Y side of head, where shaft enters!)
    #    - Matching glowing circular bezel accent right on the underside of the head block around the socket
    #    - Pommel accent gem (-Y bottom tip of handle)
    gem.add_dome(0.0, 0.402, 0.0, 0.031, 0.028, 0.041, lat_segs=8, lon_segs=18, flip_y=False)
    # Prominent glowing circular socket collar ring (between lower & upper gold collar rims)
    gem.add_torus_y(cy=0.242, major_r=0.038, minor_r=0.0095, major_segs=24, minor_segs=10)
    # Second wider recessed glow ring hugging the underside of the hammer head right around the socket entrance
    gem.add_torus_y(cy=0.258, major_r=0.047, minor_r=0.0055, major_segs=24, minor_segs=8)
    # Pommel tip gem
    gem.add_dome(0.0, -0.220, 0.0, 0.019, 0.017, 0.019, lat_segs=6, lon_segs=16, flip_y=True)

    return [gold, iron, wood, gem]


def write_gltf(parts, out_path):
    buf = bytearray()
    views = []
    accessors = []
    primitives = []
    materials = []

    def add_view(data, target=None):
        while len(buf) % 4:
            buf.append(0)
        v = {"buffer": 0, "byteOffset": len(buf), "byteLength": len(data)}
        if target:
            v["target"] = target
        buf.extend(data)
        views.append(v)
        return len(views) - 1

    for i, p in enumerate(parts):
        materials.append({"name": p.name})
        a0 = len(accessors)
        accessors.append({
            "bufferView": add_view(b"".join(struct.pack("<3f", *v) for v in p.pos), 34962),
            "componentType": 5126,
            "count": len(p.pos),
            "type": "VEC3",
            "min": [min(v[k] for v in p.pos) for k in range(3)],
            "max": [max(v[k] for v in p.pos) for k in range(3)],
        })
        accessors.append({
            "bufferView": add_view(b"".join(struct.pack("<3f", *v) for v in p.nrm), 34962),
            "componentType": 5126,
            "count": len(p.nrm),
            "type": "VEC3",
        })
        accessors.append({
            "bufferView": add_view(b"".join(struct.pack("<2f", *v) for v in p.uv), 34962),
            "componentType": 5126,
            "count": len(p.uv),
            "type": "VEC2",
        })
        accessors.append({
            "bufferView": add_view(struct.pack(f"<{len(p.idx)}H", *p.idx), 34963),
            "componentType": 5123,
            "count": len(p.idx),
            "type": "SCALAR",
        })
        primitives.append({
            "attributes": {"POSITION": a0, "NORMAL": a0 + 1, "TEXCOORD_0": a0 + 2},
            "indices": a0 + 3,
            "material": i,
        })

    doc = {
        "asset": {"version": "2.0", "generator": "city-planner/tools/make_hammer.py"},
        "scene": 0,
        "scenes": [{"nodes": [0]}],
        "nodes": [{"mesh": 0, "name": "planner_hammer"}],
        "meshes": [{"primitives": primitives}],
        "materials": materials,
        "accessors": accessors,
        "bufferViews": views,
        "buffers": [{
            "byteLength": len(buf),
            "uri": "data:application/octet-stream;base64," + base64.b64encode(bytes(buf)).decode("ascii"),
        }],
    }
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(doc), encoding="utf-8")


# --- High-Detail Procedural PBR Texture Generators (512x512 & 256x256) ---

def hash2(ix, iy):
    n = math.sin(ix * 127.1 + iy * 311.7) * 43758.5453123
    return n - math.floor(n)


def vnoise(x, y):
    ix, iy = math.floor(x), math.floor(y)
    fx, fy = x - ix, y - iy
    ux = fx * fx * (3.0 - 2.0 * fx)
    uy = fy * fy * (3.0 - 2.0 * fy)
    a = hash2(ix, iy)
    b = hash2(ix + 1, iy)
    c = hash2(ix, iy + 1)
    d = hash2(ix + 1, iy + 1)
    return a + (b - a) * ux + (c - a) * uy + (a - b - c + d) * ux * uy


def fbm(x, y, octaves=4):
    val, amp, freq = 0.0, 0.5, 1.0
    for _ in range(octaves):
        val += amp * vnoise(x * freq, y * freq)
        freq *= 2.0
        amp *= 0.5
    return val


def clamp01(x):
    return 0.0 if x < 0.0 else (1.0 if x > 1.0 else x)


def height_img_to_normal(h_img, strength=5.0):
    """Convert an L-mode height image (0..255) to an OpenGL/glTF tangent-space normal map (green up)."""
    w, h = h_img.size
    hp = h_img.load()
    out = Image.new("RGBA", (w, h))
    op = out.load()
    for y in range(h):
        ym = (y - 1) % h
        yp = (y + 1) % h
        for x in range(w):
            xm = (x - 1) % w
            xp = (x + 1) % w
            dx = (hp[xp, y] - hp[xm, y]) / 255.0 * strength
            dy = (hp[x, yp] - hp[x, ym]) / 255.0 * strength
            nx, ny, nz = v_norm((-dx, dy, 1.0))
            op[x, y] = (
                int(round((nx * 0.5 + 0.5) * 255)),
                int(round((ny * 0.5 + 0.5) * 255)),
                int(round((nz * 0.5 + 0.5) * 255)),
                255,
            )
    return out


def build_gold_atlas(tex_dir):
    """512x512 4-quadrant antique gold & bronze atlas:
    TL: Ornate scrollwork panel   TR: Carved diamond-lattice band
    BL: Hand-hammered worn gold   BR: Fluted turned brass trim
    """
    S = 512
    Q = 256
    h_img = Image.new("L", (S, S), 140)
    d = ImageDraw.Draw(h_img)

    # --- Quadrant TL (0..256, 0..256): Ornate recessed scrollwork panel ---
    # Deep recessed inner border
    d.rectangle([0, 0, Q - 1, Q - 1], fill=175)
    d.rectangle([14, 14, Q - 15, Q - 15], fill=70)
    d.rectangle([22, 22, Q - 23, Q - 23], fill=135)
    d.rectangle([30, 30, Q - 31, Q - 31], fill=75)
    # Raised corner scrollwork flourishes & C-curls
    cx, cy = Q // 2, Q // 2
    for sx in (-1, 1):
        for sy in (-1, 1):
            # Curved tendrils radiating into corners
            pts = []
            for t_i in range(28):
                t = t_i / 27.0
                ang = t * math.pi * 1.45
                r = 34.0 + 48.0 * (1.0 - t * 0.68)
                px = cx + sx * (24 + 54 * t + 18 * math.cos(ang))
                py = cy + sy * (24 + 54 * t + 18 * math.sin(ang))
                pts.append((px, py))
            d.line(pts, fill=235, width=9)
            # Corner rosette bead
            rx, ry = cx + sx * 82, cy + sy * 82
            d.ellipse([rx - 14, ry - 14, rx + 14, ry + 14], fill=230, outline=55, width=4)
            # Mid-edge scroll curls
            mx, my = cx + sx * 76, cy + sy * 30
            d.arc([mx - 22, my - 22, mx + 22, my + 22], 0, 270, fill=225, width=7)
            mx2, my2 = cx + sx * 30, cy + sy * 76
            d.arc([mx2 - 22, my2 - 22, mx2 + 22, my2 + 22], 90, 360, fill=225, width=7)
    # Center framed diamond halo (sits around the 3D diamond boss!)
    diamond_outer = [(cx, cy - 82), (cx + 82, cy), (cx, cy + 82), (cx - 82, cy)]
    diamond_inner = [(cx, cy - 66), (cx + 66, cy), (cx, cy + 66), (cx - 66, cy)]
    d.polygon(diamond_outer, fill=235, outline=45)
    d.polygon(diamond_inner, fill=90, outline=220)

    # --- Quadrant TR (256..512, 0..256): Carved braided diamond-lattice neck band (drawn isolated so nothing bleeds into TL) ---
    tr_img = Image.new("L", (Q, Q), 75)
    td = ImageDraw.Draw(tr_img)
    td.rectangle([0, 0, Q - 1, 20], fill=225)
    td.rectangle([0, 20, Q - 1, 28], fill=55)
    td.rectangle([0, Q - 28, Q - 1, Q - 20], fill=55)
    td.rectangle([0, Q - 20, Q - 1, Q - 1], fill=225)
    step = 42
    for offset in range(-Q, Q * 2, step):
        td.line([(offset, 26), (offset + Q, Q - 26)], fill=235, width=12)
        td.line([(offset + Q, 26), (offset, Q - 26)], fill=235, width=12)
        td.line([(offset, 26), (offset + Q, Q - 26)], fill=125, width=3)
        td.line([(offset + Q, 26), (offset, Q - 26)], fill=125, width=3)
    for gx in range(21, Q, step):
        for gy in range(64, Q - 40, step):
            td.ellipse([gx - 7, gy - 7, gx + 7, gy + 7], fill=220, outline=50, width=2)
    h_img.paste(tr_img, (Q, 0))

    # --- Quadrant BL (0..256, 256..512): Hand-hammered gold with soft forged dimples, bevel wear & fine scratches ---
    bl_img = Image.new("L", (Q, Q), 165)
    bd = ImageDraw.Draw(bl_img)
    for i in range(110):
        hx = int(12 + hash2(i * 3.1, 1.7) * (Q - 24))
        hy = int(12 + hash2(i * 5.3, 9.1) * (Q - 24))
        rad = int(8 + hash2(i * 7.7, 2.3) * 16)
        val = int(120 + hash2(i * 2.1, 6.4) * 78)
        bd.ellipse([hx - rad, hy - rad, hx + rad, hy + rad], fill=val)
    bl_img = bl_img.filter(ImageFilter.GaussianBlur(5.0))
    bd = ImageDraw.Draw(bl_img)
    bd.rectangle([6, 6, Q - 7, Q - 7], outline=238, width=10)
    bd.rectangle([16, 16, Q - 17, Q - 17], outline=85, width=4)
    for i in range(28):
        sx0 = int(14 + hash2(i * 11.3, 4.1) * (Q - 28))
        sy0 = int(14 + hash2(i * 8.9, 3.7) * (Q - 28))
        ang = hash2(i * 4.7, 12.1) * math.pi * 2
        ln = 16 + hash2(i * 6.1, 7.3) * 44
        bd.line([(sx0, sy0), (sx0 + math.cos(ang) * ln, sy0 + math.sin(ang) * ln)], fill=68, width=2)
    h_img.paste(bl_img, (0, Q))

    # --- Quadrant BR (256..512, 256..512): Fluted turned gold collar & pommel ---
    d.rectangle([Q, Q, S - 1, S - 1], fill=150)
    # Vertical flutes around circumference
    for fx in range(Q, S, 16):
        d.rectangle([fx, Q, fx + 8, S - 1], fill=225)
        d.rectangle([fx + 8, Q, fx + 15, S - 1], fill=75)
    # Horizontal decorative ring beads
    for fy in (Q + 22, Q + 124, S - 28):
        d.rectangle([Q, fy - 10, S - 1, fy + 10], fill=240)
        d.line([(Q, fy - 11), (S - 1, fy - 11)], fill=55, width=3)
        d.line([(Q, fy + 11), (S - 1, fy + 11)], fill=55, width=3)

    # Soften sharp vector edges slightly so normals bevel smoothly!
    h_img = h_img.filter(ImageFilter.GaussianBlur(1.4))

    # Combine with fine hammered micro-noise into Albedo, Normal, and MetallicRoughness
    hp = h_img.load()
    albedo = Image.new("RGBA", (S, S))
    mr = Image.new("RGBA", (S, S))
    ap = albedo.load()
    mp = mr.load()

    for y in range(S):
        v = y / S
        for x in range(S):
            u = x / S
            base_h = hp[x, y] / 255.0
            micro = fbm(u * 26.0, v * 26.0, 3)
            patina = fbm(u * 10.0 + 4.3, v * 10.0 + 2.1, 3)
            h = clamp01(base_h * 0.86 + micro * 0.14)
            hp[x, y] = int(round(h * 255))

            # Strong antique gold -> deep dark oxidized bronze crevice ramp
            # Crevices (h < 0.42): dark umber-bronze patina; ridges (h > 0.7): bright warm burnished gold
            t = clamp01((h - 0.18) / 0.78)
            t_hi = t ** 1.35
            r = 68 + 180 * t_hi - 18 * (1.0 - patina) * (1.0 - t)
            g = 46 + 156 * t_hi - 16 * (1.0 - patina) * (1.0 - t)
            b = 14 + 78 * (t ** 2.0) + 12 * patina * (1.0 - t)
            ap[x, y] = (
                max(0, min(255, int(round(r)))),
                max(0, min(255, int(round(g)))),
                max(0, min(255, int(round(b)))),
                255,
            )

            # High-contrast roughness: shiny polished gold on raised relief, dusty matte bronze in grooves
            rough = clamp01(0.76 - 0.56 * t + (micro - 0.5) * 0.12)
            metal = clamp01(0.55 + 0.43 * t)
            mp[x, y] = (0, int(round(rough * 255)), int(round(metal * 255)), 255)

    albedo.save(tex_dir / "hammer_gold.png")
    height_img_to_normal(h_img, strength=6.5).save(tex_dir / "hammer_gold_n.png")
    mr.save(tex_dir / "hammer_gold_mr.png")


def build_iron_textures(tex_dir):
    """512x512 forged dark iron striking faces with hammer dimples, bevel wear, and cross scratches."""
    S = 512
    h_img = Image.new("L", (S, S), 145)
    d = ImageDraw.Draw(h_img)

    # Soft hammered anvil pockmarks (blurred softly before crisp scratches)
    for i in range(180):
        hx = int(hash2(i * 3.7, 1.9) * S)
        hy = int(hash2(i * 6.1, 4.3) * S)
        rad = int(12 + hash2(i * 2.3, 8.7) * 26)
        val = int(95 + hash2(i * 5.9, 2.1) * 95)
        d.ellipse([hx - rad, hy - rad, hx + rad, hy + rad], fill=val)
    h_img = h_img.filter(ImageFilter.GaussianBlur(7.0))
    d = ImageDraw.Draw(h_img)

    # Subtle iconic forged cross-scratch marks in the center of the striking plate
    d.line([(165, 165), (347, 347)], fill=45, width=7)
    d.line([(347, 165), (165, 347)], fill=45, width=7)
    for i in range(42):
        sx = int(hash2(i * 9.3, 3.1) * S)
        sy = int(hash2(i * 4.7, 7.9) * S)
        ang = hash2(i * 2.9, 5.1) * math.pi * 2
        ln = 24 + hash2(i * 7.1, 1.3) * 85
        d.line([(sx, sy), (sx + math.cos(ang) * ln, sy + math.sin(ang) * ln)], fill=55, width=3)

    h_img = h_img.filter(ImageFilter.GaussianBlur(1.2))
    hp = h_img.load()
    albedo = Image.new("RGBA", (S, S))
    mr = Image.new("RGBA", (S, S))
    ap = albedo.load()
    mp = mr.load()

    for y in range(S):
        v = y / S
        for x in range(S):
            u = x / S
            base_h = hp[x, y] / 255.0
            noise = fbm(u * 22.0 + 7.2, v * 22.0 + 2.4, 4)
            edge_dist = math.hypot(u - 0.5, v - 0.5) * 2.0
            edge_wear = clamp01((edge_dist - 0.65) / 0.30)
            h = clamp01(base_h * 0.72 + noise * 0.28)
            hp[x, y] = int(round(h * 255))

            # Dark gunmetal forged steel with brighter silver worn rim
            c = 38 + 86 * h + 42 * edge_wear
            ap[x, y] = (
                max(0, min(255, int(round(c * 0.92)))),
                max(0, min(255, int(round(c * 0.97)))),
                max(0, min(255, int(round(c * 1.10)))),
                255,
            )
            rough = clamp01(0.74 - 0.42 * h - 0.16 * edge_wear)
            metal = clamp01(0.72 + 0.24 * h)
            mp[x, y] = (0, int(round(rough * 255)), int(round(metal * 255)), 255)

    albedo.save(tex_dir / "hammer_iron.png")
    height_img_to_normal(h_img, strength=7.0).save(tex_dir / "hammer_iron_n.png")
    mr.save(tex_dir / "hammer_iron_mr.png")


def build_walnut_textures(tex_dir):
    """512x512 rich hand-carved dark walnut wood with bold grain streaks & carved upper grip motifs."""
    S = 512
    h_img = Image.new("L", (S, S), 128)
    hp = h_img.load()
    albedo = Image.new("RGBA", (S, S))
    mr = Image.new("RGBA", (S, S))
    ap = albedo.load()
    mp = mr.load()

    for y in range(S):
        v = y / S  # 0 = bottom near pommel, 1 = top near head collar
        for x in range(S):
            u = x / S  # circumference around shaft
            # Flowing organic wood grain rings along V
            warp = fbm(u * 6.0, v * 4.0, 3) * 1.9
            ring = math.sin((u * 26.0 + warp * 4.5) * math.pi)
            grain = 0.5 + 0.5 * ring
            # Sharp fibrous pore streaks
            fibers = fbm(u * 48.0, v * 10.0, 3)
            # Carved ornamental vertical flutes & diamond medallion band on upper swell (v in 0.65..0.95)
            carve = 0.0
            if 0.63 <= v <= 0.96:
                t_v = math.sin(math.pi * (v - 0.63) / 0.33)
                flute = math.cos(u * 8.0 * 2.0 * math.pi)
                # Recessed carved grooves between raised ribs
                carve = -0.35 * t_v * (1.0 - max(0.0, flute))
                # Carved diamond relief motifs at u = 0.125, 0.375, 0.625, 0.875
                du = abs(((u * 4.0) % 1.0) - 0.5) * 2.0
                dv = abs((v - 0.80) / 0.10)
                if 0.72 < du + dv < 0.96:
                    carve -= 0.42
            # Subtle dark recessed ring groove around mid-grip bead (v ~ 0.62)
            if abs(v - 0.62) < 0.014:
                carve -= 0.38

            h = clamp01(0.50 * grain + 0.34 * fibers + 0.22 + carve)
            hp[x, y] = int(round(h * 255))

            # High-contrast warm dark walnut: deep espresso crevices -> warm oiled chestnut grain
            t = h ** 1.2
            r = 28 + 118 * t
            g = 15 + 72 * t
            b = 8 + 38 * t
            ap[x, y] = (
                max(0, min(255, int(round(r)))),
                max(0, min(255, int(round(g)))),
                max(0, min(255, int(round(b)))),
                255,
            )
            # Smooth hand-polished grip satin in middle, slightly rougher in carved grooves
            rough = clamp01(0.76 - 0.38 * t)
            mp[x, y] = (0, int(round(rough * 255)), 8, 255)

    albedo.save(tex_dir / "hammer_walnut.png")
    height_img_to_normal(h_img, strength=5.8).save(tex_dir / "hammer_walnut_n.png")
    mr.save(tex_dir / "hammer_walnut_mr.png")


def build_gem_textures(tex_dir):
    """256x256 glowing turquoise-teal Flame cabochon & socket-ring energy texture."""
    S = 256
    h_img = Image.new("L", (S, S), 128)
    hp = h_img.load()
    albedo = Image.new("RGBA", (S, S))
    emissive = Image.new("RGBA", (S, S))
    mr = Image.new("RGBA", (S, S))
    ap = albedo.load()
    ep = emissive.load()
    mp = mr.load()

    for y in range(S):
        v = y / S
        for x in range(S):
            u = x / S
            d = math.hypot(u - 0.5, v - 0.5) * 2.0
            core = clamp01(1.0 - d * 0.78)
            swirl = fbm(u * 8.0 + 1.3, v * 8.0 + 4.1, 4)
            vein = abs(math.sin((u * 6.0 + v * 5.0 + swirl * 2.5) * math.pi))
            crystal = clamp01(0.65 * core + 0.25 * swirl + 0.18 * (1.0 - vein))
            hp[x, y] = int(round(clamp01(0.5 + 0.35 * swirl + 0.2 * (1.0 - vein)) * 255))

            # Deep aqua-teal edge -> luminous turquoise-cyan core
            ap[x, y] = (
                max(0, min(255, int(round(12 + 125 * crystal)))),
                max(0, min(255, int(round(150 + 102 * crystal)))),
                max(0, min(255, int(round(162 + 92 * crystal)))),
                255,
            )
            e_pow = clamp01(0.42 + 0.58 * (crystal ** 1.15))
            ep[x, y] = (
                max(0, min(255, int(round(36 + 155 * e_pow)))),
                max(0, min(255, int(round(180 + 75 * e_pow)))),
                max(0, min(255, int(round(195 + 60 * e_pow)))),
                255,
            )
            mp[x, y] = (0, 26, 16, 255)  # glossy crystal sheen

    albedo.save(tex_dir / "hammer_gem.png")
    height_img_to_normal(h_img, strength=2.2).save(tex_dir / "hammer_gem_n.png")
    mr.save(tex_dir / "hammer_gem_mr.png")
    emissive.save(tex_dir / "hammer_gem_e.png")


def main():
    parts = build_hammer_parts()
    gltf_path = MOD_DIR / "assets" / "src" / "planner_hammer.gltf"
    write_gltf(parts, gltf_path)
    tex_dir = MOD_DIR / "textures"
    tex_dir.mkdir(parents=True, exist_ok=True)
    build_gold_atlas(tex_dir)
    build_iron_textures(tex_dir)
    build_walnut_textures(tex_dir)
    build_gem_textures(tex_dir)
    total_v = sum(len(p.pos) for p in parts)
    total_t = sum(len(p.idx) // 3 for p in parts)
    print(f"Wrote {gltf_path} ({total_v} verts, {total_t} tris across {len(parts)} materials)")
    for p in parts:
        xs = [v[0] for v in p.pos]
        ys = [v[1] for v in p.pos]
        zs = [v[2] for v in p.pos]
        print(f"  {p.name:14s}: {len(p.pos):4d}v {len(p.idx)//3:4d}t  X=[{min(xs):+.3f},{max(xs):+.3f}] Y=[{min(ys):+.3f},{max(ys):+.3f}] Z=[{min(zs):+.3f},{max(zs):+.3f}]")


if __name__ == "__main__":
    main()
