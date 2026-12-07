using System.Text;
using System.Text.RegularExpressions;
using NldServer.Net;

namespace NldDiff;

public static partial class Comparison
{
    [GeneratedRegex(@"^\d{2}:\d{2}:\d{2}\.\d{3} ")]
    private static partial Regex Timestamp();
    [GeneratedRegex(@"^(\[(?:conn|close)\] \('127\.0\.0\.1', )\d+(\).*)$")]
    private static partial Regex Peer();
    [GeneratedRegex(@"^  -> mid=(\d+) len=(\d+) body=([0-9a-f]*)$")]
    private static partial Regex SendLog();
    public static object Compare(string pyTrace,string csTrace,string pyLog,string csLog,string output)
    {
        Directory.CreateDirectory(output);var failures=new List<string>();var py=TraceReader.Read(pyTrace);var cs=TraceReader.Read(csTrace);
        if(py.Length!=cs.Length)failures.Add($"Connection count differs: {py.Length}/{cs.Length}");
        var upCount=0;var downCount=0;var maskedChanges=0;
        for(var connection=0;connection<Math.Min(py.Length,cs.Length);connection++)
        {
            foreach(var direction in new[]{"C->S","S->C"})
            {
                var a=py[connection].Packets.Where(p=>p.Direction==direction).ToArray();var b=cs[connection].Packets.Where(p=>p.Direction==direction).ToArray();
                if(a.Length!=b.Length)failures.Add($"{direction} connection {connection} frame count differs: {a.Length}/{b.Length}");
                for(var index=0;index<Math.Min(a.Length,b.Length);index++)
                {
                    if(direction=="C->S")upCount++;else downCount++;
                    if(a[index].Mid!=b[index].Mid||a[index].Sequence!=b[index].Sequence){failures.Add($"{direction} connection {connection} frame {index} mid/seq differs");continue;}
                    var left=direction=="C->S"?a[index].Wire:FrameCodec.EncodeServer((ushort)a[index].Mid,TimeMask.Apply(a[index].Mid,a[index].Body));
                    var right=direction=="C->S"?b[index].Wire:FrameCodec.EncodeServer((ushort)b[index].Mid,TimeMask.Apply(b[index].Mid,b[index].Body));
                    if(!left.AsSpan().SequenceEqual(right))
                    {
                        var name=$"frame-{connection}-{direction.Replace("->","-")}-{index}";
                        File.WriteAllBytes(Path.Combine(output,name+".py.bin"),left);File.WriteAllBytes(Path.Combine(output,name+".cs.bin"),right);
                        failures.Add($"{direction} connection {connection} frame {index} mid={a[index].Mid}: masked bytes differ");
                    }
                    else if(!a[index].Wire.AsSpan().SequenceEqual(b[index].Wire))maskedChanges++;
                }
            }
        }
        var pyNormalized=NormalizeLog(pyLog,py);var csNormalized=NormalizeLog(csLog,cs);
        File.WriteAllLines(Path.Combine(output,"py.normalized.log"),pyNormalized,new UTF8Encoding(false));
        File.WriteAllLines(Path.Combine(output,"cs.normalized.log"),csNormalized,new UTF8Encoding(false));
        if(!pyNormalized.SequenceEqual(csNormalized))
        {
            var limit=Math.Min(pyNormalized.Length,csNormalized.Length);var index=Enumerable.Range(0,limit).FirstOrDefault(i=>pyNormalized[i]!=csNormalized[i],limit);
            failures.Add($"Normalized logs differ at line {index+1}: py={(index<pyNormalized.Length?pyNormalized[index]:"<EOF>")}; cs={(index<csNormalized.Length?csNormalized[index]:"<EOF>")}; lines={pyNormalized.Length}/{csNormalized.Length}");
        }
        return new{status=failures.Count==0?"PASS":"FAIL",connections=py.Length,upFrames=upCount,downFrames=downCount,allowedTimeDifferences=maskedChanges,
            logsEqual=pyNormalized.SequenceEqual(csNormalized),normalizedLogLines=pyNormalized.Length,failures};
    }
    public static string[] NormalizeLog(string path,Connection[] connections)
    {
        var down=connections.SelectMany(c=>c.Packets.Where(p=>p.Direction=="S->C")).ToArray();var cursor=0;var result=new List<string>();
        foreach(var raw in File.ReadLines(path))
        {
            if(raw.Length==0)continue;
            if(!Timestamp().IsMatch(raw))throw new InvalidDataException("Unexpected untimestamped gateway log line: "+raw);
            var line=Timestamp().Replace(raw,"");
            line=Peer().Replace(line,"$1<PEER>$2");
            if(line is "listening on 32011" or "listening on 32012")line="listening on <PORT>";
            var send=SendLog().Match(line);
            if(send.Success)
            {
                var mid=int.Parse(send.Groups[1].Value);var length=int.Parse(send.Groups[2].Value);var prefix=send.Groups[3].Value;Packet? matching=null;
                for(;cursor<down.Length;cursor++)
                {
                    var frame=down[cursor];var hex=Convert.ToHexString(frame.Body).ToLowerInvariant();
                    if(frame.Mid==mid&&frame.Body.Length+2==length&&hex[..Math.Min(60,hex.Length)]==prefix){matching=frame;cursor++;break;}
                }
                if(matching is null)throw new InvalidDataException("Outgoing log line is not backed by the full packet trace: "+line);
                var masked=TimeMask.Apply(mid,matching.Body);var maskedHex=Convert.ToHexString(masked).ToLowerInvariant();
                line=$"  -> mid={mid} len={masked.Length+2} body={maskedHex[..Math.Min(60,maskedHex.Length)]}";
            }
            result.Add(line);
        }
        return result.ToArray();
    }
}
