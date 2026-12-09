using System.Collections.Concurrent;
using System.Security.Cryptography;
using NldServer.Domain;
using NldServer.Net;
using NldServer.Proto;

namespace NldServer.Sessions;

/// <summary>
/// 在线玩家会话注册表与断线重连密钥（<c>mid=36 G_Clt_LoginKey</c>）生命周期管理器。
/// <para>
/// 负责：
/// 1) 追踪在线连接与关联 <see cref="PlayerContext"/>；
/// 2) 同一账号异地登录时通过 <c>mid=5 Gt_Clt_Disconnect(DR_CLIENT_LOGIN)</c> 强制踢掉旧连接；
/// 3) 校验并轮换 <c>Clt_G_Relogin (mid=37)</c> 的 <c>login_key</c> 与重连时间窗口；
/// 4) 为心跳超时、维护停服、封禁、强更提供单人/全服踢下线出口。
/// </para>
/// </summary>
public sealed class SessionRegistry
{
    public sealed class ActiveSession
    {
        public long SessionId { get; }
        public string Peer { get; }
        public SessionWriter Writer { get; }
        public CancellationTokenSource Cts { get; }
        public PlayerContext? Context { get; set; }
        public long ActorId => Context?.ActorId ?? 0L;
        public uint ServerId { get; set; }
        public long ConnectedAtUnix { get; }
        public long LastHeartbeatUnixRef;
        public volatile bool Kicked;

        public ActiveSession(long sessionId, string peer, SessionWriter writer, CancellationTokenSource cts, long nowUnix)
        {
            SessionId = sessionId;
            Peer = peer;
            Writer = writer;
            Cts = cts;
            ConnectedAtUnix = nowUnix;
            LastHeartbeatUnixRef = nowUnix;
        }
    }

    public sealed record LoginKeyRecord(long ActorId, string KeyStr, uint ServerId, long IssuedAtUnix, long ExpiresAtUnix, long OwnerSessionId = 0);

    public sealed record BindOutcome(
        int LoginResult,
        int DisconnectReason,
        PlayerContext? Context,
        string LoginKey,
        uint ServerId,
        string LogReason)
    {
        public bool Ok => LoginResult == Consts.LR_SUCCESS && DisconnectReason == Consts.DR_NONE && Context is not null;
    }

    private readonly ConcurrentDictionary<long, ActiveSession> _bySessionId = new();
    private readonly ConcurrentDictionary<long, ActiveSession> _byActorId = new();
    private readonly ConcurrentDictionary<long, LoginKeyRecord> _loginKeys = new();
    private readonly object _bindGate = new();
    private long _sessionSeq;

    public int OnlineCount => _byActorId.Count;

    public ActiveSession CreateSession(string peer, SessionWriter writer, CancellationTokenSource cts, long nowUnix)
    {
        var id = Interlocked.Increment(ref _sessionSeq);
        var session = new ActiveSession(id, peer, writer, cts, nowUnix);
        _bySessionId[id] = session;
        return session;
    }

    public IReadOnlyList<ActiveSession> SnapshotOnlineSessions() =>
        _byActorId.Values.Where(s => !s.Kicked && !s.Cts.IsCancellationRequested).ToArray();

    public ActiveSession? FindOnlineByActor(long actorId) =>
        _byActorId.TryGetValue(actorId, out var s) && !s.Kicked ? s : null;

    public LoginKeyRecord? GetLoginKey(long actorId) =>
        _loginKeys.TryGetValue(actorId, out var rec) ? rec : null;

