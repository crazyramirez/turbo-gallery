"""Convierte un PNG de design/icon en app.ico + icon.png. Uso: python tools/build_ico.py design/icon/variant-a.png"""
import sys, os
from PIL import Image
here = os.path.dirname(os.path.abspath(__file__))
src = Image.open(sys.argv[1]).convert("RGBA")
# alfa casi opaco (254) -> opaco; sombra difusa muy tenue -> fuera
a = src.getchannel("A").point(lambda v: 255 if v >= 250 else (0 if v < 40 else v))
src.putalpha(a)
bbox = a.point(lambda v: 255 if v > 200 else 0).getbbox()
crop = src.crop(bbox)
side = int(max(crop.size) * 1.06)
canvas = Image.new("RGBA", (side, side), (0, 0, 0, 0))
canvas.paste(crop, ((side - crop.width) // 2, (side - crop.height) // 2), crop)
big = canvas.resize((1024, 1024), Image.LANCZOS)
root = os.path.join(here, "..", "src", "IPhoneFotos")
big.save(os.path.join(root, "app.ico"), sizes=[(16, 16), (20, 20), (24, 24), (32, 32), (40, 40), (48, 48), (64, 64), (128, 128), (256, 256)])
big.resize((128, 128), Image.LANCZOS).save(os.path.join(root, "wwwroot", "icon.png"))
big.resize((512, 512), Image.LANCZOS).save(os.path.join(here, "..", "icon-512.png"))
print("ok", bbox, side)
