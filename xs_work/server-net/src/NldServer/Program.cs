using System.Text;
using System.Net;
using System.Net.Sockets;
using NldServer.Net;
using NldServer.Sessions;

namespace NldServer;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Any(arg => arg is "--help" or "-h"))
        {
            Console.Write(Options.HelpText);
            return 0;
        }

        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine($"NldServer: {error.Message}");
            Console.Error.WriteLine("使用 --help 查看参数。");
            return 2;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        IClock clock = Environment.GetEnvironmentVariable("NLD_TEST_CLOCK_FILE") is { Length: > 0 } clockFile ? new RequestReplayClock(clockFile) : new SystemClock();
        using var log = new Log(options.LogPath,clock);
        var listener = new TcpListener(IPAddress.Loopback,options.Port);
        try
        {
            listener.Start();
            var runtime = new ServerRuntime(options,clock,log);
            log.Write($"listening on {options.Port}");
            if(!double.IsPositiveInfinity(options.Hold)) cancellation.CancelAfter(TimeSpan.FromSeconds(Math.Max(0,options.Hold)));
            await new GatewayServer(listener,runtime).RunAsync(cancellation.Token);
            return 0;
        }
        catch(SocketException error) { log.Write($"[error] port {options.Port}: {error.Message}"); return 1; }
        catch(Exception error) { log.Write($"[error] {error.GetType().Name}: {error.Message}"); return 1; }
        finally { listener.Stop(); }
    }
}
