#nullable enable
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
/// 网页版 GM 后台端到端自动化测试（GM1–GM6）：
/// - GM1 静态资源、免密模式、密码鉴权（Cookie / Bearer Token）与 CSRF 校验；
/// - GM2 运维总览、在线会话、走马灯广播（mid=64）、维护踢人（mid=5）、跨日（mid=155）与实时日志；
/// - GM3 多账号管理、玩家档案编辑实时推送（mid=11/12/15）与封禁强踢/解封；
/// - GM4 道具（mid=23/12）、角色解锁与一键满配（mid=13）、载具解锁（mid=13）与关卡解锁/三星（mid=18）；
/// - GM5 单人/全服邮件发送实时推红点（mid=31/33）与礼包码 CRUD + 客户端 mid=30 兑换；
/// - GM6 卡池 active_pools 修改实时推送（mid=21）与玩家保底重置。
/// </summary>
internal static class GmWebTests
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
            ("GM1 Embedded web assets, optional password auth & CSRF protection", GM1_AssetsAuthAndCsrf),
            ("GM2 Overview, online sessions, horse-light broadcast(mid=64), maintenance kick & live logs", GM2_OpsBroadcastMaintenanceAndLogs),
            ("GM3 Multi-account list, profile edit live push(mid=11/12/15) & ban/unban", GM3_AccountProfileAndBan),
            ("GM4 Items(mid=23/12), characters unlock/max(mid=13), vehicles(mid=13) & levels(mid=18)", GM4_ItemsCharsVehiclesAndLevels),
            ("GM5 Single/all-server mail push(mid=31/33) & giftcode CRUD with client mid=30 redeem", GM5_MailsAndGiftCodes),
            ("GM6 Gacha active_pools live push(mid=21) & player pity reset", GM6_GachaPoolsAndPityReset),
        ];
    }

    private static void Require(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static string CreateArea(string name, int httpPort, string gmPassword = "", OrderedMap? state = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-gm-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? SeededState(), 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        File.Copy(Path.Combine(serverDir, "shop.json"), Path.Combine(dir, "shop.json"), true);
        File.Copy(Path.Combine(serverDir, "cultivation.json"), Path.Combine(dir, "cultivation.json"), true);
        File.Copy(Path.Combine(serverDir, "mails.json"), Path.Combine(dir, "mails.json"), true);
        PyJson.WriteFile(Path.Combine(dir, "hotupdate.json"), new OrderedMap
        {
            ["fixVersion"] = 4L,
            ["minClientVersion"] = "1.1.0",
            ["forceKickOnVersionBump"] = false,
            ["maintenance"] = false,
            ["maintenanceMessage"] = "维护中",
            ["notice"] = "",
            ["httpPort"] = (long)httpPort,
            ["gmEnabled"] = true,
            ["gmPassword"] = gmPassword,
            ["gmTokenTtlSeconds"] = 86400L,
            ["watchIntervalMs"] = 60000L,
        }, 2);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { }
    }

    private static OrderedMap SeededState()
    {
        var s = PlayerState.Defaults();
        s["seeded"] = 1L;
        s.Map("props")["8"] = 20L;
        s.Map("props")["9"] = 100L;
        s.Map("sprops")["2"] = "测试指挥官";
        s.Map("items")["1"] = new List<object?> { 50000L, 0L };
        s.Map("items")["2"] = new List<object?> { 1000L, Consts.DEFAULT_ITEM_EXPIRY };
        s.Map("items")["4"] = new List<object?> { 200L, Consts.DEFAULT_ITEM_EXPIRY };
        s.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        return s;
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
        public void Advance(TimeSpan d) => Interlocked.Add(ref _ticks, d.Ticks);
    }

    private sealed class GmHost : IDisposable
    {
        public ServerRuntime Runtime { get; }
        public int TcpPort { get; }
        public int HttpPort { get; }
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _gwTask;

        public GmHost(string dataDir, IClock clock, int httpPort)
        {
            var opts = Options.Parse([
                "--data-dir", dataDir,
                "--capture-dir", captureDir,
                "--rng-seed", "20261207",
                "--save", "1",
                "--tutorial-reward", "1",
                "--tutorial-team", "1",
                "--sweep-settle", "1",
                "--battle-mids", ""
            ]);
            var log = new Log(null, clock, TextWriter.Null);
            Runtime = new ServerRuntime(opts, clock, log);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            TcpPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            HttpPort = httpPort;
            _gwTask = new GatewayServer(_listener, Runtime).RunAsync(_cts.Token);
            WaitForHttpReady(httpPort);
        }

        private static void WaitForHttpReady(int port)
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
            for (var i = 0; i < 40; i++)
            {
                try
                {
                    var r = client.GetAsync($"http://127.0.0.1:{port}/health").GetAwaiter().GetResult();
                    if (r.IsSuccessStatusCode) return;
                }
                catch { }
                Thread.Sleep(50);
            }
            throw new TimeoutException($"GM HTTP server on port {port} did not become ready");
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _gwTask.Wait(1500); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class OnlineClient : IDisposable
    {
        private readonly TcpClient _tcp = new();
        private NetworkStream? _stream;
        private readonly Rc4 _up = new(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        private readonly byte[] _initSbox;
        private uint _seq = 1;

        public OnlineClient(byte[] initialSbox) => _initSbox = initialSbox;

        public async Task LoginAsync(int tcpPort, string buid = "177181496")
        {
            await _tcp.ConnectAsync(IPAddress.Loopback, tcpPort);
            _stream = _tcp.GetStream();

            // Handshake mid=1
            var hsBody = Wire.Vi(1, 1);
            var hsPlain = new byte[hsBody.Length + 6];
            BinaryPrimitives.WriteUInt16LittleEndian(hsPlain, 1);
            hsBody.CopyTo(hsPlain, 6);
            await _stream.WriteAsync(FrameCodec.Encode(new Rc4(_initSbox).Xor(hsPlain)));
            await _stream.FlushAsync();
            await ReadUntilMidAsync(2);

            // Login mid=6 (Bilibili)
            var loginBody = Wire.Cat(
                Wire.Vi(1, Consts.LOGIN_BILIBILI),
                Wire.Ld(2, Utf8.Encode("tok_" + buid)),
                Wire.Ld(2, Utf8.Encode(buid)),
                Wire.Ld(4, Utf8.Encode("127.0.0.1")));
            await SendAsync(6, loginBody);
            await ReadUntilMidAsync(36);
            await DrainViaPingAsync(10001UL);
        }

        public async Task SendAsync(int mid, byte[] body)
        {
            var plain = new byte[body.Length + 6];
            BinaryPrimitives.WriteUInt16LittleEndian(plain, (ushort)mid);
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2), _seq++);
            body.CopyTo(plain, 6);
            await _stream!.WriteAsync(FrameCodec.Encode(_up.Xor(plain)));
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
            catch (OperationCanceledException) { throw new TimeoutException($"Timeout waiting for frame ({timeoutMs}ms)"); }
            catch (IOException) { return null; }
        }

        public async Task<List<(int Mid, byte[] Body)>> ReadUntilMidAsync(int targetMid, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            var list = new List<(int Mid, byte[] Body)>();
            while (Environment.TickCount64 < deadline)
            {
                var f = await ReadFrameAsync((int)Math.Max(100, deadline - Environment.TickCount64));
                if (f is null) break;
                list.Add(f.Value);
                if (f.Value.Mid == targetMid) return list;
            }
            throw new TimeoutException($"Expected mid={targetMid}, got [{string.Join(",", list.Select(x => x.Mid))}]");
        }

        public async Task<List<(int Mid, byte[] Body)>> DrainViaPingAsync(ulong marker, int timeoutMs = 4000)
        {
            await SendAsync(3, Wire.Vi(1, marker));
            var deadline = Environment.TickCount64 + timeoutMs;
            var list = new List<(int Mid, byte[] Body)>();
            while (Environment.TickCount64 < deadline)
            {
                var f = await ReadFrameAsync((int)Math.Max(100, deadline - Environment.TickCount64));
                if (f is null) break;
                list.Add(f.Value);
                if (f.Value.Mid == 4 && Messages.Number(Messages.ParsePairs(f.Value.Body), 1) == marker)
                    return list;
            }
            throw new TimeoutException($"DrainViaPing timed out marker={marker}");
        }

        public void Dispose() => _tcp.Dispose();
    }

    private static HttpClient CreateHttpClient(int port, bool useCookies = true)
    {
        var handler = new HttpClientHandler { UseCookies = useCookies, AllowAutoRedirect = false };
        var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        http.DefaultRequestHeaders.Add(GmAuth.CsrfHeaderName, "1");
        return http;
    }

    private static OrderedMap PostJson(HttpClient http, string path, OrderedMap payload, out HttpStatusCode status)
    {
        using var content = new StringContent(PyJson.Dumps(payload), Encoding.UTF8, "application/json");
        using var resp = http.PostAsync(path, content).GetAwaiter().GetResult();
        status = resp.StatusCode;
        var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return (OrderedMap)PyJson.Loads(text)!;
    }

    private static OrderedMap GetJson(HttpClient http, string path, out HttpStatusCode status)
    {
        using var resp = http.GetAsync(path).GetAwaiter().GetResult();
        status = resp.StatusCode;
        var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        return (OrderedMap)PyJson.Loads(text)!;
    }

    // ------------------------------------------------------------------
    // GM1: 静态资源 + 密码鉴权 + CSRF 防护
    // ------------------------------------------------------------------
    private static void GM1_AssetsAuthAndCsrf()
    {
        var port = GetFreePort();
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T14:00:00+08:00"));
        var dir = CreateArea("gm1", port, gmPassword: "cedrus-secret-pass");
        try
        {
            using var host = new GmHost(dir, clock, port);
            using var http = CreateHttpClient(port, useCookies: true);

            // 1. 根路径重定向到 /gm，前端三件套均返回 200
            var rootResp = http.GetAsync("/").GetAwaiter().GetResult();
            Require(rootResp.StatusCode == HttpStatusCode.Found && rootResp.Headers.Location?.OriginalString == "/gm",
                "GET / should redirect to /gm");

            var html = http.GetStringAsync("/gm").GetAwaiter().GetResult();
            Require(html.Contains("雪松私服", StringComparison.Ordinal) && html.Contains("/gm/app.js", StringComparison.Ordinal),
                "/gm HTML missing expected content");
            var css = http.GetStringAsync("/gm/styles.css").GetAwaiter().GetResult();
            Require(css.Contains("--accent", StringComparison.Ordinal), "/gm/styles.css missing CSS tokens");
            var js = http.GetStringAsync("/gm/app.js").GetAwaiter().GetResult();
            Require(js.Contains("/api/gm/overview", StringComparison.Ordinal), "/gm/app.js missing API client");

            // 2. 未登录访问受保护接口返回 401
            var st = GetJson(http, "/api/gm/auth/status", out var code);
            Require(code == HttpStatusCode.OK && J.Truth(st["authRequired"]) && !J.Truth(st["authenticated"]),
                "auth/status should report authRequired=true, authenticated=false");
            GetJson(http, "/api/gm/overview", out code);
            Require(code == HttpStatusCode.Unauthorized, "unauthenticated /api/gm/overview must be 401");

            // 3. 缺少 CSRF 头必须 403
            using var rawHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var noCsrfContent = new StringContent("{\"password\":\"cedrus-secret-pass\"}", Encoding.UTF8, "application/json");
            var csrfResp = rawHttp.PostAsync("/api/gm/auth/login", noCsrfContent).GetAwaiter().GetResult();
            Require(csrfResp.StatusCode == HttpStatusCode.Forbidden, "POST without X-Nld-Gm header must be 403");

            // 4. 错误密码 401，正确密码 200 并写入 Cookie 后可访问 overview
            PostJson(http, "/api/gm/auth/login", new OrderedMap { ["password"] = "wrong" }, out code);
            Require(code == HttpStatusCode.Unauthorized, "wrong password must be 401");

            var loginRes = PostJson(http, "/api/gm/auth/login", new OrderedMap { ["password"] = "cedrus-secret-pass" }, out code);
            Require(code == HttpStatusCode.OK && J.Truth(loginRes["ok"]) && J.Str(loginRes["token"]).StartsWith("nldgm1."),
                "valid login should issue nldgm1 token");

            var ov = GetJson(http, "/api/gm/overview", out code);
            Require(code == HttpStatusCode.OK && J.Truth(ov["ok"]), "authenticated overview should return 200");

            // 5. 登出后再次返回 401
            PostJson(http, "/api/gm/auth/logout", new OrderedMap(), out code);
            Require(code == HttpStatusCode.OK, "logout should succeed");
            GetJson(http, "/api/gm/overview", out code);
            Require(code == HttpStatusCode.Unauthorized, "after logout overview should be 401");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // GM2: 运维总览 + 公告广播(mid=64) + 维护踢人(mid=5) + 跨日(mid=155) + 实时日志
    // ------------------------------------------------------------------
    private static void GM2_OpsBroadcastMaintenanceAndLogs()
    {
        var port = GetFreePort();
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T14:00:00+08:00"));
        var dir = CreateArea("gm2", port);
        try
        {
            using var host = new GmHost(dir, clock, port);
            using var http = CreateHttpClient(port);
            using var client = new OnlineClient(host.Runtime.InitialSbox);
            client.LoginAsync(host.TcpPort).GetAwaiter().GetResult();

            var ov = GetJson(http, "/api/gm/overview", out var code);
            Require(code == HttpStatusCode.OK && ov.Map("data").Int("onlineCount") == 1, "onlineCount should be 1");

            var ses = GetJson(http, "/api/gm/sessions", out code);
            Require(code == HttpStatusCode.OK && ses.List("sessions").Count == 1, "sessions list should contain 1 player");

            // 广播走马灯公告 -> 在线客户端收到 mid=64
            var br = PostJson(http, "/api/gm/broadcast", new OrderedMap { ["content"] = "测试全服走马灯公告", ["persist"] = false }, out code);
            Require(code == HttpStatusCode.OK && J.Truth(br["ok"]) && br.Int("pushedFrames") == 1, "broadcast should push to 1 online client");
            var drained = client.DrainViaPingAsync(20001UL).GetAwaiter().GetResult();
            Require(drained.Any(f => f.Mid == 64), "online client should receive mid=64 horse-light frame");

            // 推进时钟跨过次日 05:00 并通过 GM 手动触发跨日 -> 在线收到 mid=155
            clock.Advance(TimeSpan.FromHours(16));
            var dc = PostJson(http, "/api/gm/daychange", new OrderedMap(), out code);
            Require(code == HttpStatusCode.OK && J.Truth(dc["ok"]), "daychange endpoint should succeed");
            var dcFrames = client.DrainViaPingAsync(20002UL).GetAwaiter().GetResult();
            Require(dcFrames.Any(f => f.Mid == 155), "online client should receive mid=155 daychange frame");

            // 开启维护模式 -> 踢下线并收到 mid=5
            var maint = PostJson(http, "/api/gm/maintenance", new OrderedMap
            {
                ["maintenance"] = true,
                ["maintenanceMessage"] = "系统停机维护",
                ["fixVersion"] = 5L,
            }, out code);
            Require(code == HttpStatusCode.OK && J.Truth(maint.Map("data")["maintenance"]) && maint.Map("data").Int("kicked") == 1,
                "enabling maintenance should kick online player");
            var kickedFrames = client.ReadUntilMidAsync(5).GetAwaiter().GetResult();
            Require(kickedFrames.Any(f => f.Mid == 5), "kicked client should receive mid=5 disconnect");

            // 实时日志可查到 [gm-web] 审计记录
            var logs = GetJson(http, "/api/gm/logs?keyword=gm-web&limit=50", out code);
            Require(code == HttpStatusCode.OK && logs.Map("data").List("entries").Count >= 3,
                "live logs should contain [gm-web] audit lines");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // GM3: 账号管理 + 玩家档案编辑实时推送(mid=11/12/15) + 封禁/解封
    // ------------------------------------------------------------------
    private static void GM3_AccountProfileAndBan()
    {
        var port = GetFreePort();
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T14:00:00+08:00"));
        var dir = CreateArea("gm3", port);
        try
        {
            using var host = new GmHost(dir, clock, port);
            using var http = CreateHttpClient(port);
            using var client = new OnlineClient(host.Runtime.InitialSbox);
            client.LoginAsync(host.TcpPort).GetAwaiter().GetResult();

            var players = GetJson(http, "/api/gm/players", out var code);
            Require(code == HttpStatusCode.OK && players.List("players").Count >= 1, "players list should include primary actor");

            var edit = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/profile", new OrderedMap
            {
                ["nickname"] = "雪松元帅",
                ["level"] = 55L,
                ["exp"] = 888L,
                ["guide"] = 1000L,
                ["stamina"] = 999L,
            }, out code);
            Require(code == HttpStatusCode.OK && J.Truth(edit["online"]) && edit.Int("pushedFrames") == 3,
                "profile edit should push mid=11, mid=12, mid=15");

            var frames = client.DrainViaPingAsync(30001UL).GetAwaiter().GetResult();
            Require(frames.Any(f => f.Mid == 11) && frames.Any(f => f.Mid == 12) && frames.Any(f => f.Mid == 15),
                "online client should receive mid=11/12/15 on profile edit");

            var detail = GetJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}", out code).Map("data").Map("profile");
            Require(J.Str(detail["nickname"]) == "雪松元帅" && detail.Int("level") == 55 && detail.Int("guide") == 1000 && detail.Int("stamina") == 999,
                "saved profile values mismatch");

            // 封禁立即踢下线
            var banRes = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/ban", new OrderedMap { ["banned"] = true }, out code);
            Require(code == HttpStatusCode.OK && J.Truth(banRes.Map("data")["banned"]) && J.Truth(banRes.Map("data")["kicked"]),
                "ban should kick online player");
            var kickFrames = client.ReadUntilMidAsync(5).GetAwaiter().GetResult();
            Require(kickFrames.Any(f => f.Mid == 5), "banned client must receive mid=5");

            // 解封恢复
            var unbanRes = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/ban", new OrderedMap { ["banned"] = false }, out code);
            Require(code == HttpStatusCode.OK && !J.Truth(unbanRes.Map("data")["banned"]), "unban should clear ban flag");
            Require(!host.Runtime.Accounts.IsBanned(AccountService.PrimaryActorId), "account should no longer be banned");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // GM4: 道具(mid=23/12)、角色解锁/满配(mid=13)、载具(mid=13)、关卡(mid=18)
    // ------------------------------------------------------------------
    private static void GM4_ItemsCharsVehiclesAndLevels()
    {
        var port = GetFreePort();
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T14:00:00+08:00"));
        var dir = CreateArea("gm4", port);
        try
        {
            using var host = new GmHost(dir, clock, port);
            using var http = CreateHttpClient(port);
            using var client = new OnlineClient(host.Runtime.InitialSbox);
            client.LoginAsync(host.TcpPort).GetAwaiter().GetResult();

            // 1. 发放道具
            var itemRes = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/items", new OrderedMap
            {
                ["mode"] = "add",
                ["popup"] = true,
                ["items"] = new List<object?> { new OrderedMap { ["id"] = 2L, ["count"] = 8888L } },
            }, out var code);
            Require(code == HttpStatusCode.OK && J.Truth(itemRes["ok"]), "add item failed");
            var f1 = client.DrainViaPingAsync(40001UL).GetAwaiter().GetResult();
            Require(f1.Any(f => f.Mid == 23) && f1.Any(f => f.Mid == 12), "add item must push mid=23 and mid=12");

            // 2. 解锁角色并一键满配
            var unlockRes = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/characters/unlock", new OrderedMap
            {
                ["ids"] = new List<object?> { 100006L },
            }, out code);
            Require(code == HttpStatusCode.OK && unlockRes.Map("data").Int("added") == 1, "unlock char 100006 failed");
            var maxRes = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/characters/edit", new OrderedMap
            {
                ["id"] = 100006L,
                ["maxOut"] = true,
            }, out code);
            Require(code == HttpStatusCode.OK && J.Truth(maxRes["ok"]), "maxOut char 100006 failed");
            var f2 = client.DrainViaPingAsync(40002UL).GetAwaiter().GetResult();
            Require(f2.Any(f => f.Mid == 13), "character unlock/edit must push mid=13");

            // 3. 解锁载具
            var vehRes = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/vehicles/unlock", new OrderedMap
            {
                ["ids"] = new List<object?> { 300001L, 300008L },
            }, out code);
            Require(code == HttpStatusCode.OK && vehRes.Map("data").Int("added") >= 1, "unlock vehicle failed");
            var f3 = client.DrainViaPingAsync(40003UL).GetAwaiter().GetResult();
            Require(f3.Any(f => f.Mid == 13), "vehicle unlock must push mid=13");

            // 4. 关卡三星解锁
            var lvlRes = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/levels/unlock", new OrderedMap
            {
                ["action"] = "ids",
                ["ids"] = new List<object?> { 100101L, 100102L },
                ["stars"] = 3L,
            }, out code);
            Require(code == HttpStatusCode.OK && lvlRes.Map("data").Int("affected") == 2, "unlock levels failed");
            var f4 = client.DrainViaPingAsync(40004UL).GetAwaiter().GetResult();
            Require(f4.Any(f => f.Mid == 18), "level unlock must push mid=18");

            // 校验详情数据落地正确
            var detail = GetJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}", out code).Map("data");
            Require(detail.Map("profile").Int("diamond") == 9888L, $"expected diamond=9888, got {detail.Map("profile").Int("diamond")}");
            var c6 = detail.List("characters").Cast<OrderedMap>().First(c => c.Int("id") == 100006L);
            Require(c6.Int("level") == 60 && c6.Int("breakLevel") >= 4, "maxed character should be lv 60");
            Require(detail.List("vehicles").Cast<OrderedMap>().Any(v => v.Int("id") == 300001L), "vehicle 300001 should exist");
            Require(detail.List("levels").Cast<OrderedMap>().Any(l => l.Int("id") == 100101L && l.Int("stars") == 3), "level 100101 should be 3 stars");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // GM5: 邮件发送推红点(mid=31/33) + 礼包码 CRUD 与客户端 mid=30 兑换
    // ------------------------------------------------------------------
    private static void GM5_MailsAndGiftCodes()
    {
        var port = GetFreePort();
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T14:00:00+08:00"));
        var dir = CreateArea("gm5", port);
        try
        {
            using var host = new GmHost(dir, clock, port);
            using var http = CreateHttpClient(port);
            using var client = new OnlineClient(host.Runtime.InitialSbox);
            client.LoginAsync(host.TcpPort).GetAwaiter().GetResult();

            // 1. 发送带附件系统邮件
            var send = PostJson(http, "/api/gm/mails/send", new OrderedMap
            {
                ["actorId"] = AccountService.PrimaryActorId,
                ["sendAll"] = false,
                ["title"] = "GM 测试补给",
                ["body"] = "请查收附件",
                ["expireDays"] = 7L,
                ["items"] = new List<object?> { new OrderedMap { ["id"] = 2L, ["count"] = 500L } },
            }, out var code);
            Require(code == HttpStatusCode.OK && send.Map("data").Int("onlinePushed") == 1, "mail send should push online");
            var mailFrames = client.DrainViaPingAsync(50001UL).GetAwaiter().GetResult();
            Require(mailFrames.Any(f => f.Mid == 31) && mailFrames.Any(f => f.Mid == 33),
                "online client must receive mid=31 and mid=33 after GM mail send");

            var mailsList = GetJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/mails", out code).List("mails");
            Require(mailsList.Cast<OrderedMap>().Any(m => J.Str(m["title"]) == "GM 测试补给"), "mail should persist in player mailbox");

            // 2. 新增自定义礼包码并用真实客户端发 mid=30 兑换验证
            var gc = PostJson(http, "/api/gm/giftcodes", new OrderedMap
            {
                ["code"] = "gmweb2026",
                ["title"] = "网页 GM 创建礼包",
                ["expireUnix"] = 0L,
                ["rewards"] = new List<object?> { new OrderedMap { ["id"] = 2L, ["count"] = 777L } },
            }, out code);
            Require(code == HttpStatusCode.OK && J.Truth(gc["ok"]), "giftcode upsert failed");

            client.SendAsync(30, Wire.Ld(1, Utf8.Encode("GMWEB2026"))).GetAwaiter().GetResult();
            var redeemFrames = client.ReadUntilMidAsync(10).GetAwaiter().GetResult();
            var op10 = Messages.ParsePairs(redeemFrames.Last(f => f.Mid == 10).Body);
            Require(Messages.Number(op10, 1) == 30 && Messages.Number(op10, 2) == 0, "client mid=30 should redeem GM-created giftcode with OP_OK");

            // 3. 删除自定义礼包码
            using var delResp = http.DeleteAsync("/api/gm/giftcodes/GMWEB2026").GetAwaiter().GetResult();
            Require(delResp.StatusCode == HttpStatusCode.OK, "delete custom giftcode failed");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // GM6: 卡池 active_pools 修改实时推送(mid=21) + 玩家保底重置
    // ------------------------------------------------------------------
    private static void GM6_GachaPoolsAndPityReset()
    {
        var port = GetFreePort();
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T14:00:00+08:00"));
        var dir = CreateArea("gm6", port);
        try
        {
            using var host = new GmHost(dir, clock, port);
            using var http = CreateHttpClient(port);
            using var client = new OnlineClient(host.Runtime.InitialSbox);
            client.LoginAsync(host.TcpPort).GetAwaiter().GetResult();

            var gacha = GetJson(http, "/api/gm/gacha", out var code).Map("data");
            Require(code == HttpStatusCode.OK && gacha.List("pools").Count >= 40, "gacha overview should list all pools");

            var savePools = PostJson(http, "/api/gm/gacha/active", new OrderedMap
            {
                ["activePools"] = new List<object?> { 320001L, 51012L },
            }, out code);
            Require(code == HttpStatusCode.OK && savePools.Int("pushedFrames") == 1, "active_pools update should push to online player");
            var poolFrames = client.DrainViaPingAsync(60001UL).GetAwaiter().GetResult();
            Require(poolFrames.Any(f => f.Mid == 21), "online client should receive mid=21 after active_pools change");

            // 写入一条保底后通过 GM 重置
            host.Runtime.State.Mutate(d =>
            {
                ((OrderedMap)d.SetDefault("rafflePity", new OrderedMap())!)["320001"] = new OrderedMap
                {
                    ["pityLeft"] = 12L,
                    ["guaranteedUp"] = true,
                    ["totalDraws"] = 48L,
                };
            }, save: true);

            var reset = PostJson(http, $"/api/gm/players/{AccountService.PrimaryActorId}/gacha/reset-pity", new OrderedMap
            {
                ["poolId"] = 320001L,
            }, out code);
            Require(code == HttpStatusCode.OK && J.Truth(reset["ok"]), "reset pity failed");
            var resetFrames = client.DrainViaPingAsync(60002UL).GetAwaiter().GetResult();
            Require(resetFrames.Any(f => f.Mid == 21), "reset pity should push mid=21");
            var resetPity = host.Runtime.State.Snapshot().Map("rafflePity").Map("320001");
            Require(resetPity.Int("totalDraws") == 0 && !J.Truth(resetPity.Get("guaranteedUp")) && resetPity.Int("pityLeft") >= 30,
                $"pity 320001 should reset to fresh state, got totalDraws={resetPity.Int("totalDraws")} pityLeft={resetPity.Int("pityLeft")}");
        }
        finally { Cleanup(dir); }
    }
}
