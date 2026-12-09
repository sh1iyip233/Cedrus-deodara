using System.Collections.Frozen;
using System.Security.Cryptography;
using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 多账号鉴权、Token 签发、重连窗口与封禁/维护策略（可选配置 <c>data-dir/auth.json</c>）。
/// 文件不存在时使用离线研究兼容默认值（不拦截旧客户端或测试脚本的空登录体）。
/// </summary>
public sealed class AuthConfig
{
    public const long DefaultTokenTtlSeconds = 7 * 86400;
    public const long DefaultReloginWindowSeconds = 30 * 60;
    public const int DefaultHeartbeatTimeoutSeconds = 90;

    public string FilePath { get; }
    public bool IsLoadedFromFile { get; }
    public bool StrictAuth { get; }
    public bool AllowAutoRegister { get; }
    public long TokenTtlSeconds { get; }
    public long ReloginWindowSeconds { get; }
    public int HeartbeatTimeoutSeconds { get; }
    public int MaxOnlinePlayers { get; }
    public bool ServerOpen { get; }
    public string TokenSecret { get; }
    public FrozenSet<string> BannedAccounts { get; }
    public FrozenSet<long> BannedActorIds { get; }

    private AuthConfig(
        string filePath,
        bool isLoadedFromFile,
        bool strictAuth,
        bool allowAutoRegister,
        long tokenTtlSeconds,
        long reloginWindowSeconds,
        int heartbeatTimeoutSeconds,
        int maxOnlinePlayers,
        bool serverOpen,
        string tokenSecret,
        FrozenSet<string> bannedAccounts,
        FrozenSet<long> bannedActorIds)
    {
        FilePath = filePath;
        IsLoadedFromFile = isLoadedFromFile;
        StrictAuth = strictAuth;
        AllowAutoRegister = allowAutoRegister;
        TokenTtlSeconds = tokenTtlSeconds > 0 ? tokenTtlSeconds : DefaultTokenTtlSeconds;
        ReloginWindowSeconds = reloginWindowSeconds > 0 ? reloginWindowSeconds : DefaultReloginWindowSeconds;
        HeartbeatTimeoutSeconds = Math.Max(0, heartbeatTimeoutSeconds);
        MaxOnlinePlayers = Math.Max(0, maxOnlinePlayers);
        ServerOpen = serverOpen;
        TokenSecret = tokenSecret;
        BannedAccounts = bannedAccounts;
        BannedActorIds = bannedActorIds;
    }

    public static AuthConfig CreateDefault(string filePath = "", string? fallbackSecret = null) => new(
        filePath,
        isLoadedFromFile: false,
        strictAuth: false,
        allowAutoRegister: true,
        tokenTtlSeconds: DefaultTokenTtlSeconds,
        reloginWindowSeconds: DefaultReloginWindowSeconds,
        heartbeatTimeoutSeconds: DefaultHeartbeatTimeoutSeconds,
        maxOnlinePlayers: 0,
        serverOpen: true,
        tokenSecret: fallbackSecret is { Length: > 0 } ? fallbackSecret : GenerateSecret(),
        bannedAccounts: FrozenSet<string>.Empty,
        bannedActorIds: FrozenSet<long>.Empty);

    public static AuthConfig Load(string dataDir, string? fallbackSecret = null)
    {
        var path = Path.GetFullPath(Path.Combine(dataDir, "auth.json"));
        if (!File.Exists(path)) return CreateDefault(path, fallbackSecret);

        OrderedMap? root;
        try { root = PyJson.ReadFile(path) as OrderedMap; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException)
        { return CreateDefault(path, fallbackSecret); }

        if (root is null) return CreateDefault(path, fallbackSecret);

        var strictAuth = root.ContainsKey("strictAuth") && J.Truth(root.Get("strictAuth"));
        var allowAutoRegister = !root.ContainsKey("allowAutoRegister") || J.Truth(root.Get("allowAutoRegister"));
        var ttl = root.ContainsKey("tokenTtlSeconds") ? root.Int("tokenTtlSeconds", DefaultTokenTtlSeconds) : DefaultTokenTtlSeconds;
        var reloginWin = root.ContainsKey("reloginWindowSeconds") ? root.Int("reloginWindowSeconds", DefaultReloginWindowSeconds) : DefaultReloginWindowSeconds;
        var hbTimeout = root.ContainsKey("heartbeatTimeoutSeconds") ? (int)root.Int("heartbeatTimeoutSeconds", DefaultHeartbeatTimeoutSeconds) : DefaultHeartbeatTimeoutSeconds;
        var maxOnline = root.ContainsKey("maxOnlinePlayers") ? (int)root.Int("maxOnlinePlayers", 0) : 0;
        var serverOpen = !root.ContainsKey("serverOpen") || J.Truth(root.Get("serverOpen"));
        var secret = root.Str("tokenSecret").Trim();
        if (secret.Length == 0)
            secret = fallbackSecret is { Length: > 0 } ? fallbackSecret : GenerateSecret();

        var bannedAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.Get("bannedAccounts") is List<object?> baList)
            foreach (var item in baList)
            {
                var s = J.OptStr(item).Trim();
                if (s.Length > 0) bannedAccounts.Add(s);
            }

        var bannedIds = new HashSet<long>();
        if (root.Get("bannedActorIds") is List<object?> bidList)
            foreach (var item in bidList)
            {
                var id = J.Int(item);
                if (id > 0) bannedIds.Add(id);
            }

        return new AuthConfig(
            path,
            isLoadedFromFile: true,
            strictAuth,
            allowAutoRegister,
            ttl,
            reloginWin,
            hbTimeout,
            maxOnline,
            serverOpen,
            secret,
            bannedAccounts.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            bannedIds.ToFrozenSet());
    }

    public AuthConfig WithTokenSecret(string secret) => new(
        FilePath,
        IsLoadedFromFile,
        StrictAuth,
        AllowAutoRegister,
        TokenTtlSeconds,
        ReloginWindowSeconds,
        HeartbeatTimeoutSeconds,
        MaxOnlinePlayers,
        ServerOpen,
        secret is { Length: > 0 } ? secret : TokenSecret,
        BannedAccounts,
        BannedActorIds);

    internal static string GenerateSecret() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}
