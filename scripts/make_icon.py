"""Generates src/TrayTodo/Assets/app.ico (exe / Start menu icon): a rounded tile with a check mark.
Run: python3 scripts/make_icon.py   (needs Pillow)"""
from pathlib import Path
from PIL import Image, ImageDraw

S = 1024  # draw large, downsample for smooth edges
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(img)

# Tile: vertical blue gradient (Windows default accent family), clipped to a rounded square.
pad, radius = 64, 220
grad = Image.new("RGBA", (S, S))
gd = ImageDraw.Draw(grad)
top, bottom = (0x2B, 0x8C, 0xE6), (0x00, 0x5F, 0xB8)
for y in range(S):
    t = y / (S - 1)
    gd.line([(0, y), (S, y)], fill=tuple(round(a + (b - a) * t) for a, b in zip(top, bottom)) + (255,))
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([pad, pad, S - pad, S - pad], radius, fill=255)
img.paste(grad, (0, 0), mask)

# White check mark.
w = 96
pts = [(300, 530), (450, 680), (730, 370)]
d.line(pts, fill="white", width=w, joint="curve")
for x, y in (pts[0], pts[-1]):
    d.ellipse([x - w / 2, y - w / 2, x + w / 2, y + w / 2], fill="white")

out = Path(__file__).resolve().parent.parent / "src" / "TrayTodo" / "Assets" / "app.ico"
img.resize((256, 256), Image.LANCZOS).save(out, sizes=[(16, 16), (20, 20), (24, 24), (32, 32), (40, 40), (48, 48), (64, 64), (256, 256)])
print(out)
