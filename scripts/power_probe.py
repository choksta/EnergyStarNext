"""打印当前主屏刷新率与本机状态文件（回归测试用）。"""
import ctypes
import json
import os
from ctypes import wintypes

user32 = ctypes.windll.user32
try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    pass


class DEVMODE(ctypes.Structure):
    _fields_ = [
        ("dmDeviceName", wintypes.WCHAR * 32), ("dmSpecVersion", wintypes.WORD), ("dmDriverVersion", wintypes.WORD),
        ("dmSize", wintypes.WORD), ("dmDriverExtra", wintypes.WORD), ("dmFields", wintypes.DWORD),
        ("dmPositionX", ctypes.c_int), ("dmPositionY", ctypes.c_int), ("dmDisplayOrientation", wintypes.DWORD), ("dmDisplayFixedOutput", wintypes.DWORD),
        ("dmColor", ctypes.c_short), ("dmDuplex", ctypes.c_short), ("dmYResolution", ctypes.c_short), ("dmTTOption", ctypes.c_short), ("dmCollate", ctypes.c_short),
        ("dmFormName", wintypes.WCHAR * 32), ("dmLogPixels", wintypes.WORD), ("dmBitsPerPel", wintypes.DWORD), ("dmPelsWidth", wintypes.DWORD),
        ("dmPelsHeight", wintypes.DWORD), ("dmDisplayFlags", wintypes.DWORD), ("dmDisplayFrequency", wintypes.DWORD),
        ("dmICMMethod", wintypes.DWORD), ("dmICMIntent", wintypes.DWORD), ("dmMediaType", wintypes.DWORD), ("dmDitherType", wintypes.DWORD),
        ("dmReserved1", wintypes.DWORD), ("dmReserved2", wintypes.DWORD), ("dmPanningWidth", wintypes.DWORD), ("dmPanningHeight", wintypes.DWORD),
    ]


dm = DEVMODE()
dm.dmSize = ctypes.sizeof(DEVMODE)
ok = user32.EnumDisplaySettingsW(None, -1, ctypes.byref(dm))
print("refresh:", dm.dmDisplayFrequency, "Hz", f"({dm.dmPelsWidth}x{dm.dmPelsHeight})", "ok" if ok else "enum-failed")
base = os.path.expandvars(r"%LOCALAPPDATA%\EnergyStarNext")
print("state files:", sorted(os.listdir(base)) if os.path.isdir(base) else "no dir")
j = os.path.join(base, "throttled.json")
if os.path.exists(j):
    print("journal entries:", len(json.load(open(j))))
