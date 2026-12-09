using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 真实游戏登录、断线重连、强踢下线、在线主动跨日推帧与热更能力自动化测试套件（L1–L5）：
/// <list type="number">
/// <item>L1 多账号通道鉴权、<c>mid=71 L_Clt_NldToken</c> 签发/复用、账号存档隔离与 <c>mid=157 Clt_G_BindMail</c>。</item>
/// <item>L2 动态 <c>mid=36 G_Clt_LoginKey</c> 轮换、<c>mid=37 Clt_G_Relogin</c> 鉴权与跨重连保留 <see cref="BattleSessionContext"/>。</item>
/// <item>L3 会话注册表与 <c>mid=5 Gt_Clt_Disconnect</c> 强踢（顶号、心跳超时、维护、封禁、非法握手）。</item>
/// <item>L4 后台 UTC+8 05:00 跨日主动全服推帧（静默空闲 TCP 连接主动收到 <c>mid=15/16/18/144/147/31/33 + mid=155</c>）。</item>
/// <item>L5 配置热重载（<c>hotupdate.json/gacha/activities/shop</c>）、在线推帧/强更踢人与纯 BCL HTTP 热更资源/管理端点。</item>
/// </list>
/// </summary>
internal static class LoginReconnectHotUpdateTests
{
    private static string serverDir = "", captureDir = "";

