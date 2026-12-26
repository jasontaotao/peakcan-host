"""把品牌 .ico 就地写进已有 exe 的 RT_GROUP_ICON / RT_ICON 资源。

用途：`.tmp/` 与 `artifacts/` 下那些历史构建产物的 exe 无法通过重新构建更新
（对应的 obj/ 中间目录已不存在，或产物是一次性 publish 输出）。直接改 PE 资源
是唯一能刷新的办法。

实现走 Win32 `BeginUpdateResource` / `UpdateResource` / `EndUpdateResource`，
而不是手工拼 PE 资源树——后者需要自己维护目录项、偏移和 section 扩容，极易写坏
文件；前者由 Windows 自己完成这些工作。

安全约束：
- 带 Authenticode 签名的 exe 一律跳过：改资源会让签名失效。
- 每个文件写之前先备份到 `<exe>.ico-backup`。

用法：
    python scripts/stamp-icon-into-exe.py <ico> <exe> [<exe> ...]
    python scripts/stamp-icon-into-exe.py --check <exe> [<exe> ...]
"""
from __future__ import annotations

import argparse
import ctypes
import shutil
import struct
import sys
from ctypes import wintypes
from pathlib import Path

RT_ICON = 3
RT_GROUP_ICON = 14

kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

kernel32.BeginUpdateResourceW.restype = wintypes.HANDLE
kernel32.BeginUpdateResourceW.argtypes = [wintypes.LPCWSTR, wintypes.BOOL]
kernel32.UpdateResourceW.restype = wintypes.BOOL
kernel32.UpdateResourceW.argtypes = [
    wintypes.HANDLE, wintypes.LPCWSTR, wintypes.LPCWSTR,
    wintypes.WORD, ctypes.c_void_p, wintypes.DWORD,
]
kernel32.EndUpdateResourceW.restype = wintypes.BOOL
kernel32.EndUpdateResourceW.argtypes = [wintypes.HANDLE, wintypes.BOOL]


def _read_ico(path: Path) -> list[tuple[int, bytes]]:
    """读 .ico，返回 [(边长, 单帧字节), ...]。"""
    data = path.read_bytes()
    reserved, kind, count = struct.unpack_from("<HHH", data, 0)
    if reserved != 0 or kind != 1:
        raise ValueError(f"{path} 不是合法 .ico（reserved={reserved} type={kind}）")
    frames: list[tuple[int, bytes]] = []
    for index in range(count):
        base = 6 + 16 * index
        width, height = data[base], data[base + 1]
        size, offset = struct.unpack_from("<II", data, base + 8)
        if height != width:
            raise ValueError(f"{path} 第 {index} 帧不是正方形（{width}x{height}）")
        frames.append((width or 256, data[offset:offset + size]))
    return frames


def _group_resource(frames: list[tuple[int, bytes]], base_id: int) -> bytes:
    """RT_GROUP_ICON 资源体：GRPICONDIR + GRPICONDIRENTRY[]（指向各 RT_ICON 的 id）。"""
    body = struct.pack("<HHH", 0, 1, len(frames))
    for index, (edge, payload) in enumerate(frames):
        body += struct.pack(
            "<BBBBHHIH",
            0 if edge >= 256 else edge,
            0 if edge >= 256 else edge,
            0, 0, 1, 32, len(payload), base_id + index,
        )
    return body


def _is_signed(path: Path) -> bool:
    """有 SECURITY 目录即视为已签名。"""
    data = path.read_bytes()
    pe_offset = struct.unpack_from("<I", data, 0x3C)[0]
    optional = pe_offset + 24
    magic = struct.unpack_from("<H", data, optional)[0]
    # 数据目录起始：PE32 = optional+96，PE32+ = optional+112；SECURITY 是第 5 项
    directory = optional + (112 if magic == 0x20B else 96) + 8 * 4
    size = struct.unpack_from("<I", data, directory + 4)[0]
    return size > 0


def _resource_name(type_or_id: int) -> wintypes.LPCWSTR:
    """MAKEINTRESOURCE(i)：把整数当资源 id 传给 LPCTSTR 参数。

    不能写 ctypes.cast(RT_ICON, LPCWSTR)——那会把整数 3 当成字符串指针去读内存，
    UpdateResource 直接失败且 GetLastError 报 0。必须先转成 void_p 再转 LPCWSTR。
    """
    return ctypes.cast(ctypes.c_void_p(type_or_id), wintypes.LPCWSTR)


