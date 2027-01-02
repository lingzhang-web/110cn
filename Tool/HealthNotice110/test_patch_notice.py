#!/usr/bin/env python3
"""离线自测：不依赖游戏客户端、官方 NPK 或第三方库。"""
from __future__ import annotations

import hashlib
import struct
import sys
import tempfile
import unittest
import zlib
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import patch_notice as p


def solid(w, h, b, g, r, a=255):
    return bytes((b, g, r, a)) * (w * h)


def build_two_frame_npk(layout):
    bw, bh = layout["background_size"]
    tw, th = layout["text_size"]
    sx, sy = layout["text_source_origin"]
    bg = solid(bw, bh, 10, 20, 30)
    fg = solid(tw, th, 200, 100, 50, 255)
    bg_z, fg_z = zlib.compress(bg, 9), zlib.compress(fg, 9)
    entries = (
        struct.pack("<IIIIIIiii", 0x10, 6, bw, bh, len(bg_z), 0, 0, bw, bh)
        + struct.pack("<IIIIIIiii", 0x10, 6, tw, th, len(fg_z), sx, sy, bw, bh)
    )
    img = b"Neople Img File\0" + struct.pack("<IIII", 36 * 2, 0, 2, 2) + entries + bg_z + fg_z
    name = p.TARGET_IMG.encode("ascii")
    padded = name + b"\0" * (256 - len(name))
    key = p.npk_key()
    enc = bytes(padded[i] ^ key[i] for i in range(256))
    header = b"NeoplePack_Bill\0" + struct.pack("<I", 1) + struct.pack("<II", 316, len(img)) + enc
    limit = (len(header) // 17) * 17
    return header + hashlib.sha256(header[:limit]).digest() + img


SMALL_LAYOUT = {
    "canvas": (64, 36),
    "background_size": (64, 36),
    "text_size": (20, 12),
    "text_source_origin": (10, 8),
    "text_scale": 1.5,
    "text_origin": (30, 10),
    "background_color": (10, 20, 30),
    "text_color": (200, 100, 50),
}


class NpkImgTests(unittest.TestCase):
    def test_single_frame_roundtrip_and_checksum(self):
        pix = bytes((32, 64, 128, 255)) * 12
        npk = p.build_single_frame_npk("sprite/test/sample.img", pix, 4, 3)
        self.assertTrue(p.npk_checksum_ok(npk))
        entries = p.read_npk(npk)
        self.assertEqual([e[0] for e in entries], ["sprite/test/sample.img"])
        _, off, size = entries[0]
        frames = p.parse_img(npk[off:off + size])
        self.assertEqual(len(frames), 1)
        self.assertEqual((frames[0]["w"], frames[0]["h"], frames[0]["x"], frames[0]["y"]), (4, 3, 0, 0))
        self.assertEqual(frames[0]["pixels"], pix)

    def test_rejects_non_v2_and_small_buffers(self):
        with self.assertRaises(ValueError):
            p.parse_img(b"not an img" + b"\0" * 40)
        with self.assertRaises(ValueError):
            p.parse_img(b"Neople Img File\0" + struct.pack("<IIII", 36, 0, 3, 1) + b"\0" * 36)
        with self.assertRaises(ValueError):
            p.read_npk(b"bad")


class ComposeTests(unittest.TestCase):
    def test_same_size_layer_is_exact(self):
        layout = dict(SMALL_LAYOUT, text_scale=1.0, text_origin=(3, 2))
        bg = solid(64, 36, 10, 20, 30)
        fg = solid(20, 12, 200, 100, 50)
        out = p.compose_notice(bg, fg, layout)
        w = 64
        self.assertEqual(out[(0 * w + 0) * 4:(0 * w + 0) * 4 + 4], bytes((10, 20, 30, 255)))
        self.assertEqual(out[(2 * w + 3) * 4:(2 * w + 3) * 4 + 4], bytes((200, 100, 50, 255)))
        self.assertEqual(out[(30 * w + 40) * 4:(30 * w + 40) * 4 + 4], bytes((10, 20, 30, 255)))

    def test_scaled_layer_geometry_and_solid_color(self):
        bg = solid(64, 36, 10, 20, 30)
        fg = solid(20, 12, 200, 100, 50)
        out = p.compose_notice(bg, fg, SMALL_LAYOUT)
        w = 64
        # 文字层 20x12 * 1.5 = 30x18，放在 (30,10)；内部像素仍为纯色
        self.assertEqual(out[(15 * w + 40) * 4:(15 * w + 40) * 4 + 4], bytes((200, 100, 50, 255)))
        # 区域外仍是背景
        self.assertEqual(out[(5 * w + 5) * 4:(5 * w + 5) * 4 + 4], bytes((10, 20, 30, 255)))

    def test_semi_transparent_over_background(self):
        layout = dict(SMALL_LAYOUT, text_scale=1.0, text_origin=(0, 0))
        bg = solid(64, 36, 0, 0, 0)
        fg = solid(20, 12, 200, 100, 50, 128)
        out = p.compose_notice(bg, fg, layout)
        px = out[0:4]
        for c, v in zip(px, (200, 100, 50)):
            self.assertAlmostEqual(c, v * 128 / 255, delta=1.0)


class PatchFlowTests(unittest.TestCase):
    def test_source_validation_and_patch_end_to_end(self):
        source = build_two_frame_npk(SMALL_LAYOUT)
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            src = root / "official.NPK"
            src.write_bytes(source)
            client = root / "client"
            (client / "ImagePacks2").mkdir(parents=True)
            target = client / "ImagePacks2" / p.TARGET_NAME
            old = b"old-110cn-notice-npk"
            target.write_bytes(old)

            # 默认布局与合成源尺寸不符时，必须在写客户端前拒绝
            with self.assertRaises(ValueError):
                p.verify_source(source, p.NOTICE_LAYOUT, False)

            info = p.patch_client(str(client), str(src), layout=SMALL_LAYOUT, require_official=False)
            self.assertEqual(info["status"], "fixed")
            new_bytes = target.read_bytes()
            self.assertEqual(hashlib.sha256(new_bytes).hexdigest().upper(), info["new_sha256"])
            self.assertTrue(p.npk_checksum_ok(new_bytes))
            entries = p.read_npk(new_bytes)
            frames = p.parse_img(new_bytes[entries[0][1]:entries[0][1] + entries[0][2]])
            self.assertEqual(len(frames), 1)
            self.assertEqual((frames[0]["w"], frames[0]["h"]), (64, 36))
            self.assertEqual(Path(info["backup"]).read_bytes(), old)

            again = p.patch_client(str(client), str(src), layout=SMALL_LAYOUT, require_official=False)
            self.assertEqual(again["status"], "already-fixed")

            out = root / "candidate.NPK"
            p.patch_client(str(client), str(src), str(out), layout=SMALL_LAYOUT, require_official=False)
            self.assertEqual(out.read_bytes(), new_bytes)


if __name__ == "__main__":
    unittest.main()
