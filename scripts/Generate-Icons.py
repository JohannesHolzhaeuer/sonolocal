#!/usr/bin/env python3
"""Generate every raster image of Sonolocal from the SVG icon master.

The master is src/Sonolocal/Assets/sonolocal-icon.svg: a house with a
microphone (audio) and a padlock (locked, local) inside. The glyph lives
in the SVG <mask> as filled shapes - white shapes are the glyph, black
shapes are cut-outs. This script rasterizes the mask (supersampled, then
downscaled) and writes:

  --assets  src/Sonolocal/Assets/*.png + app.ico, every size the MSIX
            manifest and the executable need (plated, unplated and
            light-unplated variants). Runs before every build through the
            GenerateIcons MSBuild target.
  --store   store/images/*.png for the Microsoft Store listing (app tile
            icon, hero art, poster and box art). Only the release workflow
            generates these - they are uploaded for the Partner Center
            submission by hand.

Raster files are generated, never committed (see .gitignore). Needs only
Python 3 + Pillow. Run via scripts/Generate-Icons.ps1.
"""

import argparse
import io
import math
import re
import struct
import sys
import xml.etree.ElementTree as ET
from decimal import Decimal, ROUND_HALF_UP
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter, ImageFont

TEAL = (15, 107, 107)  # #0F6B6B, the manifest BackgroundColor
TEAL_GRADIENT_START = (15, 111, 111)  # #0F6F6F
TEAL_GRADIENT_END = (7, 55, 55)  # darker shade of the brand colour
WHITE = (255, 255, 255)
VIEWBOX = 1024
# the glyph's bounding box in viewBox coordinates (roof peak to base)
GLYPH_BBOX = (112, 120, 912, 864)
SCALES = [(100, "1"), (125, "1.25"), (150, "1.5"), (200, "2"), (250, "2.5"), (300, "3"), (400, "4")]
TARGET_SIZES = [16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256]
ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]

NS = "{http://www.w3.org/2000/svg}"


# ---------------------------------------------------------------- SVG parsing

def scaled(base, factor):
    """base * factor, rounded half up (150 * 1.25 = 188, not 187)."""
    return int((Decimal(base) * Decimal(factor)).quantize(Decimal("1"), rounding=ROUND_HALF_UP))


def load_glyph_shapes(svg_path):
    """The <mask> children as (value, polygon) pairs, value 255 or 0.

    Only filled shapes are supported - the icon master uses nothing else
    by design. A polygon is a list of (x, y) points in viewBox units.
    """
    root = ET.parse(svg_path).getroot()
    mask = root.find(f".//{NS}mask")
    if mask is None:
        raise ValueError(f"{svg_path}: no <mask> - the glyph must live in a mask")
    shapes = []
    for el in mask:
        fill = (el.get("fill") or "").lower()
        if fill in ("#fff", "#ffffff", "white"):
            value = 255
        elif fill in ("#000", "#000000", "black"):
            value = 0
        else:
            raise ValueError(f"{svg_path}: unsupported fill {fill!r} (only white/black glyph shapes)")
        if el.tag == f"{NS}path":
            shapes.extend((value, poly) for poly in parse_path(el.get("d")))
        elif el.tag == f"{NS}rect":
            shapes.append((value, rounded_rect_polygon(
                float(el.get("x", 0)), float(el.get("y", 0)),
                float(el.get("width")), float(el.get("height")),
                float(el.get("rx", el.get("ry", 0) or 0)))))
        elif el.tag == f"{NS}circle":
            shapes.append((value, circle_polygon(
                float(el.get("cx")), float(el.get("cy")), float(el.get("r")))))
        else:
            raise ValueError(f"{svg_path}: unsupported mask element <{el.tag}>")
    return shapes


_TOKEN = re.compile(r"[MmLlHhVvCcQqAaZz]|-?\d*\.?\d+(?:[eE][-+]?\d+)?")


