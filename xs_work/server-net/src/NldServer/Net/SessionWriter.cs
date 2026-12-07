using NldServer.Domain;
using NldServer.Proto;

namespace NldServer.Net;

public sealed class SessionWriter(Stream stream,Log log,CancellationToken cancellationToken=default) : IDisposable
{
    private readonly MemoryStream queued=new();
    private readonly SemaphoreSlim writeGate=new(1,1);
    public void Put(int mid,byte[]? body=null)
    {
        body??=[]; queued.Write(FrameCodec.EncodeServer(checked((ushort)mid),body));
        log.Write($"  -> mid={mid} len={body.Length+2} body={Convert.ToHexString(body).ToLowerInvariant()[..Math.Min(60,body.Length*2)]}");
    }
    public async Task FlushAsync()
    {
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            if(queued.Length==0) return;
            await stream.WriteAsync(queued.GetBuffer().AsMemory(0,(int)queued.Length),cancellationToken);
            await stream.FlushAsync(cancellationToken); queued.SetLength(0);
        }
        finally { writeGate.Release(); }
    }
    public async Task SendAsync(int mid,byte[]? body=null)
    {
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            Put(mid,body);
            if(queued.Length==0) return;
            await stream.WriteAsync(queued.GetBuffer().AsMemory(0,(int)queued.Length),cancellationToken);
            await stream.FlushAsync(cancellationToken); queued.SetLength(0);
        }
        finally { writeGate.Release(); }
    }
    public async Task SendManyAsync(IEnumerable<GachaEngine.Message> frames)
    {
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            foreach(var f in frames) Put(f.Mid,f.Body);
            if(queued.Length==0) return;
            await stream.WriteAsync(queued.GetBuffer().AsMemory(0,(int)queued.Length),cancellationToken);
            await stream.FlushAsync(cancellationToken); queued.SetLength(0);
        }
        finally { writeGate.Release(); }
    }
    public async Task<bool> TrySendManyAsync(IEnumerable<GachaEngine.Message> frames,CancellationToken externalToken=default)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,externalToken);
        try
        {
            await writeGate.WaitAsync(linked.Token);
            try
            {
                foreach(var f in frames) Put(f.Mid,f.Body);
                if(queued.Length==0) return true;
                await stream.WriteAsync(queued.GetBuffer().AsMemory(0,(int)queued.Length),linked.Token);
                await stream.FlushAsync(linked.Token); queued.SetLength(0);
                return true;
            }
            finally { writeGate.Release(); }
        }
        catch(Exception)
        {
            return false;
        }
    }
    public async Task SendRawAsync(byte[] wire)
    {
        await writeGate.WaitAsync(cancellationToken);
        try { await stream.WriteAsync(wire,cancellationToken); await stream.FlushAsync(cancellationToken); }
        finally { writeGate.Release(); }
    }
    public void Dispose()
    {
        queued.Dispose();
        writeGate.Dispose();
    }
}
