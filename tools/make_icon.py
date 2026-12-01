"""Regenerate src/WinMotion/app.ico in the app's lavender palette.

The app's palette is violet. This draws one squircle + W mark from the same two
colours the UI uses (Ui.Accent / Ui.AccentDeep) and writes every size Windows asks
for.

Run with the managed interpreter:
  python tools/make_icon.py
"""
from PIL import Image, ImageDraw, ImageFont
import numpy as np
import os

ACCENT_LIGHT = (150, 118, 240)   # Ui.Accent, lightened for the gradient's top
ACCENT = (124, 92, 224)          # Ui.Accent
ACCENT_DEEP = (106, 70, 208)     # Ui.AccentDeep

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "WinMotion", "app.ico")
SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]

S = 1024          # working resolution
SS = 4            # supersampling factor


def lerp(a, b, t):
    return tuple(round(a[i] + (b[i] - a[i]) * t) for i in range(3))


def render(size=S, ss=SS):
    n = size * ss
    # diagonal gradient, computed per pixel — a coarse loop leaves visible bands that
    # read as a rendering glitch on a 256px icon
    yy, xx = np.mgrid[0:n, 0:n]
    t = np.clip((xx / n) * 0.30 + (yy / n) * 0.70, 0.0, 1.0)[..., None]
    top = np.array(ACCENT_LIGHT, dtype=np.float64)
    bot = np.array(ACCENT_DEEP, dtype=np.float64)
    rgb = (top * (1 - t) + bot * t).astype(np.uint8)
    grad = Image.fromarray(rgb, "RGB")

    # squircle mask
    mask = Image.new("L", (n, n), 0)
    md = ImageDraw.Draw(mask)
    r = int(n * 0.225)
    md.rounded_rectangle([0, 0, n - 1, n - 1], radius=r, fill=255)

    icon = Image.new("RGBA", (n, n), (0, 0, 0, 0))
    icon.paste(grad, (0, 0), mask)

    # the W: bold, optically centred (a glyph's ink sits slightly above its box)
    draw = ImageDraw.Draw(icon)
    font = None
    for path in (r"C:\Windows\Fonts\segoeuib.ttf", r"C:\Windows\Fonts\seguibl.ttf",
                 r"C:\Windows\Fonts\msyhbd.ttc"):
        if os.path.exists(path):
            font = ImageFont.truetype(path, int(n * 0.52))
            break
    if font is None:
        raise SystemExit("no bold font found")

    text = "W"
    box = draw.textbbox((0, 0), text, font=font)
    tw, th = box[2] - box[0], box[3] - box[1]
    x = (n - tw) / 2 - box[0]
    y = (n - th) / 2 - box[1] - n * 0.012
    draw.text((x, y), text, font=font, fill=(255, 255, 255, 255))

    return icon.resize((size, size), Image.LANCZOS)


def main():
    base = render(1024, 2)
    frames = [render(s, 8 if s <= 64 else 4) for s in SIZES]
    base.save(OUT, format="ICO", sizes=[(s, s) for s in SIZES],
              append_images=frames[1:])
    # a PNG copy for eyeballing at full size
    preview = os.path.join(os.environ["TEMP"], "winmotion-icon-preview.png")
    base.save(preview)
    print("wrote", os.path.normpath(OUT))
    print("preview", preview)


if __name__ == "__main__":
    main()
