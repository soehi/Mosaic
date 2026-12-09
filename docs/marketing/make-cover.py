# -*- coding: utf-8 -*-
"""生成小黑盒帖子封面图（1200x750）。

配色取自 website/assets/site.css 的浅色主题变量。
输出：docs/marketing/assets/xiaoheihe-cover.png
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "docs" / "marketing" / "assets"
OUT.mkdir(parents=True, exist_ok=True)

W, H = 1200, 750
PAPER = "#fff8ee"
PAPER_DEEP = "#f6ead7"
SURFACE = "#fffdf8"
INK = "#2b201c"
INK_SOFT = "#57443a"
MUTED = "#6d5a4e"
LINE = "#e6d3b6"
AMBER = "#ffca57"
AMBER_SOFT = "#ffe6a8"
BLUE = "#5b8cff"

FONT_BD = "C:/Windows/Fonts/msyhbd.ttc"
FONT_RG = "C:/Windows/Fonts/msyh.ttc"


def font(size, bold=True):
    return ImageFont.truetype(FONT_BD if bold else FONT_RG, size)


def rounded(d, box, r, fill=None, outline=None, width=1):
    d.rounded_rectangle(box, radius=r, fill=fill, outline=outline, width=width)


def main():
    img = Image.new("RGB", (W, H), PAPER)
    d = ImageDraw.Draw(img)

    # 顶部色块装饰（呼应官网左上角的 mosaic 小块）
    for i, (x, y, s, c) in enumerate([
        (60, 52, 34, INK), (104, 52, 34, AMBER), (60, 96, 34, BLUE), (104, 96, 34, PAPER_DEEP),
    ]):
        rounded(d, (x, y, x + s, y + s), 7, fill=c)

    d.text((152, 58), "Mosaic", font=font(40), fill=INK)

    # 主标题
    d.text((58, 172), "把每天的日常任务", font=font(66), fill=INK)
    d.text((58, 262), "钉在桌面上", font=font(66), fill=INK)

    # 标题下方小色条
    rounded(d, (60, 358, 60 + 92, 358 + 10), 5, fill=AMBER)

    # 副标题
    d.text((60, 400), "游戏日常 · 每日签到 · 周常 · 赛季任务", font=font(28, False), fill=INK_SOFT)
    d.text((60, 444), "Windows 桌面待办，悬浮窗置顶", font=font(28, False), fill=MUTED)

    # 底部信息
    d.text((60, 672), "本地 SQLite   账户可选   自带 .NET 10", font=font(23, False), fill=MUTED)

    # ---- 右侧：应用窗口 mock ----
    wx, wy, ww, wh = 660, 96, 470, 500
    # 阴影
    rounded(d, (wx + 10, wy + 12, wx + ww + 10, wy + wh + 12), 22, fill="#efe0c9")
    rounded(d, (wx, wy, wx + ww, wy + wh), 22, fill=SURFACE, outline=LINE, width=2)

    # 标题栏
    d.text((wx + 26, wy + 22), "Mosaic", font=font(26), fill=INK)
    d.text((wx + 250, wy + 24), "今天 · 10 项", font=font(20, False), fill=MUTED)

    rows = [
        ("原神 每日委托", "已完成 · 08:12", True),
        ("崩铁 周本 ×3", "剩 2 次", False),
        ("方舟 理智清空", "135/135", False),
        ("Steam 每日签到", "待领取", False),
        ("通行证 周任务", "3/5", False),
    ]
    y = wy + 84
    for title, meta, done in rows:
        box = (wx + 20, y, wx + ww - 20, y + 68)
        rounded(d, box, 12, fill=PAPER if not done else PAPER_DEEP)
        cx, cy = wx + 46, y + 34
        if done:
            d.ellipse((cx - 11, cy - 11, cx + 11, cy + 11), fill=AMBER)
            d.line((cx - 5, cy, cx - 1, cy + 5), fill=INK, width=3)
            d.line((cx - 1, cy + 5, cx + 6, cy - 5), fill=INK, width=3)
        else:
            d.ellipse((cx - 11, cy - 11, cx + 11, cy + 11), outline=LINE, width=2)
        d.text((wx + 72, y + 12), title, font=font(23), fill=MUTED if done else INK)
        d.text((wx + 72, y + 42), meta, font=font(18, False), fill=MUTED)
        y += 78

    # ---- 右下：悬浮窗 mock（压在窗口之上）----
    fx, fy, fw, fh = 596, 520, 400, 168
    rounded(d, (fx + 12, fy + 14, fx + fw + 12, fy + fh + 14), 18, fill="#e9d7bb")
    rounded(d, (fx, fy, fx + fw, fy + fh), 18, fill=AMBER, outline="#e0a92c", width=2)
    d.text((fx + 22, fy + 16), "悬浮窗 · 置顶", font=font(18, False), fill="#6b4a06")
    d.text((fx + 22, fy + 46), "21:00 上号，先打周本", font=font(27), fill=INK)
    d.text((fx + 22, fy + 90), "跟朋友约好了，钉在屏幕上就不怕忘", font=font(18, False), fill="#6b4a06")
    # 工具按钮点
    for i in range(3):
        cx = fx + fw - 92 + i * 26
        d.ellipse((cx - 5, fy + 24, cx + 5, fy + 34), fill="#8a5a05")

    out = OUT / "xiaoheihe-cover.png"
    img.save(out, optimize=True)
    print(out, img.size)


if __name__ == "__main__":
    main()