def parse_path(d):
    """Parse an SVG path into polygons (absolute + relative, M/L/H/V/C/Q/A/Z)."""
    tokens = _TOKEN.findall(d)
    polys, poly = [], []
    x = y = start_x = start_y = 0.0
    i = 0
    cmd = None

    def take(n):
        nonlocal i
        vals = [float(v) for v in tokens[i:i + n]]
        i += n
        return vals

    def flush():
        nonlocal poly
        if len(poly) >= 3:
            polys.append(poly)
        poly = []

    while i < len(tokens):
        if tokens[i].isalpha():
            cmd = tokens[i]
            i += 1
        if cmd is None:
            raise ValueError(f"path data without command: {d!r}")
        rel = cmd.islower()
        op = cmd.upper()
        if op == "Z":
            if poly:
                poly.append(poly[0])
            flush()
            x, y = start_x, start_y
            cmd = None
        elif op == "M":
            flush()
            vx, vy = take(2)
            if rel:
                vx, vy = x + vx, y + vy
            x, y = start_x, start_y = vx, vy
            poly = [(x, y)]
            cmd = "l" if rel else "L"  # further pairs are implicit lineto
        elif op == "L":
            vx, vy = take(2)
            if rel:
                vx, vy = x + vx, y + vy
            x, y = vx, vy
            poly.append((x, y))
        elif op == "H":
            (vx,) = take(1)
            x = x + vx if rel else vx
            poly.append((x, y))
        elif op == "V":
            (vy,) = take(1)
            y = y + vy if rel else vy
            poly.append((x, y))
        elif op == "C":
            x1, y1, x2, y2, vx, vy = take(6)
            if rel:
                x1, y1, x2, y2, vx, vy = x + x1, y + y1, x + x2, y + y2, x + vx, y + vy
            poly.extend(cubic_points((x, y), (x1, y1), (x2, y2), (vx, vy)))
            x, y = vx, vy
        elif op == "Q":
            x1, y1, vx, vy = take(4)
            if rel:
                x1, y1, vx, vy = x + x1, y + y1, x + vx, y + vy
            poly.extend(quadratic_points((x, y), (x1, y1), (vx, vy)))
            x, y = vx, vy
        elif op == "A":
            rx, ry, rot, large, sweep, vx, vy = take(7)
            if rel:
                vx, vy = x + vx, y + vy
            poly.extend(arc_points((x, y), (vx, vy), rx, ry, rot, bool(large), bool(sweep)))
            x, y = vx, vy
        else:  # pragma: no cover - the tokenizer only yields the commands above
            raise ValueError(f"unsupported path command {cmd!r}")
    flush()
    return polys


def cubic_points(p0, p1, p2, p3, segments=32):
    return [
        tuple(
            (1 - t) ** 3 * a + 3 * (1 - t) ** 2 * t * b + 3 * (1 - t) * t ** 2 * c + t ** 3 * d
            for a, b, c, d in zip(p0, p1, p2, p3)
        )
        for t in [k / segments for k in range(1, segments + 1)]
    ]


def quadratic_points(p0, p1, p2, segments=32):
    return [
        tuple((1 - t) ** 2 * a + 2 * (1 - t) * t * b + t ** 2 * c for a, b, c in zip(p0, p1, p2))
        for t in [k / segments for k in range(1, segments + 1)]
    ]


