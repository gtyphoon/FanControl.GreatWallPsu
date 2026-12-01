# -*- coding: utf-8 -*-
"""长城 GW-EPS750SC（HID VID_04D8/PID_003F）电源监控协议库。

纯标准库 ctypes 实现，不依赖官方软件，可被任何上位机程序（Python / 转译为 C# 等）复用。
协议细节见 docs/protocol.md。

协议要点：
  * 65 字节定长 HID 报文（report ID 0x00 + 64 字节数据）
  * 请求-应答模型：必须先写一条请求，设备才回一帧
  * 请求帧： 00 AA 7E 82 00 00 00 ...（读数据）
  * 应答帧： 00 AA 7E 81 <payload>，解析必须校验 [1..3] == AA 7E 81
  * 设置转速：00 AA 7E 82 <rpm 小端 16 位> 00 ...（跨度过大会被设备整条丢弃，要小步走）
  * 模式命令：00 AA 7E 80 00 00 <sub> ...   sub: 0=ECO 自动 1=温控
    ⚠ sub=2 会清零累计电量，本库不提供这个入口，也不建议手动发。
"""

import ctypes
import threading
import time
from ctypes import wintypes as w

__all__ = ['GreatWallPSU', 'find_device_path', 'decode', 'VENDOR_ID', 'PRODUCT_ID']

VENDOR_ID = 0x04D8
PRODUCT_ID = 0x003F
REPORT_LEN = 65

# ---------------------------------------------------------------- Win32 声明

_setupapi = ctypes.WinDLL('setupapi', use_last_error=True)
_hid = ctypes.WinDLL('hid', use_last_error=True)
_k32 = ctypes.WinDLL('kernel32', use_last_error=True)

_GUID = ctypes.c_ubyte * 16


class _SP_DEVICE_INTERFACE_DATA(ctypes.Structure):
    _fields_ = [('cbSize', w.DWORD), ('InterfaceClassGuid', _GUID),
                ('Flags', w.DWORD), ('Reserved', ctypes.c_void_p)]


class _HIDD_ATTRIBUTES(ctypes.Structure):
    _fields_ = [('Size', w.ULONG), ('VendorID', w.USHORT),
                ('ProductID', w.USHORT), ('VersionNumber', w.USHORT)]


class _OVERLAPPED(ctypes.Structure):
    _fields_ = [('Internal', ctypes.c_void_p), ('InternalHigh', ctypes.c_void_p),
                ('Offset', w.DWORD), ('OffsetHigh', w.DWORD), ('hEvent', ctypes.c_void_p)]


_setupapi.SetupDiGetClassDevsW.restype = ctypes.c_void_p
_setupapi.SetupDiGetClassDevsW.argtypes = [ctypes.c_void_p, w.LPCWSTR, w.HWND, w.DWORD]
_setupapi.SetupDiEnumDeviceInterfaces.restype = w.BOOL
_setupapi.SetupDiEnumDeviceInterfaces.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p,
                                                  w.DWORD, ctypes.POINTER(_SP_DEVICE_INTERFACE_DATA)]
_setupapi.SetupDiGetDeviceInterfaceDetailW.restype = w.BOOL
_setupapi.SetupDiGetDeviceInterfaceDetailW.argtypes = [ctypes.c_void_p, ctypes.POINTER(_SP_DEVICE_INTERFACE_DATA),
                                                       ctypes.c_void_p, w.DWORD, ctypes.POINTER(w.DWORD), ctypes.c_void_p]
_setupapi.SetupDiDestroyDeviceInfoList.argtypes = [ctypes.c_void_p]

_hid.HidD_GetHidGuid.argtypes = [ctypes.c_void_p]
_hid.HidD_GetAttributes.argtypes = [ctypes.c_void_p, ctypes.POINTER(_HIDD_ATTRIBUTES)]
_hid.HidD_GetAttributes.restype = w.BOOL

