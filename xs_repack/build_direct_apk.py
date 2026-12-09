#!/usr/bin/env python3
"""
生成免 Root、免 adb reverse、免 iptables 转发的 MuMu 直连私服 APK：
- 基于原版 APK (xs_1.1.0_586_20260803_051212_baa29.apk) 与纯净 lib/x86_64/libil2cpp.so；
- 在 PT_NOTE 槽位 (phdr[10]) 追加 PF_R|PF_X 段 (BASE=0x6900000，16KB 对齐兼容 Android 15)；
- Hook connect@PLT (0x5f407d0)：仅当目标端口为 32011 (AF_INET 或 AF_INET6) 时，
  在本地栈副本中将目标 IP 重写为 10.0.2.2 (MuMu 宿主机回环映射)，再调用原 libc!connect；
- 其他所有端口（B站登录、CDN 热更等）零开销直接跳转原 connect@GOT。
"""
import os
import struct
import subprocess
import zipfile

OUT_DIR = os.path.dirname(os.path.abspath(__file__))
WORK_ROOT = os.path.dirname(OUT_DIR)
SRC_APK = os.environ.get("SRC_APK", os.path.join(WORK_ROOT, "xs_1.1.0_586_20260803_051212_baa29.apk"))
SRC_SO = os.environ.get("SRC_SO", os.path.join(WORK_ROOT, "xs_apk", "lib__x86_64__libil2cpp.so"))
OUT_SO = os.path.join(OUT_DIR, "libil2cpp_direct.so")
BASE_APK = os.path.join(OUT_DIR, "direct_base.apk")
ALIGNED_APK = os.path.join(OUT_DIR, "direct_aligned.apk")
SIGNED_APK = os.path.join(OUT_DIR, "direct_signed.apk")
KEYSTORE = os.path.join(OUT_DIR, "debug.keystore")
BT_DIR = os.environ.get("ANDROID_BUILD_TOOLS", r"C:\Users\ASUS-PC\AppData\Local\Android\Sdk\build-tools\36.1.0")
JDK_BIN = os.path.join(os.environ["JAVA_HOME"], "bin") if os.environ.get("JAVA_HOME") else r"C:\Program Files\Java\jdk-21\bin"

PLT_CONNECT_VA = 0x5F407D0
PLT_CONNECT_OFF = 0x5F3C7D0
GOT_CONNECT_VA = 0x630AE40
CAVE_BASE_VA = 0x6900000
TARGET_PORT_NET = 0x0B7D        # htons(32011) -> 0x7d, 0x0b -> LE uint16 0x0b7d
TARGET_IPV4_NET = 0x0202000A    # 10.0.2.2 -> 0x0a, 0x00, 0x02, 0x02 -> LE uint32


