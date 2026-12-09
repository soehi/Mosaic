# -*- coding: utf-8 -*-
"""截图脚本 v4：主窗口 → 关闭驻留 → 边缘入口 → 任务速览弹窗。

用法：
    python -I docs/marketing/capture/shoot4.py light
    python -I docs/marketing/capture/shoot4.py dark
"""
from __future__ import annotations

import ctypes
import ctypes.wintypes as wt
import sqlite3
import subprocess
import sys
import time
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parents[3]
EXE = ROOT / "artifacts" / "local-run" / "Mosaic.Desktop.exe"
DATA = ROOT / "docs" / "marketing" / "capture" / "data"
OUT = ROOT / "docs" / "marketing" / "assets"
OUT.mkdir(parents=True, exist_ok=True)

try:
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    ctypes.windll.shcore.SetProcessDpiAwareness(2)

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32
EnumWindowsProc = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)


def set_theme(theme: str):
    db = sqlite3.connect(DATA / "Data" / "mosaic.sqlite")
    db.execute("update settings set value_json=? where setting_id='appearance.theme'", (f'"{theme}"',))
    db.commit()
    db.close()


def windows_of(pid: int):
    hits = []

    def cb(hwnd, _):
        if not user32.IsWindowVisible(hwnd):
            return True
        p = wt.DWORD(0)
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(p))
        if p.value != pid:
            return True
        n = user32.GetWindowTextLengthW(hwnd)
        buf = ctypes.create_unicode_buffer(n + 1)
        user32.GetWindowTextW(hwnd, buf, n + 1)
        r = wt.RECT()
        user32.GetWindowRect(hwnd, ctypes.byref(r))
        hits.append({"hwnd": hwnd, "title": buf.value,
                     "w": r.right - r.left, "h": r.bottom - r.top,
                     "x": r.left, "y": r.top})
        return True

    user32.EnumWindows(EnumWindowsProc(cb), 0)
    return hits


def grab(hwnd, out: Path):
    r = wt.RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(r))
    w, h = r.right - r.left, r.bottom - r.top
    if w <= 0 or h <= 0:
        raise RuntimeError("bad rect")
    hwnd_dc = user32.GetWindowDC(hwnd)
    mem_dc = gdi32.CreateCompatibleDC(hwnd_dc)
    bmp = gdi32.CreateCompatibleBitmap(hwnd_dc, w, h)
    gdi32.SelectObject(mem_dc, bmp)
    user32.PrintWindow(hwnd, mem_dc, 2)

    class BIH(ctypes.Structure):
        _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                    ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
                    ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG),
                    ("biYPelsPerMeter", wt.LONG), ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]

    class BI(ctypes.Structure):
        _fields_ = [("bmiHeader", BIH), ("bmiColors", wt.DWORD * 3)]

    bi = BI()
    bi.bmiHeader.biSize = ctypes.sizeof(BIH)
    bi.bmiHeader.biWidth = w
    bi.bmiHeader.biHeight = -h
    bi.bmiHeader.biPlanes = 1
    bi.bmiHeader.biBitCount = 32
    bi.bmiHeader.biCompression = 0
    buf = ctypes.create_string_buffer(w * h * 4)
    scr = user32.GetDC(0)
    gdi32.GetDIBits(scr, bmp, 0, h, buf, ctypes.byref(bi), 0)
    user32.ReleaseDC(0, scr)
    Image.frombuffer("RGBA", (w, h), buf, "raw", "BGRA", 0, 1).convert("RGB").save(out)
    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mem_dc)
    user32.ReleaseDC(hwnd, hwnd_dc)
    print("saved", out.name, f"{w}x{h}")


def click(x: int, y: int):
    user32.SetCursorPos(x, y)
    time.sleep(0.4)
    user32.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.07)
    user32.mouse_event(0x0004, 0, 0, 0, 0)


def main() -> int:
    theme = sys.argv[1] if len(sys.argv) > 1 else "light"
    set_theme("Dark" if theme == "dark" else "Light")

    proc = subprocess.Popen([str(EXE), "--data-root", str(DATA)])
    try:
        main_win = None
        deadline = time.time() + 60
        while time.time() < deadline:
            for win in windows_of(proc.pid):
                if win["w"] >= 1400 and win["h"] >= 800:
                    main_win = win
                    break
            if main_win:
                break
            time.sleep(0.4)
        if not main_win:
            print("main window not found", file=sys.stderr)
            return 1

        time.sleep(3.5)
        user32.ShowWindow(main_win["hwnd"], 3)
        time.sleep(2.0)
        grab(main_win["hwnd"], OUT / f"shot-main-{theme}.png")

        # 关闭主窗口 → 按 desktop.closeBehavior=Reside 驻留，边缘入口出现
        user32.PostMessageW(main_win["hwnd"], 0x0010, 0, 0)  # WM_CLOSE
        time.sleep(3.0)

        edge = None
        for win in windows_of(proc.pid):
            print("  after-close win:", repr(win["title"]), win["w"], win["h"], win["x"], win["y"])
            if win["w"] < 200 and win["h"] < 200:
                edge = win
        if not edge:
            print("edge entry not found", file=sys.stderr)
            return 2

        # 悬停/单击边缘入口，弹出任务速览
        click(edge["x"] + max(2, edge["w"] // 2), edge["y"] + max(2, edge["h"] // 2))
        time.sleep(3.0)

        peek_done = float_done = False
        for win in windows_of(proc.pid):
            print("  popup win:", repr(win["title"]), win["w"], win["h"], win["x"], win["y"])
            if win["h"] > 500 and not peek_done:             # 任务速览弹窗
                grab(win["hwnd"], OUT / f"shot-peek-{theme}.png")
                peek_done = True
            elif win["w"] > 300 and win["h"] > 60 and not float_done:  # 悬浮小窗（紧凑或展开）
                grab(win["hwnd"], OUT / f"shot-float-{theme}.png")
                float_done = True
        return 0
    finally:
        proc.terminate()
        try:
            proc.wait(10)
        except subprocess.TimeoutExpired:
            proc.kill()


if __name__ == "__main__":
    raise SystemExit(main())
