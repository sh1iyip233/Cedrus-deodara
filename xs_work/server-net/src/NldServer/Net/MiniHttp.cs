#nullable enable
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using NldServer.Json;

namespace NldServer.Net;

/// <summary>
/// 轻量级纯用户态 HTTP/1.1 请求/响应封装（基于 <see cref="TcpListener"/>，不依赖 Windows <c>HTTP.sys</c> / URLACL）。
/// </summary>
public sealed class MiniHttpException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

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

    public Task SendJsonAsync(int statusCode, OrderedMap payload, CancellationToken ct = default, bool headOnly = false)
    {
        var bytes = Encoding.UTF8.GetBytes(PyJson.Dumps(payload));
        return SendBytesAsync(statusCode, "application/json; charset=utf-8", bytes, ct, headOnly);
    }

    public async Task SendBytesAsync(int statusCode, string contentType, byte[] body, CancellationToken ct = default, bool headOnly = false)
    {
        if (_sent) return;
        _sent = true;

        var headBytes = BuildHeaderBytes(statusCode, contentType, body.Length);
        await _stream.WriteAsync(headBytes, ct);
        if (!headOnly && body.Length > 0)
            await _stream.WriteAsync(body, ct);
        await _stream.FlushAsync(ct);
    }

    public async Task SendFileAsync(int statusCode, string contentType, string filePath, bool headOnly = false, CancellationToken ct = default)
    {
        if (_sent) return;
        _sent = true;

        var info = new FileInfo(filePath);
        var headBytes = BuildHeaderBytes(statusCode, contentType, info.Length);
        await _stream.WriteAsync(headBytes, ct);
        if (!headOnly && info.Length > 0)
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            await fs.CopyToAsync(_stream, 64 * 1024, ct);
        }
        await _stream.FlushAsync(ct);
    }

    private byte[] BuildHeaderBytes(int statusCode, string contentType, long contentLength)
    {
        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(ReasonPhrase(statusCode)).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(contentLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Connection: close\r\n");
        foreach (var (name, value) in _headers)
            sb.Append(name).Append(": ").Append(value).Append("\r\n");
        sb.Append("\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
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
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        _ => "OK",
    };
}

public static class MiniHttpParser
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 2 * 1024 * 1024;
    private const int MaxChunkLineBytes = 8 * 1024;
    private static readonly byte[] Continue100Bytes = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");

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
                throw new MiniHttpException(431, "HTTP 请求头过大");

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
        if (reqLine.Length < 2)
            throw new MiniHttpException(400, "无效的 HTTP 请求行");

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
        string path;
        Dictionary<string, string> query;
        try
        {
            path = Uri.UnescapeDataString(pathRaw);
            query = ParseQuery(queryRaw);
        }
        catch (UriFormatException)
        {
            throw new MiniHttpException(400, "无效的 URL 编码");
        }

        if (headers.TryGetValue("Expect", out var expectVal) &&
            expectVal.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync(Continue100Bytes, ct);
            await stream.FlushAsync(ct);
        }

        // 读取请求体
        byte[] body = [];
        if (headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            body = await ReadChunkedBodyAsync(stream, extra, extraLen, ct);
        }
        else if (headers.TryGetValue("Content-Length", out var clStr))
        {
            if (!long.TryParse(clStr.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentLengthLong) || contentLengthLong < 0)
                throw new MiniHttpException(400, "无效的 Content-Length");
            if (contentLengthLong > MaxBodyBytes)
                throw new MiniHttpException(413, "HTTP 请求体超过限制");
            var contentLength = (int)contentLengthLong;
            if (contentLength > 0)
            {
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
                    if (n <= 0)
                        throw new MiniHttpException(400, "HTTP 请求体被截断");
                    copied += n;
                }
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
                if (pending.Length > MaxChunkLineBytes)
                    throw new MiniHttpException(400, "chunked 头行过长");
                var n = await stream.ReadAsync(buf, ct);
                if (n <= 0) throw new MiniHttpException(400, "chunked 行读取提前结束");
                pending.Position = pending.Length;
                pending.Write(buf, 0, n);
            }
        }

        while (true)
        {
            var sizeLine = await ReadLineAsync();
            var semi = sizeLine.IndexOf(';');
            if (semi >= 0) sizeLine = sizeLine[..semi];
            if (!long.TryParse(sizeLine.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var sizeLong) || sizeLong < 0)
                throw new MiniHttpException(400, "无效的 chunked 块大小");
            if (sizeLong == 0)
            {
                // 消费可选 trailer 头与终止空行（若仍有剩余字节或对端发送了结尾 CRLF）
                while (pending.Length >= 2)
                {
                    var trailer = await ReadLineAsync();
                    if (trailer.Length == 0) break;
                }
                break;
            }
            if (sizeLong > MaxBodyBytes || output.Length + sizeLong > MaxBodyBytes)
                throw new MiniHttpException(413, "chunked 请求体超过限制");
            var size = (int)sizeLong;
            await EnsureBytesAsync(size + 2);
            var arr = pending.GetBuffer();
            if (arr[size] != '\r' || arr[size + 1] != '\n')
                throw new MiniHttpException(400, "chunked 块结尾缺少 CRLF");
            output.Write(arr, 0, size);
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
