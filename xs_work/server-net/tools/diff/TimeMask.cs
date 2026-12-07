using NldServer.Proto;

namespace NldDiff;

public static class TimeMask
{
    public static IReadOnlyList<Wire.Field> Fields(byte[] bytes)
    {
        var fields = Wire.Walk(bytes).ToArray(); var p = 0;
        foreach (var field in fields)
        {
            if (field.Start != p || field.End > bytes.Length || field.Value is null) throw new InvalidDataException("Malformed protobuf in differential input");
            p = field.End;
        }
        if (p != bytes.Length) throw new InvalidDataException("Unconsumed protobuf bytes in differential input");
        return fields;
    }
    public static byte[] Apply(int mid, byte[] body) => mid switch
    {
        4 => Rewrite(body, f => f.Number == 2 && f.Type == 0 ? Zero(body,f) : null),
        18 => Rewrite(body, f => f.Number == 3 && f.Type == 0 ? Zero(body,f) : null),
        15 => Rewrite(body, f => f.Number == 2 && f.Type == 2 && Fields(f.Bytes).Any(s => s.Number == 1 && s.Type == 0 && s.NumberValue == 6) ?
            Nested(body,f,Rewrite(f.Bytes,s => s.Number == 2 && s.Type == 0 ? Zero(f.Bytes,s) : null)) : null),
        33 => Rewrite(body, f => f.Number == 2 && f.Type == 2 ? Nested(body,f,Rewrite(f.Bytes,s => s.Number is 2 or 8 && s.Type == 0 ? Zero(f.Bytes,s) : null)) : null),
        21 => Rewrite(body, f => f.Number is 4 or 5 && f.Type == 2 ? Nested(body,f,ZeroPacked(f.Bytes)) : null),
        // battle_mids also includes 177: BattleResult has an outer varint f2
        // and must remain byte-exact, including its result and guid.
        177 when !Fields(body).Any(f => f.Number == 2 && f.Type == 0) => Rewrite(body, f => f.Number == 1 && f.Type == 2 ? Nested(body,f,Rewrite(f.Bytes,s => s.Number == 2 && s.Type == 0 ? Zero(f.Bytes,s) : null)) : null),
        _ => body
    };
    private static byte[] Tag(byte[] bytes, Wire.Field field) => bytes[field.Start..Wire.ReadVarint(bytes,field.Start).End];
    private static byte[] ZeroPacked(byte[] bytes)
    {
        var zeros=new List<byte>();var offset=0;
        while(offset<bytes.Length){var(value,end)=Wire.ReadVarint(bytes,offset);if(value is null)throw new InvalidDataException("Truncated packed timestamp");zeros.Add(0);offset=end;}
        return zeros.ToArray();
    }
    private static byte[] Zero(byte[] bytes, Wire.Field field) => Wire.Cat(Tag(bytes,field),[0]);
    private static byte[] Nested(byte[] bytes, Wire.Field field, byte[] payload) => Wire.Cat(Tag(bytes,field),Wire.Varint((ulong)payload.Length),payload);
    private static byte[] Rewrite(byte[] body, Func<Wire.Field,byte[]?> change) => Wire.Cat(Fields(body).Select(f => change(f) ?? body[f.Start..f.End]));
}
