"""G2 oracle runner: execute original domain modules and handle() in memory."""
from __future__ import annotations
import argparse
import ast
import asyncio
import base64
import copy
import hashlib
import importlib
import json
from pathlib import Path
import random
import shutil
import struct
import sys
import os
import tempfile

ROOT = Path(__file__).resolve().parents[2]
NOW = 1794400000
sys.dont_write_bytecode = True


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def encoded(path):
    return base64.b64encode(path.read_bytes()).decode() if path.exists() else None


def generate(baseline, out, scratch_root=None):
    out.mkdir(parents=True, exist_ok=True)
    paths = [baseline / "server" / name for name in ("state.py", "mail.py", "raffle.py", "srv26.py", "savestate.json", "mails.json", "gacha.json")]
    before = {str(p.relative_to(baseline)): sha(p) for p in paths}
    def emit(name, value):
        (out / name).write_bytes(json.dumps(value, ensure_ascii=True, indent=1).encode())
    if scratch_root is None:
        scratch_dir = Path(tempfile.mkdtemp(prefix="nld-domain-oracle-"))
    else:
        scratch_dir = Path(scratch_root) / ("nld-domain-oracle-%d-%d" % (os.getpid(), random.randrange(1 << 30)))
        scratch_dir.mkdir(parents=False, exist_ok=False)
    scratch = scratch_dir
    try:
        directory = Path(scratch); server = directory / "server"; capture = directory / "capture"
        server.mkdir(); capture.mkdir()
        for path in paths:
            shutil.copy2(path, server / path.name)
        shutil.copy2(baseline / "context/xs_work/capture/sbox_init.json", capture / "sbox_init.json")
        sys.path.insert(0, str(server))
        st, ml, rf, srv = [importlib.import_module(name) for name in ("state", "mail", "raffle", "srv26")]
        assert all(Path(m.__file__).resolve().is_relative_to(directory) for m in (st, ml, rf, srv))
        srv.log = lambda message: None
        old_time = srv.time.time; srv.time.time = lambda: NOW
        cfg = rf.load(); original_defaults = copy.deepcopy(ml.DEFAULT_MAILS)
        def put(path, text):
            if text is None:
                path.unlink(missing_ok=True)
            else:
                path.write_text(text, encoding="utf-8")
        def state_data():
            d = st.State.defaults().d
            d["chars"] = {100002: [0,1,0,0,0,1,[1,1,1],1,0]}
            d["items"] = {1:[5000,0],1110001:[10000,1796559095],1110101:[100,0],1110002:[10000,0],8:[1000,0],
                          1120001:[1000,0],1120002:[1000,0],1120003:[1000,0],1120004:[1000,0]}
            return d
        constants = {name: value for mod in (st, rf) for name, value in vars(mod).items()
                     if name.startswith(("P_", "L_", "SRC_", "PATIO_")) or name in ("TICKET_ITEM", "TEN_TICKET_ITEM", "FLARE_TICKET_ITEM", "LEGACY_TICKET_ITEM", "UP_CHARACTER")}
        emit("defaults.json", {"state":st.State.defaults().d,"mails":ml.DEFAULT_MAILS,"gacha":rf.DEFAULT,"constants":constants})

        state_cases = []
        live_path = ROOT.parent / "server/savestate.json"
        real_text = (baseline / "server/savestate.json").read_text(encoding="utf-8")
        live_text = live_path.read_text(encoding="utf-8"); json.loads(live_text)
        partial = {"custom":"保留顺序", "props":{"008":4,"8":5,"+0013":2}, "levels":{"100301":[1,[0,1,0],[3],1,4,8]},
                   "rafflePity":{"_group_2_pityLeft":17,"440962":{"pityLeft":17,"guaranteedUp":True}}}
        for name, text in [("real",real_text),("live_snapshot",live_text),("missing",None),("corrupt","{broken"),("bom","\ufeff{}"),("partial",json.dumps(partial,ensure_ascii=False))]:
            put(st.FILE,text); state = st.State.load(); after_load=encoded(st.FILE)
            actions = [] if name in ("real","live_snapshot") else [
                ["prop",8,60],["sprop",2,"十一月kito🌲"],["logic",25,9],["logic",11,121],["level",100301,[1,0,1],[1,2],1]]
            for action in actions:
                op,*args=action
                if op=="prop": state.set_prop(*args)
                elif op=="sprop": state.set_sprop(*args)
                elif op=="logic": state.set_logic(*args)
                else: state.mark_level(args[0],star=args[1],units=args[2],passed=args[3])
            state.save()
            state_cases.append({"name":name,"input":text,"afterLoad":after_load,"actions":actions,"state":state.d,"saved":encoded(st.FILE)})
        emit("state.json",state_cases)
        (out / "savestate.golden.json").write_bytes(base64.b64decode(state_cases[0]["saved"]))
        (out / "savestate-live.golden.json").write_bytes(base64.b64decode(state_cases[1]["saved"]))

        class Writer:
            def __init__(self): self.bytes=bytearray(); self.closed=False
            def write(self, data): self.bytes.extend(data)
            async def drain(self): await asyncio.sleep(0)
            def close(self): self.closed=True
            def get_extra_info(self, key): return ("127.0.0.1",1)
        sbox=json.loads((capture/"sbox_init.json").read_text())
        async def request(mid, body):
            reader=asyncio.StreamReader(); writer=Writer()
            hello=srv.RC4(sbox).xor(struct.pack("<HI",1,0)+b"\x0a\x08"+bytes(8))
            payload=srv.RC4(srv.ksa(struct.pack("<Q",1))).xor(struct.pack("<HI",mid,1)+body)
            reader.feed_data(struct.pack("<I",len(hello))+hello+struct.pack("<I",len(payload))+payload); reader.feed_eof()
            await srv.handle(reader,writer,[],3,300001,False)
            data=bytes(writer.bytes); frames=[]; p=0
            while p<len(data):
                n=struct.unpack_from("<I",data,p)[0]; packet=data[p+4:p+4+n]; p+=4+n
                m=struct.unpack_from("<H",packet)[0]
                if m!=2: frames.append([m,packet[2:].hex()])
            assert p==len(data)
            return frames
        business=[]
        def scenario(name,gid,kind):
            initial=state_data(); pool=cfg["pools"].get(str(gid),{}); variants="il=all,dupil=0"
            if kind=="normal": steps=[[22,gid,10],[22,gid,1],[22,gid,10],[55,gid,0],[55,gid,0],[55,gid,len(pool.get("patioItemList",[]))],[55,gid,-1]]
            elif kind=="no_tickets": initial["items"]={1:[5000,0]}; steps=[[22,gid,10]]
            elif kind=="legacy_ticket":
                for ticket in (1110001,1110101,1110002): initial["items"][ticket]=[0,0]
                steps=[[22,gid,10],[22,gid,1]]
            elif kind=="no_points": initial["items"]={1:[5000,0]}; steps=[[55,gid,0]]
            elif kind=="empty_chars": initial["chars"]={}; steps=[[22,gid,1]]
            elif kind=="zero_count": steps=[[22,gid,0]]
            else:
                five=pool.get("five_star",[[100001,1]]); up=pool.get("up_character")
                forced=(up or five[0][0]) if kind=="force5" else next((x[0] for x in five if x[0]!=up),five[0][0]) if kind=="force_nonup" else pool.get("three_star",[[100014,1]])[0][0]
                variants=f"force={forced},il=all,dupil=0"
                if kind=="force3": variants+=",idx=1,ack=last,src=6,isall=1,dupil=1"
                if kind=="force_bad": variants="force=100001,force=bad,force=100096,ack=last,il=all"
                steps=[[22,gid,10]]
            st.FILE.write_text(json.dumps(initial,ensure_ascii=False,indent=1),encoding="utf-8")
            srv.SAVE=st.State.load(); srv.STATE_MODE=1; srv.RAFFLE_MODE=1; srv.GACHA=copy.deepcopy(cfg)
            (server/"raffle_variant.txt").write_text(variants,encoding="utf-8"); random.seed(20261111)
            results=[]
            for mid,gid,value in steps:
                # Negative index is a domain edge case; encode as uint64 like the wire layer.
                wire_value=value & ((1<<64)-1)
                body=st.vi(1,gid)+st.vi(3 if mid==22 else 2,wire_value)
                frames=asyncio.run(request(mid,body))
                results.append({"mid":mid,"gid":gid,"value":wire_value,"frames":frames,"state":copy.deepcopy(srv.SAVE.d),"saved":encoded(st.FILE)})
            business.append({"name":name,"seed":20261111,"initial":initial,"variant":variants,"steps":results})
        for gid in map(int,cfg["pools"]):
            for kind in ("normal","no_tickets","no_points","force5","force3","force_nonup","legacy_ticket"):
                scenario(f"{gid}_{kind}",gid,kind)
        scenario("unknown_pool",999999,"normal"); scenario("empty_chars",440962,"empty_chars"); scenario("malformed_force",440962,"force_bad")
        scenario("zero_count_defaults_to_one",440962,"zero_count")
        emit("business.json",business)

        headers=[]
        for name,config,data in [("active",cfg,{}),("all",dict(cfg,active_pools=list(map(int,cfg["pools"]))),{}),
                                 ("newbie_exhausted",dict(cfg,active_pools=list(map(int,cfg["pools"]))),{"rafflePity":{"60001":{"totalDraws":10}}}),
                                 ("inherited",dict(cfg,active_pools=list(map(int,cfg["pools"]))),{"rafflePity":{"_group_2_pityLeft":17,"_group_3_pityLeft":29,"_group_5_pityLeft":41}})]:
            initial=copy.deepcopy(data); active=rf.get_active_pools(config,data); counts=rf.get_pity_counts(config,data,active)
            headers.append({"name":name,"allActive":name!="active","initial":initial,"active":active,"counts":counts,"state":data,
                            "frame":rf.build_mid21(active,counts,[0]*len(active),[NOW+7*86400]*len(active),5).hex()})
        emit("headers.json",headers)
        gacha_files=[]
        for name,text in [("real",(baseline/"server/gacha.json").read_text(encoding="utf-8")),("missing",None),("corrupt","{broken"),("no_pools","{}"),("bom","\ufeff{}")]:
            put(rf.GACHA_JSON,text); result=rf.load(); gacha_files.append({"name":name,"input":text,"config":result,"saved":encoded(rf.GACHA_JSON)})
        emit("gacha-files.json",gacha_files)

        mail_cases=[]
        custom={"mails":[{"id":80000000000000001,"title":"领域邮件🌲","items":[[1,100],{"id":3,"count":2}]},{"id":80000000000000002,"items":[],"status":0}]}
        for name,text in [("real",(baseline/"server/mails.json").read_text(encoding="utf-8")),("missing",None),("corrupt","{"),("empty","{}"),("null",'{"mails":null}'),("custom",json.dumps(custom,ensure_ascii=False))]:
            ml.DEFAULT_MAILS=copy.deepcopy(original_defaults); put(ml.MAILS_JSON,text); initial=state_data()
            st.FILE.write_text(json.dumps(initial,ensure_ascii=False,indent=1),encoding="utf-8"); srv.SAVE=st.State.load(); srv.MAIL_MODE=1
            loaded=copy.deepcopy(ml.load()); load_disk=encoded(ml.MAILS_JSON); ml.save(ml.load()); rewrite=encoded(ml.MAILS_JSON)
            first=int(loaded[0]["id"]) if loaded else 123; records=[]
            for mid,body in [(32,b"\x08\x01"),(34,st.vi(1,first)),(38,st.ld(1,st.varint(first))),(38,st.ld(1,st.varint(first)))]:
                frames=asyncio.run(request(mid,body)); records.append({"mid":mid,"id":first,"frames":frames,"mails":copy.deepcopy(ml.load()),"state":copy.deepcopy(srv.SAVE.d),"saved":encoded(ml.MAILS_JSON),"stateSaved":encoded(st.FILE)})
            replacement=json.dumps({"mails":[{"id":124,"title":"外部热加载🌲","items":[[1,5]]}]},ensure_ascii=False)
            put(ml.MAILS_JSON,replacement); frames=asyncio.run(request(32,b"\x08\x01"))
            records.append({"mid":32,"id":124,"replaceMailFile":replacement,"frames":frames,"mails":copy.deepcopy(ml.load()),"state":copy.deepcopy(srv.SAVE.d),"saved":encoded(ml.MAILS_JSON),"stateSaved":encoded(st.FILE)})
            mail_cases.append({"name":name,"input":text,"initial":initial,"loaded":loaded,"loadDisk":load_disk,"rewrite":rewrite,"steps":records})
        emit("mail.json",mail_cases)
        (out/"mails.golden.json").write_bytes(base64.b64decode(mail_cases[0]["rewrite"]))
        hot=[]; srv.BATTLE_MIDS=[130,131]
        for text in (None,"","120-123,125 # comment\n128,128","3-1, 9-10-99","bad","# empty"):
            put(srv.BM_FILE,text)
            try: mids=srv.load_battle_mids(); error=False
            except (ValueError,IndexError): mids=None; error=True
            hot.append({"input":text,"mids":mids,"error":error})
        emit("hot.json",hot)
        variant_cases=[]
        for name,raw in [("missing",None),("empty",b""),("duplicates",b"idx=0, ack=last, x=1, x=2, ignored, =value, il=none"),("bad_utf8",b"\xff")]:
            path=server/"raffle_variant.txt"
            if raw is None: path.unlink(missing_ok=True)
            else: path.write_bytes(raw)
            st.FILE.write_text(json.dumps(state_data(),ensure_ascii=False,indent=1),encoding="utf-8")
            srv.SAVE=st.State.load(); srv.GACHA=copy.deepcopy(cfg); logs=[]; srv.log=logs.append
            random.seed(1); asyncio.run(request(22,st.vi(1,440962)+st.vi(3,1)))
            line=next(x for x in logs if "[raffle] variant=" in x)
            variants=ast.literal_eval(line.split("variant=",1)[1])
            variant_cases.append({"name":name,"bytes":base64.b64encode(raw).decode() if raw is not None else None,"variants":variants})
        emit("variants.json",variant_cases)
        srv.time.time=old_time
    finally:
        shutil.rmtree(scratch,ignore_errors=True)
    after={str(p.relative_to(baseline)):sha(p) for p in paths}
    assert before==after
    emit("provenance.json",{"oracleSha256":before,"baseline":str(baseline.relative_to(ROOT.parent)).replace('\\','/'),"clock":NOW,
                            "counts":{"pools":len(cfg["pools"]),"businessCases":len(business),"businessSteps":sum(len(x["steps"]) for x in business),
                                      "stateCases":len(state_cases),"mailCases":len(mail_cases),"headers":len(headers),"hotCases":len(hot)},"unchanged":True})
    emit("manifest.json",{p.name:sha(p) for p in sorted(out.iterdir()) if p.is_file() and p.name!="manifest.json"})
    print("ORACLE_SNAPSHOT_UNCHANGED=PASS")
    print(f"G2_POOLS={len(cfg['pools'])}; BUSINESS_CASES={len(business)}; BUSINESS_STEPS={sum(len(x['steps']) for x in business)}")
    print(f"G2_STATE_CASES={len(state_cases)}; MAIL_CASES={len(mail_cases)}; HOT_CASES={len(hot)}")
    print(f"G2_GOLDEN_OUTPUT={out}")


if __name__=="__main__":
    ap=argparse.ArgumentParser(); ap.add_argument("--baseline",type=Path,default=ROOT.parent/"backup/pre-migration-20261111_174249"); ap.add_argument("--out",type=Path,default=ROOT/"tests/golden/g2")
    ap.add_argument("--scratch",type=Path,default=None)
    args=ap.parse_args()
    if not args.out.resolve().is_relative_to(ROOT): ap.error("Output must stay inside server-net")
    if args.scratch is not None and not args.scratch.resolve().is_relative_to(ROOT): ap.error("Scratch must stay inside server-net")
    generate(args.baseline.resolve(),args.out.resolve(),args.scratch.resolve() if args.scratch is not None else None)