def _resource_directory(exe: Path) -> tuple[bytes, int, int, int]:
    """返回 (文件字节, 资源目录文件偏移, 资源目录 RVA, 资源目录大小)。

    纯 Python 解析，不用 ctypes 回调：Python 3.13 下 ctypes 回调配合
    LoadLibraryEx + EnumResourceNamesW 会直接崩进程（_PyThreadState_Attach）。
    """
    data = exe.read_bytes()
    pe_offset = struct.unpack_from("<I", data, 0x3C)[0]
    optional = pe_offset + 24
    magic = struct.unpack_from("<H", data, optional)[0]
    size_of_optional = struct.unpack_from("<H", data, pe_offset + 20)[0]
    section_count = struct.unpack_from("<H", data, pe_offset + 6)[0]
    data_directory = optional + (112 if magic == 0x20B else 96)
    rva, size = struct.unpack_from("<II", data, data_directory + 8 * 2)  # RESOURCE
    if size == 0:
        return data, 0, 0, 0

    section_table = optional + size_of_optional
    for index in range(section_count):
        base = section_table + 40 * index
        virtual_size, virtual_address = struct.unpack_from("<II", data, base + 8)
        raw_pointer = struct.unpack_from("<I", data, base + 20)[0]
        if virtual_address <= rva < virtual_address + max(virtual_size, 0x1000):
            return data, raw_pointer + (rva - virtual_address), rva, size
    return data, 0, rva, size


def _existing_icon_ids(exe: Path) -> tuple[list[int], list[int]]:
    """枚举 exe 里现有的 RT_GROUP_ICON / RT_ICON 资源 id（按名字整数 id 收集）。

    必须读真实 id：旧构建产物的图标组 id 是 32512（IDI_APPLICATION），不是 1。
    按 id=1 盲写会与旧资源并存，shell 取到的仍是旧图标。
    """
    try:
        data, offset, _rva, size = _resource_directory(exe)
    except Exception:  # noqa: BLE001 - 解析失败时按"无图标"处理
        return [], []
    if size == 0 or offset == 0:
        return [], []

    groups: list[int] = []
    icons: list[int] = []
    named, id_count = struct.unpack_from("<HH", data, offset + 12)
    for index in range(named + id_count):
        entry = offset + 16 + 8 * index
        name_field = struct.unpack_from("<I", data, entry)[0]
        if name_field & 0x80000000:
            continue  # 字符串命名资源，不是整数 id
        type_id = name_field & 0xFFFF
        if type_id not in (RT_ICON, RT_GROUP_ICON):
            continue

        # 第二层目录：该类型下的各个资源 id
        sub_field = struct.unpack_from("<I", data, entry + 4)[0]
        if not sub_field & 0x80000000:
            continue  # 期望是子目录
        sub_offset = offset + (sub_field & 0x7FFFFFFF)
        sub_named, sub_ids = struct.unpack_from("<HH", data, sub_offset + 12)
        for sub_index in range(sub_named + sub_ids):
            sub_entry = sub_offset + 16 + 8 * sub_index
            sub_name = struct.unpack_from("<I", data, sub_entry)[0]
            if sub_name & 0x80000000:
                continue
            resource_id = sub_name & 0xFFFF
            (icons if type_id == RT_ICON else groups).append(resource_id)

    return groups, icons


