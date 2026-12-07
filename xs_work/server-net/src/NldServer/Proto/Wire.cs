namespace NldServer.Proto;

public static class Wire
{
    public sealed record Field(int Number, int Type, object? Value, int Start, int End)
    {
        public ulong NumberValue => (ulong)(Value ?? 0UL);
        public byte[] Bytes => (byte[])Value!;
    }
    public static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>(10);
        do { var next = (byte)(value & 127); value >>= 7; bytes.Add(value == 0 ? next : (byte)(next | 128)); } while (value != 0);
        return bytes.ToArray();
    }
    public static (ulong? Value, int End) ReadVarint(ReadOnlySpan<byte> bytes, int offset = 0)
    {
        ulong value = 0;
        var shift = 0;
        while (offset < bytes.Length)
        {
            var next = bytes[offset++];
            if (shift > 63 || (shift == 63 && (next & 127) > 1)) throw new FormatException("Varint exceeds uint64");
            value |= (ulong)(next & 127) << shift;
            if ((next & 128) == 0) return (value, offset);
            shift += 7;
        }
        return (null, offset);
    }
    public static ulong[] Unpack(byte[] bytes)
    {
        var values = new List<ulong>();
        for (var p = 0; p < bytes.Length;)
        {
            var (value, end) = ReadVarint(bytes, p); p = end;
            if (value is null) break;
            values.Add(value.Value);
        }
        return values.ToArray();
    }
    public static IEnumerable<Field> Walk(byte[] bytes)
    {
        var p = 0;
        while (p < bytes.Length)
        {
            var start = p;
            var (key, end) = ReadVarint(bytes, p); p = end;
            if (key is null) yield break;
            var field = checked((int)(key.Value >> 3)); var type = (int)(key.Value & 7);
            if (type == 0)
            {
                var (value, stop) = ReadVarint(bytes, p); p = stop;
                yield return new(field, type, value, start, p);
            }
            else if (type == 2)
            {
                var (length, stop) = ReadVarint(bytes, p); p = stop;
                if (length is null) throw new FormatException("Truncated length");
                var limit = checked(p + (int)length.Value);
                var payload = bytes[p..Math.Min(limit, bytes.Length)]; p = limit;
                yield return new(field, type, payload, start, p);
            }
            else if (type is 1 or 5)
            {
                p += type == 1 ? 8 : 4;
                // Preserve state.walk's exact start+1 slice, including multi-byte tags.
                yield return new(field, type, bytes[(start + 1)..Math.Min(p, bytes.Length)], start, p);
            }
            else yield break;
        }
    }
    public static byte[] Vi(int field, ulong value) => Cat(Varint(checked((ulong)field << 3)), Varint(value));
    public static byte[] Ld(int field, byte[] payload) => Cat(Varint(checked(((ulong)field << 3) | 2)), Varint((ulong)payload.Length), payload);
    public static byte[] Pack(IEnumerable<ulong> values) => Cat(values.Select(Varint));
    public static byte[] Cat(params byte[][] parts) => Cat((IEnumerable<byte[]>)parts);
    public static byte[] Cat(IEnumerable<byte[]> parts)
    {
        using var stream = new MemoryStream();
        foreach (var part in parts) stream.Write(part);
        return stream.ToArray();
    }
}
