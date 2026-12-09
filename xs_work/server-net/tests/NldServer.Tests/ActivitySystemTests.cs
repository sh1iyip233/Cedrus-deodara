using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 活动系统全量测试套件（A1..A12）：
/// <list type="number">
/// <item>A1 14 种 ActivityType 全覆盖、10004 真实 7 档配置（含 100031）、mid=147 全量同步与 MSG_ActivitySign 子消息编码。</item>
/// <item>A2 mid=142 Sign 全活动签到（10001/20003 等）、EV=30 联动、520000..520005 错误码与跨日 05:00 递增。</item>
/// <item>A3 mid=136(activity_id) 一键领奖（10003/10004/20001/60002）、10004 七档里程碑终奖 100031 与 EV=28。</item>
/// <item>A4 LevelBonus 10002 7 日双倍掉落（排除 1000 经验道具）与 ActorBorn 严格过期边界。</item>
/// <item>A5 LikelyBonus 活动配置触发战斗好感度加成、升级奖励 mid=23(SRC=26)/mid=12/mid=13 推送。</item>
/// <item>A6 CharacterTrial (34110 / 340012) 固定编队进关免校验与 RoleTestRewardID 首通奖励。</item>
/// <item>A7 GachaDiscount (10005 / 320001) mid=22 f4 折后扣钻与 23015..23017 错误码。</item>
/// <item>A8 耀斑组/剧情组/边防支援窗口与 ActivityUnlocks (810101 -> LevelPass(800101)) 准入及 Story2D 免编队。</item>
/// <item>A9 Mg_ActivityRank (mid=193 -> mid=194) 排行榜种子、通关/扫荡积分累加、排序分页及子活动->总览联动。</item>
/// <item>A10 Oracle/Defaults/--save 0 隔离验证。</item>
/// </list>
/// </summary>
internal static class ActivitySystemTests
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
            ("A1 All 14 ActivityTypes, real 10004 tiers, login mid=147 f5/f6 wire & group coverage", AllTypesAndLoginMid147),
            ("A2 mid=142 Sign across activities (10001/20003), EV=30, rollover & 520000..520005 errors", SignClaimsAndErrors),
            ("A3 mid=136(activity_id) claim-all (10003/10004/20001/60002), 10004 milestone 100031 & EV=28", TaskSheetsAndMilestones),
            ("A4 LevelBonus 10002 2x drops (excluding 1000) within 7d of P_CREATETIME and expiry", LevelBonusDropsAndExpiry),
            ("A5 LikelyBonus battle favor multiplier via activities.json & level-up mid=23/12/13 push", LikelyBonusBattleFavor),
            ("A6 CharacterTrial (340012) fixed-team bypass & RoleTestRewardID first-clear grant", CharacterTrialFixedTeamAndReward),
            ("A7 GachaDiscount (10005/320001) mid=22 isDiscount charge & 23015..23017 rejection codes", GachaDiscountAndErrors),
            ("A8 ActivityUnlocks LevelPass(800101) gate on 810101 Story2D & group/flare windows", ActivityUnlocksAndStory2D),
            ("A9 Mg_ActivityRank (mid=193 -> mid=194) seeds, child+overview score accumulation & sorting", ActivityRankProtocolAndScores),
            ("A10 Activity defaults, --save 0 statelessness & G3 oracle isolation", DefaultsAndOracleIsolation),
            ("A11 Hot-reloaded activity allow-list controls login, rewards and level entry", ActivityAllowListAfterReload)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap? state = null, string? activitiesJson = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-act-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? PlayerState.Defaults(), 1);
        File.Copy(Path.Combine(serverDir, "cultivation.json"), Path.Combine(dir, "cultivation.json"), true);
        File.Copy(Path.Combine(serverDir, "shop.json"), Path.Combine(dir, "shop.json"), true);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        TestFixtures.WriteEmptyMailbox(dir);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        if (activitiesJson is not null)
            File.WriteAllText(Path.Combine(dir, "activities.json"), activitiesJson);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static Options BuildOptions(string dataDir, params string[] extra) => Options.Parse(new[]
    {
        "--data-dir", dataDir,
        "--capture-dir", captureDir,
        "--rng-seed", "20261126",
        "--save", "1",
        "--tutorial-reward", "1",
        "--tutorial-team", "1",
        "--sweep-settle", "1",
        "--battle-mids", ""
    }.Concat(extra).ToArray());

    private static ServerRuntime CreateRuntime(Options options, IClock clock) =>
        new(options, clock, new Log(null, clock, TextWriter.Null));

    private static OrderedMap SeededState(DateTimeOffset utcNow, int commanderLevel = 30, long createTimeUnix = 1793967095L)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["4"] = createTimeUnix;
        state.Map("props")["8"] = (long)commanderLevel;
        state["taskDay"] = GameClock.DayKey(utcNow);
        state["taskWeek"] = GameClock.WeekKey(utcNow);
        state.SetDefault("taskStatus", new OrderedMap());
        state.SetDefault("taskCounts", new OrderedMap());
        state.SetDefault("teams", new OrderedMap());
        state.SetDefault("chars", new OrderedMap());
        state.SetDefault("levels", new OrderedMap());
        state.Map("items")["4"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        return state;
    }

    private static List<(int Mid, byte[] Body)> ReadFrames(MemoryStream stream)
    {
        stream.Position = 0;
        var frames = new List<(int Mid, byte[] Body)>();
        while (FrameCodec.ReadAsync(stream).AsTask().GetAwaiter().GetResult() is { } raw)
        {
            if (raw.Length < 2) continue;
            frames.Add((BinaryPrimitives.ReadUInt16LittleEndian(raw), raw[2..]));
        }
        return frames;
    }

    private static byte[] EncodeClientSession(byte[] initialSbox, params (int Mid, byte[] Body)[] packets)
    {
        using var ms = new MemoryStream();
        var hello = new byte[] { 1, 0, 0, 0, 0, 0, 10, 8, 0, 0, 0, 0, 0, 0, 0, 0 };
        ms.Write(FrameCodec.Encode(new Rc4(initialSbox).Xor(hello)));
        var cipher = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        uint seq = 1;
        foreach (var (mid, body) in packets)
        {
            var plain = new byte[body.Length + 6];
            BinaryPrimitives.WriteUInt16LittleEndian(plain, (ushort)mid);
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2), seq++);
            body.CopyTo(plain, 6);
            ms.Write(FrameCodec.Encode(cipher.Xor(plain)));
        }
        return ms.ToArray();
    }

    private static (List<(int Mid, byte[] Body)> Login, List<(int Mid, byte[] Body)> After) RunSession(
        ServerRuntime runtime, params (int Mid, byte[] Body)[] packets)
    {
        const ulong marker = 987654321UL;
        using var wire = new MemoryDuplex(EncodeClientSession(runtime.InitialSbox,
            [(6, [0x08, 0xec, 0x07]), (3, Wire.Vi(1, marker)), .. packets]));
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 147)").GetAwaiter().GetResult();
        var all = ReadFrames(wire.Output);
        var idx = all.FindIndex(f => f.Mid == 4 && Messages.ParsePairs(f.Body).GetValueOrDefault(1) == marker);
        Require(idx >= 0, "Missing ping marker mid=4 after login");
        return (all.Take(idx).ToList(), all.Skip(idx + 1).ToList());
    }

    private static (ulong? MsgId, ulong? Result) ParseOpResult(byte[] body)
    {
        var pairs = Messages.ParsePairs(body);
        return (pairs.TryGetValue(1, out var mid) ? mid : null, pairs.TryGetValue(2, out var rc) ? rc : null);
    }

    private static Dictionary<long, long> ParseMid23Items(byte[] body)
    {
        var fields = Wire.Walk(body).ToList();
        var ids = Wire.Unpack(fields.First(f => f.Number == 3 && f.Type == 2).Bytes);
        var counts = Wire.Unpack(fields.First(f => f.Number == 4 && f.Type == 2).Bytes);
        var map = new Dictionary<long, long>();
        for (var i = 0; i < ids.Length; i++) map[(long)ids[i]] = (long)counts[i];
        return map;
    }

    // =====================================================================
    // A1: 14 种 ActivityType 全覆盖、10004 真实配置与 mid=147 f5/f6 线编码
    // =====================================================================
    private static void AllTypesAndLoginMid147()
    {
        var definedTypes = Enum.GetValues<ActivityType>().Where(k => k != ActivityType.None).ToArray();
        Require(definedTypes.Length == 14, $"Expected 14 ActivityType values, got {definedTypes.Length}");
        foreach (var kind in new[] { ActivityType.Sign, ActivityType.LevelBonus, ActivityType.Task, ActivityType.Gacha, ActivityType.Level, ActivityType.Shop, ActivityType.BattlePass, ActivityType.CharacterTrial, ActivityType.GoodsShow, ActivityType.FlareActivityOverview, ActivityType.ActivityOverview })
            Require(ActivityData.Activities.Values.Any(a => a.Type == kind), $"Missing ActivityType.{kind} in ActivityData.Activities");
        Require(ActivityData.GachaDiscounts.ContainsKey(10005) && ActivityData.GachaDiscounts[10005].GachaId == 320001,
            "GachaDiscount (ActivityType=7) table must contain 10005 -> 320001");

        Require(ActivityData.Tasks.TryGetValue(10004, out var sevenDay)
            && sevenDay.ScoreItem == 1003
            && sevenDay.ScoreLevels.SequenceEqual([100L, 200L, 300L, 400L, 500L, 650L, 800L])
            && sevenDay.ScoreRewards.Length == 7
            && sevenDay.ScoreRewards[^1] == (100031L, 1L),
            "10004 seven-day milestones must match real Luban 7-tier table ending at character 100031");

        var now = DateTimeOffset.Parse("2026-11-10T12:00:00+08:00");
        var dir = CreateArea("a1", SeededState(now, createTimeUnix: now.ToUnixTimeSeconds() - 86400));
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), new MutableClock(now));
            var (login, _) = RunSession(rt);
            var m147 = login.FirstOrDefault(f => f.Mid == 147);
            Require(m147.Body is { Length: > 0 }, "Login must emit mid=147");

            var entries = new Dictionary<long, byte[]>();
            foreach (var f in Wire.Walk(m147.Body))
            {
                if (f.Number == 2 && f.Type == 2)
                {
                    var id = (long)Messages.Number(Messages.ParsePairs(f.Bytes), 1);
                    entries[id] = f.Bytes;
                }
            }

            foreach (var expectedId in new[] { 10001L, 10002L, 10003L, 10004L, 10005L, 10008L, 20100L, 20001L, 20002L, 20003L, 20004L, 20006L, 34110L, 50001L, 60003L, 60001L, 60002L, 40004L })
                Require(entries.ContainsKey(expectedId), $"mid=147 missing activity {expectedId}");

            // 10001 Sign f5 必须是 length-delimited submessage (type=2), f2 loginDay=1
            var f5Matches = Wire.Walk(entries[10001]).Where(f => f.Number == 5).ToList();
            Require(f5Matches.Count == 1 && f5Matches[0].Type == 2,
                $"mid=147 10001 f5 must be MSG_ActivitySign submessage (wireType=2)");
            var signPairs = Messages.ParsePairs(f5Matches[0].Bytes);
            Require(Messages.Number(signPairs, 1) == 0 && Messages.Number(signPairs, 2) == 1,
                "10001 fresh MSG_ActivitySign must have sign_day=0, login_day=1");

            // 10004 Task f6 存在（空 byte[]）
            var f6Matches = Wire.Walk(entries[10004]).Where(f => f.Number == 6).ToList();
            Require(f6Matches.Count == 1 && f6Matches[0].Type == 2, "mid=147 10004 must emit f6 task payload");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // A2: mid=142 Sign 签到全流程（10001 / 20003）、EV=30 与错误码 520000..520005
    // =====================================================================
    private static void SignClaimsAndErrors()
    {
        var day1 = DateTimeOffset.Parse("2026-11-10T10:00:00+08:00");
        var clock = new MutableClock(day1);
        var dir = CreateArea("a2", SeededState(day1, createTimeUnix: day1.ToUnixTimeSeconds()));
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // Day 1: claim 10001 day 1 (diamonds*100 + tickets*2) & 20003 day 1 (gold*10000 + advanceTicket*1)
            var (_, claim1) = RunSession(rt,
                (142, Wire.Cat(Wire.Vi(1, 10001), Wire.Vi(2, 1))),
                (142, Wire.Cat(Wire.Vi(1, 20003), Wire.Vi(2, 1))));
            Require(claim1.Any(f => f.Mid == 147) && claim1.Any(f => f.Mid == 23) && claim1.Any(f => f.Mid == 12),
                "mid=142 Sign claim must emit mid=23 -> mid=12 -> mid=147 -> mid=10");

            var snap1 = rt.State.Snapshot();
            Require(ItemLedger.Count(snap1, 2) >= 100 && ItemLedger.Count(snap1, 1110001) == 2, "10001 day 1 rewards mismatch");
            Require(ItemLedger.Count(snap1, 1110002) == 1, "20003 day 1 reward 1110002 mismatch");
            Require(ActivityState.GetSign(snap1, 10001).SignDay == 1 && ActivityState.GetSign(snap1, 20003).SignDay == 1,
                "SignDay must advance to 1");
            Require(claim1.Any(f => f.Mid == 16), "20003 sign must emit mid=16 for EV=30");
            Require(TaskState.Count(snap1, 501104) == 1 && TaskState.Count(snap1, 501205) == 1 && TaskState.Count(snap1, 501404) == 1,
                $"20003 flare sign must advance EV=30 counters to 1, got {TaskState.Count(snap1, 501104)}/{TaskState.Count(snap1, 501205)}/{TaskState.Count(snap1, 501404)}");
            Require(TaskState.Status(snap1, 5301104) == TaskState.TS_DONE,
                $"5301104 must become TS_DONE after 20003 sign, got {TaskState.Status(snap1, 5301104)}");

            // 同日重复领 10001 -> 520000; 不存在 ID -> 520004; 无奖励类型(10002) -> 520005
            var (_, errs) = RunSession(rt,
                (142, Wire.Vi(1, 10001)),
                (142, Wire.Vi(1, 9999999)),
                (142, Wire.Vi(1, 10002)));
            var errCodes = errs.Where(f => f.Mid == 10).Select(f => (int)(ParseOpResult(f.Body).Result ?? 0)).ToArray();
            Require(errCodes.SequenceEqual([Consts.OP_ACTIVITY_SIGN_NO_VALID, Consts.OP_ACTIVITY_NOT_EXIST, Consts.OP_ACTIVITY_NO_REWARD]),
                $"Expected [520000, 520004, 520005], got [{string.Join(",", errCodes)}]");

            // 跨 05:00 次日再登录领取 10001 第 2 天（角色 100016 + 1110001*2），校验 mid=13 解锁角色；再领 20003 第 2 天验证 EV=30 跨日重置与周/成就持续累加
            clock.UtcNow = DateTimeOffset.Parse("2026-11-11T06:00:00+08:00");
            var (_, day2Claim) = RunSession(rt,
                (142, Wire.Vi(1, 10001)),
                (142, Wire.Vi(1, 20003)));
            Require(day2Claim.Any(f => f.Mid == 13), "10001 day 2 unlocks char 100016 and must emit mid=13");
            var snap2 = rt.State.Snapshot();
            Require(snap2.Map("chars").ContainsKey("100016") && ItemLedger.Count(snap2, 1110001) == 4,
                "10001 day 2 must unlock char 100016 and grant +2 summon tickets");
            Require(TaskState.Count(snap2, 501104) == 1 && TaskState.Count(snap2, 501205) == 2 && TaskState.Count(snap2, 501404) == 2,
                $"day 2 20003 sign EV=30 expected (1,2,2), got ({TaskState.Count(snap2, 501104)},{TaskState.Count(snap2, 501205)},{TaskState.Count(snap2, 501404)})");

            // 连续推进满 7 天后再领第 8 次 -> 520001
            for (var d = 2; d < 7; d++)
            {
                clock.UtcNow = DateTimeOffset.Parse("2026-11-11T06:00:00+08:00").AddDays(d - 1);
                var (_, step) = RunSession(rt, (142, Wire.Vi(1, 10001)));
                Require(ParseOpResult(step.Last(f => f.Mid == 10).Body).Result is null or 0, $"10001 day {d + 1} sign failed");
            }
            clock.UtcNow = clock.UtcNow.AddDays(1);
            var (_, doneErr) = RunSession(rt, (142, Wire.Vi(1, 10001)));
            Require(ParseOpResult(doneErr.Last(f => f.Mid == 10).Body).Result == Consts.OP_ACTIVITY_SIGN_NO_MORE,
                "8th claim on 7-day sign must return 520001");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // A3: mid=136(activity_id) 多活动任务页领取 & 10004 七档里程碑终奖 100031
    // =====================================================================
    private static void TaskSheetsAndMilestones()
    {
        var now = DateTimeOffset.Parse("2026-11-12T12:00:00+08:00");
        var state = SeededState(now, createTimeUnix: now.ToUnixTimeSeconds() - 86400);
        // 预先将四个活动任务表各 1 条任务设为 TS_DONE，并给 800 个七日积分 (1003)
        foreach (var tid in new[] { 5211001L, 5221001L, 5301101L, 5401101L })
            state.Map("taskStatus")[tid.ToString()] = TaskState.TS_DONE;
        state.Map("items")["1003"] = new List<object?> { 800L, Consts.DEFAULT_ITEM_EXPIRY };

        var dir = CreateArea("a3", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), new MutableClock(now));
            var (_, after) = RunSession(rt,
                (136, Wire.Vi(2, 10003)),
                (136, Wire.Vi(2, 10004)),
                (136, Wire.Vi(2, 20001)),
                (136, Wire.Vi(2, 60002)),
                // 再发 mid=142(10004) 一次性领取全部 7 档宝箱（含终奖角色 100031）
                (142, Wire.Vi(1, 10004)));

            var snap = rt.State.Snapshot();
            foreach (var tid in new[] { 5211001L, 5221001L, 5301101L, 5401101L })
                Require(TaskState.Status(snap, tid) == TaskState.TS_CLAIMED, $"Activity task {tid} must be TS_CLAIMED via mid=136(activityId)");

            Require(snap.Map("chars").ContainsKey("100031"), "10004 final milestone (800 pts) must unlock character 100031");
            Require(ActivityState.GetTaskRewardIndex(snap, 10004) == 7, "10004 rewardIndex must advance to 7");
            Require(after.Any(f => f.Mid == 13) && after.Any(f => f.Mid == 147), "10004 final milestone must emit mid=13 & mid=147");

            // 二次领取 10004 里程碑必须拒绝 520005
            var (_, again) = RunSession(rt, (142, Wire.Vi(1, 10004)));
            Require(ParseOpResult(again.Last(f => f.Mid == 10).Body).Result == Consts.OP_ACTIVITY_NO_REWARD,
                "Second milestone claim on 10004 must return 520005");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // A4: LevelBonus 10002 7 日双倍掉落（排除 1000 经验道具）与严格过期
    // =====================================================================
    private static void LevelBonusDropsAndExpiry()
    {
        // 账号建号第 2 天（10002 ActorBorn 未过期）：登录后扫荡 100101 x3 -> 非 1000 掉落 x2，1000 维持 x1
        var day2 = DateTimeOffset.Parse("2026-11-08T12:00:00+08:00");
        var state = SeededState(day2, commanderLevel: 30, createTimeUnix: day2.AddDays(-1).ToUnixTimeSeconds());
        state.Map("levels")["100101"] = new List<object?> { 1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
        var dir = CreateArea("a4", state);
        try
        {
            var clock = new MutableClock(day2);
            var rt = CreateRuntime(BuildOptions(dir), clock);
            var (_, sweepActive) = RunSession(rt, (63, Wire.Cat(Wire.Vi(1, 100101), Wire.Vi(2, 0), Wire.Vi(3, 3))));
            var dropsActive = ParseMid23Items(sweepActive.First(f => f.Mid == 23).Body);
            Require(dropsActive.GetValueOrDefault(1000) == 600, $"Item 1000 must be excluded from LevelBonus 2x, got {dropsActive.GetValueOrDefault(1000)}");
            Require(dropsActive.GetValueOrDefault(1) == 2400 && dropsActive.GetValueOrDefault(3) == 5760 && dropsActive.GetValueOrDefault(104101) == 6,
                $"10002 active 2x sweep drops mismatch: 1={dropsActive.GetValueOrDefault(1)}, 3={dropsActive.GetValueOrDefault(3)}, 104101={dropsActive.GetValueOrDefault(104101)}");

            // 推进到建号第 9 天（ActorBorn 7 天已过）：重新登录后扫荡 100101 x3 回退为 1 倍掉落
            clock.UtcNow = day2.AddDays(8);
            var (_, sweepExpired) = RunSession(rt, (63, Wire.Cat(Wire.Vi(1, 100101), Wire.Vi(2, 0), Wire.Vi(3, 3))));
            var dropsExpired = ParseMid23Items(sweepExpired.First(f => f.Mid == 23).Body);
            Require(dropsExpired.GetValueOrDefault(1000) == 600 && dropsExpired.GetValueOrDefault(1) == 1200 && dropsExpired.GetValueOrDefault(3) == 2880 && dropsExpired.GetValueOrDefault(104101) == 3,
                $"Expired 10002 must revert to 1x drops: 1={dropsExpired.GetValueOrDefault(1)}, 3={dropsExpired.GetValueOrDefault(3)}, 104101={dropsExpired.GetValueOrDefault(104101)}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // A5: LikelyBonus 好感加成与结算好感升级推送 (mid=23/12/13)
    // =====================================================================
    private static void LikelyBonusBattleFavor()
    {
        var now = DateTimeOffset.Parse("2026-11-15T12:00:00+08:00");
        var activitiesJson = """
        {
          "enabledIds": [10001, 20001, 70001],
          "windows": {
            "70001": { "start": 1700000000, "end": 1899999999, "status": 1 }
          },
          "likelyBonuses": {
            "70001": { "levelTypes": [0, 1], "bonus": 2.5, "characterIds": [] }
          }
        }
        """;
        var state = SeededState(now, commanderLevel: 30, createTimeUnix: now.AddDays(-20).ToUnixTimeSeconds());
        // 100101 关卡好感为 40；x2.5 = 100，足够让持有角色 100001 升至好感 Lv>=1
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 0L, new List<object?> { 1L, 1L, 1L, 1L } };
        state.Map("teams")["0"] = new List<object?> { 0L, "队伍1", 101L, 0L, new List<object?> { 100001L }, new List<object?>() };
        var dir = CreateArea("a5", state, activitiesJson);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), new MutableClock(now));
            using var ms = new MemoryStream();
            var w = new SessionWriter(ms, rt.Log, CancellationToken.None);
            rt.Settler.SettleAsync(w, 100101, true, 5, [1, 1, 1], now.ToUnixTimeSeconds(), "900_100101_1", [], false, activeUnits: [100001L]).GetAwaiter().GetResult();
            var frames = ReadFrames(ms);
            Require(frames.Any(f => f.Mid == 13) && frames.Any(f => f.Mid == 12), "LikelyBonus battle settle must emit mid=13 and mid=12");

            var ch = rt.State.Snapshot().Map("chars").List("100001");
            var lv = J.Int(ch[5]);
            var exp = J.Int(ch[4]);
            Require(lv >= 1 || exp == 100, $"Expected 100001 favor to receive 40*2.5=100 exp, got lv={lv} exp={exp}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // A6: CharacterTrial (34110 / 340012) 固定编队豁免与 RoleTestRewardID 首通
    // =====================================================================
    private static void CharacterTrialFixedTeamAndReward()
    {
        var now = DateTimeOffset.Parse("2026-11-15T12:00:00+08:00");
        var state = SeededState(now, commanderLevel: 30, createTimeUnix: now.AddDays(-20).ToUnixTimeSeconds());
        state.Map("teams")["0"] = new List<object?> { 0L, "空队", 101L, 0L, new List<object?>(), new List<object?>() };
        var dir = CreateArea("a6", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), new MutableClock(now));
            // 1) 未拥有试用角色且队伍为空时，mid=19 进入试用关 340012 (Gameplay=7, RoleTestTeamId=340012) 应放行并返回 0
            // 2) 首通 340012 结算发 RoleTestRewardID 3400123 (2*60 钻石)
            var diamondsBefore = ItemLedger.Count(rt.State.Snapshot(), 2);
            var (_, firstRun) = RunSession(rt,
                (19, Wire.Cat(Wire.Vi(1, 340012), Wire.Ld(2, Wire.Pack([0UL])))),
                (20, Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])), Wire.Vi(3, 5), Wire.Ld(4, Utf8.Encode("888_340012_1")))));
            Require(ParseOpResult(firstRun.First(f => f.Mid == 10).Body).Result is null or 0,
                "CharacterTrial 340012 mid=19 with empty team must bypass own-team check");
            var afterFirst = rt.State.Snapshot();
            Require(ItemLedger.Count(afterFirst, 2) == diamondsBefore + 60,
                $"340012 first clear must grant 60 diamonds from RoleTestRewardID=3400123, got +{ItemLedger.Count(afterFirst, 2) - diamondsBefore}");

            // 3) 重复通关不再发首通 60 钻
            RunSession(rt,
                (19, Wire.Vi(1, 340012)),
                (20, Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])), Wire.Vi(3, 5), Wire.Ld(4, Utf8.Encode("889_340012_2")))));
            Require(ItemLedger.Count(rt.State.Snapshot(), 2) == diamondsBefore + 60,
                "Repeat 340012 clear must not re-grant RoleTestRewardID");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // A7: GachaDiscount (10005 / 320001) f4 isDiscount & 23015..23017 错误码
    // =====================================================================
    private static void GachaDiscountAndErrors()
    {
        var now = DateTimeOffset.Parse("2026-11-15T12:00:00+08:00");
        var state = SeededState(now, commanderLevel: 30, createTimeUnix: now.AddDays(-20).ToUnixTimeSeconds());
        state.Map("items")["2"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        var dir = CreateArea("a7", state);
        try
        {
            var clock = new MutableClock(now);
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1) mid=22 pool=320001 count=1 isDiscount(f4)=1 -> 扣 96 钻而非 120
            var (_, ok) = RunSession(rt, (22, Wire.Cat(Wire.Vi(1, 320001), Wire.Vi(2, 1), Wire.Vi(4, 1))));
            Require(ParseOpResult(ok.First(f => f.Mid == 10).Body).Result is null or 0, "Discount draw on 320001 must succeed");
            Require(ItemLedger.Count(rt.State.Snapshot(), 2) == 404,
                $"Discount draw must spend 96 diamonds (500->404), got {ItemLedger.Count(rt.State.Snapshot(), 2)}");

            // 2) 无折扣活动池 (41025) 带 f4=1 -> 23015 OP_RAFFLE_NO_DISCOUNT
            var (_, noDisc) = RunSession(rt, (22, Wire.Cat(Wire.Vi(1, 41025), Wire.Vi(2, 1), Wire.Vi(4, 1))));
            Require(ParseOpResult(noDisc.First(f => f.Mid == 10).Body).Result == Consts.OP_RAFFLE_NO_DISCOUNT,
                "Non-discount pool with isDiscount must fail 23015");
        }
        finally { Cleanup(dir); }

        // 3) 窗口关闭 -> 23016；成本配置缺失 -> 23017
        var closedJson = """
        {
          "windows": { "10005": { "start": 1700000000, "end": 1700001000, "status": 0 } }
        }
        """;
        var dirClosed = CreateArea("a7c", state, closedJson);
        try
        {
            var rtClosed = CreateRuntime(BuildOptions(dirClosed), new MutableClock(now));
            var d = rtClosed.Gacha.Draw(rtClosed.State, 320001, 1, isDiscount: true, activities: rtClosed.Activities);
            Require(d.ReturnCode == Consts.OP_RAFFLE_DISCOUNT_NOT_OPEN, $"Closed discount must return 23016, got {d.ReturnCode}");
        }
        finally { Cleanup(dirClosed); }

        var badCfgJson = """
        {
          "gachaDiscounts": { "10005": { "gachaId": 320001, "costItemId": 0, "costItemCount": 0 } }
        }
        """;
        var dirBad = CreateArea("a7b", state, badCfgJson);
        try
        {
            var rtBad = CreateRuntime(BuildOptions(dirBad), new MutableClock(now));
            var d = rtBad.Gacha.Draw(rtBad.State, 320001, 1, isDiscount: true, activities: rtBad.Activities);
            Require(d.ReturnCode == Consts.OP_RAFFLE_DISCOUNT_CFG_NOT_EXIST, $"Invalid discount cfg must return 23017, got {d.ReturnCode}");
        }
        finally { Cleanup(dirBad); }
    }

    // =====================================================================
    // A8: ActivityUnlocks (810101 -> LevelPass(800101)) 与 Story2D
    // =====================================================================
    private static void ActivityUnlocksAndStory2D()
    {
        var now = DateTimeOffset.Parse("2026-11-15T12:00:00+08:00");
        var state = SeededState(now, commanderLevel: 30, createTimeUnix: now.AddDays(-20).ToUnixTimeSeconds());
        var dir = CreateArea("a8", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), new MutableClock(now));
            // 1) 未通 800101 时，810101 受 ActivityUnlocks="LevelPass(800101)" 拦截 -> OP_LEVEL_NOT_OPEN
            var (_, locked) = RunSession(rt, (19, Wire.Vi(1, 810101)));
            Require(ParseOpResult(locked.Last(f => f.Mid == 10).Body).Result == Consts.OP_LEVEL_NOT_OPEN,
                "810101 must reject mid=19 until 800101 is cleared");

            // 2) 通关 800101 后，810101 解锁并可通过 Story2D 结算首通奖励 8101010 (40 钻)
            var dBefore = ItemLedger.Count(rt.State.Snapshot(), 2);
            RunSession(rt,
                (19, Wire.Vi(1, 800101)),
                (20, Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])), Wire.Vi(3, 3), Wire.Ld(4, Utf8.Encode("800_800101_1")))));
            var (_, enter8101) = RunSession(rt,
                (19, Wire.Vi(1, 810101)),
                (20, Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])), Wire.Vi(3, 1), Wire.Ld(4, Utf8.Encode("810_810101_1")))));
            Require(enter8101.Where(f => f.Mid == 10).All(f => (ParseOpResult(f.Body).Result ?? 0) == 0),
                "810101 must open and settle cleanly after 800101 passed");
            Require(ItemLedger.Count(rt.State.Snapshot(), 2) > dBefore, "800101+810101 must grant first-clear diamonds");
        }
        finally { Cleanup(dir); }
    }

    private static void ActivityAllowListAfterReload()
    {
        var now = DateTimeOffset.Parse("2026-11-15T12:00:00+08:00");
        var state = SeededState(now);
        state.Map("levels")["610101"] = new List<object?> { 1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
        var dir = CreateArea("a11", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), new MutableClock(now));
            RunSession(rt);
            Require(ActivityState.GetWindow(rt.State.Snapshot(), 10001) is not null, "test must have a previously open activity");

            File.WriteAllText(Path.Combine(dir, "activities.json"), """{"enabledIds": []}""");
            rt.HotUpdate.ReloadIfChangedAsync().GetAwaiter().GetResult();
            var (login, denied) = RunSession(rt, (142, Wire.Vi(1, 10001)), (19, Wire.Vi(1, 800101)),
                (19, Wire.Vi(1, 340012)), (63, Wire.Cat(Wire.Vi(1, 610101), Wire.Vi(3, 1))));
            var activities = Wire.Walk(login.Single(f => f.Mid == 147).Body)
                .Where(f => f.Number == 2 && f.Type == 2)
                .Select(f => Messages.Number(Messages.ParsePairs(f.Bytes), 1)).ToArray();
            Require(activities.SequenceEqual([40004UL]), "Removing activities must omit both replay and stale-save entries");
            Require(denied.Where(f => f.Mid == 10).Select(f => ParseOpResult(f.Body).Result)
                .SequenceEqual(new ulong?[] { Consts.OP_ACTIVITY_NOT_RUNNING, Consts.OP_LEVEL_NOT_OPEN,
                    Consts.OP_LEVEL_NOT_OPEN, Consts.OP_LEVEL_NOT_OPEN }),
                "Removed activity rewards, story levels, trials and flare sweeps must reject requests");

            File.WriteAllText(Path.Combine(dir, "activities.json"), """{"enabledIds": [60001]}""");
            rt.HotUpdate.ReloadIfChangedAsync().GetAwaiter().GetResult();
            var (_, reopened) = RunSession(rt, (19, Wire.Vi(1, 800101)));
            Require(reopened.Any(f => f.Mid == 10 && ParseOpResult(f.Body).MsgId == 19 && (ParseOpResult(f.Body).Result ?? 0) == 0),
                "Adding the event back to the configuration must reopen its stage");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // A9: Mg_ActivityRank (mid=193 -> mid=194) 排行榜与通关积分累计
    // =====================================================================
    private static void ActivityRankProtocolAndScores()
    {
        var now = DateTimeOffset.Parse("2026-11-15T12:00:00+08:00");
        var rankJson = """
        {
          "rankSeeds": {
            "20002": [
              { "actorId": 90001, "nickname": "先锋甲", "score": 500, "level": 50 },
              { "actorId": 90002, "nickname": "先锋乙", "score": 150, "level": 40 }
            ]
          }
        }
        """;
        var state = SeededState(now, commanderLevel: 30, createTimeUnix: now.AddDays(-20).ToUnixTimeSeconds());
        state.Map("levels")["610101"] = new List<object?> { 1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
        var dir = CreateArea("a9", state, rankJson);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), new MutableClock(now));
            // 扫荡耀斑关 610101 x1 -> 3 星积分 = 100 + 3*50 = 250 分，同步累计子活动 20002 与总览 20100
            var (_, res) = RunSession(rt,
                (63, Wire.Cat(Wire.Vi(1, 610101), Wire.Vi(2, 0), Wire.Vi(3, 1))),
                (193, Wire.Cat(Wire.Vi(1, 20002), Wire.Vi(2, 0), Wire.Vi(3, 10))),
                (193, Wire.Vi(1, 9999999)));

            var snap = rt.State.Snapshot();
            Require(ActivityState.GetRankScore(snap, 20002) == 250 && ActivityState.GetRankScore(snap, 20100) == 250,
                $"610101 x1 (3 stars) must accumulate 250 score on 20002 & 20100, got {ActivityState.GetRankScore(snap, 20002)}/{ActivityState.GetRankScore(snap, 20100)}");

            var m194 = res.Where(f => f.Mid == 194).Select(f => f.Body).First();
            var topFields = Wire.Walk(m194).ToList();
            Require(topFields.Count(f => f.Number == 2 && f.Type == 2) == 3, "Expected 3 ranked rows (2 seeds + self)");
            var rows = topFields.Where(f => f.Number == 2 && f.Type == 2).Select(f => Messages.ParsePairs(f.Bytes)).ToArray();
            // 500 (rank 1) -> 250 self (rank 2) -> 150 (rank 3)
            Require(Messages.Number(rows[0], 3) == 500 && Messages.Number(rows[1], 3) == 250 && Messages.Number(rows[2], 3) == 150,
                "Rank rows must sort descending by score");
            Require((long)Messages.Number(Messages.ParsePairs(m194), 3) == 250 && (long)Messages.Number(Messages.ParsePairs(m194), 4) == 2,
                "myScore must be 250 and myRank must be 2");

            var errUnknown = res.Where(f => f.Mid == 10).Select(f => (int)(ParseOpResult(f.Body).Result ?? 0)).Last();
            Require(errUnknown == Consts.OP_ACTIVITY_NOT_EXIST, $"Unknown rank activity must return 520004, got {errUnknown}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // A10: Defaults / --save 0 / Oracle G3 隔离验证
    // =====================================================================
    private static void DefaultsAndOracleIsolation()
    {
        var defaults = PlayerState.Defaults();
        Require(!defaults.ContainsKey("activities"), "PlayerState.Defaults() must not eagerly insert activities key");

        var now = DateTimeOffset.Parse("2026-11-15T12:00:00+08:00");
        var dir = CreateArea("a10", SeededState(now));
        try
        {
            var rtNoSave = CreateRuntime(BuildOptions(dir, "--save", "0"), new MutableClock(now));
            var (_, res) = RunSession(rtNoSave,
                (142, Wire.Vi(1, 10001)),
                (136, Wire.Vi(2, 10003)),
                (193, Wire.Vi(1, 20002)));
            Require(res.Count(f => f.Mid == 10) >= 3 && !ActivityState.IsActive(rtNoSave.State.Snapshot()),
                "--save 0 must leave activities untouched and reply OpResult");

            // --tutorial-reward 0 且未激活 task 时，Oracle 登录路径不改写回放字节也不创建 activities 键
            var dirOracle = CreateArea("a10-oracle", PlayerState.Defaults());
            try
            {
                var rtOracle = CreateRuntime(BuildOptions(dirOracle, "--tutorial-reward", "0"), new MutableClock(now));
                RunSession(rtOracle);
                Require(!ActivityState.IsActive(rtOracle.State.Snapshot()),
                    "Oracle untouched login must not write activities key");
            }
            finally { Cleanup(dirOracle); }
        }
        finally { Cleanup(dir); }
    }

    private sealed class MutableClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
    }

    private sealed class MemoryDuplex(byte[] input) : Stream
    {
        private readonly MemoryStream incoming = new(input);
        public MemoryStream Output { get; } = new();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => incoming.Length;
        public override long Position { get => incoming.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => incoming.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => incoming.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => Output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => Output.WriteAsync(buffer, cancellationToken);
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
