"""Generate reproducible G1 fixtures from an isolated, hash-checked Python oracle."""
from __future__ import annotations

import argparse
import copy
import hashlib
import importlib
import json
import os
from pathlib import Path
import random
import shutil
import struct
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.dont_write_bytecode = True
NOW = 1794400000
SEEDS = [0, 1, 42, 20261111, 4294967295, 4294967297]


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def generate(baseline, out, scratch_root=None):
    paths = [baseline / "server" / name for name in
             ("srv26.py", "state.py", "raffle.py", "mail.py", "savestate.json", "mails.json", "gacha.json")]
    paths += [baseline / "context/xs_work/capture" / name for name in
              ("sbox_init.json", "frames_login.txt", "level_ids.txt")]
    before = {str(p.relative_to(baseline)): sha(p) for p in paths}
    out.mkdir(parents=True, exist_ok=True)

    def emit(name, data):
        # ASCII outer JSON also transports unpaired-surrogate serializer cases safely.
        (out / name).write_bytes(json.dumps(data, ensure_ascii=True, indent=1).encode("utf-8"))

    # Explicit private directory: mkdtemp applies mode 0o700, which some sandboxes then deny for children.
    if scratch_root is None:
        scratch = Path(tempfile.mkdtemp(prefix="nld-golden-oracle-"))
    else:
        scratch = Path(scratch_root) / ("nld-golden-oracle-%d-%d" % (os.getpid(), random.randrange(1 << 30)))
        scratch.mkdir(parents=False, exist_ok=False)
    try:
        sandbox = scratch
        (sandbox / "server").mkdir()
        (sandbox / "capture").mkdir()
        for p in paths:
            shutil.copy2(p, sandbox / ("capture" if p.parent.name == "capture" else "server") / p.name)
        sys.path.insert(0, str(sandbox / "server"))
        st, rf, ml, srv = [importlib.import_module(name) for name in ("state", "raffle", "mail", "srv26")]
        for mod in (st, rf, ml, srv):
            assert Path(mod.__file__).resolve().is_relative_to(sandbox)

        wire = {"varints": [], "walk": []}
        for n in [0, 1, 127, 128, 255, 16383, 16384, 2**32, 2**63, 2**64 - 1]:
            b = st.varint(n)
            wire["varints"].append({"value": n, "hex": b.hex(), "read": list(st.rdv(b, 0))})
        for hx in ["", "80", "ff80", "080012036162631d01020304210102030405060708", "0b0801", "1205aabb", "08", "1d0102", "81010102030405060708", "1200"]:
            b = bytes.fromhex(hx)
            wire["walk"].append({"hex": hx, "fields": [[f, w, v.hex() if isinstance(v, bytes) else v, s, e] for f, w, v, s, e in st.walk(b)]})
        wire["reads"] = [{"hex": hx, "result": list(st.rdv(bytes.fromhex(hx), 0))} for hx in ("", "80", "ff80", "ff01")]
        wire["negative_mail"] = [{"value": n, "hex": ml.varint(n).hex()} for n in (-1, -2, -(2**63))]
        emit("wire.json", wire)

        rc4 = []
        sbox = json.loads((sandbox / "capture/sbox_init.json").read_text())
        for name, key in [("session", struct.pack("<Q", 1)), ("binary", bytes(range(32))), ("short", b"Key"), ("handshake", None)]:
            s = srv.ksa(key) if key is not None else sbox
            cipher = srv.RC4(s)
            chunks = [b"", b"\0", bytes(range(256)), b"\x01\x00\0\0\0\0\x0a\x08" + bytes(8), bytes(range(255, -1, -1)) * 7]
            rc4.append({"name": name, "key": key.hex() if key is not None else None, "sbox": s,
                        "chunks": [{"input": chunk.hex(), "output": cipher.xor(chunk).hex()} for chunk in chunks]})
        emit("rc4.json", rc4)

        samples = [None, {}, [], {"昵称": "十一月kito🌲", "quote": '\"\\\n\r\t\b\f', "control": "\x00\x1f\u2028\u2029", "空": [{}, [], [True, False, None]]},
                   {"z": 1, "2": 2, "a": {"中文": "雪松"}, "new": []}, {"huge": 2**100, "negative": -(2**100), "u64": 2**64 - 1},
                   [-0.0, 0.0, 1.0, 1e-4, 1e-5, 1e15, 1e16, 1e23, float("inf"), -float("inf"), float("nan")], "\ud800"]
        float_source = random.Random(77119)
        samples += [struct.unpack("<d", float_source.getrandbits(64).to_bytes(8, "little"))[0] for _ in range(4096)]
        js = [{"name": f"sample_{i}", "input": json.dumps(value), "indent": indent,
               "expected": json.dumps(value, ensure_ascii=False, indent=indent)}
              for i, value in enumerate(samples) for indent in ([0, 1, 2] if i < 8 else [1])]
        js.append({"name": "duplicate_key_order", "input": '{"z": 1, "a": 2, "z": 3}', "indent": 1,
                   "expected": json.dumps(json.loads('{"z": 1, "a": 2, "z": 3}'), ensure_ascii=False, indent=1)})
        emit("pyjson.json", js)
        state = st.State.load()
        state.save()
        (out / "savestate.golden.json").write_bytes(st.FILE.read_bytes())
        assert st.FILE.read_bytes() == (baseline / "server/savestate.json").read_bytes()
        ml.save(ml.load())
        (out / "mails.golden.json").write_bytes(ml.MAILS_JSON.read_bytes())
        assert ml.MAILS_JSON.read_bytes() == (baseline / "server/mails.json").read_bytes()
        emit("state-input.json", state.d)

        utf = []
        for b in [b"", "雪松🌲".encode(), b"a\xffb", b"\xc0\xaf", b"\xe2\x82", b"\xed\xa0\x80", b"\xf4\x90\x80\x80", bytes(range(256))]:
            utf.append({"hex": b.hex(), "replace": b.decode("utf-8", "replace"), "ignore": b.decode("utf-8", "ignore")})
        emit("utf8.json", utf)
        frames = []
        for mid, body in [(2, b"\x10\x01"), (148, b""), (4, st.vi(1, NOW * 1000) + st.vi(2, NOW * 1000 + 123)), (65535, bytes(range(256)))]:
            payload = struct.pack("<H", mid) + body
            frames.append({"mid": mid, "body": body.hex(), "frame": (struct.pack("<I", len(payload)) + payload).hex()})
        emit("frames.json", frames)

        builders = []
        real = state.d
        def add(name, args, value):
            builders.append({"builder": name, "args": args, "hex": value.hex()})
        for all_flag in (0, 1):
            add("mid11", {"props": real["props"], "sprops": real["sprops"], "isAll": all_flag}, st.build_mid11(real["props"], real["sprops"], all_flag))
            add("mid11", {"props": {}, "sprops": {2: "雪松🌲"}, "isAll": all_flag}, st.build_mid11({}, {2: "雪松🌲"}, all_flag))
            add("mid13", {"chars": real["chars"], "vehicles": real["vehicles"], "isAll": all_flag}, st.build_mid13(real["chars"], bytes.fromhex(real["vehicles"]), all_flag))
            for order in (None, [], [25, 0, 11, 999, 25]):
                logic = {25: 0, 0: 2**40, 11: 121}
                add("mid15", {"logic": logic, "isAll": all_flag, "order": order}, st.build_mid15(logic, all_flag, order))
            levels = {100301: [1, [1, 0, 1], [1, 3], 1, 4, 2], 100001: [0, [], [], 0, 0, 0]}
            add("mid18", {"levels": levels, "isAll": all_flag, "lastEnterId": 100301, "lastEnterTime": NOW, "f7": 19, "f8": 7}, st.build_mid18(levels, all_flag, 100301, NOW, 19, 7))
        for rec in ([], [0, 1], [12, 60, 2, 1, 4, 2, [1, 2, 3], 5, 1]):
            add("char", {"id": 100096, "record": rec}, st.build_char_msg(100096, rec))
        for only in (None, [], [100011, 100001, 999999]):
            add("mid13", {"chars": real["chars"], "vehicles": real["vehicles"], "isAll": 0, "only": only}, st.build_mid13(real["chars"], bytes.fromhex(real["vehicles"]), 0, only))
        for prefix in (None, [], [1, 4, 999, 1]):
            add("mid12", {"items": real["items"], "prefix": prefix}, st.build_mid12(real["items"], prefix))
        for source, gid, ids, cnts, index in [(6, 440962, [100096, 100001], [1, 1], 12), (11, 0, [], [], 0), (0, 1, [0], [0], 1)]:
            add("mid23", dict(source=source, sourceId=gid, ids=ids, counts=cnts, index=index), st.build_mid23(source, gid, ids, cnts, index))
        for pools, counts, start, end in [([], {}, [], []), ([440962, 320001], {440962: 0, 320001: 30}, [0, 1], [NOW, NOW + 7 * 86400])]:
            add("mid21", dict(pools=pools, counts=counts, start=start, end=end, modifyId=5), rf.build_mid21(pools, counts, start, end, 5))
        logs = [{"itemId": 100096, "time": NOW, "no": 11}, [100001, NOW - 1, 10]]
        add("raffle_data", {"itemId": 100096, "time": NOW, "no": 11}, rf.build_raffle_data(100096, NOW, 11))
        for records in ([], logs):
            add("raffle_log", {"records": records}, rf.build_mid_rafflelog(records))
        old_time = ml.time.time
        ml.time.time = lambda: NOW
        try:
            for items in ([], [[1, 500], {"id": 3}, {"id": 8, "count": -1}]):
                add("attach", {"items": items}, ml.build_attach(items))
            for mail in ({}, {"id": 2**64 - 1, "title": "雪松🌲", "body": "第一行\n第二行", "items": [[1, 100]], "status": 2},
                         {"id": 0, "sendTime": 0, "expireTime": 0, "mailId": 0, "title": None, "body": False, "status": 0}):
                add("mail", {"mail": mail, "seq": 7, "now": NOW}, ml.build_mail(mail, 7))
            for clean, mails in ((True, []), (False, ml.load()), (True, ml.DEFAULT_MAILS)):
                add("mid33", {"mails": mails, "clean": clean, "now": NOW}, ml.build_mid33(mails, clean))
        finally:
            ml.time.time = old_time
        emit("builders.json", builders)

        rng = []
        for seed in SEEDS:
            r = random.Random(seed)
            values = [r.random() for _ in range(1000)]
            r = random.Random(seed)
            bits = [{"k": k, "value": r.getrandbits(k)} for k in [0, 1, 5, 31, 32, 33, 63, 64] * 30]
            r = random.Random(seed)
            choice = [r.choice(list(range(17))) for _ in range(300)]
            r = random.Random(seed)
            weighted = r.choices([10, 20, 30, 40, 50], weights=[0, 1, 2, 0, 7], k=1000)
            rng.append({"seed": seed, "random": values, "bits": [struct.pack("<d", x).hex() for x in values], "getrandbits": bits, "choice": choice, "choices": weighted})
        emit("rng.json", rng)
        cfg = rf.load()
        gacha = []
        for seed in (0, 1, 20261111, 4294967295):
            for key, pool in cfg["pools"].items():
                save = {}
                random.seed(seed)
                ids, stars = rf.roll_with_pity(pool, int(key), 180, save, cfg)
                gacha.append({"seed": seed, "gid": int(key), "count": 180, "initial": {}, "ids": ids, "stars": stars, "state": save})
        for key, pool in cfg["pools"].items():
            initial = {"rafflePity": {key: {"pityLeft": 1, "guaranteedUp": True, "totalDraws": 7, "firstPityDone": False}}}
            save = copy.deepcopy(initial)
            random.seed(42)
            ids, stars = rf.roll_with_pity(pool, int(key), 3, save, cfg)
            gacha.append({"seed": 42, "gid": int(key), "count": 3, "initial": initial, "ids": ids, "stars": stars, "state": save})
        emit("gacha.json", gacha)
        shared = []
        for seed in (1, 20261111):
            save = {}; steps = []; random.seed(seed)
            for key, pool in cfg["pools"].items():
                ids, stars = rf.roll_with_pity(pool, int(key), 10, save, cfg)
                steps.append({"gid": int(key), "count": 10, "ids": ids, "stars": stars})
            shared.append({"seed": seed, "steps": steps, "state": save})
        for weights in ([1, 2, 0], [0, -1, 0]):
            pool = {"pool": [[100001, weights[0]], [100007, weights[1]], [100014, weights[2]]]}
            save = {}; random.seed(11)
            ids, stars = rf.roll_with_pity(pool, 999, 100, save)
            shared.append({"seed": 11, "legacyPool": pool, "ids": ids, "stars": stars, "state": save})
        emit("gacha-shared.json", shared)
    finally:
        # Explicit removal: TemporaryDirectory's chmod-based cleanup is denied by some sandboxes.
        shutil.rmtree(scratch, ignore_errors=True)

    after = {str(p.relative_to(baseline)): sha(p) for p in paths}
    assert before == after, "Baseline oracle changed"
    provenance = {"baseline": str(baseline.relative_to(ROOT.parent)).replace("\\", "/"),
                  "python": sys.version, "oracleSha256": before,
                  "counts": {"wireVarints": len(wire["varints"]), "builders": len(builders), "json": len(js), "rngSeeds": len(rng),
                             "randomValues": 1000 * len(rng), "pools": len(cfg["pools"]), "gachaCases": len(gacha), "sharedCases": len(shared)},
                  "unchanged": before == after, "clock": NOW}
    emit("provenance.json", provenance)
    emit("manifest.json", {p.name: sha(p) for p in sorted(out.iterdir()) if p.is_file() and p.name != "manifest.json"})
    print("ORACLE_SNAPSHOT_UNCHANGED=PASS")
    for key, value in provenance["counts"].items():
        print(f"GOLDEN_{key}={value}")
    print(f"GOLDEN_OUTPUT={out}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--baseline", type=Path, default=ROOT.parent / "backup/pre-migration-20261111_174249")
    parser.add_argument("--out", type=Path, default=ROOT / "tests/golden")
    parser.add_argument("--scratch", type=Path, default=None,
                        help="Optional workspace-local scratch root; tmp cleanup permissions may be denied in a sandbox.")
    args = parser.parse_args()
    if not args.out.resolve().is_relative_to(ROOT):
        parser.error("Output must stay inside server-net")
    if args.scratch is not None and not args.scratch.resolve().is_relative_to(ROOT):
        parser.error("Scratch must stay inside server-net")
    generate(args.baseline.resolve(), args.out.resolve(),
             args.scratch.resolve() if args.scratch is not None else None)
