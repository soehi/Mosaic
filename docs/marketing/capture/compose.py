# -*- coding: utf-8 -*-
"""把小截图裁掉黑边、圆角化，并合成帖子用的场景图。

产物：
    docs/marketing/assets/post-01-desktop.png   主窗口 + 速览 + 悬浮窗
    docs/marketing/assets/post-02-tasks.png     任务列表（裁切）
    docs/marketing/assets/post-03-peek.png      速览弹窗
    docs/marketing/assets/post-04-float.png     悬浮窗（浅色）
    docs/marketing/assets/post-05-float-dark.png
    docs/marketing/assets/post-06-dark.png      深色主界面
    docs/marketing/assets/post-07-settings.png  设置页
"""
from __future__ import annotations

from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parents[3]
A = ROOT / "docs" / "marketing" / "assets"
RAW = A / "raw"


def trim_black(im: Image.Image, thresh: int = 8) -> Image.Image:
    """裁掉 PrintWindow 在透明/圆角区域留下的纯黑边。"""
    a = np.asarray(im.convert("RGB")).astype(np.int16)
    mask = a.sum(axis=2) > thresh * 3
    rows = np.where(mask.any(axis=1))[0]
    cols = np.where(mask.any(axis=0))[0]
    if rows.size == 0:
        return im
    return im.crop((int(cols[0]), int(rows[0]), int(cols[-1]) + 1, int(rows[-1]) + 1))


def rounded(im: Image.Image, radius: int = 14) -> Image.Image:
    mask = Image.new("L", im.size, 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, im.size[0] - 1, im.size[1] - 1), radius=radius, fill=255)
    out = im.convert("RGBA")
    out.putalpha(mask)
    return out


def shadow(im: Image.Image, blur: int = 22, alpha: int = 70, dy: int = 10) -> Image.Image:
    pad = blur * 3
    canvas = Image.new("RGBA", (im.size[0] + pad * 2, im.size[1] + pad * 2), (0, 0, 0, 0))
    sh = Image.new("RGBA", canvas.size, (0, 0, 0, 0))
    mask = im.split()[-1]
    black = Image.new("RGBA", im.size, (20, 16, 12, alpha))
    sh.paste(black, (pad, pad + dy), mask)
    sh = sh.filter(ImageFilter.GaussianBlur(blur))
    canvas = Image.alpha_composite(canvas, sh)
    canvas.alpha_composite(im, (pad, pad))
    return canvas


def backdrop(size: tuple[int, int]) -> Image.Image:
    w, h = size
    bg = Image.new("RGB", size, "#f3e9da")
    d = ImageDraw.Draw(bg)
    for y in range(h):
        t = y / max(1, h - 1)
        c = (
            int(0xF7 + (0xE8 - 0xF7) * t),
            int(0xF0 + (0xDA - 0xF0) * t),
            int(0xE2 + (0xC4 - 0xE2) * t),
        )
        d.line([(0, y), (w, y)], fill=c)
    # 淡网格，制造桌面感
    for x in range(0, w, 64):
        d.line([(x, 0), (x, h)], fill="#efe2cf")
    for y in range(0, h, 64):
        d.line([(0, y), (w, y)], fill="#efe2cf")
    return bg


def scene() -> None:
    main = trim_black(Image.open(RAW / "shot-main-light.png"))
    peek = trim_black(Image.open(RAW / "shot-peek-light.png"))
    flt = trim_black(Image.open(RAW / "shot-float-light.png"))

    # 主窗口缩放到 1400 宽
    scale = 1400 / main.size[0]
    main = main.resize((1400, int(main.size[1] * scale)), Image.LANCZOS)
    peek = peek.resize((int(peek.size[0] * 0.60), int(peek.size[1] * 0.60)), Image.LANCZOS)
    flt = flt.resize((int(flt.size[0] * 0.95), int(flt.size[1] * 0.95)), Image.LANCZOS)

    W = 60 + main.size[0] + 40 + peek.size[0] + 90
    H = main.size[1] + 190
    canvas = backdrop((W, H)).convert("RGBA")

    m = shadow(rounded(main, 16))
    canvas.alpha_composite(m, (60, 120))

    # 悬浮窗：主窗口右上角之上，只压住标题栏
    f = shadow(rounded(flt, 12), blur=16, alpha=95)
    canvas.alpha_composite(f, (60 + main.size[0] - flt.size[0] - 40, 60))

    # 速览：主窗口右外侧
    p = shadow(rounded(peek, 16), blur=18, alpha=85)
    canvas.alpha_composite(p, (60 + main.size[0] + 40, 200))

    canvas.convert("RGB").save(A / "post-01-desktop.png", optimize=True)
    print("post-01-desktop.png", canvas.size)


def single(src: str, dst: str, width: int = 1400) -> None:
    im = trim_black(Image.open(RAW / src))
    if im.size[0] > width:
        im = im.resize((width, int(im.size[1] * width / im.size[0])), Image.LANCZOS)
    out = shadow(rounded(im, 16), blur=18, alpha=55)
    bg = Image.new("RGBA", out.size, "#f6ecdd")
    bg.alpha_composite(out)
    bg.convert("RGB").save(A / dst, optimize=True)
    print(dst, bg.size)


def main() -> None:
    scene()
    single("shot-main-light.png", "post-02-tasks.png", 1500)
    single("shot-peek-light.png", "post-03-peek.png", 620)
    single("shot-float-light.png", "post-04-float-compact.png", 620)
    single("shot-float-expanded-light.png", "post-04b-float-expanded.png", 620)
    single("shot-float-dark.png", "post-05-float-dark.png", 620)
    single("shot-main-dark.png", "post-06-dark.png", 1500)
    single("shot-set-appearance-light.png", "post-07-settings.png", 1500)
    single("shot-set-reside-light.png", "post-08-reside.png", 1500)
    single("shot-set-storage-light.png", "post-09-storage.png", 1500)
    single("shot-widget.png", "post-10-widget.png", 620)
    single("shot-set-floating-light.png", "post-11-floating-settings.png", 1500)


if __name__ == "__main__":
    main()