_k32.CreateFileW.restype = ctypes.c_void_p
_k32.CreateFileW.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, ctypes.c_void_p, w.DWORD, w.DWORD, ctypes.c_void_p]
_k32.CreateEventW.restype = ctypes.c_void_p
_k32.CreateEventW.argtypes = [ctypes.c_void_p, w.BOOL, w.BOOL, w.LPCWSTR]
_k32.WaitForSingleObject.argtypes = [ctypes.c_void_p, w.DWORD]
_k32.WaitForSingleObject.restype = w.DWORD
_k32.GetOverlappedResult.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.POINTER(w.DWORD), w.BOOL]
_k32.GetOverlappedResult.restype = w.BOOL
_k32.CancelIoEx.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
_k32.CancelIoEx.restype = w.BOOL
_k32.ResetEvent.argtypes = [ctypes.c_void_p]
_k32.CloseHandle.argtypes = [ctypes.c_void_p]

_ERROR_IO_PENDING = 997
_FILE_FLAG_OVERLAPPED = 0x40000000
_INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
_DIGCF_PRESENT = 0x02
_DIGCF_DEVICEINTERFACE = 0x10


def _enum_hid_paths():
    g = (_GUID)()
    _hid.HidD_GetHidGuid(ctypes.byref(g))
    info = _setupapi.SetupDiGetClassDevsW(ctypes.byref(g), None, None,
                                          _DIGCF_PRESENT | _DIGCF_DEVICEINTERFACE)
    if not info or info == _INVALID_HANDLE_VALUE:
        return []
    out = []
    detail_size = 8 if ctypes.sizeof(ctypes.c_void_p) == 8 else 6
    try:
        i = 0
        while True:
            did = _SP_DEVICE_INTERFACE_DATA()
            did.cbSize = ctypes.sizeof(did)
            if not _setupapi.SetupDiEnumDeviceInterfaces(info, None, ctypes.byref(g), i, ctypes.byref(did)):
                break
            i += 1
            need = w.DWORD(0)
            _setupapi.SetupDiGetDeviceInterfaceDetailW(info, ctypes.byref(did), None, 0,
                                                        ctypes.byref(need), None)
            if not need.value:
                continue
            buf = ctypes.create_string_buffer(need.value)
            ctypes.cast(buf, ctypes.POINTER(w.DWORD))[0] = detail_size
            if not _setupapi.SetupDiGetDeviceInterfaceDetailW(info, ctypes.byref(did), buf, need.value,
                                                               ctypes.byref(need), None):
                continue
            out.append(ctypes.wstring_at(ctypes.addressof(buf) + ctypes.sizeof(w.DWORD)))
    finally:
        _setupapi.SetupDiDestroyDeviceInfoList(info)
    return out


def find_device_path(vid=VENDOR_ID, pid=PRODUCT_ID):
    r"""返回设备接口路径（\?\hid#vid_04d8&pid_003f#...），找不到返回 None。"""
    for path in _enum_hid_paths():
        h = _k32.CreateFileW(path, 0, 3, None, 3, 0, None)
        if not h or h == _INVALID_HANDLE_VALUE:
            continue
        try:
            attrs = _HIDD_ATTRIBUTES()
            attrs.Size = ctypes.sizeof(attrs)
            if _hid.HidD_GetAttributes(h, ctypes.byref(attrs)):
                if attrs.VendorID == vid and attrs.ProductID == pid:
                    return path
        finally:
            _k32.CloseHandle(h)
    return None


# ---------------------------------------------------------------- 帧解析

def _u32(b, o):
    return b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)


# 各路实测标定系数（来自官方程序 .rdata 中的 double 常数）
IIN_DIV = 1024.0        # 输入电流 = raw / 1024  (A)
V5_DIV = 102.79         # +5V  = raw / 102.79
V12_DIV = 80.46         # +12V = raw / 80.46
V5SB_DIV = 102.85       # +5Vsb= raw / 102.85
V33_DIV = 102.99        # +3.3V= raw / 102.99
VM12_DIV = 43.26        # -12V = raw / 43.26
KWH_DIV = 6000.0        # 累计电量 = raw32 / 6000 (kWh)


