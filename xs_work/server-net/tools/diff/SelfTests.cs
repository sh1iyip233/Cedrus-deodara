using NldServer.Proto;

namespace NldDiff;

public static class SelfTests
{
    public static void Run()
    {
        var checks=0;
        void Equal(int mid,byte[] first,byte[] second,bool expected,string name)
        {
            var equal=TimeMask.Apply(mid,first).AsSpan().SequenceEqual(TimeMask.Apply(mid,second));
            if(equal!=expected)throw new InvalidOperationException("Mask self-test: "+name);checks++;
        }
        byte[] V(int f,ulong v)=>Wire.Vi(f,v);
        byte[] L(int f,params byte[][] values)=>Wire.Ld(f,Wire.Cat(values));
        Equal(4,Wire.Cat(V(1,1),V(2,127)),Wire.Cat(V(1,1),V(2,999999)),true,"mid4 time");
        Equal(4,Wire.Cat(V(1,1),V(2,127)),Wire.Cat(V(1,2),V(2,127)),false,"mid4 client timestamp is not masked");
        Equal(18,Wire.Cat(V(3,1),L(4,V(1,100001),V(2,0))),Wire.Cat(V(3,99999),L(4,V(1,100001),V(2,0))),true,"mid18 time");
        Equal(18,L(4,V(1,100001),V(2,0)),L(4,V(1,100001),V(2,1)),false,"mid18 passed");
        Equal(15,Wire.Cat(L(2,V(1,6),V(2,1)),L(2,V(1,25),V(2,8))),Wire.Cat(L(2,V(1,6),V(2,9999)),L(2,V(1,25),V(2,8))),true,"mid15 month time");
        Equal(15,L(2,V(1,25),V(2,8)),L(2,V(1,25),V(2,9)),false,"mid15 guide is not masked");
        Equal(33,L(2,V(1,9),V(2,1),L(5,[65]),V(8,2)),L(2,V(1,9),V(2,9999),L(5,[65]),V(8,8888)),true,"mid33 times");
        Equal(33,L(2,V(1,9),L(5,[65])),L(2,V(1,9),L(5,[66])),false,"mid33 title");
        Equal(21,Wire.Cat(L(4,V(1,1)),L(5,V(1,2))),Wire.Cat(L(4,V(1,10000)),L(5,V(1,20000))),true,"mid21 packed times");
        Equal(21,Wire.Ld(4,[1]),Wire.Ld(4,[1,2]),false,"mid21 timestamp count");
        Equal(21,L(2,V(1,320001),V(6,30)),L(2,V(1,320001),V(6,31)),false,"mid21 pity");
        Equal(177,L(1,V(1,100001),V(2,1),V(3,7)),L(1,V(1,100001),V(2,9999),V(3,7)),true,"mid177 record time");
        Equal(177,L(1,V(1,100001),V(2,1),V(3,7)),L(1,V(1,100001),V(2,1),V(3,8)),false,"mid177 serial");
        Equal(177,Wire.Cat(L(1,[49,95,50,95,51]),V(2,1)),Wire.Cat(L(1,[49,95,50,95,51]),V(2,0)),false,"blind BattleResult result at mid177");
        Equal(120,Wire.Cat(L(1,[49,95,50,95,51]),V(2,1)),Wire.Cat(L(1,[49,95,50,95,52]),V(2,1)),false,"BattleResult guid");
        Equal(10,V(1,20),V(1,19),false,"ack target");
        try{TimeMask.Apply(4,[0x12,5,1]);throw new InvalidOperationException("Malformed frame accepted");}catch(InvalidDataException){checks++;}
        try{TimeMask.Apply(21,Wire.Ld(4,[128]));throw new InvalidOperationException("Truncated packed time accepted");}catch(InvalidDataException){checks++;}
        var directory=Path.Combine(AppContext.BaseDirectory,"trace-selftest-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var path=Path.Combine(directory,"trace.jsonl");var relogin=path+".relogin";
        try
        {
            var body=V(1,20);var row=System.Text.Json.JsonSerializer.Serialize(new{direction="S->C",mid=10,seq=(int?)null,body=Convert.ToHexString(body),wire=Convert.ToHexString(NldServer.Net.FrameCodec.EncodeServer(10,body))});
            File.WriteAllText(path,row);File.WriteAllText(relogin,row);
            var connections=TraceReader.Read(path);if(connections.Length!=2||connections.Any(c=>c.Packets.Length!=1))throw new InvalidOperationException("Duplicate trace connection");checks++;
        }
        finally{File.Delete(path);File.Delete(relogin);Directory.Delete(directory);}
        Console.WriteLine($"DIFF_SELF_TESTS=PASS checks={checks}; business mutations remain visible");
    }
}
