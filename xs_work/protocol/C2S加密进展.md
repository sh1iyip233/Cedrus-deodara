> 历史中间态：本页结论已由 [C2S加密已破译.md](C2S加密已破译.md) 取代；保留当时命令和未决判断供追溯，不得用其启动现行网关。现行入口与 C# 证据见 ../server-net/MIGRATION_PY_TO_CS.md。

# C→S 加密：已攻破一半（2026-11-07 18:30）

## 已确认的协议事实

```
C->S: uint32 LE len(明文) | RC4( msgid u16 LE | seq u32 LE | protobuf )
S->C: uint32 LE len(明文) | msgid u16 LE | protobuf        （不加密）
```

## 已攻破

1. **RC4 初始 S-box 已从内存提取**：`capture/sbox_init.json`（256 项 u32，跨会话一致）。
2. **首帧（msgid=1，17 B，DH 公钥）已能用它解出**：
   `01 00 | 00 00 00 00 | 10 <varint>`，varint = 64 位 DH 公钥。
3. **心跳帧（13 B）也是同一条流**：`cap_gw.txt` 的 13 B 帧按 13 字节步进推进即可解。

## 卡点（现状）

- 握手回复之后客户端发的 **209 B 登录帧解不出**（任何 offset / 任何已捕获 S-box 都不满足 msgid≤4096 + protobuf 合法）。
- 内存里存在**第二个 RC4Cipher 实例**，其 KSA 结果（倒推到 i=j=0）与静态 S-box **不同**
  ⇒ 握手成功后客户端用 DH 共享密钥**重新 KSA** 了会话 cipher。
- 已存 `capture/sbox_sess.json`（该实例倒推得到的 S），但对 209 B 帧仍解不出
  ⇒ 要么握手后 cipher 双向共用（收发共享一条流，偏移要算上 S->C 字节数），
  要么登录帧另有外层加密（`LTSimpleEncrypt`/AES）。

## 下一步（按性价比排序）

1. **读 `NetClient` 实例字段**：`m_dh64 @80`、`m_nPrivateKey @88`、`m_nPublicKey @96`
   （Payload 扫 GC 堆找 `Gameplay.Net.NetClient` klass），配合 `Framework.DH64` 的
   `pow_mod_p/Secret` 直接算出共享密钥，再 KSA 一次即可完全复现会话 cipher。
2. 若密钥算法是 64 位 DH，还需要 `p`/`g` 常数：可从 `DH64` 类方法 IL 或运行时 hook
   `DH64.Secret` 的参数里拿。
3. 备用：hook `NetTcp.Send`，在加密前把 `NetWriter.m_Stream` 的明文 buffer dump 出来
   （拿到登录帧明文即可反推 key stream，一步到位）。

## 复现命令

```bash
# 起服务（用固定 key 解首帧，日志打印 mid/seq）
cd /d/Cedrus\ deodara/xs_work/server && python srv2.py
# 部署带 payload 的包并启动
cd /d/Cedrus\ deodara/xs_repack && bash deploy.sh
```
