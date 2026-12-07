#nullable enable
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using NldServer.Domain;
using NldServer.Sessions;

namespace NldServer.Net;

/// <summary>
/// 网页版 GM 后台鉴权与 CSRF 防护（零外部依赖）：
/// - 未配置 <c>gmPassword</c> 时默认本机免密；
/// - 配置 <c>gmPassword</c> 后使用 HMAC-SHA256 Token（支持 HttpOnly Cookie 与 Bearer Header）；
/// - 对所有写操作校验自定义头 <c>X-Nld-Gm: 1</c> 以防止跨站请求伪造。
/// </summary>
public sealed class GmAuth
{
    public const string CookieName = "nld_gm_token";
    public const string CsrfHeaderName = "X-Nld-Gm";
    private const string TokenPrefix = "nldgm1.";

    private readonly ServerRuntime _runtime;
    private readonly byte[] _runtimeSecret = RandomNumberGenerator.GetBytes(32);

    public GmAuth(ServerRuntime runtime) => _runtime = runtime;

    public bool IsPasswordRequired => !string.IsNullOrEmpty(_runtime.HotUpdate.CurrentConfig.GmPassword);

    public bool CheckCsrf(MiniHttpRequest req)
    {
        if (req.Method is "GET" or "HEAD" or "OPTIONS") return true;
        var header = req.GetHeader(CsrfHeaderName);
        return string.Equals(header, "1", StringComparison.Ordinal);
    }

    public bool TryVerifyPassword(string inputPassword)
    {
        var configured = _runtime.HotUpdate.CurrentConfig.GmPassword;
        if (string.IsNullOrEmpty(configured)) return true;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(inputPassword ?? ""));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public (string Token, long ExpiresUnix) IssueToken()
    {
        var cfg = _runtime.HotUpdate.CurrentConfig;
        var now = _runtime.Clock.UnixSeconds;
        var exp = now + cfg.GmTokenTtlSeconds;
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var payload = $"{exp.ToString(CultureInfo.InvariantCulture)}.{nonce}";
        var sig = ComputeSig(payload, cfg.GmPassword);
        return ($"{TokenPrefix}{payload}.{sig}", exp);
    }

    public bool IsAuthenticated(MiniHttpRequest req)
    {
        var cfg = _runtime.HotUpdate.CurrentConfig;
        if (string.IsNullOrEmpty(cfg.GmPassword)) return true;

        var token = ExtractToken(req);
        if (string.IsNullOrEmpty(token)) return false;
        return ValidateToken(token, cfg.GmPassword, _runtime.Clock.UnixSeconds);
    }

    public void SetAuthCookie(MiniHttpResponse res, string token, long ttlSeconds)
    {
        res.AddHeader("Set-Cookie",
            $"{CookieName}={token}; Path=/; HttpOnly; SameSite=Strict; Max-Age={Math.Max(60, ttlSeconds)}");
    }

    public void ClearAuthCookie(MiniHttpResponse res)
    {
        res.AddHeader("Set-Cookie", $"{CookieName}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0");
    }

    private string? ExtractToken(MiniHttpRequest req)
    {
        var auth = req.GetHeader("Authorization");
        if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return auth["Bearer ".Length..].Trim();

        var cookieHeader = req.GetHeader("Cookie");
        if (!string.IsNullOrEmpty(cookieHeader))
        {
            foreach (var part in cookieHeader.Split(';'))
            {
                var trimmed = part.Trim();
                if (trimmed.StartsWith(CookieName + "=", StringComparison.Ordinal))
                    return trimmed[(CookieName.Length + 1)..].Trim();
            }
        }
        return null;
    }

    private bool ValidateToken(string token, string currentPassword, long nowSec)
    {
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal)) return false;
        var parts = token[TokenPrefix.Length..].Split('.');
        if (parts.Length != 3
            || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var exp)
            || parts[1].Length == 0 || parts[2].Length == 0)
            return false;
        if (nowSec >= exp) return false;

        var expected = ComputeSig($"{parts[0]}.{parts[1]}", currentPassword);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(parts[2].ToLowerInvariant()),
            Encoding.ASCII.GetBytes(expected));
    }

    private string ComputeSig(string payload, string password)
    {
        var keyMaterial = SHA256.HashData([.. _runtimeSecret, .. Encoding.UTF8.GetBytes(password)]);
        var hash = HMACSHA256.HashData(keyMaterial, Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }
}
