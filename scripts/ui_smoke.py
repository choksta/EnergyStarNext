"""UI 冒烟辅助脚本：按坐标点击 / 输入 / 截图，给 EnergyStar Next 的界面回归用。
用法：
  python scripts/ui_smoke.py list
  python scripts/ui_smoke.py shot [pid] [x1,y1,x2,y2]
  python scripts/ui_smoke.py click <hwnd> <x> <y>
  python scripts/ui_smoke.py type "text"
  python scripts/ui_smoke.py key <vk>
"""
import ctypes
import sys
import time
from ctypes import wintypes

from PIL import ImageGrab

user32 = ctypes.windll.user32
try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    pass
OUT = r"C:\Users\choksta\WorkBuddy\2026-12-26-19-05-48\_shot_win.png"


def find_window(title_part="EnergyStar Next"):
    res = []

    def cb(hwnd, l):
        if user32.IsWindowVisible(hwnd):
            n = user32.GetWindowTextLengthW(hwnd)
            if n:
                buf = ctypes.create_unicode_buffer(n + 1)
                user32.GetWindowTextW(hwnd, buf, n + 1)
                if title_part in buf.value:
                    r = wintypes.RECT()
                    user32.GetWindowRect(hwnd, ctypes.byref(r))
                    pid = wintypes.DWORD()
                    user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
                    res.append((hwnd, pid.value, r.left, r.top, r.right, r.bottom))
        return True

    wndenumproc = ctypes.WINFUNCTYPE(ctypes.c_bool, wintypes.HWND, wintypes.LPARAM)
    user32.EnumWindows(wndenumproc(cb), 0)
    return res


def bring_front(hwnd):
    user32.ShowWindow(hwnd, 9)
    user32.keybd_event(0x12, 0, 0, 0)
    user32.keybd_event(0x12, 0, 2, 0)
    user32.SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040)
    user32.SetWindowPos(hwnd, -2, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040)
    user32.SetForegroundWindow(hwnd)
    time.sleep(0.7)


def grab(pid=None, box=None):
    wins = find_window()
    if pid:
        wins = [w for w in wins if w[1] == pid] or wins
    if not wins:
        print("window not found")
        return None
    hwnd, wpid, l, t, r, b = wins[0]
    bring_front(hwnd)
    rr = wintypes.RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(rr))
    img = ImageGrab.grab()
    if box:
        img.crop(box).save(OUT)
    else:
        img.crop((max(rr.left - 6, 0), max(rr.top - 6, 0), min(rr.right + 6, img.size[0]), min(rr.bottom + 6, img.size[1]))).save(OUT)
    print("saved", hwnd, wpid, box or (rr.left, rr.top, rr.right, rr.bottom))
    return (hwnd, rr.left, rr.top, rr.right, rr.bottom)


def click(hwnd, x, y):
    bring_front(hwnd)
    user32.SetCursorPos(int(x), int(y))
    time.sleep(0.15)
    user32.mouse_event(2, 0, 0, 0, 0)
    time.sleep(0.05)
    user32.mouse_event(4, 0, 0, 0, 0)
    time.sleep(0.6)


def type_text(s):
    user32.VkKeyScanW.restype = ctypes.c_short
    for ch in s:
        vk = user32.VkKeyScanW(ord(ch))
        if vk == -1:
            continue
        mod = (vk >> 8) & 0xFF
        shift = bool(mod & 1)
        code = vk & 0xFF
        if shift:
            user32.keybd_event(0x10, 0, 0, 0)
        user32.keybd_event(code, 0, 0, 0)
        user32.keybd_event(code, 0, 2, 0)
        if shift:
            user32.keybd_event(0x10, 0, 2, 0)
        time.sleep(0.02)


def key(vk):
    user32.keybd_event(vk, 0, 0, 0)
    time.sleep(0.03)
    user32.keybd_event(vk, 0, 2, 0)
    time.sleep(0.05)


if __name__ == "__main__":
    cmd = sys.argv[1] if len(sys.argv) > 1 else "shot"
    if cmd == "shot":
        pid = int(sys.argv[2]) if len(sys.argv) > 2 else None
        box = tuple(int(v) for v in sys.argv[3].split(",")) if len(sys.argv) > 3 else None
        grab(pid, box)
    elif cmd == "click":
        click(int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]))
    elif cmd == "type":
        type_text(sys.argv[2])
    elif cmd == "key":
        key(int(sys.argv[2]))
    elif cmd == "list":
        for w in find_window():
            print(w)
