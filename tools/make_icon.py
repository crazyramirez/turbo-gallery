"""Genera src/IPhoneFotos/app.ico (y un PNG para la interfaz)."""
from PIL import Image, ImageDraw
import os, sys

S = 1024
def icon(size=S):
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    # degradado azul -> violeta
    grad = Image.new("RGBA", (S, S))
    gd = ImageDraw.Draw(grad)
    for y in range(S):
        t = y / S
        r = int(10 + (94 - 10) * t); g = int(132 + (92 - 132) * t); b = int(255 + (230 - 255) * t)
        gd.line([(0, y), (S, y)], fill=(r, g, b, 255))
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle([40, 40, S - 40, S - 40], radius=230, fill=255)
    img.paste(grad, (0, 0), mask)
    d = ImageDraw.Draw(img)
    # tarjeta de foto
    d.rounded_rectangle([210, 230, 814, 700], radius=70, fill=(255, 255, 255, 255))
    d.ellipse([610, 300, 720, 410], fill=(255, 196, 0, 255))
    d.polygon([(250, 660), (430, 430), (560, 590), (640, 500), (775, 660)], fill=(52, 120, 246, 255))
    # flecha de descarga
    cx = 512
    d.rounded_rectangle([cx - 46, 600, cx + 46, 800], radius=30, fill=(255, 255, 255, 255))
    d.polygon([(cx - 140, 740), (cx + 140, 740), (cx, 900)], fill=(255, 255, 255, 255))
    d.rounded_rectangle([cx - 24, 610, cx + 24, 790], radius=18, fill=(40, 110, 245, 255))
    d.polygon([(cx - 100, 760), (cx + 100, 760), (cx, 870)], fill=(40, 110, 245, 255))
    return img

root = os.path.join(os.path.dirname(__file__), "..", "src", "IPhoneFotos")
im = icon()
im.save(os.path.join(root, "app.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
os.makedirs(os.path.join(root, "wwwroot"), exist_ok=True)
im.resize((128, 128), Image.LANCZOS).save(os.path.join(root, "wwwroot", "icon.png"))
im.resize((512, 512), Image.LANCZOS).save(os.path.join(os.path.dirname(__file__), "..", "icon-512.png"))
print("ok")