    public static IEnumerable<(string Name, Action Run)> Create(string[] args)
    {
        var dir = new DirectoryInfo(args.Length > 0 ? Path.GetFullPath(args[0]) : AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "NldServer.sln")))
            dir = dir.Parent ?? throw new InvalidOperationException("Missing server-net root");
        var xsWork = Path.GetFullPath(Path.Combine(dir.FullName, ".."));
        serverDir = Path.Combine(xsWork, "server");
        captureDir = Path.Combine(xsWork, "capture");
        return
        [
            ("L1 Multi-account auth, NldToken(mid=71), BindMail(mid=157) & per-account save isolation", L1_MultiAccountAuthAndNldToken),
            ("L2 Dynamic LoginKey(mid=36) rotation, Relogin(mid=37) & mid-battle reconnect context", L2_DynamicLoginKeyReloginAndBattleContext),
            ("L3 Session registry & Gt_Clt_Disconnect(mid=5): duplicate login, timeout, ban & bad handshake", L3_OnlineRegistryAndForceDisconnect),
            ("L4 Proactive online G_Clt_DayChange(mid=155) push across UTC+8 05:00 on idle TCP session", L4_ProactiveOnlineDayChangeBroadcast),
            ("L5 HotUpdate live reload pushes, force kick & local HTTP asset/admin endpoints", L5_HotUpdateLiveReloadAndHttpServer)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap? state = null, List<object?>? mails = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-lrh-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? PlayerState.Defaults(), 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        File.Copy(Path.Combine(serverDir, "shop.json"), Path.Combine(dir, "shop.json"), true);
        if (mails is not null)
            PyJson.WriteFile(Path.Combine(dir, "mails.json"), new OrderedMap { ["mails"] = mails }, 2);
        else
            TestFixtures.WriteEmptyMailbox(dir);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch (IOException) { }
    }

    private static Options BuildOptions(string dataDir, params string[] extra) => Options.Parse(new[]
    {
        "--data-dir", dataDir,
        "--capture-dir", captureDir,
        "--rng-seed", "20261127",
        "--save", "1",
        "--tutorial-reward", "1",
        "--tutorial-team", "1",
        "--sweep-settle", "1",
        "--battle-mids", ""
    }.Concat(extra).ToArray());

    private static OrderedMap BaseSeededState(int level = 30, long createdAt = 1793967095L)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["4"] = createdAt;
        state.Map("props")["8"] = (long)level;
        state.Map("items")["1"] = new List<object?> { 50000L, 0L };
        state.Map("items")["2"] = new List<object?> { 5000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["4"] = new List<object?> { 1000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        return state;
    }

    private static byte[] BuildLoginBody(uint loginType, string[] datas, string loginKey = "", string ip = "127.0.0.1", string identityKey = "", string channel = "test")
    {
        var parts = new List<byte[]>();
        if (loginType != 0) parts.Add(Wire.Vi(1, loginType));
        foreach (var d in datas) parts.Add(Wire.Ld(2, Utf8.Encode(d)));
        if (loginKey.Length > 0) parts.Add(Wire.Ld(3, Utf8.Encode(loginKey)));
        if (ip.Length > 0) parts.Add(Wire.Ld(4, Utf8.Encode(ip)));
        if (identityKey.Length > 0) parts.Add(Wire.Ld(6, Utf8.Encode(identityKey)));
        if (channel.Length > 0) parts.Add(Wire.Ld(7, Utf8.Encode(channel)));
        return Wire.Cat(parts);
    }

    private static byte[] BuildReloginBody(long actorId, string loginKey) => Wire.Cat(
        actorId != 0 ? Wire.Vi(1, unchecked((ulong)actorId)) : [],
        loginKey.Length > 0 ? Wire.Ld(2, Utf8.Encode(loginKey)) : []);

    private static byte[] BuildBindMailBody(string mail, string code, string codeToken, string password) => Wire.Cat(
        mail.Length > 0 ? Wire.Ld(1, Utf8.Encode(mail)) : [],
        code.Length > 0 ? Wire.Ld(2, Utf8.Encode(code)) : [],
        codeToken.Length > 0 ? Wire.Ld(3, Utf8.Encode(codeToken)) : [],
        password.Length > 0 ? Wire.Ld(4, Utf8.Encode(password)) : []);

    private static (long ActorId, string AccountKey, long LastLogin, Dictionary<long, string> Sprops) ParseMid11Summary(byte[] body)
    {
        var m11 = Messages.ParseMid11(body);
        var props = m11.Map("props");
        var sprops = new Dictionary<long, string>();
        foreach (var (k, v) in m11.Map("sprops"))
            if (long.TryParse(k, out var id)) sprops[id] = J.Str(v);
        return (props.Int("1"), sprops.GetValueOrDefault(0, ""), props.Int("5"), sprops);
    }

    private static (string KeyStr, uint ServerId) ParseMid36(byte[] body)
    {
        string key = "";
        uint sid = 0;
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 2) key = Utf8.DecodeReplace(f.Bytes);
            else if (f.Number == 2 && f.Type == 0) sid = unchecked((uint)f.NumberValue);
        }
        return (key, sid);
    }

    private static (string Token, long Expires) ParseMid71(byte[] body)
    {
        string token = "";
        long exp = 0;
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 2) token = Utf8.DecodeReplace(f.Bytes);
            else if (f.Number == 2 && f.Type == 0) exp = unchecked((long)f.NumberValue);
        }
        return (token, exp);
    }

    private static string ParseMid64(byte[] body)
    {
        foreach (var f in Wire.Walk(body))
            if (f.Number == 1 && f.Type == 2) return Utf8.DecodeReplace(f.Bytes);
        return "";
    }

    private static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private sealed class MutableClock(DateTimeOffset now) : IClock
    {
        private long _ticks = now.UtcTicks;
        private readonly TimeSpan _offset = now.Offset;
        public DateTimeOffset UtcNow
        {
            get => new DateTimeOffset(Interlocked.Read(ref _ticks), TimeSpan.Zero).ToOffset(_offset);
            set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
        }
        public void Advance(TimeSpan delta) =>
            Interlocked.Add(ref _ticks, delta.Ticks);
    }

    private sealed class TestTcpClient : IDisposable
    {
        private readonly TcpClient _tcp = new();
        private NetworkStream? _stream;
        private readonly Rc4 _up = new(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        private readonly byte[] _initSbox;
        private uint _seq = 1;

        public TestTcpClient(byte[] initialSbox) => _initSbox = initialSbox;

        public async Task ConnectAsync(int port)
        {
            await _tcp.ConnectAsync(IPAddress.Loopback, port);
            _stream = _tcp.GetStream();
        }

        public async Task SendHandshakeAsync(uint serverId = 1, ulong pubKey = 0)
        {
            var body = Wire.Cat(
                serverId != 0 ? Wire.Vi(1, serverId) : [],
                pubKey != 0 ? Wire.Vi(2, pubKey) : []);
            var plain = new byte[body.Length + 6];
            BinaryPrimitives.WriteUInt16LittleEndian(plain, 1);
            body.CopyTo(plain, 6);
            var cipher = new Rc4(_initSbox).Xor(plain);
            await _stream!.WriteAsync(FrameCodec.Encode(cipher));
            await _stream.FlushAsync();
        }

        public async Task SendRawFrameAsync(int mid, byte[] body, bool initialCipher = false)
        {
            var plain = new byte[body.Length + 6];
            BinaryPrimitives.WriteUInt16LittleEndian(plain, (ushort)mid);
            if (!initialCipher) BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2), _seq++);
            body.CopyTo(plain, 6);
            var cipher = (initialCipher ? new Rc4(_initSbox) : _up).Xor(plain);
            await _stream!.WriteAsync(FrameCodec.Encode(cipher));
            await _stream.FlushAsync();
        }

        public async Task<(int Mid, byte[] Body)?> ReadFrameAsync(int timeoutMs = 4000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                var raw = await FrameCodec.ReadAsync(_stream!, cts.Token);
                if (raw is null || raw.Length < 2) return null;
                return (BinaryPrimitives.ReadUInt16LittleEndian(raw), raw[2..]);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Timed out after {timeoutMs}ms waiting for server frame");
            }
            catch (IOException)
            {
                return null;
            }
        }

        public async Task<List<(int Mid, byte[] Body)>> ReadUntilMidAsync(int targetMid, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            var list = new List<(int Mid, byte[] Body)>();
            while (Environment.TickCount64 < deadline)
            {
                var remain = (int)Math.Max(100, deadline - Environment.TickCount64);
                var frame = await ReadFrameAsync(remain);
                if (frame is null) break;
                list.Add(frame.Value);
                if (frame.Value.Mid == targetMid) return list;
            }
            throw new TimeoutException($"Expected mid={targetMid}, got [{string.Join(",", list.Select(f => f.Mid))}]");
        }

        public async Task<List<(int Mid, byte[] Body)>> DrainViaPingAsync(ulong marker = 999888777UL, int timeoutMs = 5000)
        {
            await SendRawFrameAsync(3, Wire.Vi(1, marker));
            var deadline = Environment.TickCount64 + timeoutMs;
            var list = new List<(int Mid, byte[] Body)>();
            while (Environment.TickCount64 < deadline)
            {
                var remain = (int)Math.Max(100, deadline - Environment.TickCount64);
                var frame = await ReadFrameAsync(remain);
                if (frame is null) break;
                list.Add(frame.Value);
                if (frame.Value.Mid == 4 && Messages.Number(Messages.ParsePairs(frame.Value.Body), 1) == marker)
                    return list;
            }
            throw new TimeoutException($"Timed out draining ping marker={marker}");
        }

        public async Task<List<(int Mid, byte[] Body)>> ReadOpResultAsync(int expectedMsgId, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            var list = new List<(int Mid, byte[] Body)>();
            while (Environment.TickCount64 < deadline)
            {
                var remain = (int)Math.Max(100, deadline - Environment.TickCount64);
                var frame = await ReadFrameAsync(remain);
                if (frame is null) break;
                list.Add(frame.Value);
                if (frame.Value.Mid == 10 && Messages.Number(Messages.ParsePairs(frame.Value.Body), 1) == (ulong)expectedMsgId)
                    return list;
            }
            throw new TimeoutException($"Expected mid=10 msgId={expectedMsgId}, got [{string.Join(",", list.Select(f => f.Mid))}]");
        }

        public async Task<List<(int Mid, byte[] Body)>> ReadUntilCloseAsync(int timeoutMs = 4000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            var list = new List<(int Mid, byte[] Body)>();
            while (Environment.TickCount64 < deadline)
            {
                var remain = (int)Math.Max(100, deadline - Environment.TickCount64);
                var frame = await ReadFrameAsync(remain);
                if (frame is null) break;
                list.Add(frame.Value);
            }
            return list;
        }

        public void Dispose() => _tcp.Dispose();
    }

    private sealed class ServerHost : IDisposable
    {
        public ServerRuntime Runtime { get; }
        public int TcpPort { get; }
        public int HttpPort { get; }
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<Task> _tasks = [];

        public ServerHost(string dataDir, IClock clock, bool withDayChange = false, bool withHotWatcher = false, int httpPort = 0)
        {
            var log = new Log(null, clock, TextWriter.Null);
            Runtime = new ServerRuntime(BuildOptions(dataDir), clock, log);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            TcpPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            HttpPort = httpPort;

            var gw = new GatewayServer(_listener, Runtime);
            _tasks.Add(gw.RunAsync(_cts.Token));
            if (withDayChange) _tasks.Add(Runtime.DayChange.RunAsync(_cts.Token));
            if (withHotWatcher) _tasks.Add(Runtime.HotUpdate.RunWatcherAsync(_cts.Token));
            if (httpPort > 0) _tasks.Add(new HotUpdateHttpServer(Runtime, httpPort).RunAsync(_cts.Token));
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { Task.WhenAll(_tasks).Wait(1500); } catch { }
            _cts.Dispose();
        }
    }

    // =====================================================================
    // L1: 多账号鉴权 + L_Clt_NldToken(mid=71) + Clt_G_BindMail(mid=157) + 存档隔离
    // =====================================================================
    private static void L1_MultiAccountAuthAndNldToken()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T10:00:00+08:00"));
        var dir = CreateArea("l1-auth", BaseSeededState());
        try
        {
            PyJson.WriteFile(Path.Combine(dir, "auth.json"), new OrderedMap
            {
                ["strictAuth"] = true,
                ["allowAutoRegister"] = true,
                ["tokenTtlSeconds"] = 3600L,
                ["reloginWindowSeconds"] = 600L,
                ["heartbeatTimeoutSeconds"] = 0L,
                ["serverOpen"] = true
            }, 1);
            var primaryBefore = File.ReadAllBytes(Path.Combine(dir, "savestate.json"));

            using var host = new ServerHost(dir, clock);

            // 1. strictAuth 下空登录包被拒绝（mid=7 result=11）
            using (var cEmpty = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cEmpty.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cEmpty.SendHandshakeAsync().GetAwaiter().GetResult();
                var h = cEmpty.ReadFrameAsync().GetAwaiter().GetResult();
                Require(h?.Mid == 2, "expected mid=2");
                cEmpty.SendRawFrameAsync(6, []).GetAwaiter().GetResult();
                var err = cEmpty.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(err.Any(f => f.Mid == 7 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.LR_LOGIN_PARAM_ERROR),
                    $"strictAuth empty login expected mid=7(11), got [{string.Join(",", err.Select(f => f.Mid))}]");
            }

            // 2. PHXH 首登自动注册 Alpha 并签发 NldToken(mid=71)
            string alphaToken;
            long alphaId;
            using (var cA = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cA.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cA.SendHandshakeAsync(serverId: 2).GetAwaiter().GetResult();
                Require(cA.ReadFrameAsync().GetAwaiter().GetResult()?.Mid == 2, "expected mid=2");
                cA.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["acct_alpha", "pass123"])).GetAwaiter().GetResult();
                var frames = cA.ReadUntilMidAsync(10).GetAwaiter().GetResult();
                // 登录完成末尾或之后还有完整登录帧：等待直到收到 mid=36（或 mid=15）
                if (!frames.Any(f => f.Mid == 36))
                    frames.AddRange(cA.ReadUntilMidAsync(36).GetAwaiter().GetResult());

                var m71 = frames.FirstOrDefault(f => f.Mid == 71);
                Require(m71.Body is { Length: > 0 }, "expected mid=71 L_Clt_NldToken on login");
                var (tok, exp) = ParseMid71(m71.Body);
                Require(tok.StartsWith(AccountService.TokenPrefix, StringComparison.Ordinal) && exp == clock.UtcNow.ToUnixTimeSeconds() + 3600,
                    $"invalid NldToken payload tok={tok} exp={exp}");
                alphaToken = tok;

                var m11 = ParseMid11Summary(frames.First(f => f.Mid == 11).Body);
                alphaId = m11.ActorId;
                Require(alphaId > AccountService.PrimaryActorId && m11.AccountKey == "phxh:acct_alpha",
                    $"unexpected alpha identity id={alphaId} key={m11.AccountKey}");
                var m15Logic = Messages.ParseMid15(frames.First(f => f.Mid == 15).Body).Map("logic");
                Require(m15Logic.Int("31") == HotUpdateConfig.DefaultFixVersion, "expected logic[31]=fixVersion");

                // mid=157 绑定邮箱 alpha@example.com
                cA.SendRawFrameAsync(157, BuildBindMailBody("alpha@example.com", "8888", "", "pass123")).GetAwaiter().GetResult();
                var bindFrames = cA.ReadUntilMidAsync(10).GetAwaiter().GetResult();
                var op157 = Messages.ParsePairs(bindFrames.Last(f => f.Mid == 10).Body);
                Require(Messages.Number(op157, 1) == 157 && Messages.Number(op157, 2) == 0, "BindMail alpha@example.com failed");
                Require(bindFrames.Any(f => f.Mid == 11), "BindMail must push mid=11 sprops delta");
            }

            // 3. 错误密码登录 Alpha -> LR_LOGIN_AUTH_ERROR(10)
            using (var cWrong = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cWrong.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cWrong.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cWrong.ReadFrameAsync().GetAwaiter().GetResult();
                cWrong.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["acct_alpha", "wrong_pass"])).GetAwaiter().GetResult();
                var err = cWrong.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(err.Any(f => f.Mid == 7 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.LR_LOGIN_AUTH_ERROR),
                    "wrong password must return mid=7(10)");
            }

            // 4. 持 NldToken 免密登录 Alpha + 篡改 Token 被拒
            using (var cTok = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cTok.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cTok.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cTok.ReadFrameAsync().GetAwaiter().GetResult();
                cTok.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["acct_alpha"], loginKey: alphaToken)).GetAwaiter().GetResult();
                var frames = cTok.ReadUntilMidAsync(11).GetAwaiter().GetResult();
                var m11 = ParseMid11Summary(frames.First(f => f.Mid == 11).Body);
                Require(m11.ActorId == alphaId, $"NldToken login expected actor={alphaId}, got {m11.ActorId}");
            }
            using (var cBadTok = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cBadTok.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cBadTok.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cBadTok.ReadFrameAsync().GetAwaiter().GetResult();
                cBadTok.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["acct_alpha"], loginKey: alphaToken + "x")).GetAwaiter().GetResult();
                var err = cBadTok.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(err.Any(f => f.Mid == 7 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.LR_LOGIN_AUTH_ERROR),
                    "tampered NldToken must fail with mid=7(10)");
            }

            // 5. Mail 渠道注册 Beta 并校验双账号存档完全隔离，且绑定已占用邮箱返回 20
            long betaId;
            using (var cB = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cB.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cB.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cB.ReadFrameAsync().GetAwaiter().GetResult();
                cB.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_MAIL, ["beta@example.com", "", "", "", "pwd456"])).GetAwaiter().GetResult();
                var frames = cB.DrainViaPingAsync(101UL).GetAwaiter().GetResult();
                betaId = ParseMid11Summary(frames.First(f => f.Mid == 11).Body).ActorId;
                Require(betaId != alphaId && betaId > alphaId, $"beta actorId={betaId} must differ from alpha={alphaId}");

                // 尝试抢绑 alpha@example.com -> OP_ACCOUNT_BIND_MAIL_EXIST(530000)
                cB.SendRawFrameAsync(157, BuildBindMailBody("alpha@example.com", "1", "", "")).GetAwaiter().GetResult();
                var bindConflict = cB.ReadOpResultAsync(157).GetAwaiter().GetResult();
                Require(Messages.Number(Messages.ParsePairs(bindConflict.Last(f => f.Mid == 10).Body), 2) == Consts.OP_ACCOUNT_BIND_MAIL_EXIST,
                    "binding already owned mail must return OP_ACCOUNT_BIND_MAIL_EXIST (530000)");
            }

            Require(File.Exists(Path.Combine(dir, "accounts", alphaId.ToString(), "savestate.json")), "alpha savestate missing");
            Require(File.Exists(Path.Combine(dir, "accounts", betaId.ToString(), "savestate.json")), "beta savestate missing");
            Require(File.ReadAllBytes(Path.Combine(dir, "savestate.json")).AsSpan().SequenceEqual(primaryBefore),
                "multi-account login must keep primary savestate.json isolated");

            // 6. 用已绑定邮箱 Mail 登录 Alpha 映射回同一个 alphaId；封禁后拒绝登录并返回 mid=7(17)+mid=5(9)
            using (var cMailAlpha = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cMailAlpha.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cMailAlpha.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cMailAlpha.ReadFrameAsync().GetAwaiter().GetResult();
                cMailAlpha.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_MAIL, ["alpha@example.com", "", "", "", "pass123"])).GetAwaiter().GetResult();
                var frames = cMailAlpha.DrainViaPingAsync(102UL).GetAwaiter().GetResult();
                Require(ParseMid11Summary(frames.First(f => f.Mid == 11).Body).ActorId == alphaId,
                    "mail alias login must resolve to original alphaId");
            }

            host.Runtime.Accounts.SetBanned(betaId, true);
            using (var cBanned = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cBanned.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cBanned.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cBanned.ReadFrameAsync().GetAwaiter().GetResult();
                cBanned.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_MAIL, ["beta@example.com", "", "", "", "pwd456"])).GetAwaiter().GetResult();
                var err = cBanned.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(err.Any(f => f.Mid == 7 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.LR_ACCOUNT_IS_BAN)
                    && err.Any(f => f.Mid == 5 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.DR_ACCOUNT_IS_BAN),
                    "banned account must emit mid=7(17) and mid=5(9)");
            }
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // L2: 动态 LoginKey 轮换 + mid=37 真重连 + 跨重连保留战斗上下文
    // =====================================================================
    private static void L2_DynamicLoginKeyReloginAndBattleContext()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T14:00:00+08:00"));
        var dir = CreateArea("l2-relogin", BaseSeededState(level: 30));
        try
        {
            PyJson.WriteFile(Path.Combine(dir, "auth.json"), new OrderedMap
            {
                ["strictAuth"] = true,
                ["allowAutoRegister"] = true,
                ["reloginWindowSeconds"] = 120L,
                ["heartbeatTimeoutSeconds"] = 0L
            }, 1);

            using var host = new ServerHost(dir, clock);
            long actorId;
            string key1;

            // 1. 首次登录 + 进关 100001 + 上报战斗帧与成功任务 -> 直接断连不结算
            using (var c1 = new TestTcpClient(host.Runtime.InitialSbox))
            {
                c1.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                c1.SendHandshakeAsync(serverId: 7).GetAwaiter().GetResult();
                _ = c1.ReadFrameAsync().GetAwaiter().GetResult();
                c1.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_BILIBILI, ["bili_u1", "tok1"])).GetAwaiter().GetResult();
                var frames = c1.DrainViaPingAsync(201UL).GetAwaiter().GetResult();
                actorId = ParseMid11Summary(frames.First(f => f.Mid == 11).Body).ActorId;
                var (k, sid) = ParseMid36(frames.Last(f => f.Mid == 36).Body);
                key1 = k;
                Require(key1.Length == 32 && key1 != "f8b7e91c4a3d20b6e1f2c3d4a5b6c7d8" && sid == 7,
                    $"expected dynamic 32-hex loginKey & serverId=7, got key={key1} sid={sid}");

                // Enter 100001（variant=3 发两条 mid=10: 先 27 再 19，必须等 msgId==19）
                c1.SendRawFrameAsync(19, Wire.Cat(Wire.Vi(1, 100001), Wire.Vi(2, 0), Wire.Vi(3, 2))).GetAwaiter().GetResult();
                _ = c1.ReadOpResultAsync(19).GetAwaiter().GetResult();

                // mid=151 + mid=154(10100 success task)
                var unitBytes = Wire.Ld(1, Wire.Cat(Wire.Vi(1, 100001), Wire.Vi(3, 100), Wire.Vi(5, 500), Wire.Vi(7, 100001)));
                c1.SendRawFrameAsync(151, unitBytes).GetAwaiter().GetResult();
                _ = c1.ReadOpResultAsync(151).GetAwaiter().GetResult();
                c1.SendRawFrameAsync(154, Wire.Vi(1, 10100)).GetAwaiter().GetResult();
                _ = c1.ReadOpResultAsync(154).GetAwaiter().GetResult();
            }

            // 2. mid=37 重连：携带正确 (actorId, key1) -> 收到 mid=148 + 轮换 key2 + mid=9(0)，且保留 BattleSessionContext
            string key2;
            using (var c2 = new TestTcpClient(host.Runtime.InitialSbox))
            {
                c2.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                c2.SendHandshakeAsync(serverId: 7).GetAwaiter().GetResult();
                _ = c2.ReadFrameAsync().GetAwaiter().GetResult();
                c2.SendRawFrameAsync(37, BuildReloginBody(actorId, key1)).GetAwaiter().GetResult();
                var frames = c2.DrainViaPingAsync(202UL).GetAwaiter().GetResult();
                Require(frames.Any(f => f.Mid == 148), "relogin must emit mid=148");
                Require(Messages.Number(Messages.ParsePairs(frames.Last(f => f.Mid == 9).Body), 1) == Consts.LR_SUCCESS,
                    "relogin expected mid=9(0)");
                var (k2, _) = ParseMid36(frames.First(f => f.Mid == 36).Body);
                key2 = k2;
                Require(key2.Length == 32 && key2 != key1, "relogin must rotate to fresh loginKey");

                var ctx = host.Runtime.FindContextByActorId(actorId)!;
                Require(ctx.Battle.ActiveLevelId == 100001 && ctx.Battle.PostFightFrames == 1 && ctx.Battle.SawSuccessTask,
                    "BattleSessionContext must survive TCP disconnect across mid=37 relogin");

                // 在重连后的新会话内直接结算 ExitLevel(100001)
                var exitBody = Wire.Cat(
                    Wire.Vi(1, 1),
                    Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])),
                    Wire.Vi(3, 3),
                    Wire.Ld(4, Utf8.Encode($"{actorId}_100001_1")));
                c2.SendRawFrameAsync(20, exitBody).GetAwaiter().GetResult();
                var exitFrames = c2.ReadUntilMidAsync(18).GetAwaiter().GetResult();
                Require(exitFrames.Any(f => f.Mid == 23) && exitFrames.Any(f => f.Mid == 18),
                    "post-relogin ExitLevel must settle rewards and level state");
            }

            // 3. 复用已失效旧 key1 或错误 actorId 被 mid=9 拒绝
            using (var cOld = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cOld.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cOld.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cOld.ReadFrameAsync().GetAwaiter().GetResult();
                cOld.SendRawFrameAsync(37, BuildReloginBody(actorId, key1)).GetAwaiter().GetResult();
                var err = cOld.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(err.Any(f => f.Mid == 9 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.LR_RELOGIN_KEY_INVALID),
                    "old rotated loginKey must fail with mid=9(13)");
            }

            // 4. 超过重连窗口 (120s) 后携带 key2 也被拒 (mid=9 result=12)
            clock.Advance(TimeSpan.FromSeconds(180));
            using (var cExp = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cExp.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cExp.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cExp.ReadFrameAsync().GetAwaiter().GetResult();
                cExp.SendRawFrameAsync(37, BuildReloginBody(actorId, key2)).GetAwaiter().GetResult();
                var err = cExp.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(err.Any(f => f.Mid == 9 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.LR_RELOGIN_TIMEOUT),
                    "expired relogin window must fail with mid=9(12)");
            }
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // L3: 在线会话注册表与强制踢下线 Gt_Clt_Disconnect(mid=5)
    // =====================================================================
    private static void L3_OnlineRegistryAndForceDisconnect()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T16:00:00+08:00"));
        var dir = CreateArea("l3-kick", BaseSeededState());
        try
        {
            PyJson.WriteFile(Path.Combine(dir, "auth.json"), new OrderedMap
            {
                ["strictAuth"] = true,
                ["allowAutoRegister"] = true,
                ["reloginWindowSeconds"] = 600L,
                ["heartbeatTimeoutSeconds"] = 1L
            }, 1);

            using var host = new ServerHost(dir, clock);

            // 1. 首帧不是 mid=1 握手 -> 立即推 mid=5(14 DR_MSG_INVALID_HANDSHAKE)
            using (var badHello = new TestTcpClient(host.Runtime.InitialSbox))
            {
                badHello.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                badHello.SendRawFrameAsync(3, Wire.Vi(1, 999), initialCipher: true).GetAwaiter().GetResult();
                var frames = badHello.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(frames.Any(f => f.Mid == 5 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.DR_MSG_INVALID_HANDSHAKE),
                    "non-handshake first frame must emit mid=5(14)");
            }

            // 2. 同账号异地顶号：c1 在线时 c2 登录同一账号 -> c1 立即收到 mid=5(6 DR_CLIENT_LOGIN) 并被断开
            long actorId;
            using (var c1 = new TestTcpClient(host.Runtime.InitialSbox))
            {
                c1.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                c1.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = c1.ReadFrameAsync().GetAwaiter().GetResult();
                c1.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["kick_user", "pw1"])).GetAwaiter().GetResult();
                var f1 = c1.ReadUntilMidAsync(36).GetAwaiter().GetResult();
                actorId = ParseMid11Summary(f1.First(f => f.Mid == 11).Body).ActorId;
                Require(host.Runtime.Sessions.OnlineCount == 1, "expected OnlineCount=1 after c1 login");

                using var c2 = new TestTcpClient(host.Runtime.InitialSbox);
                c2.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                c2.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = c2.ReadFrameAsync().GetAwaiter().GetResult();
                c2.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["kick_user", "pw1"])).GetAwaiter().GetResult();
                var f2 = c2.ReadUntilMidAsync(36).GetAwaiter().GetResult();
                var (keyAfterKick, _) = ParseMid36(f2.First(f => f.Mid == 36).Body);

                var kickedFrames = c1.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(kickedFrames.Any(f => f.Mid == 5 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.DR_CLIENT_LOGIN),
                    $"duplicate login must kick c1 with mid=5(6), got [{string.Join(",", kickedFrames.Select(f => f.Mid))}]");
                Require(host.Runtime.Sessions.OnlineCount == 1, "OnlineCount must remain 1 after kick");

                // 3. 心跳超时看门狗：c2 不发心跳且时钟推进 2s (>=1s) -> c2 收到 mid=5(2 DR_HT_TIMEOUT) 并保留 loginKey
                clock.Advance(TimeSpan.FromSeconds(2));
                var timeoutFrames = c2.ReadUntilCloseAsync(timeoutMs: 4000).GetAwaiter().GetResult();
                Require(timeoutFrames.Any(f => f.Mid == 5 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.DR_HT_TIMEOUT),
                    $"idle session must be kicked with mid=5(2), got [{string.Join(",", timeoutFrames.Select(f => f.Mid))}]");
                Require(host.Runtime.Sessions.GetLoginKey(actorId)?.KeyStr == keyAfterKick,
                    "heartbeat timeout must preserve loginKey for subsequent mid=37 relogin");

                // 4. 先重连再用管理员接口 KickActorAsync(DR_ACCOUNT_IS_BAN) -> mid=5(9) 并撤销 loginKey
                using var c3 = new TestTcpClient(host.Runtime.InitialSbox);
                c3.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                c3.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = c3.ReadFrameAsync().GetAwaiter().GetResult();
                c3.SendRawFrameAsync(37, BuildReloginBody(actorId, keyAfterKick)).GetAwaiter().GetResult();
                var f3 = c3.ReadUntilMidAsync(9).GetAwaiter().GetResult();
                var (key3, _) = ParseMid36(f3.First(f => f.Mid == 36).Body);

                var kicked = host.Runtime.Sessions.KickActorAsync(actorId, Consts.DR_ACCOUNT_IS_BAN, revokeLoginKey: true).GetAwaiter().GetResult();
                Require(kicked, "KickActorAsync must return true for online actor");
                var adminKick = c3.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(adminKick.Any(f => f.Mid == 5 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.DR_ACCOUNT_IS_BAN),
                    "KickActorAsync must push mid=5(9)");

                // 撤销后的 key3 无法重连
                using var c4 = new TestTcpClient(host.Runtime.InitialSbox);
                c4.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                c4.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = c4.ReadFrameAsync().GetAwaiter().GetResult();
                c4.SendRawFrameAsync(37, BuildReloginBody(actorId, key3)).GetAwaiter().GetResult();
                var err = c4.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(err.Any(f => f.Mid == 9 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.LR_RELOGIN_KEY_INVALID),
                    "revoked loginKey after kick must be rejected");
            }
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // L4: 后台 05:00 主动全服跨日推送 G_Clt_DayChange (mid=155)
    // =====================================================================
    private static void L4_ProactiveOnlineDayChangeBroadcast()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T04:59:58+08:00"));
        var dir = CreateArea("l4-daychange", BaseSeededState(level: 20, createdAt: 1793967095L));
        try
        {
            PyJson.WriteFile(Path.Combine(dir, "auth.json"), new OrderedMap
            {
                ["strictAuth"] = false,
                ["heartbeatTimeoutSeconds"] = 0L
            }, 1);

            using var host = new ServerHost(dir, clock, withDayChange: true);
            using var client = new TestTcpClient(host.Runtime.InitialSbox);
            client.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
            client.SendHandshakeAsync().GetAwaiter().GetResult();
            _ = client.ReadFrameAsync().GetAwaiter().GetResult();
            client.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["daychange_user", "pw1"])).GetAwaiter().GetResult();
            var loginFrames = client.DrainViaPingAsync(401UL).GetAwaiter().GetResult();
            var m11 = ParseMid11Summary(loginFrames.First(f => f.Mid == 11).Body);
            var login15 = Messages.ParseMid15(loginFrames.First(f => f.Mid == 15).Body).Map("logic");
            var beforeDays = login15.Int("208");
            Require(beforeDays >= 1, $"initial login days expected >=1, got {beforeDays}");

            // 激活任务系统（使 5010001 完成未领，以便 05:00 跨日时补发未领邮件）并记录一次关卡日次数
            client.SendRawFrameAsync(146, Wire.Vi(1, 255)).GetAwaiter().GetResult();
            _ = client.ReadOpResultAsync(146).GetAwaiter().GetResult();
            client.SendRawFrameAsync(63, Wire.Cat(Wire.Vi(1, 100105), Wire.Vi(2, 0), Wire.Vi(3, 1))).GetAwaiter().GetResult();
            _ = client.DrainViaPingAsync(402UL).GetAwaiter().GetResult();
            var ctx = host.Runtime.FindContextByActorId(m11.ActorId)!;
            ctx.State.Mutate(d =>
            {
                TaskState.StatusMap(d, create: true)["5010001"] = TaskState.TS_DONE;
                d[StageState.KeyCountDay] = (long)GameClock.DayKey(clock.UtcNow);
            }, save: true);

            // 空闲等待 150ms 后把时钟推进跨过 2026-11-26 05:00:00+08:00，客户端全程不发任何请求
            Thread.Sleep(150);
            clock.Advance(TimeSpan.FromSeconds(5));

            var pushed = client.ReadUntilMidAsync(155, timeoutMs: 5000).GetAwaiter().GetResult();
            var pushedMids = pushed.Select(f => f.Mid).ToArray();
            Require(pushed[^1].Mid == 155 && pushed.Count >= 2 && pushed[^2].Mid == 15,
                $"proactive daychange must end with [..., 15, 155], got [{string.Join(",", pushedMids)}]");
            foreach (var expectedMid in new[] { 16, 18, 144, 147, 31, 33, 15, 155 })
                Require(pushedMids.Contains(expectedMid), $"proactive daychange missing mid={expectedMid} in [{string.Join(",", pushedMids)}]");

            var newLogic = Messages.ParseMid15(pushed[^2].Body).Map("logic");
            var expectedEnd = GameClock.DayWindowUnix(clock.UtcNow).End;
            Require(newLogic.Int("0") == expectedEnd
                && newLogic.Int("208") == beforeDays + 1,
                $"proactive daychange mid=15 must advance logic[0] and logic[208] ({beforeDays} -> {beforeDays + 1})");

            // 随后客户端发 mid=3 心跳不应重复推送 mid=155
            client.SendRawFrameAsync(3, Wire.Vi(1, 7777)).GetAwaiter().GetResult();
            var hbFrames = client.ReadUntilMidAsync(4).GetAwaiter().GetResult();
            Require(hbFrames.Count == 1 && hbFrames[0].Mid == 4, "subsequent heartbeat must not double-push daychange");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // L5: 配置热更（hotupdate/gacha/activities/shop）实时推送 + 维护强踢 + HTTP 端点
    // =====================================================================
    private static void L5_HotUpdateLiveReloadAndHttpServer()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T18:00:00+08:00"));
        var dir = CreateArea("l5-hot", BaseSeededState(level: 30));
        try
        {
            var yooDir = Path.Combine(dir, "yoo_res");
            Directory.CreateDirectory(yooDir);
            File.WriteAllText(Path.Combine(yooDir, "manifest.txt"), "yoo-v1");

            var httpPort = GetFreeTcpPort();
            var hotPath = Path.Combine(dir, "hotupdate.json");
            PyJson.WriteFile(hotPath, new OrderedMap
            {
                ["fixVersion"] = 4L,
                ["forceKickOnVersionBump"] = false,
                ["maintenance"] = false,
                ["notice"] = "",
                ["httpPort"] = (long)httpPort,
                ["yooAssetRoot"] = yooDir,
                ["watchIntervalMs"] = 250L
            }, 1);
            PyJson.WriteFile(Path.Combine(dir, "auth.json"), new OrderedMap
            {
                ["strictAuth"] = false,
                ["heartbeatTimeoutSeconds"] = 0L
            }, 1);

            using var host = new ServerHost(dir, clock, httpPort: httpPort);

            // 1. 验证 HTTP 端点与目录穿越防护
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
            var healthBody = http.GetStringAsync("/health").GetAwaiter().GetResult();
            var health = (OrderedMap)PyJson.Loads(healthBody)!;
            Require(J.Str(health["status"]) == "ok" && health.Int("fixVersion") == 4, $"unexpected /health: {healthBody}");

            var statusMap = (OrderedMap)PyJson.Loads(http.GetStringAsync("/server_status").GetAwaiter().GetResult())!;
            Require(statusMap.Map("data").Int("is_open") == 1, "expected /server_status is_open=1");

            var extMap = (OrderedMap)PyJson.Loads(http.GetStringAsync("/_ExtBuildInfo.json").GetAwaiter().GetResult())!;
            Require(extMap.ContainsKey("aotBuildTicks") && extMap.ContainsKey("version"), "invalid /_ExtBuildInfo.json");

            Require(http.GetStringAsync("/yoo/manifest.txt").GetAwaiter().GetResult() == "yoo-v1", "static /yoo failed");

            using (var rawSock = new TcpClient())
            {
                rawSock.Connect(IPAddress.Loopback, httpPort);
                using var ns = rawSock.GetStream();
                var rawReq = Encoding.ASCII.GetBytes($"GET /yoo/../savestate.json HTTP/1.1\r\nHost: 127.0.0.1:{httpPort}\r\nConnection: close\r\n\r\n");
                ns.Write(rawReq, 0, rawReq.Length);
                using var reader = new StreamReader(ns, Encoding.ASCII);
                var respText = reader.ReadToEnd();
                Require(respText.Contains(" 403 ") || respText.Contains(" 404 "), $"path traversal not blocked: {respText[..Math.Min(80, respText.Length)]}");
                Require(!respText.Contains("\"props\"", StringComparison.Ordinal), "path traversal leaked savestate.json");
            }

            // 2. TCP 玩家在线状态下修改 hotupdate/gacha/activities/shop -> POST /admin/reload 实时推 mid=15/64/21/147/144
            using (var client = new TestTcpClient(host.Runtime.InitialSbox))
            {
                client.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                client.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = client.ReadFrameAsync().GetAwaiter().GetResult();
                client.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["hot_u1", "pw1"])).GetAwaiter().GetResult();
                _ = client.DrainViaPingAsync(501UL).GetAwaiter().GetResult();

                // 变更 hotupdate.json + gacha.json + activities.json + shop.json
                PyJson.WriteFile(hotPath, new OrderedMap
                {
                    ["fixVersion"] = 5L,
                    ["forceKickOnVersionBump"] = false,
                    ["maintenance"] = false,
                    ["notice"] = "Live Hotfix Notice",
                    ["httpPort"] = (long)httpPort,
                    ["yooAssetRoot"] = yooDir
                }, 1);
                File.AppendAllText(Path.Combine(dir, "gacha.json"), " ");
                var activityStart = clock.UtcNow.ToUnixTimeSeconds() + 3600;
                var activityEnd = activityStart + 86400;
                PyJson.WriteFile(Path.Combine(dir, "activities.json"), new OrderedMap
                {
                    ["windows"] = new OrderedMap
                    {
                        ["10001"] = new List<object?> { activityStart, activityEnd, ActivityData.StatusRunning }
                    }
                }, 1);
                File.AppendAllText(Path.Combine(dir, "shop.json"), " ");

                var reloadResp = http.PostAsync("/admin/reload", null).GetAwaiter().GetResult();
                var reloadJson = (OrderedMap)PyJson.Loads(reloadResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
                Require(reloadJson.Int("fixVersion") == 5 && reloadJson.Int("pushed") == 1,
                    $"expected /admin/reload fixVersion=5 pushed=1, got {PyJson.Dumps(reloadJson)}");

                var liveFrames = client.ReadUntilMidAsync(144).GetAwaiter().GetResult();
                var liveMids = liveFrames.Select(f => f.Mid).ToHashSet();
                foreach (var m in new[] { 15, 64, 21, 147, 144 })
                    Require(liveMids.Contains(m), $"live reload missing mid={m}");
                var m15 = Messages.ParseMid15(liveFrames.First(f => f.Mid == 15).Body).Map("logic");
                Require(m15.Int("31") == 5L, "live mid=15 must carry logic[31]=5");
                Require(ParseMid64(liveFrames.First(f => f.Mid == 64).Body) == "Live Hotfix Notice", "mid=64 notice mismatch");
                var signActivity = Wire.Walk(liveFrames.First(f => f.Mid == 147).Body)
                    .Where(f => f.Number == 2 && f.Type == 2)
                    .Select(f => Messages.ParsePairs(f.Bytes))
                    .Single(fields => Messages.Number(fields, 1) == 10001);
                Require(Messages.Number(signActivity, 2) == (ulong)activityStart &&
                        Messages.Number(signActivity, 3) == (ulong)activityEnd,
                    "live mid=147 must contain the configured activity window");

                // 3. forceKickOnVersionBump=true + fixVersion=6 -> 立即推 mid=5(11 DR_VERSION_ERROR) 踢下线
                PyJson.WriteFile(hotPath, new OrderedMap
                {
                    ["fixVersion"] = 6L,
                    ["forceKickOnVersionBump"] = true,
                    ["maintenance"] = false,
                    ["httpPort"] = (long)httpPort,
                    ["yooAssetRoot"] = yooDir
                }, 1);
                var summaryKick = host.Runtime.HotUpdate.ReloadIfChangedAsync().GetAwaiter().GetResult();
                Require(summaryKick.KickedCount == 1, $"expected KickedCount=1 on forceKick, got {summaryKick.KickedCount}");
                var kickedFrames = client.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(kickedFrames.Any(f => f.Mid == 5 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.DR_VERSION_ERROR),
                    "forceKickOnVersionBump must push mid=5(11)");
            }

            // 4. 开启维护模式 -> 刷新 /server_status 为 is_open=0 并拒绝新登录
            PyJson.WriteFile(hotPath, new OrderedMap
            {
                ["fixVersion"] = 6L,
                ["maintenance"] = true,
                ["maintenanceMessage"] = "Server Maint Now",
                ["httpPort"] = (long)httpPort,
                ["yooAssetRoot"] = yooDir
            }, 1);
            host.Runtime.HotUpdate.ReloadIfChangedAsync().GetAwaiter().GetResult();
            var maintStatus = (OrderedMap)PyJson.Loads(http.GetStringAsync("/server_status").GetAwaiter().GetResult())!;
            Require(maintStatus.Map("data").Int("is_open") == 0, "/server_status expected is_open=0 during maintenance");

            using (var cMaint = new TestTcpClient(host.Runtime.InitialSbox))
            {
                cMaint.ConnectAsync(host.TcpPort).GetAwaiter().GetResult();
                cMaint.SendHandshakeAsync().GetAwaiter().GetResult();
                _ = cMaint.ReadFrameAsync().GetAwaiter().GetResult();
                cMaint.SendRawFrameAsync(6, BuildLoginBody(Consts.LOGIN_PHXH, ["hot_u1", "pw1"])).GetAwaiter().GetResult();
                var err = cMaint.ReadUntilCloseAsync().GetAwaiter().GetResult();
                Require(err.Any(f => f.Mid == 7 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.LR_SERVER_NOT_OPEN)
                    && err.Any(f => f.Mid == 5 && Messages.Number(Messages.ParsePairs(f.Body), 1) == Consts.DR_SERVER_DOWN),
                    "maintenance login must emit mid=7(16) and mid=5(3)");
            }
        }
        finally { Cleanup(dir); }
    }
}