def decode(frame):
    """把 65 字节应答帧解析成 dict。"""
    if len(frame) < 49 or frame[1] != 0xAA or frame[2] != 0x7E or frame[3] != 0x81:
        raise ValueError('不是有效的数据帧: %s' % frame[:8].hex())
    return {
        'vin': _u32(frame, 4),                    # 输入电压 V
        'iin': _u32(frame, 8) / IIN_DIV,          # 输入电流 A
        'pin': _u32(frame, 12),                   # 输入功率 W
        'rpm': _u32(frame, 16),                   # 风扇转速 RPM
        'v5': _u32(frame, 21) / V5_DIV,           # +5V
        'v12': _u32(frame, 25) / V12_DIV,         # +12V
        'v5sb': _u32(frame, 29) / V5SB_DIV,       # +5Vsb
        'v33': _u32(frame, 33) / V33_DIV,         # +3.3V
        'vm12': _u32(frame, 37) / VM12_DIV,       # -12V（绝对值）
        'temp': _u32(frame, 41),                  # 环境温度 ℃
        'kwh': _u32(frame, 45) / KWH_DIV,         # 累计电量 kWh
        'raw': bytes(frame),
    }


def build_read():
    return bytes([0x00, 0xAA, 0x7E, 0x82, 0x00, 0x00, 0x00])


def build_set_rpm(rpm, sub=0):
    rpm = max(0, min(0xFFFF, int(rpm)))
    return bytes([0x00, 0xAA, 0x7E, 0x82, rpm & 0xFF, rpm >> 8, sub & 0xFF])


def build_mode(sub):
    """sub: 0=智控(ECO) 1=温控 2/3=未知"""
    return bytes([0x00, 0xAA, 0x7E, 0x80, 0x00, 0x00, sub & 0xFF])


# ---------------------------------------------------------------- 设备类

class GreatWallPSU(object):
    """线程安全的 HID 读写封装。用法：

        with GreatWallPSU() as psu:
            st = psu.read_status()
            psu.set_fan_rpm(800)
    """

    def __init__(self, path=None, timeout_ms=800):
        self.path = path or find_device_path()
        if not self.path:
            raise IOError('未找到长城电源 HID 设备 (%04X:%04X)' % (VENDOR_ID, PRODUCT_ID))
        self.timeout_ms = timeout_ms
        self._lock = threading.Lock()
        self._h = _k32.CreateFileW(self.path, 0xC0000000, 3, None, 3, _FILE_FLAG_OVERLAPPED, None)
        if not self._h or self._h == _INVALID_HANDLE_VALUE:
            err = ctypes.get_last_error()
            self._h = None
            raise IOError('打开设备失败 (WinError %d)，可能被官方软件占用' % err)
        self._ev = _k32.CreateEventW(None, True, False, None)

    # -- 基础 IO ---------------------------------------------------
    def _write(self, payload):
        buf = ctypes.create_string_buffer(bytes(payload).ljust(REPORT_LEN, b'\x00'), REPORT_LEN)
        ov = _OVERLAPPED()
        ov.hEvent = self._ev
        _k32.ResetEvent(self._ev)
        n = w.DWORD(0)
        if not _k32.WriteFile(self._h, buf, REPORT_LEN, ctypes.byref(n), ctypes.byref(ov)):
            if ctypes.get_last_error() != _ERROR_IO_PENDING:
                raise OSError('WriteFile 失败 %d' % ctypes.get_last_error())
            if _k32.WaitForSingleObject(self._ev, self.timeout_ms) != 0:
                _k32.CancelIoEx(self._h, ctypes.byref(ov))
                raise OSError('写入超时')

    def _read(self):
        buf = ctypes.create_string_buffer(REPORT_LEN)
        ov = _OVERLAPPED()
        ov.hEvent = self._ev
        _k32.ResetEvent(self._ev)
        n = w.DWORD(0)
        ok = _k32.ReadFile(self._h, buf, REPORT_LEN, ctypes.byref(n), ctypes.byref(ov))
        if not ok:
            if ctypes.get_last_error() != _ERROR_IO_PENDING:
                raise OSError('ReadFile 失败 %d' % ctypes.get_last_error())
            if _k32.WaitForSingleObject(self._ev, self.timeout_ms) != 0:
                _k32.CancelIoEx(self._h, ctypes.byref(ov))
                return None
            got = w.DWORD(0)
            if not _k32.GetOverlappedResult(self._h, ctypes.byref(ov), ctypes.byref(got), False):
                return None
            n = got
        return buf.raw[:n.value]

    def _xfer(self, payload, tries=2):
        with self._lock:
            for _ in range(tries):
                self._write(payload)
                data = self._read()
                if data and len(data) >= 49 and data[1] == 0xAA and data[2] == 0x7E and data[3] == 0x81:
                    return data
            return None

    # -- 公共 API --------------------------------------------------
    def read_status(self):
        """读一帧完整状态，失败返回 None。"""
        data = self._xfer(build_read())
        return decode(data) if data else None

    def set_fan_rpm(self, rpm, sub=0):
        """设置风扇目标转速（一次性写入；小于智控最低转速时设备侧会忽略）。

        sub 与模式命令的 sub 对应：0=ECO 1=温控 2/3=未知，默认 0。
        """
        self._xfer(build_set_rpm(rpm, sub))
        return True

    def set_mode(self, mode):
        """mode: 'eco' 或 'temp'"""
        sub = {'eco': 0, 'temp': 1}.get(str(mode).lower())
        if sub is None:
            raise ValueError('mode 只能是 eco / temp')
        self._xfer(build_mode(sub))
        return True

    def close(self):
        if getattr(self, '_h', None):
            _k32.CloseHandle(self._h)
            self._h = None
        if getattr(self, '_ev', None):
            _k32.CloseHandle(self._ev)
            self._ev = None

    def __enter__(self):
        return self

    def __exit__(self, *a):
        self.close()


