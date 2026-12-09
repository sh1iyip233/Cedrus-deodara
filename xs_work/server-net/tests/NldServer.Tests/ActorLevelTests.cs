using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

internal static class ActorLevelTests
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
        evidenceRoot = Path.Combine(root, "evidence", "actor-level");
        return
        [
            ("ActorLevel table 60 levels and 318 EXP stages", TableAndStages),
            ("ActorLevel EXP progression, reward energy, max-level cap and legacy migration", ProgressionAndMigration),
            ("ActorLevel normal battle settlement emits mid=23 -> mid=11 -> mid=12 -> mid=10", BattleSettlement),
            ("ActorLevel sweep emits mid=23(1000) -> mid=11 -> mid=12 -> mid=10", SweepSettlement),
            ("ActorLevel sweep stamina deduction, guards and EV=2 task progression", SweepStaminaAndGuards),
            ("ActorLevel normal battle mid=19/20 stamina check, deduction and EV=2 tasks", NormalBattleStaminaAndGuards),
            ("ActorLevel mail claim converts 1000 and emits mid=11 before mid=12", MailClaimConversion),
            ("ActorLevel startup --actor-level clamp, relogin patch and case 14 char cap", StartupReloginAndCharLimit)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap? state = null, List<object?>? mails = null)
    {
        var dir = Path.Combine(evidenceRoot, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? PlayerState.Defaults(), 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        if (mails is not null) PyJson.WriteFile(Path.Combine(dir, "mails.json"), new OrderedMap { ["mails"] = mails }, 2);
        else TestFixtures.WriteEmptyMailbox(dir);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static void CleanupArea(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static Options BuildOptions(string dataDir, params string[] extra) => Options.Parse(new[]
    {
        "--data-dir", dataDir,
        "--capture-dir", captureDir,
        "--rng-seed", "20261111",
        "--save", "1",
        "--tutorial-reward", "1",
        "--tutorial-team", "1",
        "--sweep-settle", "1",
        "--battle-mids", ""
    }.Concat(extra).ToArray());

    private static ServerRuntime CreateRuntime(Options options) =>
        new(options, new FixedClock(), new Log(null, new FixedClock(), TextWriter.Null));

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

    private static Dictionary<long, long> ParseMid23Items(byte[] body)
    {
        var fields = Wire.Walk(body).ToList();
        var idsBytes = fields.FirstOrDefault(f => f.Number == 3 && f.Type == 2)?.Bytes
            ?? throw new InvalidOperationException("mid=23 missing field 3 ids");
        var countsBytes = fields.FirstOrDefault(f => f.Number == 4 && f.Type == 2)?.Bytes
            ?? throw new InvalidOperationException("mid=23 missing field 4 counts");
        var ids = Wire.Unpack(idsBytes);
        var counts = Wire.Unpack(countsBytes);
        Require(ids.Length == counts.Length, "mid=23 ids/counts length mismatch");
        var map = new Dictionary<long, long>();
        for (var i = 0; i < ids.Length; i++) map[(long)ids[i]] = (long)counts[i];
        return map;
    }

    private static (ulong? MsgId, ulong? Result) ParseOpResult(byte[] body)
    {
        var pairs = Messages.ParsePairs(body);
        return (pairs.TryGetValue(1, out var mid) ? mid : null, pairs.TryGetValue(2, out var rc) ? rc : null);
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
        const ulong marker = 987654321UL;
        using var wire = new MemoryDuplex(EncodeClientSession(runtime.InitialSbox,
            [(6, [0x08, 0xec, 0x07]), (3, Wire.Vi(1, marker)), .. packets]));
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 63)").GetAwaiter().GetResult();
        var all = ReadFrames(wire.Output);
        var idx = all.FindIndex(f => f.Mid == 4 && Messages.ParsePairs(f.Body).GetValueOrDefault(1) == marker);
        Require(idx >= 0, "Missing ping marker mid=4 after login");
        return all.Skip(idx + 1).ToList();
    }

    private static byte[] SweepReq(long levelId, long count) =>
        Wire.Cat(Wire.Vi(1, (ulong)levelId), Wire.Vi(2, 0), Wire.Vi(3, (ulong)count));

    private static byte[] ExitReq(string guid, bool ok, long[]? stars = null, long kill = 1) =>
        Wire.Cat(Wire.Vi(1, ok ? 1UL : 0UL), Wire.Ld(2, Wire.Pack((stars ?? [1, 1, 1]).Select(x => (ulong)x))),
            Wire.Vi(3, (ulong)kill), Wire.Ld(4, Utf8.Encode(guid)));

    private static void TableAndStages()
    {
        Require(ActorLevelTable.Entries.Count == 60, $"Expected 60 entries, got {ActorLevelTable.Entries.Count}");
        for (var i = 0; i < 60; i++)
            Require(ActorLevelTable.Entries[i].Level == i + 1, $"Level index mismatch at {i}");

        var lv1 = ActorLevelTable.Get(1);
        Require(lv1.Exp == 0 && lv1.MaxEnergy == 200 && lv1.RewardEnergy == 0 && lv1.MaxFriend == 25, "Lv 1 entry mismatch");
        var lv2 = ActorLevelTable.Get(2);
        Require(lv2.Exp == 100 && lv2.MaxEnergy == 205 && lv2.RewardEnergy == 60 && lv2.MaxFriend == 25, "Lv 2 entry mismatch");
        var lv12 = ActorLevelTable.Get(12);
        Require(lv12.Exp == 1050 && lv12.MaxEnergy == 255 && lv12.RewardEnergy == 60 && lv12.MaxFriend == 30, "Lv 12 entry mismatch");
        var lv60 = ActorLevelTable.Get(60);
        Require(lv60.Exp == 58070 && lv60.MaxEnergy == 500 && lv60.RewardEnergy == 60 && lv60.MaxFriend == 50, "Lv 60 entry mismatch");

        long totalExp = ActorLevelTable.Entries.Sum(e => e.Exp);
        Require(totalExp == 830350, $"Total 1->60 EXP mismatch: {totalExp}");

        Require(ActorLevelTable.GetExpToNextLevel(1) == 100, "ExpToNext(1) should be 100");
        Require(ActorLevelTable.GetExpToNextLevel(59) == 58070, "ExpToNext(59) should be 58070");
        Require(ActorLevelTable.GetExpToNextLevel(60) == 0, "ExpToNext(60) should be 0");

        Require(ActorLevelTable.GetCharacterLevelLimit(1) == 11, "CharLimit(1) should be 11");
        Require(ActorLevelTable.GetCharacterLevelLimit(12) == 22, "CharLimit(12) should be 22");
        Require(ActorLevelTable.GetCharacterLevelLimit(50) == 60, "CharLimit(50) should be 60");
        Require(ActorLevelTable.GetCharacterLevelLimit(60) == 60, "CharLimit(60) should be 60");

        foreach (var stage in new long[] { 100001, 100002, 100003, 100004, 100005, 100101, 110702, 121202, 200101, 210101 })
            Require(ActorLevelTable.GetLevelExp(stage) == 200, $"Stage {stage} should grant 200 EXP");
        Require(ActorLevelTable.GetLevelExp(220103) == 1200, "Stage 220103 should grant 1200 EXP");
        Require(ActorLevelTable.GetLevelExp(610101) == 100, "Stage 610101 should grant 100 EXP");
        foreach (var zeroStage in new long[] { 610208, 610209, 610308, 610408, 300002, 340001, 0, -1 })
            Require(ActorLevelTable.GetLevelExp(zeroStage) == 0, $"Stage {zeroStage} should grant 0 EXP");

        Require(ActorLevelTable.GetLevelStaminaCost(100101) == 20 && ActorLevelTable.GetMaxSweepCount(100101) == 10, "100101 cost/maxSweep mismatch");
        Require(ActorLevelTable.GetLevelStaminaCost(200203) == 45 && ActorLevelTable.GetMaxSweepCount(200203) == 6, "200203 cost/maxSweep mismatch");
        Require(ActorLevelTable.GetLevelStaminaCost(210102) == 35 && ActorLevelTable.GetMaxSweepCount(210102) == 6, "210102 cost/maxSweep mismatch");
        Require(ActorLevelTable.GetLevelStaminaCost(220103) == 120 && ActorLevelTable.GetMaxSweepCount(220103) == 6, "220103 cost/maxSweep mismatch");
        Require(ActorLevelTable.GetLevelStaminaCost(610101) == 10 && ActorLevelTable.GetMaxSweepCount(610101) == 10, "610101 cost/maxSweep mismatch");
        foreach (var boss61 in new long[] { 610208, 610209, 610308, 610408 })
            Require(ActorLevelTable.GetLevelStaminaCost(boss61) == 0 && ActorLevelTable.GetMaxSweepCount(boss61) == 3, $"{boss61} cost/maxSweep mismatch");
        Require(ActorLevelTable.GetLevelStaminaCost(300002) == 0 && ActorLevelTable.GetMaxSweepCount(300002) == 0, "300002 should be 0 cost and not sweepable");
        Require(ActorLevelTable.GetLevelStaminaCost(340001) == 0 && ActorLevelTable.GetMaxSweepCount(340001) == 0, "340001 should be 0 cost and not sweepable");
        Require(ActorLevelTable.GetMaxSweepCount(999999) is null, "Unknown level should return null maxSweep");

        Require(ActorLevelTable.TryValidateSweep(100101, 10, out var okErr) && okErr == 0, "100101 x10 should validate");
        Require(!ActorLevelTable.TryValidateSweep(100101, 11, out var overErr) && overErr == Consts.OP_LEVEL_SWEEP_COUNT_ERROR, "100101 x11 must fail 22013");
        Require(!ActorLevelTable.TryValidateSweep(220103, 7, out var resErr) && resErr == Consts.OP_LEVEL_SWEEP_COUNT_ERROR, "220103 x7 must fail 22013");
        Require(!ActorLevelTable.TryValidateSweep(610208, 4, out var bossErr) && bossErr == Consts.OP_LEVEL_SWEEP_COUNT_ERROR, "610208 x4 must fail 22013");
        Require(!ActorLevelTable.TryValidateSweep(300002, 1, out var storyErr) && storyErr == Consts.OP_LEVEL_SWEEP_NOT_OPEN, "300002 must fail 22012");
    }

    private static void ProgressionAndMigration()
    {
        var exact = ActorLevelTable.ApplyExp(1, 0, 100);
        Require(exact is { NewLevel: 2, NewExp: 0, RewardEnergy: 60 }, "Exact threshold Lv 1->2 failed");

        var overflow = ActorLevelTable.ApplyExp(1, 0, 150);
        Require(overflow is { NewLevel: 2, NewExp: 50, RewardEnergy: 60 }, "Overflow Lv 1->2 failed");

        var jump12 = ActorLevelTable.ApplyExp(1, 0, 7000);
        Require(jump12 is { NewLevel: 12, NewExp: 650, RewardEnergy: 660 }, "7000 EXP should land at Lv 12 Exp 650 (+660 energy)");

        var cap59 = ActorLevelTable.ApplyExp(59, 0, 100000);
        Require(cap59 is { NewLevel: 60, NewExp: 0, RewardEnergy: 60 }, "Lv 59->60 cap failed");

        var cap60 = ActorLevelTable.ApplyExp(60, 0, 5000);
        Require(cap60 is { NewLevel: 60, NewExp: 0, RewardEnergy: 0 }, "Lv 60 should not overflow or grant energy");

        var negative = ActorLevelTable.ApplyExp(5, 42, -100);
        Require(negative is { NewLevel: 5, NewExp: 42, RewardEnergy: 0, ExpGained: 0 }, "Negative EXP should be ignored");

        var data = PlayerState.Defaults();
        var grant = TutorialReward.Grant(data, new TutorialReward.Reward([], [], [ActorLevelTable.ItemActorExp], [7000], "exp-test"), 1796559095);
        Require(!data.Map("items").ContainsKey("1000"), "Item 1000 must never enter inventory");
        Require(data.Map("props").Int("8") == 12 && data.Map("props").Int("9") == 650, "TutorialReward.Grant(1000) did not update props[8/9]");
        Require(J.Int(data.Map("items").List("4")[0]) == 660, "TutorialReward.Grant(1000) did not credit RewardEnergy");
        Require(grant.ActorExp is { NewLevel: 12, NewExp: 650, RewardEnergy: 660 } && grant.HasItemsChanged, "GrantResult ActorExp/HasItemsChanged mismatch");

        var legacy = PlayerState.Defaults();
        legacy["seeded"] = 1L;
        legacy.Map("items")["4"] = new List<object?> { 250L, 1793967095L };
        legacy.Map("items")["1000"] = new List<object?> { 7000L, 1797150303L };
        var dir = CreateArea("legacy-migrate", legacy);
        try
        {
            var rt1 = CreateRuntime(BuildOptions(dir));
            var snap1 = rt1.State.Snapshot();
            Require(snap1.Map("props").Int("8") == 12 && snap1.Map("props").Int("9") == 650, "Legacy startup migration level/exp mismatch");
            Require(!snap1.Map("items").ContainsKey("1000"), "Legacy item 1000 not removed on startup");
            Require(J.Int(snap1.Map("items").List("4")[0]) == 910, "Legacy migration stamina mismatch");

            var rt2 = CreateRuntime(BuildOptions(dir));
            var snap2 = rt2.State.Snapshot();
            Require(snap2.Map("props").Int("8") == 12 && snap2.Map("props").Int("9") == 650
                && J.Int(snap2.Map("items").List("4")[0]) == 910, "Second startup must be idempotent");
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private static long ItemAmount(OrderedMap data, long itemId) =>
        data.Map("items").Get(itemId.ToString()) is List<object?> list && list.Count > 0 ? J.Int(list[0]) : 0;

    private static long Stamina(OrderedMap data) => ItemAmount(data, ActorLevelTable.ItemStamina);

    private static void AddStamina(OrderedMap data, long amount) =>
        data.Map("items")["4"] = new List<object?> { Stamina(data) + amount, 1793967095L };

    private static void BattleSettlement()
    {
        var initial = PlayerState.Defaults();
        initial["seeded"] = 1L;
        AddStamina(initial, 200);
        var dir = CreateArea("settle", initial);
        try
        {
            var runtime = CreateRuntime(BuildOptions(dir));
            var log = runtime.Log;
            using var ms100001 = new MemoryStream();
            var w1 = new SessionWriter(ms100001, log, CancellationToken.None);
            runtime.Settler.SettleAsync(w1, 100001, true, 1, [1, 1, 1], 1794400000, "17179171_100001_1", [], false).GetAwaiter().GetResult();
            var frames1 = ReadFrames(ms100001);
            var mids1 = frames1.Select(f => f.Mid).ToList();
            var idx23 = mids1.IndexOf(23);
            var idx11 = mids1.IndexOf(11);
            var idx12 = mids1.IndexOf(12);
            var idx10 = mids1.IndexOf(10);
            var idx186 = mids1.IndexOf(186);
            Require(idx23 >= 0 && idx11 > idx23 && idx12 > idx11 && idx10 > idx12 && idx186 > idx10,
                $"Unexpected frame order on 100001: [{string.Join(",", mids1)}]");

            var items23 = ParseMid23Items(frames1[idx23].Body);
            Require(items23.GetValueOrDefault(1000) == 200, "mid=23 for 100001 should display 1000=200");
            var mid11 = Messages.ParseMid11(frames1[idx11].Body);
            Require(mid11.Int("isAll") == 0, "Incremental mid=11 must set isAll=0");
            Require(mid11.Map("props").Int("8") == 2 && mid11.Map("props").Int("9") == 100, "100001 (+200 EXP) should reach Lv 2 Exp 100");
            var mid12 = Messages.ParseMid12(frames1[idx12].Body);
            Require(!mid12.Map("items").ContainsKey("1000"), "mid=12 must not emit inventory item 1000");
            Require(J.Int(mid12.Map("items").List("4")[0]) == 240, "100001 settle should sync stamina 200 - 20 + 60 = 240");
            Require(Stamina(runtime.State.Snapshot()) == 240, "100001 persisted stamina mismatch");

            // Frozen reconnect guard (rewardOnce=true) must not re-award EXP, deduct stamina, or emit mid=11.
            using var msFrozen = new MemoryStream();
            runtime.Settler.SettleAsync(new SessionWriter(msFrozen, log, CancellationToken.None), 100002, true, 1, [1, 1, 1], 1794400001, "17179171_100002_1", [], true).GetAwaiter().GetResult();
            var framesFrozen = ReadFrames(msFrozen);
            Require(!framesFrozen.Any(f => f.Mid == 11), "rewardOnce=true must not grant EXP or emit mid=11");
            Require(Stamina(runtime.State.Snapshot()) == 240, "rewardOnce=true must not deduct stamina");

            // Resource stage 220103 (+1200 EXP, cost 120): deduct 120 and add RewardEnergy from Lv 2 Exp 100.
            var expectedAfter220103 = ActorLevelTable.ApplyExp(2, 100, 1200);
            var expectedStaminaAfter220103 = 240 - 120 + expectedAfter220103.RewardEnergy;
            using var ms220103 = new MemoryStream();
            runtime.Settler.SettleAsync(new SessionWriter(ms220103, log, CancellationToken.None), 220103, true, 1, [1, 1, 1], 1794400002, "17179171_220103_1", [], false).GetAwaiter().GetResult();
            var frames220103 = ReadFrames(ms220103);
            var mids220103 = frames220103.Select(f => f.Mid).ToList();
            Require(mids220103.IndexOf(23) >= 0 && mids220103.IndexOf(11) > mids220103.IndexOf(23) && mids220103.IndexOf(10) > mids220103.IndexOf(11),
                $"Unexpected frame order on 220103: [{string.Join(",", mids220103)}]");
            var p220103 = Messages.ParseMid11(frames220103.First(f => f.Mid == 11).Body).Map("props");
            Require(p220103.Int("8") == expectedAfter220103.NewLevel && p220103.Int("9") == expectedAfter220103.NewExp,
                "220103 mid=11 props[8/9] mismatch");
            var m12_220103 = Messages.ParseMid12(frames220103.First(f => f.Mid == 12).Body).Map("items");
            Require(J.Int(m12_220103.List("4")[0]) == expectedStaminaAfter220103 && Stamina(runtime.State.Snapshot()) == expectedStaminaAfter220103,
                $"220103 stamina mismatch: expected {expectedStaminaAfter220103}");

            // Story stage 300002 grants 0 EXP and costs 0 stamina.
            var beforeStory = runtime.State.Snapshot();
            using var msStory = new MemoryStream();
            runtime.Settler.SettleAsync(new SessionWriter(msStory, log, CancellationToken.None), 300002, true, 1, [1, 1, 1], 1794400003, "17179171_300002_1", [], false).GetAwaiter().GetResult();
            var afterStory = runtime.State.Snapshot();
            Require(afterStory.Map("props").Int("8") == beforeStory.Map("props").Int("8")
                && afterStory.Map("props").Int("9") == beforeStory.Map("props").Int("9")
                && Stamina(afterStory) == expectedStaminaAfter220103,
                "300002 must grant 0 EXP and cost 0 stamina");
            Require(!runtime.State.Snapshot().Map("items").ContainsKey("1000"), "Item 1000 leaked into saved items");
        }
        finally
        {
            CleanupArea(dir);
        }

        // Oracle mode (--tutorial-reward 0) must keep G3 behavior: no mid=11, no EXP gain, no stamina deduction.
        var oracleState = PlayerState.Defaults();
        oracleState["seeded"] = 1L;
        AddStamina(oracleState, 200);
        var oracleDir = CreateArea("settle-oracle", oracleState);
        try
        {
            var oracleRuntime = CreateRuntime(BuildOptions(oracleDir, "--tutorial-reward", "0"));
            using var msOracle = new MemoryStream();
            oracleRuntime.Settler.SettleAsync(new SessionWriter(msOracle, oracleRuntime.Log, CancellationToken.None), 100101, true, 1, [1, 1, 1], 1794400000, "17179171_100101_1", [], false).GetAwaiter().GetResult();
            var framesOracle = ReadFrames(msOracle);
            Require(!framesOracle.Any(f => f.Mid == 11) && !framesOracle.Any(f => f.Mid == 23),
                "--tutorial-reward 0 must not emit mid=11 or mid=23");
            Require(oracleRuntime.State.Snapshot().Map("props").Int("8") == 1 && oracleRuntime.State.Snapshot().Map("props").Int("9") == 0
                && Stamina(oracleRuntime.State.Snapshot()) == 200,
                "--tutorial-reward 0 must preserve level=1/exp=0/stamina=200");
        }
        finally
        {
            CleanupArea(oracleDir);
        }
    }

    private static void SweepSettlement()
    {
        var initial = PlayerState.Defaults();
        initial["seeded"] = 1L;
        AddStamina(initial, 500);
        var dir = CreateArea("sweep", initial);
        try
        {
            var runtime = CreateRuntime(BuildOptions(dir));
            using var ms = new MemoryStream();
            runtime.Settler.SweepAsync(new SessionWriter(ms, runtime.Log, CancellationToken.None), 100101, 3).GetAwaiter().GetResult();
            var frames = ReadFrames(ms);
            var mids = frames.Select(f => f.Mid).ToList();
            var idx23 = mids.IndexOf(23);
            var idx11 = mids.IndexOf(11);
            var idx12 = mids.IndexOf(12);
            var idx10 = mids.IndexOf(10);
            Require(idx23 >= 0 && idx11 > idx23 && idx12 > idx11 && idx10 > idx12,
                $"Unexpected sweep frame order: [{string.Join(",", mids)}]");

            var items23 = ParseMid23Items(frames[idx23].Body);
            Require(items23.GetValueOrDefault(1000) == 600, "3x 100101 sweep should report 600 item 1000 in mid=23");
            Require(items23.GetValueOrDefault(1) == 1200 && items23.GetValueOrDefault(3) == 2880 && items23.GetValueOrDefault(104101) == 3,
                $"Sweep 3x 100101 Luban drops mismatch: 1={items23.GetValueOrDefault(1)}, 3={items23.GetValueOrDefault(3)}, 104101={items23.GetValueOrDefault(104101)}");

            var expected = ActorLevelTable.ApplyExp(1, 0, 600);
            var expectedStamina1 = 500 - 60 + expected.RewardEnergy;
            var p11 = Messages.ParseMid11(frames[idx11].Body);
            Require(p11.Int("isAll") == 0 && p11.Map("props").Int("8") == expected.NewLevel && p11.Map("props").Int("9") == expected.NewExp,
                "Sweep mid=11 props mismatch");
            var mid12Items = Messages.ParseMid12(frames[idx12].Body).Map("items");
            Require(J.Int(mid12Items.List("4")[0]) == expectedStamina1 && !mid12Items.ContainsKey("1000"),
                $"Sweep mid=12 must sync stamina {expectedStamina1} and exclude item 1000");

            // 2x 220103 (+2400 EXP, cost 240)
            var before2 = runtime.State.Snapshot();
            var before2Stamina = Stamina(before2);
            var expected2 = ActorLevelTable.ApplyExp((int)before2.Map("props").Int("8"), before2.Map("props").Int("9"), 2400);
            using var ms2 = new MemoryStream();
            runtime.Settler.SweepAsync(new SessionWriter(ms2, runtime.Log, CancellationToken.None), 220103, 2).GetAwaiter().GetResult();
            var after2 = runtime.State.Snapshot();
            Require(after2.Map("props").Int("8") == expected2.NewLevel && after2.Map("props").Int("9") == expected2.NewExp,
                "2x 220103 sweep state props mismatch");
            Require(Stamina(after2) == before2Stamina - 240 + expected2.RewardEnergy,
                "2x 220103 sweep stamina balance mismatch");
            Require(!after2.Map("items").ContainsKey("1000"), "Sweep leaked item 1000 into state");
        }
        finally
        {
            CleanupArea(dir);
        }

        // Oracle mode (--sweep-settle 0) only emits OpResult(63, 0) and leaves stamina untouched.
        var oracleState = PlayerState.Defaults();
        oracleState["seeded"] = 1L;
        AddStamina(oracleState, 500);
        oracleState.Map("levels")["100101"] = new List<object?>
        {
            1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L
        };
        var oracleDir = CreateArea("sweep-oracle", oracleState);
        try
        {
            var oracleRuntime = CreateRuntime(BuildOptions(oracleDir, "--sweep-settle", "0"));
            var postLogin = SendAfterLogin(oracleRuntime, (63, SweepReq(100101, 2)));
            Require(postLogin.Count == 1 && postLogin[0].Mid == 10
                && ParseOpResult(postLogin[0].Body) is { MsgId: 63, Result: null or 0 },
                $"--sweep-settle 0 must emit only OpResult(63, 0), got [{string.Join(",", postLogin.Select(f => f.Mid))}]");
            Require(oracleRuntime.State.Snapshot().Map("props").Int("8") == 1
                && oracleRuntime.State.Snapshot().Map("props").Int("9") == 0
                && Stamina(oracleRuntime.State.Snapshot()) == 500,
                "--sweep-settle 0 must not mutate commander level/exp/stamina");
        }
        finally
        {
            CleanupArea(oracleDir);
        }
    }

    private static OrderedMap ActiveStageState(int commanderLevel, long stamina, params (long Id, long[] Stars)[] levels)
    {
        var now = new FixedClock().UtcNow;
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["8"] = (long)commanderLevel;
        state["taskDay"] = GameClock.DayKey(now);
        state["taskWeek"] = GameClock.WeekKey(now);
        if (stamina > 0) AddStamina(state, stamina);
        foreach (var (id, stars) in levels)
            state.Map("levels")[id.ToString()] = new List<object?> { 1L, stars.Cast<object?>().ToList(), new List<object?> { 1L }, 0L, 0L, 0L };
        return state;
    }

    private static void SweepStaminaAndGuards()
    {
        // 1) Stamina < cost at Lv1 (15 < 20) must reject with 22005 before RewardEnergy can bail it out; exact 20 -> 20-20+60 = 60.
        var lv1Dir = CreateArea("sweep-lv1", ActiveStageState(1, 15, (100101, [1, 1, 1])));
        try
        {
            var rt = CreateRuntime(BuildOptions(lv1Dir));
            var rejectFrames = SendAfterLogin(rt, (63, SweepReq(100101, 1)));
            Require(rejectFrames.Count == 1 && rejectFrames[0].Mid == 10
                && ParseOpResult(rejectFrames[0].Body) is { MsgId: 63, Result: Consts.OP_LEVEL_ITEM_NOT_ENOUGH },
                $"15 < 20 sweep must fail 22005, got [{string.Join(",", rejectFrames.Select(f => f.Mid))}]");
            var afterReject = rt.State.Snapshot();
            Require(Stamina(afterReject) == 15
                && afterReject.Map("props").Int("8") == 1 && ItemAmount(afterReject, 1) == 0
                && TaskState.Count(afterReject, 10002) == 0,
                "Rejected sweep must not mutate stamina, level, P, or EV=2 task count");

            // Give +5 (total 20) and sweep 100101 x1 -> Lv1->Lv2 (+60 energy) => final 60.
            rt.State.Mutate(d => AddStamina(d, 5), true);
            var okFrames = SendAfterLogin(rt, (63, SweepReq(100101, 1)));
            Require(okFrames.Any(f => f.Mid == 10 && ParseOpResult(f.Body) is { MsgId: 63, Result: null or 0 }), "20 == 20 sweep should succeed");
            var m12Ok = Messages.ParseMid12(okFrames.First(f => f.Mid == 12).Body).Map("items");
            Require(J.Int(m12Ok.List("4")[0]) == 60 && Stamina(rt.State.Snapshot()) == 60,
                $"Lv1->Lv2 20-20+60 expected 60 stamina, got {Stamina(rt.State.Snapshot())}");
        }
        finally { CleanupArea(lv1Dir); }

        // 2) Exact drop to 0, per-stage costs (610101=10, 220103=120, 610208=0), guards (22011/22012/22013/22014), and EV=2 task counts.
        var maxDir = CreateArea("sweep-guards-ev2", ActiveStageState(60, 100,
            (100101, [1, 1, 1]), (100103, [1, 1, 0]), (300002, [1, 1, 1]), (610101, [1, 1, 1]), (220103, [1, 1, 1]), (610208, [1, 1, 1])));
        try
        {
            var rt = CreateRuntime(BuildOptions(maxDir));
            // Sweep 610101 x10 (cost 100): exact stamina drop 100 -> 0 pushed in mid=12.
            var dropZeroFrames = SendAfterLogin(rt, (63, SweepReq(610101, 10)));
            var zeroMid12 = Messages.ParseMid12(dropZeroFrames.First(f => f.Mid == 12).Body).Map("items");
            Require(J.Int(zeroMid12.List("4")[0]) == 0 && Stamina(rt.State.Snapshot()) == 0,
                "610101 x10 must deduct 100 -> 0 and push 0 in mid=12");

            // Give 500 stamina for guards + 220103/610208/EV=2 verification.
            rt.State.Mutate(d => AddStamina(d, 500), true);
            var guardFrames = SendAfterLogin(rt,
                (63, SweepReq(100102, 1)),  // unpassed -> 22011
                (63, SweepReq(100103, 1)),  // 2-star   -> 22012
                (63, SweepReq(300002, 1)),  // story    -> 22013
                (63, SweepReq(100101, 11)), // > 10     -> 22014
                (63, SweepReq(220103, 7)),  // > 6      -> 22014
                (63, SweepReq(610208, 4))); // > 3      -> 22014
            var guardRcs = guardFrames.Where(f => f.Mid == 10).Select(f => ParseOpResult(f.Body).Result ?? 0).ToArray();
            var expectedRcs = new ulong[]
            {
                Consts.OP_LEVEL_NOT_PASSED, Consts.OP_LEVEL_SWEEP_STAR_NOT_ENOUGH, Consts.OP_LEVEL_SWEEP_NOT_OPEN,
                Consts.OP_LEVEL_SWEEP_COUNT_ERROR, Consts.OP_LEVEL_SWEEP_COUNT_ERROR, Consts.OP_LEVEL_SWEEP_COUNT_ERROR
            };
            Require(guardRcs.SequenceEqual(expectedRcs),
                $"Sweep guard error codes mismatch: got [{string.Join(",", guardRcs)}]");
            Require(Stamina(rt.State.Snapshot()) == 500, "Rejected guards must not deduct stamina");

            // Sweep 610208 x3 (0 cost), 220103 x2 (-240 -> 260), 100101 x8 (-160 -> 100): total deducted since start = 100+240+160 = 500.
            var costFrames = SendAfterLogin(rt,
                (63, SweepReq(610208, 3)),
                (63, SweepReq(220103, 2)),
                (63, SweepReq(100101, 8)));
            Require(costFrames.Any(f => f.Mid == 16), "Sweep EV=2 task progression must emit mid=16");
            var snap = rt.State.Snapshot();
            Require(Stamina(snap) == 100,
                $"Expected 100 stamina after -0 -240 -160 from 500, got {Stamina(snap)}");
            Require(TaskState.Count(snap, 10002) == 500 && TaskState.Count(snap, 20002) == 500,
                $"EV=2 counts expected 500, got daily={TaskState.Count(snap, 10002)} weekly={TaskState.Count(snap, 20002)}");
            Require(TaskState.Status(snap, 5010002) == TaskState.TS_DONE,
                $"Daily stamina task 5010002 (>=150) should be TS_DONE, got {TaskState.Status(snap, 5010002)}");
        }
        finally { CleanupArea(maxDir); }
    }

    private static void NormalBattleStaminaAndGuards()
    {
        // Pre-pass 100005 so 100101 satisfies Unlocks="LevelPass(100005)" before testing stamina rejection.
        var dir = CreateArea("battle-stamina", ActiveStageState(60, 15, (100005, [1, 1, 1])));
        try
        {
            var rt = CreateRuntime(BuildOptions(dir));
            // 15 < 20: mid=19 EnterLevel rejected with 22004 and does not set lastEnterId or emit mid=15.
            var enterReject = SendAfterLogin(rt, (19, Wire.Vi(1, 100101)));
            Require(enterReject.Count == 1 && enterReject[0].Mid == 10
                && ParseOpResult(enterReject[0].Body) is { MsgId: 19, Result: Consts.OP_LEVEL_ITEM_NOT_ENOUGH },
                $"mid=19 with 15<20 stamina must fail {Consts.OP_LEVEL_ITEM_NOT_ENOUGH}, got [{string.Join(",", enterReject.Select(f => f.Mid))}]");
            Require(rt.State.Snapshot().Int("lastEnterId") == 0, "Rejected mid=19 must not mutate lastEnterId");

            // The rejected entry never established a battle to settle.
            var exitReject = SendAfterLogin(rt, (20, ExitReq("17179171_100101_1", ok: true)));
            Require(exitReject.Any(f => f.Mid == 10 && ParseOpResult(f.Body) is { MsgId: 20, Result: Consts.OP_LEVEL_EXIT_INVALID }),
                "Direct mid=20 victory after refused entry must reject the settlement");
            var snapReject = rt.State.Snapshot();
            Require(!snapReject.Map("levels").ContainsKey("100101")
                && Stamina(snapReject) == 15
                && TaskState.Count(snapReject, 10002) == 0,
                "Rejected mid=20 must not mark level passed or touch tasks");

            // Give 185 stamina (total 200): mid=19 succeeds without deducting; retreat (ok: false) does not deduct;
            // victory (ok: true) deducts 20 -> 180, emits mid=12 & mid=16, updates EV=2 counts by 20.
            rt.State.Mutate(d => AddStamina(d, 185), true);
            var enterOk = SendAfterLogin(rt, (19, Wire.Vi(1, 100101)));
            Require(enterOk.Any(f => f.Mid == 15) && !enterOk.Any(f => f.Mid == 12), "mid=19 enter should emit chain without deducting stamina yet");
            Require(rt.State.Snapshot().Int("lastEnterId") == 100101 && Stamina(rt.State.Snapshot()) == 200,
                "mid=19 enter must keep stamina at 200");

            var retreatFrames = SendAfterLogin(rt, (20, ExitReq("17179171_100101_2", ok: false)));
            Require(!retreatFrames.Any(f => f.Mid == 12) && Stamina(rt.State.Snapshot()) == 200,
                "Retreat (ok=false) must not deduct stamina");

            var clearFrames = SendAfterLogin(rt,
                (19, Wire.Vi(1, 100101)),
                (20, ExitReq("17179171_100101_3", ok: true)),
                (20, ExitReq("17179171_100101_3", ok: true)));
            Require(clearFrames.Any(f => f.Mid == 10 && ParseOpResult(f.Body) is { MsgId: 20, Result: Consts.OP_LEVEL_EXIT_INVALID }),
                "Duplicate exit must be rejected after the battle has been settled");
            var clearMid12 = Messages.ParseMid12(clearFrames.First(f => f.Mid == 12).Body).Map("items");
            Require(J.Int(clearMid12.List("4")[0]) == 180, "Normal battle clear must emit mid=12 with stamina 180");
            Require(clearFrames.Any(f => f.Mid == 16), "Normal battle clear stamina deduction must emit mid=16");
            var snapClear = rt.State.Snapshot();
            Require(Stamina(snapClear) == 180
                && TaskState.Count(snapClear, 10002) == 20 && TaskState.Count(snapClear, 20002) == 20,
                "Normal battle clear must persist stamina 180 and EV=2 count +20");
        }
        finally { CleanupArea(dir); }

        // --tutorial-reward 0 keeps oracle behavior for mid=19 and mid=20 with 0 stamina.
        var oracleDir = CreateArea("battle-oracle", ActiveStageState(1, 0));
        try
        {
            var rt = CreateRuntime(BuildOptions(oracleDir, "--tutorial-reward", "0"));
            var frames = SendAfterLogin(rt,
                (19, Wire.Vi(1, 100101)),
                (20, ExitReq("17179171_100101_4", ok: true)));
            Require(!frames.Any(f => f.Mid == 10 && ParseOpResult(f.Body).Result is Consts.OP_LEVEL_ITEM_NOT_ENOUGH),
                "--tutorial-reward 0 must not enforce stamina check on mid=19/20");
            Require(rt.State.Snapshot().Map("levels").ContainsKey("100101")
                && Stamina(rt.State.Snapshot()) == 0,
                "--tutorial-reward 0 must pass stage without touching stamina");
        }
        finally { CleanupArea(oracleDir); }
    }

    private static void MailClaimConversion()
    {
        var initial = PlayerState.Defaults();
        initial["seeded"] = 1L;
        const ulong mailId = 900001;
        var mails = new List<object?>
        {
            new OrderedMap
            {
                ["id"] = (long)mailId,
                ["title"] = "Exp Mail",
                ["body"] = "Actor EXP mail test",
                ["status"] = 0L,
                ["items"] = new List<object?>
                {
                    new List<object?> { 1000L, 500L },
                    new List<object?> { 2L, 120L }
                }
            }
        };
        var dir = CreateArea("mail", initial, mails);
        try
        {
            // Direct MailStore.Claim check
            var state = PlayerState.Load(dir);
            var mailStore = new MailStore(dir, new FixedClock());
            var claim = mailStore.Claim(state, [mailId]);
            var expected = ActorLevelTable.ApplyExp(1, 0, 500);
            Require(claim.Props is not null, "MailStore.Claim should produce incremental mid=11 Props when 1000 attached");
            var parsed11 = Messages.ParseMid11(claim.Props!);
            Require(parsed11.Int("isAll") == 0 && parsed11.Map("props").Int("8") == expected.NewLevel && parsed11.Map("props").Int("9") == expected.NewExp,
                "Mail claim mid=11 props mismatch");
            Require(!state.Snapshot().Map("items").ContainsKey("1000"), "Mail claim leaked 1000 into items");
            Require(J.Int(state.Snapshot().Map("items").List("2")[0]) == 120, "Mail claim missing diamond item 2");
            Require(J.Int(state.Snapshot().Map("items").List("4")[0]) == expected.RewardEnergy, "Mail claim missing stamina RewardEnergy");

            // Full SessionHandler case 38 wire order check: mid=11 before mid=12
            var freshInitial = PlayerState.Defaults();
            freshInitial["seeded"] = 1L;
            var dir2 = CreateArea("mail-session", freshInitial, mails);
            try
            {
                var runtime = CreateRuntime(BuildOptions(dir2));
                var sessionBytes = EncodeClientSession(runtime.InitialSbox,
                    (6, [0x08, 0xec, 0x07]),
                    (38, Wire.Ld(1, Wire.Pack([mailId]))));
                using var wire = new MemoryDuplex(sessionBytes);
                new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 38)").GetAwaiter().GetResult();
                var outFrames = ReadFrames(wire.Output);
                var mids = outFrames.Select(f => f.Mid).ToList();
                var idx38Ack = mids.FindLastIndex(m => m == 10);
                var idxLast11 = mids.FindLastIndex(m => m == 11);
                var idxLast12 = mids.FindLastIndex(m => m == 12);
                Require(idxLast11 > 0 && idxLast12 > idxLast11 && idx38Ack >= 0,
                    $"Session mail claim expected mid=11 before mid=12, got [{string.Join(",", mids)}]");
                var last11 = Messages.ParseMid11(outFrames[idxLast11].Body);
                Require(last11.Int("isAll") == 0 && last11.Map("props").Int("8") == expected.NewLevel && last11.Map("props").Int("9") == expected.NewExp,
                    "Session case 38 mid=11 payload mismatch");
            }
            finally
            {
                CleanupArea(dir2);
            }
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private static void StartupReloginAndCharLimit()
    {
        // Startup migrates legacy 1000 AND --actor-level 65 clamps to 60 with exp=0.
        var legacy = PlayerState.Defaults();
        legacy["seeded"] = 1L;
        legacy.Map("items")["4"] = new List<object?> { 250L, 1793967095L };
        legacy.Map("items")["1000"] = new List<object?> { 7000L, 1797150303L };
        var dirClamp = CreateArea("clamp", legacy);
        try
        {
            var rt = CreateRuntime(BuildOptions(dirClamp, "--actor-level", "65"));
            var snap = rt.State.Snapshot();
            Require(snap.Map("props").Int("8") == 60 && snap.Map("props").Int("9") == 0,
                "--actor-level 65 must clamp to 60 with exp=0");
            Require(!snap.Map("items").ContainsKey("1000") && J.Int(snap.Map("items").List("4")[0]) == 910,
                "Startup did not migrate legacy 1000 before actor-level override");

            // FramePatcher re-login emits mid=11 matching saved props[8/9] (and respects saved Lv 12 / Exp 650).
            rt.State.Mutate(d => { d.Map("props")["8"] = 12L; d.Map("props")["9"] = 650L; }, true);
            var patched = rt.Patcher.Patch(rt.Replay.State, 300001);
            var patched11 = patched.First(f => ReplayFrames.Mid(f) == 11);
            var p11 = Messages.ParseMid11(patched11[2..]).Map("props");
            Require(p11.Int("8") == 12 && p11.Int("9") == 650, "Relogin mid=11 patch lost saved level/exp");
        }
        finally
        {
            CleanupArea(dirClamp);
        }

        // SessionHandler case 14 enforces min(commanderLevel + 10, 60) for UpgradeType.UtLevel (1).
        var capState = PlayerState.Defaults();
        capState["seeded"] = 1L;
        capState.Map("props")["8"] = 5L; // limit = 15
        capState.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        var dirChar = CreateArea("char-limit", capState);
        try
        {
            var rt = CreateRuntime(BuildOptions(dirChar));
            static byte[] UpgradeReq(long charId, long ut, long target) =>
                Wire.Cat(Wire.Vi(1, (ulong)charId), Wire.Vi(2, (ulong)ut), Wire.Vi(3, (ulong)target));

            var bytes = EncodeClientSession(rt.InitialSbox,
                (6, [0x08, 0xec, 0x07]),
                (14, UpgradeReq(100001, 1, 16)), // over limit (16 > 15) -> reject result=1
                (14, UpgradeReq(100001, 1, 15))); // within limit -> ok result=0
            using var wire = new MemoryDuplex(bytes);
            new SessionHandler(rt).RunAsync(wire, "('127.0.0.1', 14)").GetAwaiter().GetResult();
            var op14s = ReadFrames(wire.Output)
                .Where(f => f.Mid == 10)
                .Select(f => ParseOpResult(f.Body))
                .Where(op => op.MsgId == 14)
                .ToList();
            Require(op14s.Count == 2, $"Expected 2 OpResult(14) frames, got {op14s.Count}");
            Require(op14s[0].Result == 1, $"Target 16 at commander Lv 5 should be rejected, got {op14s[0].Result}");
            Require((op14s[1].Result ?? 0) == 0, $"Target 15 at commander Lv 5 should succeed, got {op14s[1].Result}");
            Require(J.Int(rt.State.Snapshot().Map("chars").List("100001")[1]) == 15, "Char 100001 level should now be 15");
        }
        finally
        {
            CleanupArea(dirChar);
        }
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
