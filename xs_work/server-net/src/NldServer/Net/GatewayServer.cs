using System.Collections.Concurrent;
using System.Net.Sockets;
using NldServer.Sessions;

namespace NldServer.Net;

public sealed class GatewayServer(TcpListener listener,ServerRuntime runtime)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var clients=new ConcurrentDictionary<long,Task>(); long sequence=0;
        var bgTasks=new List<Task>
        {
            runtime.DayChange.RunAsync(cancellationToken),
            runtime.HotUpdate.RunWatcherAsync(cancellationToken)
        };
        var httpPort=runtime.HotUpdate.CurrentConfig.HttpPort;
        if(httpPort>0) bgTasks.Add(new HotUpdateHttpServer(runtime,httpPort).RunAsync(cancellationToken));
        if(runtime.Options.Save!=0) bgTasks.Add(RunBattlefieldClockAsync(cancellationToken));
        try
        {
            while(!cancellationToken.IsCancellationRequested)
            {
                var client=await listener.AcceptTcpClientAsync(cancellationToken); client.NoDelay=true;
                var id=Interlocked.Increment(ref sequence); var task=ServeAsync(client,cancellationToken); clients[id]=task;
                _=task.ContinueWith(_=>{clients.TryRemove(id,out var removed);},CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
            }
        }
        catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested) { }
        finally
        {
            try { await runtime.Sessions.KickAllAsync(Domain.Consts.DR_SERVER_DOWN); } catch { }
            listener.Stop();
            await Task.WhenAll(clients.Values);
            await Task.WhenAll(bgTasks);
        }
    }

    private async Task RunBattlefieldClockAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                foreach (var push in runtime.Legions.FinishExpiredBattlefields())
                {
                    var session = runtime.Sessions.FindOnlineByActor(push.TargetActorId);
                    if (session is not null) await session.Writer.TrySendManyAsync(push.Frames, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }
    private async Task ServeAsync(TcpClient client,CancellationToken cancellationToken)
    {
        using(client)
        {
            var endpoint=(System.Net.IPEndPoint?)client.Client.RemoteEndPoint; var peer=$"('{endpoint?.Address}', {endpoint?.Port})";
            try { await new SessionHandler(runtime).RunAsync(client.GetStream(),peer,cancellationToken); }
            catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested) { }
            catch(Exception error) { runtime.Log.Write($"[error] {peer} {error.GetType().Name}: {error.Message}"); }
        }
    }
}
