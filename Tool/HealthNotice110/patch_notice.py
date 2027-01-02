#!/usr/bin/env python3
"""110CN 客户端“健康游戏忠告”加载画面修复工具（离线、仅标准库）。

背景：110CN 客户端（47.0.16.0）自带的
ImagePacks2/sprite_interface2_nowloading_chn_addiction_prevention.NPK
是旧版 1600x600 单帧图。该版本客户端只绘制 IMG 的第 0 帧，并按固定变换摆放，
导致文字偏上/偏左、底部露出选角按钮。较新的官方客户端提供了 1600x900
背景帧 + 724x415 文字帧（含“官方不支持……”一行）双帧包，但旧客户端不会
叠加第 2 帧，直接换包只会剩全屏背景。

本工具读取用户自备的较新官方同名 NPK（不入库），把它的两帧按旧客户端实际
显示位置预先合成一张 1600x900 单帧图，再按 NPK/IMG V2 重新打包并原子替换
到 110CN 客户端。不联网，不修改其它文件，原文件会备份到客户端
.dnf110-backup/npk/ 下。

只使用 Python 标准库（zlib/struct/hashlib/math）。
"""
from __future__ import annotations

import argparse
import hashlib
import math
import os
import shutil
import struct
import sys
import zlib
from pathlib import Path

NPK_MAGIC = b"NeoplePack_Bill\0"
IMG_MAGIC = b"Neople Img File\0"
TARGET_NAME = "sprite_interface2_nowloading_chn_addiction_prevention.NPK"
TARGET_IMG = "sprite/interface2/nowloading/chn_addiction_prevention/addiction_prevention.img"
# 2026-01-08 官方客户端同名 NPK（179,590 B），含 1600x900 背景 + 724x415 文字两帧。
OFFICIAL_SOURCE_SHA256 = "4F793DEB78E9A9DD199B73AC56B9CBD040F6FD58014AE99FBF4BE36483EBD0F9"

# 布局：旧客户端对 nowloading 图的实测绘制变换（1280x720 窗口）为
#   屏幕 = 1.0415 * 图片 + (-288.6, 0.5)
# 因此把官方文字帧放大 1.046 倍后放到 (513, 216)，显示结果与正常画面一致。
NOTICE_LAYOUT = {
    "canvas": (1600, 900),
    "background_size": (1600, 900),
    "text_size": (724, 415),
    "text_source_origin": (437, 326),
    "text_scale": 1.046,
    "text_origin": (513, 216),
}

_KEY_BASE = b"puchikon@neople dungeon and fighter "


def npk_key() -> bytes:
    """NPK 文件名 256 字节 XOR key。"""
    return bytes(
        _KEY_BASE[i] if i < len(_KEY_BASE) else b"DNF"[(i - len(_KEY_BASE)) % 3]
        for i in range(256)
    )


def read_npk(data: bytes):
    """返回 [(name, offset, size), ...]；校验魔数、数量和范围。"""
    if data[:16] != NPK_MAGIC:
        raise ValueError("不是 NPK 文件（魔数不匹配）")
    if len(data) < 52:
        raise ValueError("NPK 文件过短")
    count = struct.unpack_from("<I", data, 16)[0]
    if count <= 0 or 20 + count * 264 + 32 > len(data):
        raise ValueError("NPK 索引范围无效")
    key = npk_key()
    entries = []
    for i in range(count):
        e = 20 + i * 264
        off, size = struct.unpack_from("<II", data, e)
        rawname = bytes(data[e + 8 + j] ^ key[j] for j in range(256))
        name = rawname.split(b"\0", 1)[0].decode("ascii", "replace")
        if off + size > len(data):
            raise ValueError("NPK 条目越界: " + name)
        entries.append((name, off, size))
    return entries


