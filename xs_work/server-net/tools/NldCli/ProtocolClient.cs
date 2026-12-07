using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NldServer.Json;
using NldServer.Net;

namespace NldCli;

public sealed record Frame(int Mid,byte[] Body);
public sealed class ProtocolClient(string host,int port,string captureDir,string? tracePath=null) : IAsyncDisposable
{
    private readonly TcpClient tcp=new(){NoDelay=true};
    private readonly CancellationTokenSource stop=new();
    private readonly Channel<Frame> inbox=Channel.CreateUnbounded<Frame>(new UnboundedChannelOptions{SingleReader=true,SingleWriter=true});
    private readonly object traceGate=new();
    private StreamWriter? trace;
    private NetworkStream stream=null!;
    private Rc4 cipher=null!;
    private Task reader=Task.CompletedTask;
    private uint sequence=1;
    private bool disposed;
    public async Task ConnectAsync()
    {
        if(tracePath is not null) trace=new StreamWriter(tracePath,false,new UTF8Encoding(false)){AutoFlush=true};
        await tcp.ConnectAsync(host,port); stream=tcp.GetStream();
        var s=((List<object?>)PyJson.ReadFile(Path.Combine(captureDir,"sbox_init.json"))!).Select(v=>(byte)J.Int(v)).ToArray();
        var hello=new byte[]{1,0,0,0,0,0,10,8}.Concat(new byte[8]).ToArray();
        var wire=FrameCodec.Encode(new Rc4(s).Xor(hello)); Trace("C->S",1,0,hello[6..],wire); await stream.WriteAsync(wire);
        var response=await FrameCodec.ReadAsync(stream,stop.Token)??throw new IOException("Handshake closed");
        var mid=BinaryPrimitives.ReadUInt16LittleEndian(response);
        if(mid!=2||!response.AsSpan(2).SequenceEqual(new byte[]{0x10,1}))throw new IOException($"expected handshake mid=2, got {mid}");
        Trace("S->C",mid,null,response[2..],FrameCodec.Encode(response));
        cipher=new Rc4(Rc4.Ksa([1,0,0,0,0,0,0,0])); reader=ReceiveAsync();
    }
    public async Task SendAsync(int mid,byte[]? body=null)
    {
        body??=[]; var plain=new byte[body.Length+6]; BinaryPrimitives.WriteUInt16LittleEndian(plain,(ushort)mid); BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2),sequence);
        body.CopyTo(plain,6); var wire=FrameCodec.Encode(cipher.Xor(plain)); Trace("C->S",mid,sequence++,body,wire); await stream.WriteAsync(wire,stop.Token);
    }
    private async Task ReceiveAsync()
    {
        Exception? error=null;
        try
        {
            while(await FrameCodec.ReadAsync(stream,stop.Token) is {} raw)
            { var mid=BinaryPrimitives.ReadUInt16LittleEndian(raw); var body=raw[2..]; Trace("S->C",mid,null,body,FrameCodec.Encode(raw)); await inbox.Writer.WriteAsync(new(mid,body),stop.Token); }
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
        catch(Exception caught) { error=caught; }
        finally { inbox.Writer.TryComplete(error); }
    }
    public async Task<List<Frame>> DrainAsync(int want=40,double wait=1.2,double idleWait=0.25)
    {
        var frames=new List<Frame>(); var deadline=Stopwatch.GetTimestamp()+wait*Stopwatch.Frequency;
        while(frames.Count<want)
        {
            var remain=(deadline-Stopwatch.GetTimestamp())/Stopwatch.Frequency; if(remain<=0)break;
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(remain));
            try { if(!await inbox.Reader.WaitToReadAsync(timeout.Token))break; }
            catch(OperationCanceledException) { break; }
            if(inbox.Reader.TryRead(out var frame)) { frames.Add(frame); deadline=Stopwatch.GetTimestamp()+idleWait*Stopwatch.Frequency; }
        }
        return frames;
    }
    private void Trace(string direction,int mid,uint? seq,byte[] body,byte[] wire)
    { lock(traceGate) trace?.WriteLine(JsonSerializer.Serialize(new{direction,mid,seq,body=Convert.ToHexString(body).ToLowerInvariant(),wire=Convert.ToHexString(wire).ToLowerInvariant()})); }
    public async ValueTask DisposeAsync()
    { if(disposed)return;disposed=true;stop.Cancel(); tcp.Dispose(); try { await reader; } finally { trace?.Dispose(); stop.Dispose(); } }
}
