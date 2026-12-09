"""WIN-SHELL 交互式桌面验收取证：主题 × 语言 × 高对比度 的标题栏与页面截图。

用法（在项目根目录）：
    python scripts/qa/capture_shell_acceptance.py --data-root <临时数据根> --out artifacts/desktop-acceptance

做三件事：
1. 复制一份现有安装的数据根到临时目录（不碰用户真实数据）。
2. 按场景改写临时库里的 settings 表（appearance.theme / ui.language），
   每个场景启动一次 Mosaic.Desktop.exe --data-root <临时根>。
3. PrintWindow 截图，并额外用 DWM 读取标题栏深浅（DWMWA_USE_IMMERSIVE_DARK_MODE），
   把读到的属性值与截图一起落到 out 目录，作为「系统高对比度不得请求深色标题栏」的证据。
"""
from __future__ import annotations

import argparse
import ctypes
import ctypes.wintypes as wt
import json
import shutil
import sqlite3
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from capture_ui import find_windows, screenshot, wait_for_window  # noqa: E402

user32 = ctypes.windll.user32
dwmapi = ctypes.windll.dwmapi

DWMWA_USE_IMMERSIVE_DARK_MODE = 20

SPI_GETHIGHCONTRAST = 0x0042
SPI_SETHIGHCONTRAST = 0x0043
HCF_HIGHCONTRASTON = 0x00000001
SPIF_UPDATEINIFILE = 0x01
SPIF_SENDCHANGE = 0x02


class HIGHCONTRAST(ctypes.Structure):
    _fields_ = [("cbSize", wt.UINT), ("dwFlags", wt.DWORD), ("lpszDefaultScheme", wt.LPWSTR)]


user32.SystemParametersInfoW.argtypes = [wt.UINT, wt.UINT, ctypes.c_void_p, wt.UINT]
user32.SystemParametersInfoW.restype = wt.BOOL


def set_high_contrast(enabled: bool) -> None:
    """系统级开关高对比度；ResolveDarkTitleBar 读的正是这个状态。"""
    info = HIGHCONTRAST()
    info.cbSize = ctypes.sizeof(HIGHCONTRAST)
    if not user32.SystemParametersInfoW(SPI_GETHIGHCONTRAST, info.cbSize, ctypes.byref(info), 0):
        raise OSError(ctypes.get_last_error(), "SPI_GETHIGHCONTRAST failed")
    info.dwFlags = (info.dwFlags | HCF_HIGHCONTRASTON) if enabled else (info.dwFlags & ~HCF_HIGHCONTRASTON)
    info.lpszDefaultScheme = "High Contrast Black" if enabled else None
    if not user32.SystemParametersInfoW(SPI_SETHIGHCONTRAST, info.cbSize, ctypes.byref(info),
                                        SPIF_UPDATEINIFILE | SPIF_SENDCHANGE):
        raise OSError(ctypes.get_last_error(), "SPI_SETHIGHCONTRAST failed")


def read_dark_title_bar(hwnd: int) -> int | None:
    value = ctypes.c_int(0)
    size = ctypes.c_uint(ctypes.sizeof(value))
    hresult = dwmapi.DwmGetWindowAttribute(
        wt.HWND(hwnd), DWMWA_USE_IMMERSIVE_DARK_MODE, ctypes.byref(value), size)
    return value.value if hresult == 0 else None


def set_settings(db: Path, theme: str, language: str) -> None:
    con = sqlite3.connect(db)
    try:
        con.execute("UPDATE settings SET value_json=? WHERE setting_id='appearance.theme'",
                    (json.dumps(theme),))
        con.execute("UPDATE settings SET value_json=? WHERE setting_id='ui.language'",
                    (json.dumps(language),))
        con.commit()
    finally:
        con.close()