def stamp(ico: Path, exe: Path) -> str:
    if _is_signed(exe):
        return f"SKIP  {exe.name}：已签名，改资源会让 Authenticode 失效"

    frames = _read_ico(ico)
    backup = exe.with_name(exe.name + ".ico-backup")
    if not backup.exists():
        shutil.copy2(exe, backup)

    handle = kernel32.BeginUpdateResourceW(str(exe), False)
    if not handle:
        return f"FAIL  {exe.name}：BeginUpdateResource 失败（{ctypes.get_last_error()}）"

    group_ids, icon_ids = _existing_icon_ids(exe)

    base_id = 1
    try:
        # 按真实 id 逐个删旧资源。lpName=NULL 的"删整个类型"调用在旧 exe 上返回
        # ERROR_INVALID_PARAMETER(87) / ERROR_INTERNAL_ERROR(1359)，不可用；
        # 而且必须先删，否则新写的 id=1 与旧的 id=32512 会并存，shell 仍取旧的。
        for stale in icon_ids:
            kernel32.UpdateResourceW(
                handle, _resource_name(RT_ICON), _resource_name(stale), 0, None, 0
            )
        for stale in group_ids:
            kernel32.UpdateResourceW(
                handle, _resource_name(RT_GROUP_ICON), _resource_name(stale), 0, None, 0
            )

        for index, (_edge, payload) in enumerate(frames):
            buffer = ctypes.create_string_buffer(payload, len(payload))
            ok = kernel32.UpdateResourceW(
                handle, _resource_name(RT_ICON),
                _resource_name(base_id + index), 0,
                ctypes.cast(buffer, ctypes.c_void_p), len(payload),
            )
            if not ok:
                kernel32.EndUpdateResourceW(handle, True)  # True = 丢弃本次改动
                return f"FAIL  {exe.name}：RT_ICON #{index} 写入失败（{ctypes.get_last_error()}）"

        group = _group_resource(frames, base_id)
        group_buffer = ctypes.create_string_buffer(group, len(group))
        ok = kernel32.UpdateResourceW(
            handle, _resource_name(RT_GROUP_ICON),
            _resource_name(base_id), 0,
            ctypes.cast(group_buffer, ctypes.c_void_p), len(group),
        )
        if not ok:
            kernel32.EndUpdateResourceW(handle, True)
            return f"FAIL  {exe.name}：RT_GROUP_ICON 写入失败（{ctypes.get_last_error()}）"
    except Exception:
        kernel32.EndUpdateResourceW(handle, True)
        raise

    if not kernel32.EndUpdateResourceW(handle, False):
        return f"FAIL  {exe.name}：EndUpdateResource 失败（{ctypes.get_last_error()}）"
    return f"OK    {exe.name}：写入 {len(frames)} 帧"


def _check(exe: Path) -> str:
    data = exe.read_bytes()
    try:
        pe_offset = struct.unpack_from("<I", data, 0x3C)[0]
        sections = struct.unpack_from("<H", data, pe_offset + 6)[0]
        optional = pe_offset + 24
        magic = struct.unpack_from("<H", data, optional)[0]
        size_of_optional = struct.unpack_from("<H", data, pe_offset + 20)[0]
        directory = optional + (112 if magic == 0x20B else 96)
        rva, size = struct.unpack_from("<II", data, directory + 8 * 2)  # RESOURCE 目录
        if size == 0:
            return f"{exe.name}: 无资源目录"
        section_table = optional + size_of_optional
        for index in range(sections):
            base = section_table + 40 * index
            virtual_address = struct.unpack_from("<I", data, base + 12)[0]
            raw_pointer = struct.unpack_from("<I", data, base + 20)[0]
            if virtual_address <= rva < virtual_address + 0x1000:
                offset = raw_pointer + (rva - virtual_address)
                named, id_count = struct.unpack_from("<HH", data, offset + 12)
                kinds = []
                for i in range(named + id_count):
                    entry_id = struct.unpack_from("<I", data, offset + 16 + 8 * i)[0]
                    if entry_id in (RT_ICON, RT_GROUP_ICON):
                        kinds.append("ICON" if entry_id == RT_ICON else "GROUP_ICON")
                return f"{exe.name}: 顶层图标资源 {kinds or '无'}"
        return f"{exe.name}: 资源目录不在任何 section 内"
    except Exception as error:  # noqa: BLE001 - 报告用途，容忍解析失败
        return f"{exe.name}: 解析失败（{error}）"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ico", nargs="?", type=Path)
    parser.add_argument("exes", nargs="*", type=Path)
    parser.add_argument("--check", action="store_true", help="只报告，不修改")
    args = parser.parse_args()

    if args.check:
        for exe in args.exes:
            print(_check(exe))
        return 0

    if args.ico is None or not args.exes:
        parser.error("需要 <ico> 和至少一个 <exe>，或用 --check")

    failures = 0
    for exe in args.exes:
        result = stamp(args.ico, exe)
        print(result)
        if result.startswith(("SKIP", "FAIL")):
            failures += 1
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
