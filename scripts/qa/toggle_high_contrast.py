"""临时开关系统高对比度，用于 WIN-SHELL 标题栏验收。

原理：`MosaicWindowChrome.ResolveDarkTitleBar(bool systemHighContrast, variant)` 读的是
`SystemParameters.HighContrast`（即 SPI_GETHIGHCONTRAST 的 HCF_HIGHCONTRASTON 位），
而不是应用内主题。所以只在设置里选 HighContrast 不足以复现原缺陷（B1：系统高对比度下
仍向 DWM 请求深色标题栏）。必须真的把系统切到高对比度。

用法：
    python scripts/qa/toggle_high_contrast.py --on
    python scripts/qa/toggle_high_contrast.py --off
    python scripts/qa/toggle_high_contrast.py --status
"""
from __future__ import annotations

import argparse
import ctypes
import ctypes.wintypes as wt

SPI_GETHIGHCONTRAST = 0x0042
SPI_SETHIGHCONTRAST = 0x0043
HCF_HIGHCONTRASTON = 0x00000001
SPIF_UPDATEINIFILE = 0x01
SPIF_SENDCHANGE = 0x02


class HIGHCONTRAST(ctypes.Structure):
    _fields_ = [("cbSize", wt.UINT), ("dwFlags", wt.DWORD), ("lpszDefaultScheme", wt.LPWSTR)]


user32 = ctypes.windll.user32
user32.SystemParametersInfoW.argtypes = [wt.UINT, wt.UINT, ctypes.c_void_p, wt.UINT]
user32.SystemParametersInfoW.restype = wt.BOOL


def read() -> int:
    info = HIGHCONTRAST()
    info.cbSize = ctypes.sizeof(HIGHCONTRAST)
    if not user32.SystemParametersInfoW(SPI_GETHIGHCONTRAST, info.cbSize, ctypes.byref(info), 0):
        raise OSError(ctypes.get_last_error(), "SPI_GETHIGHCONTRAST failed")
    return info.dwFlags


def write(flags: int, scheme: str | None) -> None:
    info = HIGHCONTRAST()
    info.cbSize = ctypes.sizeof(HIGHCONTRAST)
    info.dwFlags = flags
    info.lpszDefaultScheme = scheme
    if not user32.SystemParametersInfoW(
            SPI_SETHIGHCONTRAST, info.cbSize, ctypes.byref(info),
            SPIF_UPDATEINIFILE | SPIF_SENDCHANGE):
        raise OSError(ctypes.get_last_error(), "SPI_SETHIGHCONTRAST failed")


def main() -> int:
    parser = argparse.ArgumentParser()
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--on", action="store_true")
    group.add_argument("--off", action="store_true")
    group.add_argument("--status", action="store_true")
    args = parser.parse_args()

    flags = read()
    print(f"current dwFlags=0x{flags:08X} highContrast={'on' if flags & HCF_HIGHCONTRASTON else 'off'}")
    if args.status:
        return 0
    if args.on:
        write(flags | HCF_HIGHCONTRASTON, "High Contrast Black")
    else:
        write(flags & ~HCF_HIGHCONTRASTON, None)
    flags = read()
    print(f"now dwFlags=0x{flags:08X} highContrast={'on' if flags & HCF_HIGHCONTRASTON else 'off'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