def build_stub(base_va: int, got_va: int) -> bytes:
    code = bytearray()
    labels: dict[str, int] = {}
    fixups: list[tuple[int, str]] = []

    def emit(b: bytes):
        code.extend(b)

    def mark(name: str):
        labels[name] = len(code)

    def jcc32(op2: bytes, target: str):
        emit(op2)
        fixups.append((len(code), target))
        emit(b"\x00\x00\x00\x00")

    def rip_indirect(op2: bytes, target_va: int):
        # op2 = b"\xff\x15" (call [rip+disp32]) or b"\xff\x25" (jmp [rip+disp32])
        next_va = base_va + len(code) + 6
        disp = target_va - next_va
        emit(op2 + struct.pack("<i", disp))

    # --- Entry: rdi=sockfd, rsi=addr, rdx=addrlen ---
    emit(b"\x48\x85\xf6")                               # test rsi, rsi
    jcc32(b"\x0f\x84", "orig")                          # jz orig
    emit(b"\x83\xfa\x10")                               # cmp edx, 16
    jcc32(b"\x0f\x82", "orig")                          # jb orig
    emit(b"\x66\x81\x7e\x02" + struct.pack("<H", TARGET_PORT_NET))  # cmp word [rsi+2], htons(32011)
    jcc32(b"\x0f\x85", "orig")                          # jne orig
    emit(b"\x0f\xb7\x06")                               # movzx eax, word [rsi]
    emit(b"\x83\xf8\x02")                               # cmp eax, AF_INET (2)
    jcc32(b"\x0f\x84", "rewrite_v4")                    # je rewrite_v4
    emit(b"\x83\xf8\x0a")                               # cmp eax, AF_INET6 (10)
    jcc32(b"\x0f\x85", "orig")                          # jne orig
    emit(b"\x83\xfa\x1c")                               # cmp edx, 28
    jcc32(b"\x0f\x82", "orig")                          # jb orig

    # --- rewrite_v6: copy 28B sockaddr_in6 to stack & force ::ffff:10.0.2.2 ---
    mark("rewrite_v6")
    emit(b"\x48\x83\xec\x28")                           # sub rsp, 40 (keeps 16B alignment)
    emit(b"\x48\x8b\x06")                               # mov rax, [rsi]
    emit(b"\x48\x89\x04\x24")                           # mov [rsp], rax
    emit(b"\x48\x8b\x46\x08")                           # mov rax, [rsi+8]
    emit(b"\x48\x89\x44\x24\x08")                       # mov [rsp+8], rax
    emit(b"\x48\x8b\x46\x10")                           # mov rax, [rsi+16]
    emit(b"\x48\x89\x44\x24\x10")                       # mov [rsp+16], rax
    emit(b"\x8b\x46\x18")                               # mov eax, [rsi+24]
    emit(b"\x89\x44\x24\x18")                           # mov [rsp+24], eax
    emit(b"\x31\xc0")                                   # xor eax, eax
    emit(b"\x48\x89\x44\x24\x08")                       # mov [rsp+8], rax (bytes 8..15 = 0)
    emit(b"\xc7\x44\x24\x10\x00\x00\xff\xff")           # mov dword [rsp+16], 0xffff0000
    emit(b"\xc7\x44\x24\x14" + struct.pack("<I", TARGET_IPV4_NET))  # mov dword [rsp+20], 10.0.2.2
    emit(b"\x48\x89\xe6")                               # mov rsi, rsp
    rip_indirect(b"\xff\x15", got_va)                   # call [rip + got_connect]
    emit(b"\x48\x83\xc4\x28")                           # add rsp, 40
    emit(b"\xc3")                                       # ret

    # --- rewrite_v4: copy 16B sockaddr_in to stack & force 10.0.2.2 ---
    mark("rewrite_v4")
    emit(b"\x48\x83\xec\x18")                           # sub rsp, 24 (keeps 16B alignment)
    emit(b"\x48\x8b\x06")                               # mov rax, [rsi]
    emit(b"\x48\x89\x04\x24")                           # mov [rsp], rax
    emit(b"\x48\x8b\x46\x08")                           # mov rax, [rsi+8]
    emit(b"\x48\x89\x44\x24\x08")                       # mov [rsp+8], rax
    emit(b"\xc7\x44\x24\x04" + struct.pack("<I", TARGET_IPV4_NET))  # mov dword [rsp+4], 10.0.2.2
    emit(b"\x48\x89\xe6")                               # mov rsi, rsp
    rip_indirect(b"\xff\x15", got_va)                   # call [rip + got_connect]
    emit(b"\x48\x83\xc4\x18")                           # add rsp, 24
    emit(b"\xc3")                                       # ret

    # --- orig: tail-call original connect via GOT ---
    mark("orig")
    rip_indirect(b"\xff\x25", got_va)                   # jmp [rip + got_connect]

    for pos, target in fixups:
        rel = labels[target] - (pos + 4)
        struct.pack_into("<i", code, pos, rel)

    return bytes(code)


