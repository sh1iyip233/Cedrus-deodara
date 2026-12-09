using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>星级收集奖励（mid=24 章节档位 / mid=180 单关星级 / mid=18 的 f5 groups 与 f8 状态）。</summary>
internal static class StarRewardTests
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
        evidenceRoot = Path.Combine(root, "evidence", "star-reward");
        return
        [
            ("StarReward config tables (chapter tiers, per-level stars, group 1000 inference)", ConfigTables),
            ("StarReward login mid=18 carries f8 collect state and f5 groups; oracle mode unchanged", LoginFrames),
            ("StarReward mid=180 single star claim: 23 -> 12 -> 18 -> 10, idempotent", LevelClaim),
            ("StarReward mid=24 tier claim, eligibility, idempotence and claim-all (star=0)", GroupClaim),
            ("StarReward settlement mid=18 carries f8 and claims persist across restart", SettleAndPersist)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static OrderedMap Chapter0State(params long[] levels)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("items")["2"] = new List<object?> { 5000L, 1793967095L };
        state.Map("items")["4"] = new List<object?> { 200L, 1793967095L };
        foreach (var id in levels)
            state.Map("levels")[id.ToString()] = new List<object?> { 1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
        return state;
    }

    private static string CreateArea(string name, OrderedMap state)
    {
        var dir = Path.Combine(evidenceRoot, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state, 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        TestFixtures.WriteEmptyMailbox(dir);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static void Cleanup(string dir) { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

    private static ServerRuntime Runtime(string dir, params string[] extra) => new(Options.Parse(new[]
    {
        "--data-dir", dir, "--capture-dir", captureDir, "--rng-seed", "20261111", "--save", "1",
        "--tutorial-reward", "1", "--tutorial-team", "1", "--sweep-settle", "1", "--battle-mids", ""
    }.Concat(extra).ToArray()), new FixedClock(), new Log(null, new FixedClock(), TextWriter.Null));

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

    private static byte[] Login => [0x08, 0xec, 0x07];

    /// <summary>登录后追加请求，返回登录帧之后的应答帧。</summary>
    private static List<(int Mid, byte[] Body)> Request(ServerRuntime runtime, params (int Mid, byte[] Body)[] requests)
    {
        using var loginOnly = new MemoryDuplex(EncodeClientSession(runtime.InitialSbox, (6, Login)));
        new SessionHandler(runtime).RunAsync(loginOnly, "('127.0.0.1', 6)").GetAwaiter().GetResult();
        var loginCount = ReadFrames(loginOnly.Output).Count;
        using var wire = new MemoryDuplex(EncodeClientSession(runtime.InitialSbox, new[] { (6, Login) }.Concat(requests).ToArray()));
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 24)").GetAwaiter().GetResult();
        return ReadFrames(wire.Output).Skip(loginCount).ToList();
    }

    private static long Diamonds(OrderedMap data) =>
        data.Map("items").Get("2") is List<object?> { Count: > 0 } item ? J.Int(item[0]) : 0L;

    private static byte[] GroupReq(long group, long star) => star == 0 ? Wire.Vi(1, (ulong)group) : Wire.Cat(Wire.Vi(1, (ulong)group), Wire.Vi(2, (ulong)star));

    private static (long Id, long[] Collect)[] ParseLevelInfos(byte[] body) => Wire.Walk(body).Where(f => f.Number == 4 && f.Type == 2).Select(f =>
    {
        var id = Messages.ParsePairs(f.Bytes).GetValueOrDefault(1);
        var collect = Wire.Walk(f.Bytes).Where(x => x.Number == 8 && x.Type == 2).Select(x => Wire.Unpack(x.Bytes).Select(v => (long)v).ToArray()).FirstOrDefault() ?? [];
        return ((long)id, collect);
    }).ToArray();

    private static (long Group, long Mask)[] ParseGroups(byte[] body) => Wire.Walk(body).Where(f => f.Number == 5 && f.Type == 2).Select(f =>
    {
        var p = Messages.ParsePairs(f.Bytes);
        return ((long)p.GetValueOrDefault(1), (long)p.GetValueOrDefault(2));
    }).ToArray();

    private static Dictionary<long, long> Items23(byte[] body)
    {
        var fields = Wire.Walk(body).ToList();
        var ids = Wire.Unpack(fields.First(f => f.Number == 3).Bytes); var counts = Wire.Unpack(fields.First(f => f.Number == 4).Bytes);
        var map = new Dictionary<long, long>();
        for (var i = 0; i < ids.Length; i++) map[(long)ids[i]] = (long)counts[i];
        return map;
    }

    private static void ConfigTables()
    {
        var g0 = LevelStarRewardService.GetGroup(1000) ?? throw new InvalidOperationException("group 1000 missing");
        Require(g0.Stars.SequenceEqual(new long[] { 5, 10, 15 }), "group 1000 StarList");
        Require(g0.Rewards.Select(r => r.Sum(x => x.Count)).SequenceEqual(new long[] { 10, 30, 40 }) && g0.Rewards.All(r => r.Length == 1 && r[0].Id == 2), "group 1000 rewards are diamonds 10/30/40");
        Require(LevelStarRewardService.GetGroup(1001)!.Stars.SequenceEqual(new long[] { 12, 24, 36 }), "group 1001 StarList");
        Require(LevelStarRewardService.GetGroup(1101)!.Stars.SequenceEqual(new long[] { 10, 20, 30 }), "group 1101 StarList");
        Require(LevelStarRewardService.GetGroup(8001)!.Stars.SequenceEqual(new long[] { 15 }), "group 8001 StarList");
        Require(LevelStarRewardService.GetGroup(3201) is null, "groups without star config stay absent");
        foreach (var id in new long[] { 100001, 100002, 100003, 100004, 100005, 100101, 100102, 100103, 110101, 120101, 200101, 220103 })
            Require(LevelStarRewardService.HasLevel(id), $"level {id} missing");
        Require(LevelStarRewardService.GetGroup(2001) is null, "resource group 2001 has no StarList tiers");
        Require(!LevelStarRewardService.HasLevel(300002), "story levels have no star rewards");
        var data = Chapter0State(100001, 100002, 100003, 100004, 100005);
        Require(LevelStarRewardService.GroupScore(data, 1000) == 15, "chapter 0 with five 3-star levels scores 15");
        Require(LevelStarRewardService.CollectState(data, 100001)!.SequenceEqual(new long[] { 1, 1, 1 }), "fresh 3-star level is Done");
        Require(LevelStarRewardService.CollectState(data, 300002) is null, "no f8 for levels without star rewards");
    }

    private static void LoginFrames()
    {
        var data = Chapter0State(100001, 100002);
        data.Map("levels")["100002"] = new List<object?> { 1L, new List<object?> { 1L, 0L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
        data["levelStarRewards"] = new OrderedMap { ["100001"] = 1L };
        data["levelGroups"] = new OrderedMap { ["1000"] = 3L };
        var body = Messages.BuildMid18(data.Map("levels"), 1, 0, 0, 19, 0, id => LevelStarRewardService.CollectState(data, id), LevelStarRewardService.ClaimedGroups(data));
        var infos = ParseLevelInfos(body).ToDictionary(x => x.Id, x => x.Collect);
        Require(infos[100001].SequenceEqual(new long[] { 2, 1, 1 }), "claimed first star is Rewarded(2), others Done(1)");
        Require(infos[100002].SequenceEqual(new long[] { 1, 0, 1 }), "unearned star stays None(0)");
        Require(ParseGroups(body).SequenceEqual(new[] { (1000L, 3L) }), "f5 groups carries claimed tier mask");

        // 默认参数必须与 oracle 字节一致：不带 f5/f8。
        var plain = Messages.BuildMid18(data.Map("levels"));
        Require(!Wire.Walk(plain).Any(f => f.Number == 5) && ParseLevelInfos(plain).All(x => x.Collect.Length == 0), "default BuildMid18 must not emit f5/f8");

        // 登录补丁：--tutorial-reward 1 下发，--tutorial-reward 0 保持 oracle。
        foreach (var (flag, expectState) in new[] { ("1", true), ("0", false) })
        {
            var dir = CreateArea("login", data);
            try
            {
                var runtime = Runtime(dir, "--tutorial-reward", flag);
                var frames = runtime.Patcher.Patch(runtime.Replay.State, 300001).Where(f => ReplayFrames.Mid(f) == 18).Select(f => f[2..]).ToList();
                Require(frames.Count > 0, "patched login must contain mid=18");
                var any = frames.Any(b => ParseLevelInfos(b).Any(x => x.Collect.Length == 3));
                Require(any == expectState, $"--tutorial-reward {flag}: f8 presence should be {expectState}");
                Require(frames.Any(b => ParseGroups(b).Length > 0) == expectState, $"--tutorial-reward {flag}: f5 presence should be {expectState}");
            }
            finally { Cleanup(dir); }
        }
    }

    private static void LevelClaim()
    {
        var dir = CreateArea("level-claim", Chapter0State(100001, 100002, 100003, 100004, 100005));
        try
        {
            var runtime = Runtime(dir);
            var req = Wire.Cat(Wire.Vi(1, 100001), Wire.Vi(2, 3));
            var frames = Request(runtime, (180, req), (180, req));
            var mids = frames.Select(f => f.Mid).ToList();
            Require(mids.SequenceEqual(new[] { 23, 12, 18, 10, 10 }), $"mid=180 frame order, got [{string.Join(",", mids)}]");
            var list = Messages.ParsePairs(frames[0].Body);
            Require(list.GetValueOrDefault(1) == 4 && list.GetValueOrDefault(2) == 100001, "mid=23 uses LevelPassStar3 (4) with levelId as sourceId");
            Require(Items23(frames[0].Body).SequenceEqual(new Dictionary<long, long> { [2] = 20 }), "3rd star of chapter-0 level pays 20 diamonds");
            var delta = ParseLevelInfos(frames[2].Body);
            Require(delta.Length == 1 && delta[0].Id == 100001 && delta[0].Collect.SequenceEqual(new long[] { 1, 1, 2 }), "mid=18 delta marks star 3 as Rewarded");
            Require(Wire.Walk(frames[2].Body).All(f => f.Number != 1) , "mid=18 delta is incremental (isAll absent)");
            Require(Messages.ParsePairs(frames[3].Body).GetValueOrDefault(1) == 180 && Messages.ParsePairs(frames[3].Body).GetValueOrDefault(2) == 0, "OpResult(180, ok)");
            Require(Messages.ParsePairs(frames[4].Body).GetValueOrDefault(2) == Consts.OP_LEVEL_NO_REWARDS, "second claim of the same star must be rejected (rc=22014)");
            Require(Diamonds(runtime.State.Snapshot()) == 5020, "diamonds credited exactly once");

            var bad = Request(runtime, (180, Wire.Cat(Wire.Vi(1, 300002), Wire.Vi(2, 1))), (180, Wire.Cat(Wire.Vi(1, 100001), Wire.Vi(2, 4))), (180, Wire.Cat(Wire.Vi(1, 999999), Wire.Vi(2, 1))));
            Require(bad.Count == 3 && bad.All(f => f.Mid == 10 && Messages.ParsePairs(f.Body).GetValueOrDefault(2) == Consts.OP_LEVEL_NO_REWARDS), "invalid level/star requests are rejected without side effects");
            Require(Diamonds(runtime.State.Snapshot()) == 5020, "rejected claims grant nothing");

            // 未获得的星不能领。
            var unearnedState = Chapter0State(100001);
            unearnedState.Map("levels")["100001"] = new List<object?> { 1L, new List<object?> { 1L, 0L, 0L }, new List<object?> { 1L }, 0L, 0L, 0L };
            var dir2 = CreateArea("level-unearned", unearnedState);
            try
            {
                var r2 = Runtime(dir2);
                var f2 = Request(r2, (180, Wire.Cat(Wire.Vi(1, 100001), Wire.Vi(2, 2))));
                Require(f2.Count == 1 && Messages.ParsePairs(f2[0].Body).GetValueOrDefault(2) == Consts.OP_LEVEL_NO_REWARDS && Diamonds(r2.State.Snapshot()) == 5000, "unearned star is not claimable");
            }
            finally { Cleanup(dir2); }
        }
        finally { Cleanup(dir); }
    }

    private static void GroupClaim()
    {
        var dir = CreateArea("group-claim", Chapter0State(100001, 100002, 100003, 100004, 100005));
        try
        {
            var runtime = Runtime(dir);
            var frames = Request(runtime, (24, GroupReq(1000, 5)), (24, GroupReq(1000, 5)), (24, GroupReq(1000, 20)));
            var mids = frames.Select(f => f.Mid).ToList();
            Require(mids.SequenceEqual(new[] { 23, 12, 18, 10, 10, 10 }), $"mid=24 frame order, got [{string.Join(",", mids)}]");
            var list = Messages.ParsePairs(frames[0].Body);
            Require(list.GetValueOrDefault(1) == 5 && list.GetValueOrDefault(2) == 1000, "mid=23 uses ChapterStar (5) with groupId as sourceId");
            Require(Items23(frames[0].Body).SequenceEqual(new Dictionary<long, long> { [2] = 10 }), "5-star tier pays 10 diamonds");
            Require(ParseGroups(frames[2].Body).SequenceEqual(new[] { (1000L, 1L) }) && ParseLevelInfos(frames[2].Body).Length == 0, "mid=18 delta carries only the group mask bit0");
            Require(Messages.ParsePairs(frames[4].Body).GetValueOrDefault(2) == Consts.OP_LEVEL_NO_REWARDS, "repeat tier claim is rejected");
            Require(Messages.ParsePairs(frames[5].Body).GetValueOrDefault(2) == Consts.OP_LEVEL_NO_REWARDS, "tier not in StarList is rejected");
            Require(Diamonds(runtime.State.Snapshot()) == 5010, "tier credited once");

            // 积分不够：3 颗星的存档不能领 5 星档；但 star=0 全部领取会领掉该关已达成的单关 3 颗星奖励 (10+10+20)。
            var low = CreateArea("group-low", Chapter0State(100001));
            try
            {
                var r2 = Runtime(low);
                var f2 = Request(r2, (24, GroupReq(1000, 5)), (24, GroupReq(1000, 0)));
                var mids2 = f2.Select(f => f.Mid).ToList();
                Require(mids2.SequenceEqual(new[] { 10, 23, 23, 23, 12, 18, 10 }), $"expected [10,23,23,23,12,18,10], got [{string.Join(",", mids2)}]");
                Require(Messages.ParsePairs(f2[0].Body).GetValueOrDefault(2) == Consts.OP_LEVEL_NO_REWARDS, "3/15 stars cannot claim the 5-star tier");
                Require(Diamonds(r2.State.Snapshot()) == 5040 && LevelStarRewardService.GroupMask(r2.State.Snapshot(), 1000) == 0,
                    "claim-all with only level stars available credits 40 diamonds without marking chapter tier");
            }
            finally { Cleanup(low); }

            // 全部领取：剩余 10/15 星档 (30+40) + 5 关 × (10+10+20) 单关星级 = 270。
            var all = Request(runtime, (24, GroupReq(1000, 0)), (24, GroupReq(1000, 0)));
            var allMids = all.Select(f => f.Mid).ToList();
            Require(allMids.SequenceEqual(new[] { 23, 23, 23, 23, 12, 18, 10, 10 }), $"claim-all frame order, got [{string.Join(",", allMids)}]");
            var bySource = all.Take(4).ToDictionary(f => Messages.ParsePairs(f.Body)[1], f => Items23(f.Body)[2]);
            Require(bySource.Count == 4 && bySource[5] == 70 && bySource[2] == 50 && bySource[3] == 50 && bySource[4] == 100, "claim-all splits chapter tiers (5) and star1..3 (2..4)");
            var delta = ParseLevelInfos(all[5].Body);
            Require(delta.Length == 5 && delta.All(x => x.Collect.SequenceEqual(new long[] { 2, 2, 2 })), "every level star becomes Rewarded");
            Require(ParseGroups(all[5].Body).SequenceEqual(new[] { (1000L, 7L) }), "group mask covers all three tiers");
            Require(Messages.ParsePairs(all[7].Body).GetValueOrDefault(2) == Consts.OP_LEVEL_NO_REWARDS, "second claim-all has nothing to claim");
            Require(Diamonds(runtime.State.Snapshot()) == 5000 + 10 + 270, "total diamonds");

            // 资源关组（无 StarList 章节档位，仅含单关星级 P 币奖励）：star=0 全部领取仍应发放 200101..200103 的 P 币。
            var res = Chapter0State(200101, 200102);
            var resDir = CreateArea("group-resource", res);
            try
            {
                var r4 = Runtime(resDir);
                var f4 = Request(r4, (24, GroupReq(2001, 0)));
                var mids4 = f4.Select(f => f.Mid).ToList();
                Require(mids4.SequenceEqual(new[] { 23, 23, 23, 12, 18, 10 }), $"resource claim-all frames, got [{string.Join(",", mids4)}]");
                Require(J.Int(r4.State.Snapshot().Map("items").List("1")[0]) == 117500, "resource claim-all credited 200101+200102 star P coins");
            }
            finally { Cleanup(resDir); }

            // Save=0 不改存档。
            var noSave = CreateArea("group-nosave", Chapter0State(100001, 100002, 100003, 100004, 100005));
            try
            {
                var r3 = Runtime(noSave, "--save", "0");
                var f3 = Request(r3, (24, GroupReq(1000, 5)));
                Require(f3.Count == 1 && f3[0].Mid == 10 && Diamonds(r3.State.Snapshot()) == 5000, "--save 0 grants nothing");
            }
            finally { Cleanup(noSave); }
        }
        finally { Cleanup(dir); }
    }

    private static void SettleAndPersist()
    {
        var dir = CreateArea("settle", Chapter0State());
        try
        {
            var runtime = Runtime(dir);
            using var ms = new MemoryStream();
            runtime.Settler.SettleAsync(new SessionWriter(ms, runtime.Log, CancellationToken.None), 100001, true, 1, [1, 1, 1], 1794400000, "17179171_100001_1", [], false).GetAwaiter().GetResult();
            var m18 = ReadFrames(ms).First(f => f.Mid == 18).Body;
            var infos = ParseLevelInfos(m18);
            Require(infos.Length == 1 && infos[0].Id == 100001 && infos[0].Collect.SequenceEqual(new long[] { 1, 1, 1 }), "settlement mid=18 marks the three stars Done");
            Require(J.Int(runtime.State.Snapshot().Map("items").List("4")[0]) == 240, "100001 settle should deduct 20 and add 60 Lv2 RewardEnergy (200 -> 240)");

            // 领完后重新结算同一关（星不变）必须仍是 Rewarded，不能被重置成 Done；rewardOnce=true 也不得重复扣体力。
            var claimFrames = Request(runtime, (180, Wire.Cat(Wire.Vi(1, 100001), Wire.Vi(2, 1))));
            Require(Messages.ParsePairs(claimFrames.Last().Body).GetValueOrDefault(2) == 0, "claim after settle");
            using var ms2 = new MemoryStream();
            runtime.Settler.SettleAsync(new SessionWriter(ms2, runtime.Log, CancellationToken.None), 100001, true, 1, [1, 1, 1], 1794400001, "17179171_100001_2", [], true).GetAwaiter().GetResult();
            Require(ParseLevelInfos(ReadFrames(ms2).First(f => f.Mid == 18).Body)[0].Collect.SequenceEqual(new long[] { 2, 1, 1 }), "re-settle keeps Rewarded");
            Require(J.Int(runtime.State.Snapshot().Map("items").List("4")[0]) == 240, "rewardOnce=true must not deduct stamina again");

            // 重启后领取状态仍在（存档落盘）。
            var restarted = Runtime(dir);
            Require(LevelStarRewardService.LevelMask(restarted.State.Snapshot(), 100001) == 1, "claim mask persisted to savestate.json");
        }
        finally { Cleanup(dir); }

        // oracle 模式：结算 mid=18 不带 f8，且不扣体力。
        var oracleDir = CreateArea("settle-oracle", Chapter0State());
        try
        {
            var runtime = Runtime(oracleDir, "--tutorial-reward", "0");
            using var ms = new MemoryStream();
            runtime.Settler.SettleAsync(new SessionWriter(ms, runtime.Log, CancellationToken.None), 100001, true, 1, [1, 1, 1], 1794400000, "17179171_100001_1", [], false).GetAwaiter().GetResult();
            Require(ParseLevelInfos(ReadFrames(ms).First(f => f.Mid == 18).Body).All(x => x.Collect.Length == 0), "--tutorial-reward 0 keeps oracle mid=18 (no f8)");
            Require(J.Int(runtime.State.Snapshot().Map("items").List("4")[0]) == 200, "--tutorial-reward 0 must not deduct stamina");
        }
        finally { Cleanup(oracleDir); }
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
