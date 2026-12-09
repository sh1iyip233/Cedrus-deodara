using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Random;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 模块 #11（主线 / 资源 / 训练关卡 &amp; 战斗结算）功能缺口补全测试套件：
/// <list type="number">
/// <item>Luban 静态表完整性（525 关 / 36 章 / 43 训练关 / 81 关卡任务 / 69 职业 / 100% 奖励池覆盖）。</item>
/// <item>非教程关卡 Luban 掉落表（首通 / 复通 / 特权 / 随机权重 / 扫荡）及教程首通不重发。</item>
/// <item>关卡准入规则（前置通关 / 指挥官等级 / 每日次数上限 + 05:00 跨日重置 / 星期开放周期 / mid=18 计数同步）。</item>
/// <item>战斗上报与高频帧（mid=151 PostFightData + 3 次冻结兜底保留、mid=154 PostTask + 失败任务防伪造胜利、mid=149、mid=199->200、BattleMids 隔离）。</item>
/// <item>训练关编队（mid=168 全 4 类限制校验与落盘）与训练关进出（mid=159 准入 / mid=160 首通 20 钻 + mid=18）。</item>
/// </list>
/// </summary>
internal static class StageAndBattleTests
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
            ("S1 StageData Luban table integrity (525 levels / 36 chapters / 43 trainings / rewards)", StageDataIntegrity),
            ("S2 Non-tutorial Luban settlement & sweep drops (first-clear / repeat / premium / random)", LubanDropsSettlementAndSweep),
            ("S3 Stage entry gates (Unlocks, DailyLimit + 05:00 rollover, WeekDays schedule, mid=18 sync)", StageEntryGatesAndPeriodRollover),
            ("S4 Battle reports (PostFightData + freeze guard, PostTask + fail-task guard, mid=149, mid=199->200)", BattleReportsAndHighFreqMids),
            ("S5 Training team creation (mid=168 restrictions & persistence) and mid=159/160 flow", TrainingTeamAndStageFlow),
            ("S6 Unlock uses real stage IDs and bad battle configuration preserves settlement", UnlockAndSettlementConfiguration)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void UnlockAndSettlementConfiguration()
    {
        const long oldTaskId = 5104201;
        const long customLevelId = 999998;
        var state = BaseState(60, 500, (oldTaskId, [1L, 1L, 1L]));
        var dir = CreateArea("unlock", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir, "--unlock", "1", "--unlock-star", "1", "--extra-levels", customLevelId.ToString(),
                "--battle-mids", "120,186"), new MutableClock(DateTimeOffset.Parse("2026-11-26T12:00:00+08:00")));
            var records = rt.State.Snapshot().Map("levels");
            Require(!records.ContainsKey(oldTaskId.ToString()), "Old task ID must be removed from the stage records");
            Require(records.Count == StageData.Levels.Count + 1 && TaskEvaluator.IsLevelPassed(rt.State.Snapshot(), customLevelId),
                "Unlock must use the real level table and retain explicitly configured extra stages");
            var levelFrame = rt.Patcher.Patch(rt.Replay.State, 300001).Single(f => ReplayFrames.Mid(f) == 18);
            Require(Messages.ParseMid18(levelFrame[2..]).Map("levels").Count == records.Count, "Login must sync all unlocked stages");

            File.WriteAllText(Path.Combine(dir, "battle_mids.txt"), "120-9999999999");
            var frames = SendAfterLogin(rt, (19, EnterReq(100101)), (20, ExitReq("17179171_100101_1", ok: true, stars: [1, 1, 1])));
            Require(frames.Any(f => f.Mid == 10 && ParseOp(f.Body) == (20, 0)) && frames.Count(f => f.Mid == 186) == 1 &&
                    frames.Any(f => f.Mid == 120), "Malformed configuration must use the fallback without discarding or overwriting the settlement UI");
        }
        finally { Cleanup(dir); }
    }

    private static string CreateArea(string name, OrderedMap? state = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-stage-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? PlayerState.Defaults(), 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        TestFixtures.WriteEmptyMailbox(dir);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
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

    private static List<(int Mid, byte[] Body)> SendAfterLogin(ServerRuntime runtime, params (int Mid, byte[] Body)[] packets)
    {
        const ulong marker = 123456789UL;
        using var wire = new DuplexStream(EncodeClientSession(runtime.InitialSbox,
            [(6, [0x08, 0xec, 0x07]), (3, Wire.Vi(1, marker)), .. packets]));
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 168)").GetAwaiter().GetResult();
        var all = ReadFrames(wire.Output);
        var idx = all.FindIndex(f => f.Mid == 4 && Messages.ParsePairs(f.Body).GetValueOrDefault(1) == marker);
        Require(idx >= 0, "Missing ping marker mid=4 after login");
        return all.Skip(idx + 1).ToList();
    }

    private static (ulong MsgId, ulong Result) ParseOp(byte[] body)
    {
        var p = Messages.ParsePairs(body);
        return (Messages.Number(p, 1), Messages.Number(p, 2));
    }

    private static (long Source, long SourceId, Dictionary<long, long> Items) ParseMid23(byte[] body)
    {
        var fields = Wire.Walk(body).ToList();
        var pairs = Messages.ParsePairs(body);
        var src = (long)Messages.Number(pairs, 1);
        var srcId = (long)Messages.Number(pairs, 2);
        var ids = Wire.Unpack(fields.First(f => f.Number == 3 && f.Type == 2).Bytes);
        var counts = Wire.Unpack(fields.First(f => f.Number == 4 && f.Type == 2).Bytes);
        var map = new Dictionary<long, long>();
        for (var i = 0; i < ids.Length; i++) map[(long)ids[i]] = (long)counts[i];
        return (src, srcId, map);
    }

    private static long ItemCount(OrderedMap data, long itemId) =>
        data.Map("items").Get(itemId.ToString()) is List<object?> list && list.Count > 0 ? J.Int(list[0]) : 0L;

    private static OrderedMap BaseState(int commanderLevel, long stamina, params (long Id, long[] Stars)[] passedLevels)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["4"] = 1793967095L;
        state.Map("props")["8"] = (long)commanderLevel;
        state.Map("items")["4"] = new List<object?> { stamina, Consts.DEFAULT_ITEM_EXPIRY };
        foreach (var (id, stars) in passedLevels)
            state.Map("levels")[id.ToString()] = new List<object?>
            {
                1L, stars.Cast<object?>().ToList(), new List<object?> { 1L }, 0L, 0L, 0L
            };
        return state;
    }

    private static byte[] EnterReq(long levelId, long teamIdx = 0, long taskTotal = 2) =>
        Wire.Cat(Wire.Vi(1, (ulong)levelId), Wire.Vi(2, (ulong)teamIdx), Wire.Vi(3, (ulong)taskTotal));

    private static byte[] ExitReq(string guid, bool ok, long[]? stars = null, long kill = 3, (long Job, long Count)[]? killByJob = null)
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

    private static byte[] SweepReq(long levelId, long count) =>
        Wire.Cat(Wire.Vi(1, (ulong)levelId), Wire.Vi(2, 0), Wire.Vi(3, (ulong)count));

    private static byte[] PostFightUnit(long id, int type, int atk, int def, int hp, int shield, int unitId) =>
        Wire.Ld(1, Wire.Cat(
            Wire.Vi(1, unchecked((ulong)id)),
            type != 0 ? Wire.Vi(2, unchecked((ulong)type)) : [],
            Wire.Vi(3, unchecked((ulong)atk)),
            Wire.Vi(4, unchecked((ulong)def)),
            Wire.Vi(5, unchecked((ulong)hp)),
            Wire.Vi(6, unchecked((ulong)shield)),
            Wire.Vi(7, unchecked((ulong)unitId))));

    private static byte[] CreateTrainingTeamReq(long trainingId, (int Type, long UnitId)[] units, long[]? skills = null)
    {
        var parts = new List<byte[]> { Wire.Vi(1, (ulong)trainingId) };
        foreach (var (t, u) in units)
            parts.Add(Wire.Ld(2, Wire.Cat(t != 0 ? Wire.Vi(1, unchecked((ulong)t)) : [], Wire.Vi(2, (ulong)u))));
        if (skills is { Length: > 0 })
            parts.Add(Wire.Ld(3, Wire.Pack(skills.Select(x => (ulong)x))));
        return Wire.Cat(parts);
    }

    // =====================================================================
    // S1: Luban 配置表完整性
    // =====================================================================
    private static void StageDataIntegrity()
    {
        Require(StageData.Levels.Count == 525, $"Expected 525 DataLevel rows, got {StageData.Levels.Count}");
        Require(StageData.Chapters.Count == 36, $"Expected 36 DataChapter rows, got {StageData.Chapters.Count}");
        Require(StageData.TrainingsById.Count == 43, $"Expected 43 DataTrainingLevel rows, got {StageData.TrainingsById.Count}");
        Require(StageData.KnownLevelTasks.Count == 81, $"Expected 81 DataLevelTask IDs, got {StageData.KnownLevelTasks.Count}");
        Require(StageData.CharacterJobs.Count == 69, $"Expected 69 character jobs, got {StageData.CharacterJobs.Count}");

        foreach (var lv in StageData.Levels.Values)
        {
            foreach (var rid in lv.NormalRewardIds.Concat(lv.FirstRewardIds).Concat(lv.RandomRewardIds).Concat(lv.PremiumRewardIds))
                Require(StageData.GetRewardPool(rid) is { Length: > 0 }, $"Level {lv.Id} references missing reward pool {rid}");
        }

        Require(StageData.TryGetLevel(100101, out var lv100101) && lv100101.Unlocks == "LevelPass(100005)" && lv100101.NormalRewardIds.Length == 4, "100101 config mismatch");
        Require(StageData.TryGetLevel(610208, out var boss) && boss.DailyLimit == 3 && boss.MaxSweep == 3, "610208 dailyLimit mismatch");
        Require(StageData.TryGetChapter(2001, out var resCh) && resCh.WeekDays.Length == 7, "Chapter 2001 WeekDays mismatch");
        Require(StageData.TryGetTrainingById(701, out var t701) && t701.LevelId == 330101 && t701.Restrictions.Length == 2, "Training 701 config mismatch");

        // HotConfig 排除表必须覆盖 149/151/154/168/186/199/200 且不破坏 120-122
        var hotDir = CreateArea("hot-exclude");
        try
        {
            File.WriteAllText(Path.Combine(hotDir, "battle_mids.txt"), "120-220");
            var hot = new HotConfig(hotDir);
            var mids = hot.ReadBattleMids();
            Require(mids.Contains(120) && mids.Contains(121) && mids.Contains(122), "120-122 must remain for G3");
            foreach (var realMid in new long[] { 149, 151, 154, 159, 160, 164, 168, 176, 177, 186, 199, 200 })
                Require(!mids.Contains(realMid), $"BattleMids must exclude real protocol mid={realMid}");
        }
        finally { Cleanup(hotDir); }
    }

    // =====================================================================
    // S2: 非教程关卡 Luban 掉落表（首通 / 复通 / 特权 / 随机 / 扫荡）
    // =====================================================================
    private static void LubanDropsSettlementAndSweep()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T12:00:00+08:00"));
        var state = BaseState(60, 1000, (100005, [1, 1, 1]), (100105, [1, 1, 1]));
        var dir = CreateArea("luban-drops", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1) 首通主线 100101：Normal(1000x200, 3x960, 1x400, 104101x1) + First(1x8000) + mid=186
            var firstFrames = SendAfterLogin(rt,
                (19, EnterReq(100101)),
                (20, ExitReq("17179171_100101_1", ok: true, stars: [1, 1, 1])));
            var m23First = firstFrames.Where(f => f.Mid == 23).Select(f => ParseMid23(f.Body)).ToList();
            Require(m23First.Count == 2, $"First clear 100101 expected 2 mid=23 (normal+first), got {m23First.Count}");
            Require(m23First[0].Source == Consts.SRC_LEVEL_NORMAL && m23First[0].SourceId == 100101
                && m23First[0].Items[1] == 400 && m23First[0].Items[3] == 960 && m23First[0].Items[104101] == 1 && m23First[0].Items[1000] == 200,
                "100101 normal drop items mismatch");
            Require(m23First[1].Source == Consts.SRC_LEVEL_FIRST && m23First[1].Items[1] == 8000,
                "100101 first-clear drop mismatch");
            Require(firstFrames.Any(f => f.Mid == 186), "100101 must emit mid=186 settle UI");

            var afterFirst = rt.State.Snapshot();
            Require(ItemCount(afterFirst, 1) == 8400 && ItemCount(afterFirst, 3) == 960 && ItemCount(afterFirst, 104101) == 1,
                "100101 first clear inventory totals mismatch");

            // 2) 复通 100101 + 激活特权（logic[27] > nowSec）：不再发 First(8000)，额外发 Premium(source=67: 1x200, 3x480)
            rt.State.Mutate(d => d.Map("logic")["27"] = clock.UnixSeconds + 86400L, save: true);
            var secondFrames = SendAfterLogin(rt,
                (19, EnterReq(100101)),
                (20, ExitReq("17179171_100101_2", ok: true, stars: [1, 1, 1])));
            var m23Second = secondFrames.Where(f => f.Mid == 23).Select(f => ParseMid23(f.Body)).ToList();
            Require(m23Second.Count == 2 && m23Second[0].Source == Consts.SRC_LEVEL_NORMAL && m23Second[1].Source == Consts.SRC_LEVEL_PREMIUM,
                $"Repeat clear + premium expected sources [0,67], got [{string.Join(",", m23Second.Select(x => x.Source))}]");
            Require(m23Second[1].Items[1] == 200 && m23Second[1].Items[3] == 480, "100101 premium drop mismatch");
            var afterSecond = rt.State.Snapshot();
            Require(ItemCount(afterSecond, 1) == 8400 + 400 + 200, $"Repeat clear must not re-grant first P, got P={ItemCount(afterSecond, 1)}");

            // 3) 资源本 200101 结算与扫荡 x2：发放真实金币掉落（每趟 P:10000 + ChaExp:960 + ActorExp:200 + 特权 P:5000/ChaExp:480）
            var resClear = SendAfterLogin(rt,
                (19, EnterReq(200101)),
                (20, ExitReq("17179171_200101_1", ok: true, stars: [1, 1, 1])));
            var resM23 = resClear.Where(f => f.Mid == 23).Select(f => ParseMid23(f.Body)).ToList();
            Require(resM23[0].Items[1] == 10000 && resM23[0].Items[3] == 960 && resM23[0].Items[1000] == 200, "200101 Luban normal drop mismatch");

            var sweepFrames = SendAfterLogin(rt, (63, SweepReq(200101, 2)));
            var swM23 = sweepFrames.Where(f => f.Mid == 23).Select(f => ParseMid23(f.Body)).ToList();
            Require(swM23.Count == 2 && swM23[0].Source == Consts.SRC_LEVEL_NORMAL && swM23[1].Source == Consts.SRC_LEVEL_PREMIUM,
                "200101 sweep expected normal + premium buckets");
            Require(swM23[0].Items[1] == 20000 && swM23[0].Items[3] == 1920 && swM23[0].Items[1000] == 400, "200101 sweep x2 normal totals mismatch");
            Require(swM23[1].Items[1] == 10000 && swM23[1].Items[3] == 960, "200101 sweep x2 premium totals mismatch");

            // 4) WeightRandom 掉落池（8010102）在固定种子下确定性可复现
            var rngA = new PythonRandom(42);
            var rngB = new PythonRandom(42);
            var rollA = StageService.RollRewardPools([8010102L], rngA, times: 20);
            var rollB = StageService.RollRewardPools([8010102L], rngB, times: 20);
            Require(rollA.SequenceEqual(rollB), "WeightRandom pool must be deterministic under fixed seed");
            Require(rollA.Count == 1 && rollA[0].Id == 100002 && rollA[0].Count is > 0 and < 20,
                $"WeightRandom pool 8010102 expected partial hit in 20 rolls, got {rollA.FirstOrDefault()}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // S3: 关卡准入规则（前置解锁、每日上限 + 05:00 跨日重置、星期开放周期、mid=18 计数同步）
    // =====================================================================
    private static void StageEntryGatesAndPeriodRollover()
    {
        // 1) 星期周期纯函数验证（05:00 UTC+8 游戏日边界：周四 04:59 算周三=3，05:00 算周四=4）
        var monWedFri = new StageData.ChapterDef(9999, 1, 0, [1, 3, 5], -1, 0);
        var thu0459 = DateTimeOffset.Parse("2026-11-26T04:59:59+08:00"); // GameDate = Wed (3)
        var thu0500 = DateTimeOffset.Parse("2026-11-26T05:00:00+08:00"); // GameDate = Thu (4)
        Require(StageService.IsChapterOpenToday(monWedFri, thu0459), "Thu 04:59 UTC+8 belongs to Wed (open)");
        Require(!StageService.IsChapterOpenToday(monWedFri, thu0500), "Thu 05:00 UTC+8 belongs to Thu (closed)");

        // 2) 前置未解锁拒绝 22015：Lv=10 且未通 100005 时，100101 (LevelPass(100005)) 和 200105 (ActorLevel(58)|LevelPass(200104)) 均拒绝
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T10:00:00+08:00"));
        var state = BaseState(10, 500, (610207, [1, 1, 1]), (610208, [1, 1, 1]));
        var dir = CreateArea("gates", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            var locked1 = SendAfterLogin(rt, (19, EnterReq(100101)));
            Require(locked1.Count == 1 && locked1[0].Mid == 10 && ParseOp(locked1[0].Body) == (19, Consts.OP_LEVEL_NOT_OPEN),
                $"Locked 100101 must fail {Consts.OP_LEVEL_NOT_OPEN}, got {ParseOp(locked1[0].Body)}");

            var locked2 = SendAfterLogin(rt, (19, EnterReq(200105)));
            Require(locked2.Count == 1 && locked2[0].Mid == 10 && ParseOp(locked2[0].Body) == (19, Consts.OP_LEVEL_NOT_OPEN),
                $"ActorLevel+LevelPass locked 200105 must fail {Consts.OP_LEVEL_NOT_OPEN}");

            var unknownEnter = SendAfterLogin(rt, (19, EnterReq(999999)));
            Require(unknownEnter.Count == 1 && unknownEnter[0].Mid == 10 && ParseOp(unknownEnter[0].Body) == (19, Consts.OP_LEVEL_SCHEMA_NOT_EXIST),
                $"Unknown level 999999 must fail {Consts.OP_LEVEL_SCHEMA_NOT_EXIST}");

            // 3) 单关每日上限（610208 DailyLimit=3）：扫荡 2 次 + 通关 1 次 = 3/3，第 4 次进关/扫荡均拒绝 22029
            var sw2 = SendAfterLogin(rt, (63, SweepReq(610208, 2)));
            Require(sw2.Any(f => f.Mid == 10 && ParseOp(f.Body) == (63, 0)), "610208 sweep x2 must succeed");
            Require(sw2.Any(f => f.Mid == 18), "610208 sweep with DailyLimit must push mid=18 delta");
            Require(StageState.LevelDayCount(rt.State.Snapshot(), 610208) == 2 && StageState.LevelSweepDayCount(rt.State.Snapshot(), 610208) == 2,
                "610208 dayPassCount/sweepDayPassCount should be 2");

            // 尝试再扫荡 2 次（2+2 > 3）应拒绝 22029
            var swOver = SendAfterLogin(rt, (63, SweepReq(610208, 2)));
            Require(swOver.Count == 1 && swOver[0].Mid == 10 && ParseOp(swOver[0].Body) == (63, Consts.OP_LEVEL_DAILY_COUNT_LIMIT),
                $"610208 sweep 2+2>3 must fail {Consts.OP_LEVEL_DAILY_COUNT_LIMIT}, got {ParseOp(swOver[0].Body)}");

            // 第 3 次进关 + 通关放行并计为 3/3
            var run3 = SendAfterLogin(rt,
                (19, EnterReq(610208)),
                (20, ExitReq("17179171_610208_3", ok: true, stars: [1, 1, 1])));
            Require(run3.Any(f => f.Mid == 10 && ParseOp(f.Body) == (20, 0)), "610208 3rd clear must succeed");
            Require(StageState.LevelDayCount(rt.State.Snapshot(), 610208) == 3, "610208 dayPassCount should be 3");

            // mid=18 登录全量应携带 day_pass_count=3 (f7)
            var patchedLogin = rt.Patcher.Patch(rt.Replay.State, 300001);
            var login18 = patchedLogin.First(f => ReplayFrames.Mid(f) == 18);
            var parsed18 = Messages.ParseMid18(login18[2..]);
            var rec610208 = parsed18.Map("levels").List("610208");
            Require(J.Int(rec610208[5]) == 3, $"Login mid=18 610208 f7 day_pass_count expected 3, got {J.Int(rec610208[5])}");

            // 第 4 次进关被拒绝 22029
            var enter4 = SendAfterLogin(rt, (19, EnterReq(610208)));
            Require(enter4.Count == 1 && enter4[0].Mid == 10 && ParseOp(enter4[0].Body) == (19, Consts.OP_LEVEL_DAILY_COUNT_LIMIT),
                $"610208 4th enter must fail {Consts.OP_LEVEL_DAILY_COUNT_LIMIT}");

            // 4) 跨次日 05:00 UTC+8 后自动清零，可重新进关
            clock.UtcNow = DateTimeOffset.Parse("2026-11-27T05:00:01+08:00");
            var nextDayEnter = SendAfterLogin(rt, (19, EnterReq(610208)));
            Require(nextDayEnter.Any(f => f.Mid == 10 && ParseOp(f.Body) == (19, 0)), "After 05:00 rollover, 610208 must be enterable again");
            Require(StageState.LevelDayCount(rt.State.Snapshot(), 610208) == 0, "Rollover must reset dayPassCount to 0");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // S4: 战斗上报校验（PostFightData + 冻结兜底、PostTask + 失败防伪造、mid=149、mid=199->200）
    // =====================================================================
    private static void BattleReportsAndHighFreqMids()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T14:00:00+08:00"));
        var state = BaseState(60, 500, (100005, [1, 1, 1]));
        state["taskDay"] = GameClock.DayKey(clock.UtcNow);
        state["taskWeek"] = GameClock.WeekKey(clock.UtcNow);
        var dir = CreateArea("battle-reports", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1) mid=149 Clt_G_Login -> OpResult(149, 0); mid=199 Clt_Mg_FriendList(2) -> mid=200 (10 02)
            var misc = SendAfterLogin(rt,
                (149, []),
                (199, Wire.Vi(1, 2)));
            Require(misc.Count == 2, $"Expected 2 responses for 149+199, got [{string.Join(",", misc.Select(f => f.Mid))}]");
            Require(misc[0].Mid == 10 && ParseOp(misc[0].Body) == (149, 0), "mid=149 must return OpResult(149, 0)");
            Require(misc[1].Mid == 200 && misc[1].Body.AsSpan().SequenceEqual(new byte[] { 0x10, 0x02 }),
                $"mid=199(type=2) must return mid=200 body=1002, got mid={misc[1].Mid} hex={Convert.ToHexString(misc[1].Body)}");

            // 2) PostFightData (mid=151) 正常上报通过、负血量异常上报拒绝 22019
            var goodUnit = PostFightUnit(107, 0, 251, 250, 525, 974, 100011);
            var badUnit = PostFightUnit(107, 0, 251, 250, -50, 974, 100011);
            var pfFrames = SendAfterLogin(rt,
                (19, EnterReq(100101)),
                (151, goodUnit),
                (151, badUnit));
            var pfOps = pfFrames.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 151).Select(f => ParseOp(f.Body).Result).ToArray();
            Require(pfOps.SequenceEqual([0UL, (ulong)Consts.OP_LEVEL_UNITS_DATA_ERROR]),
                $"PostFightData expected [0, {Consts.OP_LEVEL_UNITS_DATA_ERROR}], got [{string.Join(",", pfOps)}]");

            // 3) PostTask (mid=154) 未知任务拒绝 22020；上报 FailTaskId(20100) 后伪造 ok=true 被拒绝 22020
            var failFrames = SendAfterLogin(rt,
                (19, EnterReq(100101)),
                (154, Wire.Vi(1, 999999)),  // unknown task -> 22020
                (154, Wire.Vi(1, 20100)),   // FailTaskId -> 0
                (20, ExitReq("17179171_100101_9", ok: true, stars: [1, 1, 1]))); // forged victory -> 22020
            var ptOps = failFrames.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 154).Select(f => ParseOp(f.Body).Result).ToArray();
            Require(ptOps.SequenceEqual([(ulong)Consts.OP_LEVEL_TASK_DATA_ERROR, 0UL]),
                $"PostTask expected [{Consts.OP_LEVEL_TASK_DATA_ERROR}, 0], got [{string.Join(",", ptOps)}]");
            var exit20 = failFrames.First(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 20);
            Require(ParseOp(exit20.Body).Result == Consts.OP_LEVEL_TASK_DATA_ERROR,
                $"Victory after FailTaskId without SuccessTaskId must fail {Consts.OP_LEVEL_TASK_DATA_ERROR}");
            Require(!TaskEvaluator.IsLevelPassed(rt.State.Snapshot(), 100101), "Rejected forged victory must not mark 100101 passed");

            // Paused tutorial battles send identical snapshots without a success task.
            var paused = SendAfterLogin(rt,
                (19, EnterReq(100101)), (151, goodUnit), (151, goodUnit), (151, goodUnit), (151, goodUnit));
            Require(paused.Count(f => f.Mid == 10 && ParseOp(f.Body) == (151, Consts.OP_OK)) == 4 &&
                    !TaskEvaluator.IsLevelPassed(rt.State.Snapshot(), 100101), "A paused battle must not auto-settle");

            // The fallback remains available when the battle already reported its success task.
            var frozen = SendAfterLogin(rt,
                (19, EnterReq(100101)),
                (154, Wire.Vi(1, 10100)),
                (151, goodUnit),
                (151, goodUnit),
                (151, goodUnit),
                (151, goodUnit));
            Require(frozen.Any(f => f.Mid == 18) && TaskEvaluator.IsLevelPassed(rt.State.Snapshot(), 100101),
                "mid=151 3x repeated payload must still trigger freeze-guard auto settlement");
            var stars100101 = LevelStarRewardService.LevelStars(rt.State.Snapshot(), 100101);
            Require(stars100101.SequenceEqual([1L, 0L, 0L]), $"Freeze guard must settle [1,0,0], got [{string.Join(",", stars100101)}]");
            var late = SendAfterLogin(rt, (151, goodUnit), (151, goodUnit), (151, goodUnit), (151, goodUnit));
            Require(late.Count(f => f.Mid == 10 && ParseOp(f.Body) == (151, Consts.OP_OK)) == 4 && late.All(f => f.Mid != 18),
                "Late snapshots must not settle the last persisted stage again");

            // 5) 非法星级（4 颗星 / 非 0/1 值）拒绝 22005 / 22003
            var badStars = SendAfterLogin(rt,
                (20, ExitReq("17179171_100101_10", ok: true, stars: [1, 1, 1, 1])),
                (20, ExitReq("17179171_100101_11", ok: true, stars: [1, 2, 0])));
            var badStarRcs = badStars.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 20).Select(f => ParseOp(f.Body).Result).ToArray();
            Require(badStarRcs.SequenceEqual([(ulong)Consts.OP_LEVEL_STAR_TOO_LARGE, (ulong)Consts.OP_LEVEL_STAR_INVALID]),
                $"Invalid star payloads expected [22005, 22003], got [{string.Join(",", badStarRcs)}]");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // S5: 训练关编队（mid=168）与训练关进出（mid=159/160）
    // =====================================================================
    private static void TrainingTeamAndStageFlow()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T15:00:00+08:00"));
        var state = BaseState(10, 200); // 尚未通关 100005
        var dir = CreateArea("training", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1) 未通 100005 进训练关 330101 -> 拒绝 22015；未知训练关 999999 -> 拒绝 22022
            var enterLocked = SendAfterLogin(rt,
                (159, Wire.Vi(1, 330101)),
                (159, Wire.Vi(1, 999999)));
            var enterRcs = enterLocked.Where(f => f.Mid == 10).Select(f => ParseOp(f.Body).Result).ToArray();
            Require(enterRcs.SequenceEqual([(ulong)Consts.OP_LEVEL_NOT_OPEN, (ulong)Consts.OP_LEVEL_TRAINING_SCHEMA_NOT_EXIST]),
                $"mid=159 gate expected [22015, 22022], got [{string.Join(",", enterRcs)}]");

            // 2) mid=168 CreateTrainingTeam 校验：
            //    训练关 701 (330101): TeamJobCount(3,2,2) + TeamCharacterCount(2,2)|TeamVehicleCount(0,0)
            //    (角色 100004/100005 均为 Job=3；100003 为 Job=2)
            var t168Tests = SendAfterLogin(rt,
                // 未知训练关 -> 22022
                (168, CreateTrainingTeamReq(9999, [(0, 100004), (0, 100005)])),
                // 重复单位 -> 22024
                (168, CreateTrainingTeamReq(701, [(0, 100004), (0, 100004)])),
                // 职业不符（1个Job=3 + 1个Job=2）-> 20129
                (168, CreateTrainingTeamReq(701, [(0, 100004), (0, 100003)])),
                // 带了载具（要求 TeamVehicleCount(0,0)）-> 20131
                (168, CreateTrainingTeamReq(701, [(0, 100004), (0, 100005), (2, 300008)])),
                // 合法编队（2个Job=3 角色，无载具）-> 0
                (168, CreateTrainingTeamReq(701, [(0, 100004), (0, 100005)], [915])),
                // 训练关 707 (330107): TeamCharacterIDs(100003)|TeamVehicleCount(1,1) + TeamCharacterCount(1,1)
                // 缺少指定角色 100003 -> 20133
                (168, CreateTrainingTeamReq(707, [(0, 100004), (2, 300008)])),
                // 合法 707 编队 -> 0
                (168, CreateTrainingTeamReq(707, [(0, 100003), (2, 300008)])));

            var rcs168 = t168Tests.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 168).Select(f => ParseOp(f.Body).Result).ToArray();
            var expected168 = new ulong[]
            {
                Consts.OP_LEVEL_TRAINING_SCHEMA_NOT_EXIST,
                Consts.OP_LEVEL_UNIT_REPEAT,
                Consts.OP_TEAM_JOB_COUNT_ERROR,
                Consts.OP_TEAM_VEHICLE_COUNT_ERROR,
                Consts.OP_OK,
                Consts.OP_TEAM_CHARACTER_IDS_ERROR,
                Consts.OP_OK
            };
            Require(rcs168.SequenceEqual(expected168),
                $"mid=168 restriction codes mismatch: got [{string.Join(",", rcs168)}], expected [{string.Join(",", expected168)}]");

            // 验证落盘持久化（重新加载 PlayerState 后仍保留）
            var reloaded = PlayerState.Load(dir);
            var saved701 = StageState.GetTrainingTeam(reloaded.Snapshot(), 701);
            var saved707 = StageState.GetTrainingTeam(reloaded.Snapshot(), 707);
            Require(saved701 is { LevelId: 330101 } && saved701.Units.Length == 2 && saved701.Skills.SequenceEqual([915L]),
                "Training team 701 did not persist cleanly");
            Require(saved707 is { LevelId: 330107 } && saved707.Units.Length == 2,
                "Training team 707 did not persist cleanly");

            // 3) 通关 100005 后进出训练关 330101：首通发放 20 钻 (source=52) + mid=18 增量 + OpResult(160, 0)，复通不再重发
            rt.State.MarkLevel(100005, [1, 1, 1], [1], 1);
            rt.State.Save();
            var firstClear = SendAfterLogin(rt,
                (159, Wire.Vi(1, 330101)),
                (160, Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])), Wire.Ld(3, Utf8.Encode("17179171_100101_1")))),
                (160, Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])), Wire.Ld(3, Utf8.Encode("17179171_330101_1")))));
            Require(firstClear.Any(f => f.Mid == 10 && ParseOp(f.Body) == (160, Consts.OP_LEVEL_EXIT_INVALID)) &&
                    !TaskEvaluator.IsLevelPassed(rt.State.Snapshot(), 100101), "Training must reject a result for another stage and keep the real attempt active");
            Require(firstClear.Any(f => f.Mid == 10 && ParseOp(f.Body) == (159, 0)), "mid=159 must succeed after 100005 passed");
            var m23Train = ParseMid23(firstClear.First(f => f.Mid == 23).Body);
            Require(m23Train.Source == Consts.SRC_TRAINING_LEVEL && m23Train.Items[2] == 20,
                $"Training 330101 first clear must grant 20 diamonds on source=52, got src={m23Train.Source} d={m23Train.Items.GetValueOrDefault(2)}");
            Require(firstClear.Any(f => f.Mid == 18), "mid=160 clear must push mid=18 delta");
            Require(firstClear.Any(f => f.Mid == 10 && ParseOp(f.Body) == (160, 0)), "mid=160 must return OpResult(160, 0)");
            Require(ItemCount(rt.State.Snapshot(), 2) == 20, "Player diamond balance should be 20");

            var repeatClear = SendAfterLogin(rt,
                (159, Wire.Vi(1, 330101)),
                (160, Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Wire.Pack([1UL, 1UL, 1UL])), Wire.Ld(3, Utf8.Encode("17179171_330101_2")))));
            Require(!repeatClear.Any(f => f.Mid == 23), "Repeat training clear must not emit mid=23");
            Require(ItemCount(rt.State.Snapshot(), 2) == 20, "Repeat training clear must not re-grant diamonds");
        }
        finally { Cleanup(dir); }
    }

    private sealed class MutableClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public long UnixSeconds => UtcNow.ToUnixTimeSeconds();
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
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => incoming.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => Output.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => Output.WriteAsync(buffer, cancellationToken);
        public override void Flush() => Output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => Output.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { incoming.Dispose(); Output.Dispose(); } base.Dispose(disposing); }
    }
}
