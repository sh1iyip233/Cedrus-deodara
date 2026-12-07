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
/// 战令（FunctionType=5）端到端与核心逻辑测试（BP1..BP10）：
/// 1:1 经验与周上限隔离、任务落盘重登、满级归零、日/周/季周期隔离、累计 30 个周常、
/// 仅活跃赛季过滤、Lv.30 载具解锁与 mid=13 增量/全量、切赛季邮件补发与 mid=182 领奖、
/// 三档直购防错与新档 mid=147 续期、扫荡/结算 EV=1 推进。
/// </summary>
internal static class BattlePassTests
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
            ("BP1 1:1 exp conversion, weekly cap isolation, and no virtual item leakage", ExpConversionAndCap),
            ("BP2 task claim battle pass exp persists across ServerRuntime reload", TaskExpPersistenceAcrossReload),
            ("BP3 MaxLevel 70 zeroes remainder exp and rejects mid=93 without charging diamonds", MaxLevelCapsAndRejectsBuy),
            ("BP4 cross-day resets 51041xx, Monday resets 51042xx + logic[14], season 51043xx kept", PeriodResets),
            ("BP5 claiming 30 weekly BP tasks advances CountDef 404308 and unlocks 5104310", WeeklyCountToSeasonTask),
            ("BP6 active season isolation evaluates and claims only 5104xxx tasks", ActiveSeasonIsolation),
            ("BP7 Lv30 advanced claim unlocks 300087 via mid=13, persists relogin, keeps baseline intact", Lv30VehicleUnlockFlow),
            ("BP8 season switch 40004->40005 mails unclaimed rewards and mid=182 claims items+vehicles", SeasonSwitchAndMailClaim),
            ("BP9 IAP tiers (8100101/8100102/8100103), guards, uncapped 1220001, and login mid=147 renewal", IapTiersAndMid147Renewal),
            ("BP10 LevelSettler SweepAsync and SettleAsync advance EV=1 P gold for 5104103", SweepAndSettleAdvanceEv1)
        ];
    }

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(OrderedMap state)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nld-bp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state, 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        File.Copy(Path.Combine(serverDir, "mails.json"), Path.Combine(dir, "mails.json"), true);
        File.Copy(Path.Combine(serverDir, "shop.json"), Path.Combine(dir, "shop.json"), true);
        if (File.Exists(Path.Combine(serverDir, "cultivation.json")))
            File.Copy(Path.Combine(serverDir, "cultivation.json"), Path.Combine(dir, "cultivation.json"), true);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static ServerRuntime CreateRuntime(
        string dataDir,
        IClock clock,
        long bpSeason = BattlePassService.CurrentSeason,
        bool tutorialReward = false,
        bool sweepSettle = false)
    {
        var opts = Options.Parse([
            "--data-dir", dataDir,
            "--capture-dir", captureDir,
            "--rng-seed", "20261111",
            "--save", "1",
            "--bp-season", Key(bpSeason),
            "--tutorial-reward", tutorialReward ? "1" : "0",
            "--tutorial-team", "0",
            "--sweep-settle", sweepSettle ? "1" : "0",
            "--battle-mids", ""
        ]);
        return new(opts, clock, new Log(null, clock, TextWriter.Null));
    }

    private static OrderedMap SeededState(bool activateTasks = true)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("items")["1"] = new List<object?> { 50000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["2"] = new List<object?> { 50000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["4"] = new List<object?> { 5000L, Consts.DEFAULT_ITEM_EXPIRY };
        if (activateTasks)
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

    private static List<(int Mid, byte[] Body)> Run(ServerRuntime runtime, params (int Mid, byte[] Body)[] requests)
    {
        var rc4 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        var parts = new List<byte[]> { HandshakeFrame(runtime.InitialSbox) };
        foreach (var (mid, body) in requests) parts.Add(ClientFrame(mid, body, rc4));
        using var stream = new DuplexStream(Wire.Cat(parts));
        new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:bp-test").GetAwaiter().GetResult();
        return ReadFrames(stream.Output);
    }

    private static (ulong Mid, ulong Rc) ParseOp(byte[] body)
    {
        var f = Messages.ParsePairs(body);
        return (Messages.Number(f, 1), Messages.Number(f, 2));
    }

    private static List<long> ExtractVehicleIdsFromMid13(byte[] body) =>
        Wire.Walk(body)
            .Where(f => f.Number == 3 && f.Type == 2)
            .Select(f => PlayerState.ParseVehicleId(f.Bytes))
            .ToList();

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    // =====================================================================
    // BP1: 1:1 经验折算、1220005/6 周上限 1600 截断、1220007/1 突破周上限、不进 items
    // =====================================================================
    private static void ExpConversionAndCap()
    {
        var data = SeededState();
        var r1 = BattlePassService.ApplyExpRewards(data,
            [(BattlePassService.ITEM_EXP_DAILY, 1000), (BattlePassService.ITEM_EXP_WEEKLY, 800)]);
        var logic = data.Map("logic");
        Require(r1.Gained == 1600 && r1.OldLevel == 1 && r1.NewLevel == 17,
            $"expected capped gained=1600 lv 1->17, got {r1}");
        Require(logic.Int("14") == 1600 && logic.Int("17") == 17 && logic.Int("20") == 0,
            $"unexpected logic state week={logic.Int("14")} lv={logic.Int("17")} rem={logic.Int("20")}");

        var r2 = BattlePassService.ApplyExpRewards(data, [(BattlePassService.ITEM_EXP_DAILY, 50)]);
        Require(r2.Gained == 0 && r2.NewLevel == 17, "week-capped daily exp must gain 0 once at 1600");

        var r3 = BattlePassService.ApplyExpRewards(data,
            [(BattlePassService.ITEM_EXP_SEASON, 250), (BattlePassService.ITEM_EXP_DIRECT, 150)]);
        Require(r3.Gained == 400 && r3.NewLevel == 21,
            $"season+direct exp must bypass week cap, got {r3}");
        Require(logic.Int("14") == 1600 && logic.Int("17") == 21 && logic.Int("20") == 0,
            "uncapped exp must leave weekExp unchanged at 1600");

        var items = data.Map("items");
        foreach (var expItem in new[]
        {
            BattlePassService.ITEM_EXP_DIRECT, BattlePassService.ITEM_EXP_DAILY,
            BattlePassService.ITEM_EXP_WEEKLY, BattlePassService.ITEM_EXP_SEASON
        })
            Require(!items.ContainsKey(Key(expItem)), $"virtual exp item {expItem} must not enter items");
    }

    // =====================================================================
    // BP2: 领战令任务经验经 SaveUnderLock + ServerRuntime 重载持久保留
    // =====================================================================
    private static void TaskExpPersistenceAcrossReload()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:00:00+08:00"));
            var runtime1 = CreateRuntime(dir, clock);
            runtime1.State.Mutate(d =>
            {
                TaskState.StatusMap(d, create: true)["5104201"] = TaskState.TS_DONE;
                TaskState.CountsMap(d, create: true)["404201"] = 5L;
            }, save: true);

            var claimFrames = Run(runtime1, (40, Wire.Vi(1, 5104201))).Skip(1).ToArray();
            Require(ParseOp(claimFrames[^1].Body) == (40, 0), "claiming 5104201 must succeed");
            Require(claimFrames.Any(f => f.Mid == 15), "claiming BP exp task must emit mid=15");
            var snap1 = runtime1.State.Snapshot();
            Require(snap1.Map("logic").Int("14") == 150 && snap1.Map("logic").Int("17") == 2 && snap1.Map("logic").Int("20") == 50,
                $"expected 150/lv2/50, got {snap1.Map("logic").Int("14")}/{snap1.Map("logic").Int("17")}/{snap1.Map("logic").Int("20")}");
            Require(!snap1.Map("items").ContainsKey("1220006"), "1220006 must not enter items");

            var runtime2 = CreateRuntime(dir, clock);
            var snap2 = runtime2.State.Snapshot();
            Require(snap2.Map("logic").Int("14") == 150 && snap2.Map("logic").Int("17") == 2 && snap2.Map("logic").Int("20") == 50,
                "battle pass progress must persist across ServerRuntime reload");
            var loginFrames = Run(runtime2, (37, []));
            var login15 = loginFrames.Where(f => f.Mid == 15).ToArray();
            Require(login15.Length > 0, "login must emit mid=15");
            var loginLogic = Messages.ParseMid15(login15[0].Body).Map("logic");
            Require(loginLogic.Int("14") == 150 && loginLogic.Int("17") == 2 && loginLogic.Int("20") == 50,
                "login mid=15 must match persisted BP progress");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // BP3: 满级 (70) 余数经验清零且 mid=93 拒绝扣钻
    // =====================================================================
    private static void MaxLevelCapsAndRejectsBuy()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            runtime.State.Mutate(d => BattlePassService.ApplyExpRewards(d, [(BattlePassService.ITEM_EXP_SEASON, 99999)]), save: true);

            var snapBefore = runtime.State.Snapshot();
            Require(snapBefore.Map("logic").Int("17") == 70 && snapBefore.Map("logic").Int("20") == 0,
                $"expected max lv=70 rem=0, got lv={snapBefore.Map("logic").Int("17")} rem={snapBefore.Map("logic").Int("20")}");
            var diamondsBefore = ItemLedger.Count(snapBefore, ActorLevelTable.ItemDiamond);

            var frames = Run(runtime, (93, Wire.Cat(Wire.Vi(1, 1), Wire.Vi(2, 100)))).Skip(1).ToArray();
            var op = ParseOp(frames[^1].Body);
            Require(op.Mid == 93 && op.Rc != 0, $"mid=93 at MaxLevel must fail, got {op}");
            var snapAfter = runtime.State.Snapshot();
            Require(ItemLedger.Count(snapAfter, ActorLevelTable.ItemDiamond) == diamondsBefore,
                "failed mid=93 at MaxLevel must not deduct diamonds");
            Require(snapAfter.Map("logic").Int("17") == 70 && snapAfter.Map("logic").Int("20") == 0,
                "MaxLevel logic state must remain capped with 0 remainder");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // BP4: 跨日(05:00)仅清 51041xx，周一(05:00)清 51042xx 与 logic[14]，赛季 51043xx 保留
    // =====================================================================
    private static void PeriodResets()
    {
        var data = SeededState();
        var logic = data.Map("logic");
        logic["15"] = 40004L;
        logic["14"] = 500L;
        var status = TaskState.StatusMap(data, create: true);
        status["5104101"] = TaskState.TS_CLAIMED;
        status["5104201"] = TaskState.TS_CLAIMED;
        status["5104301"] = TaskState.TS_CLAIMED;

        // 2026-11-22 06:00+08:00 (周日 05:00 后跨日、未跨周)
        var sunday = DateTimeOffset.Parse("2026-11-22T06:00:00+08:00").ToUniversalTime();
        TaskService.EnsureReset(data, null, sunday, sunday.ToUnixTimeSeconds(), 40004);
        Require(TaskState.Status(data, 5104101) == TaskState.TS_ACTIVE, "daily BP task 5104101 must reset across day");
        Require(TaskState.Status(data, 5104201) == TaskState.TS_CLAIMED, "weekly BP task 5104201 must stay claimed on Sunday");
        Require(TaskState.Status(data, 5104301) == TaskState.TS_CLAIMED, "season BP task 5104301 must stay claimed on Sunday");
        Require(logic.Int("14") == 500, "logic[14] week exp must stay 500 on Sunday");

        // 2026-11-23 06:00+08:00 (周一 05:00 后跨周)
        var monday = DateTimeOffset.Parse("2026-11-23T06:00:00+08:00").ToUniversalTime();
        TaskService.EnsureReset(data, null, monday, monday.ToUnixTimeSeconds(), 40004);
        Require(TaskState.Status(data, 5104201) == TaskState.TS_ACTIVE, "weekly BP task 5104201 must reset on Monday");
        Require(logic.Int("14") == 0, $"logic[14] week exp must zero on Monday, got {logic.Int("14")}");
        Require(TaskState.Status(data, 5104301) == TaskState.TS_CLAIMED, "season BP task 5104301 must stay claimed across weeks");
    }

    // =====================================================================
    // BP5: 累计领取 30 个周常战令任务推进 CountDef 404308 并解锁 5104310
    // =====================================================================
    private static void WeeklyCountToSeasonTask()
    {
        var data = SeededState();
        var utc = DateTimeOffset.Parse("2026-11-21T12:00:00+08:00").ToUniversalTime();
        data.Map("logic")["15"] = 40004L;
        TaskService.PrepareLogin(data, null, utc, utc.ToUnixTimeSeconds());

        // 验证日常任务（RT=2）与其他赛季任务（40005）不计入 404308。
        TaskState.StatusMap(data, true)["5104101"] = TaskState.TS_DONE;
        TaskService.Claim(data, 5104101, utc, 40004);
        TaskState.StatusMap(data, true)["5105201"] = TaskState.TS_DONE;
        TaskService.Claim(data, 5105201, utc, 40005);
        Require(TaskState.Count(data, 404308) == 0, "daily 5104101 and season-40005 5105201 must not advance 404308");

        long[] weeklyIds = [5104201, 5104202, 5104203, 5104204, 5104207];
        var claimed = 0;
        var day = DateTimeOffset.Parse("2026-11-23T06:00:00+08:00").ToUniversalTime();
        while (claimed < 30)
        {
            day = day.AddDays(7);
            TaskService.EnsureReset(data, null, day, day.ToUnixTimeSeconds(), 40004);
            foreach (var wid in weeklyIds)
            {
                if (claimed >= 30) break;
                TaskState.StatusMap(data, true)[Key(wid)] = TaskState.TS_DONE;
                TaskService.Claim(data, wid, day, 40004);
                claimed++;
            }
        }

        Require(TaskState.Count(data, 404308) == 30, $"expected CountDef 404308=30, got {TaskState.Count(data, 404308)}");
        Require(TaskState.Status(data, 5104310) == TaskState.TS_DONE, "5104310 must become TS_DONE at 30 weekly BP claims");

        var seasonClaim = TaskService.Claim(data, 5104310, day, 40004);
        Require(seasonClaim.ResultCode == 0 && TaskState.Status(data, 5104310) == TaskState.TS_CLAIMED,
            "claiming 5104310 must succeed");
        Require(seasonClaim.BattlePassExp == 200, $"expected 5104310 to grant 200 season exp, got {seasonClaim.BattlePassExp}");
    }

    // =====================================================================
    // BP6: 仅活跃赛季过滤（EvaluateAll 与 mid=136 一键领奖仅触及 5104xxx）
    // =====================================================================
    private static void ActiveSeasonIsolation()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock, bpSeason: 40004);
            runtime.State.Mutate(d =>
            {
                var status = TaskState.StatusMap(d, create: true);
                status["5101101"] = TaskState.TS_DONE;
                status["5105101"] = TaskState.TS_DONE;
                status["5104101"] = TaskState.TS_DONE;
                TaskService.EvaluateAll(d, null, 40004);
            }, save: true);

            // 保留已有的非活跃 key 不清，仅验证 EvaluateAll(40004) 不激活其他 40005 任务且一键领奖只领 5104xxx。
            var snapMid = runtime.State.Snapshot();
            Require(!snapMid.Map("taskStatus").ContainsKey("5105102"), "EvaluateAll(40004) must not activate non-40004 BP tasks");

            var claimAll = Run(runtime, (136, Wire.Vi(1, TaskCfg.FT_BATTLEPASS))).Skip(1).ToArray();
            Require(ParseOp(claimAll[^1].Body) == (136, 0), "mid=136 taskType=5 must succeed");
            var after = runtime.State.Snapshot();
            Require(TaskState.Status(after, 5104101) == TaskState.TS_CLAIMED, "5104101 must be claimed");
            Require(TaskState.Status(after, 5101101) == TaskState.TS_DONE, "non-active season 5101101 must not be claimed");
            Require(TaskState.Status(after, 5105101) == TaskState.TS_DONE, "non-active season 5105101 must not be claimed");
            Require(after.Map("logic").Int("14") == 10, $"only 5104101's 10 exp should be gained, got {after.Map("logic").Int("14")}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // BP7: Lv.30 高阶领奖解锁 LAV-M (300087) -> mid=13 增量与重登全量并保持原版单载具兼容
    // =====================================================================
    private static void Lv30VehicleUnlockFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:00:00+08:00"));
            var runtime1 = CreateRuntime(dir, clock);
            runtime1.State.Mutate(d =>
            {
                var beforeRaw = PlayerState.AllVehiclesRaw(d);
                Require(beforeRaw.Count == 1 && PlayerState.ParseVehicleId(beforeRaw[0]) == 300008,
                    "baseline state must start with single default vehicle 300008");
                Require(Messages.BuildMid13(d.Map("chars"), beforeRaw).SequenceEqual(
                    Messages.BuildMid13(d.Map("chars"), Convert.FromHexString((string)d["vehicles"]!))),
                    "single-vehicle BuildMid13 overload must stay byte-identical");

                d.Map("logic")["16"] = 1L;
                BattlePassService.ApplyExpRewards(d, [(BattlePassService.ITEM_EXP_SEASON, 2900)], 40004);
                Require(d.Map("logic").Int("17") == 30, "BP level must reach 30");
            }, save: true);

            var claim = Run(runtime1, (91, [])).Skip(1).ToArray();
            var m13 = claim.Where(f => f.Mid == 13).ToArray();
            Require(m13.Length > 0, "Lv.30 advanced claim must emit mid=13 vehicle unlock");
            Require(Messages.Number(Messages.ParsePairs(m13[0].Body), 1) == 0, "incremental mid=13 from mid=91 must use isAll=0");
            var addedVehicles = ExtractVehicleIdsFromMid13(m13[0].Body);
            Require(addedVehicles.SequenceEqual([300087L]), $"expected unlocked vehicle [300087], got [{string.Join(",", addedVehicles)}]");

            var m23 = claim.First(f => f.Mid == 23);
            Require(Messages.Number(Messages.ParsePairs(m23.Body), 1) == Consts.SRC_BATTLEPASS, "mid=91 must emit ItemSource=20");
            var after = runtime1.State.Snapshot();
            Require(PlayerState.HasVehicle(after, 300087), "300087 must be stored in extraVehicles");
            Require(!after.Map("items").ContainsKey("300087"), "vehicle 300087 must not enter items");
            Require(after.Map("logic").Int("18") == 30 && after.Map("logic").Int("19") == 30,
                "both basic and advanced claimed levels must advance to 30");

            var runtime2 = CreateRuntime(dir, clock);
            var loginFrames = Run(runtime2, (37, []));
            var login13 = loginFrames.First(f => f.Mid == 13);
            Require(Messages.Number(Messages.ParsePairs(login13.Body), 1) == 1, "login mid=13 must have isAll=1");
            var allLoginVehicles = ExtractVehicleIdsFromMid13(login13.Body);
            Require(allLoginVehicles.Contains(300008) && allLoginVehicles.Contains(300087),
                $"login mid=13 must keep 300008 and 300087, got [{string.Join(",", allLoginVehicles)}]");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // BP8: 跨赛季切换 (40004->40005) 邮件补发未领奖、清零进度并可通过 mid=182 领含载具邮件
    // =====================================================================
    private static void SeasonSwitchAndMailClaim()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-24T12:00:00+08:00"));
            var runtime4 = CreateRuntime(dir, clock, bpSeason: 40004);
            runtime4.State.Mutate(d =>
            {
                var logic = d.Map("logic");
                logic["15"] = 40004L;
                logic["16"] = 1L;
                logic["17"] = 30L;
                logic["18"] = 29L;
                logic["19"] = 29L;
                logic["210"] = 1L;
                TaskState.StatusMap(d, true)["5104101"] = TaskState.TS_CLAIMED;
                TaskState.CountsMap(d, true)["404101"] = 1L;
            }, save: true);

            // 启动新赛季 40005 网关并登录（mid=37 触发 FramePatcher 赛季切换检测）。
            var runtime5 = CreateRuntime(dir, clock, bpSeason: 40005);
            var ticketsBefore = ItemLedger.Count(runtime5.State.Snapshot(), 1110001);
            Run(runtime5, (37, []));

            var switched = runtime5.State.Snapshot();
            Require(switched.Map("logic").Int("15") == 40005, "logic[15] must switch to 40005");
            Require(switched.Map("logic").Int("16") == 0 && switched.Map("logic").Int("17") == 1,
                "premium tier and level must reset after season switch");
            Require(switched.Map("logic").Int("18") == 0 && switched.Map("logic").Int("19") == 0 && switched.Map("logic").Int("210") == 0,
                "claimed counters and viewed flag must reset on season switch");
            Require(!switched.Map("taskStatus").ContainsKey("5104101"), "old season task 5104101 must be cleaned");
            Require(runtime5.Mail.Load().Cast<OrderedMap>().Any(m => m.Int("mailId") == BattlePassService.DefaultMailId && m.Int("status") == 0),
                "unclaimed Lv.30 rewards must be mailed via template 3000005");

            var mailClaim = Run(runtime5, (182, [])).Skip(1).ToArray();
            var mids = mailClaim.Select(f => f.Mid).ToList();
            Require(mids.Contains(12) && mids.Contains(13) && mids.Contains(33) && mids.Contains(23),
                $"mid=182 with mail 3000005 must emit 12/13/33/23, got [{string.Join(",", mids)}]");
            var m23 = mailClaim.First(f => f.Mid == 23);
            Require(Messages.Number(Messages.ParsePairs(m23.Body), 1) == Consts.SRC_BATTLEPASS_MAIL,
                "mid=182 mid=23 must use ItemSource=70");
            var vFromMail = ExtractVehicleIdsFromMid13(mailClaim.First(f => f.Mid == 13).Body);
            Require(vFromMail.Contains(300087), "mid=182 must unlock 300087 via mid=13");

            var finalSnap = runtime5.State.Snapshot();
            Require(PlayerState.HasVehicle(finalSnap, 300087), "300087 must be persisted after mid=182");
            Require(ItemLedger.Count(finalSnap, 1110001) == ticketsBefore + 4,
                $"expected +4 tickets (1 basic + 3 advanced Lv.30), got {ItemLedger.Count(finalSnap, 1110001) - ticketsBefore}");

            // 二次发送 mid=182 时无待领邮件，只回 OpResult(182, 0)。
            var emptyClaim = Run(runtime5, (182, [])).Skip(1).ToArray();
            Require(emptyClaim.Length == 1 && ParseOp(emptyClaim[0].Body) == (182, 0),
                "second mid=182 must return only OpResult(182, 0)");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // BP9: 战令直购资格守卫、1220001 突破周上限直升级与新档 mid=147 续期
    // =====================================================================
    private static void IapTiersAndMid147Renewal()
    {
        var dir = CreateArea(SeededState(activateTasks: false));
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-24T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock, bpSeason: 40004, tutorialReward: true);

            // 未启用 taskDay 且 tutorialReward=1 的新存档登录，mid=147 必须将已过期活动续期至 > now。
            var loginFrames = Run(runtime, (37, []));
            var m147 = loginFrames.First(f => f.Mid == 147);
            var actEnds = Wire.Walk(m147.Body)
                .Where(f => f.Number == 2 && f.Type == 2)
                .Select(f => (long)Messages.Number(Messages.ParsePairs(f.Bytes), 3))
                .Where(end => end != 0)
                .ToArray();
            Require(actEnds.Length > 0 && actEnds.All(end => end > clock.UtcNow.ToUnixTimeSeconds()),
                "fresh non-oracle login must renew expired mid=147 activity EndTimes");

            // 满周经验 (1600) 下验证资格拦截与直购 8100102 (豪华战令) 突破周上限。
            runtime.State.Mutate(d => d.Map("logic")["14"] = 1600L, save: true);

            var prematureUpgrade = Run(runtime, (174, Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_8100103")))).Skip(1).ToArray();
            Require(ParseOp(prematureUpgrade[^1].Body) == (174, ShopService.OP_SHOP_CHECK_NOT_UNLOCK),
                "8100103 upgrade must be rejected when logic[16]==0");

            var diamondBefore = ItemLedger.Count(runtime.State.Snapshot(), 2);
            var deluxeBuy = Run(runtime, (174, Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_8100102")))).Skip(1).ToArray();
            Require(ParseOp(deluxeBuy[^1].Body) == (43, 0), "8100102 deluxe buy must succeed");
            var snap = runtime.State.Snapshot();
            Require(snap.Map("logic").Int("16") == 2, "logic[16] must become 2 for Deluxe");
            Require(snap.Map("logic").Int("17") == 11, $"1220001*1000 must bypass week cap to reach lv 11, got {snap.Map("logic").Int("17")}");
            Require(snap.Map("logic").Int("14") == 1600, "direct 1220001 must not mutate capped logic[14]");
            Require(ItemLedger.Count(snap, 2) == diamondBefore + 980, "8100102 must grant +980 diamonds");
            Require(ItemLedger.Count(snap, 1110001) == 5, "8100102 must grant +5 tickets");

            var blockedAdv = Run(runtime, (174, Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_8100101")))).Skip(1).ToArray();
            Require(ParseOp(blockedAdv[^1].Body) == (174, BillingService.OP_PURCHASE_MAX_COUNT_LIMIT),
                "8100101 must be rejected after Deluxe unlocked");
            var blockedUpg = Run(runtime, (174, Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_8100103")))).Skip(1).ToArray();
            Require(ParseOp(blockedUpg[^1].Body) == (174, BillingService.OP_PURCHASE_MAX_COUNT_LIMIT),
                "8100103 upgrade must be rejected when already Deluxe");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // BP10: 扫荡 (mid=63) 与通关结算 (mid=20) 必须推进 EV=1 获得 P (CountDef 404103 -> 5104103)
    // =====================================================================
    private static void SweepAndSettleAdvanceEv1()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock, bpSeason: 40004, tutorialReward: true, sweepSettle: true);
            runtime.State.MarkLevel(100101, [1, 1, 1], [1], 1);
            runtime.State.Save();

            var countBefore = TaskState.Count(runtime.State.Snapshot(), 404103);
            var sweepFrames = Run(runtime, (63, Wire.Cat(Wire.Vi(1, 100101), Wire.Vi(3, 3)))).Skip(1).ToArray();
            Require(ParseOp(sweepFrames[^1].Body) == (63, 0), "sweep 100101 x3 must succeed");
            var countAfterSweep = TaskState.Count(runtime.State.Snapshot(), 404103);
            Require(countAfterSweep >= countBefore + 300,
                $"sweep P gain must advance EV=1 (404103) by >=300, {countBefore} -> {countAfterSweep}");

            // 普通关未通关 100102：通过 mid=20 结算也必须推进 EV=1 (404103)。
            var exitFrames = Run(runtime, (20, Wire.Cat(
                Wire.Vi(1, 1),
                Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])),
                Wire.Vi(3, 10),
                Wire.Ld(4, Utf8.Encode("9000_100102_1"))))).Skip(1).ToArray();
            Require(exitFrames.Any(f => f.Mid == 10), "mid=20 must return OpResult");
            var countAfterExit = TaskState.Count(runtime.State.Snapshot(), 404103);
            Require(countAfterExit > countAfterSweep,
                $"SettleAsync P gain must advance EV=1 (404103), {countAfterSweep} -> {countAfterExit}");
        }
        finally { Cleanup(dir); }
    }

    private sealed class MutableClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
    }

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