def patch_so() -> bytes:
    d = bytearray(open(SRC_SO, "rb").read())
    orig_plt = bytes(d[PLT_CONNECT_OFF:PLT_CONNECT_OFF + 6])
    expected_plt = bytes.fromhex("ff256aa63c00")
    assert orig_plt == expected_plt, f"unexpected connect@plt bytes: {orig_plt.hex()}"

    stub = build_stub(CAVE_BASE_VA, GOT_CONNECT_VA)
    print(f"[patch] stub size={len(stub)} bytes, hex={stub.hex()}")

    pad = (-len(d)) % 0x4000
    d += b"\x00" * pad
    cave_off = len(d)
    # Pad cave to 0x1000 bytes for clean PT_LOAD
    d += stub + b"\x90" * (0x1000 - len(stub))

    e_phoff = struct.unpack_from("<Q", d, 0x20)[0]
    e_phentsize = struct.unpack_from("<H", d, 0x36)[0]
    ph10 = e_phoff + 10 * e_phentsize
    p_type = struct.unpack_from("<I", d, ph10)[0]
    assert p_type == 4, f"phdr[10] expected PT_NOTE(4), got {p_type}"

    # Convert PT_NOTE -> PT_LOAD (PF_R | PF_X = 5, align = 0x4000)
    struct.pack_into("<IIQQQQQQ", d, ph10, 1, 5, cave_off, CAVE_BASE_VA, CAVE_BASE_VA, 0x1000, 0x1000, 0x4000)

    # Patch connect@plt first 6 bytes: jmp rel32 -> CAVE_BASE_VA; nop (preserve lazy resolver at +6)
    rel = CAVE_BASE_VA - (PLT_CONNECT_VA + 5)
    d[PLT_CONNECT_OFF:PLT_CONNECT_OFF + 6] = b"\xe9" + struct.pack("<i", rel) + b"\x90"

    open(OUT_SO, "wb").write(d)
    print(f"[patch] wrote {OUT_SO} ({len(d)} bytes), cave_off={hex(cave_off)} -> va={hex(CAVE_BASE_VA)}")
    return bytes(d)


def repack_and_sign(patched_so: bytes):
    print(f"[apk] repacking from {SRC_APK} ...")
    with zipfile.ZipFile(SRC_APK, "r") as zin, zipfile.ZipFile(BASE_APK, "w", zipfile.ZIP_DEFLATED) as zout:
        for info in zin.infolist():
            if info.filename.startswith("META-INF/") and (
                info.filename.endswith(".SF") or info.filename.endswith(".RSA") or info.filename.endswith(".DSA") or info.filename == "META-INF/MANIFEST.MF"
            ):
                continue
            data = patched_so if info.filename == "lib/x86_64/libil2cpp.so" else zin.read(info.filename)
            zi = zipfile.ZipInfo(info.filename, date_time=info.date_time)
            zi.compress_type = info.compress_type
            zi.external_attr = info.external_attr
            zout.writestr(zi, data)
    print(f"[apk] base size={os.path.getsize(BASE_APK)}")

    env = os.environ.copy()
    env["PATH"] = JDK_BIN + os.pathsep + env.get("PATH", "")

    subprocess.run([os.path.join(BT_DIR, "zipalign.exe"), "-f", "-P", "16", "4", BASE_APK, ALIGNED_APK], check=True, env=env)
    subprocess.run([
        os.path.join(BT_DIR, "apksigner.bat"), "sign",
        "--ks", KEYSTORE,
        "--ks-pass", "pass:android",
        "--key-pass", "pass:android",
        "--ks-key-alias", "debug",
        "--out", SIGNED_APK,
        ALIGNED_APK,
    ], check=True, env=env)
    print(f"[apk] signed OK: {SIGNED_APK} ({os.path.getsize(SIGNED_APK)} bytes)")


if __name__ == "__main__":
    so_bytes = patch_so()
    repack_and_sign(so_bytes)
