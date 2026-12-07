using System.Buffers.Binary;
using System.Globalization;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

internal static class CultivationTests
{
    private static string root = "", serverDir = "", captureDir = "", evidenceRoot = "";

    public static IEnumerable<(string Name, Action Run)> Create(string[] args)
    {
        var dir = new DirectoryInfo(args.Length > 0 ? Path.GetFullPath(args[0]) : AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "NldServer.sln")))
            dir = dir.Parent ?? throw new InvalidOperationException("Missing server-net root");
        root = dir.FullName;
        var xsWork = Path.GetFullPath(Path.Combine(root, ".."));
        serverDir = Path.Combine(xsWork, "server");
        captureDir = Directory.Exists(Path.Combine(xsWork, "capture"))
            ? Path.Combine(xsWork, "capture")
            : Path.Combine(xsWork, "backup", "pre-migration-20261111_174249", "context", "xs_work", "capture");
        evidenceRoot = Path.Combine(root, "evidence", "cultivation");
        return
        [
            ("Cultivation config Tier A load and empty fallback", ConfigLoadAndFallback),
            ("Cultivation mid=14 level upgrade, residual EXP, caps and type=0 oracle preservation", LevelUpgradeAndCaps),
            ("Cultivation mid=14 break, ultra skills (0/1/2) and awake upgrades", BreakSkillAndAwakeUpgrades),
            ("Cultivation mid=28 favor gift lv1..10, skin unlock/equip and single selectable boxes", FavorSkinAndSingleBoxes),
            ("Cultivation mid=145 multi-box, mid=58 cert/skin exchange and mid=87 check character", MultiBoxExchangeAndCheck),
            ("Cultivation official cert rules: dup conversion (mid=22/55/28/145/43) and mid=169 disassemble", OfficialCertAndDisassembleRules),
            ("Cultivation gacha diamond fallback (mid=22) and official OpResult error codes", GachaDiamondFallbackAndOpResultCodes)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap state, bool includeCultivationJson = true)
    {
        var dir = Path.Combine(evidenceRoot, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state, 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        File.Copy(Path.Combine(serverDir, "mails.json"), Path.Combine(dir, "mails.json"), true);
        if (includeCultivationJson)
            File.Copy(Path.Combine(serverDir, "cultivation.json"), Path.Combine(dir, "cultivation.json"), true);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static void CleanupArea(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static ServerRuntime CreateRuntime(string dataDir, params string[] extra)
    {
        var opts = Options.Parse(new[]
        {
            "--data-dir", dataDir,
            "--capture-dir", captureDir,
            "--rng-seed", "20261111",
            "--save", "1",
            "--tutorial-reward", "0",
            "--tutorial-team", "0",
            "--sweep-settle", "0",
            "--battle-mids", ""
        }.Concat(extra).ToArray());
        return new(opts, new FixedClock(), new Log(null, new FixedClock(), TextWriter.Null));
    }

    private static OrderedMap BaseSeededState(long commanderLevel = 60)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["8"] = commanderLevel;
        state.Map("props")["9"] = 0L;
        return state;
    }

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static long ItemCount(OrderedMap data, long id) =>
        data.Map("items").Get(Key(id)) is List<object?> { Count: > 0 } item ? J.Int(item[0]) : 0L;

    private static void SetItem(OrderedMap state, long id, long count) =>
        state.Map("items")[Key(id)] = new List<object?> { count, Consts.DEFAULT_ITEM_EXPIRY };

    private static byte[] EncodeUpgrade(long cid, int type, long target, int skillIdx = 0) =>
        Wire.Cat(
            Wire.Vi(1, (ulong)cid),
            Wire.Vi(2, unchecked((ulong)(long)type)),
            Wire.Vi(3, unchecked((ulong)target)),
            skillIdx != 0 ? Wire.Vi(4, unchecked((ulong)(long)skillIdx)) : []);

    private static byte[] EncodeUseItem(long id, long count, long param = 0, bool isPush = true) =>
        Wire.Cat(
            Wire.Vi(1, (ulong)id),
            Wire.Vi(2, (ulong)count),
            param != 0 ? Wire.Vi(3, (ulong)param) : [],
            isPush ? Wire.Vi(4, 1) : []);

    private static byte[] EncodeUseItems(long id, long[] targetIds, long[] counts, bool packed = true, bool isPush = true) =>
        Wire.Cat(
            Wire.Vi(1, (ulong)id),
            packed
                ? Wire.Ld(2, Wire.Pack(targetIds.Select(x => (ulong)x)))
                : Wire.Cat(targetIds.Select(x => Wire.Vi(2, (ulong)x))),
            packed
                ? Wire.Ld(3, Wire.Pack(counts.Select(x => (ulong)x)))
                : Wire.Cat(counts.Select(x => Wire.Vi(3, (ulong)x))),
            isPush ? Wire.Vi(4, 1) : []);

    private static byte[] EncodeExchange(long id, long count, long targetId) =>
        Wire.Cat(Wire.Vi(1, (ulong)id), Wire.Vi(2, (ulong)count), Wire.Vi(3, (ulong)targetId));

    private static List<(int Mid, byte[] Body)> RunAfterLogin(ServerRuntime runtime, params (int Mid, byte[] Body)[] requests)
    {
        var loginOnly = RawSession(runtime);
        if (requests.Length == 0) return [];
        var all = RawSession(runtime, requests);
        Require(all.Count >= loginOnly.Count, $"Expected at least {loginOnly.Count} login frames, got {all.Count}");
        return all.Skip(loginOnly.Count).ToList();
    }

    private static List<(int Mid, byte[] Body)> RawSession(ServerRuntime runtime, params (int Mid, byte[] Body)[] requests)
    {
        using var ms = new MemoryStream();
        var hello = new byte[] { 1, 0, 0, 0, 0, 0, 10, 8, 0, 0, 0, 0, 0, 0, 0, 0 };
        ms.Write(FrameCodec.Encode(new Rc4(runtime.InitialSbox).Xor(hello)));
        var cipher = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        uint seq = 1;
        foreach (var (mid, body) in new[] { (6, new byte[] { 0x08, 0xec, 0x07 }) }.Concat(requests))
        {
            var plain = new byte[body.Length + 6];
            BinaryPrimitives.WriteUInt16LittleEndian(plain, (ushort)mid);
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2), seq++);
            body.CopyTo(plain, 6);
            ms.Write(FrameCodec.Encode(cipher.Xor(plain)));
        }
        using var wire = new MemoryDuplex(ms.ToArray());
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 145)").GetAwaiter().GetResult();
        wire.Output.Position = 0;
        var frames = new List<(int Mid, byte[] Body)>();
        while (FrameCodec.ReadAsync(wire.Output).AsTask().GetAwaiter().GetResult() is { } raw)
        {
            if (raw.Length < 2) continue;
            frames.Add((BinaryPrimitives.ReadUInt16LittleEndian(raw), raw[2..]));
        }
        return frames;
    }

    private static (long MsgId, long Result, long Param) ParseOpResult(byte[] body)
    {
        var p = Messages.ParsePairs(body);
        return ((long)Messages.Number(p, 1), (long)Messages.Number(p, 2), (long)Messages.Number(p, 3));
    }

    private static Dictionary<long, long> ParseMid23Items(byte[] body)
    {
        var fields = Wire.Walk(body).ToList();
        var ids = Wire.Unpack(fields.First(f => f.Number == 3 && f.Type == 2).Bytes);
        var counts = Wire.Unpack(fields.First(f => f.Number == 4 && f.Type == 2).Bytes);
        Require(ids.Length == counts.Length, "mid=23 ids/counts length mismatch");
        var result = new Dictionary<long, long>();
        for (var i = 0; i < ids.Length; i++) result[(long)ids[i]] = (long)counts[i];
        return result;
    }

    private static void ConfigLoadAndFallback()
    {
        var empty = CultivationConfig.Empty();
        Require(!empty.Strict && !empty.HasCharacter(100001) && empty.GetLevelStep(100001, 2) is null,
            "Empty cultivation config must disable strict mode");

        var tierA = CultivationConfig.Load(serverDir);
        Require(tierA.Strict && tierA.HasCharacter(100001), "Tier A cultivation.json must load in strict mode");
        var step2 = tierA.GetLevelStep(100001, 2);
        Require(step2 is { Exp: 80, Gold: 110 }, "Elena Lv2 cost mismatch");
        var brk0 = tierA.GetBreakRule(100001, 0);
        var brk1 = tierA.GetBreakRule(100001, 1);
        Require(brk0 is { LevelLimit: 20 } && brk1 is { LevelLimit: 30 } && brk1.Cost.Length == 2,
            "Elena break rules mismatch");
        Require(tierA.GetAwakeCost(100001, 1) is { Length: 1 } awk && awk[0] is { Id: 101001, Count: 1 },
            "Elena awake cost mismatch");
        Require(tierA.GetLikabilityLevel(100001, 6) is { ExpReq: 840, Rewards: [{ Id: 10000102, Count: 1 }] },
            "Elena likability Lv6 skin reward mismatch");
        Require(tierA.GetSkinBuyRule(20000103, 10000103) is { CostCount: 1, SkinItemId: 10000103 },
            "Elena skin voucher rule mismatch");
    }

    private static void LevelUpgradeAndCaps()
    {
        // Strict Lv1 (residual EXP 50) -> Lv3: Lv2=(80,110) + Lv3=(100,220) => need 130 EXP + 330 Gold.
        var s = BaseSeededState(commanderLevel: 30);
        SetItem(s, 1, 100000);
        SetItem(s, 3, 100000);
        s.Map("chars")["100001"] = new List<object?> { 50L, 1L, 0L, 0L, 0L, 0L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };

        var dir = CreateArea("level", s, includeCultivationJson: true);
        try
        {
            var rt = CreateRuntime(dir);
            var frames = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_LEVEL, 3)));
            Require(frames.Select(f => f.Mid).SequenceEqual([13, 12, 10]),
                $"Expected [13,12,10] frames, got [{string.Join(",", frames.Select(f => f.Mid))}]");
            var m13 = Messages.ParseMid13(frames[0].Body);
            Require(m13.Int("isAll") == 0, "Level upgrade mid=13 must set isAll=0");
            Require(J.Int(m13.Map("chars").List("100001")[0]) == 0 && J.Int(m13.Map("chars").List("100001")[1]) == 3,
                "mid=13 must reset exp=0 and set lv=3");
            var m12 = Messages.ParseMid12(frames[1].Body).Map("items");
            Require(J.Int(m12.List("3")[0]) == 99870 && J.Int(m12.List("1")[0]) == 99670,
                "Level upgrade EXP/Gold deduction mismatch");
            Require(ParseOpResult(frames[2].Body) == (14, 0, Consts.UT_LEVEL),
                "mid=10 OpResult mismatch for level upgrade");

            // Break=0 caps at Lv20 -> target=21 rejected with 20016, state untouched.
            var brkCap = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_LEVEL, 21)));
            Require(brkCap.Count == 1 && ParseOpResult(brkCap[0].Body) == (14, Consts.OP_CHAR_LEVEL_INVALID, 0),
                "Break cap must return OP_CHAR_LEVEL_INVALID (20016)");

            // Actor cap: commander Lv5 -> limit=15 -> target=16 rejected with 20019.
            rt.State.Mutate(d => d.Map("props")["8"] = 5L, true);
            var actorCap = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_LEVEL, 16)));
            Require(actorCap.Count == 1 && ParseOpResult(actorCap[0].Body) == (14, Consts.OP_CHAR_LEVEL_GT_ACTOR, 0),
                "Actor cap must return OP_CHAR_LEVEL_GT_ACTOR (20019)");

            // Insufficient items -> 20008.
            rt.State.Mutate(d => { d.Map("props")["8"] = 30L; SetItem(d, 3, 10); }, true);
            var lowExp = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_LEVEL, 5)));
            Require(lowExp.Count == 1 && ParseOpResult(lowExp[0].Body) == (14, Consts.OP_CHAR_UPGRADE_LEVEL_ITEM_NOT_ENOUGH, 0),
                "Insufficient EXP must return OP_CHAR_UPGRADE_LEVEL_ITEM_NOT_ENOUGH (20008)");

            // Max char level 60 -> target 61 rejected with OP_CHAR_LEVEL_FULL (20002) even at commander Lv60.
            rt.State.Mutate(d => { d.Map("props")["8"] = 60L; SetItem(d, 3, 999999); d.Map("chars").List("100001")[1] = 60L; d.Map("chars").List("100001")[2] = 4L; }, true);
            var maxCap = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_LEVEL, 61)));
            Require(maxCap.Count == 1 && ParseOpResult(maxCap[0].Body) == (14, Consts.OP_CHAR_LEVEL_FULL, 0),
                "Character max level cap must return OP_CHAR_LEVEL_FULL (20002)");

            // Malformed negative upgradeType in protobuf (-1 -> int) returns OP_CHAR_UPGRADE_TYPE_ERROR cleanly.
            var badType = RunAfterLogin(rt, (14, EncodeUpgrade(100001, -1, 2)));
            Require(badType.Count == 1 && ParseOpResult(badType[0].Body) == (14, Consts.OP_CHAR_UPGRADE_TYPE_ERROR, 0),
                "Negative upgradeType must return OP_CHAR_UPGRADE_TYPE_ERROR (20006)");

            // UT_NONE (type=0) keeps legacy G3 oracle behavior: mid=10 -> mid=13(isAll=1) -> mid=12, no item deduction.
            rt.State.Mutate(d => { d.Map("chars").List("100001")[1] = 1L; SetItem(d, 1, 5000); SetItem(d, 3, 5000); }, true);
            var oracleFrames = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_NONE, 10)));
            Require(oracleFrames.Select(f => f.Mid).SequenceEqual([10, 13, 12]),
                "UT_NONE must preserve [10,13,12] G3 oracle sequence");
            Require(Messages.ParseMid13(oracleFrames[1].Body).Int("isAll") == 1,
                "UT_NONE mid=13 must set isAll=1");
            Require(ItemCount(rt.State.Snapshot(), 1) == 5000 && ItemCount(rt.State.Snapshot(), 3) == 5000,
                "UT_NONE must not deduct items");
        }
        finally { CleanupArea(dir); }
    }

    private static void BreakSkillAndAwakeUpgrades()
    {
        var s = BaseSeededState(commanderLevel: 60);
        SetItem(s, 1, 500000);
        SetItem(s, 102011, 25);
        SetItem(s, 104001, 30);
        SetItem(s, 101001, 2);
        s.Map("chars")["100001"] = new List<object?> { 0L, 19L, 0L, 0L, 0L, 0L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };

        var dir = CreateArea("bsa", s, includeCultivationJson: true);
        try
        {
            var rt = CreateRuntime(dir);

            // Break 0->1 before Lv20 fails with 20016; at Lv20 succeeds and deducts 20000 Gold + 20x 102011.
            var tooEarly = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_BREAK, 1)));
            Require(tooEarly.Count == 1 && ParseOpResult(tooEarly[0].Body) == (14, Consts.OP_CHAR_LEVEL_INVALID, 0),
                "Break before LevelLimit must fail with 20016");

            rt.State.Mutate(d => d.Map("chars").List("100001")[1] = 20L, true);
            var brkOk = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_BREAK, 1)));
            Require(brkOk.Select(f => f.Mid).SequenceEqual([13, 12, 10]), "Break success frame order mismatch");
            Require(ParseOpResult(brkOk[2].Body) == (14, 0, Consts.UT_BREAK), "Break OpResult param mismatch");

            var snap = rt.State.Snapshot();
            Require(J.Int(snap.Map("chars").List("100001")[2]) == 1 && ItemCount(snap, 1) == 480000 && ItemCount(snap, 102011) == 5,
                "Break balance or level mismatch");

            var badBrk = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_BREAK, 5)));
            Require(badBrk.Count == 1 && ParseOpResult(badBrk[0].Body) == (14, Consts.OP_CHAR_BREAK_INVALID, 0),
                "Out-of-range break target must return 20017");

            // Skills 0, 1, 2: idx0=(10500 Gold, 10x 104001), idx1=(8400, 6), idx2=(8400, 6) => total 27300 Gold, 22x 104001.
            for (var idx = 0; idx < 3; idx++)
            {
                var sk = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_ULTRASKILL, 2, idx)));
                Require(sk.Select(f => f.Mid).SequenceEqual([13, 12, 10]), $"Skill {idx} frame order mismatch");
                Require(ParseOpResult(sk[2].Body) == (14, 0, Consts.UT_ULTRASKILL), $"Skill {idx} OpResult mismatch");
            }
            var badIdx = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_ULTRASKILL, 2, 3)));
            Require(badIdx.Count == 1 && ParseOpResult(badIdx[0].Body) == (14, Consts.OP_CHAR_UPGRADE_TYPE_ERROR, 0),
                "Invalid skillIndex=3 must return 20006");
            var lowMat = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_ULTRASKILL, 3, 0))); // needs 20x 104001, only 8 left
            Require(lowMat.Count == 1 && ParseOpResult(lowMat[0].Body) == (14, Consts.OP_CHAR_UPGRADE_ITEM_NOT_ENOUGH, 0),
                "Insufficient skill items must return 20015");

            snap = rt.State.Snapshot();
            var skArr = (List<object?>)snap.Map("chars").List("100001")[6]!;
            Require(skArr.Select(J.Int).SequenceEqual([2L, 2L, 2L]) && ItemCount(snap, 1) == 452700 && ItemCount(snap, 104001) == 8,
                "Skill upgrade persisted levels/items mismatch");

            // Awake 0->1 succeeds consuming 1x 101001; invalid target 5 -> 20018.
            var awkOk = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_AWAKE, 1)));
            Require(awkOk.Select(f => f.Mid).SequenceEqual([13, 12, 10]) && ParseOpResult(awkOk[2].Body) == (14, 0, Consts.UT_AWAKE),
                "Awake success frames/OpResult mismatch");
            var badAwk = RunAfterLogin(rt, (14, EncodeUpgrade(100001, Consts.UT_AWAKE, 5)));
            Require(badAwk.Count == 1 && ParseOpResult(badAwk[0].Body) == (14, Consts.OP_CHAR_AWAKE_INVALID, 0),
                "Awake invalid target must return 20018");

            snap = rt.State.Snapshot();
            Require(J.Int(snap.Map("chars").List("100001")[3]) == 1 && ItemCount(snap, 101001) == 1,
                "Awake level or piece deduction mismatch");
        }
        finally { CleanupArea(dir); }
    }

    private static void FavorSkinAndSingleBoxes()
    {
        var s = BaseSeededState(commanderLevel: 30);
        SetItem(s, 7, 130);
        SetItem(s, 10000101, 1);
        SetItem(s, 102101, 10);
        SetItem(s, 103101, 1);
        s.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };

        var dir = CreateArea("favor-skin", s, includeCultivationJson: true);
        try
        {
            var rt = CreateRuntime(dir);

            // Starts at Lv1: 3 gifts (300 EXP) => crosses Lv2(180) -> Lv2 Exp120, emits 12->13->10 (never 23).
            var f1 = RunAfterLogin(rt, (28, EncodeUseItem(7, 3, 100001)));
            Require(f1.Select(f => f.Mid).SequenceEqual([12, 13, 10]), "Favor gift must emit [12,13,10]");
            var r1 = rt.State.Snapshot().Map("chars").List("100001");
            Require(J.Int(r1[4]) == 120 && J.Int(r1[5]) == 2, $"Expected Lv2 Exp120, got Lv{r1[5]} Exp{r1[4]}");

            // Equip unowned skin 10000102 -> rejected 10005.
            var unowned = RunAfterLogin(rt, (28, EncodeUseItem(10000102, 1)));
            Require(unowned.Count == 1 && ParseOpResult(unowned[0].Body) == (28, Consts.OP_ITEM_NOT_ENOUGH, 0),
                "Unowned skin equip must fail with OP_ITEM_NOT_ENOUGH (10005)");

            // 20 more gifts (total 23 = 2300 EXP) reaches Lv6 (sum 2..6 = 2240 -> Exp=60) and unlocks skin 10000102 x1.
            RunAfterLogin(rt, (28, EncodeUseItem(7, 20, 100001)));
            var snap6 = rt.State.Snapshot();
            Require(J.Int(snap6.Map("chars").List("100001")[5]) == 6 && J.Int(snap6.Map("chars").List("100001")[4]) == 60,
                $"Expected favor Lv6 Exp60, got Lv{snap6.Map("chars").List("100001")[5]} Exp{snap6.Map("chars").List("100001")[4]}");
            Require(ItemCount(snap6, 10000102) == 1, "Lv6 favor must unlock skin item 10000102");

            // Equip unlocked skin 10000102 WITHOUT consuming item; then equip default 10000101.
            var eq2 = RunAfterLogin(rt, (28, EncodeUseItem(10000102, 1)));
            Require(eq2.Select(f => f.Mid).SequenceEqual([13, 10]), "Skin equip must emit [13,10]");
            Require(J.Int(rt.State.Snapshot().Map("chars").List("100001")[7]) == 2 && ItemCount(rt.State.Snapshot(), 10000102) == 1,
                "Skin equip must set skin=2 without consuming item");
            RunAfterLogin(rt, (28, EncodeUseItem(10000101, 1)));
            Require(J.Int(rt.State.Snapshot().Map("chars").List("100001")[7]) == 1, "Default skin equip must set skin=1");

            // Max favor cap (Lv10 Exp0) & single box material/char grant.
            RunAfterLogin(rt, (28, EncodeUseItem(7, 100, 100001)));
            var snapMax = rt.State.Snapshot();
            Require(J.Int(snapMax.Map("chars").List("100001")[5]) == 10 && J.Int(snapMax.Map("chars").List("100001")[4]) == 0,
                "Max favor must clamp at Lv10 Exp0");
            Require(ItemCount(snapMax, 10000102) == 1, "Skin reward must not duplicate");

            // Single material selector box (102101 x5 -> 102011 x5).
            var boxMat = RunAfterLogin(rt, (28, EncodeUseItem(102101, 5, 102011, isPush: true)));
            Require(boxMat.Select(f => f.Mid).SequenceEqual([23, 12, 10]), "Material box must emit [23,12,10]");
            Require(ParseMid23Items(boxMat[0].Body).GetValueOrDefault(102011) == 5, "mid=23 box reward mismatch");
            Require(ItemCount(rt.State.Snapshot(), 102101) == 5 && ItemCount(rt.State.Snapshot(), 102011) == 5,
                "Single box balance mismatch");

            // Single character selector box (103101 -> 100006 + default skin item 10000601).
            var boxChar = RunAfterLogin(rt, (28, EncodeUseItem(103101, 1, 100006, isPush: true)));
            Require(boxChar.Select(f => f.Mid).SequenceEqual([13, 23, 12, 10]), "Char box must emit [13,23,12,10]");
            var snapAfterChar = rt.State.Snapshot();
            Require(snapAfterChar.Map("chars").ContainsKey("100006") && ItemCount(snapAfterChar, 10000601) == 1,
                "Character selector box must grant char 100006 and skin 10000601");
        }
        finally { CleanupArea(dir); }

        // Non-strict fallback when cultivation.json is absent.
        var fallbackState = BaseSeededState();
        SetItem(fallbackState, 999001, 4);
        var fallbackDir = CreateArea("favor-fallback", fallbackState, includeCultivationJson: false);
        try
        {
            var rt = CreateRuntime(fallbackDir);
            var fb = RunAfterLogin(rt, (28, EncodeUseItem(999001, 2, 999002)));
            Require(fb.Select(f => f.Mid).SequenceEqual([12, 10]), "Non-strict mid=28 fallback frame order mismatch");
            Require(ItemCount(rt.State.Snapshot(), 999001) == 2 && ItemCount(rt.State.Snapshot(), 999002) == 2,
                "Non-strict mid=28 fallback conversion mismatch");
        }
        finally { CleanupArea(fallbackDir); }
    }

    private static void MultiBoxExchangeAndCheck()
    {
        var s = BaseSeededState(commanderLevel: 30);
        SetItem(s, 104101, 10);
        SetItem(s, 10, 5);
        SetItem(s, 20000103, 2);
        s.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 0L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };

        var dir = CreateArea("multi-ex-chk", s, includeCultivationJson: true);
        try
        {
            var rt = CreateRuntime(dir);

            // mid=145 packed (isPush: true warehouse flow) & unpacked (isPush: false upgrade auto-convert) targets.
            // Client MSG_G_Clt_OpResult has no case 145 and requires MsgId=28 to show ItemSource=15 rewards / emit Event 299.
            var u1 = RunAfterLogin(rt, (145, EncodeUseItems(104101, [104001, 104002], [3, 4], packed: true, isPush: true)));
            Require(u1.Select(f => f.Mid).SequenceEqual([23, 12, 10]), "mid=145 frame order mismatch");
            Require(ParseOpResult(u1[2].Body) == (28, 0, 0), "mid=145 OpResult mismatch");
            var m23 = ParseMid23Items(u1[0].Body);
            Require(m23.GetValueOrDefault(104001) == 3 && m23.GetValueOrDefault(104002) == 4, "mid=145 mid=23 items mismatch");

            var u2 = RunAfterLogin(rt, (145, EncodeUseItems(104101, [104001, 104002], [1, 1], packed: false, isPush: false)));
            Require(u2.Select(f => f.Mid).SequenceEqual([12, 10]), "mid=145 isPush=false frame order mismatch");
            Require(ParseOpResult(u2[1].Body) == (28, 0, 0), "mid=145 isPush=false OpResult mismatch");

            var uNoSave = rt.CultivationService.UseItems(rt.State, Messages.ParseUseItems(EncodeUseItems(104101, [104001], [1])), saveEnabled: false);
            Require(uNoSave.Frames.Length == 1 && uNoSave.Frames[0].Mid == 10 && ParseOpResult(uNoSave.Frames[0].Body) == (28, 0, 0),
                "mid=145 no-save must emit MsgId=28 OpResult");

            var uBad = RunAfterLogin(rt, (145, EncodeUseItems(104101, [999999], [1], packed: false)));
            Require(uBad.Count == 1 && ParseOpResult(uBad[0].Body) == (145, Consts.OP_ITEM_USE_PARAM_ERROR, 0),
                "mid=145 invalid target must return OP_ITEM_USE_PARAM_ERROR (20000)");

            // mid=58 cert exchange (10 x 2 -> 101001 x 2).
            var exCert = RunAfterLogin(rt, (58, EncodeExchange(10, 2, 101001)));
            Require(exCert.Select(f => f.Mid).SequenceEqual([12, 10]) && ParseOpResult(exCert[1].Body) == (58, 0, 0),
                "mid=58 cert exchange frames mismatch");

            // mid=58 skin buy (20000103 x 1 -> targetId 10000103); double buy rejected (10008).
            var buyOk = RunAfterLogin(rt, (58, EncodeExchange(20000103, 1, 10000103)));
            Require(buyOk.Select(f => f.Mid).SequenceEqual([12, 10]) && ParseOpResult(buyOk[1].Body) == (58, 0, 0),
                "mid=58 skin buy frames mismatch");
            var buyDup = RunAfterLogin(rt, (58, EncodeExchange(20000103, 1, 10000103)));
            Require(buyDup.Count == 1 && ParseOpResult(buyDup[0].Body) == (58, Consts.OP_ITEM_EXCHANGE_PARAM_ERROR, 0),
                "mid=58 duplicate skin buy must return OP_ITEM_EXCHANGE_PARAM_ERROR (10008)");

            // mid=87 CheckCharacter sets rec[8] = 1 and persists across reload.
            var chk = RunAfterLogin(rt, (87, Wire.Vi(1, 100001)));
            Require(chk.Select(f => f.Mid).SequenceEqual([13, 10]) && ParseOpResult(chk[1].Body) == (87, 0, 0),
                "mid=87 frame order mismatch");

            var snap = rt.State.Snapshot();
            Require(ItemCount(snap, 104101) == 1 && ItemCount(snap, 104001) == 4 && ItemCount(snap, 104002) == 5,
                "mid=145 balances mismatch");
            Require(ItemCount(snap, 10) == 3 && ItemCount(snap, 101001) == 2,
                "mid=58 cert exchange balances mismatch");
            Require(ItemCount(snap, 20000103) == 1 && ItemCount(snap, 10000103) == 1,
                "mid=58 skin voucher/item balances mismatch");
            Require(J.Int(snap.Map("chars").List("100001")[8]) == 1, "mid=87 checked flag not persisted in memory");

            var reloaded = CreateRuntime(dir).State.Snapshot();
            Require(J.Int(reloaded.Map("chars").List("100001")[8]) == 1 && ItemCount(reloaded, 10000103) == 1,
                "State did not persist across ServerRuntime reload");
        }
        finally { CleanupArea(dir); }
    }

    private static void OfficialCertAndDisassembleRules()
    {
        var cfg = CultivationConfig.Load(serverDir);
        Require(cfg.StarryTokenId == 118, $"expected StarryTokenId=118, got {cfg.StarryTokenId}");
        Require(cfg.GetCharacterStartStar(100001) == 5 && cfg.GetCharacterStartStar(100002) == 4 && cfg.GetCharacterStartStar(100013) == 3,
            "charStars mismatch for 5/4/3-star characters");
        Require(cfg.GetDuplicateStarryCoinCount(100001) == 40
            && cfg.GetDuplicateStarryCoinCount(100002) == 4
            && cfg.GetDuplicateStarryCoinCount(100013) == 1,
            "duplicate starry coin count mismatch for 5/4/3-star characters");
        Require(cfg.GetDisassembleRule(101001) is { Id: 118, Count: 40 }
            && cfg.GetDisassembleRule(101002) is { Id: 118, Count: 4 }
            && cfg.GetDisassembleRule(101013) is { Id: 118, Count: 1 },
            "disassemble rules mismatch for 101001/101002/101013");

        static List<object?> CharRec(long awake = 0) => [0L, 1L, 0L, awake, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L];

        // 1. Gacha mid=55 & mid=22: un-maxed dup -> cid+1000, maxed dup -> 118 x (40/4/1)
        var sGacha = BaseSeededState();
        SetItem(sGacha, 1, 1000);
        SetItem(sGacha, Consts.TICKET_ITEM, 10);
        SetItem(sGacha, Consts.PATIO_COIN_CAREER, 300);
        SetItem(sGacha, 103101, 5);
        SetItem(sGacha, 101001, 2);
        SetItem(sGacha, 101002, 3);
        SetItem(sGacha, 101013, 5);
        sGacha.Map("chars")["100001"] = CharRec();
        sGacha.Map("chars")["100002"] = CharRec(4); // 4★ maxed
        sGacha.Map("chars")["100013"] = CharRec(4); // 3★ maxed

        var dir = CreateArea("official-cert-rules", sGacha);
        try
        {
            var rt = CreateRuntime(dir);

            // Patio exchange index 0 (100001, Awake=0) -> 101001 x 1 (NOT Gold 500)
            var pat1 = RunAfterLogin(rt, (55, Wire.Cat(Wire.Vi(1, 440962), Wire.Vi(2, 0))));
            Require(ParseOpResult(pat1[0].Body) == (55, 0, 0), "mid=55 patio dup 100001 must succeed");
            var afterPat1 = rt.State.Snapshot();
            Require(ItemCount(afterPat1, 101001) == 3 && ItemCount(afterPat1, 1) == 1000,
                $"un-maxed mid=55 dup must grant 101001 x1 instead of gold 500, got cert={ItemCount(afterPat1, 101001)} gold={ItemCount(afterPat1, 1)}");

            // Set 100001 Awake=4; next Patio exchange (100001) -> 118 x 40
            rt.State.Mutate(d => d.Map("chars").List("100001")[3] = 4L, true);
            var pat2 = RunAfterLogin(rt, (55, Wire.Cat(Wire.Vi(1, 440962), Wire.Vi(2, 0))));
            Require(ParseOpResult(pat2[0].Body) == (55, 0, 0), "mid=55 patio maxed dup 100001 must succeed");
            var afterPat2 = rt.State.Snapshot();
            Require(ItemCount(afterPat2, 118) == 40 && ItemCount(afterPat2, 101001) == 3,
                $"maxed 5★ mid=55 dup must grant 118 x40, got coin={ItemCount(afterPat2, 118)}");

            // Box mid=28: maxed 100001 -> 118 x40; un-maxed owned char? Test mid=145 multi-copy unowned 100006 x2 -> [100006 x1, 101006 x1]
            var boxMax = RunAfterLogin(rt, (28, EncodeUseItem(103101, 1, 100001, isPush: true)));
            Require(ParseOpResult(boxMax[^1].Body) == (28, 0, 0), "mid=28 maxed box must succeed");
            Require(ParseMid23Items(boxMax.First(f => f.Mid == 23).Body).GetValueOrDefault(118) == 40,
                "mid=28 maxed 5★ char box must report 118 x40");
            Require(ItemCount(rt.State.Snapshot(), 118) == 80, "118 total after box must be 80");

            var boxMulti = RunAfterLogin(rt, (145, EncodeUseItems(103101, [100006], [2], packed: true, isPush: true)));
            Require(boxMulti.Select(f => f.Mid).SequenceEqual([13, 23, 12, 10]),
                "mid=145 new+dup char box must emit [13,23,12,10]");
            var multiRewards = ParseMid23Items(boxMulti[1].Body);
            Require(multiRewards.GetValueOrDefault(100006) == 1 && multiRewards.GetValueOrDefault(101006) == 1,
                "mid=145 x2 unowned char must split into char x1 + cert x1");
            var snapBox = rt.State.Snapshot();
            Require(snapBox.Map("chars").ContainsKey("100006")
                && ItemCount(snapBox, 10000601) == 1
                && ItemCount(snapBox, 101006) == 1,
                "mid=145 x2 unowned char must unlock char, skin 10000601, and 101006 x1");

            // Gacha Draw 10-pull on 440962 verifying exact conversion across drawn chars (gold must remain 1000)
            var beforeItems = rt.State.Snapshot().Map("items");
            var pre118 = ItemCount(rt.State.Snapshot(), 118);
            var preCerts = new Dictionary<long, long>();
            foreach (var k in beforeItems.Keys)
                if (long.TryParse(k, out var kid) && kid >= 101000 && kid <= 101999)
                    preCerts[kid] = ItemCount(rt.State.Snapshot(), kid);
            var preChars = rt.State.Snapshot().Map("chars").Keys.ToHashSet();

            var drawReply = rt.Gacha.Draw(rt.State, 440962, 10, enabled: true);
            Require(drawReply.ReturnCode == 0 && drawReply.Drawn.Length == 10, "10-pull draw must succeed");
            var simOwned = new HashSet<string>(preChars);
            var expected118Delta = 0L;
            var expectedCertDelta = new Dictionary<long, long>();
            foreach (var cid in drawReply.Drawn)
            {
                var ckey = Key(cid);
                if (!simOwned.Add(ckey))
                {
                    if (cid is 100001 or 100002 or 100013)
                        expected118Delta += cfg.GetDuplicateStarryCoinCount(cid);
                    else
                        expectedCertDelta[cid + 1000] = expectedCertDelta.GetValueOrDefault(cid + 1000) + 1;
                }
            }
            var afterDraw = rt.State.Snapshot();
            Require(ItemCount(afterDraw, 1) == 1000, "gacha duplicates must not grant placeholder 500 gold");
            Require(ItemCount(afterDraw, 118) == pre118 + expected118Delta, "gacha maxed duplicate 118 delta mismatch");
            foreach (var (certId, delta) in expectedCertDelta)
                Require(ItemCount(afterDraw, certId) == preCerts.GetValueOrDefault(certId) + delta,
                    $"gacha duplicate cert {certId} delta mismatch");

            // mid=169 DisassembleItem: 101002 x3 -> 118 x12, 101013 x5 -> 118 x5, and error guards
            var preDis118 = ItemCount(afterDraw, 118);
            var dis4 = RunAfterLogin(rt, (169, Wire.Cat(Wire.Vi(1, 101002), Wire.Vi(2, 3), Wire.Vi(3, 1))));
            Require(dis4.Select(f => f.Mid).SequenceEqual([23, 12, 10]) && ParseOpResult(dis4[2].Body) == (169, 0, 0),
                "mid=169 must emit [23, 12, 10] with rc=0");
            Require(Messages.Number(Messages.ParsePairs(dis4[0].Body), 1) == Consts.SRC_DISASSEMBLE_ITEM
                && Messages.Number(Messages.ParsePairs(dis4[0].Body), 2) == 101002
                && ParseMid23Items(dis4[0].Body).GetValueOrDefault(118) == 12,
                "mid=169 mid=23 must use ItemSource=58, sourceId=101002, and reward 118 x12");

            var dis3 = RunAfterLogin(rt, (169, Wire.Cat(Wire.Vi(1, 101013), Wire.Vi(2, 5))));
            Require(ParseOpResult(dis3[^1].Body) == (169, 0, 0), "mid=169 101013 x5 must succeed");
            var snapDis = rt.State.Snapshot();
            Require(ItemCount(snapDis, 101002) == 0 && ItemCount(snapDis, 101013) == 0
                && ItemCount(snapDis, 118) == preDis118 + 12 + 5,
                "mid=169 disassemble balances mismatch");

            var badCfg = RunAfterLogin(rt, (169, Wire.Cat(Wire.Vi(1, 999999), Wire.Vi(2, 1))));
            Require(ParseOpResult(badCfg[0].Body) == (169, Consts.OP_ITEM_CFG_NOT_EXIST, 0),
                "mid=169 unknown item must return OP_ITEM_CFG_NOT_EXIST");
            var badStock = RunAfterLogin(rt, (169, Wire.Cat(Wire.Vi(1, 101002), Wire.Vi(2, 1))));
            Require(ParseOpResult(badStock[0].Body) == (169, Consts.OP_ITEM_NOT_ENOUGH, 0),
                "mid=169 insufficient cert must return OP_ITEM_NOT_ENOUGH");
            var badCount = RunAfterLogin(rt, (169, Wire.Cat(Wire.Vi(1, 101001), Wire.Vi(2, 0))));
            Require(ParseOpResult(badCount[0].Body) == (169, Consts.OP_ITEM_USE_COUNT_ERROR, 0),
                "mid=169 count=0 must return OP_ITEM_USE_COUNT_ERROR");
        }
        finally { CleanupArea(dir); }

        // 2. ShopService.GrantRecursive: maxed duplicate character in IAP 9030001 -> 118 x40 (and un-maxed -> 101006 x1)
        var sShopMax = BaseSeededState();
        sShopMax.Map("chars")["100006"] = CharRec(4);
        var dirShopMax = CreateArea("shop-max-dup", sShopMax);
        try
        {
            var rt = CreateRuntime(dirShopMax);
            var buy = RunAfterLogin(rt, (174, Wire.Ld(1, System.Text.Encoding.UTF8.GetBytes("PHXH_CurrencyShop_9030001"))));
            Require(ParseOpResult(buy[^1].Body) == (43, 0, 0), "9030001 IAP buy on maxed 100006 must succeed");
            var snap = rt.State.Snapshot();
            Require(ItemCount(snap, 118) == 40 && ItemCount(snap, 101006) == 0 && ItemCount(snap, 2) == 100,
                $"Shop maxed 5★ char duplicate must grant 118 x40 and 100 diamonds, got coin={ItemCount(snap, 118)} cert={ItemCount(snap, 101006)}");

            // 3. MailStore Claim (mid=38): mail granting 100086 -> chars + skin, then duplicate -> 101086 -> maxed 118 x rate
            rt.Mail.AddSystemMail(3000201, "new-char-test", "new", [(100086L, 1L)], 1794400000L);
            var newMailId = J.UInt(rt.Mail.Load().Last() is OrderedMap nm ? nm["id"] : 0L);
            var mNew = RunAfterLogin(rt, (38, Wire.Vi(1, newMailId)));
            Require(mNew.Any(f => f.Mid == 13), "mail with character 100086 must emit mid=13");
            var snapMail1 = rt.State.Snapshot();
            Require(snapMail1.Map("chars").ContainsKey("100086")
                && ItemCount(snapMail1, 10008601) == 1
                && ItemCount(snapMail1, 100086) == 0,
                "mail char 100086 must unlock char + default skin 10008601 without leaking charId into items");

            rt.Mail.AddSystemMail(3000201, "dup-char-test", "dup", [(100086L, 1L)], 1794400000L);
            var dupMailId = J.UInt(rt.Mail.Load().Last() is OrderedMap dm ? dm["id"] : 0L);
            RunAfterLogin(rt, (38, Wire.Vi(1, dupMailId)));
            Require(ItemCount(rt.State.Snapshot(), 101086) == 1,
                "mail duplicate un-maxed 100086 must convert to 101086 x1");

            rt.State.Mutate(d => d.Map("chars").List("100086")[3] = 4L, true);
            rt.Mail.AddSystemMail(3000201, "max-dup-char-test", "max", [(100086L, 1L)], 1794400000L);
            var maxMailId = J.UInt(rt.Mail.Load().Last() is OrderedMap mm ? mm["id"] : 0L);
            var preMailCoin = ItemCount(rt.State.Snapshot(), 118);
            RunAfterLogin(rt, (38, Wire.Vi(1, maxMailId)));
            Require(ItemCount(rt.State.Snapshot(), 118) == preMailCoin + cfg.GetDuplicateStarryCoinCount(100086),
                "mail maxed duplicate 100086 must convert to starry coin 118");

            // 4. TaskService / TaskProtocol (mid=40 task 5301304 -> 100407): unlock new, dup -> 101407, maxed -> 118 x40
            rt.State.Mutate(d =>
            {
                d["taskDay"] = (long)GameClock.DayKey(new FixedClock().UtcNow);
                TaskState.StatusMap(d, create: true)["5301304"] = TaskState.TS_DONE;
                TaskState.CountsMap(d, create: true)["501304"] = 1L;
            }, true);
            var tNew = RunAfterLogin(rt, (40, Wire.Vi(1, 5301304)));
            Require(tNew.Any(f => f.Mid == 13) && ParseOpResult(tNew[^1].Body) == (40, 0, 0),
                "task 5301304 unlocking 100407 must emit mid=13 and rc=0");
            var snapTask1 = rt.State.Snapshot();
            Require(snapTask1.Map("chars").ContainsKey("100407")
                && ItemCount(snapTask1, 10040701) == 1
                && ItemCount(snapTask1, 100407) == 0,
                "task 5301304 must unlock 100407 and skin 10040701 without leaking charId into items");

            rt.State.Mutate(d => TaskState.StatusMap(d, create: true)["5301304"] = TaskState.TS_DONE, true);
            RunAfterLogin(rt, (40, Wire.Vi(1, 5301304)));
            Require(ItemCount(rt.State.Snapshot(), 101407) == 1,
                "task duplicate un-maxed 100407 must convert to 101407 x1");

            rt.State.Mutate(d =>
            {
                d.Map("chars").List("100407")[3] = 4L;
                TaskState.StatusMap(d, create: true)["5301304"] = TaskState.TS_DONE;
            }, true);
            var preTaskCoin = ItemCount(rt.State.Snapshot(), 118);
            RunAfterLogin(rt, (40, Wire.Vi(1, 5301304)));
            Require(ItemCount(rt.State.Snapshot(), 118) == preTaskCoin + cfg.GetDuplicateStarryCoinCount(100407),
                "task maxed duplicate 100407 must convert to starry coin 118");
        }
        finally { CleanupArea(dirShopMax); }
    }

    private static void GachaDiamondFallbackAndOpResultCodes()
    {
        var state = BaseSeededState();
        SetItem(state, Consts.FLARE_TICKET_ITEM, 1);
        SetItem(state, Consts.LEGACY_TICKET_ITEM, 9);
        SetItem(state, Consts.DIAMOND_ITEM, 19944);
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };

        var dir = CreateArea("gacha-diamond-fallback", state);
        try
        {
            var rt = CreateRuntime(dir);

            // 1. 10-pull on flare banner 71410 with 1 flare ticket + 19944 diamonds:
            //    must consume 1 flare ticket + 9*120=1080 diamonds, leaving stamina potion (item 8) untouched.
            var draw10 = RunAfterLogin(rt, (22, Wire.Cat(Wire.Vi(1, 71410), Wire.Vi(3, 10))));
            Require(ParseOpResult(draw10[0].Body) == (22, 0, 0), "flare 10-pull with partial ticket + diamond must succeed");
            var snap1 = rt.State.Snapshot();
            Require(ItemCount(snap1, Consts.FLARE_TICKET_ITEM) == 0,
                $"expected flare tickets=0, got {ItemCount(snap1, Consts.FLARE_TICKET_ITEM)}");
            Require(ItemCount(snap1, Consts.DIAMOND_ITEM) == 19944 - 1080,
                $"expected diamonds=18864, got {ItemCount(snap1, Consts.DIAMOND_ITEM)}");
            Require(ItemCount(snap1, Consts.LEGACY_TICKET_ITEM) == 9,
                $"stamina potion (item 8) must not be consumed, got {ItemCount(snap1, Consts.LEGACY_TICKET_ITEM)}");
            Require(ItemCount(snap1, 1120004) == 10,
                $"expected flare patio coin=10, got {ItemCount(snap1, 1120004)}");

            // 2. 1-pull on 71410 with 0 tickets and 9 stamina potions -> consumes 120 diamonds, NOT item 8.
            var draw1 = RunAfterLogin(rt, (22, Wire.Cat(Wire.Vi(1, 71410), Wire.Vi(3, 1))));
            Require(ParseOpResult(draw1[0].Body) == (22, 0, 0), "flare 1-pull with pure diamonds must succeed");
            var snap2 = rt.State.Snapshot();
            Require(ItemCount(snap2, Consts.DIAMOND_ITEM) == 19944 - 1080 - 120,
                $"expected diamonds=18744, got {ItemCount(snap2, Consts.DIAMOND_ITEM)}");
            Require(ItemCount(snap2, Consts.LEGACY_TICKET_ITEM) == 9,
                $"stamina potion (item 8) must remain 9 on pure diamond 1-pull, got {ItemCount(snap2, Consts.LEGACY_TICKET_ITEM)}");

            // 3. Insufficient tickets and diamonds -> real OpResult 23003 (RaffleCostNotEnough), NOT 117.
            rt.State.Mutate(d => SetItem(d, Consts.DIAMOND_ITEM, 100), true);
            var failDraw = RunAfterLogin(rt, (22, Wire.Cat(Wire.Vi(1, 71410), Wire.Vi(3, 10))));
            Require(ParseOpResult(failDraw[0].Body) == (22, Consts.OP_RAFFLE_COST_NOT_ENOUGH, 0),
                $"insufficient raffle cost must return 23003, got {ParseOpResult(failDraw[0].Body)}");
            Require(ItemCount(rt.State.Snapshot(), Consts.DIAMOND_ITEM) == 100,
                "failed draw must not deduct diamonds");

            // 4. Insufficient patio points on mid=55 -> real OpResult 23013, NOT 117.
            var failPatio = RunAfterLogin(rt, (55, Wire.Cat(Wire.Vi(1, 71410), Wire.Vi(2, 0))));
            Require(ParseOpResult(failPatio[0].Body) == (55, Consts.OP_RAFFLE_PATIO_NOT_ENOUGH, 0),
                $"insufficient patio points must return 23013, got {ParseOpResult(failPatio[0].Body)}");
        }
        finally { CleanupArea(dir); }
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.FromUnixTimeSeconds(1794400000);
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
