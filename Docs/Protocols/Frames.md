# 传输帧与分发视图

入口：Server/src/Serve100.Protocol/PacketCodec.cs、FrameAccumulator.cs、PacketFields.cs。所有多字节整数按该codec小端实现；总长度包含帧头。协议登记见[Registry](Registry.json)。

| 传输 | 帧头 | 帧头字段 |
| --- | --- | --- |
| Channel | 11字节 | @0方向前缀，@1 U8 opcode，@2 I32总长度，@6 U32保留，@10标记 |
| Game C2S | 13字节 | @0 U8 class，@1 U16 opcode，@3 I32总长度，@7 U32 CRC，@11 U16 sequence |
| Game S2C | 16字节 | 前13字节及回复保留/压缩标记字段 |

Channel请求前缀0、回复0x7C，保留字段0、标记1。Game普通CRC覆盖raw[11..]，使用源码的0x4DB89129表规则；不能用常见IEEE CRC替换。class0的特定压缩回复具有独立标记与校验处理，以Encode/Decode代码和测试为准。Channel保护、压缩限制也在codec内，不把解密后内容当线上原始字节。

接收上限、半包粘包、坏长度、CRC、解压上限均由Protocol与真实TCP测试验证。一般帧上限1MiB，Channel请求上限4096字节。FrameAccumulator只负责拆帧，业务拒绝由模块解释。

每条连接的 FrameAccumulator 在首次收包时分配缓冲，随后按实际收到的字节增长。帧头声明的长度不会触发预分配。缓冲预算仍为配置的最大帧加一个接收块，以便同一次读取容纳上一帧的尾部和下一帧的开头。

[LauncherCompatibility](../../Server/tests/Serve100.Tests/ProtocolFixtures/LauncherCompatibility.cs) 在测试中将线上回复投影为特定原生消费者视图。[LocalAvatarBoxPackets](../../Server/tests/Serve100.Tests/ProtocolFixtures/LocalAvatarBoxPackets.cs) 仅供时装礼盒协议样本校验。二者不随服务端发布。抓到的opcode、长度与客户端解析入口可能因此不同；排查时分别保存线上完整帧、解码包体和分发视图，不在日志里改写原帧。改动验证受影响的独立字节向量、对应协议组及代表性TCP/消费者边界，不默认运行完整basic；新增线上兼容结论另需实际外部证据和UI观察。