# ---------------------------------------------------------------- CLI

if __name__ == '__main__':
    import argparse
    import json

    ap = argparse.ArgumentParser(description='长城 GW-EPS750SC 电源监控/控制')
    ap.add_argument('--watch', type=float, default=0, help='持续采样，参数为间隔秒')
    ap.add_argument('--rpm', type=int, help='设置风扇目标转速（550~2200，建议小步调整）')
    ap.add_argument('--mode', choices=['eco', 'temp'], help='切换控制模式')
    ap.add_argument('--json', action='store_true', help='以 JSON 输出（便于被别的脚本调用）')
    a = ap.parse_args()

    def _emit(s):
        if a.json:
            print(json.dumps({k: v for k, v in s.items() if k != 'raw'}, ensure_ascii=False), flush=True)
        else:
            print('Vin=%(vin)dV Iin=%(iin).2fA Pin=%(pin)dW RPM=%(rpm)d T=%(temp)dC '
                  '+12V=%(v12).2f +5V=%(v5).2f +3.3V=%(v33).2f +5Vsb=%(v5sb).2f '
                  '-12V=%(vm12).2f kWh=%(kwh).2f' % s, flush=True)

    with GreatWallPSU() as psu:
        if not a.json:
            print('设备:', psu.path)
        if a.mode:
            psu.set_mode(a.mode)
            if not a.json:
                print('已切换模式:', a.mode)
        if a.rpm is not None:
            psu.set_fan_rpm(a.rpm)
            if not a.json:
                print('已发送目标转速:', a.rpm)
        if a.watch:
            while True:
                s = psu.read_status()
                if s:
                    _emit(s)
                elif not a.json:
                    print('读取超时', flush=True)
                time.sleep(a.watch)
        else:
            s = psu.read_status()
            if not s:
                print('读取失败')
            elif a.json:
                _emit(s)
            else:
                for k in ('vin', 'iin', 'pin', 'rpm', 'v12', 'v5', 'v33', 'v5sb', 'vm12', 'temp', 'kwh'):
                    print('  %-5s %s' % (k, s[k]))
                print('  raw ', s['raw'].hex(' '))
