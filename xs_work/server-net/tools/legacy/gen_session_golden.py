"""G3 fixed-clock startup, frame-patcher and in-memory session oracle vectors."""
from __future__ import annotations
import argparse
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
import tempfile

ROOT=Path(__file__).resolve().parents[2]
NOW=1794400000
sys.dont_write_bytecode=True


def generate(baseline,out):
    out.mkdir(parents=True,exist_ok=True)
    tracked=[baseline/"server"/n for n in ("srv26.py","state.py","raffle.py","mail.py","savestate.json","mails.json","gacha.json")]
    def hashes(): return {str(p.relative_to(baseline)):hashlib.sha256(p.read_bytes()).hexdigest() for p in tracked}
    before=hashes()
    def emit(name,value): (out/name).write_bytes(json.dumps(value,ensure_ascii=True,indent=1).encode())
    with tempfile.TemporaryDirectory(prefix="nld-session-oracle-") as scratch:
        root=Path(scratch);server=root/"server";capture=root/"capture";server.mkdir();capture.mkdir()
        for p in tracked:shutil.copy2(p,server/p.name)
        for name in ("sbox_init.json","frames_login.txt","level_ids.txt"):shutil.copy2(baseline/"context/xs_work/capture"/name,capture/name)
        sys.path.insert(0,str(server));st,rf,ml,srv=[importlib.import_module(n) for n in ("state","raffle","mail","srv26")]
        old_time=srv.time.time;srv.time.time=lambda:NOW;srv.log=lambda line:None
        initial=json.loads((server/"savestate.json").read_text(encoding="utf-8"));initial["levels"]={};initial["seeded"]=1
        for iid in (1110001,1110101,1110002,8,1120001,1120002,1120003,1120004):initial["items"][str(iid)]=[10000,0]
        mails={"mails":[{"id":80000000000000001,"title":"会话向量","items":[[1,10],[3,2]]}]}
        sbox=json.loads((capture/"sbox_init.json").read_text());all_frames=srv.load_plain(capture/"frames_login.txt");frames=all_frames[2:]
        parsers=[]
        for f in all_frames:
            mid=int.from_bytes(f[:2],"little")
            if mid in (11,12,13,15,18):
                parsed=getattr(st,f"parse_mid{mid}")(f[2:])
                if mid==13:parsed["vehicles_raw"]=parsed["vehicles_raw"].hex()
                parsers.append({"mid":mid,"body":f[2:].hex(),"parsed":parsed})
        emit("parsers.json",parsers)
        class Server:
            async def __aenter__(self):return self
            async def __aexit__(self,*args):return False
            async def serve_forever(self):raise asyncio.TimeoutError()
        async def fake_start(*args,**kwargs):return Server()
        start_cases=[];original_start=asyncio.start_server;original_argv=sys.argv[:]
        for name,data,args in [("seed",{},[]),("migrate",dict(initial,chars={},vehicles=""),[]),
                               ("overrides",copy.deepcopy(initial),["--actor-level","60","--avatar","2","--guide","9","--reset-stars","1","--unlock","1","--unlock-star","0","--extra-levels","100001-100003","--level-chapters","2","--level-per-chapter","3"]),
                               ("stateless",copy.deepcopy(initial),["--save","0","--state-from","-4"])]:
            if name=="overrides":data["levels"]={"100101":[1,[1,1,1],[1],1,4,7]}
            st.FILE.write_text(json.dumps(data,ensure_ascii=False,indent=1),encoding="utf-8");srv.GACHA={};srv.LEVEL_IDS=[];srv.EXTRA_IDS=[];srv.LOGIC_ORDER=[]
            sys.argv=["srv26.py","--hold","1","--replay",str(capture/"frames_login.txt")]+args
            asyncio.start_server=fake_start
            try:asyncio.run(srv.main())
            finally:asyncio.start_server=original_start;sys.argv=original_argv[:]
            start_cases.append({"name":name,"initial":data,"args":args,"state":srv.SAVE.d,"saved":base64.b64encode(st.FILE.read_bytes()).decode(),"logicOrder":srv.LOGIC_ORDER})
        emit("startup.json",start_cases)
        patch_cases=[]
        for save,unlock,guide,level,avatar,task in [(1,0,0,0,0,0),(0,0,0,0,0,0),(0,1,13,60,2,2),(0,0,130,1,1,1)]:
            st.FILE.write_text(json.dumps(initial,ensure_ascii=False,indent=1),encoding="utf-8");srv.SAVE=st.State.load();srv.STATE_MODE=save;srv.UNLOCK=unlock;srv.GUIDE=guide;srv.ACTOR_LEVEL=level;srv.AVATAR_ID=avatar;srv.TASK_STATE=task;srv.RAFFLE_MODE=1;srv.GACHA=rf.load()
            srv.LEVEL_IDS=[int(x) for x in (capture/"level_ids.txt").read_text().strip().split(',')];srv.EXTRA_IDS=[100001,100002];srv.LOGIC_ORDER=[]
            for f in frames:
                if int.from_bytes(f[:2],"little")==15:
                    for fld,w,v,_,_ in st.walk(f[2:]):
                        if fld==2 and w==2:srv.LOGIC_ORDER.append(srv.parse_pairs(v).get(1,0))
                    break
            for missing in (False,True):
                source=[f for f in frames if not missing or int.from_bytes(f[:2],"little")!=18]
                patched=srv.patch_state_frames(source,300001)
                patch_cases.append({"args":["--save",str(save),"--unlock",str(unlock),"--guide",str(guide),"--actor-level",str(level),"--avatar",str(avatar),"--task-state",str(task),"--extra-levels","100001,100002"],"missing":missing,"initial":initial,"frames":[f.hex() for f in patched],"state":copy.deepcopy(srv.SAVE.d)})
        emit("patch.json",patch_cases)
        class Writer:
            def __init__(self):self.data=bytearray()
            def write(self,data):self.data.extend(data)
            async def drain(self):await asyncio.sleep(0)
            def close(self):return None
            def get_extra_info(self,key):return ("127.0.0.1",1)
        def exit_body(level,stars,ok=True):return (st.vi(1,1) if ok else b'')+st.ld(2,b''.join(st.varint(x) for x in stars))+st.vi(3,1)+st.ld(4,f"17179171_{level}_{NOW}".encode())
        primary=[(6,b'\x08\xec\x07'),(3,st.vi(1,2**44)),(59,st.vi(1,25)+st.vi(2,8)),(59,st.vi(1,11)+st.vi(2,120)),
                 (17,st.ld(1,b'\xff'+"雪松".encode())),(14,st.vi(1,100002)+st.vi(3,5)),(140,st.vi(1,2)),(19,st.vi(1,100002))]
        primary += [(151,b'A'),(151,b'A'),(151,b'B'),(151,b'B'),(151,b'B'),(151,b'B'),(151,b'B'),(63,st.vi(1,100002)),
                    (20,exit_body(100002,[1,1,0])),(63,st.vi(1,100002)),(20,exit_body(100002,[0,0,1])),(63,st.vi(1,100002)+st.vi(3,2)),
                    (20,exit_body(100201,[0,1,1],False)),(32,b'\x08\x01'),(34,st.vi(1,80000000000000001)),(38,st.ld(1,st.varint(80000000000000001))),
                    (22,st.vi(1,440962)+st.vi(3,10)),(55,st.vi(1,440962)+st.vi(2,0)),(176,st.vi(2,440962)),(176,st.vi(1,1)+st.vi(2,440962)),(249,b''),(4,b'')]
        session_cases=[];covered={1}
        for name,save,variant,avatar,mode,nopatch,commands in [("all_mids",1,3,"op+base","op,level,echo",False,primary),
                ("login37",1,2,"op","op,level",False,[(37,b''),(19,st.vi(1,100003))]),
                ("stateless",0,0,"echo","op,level,echo",True,[(6,b''),(19,st.vi(1,300001)),(140,st.vi(1,1)),(17,st.ld(1,b'test')),(151,b'A'),(20,exit_body(100003,[]))]),
                ("variant1",1,1,"op","op,level",False,[(6,b''),(19,st.vi(1,300001))])]:
            covered.update(m for m,_ in commands)
            st.FILE.write_text(json.dumps(initial,ensure_ascii=False,indent=1),encoding="utf-8");ml.MAILS_JSON.write_text(json.dumps(mails,ensure_ascii=False,indent=2),encoding="utf-8")
            (server/"raffle_variant.txt").write_text("il=all,dupil=0",encoding="utf-8");(server/"battle_mids.txt").write_text("120-122",encoding="utf-8")
            srv.SAVE=st.State.load();srv.STATE_MODE=save;srv.GUIDE=0;srv.UNLOCK=0;srv.ACTOR_LEVEL=0;srv.AVATAR_ID=0;srv.TASK_STATE=0;srv.RAFFLE_MODE=1;srv.MAIL_MODE=1;srv.GACHA=rf.load();srv.EXTRA_IDS=[];srv.LOGIC_ORDER=[]
            # Initialize as main() does without binding a socket.
            for f in frames:
                if int.from_bytes(f[:2],"little")==15:
                    if save:srv.LOGIC_ORDER=[srv.parse_pairs(v).get(1,0) for fld,w,v,_,_ in st.walk(f[2:]) if fld==2 and w==2]
                    break
            random.seed(20261111);cipher=srv.RC4(srv.ksa(struct.pack('<Q',1)))
            hello=srv.RC4(sbox).xor(struct.pack('<HI',1,0)+b'\x0a\x08'+bytes(8));wire=struct.pack('<I',len(hello))+hello
            for seq,(mid,body) in enumerate(commands,1):
                raw=cipher.xor(struct.pack('<HI',mid,seq)+body);wire+=struct.pack('<I',len(raw))+raw
            async def run():
                reader=asyncio.StreamReader();reader.feed_data(wire);reader.feed_eof();writer=Writer()
                await srv.handle(reader,writer,frames,variant,300001,not nopatch,avatar,mode);return bytes(writer.data)
            output=asyncio.run(run())
            session_cases.append({"name":name,"initial":initial,"mails":mails,"args":["--save",str(save),"--variant",str(variant),"--avatar-mode",avatar,"--exit-mode",mode]+(["--no-patch18"] if nopatch else []),
                                  "input":wire.hex(),"output":output.hex(),"state":srv.SAVE.d,"saved":base64.b64encode(st.FILE.read_bytes()).decode(),"mailSaved":base64.b64encode(ml.MAILS_JSON.read_bytes()).decode()})
        emit("sessions.json",session_cases);srv.time.time=old_time
    assert before==hashes();emit("provenance.json",{"oracleSha256":before,"baseline":str(baseline.relative_to(ROOT.parent)).replace('\\','/'),"clock":NOW,"startupCases":len(start_cases),"patchCases":len(patch_cases),"sessionCases":len(session_cases),"midCoverage":sorted(covered),"unchanged":True})
    emit("manifest.json",{p.name:hashlib.sha256(p.read_bytes()).hexdigest() for p in sorted(out.iterdir()) if p.is_file() and p.name!='manifest.json'})
    print(f"G3_ORACLE_UNCHANGED=PASS; STARTUP={len(start_cases)}; PATCH={len(patch_cases)}; SESSIONS={len(session_cases)}")


if __name__=='__main__':
    ap=argparse.ArgumentParser();ap.add_argument('--baseline',type=Path,default=ROOT.parent/'backup/pre-migration-20261111_174249');ap.add_argument('--out',type=Path,default=ROOT/'tests/golden/g3');a=ap.parse_args()
    if not a.out.resolve().is_relative_to(ROOT):ap.error('Output must stay inside server-net')
    generate(a.baseline.resolve(),a.out.resolve())
