#nullable enable
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using NldServer.Json;

namespace NldServer.Net;

/// <summary>
/// 轻量级纯用户态 HTTP/1.1 请求/响应封装（基于 <see cref="TcpListener"/>，不依赖 Windows <c>HTTP.sys</c> / URLACL）。
/// </summary>
public sealed class MiniHttpRequest
{
    public string Method { get; init; } = "GET";
    public string RawTarget { get; init; } = "/";
    public string Path { get; init; } = "/";
    public Dictionary<string, string> Query { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; init; } = [];

    public string? GetHeader(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    public string? GetQuery(string name) => Query.TryGetValue(name, out var v) ? v : null;
}

public sealed class MiniHttpResponse
{
    private readonly NetworkStream _stream;
    private readonly List<(string Name, string Value)> _headers = [];
    private bool _sent;

    public MiniHttpResponse(NetworkStream stream) => _stream = stream;

    public void AddHeader(string name, string value) => _headers.Add((name, value));

    public Task SendRedirectAsync(string location, CancellationToken ct = default)
    {
        AddHeader("Location", location);
        return SendBytesAsync(302, "text/plain; charset=utf-8", [], ct);
    }

    public Task SendEmptyAsync(int statusCode, CancellationToken ct = default) =>
        SendBytesAsync(statusCode, "text/plain; charset=utf-8", [], ct);

    public Task SendJsonAsync(int statusCode, OrderedMap payload, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetBytes(PyJson.Dumps(payload));
        return SendBytesAsync(statusCode, "application/json; charset=utf-8", bytes, ct);
    }

    public async Task SendBytesAsync(int statusCode, string contentType, byte[] body, CancellationToken ct = default)
    {
        if (_sent) return;
        _sent = true;

        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(ReasonPhrase(statusCode)).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Connection: close\r\n");
        foreach (var (name, value) in _headers)
            sb.Append(name).Append(": ").Append(value).Append("\r\n");
        sb.Append("\r\n");

        var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await _stream.WriteAsync(headBytes, ct);
        if (body.Length > 0)
            await _stream.WriteAsync(body, ct);
        await _stream.FlushAsync(ct);
    }

    private static string ReasonPhrase(int code) => code switch
    {
        200 => "OK",
        204 => "No Content",
        302 => "Found",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        413 => "Payload Too Large",
        500 => "Internal Server Error",
        _ => "OK",
    };
}

public static class MiniHttpParser
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 2 * 1024 * 1024;

    public static async Task<MiniHttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var headerBuf = new MemoryStream(1024);
        var chunk = new byte[4096];
        var headerEnd = -1;
        byte[]? extra = null;
        var extraLen = 0;

        while (headerEnd < 0)
        {
            var n = await stream.ReadAsync(chunk, ct);
            if (n <= 0) return null;
            headerBuf.Write(chunk, 0, n);
            if (headerBuf.Length > MaxHeaderBytes)
                throw new InvalidOperationException("HTTP 请求头过大");

            var raw = headerBuf.GetBuffer();
            var len = (int)headerBuf.Length;
            headerEnd = IndexOfHeaderEnd(raw, len);
            if (headerEnd >= 0)
            {
                var bodyStart = headerEnd + 4;
                extraLen = len - bodyStart;
                if (extraLen > 0)
                {
                    extra = new byte[extraLen];
                    Buffer.BlockCopy(raw, bodyStart, extra, 0, extraLen);
                }
            }
        }

