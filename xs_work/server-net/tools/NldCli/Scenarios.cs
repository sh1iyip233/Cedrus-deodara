using NldServer;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;

namespace NldCli;

public sealed class Scenarios(int port,string captureDir,string? trace,long? guidTimeMilliseconds=null)
{
    private int connection;
    private ProtocolClient Client()=>new("127.0.0.1",port,captureDir,trace is null?null:connection++==0?trace:trace+".relogin");
    private static byte[] V(int field,long value)=>Wire.Vi(field,unchecked((ulong)value));
    private static string Hex(byte[] bytes)=>Convert.ToHexString(bytes).ToLowerInvariant();
    private static string P(object? value)=>value is null?"None":J.Str(value);
    private static (ulong? Mid,ulong? Rc) Op(byte[] body)
    { var f=Messages.ParsePairs(body);return(f.TryGetValue(1,out var mid)?mid:null,f.TryGetValue(2,out var rc)?rc:null); }
    private static ulong? Ack(List<Frame> frames,int mid)
    { var frame=frames.FirstOrDefault(f=>f.Mid==10&&Op(f.Body).Mid==(ulong)mid)??throw new InvalidOperationException($"Missing OpResult msgId={mid}"); return Op(frame.Body).Rc; }
    private static void Require(bool condition,string reason) { if(!condition)throw new InvalidOperationException(reason); }
    private static void PrintOps(List<Frame> frames,bool status=true)
    { foreach(var frame in frames.Where(f=>f.Mid==10)){var(m,rc)=Op(frame.Body);Console.WriteLine($"  <- mid=10 OpResult msgId={P(m)} result={P(rc)}{(status?$" ({(rc is null or 0?"OK":"REJECTED")})":"")}");} }
    private static async Task<List<Frame>> Login(ProtocolClient client,int want=60,double wait=2.5)
    {
        await client.ConnectAsync(); await client.SendAsync(6,[8,0xec,7]);
        // mid=148 precedes state patching. Cold startup may exceed the ordinary
        // 250ms response idle window, so retain the full login window after it.
        var frames=await client.DrainAsync(want,wait,idleWait:wait);
        Require(frames.Any(f=>f.Mid==148)&&frames.Any(f=>f.Mid==11)&&frames.Any(f=>f.Mid==15),"Incomplete login state"); return frames;
    }
    public Task RunAsync(string name,long value)=>name switch
    {"sweep"=>Sweep(value),"stars"=>Stars(value),"raffle"=>Raffle(value),"exchange"=>Exchange(value),"raffle_log"=>RaffleLog(value),"all_pools"=>AllPools(),"guide"=>Guide(value>1000?3:value),"name"=>Name(),"shop"=>Shop(),"sign"=>Sign(),_=>throw new ArgumentException("Unknown scenario: "+name)};
    private byte[] Exit(long level,long[] stars,bool success=true,bool shortGuid=false)
    {
        var milliseconds=guidTimeMilliseconds??DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var timestamp=shortGuid?milliseconds%1000000:milliseconds/1000;
        return Wire.Cat(success?V(1,1):[],Wire.Ld(2,Wire.Pack(stars.Select(x=>(ulong)x))),success?V(3,0):[],Wire.Ld(4,Utf8.Encode($"17179171_{level}_{timestamp}")));
    }
    private async Task Sweep(long level)
    {
        await using var c=Client(); var frames=await Login(c); Console.WriteLine($"[login] {frames.Count} frames, mids={PyFormat.List(frames.Take(8).Select(f=>f.Mid).ToArray())}...");
        Console.WriteLine($"\n=== sweep gating test, level={level} ==="); await c.SendAsync(63,Wire.Cat(V(1,level),V(2,0),V(3,1))); var got=await c.DrainAsync(200,1.5); Ack(got,63); PrintOps(got);
        Console.WriteLine("\n=== report a 3-star clear of the same level (mid=20) ==="); await c.SendAsync(20,Exit(level,[1,1,1])); got=await c.DrainAsync(200,1.5);
        Require(Ack(got,20) is null or 0&&got.Any(f=>f.Mid==18),"Settlement failed"); Console.WriteLine($"  <- {got.Count} frames (ack/level/battle-result)"); PrintOps(got,false);
        Console.WriteLine("\n=== sweep again, now 3-star ==="); await c.SendAsync(63,Wire.Cat(V(1,level),V(2,0),V(3,2))); got=await c.DrainAsync(200,1.5); Require(Ack(got,63) is null or 0,"3-star sweep denied"); PrintOps(got);
        // 放行的扫荡先下发 mid=23(LevelPassNormal=0) 填充 Actor.RewardItems（否则 Sweep UI OnAfterShow 会 NRE）+ mid=12 刷新背包 + mid=10 OpResult(63) 触发 Event 282。
        int rewardIdx=-1, refreshIdx=-1, op63Idx=-1;
        for(int i=0;i<got.Count;i++)
        {
            if(got[i].Mid==23&&rewardIdx<0) rewardIdx=i;
            else if(got[i].Mid==12&&refreshIdx<0) refreshIdx=i;
            else if(got[i].Mid==10&&op63Idx<0&&Messages.ParsePairs(got[i].Body).TryGetValue(1,out var m)&&m==63) op63Idx=i;
        }
        Require(rewardIdx>=0,"Sweep sent no mid=23 reward");
        Require(refreshIdx>rewardIdx,"Sweep sent no mid=12 item refresh");
        Require(op63Idx>refreshIdx,"Sweep mid=10(63) must arrive after mid=23 and mid=12");
        var reward=got[rewardIdx];
        Require(reward.Body.Length>0&&reward.Body[0]==0x10&&Wire.ReadVarint(reward.Body,1).Value==(ulong)level,"Sweep reward mid=23 must carry src=0 (LevelPassNormal) and f2=levelId");
        var rewardFields=Wire.Walk(reward.Body);
        var idsBytes=rewardFields.FirstOrDefault(f=>f.Number==3&&f.Type==2)?.Value as byte[]??throw new InvalidOperationException("Sweep reward mid=23 missing itemIds");
        var countsBytes=rewardFields.FirstOrDefault(f=>f.Number==4&&f.Type==2)?.Value as byte[]??throw new InvalidOperationException("Sweep reward mid=23 missing itemCounts");
        var rewardIds=Wire.Unpack(idsBytes); var rewardCounts=Wire.Unpack(countsBytes);
        Require(rewardIds.Length>0&&rewardIds.Length==rewardCounts.Length,"Sweep reward mid=23 itemIds/itemCounts mismatch");
        Require(rewardIds.Contains(1UL)&&rewardIds.Contains(3UL)&&rewardIds.Contains(104101UL),"Sweep reward mid=23 missing expected items (1, 3, 104101)");
        Require(!got.Any(f=>f.Mid is >=120 and <=220),"Sweep must not broadcast spurious battle_mids frames (120..220)");
        Console.WriteLine($"  <- sweep reward mid=23 f2={level} ids=[{string.Join(',',rewardIds)}] counts=[{string.Join(',',rewardCounts)}] {Hex(reward.Body)}");
        Console.WriteLine("\n=== retreat must NOT record (mid=20 without field 1) ==="); await c.SendAsync(20,Exit(100201,[0,1,1],false)); got=await c.DrainAsync(200,1.5); Ack(got,20);
        Require(Messages.ParseMid18(got.First(f=>f.Mid==18).Body).Map("levels").List("100201")[0] is 0UL or 0L,"Retreat recorded as passed"); Console.WriteLine($"  <- {got.Count} frames");
    }
    private async Task Stars(long level)
    {
        await using var c=Client(); await Login(c);
        async Task Check(string tag,bool? allowed=null)
        {
            await c.SendAsync(63,Wire.Cat(V(1,level),V(2,0),V(3,1)));var got=await c.DrainAsync(200,1.5);var rc=Ack(got,63);
            if(allowed is not null)Require((rc is null or 0)==allowed,"Incorrect sweep star gate");
            Console.WriteLine($"  [{tag}] sweep -> result={P(rc)} ({(rc is null or 0?"OK":"REJECTED")})");
        }
        async Task Report(long[] stars,string tag)
        {await c.SendAsync(20,Exit(level,stars,true,true));var got=await c.DrainAsync(200,1.5);Ack(got,20);Console.WriteLine($"  [{tag}] reported stars={PyFormat.List(stars)}");}
        Console.WriteLine($"=== star accumulation on level {level} ==="); await Check("before any clear");
        await Report([1,0,0],"1-star");await Check("after 1 star",false);await Report([1,1,0],"2-star");await Check("after 2 stars",false);
        await Report([1,1,1],"3-star");await Check("after 3 stars",true);await Report([0,0,1],"regression 1/3");await Check("after worse re-clear",true);
    }
    private static void PrintRaffleFrames(List<Frame> frames,bool patio=false)
    {
        foreach(var f in frames)
            if(f.Mid==10){var(m,rc)=Op(f.Body);Console.WriteLine($"  <- mid=10 OpResult msgId={P(m)} result={P(rc)} ({(rc is null or 0?"OK":patio?$"REJECTED(rc={rc})":"REJECTED")})");}
            else if(f.Mid==23)Console.WriteLine($"  <- mid=23 ItemList {Hex(f.Body)}");
            else if(f.Mid==13)Console.WriteLine($"  <- mid=13 ActorCharacter {Hex(f.Body)}");
            else if(f.Mid==12)Console.WriteLine($"  <- mid=12 ActorItem len={f.Body.Length}");
            else Console.WriteLine($"  <- mid={f.Mid} len={f.Body.Length}");
    }
    private async Task Raffle(long gid)
    {
        await using var c=Client();var frames=await Login(c);Console.WriteLine($"[login] {frames.Count} frames");
        foreach(var f in frames) if(f.Mid==21)Console.WriteLine($"  mid=21 pool state len={f.Body.Length} hex={Hex(f.Body)}");else if(f.Mid==13)Console.WriteLine($"  mid=13 chars len={f.Body.Length}");else if(f.Mid==12)Console.WriteLine($"  mid=12 items len={f.Body.Length}");
        foreach(var(tag,count) in new[]{("single",1),("ten",10)})
        {Console.WriteLine($"\n=== draw gacha={gid} count={count} ({tag}) ===");await c.SendAsync(22,Wire.Cat(V(1,gid),V(3,count)));var got=await c.DrainAsync(20,1.2);Ack(got,22);PrintRaffleFrames(got);}
        Console.WriteLine("\n=== draw an unknown pool (must be rejected) ===");await c.SendAsync(22,Wire.Cat(V(1,999999),V(3,1)));var unknown=await c.DrainAsync(5,1);var unknownRc=Ack(unknown,22)??0;Require(unknownRc is 115 or 23001,$"Unknown pool accepted or unexpected rc={unknownRc}");PrintOps(unknown);
    }
    private async Task Exchange(long gid)
    {
        await using var c=Client();var frames=await Login(c);Console.WriteLine($"[login] {frames.Count} frames");Console.WriteLine($"\n=== request exchange index=0 (Elena) on pool {gid} ===");
        await c.SendAsync(55,Wire.Cat(V(1,gid),V(2,0)));var got=await c.DrainAsync(10,1.5);Ack(got,55);PrintRaffleFrames(got,true);
    }
    private async Task RaffleLog(long gid)
    {
        await using var c=Client();var frames=await Login(c);Console.WriteLine($"[login] {frames.Count} frames");Console.WriteLine($"\n=== request raffle_log page=0 gacha={gid} ===");
        await c.SendAsync(176,V(2,gid));var got=await c.DrainAsync(5,1.5);Require(Ack(got,176) is null or 0&&got.Any(f=>f.Mid==177),"Raffle history missing");
        foreach(var f in got)if(f.Mid==10){var(m,rc)=Op(f.Body);Console.WriteLine($"  <- mid=10 OpResult msgId={P(m)} result={P(rc)} ({(rc is null or 0?"OK":$"REJECTED(rc={rc})")})");}else if(f.Mid==177)Console.WriteLine($"  <- mid=177 G_Clt_RaffleLog len={f.Body.Length} hex={Hex(f.Body)[..Math.Min(60,f.Body.Length*2)]}...");else Console.WriteLine($"  <- mid={f.Mid} len={f.Body.Length}");
    }
    private async Task AllPools()
    {
        await using var c=Client();var frames=await Login(c);Console.WriteLine($"[login] {frames.Count} frames");
        async Task Request(bool draw,long gid,long value,string label,ulong[]? expected=null)
        {
            expected??=[0];
            var mid=draw?22:55;await c.SendAsync(mid,Wire.Cat(V(1,gid),V(draw?3:2,value)));var got=await c.DrainAsync(20,1);var rc=Ack(got,mid)??0;
            Console.WriteLine(draw?$"  [draw] {label} (gid={gid}, cnt={value}) -> mids={PyFormat.List(got.Select(f=>f.Mid).ToArray())} rc={rc}":$"  [patio] {label} (gid={gid}, idx={value}) -> mids={PyFormat.List(got.Select(f=>f.Mid).ToArray())} rc={rc}");Require(expected.Contains(rc),$"expected [{string.Join("/",expected)}], got {rc}");
        }
        Console.WriteLine("\n=== 1. 新手池 60001: 单抽拦截(119/23002)、特别任命未开放拦截(118/23005)、十连成功(0)、抽满10次后再抽拦截(115/23003) ===");
        await Request(true,60001,1,"single draw on 60001",[119,23002]);await Request(false,60001,0,"patio exchange on 60001",[118,23005]);await Request(true,60001,10,"ten draw on 60001");await Request(true,60001,10,"second ten draw on 60001 after 10/10",[115,23003]);
        Console.WriteLine("\n=== 2. 常驻池 320001 (patioCoin=1120001, price=200): 单抽加点与 200 点特别任命兑换 ===");
        await Request(true,320001,1,"single draw on 320001 (+1 of 1120001)");await Request(false,320001,0,"patio exchange on 320001 (-200 of 1120001)");
        Console.WriteLine("\n=== 3. 职业池 440962 & 41025 (patioCoin=1120002, price=150): 抽卡加点、同组保底互通与 150 点兑换 ===");
        await Request(true,440962,1,"single draw on 440962 (+1 of 1120002)");await Request(true,41025,1,"single draw on 41025 (+1 of 1120002, shared group=2 pity)");await Request(false,440962,0,"patio exchange on 440962 (-150 of 1120002)");
        Console.WriteLine("\n=== 4. 势力池 51012 & 51006 (patioCoin=1120003, price=150): 抽卡加点、同组保底互通与 150 点兑换 ===");
        await Request(true,51012,1,"single draw on 51012 (+1 of 1120003)");await Request(true,51006,1,"single draw on 51006 (+1 of 1120003, shared group=3 pity)");await Request(false,51012,0,"patio exchange on 51012 (-150 of 1120003)");
        Console.WriteLine("\n=== 5. 耀斑池 71406 & 71408 (patioCoin=1120004, price=200): 抽卡加点、同组保底互通与 200 点兑换 ===");
        await Request(true,71406,1,"single draw on 71406 (+1 of 1120004)");await Request(true,71408,1,"single draw on 71408 (+1 of 1120004, shared group=5 pity)");await Request(false,71406,0,"patio exchange on 71406 (-200 of 1120004 -> 100406)");Console.WriteLine("\nALL 5 CATEGORIES PROTOCOL VERIFICATION PASSED!");
    }
    private async Task Guide(long target)
    {
        Console.WriteLine("\n=== [Guide Protocol Test] Step 1: Login & Check Initial Logic 25 ===");await using var c=Client();var frames=await Login(c,80,3);var logic=Messages.ParseMid15(frames.First(f=>f.Mid==15).Body).Map("logic");var initial=logic.Get("25");
        Console.WriteLine($"  Login mid=15 found! keys={logic.Count}, logic[25]={P(initial)}");Console.WriteLine($"\n=== [Guide Protocol Test] Step 2: Send mid=59 (id=25, value={target}) ===");
        await c.SendAsync(59,Wire.Cat(V(1,25),V(2,target)));var got=await c.DrainAsync(5,1.5);object? response=null;
        foreach(var f in got)if(f.Mid==15){response=Messages.ParseMid15(f.Body).Map("logic").Get("25");Console.WriteLine($"  <- mid=15 ActorLogic response: logic[25]={P(response)} raw={Hex(f.Body)}");}else if(f.Mid==10){var(m,rc)=Op(f.Body);Console.WriteLine($"  <- mid=10 OpResult msgId={P(m)} result={P(rc)}");}else Console.WriteLine($"  <- mid={f.Mid} len={f.Body.Length}");
        await c.DisposeAsync();await Task.Delay(300);
        Console.WriteLine("\n=== [Guide Protocol Test] Step 3: Re-login to check Persistence of Logic 25 ===");await using var c2=Client();var frames2=await Login(c2,80,3);var relogin=Messages.ParseMid15(frames2.First(f=>f.Mid==15).Body).Map("logic").Get("25");Console.WriteLine($"  Re-login mid=15 logic[25]={P(relogin)}");
        Console.WriteLine("\n=== [Guide Protocol Test] Summary ===");Console.WriteLine($"  Initial logic[25]: {P(initial)}\n  Sent mid=59 value: {target}\n  Response mid=15 val: {P(response)}\n  Re-login logic[25]: {P(relogin)}");
        var respVal=J.Int(response); var reloginVal=J.Int(relogin);
        Require((respVal==target+1||respVal==target)&&reloginVal==respVal,"Guide persistence failed");
    }
    private async Task Name()
    {
        const string nickname="十一月kito";Console.WriteLine("\n=== [Name Protocol Test] Step 1: Login & Check Initial Sprops[2] ===");await using var c=Client();var frames=await Login(c,80,3);Console.WriteLine($"  Login mid=11 found! len={frames.First(f=>f.Mid==11).Body.Length}");
        Console.WriteLine($"\n=== [Name Protocol Test] Step 2: Send mid=17 (nick='{nickname}') ===");await c.SendAsync(17,Wire.Ld(1,Utf8.Encode(nickname)));var got=await c.DrainAsync(5,2);var hasAck=false;var hasBase=false;
        foreach(var f in got)if(f.Mid==10){var(m,rc)=Op(f.Body);Console.WriteLine($"  <- mid=10 OpResult msgId={P(m)} rc={P(rc)}");if(m==17)hasAck=true;}else if(f.Mid==11){Console.WriteLine($"  <- mid=11 G_Clt_ActorBase len={f.Body.Length}");if((string?)Messages.ParseMid11(f.Body).Map("sprops").Get("2")==nickname){hasBase=true;Console.WriteLine($"     Found nickname '{nickname}' in mid=11 payload!");}}
        Console.WriteLine($"\n=== [Name Protocol Test] Summary ===\n  has_ack (mid=10): {PyFormat.Bool(hasAck)}\n  has_actor_base (mid=11 with nick): {PyFormat.Bool(hasBase)}");Console.WriteLine(hasAck&&hasBase?"  Name Protocol Test PASSED!":"  Name Protocol Test FAILED!");Require(hasAck&&hasBase,"Name Protocol Test FAILED!");
    }
    private async Task Shop()
    {
        await using var c=Client();var frames=await Login(c,80,3);Console.WriteLine($"[login] {frames.Count} frames");
        Console.WriteLine("\n=== 1. mid=143 Clt_G_GetShopList ===");
        await c.SendAsync(143,[]);var got=await c.DrainAsync(10,1.5);Require(Ack(got,143) is null or 0&&got.Any(f=>f.Mid==144),"GetShopList failed");PrintOps(got);
        Console.WriteLine("\n=== 2. mid=41 Clt_G_GetShopContent (shop=90201) ===");
        await c.SendAsync(41,V(1,90201));got=await c.DrainAsync(10,1.5);Require(Ack(got,41) is null or 0&&got.Any(f=>f.Mid==42),"GetShopContent failed");PrintOps(got);
        Console.WriteLine("\n=== 3. mid=174 Clt_G_InAppPrePurchase (direct offline settlement -> OpResult 43) + mid=67 (9050108 + 9010101) ===");
        await c.SendAsync(174,Wire.Cat(Wire.Ld(1,Utf8.Encode("PHXH_CurrencyShop_9050108")),V(2,1),V(3,90501)));got=await c.DrainAsync(15,1.5);Require(Ack(got,43) is null or 0&&got.Any(f=>f.Mid==23)&&got.Any(f=>f.Mid==57),"PrePurchase direct settlement 9050108 failed");PrintOps(got);
        await c.SendAsync(67,V(1,9010101));got=await c.DrainAsync(15,1.5);Require(Ack(got,67) is null or 0&&got.Any(f=>f.Mid==15),"PurchaseTest 9010101 failed");PrintOps(got);
        Console.WriteLine("\n=== 4. mid=130 Clt_G_ClaimMonthlyPassReward (pass=101) ===");
        await c.SendAsync(130,V(1,101));got=await c.DrainAsync(15,1.5);Require(Ack(got,130) is null or 0&&got.Any(f=>f.Mid==23),"ClaimMonthlyPassReward failed");PrintOps(got);
        Console.WriteLine("\n=== 5. mid=58 Credit(11) -> Diamond(2) Exchange + mid=43 ShopPurchase + mid=128 RefreshShop ===");
        await c.SendAsync(58,Wire.Cat(V(1,11),V(2,500),V(3,2)));got=await c.DrainAsync(10,1.5);Require(Ack(got,58) is null or 0,"Credit->Diamond exchange failed");PrintOps(got);
        await c.SendAsync(43,Wire.Cat(V(1,90201),V(2,0),V(3,1)));got=await c.DrainAsync(15,1.5);Require(Ack(got,43) is null or 0&&got.Any(f=>f.Mid==23)&&got.Any(f=>f.Mid==42),"ShopPurchase failed");PrintOps(got);
        await c.SendAsync(128,Wire.Cat(V(1,90201),V(2,50)));got=await c.DrainAsync(15,1.5);Require(Ack(got,128) is null or 0&&got.Any(f=>f.Mid==42),"RefreshShop failed");PrintOps(got);
        Console.WriteLine("\nSHOP & BILLING PROTOCOL VERIFICATION PASSED!");
    }
    private async Task Sign()
    {
        await using var c=Client();var frames=await Login(c,80,3);
        var loginLogic=Messages.ParseMid15(frames.First(f=>f.Mid==15).Body).Map("logic");
        Console.WriteLine($"[login] {frames.Count} frames, logic[0]={P(loginLogic.Get("0"))}, logic[7]={P(loginLogic.Get("7"))}, logic[24]={P(loginLogic.Get("24"))}, logic[208]={P(loginLogic.Get("208"))}");
        Console.WriteLine("\n=== 1. mid=135 Clt_G_Sign (daily sign-in) ===");
        await c.SendAsync(135,[]);var got=await c.DrainAsync(10,1.5);
        var rc1=Ack(got,135)??0;PrintOps(got);
        if(rc1==0)
        {
            Require(got.Any(f=>f.Mid==23)&&got.Any(f=>f.Mid==12)&&got.Any(f=>f.Mid==15),"Sign success must emit mid=23, mid=12, mid=15");
            var signLogic=Messages.ParseMid15(got.First(f=>f.Mid==15).Body).Map("logic");
            Console.WriteLine($"  <- signed logic[7]={P(signLogic.Get("7"))}, logic[24]={P(signLogic.Get("24"))}");
            Console.WriteLine("\n=== 2. duplicate mid=135 (must reject with 10013 SignDone) ===");
            await c.SendAsync(135,[]);var dup=await c.DrainAsync(5,1.5);
            var rc2=Ack(dup,135)??0;PrintOps(dup);
            Require(rc2==10013,$"Duplicate sign expected OpResult 10013, got {rc2}");
        }
        else
        {
            Require(rc1 is 10011 or 10013,$"Unexpected sign rc={rc1}");
            Console.WriteLine($"  <- sign rejected cleanly with official OpResult={rc1}");
        }
        await c.DisposeAsync();await Task.Delay(250);
        await using var c2=Client();var frames2=await Login(c2,80,3);
        var reloginLogic=Messages.ParseMid15(frames2.First(f=>f.Mid==15).Body).Map("logic");
        Console.WriteLine($"[relogin] logic[7]={P(reloginLogic.Get("7"))}, logic[24]={P(reloginLogic.Get("24"))}");
        Console.WriteLine("\nDAILY SIGN PROTOCOL VERIFICATION PASSED!");
    }
}
