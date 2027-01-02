# 110CN 健康游戏忠告加载画面修复

适用：110CN 客户端（47.0.16.0，网格/资源包为 2024-01-11 版本）。工具只使用 Python 标准库，不联网。

## 现象与原因

- 现象：加载画面“健康游戏忠告”整体偏上/偏左，底部露出选角界面的“创建角色 / 删除 / 游戏开始 / 结束游戏”按钮，并且缺少“官方不支持并会定期打击第三方交易，请各位玩家珍惜账号。”一行。
- 该画面是客户端自己的 `nowloading` 加载画面，文字与背景都在
  `ImagePacks2/sprite_interface2_nowloading_chn_addiction_prevention.NPK` 的
  `sprite/interface2/nowloading/chn_addiction_prevention/addiction_prevention.img` 里，不是服务端或登录器绘制。
- 旧包（2024-01-11，226,618 B）只有 **1 帧 1600×600** 的整图，没有“第三方交易”一行；铺不满 16:9 的加载画面。
- 较新官方客户端（2026-01-08 起，179,590 B，SHA256 `4F793DEB78E9A9DD199B73AC56B9CBD040F6FD58014AE99FBF4BE36483EBD0F9`）改为 **2 帧**：1600×900 背景帧 + 位于 (437,326) 的 724×415 文字帧（含“第三方交易”一行）。
- 实测 47.0.16.0 客户端绘制这张 nowloading 图时**只绘第 0 帧**，直接换官方双帧包只会显示全屏背景、没有文字；它的摆放也不是居中：1280×720 窗口中实测变换为 `屏幕坐标 ≈ 1.0415 × 图片坐标 + (−288.6, 0.5)`。
- 因此需要把官方两帧预合成为 **一张 1600×900 单帧图**，并按上述变换补偿文字位置：文字帧放大 1.046 倍后放在 (513, 216)。

## 用法

在仓库根目录执行（Windows 示例）：

```powershell
python -X utf8 Tool/HealthNotice110/test_patch_notice.py

# 先完全退出游戏；--client 指向 110CN 客户端目录（含 ImagePacks2）
# --source-npk 指向你本机较新官方客户端的同名文件（不入库）
python -X utf8 Tool/HealthNotice110/patch_notice.py `
  --client "D:\#DNF 110CN\110CN_Client" `
  --source-npk "D:\WeGameApps\地下城与勇士：创新世纪\ImagePacks2\sprite_interface2_nowloading_chn_addiction_prevention.NPK"
```

- 目标 NPK 被占用时（游戏/工具正在读它）会报错退出，不会写一半；请完全退出 `DNF.exe` 后重跑。
- 旧文件会备份到 `<client>/.dnf110-backup/npk/sprite_interface2_nowloading_chn_addiction_prevention.NPK.old-<旧哈希前8位>`（已存在同内容备份不重复写）。
- 重复执行是幂等的（已是修复后的包会提示 `already-fixed`）。
- `--output <path>` 只把候选 NPK 写到指定路径，不改客户端，便于先审阅。
- 默认要求源 NPK 为上面那个官方 SHA256；`--skip-source-check` 仅用于调试/自测，不要用于实际修复。
- 工具不包含、不下载任何游戏资源；源 NPK 和客户端均需用户自备。

## 规则与回读

- 输出是单帧 IMG V2：`ARGB8888(0x10)`、`zlib(0x06)`、`1600×900`、帧位置 (0,0)。
- 写入前用同一输入算出新 NPK；写入后用同一路径回读：SHA256 一致、NPK 头部校验一致、恰好 1 个目标 IMG、1 帧 1600×900、像素逐字节等于预期合成结果。
- NPK 结构：`NeoplePack_Bill\0` + 文件数 + 每项 264 字节[偏移, 长度, 名称(256 字节 XOR)] + 32 字节 SHA256 校验 + 数据；名称 XOR key 见 `npk_key()`；校验取 `20 + 264×文件数` 的头部长度，按 17 向下取整后对前缀做 SHA256。
- IMG 结构：`Neople Img File\0` + 索引表长度 + 保留 + 版本(2) + 帧数 + 每帧 36 字节[类型, 压缩, 宽, 高, 长度, x, y, 画布宽, 画布高] + 帧数据。
- 文字层放大使用 Lanczos3（预乘 alpha）；纯 Python 浮点重采样与 Pillow `Image.LANCZOS` 的结果只有边缘 ±1~几级的抗锯齿差异，缩略图对比一致。

## 验证

- `test_patch_notice.py` 使用合成帧覆盖：NPK/IMG 单帧往返、校验、同尺寸/放大/半透明合成、错误画布拒绝、打补丁备份/幂等/`--output`。
- 实机（1280×720 窗口，47.0.16.0 客户端）：旧包错位露按钮；官方双帧包只显示背景；本工具输出 267,442 B 版本在游戏内显示标题、四行正文、“官方不支持并会定期打击第三方交易，请各位玩家珍惜账号。”一行及底部三行小字，位置与正常画面一致（由用户验收）。

## 边界与回滚

- 位置补偿按 1280×720 窗口校准；换游戏窗口分辨率后布局可能再次偏移，需要重新拟合 `NOTICE_LAYOUT` 中的 `text_scale` / `text_origin`。
- 只修正 110CN 旧客户端的 `chn_addiction_prevention` 加载图；不改 `DNF.exe`、`Script.pvf` 或其它 NPK，不动服务端与存档。
- 回滚：把 `.dnf110-backup/npk/` 下旧包复制回 `ImagePacks2/` 的原文件名即可（先退出游戏）。
