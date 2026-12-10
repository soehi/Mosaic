"""N38 缺陷① 实机复现/验收驱动：新建任务（可带待添加附件）后点主窗口 X。

依赖：pywinauto 0.6.9（uia 后端）、Pillow。
用法（在项目根目录）：
    python -X utf8 docs/evidence/n38/repro_close.py \
        --exe src/Mosaic.Desktop/bin/Release/net10.0-windows/Mosaic.Desktop.exe \
        --close-behavior Reside --scenario dirty-attachment --choice cancel --out docs/evidence/n38

scenario:
    dirty-attachment  新建任务 + 标题改成脏 + 添加一个待添加附件
    pending-only      新建任务 + 只添加待添加附件（不动文本）
    dirty-only        新建任务 + 只把标题改成脏
choice: save | discard | cancel | none（none 表示出现对话框也不点，仅记录）

输出：out/scenario-<scenario>-<closeBehavior>.png / .json，记录每一步窗口状态。
不碰真实数据：--data-root 用临时目录，脚本自己创建并清理。
"""
from __future__ import annotations

import argparse
import ctypes
import ctypes.wintypes as wt
import json
import sqlite3
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "scripts"))

from capture_ui import find_windows, wait_for_window, screenshot  # noqa: E402

from PIL import ImageGrab  # noqa: E402
from pywinauto import Application  # noqa: E402
from pywinauto.keyboard import SendKeys  # noqa: E402

# 高 DPI：让 pywinauto / 截图坐标与物理像素一致（本机 150%）。
ctypes.windll.shcore.SetProcessDpiAwareness(2)

user32 = ctypes.windll.user32
WM_CLOSE = 0x0010


def set_setting(db: Path, key: str, value) -> None:
    con = sqlite3.connect(db)
    try:
        con.execute("INSERT OR REPLACE INTO settings(setting_id, value_json) VALUES(?, ?)",
                    (key, json.dumps(value)))
        con.commit()
    finally:
        con.close()


def pid_alive(pid: int) -> bool:
    handle = ctypes.windll.kernel32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        return False
    try:
        code = ctypes.c_ulong(0)
        if not ctypes.windll.kernel32.GetExitCodeProcess(handle, ctypes.byref(code)):
            return False
        return code.value == 259  # STILL_ACTIVE
    finally:
        ctypes.windll.kernel32.CloseHandle(handle)


def process_windows(pid: int):
    """返回该进程所有可见顶层窗口 (hwnd, title, class)。"""
    result = []
    EnumWindows = user32.EnumWindows
    EnumWindowsProc = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)

    def cb(hwnd, _):
        if not user32.IsWindowVisible(hwnd):
            return True
        wp = wt.DWORD(0)
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(wp))
        if wp.value != pid:
            return True
        n = user32.GetWindowTextLengthW(hwnd)
        buf = ctypes.create_unicode_buffer(n + 1)
        user32.GetWindowTextW(hwnd, buf, n + 1)
        cls = ctypes.create_unicode_buffer(64)
        user32.GetClassNameW(hwnd, cls, 64)
        result.append((hwnd, buf.value, cls.value))
        return True

    EnumWindows(EnumWindowsProc(cb), 0)
    return result


def dialog_state(pid: int):
    """找到该进程里的 MessageBox（#32770）窗口，返回 (hwnd, 标题, 按钮文本列表)。"""
    for hwnd, title, cls in process_windows(pid):
        if cls == "#32770":
            return hwnd, title, messagebox_buttons(hwnd)
    return None


def messagebox_buttons(hwnd: int):
    texts = []
    GetDlgItem = user32.GetDlgItem
    for control_id in (1, 2, 6, 7):  # IDOK / IDCANCEL / IDYES / IDNO
        child = GetDlgItem(hwnd, control_id)
        if child:
            n = user32.GetWindowTextLengthW(child)
            buf = ctypes.create_unicode_buffer(n + 1)
            user32.GetWindowTextW(child, buf, n + 1)
            texts.append((control_id, buf.value))
    return texts


