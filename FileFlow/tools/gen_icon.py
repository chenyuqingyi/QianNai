# -*- coding: utf-8 -*-
"""生成 FileFlow 应用图标（多尺寸 .ico）"""
import os
from PIL import Image, ImageDraw, ImageFilter

OUT_DIR = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "assets")
os.makedirs(OUT_DIR, exist_ok=True)

S = 1024
img = Image.new("RGBA", (S, S), (0, 0, 0, 0))

# ---- 背景：圆角方块 + 对角渐变
grad = Image.new("RGBA", (S, S))
gd = ImageDraw.Draw(grad)
c1 = (91, 140, 247)
c2 = (122, 78, 246)
for i in range(S * 2):
    t = i / (S * 2 - 1)
    r = int(c1[0] + (c2[0] - c1[0]) * t)
    g = int(c1[1] + (c2[1] - c1[1]) * t)
    b = int(c1[2] + (c2[2] - c1[2]) * t)
    gd.line([(0, i), (i, 0)], fill=(r, g, b, 255))

r = int(S * 0.235)
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle([0, 0, S - 1, S - 1], radius=r, fill=255)
# 轻微柔化边缘
mask = mask.filter(ImageFilter.GaussianBlur(S * 0.006))
img.paste(grad, (0, 0), mask)

# ---- 顶部高光
hl = Image.new("RGBA", (S, S), (0, 0, 0, 0))
hd = ImageDraw.Draw(hl)
hd.ellipse([-S * 0.3, -S * 0.75, S * 1.3, S * 0.42], fill=(255, 255, 255, 26))
img = Image.alpha_composite(img, Image.composite(hl, Image.new("RGBA", (S, S), (0, 0, 0, 0)), mask))

# ---- 文件夹图形
folder = Image.new("RGBA", (S, S), (0, 0, 0, 0))
fd = ImageDraw.Draw(folder)

L, R = 192, 832
TOP, BOT = 306, 726

# 投影
sh = Image.new("RGBA", (S, S), (0, 0, 0, 0))
sd = ImageDraw.Draw(sh)
sd.rounded_rectangle([L - 10, TOP + 80, R + 10, BOT + 22], radius=80, fill=(38, 26, 110, 90))
sh = sh.filter(ImageFilter.GaussianBlur(34))
img = Image.alpha_composite(img, Image.composite(sh, Image.new("RGBA", (S, S), (0, 0, 0, 0)), mask))

# 标签（左上角凸起）
fd.rounded_rectangle([L, TOP, L + 296, TOP + 132], radius=42, fill=(255, 255, 255, 240))
# 后层（略偏冷色，制造层次）
fd.rounded_rectangle([L, TOP + 62, R, BOT], radius=78, fill=(236, 241, 255, 255))
# 前层（纯白，覆盖下三分之二）
fd.rounded_rectangle([L - 8, TOP + 206, R + 8, BOT + 12], radius=70, fill=(255, 255, 255, 255))

img = Image.alpha_composite(img, folder)

# ---- 输出
base = os.path.join(OUT_DIR, "fileflow.png")
img.save(base)

sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
frames = []
for s in sizes:
    frames.append(img.resize((s, s), Image.LANCZOS))
ico = os.path.join(OUT_DIR, "fileflow.ico")
frames[-1].save(ico, format="ICO", sizes=[(s, s) for s in sizes])

print("written:", base)
print("written:", ico, os.path.getsize(ico), "bytes")