def npk_checksum_ok(data: bytes) -> bool:
    count = struct.unpack_from("<I", data, 16)[0]
    chk_off = 20 + count * 264
    if chk_off + 32 > len(data):
        return False
    limit = (chk_off // 17) * 17
    return hashlib.sha256(data[:limit]).digest() == data[chk_off:chk_off + 32]


def parse_img(data: bytes):
    """解析 IMG V2，返回帧字典列表（pixels 为未压缩 BGRA/ARGB8888 字节）。"""
    if data[:16] != IMG_MAGIC:
        raise ValueError("不是 IMG V2 文件（魔数不匹配）")
    index_size, _reserved, version, count = struct.unpack_from("<IIII", data, 16)
    if version != 2 or index_size != 36 * count or count <= 0:
        raise ValueError("只支持标准 IMG V2（36 字节索引）")
    frames = []
    pos = 32 + index_size
    for i in range(count):
        typ, comp, w, h, size, x, y, mw, mh = struct.unpack_from("<IIIIIIiii", data, 32 + i * 36)
        if pos + size > len(data):
            raise ValueError("IMG 帧数据越界")
        raw = data[pos:pos + size]
        pos += size
        if comp == 6:
            pix = zlib.decompress(raw)
        elif comp == 5:
            pix = raw
        else:
            raise ValueError("不支持的 IMG 压缩方式: %d" % comp)
        if typ != 0x10:
            raise ValueError("只支持 ARGB8888(0x10) 帧，实际 0x%X" % typ)
        if len(pix) != w * h * 4:
            raise ValueError("IMG 像素长度不符")
        frames.append({
            "type": typ, "compress": comp, "w": w, "h": h, "x": x, "y": y,
            "max_w": mw, "max_h": mh, "pixels": pix,
        })
    return frames


def _lanczos3(x: float) -> float:
    if x == 0.0:
        return 1.0
    if abs(x) >= 3.0:
        return 0.0
    px = math.pi * x
    return 3.0 * math.sin(px) * math.sin(px / 3.0) / (px * px)


def _weights(src_len: int, dst_len: int):
    out = []
    for i in range(dst_len):
        center = (i + 0.5) * src_len / dst_len - 0.5
        lo = max(0, int(math.floor(center - 3.0)))
        hi = min(src_len - 1, int(math.ceil(center + 3.0)))
        ws = []
        total = 0.0
        for j in range(lo, hi + 1):
            w = _lanczos3(center - j)
            if w != 0.0:
                ws.append((j, w))
                total += w
        if total == 0.0:
            raise ValueError("重采样权重全为 0")
        out.append([(j, w / total) for j, w in ws])
    return out


def resize_bgra(src: bytes, sw: int, sh: int, dw: int, dh: int) -> bytes:
    """BGRA 直通 alpha 的 Lanczos3 重采样（对应 Pillow Image.LANCZOS 的预乘 alpha 行为）。"""
    if (sw, sh) == (dw, dh):
        return bytes(src)
    wx = _weights(sw, dw)
    wy = _weights(sh, dh)
    # 预乘：颜色 * alpha/255，alpha 保持 0..255
    src_f = [0.0] * (sw * sh * 4)
    for p in range(sw * sh):
        b, g, r, a = src[p * 4], src[p * 4 + 1], src[p * 4 + 2], src[p * 4 + 3]
        af = a / 255.0
        k = p * 4
        src_f[k] = b * af
        src_f[k + 1] = g * af
        src_f[k + 2] = r * af
        src_f[k + 3] = float(a)
    tmp = [0.0] * (dw * sh * 4)
    for y in range(sh):
        srow = y * sw * 4
        trow = y * dw * 4
        for x in range(dw):
            a0 = a1 = a2 = a3 = 0.0
            for j, w in wx[x]:
                k = srow + j * 4
                a0 += src_f[k] * w
                a1 += src_f[k + 1] * w
                a2 += src_f[k + 2] * w
                a3 += src_f[k + 3] * w
            k = trow + x * 4
            tmp[k] = a0
            tmp[k + 1] = a1
            tmp[k + 2] = a2
            tmp[k + 3] = a3
    out = bytearray(dw * dh * 4)
    for y in range(dh):
        for x in range(dw):
            a0 = a1 = a2 = a3 = 0.0
            for j, w in wy[y]:
                k = (j * dw + x) * 4
                a0 += tmp[k] * w
                a1 += tmp[k + 1] * w
                a2 += tmp[k + 2] * w
                a3 += tmp[k + 3] * w
            a = int(round(min(255.0, max(0.0, a3))))
            k = (y * dw + x) * 4
            if a <= 0:
                continue
            out[k] = min(255, max(0, int(round(a0 * 255.0 / a3))))
            out[k + 1] = min(255, max(0, int(round(a1 * 255.0 / a3))))
            out[k + 2] = min(255, max(0, int(round(a2 * 255.0 / a3))))
            out[k + 3] = a
    return bytes(out)


def compose_notice(bg_pixels: bytes, text_pixels: bytes, layout=None) -> bytes:
    """把背景帧与文字帧按布局合成为一张 1600x900 BGRA 图。"""
    L = NOTICE_LAYOUT if layout is None else layout
    width, height = L["canvas"]
    bg_w, bg_h = L["background_size"]
    text_w, text_h = L["text_size"]
    if len(bg_pixels) != bg_w * bg_h * 4 or len(text_pixels) != text_w * text_h * 4:
        raise ValueError("帧尺寸与布局不一致")
    dw = int(round(text_w * L["text_scale"]))
    dh = int(round(text_h * L["text_scale"]))
    scaled = resize_bgra(text_pixels, text_w, text_h, dw, dh)
    out = bytearray(bg_pixels)
    ox, oy = L["text_origin"]
    for y in range(dh):
        dy = oy + y
        if dy < 0 or dy >= height:
            continue
        for x in range(dw):
            dx = ox + x
            if dx < 0 or dx >= width:
                continue
            si = (y * dw + x) * 4
            sa = scaled[si + 3]
            if sa == 0:
                continue
            di = (dy * width + dx) * 4
            inv = 255 - sa
            for c in range(3):
                out[di + c] = min(255, (scaled[si + c] * sa + out[di + c] * inv + 127) // 255)
            if sa == 255:
                out[di + 3] = 255
            else:
                out[di + 3] = min(255, sa + (out[di + 3] * inv + 127) // 255)
    return bytes(out)


def build_single_frame_npk(name: str, pixels: bytes, width: int, height: int) -> bytes:
    """用一张 ARGB8888 图构造单帧 IMG V2 并封装成 NPK。"""
    if len(pixels) != width * height * 4:
        raise ValueError("像素长度与尺寸不符")
    comp = zlib.compress(pixels, 9)
    img = bytearray()
    img += IMG_MAGIC
    img += struct.pack("<IIII", 36, 0, 2, 1)
    img += struct.pack("<IIIIIIiii", 0x10, 6, width, height, len(comp), 0, 0, width, height)
    img += comp
    name_b = name.encode("ascii")
    if len(name_b) >= 256:
        raise ValueError("NPK 条目名过长")
    padded = name_b + b"\0" * (256 - len(name_b))
    key = npk_key()
    enc_name = bytes(padded[i] ^ key[i] for i in range(256))
    header = NPK_MAGIC + struct.pack("<I", 1) + struct.pack("<II", 316, len(img)) + enc_name
    assert len(header) == 284
    limit = (len(header) // 17) * 17
    checksum = hashlib.sha256(header[:limit]).digest()
    return bytes(header) + checksum + bytes(img)


def verify_source(data: bytes, layout=None, require_official=True):
    """读取并校验较新官方 NPK，返回 (bg_frame, text_frame, entry_name)。"""
    L = NOTICE_LAYOUT if layout is None else layout
    if require_official:
        sha = hashlib.sha256(data).hexdigest().upper()
        if sha != OFFICIAL_SOURCE_SHA256:
            raise ValueError(
                "源 NPK 不是已核对的 2026-01-08 官方版本（SHA256=%s，期望 %s）。"
                "请用较新官方客户端的同名文件；不要用 110CN 客户端里的旧包。"
                % (sha, OFFICIAL_SOURCE_SHA256))
    entries = read_npk(data)
    target = [e for e in entries if e[0].lower() == TARGET_IMG.lower()]
    if len(target) != 1:
        raise ValueError("源 NPK 中找不到唯一的 " + TARGET_IMG)
    name, off, size = target[0]
    frames = parse_img(data[off:off + size])
    if len(frames) != 2:
        raise ValueError("源 NPK 应为双帧（背景 + 文字），实际 %d 帧" % len(frames))
    bg, text = frames
    if (bg["w"], bg["h"]) != tuple(L["background_size"]) or (bg["x"], bg["y"]) != (0, 0):
        raise ValueError("源 NPK 背景帧尺寸/位置不符合预期")
    ts = tuple(L["text_size"])
    so = tuple(L["text_source_origin"])
    if (text["w"], text["h"]) != ts or (text["x"], text["y"]) != so:
        raise ValueError("源 NPK 文字帧尺寸/位置不符合预期")
    return bg, text, name


def make_fixed_npk(source_data: bytes, layout=None, require_official=True) -> tuple:
    L = NOTICE_LAYOUT if layout is None else layout
    bg, text, name = verify_source(source_data, L, require_official)
    pixels = compose_notice(bg["pixels"], text["pixels"], L)
    width, height = L["canvas"]
    return build_single_frame_npk(name, pixels, width, height), pixels


def _backup_path(backup_dir: Path, old_bytes: bytes) -> Path:
    backup_dir.mkdir(parents=True, exist_ok=True)
    old_sha = hashlib.sha256(old_bytes).hexdigest().upper()
    base = backup_dir / (TARGET_NAME + ".old-" + old_sha[:8])
    if base.exists():
        if base.read_bytes() == old_bytes:
            return base
        for n in range(1, 100):
            cand = backup_dir / (TARGET_NAME + ".old-" + old_sha[:8] + "-" + str(n))
            if not cand.exists() or cand.read_bytes() == old_bytes:
                return cand
        raise RuntimeError("备份文件名冲突过多")
    base.write_bytes(old_bytes)
    return base


def patch_client(client_dir: str, source_npk: str, output: str | None = None,
                 layout=None, require_official: bool = True) -> dict:
    client = Path(client_dir)
    source = Path(source_npk)
    if not source.is_file():
        raise FileNotFoundError("找不到源 NPK: " + str(source))
    source_data = source.read_bytes()
    new_data, pixels = make_fixed_npk(source_data, layout, require_official)
    new_sha = hashlib.sha256(new_data).hexdigest().upper()
    info = {"new_sha256": new_sha, "new_size": len(new_data), "client": str(client)}
    if output:
        out = Path(output)
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(new_data)
        info["output"] = str(out)
        return info
    target = client / "ImagePacks2" / TARGET_NAME
    if not target.is_file():
        raise FileNotFoundError("客户端里找不到目标 NPK: " + str(target))
    old_data = target.read_bytes()
    info["old_sha256"] = hashlib.sha256(old_data).hexdigest().upper()
    if old_data == new_data:
        info["status"] = "already-fixed"
        return info
    backup = _backup_path(client / ".dnf110-backup" / "npk", old_data)
    info["backup"] = str(backup)
    tmp = target.with_name(target.name + ".tmp")
    try:
        tmp.write_bytes(new_data)
        os.replace(str(tmp), str(target))
    except PermissionError:
        try:
            if tmp.exists():
                tmp.unlink()
        except OSError:
            pass
        raise RuntimeError("目标 NPK 正被占用，请先完全退出 DNF.exe（以及使用它的工具）后重试。")
    # 回读校验
    check = target.read_bytes()
    if hashlib.sha256(check).hexdigest().upper() != new_sha:
        raise RuntimeError("写入后回读哈希不一致")
    if not npk_checksum_ok(check):
        raise RuntimeError("写入后 NPK 校验失败")
    entries = read_npk(check)
    if len(entries) != 1 or entries[0][0].lower() != TARGET_IMG.lower():
        raise RuntimeError("写入后 NPK 条目不符合预期")
    frames = parse_img(check[entries[0][1]:entries[0][1] + entries[0][2]])
    width, height = NOTICE_LAYOUT["canvas"] if layout is None else layout["canvas"]
    if len(frames) != 1 or (frames[0]["w"], frames[0]["h"]) != (width, height):
        raise RuntimeError("写入后 IMG 帧不符合预期")
    if frames[0]["pixels"] != pixels:
        raise RuntimeError("写入后像素回读不一致")
    info["status"] = "fixed"
    return info


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="修复 110CN 客户端健康游戏忠告加载画面的 NPK")
    parser.add_argument("--client", required=True, help="110CN 客户端根目录（含 ImagePacks2）")
    parser.add_argument("--source-npk", required=True,
                        help="较新官方客户端同名 NPK（2026-01-08 版，179,590 B）")
    parser.add_argument("--output", help="只生成修好的 NPK 到该路径，不改客户端")
    parser.add_argument("--skip-source-check", action="store_true",
                        help="仅调试：不校验源 NPK 是否为官方哈希")
    args = parser.parse_args(argv)
    try:
        info = patch_client(args.client, args.source_npk, args.output,
                            require_official=not args.skip_source_check)
    except (ValueError, OSError, RuntimeError) as exc:
        print("失败: " + str(exc), file=sys.stderr)
        return 1
    if info.get("status") == "already-fixed":
        print("客户端已是修复后的单帧包，无需改动（SHA256=%s）。" % info["new_sha256"])
        return 0
    print("旧 NPK SHA256: " + str(info.get("old_sha256", "-")))
    print("新 NPK SHA256: " + info["new_sha256"] + "（%d 字节）" % info["new_size"])
    if info.get("backup"):
        print("已备份旧包: " + info["backup"])
    if info.get("output"):
        print("候选已写出: " + info["output"])
    else:
        print("已替换: 客户端 ImagePacks2/" + TARGET_NAME)
        print("请完全退出并重启游戏后查看加载画面（1280x720 窗口下布局按正常画面校准）。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