def arc_points(p0, p1, rx, ry, rotation, large, sweep, segments=32):
    """Endpoint-to-centre arc conversion (SVG spec F.6.5), sampled."""
    if (p0 == p1) or rx == 0 or ry == 0:
        return [p1]
    rx, ry = abs(rx), abs(ry)
    phi = math.radians(rotation)
    cos_phi, sin_phi = math.cos(phi), math.sin(phi)
    dx, dy = (p0[0] - p1[0]) / 2, (p0[1] - p1[1]) / 2
    x1p = cos_phi * dx + sin_phi * dy
    y1p = -sin_phi * dx + cos_phi * dy
    lam = x1p ** 2 / rx ** 2 + y1p ** 2 / ry ** 2
    if lam > 1:
        rx, ry = rx * math.sqrt(lam), ry * math.sqrt(lam)
    num = max(0.0, rx ** 2 * ry ** 2 - rx ** 2 * y1p ** 2 - ry ** 2 * x1p ** 2)
    den = rx ** 2 * y1p ** 2 + ry ** 2 * x1p ** 2
    factor = math.sqrt(num / den) if den else 0.0
    if large == sweep:
        factor = -factor
    cxp = factor * rx * y1p / ry
    cyp = -factor * ry * x1p / rx
    cx = cos_phi * cxp - sin_phi * cyp + (p0[0] + p1[0]) / 2
    cy = sin_phi * cxp + cos_phi * cyp + (p0[1] + p1[1]) / 2

    def angle(ux, uy, vx, vy):
        dot = ux * vx + uy * vy
        length = math.hypot(ux, uy) * math.hypot(vx, vy)
        a = math.acos(max(-1.0, min(1.0, dot / length if length else 1.0)))
        return -a if ux * vy - uy * vx < 0 else a

    start = angle(1, 0, (x1p - cxp) / rx, (y1p - cyp) / ry)
    delta = angle((x1p - cxp) / rx, (y1p - cyp) / ry, (-x1p - cxp) / rx, (-y1p - cyp) / ry)
    if not sweep and delta > 0:
        delta -= 2 * math.pi
    elif sweep and delta < 0:
        delta += 2 * math.pi
    return [
        (
            cx + rx * math.cos(start + delta * k / segments) * cos_phi
            - ry * math.sin(start + delta * k / segments) * sin_phi,
            cy + rx * math.cos(start + delta * k / segments) * sin_phi
            + ry * math.sin(start + delta * k / segments) * cos_phi,
        )
        for k in range(1, segments + 1)
    ]


def rounded_rect_polygon(x, y, w, h, r, segments=8):
    r = min(r, w / 2, h / 2)
    corners = [
        (x + w - r, y + r, -90), (x + w - r, y + h - r, 0),
        (x + r, y + h - r, 90), (x + r, y + r, 180),
    ]
    pts = []
    for cx, cy, start in corners:
        for k in range(segments + 1):
            a = math.radians(start + 90 * k / segments)
            pts.append((cx + r * math.cos(a), cy + r * math.sin(a)))
    return pts


def circle_polygon(cx, cy, r, segments=48):
    return [(cx + r * math.cos(2 * math.pi * k / segments),
             cy + r * math.sin(2 * math.pi * k / segments)) for k in range(segments)]


# ---------------------------------------------------------------- rasterizing

def supersample(max_dimension):
    return 4 if max_dimension <= 512 else 3 if max_dimension <= 1240 else 2


def render_mask(shapes, size):
    """The glyph as an L-mode mask of `size` x `size` (white glyph, black holes)."""
    ss = supersample(size)
    factor = size * ss / VIEWBOX
    img = Image.new("L", (size * ss, size * ss), 0)
    draw = ImageDraw.Draw(img)
    for value, poly in shapes:
        draw.polygon([(px * factor, py * factor) for px, py in poly], fill=value)
    return img.resize((size, size), Image.LANCZOS)


def glyph_crop_mask(shapes, height):
    """The glyph cropped to its bounding box, rendered `height` px tall."""
    width = round(height * (GLYPH_BBOX[2] - GLYPH_BBOX[0]) / (GLYPH_BBOX[3] - GLYPH_BBOX[1]))
    square = max(height, round(height * VIEWBOX / (GLYPH_BBOX[3] - GLYPH_BBOX[1])))
    mask = render_mask(shapes, square)
    box = tuple(round(v * square / VIEWBOX) for v in GLYPH_BBOX)
    return mask.crop(box).resize((width, height), Image.LANCZOS)


