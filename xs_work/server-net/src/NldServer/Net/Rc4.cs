using System.Collections.Concurrent;

namespace NldServer.Net;

public sealed class Rc4
{
    private sealed class Keystream(byte[] s)
    {
        public readonly object Gate = new();
        public readonly byte[] S = (byte[])s.Clone();
        public readonly List<byte> Buffer = [];
        public int I, J;
    }
    private static readonly ConcurrentDictionary<string, Keystream> Cache = new(StringComparer.Ordinal);
    private readonly Keystream stream;
    private readonly object cursorGate = new();
    public int Position { get; private set; }
    public int CachedLength { get { lock (stream.Gate) return stream.Buffer.Count; } }
    public static int CachedKeyCount => Cache.Count;
    public Rc4(byte[] s)
    {
        if (s.Length != 256) throw new ArgumentException("S-box must contain 256 bytes", nameof(s));
        stream = Cache.GetOrAdd(Convert.ToHexString(s), _ => new Keystream(s));
    }
    public static byte[] Ksa(byte[] key)
    {
        if (key.Length == 0) throw new ArgumentException("RC4 key cannot be empty", nameof(key));
        var s = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray(); var j = 0;
        for (var i = 0; i < 256; i++) { j = (j + s[i] + key[i % key.Length]) & 255; (s[i], s[j]) = (s[j], s[i]); }
        return s;
    }
    public byte[] Xor(ReadOnlySpan<byte> data)
    {
        lock (cursorGate)
        lock (stream.Gate)
        {
            var need = checked(Position + data.Length);
            while (stream.Buffer.Count < need)
            {
                stream.I = (stream.I + 1) & 255;
                stream.J = (stream.J + stream.S[stream.I]) & 255;
                (stream.S[stream.I], stream.S[stream.J]) = (stream.S[stream.J], stream.S[stream.I]);
                stream.Buffer.Add(stream.S[(stream.S[stream.I] + stream.S[stream.J]) & 255]);
            }
            var output = new byte[data.Length];
            for (var i = 0; i < data.Length; i++) output[i] = (byte)(data[i] ^ stream.Buffer[Position + i]);
            Position = need;
            return output;
        }
    }
}