def prepare_root(source: Path, target: Path, database: Path) -> Path:
    """复制配置与数据库到临时根，并把存储位置、开机自启改到临时根。

    必须改两处，否则验收会污染用户环境：
    - `settings.storage.location` 指向真实数据目录，不改会直接读写用户的库；
    - `settings.startup.runAtLogon` 为 true 时宿主会把 HKCU Run 键改写成本次临时根。
    """
    if target.exists():
        shutil.rmtree(target)
    target.mkdir(parents=True)
    shutil.copytree(source / "Config", target / "Config")
    (target / "Data").mkdir()
    shutil.copy2(database, target / "Data" / "mosaic.sqlite")

    config_path = target / "Config" / "appsettings.json"
    config = json.loads(config_path.read_text(encoding="utf-8"))
    config.setdefault("settings", {})
    config["settings"]["storage.location"] = str(target / "Data")
    config["settings"]["storage.filename"] = "mosaic.sqlite"
    config["settings"]["startup.runAtLogon"] = False
    config_path.write_text(json.dumps(config, ensure_ascii=False, indent=2), encoding="utf-8")
    return target


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--data-root", required=True, help="现有安装的数据根，如 %LOCALAPPDATA%\\Mosaic")
    parser.add_argument("--out", default="artifacts/desktop-acceptance")
    parser.add_argument("--exe", default=str(Path.home() / "AppData/Local/Programs/Mosaic/Mosaic.Desktop.exe"))
    parser.add_argument("--database", default="", help="源数据库路径；默认取数据根下 Data/mosaic.sqlite")
    parser.add_argument("--scenarios", default="Light:Chinese,Dark:Chinese,Dark:English,HighContrast:Chinese")
    parser.add_argument("--system-high-contrast", default="",
                        help="逗号分隔的场景名，这些场景运行期间把系统切到高对比度（B1 的真实触发条件）")
    parser.add_argument("--switch-in-place", action="store_true",
                        help="高对比度场景改为应用运行中再切换系统状态（复现 B1 原缺陷路径）")
    args = parser.parse_args()

    source = Path(args.data_root)
    database = Path(args.database) if args.database else source / "Data" / "mosaic.sqlite"
    if not database.exists():
        print(f"找不到数据库：{database}", file=sys.stderr)
        return 2
    out = Path(args.out).resolve()
    out.mkdir(parents=True, exist_ok=True)
    exe = Path(args.exe)
    if not exe.exists():
        print(f"找不到可执行文件：{exe}", file=sys.stderr)
        return 2

    high_contrast_scenarios = {s for s in args.system_high_contrast.split(",") if s}
    record: list[dict] = []
    for scenario in args.scenarios.split(","):
        theme, language = scenario.split(":")
        root = prepare_root(source, out / f"data-{theme}-{language}", database)
        set_settings(root / "Data" / "mosaic.sqlite", theme, language)

        high_contrast = scenario in high_contrast_scenarios
        # 原地切换：深色主题先正常启动，应用跑起来后再打开系统高对比度。
        # 这条路径才是 B1 的原缺陷（切到高对比度时 DWM 深色标记残留），
        # 冷启动即高对比度则走不到残留分支。
        start_in_high_contrast = high_contrast and not args.switch_in_place
        if start_in_high_contrast:
            set_high_contrast(True)
        proc = subprocess.Popen([str(exe), "--data-root", str(root)])
        try:
            hwnd = wait_for_window("Mosaic", timeout=60, pid=proc.pid)
            time.sleep(2.0)  # 等主题/标题栏应用完成
            before = read_dark_title_bar(hwnd)
            if high_contrast and args.switch_in_place:
                set_high_contrast(True)
                time.sleep(2.0)  # 等 UserPreferenceChanged → Refresh → Apply 走完
            dark = read_dark_title_bar(hwnd)
            suffix = "-hc" if high_contrast else ""
            png = out / f"shell-{theme}-{language}{suffix}.png"
            screenshot(hwnd, str(png))
            record.append({
                "scenario": scenario,
                "systemHighContrast": high_contrast,
                "switchInPlace": bool(high_contrast and args.switch_in_place),
                "pid": proc.pid,
                "hwnd": hwnd,
                "immersiveDarkModeBefore": before,
                "immersiveDarkMode": dark,
                "screenshot": str(png),
            })
            print(f"[{scenario}] hc={high_contrast} inPlace={bool(high_contrast and args.switch_in_place)} "
                  f"darkBefore={before} darkAfter={dark} -> {png}")
        finally:
            proc.terminate()
            try:
                proc.wait(timeout=20)
            except subprocess.TimeoutExpired:
                proc.kill()
            if high_contrast:
                set_high_contrast(False)

    (out / "acceptance.json").write_text(
        json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"记录写入 {out / 'acceptance.json'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
