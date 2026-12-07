using System.Text.Json;
using NldServer.Net;
using NldServer.Proto;

namespace NldDiff;

public sealed record Packet(string Direction,int Mid,uint? Sequence,byte[] Body,byte[] Wire);
public sealed record Connection(Packet[] Packets);
public static class TraceReader
{
    public static Connection[] Read(string path)
    {
        var paths = new List<string> { path };
        // Windows wildcard matching can include the base file for "name.*".
        // Require the literal dot suffix so each connection is compared exactly once.
        paths.AddRange(Directory.EnumerateFiles(Path.GetDirectoryName(path)!).Where(file=>Path.GetFileName(file).StartsWith(Path.GetFileName(path)+".",StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        return paths.Select(file => new Connection(File.ReadLines(file).Where(line=>line.Length>0).Select(Parse).ToArray())).ToArray();
    }
    private static Packet Parse(string line)
    {
        using var document=JsonDocument.Parse(line); var row=document.RootElement;
        var packet=new Packet(row.GetProperty("direction").GetString()!,row.GetProperty("mid").GetInt32(),row.GetProperty("seq").ValueKind==JsonValueKind.Null?null:row.GetProperty("seq").GetUInt32(),
            Convert.FromHexString(row.GetProperty("body").GetString()!),Convert.FromHexString(row.GetProperty("wire").GetString()!));
        if(packet.Direction=="S->C" && !FrameCodec.EncodeServer((ushort)packet.Mid,packet.Body).AsSpan().SequenceEqual(packet.Wire))throw new InvalidDataException("Trace body/wire disagreement");
        if(packet.Direction is not ("C->S" or "S->C"))throw new InvalidDataException("Unexpected trace direction");
        return packet;
    }
    public static object ClockPlan(Connection[] trace,string statePath)
    {
        using var state=JsonDocument.Parse(File.ReadAllText(statePath)); var records=state.RootElement.GetProperty("raffleLogs").EnumerateArray().ToArray();
        var cursor=0; var requests=new Dictionary<string,object>(StringComparer.Ordinal); var baseTime=records.Length>0?records[0].GetProperty("time").GetInt64():DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for(var connection=0;connection<trace.Length;connection++)
        {
            var packets=trace[connection].Packets;
            for(var i=0;i<packets.Length;i++)
            {
                var p=packets[i];if(p.Direction!="C->S"||p.Sequence==0)continue;
                var now=baseTime;
                if(p.Mid==22)
                {
                    var following=packets.Skip(i+1).TakeWhile(next=>next.Direction!="C->S").ToArray();
                    var ack=following.FirstOrDefault(next=>next.Mid==10&&Messages.Number(Messages.ParsePairs(next.Body),1)==22)??throw new InvalidDataException("Cannot associate draw with its acknowledgement");
                    if(Messages.Number(Messages.ParsePairs(ack.Body),2)==0)
                    {
                        var fields=Messages.ParsePairs(p.Body);var count=Messages.Number(fields,3,1);if(count==0)count=1;
                        if(count>(ulong)(records.Length-cursor))throw new InvalidDataException("Draw log timestamps do not cover successful requests");
                        now=records[cursor].GetProperty("time").GetInt64();
                        for(var j=0;j<(int)count;j++)if(records[cursor+j].GetProperty("time").GetInt64()!=now||records[cursor+j].GetProperty("gachaId").GetUInt64()!=Messages.Number(fields,1))throw new InvalidDataException("Draw log request/time association is ambiguous");
                        cursor+=(int)count;
                    }
                }
                requests.Add($"{connection}:{p.Sequence}",new{mid=p.Mid,unixSeconds=now});
            }
        }
        if(cursor!=records.Length)throw new InvalidDataException("Unmatched draw log records");
        return new{source="oracle wall-clock timestamps; only C# IClock is injected",requests};
    }
}
