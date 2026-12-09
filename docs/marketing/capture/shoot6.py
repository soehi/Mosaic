# -*- coding: utf-8 -*-
"""用 UI Automation 精确点击设置子分区并截图。

用法：
    python -I docs/marketing/capture/shoot6.py light
"""
from __future__ import annotations

import io
sys_stdout = io.TextIOWrapper(__import__('sys').stdout.buffer, encoding='utf-8', errors='replace')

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


def set_theme(theme: str):
    db = sqlite3.connect(DATA / "Data" / "mosaic.sqlite")
    db.execute("update settings set value_json=? where setting_id='appearance.theme'", (f'"{theme}"',))
    db.commit()
    db.close()


def grab(hwnd, out: Path):
    """只抓本进程窗口，不碰桌面其它窗口（用户可能有真实实例在跑）。"""
    hwnd = int(hwnd)
    user32.GetWindowRect.argtypes = [ctypes.c_void_p, ctypes.POINTER(wt.RECT)]
    user32.GetWindowDC.argtypes = [ctypes.c_void_p]
    user32.GetWindowDC.restype = ctypes.c_void_p
    user32.ReleaseDC.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
    user32.PrintWindow.argtypes = [ctypes.c_void_p, ctypes.c_void_p, wt.UINT]
    user32.PrintWindow.restype = wt.BOOL
    gdi32.CreateCompatibleDC.argtypes = [ctypes.c_void_p]
    gdi32.CreateCompatibleDC.restype = ctypes.c_void_p
    gdi32.CreateCompatibleBitmap.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_int]
    gdi32.CreateCompatibleBitmap.restype = ctypes.c_void_p
    gdi32.SelectObject.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
    gdi32.SelectObject.restype = ctypes.c_void_p
    gdi32.DeleteObject.argtypes = [ctypes.c_void_p]
    gdi32.DeleteDC.argtypes = [ctypes.c_void_p]
    gdi32.GetDIBits.argtypes = [ctypes.c_void_p, ctypes.c_void_p, wt.UINT, wt.UINT,
                                ctypes.c_void_p, ctypes.c_void_p, wt.UINT]
    gdi32.GetDIBits.restype = ctypes.c_int

    r = wt.RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(r))
    w, h = r.right - r.left, r.bottom - r.top
    hwnd_dc = user32.GetWindowDC(ctypes.c_void_p(hwnd))
    mem_dc = gdi32.CreateCompatibleDC(hwnd_dc)
    bmp = gdi32.CreateCompatibleBitmap(hwnd_dc, w, h)
    gdi32.SelectObject(mem_dc, bmp)
    user32.PrintWindow(ctypes.c_void_p(hwnd), mem_dc, 2)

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
    scr = user32.GetDC(ctypes.c_void_p(0))
    gdi32.GetDIBits(scr, bmp, 0, h, buf, ctypes.byref(bi), 0)
    user32.ReleaseDC(ctypes.c_void_p(0), scr)
    Image.frombuffer("RGBA", (w, h), buf, "raw", "BGRA", 0, 1).convert("RGB").save(out)
    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mem_dc)
    user32.ReleaseDC(ctypes.c_void_p(hwnd), hwnd_dc)
    print("saved", out.name, f"{w}x{h}")


def main() -> int:
    global sys_stdout
    __import__('sys').stdout = sys_stdout
    import uiautomation as auto

    theme = sys.argv[1] if len(sys.argv) > 1 else "light"
    set_theme("Dark" if theme == "dark" else "Light")

    proc = subprocess.Popen([str(EXE), "--data-root", str(DATA)])
    try:
        win = auto.WindowControl(searchDepth=1, Name="Mosaic v0.19.26")
        if not win.Exists(60, 1):
            for ctrl in auto.GetRootControl().GetChildren():
                print("top:", ctrl.Name, ctrl.ControlTypeName)
            return 1
        time.sleep(3.0)
        win.Maximize()
        time.sleep(2.0)
        grab(win.NativeWindowHandle, OUT / f"shot-main-{theme}.png")

        def find_data_item(label: str):
            for ctrl in win.GetChildren():
                if ctrl.ControlTypeName != "ListControl":
                    continue
                for it in ctrl.GetChildren():
                    if it.ControlTypeName == "DataItemControl" and f"Label = {label}," in it.Name:
                        return it
            return None

        # 左侧导航「设置」
        nav = find_data_item("设置")
        if not nav:
            print("nav 设置 not found")
            return 2
        nav.Click(simulateMove=False)
        time.sleep(2.5)
        grab(win.NativeWindowHandle, OUT / f"shot-settings-{theme}.png")

        time.sleep(5.0)  # 设置页异步加载
        def find_section(key: str):
            for ctrl in win.GetChildren():
                if ctrl.ControlTypeName != "CustomControl":
                    continue
                for ch in ctrl.GetChildren():
                    if ch.ControlTypeName != "ListControl":
                        continue
                    for it in ch.GetChildren():
                        if it.ControlTypeName == "DataItemControl" and it.Name == key:
                            return it
            return None

        for key, slug in (("Appearance", "appearance"), ("DesktopPresence", "reside"),
                          ("FloatingWindows", "floating"), ("Storage", "storage")):
            item = find_section(key)
            if not item:
                print("missing section:", key)
                continue
            item.Click(simulateMove=False)
            time.sleep(3.0)
            grab(win.NativeWindowHandle, OUT / f"shot-set-{slug}-{theme}.png")
        return 0
    finally:
        proc.terminate()
        try:
            proc.wait(10)
        except subprocess.TimeoutExpired:
            proc.kill()


if __name__ == "__main__":
    raise SystemExit(main())