    /// <summary>
    /// 登录成功后绑定在线会话，若同账号已有旧在线连接则发送 <c>DR_CLIENT_LOGIN(6)</c> 强制踢下线，
    /// 并签发新的 <c>LoginKey</c>。
    /// </summary>
    public async Task<BindOutcome> BindLoginAsync(
        ActiveSession session,
        PlayerContext ctx,
        uint serverId,
        long nowUnix,
        AuthConfig auth)
    {
        ActiveSession? previous = null;
        string keyStr;
        lock (_bindGate)
        {
            if (auth.MaxOnlinePlayers > 0 && !_byActorId.ContainsKey(ctx.ActorId) && _byActorId.Count >= auth.MaxOnlinePlayers)
                return new(Consts.LR_LOGIN_LOCK, Consts.DR_FULL, null, "", serverId, $"server full max={auth.MaxOnlinePlayers}");

            if (_byActorId.TryGetValue(ctx.ActorId, out var existing) && existing.SessionId != session.SessionId)
                previous = existing;

            keyStr = GenerateLoginKey();
            var expiresAt = nowUnix + auth.ReloginWindowSeconds;
            _loginKeys[ctx.ActorId] = new LoginKeyRecord(ctx.ActorId, keyStr, serverId, nowUnix, expiresAt, session.SessionId);

            session.Context = ctx;
            session.ServerId = serverId;
            Volatile.Write(ref session.LastHeartbeatUnixRef, nowUnix);
            _byActorId[ctx.ActorId] = session;
        }

        if (previous is not null)
            await DisconnectSessionAsync(previous, Consts.DR_CLIENT_LOGIN);

        return new(Consts.LR_SUCCESS, Consts.DR_NONE, ctx, keyStr, serverId, $"bound actor={ctx.ActorId} key={keyStr[..8]}...");
    }

    /// <summary>
    /// 校验并绑定断线重连请求（<c>mid=37 Clt_G_Relogin</c>）。
    /// 验证通过后轮换新的 <c>LoginKey</c> 并保留账号级 <see cref="PlayerContext"/>（含未结算战斗上下文）。
    /// </summary>
    public async Task<BindOutcome> ValidateAndBindReloginAsync(
        ActiveSession session,
        long actorId,
        string loginKey,
        long nowUnix,
        AuthConfig auth,
        AccountService accounts,
        Func<long, PlayerContext?> resolveContext)
    {
        if (!auth.ServerOpen)
            return new(Consts.LR_SERVER_NOT_OPEN, Consts.DR_SERVER_DOWN, null, "", 0, "server not open");

        if (actorId <= 0)
            return new(Consts.LR_ACTOR_ID_ERROR, Consts.DR_NONE, null, "", 0, $"invalid actorId={actorId}");

        if (accounts.IsBanned(actorId))
        {
            _loginKeys.TryRemove(actorId, out _);
            return new(Consts.LR_ACCOUNT_IS_BAN, Consts.DR_ACCOUNT_IS_BAN, null, "", 0, $"banned actor={actorId}");
        }

        ActiveSession? previous = null;
        string rotatedKey;
        uint serverId;
        PlayerContext? ctx;

        // 预校验 key 与在线状态（避免持 _bindGate 执行磁盘 I/O 或 StateAccess.Run）
        lock (_bindGate)
        {
            if (!_loginKeys.TryGetValue(actorId, out var preRecord))
                return new(Consts.LR_RELOGIN_KEY_INVALID, Consts.DR_NONE, null, "", 0, $"no loginKey for actor={actorId}");

            var isCurrentlyOnline = _byActorId.TryGetValue(actorId, out var curOnline) && !curOnline.Kicked;
            if (!isCurrentlyOnline && nowUnix > preRecord.ExpiresAtUnix)
            {
                _loginKeys.TryRemove(actorId, out _);
                return new(Consts.LR_RELOGIN_TIMEOUT, Consts.DR_NONE, null, "", 0, $"loginKey expired actor={actorId}");
            }

            if (loginKey.Length == 0 || !string.Equals(preRecord.KeyStr, loginKey, StringComparison.Ordinal))
                return new(Consts.LR_RELOGIN_KEY_INVALID, Consts.DR_NONE, null, "", 0, $"loginKey mismatch actor={actorId}");
        }

        ctx = resolveContext(actorId);
        if (ctx is null)
            return new(Consts.LR_ACTOR_ID_ERROR, Consts.DR_NONE, null, "", 0, $"context missing actor={actorId}");

        lock (_bindGate)
        {
            if (!_loginKeys.TryGetValue(actorId, out var record))
                return new(Consts.LR_RELOGIN_KEY_INVALID, Consts.DR_NONE, null, "", 0, $"no loginKey for actor={actorId}");

            var isCurrentlyOnline = _byActorId.TryGetValue(actorId, out var curOnline) && !curOnline.Kicked;
            if (!isCurrentlyOnline && nowUnix > record.ExpiresAtUnix)
            {
                _loginKeys.TryRemove(actorId, out _);
                return new(Consts.LR_RELOGIN_TIMEOUT, Consts.DR_NONE, null, "", 0, $"loginKey expired actor={actorId}");
            }

            if (loginKey.Length == 0 || !string.Equals(record.KeyStr, loginKey, StringComparison.Ordinal))
                return new(Consts.LR_RELOGIN_KEY_INVALID, Consts.DR_NONE, null, "", 0, $"loginKey mismatch actor={actorId}");

            if (_byActorId.TryGetValue(actorId, out var existing) && existing.SessionId != session.SessionId)
                previous = existing;

            serverId = record.ServerId;
            rotatedKey = GenerateLoginKey();
            _loginKeys[actorId] = new LoginKeyRecord(actorId, rotatedKey, serverId, nowUnix, nowUnix + auth.ReloginWindowSeconds, session.SessionId);

            session.Context = ctx;
            session.ServerId = serverId;
            Volatile.Write(ref session.LastHeartbeatUnixRef, nowUnix);
            _byActorId[ctx.ActorId] = session;
        }

        if (previous is not null)
            await DisconnectSessionAsync(previous, Consts.DR_CLIENT_LOGIN);

        return new(Consts.LR_SUCCESS, Consts.DR_NONE, ctx, rotatedKey, serverId, $"relogin ok actor={actorId} key={rotatedKey[..8]}...");
    }

