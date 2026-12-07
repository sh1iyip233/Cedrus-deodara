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
/// 营地资源派遣端到端测试：覆盖协议编解码、编队验证与阵营/高账 Buff、时间与动态加速计算、
/// 奖励发放（含重复角色转证书）、任务进度推进、心跳/重连到期结算与 oracle 零回归。
/// </summary>
internal static class DispatchTests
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
            ("DP1 Dispatch wire encoding skips f3 and zero buffs, parses create/claim requests", WireEncodingParity),
            ("DP2 mid=172 evaluates JDR char+vehicle faction counts and Premium buff 999", TeamBuffAndFactionFlow),
            ("DP3 Dispatch validation rejects level gates, unknown units, duplicate running units, empty start, early claim", ValidationErrorsFlow),
            ("DP4 mid=165 Start applies 50% duration and mid=166 Cancel recalls while preserving team", StartAndCancelFlow),
            ("DP5 mid=173 Accelerate charges dynamic Ceil cost using DispatchTime denominator", DynamicAccelerateFlow),
            ("DP6 mid=167 Claim grants rewards, converts dup char to cert, triggers EV=20 tasks, supports region/global claim", ClaimAndTasksFlow),
            ("DP7 Heartbeat mid=3 and login FramePatcher promote expired dispatches to Finish", HeartbeatAndReloginFlow),
            ("DP8 Oracle saves without dispatch key stay untouched across Defaults, save=0, and login Patch", OracleInvariance)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(OrderedMap state)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nld-dispatch-" + Guid.NewGuid().ToString("N"));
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

    private static ServerRuntime CreateRuntime(string dataDir, IClock clock, bool save = true, int rngSeed = 20261111)
    {
        var opts = Options.Parse([
            "--data-dir", dataDir,
            "--capture-dir", captureDir,
            "--rng-seed", rngSeed.ToString(CultureInfo.InvariantCulture),
            "--save", save ? "1" : "0",
            "--tutorial-reward", "0",
            "--tutorial-team", "0",
            "--sweep-settle", "0",
            "--battle-mids", ""
        ]);
        return new(opts, clock, new Log(null, clock, TextWriter.Null));
    }

    private static OrderedMap SeededState(long actorLevel = 24, bool premium = true, long[]? extraChars = null, long[]? extraVehicles = null)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["8"] = actorLevel;
        if (premium) state.Map("logic")["27"] = 1826619050L;
        state.Map("items")["1"] = new List<object?> { 10000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["2"] = new List<object?> { 5000L, Consts.DEFAULT_ITEM_EXPIRY };
        state["taskDay"] = 20261125L;
        state["taskWeek"] = 20261123L;

        // Starter JDR roster: 100001..100005 chars + 300008 vehicle (all Faction 1)
        static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
        static List<object?> NewChar() => [0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L];
        foreach (var cid in new long[] { 100001, 100003, 100004, 100005, 100006 })
            state.Map("chars")[Key(cid)] = NewChar();
        if (extraChars is not null)
            foreach (var cid in extraChars)
                state.Map("chars")[Key(cid)] = NewChar();
        PlayerState.AddVehicle(state, 300008L, out _);
        if (extraVehicles is not null)
            foreach (var vid in extraVehicles)
                PlayerState.AddVehicle(state, vid, out _);
        return state;
    }

    private static long ItemCount(OrderedMap data, long id) =>
        data.Map("items").Get(id.ToString(CultureInfo.InvariantCulture)) is List<object?> { Count: > 0 } rec ? J.Int(rec[0]) : 0L;

    private static (ulong Mid, ulong Rc) ParseOp(byte[] body)
    {
        var f = Messages.ParsePairs(body);
        return (Messages.Number(f, 1), Messages.Number(f, 2));
    }

    private static byte[] EncodeCreateTeam(long regionId, params (long Index, long Commander, long[] Units)[] teams)
    {
        var parts = new List<byte[]>();
        foreach (var (idx, cmd, units) in teams)
        {
            var t = new Teams.TeamInfo
            {
                Index = idx,
                Commander = cmd,
                UnitIds = units,
                PlayerSkills = []
            };
            parts.Add(Wire.Ld(1, Teams.BuildInner(t)));
        }
        parts.Add(Wire.Vi(2, unchecked((ulong)regionId)));
        return Wire.Cat(parts);
    }

    private static List<Messages.DispatchInfoWire> DecodeMid164(byte[] body)
    {
        var list = new List<Messages.DispatchInfoWire>();
        foreach (var outer in Wire.Walk(body))
        {
            if (outer.Number != 1 || outer.Type != 2) continue;
            long id = 0, end = 0, start = 0;
            int status = 0;
            bool isFirst = false;
            var teams = new List<Teams.TeamInfo>();
            long[] buffs = [], runIdx = [];
            foreach (var f in Wire.Walk(outer.Bytes))
            {
                switch (f.Number)
                {
                    case 1 when f.Type == 0: id = (long)f.NumberValue; break;
                    case 2 when f.Type == 0: status = (int)f.NumberValue; break;
                    case 3: throw new InvalidOperationException("MSG_DispatchInfo must skip field 3!");
                    case 4 when f.Type == 2: teams.Add(Teams.Parse(f.Bytes)); break;
                    case 5 when f.Type == 2: buffs = Wire.Unpack(f.Bytes).Select(x => (long)x).ToArray(); break;
                    case 6 when f.Type == 0: end = (long)f.NumberValue; break;
                    case 7 when f.Type == 2: runIdx = Wire.Unpack(f.Bytes).Select(x => (long)x).ToArray(); break;
                    case 8 when f.Type == 0: isFirst = f.NumberValue != 0; break;
                    case 9 when f.Type == 0: start = (long)f.NumberValue; break;
                }
            }
            list.Add(new Messages.DispatchInfoWire(id, status, teams.ToArray(), buffs, end, runIdx, isFirst, start));
        }
        return list;
    }

    private static List<(int Mid, byte[] Body)> Run(ServerRuntime runtime, params (int Mid, byte[] Body)[] requests)
    {
        var rc4 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        var parts = new List<byte[]> { HandshakeFrame(runtime.InitialSbox) };
        foreach (var (mid, body) in requests) parts.Add(ClientFrame(mid, body, rc4));
        using var stream = new DuplexStream(Wire.Cat(parts));
        new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:dispatch-test").GetAwaiter().GetResult();
        return ReadFrames(stream.Output);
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

    private static void WireEncodingParity()
    {
        var reqBytes = EncodeCreateTeam(101, (0, 100001, [100003, 0, 300008]));
        var parsed = Messages.ParseCreateDispatchTeam(reqBytes);
        Require(parsed.RegionId == 101 && parsed.Teams.Length == 1, "must parse region=101 and 1 team");
        Require(parsed.Teams[0].Commander == 100001 && parsed.Teams[0].UnitIds.SequenceEqual([100003L, 0L, 300008L]),
            "must preserve commander and unit_ids including 0 placeholders");

        var claimSingle = Messages.ParseDispatchClaim(Wire.Cat(Wire.Vi(1, 1), Wire.Vi(2, 201)));
        Require(claimSingle.SingleClaim && claimSingle.RegionId == 201, "must parse single claim");
        var claimAll = Messages.ParseDispatchClaim(Array.Empty<byte>());
        Require(!claimAll.SingleClaim && claimAll.RegionId == 0, "empty Claim payload must decode as global claim-all");

        var wire = Messages.BuildMid164([
            new Messages.DispatchInfoWire(101, DispatchData.STATUS_RUNNING, parsed.Teams, [0, 201, 201, 999], 1800010800, [0], false, 1800000000)
        ]);
        var decoded = DecodeMid164(wire);
        Require(decoded.Count == 1 && decoded[0].Id == 101 && decoded[0].Status == 1, "decoded id/status mismatch");
        Require(decoded[0].BuffIds.SequenceEqual([201L, 201L, 999L]), "0 buff must be stripped and active buffs preserved");
        Require(decoded[0].RunTeamsIdx.SequenceEqual([0L]), "run_teams_idx=[0] must round-trip");
        Require(decoded[0].StartTime == 1800000000 && decoded[0].EndTime == 1800010800, "timestamps must round-trip");
    }

    private static void TeamBuffAndFactionFlow()
    {
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
        var dir = CreateArea(SeededState(actorLevel: 24, premium: true));
        try
        {
            var rt = CreateRuntime(dir, clock);
            // 5 JDR chars + 1 JDR vehicle (300008) -> 6 JDR units -> unlocks all three 201 (-10%) + Premium 999 (-20%)
            var body6 = EncodeCreateTeam(101, (0, 100001, [100003, 100004, 100005, 100006, 300008]));
            var frames6 = Run(rt, (172, body6)).Skip(1).ToArray();
            var ackIdx = Array.FindIndex(frames6, f => f.Mid == 10);
            Require(ackIdx >= 0 && ParseOp(frames6[^1].Body) == (172, 0), "mid=172 must succeed");
            var infos6 = DecodeMid164(frames6.Single(f => f.Mid == 164).Body);
            Require(infos6[0].BuffIds.SequenceEqual([201L, 201L, 201L, 999L]),
                $"expected [201,201,201,999], got [{string.Join(",", infos6[0].BuffIds)}]");

            // With only 3 chars + 1 vehicle (4 units) -> 2 restrictions met + Premium -> [201, 201, 999]
            var body4 = EncodeCreateTeam(101, (0, 100001, [100003, 100004, 300008]));
            var frames4 = Run(rt, (172, body4)).Skip(1).ToArray();
            var infos4 = DecodeMid164(frames4.Single(f => f.Mid == 164).Body);
            Require(infos4[0].BuffIds.SequenceEqual([201L, 201L, 999L]),
                $"expected [201,201,999], got [{string.Join(",", infos4[0].BuffIds)}]");

            // Premium expired -> 999 disappears even if Commander is duplicated in UnitIds (deduped count = 2, only first 201!)
            clock.UtcNow = DateTimeOffset.FromUnixTimeSeconds(1826619051);
            var body2 = EncodeCreateTeam(101, (0, 100001, [100001, 100003]));
            var frames2 = Run(rt, (172, body2)).Skip(1).ToArray();
            var infos2 = DecodeMid164(frames2.Single(f => f.Mid == 164).Body);
            Require(infos2[0].BuffIds.SequenceEqual([201L]),
                $"dup commander in UnitIds must count once (total 2 JDR -> one 201, no 999), got [{string.Join(",", infos2[0].BuffIds)}]");
        }
        finally { Cleanup(dir); }
    }

    private static void ValidationErrorsFlow()
    {
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
        var dir = CreateArea(SeededState(actorLevel: 24, premium: false, extraChars: [100021, 100022]));
        try
        {
            var rt = CreateRuntime(dir, clock);

            // Start with no team -> 22058
            var noTeam = Run(rt, (165, Wire.Vi(1, 101))).Skip(1).ToArray();
            Require(ParseOp(noTeam[^1].Body) == (165, DispatchData.OP_DISPATCH_NO_TEAMS), "empty start must return 22058");

            // Level 24 cannot create team for tier 2 (202 requires lv28) -> 10012
            var locked = Run(rt, (172, EncodeCreateTeam(202, (0, 100021, [])))).Skip(1).ToArray();
            Require(ParseOp(locked[^1].Body) == (172, DispatchData.OP_ACTOR_LEVEL_NOT_ENOUGH), "lv24 creating 202 must return 10012");

            // Unknown region -> 22051
            var unk = Run(rt, (172, EncodeCreateTeam(999, (0, 100001, [])))).Skip(1).ToArray();
            Require(ParseOp(unk[^1].Body) == (172, DispatchData.OP_DISPATCH_SCHEMA_NOT_EXIST), "unknown task must return 22051");

            // Unowned character / vehicle -> 22063
            var unownedChar = Run(rt, (172, EncodeCreateTeam(101, (0, 100099, [])))).Skip(1).ToArray();
            Require(ParseOp(unownedChar[^1].Body) == (172, DispatchData.OP_DISPATCH_TEAM_PARAM_ERROR), "unowned char must return 22063");
            var unownedVeh = Run(rt, (172, EncodeCreateTeam(101, (0, 100001, [300010])))).Skip(1).ToArray();
            Require(ParseOp(unownedVeh[^1].Body) == (172, DispatchData.OP_DISPATCH_TEAM_PARAM_ERROR), "unowned vehicle must return 22063");

            // Start 101 with 100001 -> busy on 201 -> 22057
            Run(rt, (172, EncodeCreateTeam(101, (0, 100001, [100003]))), (165, Wire.Vi(1, 101)));
            var busyCreate = Run(rt, (172, EncodeCreateTeam(201, (0, 100001, [])))).Skip(1).ToArray();
            Require(ParseOp(busyCreate[^1].Body) == (172, DispatchData.OP_DISPATCH_UNIT_RUNNING), "busy unit across running task must return 22057");

            // Claim before finish -> 22064
            var earlyClaim = Run(rt, (167, Wire.Cat(Wire.Vi(1, 1), Wire.Vi(2, 101)))).Skip(1).ToArray();
            Require(ParseOp(earlyClaim[^1].Body) == (167, DispatchData.OP_DISPATCH_NOT_FINISHED), "early claim must return 22064");
        }
        finally { Cleanup(dir); }
    }

    private static void StartAndCancelFlow()
    {
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
        var dir = CreateArea(SeededState(actorLevel: 24, premium: true));
        try
        {
            var rt = CreateRuntime(dir, clock);
            Run(rt, (172, EncodeCreateTeam(101, (0, 100001, [100003, 100004, 100005, 100006, 300008]))));

            var startFrames = Run(rt, (165, Wire.Vi(1, 101))).Skip(1).ToArray();
            Require(ParseOp(startFrames[^1].Body) == (165, 0), "start 101 must succeed");
            var started = DecodeMid164(startFrames.Single(f => f.Mid == 164).Body)[0];
            Require(started.Status == DispatchData.STATUS_RUNNING, "status must be Running");
            Require(started.EndTime - started.StartTime == 10800, $"expected 50% of 21600 = 10800s, got {started.EndTime - started.StartTime}");

            var cancelFrames = Run(rt, (166, Wire.Vi(1, 101))).Skip(1).ToArray();
            Require(ParseOp(cancelFrames[^1].Body) == (166, 0), "cancel 101 must succeed");
            var cancelled = DecodeMid164(cancelFrames.Single(f => f.Mid == 164).Body)[0];
            Require(cancelled.Status == DispatchData.STATUS_NONE && cancelled.StartTime == 0 && cancelled.EndTime == 0,
                "cancel must reset status and timestamps");
            Require(cancelled.Teams.Length == 1 && cancelled.Teams[0].Commander == 100001,
                "cancel must preserve configured team for quick restart");

            // Released units can now be assigned & started on task 201
            var start201 = Run(rt, (172, EncodeCreateTeam(201, (0, 100001, []))), (165, Wire.Vi(1, 201))).Skip(1).ToArray();
            Require(ParseOp(start201[^1].Body) == (165, 0), "released unit must be assignable to 201");
        }
        finally { Cleanup(dir); }
    }

    private static void DynamicAccelerateFlow()
    {
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
        var dir = CreateArea(SeededState(actorLevel: 24, premium: true, extraChars: [100021]));
        try
        {
            var rt = CreateRuntime(dir, clock);
            // Task 101: DispatchTime=21600, basePrice=150, 50% duration=10800s.
            // After running 7199s -> remaining=3601s -> Ceil(3601f / 21600f * 150) = Ceil(25.0069) = 26 Diamonds!
            Run(rt,
                (172, EncodeCreateTeam(101, (0, 100001, [100003, 100004, 100005, 100006, 300008]))),
                (165, Wire.Vi(1, 101)));

            clock.UtcNow = clock.UtcNow.AddSeconds(7199);
            var accelFrames = Run(rt, (173, Wire.Vi(1, 101))).Skip(1).ToArray();
            Require(ParseOp(accelFrames[^1].Body) == (173, 0), "accelerate must succeed");
            var info = DecodeMid164(accelFrames.Single(f => f.Mid == 164).Body)[0];
            Require(info.Status == DispatchData.STATUS_FINISH, "accelerate must finish task");
            Require(ItemCount(rt.State.Snapshot(), 2) == 5000 - 26,
                $"expected 5000 - 26 = 4974 Diamonds (using DispatchTime=21600 denominator), got {ItemCount(rt.State.Snapshot(), 2)}");

            // Not enough diamonds check on task 201 (need 120 at start with 20% off, set Diamonds=10)
            Run(rt, (172, EncodeCreateTeam(201, (0, 100021, []))), (165, Wire.Vi(1, 201)));
            rt.State.Mutate(d => d.Map("items")["2"] = new List<object?> { 10L, Consts.DEFAULT_ITEM_EXPIRY }, save: true);
            var failAccel = Run(rt, (173, Wire.Vi(1, 201))).Skip(1).ToArray();
            Require(ParseOp(failAccel[^1].Body) == (173, DispatchData.OP_DISPATCH_COST_NOT_ENOUGH), "low diamonds must return 22062");
        }
        finally { Cleanup(dir); }
    }

    private static void ClaimAndTasksFlow()
    {
        // 1) Test single claim with 100002 NOT owned (if bonus rolls) vs owned (converts to 101002).
        // Let's run both: first with 100002 NOT owned on a seed that rolls bonus=1; wait let's check both cert & unlock!
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
        var dir = CreateArea(SeededState(actorLevel: 38, premium: true, extraChars: [100002, 100021, 100022]));
        try
        {
            var rt = CreateRuntime(dir, clock);
            // Activate TaskService so daily 5010008 / weekly 5020008 / ach 5030101 track EV=20.
            rt.State.Mutate(d =>
            {
                TaskService.Activate(d, clock.UtcNow);
                TaskService.EnsureSynced(d, null, clock.UtcNow, clock.UnixSeconds, evaluate: true);
            }, save: true);

            // Start 101 and 201 concurrently with separate units
            Run(rt,
                (172, EncodeCreateTeam(101, (0, 100001, [100003]))),
                (165, Wire.Vi(1, 101)),
                (172, EncodeCreateTeam(201, (0, 100021, [100022]))),
                (165, Wire.Vi(1, 201)));

            // Complete both
            clock.UtcNow = clock.UtcNow.AddSeconds(21600);

            // Global Claim All (single_claim=false, region_id=0) claims both 101 and 201 at once!
            var claimAll = Run(rt, (167, Array.Empty<byte>())).Skip(1).ToArray();
            Require(ParseOp(claimAll[^1].Body) == (167, 0), "global claim-all must succeed");
            Require(claimAll.Any(f => f.Mid == 23), "claim must send mid=23 RewardItem before mid=10");
            Require(claimAll.Any(f => f.Mid == 12), "claim must send mid=12 inventory sync");
            Require(claimAll.Any(f => f.Mid == 16), "claim must send mid=16 task delta");

            var updated = DecodeMid164(claimAll.Single(f => f.Mid == 164).Body);
            Require(updated.Count == 2 && updated.All(u => u.Status == DispatchData.STATUS_NONE && u.Teams.Length == 1),
                "claim must reset status to None while preserving teams for quick restart");

            var snap = rt.State.Snapshot();
            Require(ItemCount(snap, 1) == 10000 + 25200 * 2, $"expected 60400 gold, got {ItemCount(snap, 1)}");
            Require(ItemCount(snap, 102011) == 6 && ItemCount(snap, 102021) == 6, "expected 6x 102011 and 6x 102021");
            Require(TaskState.Status(snap, 5010008) == TaskState.TS_DONE, "daily dispatch task 5010008 must become Done (3)");
            Require(snap.Map("taskCounts").Int("10008") == 2, $"expected daily dispatch count=2, got {snap.Map("taskCounts").Int("10008")}");

            // Quick restart 101 immediately works
            var restart = Run(rt, (165, Wire.Vi(1, 101))).Skip(1).ToArray();
            Require(ParseOp(restart[^1].Body) == (165, 0), "immediate restart after claim must succeed");
        }
        finally { Cleanup(dir); }

        // 2) Duplicate character -> certificate (101002) verification over multiple runs
        var clock2 = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
        var dir2 = CreateArea(SeededState(actorLevel: 24, premium: true, extraChars: [100002]));
        try
        {
            var rt2 = CreateRuntime(dir2, clock2, rngSeed: 1234567);
            Run(rt2, (172, EncodeCreateTeam(101, (0, 100001, []))));
            var gotCert = false;
            for (var i = 0; i < 20 && !gotCert; i++)
            {
                Run(rt2, (165, Wire.Vi(1, 101)));
                clock2.UtcNow = clock2.UtcNow.AddSeconds(21600);
                Run(rt2, (167, Wire.Cat(Wire.Vi(1, 1), Wire.Vi(2, 101))));
                gotCert = ItemCount(rt2.State.Snapshot(), 101002) > 0;
            }
            Require(gotCert, "bonus 100002 for already-owned char must convert into certificate 101002");
        }
        finally { Cleanup(dir2); }
    }

    private static void HeartbeatAndReloginFlow()
    {
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
        var dir = CreateArea(SeededState(actorLevel: 24, premium: true));
        try
        {
            var rt = CreateRuntime(dir, clock);
            Run(rt, (172, EncodeCreateTeam(101, (0, 100001, [100003, 100004, 100005, 100006, 300008]))), (165, Wire.Vi(1, 101)));

            // Before expiry: heartbeat returns only mid=4
            clock.UtcNow = clock.UtcNow.AddSeconds(10799);
            var hbEarly = Run(rt, (3, Wire.Vi(1, 1))).Skip(1).ToArray();
            Require(hbEarly.Length == 1 && hbEarly[0].Mid == 4, "heartbeat before expiry must not emit mid=164");

            // After expiry: heartbeat emits mid=4 and mid=164 with Status=Finish!
            clock.UtcNow = clock.UtcNow.AddSeconds(1);
            var hbDone = Run(rt, (3, Wire.Vi(1, 2))).Skip(1).ToArray();
            Require(hbDone.Any(f => f.Mid == 4) && hbDone.Any(f => f.Mid == 164), "heartbeat after expiry must push mid=164");
            var pushed = DecodeMid164(hbDone.Single(f => f.Mid == 164).Body)[0];
            Require(pushed.Status == DispatchData.STATUS_FINISH, "heartbeat must promote status to Finish");

            // Relogin on a fresh ServerRuntime with expired Running task also promotes in FramePatcher and emits real mid=164!
            var clock2 = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
            var dir2 = CreateArea(SeededState(actorLevel: 24, premium: true));
            try
            {
                var rt2 = CreateRuntime(dir2, clock2);
                Run(rt2, (172, EncodeCreateTeam(101, (0, 100001, []))), (165, Wire.Vi(1, 101)));
                clock2.UtcNow = clock2.UtcNow.AddSeconds(25000);
                var rt2Relogin = CreateRuntime(dir2, clock2);
                var loginFrames = Run(rt2Relogin, (37, Array.Empty<byte>())).Skip(1).ToArray();
                Require(loginFrames.Any(f => f.Mid == 164), "login must include mid=164");
                var login164 = loginFrames.First(f => f.Mid == 164);
                Require(login164.Body.Length > 0, "login FramePatcher must replace empty mid=164");
                var reloginInfo = DecodeMid164(login164.Body);
                Require(reloginInfo.Count == 1 && reloginInfo[0].Status == DispatchData.STATUS_FINISH,
                    "relogin FramePatcher must promote expired task to Finish");
            }
            finally { Cleanup(dir2); }
        }
        finally { Cleanup(dir); }
    }

    private static void OracleInvariance()
    {
        var defaults = PlayerState.Defaults();
        Require(!defaults.ContainsKey("dispatch"), "PlayerState.Defaults() must never include dispatch");

        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1795600000));
        var dir = CreateArea(defaults);
        try
        {
            // Login on save=1 oracle without dispatch key preserves exact empty replay mid=164
            var rtSave = CreateRuntime(dir, clock, save: true);
            var loginSave = Run(rtSave, (37, Array.Empty<byte>())).Skip(1).ToArray();
            Require(loginSave.Any(f => f.Mid == 164), "oracle login must emit replay mid=164");
            var m164Save = loginSave.First(f => f.Mid == 164);
            Require(m164Save.Body.Length == 0, "oracle login without dispatch key must preserve empty mid=164");

            // save=0 never activates dispatch
            var rtNoSave = CreateRuntime(dir, clock, save: false);
            var ack = Run(rtNoSave, (172, EncodeCreateTeam(101, (0, 100001, [])))).Skip(1).ToArray();
            Require(ParseOp(ack[^1].Body) == (172, 0), "save=0 create_team must ack ok");
            Require(!DispatchState.IsActive(rtNoSave.State.Snapshot()), "save=0 must not activate dispatch key");
        }
        finally { Cleanup(dir); }
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { }
    }

    private sealed class MutableClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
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