def with_glyph(canvas_size, mask, glyph_colour, plate=None):
    """RGBA image of `canvas_size` with the glyph (mask alpha) on `plate`."""
    img = Image.new("RGBA", canvas_size, plate if plate else (0, 0, 0, 0))
    glyph = Image.new("RGBA", mask.size, glyph_colour + (255,))
    glyph.putalpha(mask)
    img.paste(glyph, ((canvas_size[0] - mask.size[0]) // 2, (canvas_size[1] - mask.size[1]) // 2), glyph)
    return img


def square_logo(shapes, size, kind):
    """kind: 'plated' (white on teal), 'unplated' (white), 'light' (teal)."""
    mask = render_mask(shapes, size)
    if kind == "plated":
        return with_glyph((size, size), mask, WHITE, TEAL + (255,))
    if kind == "unplated":
        return with_glyph((size, size), mask, WHITE)
    if kind == "light":
        return with_glyph((size, size), mask, TEAL)
    raise ValueError(kind)


def banner_logo(shapes, width, height, glyph_fraction):
    """Wide / splash logo: the glyph centred on a teal field."""
    mask = glyph_crop_mask(shapes, round(height * glyph_fraction))
    return with_glyph((width, height), mask, WHITE, TEAL + (255,))


def save(img, path):
    path.parent.mkdir(parents=True, exist_ok=True)
    img.save(path, optimize=True)
    print(f"  {path.relative_to(Path.cwd()) if path.is_relative_to(Path.cwd()) else path} ({img.size[0]}x{img.size[1]})")


# ------------------------------------------------------------------- assets

def generate_assets(shapes, out_dir):
    print("assets:")
    square_families = [
        ("BadgeLogo", 24), ("Square150x150Logo", 150), ("Square310x310Logo", 310),
        ("Square44x44Logo", 44), ("Square71x71Logo", 71), ("StoreLogo", 50),
    ]
    for name, base in square_families:
        for suffix, factor in SCALES:
            img = square_logo(shapes, scaled(base, factor), "plated")
            save(img, out_dir / f"{name}.scale-{suffix}.png")
            if suffix == 100:
                save(img, out_dir / f"{name}.png")
    for name, width, height, fraction in [
        ("SplashScreen", 620, 300, 0.62), ("Wide310x150Logo", 310, 150, 0.72),
    ]:
        for suffix, factor in SCALES:
            img = banner_logo(shapes, scaled(width, factor), scaled(height, factor), fraction)
            save(img, out_dir / f"{name}.scale-{suffix}.png")
            if suffix == 100:
                save(img, out_dir / f"{name}.png")
    for size in TARGET_SIZES:
        mask = render_mask(shapes, size)
        save(with_glyph((size, size), mask, WHITE, TEAL + (255,)),
             out_dir / f"Square44x44Logo.targetsize-{size}.png")
        save(with_glyph((size, size), mask, WHITE),
             out_dir / f"Square44x44Logo.targetsize-{size}_altform-unplated.png")
        save(with_glyph((size, size), mask, TEAL),
             out_dir / f"Square44x44Logo.targetsize-{size}_altform-lightunplated.png")
    # app.ico: PNG-compressed entries of every size the shell needs
    entries = []
    for size in ICO_SIZES:
        buffer = io.BytesIO()
        square_logo(shapes, size, "plated").save(buffer, format="PNG", optimize=True)
        entries.append((size, buffer.getvalue()))
    header = struct.pack("<HHH", 0, 1, len(entries))
    directory, payload = b"", b""
    position = 6 + 16 * len(entries)
    for size, data in entries:
        directory += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), position)
        payload += data
        position += len(data)
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "app.ico").write_bytes(header + directory + payload)
    print(f"  {out_dir / 'app.ico'} (ico: {', '.join(str(s) for s in ICO_SIZES)} px)")


# -------------------------------------------------------------------- store

