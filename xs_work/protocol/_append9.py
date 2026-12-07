# -*- coding: utf-8 -*-
"""Append section 9 (handshake probe results) to the protocol document."""
from __future__ import annotations

import io
from pathlib import Path

DOC = Path(__file__).with_name("网关协议分析.md")

SECTION = """

---

## 9. 方案①：握手是否控制上行加密（结论：不控制）

**目的**：如果服务端能在握手（msgId=2）里回一个“关加密”的标志，客户端就可能改发明文，从而省掉逆向密码学这一步。

**做法**：`server/hs_probe.py` 按连接轮换变体重放登录突发，只替换 msgId=2 的握手体：
`baseline`（原值 6370514155324975211）、`v=0`、`v=1`、`v=2`、`v=0xFFFFFFFFFFFFFFFF`、`empty`。
每收到一帧就判定：msgid<=4096 且 body 能完整 protobuf 解析 ⇒ 记为 `PLAIN`，否则 `enc`。

**结果**：6 个变体累计 0 条明文帧，客户端上行始终是密文。`v=0` 时客户端只发 4 帧就收尾，像是把该字段当会话 ID 校验失败。

**附带测出的密文性质**（重要）：

| 观察 | 含义 |
|---|---|
| 首帧前 2 字节恒为 46466、body 15 B 中前 5 B 恒为 `f3 93 90 5a 76` | 同一明文在同一位置产生同一密文 |
| 6/8/13 B 小帧的“msgId”每次会话都不同（57980/35968/53654…） | 头部也在密文里，只有 4 字节长度前缀是明文 |
| 209 B 登录请求只在真登录后出现一次 | 该帧是“账号/会话绑定”请求 |
| 跨会话相同前缀密文相同 | **固定 key + 固定 IV 的确定性加密**，密钥写死在客户端 |

**密钥字典攻击失败**：`server/crack_key.py` 用 `literals.txt`(19,563) + `names.txt`(117,987) + 常见口令共 **248,742** 个候选 key，分别试 RC4 与重复 XOR，判定标准同上 ⇒ **0 命中**。说明不是“拿包里某个字符串当 key 的 RC4/XOR”。

**已排除**：标准 AES（S-box 出现 0 次）、ChaCha20（常量 0 次）、OpenSSL 调用（libil2cpp 只导入 liblog/libm/libdl/libc）、握手开关。

**仍在候选**：每帧重置 keystream 的 RC4（key 非字典串，可能由多段常量拼接/派生）、XXTEA 一类自研分组密码（TEA delta 在 libil2cpp 里出现 12 次，但都在哈希工具里，未证实用于网络层）、以及“先压缩再加密”的组合。

**下一步（方案②）**：用 Il2CppDumper 的 RVA 逐个反编译 `RC4.Encrypt 0x4E81827`、`PhxhSDK.CryptoUtils`、`LocalInfoEncrypt.Encrypt 0x4F349B9` 与 `FrameSyncClientSender.Send* 0x4F0C705/0x4F0C9D6/0x4F0CA60`，从“谁调用加密、key 从哪来”倒推；必要时用 PE 包装 + 指定入口点让 Ghidra 建函数。
"""


def main() -> int:
    text = io.open(DOC, encoding="utf-8").read()
    cut = text.find("## 9.")
    if cut != -1:
        text = text[:cut]
    if not text.endswith("\n"):
        text += "\n"
    io.open(DOC, "w", encoding="utf-8").write(text.rstrip("\n") + "\n" + SECTION)
    print("written", DOC, len(text) + len(SECTION))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
