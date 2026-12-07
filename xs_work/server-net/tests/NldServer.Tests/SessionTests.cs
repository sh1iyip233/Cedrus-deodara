using System.Security.Cryptography;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Sessions;

namespace NldServer.Tests;

internal static class SessionTests
{
    private static string root="",golden="",baseline="",evidence="",capture="";
    public static IEnumerable<(string Name,Action Run)> Create(string[] args)
    {
        var dir=new DirectoryInfo(args.Length>0?Path.GetFullPath(args[0]):AppContext.BaseDirectory);
        while(!File.Exists(Path.Combine(dir.FullName,"NldServer.sln")))dir=dir.Parent??throw new InvalidOperationException("Missing root");
        root=dir.FullName;golden=Path.Combine(root,"tests/golden/g3");evidence=Path.Combine(root,"evidence/g3");Directory.CreateDirectory(evidence);
        baseline=Path.GetFullPath(Path.Combine(root,"..",(string)Map("provenance.json")["baseline"]!));capture=Path.Combine(baseline,"context/xs_work/capture");
        return [("G3 session oracle manifest / 18-mid coverage",Manifest),("G3 five replay parsers",Parsers),
            ("G3 startup seed/migrate/flags byte vectors",Startup),("G3 frame patcher state/stateless/insertion vectors",Patch),
            ("G3 sessions / shared settlement / frozen guard byte vectors",Sessions)];
    }
    private static OrderedMap Map(string file)=>(OrderedMap)PyJson.ReadFile(Path.Combine(golden,file))!;
    private static IEnumerable<OrderedMap> Rows(string file)=>((List<object?>)PyJson.ReadFile(Path.Combine(golden,file))!).Cast<OrderedMap>();
    private static void Same(object? actual,object? expected,string name)
    {if(PyJson.Dumps(actual)!=PyJson.Dumps(expected))throw new InvalidOperationException(name+": JSON/order differs");}
    private static void Bytes(byte[] actual,byte[] expected,string name)
    {
        if(actual.AsSpan().SequenceEqual(expected))return;
        var offset=Enumerable.Range(0,Math.Min(actual.Length,expected.Length)).FirstOrDefault(i=>actual[i]!=expected[i],-1);
        throw new InvalidOperationException($"{name}: byte mismatch at {offset}, actual={actual.Length}, expected={expected.Length}");
    }
    private static string Area(string name,OrderedMap data,OrderedMap? mails=null)
    {
        var dir=Path.Combine(evidence,"vectors",name);Directory.CreateDirectory(dir);PyJson.WriteFile(Path.Combine(dir,"savestate.json"),data);
        File.Copy(Path.Combine(baseline,"server/gacha.json"),Path.Combine(dir,"gacha.json"),true);
        if(mails is not null)PyJson.WriteFile(Path.Combine(dir,"mails.json"),mails,2);else File.Copy(Path.Combine(baseline,"server/mails.json"),Path.Combine(dir,"mails.json"),true);
        File.WriteAllText(Path.Combine(dir,"battle_mids.txt"),"120-122");File.WriteAllText(Path.Combine(dir,"raffle_variant.txt"),"il=all,dupil=0");return dir;
    }
    // G3 是**oracle 字节等价**套件：oracle 结算只加 P+100、不发明奖奖励帧，编队也只回放原样。
    // 官服实测的教程奖励与按关卡编队都是有据新增能力，这里显式关掉，
    // 保证这条套件继续只验证「迁移是否无损」，新行为由独立探针覆盖。
    private static Options OptionsFor(string dir,IEnumerable<string> extra)=>Options.Parse(new[]{"--data-dir",dir,"--capture-dir",capture,"--rng-seed","20261111","--tutorial-reward","0","--tutorial-team","0","--sweep-settle","0"}.Concat(extra).ToArray());
    private static string[] Args(OrderedMap row)=>row.List("args").Cast<string>().ToArray();
    private static void Manifest()
    {
        foreach(var(file,hash)in Map("manifest.json"))if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(golden,file)))).ToLowerInvariant()!=(string)hash!)throw new InvalidOperationException("fixture hash "+file);
        foreach(var(file,hash)in Map("provenance.json").Map("oracleSha256"))if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(baseline,file)))).ToLowerInvariant()!=(string)hash!)throw new InvalidOperationException("oracle hash "+file);
        var covered=Map("provenance.json").List("midCoverage").Select(J.Int).ToHashSet();
        if(SessionHandler.ImplementedMids.Count!=18||!SessionHandler.ImplementedMids.All(id=>covered.Contains(id)))throw new InvalidOperationException("Missing implemented mid coverage");
    }
    private static void Parsers()
    {
        foreach(var row in Rows("parsers.json"))
        {
            var body=Convert.FromHexString((string)row["body"]!);var mid=(int)row.Int("mid");
            var actual=mid switch{11=>NldServer.Proto.Messages.ParseMid11(body),12=>NldServer.Proto.Messages.ParseMid12(body),13=>NldServer.Proto.Messages.ParseMid13(body),15=>NldServer.Proto.Messages.ParseMid15(body),18=>NldServer.Proto.Messages.ParseMid18(body),_=>throw new InvalidOperationException("parser")};
            if(mid==13)actual["vehicles_raw"]=Convert.ToHexString((byte[])actual["vehicles_raw"]!).ToLowerInvariant();Same(actual,row["parsed"],"parser "+mid);
        }
    }
    private static void Startup()
    {
        foreach(var row in Rows("startup.json"))
        {
            var dir=Area("startup-"+row["name"],row.Map("initial"));using var log=new Log(Path.Combine(dir,"server.log"),new Clock(),TextWriter.Null);
            var runtime=new ServerRuntime(OptionsFor(dir,Args(row)),new Clock(),log);
            Same(runtime.State.Snapshot(),row["state"],"startup "+row["name"]);Same(runtime.Replay.LogicOrder,row["logicOrder"],"logic order");
            Bytes(File.ReadAllBytes(runtime.State.FilePath),Convert.FromBase64String((string)row["saved"]!),"startup saved "+row["name"]);
        }
    }
    private static void Patch()
    {
        var index=0;
        foreach(var row in Rows("patch.json"))
        {
            var dir=Area("patch-"+index++,row.Map("initial"));using var log=new Log(Path.Combine(dir,"server.log"),new Clock(),TextWriter.Null);
            // The oracle patcher is fed a populated state directly, independently of main's CLI mutations.
            var runtime=new ServerRuntime(OptionsFor(dir,Args(row)),new Clock(),log);
            runtime.State.Mutate(d=>{d.Clear();foreach(var(key,value)in row.Map("initial"))d[key]=PyJson.Loads(PyJson.Dumps(value));});
            var source=runtime.Replay.State.Where(f=>!J.Truth(row["missing"])||ReplayFrames.Mid(f)!=18).ToArray();
            Same(runtime.Patcher.Patch(source,300001).Select(f=>(object?)Convert.ToHexString(f).ToLowerInvariant()).ToList(),row["frames"],"patch frames "+index);
            Same(runtime.State.Snapshot(),row["state"],"patch state "+index);
        }
    }
    private static void Sessions()
    {
        foreach(var row in Rows("sessions.json"))
        {
            var dir=Area("session-"+row["name"],row.Map("initial"),row.Map("mails"));using var log=new Log(Path.Combine(dir,"server.log"),new Clock(),TextWriter.Null);
            var runtime=new ServerRuntime(OptionsFor(dir,Args(row)),new Clock(),log);using var wire=new Duplex(Convert.FromHexString((string)row["input"]!));
            new SessionHandler(runtime).RunAsync(wire,"('127.0.0.1', 1)").GetAwaiter().GetResult();var actual=wire.Output.ToArray();var expected=Convert.FromHexString((string)row["output"]!);
            File.WriteAllBytes(Path.Combine(dir,"cs-wire.bin"),actual);File.WriteAllBytes(Path.Combine(dir,"py-wire.bin"),expected);
            Bytes(actual,expected,"session "+row["name"]);Same(runtime.State.Snapshot(),row["state"],"session state "+row["name"]);
            Bytes(File.ReadAllBytes(runtime.State.FilePath),Convert.FromBase64String((string)row["saved"]!),"session saved "+row["name"]);
            Bytes(File.ReadAllBytes(Path.Combine(dir,"mails.json")),Convert.FromBase64String((string)row["mailSaved"]!),"session mail "+row["name"]);
        }
    }
    private sealed class Clock : IClock{public DateTimeOffset UtcNow=>DateTimeOffset.FromUnixTimeSeconds(1794400000);}
    private sealed class Duplex(byte[] input) : Stream
    {
        private readonly MemoryStream incoming=new(input);public MemoryStream Output {get;}=new();
        public override bool CanRead=>true;public override bool CanWrite=>true;public override bool CanSeek=>false;
        public override long Length=>incoming.Length;public override long Position{get=>incoming.Position;set=>throw new NotSupportedException();}
        public override int Read(byte[] buffer,int offset,int count)=>incoming.Read(buffer,offset,count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default)=>incoming.ReadAsync(buffer,cancellationToken);
        public override void Write(byte[] buffer,int offset,int count)=>Output.Write(buffer,offset,count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancellationToken=default)=>Output.WriteAsync(buffer,cancellationToken);
        public override void Flush()=>Output.Flush();public override Task FlushAsync(CancellationToken cancellationToken)=>Output.FlushAsync(cancellationToken);
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();
        protected override void Dispose(bool disposing){if(disposing){incoming.Dispose();Output.Dispose();}base.Dispose(disposing);}
    }
}
