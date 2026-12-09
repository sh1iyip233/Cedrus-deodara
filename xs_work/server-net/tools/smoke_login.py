"""Drive a real login handshake against the gateway and dump the frame sequence.

This is the same wire format the client uses: handshake frame (mid=1, encrypted
with the initial S-box), then request frames encrypted with the session RC4
keyed by the 8-byte little-endian value 1.

Usage:
    python tools/smoke_login.py <host> <port> [--claim-task ID] [--interact N]
"""

import argparse
import os
import socket
import struct
import sys
import json

SBOX_PATH = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'capture', 'sbox_init.json'))


class Rc4:
    """Stateful RC4. The gateway keeps one keystream running across every client
    frame, so each call must continue where the previous one stopped."""

    def __init__(self, key: bytes):
        s = list(range(256))
        j = 0
        for i in range(256):
            j = (j + s[i] + key[i % len(key)]) & 0xFF
            s[i], s[j] = s[j], s[i]
        self.s = s
        self.i = 0
        self.j = 0

    def xor(self, data: bytes) -> bytes:
        out = bytearray()
        for byte in data:
            self.i = (self.i + 1) & 0xFF
            self.j = (self.j + self.s[self.i]) & 0xFF
            self.s[self.i], self.s[self.j] = self.s[self.j], self.s[self.i]
            out.append(byte ^ self.s[(self.s[self.i] + self.s[self.j]) & 0xFF])
        return bytes(out)


def ksa(key: bytes) -> list[int]:
    s = list(range(256))
    j = 0
    for i in range(256):
        j = (j + s[i] + key[i % len(key)]) & 0xFF
        s[i], s[j] = s[j], s[i]
    return s


def rc4_xor(sbox: list[int], data: bytes) -> bytes:
    """One-shot RC4 (used only for the handshake frame)."""
    s = sbox[:]
    i = j = 0
    out = bytearray()
    for byte in data:
        i = (i + 1) & 0xFF
        j = (j + s[i]) & 0xFF
        s[i], s[j] = s[j], s[i]
        out.append(byte ^ s[(s[i] + s[j]) & 0xFF])
    return bytes(out)


def vi(field: int, value: int) -> bytes:
    out = bytearray()
    key = (field << 3) | 0
    while True:
        b = key & 0x7F
        key >>= 7
        out.append(b | (0x80 if key else 0))
        if not key:
            break
    v = value
    while True:
        b = v & 0x7F
        v >>= 7
        out.append(b | (0x80 if v else 0))
        if not v:
            break
    return bytes(out)


def frame(mid: int, body: bytes, rc4: "Rc4", seq: int = 1) -> bytes:
    """Wrap one client frame: <len><RC4(mid:u16, seq:u32, body)>."""
    plain = struct.pack('<H', mid) + struct.pack('<I', seq) + body
    cipher = rc4.xor(plain)
    return struct.pack('<i', len(cipher)) + cipher


def read_frames(sock, idle_timeout=2.0):
    """Read frames until the socket goes idle for `idle_timeout` seconds."""
    out = []
    sock.settimeout(idle_timeout)
    while True:
        try:
            head = recv_exact(sock, 4)
        except (socket.timeout, TimeoutError):
            break
        if head is None:
            break
        (n,) = struct.unpack('<i', head)
        if n <= 0:
            break
        try:
            payload = recv_exact(sock, n)
        except (socket.timeout, TimeoutError):
            break
        if payload is None or len(payload) < 2:
            break
        out.append((struct.unpack('<H', payload[:2])[0], payload[2:]))
        if len(out) > 400:
            break
    return out


def recv_exact(sock, n):
    buf = b''
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            return None
        buf += chunk
    return buf


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('host')
    ap.add_argument('port', type=int)
    ap.add_argument('--claim-task', type=int, default=0)
    ap.add_argument('--interact', type=int, default=0)
    args = ap.parse_args()

    sbox = json.load(open(SBOX_PATH))
    up = Rc4(struct.pack('<Q', 1))
    seq = 1

    sock = socket.create_connection((args.host, args.port), timeout=20)
    sock.settimeout(20)
    # handshake: mid=1, seq=0, body = f1 isAll=1, encrypted with the initial S-box
    plain = struct.pack('<H', 1) + struct.pack('<I', 0) + b'\x08\x01'
    cipher = rc4_xor(sbox, plain)
    sock.sendall(struct.pack('<i', len(cipher)) + cipher)

    hello = read_frames(sock)
    print('hello:', [m for m, _ in hello])
    if (2, b'\x10\x01') not in hello:
        sys.exit('Handshake failed: expected mid=2 with a successful acknowledgement')

    # login: mid=6 (LOGIN_BILIBILI default probe)
    sock.sendall(frame(6, b'\x08\xec\x07', up, seq))
    seq += 1
    login = read_frames(sock)
    print('login:', [m for m, _ in login])
    mids = {mid for mid, _ in login}
    if 5 in mids or not {71, 148, 11}.issubset(mids):
        sys.exit('Login failed: expected a session token and the initial player state')

    if args.interact:
        sock.sendall(frame(184, vi(1, 0) + vi(2, args.interact), up, seq))
        seq += 1
        print('interaction ->', [m for m, _ in read_frames(sock)])

    if args.claim_task:
        sock.sendall(frame(40, vi(1, args.claim_task), up, seq))
        seq += 1
        print('claim ->', [m for m, _ in read_frames(sock)])

    sock.close()


if __name__ == '__main__':
    main()