def gradient_background(width, height):
    small = Image.new("RGB", (256, 256))
    small.putdata([
        tuple(round(TEAL_GRADIENT_START[i] + (TEAL_GRADIENT_END[i] - TEAL_GRADIENT_START[i]) * (x + y) / 510)
              for i in range(3))
        for y in range(256) for x in range(256)
    ])
    return small.resize((width, height), Image.BICUBIC).convert("RGBA")


def add_glow(img, centre, diameter, peak=70):
    glow = Image.new("L", img.size, 0)
    draw = ImageDraw.Draw(glow)
    draw.ellipse([centre[0] - diameter / 2, centre[1] - diameter / 2,
                  centre[0] + diameter / 2, centre[1] + diameter / 2], fill=peak)
    glow = glow.filter(ImageFilter.GaussianBlur(diameter / 6))
    white = Image.new("RGBA", img.size, WHITE + (0,))
    white.putalpha(glow)
    img.alpha_composite(white)


def rounded_tile(shapes, size):
    tile = square_logo(shapes, size, "plated")
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, size - 1, size - 1],
                                           radius=round(size * 0.12), fill=255)
    tile.putalpha(mask)
    return tile


def load_app_font(size):
    for candidate in [
        Path(r"C:\Windows\Fonts\seguisb.ttf"), Path(r"C:\Windows\Fonts\segoeui.ttf"),
        Path.home() / ".fonts" / "DejaVuSans-Bold.ttf",
        Path("/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"),
    ]:
        if candidate.exists():
            return ImageFont.truetype(str(candidate), size)
    return ImageFont.load_default()


def generate_store(shapes, out_dir):
    print("store images:")
    save(square_logo(shapes, 300, "plated"), out_dir / "app-icon-300x300.png")

    hero = gradient_background(1920, 1080)
    add_glow(hero, (960, 540), 1000)
    tile = rounded_tile(shapes, 520)
    hero.alpha_composite(tile, (960 - 260, 540 - 260))
    save(hero, out_dir / "hero-1920x1080.png")

    for name, width, height, tile_size, font_size in [
        ("store-logo-9x16-1440x2160.png", 1440, 2160, 600, 168),
        ("store-logo-1x1-2160x2160.png", 2160, 2160, 760, 212),
    ]:
        art = gradient_background(width, height)
        add_glow(art, (width // 2, height // 3), tile_size * 2.2)
        font = load_app_font(font_size)
        text_height = font.getbbox("Sonolocal")[3] - font.getbbox("Sonolocal")[1]
        gap = round(tile_size * 0.14)
        group = tile_size + gap + text_height
        top = round((0.64 * height - group) / 2)
        tile = rounded_tile(shapes, tile_size)
        art.alpha_composite(tile, (width // 2 - tile_size // 2, top))
        draw = ImageDraw.Draw(art)
        draw.text((width // 2, top + tile_size + gap), "Sonolocal", font=font,
                  fill=WHITE + (255,), anchor="ma")
        save(art, out_dir / name)


def main(argv=None):
    repo = Path(__file__).resolve().parent.parent
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--assets", action="store_true", help="generate src/Sonolocal/Assets (default)")
    parser.add_argument("--store", action="store_true", help="generate store/images")
    parser.add_argument("--all", action="store_true", help="generate assets and store images")
    parser.add_argument("--svg", type=Path, default=repo / "src" / "Sonolocal" / "Assets" / "sonolocal-icon.svg")
    parser.add_argument("--assets-dir", type=Path, default=repo / "src" / "Sonolocal" / "Assets")
    parser.add_argument("--store-dir", type=Path, default=repo / "store" / "images")
    args = parser.parse_args(argv)
    if not (args.assets or args.store or args.all):
        args.assets = True
    shapes = load_glyph_shapes(args.svg)
    if args.assets or args.all:
        generate_assets(shapes, args.assets_dir)
    if args.store or args.all:
        generate_store(shapes, args.store_dir)
    return 0


if __name__ == "__main__":
    sys.exit(main())