    public bool Unregister(ActiveSession session, long nowUnix, AuthConfig auth, bool revokeLoginKey = false)
    {
        _bySessionId.TryRemove(session.SessionId, out _);
        if (session.ActorId <= 0) return false;

        lock (_bindGate)
        {
            var wasCurrent = _byActorId.TryGetValue(session.ActorId, out var current) && current.SessionId == session.SessionId;
            if (wasCurrent)
                _byActorId.TryRemove(session.ActorId, out _);

            if (_loginKeys.TryGetValue(session.ActorId, out var rec)
                && (rec.OwnerSessionId == 0 || rec.OwnerSessionId == session.SessionId))
            {
                if (revokeLoginKey)
                    _loginKeys.TryRemove(session.ActorId, out _);
                else
                    _loginKeys[session.ActorId] = rec with { ExpiresAtUnix = nowUnix + auth.ReloginWindowSeconds };
            }
            return wasCurrent;
        }
    }

    public async Task<bool> KickActorAsync(long actorId, int reason, bool revokeLoginKey = true)
    {
        ActiveSession? target;
        lock (_bindGate)
        {
            if (revokeLoginKey)
                _loginKeys.TryRemove(actorId, out _);
            if (!_byActorId.TryGetValue(actorId, out target))
                return false;
            _byActorId.TryRemove(actorId, out _);
        }

        await DisconnectSessionAsync(target, reason);
        return true;
    }

    public async Task<int> KickAllAsync(int reason, bool revokeLoginKey = true)
    {
        ActiveSession[] targets;
        lock (_bindGate)
        {
            targets = _bySessionId.Values.ToArray();
            _byActorId.Clear();
            if (revokeLoginKey) _loginKeys.Clear();
        }

        var kicked = 0;
        foreach (var target in targets)
        {
            if (await DisconnectSessionAsync(target, reason))
                kicked++;
        }
        return kicked;
    }

    private static async Task<bool> DisconnectSessionAsync(ActiveSession target, int reason)
    {
        if (target.Kicked) return false;
        target.Kicked = true;
        try
        {
            if (reason != Consts.DR_NONE)
                await target.Writer.TrySendManyAsync([new GachaEngine.Message(5, Messages.BuildMid5Disconnect(reason))]);
        }
        finally
        {
            try { target.Cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        return true;
    }

    private static string GenerateLoginKey() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