def messagebox_text(hwnd: int) -> str:
    out = []
    EnumChildWindows = user32.EnumChildWindows
    EnumChildWindowsProc = ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)

    def cb(child, _):
        n = user32.GetWindowTextLengthW(child)
        if n:
            buf = ctypes.create_unicode_buffer(n + 1)
            user32.GetWindowTextW(child, buf, n + 1)
            out.append(buf.value)
        return True

    EnumChildWindows(hwnd, EnumChildWindowsProc(cb), 0)
    return " | ".join(out)


def click_dialog_button(hwnd: int, choice: str) -> bool:
    """MessageBox 的 是/否/取消 对应 Yes/No/Cancel 控件。"""
    id_for = {"save": 6, "discard": 7, "cancel": 2}  # IDYES, IDNO, IDCANCEL
    control = user32.GetDlgItem(hwnd, id_for[choice])
    if not control:
        return False
    user32.SendMessageW(control, 0x00F5, 0, 0)  # BM_CLICK
    return True


def snapshot(tag: str, pid: int, main_hwnd: int, out: Path, record: list,
             prefix: str, extra: dict | None = None):
    state = {
        "tag": tag,
        "t": round(time.monotonic(), 3),
        "mainVisible": bool(user32.IsWindowVisible(main_hwnd)),
        "alive": pid_alive(pid),
        "windows": [{"title": title, "class": cls} for _, title, cls in process_windows(pid)],
    }
    shots: list[str] = []
    dlg = dialog_state(pid)
    if dlg is not None:
        state["dialog"] = {"title": dlg[1], "buttons": dlg[2], "text": messagebox_text(dlg[0])}
        # 三键对话框必须是截到 MessageBox 本身（shot-dialog-<name>.png），不能只截主窗口。
        try:
            dialog_shot = out / f"shot-dialog-{prefix}.png"
            screenshot(dlg[0], str(dialog_shot))
            shots.append(dialog_shot.name)
        except Exception as exc:  # noqa: BLE001
            state["dialogScreenshotError"] = str(exc)
    if extra:
        state.update(extra)
    if state["mainVisible"]:
        try:
            main_shot = out / f"shot-{tag}-{prefix}.png"
            screenshot(main_hwnd, str(main_shot))
            shots.append(main_shot.name)
        except Exception as exc:  # noqa: BLE001
            state["screenshotError"] = str(exc)
    else:
        desktop_shot = out / f"shot-{tag}-{prefix}-desktop.png"
        ImageGrab.grab(all_screens=True).save(desktop_shot)
        shots.append(desktop_shot.name)
    if shots:
        state["screenshots"] = shots
    record.append(state)
    return state


