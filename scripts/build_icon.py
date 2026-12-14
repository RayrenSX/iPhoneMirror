from __future__ import annotations

import argparse
from pathlib import Path

from PIL import Image, ImageChops, ImageDraw, ImageFilter


ICON_SIZES = (16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
ARTWORK_SIZE = (1254, 1254)
TILE_BOUNDS = (128, 143, 1126, 1101)
TILE_RADIUS = 245
CANVAS_SIZE = 1024
TILE_WIDTH = 936
DISPLAY_SIZE = 256


def crop_artwork(source: Image.Image) -> Image.Image:
    if source.size != ARTWORK_SIZE:
        raise ValueError(f"Expected Mirract artwork at {ARTWORK_SIZE}, got {source.size}")
    tile = source.convert("RGB").crop(TILE_BOUNDS)
    scale = TILE_WIDTH / tile.width
    tile = tile.resize((TILE_WIDTH, round(tile.height * scale)), Image.Resampling.LANCZOS)

    # Keep the original artwork inside the white tile and mask the surrounding canvas.
    alpha = Image.new("L", tile.size)
    ImageDraw.Draw(alpha).rounded_rectangle(
        (0, 0, tile.width - 1, tile.height - 1), radius=round(TILE_RADIUS * scale), fill=255
    )
    tile.putalpha(alpha)
    icon = Image.new("RGBA", (CANVAS_SIZE, CANVAS_SIZE))
    icon.alpha_composite(tile, ((CANVAS_SIZE - tile.width) // 2, (CANVAS_SIZE - tile.height) // 2))
    return icon


def add_small_icon_edge(icon: Image.Image) -> Image.Image:
    # The faint edge keeps the white tile legible on a light taskbar at small sizes.
    alpha = icon.getchannel("A")
    outline = ImageChops.subtract(alpha, alpha.filter(ImageFilter.MinFilter(11)))
    edge = Image.new("RGBA", icon.size, "#BECBE5")
    edge.putalpha(outline.point(lambda value: round(value * 0.75)))
    return Image.alpha_composite(icon, edge)


def resize_frame(icon: Image.Image, size: int) -> Image.Image:
    frame = icon.resize((size, size), Image.Resampling.LANCZOS)
    frame.putalpha(frame.getchannel("A").point(lambda value: 0 if value < 5 else value))
    return frame


def main() -> None:
    parser = argparse.ArgumentParser(description="Build the Mirract PNG and multi-size Windows ICO.")
    parser.add_argument("source", type=Path)
    parser.add_argument("png", type=Path)
    parser.add_argument("ico", type=Path)
    args = parser.parse_args()

    with Image.open(args.source) as image:
        final = crop_artwork(image)

    args.png.parent.mkdir(parents=True, exist_ok=True)
    args.ico.parent.mkdir(parents=True, exist_ok=True)
    resize_frame(final, DISPLAY_SIZE).save(args.png, format="PNG", optimize=True)
    small_icon = add_small_icon_edge(final)
    frames = [resize_frame(small_icon if size <= 32 else final, size) for size in ICON_SIZES]
    frames[-1].save(args.ico, format="ICO", sizes=[frame.size for frame in frames], append_images=frames[:-1])

    with Image.open(args.ico) as icon:
        sizes = sorted(icon.ico.sizes())
    expected = {(size, size) for size in ICON_SIZES}
    if set(sizes) != expected:
        raise RuntimeError(f"ICO size mismatch: expected {sorted(expected)}, got {sizes}")

    print(f"PNG={args.png} size={DISPLAY_SIZE}x{DISPLAY_SIZE}")
    print(f"ICO={args.ico} frames={len(sizes)} sizes={sizes}")


if __name__ == "__main__":
    main()
