"""Builds app.ico, logo-256.png and docs/logo.png from logo.svg / logo-small.svg.

Run from the repository root after changing the SVGs:  python src/BinBack.App/Assets/make_icons.py
Needs PyMuPDF (SVG rendering) and Pillow:              pip install pymupdf pillow
Frames up to 24 px come from logo-small.svg (full-bleed tile, thicker strokes), larger ones from logo.svg.
"""
from pathlib import Path

import pymupdf
from PIL import Image

ASSETS = Path(__file__).resolve().parent
ROOT = ASSETS.parents[2]
SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]


def render(svg: str, px: int) -> Image.Image:
    page = pymupdf.open(ASSETS / svg)[0]
    zoom = px / page.rect.width
    pix = page.get_pixmap(matrix=pymupdf.Matrix(zoom, zoom), alpha=True)
    return Image.frombytes("RGBA", (pix.width, pix.height), pix.samples)


def main() -> None:
    frames = [render("logo-small.svg" if s <= 24 else "logo.svg", s) for s in SIZES]
    frames[-1].save(ASSETS / "app.ico", format="ICO", sizes=[(s, s) for s in SIZES], append_images=frames[:-1])
    render("logo.svg", 256).save(ASSETS / "logo-256.png", optimize=True)
    render("logo.svg", 128).save(ROOT / "docs" / "logo.png", optimize=True)


if __name__ == "__main__":
    main()
