using System.Text.Json;
using NldServer.Json;

namespace NldDiff;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            if(args.Length==1&&args[0]=="self-test"){SelfTests.Run();return 0;}
            var options=new Dictionary<string,string>(StringComparer.Ordinal);
            for(var i=1;i<args.Length;i+=2)options.Add(args[i],args[i+1]);
            if(args[0]=="prepare")
            {
                var data=(OrderedMap)PyJson.ReadFile(options["--source"])!;data["levels"]=new OrderedMap();data["lastEnterId"]=0L;data["seeded"]=1L;data["raffleNo"]=1L;data["raffleLogs"]=new List<object?>();data["rafflePity"]=new OrderedMap();
                foreach(var id in new[]{"1110001","1110101","1110002","8","1120001","1120002","1120003","1120004"})data.Map("items")[id]=new List<object?>{10000L,0L};
                PyJson.WriteFile(options["--output"],data);return 0;
            }
            if(args[0]=="clock")
            {File.WriteAllText(options["--output"],JsonSerializer.Serialize(TraceReader.ClockPlan(TraceReader.Read(options["--trace"]),options["--state"]),new JsonSerializerOptions{WriteIndented=true}));return 0;}
            if(args[0]=="compare")
            {
                var result=Comparison.Compare(options["--pytrace"],options["--cstrace"],options["--pylog"],options["--cslog"],options["--output"]);
                var json=JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true});File.WriteAllText(Path.Combine(options["--output"],"compare.json"),json);Console.WriteLine(json);
                return JsonDocument.Parse(json).RootElement.GetProperty("status").GetString()=="PASS"?0:1;
            }
            throw new ArgumentException("Expected self-test, prepare, clock or compare");
        }
        catch(Exception error){Console.Error.WriteLine(error.ToString());return 1;}
    }
}