def run(args) -> int:
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    exe = Path(args.exe).resolve()
    data_root = Path(args.data_root).resolve()
    if data_root.exists():
        import shutil
        shutil.rmtree(data_root)
    data_root.mkdir(parents=True)
    sample = Path(args.sample).resolve()
    sample.parent.mkdir(parents=True, exist_ok=True)
    sample.write_text("N38 attachment sample\n", encoding="utf-8")

    record: list = []
    prefix = args.name or f"{args.scenario}-{args.close_behavior}"

    def launch() -> subprocess.Popen:
        proc = subprocess.Popen([str(exe), "--data-root", str(data_root)])
        wait_for_window("Mosaic", timeout=60, pid=proc.pid)
        time.sleep(2.0)
        return proc

    # 第一次启动生成数据库后再写设置（settings 表初始为空）。
    proc = launch()
    proc.terminate()
    proc.wait(timeout=30)

    set_setting(data_root / "Data" / "mosaic.sqlite", "desktop.closeBehavior", args.close_behavior)

    proc = launch()
    pid = proc.pid
    hwnd = wait_for_window("Mosaic", timeout=60, pid=pid)
    app = Application(backend="uia").connect(process=pid, timeout=30)
    win = app.window(handle=hwnd)
    record.append({"tag": "launch", "closeBehavior": args.close_behavior, "pid": pid,
                   "hwnd": hwnd, "scenario": args.scenario})

    try:
        win.child_window(auto_id="NewTask").click_input()
        time.sleep(1.0)

        if args.scenario in ("dirty-attachment", "dirty-only"):
            title = win.child_window(auto_id="TaskTitle")
            title.click_input()
            time.sleep(0.2)
            title.type_keys("N38 dirty title", with_spaces=True)
            time.sleep(0.5)

        if args.scenario in ("dirty-attachment", "pending-only"):
            hwnd_zone = None
            for hwnd2, title2, _ in []:
                pass
            zone = win.child_window(title="拖放文件到这里，或点击选择")
            zone.click_input()
            time.sleep(2.0)
            # 系统打开文件对话框：直接给焦点输入路径并回车。
            SendKeys(str(sample), with_spaces=True)
            time.sleep(0.5)
            SendKeys("{ENTER}")
            time.sleep(2.0)

        snapshot("before-close", pid, hwnd, out, record, prefix)

        # 点 X：对主窗口发 WM_CLOSE（与标题栏关闭按钮同一入口）。
        user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)

        deadline = time.monotonic() + 20
        clicked = False
        dialog_seen = None
        while time.monotonic() < deadline:
            time.sleep(0.5)
            dlg = dialog_state(pid)
            if dlg is not None and dialog_seen is None:
                dialog_seen = snapshot("dialog-visible", pid, hwnd, out, record, prefix)
                if args.choice != "none" and click_dialog_button(dlg[0], args.choice):
                    clicked = True
                    time.sleep(1.0)
                    snapshot(f"after-{args.choice}", pid, hwnd, out, record, prefix)
                continue
            if dlg is not None:
                continue
            if not user32.IsWindowVisible(hwnd) and dialog_seen is None and clicked is False:
                # 没有对话框、主窗口已不可见 → 驻留
                break
            if clicked and dialog_seen is not None:
                break

        time.sleep(1.0)
        final = snapshot("final", pid, hwnd, out, record, prefix)
        result = {
            "scenario": args.scenario,
            "closeBehavior": args.close_behavior,
            "choice": args.choice,
            "dialogAppeared": dialog_seen is not None,
            "dialog": dialog_seen.get("dialog") if dialog_seen else None,
            "mainVisibleAfter": final["mainVisible"],
            "processAliveAfter": final["alive"],
            "windowsAfter": final["windows"],
            "passedThrough": dialog_seen is not None and clicked,
        }
        (out / f"result-{prefix}.json").write_text(
            json.dumps({"result": result, "timeline": record}, ensure_ascii=False, indent=2),
            encoding="utf-8")
        print(json.dumps(result, ensure_ascii=False, indent=2))
        return 0
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=20)
        except subprocess.TimeoutExpired:
            proc.kill()
        # 单发可退：断言进程无残留。
        time.sleep(1.0)
        leftover = pid_alive(pid)
        print(f"leftover={leftover}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", default="src/Mosaic.Desktop/bin/Release/net10.0-windows/Mosaic.Desktop.exe")
    parser.add_argument("--data-root", default=str(Path(__import__("os").environ["TEMP"]) / "n38-repro-root"))
    parser.add_argument("--sample", default=str(Path(__import__("os").environ["TEMP"]) / "n38-sample.txt"))
    parser.add_argument("--scenario", choices=["dirty-attachment", "pending-only", "dirty-only"],
                        default="dirty-attachment")
    parser.add_argument("--close-behavior", choices=["Reside", "Exit"], default="Reside")
    parser.add_argument("--choice", choices=["save", "discard", "cancel", "none"], default="none")
    parser.add_argument("--name", default=None,
                        help="结果文件名与截图前缀（默认 <scenario>-<closeBehavior>），如 reside-cancel")
    parser.add_argument("--out", default="docs/evidence/n38")
    args = parser.parse_args()
    return run(args)


if __name__ == "__main__":
    raise SystemExit(main())
