using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 多账号鉴权、密码校验、HMAC <c>L_Clt_NldToken (mid=71)</c> 签发与绑定邮箱（<c>mid=157</c>）服务。
/// <para>
/// 账号元数据惰性落盘于 <c>data-dir/accounts.json</c>；仅当真实登录/建号/签发 Token/绑邮箱时写入，
/// 不会污染 G0–G4 oracle 夹具目录。
/// </para>
/// </summary>
public sealed class AccountService
{
    public const long PrimaryActorId = 17179171L;
    public const string PrimaryAccountKey = "bilibili:177181496";
    public const string TokenPrefix = "nld1.";
    private const int Pbkdf2Iterations = 10_000;

    public sealed record AccountRecord(
        long ActorId,
        string AccountKey,
        int LoginType,
        string Nickname,
        string PasswordSalt,
        string PasswordHash,
        string Mail,
        bool Banned,
        string NldToken,
        long TokenExpires,
        long CreatedAt,
        long LastLogin,
        string LastIp);

    public sealed record AuthResult(
        int LoginResult,
        AccountRecord? Account,
        string NldToken,
        long TokenExpires,
        bool IsNewAccount,
        string LogReason)
    {
        public bool Ok => LoginResult == Consts.LR_SUCCESS && Account is not null;
    }

    public sealed record BindMailResult(int OpResult, string Mail, string LogLine);
    public sealed record BindFacebookResult(int OpResult, string FacebookAccount, string LogLine);

    private readonly string _accountsPath;
    private readonly IClock _clock;
    private readonly object _gate = new();
    private AuthConfig _config;
    private readonly Dictionary<string, AccountRecord> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, AccountRecord> _byActor = new();
    private readonly Dictionary<long, string> _facebookByActor = new();
    private string _tokenSecret;
    private long _nextActorId = PrimaryActorId + 1;

    public AccountService(string dataDir, IClock clock, AuthConfig config)
    {
        _accountsPath = Path.GetFullPath(Path.Combine(dataDir, "accounts.json"));
        _clock = clock;
        _config = config;
        _tokenSecret = config.TokenSecret;
        LoadExistingIfPresent();
    }

    public AuthConfig Config { get { lock (_gate) return _config; } }

    public void UpdateConfig(AuthConfig nextConfig)
    {
        lock (_gate)
        {
            // 若新配置未显式指定 secret，沿用当前运行中的 secret，避免热重载导致在线玩家 NldToken 突然全部失效
            var effectiveSecret = nextConfig.IsLoadedFromFile && HasExplicitSecret(nextConfig.FilePath)
                ? nextConfig.TokenSecret
                : _tokenSecret;
            _tokenSecret = effectiveSecret;
            _config = nextConfig.WithTokenSecret(effectiveSecret);
        }
    }

