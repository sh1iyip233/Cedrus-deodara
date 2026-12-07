using System.Buffers.Binary;

namespace NldServer.Net;

public static class FrameCodec
{
    public const int MaxLength = 65535;
    public static byte[] Encode(byte[] payload)
    {
        if (payload.Length is <= 0 or > MaxLength) throw new ArgumentOutOfRangeException(nameof(payload));
        var frame = new byte[payload.Length + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        payload.CopyTo(frame, 4);
        return frame;
    }
    public static byte[] EncodeServer(ushort mid, byte[] body)
    {
        var payload = new byte[body.Length + 2];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, mid);
        body.CopyTo(payload, 2);
        return Encode(payload);
    }
    // null terminates the session: EOF, incomplete frame, I/O failure or invalid length.
    public static async ValueTask<byte[]?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, cancellationToken)) return null;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is 0 or > MaxLength) return null;
        var payload = new byte[(int)length];
        return await ReadExactAsync(stream, payload, cancellationToken) ? payload : null;
    }
    private static async ValueTask<bool> ReadExactAsync(Stream stream, Memory<byte> bytes, CancellationToken cancellationToken)
    {
        try
        {
            var p = 0;
            while (p < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes[p..], cancellationToken);
                if (read == 0) return false;
                p += read;
            }
            return true;
        }
        catch (IOException) { return false; }
    }
}
