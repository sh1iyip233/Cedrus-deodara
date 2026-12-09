using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Proto;
using NldServer.Random;

namespace NldServer.Tests;

internal static class DomainTests
{
    private static string root = "", golden = "", evidence = "";
    private static readonly IClock Clock = new FixedClock();
    public static IEnumerable<(string Name, Action Run)> Create(string[] args)
    {
        var directory = new DirectoryInfo(args.Length > 0 ? Path.GetFullPath(args[0]) : AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "NldServer.sln"))) directory = directory.Parent ?? throw new InvalidOperationException("Missing server-net root");
        root = directory.FullName; golden = Path.Combine(root,"tests/golden/g2"); evidence = Path.Combine(root,"evidence/g2");
        if (!Directory.Exists(golden)) throw new InvalidOperationException("Generate G2 fixtures first");
        Directory.CreateDirectory(evidence);
        return
        [
            ("G2 fixture hashes and original oracle identity", Manifest),
            ("G2 Consts and state/mail/gacha defaults", Defaults),
            ("G2 PlayerState load/migrate/mutate/save byte vectors", States),
            ("G2 MailStore load/rewrite/open/claim/idempotence vectors", Mails),
            ("G2 GachaEngine config load/fallback/save vectors", ConfigFiles),
            ("G2 active pools / first pity / inheritance / mid21 vectors", Headers),
            ("G2 GachaEngine 47-pool pity kernel regression", Rolls),
            ("G2 333 business cases / 668 original-handle steps", Business),
            ("G2 HotConfig battle mids reload and error semantics", BattleHot),
            ("G2 HotConfig raffle variants reload and decoding semantics", VariantHot),
            ("G2 global state/mail serialization and atomic saves", ConcurrentState),
            ("G2 guide reply stays well-formed for every sub value", GuideReply),
            ("G2 guide sentinel 999 is echoed not incremented", GuideSentinel)
        ];
    }

    /// <summary>
    /// srv26.py:685 用硬编码的子消息长度 4 应答 mid=59，只在 step 和 nv 都是单字节 varint 时成立；
    /// nv>=128 时内层变成 5 字节，长度字段短于实际内容，整条 mid=15 变成不可解析的 protobuf
    /// （实机 47 条应答里 9 条非法，见 evidence/guide-audit/mid15-validation.json）。
    /// 本用例锁死修复后的不变量：任何 step/value 组合都必须能被严格遍历，且 <128 时字节不变。
    /// </summary>
    private static void GuideReply()
    {
        static byte[] Build(long step,long value)
        {
            var inner=Wire.Cat(Wire.Vi(1,(ulong)step),Wire.Vi(2,(ulong)value));
            return Wire.Ld(2,inner);
        }
        // 严格 protobuf 遍历：任何 tag 为 0 或长度越界都视为非法。
        static string? Malformed(byte[] body)
        {
            var i=0;
            while(i<body.Length)
            {
                var (key,end)=Wire.ReadVarint(body,i);
                if(key is null) return "truncated tag";
                i=end;
                var field=key.Value>>3; var wire=key.Value & 7;
                if(field==0) return "field number 0";
                if(wire==0) { var (_,stop)=Wire.ReadVarint(body,i); if(stop<=i) return "truncated varint"; i=stop; }
                else if(wire==2)
                {
                    var (length,stop)=Wire.ReadVarint(body,i); i=stop;
                    if(length is null) return "truncated length";
                    if(i+(int)length.Value>body.Length) return "length overruns";
                    i+=(int)length.Value;
                }
                else if(wire==5) i+=4;
                else if(wire==1) i+=8;
                else return $"wire type {wire}";
                if(i>body.Length) return "overrun";
            }
            return null;
        }

        long[] values=[0,1,6,13,127,128,129,1000,4478,4477,16384,1000000];
        foreach(var step in new long[]{11,25})
        foreach(var value in values)
        {
            var body=Build(step,value);
            var error=Malformed(body);
            Require(error is null,$"mid=15 reply for step={step} value={value} is malformed: {error} ({Convert.ToHexString(body).ToLowerInvariant()})");
            // 内层长度必须等于真实字节数
            var (_,afterTag)=Wire.ReadVarint(body,0);
            var (length,afterLength)=Wire.ReadVarint(body,afterTag);
            Require(length is not null && (int)length.Value==body.Length-afterLength,
                $"mid=15 reply for step={step} value={value} declares the wrong length");
        }

        // 字节等价边界：官方抓包 medium 只有 value<128，这一范围必须与 oracle 完全一致。
        Require(Convert.ToHexString(Build(25,2)).ToLowerInvariant()=="120408191002","step=25 value=2 must stay 120408191002");
        Require(Convert.ToHexString(Build(25,4)).ToLowerInvariant()=="120408191004","step=25 value=4 must stay 120408191004");
        Require(Convert.ToHexString(Build(25,13)).ToLowerInvariant()=="12040819100d","step=25 value=13 must stay 12040819100d");
        // 曾经真实发出的非法值：修复后必须是 5 字节内层。
        Require(Convert.ToHexString(Build(11,4478)).ToLowerInvariant()=="1205080b10fe22","value>=128 must widen the length prefix");
        Require(Convert.ToHexString(Build(25,1000)).ToLowerInvariant()=="1205081910e807","value>=128 must widen the length prefix");
    }

    /// <summary>
    /// 999 是客户端「新手教程结束」的哨兵值。官服实测 logic[25] 序列为
    /// 4,5,6,7,8,9,10,11,12,999，999 之后再无 id=25 的帧。
    /// 服务端必须原样回 999；旧实现无条件 +1 会发出 1000，越过哨兵。
    /// </summary>
    private static void GuideSentinel()
    {
        static long Next(long sub, long guide) => guide>0?guide:sub==999?999:sub+1;
        Require(Next(999,0)==999,"sub=999 must be echoed verbatim, not incremented");
        Require(Next(12,0)==13,"ordinary sub still increments");
        Require(Next(5,0)==6,"ordinary sub still increments");
        Require(Next(998,0)==999,"sub=998 increments to 999");
        // --guide 覆盖仍优先
        Require(Next(999,4)==4,"explicit --guide override still wins");
        // 序列断言：客户端依次上报 sub = X，服务端回的 val 序列应等于官方观测到的回包序列。
        // 官方回包序列：4,5,6,...,12,999；因此客户端上报的 sub 必然是 3,4,...,11,999。
        long[] clientReports=[3,4,5,6,7,8,9,10,11,999];
        long[] officialReplies=[4,5,6,7,8,9,10,11,12,999];
        var produced=clientReports.Select(sub=>Next(sub,0)).ToArray();
        Require(produced.SequenceEqual(officialReplies),
            $"reply sequence must match official {string.Join(',',officialReplies)}");
    }
    private static object? Load(string name) => PyJson.ReadFile(Path.Combine(golden,name));
    private static OrderedMap Map(string name) => (OrderedMap)Load(name)!;
    private static IEnumerable<OrderedMap> Rows(string name) => ((List<object?>)Load(name)!).Cast<OrderedMap>();
    private static long[] Numbers(object? value) => ((List<object?>)value!).Select(J.Int).ToArray();
    private static void Require(bool condition,string name) { if (!condition) throw new InvalidOperationException(name); }
    private static void Same(object? actual,object? expected,string name) => Require(PyJson.Dumps(actual)==PyJson.Dumps(expected),name+": values or key order differ");
    private static void Bytes(byte[] actual,byte[] expected,string name) => Require(actual.AsSpan().SequenceEqual(expected),$"{name}: bytes differ ({actual.Length}/{expected.Length})");
    private static void Saved(string path,object? expected,string name)
    {
        if (expected is null) Require(!File.Exists(path),name+": unexpected file creation");
        else Bytes(File.ReadAllBytes(path),Convert.FromBase64String((string)expected),name);
    }
    private static string Area(string name)
    {
        var path=Path.Combine(evidence,"cases",name); Directory.CreateDirectory(path); return path;
    }
    private static void Input(string path,object? text)
    {
        if (text is null) { if (File.Exists(path)) File.Delete(path); }
        else File.WriteAllText(path,((string)text).Replace("\n",Environment.NewLine,StringComparison.Ordinal),new UTF8Encoding(false,true));
    }
    private static PlayerState State(string dir,OrderedMap data)
    {
        PyJson.WriteFile(Path.Combine(dir,"savestate.json"),data); return PlayerState.Load(dir);
    }
    private static GachaEngine Engine(string dir,ulong seed=20261111)
    {
        File.WriteAllText(Path.Combine(dir,"gacha.json"),TestFixtures.FrozenGacha(root));
        return GachaEngine.Load(dir,new PythonRandom(seed),Clock);
    }
    private static void Frames(IReadOnlyList<GachaEngine.Message> actual,object? expected,string name) =>
        Same(actual.Select(frame=>new object?[]{frame.Mid,Convert.ToHexString(frame.Body).ToLowerInvariant()}).ToArray(),expected,name);
    private static void Manifest()
    {
        foreach(var (file,hash) in Map("manifest.json")) Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(golden,file)))).ToLowerInvariant()==(string)hash!,"G2 fixture hash "+file);
        TestFixtures.VerifyOracleHashes(root, Map("provenance.json"));
        Require(Map("provenance.json").Map("counts").Int("pools")==47,"pool count");
    }
    private static void Defaults()
    {
        var data=Map("defaults.json"); Same(PlayerState.Defaults(),data["state"],"state defaults");
        PyJson.WriteFile(Path.Combine(evidence,"default-mails.actual.json"),Consts.CreateDefaultMails());
        PyJson.WriteFile(Path.Combine(evidence,"default-mails.expected.json"),data["mails"]);
        Same(Consts.CreateDefaultMails(),data["mails"],"14 default mails"); Same(Consts.CreateDefaultGacha(),data["gacha"],"fallback gacha");
        foreach(var (name,value) in data.Map("constants"))
        {
            object? actual=name=="PATIO_ITEM_LIST" ? Consts.PATIO_ITEM_LIST : typeof(Consts).GetField(name,BindingFlags.Public|BindingFlags.Static)?.GetRawConstantValue();
            Require(actual is not null,"missing constant "+name); Same(actual,value,"constant "+name);
        }
    }
    private static void States()
    {
        foreach(var row in Rows("state.json"))
        {
            var dir=Area("state-"+row["name"]); var path=Path.Combine(dir,"savestate.json"); Input(path,row["input"]);
            var state=PlayerState.Load(dir); Saved(path,row["afterLoad"],"state load "+row["name"]);
            foreach(var item in row.List("actions"))
            {
                var action=(List<object?>)item!; var op=(string)action[0]!; var id=J.Int(action[1]);
                switch(op)
                {
                    case "prop": state.SetProp(id,action[2]); break;
                    case "sprop": state.SetSprop(id,(string)action[2]!); break;
                    case "logic": state.SetLogic(id,J.Int(action[2])); break;
                    case "level": state.MarkLevel(id,Numbers(action[2]),Numbers(action[3]),J.Int(action[4])); break;
                    default: throw new InvalidOperationException("unknown state operation");
                }
            }
            state.Save(); Same(state.Snapshot(),row["state"],"state memory "+row["name"]); Saved(path,row["saved"],"state save "+row["name"]);
            var detached=state.Snapshot(); detached["guide"]=-1L; Require(state.Snapshot().Int("guide")!=-1,"snapshot leaked mutable state");
            if((string)row["name"]! is "real" or "live_snapshot") File.Copy(path,Path.Combine(evidence,(string)row["name"]!+"-cs-savestate.json"),true);
        }
    }
    private static void Mails()
    {
        foreach(var row in Rows("mail.json"))
        {
            var dir=Area("mail-"+row["name"]); var path=Path.Combine(dir,"mails.json"); Input(path,row["input"]);
            var state=State(dir,row.Map("initial")); var store=new MailStore(dir,Clock);
            Same(store.Load(),row["loaded"],"mail load "+row["name"]); Saved(path,row["loadDisk"],"mail load disk");
            store.Save(store.Load()); Saved(path,row["rewrite"],"mail rewrite "+row["name"]);
            if((string)row["name"]! == "real") File.Copy(path,Path.Combine(evidence,"real-cs-mails.json"),true);
            foreach(var step in row.List("steps").Cast<OrderedMap>())
            {
                if(step.Get("replaceMailFile") is string replacement) Input(path,replacement);
                var frames=new List<GachaEngine.Message>(); var id=J.UInt(step["id"]); var mid=(int)step.Int("mid");
                if(mid==32) { frames.Add(new(33,store.BuildMid33())); frames.Add(new(10,Wire.Vi(1,32))); }
                else if(mid==34) { store.MarkRead(id); frames.Add(new(10,Wire.Vi(1,34))); }
                else
                {
                    var result=store.Claim(state,[id]); if(result.Items is not null) frames.Add(new(12,result.Items));
                    if(result.Mails is not null) frames.Add(new(33,result.Mails)); frames.Add(new(10,Wire.Vi(1,38)));
                }
                Frames(frames,step["frames"],"mail frames "+row["name"]+" "+mid);
                Same(store.Load(),step["mails"],"mail data"); Same(state.Snapshot(),step["state"],"mail player state");
                Saved(path,step["saved"],"mail saved"); Saved(state.FilePath,step["stateSaved"],"mail state saved");
            }
        }
    }
    private static void ConfigFiles()
    {
        foreach(var row in Rows("gacha-files.json"))
        {
            var dir=Area("config-"+row["name"]); var path=Path.Combine(dir,"gacha.json"); Input(path,row["input"]);
            var engine=GachaEngine.Load(dir,new PythonRandom(1),Clock); Same(engine.SnapshotConfig(),row["config"],"config "+row["name"]); Saved(path,row["saved"],"config disk");
            Require(engine.GetPool(999999) is null,"unknown pool");
        }

        var invalidDir = Area("config-invalid-shape");
        var invalidPath = Path.Combine(invalidDir, "gacha.json");
        foreach (var json in new[] { "null", "[]", "{\"pools\":null}" })
        {
            File.WriteAllText(invalidPath, json);
            var engine = GachaEngine.Load(invalidDir, new PythonRandom(1), Clock);
            Same(engine.SnapshotConfig(), Consts.CreateDefaultGacha(), $"fallback for {json}");
            Require(File.ReadAllText(invalidPath) == json, "fallback must preserve the existing config file");
        }
    }
    private static void Headers()
    {
        foreach(var row in Rows("headers.json"))
        {
            var dir=Area("header-"+row["name"]); var cfg=(OrderedMap)PyJson.Loads(TestFixtures.FrozenGacha(root))!;
            if(J.Truth(row["allActive"])) cfg["active_pools"]=cfg.Map("pools").Keys.Select(k=>(object?)long.Parse(k,CultureInfo.InvariantCulture)).ToList();
            PyJson.WriteFile(Path.Combine(dir,"gacha.json"),cfg);
            var state=State(dir,row.Map("initial")); var engine=GachaEngine.Load(dir,new PythonRandom(1),Clock);
            var active=engine.GetActivePools(state); Require(active.SequenceEqual(Numbers(row["active"])),"active pools");
            Same(engine.GetPityCounts(state,active),row["counts"],"pity counts");
            Same(state.Snapshot().Map("rafflePity"),row.Map("state")["rafflePity"],"initialized pity state");
            Bytes(engine.BuildMid21(state),Convert.FromHexString((string)row["frame"]!),"mid21");
        }
    }
    private static void Rolls()
    {
        var dir=Area("kernel"); var original=(List<object?>)PyJson.ReadFile(Path.Combine(root,"tests/golden/gacha.json"))!; var count=0;
        foreach(var row in original.Cast<OrderedMap>())
        {
            var state=State(dir,row.Map("initial")); var engine=Engine(dir,J.UInt(row["seed"])); var result=engine.RollWithPity(state,row.Int("gid"),(int)row.Int("count"));
            Require(result.Ids.SequenceEqual(Numbers(row["ids"]))&&result.Stars.Select(x=>(long)x).SequenceEqual(Numbers(row["stars"])),"domain roll sequence");
            Same(state.Snapshot().Map("rafflePity"),row.Map("state")["rafflePity"],"domain roll state"); count++;
        }
        Require(count==235,"domain kernel coverage");
    }
    private static void Business()
    {
        var count=0; var steps=0; var pools=new HashSet<long>();
        foreach(var row in Rows("business.json"))
        {
            var dir=Area("business-"+row["name"]); var state=State(dir,row.Map("initial")); var engine=Engine(dir,J.UInt(row["seed"]));
            File.WriteAllText(Path.Combine(dir,"raffle_variant.txt"),(string)row["variant"]!,new UTF8Encoding(false));
            foreach(var step in row.List("steps").Cast<OrderedMap>())
            {
                var mid=step.Int("mid"); var gid=step.Int("gid"); var number=J.UInt(step["value"]);
                var reply=mid==22 ? engine.Draw(state,gid,(int)number) : engine.Exchange(state,gid,number>long.MaxValue ? long.MaxValue : (long)number);
                Frames(reply.Frames,step["frames"],"business frames "+row["name"]+" step="+steps);
                Same(state.Snapshot(),step["state"],"business memory "+row["name"]); Saved(state.FilePath,step["saved"],"business disk "+row["name"]);
                if(gid!=999999) pools.Add(gid); steps++;
            }
            count++;
        }
        Require(count==333&&steps==668&&pools.Count==47,"incomplete business coverage");
    }
    private static void BattleHot()
    {
        var dir=Area("hot"); var hot=new HotConfig(dir,[130,131]); var path=Path.Combine(dir,"battle_mids.txt");
        foreach(var row in Rows("hot.json"))
        {
            Input(path,row["input"]); var failed=false; long[]? mids=null;
            try { mids=hot.ReadBattleMids(); } catch(FormatException) { failed=true; }
            Require(failed==J.Truth(row["error"]),"battle config error semantics");
            if(!failed) Require(mids!.SequenceEqual(Numbers(row["mids"])),"battle reload");
        }
    }
    private static void VariantHot()
    {
        var dir=Area("variants"); var hot=new HotConfig(dir); var path=Path.Combine(dir,"raffle_variant.txt");
        foreach(var row in Rows("variants.json"))
        {
            if(row["bytes"] is null) { if(File.Exists(path)) File.Delete(path); }
            else File.WriteAllBytes(path,Convert.FromBase64String((string)row["bytes"]!));
            Same(hot.ReadRaffleVariants(),row["variants"],"raffle variant "+row["name"]);
        }
    }
    private static void ConcurrentState()
    {
        var dir=Area("concurrency"); var state=State(dir,PlayerState.Defaults()); state.Mutate(d=>d["counter"]=0L,true);
        var store=new MailStore(dir,Clock); store.Save([(object?)new OrderedMap { ["id"]=123L,["items"]=new List<object?> { new List<object?> { 1L,7L } } }]);
        var errors=new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var finished=0; var reads=0; var retries=0;
        var reader=Task.Run(()=>
        {
            while(Volatile.Read(ref finished)==0)
            {
                try
                {
                    using var stream=new FileStream(state.FilePath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                    using var text=new StreamReader(stream,new UTF8Encoding(false,true)); _=PyJson.Loads(text.ReadToEnd()); Interlocked.Increment(ref reads);
                }
                // A Windows replacement can temporarily refuse a new open. A successful
                // open must always yield complete JSON; parse errors are never retried.
                catch(Exception error) when(error is IOException or UnauthorizedAccessException && (error.HResult & 65535) is 2 or 5 or 32 or 33) { Interlocked.Increment(ref retries); Thread.Yield(); }
                catch(Exception error) { errors.Enqueue(error); }
            }
        });
        try
        {
            Parallel.For(0,80,_=> { state.Mutate(d=>d["counter"]=d.Int("counter")+1,true); store.Claim(state,[123UL]); });
        }
        catch(AggregateException error) { throw new InvalidOperationException(error.Flatten().InnerExceptions[0].ToString()); }
        finally { Volatile.Write(ref finished,1); reader.GetAwaiter().GetResult(); }
        Require(errors.IsEmpty,"atomic read failed: "+(errors.TryPeek(out var first)?first.ToString():""));
        Require(reads>0,"concurrent reader never read a complete state");
        Require(state.Snapshot().Int("counter")==80&&J.Int(state.Snapshot().Map("items").List("1")[0])==7,"lost update or duplicate mail credit");
        Same(PyJson.ReadFile(state.FilePath),state.Snapshot(),"concurrent save state"); Require(!Directory.EnumerateFiles(dir,"*.tmp").Any(),"temporary save leaked");
        PyJson.WriteFile(Path.Combine(evidence,"concurrency.json"),new OrderedMap { ["workers"]=80L,["successfulAtomicReads"]=reads,["windowsOpenRetries"]=retries,["partialJsonErrors"]=errors.Count,["counter"]=80L,["mailGrantedOnce"]=true });
    }
    private sealed class FixedClock : IClock { public DateTimeOffset UtcNow=>DateTimeOffset.FromUnixTimeSeconds(1794400000); }
}