    private static bool HasExplicitSecret(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            return PyJson.ReadFile(path) is OrderedMap m && m.Str("tokenSecret").Trim().Length > 0;
        }
        catch { return false; }
    }

    private void LoadExistingIfPresent()
    {
        if (!File.Exists(_accountsPath)) return;
        try
        {
            if (PyJson.ReadFile(_accountsPath) is not OrderedMap root) return;
            var fileSecret = root.Str("tokenSecret").Trim();
            if (fileSecret.Length > 0 && !_config.IsLoadedFromFile)
                _tokenSecret = fileSecret;
            else if (fileSecret.Length > 0 && !HasExplicitSecret(_config.FilePath))
                _tokenSecret = fileSecret;

            _nextActorId = Math.Max(PrimaryActorId + 1, root.Int("nextActorId", PrimaryActorId + 1));
            if (root.Get("accounts") is OrderedMap accs)
            {
                foreach (var (k, v) in accs)
                {
                    if (v is not OrderedMap row) continue;
                    var rec = FromMap(k, row);
                    if (rec.ActorId <= 0 || rec.AccountKey.Length == 0) continue;
                    StoreLocked(rec);
                    var fb = row.Str("facebook").Trim();
                    // 自动自愈历史因 J.Str(null) 写入的 "None" 脏值
                    if (fb.Length > 0 && !string.Equals(fb, "None", StringComparison.Ordinal))
                        _facebookByActor[rec.ActorId] = fb;
                    if (rec.ActorId >= _nextActorId) _nextActorId = rec.ActorId + 1;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException) { }
    }

    private void SaveLocked()
    {
        var accMap = new OrderedMap();
        foreach (var rec in _byActor.Values.OrderBy(a => a.ActorId))
            accMap[rec.AccountKey] = ToMapWithBindings(rec);

        var root = new OrderedMap
        {
            ["nextActorId"] = _nextActorId,
            ["tokenSecret"] = _tokenSecret,
            ["accounts"] = accMap,
        };
        StateAccess.WriteAtomic(_accountsPath, root, 1);
    }

    public AccountRecord? FindByActorId(long actorId)
    {
        lock (_gate)
            return _byActor.TryGetValue(actorId, out var rec) ? rec : null;
    }

    public IReadOnlyList<AccountRecord> ListAllAccounts()
    {
        lock (_gate)
            return _byActor.Values.OrderBy(a => a.ActorId).ToArray();
    }

    public bool IsBanned(long actorId, string? accountKey = null)
    {
        lock (_gate)
        {
            if (_config.BannedActorIds.Contains(actorId)) return true;
            if (accountKey is { Length: > 0 } && _config.BannedAccounts.Contains(accountKey)) return true;
            if (_byActor.TryGetValue(actorId, out var rec))
            {
                if (rec.Banned) return true;
                if (_config.BannedAccounts.Contains(rec.AccountKey)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 校验并签发登录认证（<c>mid=6 Clt_L_Login</c>）。
    /// 支持：BiliBili / PHXH / Mail / TapTap / PHXHPhone / Firebase / Apple / Tourist / Harmony / NldToken 免密复用。
    /// </summary>
    public AuthResult AuthenticateLogin(Messages.LoginReq req, string peerIp, long primaryActorId = PrimaryActorId, string primaryAccountKey = PrimaryAccountKey)
    {
        lock (_gate)
        {
            var nowSec = _clock.UnixSeconds;
            if (!_config.ServerOpen)
                return new(Consts.LR_SERVER_NOT_OPEN, null, "", 0, false, "server maintenance");

            // 1. 优先检测是否携带服务端签发的 NldToken（可出现在 loginKey 或各渠道 token 槽位）
            var presentedToken = ExtractNldToken(req);
            if (presentedToken is not null)
            {
                if (!TryValidateTokenLocked(presentedToken, nowSec, out var tokenAcc, out var errCode, out var reason))
                    return new(errCode, null, "", 0, false, reason);

                if (IsBannedLocked(tokenAcc!))
                    return new(Consts.LR_ACCOUNT_IS_BAN, tokenAcc, "", 0, false, $"banned account {tokenAcc!.AccountKey}");

                var (newToken, newExp) = IssueTokenLocked(tokenAcc!.ActorId, nowSec);
                var updated = tokenAcc with
                {
                    NldToken = newToken,
                    TokenExpires = newExp,
                    LastLogin = nowSec,
                    LastIp = peerIp.Length > 0 ? peerIp : tokenAcc.LastIp,
                };
                StoreLocked(updated);
                SaveLocked();
                return new(Consts.LR_SUCCESS, updated, newToken, newExp, false, $"nld_token ok actor={updated.ActorId}");
            }

            // 2. 解析渠道账号标识与密码
            var parseOutcome = ResolveChannelCredentials(req, primaryAccountKey);
            if (parseOutcome.ErrorCode != Consts.LR_SUCCESS)
                return new(parseOutcome.ErrorCode, null, "", 0, false, parseOutcome.Reason);

            var accountKey = parseOutcome.AccountKey;
            var password = parseOutcome.Password;
            var mail = parseOutcome.Mail;
            var loginType = (int)(req.LoginType == 0 ? Consts.LOGIN_BILIBILI : req.LoginType);

            if (_config.BannedAccounts.Contains(accountKey))
                return new(Consts.LR_ACCOUNT_IS_BAN, null, "", 0, false, $"banned accountKey={accountKey}");

            var isNew = false;
            if (!_byKey.TryGetValue(accountKey, out var existing))
            {
                if (!_config.AllowAutoRegister)
                {
                    var notExistRc = loginType == Consts.LOGIN_MAIL ? Consts.LR_MAIL_ACCOUNT_NOT_EXIST : Consts.LR_ACCOUNT_INVALID;
                    return new(notExistRc, null, "", 0, false, $"auto-register disabled for {accountKey}");
                }

                // 兼容首个主账号沿用已有存档 ID（默认 17179171）
                var usePrimary = string.Equals(accountKey, primaryAccountKey, StringComparison.OrdinalIgnoreCase) &&
                                 !_byActor.ContainsKey(primaryActorId);
                var actorId = usePrimary ? primaryActorId : AllocateActorIdLocked();
                if (_config.BannedActorIds.Contains(actorId))
                    return new(Consts.LR_ACCOUNT_IS_BAN, null, "", 0, false, $"banned actorId={actorId}");

                var salt = "";
                var hash = "";
                if (parseOutcome.RequiresPassword && password.Length > 0)
                {
                    salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    hash = HashPassword(password, salt);
                }
                var nick = $"nld{actorId}";
                existing = new AccountRecord(
                    ActorId: actorId,
                    AccountKey: accountKey,
                    LoginType: loginType,
                    Nickname: nick,
                    PasswordSalt: salt,
                    PasswordHash: hash,
                    Mail: mail,
                    Banned: false,
                    NldToken: "",
                    TokenExpires: 0,
                    CreatedAt: nowSec,
                    LastLogin: nowSec,
                    LastIp: peerIp);
                isNew = true;
            }
            else
            {
                if (IsBannedLocked(existing))
                    return new(Consts.LR_ACCOUNT_IS_BAN, existing, "", 0, false, $"banned actor={existing.ActorId}");

                if (parseOutcome.RequiresPassword && existing.PasswordHash.Length > 0)
                {
                    if (password.Length == 0 || !VerifyPassword(password, existing.PasswordSalt, existing.PasswordHash))
                        return new(Consts.LR_LOGIN_AUTH_ERROR, null, "", 0, false, $"password mismatch for {accountKey}");
                }
            }

            var (tok, exp) = IssueTokenLocked(existing.ActorId, nowSec);
            var saved = existing with
            {
                LoginType = loginType,
                NldToken = tok,
                TokenExpires = exp,
                LastLogin = nowSec,
                LastIp = peerIp.Length > 0 ? peerIp : existing.LastIp,
                Mail = existing.Mail.Length > 0 ? existing.Mail : mail,
            };
            StoreLocked(saved);
            SaveLocked();
            return new(Consts.LR_SUCCESS, saved, tok, exp, isNew, $"channel={loginType} key={accountKey} actor={saved.ActorId} new={isNew}");
        }
    }

    /// <summary>校验独立传入的 <c>NldToken</c>（供单测或外部验证调用）。</summary>
    public bool ValidateToken(string token, long nowSec, out AccountRecord? account, out int errorCode)
    {
        lock (_gate)
            return TryValidateTokenLocked(token, nowSec, out account, out errorCode, out _);
    }

    /// <summary>绑定邮箱与密码（<c>mid=157 Clt_G_BindMail</c>）。</summary>
    public BindMailResult BindMail(long actorId, Messages.BindMailReq req, string? fallbackAccountKey = null, string? fallbackNickname = null)
    {
        var mail = req.Mail.Trim();
        if (mail.Length == 0 || !mail.Contains('@', StringComparison.Ordinal) || mail.StartsWith('@') || mail.EndsWith('@'))
            return new(Consts.OP_ACCOUNT_BIND_PARAM_ERROR, mail, $"[auth] bind mail invalid format '{mail}'");

        lock (_gate)
        {
            var mailKey = $"mail:{mail.ToLowerInvariant()}";
            if (_byKey.TryGetValue(mailKey, out var conflict) && conflict.ActorId != actorId)
                return new(Consts.OP_ACCOUNT_BIND_MAIL_EXIST, mail, $"[auth] bind mail already exists '{mail}'");

            foreach (var other in _byActor.Values)
            {
                if (other.ActorId != actorId && string.Equals(other.Mail, mail, StringComparison.OrdinalIgnoreCase))
                    return new(Consts.OP_ACCOUNT_BIND_MAIL_EXIST, mail, $"[auth] bind mail already used by actor={other.ActorId}");
            }

            if (!_byActor.TryGetValue(actorId, out var rec))
            {
                if (actorId <= 0 || string.IsNullOrWhiteSpace(fallbackAccountKey))
                    return new(Consts.OP_ACCOUNT_DATA_ERROR, mail, $"[auth] bind mail unknown actor={actorId}");
                var now = _clock.UnixSeconds;
                rec = new AccountRecord(
                    ActorId: actorId,
                    AccountKey: fallbackAccountKey,
                    LoginType: Consts.LOGIN_BILIBILI,
                    Nickname: string.IsNullOrWhiteSpace(fallbackNickname) ? $"nld{actorId}" : fallbackNickname,
                    PasswordSalt: "",
                    PasswordHash: "",
                    Mail: "",
                    Banned: false,
                    NldToken: "",
                    TokenExpires: 0,
                    CreatedAt: now,
                    LastLogin: now,
                    LastIp: "");
            }

            var salt = rec.PasswordSalt;
            var hash = rec.PasswordHash;
            if (req.Password.Length > 0)
            {
                salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                hash = HashPassword(req.Password, salt);
            }

            var nextAccountKey = rec.AccountKey;
            if (rec.Mail.Length > 0 && !string.Equals(rec.Mail, mail, StringComparison.OrdinalIgnoreCase))
            {
                var oldMailKey = $"mail:{rec.Mail.Trim().ToLowerInvariant()}";
                _byKey.Remove(oldMailKey);
                if (string.Equals(rec.AccountKey, oldMailKey, StringComparison.OrdinalIgnoreCase))
                    nextAccountKey = mailKey;
            }
            var updated = rec with { AccountKey = nextAccountKey, Mail = mail, PasswordSalt = salt, PasswordHash = hash };
            StoreLocked(updated);
            SaveLocked();
            return new(Consts.OP_OK, mail, $"[auth] bind mail ok actor={actorId} mail={mail}");
        }
    }

    /// <summary>绑定 Facebook 账号（<c>mid=156 Clt_G_BindFacebook</c>）。</summary>
    public BindFacebookResult BindFacebook(long actorId, Messages.BindFacebookReq req, string? fallbackAccountKey = null, string? fallbackNickname = null)
    {
        var fb = req.FbAccount.Trim();
        if (fb.Length == 0 || fb.Length > 128)
            return new(Consts.OP_ACCOUNT_BIND_PARAM_ERROR, fb, $"[auth] bind facebook invalid param '{fb}'");

        lock (_gate)
        {
            foreach (var (otherId, otherFb) in _facebookByActor)
            {
                if (otherId != actorId && string.Equals(otherFb, fb, StringComparison.OrdinalIgnoreCase))
                    return new(Consts.OP_ACCOUNT_BIND_FB_EXIST, fb, $"[auth] bind facebook already used by actor={otherId}");
            }

            if (_facebookByActor.TryGetValue(actorId, out var existingFb) && existingFb.Length > 0)
                return new(Consts.OP_ACCOUNT_BIND_FB_EXIST, existingFb, $"[auth] bind facebook already bound actor={actorId}");

            if (!_byActor.ContainsKey(actorId) && actorId > 0 && !string.IsNullOrWhiteSpace(fallbackAccountKey))
            {
                var now = _clock.UnixSeconds;
                StoreLocked(new AccountRecord(
                    ActorId: actorId,
                    AccountKey: fallbackAccountKey,
                    LoginType: Consts.LOGIN_BILIBILI,
                    Nickname: string.IsNullOrWhiteSpace(fallbackNickname) ? $"nld{actorId}" : fallbackNickname,
                    PasswordSalt: "",
                    PasswordHash: "",
                    Mail: "",
                    Banned: false,
                    NldToken: "",
                    TokenExpires: 0,
                    CreatedAt: now,
                    LastLogin: now,
                    LastIp: ""));
            }

            _facebookByActor[actorId] = fb;
            if (_byActor.ContainsKey(actorId)) SaveLocked();
            return new(Consts.OP_OK, fb, $"[auth] bind facebook ok actor={actorId} fb={fb}");
        }
    }

    public string GetBoundFacebook(long actorId)
    {
        lock (_gate) return _facebookByActor.TryGetValue(actorId, out var fb) ? fb : "";
    }

    /// <summary>动态更新指定账号的封禁状态（用于测试或管理接口）。</summary>
    public bool SetBanned(long actorId, bool banned)
    {
        lock (_gate)
        {
            if (!_byActor.TryGetValue(actorId, out var rec)) return false;
            StoreLocked(rec with { Banned = banned });
            SaveLocked();
            return true;
        }
    }

    /// <summary>
    /// 封禁或解封指定账号；若为主账号且尚未在 accounts.json 建档，则自动补齐记录后落盘。
    /// </summary>
    public bool SetBannedEnsureRecord(long actorId, bool banned, string fallbackAccountKey, string fallbackNickname)
    {
        lock (_gate)
        {
            if (!_byActor.TryGetValue(actorId, out var rec))
            {
                if (actorId <= 0 || string.IsNullOrWhiteSpace(fallbackAccountKey)) return false;
                var now = _clock.UnixSeconds;
                rec = new AccountRecord(
                    ActorId: actorId,
                    AccountKey: fallbackAccountKey,
                    LoginType: Consts.LOGIN_BILIBILI,
                    Nickname: string.IsNullOrWhiteSpace(fallbackNickname) ? $"nld{actorId}" : fallbackNickname,
                    PasswordSalt: "",
                    PasswordHash: "",
                    Mail: "",
                    Banned: banned,
                    NldToken: "",
                    TokenExpires: 0,
                    CreatedAt: now,
                    LastLogin: 0,
                    LastIp: "");
            }
            else
            {
                rec = rec with { Banned = banned };
            }

            StoreLocked(rec);
            SaveLocked();
            return true;
        }
    }

    public void UpdateNicknameIfPresent(long actorId, string nickname)
    {
        lock (_gate)
        {
            if (_byActor.TryGetValue(actorId, out var rec) && !string.Equals(rec.Nickname, nickname, StringComparison.Ordinal))
            {
                StoreLocked(rec with { Nickname = nickname });
                SaveLocked();
            }
        }
    }

    private bool IsBannedLocked(AccountRecord rec) =>
        rec.Banned || _config.BannedActorIds.Contains(rec.ActorId) || _config.BannedAccounts.Contains(rec.AccountKey);

    private void StoreLocked(AccountRecord rec)
    {
        _byKey[rec.AccountKey] = rec;
        if (rec.Mail.Length > 0)
            _byKey[$"mail:{rec.Mail.Trim().ToLowerInvariant()}"] = rec;
        _byActor[rec.ActorId] = rec;
    }

    private long AllocateActorIdLocked()
    {
        while (_byActor.ContainsKey(_nextActorId) || _config.BannedActorIds.Contains(_nextActorId))
            _nextActorId++;
        return _nextActorId++;
    }

    private (string Token, long Expires) IssueTokenLocked(long actorId, long nowSec)
    {
        var expires = nowSec + _config.TokenTtlSeconds;
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var payload = $"{actorId.ToString(CultureInfo.InvariantCulture)}.{expires.ToString(CultureInfo.InvariantCulture)}.{nonce}";
        var sig = ComputeSignature(payload);
        return ($"{TokenPrefix}{payload}.{sig}", expires);
    }

    private bool TryValidateTokenLocked(string token, long nowSec, out AccountRecord? account, out int errorCode, out string reason)
    {
        account = null;
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            errorCode = Consts.LR_LOGIN_AUTH_ERROR;
            reason = "invalid token prefix";
            return false;
        }
        var rest = token[TokenPrefix.Length..];
        var parts = rest.Split('.');
        if (parts.Length != 4
            || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var actorId)
            || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var expires)
            || parts[2].Length == 0
            || parts[3].Length == 0)
        {
            errorCode = Consts.LR_LOGIN_AUTH_ERROR;
            reason = "malformed token";
            return false;
        }

        var expectedSig = ComputeSignature($"{parts[0]}.{parts[1]}.{parts[2]}");
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(parts[3].ToLowerInvariant()),
                Encoding.ASCII.GetBytes(expectedSig)))
        {
            errorCode = Consts.LR_LOGIN_AUTH_ERROR;
            reason = "token signature mismatch";
            return false;
        }

        if (nowSec >= expires)
        {
            errorCode = Consts.LR_LOGIN_AUTH_ERROR;
            reason = "token expired";
            return false;
        }

        if (!_byActor.TryGetValue(actorId, out var rec))
        {
            errorCode = Consts.LR_ACTOR_ID_ERROR;
            reason = $"token unknown actor={actorId}";
            return false;
        }

        if (!string.Equals(rec.NldToken, token, StringComparison.Ordinal) || nowSec >= rec.TokenExpires)
        {
            errorCode = Consts.LR_LOGIN_AUTH_ERROR;
            reason = "token revoked or superseded";
            return false;
        }

        account = rec;
        errorCode = Consts.LR_SUCCESS;
        reason = "ok";
        return true;
    }

    private string ComputeSignature(string payload)
    {
        var keyBytes = Encoding.UTF8.GetBytes(_tokenSecret);
        var dataBytes = Encoding.UTF8.GetBytes(payload);
        var hash = HMACSHA256.HashData(keyBytes, dataBytes);
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    private static string? ExtractNldToken(Messages.LoginReq req)
    {
        if (req.LoginKey.StartsWith(TokenPrefix, StringComparison.Ordinal))
            return req.LoginKey;
        foreach (var d in req.LoginDatas)
        {
            if (d.StartsWith(TokenPrefix, StringComparison.Ordinal))
                return d;
        }
        return null;
    }

    private sealed record ChannelParse(int ErrorCode, string AccountKey, string Password, string Mail, bool RequiresPassword, string Reason);

    private ChannelParse ResolveChannelCredentials(Messages.LoginReq req, string primaryAccountKey)
    {
        var d0 = req.LoginDatas.Length > 0 ? req.LoginDatas[0].Trim() : "";
        var d1 = req.LoginDatas.Length > 1 ? req.LoginDatas[1].Trim() : "";
        var d2 = req.LoginDatas.Length > 2 ? req.LoginDatas[2].Trim() : "";
        var d4 = req.LoginDatas.Length > 4 ? req.LoginDatas[4] : "";

        // 兼容旧客户端/测试脚本空载荷或只发 login_type=1004 无 login_datas 的情况
        if (req.LoginDatas.Length == 0 && req.IdentityKey.Length == 0 && req.LoginKey.Length == 0)
        {
            if (_config.StrictAuth)
                return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, "strictAuth: missing credentials");
            return new(Consts.LR_SUCCESS, primaryAccountKey, "", "", false, "legacy primary fallback");
        }

        switch ((int)req.LoginType)
        {
            case Consts.LOGIN_PHXH:
                if (d0.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", true, "phxh missing account");
                if (_config.StrictAuth && d1.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", true, "phxh missing password");
                return new(Consts.LR_SUCCESS, $"phxh:{d0.ToLowerInvariant()}", d1, "", true, "ok");

            case Consts.LOGIN_MAIL:
                if (d0.Length == 0 || !d0.Contains('@', StringComparison.Ordinal))
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", true, "mail invalid");
                if (_config.StrictAuth && d4.Length == 0 && d2.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", true, "mail missing password/code");
                return new(Consts.LR_SUCCESS, $"mail:{d0.ToLowerInvariant()}", d4, d0, true, "ok");

            case Consts.LOGIN_BILIBILI:
            case Consts.LOGIN_NONE:
            {
                var buid = d1.Length > 0 ? d1 : (d0.Length > 0 ? d0 : req.IdentityKey);
                if (buid.Length == 0)
                {
                    if (_config.StrictAuth)
                        return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, "bilibili missing buid");
                    return new(Consts.LR_SUCCESS, primaryAccountKey, "", "", false, "bilibili primary fallback");
                }
                if (_config.StrictAuth && d0.Length == 0 && d1.Length > 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, "bilibili missing access token");
                var key = buid.Contains(':', StringComparison.Ordinal) ? buid : $"bilibili:{buid}";
                return new(Consts.LR_SUCCESS, key, "", "", false, "ok");
            }

            case Consts.LOGIN_TAPTAP:
            {
                var id = d1.Length > 0 ? d1 : (d0.Length > 0 ? d0 : req.IdentityKey);
                if (id.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, "taptap missing id/token");
                return new(Consts.LR_SUCCESS, $"taptap:{id}", "", "", false, "ok");
            }

            case Consts.LOGIN_PHXH_PHONE:
                if (d0.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, "phone missing number");
                return new(Consts.LR_SUCCESS, $"phone:{d0}", "", "", false, "ok");

            case Consts.LOGIN_FIREBASE:
            {
                var id = d1.Length > 0 ? d1 : (d0.Length > 0 ? d0 : req.IdentityKey);
                if (id.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, "firebase missing id");
                return new(Consts.LR_SUCCESS, $"firebase:{id}", "", "", false, "ok");
            }

            case Consts.LOGIN_APPLE:
            {
                var id = d0.Length > 0 ? d0 : req.IdentityKey;
                if (id.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, "apple missing id");
                return new(Consts.LR_SUCCESS, $"apple:{id}", "", "", false, "ok");
            }

            case Consts.LOGIN_HARMONY:
            {
                var id = d2.Length > 0 ? d2 : (d0.Length > 0 ? d0 : req.IdentityKey);
                if (id.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, "harmony missing id");
                return new(Consts.LR_SUCCESS, $"harmony:{id}", "", "", false, "ok");
            }

            case Consts.LOGIN_TOURIST:
            {
                var id = req.IdentityKey.Length > 0 ? req.IdentityKey : (req.AndroidId.Length > 0 ? req.AndroidId : d0);
                if (id.Length == 0)
                    id = primaryAccountKey;
                else
                    id = $"tourist:{id}";
                return new(Consts.LR_SUCCESS, id, "", "", false, "ok");
            }

            default:
                var fallback = d0.Length > 0 ? d0 : req.IdentityKey;
                if (fallback.Length == 0)
                    return new(Consts.LR_LOGIN_PARAM_ERROR, "", "", "", false, $"unsupported loginType={req.LoginType}");
                return new(Consts.LR_SUCCESS, $"ch{req.LoginType}:{fallback}", "", "", false, "ok");
        }
    }

    private static string HashPassword(string password, string saltHex)
    {
        var salt = Convert.FromHexString(saltHex);
        var derived = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        return Convert.ToHexString(derived).ToLowerInvariant();
    }

    private static bool VerifyPassword(string password, string saltHex, string expectedHashHex)
    {
        if (saltHex.Length == 0 || expectedHashHex.Length == 0) return false;
        var actual = HashPassword(password, saltHex);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actual),
            Encoding.ASCII.GetBytes(expectedHashHex.ToLowerInvariant()));
    }

    private static AccountRecord FromMap(string key, OrderedMap row) => new(
        ActorId: row.Int("actorId"),
        AccountKey: row.Str("accountKey", key),
        LoginType: (int)row.Int("loginType", Consts.LOGIN_BILIBILI),
        Nickname: row.Str("nickname"),
        PasswordSalt: row.Str("passwordSalt"),
        PasswordHash: row.Str("passwordHash"),
        Mail: row.Str("mail"),
        Banned: J.Truth(row.Get("banned")),
        NldToken: row.Str("nldToken"),
        TokenExpires: row.Int("tokenExpires"),
        CreatedAt: row.Int("createdAt"),
        LastLogin: row.Int("lastLogin"),
        LastIp: row.Str("lastIp"));

    private static OrderedMap ToMap(AccountRecord rec) => new()
    {
        ["actorId"] = rec.ActorId,
        ["accountKey"] = rec.AccountKey,
        ["loginType"] = (long)rec.LoginType,
        ["nickname"] = rec.Nickname,
        ["passwordSalt"] = rec.PasswordSalt,
        ["passwordHash"] = rec.PasswordHash,
        ["mail"] = rec.Mail,
        ["banned"] = rec.Banned,
        ["nldToken"] = rec.NldToken,
        ["tokenExpires"] = rec.TokenExpires,
        ["createdAt"] = rec.CreatedAt,
        ["lastLogin"] = rec.LastLogin,
        ["lastIp"] = rec.LastIp,
    };

    private OrderedMap ToMapWithBindings(AccountRecord rec)
    {
        var map = ToMap(rec);
        if (_facebookByActor.TryGetValue(rec.ActorId, out var fb) && fb.Length > 0)
            map["facebook"] = fb;
        return map;
    }
}
