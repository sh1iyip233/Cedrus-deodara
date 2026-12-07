using System.Globalization;
using System.Text;
using NldServer.Proto;

namespace NldCli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding=new UTF8Encoding(false);
        if(args.Any(a=>a is "--help" or "-h"))
        { Console.WriteLine("NldCli --port 32011 --scenario sweep|stars|raffle|exchange|raffle_log|all_pools|guide|name|shop|sign --level 100101 [--capture-dir ../capture] [--trace PATH] [--guid-time-ms INT (tests only)]"); return 0; }
        try
        {
            var options=new Dictionary<string,string>(StringComparer.Ordinal){{"--port","32011"},{"--scenario","sweep"},{"--level","100101"},{"--capture-dir","../capture"}};
            for(var i=0;i<args.Length;i++)
            { var split=args[i].Split('=',2); var key=split[0]; if(!options.ContainsKey(key)&&key is not ("--trace" or "--guid-time-ms"))throw new ArgumentException("Unknown option: "+key); options[key]=split.Length==2?split[1]:i+1<args.Length?args[++i]:throw new ArgumentException("Missing value: "+key); }
            var scenarios=new Scenarios(int.Parse(options["--port"],CultureInfo.InvariantCulture),options["--capture-dir"],options.GetValueOrDefault("--trace"),options.TryGetValue("--guid-time-ms",out var stamp)?long.Parse(stamp,CultureInfo.InvariantCulture):null);
            await scenarios.RunAsync(options["--scenario"],long.Parse(options["--level"],CultureInfo.InvariantCulture)); return 0;
        }
        catch(Exception error) { Console.Error.WriteLine(error.ToString()); return 1; }
    }
}
