using System.Buffers.Binary;
using System.Globalization;
using NldServer;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 端到端测试：真的把 <c>mid=40/136/184/179/146/195/197/91</c> 打进
/// <see cref="SessionHandler"/>，检查应答帧顺序与落盘存档。
/// <para>
/// 与 <see cref="TaskStateTests"/> 互补：那边验状态机语义，这边验协议接线
/// （OpResult 的 mid、<c>mid=23 source=9</c>、<c>mid=16</c> 增量、存档里真的写进去了）。
/// </para>
/// </summary>
internal static class TaskWireTests
{
    private static string serverDir = "", captureDir = "";

    public static IEnumerable<(string Name, Action Run)> Create(string[] args)
    {
        var dir = new DirectoryInfo(args.Length > 0 ? Path.GetFullPath(args[0]) : AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "NldServer.sln")))
            dir = dir.Parent ?? throw new InvalidOperationException("Missing server-net root");
        var xsWork = Path.GetFullPath(Path.Combine(dir.FullName, ".."));
        serverDir = Path.Combine(xsWork, "server");
        captureDir = Directory.Exists(Path.Combine(xsWork, "capture"))
            ? Path.Combine(xsWork, "capture")
            : Path.Combine(xsWork, "backup", "pre-migration-20261111_174249", "context", "xs_work", "capture");
        return
        [
            ("W1 mid=184 interaction drives mid=16 then mid=10", InteractionFlow),
            ("W2 mid=40 claim emits mid=23(source=9) -> mid=12 -> mid=16 -> mid=10", ClaimFlow),
            ("W3 mid=146 persists logic[26] and echoes mid=15", LockStatusFlow),
            ("W4 mid=195 returns a player card frame", PlayerCardFlow),
            ("W5 save disabled leaves every task frame a bare OpResult", NoSaveStaysStateless),
            ("W6 mid=136 claim-all chains and reports mid=23(source=9)", ClaimAllFlow),
            ("W7 mid=179 poster change advances EV=19", PosterChangeFlow),
            ("W8 mid=91/93/181 battle pass reward, buy and view", BattlePassFlow),
            ("W9 mid=142 claims seven-day milestone chests", SevenDayFlow),
            ("W10 mid=159/160 training level settles first-clear reward", TrainingFlow),
            ("W11 login replay rewrites mid=16 with isAll=1 from saved task state", LoginMid16Flow),
            ("W12 mid=197 persists the player card background", PlayerCardBackgroundFlow),
            ("W13 mid=182 answers a bare OpResult when no season mail is pending", BattlePassMailFlow),
            ("W14 mid=146 activates login progress on untouched save and same-day mid=37 stays idempotent", ActivateViaLockStatusAndClaimFlow),
            ("W15 three-day login across 05:00 completes and claims weekly 5020001", WeeklyThreeDayLoginFlow),
            ("W16 online mid=58 day rollover mails unclaimed daily and credits today login", OnlineRolloverViaEnergyPurchaseFlow),
            ("W17 mid=40/136 vehicle 5034009, live counter 30001, milestone 5030001, and OpResult codes", VehicleAndAchievementCounterFlow),
            ("W18 mid=179 routes allowed client events and blocks unallowed events from EV=3", TaskEventCountWhitelistFlow),
            ("W19 mid=19/20/63 flare level EV=28 advances on enter without double counting on clear", EnterLevelTypeFlow),
            ("W20 mid=20 kill_count_by_job advances EV=31 404306 and claims 5104306 BP exp", KillMonsterByJobWireFlow),
            ("W21 mid=136 ignores stale pooled activityId/taskType for achievement, daily, weekly, BP & flare claim-all", StalePooledClaimAllRoutingFlow)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(OrderedMap state)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nld-task-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state, 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        File.Copy(Path.Combine(serverDir, "mails.json"), Path.Combine(dir, "mails.json"), true);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static ServerRuntime CreateRuntime(string dataDir, IClock clock, bool save = true)
    {
        var opts = Options.Parse([
            "--data-dir", dataDir,
            "--capture-dir", captureDir,
            "--rng-seed", "20261111",
            "--save", save ? "1" : "0",
            "--tutorial-reward", "0",
            "--tutorial-team", "0",
            "--sweep-settle", "0",
            "--battle-mids", ""
        ]);
        return new(opts, clock, new Log(null, clock, TextWriter.Null));
    }

    /// <summary>带任务系统已启用的初始存档。</summary>
    private static OrderedMap SeededState(bool activate = true)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("items")["1"] = new List<object?> { 50000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["2"] = new List<object?> { 50000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["4"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        if (activate)
        {
            state["taskDay"] = 20261121L;
            state["taskWeek"] = 20261116L;
        }
        return state;
    }

    private static List<(int Mid, byte[] Body)> ReadFrames(MemoryStream stream)
    {
        stream.Position = 0;
        var list = new List<(int, byte[])>();
        while (FrameCodec.ReadAsync(stream).AsTask().GetAwaiter().GetResult() is { } raw)
        {
            if (raw.Length < 2) continue;
            list.Add((BinaryPrimitives.ReadUInt16LittleEndian(raw), raw[2..]));
        }
        return list;
    }

    private static byte[] ClientFrame(int mid, byte[] body, Rc4 rc4)
    {
        var plain = new byte[6 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(0, 2), (ushort)mid);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2, 4), 1);
        body.CopyTo(plain, 6);
        var cipher = rc4.Xor(plain);
        var framed = new byte[4 + cipher.Length];
        BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, 4), cipher.Length);
        cipher.CopyTo(framed, 4);
        return framed;
    }

    /// <summary>发一串客户端帧并拿回服务端应答。</summary>
    private static List<(int Mid, byte[] Body)> Run(ServerRuntime runtime, params (int Mid, byte[] Body)[] requests)
    {
        var rc4 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        var parts = new List<byte[]> { HandshakeFrame(runtime.InitialSbox) };
        foreach (var (mid, body) in requests) parts.Add(ClientFrame(mid, body, rc4));
        using var stream = new DuplexStream(Wire.Cat(parts));
        new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:test").GetAwaiter().GetResult();
        return ReadFrames(stream.Output);
    }

    /// <summary>构造握手帧：服务端用 <c>Rc4(InitialSbox)</c> 解，所以这里用同一把钥匙加密。</summary>
    private static byte[] HandshakeFrame(byte[] sbox)
    {
        var plain = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2, 4), 0);
        var cipher = new Rc4(sbox).Xor(plain);
        var framed = new byte[4 + cipher.Length];
        BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, 4), cipher.Length);
        cipher.CopyTo(framed, 4);
        return framed;
    }

    /// <summary>互动 5 次：应收 mid=16 增量 + mid=10。</summary>
    private static void InteractionFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var frames = Run(runtime, (184, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 5))));

            var mids = frames.Select(f => f.Mid).ToList();
            Require(mids.Contains(16), $"mid=16 missing, got [{string.Join(",", mids)}]");
            Require(mids[^1] == 10, $"last frame must be OpResult, got {mids[^1]}");
            var op = Messages.ParsePairs(frames[^1].Body);
            Require(Messages.Number(op, 1) == 184, "OpResult must reference mid=184");

            var saved = runtime.State.Snapshot();
            Require(TaskState.Count(saved, 10007) == 5, $"count 10007={TaskState.Count(saved, 10007)}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>领一个已达标的日常任务：mid=23(source=9) 必须出现。</summary>
    private static void ClaimFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            // 先互动推进 5010007（互动 5 次），再领它。
            var warm = Run(runtime, (184, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 5))));
            Require(warm.Any(f => f.Mid == 16), "warm-up must sync mid=16");
            var frames = Run(runtime, (40, Wire.Vi(1, 5010007)));

            var mids = frames.Select(f => f.Mid).ToList();
            Require(mids.Contains(23), $"mid=23 missing, got [{string.Join(",", mids)}]");
            var reward = frames.First(f => f.Mid == 23);
            var fields = Messages.ParsePairs(reward.Body);
            Require(Messages.Number(fields, 1) == 9, $"mid=23 source must be 9 (Task), got {Messages.Number(fields, 1)}");
            Require(mids[^1] == 10, "last frame must be OpResult");
            var op = Messages.ParsePairs(frames[^1].Body);
            Require(Messages.Number(op, 1) == 40, "OpResult must reference mid=40");
            Require(Messages.Number(op, 2) == 0, "claim must succeed");

            var saved = runtime.State.Snapshot();
            Require(TaskState.Status(saved, 5010007) == TaskState.TS_CLAIMED, "task must be persisted as claimed");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>功能锁写进 logic[26] 并回 mid=15。</summary>
    private static void LockStatusFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var frames = Run(runtime, (146, Wire.Vi(1, 123456)));
            var mids = frames.Select(f => f.Mid).ToList();
            Require(mids.Contains(15), $"mid=15 missing, got [{string.Join(",", mids)}]");
            var saved = runtime.State.Snapshot();
            Require(saved.Map("logic").Int("26") == 123456, $"logic[26]={saved.Map("logic").Int("26")}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>名片请求回 mid=196。</summary>
    private static void PlayerCardFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var frames = Run(runtime, (195, Wire.Vi(1, 0)));
            // frames[0] 是握手应答 mid=2，业务应答从下标 1 开始。
            Require(frames.Count == 2, $"expected hello + card, got [{string.Join(",", frames.Select(f => f.Mid))}]");
            Require(frames[1].Mid == 196, $"expected mid=196, got {frames[1].Mid}");
            var fields = Messages.ParsePairs(frames[1].Body);
            Require(Messages.Number(fields, 2) == 17179171, $"actor id mismatch: {Messages.Number(fields, 2)}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>--save 0：任何任务请求都只回 OpResult，不写状态。</summary>
    private static void NoSaveStaysStateless()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock, save: false);
            var before = PyJson.Dumps(runtime.State.Snapshot());

            foreach (var (mid, body) in new (int, byte[])[]
            {
                (40, Wire.Vi(1, 5010001)),
                (136, Wire.Vi(1, 1)),
                (184, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 5))),
                (146, Wire.Vi(1, 7))
            })
            {
                var frames = Run(runtime, (mid, body));
                var business = frames.Skip(1).ToArray();
                Require(business.Length == 1 && business[0].Mid == 10,
                    $"mid={mid} under --save 0 must answer one OpResult, got [{string.Join(",", frames.Select(f => f.Mid))}]");
            }
            Require(PyJson.Dumps(runtime.State.Snapshot()) == before, "--save 0 must not mutate state");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// <c>mid=136</c> 一键领取：先推进足够的日常，再一次性领完，
    /// 应答里必须有 <c>mid=23(source=9)</c> 且 <c>5010010</c> 被连锁领取。
    /// </summary>
    private static void ClaimAllFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            // 把周期键退到昨天，让 mid=37 触发一次真实的跨日登录（EV=0 → 5010001）。
            runtime.State.Mutate(d => { d["taskDay"] = 20261120L; d["taskWeek"] = 20261116L; }, true);
            // 用真实协议凑出 3 个已完成的日常：
            //   mid=37 登录 → EV=0 → 5010001
            //   mid=184 互动 5 次 → EV=3 → 5010007
            //   mid=58 钻石买精力 → EV=17 → 5010003
            Run(runtime, (37, []));
            Run(runtime, (184, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 5))));
            Run(runtime, (58, Wire.Cat(Wire.Vi(1, ActorLevelTable.ItemDiamond), Wire.Vi(2, 1), Wire.Vi(3, ActorLevelTable.ItemStamina))));
            var before = runtime.State.Snapshot();
            Require(TaskState.Status(before, 5010001) == TaskState.TS_DONE, $"5010001 status={TaskState.Status(before, 5010001)}");
            Require(TaskState.Status(before, 5010007) == TaskState.TS_DONE, $"5010007 status={TaskState.Status(before, 5010007)}");
            Require(TaskState.Status(before, 5010003) == TaskState.TS_DONE, $"5010003 status={TaskState.Status(before, 5010003)}");

            var frames = Run(runtime, (136, Wire.Vi(1, TaskCfg.FT_DAILY)));
            var mids = frames.Skip(1).Select(f => f.Mid).ToList();
            Require(mids.Contains(23), $"mid=23 missing, got [{string.Join(",", mids)}]");
            Require(mids[^1] == 10, "last frame must be OpResult");
            var saved = runtime.State.Snapshot();
            Require(TaskState.Status(saved, 5010010) == TaskState.TS_CLAIMED,
                $"5010010 should chain-claim, status={TaskState.Status(saved, 5010010)}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary><c>mid=179</c>（id=19 换副官）推进 <c>EV=19</c> 对应的计数。</summary>
    private static void PosterChangeFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var frames = Run(runtime, (179, Wire.Cat(Wire.Vi(1, 19), Wire.Vi(2, 2))));
            var mids = frames.Skip(1).Select(f => f.Mid).ToList();
            Require(mids.Contains(16), $"mid=16 missing, got [{string.Join(",", mids)}]");
            var saved = runtime.State.Snapshot();
            // 42202 是「更换副官」任务的计数 id（CountEventType=19）。
            Require(TaskState.Count(saved, 42202) == 2, $"count 42202={TaskState.Count(saved, 42202)}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary><c>mid=93</c> 买等级 → <c>mid=181</c> 浏览 → <c>mid=91</c> 领奖（保持勋章槽位与 ItemSource=20）。</summary>
    private static void BattlePassFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var medalId = TaskCfg.MedalItems.First();
            runtime.State.Mutate(d =>
            {
                ItemLedger.AddItem(d, medalId, 1, track: false);
                ItemLedger.SetMedalPos(d, medalId, 2);
            }, save: true);

            var view = Run(runtime, (181, []));
            var view15 = view.Skip(1).Where(f => f.Mid == 15).ToArray();
            Require(view15.Length > 0, "mid=181 must echo logic increment");
            var viewLogic = Messages.ParseMid15(view15[0].Body).Map("logic");
            Require(viewLogic.Int("15") == BattlePassService.CurrentSeason, "mid=181 must sync logic[15]=40004");
            Require(runtime.State.Snapshot().Map("logic").Int("210") == 1, "logic[210] must be set");

            var buy = Run(runtime, (93, Wire.Cat(Wire.Vi(1, 2), Wire.Vi(2, 200))));
            Require(buy.Skip(1).Any(f => f.Mid == 15), "mid=93 must report the new level");
            var level = runtime.State.Snapshot().Map("logic").Int("17", 1);
            Require(level == 3, $"battle pass level={level}, expected 3");

            var claim = Run(runtime, (91, []));
            var mids = claim.Skip(1).Select(f => f.Mid).ToList();
            Require(mids.Contains(23), $"mid=91 must grant rewards, got [{string.Join(",", mids)}]");
            var m23 = claim.Skip(1).First(f => f.Mid == 23);
            Require(Messages.Number(Messages.ParsePairs(m23.Body), 1) == Consts.SRC_BATTLEPASS,
                "mid=91 mid=23 must use ItemSource=20");
            var m12 = claim.Skip(1).First(f => f.Mid == 12);
            var keptMedalPos = Wire.Walk(m12.Body)
                .Where(f => f.Number == 2 && f.Type == 2)
                .Select(f => Messages.ParsePairs(f.Bytes))
                .FirstOrDefault(p => Messages.Number(p, 1) == (ulong)medalId);
            Require(keptMedalPos is not null && Messages.Number(keptMedalPos, 4) == 2,
                "mid=91 mid=12 must retain equipped medal slot f4");
            Require(runtime.State.Snapshot().Map("logic").Int("18") == 3, "basic reward claimed level must advance to 3");
        }
        finally { Cleanup(dir); }
    }

    /// <summary><c>mid=142</c> 领七日挑战里程碑：先给足积分道具 1003。</summary>
    private static void SevenDayFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            runtime.State.Mutate(d => d.Map("items")["1003"] = new List<object?> { 250L, Consts.DEFAULT_ITEM_EXPIRY }, true);

            var frames = Run(runtime, (142, Wire.Cat(Wire.Vi(1, 10004), Wire.Vi(2, 0))));
            var mids = frames.Skip(1).Select(f => f.Mid).ToList();
            Require(mids.Contains(23), $"seven-day reward missing mid=23, got [{string.Join(",", mids)}]");
            Require(mids.Contains(147), "seven-day reward must report the new milestone index via mid=147");
            // 250 分跨过 100、200 两档。
            Require(TaskState.SevenDayIndex(runtime.State.Snapshot()) == 2,
                $"seven day index={TaskState.SevenDayIndex(runtime.State.Snapshot())}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary><c>mid=159</c> 进教学关 → <c>mid=160</c> 通关结算。</summary>
    private static void TrainingFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            Run(runtime, (159, Wire.Vi(1, 330101)));
            var frames = Run(runtime, (160, Wire.Cat(Wire.Vi(1, 1),
                Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])), Wire.Ld(3, Utf8.Encode("9000_330101_1")))));
            var mids = frames.Skip(1).Select(f => f.Mid).ToList();
            Require(mids[^1] == 10, $"last frame must be OpResult, got [{string.Join(",", mids)}]");
            var saved = runtime.State.Snapshot();
            Require(saved.Map("levels").Get("330101") is List<object?> rec && J.Truth(rec[0]),
                "training level must be persisted as passed");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// 登录回放补丁：存档带任务状态时，<c>mid=16</c> 必须被重建成 <c>isAll=1</c> 的真实快照，
    /// 而不是回放抓包那一刻的 173 条静态 status=1。
    /// </summary>
    private static void LoginMid16Flow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            // mid=37 触发登录帧组下发。
            var frames = Run(runtime, (37, []));
            var push = frames.Where(f => f.Mid == 16).ToArray();
            Require(push.Length > 0, $"login push must contain mid=16, got [{string.Join(",", frames.Select(f => f.Mid))}]");
            var fields = Messages.ParsePairs(push[0].Body);
            Require(Messages.Number(fields, 1) == 1, $"login mid=16 must be isAll=1, got {Messages.Number(fields, 1)}");
            // 存档里已有真实任务状态，必须至少带一条 MSG_TaskInfo(f2)。
            Require(push[0].Body.Length > 4, "login mid=16 must carry task entries");
        }
        finally { Cleanup(dir); }
    }

    /// <summary><c>mid=197</c>：名片背景写入 <c>props["23"]</c>。</summary>
    private static void PlayerCardBackgroundFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var frames = Run(runtime, (197, Wire.Vi(1, 42)));
            Require(frames.Skip(1).Any(f => f.Mid == 11), "mid=197 must echo a mid=11 increment");
            Require(runtime.State.Snapshot().Map("props").Int("23") == 42, "props[23] must persist the background");
        }
        finally { Cleanup(dir); }
    }

    /// <summary><c>mid=182</c>：没有遗留赛季邮件时只回 OpResult(182)。</summary>
    private static void BattlePassMailFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var frames = Run(runtime, (182, []));
            var business = frames.Skip(1).ToArray();
            Require(business.Length == 1 && business[0].Mid == 10,
                $"mid=182 must answer one OpResult, got [{string.Join(",", frames.Select(f => f.Mid))}]");
            var op = Messages.ParsePairs(business[0].Body);
            Require(Messages.Number(op, 1) == 182 && Messages.Number(op, 2) == 0,
                "mid=182 must answer OpResult(182, 0)");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// W14：未激活存档先走 <c>mid=6</c> 不应激活任务，再经 <c>mid=146</c> 激活并推送 <c>mid=16(isAll=1)</c>，
    /// 随后可领 <c>5010001</c>，同日再次 <c>mid=37</c> 登录保持幂等。
    /// </summary>
    private static void ActivateViaLockStatusAndClaimFlow()
    {
        var dir = CreateArea(SeededState(activate: false));
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            Run(runtime, (6, []));
            Require(!TaskService.IsActive(runtime.State.Snapshot()),
                "mid=6 on untouched save must not activate tasks");

            var lockFrames = Run(runtime, (146, Wire.Vi(1, 123456)));
            var lockMid16 = lockFrames.Where(f => f.Mid == 16).ToArray();
            Require(lockMid16.Length == 1, $"mid=146 activation must emit one mid=16, got {lockMid16.Length}");
            var snap1 = DecodeMid16(lockMid16[0].Body);
            Require(snap1.IsAll, "activation mid=16 must have isAll=1");
            Require(snap1.Tasks.GetValueOrDefault(5010001) == TaskState.TS_DONE,
                $"mid=16 5010001={snap1.Tasks.GetValueOrDefault(5010001)}");
            Require(snap1.Counts.GetValueOrDefault(10001) == 1 && snap1.Counts.GetValueOrDefault(20001) == 1,
                $"mid=16 counts 10001={snap1.Counts.GetValueOrDefault(10001)}, 20001={snap1.Counts.GetValueOrDefault(20001)}");

            var claimFrames = Run(runtime, (40, Wire.Vi(1, 5010001)));
            var claimMids = claimFrames.Select(f => f.Mid).ToList();
            Require(claimMids.Contains(23), $"claim 5010001 missing mid=23, got [{string.Join(",", claimMids)}]");
            var op = Messages.ParsePairs(claimFrames[^1].Body);
            Require(Messages.Number(op, 1) == 40 && Messages.Number(op, 2) == 0,
                $"claim 5010001 OpResult=({Messages.Number(op, 1)}, {Messages.Number(op, 2)})");

            var relogFrames = Run(runtime, (37, []));
            var relogMid16 = relogFrames.First(f => f.Mid == 16);
            var snap2 = DecodeMid16(relogMid16.Body);
            Require(snap2.IsAll && snap2.Tasks.GetValueOrDefault(5010001) == TaskState.TS_CLAIMED,
                "same-day relogin mid=16 must preserve TS_CLAIMED");
            Require(snap2.Counts.GetValueOrDefault(10001) == 1 && snap2.Counts.GetValueOrDefault(20001) == 1,
                "same-day relogin must keep 10001=1 and 20001=1");

            var saved = runtime.State.Snapshot();
            Require(TaskState.Status(saved, 5010001) == TaskState.TS_CLAIMED, "saved 5010001 must stay claimed");
            Require(TaskState.Count(saved, 20001) == 1, $"saved 20001={TaskState.Count(saved, 20001)}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// W15：跨 05:00 边界连续登录 3 天（含在线跨日触发 <c>mid=184</c> 与次日重登 <c>mid=37</c>），
    /// 推进周常 <c>5020001</c> 至可领并通过 <c>mid=40</c> 成功领取。
    /// </summary>
    private static void WeeklyThreeDayLoginFlow()
    {
        var dir = CreateArea(SeededState(activate: false));
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-19T14:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            Run(runtime, (146, Wire.Vi(1, 1)));
            var d1 = runtime.State.Snapshot();
            Require(TaskState.Count(d1, 20001) == 1 && TaskState.Status(d1, 5020001) == TaskState.TS_ACTIVE,
                "day 1 must start weekly 5020001 at 1/3");

            // 次日 05:00 在线互动：不重登也应触发跨日重置 + 当日登录计数。
            clock.UtcNow = DateTimeOffset.Parse("2026-11-20T05:00:00+08:00");
            var day2Frames = Run(runtime, (184, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 1))));
            var day2Mid16 = DecodeMid16(day2Frames.First(f => f.Mid == 16).Body);
            Require(day2Mid16.IsAll && day2Mid16.Counts.GetValueOrDefault(20001) == 2,
                $"day 2 mid=16 must full-sync with 20001=2, isAll={day2Mid16.IsAll}, 20001={day2Mid16.Counts.GetValueOrDefault(20001)}");

            // 第三天重登：周常 20001=3 -> TS_DONE。
            clock.UtcNow = DateTimeOffset.Parse("2026-11-21T06:00:00+08:00");
            var day3Frames = Run(runtime, (37, []));
            var day3Mid16 = DecodeMid16(day3Frames.First(f => f.Mid == 16).Body);
            Require(day3Mid16.IsAll && day3Mid16.Tasks.GetValueOrDefault(5020001) == TaskState.TS_DONE,
                $"day 3 mid=16 must mark 5020001 TS_DONE, got {day3Mid16.Tasks.GetValueOrDefault(5020001)}");

            var beforeClaim = runtime.State.Snapshot();
            var item8Before = ItemLedger.Count(beforeClaim, 8);
            var weeklyPtsBefore = ItemLedger.Count(beforeClaim, TaskCfg.ITEM_WEEKLY_POINT);

            var claimFrames = Run(runtime, (40, Wire.Vi(1, 5020001)));
            var op = Messages.ParsePairs(claimFrames[^1].Body);
            Require(Messages.Number(op, 1) == 40 && Messages.Number(op, 2) == 0, "weekly 5020001 claim OpResult=0");
            Require(claimFrames.Any(f => f.Mid == 23), "weekly 5020001 claim must emit mid=23");

            var afterClaim = runtime.State.Snapshot();
            Require(TaskState.Status(afterClaim, 5020001) == TaskState.TS_CLAIMED, "5020001 must be claimed");
            Require(ItemLedger.Count(afterClaim, 8) == item8Before + 3, "5020001 grants item 8 x3");
            Require(ItemLedger.Count(afterClaim, TaskCfg.ITEM_WEEKLY_POINT) == weeklyPtsBefore + 40,
                "5020001 grants 40 weekly points");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// W16：在线跨 05:00 后直接走 <c>mid=58</c>（钻石买体力）：
    /// 必须补发前一日未领日常邮件、清零日活跃点 <c>logic[13]</c>、计入今日登录并推送 <c>mid=16(isAll=1)</c>。
    /// </summary>
    private static void OnlineRolloverViaEnergyPurchaseFlow()
    {
        var dir = CreateArea(SeededState(activate: false));
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-20T22:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            Run(runtime, (146, Wire.Vi(1, 1)));
            runtime.State.Mutate(d =>
            {
                d.Map("logic")["13"] = 10L;
                d.Map("items")[TaskCfg.ITEM_DAILY_POINT.ToString(CultureInfo.InvariantCulture)] =
                    new List<object?> { 30L, Consts.DEFAULT_ITEM_EXPIRY };
            }, true);
            var dailyMailsBefore = runtime.Mail.Load().Cast<OrderedMap>()
                .Count(m => m.Int("mailId") == TaskService.MAIL_DAILY);

            clock.UtcNow = DateTimeOffset.Parse("2026-11-21T05:00:00+08:00");
            var buyFrames = Run(runtime, (58, Wire.Cat(
                Wire.Vi(1, ActorLevelTable.ItemDiamond),
                Wire.Vi(2, 1),
                Wire.Vi(3, ActorLevelTable.ItemStamina))));

            var mid16s = buyFrames.Where(f => f.Mid == 16).ToArray();
            Require(mid16s.Length == 1, $"mid=58 rollover must emit mid=16, got {mid16s.Length}");
            var snap = DecodeMid16(mid16s[0].Body);
            Require(snap.IsAll, "rollover mid=16 must have isAll=1");
            Require(snap.Counts.GetValueOrDefault(10001) == 1 && snap.Counts.GetValueOrDefault(20001) == 2,
                $"rollover counts 10001={snap.Counts.GetValueOrDefault(10001)}, 20001={snap.Counts.GetValueOrDefault(20001)}");
            Require(snap.Tasks.GetValueOrDefault(5010001) == TaskState.TS_DONE,
                $"rollover 5010001={snap.Tasks.GetValueOrDefault(5010001)}");

            var dailyMailsAfter = runtime.Mail.Load().Cast<OrderedMap>()
                .Count(m => m.Int("mailId") == TaskService.MAIL_DAILY);
            Require(dailyMailsAfter == dailyMailsBefore + 1,
                $"yesterday unclaimed daily must be mailed (before={dailyMailsBefore}, after={dailyMailsAfter})");

            var saved = runtime.State.Snapshot();
            Require(TaskState.Day(saved) == 20261121 && TaskState.LoginDay(saved) == 20261121, "day keys updated");
            Require(saved.Map("logic").Int("13") == 1,
                $"logic[13] must reset from 10 to 0 then increment to 1 on buy, got {saved.Map("logic").Int("13")}");
            Require(ItemLedger.Count(saved, TaskCfg.ITEM_DAILY_POINT) == 0,
                $"daily points must reset to 0, got {ItemLedger.Count(saved, TaskCfg.ITEM_DAILY_POINT)}");
            Require(TaskState.Count(saved, 10001) == 1 && TaskState.Count(saved, 20001) == 2, "login counts persisted");
            Require(TaskState.Status(saved, 5010001) == TaskState.TS_DONE, "today 5010001 done");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// W17：拥有 300008 载具时登录重算标记 <c>5034009</c> 可领；单领/全领必须实时推送 <c>mid=16 count 30001</c>，
    /// 满 10 次后解锁并可领 <c>5030001</c>；失败请求返回 30002/30003/22014 而非 OpResult 2。
    /// </summary>
    private static void VehicleAndAchievementCounterFlow()
    {
        var state = SeededState();
        PlayerState.AddVehicle(state, 300008, out _);
        state.Map("props")["8"] = 60L;
        var dir = CreateArea(state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            // 1) 登录 mid=37：EvaluateAll 应把 5034009 推进到 TS_DONE。
            var loginFrames = Run(runtime, (37, []));
            var loginMid16 = DecodeMid16(loginFrames.First(f => f.Mid == 16).Body);
            Require(loginMid16.Tasks.GetValueOrDefault(5034009) == TaskState.TS_DONE,
                $"login mid=16 5034009={loginMid16.Tasks.GetValueOrDefault(5034009)}");

            // 2) 单领 5034009：回包顺序 mid=23(src=9) -> mid=12 -> mid=16(含 count 30001=1) -> mid=10(40,0)。
            var claimVehicleFrames = Run(runtime, (40, Wire.Vi(1, 5034009)));
            var biz1 = claimVehicleFrames.SkipWhile(f => f.Mid != 23).ToArray();
            Require(biz1.Length == 4 && biz1.Select(f => f.Mid).SequenceEqual([23, 12, 16, 10]),
                $"unexpected claim frame order: [{string.Join(",", claimVehicleFrames.Select(f => f.Mid))}]");
            var delta1 = DecodeMid16(biz1[2].Body);
            Require(!delta1.IsAll && delta1.Tasks.GetValueOrDefault(5034009) == TaskState.TS_CLAIMED,
                "mid=16 delta must mark 5034009 claimed");
            Require(delta1.Counts.GetValueOrDefault(30001) == 1,
                $"mid=16 delta must include count 30001=1, got {delta1.Counts.GetValueOrDefault(30001)}");

            // 3) 再领 9 个成就（5032001..5032009），第 10 个领完后 mid=16 实时推送 30001=10 且 5030001=TS_DONE。
            for (ulong tid = 5032001; tid <= 5032008; tid++)
                Run(runtime, (40, Wire.Vi(1, tid)));
            var tenthFrames = Run(runtime, (40, Wire.Vi(1, 5032009)));
            var tenthMid16 = DecodeMid16(tenthFrames.Last(f => f.Mid == 16).Body);
            Require(tenthMid16.Counts.GetValueOrDefault(30001) == 10,
                $"10th claim mid=16 count 30001={tenthMid16.Counts.GetValueOrDefault(30001)}");
            Require(tenthMid16.Tasks.GetValueOrDefault(5030001) == TaskState.TS_DONE,
                $"10th claim mid=16 5030001={tenthMid16.Tasks.GetValueOrDefault(5030001)}");

            // 4) 单领 5030001 成功。
            var mFrames = Run(runtime, (40, Wire.Vi(1, 5030001)));
            var mOp = Messages.ParsePairs(mFrames[^1].Body);
            Require(Messages.Number(mOp, 1) == 40 && Messages.Number(mOp, 2) == 0,
                $"5030001 claim OpResult=({Messages.Number(mOp, 1)}, {Messages.Number(mOp, 2)})");
            Require(TaskState.Status(runtime.State.Snapshot(), 5030001) == TaskState.TS_CLAIMED,
                "5030001 must be persisted claimed");

            // 5) 一键领取（task_types=[3, 4]）领完剩余成就并推实时 count 30001 进 mid=16。
            var allFrames = Run(runtime, (136, Wire.Ld(3, Wire.Pack([3UL, 4UL]))));
            var allMid16 = DecodeMid16(allFrames.Last(f => f.Mid == 16).Body);
            var afterAll = runtime.State.Snapshot();
            var claimedAch = TaskCfg.OfFunction(TaskCfg.FT_ACHIEVEMENT)
                .Count(t => TaskState.Status(afterAll, t.Id) == TaskState.TS_CLAIMED);
            Require(claimedAch >= 13 && allMid16.Counts.GetValueOrDefault(30001) == claimedAch
                && TaskState.Count(afterAll, 30001) == claimedAch,
                $"mid=136 mid=16 count 30001={allMid16.Counts.GetValueOrDefault(30001)}, claimed={claimedAch}");

            // 6) 失败 OpResult 校验：空一键领取=22014，已领=30002，未达标=30003（绝非 2 敏感词）。
            var emptyAll = Run(runtime, (136, Wire.Ld(3, Wire.Pack([3UL, 4UL]))));
            Require(Messages.Number(Messages.ParsePairs(emptyAll[^1].Body), 2) == 22014,
                "empty mid=136 must return 22014");
            var dupClaim = Run(runtime, (40, Wire.Vi(1, 5034009)));
            Require(Messages.Number(Messages.ParsePairs(dupClaim[^1].Body), 2) == 30002,
                "already claimed mid=40 must return 30002");
            var unmetClaim = Run(runtime, (40, Wire.Vi(1, 5034010)));
            Require(Messages.Number(Messages.ParsePairs(unmetClaim[^1].Body), 2) == 30003,
                "unmet mid=40 must return 30003");
        }
        finally { Cleanup(dir); }
    }

    private static ServerRuntime CreateStageRuntime(string dataDir, IClock clock)
    {
        var opts = Options.Parse([
            "--data-dir", dataDir,
            "--capture-dir", captureDir,
            "--rng-seed", "20261111",
            "--save", "1",
            "--tutorial-reward", "1",
            "--tutorial-team", "0",
            "--sweep-settle", "1",
            "--battle-mids", ""
        ]);
        return new(opts, clock, new Log(null, clock, TextWriter.Null));
    }

    private static byte[] ExitLevelReq(string guid, bool ok, long[]? stars = null, long kill = 3, (long Job, long Count)[]? killByJob = null)
    {
        var parts = new List<byte[]>
        {
            Wire.Vi(1, ok ? 1UL : 0UL),
            Wire.Ld(2, Wire.Pack((stars ?? [1, 1, 1]).Select(x => (ulong)x))),
            Wire.Vi(3, (ulong)kill),
            Wire.Ld(4, Utf8.Encode(guid))
        };
        if (killByJob is not null)
            foreach (var (job, cnt) in killByJob)
                parts.Add(Wire.Ld(5, Wire.Cat(Wire.Vi(1, (ulong)job), Wire.Vi(2, (ulong)cnt))));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// W18：<c>mid=179 Clt_G_TaskEventCount</c> 仅放行白名单事件（3/18/19/21），
    /// 未知事件或服务端权威事件（如 7 抽卡、0 登录、999 未知）绝不污染 <c>EV=3 (10007)</c>。
    /// </summary>
    private static void TaskEventCountWhitelistFlow()
    {
        var state = SeededState();
        state["taskLoginDay"] = 20261121L;
        var dir = CreateArea(state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            // 1) 非白名单事件（7=Raffle, 0=Login, 20=Dispatch, 999=Invalid）只回 OpResult(179,0)，不发 mid=16、不污染 10001/10007/30301。
            foreach (var blocked in new[] { 0L, 7L, 20L, 999L })
            {
                var blockedFrames = Run(runtime, (179, Wire.Cat(Wire.Vi(1, (ulong)blocked), Wire.Vi(2, 5))));
                var biz = blockedFrames.Skip(1).ToArray();
                Require(biz.Length == 1 && biz[0].Mid == 10,
                    $"blocked mid=179 event {blocked} must only emit OpResult, got [{string.Join(",", biz.Select(f => f.Mid))}]");
            }
            var afterBlocked = runtime.State.Snapshot();
            Require(TaskState.Count(afterBlocked, 10001) == 0 && TaskState.Count(afterBlocked, 10007) == 0 && TaskState.Count(afterBlocked, 30301) == 0,
                $"blocked mid=179 events polluted counts: 10001={TaskState.Count(afterBlocked, 10001)}, 10007={TaskState.Count(afterBlocked, 10007)}, 30301={TaskState.Count(afterBlocked, 30301)}");

            // 2) 白名单事件（3=Talk, 18=UseMedal, 21=ChangeNickname）正确推进计数并裁剪过大增量。
            var talkFrames = Run(runtime, (179, Wire.Cat(Wire.Vi(1, TaskCfg.EV_CHARACTER_TALK), Wire.Vi(2, 5))));
            Require(talkFrames.Any(f => f.Mid == 16), "allowed EV=3 via mid=179 must emit mid=16");
            var medalFrames = Run(runtime, (179, Wire.Cat(Wire.Vi(1, TaskCfg.EV_USE_MEDAL), Wire.Vi(2, 1))));
            Require(medalFrames.Any(f => f.Mid == 16), "allowed EV=18 via mid=179 must emit mid=16");
            var nickFrames = Run(runtime, (179, Wire.Cat(Wire.Vi(1, TaskCfg.EV_CHANGE_NICKNAME), Wire.Vi(2, 9999))));
            Require(nickFrames.Any(f => f.Mid == 16), "allowed EV=21 via mid=179 must emit mid=16");

            var saved = runtime.State.Snapshot();
            Require(TaskState.Count(saved, 10007) == 5 && TaskState.Status(saved, 5010007) == TaskState.TS_DONE,
                $"mid=179 EV=3 expected 10007=5, got {TaskState.Count(saved, 10007)}");
            Require(TaskState.Count(saved, 42201) == 1 && TaskState.Status(saved, 5224004) == TaskState.TS_DONE,
                $"mid=179 EV=18 expected 42201=1, got {TaskState.Count(saved, 42201)}");
            Require(TaskState.Count(saved, 42203) == TaskTracker.MaxClientEventCountPerReport,
                $"mid=179 EV=21 must clamp count to {TaskTracker.MaxClientEventCountPerReport}, got {TaskState.Count(saved, 42203)}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// W19：<c>EV_ENTER_LEVEL_TYPE (28)</c> 进耀斑关（610101, chapterType=4）立即推进 501105/501204，
    /// 通关 <c>mid=20</c> 不双算；战败退出仍计 1 次；扫荡 <c>mid=63</c> x3 推进 +3。
    /// </summary>
    private static void EnterLevelTypeFlow()
    {
        var state = SeededState();
        state.Map("props")["8"] = 60L;
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        state["teams"] = new OrderedMap
        {
            ["0"] = Teams.ToRecord(new Teams.TeamInfo { Index = 0, Name = "队伍1", Icon = 101, UnitIds = [100001L] })
        };
        var dir = CreateArea(state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateStageRuntime(dir, clock);

            // 1) 同会话内 mid=19 进耀斑关 610101 后立即下发 mid=16（在 mid=20 到来前），501105=1, 501204=1, 5301105=TS_DONE；
            //    随后的 mid=20 通关结算不得重复计入 EV=28（501105 保持 1，不得变成 2）。
            var enterAndClear = Run(runtime,
                (19, Wire.Cat(Wire.Vi(1, 610101), Wire.Vi(2, 0), Wire.Vi(3, 2))),
                (20, ExitLevelReq("17179171_610101_1", ok: true, stars: [1, 1, 1])));
            var enterMid16Idx = enterAndClear.FindIndex(f => f.Mid == 16);
            var exitOpIdx = enterAndClear.FindIndex(f => f.Mid == 10 && Messages.Number(Messages.ParsePairs(f.Body), 1) == 20);
            Require(enterMid16Idx >= 0 && exitOpIdx > enterMid16Idx, "mid=19 enter flare level must push mid=16 before mid=20 settles");
            var snap16 = DecodeMid16(enterAndClear[enterMid16Idx].Body);
            Require(snap16.Counts.GetValueOrDefault(501105) == 1 && snap16.Counts.GetValueOrDefault(501204) == 1,
                $"mid=19 must push 501105=1 and 501204=1, got {snap16.Counts.GetValueOrDefault(501105)}/{snap16.Counts.GetValueOrDefault(501204)}");
            Require(snap16.Tasks.GetValueOrDefault(5301105) == TaskState.TS_DONE,
                $"mid=19 must mark 5301105 TS_DONE, got {snap16.Tasks.GetValueOrDefault(5301105)}");
            var afterClear = runtime.State.Snapshot();
            Require(TaskState.Count(afterClear, 501105) == 1 && TaskState.Count(afterClear, 501204) == 1,
                $"clear after mid=19 must not double-count EV=28, got {TaskState.Count(afterClear, 501105)}/{TaskState.Count(afterClear, 501204)}");

            // 2) 再进一次 610101 后战败/撤退（ok=false），进关即算 1 次 -> 2。
            Run(runtime,
                (19, Wire.Cat(Wire.Vi(1, 610101), Wire.Vi(2, 0), Wire.Vi(3, 2))),
                (20, ExitLevelReq("17179171_610101_2", ok: false, stars: [0, 0, 0])));
            var afterFail = runtime.State.Snapshot();
            Require(TaskState.Count(afterFail, 501105) == 2 && TaskState.Count(afterFail, 501204) == 2,
                $"retreat/fail after mid=19 must still count enter once -> 2, got {TaskState.Count(afterFail, 501105)}");

            // 3) 扫荡 610101 x3（不经过 mid=19）推进 +3 -> 5。
            Run(runtime, (63, Wire.Cat(Wire.Vi(1, 610101), Wire.Vi(2, 0), Wire.Vi(3, 3))));
            var afterSweep = runtime.State.Snapshot();
            Require(TaskState.Count(afterSweep, 501105) == 5 && TaskState.Count(afterSweep, 501204) == 5,
                $"sweep x3 must advance EV=28 to 5, got {TaskState.Count(afterSweep, 501105)}/{TaskState.Count(afterSweep, 501204)}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// W20：<c>mid=20 Clt_G_ExitLevel</c> 携带 <c>f5 kill_count_by_job</c> 推进 <c>EV=31 (404306)</c>，
    /// 仅累计 <c>job=5</c>（载具）并在满 120 后解锁领取战令 40004 赛季任务 <c>5104306</c>。
    /// </summary>
    private static void KillMonsterByJobWireFlow()
    {
        var state = SeededState();
        state.Map("props")["8"] = 60L;
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        state["teams"] = new OrderedMap
        {
            ["0"] = Teams.ToRecord(new Teams.TeamInfo { Index = 0, Name = "队伍1", Icon = 101, UnitIds = [100001L] })
        };
        var dir = CreateArea(state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateStageRuntime(dir, clock);

            // 1) 首场胜利携带 job=5 x60、job=2 x20 -> 404306=60，mid=16 同步该计数。
            var run1 = Run(runtime,
                (19, Wire.Cat(Wire.Vi(1, 610101), Wire.Vi(2, 0), Wire.Vi(3, 2))),
                (20, ExitLevelReq("17179171_610101_1", ok: true, stars: [1, 1, 1], kill: 80, killByJob: [(5, 60), (2, 20)])));
            var m16_1 = DecodeMid16(run1.Last(f => f.Mid == 16).Body);
            Require(m16_1.Counts.GetValueOrDefault(404306) == 60,
                $"mid=16 must sync 404306=60, got {m16_1.Counts.GetValueOrDefault(404306)}");

            // 2) 战败局携带 job=5 x10 不得计入击杀。
            Run(runtime,
                (19, Wire.Cat(Wire.Vi(1, 610101), Wire.Vi(2, 0), Wire.Vi(3, 2))),
                (20, ExitLevelReq("17179171_610101_2", ok: false, stars: [0, 0, 0], kill: 10, killByJob: [(5, 10)])));
            Require(TaskState.Count(runtime.State.Snapshot(), 404306) == 60,
                "failed battle must not increment EV=31");

            // 3) 第二场胜利再击杀 60 辆载具 -> 404306=120，5104306=TS_DONE，通过 mid=40 领取 200 战令经验。
            var run2 = Run(runtime,
                (19, Wire.Cat(Wire.Vi(1, 610101), Wire.Vi(2, 0), Wire.Vi(3, 2))),
                (20, ExitLevelReq("17179171_610101_3", ok: true, stars: [1, 1, 1], kill: 60, killByJob: [(5, 60)])));
            var m16_2 = DecodeMid16(run2.Last(f => f.Mid == 16).Body);
            Require(m16_2.Counts.GetValueOrDefault(404306) == 120 && m16_2.Tasks.GetValueOrDefault(5104306) == TaskState.TS_DONE,
                $"120 vehicle kills must mark 5104306 TS_DONE, got cnt={m16_2.Counts.GetValueOrDefault(404306)}, st={m16_2.Tasks.GetValueOrDefault(5104306)}");

            var claim = Run(runtime, (40, Wire.Vi(1, 5104306)));
            var op = Messages.ParsePairs(claim[^1].Body);
            Require(Messages.Number(op, 1) == 40 && Messages.Number(op, 2) == 0, "claim 5104306 must succeed");
            var saved = runtime.State.Snapshot();
            Require(TaskState.Status(saved, 5104306) == TaskState.TS_CLAIMED && BattlePassService.Level(saved) == 3,
                $"5104306 claim must grant 200 bp exp (lv 1->3), lv={BattlePassService.Level(saved)}");
        }
        finally { Cleanup(dir); }
    }

    /// <summary>
    /// W21：回归真实客户端复用池化 <c>MSG_Clt_G_TaskClaimAll</c> 导致的残留字段问题：
    /// 先领活动（<c>f1=7, f2=10004</c>）后，后续军旅成就（<c>f1=7/1/5, f2=10004, f3=[3,4]</c>）、
    /// 每日（<c>f1=1, f2=10004</c>）、每周（<c>f1=2, f2=10004</c>）、战令（<c>f1=5, f2=10004</c>）、
    /// 耀斑每日（<c>f1=8, f2=10004</c>）都必须正确走普通任务一键领取，而个人剧情活动（<c>f1=12, f2=60002</c>）
    /// 与纯活动请求（<c>f1=7, f2=10004</c>）仍走活动任务领取。
    /// </summary>
    private static void StalePooledClaimAllRoutingFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            runtime.State.Mutate(d =>
            {
                TaskService.Activate(d, clock.UtcNow);
                var st = TaskState.StatusMap(d, create: true);
                st["5221001"] = TaskState.TS_DONE; // 活动 10004 七日挑战
                st["5031004"] = TaskState.TS_DONE; // 军旅成就 (FT=3)
                st["5030001"] = TaskState.TS_DONE; // 成就里程碑 (FT=4)
                st["5010001"] = TaskState.TS_DONE; // 每日任务 (FT=1)
                st["5020001"] = TaskState.TS_DONE; // 每周任务 (FT=2)
                st["5104101"] = TaskState.TS_DONE; // 战令任务 (FT=5, 40004 赛季)
                st["5301101"] = TaskState.TS_DONE; // 耀斑每日 (FT=8)
                st["5401101"] = TaskState.TS_DONE; // 个人剧情活动 60002 (FT=12)
            }, true);

            // 1) 先通过活动一键领取（f1=7, f2=10004）领完七日挑战，模拟客户端池化对象写入 activityId=10004。
            var actFrames = Run(runtime, (136, Wire.Cat(Wire.Vi(1, TaskCfg.FT_ACTIVITY), Wire.Vi(2, 10004))));
            Require(Messages.Number(Messages.ParsePairs(actFrames[^1].Body), 2) == 0, "activity 10004 claim-all must succeed");

            // 2) 军旅成就一键领取：客户端只改 f3=[3,4]，保留残留 f1=7 与 f2=10004。
            var achFrames = Run(runtime, (136, Wire.Cat(
                Wire.Vi(1, TaskCfg.FT_ACTIVITY),
                Wire.Vi(2, 10004),
                Wire.Ld(3, Wire.Pack([3UL, 4UL])))));
            Require(Messages.Number(Messages.ParsePairs(achFrames[^1].Body), 2) == 0,
                $"achievement claim-all with stale f1=7/f2=10004 must succeed, rc={Messages.Number(Messages.ParsePairs(achFrames[^1].Body), 2)}");

            // 3) 每日 / 每周 / 战令 / 耀斑每日一键领取：客户端改 f1 并清空 f3，保留残留 f2=10004。
            foreach (var ft in new[] { TaskCfg.FT_DAILY, TaskCfg.FT_WEEKLY, TaskCfg.FT_BATTLEPASS, TaskCfg.FT_FLARE_DAILY })
            {
                var frames = Run(runtime, (136, Wire.Cat(Wire.Vi(1, (ulong)ft), Wire.Vi(2, 10004))));
                var rc = Messages.Number(Messages.ParsePairs(frames[^1].Body), 2);
                Require(rc == 0, $"claim-all ft={ft} with stale activityId=10004 must succeed, rc={rc}");
            }

            // 4) 个人剧情活动一键领取：f1=12 (FT_STORY_ACTIVITY), f2=60002, f3=[] 必须路由到活动领奖。
            var storyFrames = Run(runtime, (136, Wire.Cat(Wire.Vi(1, TaskCfg.FT_STORY_ACTIVITY), Wire.Vi(2, 60002))));
            Require(Messages.Number(Messages.ParsePairs(storyFrames[^1].Body), 2) == 0,
                "story activity 60002 claim-all (f1=12, f2=60002) must succeed");

            var saved = runtime.State.Snapshot();
            foreach (var tid in new[] { 5221001L, 5031004L, 5030001L, 5010001L, 5020001L, 5104101L, 5301101L, 5401101L })
                Require(TaskState.Status(saved, tid) == TaskState.TS_CLAIMED,
                    $"task {tid} must be TS_CLAIMED, got {TaskState.Status(saved, tid)}");
        }
        finally { Cleanup(dir); }
    }

    private static (bool IsAll, Dictionary<long, long> Tasks, Dictionary<long, long> Counts) DecodeMid16(byte[] body)
    {
        var isAll = false;
        var tasks = new Dictionary<long, long>();
        var counts = new Dictionary<long, long>();
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 0) isAll = f.NumberValue != 0;
            else if (f.Number == 2 && f.Type == 2)
            {
                var p = Messages.ParsePairs(f.Bytes);
                tasks[(long)Messages.Number(p, 1)] = (long)Messages.Number(p, 2);
            }
            else if (f.Number == 3 && f.Type == 2)
            {
                var p = Messages.ParsePairs(f.Bytes);
                counts[(long)Messages.Number(p, 1)] = (long)Messages.Number(p, 2);
            }
        }
        return (isAll, tasks, counts);
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { }
    }

    private sealed class MutableClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
    }

    /// <summary>预置全部上行帧、收集全部下行的双向流。</summary>
    private sealed class DuplexStream(byte[] input) : Stream
    {
        private readonly MemoryStream incoming = new(input);
        public MemoryStream Output { get; } = new();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => incoming.Length;
        public override long Position { get => incoming.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => incoming.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            incoming.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => Output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Output.WriteAsync(buffer, cancellationToken);
        public override void Flush() => Output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => Output.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { incoming.Dispose(); Output.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
