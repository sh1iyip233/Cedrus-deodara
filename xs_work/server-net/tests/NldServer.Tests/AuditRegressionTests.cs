#nullable enable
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
/// 全仓深度审计回归测试（AUD1–AUD8）：验证修复的死锁、数据错位、安全漏洞、持久化与 GM/HTTP 缺陷不会回退。
/// </summary>
internal static class AuditRegressionTests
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
            ("AUD1 Login mid=82/127 delivery & FramePatcher/Legion concurrency deadlock-free", AUD1_LoginLegionAndConcurrency),
            ("AUD2 PVP team unitIds/playerSkills parsing, real defender settlement & --save 0 isolation", AUD2_PvpTeamAndDefender),
            ("AUD3 FriendService mutating ops preserve multiple real friends in mid=200", AUD3_FriendMultiRealPreservation),
            ("AUD4 AccountService mail login password enforcement, null JSON hygiene & BindMail OpResults", AUD4_AccountSecurityAndBind),
            ("AUD5 TaskEvaluator awake star, MaxMainLevelId & CollectReward idempotence", AUD5_TaskAndMiscCorrectness),
            ("AUD6 Mail vehicle unlock/Legion templates, Item 7 stamina & Disassemble wire fields 5/6/7", AUD6_MailCultivationAndWire),
            ("AUD7 Shop DayChange preservation, Billing buyUnits cap & SessionRegistry reconnect/kick isolation", AUD7_ShopBillingAndSession),
            ("AUD8 GM 64-bit mail delete, /admin auth, no double mid=64 & MiniHttp truncated body 400", AUD8_GmWebAndMiniHttp),
        ];
    }

    private static void Require(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }

    private static string CreateArea(string name, OrderedMap? state = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-aud-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? SeededState(), 1);
        foreach (var f in new[] { "gacha.json", "shop.json", "cultivation.json" })
            File.Copy(Path.Combine(serverDir, f), Path.Combine(dir, f), true);
        TestFixtures.WriteEmptyMailbox(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { }
    }

    private static OrderedMap SeededState(long level = 30)
    {
        var s = PlayerState.Defaults();
        s["seeded"] = 1L;
        s.Map("props")["8"] = level;
        s.Map("props")["9"] = 0L;
        s.Map("props")["3"] = 10000101L;
        s.Map("props")["13"] = 100001L;
        s.Map("sprops")["2"] = "审计测试官";
        s.Map("items")["1"] = new List<object?> { 500000L, 0L };
        s.Map("items")["2"] = new List<object?> { 20000L, Consts.DEFAULT_ITEM_EXPIRY };
        s.Map("items")["4"] = new List<object?> { 200L, Consts.DEFAULT_ITEM_EXPIRY };
        s.Map("chars")["100001"] = new List<object?> { 0L, 40L, 2L, 3L, 0L, 8L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        s.Map("chars")["100003"] = new List<object?> { 0L, 40L, 2L, 0L, 0L, 10L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        return s;
    }

    private static ServerRuntime CreateRuntime(string dir, IClock clock, bool save = true)
    {
        var opts = Options.Parse([
            "--data-dir", dir,
            "--capture-dir", captureDir,
            "--rng-seed", "20261208",
            "--save", save ? "1" : "0",
            "--tutorial-reward", "1",
            "--tutorial-team", "1",
            "--sweep-settle", "1",
            "--battle-mids", ""
        ]);
        return new ServerRuntime(opts, clock, new Log(null, clock, TextWriter.Null));
    }

    private static Messages.LoginReq MakeLoginReq(uint loginType, params string[] datas) =>
        new(loginType, datas, "", "127.0.0.1", 0, "", "", "", "");

    private sealed class MutableClock(DateTimeOffset now) : IClock
    {
        private long _ticks = now.UtcTicks;
        private readonly TimeSpan _offset = now.Offset;
        public DateTimeOffset UtcNow
        {
            get => new DateTimeOffset(Interlocked.Read(ref _ticks), TimeSpan.Zero).ToOffset(_offset);
            set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
        }
        public long UnixSeconds => UtcNow.ToUnixTimeSeconds();
        public void Advance(TimeSpan d) => Interlocked.Add(ref _ticks, d.Ticks);
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    // ------------------------------------------------------------------
    // AUD1: mid=82/127 on login + FramePatcher/Legion AB-BA deadlock-free
    // ------------------------------------------------------------------
    private static void AUD1_LoginLegionAndConcurrency()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-08T12:00:00+08:00"));
        var dir = CreateArea("aud1");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var createReply = rt.Legions.CreateLegion(
                rt.PrimaryActorId,
                new Messages.LegionDataInfo(0, 1, 1, "审计军团", [1L], 0, 1, Consts.LEGION_EXAMINE_AUTO, 0),
                saveEnabled: true);
            Require(createReply.OpResult == 0, $"create legion failed rc={createReply.OpResult}");

            // 再注册另一账号报名雇佣兵，验证 mid=127 也在登录帧中正确注入
            var accMerc = rt.Accounts.AuthenticateLogin(MakeLoginReq(Consts.LOGIN_PHXH, "aud_merc_u", "pw"), "127.0.0.1").Account!;
            var mercCtx = rt.GetOrCreateContext(accMerc);
            var mercSign = rt.Legions.MercenarySignUp(mercCtx.ActorId, 5000, saveEnabled: true);
            Require(mercSign.OpResult == 0, $"mercenary signup failed rc={mercSign.OpResult}");

            var patchedPrimary = rt.Patcher.Patch(rt.Replay.State, rt.Options.Node0);
            var primaryMids = patchedPrimary.Select(ReplayFrames.Mid).ToList();
            Require(primaryMids.Contains(88), "login must include mid=88");
            Require(primaryMids.Contains(82), "login must include mid=82 even when replay already has mid=88");

            var patchedMerc = rt.Patcher.Patch(mercCtx, rt.Replay.State, rt.Options.Node0);
            var mercMids = patchedMerc.Select(ReplayFrames.Mid).ToList();
            Require(mercMids.Contains(127), "mercenary login must include mid=127 even when replay already has mid=88");

            // 并发压测 FramePatcher.Patch 与 LegionService.BuildLoginActorLegion（此前存在 StateAccess <-> _gate AB-BA 死锁）
            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var t1 = Task.Run(() =>
            {
                for (var i = 0; i < 40 && !cts.IsCancellationRequested; i++)
                    _ = rt.Patcher.Patch(rt.Replay.State, rt.Options.Node0);
            });
            var t2 = Task.Run(() =>
            {
                for (var i = 0; i < 40 && !cts.IsCancellationRequested; i++)
                    _ = rt.Legions.BuildLoginActorLegion(rt.PrimaryActorId);
            });
            Require(Task.WaitAll([t1, t2], 5000), "FramePatcher and LegionService deadlocked");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // AUD2: PVP team parsing (unitIds/playerSkills), defender settlement & save=0
    // ------------------------------------------------------------------
    private static void AUD2_PvpTeamAndDefender()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-08T12:00:00+08:00"));
        var dir = CreateArea("aud2");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var secondary = rt.Accounts.AuthenticateLogin(MakeLoginReq(Consts.LOGIN_PHXH, "pvp_def_user", "pw123"), "127.0.0.1");
            Require(secondary.Account is not null, "secondary account auth failed");
            var defCtx = rt.GetOrCreateContext(secondary.Account!);

            // 在双方存档中写入 TeamService 实际使用的 unitIds / playerSkills 格式的 PVP 防守队
            rt.DefaultContext.State.Mutate(d =>
            {
                d[TeamService.KeyPvpDefenceTeam] = new OrderedMap
                {
                    ["commander"] = 100001L,
                    ["unitIds"] = new List<object?> { 100001L, 100003L },
                    ["playerSkills"] = new List<object?> { 4001L },
                    ["teamDataHex"] = "",
                };
            }, save: true);
            defCtx.State.Mutate(d =>
            {
                d.Map("chars")["100001"] = new List<object?> { 0L, 45L, 2L, 1L, 0L, 3L, new List<object?> { 2L, 2L, 2L }, 1L, 0L };
                d[TeamService.KeyPvpDefenceTeam] = new OrderedMap
                {
                    ["commander"] = 100001L,
                    ["unitIds"] = new List<object?> { 100001L },
                    ["playerSkills"] = new List<object?> { 4001L },
                    ["teamDataHex"] = "",
                };
            }, save: true);

            var info = rt.Pvp.GetInformation(rt.DefaultContext.State, saveEnabled: true);
            Require(info.OpResult == 0, "PVP GetInformation failed");
            var m51 = PvpService.BuildLoginMid51(rt.DefaultContext.State.Snapshot(), rt.Replay.PvpBody);
            var defBytes = Wire.Walk(m51).FirstOrDefault(f => f.Number == 1)?.Bytes ?? [];
            Require(defBytes.Length > 0, "PVP mid=51 must carry non-empty DefenceData parsed from unitIds/playerSkills");

            // 模拟对真实防守者开战并胜利结算 -> 防守者分数（高于 1500 保护分）和防守战报必须更新
            defCtx.State.Mutate(d =>
            {
                var defRoot = PvpState.Root(d, true)!;
                defRoot[PvpState.KeyScore] = 1600L;
            }, save: true);
            var defScoreBefore = PvpState.GetScore(defCtx.State.Snapshot());
            rt.DefaultContext.State.Mutate(d =>
            {
                var root = PvpState.Root(d, true)!;
                root[PvpState.KeyActiveBattle] = new OrderedMap
                {
                    ["key"] = 777L,
                    ["rivalId"] = defCtx.ActorId,
                    ["rivalName"] = "Defender",
                    ["rivalScore"] = defScoreBefore,
                    ["rivalHeadIcon"] = 10000101L,
                    ["rivalLevel"] = 30L,
                };
            }, save: true);

            var res = rt.Pvp.SubmitResult(rt.DefaultContext.State, new Messages.PvpResultReq(777L, true, "aud2-guid"), saveEnabled: true);
            Require(res.OpResult == 0, $"PVP SubmitResult failed rc={res.OpResult}");
            var defSnap = defCtx.State.Snapshot();
            Require(PvpState.GetScore(defSnap) < defScoreBefore,
                $"real defender score must decrease on defense loss (before={defScoreBefore}, after={PvpState.GetScore(defSnap)})");
            var defRecords = PvpState.Root(defSnap, false)?.Get(PvpState.KeyRecords) as List<object?>;
            Require(defRecords is { Count: >= 1 }, "real defender must receive a defense battle record");

            // --save 0 模式不得修改内存或落盘
            var noSaveRt = CreateRuntime(dir, clock, save: false);
            var snapBefore = PyJson.Dumps(noSaveRt.DefaultContext.State.Snapshot());
            _ = noSaveRt.Pvp.GetInformation(noSaveRt.DefaultContext.State, saveEnabled: false);
            Require(PyJson.Dumps(noSaveRt.DefaultContext.State.Snapshot()) == snapBefore, "PVP --save 0 must not mutate state");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // AUD3: FriendService preserves all real friends on mutating ops
    // ------------------------------------------------------------------
    private static void AUD3_FriendMultiRealPreservation()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-08T12:00:00+08:00"));
        var dir = CreateArea("aud3");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var accB = rt.Accounts.AuthenticateLogin(MakeLoginReq(Consts.LOGIN_PHXH, "friend_b", "pw"), "127.0.0.1").Account!;
            var accC = rt.Accounts.AuthenticateLogin(MakeLoginReq(Consts.LOGIN_PHXH, "friend_c", "pw"), "127.0.0.1").Account!;
            var ctxB = rt.GetOrCreateContext(accB);
            var ctxC = rt.GetOrCreateContext(accC);

            // A 与 B、C 都互为好友
            Require(rt.Friends.Apply(rt.DefaultContext.State, ctxB.ActorId, true).OpResult == 0, "apply B failed");
            Require(rt.Friends.RequestOperate(ctxB.State, new Messages.FriendRequestOperateReq(rt.PrimaryActorId, true, false), true).OpResult == 0, "accept B failed");
            Require(rt.Friends.Apply(rt.DefaultContext.State, ctxC.ActorId, true).OpResult == 0, "apply C failed");
            Require(rt.Friends.RequestOperate(ctxC.State, new Messages.FriendRequestOperateReq(rt.PrimaryActorId, true, false), true).OpResult == 0, "accept C failed");

            // A 给 B 赠礼 -> 返回的 mid=200(FRIEND) 必须同时包含 B 和 C（不能因未预加载 C 而把 C 抹掉！）
            var giftReply = rt.Friends.Gift(rt.DefaultContext.State, rt.DefaultContext.Mail, ctxB.ActorId, BattlePassService.CurrentSeason, true);
            Require(giftReply.OpResult == 0, $"gift B failed rc={giftReply.OpResult}");
            var m200 = giftReply.SelfFrames.First(f => f.Mid == 200).Body;
            var actorIds = Wire.Walk(m200)
                .Where(f => f.Number == 3 && f.Type == 2)
                .Select(f => (long)Messages.ParsePairs(f.Bytes).GetValueOrDefault(2))
                .ToHashSet();
            Require(actorIds.Contains(ctxB.ActorId) && actorIds.Contains(ctxC.ActorId),
                $"mid=200 after gifting B must preserve BOTH B({ctxB.ActorId}) and C({ctxC.ActorId}), got [{string.Join(",", actorIds)}]");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // AUD4: AccountService mail password enforcement, null JSON hygiene & BindMail
    // ------------------------------------------------------------------
    private static void AUD4_AccountSecurityAndBind()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-08T12:00:00+08:00"));
        var dir = CreateArea("aud4");
        try
        {
            PyJson.WriteFile(Path.Combine(dir, "auth.json"), new OrderedMap
            {
                ["strictAuth"] = true,
                ["allowAutoRegister"] = true,
                ["tokenSecret"] = null,
            }, 2);
            var cfg = AuthConfig.Load(dir);
            Require(!string.Equals(cfg.TokenSecret, "None", StringComparison.Ordinal) && cfg.TokenSecret.Length >= 16,
                $"null tokenSecret must generate random secret, got '{cfg.TokenSecret}'");

            var rt = CreateRuntime(dir, clock);
            var reg = rt.Accounts.AuthenticateLogin(MakeLoginReq(Consts.LOGIN_MAIL, "alice@example.com", "", "", "", "secret123"), "127.0.0.1");
            Require(reg.Ok && reg.Account is not null, "mail register failed");

            // 攻击者用空密码尝试 LOGIN_MAIL -> 必须被拒绝！
            var hijack = rt.Accounts.AuthenticateLogin(MakeLoginReq(Consts.LOGIN_MAIL, "alice@example.com", "", "dummy_code", "", ""), "127.0.0.1");
            Require(!hijack.Ok, "passwordless LOGIN_MAIL takeover must be rejected");

            // 正确密码可登录
            var okLogin = rt.Accounts.AuthenticateLogin(MakeLoginReq(Consts.LOGIN_MAIL, "alice@example.com", "", "", "", "secret123"), "127.0.0.1");
            Require(okLogin.Ok, "valid mail password login must succeed");

            // BindMail 参数错误返回 530002，重复邮箱返回 530000
            var badBind = rt.Accounts.BindMail(rt.PrimaryActorId, new Messages.BindMailReq("not-an-email", "", "", "pw1"), rt.PrimaryAccountKey);
            Require(badBind.OpResult == Consts.OP_ACCOUNT_BIND_PARAM_ERROR, $"bad email expected 530002, got {badBind.OpResult}");

            var dupBind = rt.Accounts.BindMail(rt.PrimaryActorId, new Messages.BindMailReq("alice@example.com", "", "", "pw1"), rt.PrimaryAccountKey);
            Require(dupBind.OpResult == Consts.OP_ACCOUNT_BIND_MAIL_EXIST, $"duplicate email expected 530000, got {dupBind.OpResult}");

            // 主账号绑定新邮箱成功，再改绑时旧邮箱被释放
            var bind1 = rt.Accounts.BindMail(rt.PrimaryActorId, new Messages.BindMailReq("primary1@example.com", "", "", "pw1"), rt.PrimaryAccountKey);
            Require(bind1.OpResult == Consts.OP_OK, $"primary bind1 failed rc={bind1.OpResult}");
            var bind2 = rt.Accounts.BindMail(rt.PrimaryActorId, new Messages.BindMailReq("primary2@example.com", "", "", "pw2"), rt.PrimaryAccountKey);
            Require(bind2.OpResult == Consts.OP_OK, $"primary rebind failed rc={bind2.OpResult}");
            // 另一账号现在可以绑定已释放的 primary1@example.com
            var bindReleased = rt.Accounts.BindMail(reg.Account!.ActorId, new Messages.BindMailReq("primary1@example.com", "", "", "pw3"), reg.Account.AccountKey);
            Require(bindReleased.OpResult == Consts.OP_OK, $"released email should be bindable, got rc={bindReleased.OpResult}");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // AUD5: TaskEvaluator.Star, MaxMainLevelId & CollectReward idempotence
    // ------------------------------------------------------------------
    private static void AUD5_TaskAndMiscCorrectness()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-08T12:00:00+08:00"));
        var dir = CreateArea("aud5");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var data = rt.DefaultContext.State.Snapshot();
            // 100001 has awake=3, likability=8; 100003 has awake=0, likability=10
            var awakeTaskNeed1 = new TaskDef(999999, 3, 1, 0, 0, 0, TaskCfg.CK_COUNT_STAR_CHARACTER, 1, 3, 0, []);
            var awakeTaskNeed2 = new TaskDef(999998, 3, 1, 0, 0, 0, TaskCfg.CK_COUNT_STAR_CHARACTER, 2, 3, 0, []);
            Require(TaskEvaluator.IsMet(data, awakeTaskNeed1) && !TaskEvaluator.IsMet(data, awakeTaskNeed2),
                "CK=5 (awake>=3) must count only 100001 (awake=3), not 100003 (awake=0, likability=10)");

            // MaxMainLevelId 必须忽略训练关和未通关关卡（通过 mid=195/196 PlayerCard 验证）
            rt.DefaultContext.State.Mutate(d =>
            {
                d.Map("levels")["100101"] = new List<object?> { 1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
                d.Map("levels")["100102"] = new List<object?> { 0L, new List<object?> { 0L, 0L, 0L }, new List<object?>(), 0L, 0L, 0L };
                d.Map("levels")["600101"] = new List<object?> { 1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
            }, save: true);
            var cardFrames = rt.DefaultContext.Tasks.PlayerCard(rt.PrimaryActorId);
            var cardBody = cardFrames.First(f => f.Mid == 196).Body;
            var cardPairs = Messages.ParsePairs(cardBody);
            Require((long)cardPairs.GetValueOrDefault(13) == 100101L,
                $"PlayerCard maxMainLevelId (f13) expected 100101, got {cardPairs.GetValueOrDefault(13)}");

            // ClaimCharacterCollectReward 不可重复领取（第二次必须拒绝）
            var c1 = rt.Misc.ClaimCharacterCollectReward(rt.DefaultContext.State, 1, saveEnabled: true);
            Require(c1.OpResult == 0, $"first collect reward failed rc={c1.OpResult}");
            var c2 = rt.Misc.ClaimCharacterCollectReward(rt.DefaultContext.State, 1, saveEnabled: true);
            Require(c2.OpResult == Consts.OP_CHAR_COLLECT_ALREADY_CLAIMED, $"second collect reward must reject, got rc={c2.OpResult}");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // AUD6: Mail vehicle unlock/Legion, Item 7 stamina & Disassemble wire
    // ------------------------------------------------------------------
    private static void AUD6_MailCultivationAndWire()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-08T12:00:00+08:00"));
        var dir = CreateArea("aud6");
        try
        {
            var rt = CreateRuntime(dir, clock);
            // 1. 邮件领载具（convertVehicles: true）应解锁载具并通过 Vehicles 返回
            var (mailId, _, _) = rt.Mail.AddCustomMail(3000201, "载具补给", "领载具", [(300009L, 1L)], clock.UnixSeconds);
            var claim = rt.Mail.Claim(rt.DefaultContext.State, [(ulong)mailId], convertVehicles: true);
            Require(claim.Vehicles is { Length: > 0 }, $"expected non-empty unlocked vehicle bytes from mail claim, got {claim.Vehicles?.Length ?? 0}");
            Require(PlayerState.HasVehicle(rt.DefaultContext.State.Snapshot(), 300009L), "vehicle 300009 must be persisted");

            // 2. 军团无附件通知邮件（3000111）必须允许入箱
            var countBefore = rt.Mail.Load().Count;
            rt.Mail.AddSystemMail(3000111, "军团审批", "已批准入会", [], clock.UnixSeconds);
            Require(rt.Mail.Load().Count == countBefore + 1, "Legion empty-item notification mail 3000111 must be stored");

            // 3. Item 7（体力药水）在 param=0 时必须走到回体分支而不是落入"未知道具"
            rt.DefaultContext.State.Mutate(d =>
            {
                d.Map("items")["7"] = new List<object?> { 2L, Consts.DEFAULT_ITEM_EXPIRY };
                d.Map("items")["4"] = new List<object?> { 10L, Consts.DEFAULT_ITEM_EXPIRY };
            }, save: true);
            var use7 = rt.CultivationService.UseItem(rt.DefaultContext.State, new Messages.UseItemRequest(7, 1, 0, true), saveEnabled: true);
            Require(use7.OpResult == 0, $"use item 7 with param=0 failed rc={use7.OpResult}");
            Require(ItemLedger.Count(rt.DefaultContext.State.Snapshot(), 4) > 10, "item 7 must restore stamina");

            // 4. ParseDisassembleItem 正确解析 proto 字段 5, 6, 7（非 3, 4, 5）
            var disWire = Wire.Cat(
                Wire.Vi(1, 101001),
                Wire.Vi(2, 3),
                Wire.Vi(5, 11),
                Wire.Vi(6, 22),
                Wire.Vi(7, 33));
            var parsedDis = Messages.ParseDisassembleItem(disWire);
            Require(parsedDis.Id == 101001L && parsedDis.Count == 3L
                && parsedDis.SysModule == 11L && parsedDis.SubModule == 22L && parsedDis.NestedSubModule == 33L,
                "ParseDisassembleItem must read fields 1/2/5/6/7");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // AUD7: Shop DayChange, Billing buyUnits cap & SessionRegistry isolation
    // ------------------------------------------------------------------
    private static void AUD7_ShopBillingAndSession()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-08T04:50:00+08:00"));
        var dir = CreateArea("aud7");
        try
        {
            var rt = CreateRuntime(dir, clock);
            // 1. 先登录初始化 Day 1，跨过 05:00 后先调用 ShopService.GetShopList，再触发 DayChange -> 仍必须执行跨日并增加 TotalLoginDays！
            _ = rt.Patcher.Patch(rt.Replay.State, rt.Options.Node0);
            var daysDay1 = rt.DefaultContext.State.Snapshot().Map("logic").Int(Consts.LOGIC_TOTAL_LOGIN_DAYS.ToString());
            clock.Advance(TimeSpan.FromMinutes(20)); // 05:10 -> Day 2
            _ = rt.DefaultContext.Shop.GetShopList(saveEnabled: true);
            var dcFrames = rt.DayChange.RolloverPlayer(rt.DefaultContext, clock.UtcNow);
            Require(dcFrames is not null && dcFrames.Any(f => f.Mid == 155),
                "opening shop after 05:00 must not suppress DayChangeCoordinator mid=155");
            var daysDay2 = rt.DefaultContext.State.Snapshot().Map("logic").Int(Consts.LOGIC_TOTAL_LOGIN_DAYS.ToString());
            Require(daysDay2 == daysDay1 + 1, $"TotalLoginDays must increment ({daysDay1} -> {daysDay2})");

            // 2. BillingService buyUnits > 1 限购检查（9010101 月卡单次买 100 份不得绕过上限或溢出）
            var bigIap = rt.DefaultContext.Billing.PrePurchase(
                new Messages.InAppPrePurchaseRequest("PHXH_Monthly_9010101", 100, 90101, 9010101, 0, 0),
                saveEnabled: true);
            Require(bigIap.OpResult != 0, "IAP buyUnits=100 exceeding duration/limit cap must be rejected");

            // 3. SessionRegistry：活跃超过 30 分钟的会话在未断线时仍可通过 mid=37 重连，且被踢旧会话 Unregister 不得删新会话的 LoginKey
            var reg = new SessionRegistry();
            using var ms1 = new MemoryStream();
            using var ms2 = new MemoryStream();
            var s1 = reg.CreateSession("p1", new SessionWriter(ms1, rt.Log, CancellationToken.None), new CancellationTokenSource(), clock.UnixSeconds);
            var b1 = reg.BindLoginAsync(s1, rt.DefaultContext, serverId: 1, clock.UnixSeconds, rt.Accounts.Config).GetAwaiter().GetResult();
            Require(b1.Ok, "initial bind login failed");

            clock.Advance(TimeSpan.FromMinutes(45)); // > default 30m ReloginWindowSeconds while s1 is STILL online!
            var s2 = reg.CreateSession("p2", new SessionWriter(ms2, rt.Log, CancellationToken.None), new CancellationTokenSource(), clock.UnixSeconds);
            var relog = reg.ValidateAndBindReloginAsync(s2, rt.PrimaryActorId, b1.LoginKey, clock.UnixSeconds, rt.Accounts.Config, rt.Accounts, _ => rt.DefaultContext).GetAwaiter().GetResult();
            Require(relog.Ok && relog.LoginKey.Length > 0, $"active >30m session relogin must succeed, got rc={relog.LoginResult}");

            // 旧会话 s1 延迟执行 Unregister -> 不得删除 s2 刚轮换出的 LoginKey！
            var wasCurrent = reg.Unregister(s1, clock.UnixSeconds, rt.Accounts.Config, revokeLoginKey: true);
            Require(!wasCurrent, "kicked s1 Unregister must report wasCurrent=false");
            Require(reg.GetLoginKey(rt.PrimaryActorId)?.KeyStr == relog.LoginKey,
                "kicked s1 Unregister must not delete new s2 LoginKey");
        }
        finally { Cleanup(dir); }
    }

    // ------------------------------------------------------------------
    // AUD8: GM 64-bit mail delete, /admin auth, no double mid=64 & MiniHttp 400
    // ------------------------------------------------------------------
    private static void AUD8_GmWebAndMiniHttp()
    {
        var port = GetFreePort();
        var clock = new MutableClock(DateTimeOffset.Parse("2026-12-08T12:00:00+08:00"));
        var dir = CreateArea("aud8");
        try
        {
            PyJson.WriteFile(Path.Combine(dir, "hotupdate.json"), new OrderedMap
            {
                ["fixVersion"] = 4L,
                ["httpPort"] = (long)port,
                ["gmEnabled"] = true,
                ["gmPassword"] = "aud8-secret",
                ["watchIntervalMs"] = 60000L,
            }, 2);
            var rt = CreateRuntime(dir, clock);
            using var cts = new CancellationTokenSource();
            var httpTask = new HotUpdateHttpServer(rt, port).RunAsync(cts.Token);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            for (var i = 0; i < 30; i++)
            {
                try { if (http.GetAsync("/health").GetAwaiter().GetResult().IsSuccessStatusCode) break; }
                catch { }
                Thread.Sleep(50);
            }

            // 0. UTF-8 BOM 配置文件（Windows 记事本 / PowerShell Set-Content -Encoding UTF8）必须可正常解析
            var bomPath = Path.Combine(dir, "bom_check.json");
            File.WriteAllBytes(bomPath, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("{\"httpPort\":32080,\"gmPassword\":\"bom-ok\"}")]);
            var bomMap = PyJson.ReadFile(bomPath) as OrderedMap;
            Require(bomMap is not null && bomMap.Int("httpPort") == 32080 && bomMap.Str("gmPassword") == "bom-ok",
                "PyJson.ReadFile must strip UTF-8 BOM written by Windows Notepad / PowerShell");

            // 1. /admin/reload 在配置了 gmPassword 时必须拒绝未鉴权请求（401）
            var unauthAdmin = http.PostAsync("/admin/reload", null).GetAwaiter().GetResult();
            Require(unauthAdmin.StatusCode == HttpStatusCode.Unauthorized,
                $"POST /admin/reload without auth must return 401 when gmPassword is set, got {(int)unauthAdmin.StatusCode}");

            // 2. MiniHttpParser 对截断的 Content-Length 返回 400 而非静默补零执行
            using (var tcp = new TcpClient())
            {
                tcp.Connect(IPAddress.Loopback, port);
                using var ns = tcp.GetStream();
                var raw = Encoding.ASCII.GetBytes($"POST /api/gm/auth/login HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nX-Nld-Gm: 1\r\nContent-Length: 50\r\n\r\n{{\"a\":1}}");
                ns.Write(raw, 0, raw.Length);
                tcp.Client.Shutdown(SocketShutdown.Send);
                using var reader = new StreamReader(ns, Encoding.ASCII);
                var respText = reader.ReadToEnd();
                Require(respText.Contains(" 400 "), $"truncated Content-Length must return 400, got: {respText[..Math.Min(100, respText.Length)]}");
            }

            // 3. 登录后验证 64-bit 邮件 idStr 单封删除
            http.DefaultRequestHeaders.Add(GmAuth.CsrfHeaderName, "1");
            var loginResp = http.PostAsync("/api/gm/auth/login",
                new StringContent("{\"password\":\"aud8-secret\"}", Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            var loginJson = (OrderedMap)PyJson.Loads(loginResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
            var token = loginJson.Str("token");
            http.DefaultRequestHeaders.Add("Authorization", "Bearer " + token);

            var authAdmin = http.PostAsync("/admin/reload", null).GetAwaiter().GetResult();
            Require(authAdmin.StatusCode == HttpStatusCode.OK, $"authorized /admin/reload failed: {(int)authAdmin.StatusCode}");

            var sendResp = http.PostAsync("/api/gm/mails/send", new StringContent(
                PyJson.Dumps(new OrderedMap
                {
                    ["actorId"] = rt.PrimaryActorId,
                    ["sendAll"] = false,
                    ["title"] = "64位ID单删测试",
                    ["body"] = "内容",
                    ["items"] = new List<object?> { new OrderedMap { ["id"] = 2L, ["count"] = 10L } },
                }), Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            var sendJson = (OrderedMap)PyJson.Loads(sendResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
            var mailIdStr = sendJson.Map("data").Str("mailIdStr");
            Require(mailIdStr.Length > 10, $"expected 64-bit mailIdStr, got '{mailIdStr}'");

            var delResp = http.PostAsync($"/api/gm/players/{rt.PrimaryActorId}/mails/delete", new StringContent(
                PyJson.Dumps(new OrderedMap { ["mailId"] = mailIdStr, ["forceAll"] = true }),
                Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
            var delJson = (OrderedMap)PyJson.Loads(delResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
            Require(delJson.Map("data").Int("deleted") == 1, $"expected deleted=1 via string mailId, got {PyJson.Dumps(delJson)}");

            // 4. BroadcastNoticeAsync(persist: true) 不会重复向在线会话推 2 条 mid=64
            using var fakeStream = new MemoryStream();
            var fakeSession = rt.Sessions.CreateSession("fake", new SessionWriter(fakeStream, rt.Log, CancellationToken.None), new CancellationTokenSource(), clock.UnixSeconds);
            rt.Sessions.BindLoginAsync(fakeSession, rt.DefaultContext, 1, clock.UnixSeconds, rt.Accounts.Config).GetAwaiter().GetResult();
            var gmSvc = new GmService(rt);
            var bRes = gmSvc.BroadcastNoticeAsync("单次公告不重发", persistToConfig: true, CancellationToken.None).GetAwaiter().GetResult();
            Require(bRes.Ok, "BroadcastNoticeAsync failed");
            var bytes = fakeStream.ToArray();
            var mid64Count = 0;
            var pos = 0;
            while (pos + 4 <= bytes.Length)
            {
                var flen = BitConverter.ToInt32(bytes, pos);
                pos += 4;
                if (flen >= 2 && pos + flen <= bytes.Length && BitConverter.ToUInt16(bytes, pos) == 64)
                    mid64Count++;
                pos += flen;
            }
            Require(mid64Count == 1, $"BroadcastNotice(persist:true) must send exactly 1 mid=64 frame, got {mid64Count}");

            cts.Cancel();
            try { httpTask.Wait(1500); } catch { }
        }
        finally { Cleanup(dir); }
    }
}
