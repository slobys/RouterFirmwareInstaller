"""Render the installer's routing monogram at the Windows icon sizes."""

from pathlib import Path

from PIL import Image, ImageDraw


ROOT = Path(__file__).resolve().parent
SCALE = 3
SIZE = 512


def point(x, y):
    return x * SCALE, y * SCALE


def paint(canvas, mask, top, bottom):
    fill = Image.new('RGB', canvas.size)
    draw = ImageDraw.Draw(fill)
    for y in range(fill.height):
        mix = y / (fill.height - 1)
        color = tuple(round(first + (last - first) * mix) for first, last in zip(top, bottom))
        draw.line((0, y, fill.width, y), fill=color)
    canvas.paste(fill, mask=mask)


def route(mask, points, width):
    draw = ImageDraw.Draw(mask)
    draw.line([point(*p) for p in points], fill=255, width=width * SCALE, joint='curve')
    radius = width / 2
    for x, y in points:
        draw.ellipse((*point(x - radius, y - radius), *point(x + radius, y + radius)), fill=255)


def logo():
    canvas = Image.new('RGBA', point(SIZE, SIZE))
    tile = Image.new('L', canvas.size)
    ImageDraw.Draw(tile).rounded_rectangle((*point(22, 22), *point(490, 490)), radius=110 * SCALE, fill=255)
    paint(canvas, tile, (34, 57, 96), (15, 23, 49))

    # The kinks in the monogram are routing waypoints. The fork stays wide
    # enough to read as two paths in the smallest taskbar icon.
    branch = Image.new('L', canvas.size)
    route(branch, [(226, 280), (292, 280), (366, 357)], 44)
    paint(canvas, branch, (113, 180, 255), (123, 136, 255))

    backbone = Image.new('L', canvas.size)
    route(backbone, [(145, 357), (145, 153), (269, 153), (348, 218), (274, 277), (145, 277)], 51)
    paint(canvas, backbone, (165, 255, 224), (117, 211, 255))

    return canvas.resize((SIZE, SIZE), Image.Resampling.LANCZOS)


if __name__ == '__main__':
    mark = logo()
    mark.save(ROOT / 'router-firmware-logo.png', optimize=True)
    mark.save(ROOT / 'router-firmware.ico', sizes=[(n, n) for n in (16, 20, 24, 32, 40, 48, 64, 128, 256)])
