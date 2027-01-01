# 2021 全年活动 PVF 候选工具

此目录是离线维护工具，不接入服务端运行链。格式依据为本仓库 `Server/src/Serve100.Infrastructure/Resources/NativePvf100` 的 `PvfArchive.cs`、`PvfDecryptor.cs` 和本目录的 Python 工具。需要 Python 3.11+ 和 `cryptography==44.0.0`。不内嵌真实解码配置，不读取玩家库。

从仓库根目录执行，所有输出使用新的路径：

```powershell
python Tool/Festival2021/patch_pvf.py `
  --source '<原始 Script.pvf>' `
  --sidecar '<配套 sk.dat>' `
  --profile '<配套 Client100Profile.json>' `
  --manifest '<精确替换清单.json>' `
  --output '<新候选 Script.pvf>' `
  --receipt '<新候选收据.json>'

python -m unittest discover -s Tool/Festival2021 -p 'test_*.py' -v
```

工具不会原位写入，也不覆盖已有输出。临时文件与候选位于同一目录，写入并 `fsync` 后以不可覆盖的硬链接原子发布；文件系统不支持硬链接时会拒绝发布。收据在候选成功发布后单独发布，收据写入失败时已验证候选可能保留，原输入始终不写。完成候选后必须继续用服务端原生读取器和对应业务用例验证；本工具的读回不代表客户端 UI 验收。

## 清单格式

根对象只接受以下三个字段。`sourceSha256` 绑定原始封装 PVF 的完整字节，`expectedRawSha256` 绑定目标 `PvfArchive.ReadRaw` 返回的字节；二者均必填。

```json
{
  "format": "festival2021-pvf-patch/v1",
  "sourceSha256": "<64位原PVF SHA256>",
  "replacements": [
    {
      "path": "etc/existing.etc",
      "expectedRawSha256": "<64位原raw SHA256>",
      "tokenSplices": [
        {
          "at": 12,
          "deleteCount": 1,
          "insert": [
            {"type": 0, "int": 2030},
            {"type": 3, "string": "[existing tag]"},
            {"type": 6, "string": "全年同时开放"},
            {"rawHex": "0500000000"}
          ]
        }
      ]
    }
  ]
}
```

`path` 必须为既有文件的相对规范路径；大小写和反斜线可匹配，但清单内重复目标与档案中重复命中的目标均拒绝。不添加目录项或删除资源。未知清单字段、重复 JSON 键、空清单和摘要不符均拒绝。

每个 `type=1` 脚本的 raw 从第零字节起由五字节 token 组成，没有额外两字节头。`at` 是原 raw 中从零计数的 token 下标；`deleteCount` 是删除 token 数，零表示插入。所有 splice 坐标均参照原 raw，必须递增且不重叠。没有包含在 splice 中的 token 逐字节保留，特别是尚无完整语义的 type 5/7。

可编译 token 为 type 0 的有符号 int32，以及 type 3/6/8 的字符串（3 为标签，6/8 为字符串）。`rawHex` 必须恰为一个五字节原始 token，可保留 float、type 5/7 等未知类型的原始位。字符串只追加到既有字符串池，ASCII 使用字节池，其他文字使用 UTF-16LE 池；原字符串偏移不变。

需要精确替换整个 raw 时，将 `tokenSplices` 换成 `rawBase64`，两者必须二选一。不会修改原 `DataType`；type 1 raw 必须仍按五字节对齐。不要用解码文本重编译整个旧脚本，否则可能丢失未知 token。

## 格式保留与重复执行

保留原目录项数量、顺序、名称/目录偏移、类型、哈希区、原有字符串池字节和所有原始压缩 chunk。修改文件的 raw 进入一个新增 chunk，原目录项仅更新 chunk/offset/size；新组记录写入压缩累计结束位置和实际展开长度。头部只更新 bodySize、GroupCount、NameSize，其他字段原样保留；组表与字符串池按 Native protected 算法重新编码。

封装沿用配套 `sk.dat`：RSA PKCS#1 v1.5 逐块解出密钥表，用 profile 的 master AES-CBC 解密整 256 字节范围，再对每个 10 MiB 区域的前 10 KiB 执行无填充 AES-CBC。候选必须继续落在同一份密钥表支持的最后分段长度范围内，越界时拒绝，不重写或生成 `sk.dat`。

相同输入、清单和 zlib 版本可重复生成字节相同的候选。以原始清单再处理已修改候选会因源摘要不同而拒绝。所有 raw 都不变化时，输出与原 PVF 完全相同，收据为 `NO_CHANGE`，不增加 chunk。

收据保存输入/候选摘要、清单文件原字节摘要（CLI）、规范化清单摘要、zlib 版本及各目标的前后 raw 摘要与大小。收据和控制台不会输出密钥、PEM 或解码配置内容。PVF、配套密钥/profile、真实清单与候选收据保留在本机授权目录，不纳入 Git。