        var headerText = Encoding.ASCII.GetString(headerBuf.GetBuffer(), 0, headerEnd);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0) return null;

        var reqLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (reqLine.Length < 2) return null;

        var method = reqLine[0].Trim().ToUpperInvariant();
        var rawTarget = reqLine[1].Trim();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var sep = lines[i].IndexOf(':');
            if (sep <= 0) continue;
            var k = lines[i][..sep].Trim();
            var v = lines[i][(sep + 1)..].Trim();
            if (headers.TryGetValue(k, out var prev) && string.Equals(k, "Cookie", StringComparison.OrdinalIgnoreCase))
                headers[k] = prev + "; " + v;
            else
                headers[k] = v;
        }

        // 解析路径与查询串（保留路径中的 ".." 供上层目录穿越检查拒绝）
        var qIdx = rawTarget.IndexOf('?');
        var pathRaw = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        var queryRaw = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : "";
        var path = Uri.UnescapeDataString(pathRaw);
        var query = ParseQuery(queryRaw);

        // 读取请求体
        byte[] body = [];
        if (headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            body = await ReadChunkedBodyAsync(stream, extra, extraLen, ct);
        }
        else if (headers.TryGetValue("Content-Length", out var clStr) &&
                 int.TryParse(clStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentLength) &&
                 contentLength > 0)
        {
            if (contentLength > MaxBodyBytes)
                throw new InvalidOperationException("HTTP 请求体超过限制");
            body = new byte[contentLength];
            var copied = 0;
            if (extra is not null && extraLen > 0)
            {
                copied = Math.Min(extraLen, contentLength);
                Buffer.BlockCopy(extra, 0, body, 0, copied);
            }
            while (copied < contentLength)
            {
                var n = await stream.ReadAsync(body.AsMemory(copied, contentLength - copied), ct);
                if (n <= 0) break;
                copied += n;
            }
        }

        return new MiniHttpRequest
        {
            Method = method,
            RawTarget = rawTarget,
            Path = path,
            Query = query,
            Headers = headers,
            Body = body,
        };
    }

    private static async Task<byte[]> ReadChunkedBodyAsync(NetworkStream stream, byte[]? initial, int initialLen, CancellationToken ct)
    {
        var pending = new MemoryStream();
        if (initial is not null && initialLen > 0) pending.Write(initial, 0, initialLen);
        var output = new MemoryStream();
        var buf = new byte[4096];

        async Task EnsureBytesAsync(int minBytes)
        {
            while (pending.Length < minBytes)
            {
                var n = await stream.ReadAsync(buf, ct);
                if (n <= 0) throw new EndOfStreamException("chunked 请求体提前结束");
                pending.Position = pending.Length;
                pending.Write(buf, 0, n);
            }
        }

        async Task<string> ReadLineAsync()
        {
            while (true)
            {
                var arr = pending.GetBuffer();
                var len = (int)pending.Length;
                for (var i = 0; i + 1 < len; i++)
                {
                    if (arr[i] == '\r' && arr[i + 1] == '\n')
                    {
                        var line = Encoding.ASCII.GetString(arr, 0, i);
                        ConsumePending(pending, i + 2);
                        return line;
                    }
                }
                var n = await stream.ReadAsync(buf, ct);
                if (n <= 0) throw new EndOfStreamException("chunked 行读取提前结束");
                pending.Position = pending.Length;
                pending.Write(buf, 0, n);
            }
        }

        while (true)
        {
            var sizeLine = await ReadLineAsync();
            var semi = sizeLine.IndexOf(';');
            if (semi >= 0) sizeLine = sizeLine[..semi];
            var size = int.Parse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (size == 0) break;
            if (output.Length + size > MaxBodyBytes)
                throw new InvalidOperationException("chunked 请求体超过限制");
            await EnsureBytesAsync(size + 2);
            output.Write(pending.GetBuffer(), 0, size);
            ConsumePending(pending, size + 2);
        }

        return output.ToArray();
    }

    private static void ConsumePending(MemoryStream pending, int count)
    {
        var remain = (int)pending.Length - count;
        var arr = pending.GetBuffer();
        if (remain > 0) Buffer.BlockCopy(arr, count, arr, 0, remain);
        pending.SetLength(Math.Max(0, remain));
    }

    private static int IndexOfHeaderEnd(byte[] buf, int len)
    {
        for (var i = 0; i + 3 < len; i++)
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        return -1;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return dict;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq >= 0 ? pair[..eq] : pair).Replace('+', ' '));
            var val = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')) : "";
            if (key.Length > 0) dict[key] = val;
        }
        return dict;
    }
}
