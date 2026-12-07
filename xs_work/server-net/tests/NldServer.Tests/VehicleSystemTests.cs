using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 载具养成与涂装系统测试套件：
/// <list type="number">
/// <item>V1 静态配置完整性与扩展协议集合断言。</item>
/// <item>V2 科技树单点/多节点批量研发与信用点直购金车（<c>mid=68</c>）。</item>
/// <item>V3 涂装购买与多槽位装配（<c>mid=69/70</c>）及限时/异常校验。</item>
/// <item>V4 任务联动闭环（<c>EV=13/25</c>、<c>CK=15/18/19</c> 与 <c>mid=40</c> 领奖）。</item>
/// <item>V5 助战载具（<c>mid=198</c>）、名片（<c>mid=195/196 f12+f17</c>）与 PVP 防守（<c>mid=46/51</c>）联动。</item>
/// <item>V6 Legacy <c>mid=25</c> 校验、<c>--save 0</c> 与 Oracle 编码保护。</item>
/// </list>
/// </summary>
internal static class VehicleSystemTests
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
            ("V1 Vehicle config integrity & protocol registration", ConfigIntegrityAndRegistration),
            ("V2 Tech-tree single & batch research + credit buy (mid=68)", TechTreeResearchAndCreditBuy),
            ("V3 Paint purchase & multi-slot equip (mid=69/70)", PaintBuyAndMultiSlotEquip),
            ("V4 Vehicle task events EV=13/25 & CK=15/18/19 claim loop", VehicleTaskProgressionAndClaim),
            ("V5 Assist vehicle, PlayerCard f12+f17 & PVP sync", AssistCardAndPvpSync),
            ("V6 Legacy mid=25 validation, --save 0 & oracle encoding", LegacyUpgradeSaveZeroAndOracle)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap? state = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-veh-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? PlayerState.Defaults(), 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        File.Copy(Path.Combine(serverDir, "mails.json"), Path.Combine(dir, "mails.json"), true);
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
        "--rng-seed", "20261127",
        "--save", "1",
        "--tutorial-reward", "1",
        "--tutorial-team", "1",
        "--sweep-settle", "1",
        "--battle-mids", ""
    }.Concat(extra).ToArray());

    private static ServerRuntime CreateRuntime(Options options, IClock clock) =>
        new(options, clock, new Log(null, clock, TextWriter.Null));

    private static OrderedMap SeededVehicleState(int actorLevel = 30)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["8"] = (long)actorLevel;
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        state.Map("items")["2"] = new List<object?> { 10000L, Consts.DEFAULT_ITEM_EXPIRY };   // 钻石
        state.Map("items")["11"] = new List<object?> { 1000L, Consts.DEFAULT_ITEM_EXPIRY };   // 信用点
        state.Map("items")["12"] = new List<object?> { 100000L, Consts.DEFAULT_ITEM_EXPIRY }; // 载具经验
        state.Map("items")["23"] = new List<object?> { 1000L, Consts.DEFAULT_ITEM_EXPIRY };   // 涂装材料
        state.Map("items")["25"] = new List<object?> { 1000L, Consts.DEFAULT_ITEM_EXPIRY };   // 涂装材料
        PlayerState.AddVehicle(state, 300008L, out _);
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

    private static List<(int Mid, byte[] Body)> SendAfterLogin(ServerRuntime runtime, params (int Mid, byte[] Body)[] packets)
    {
        const ulong marker = 424242424UL;
        using var wire = new DuplexStream(EncodeClientSession(runtime.InitialSbox,
            [(6, [0x08, 0xec, 0x07]), (3, Wire.Vi(1, marker)), .. packets]));
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 121)").GetAwaiter().GetResult();
        var all = ReadFrames(wire.Output);
        var idx = all.FindIndex(f => f.Mid == 4 && Messages.ParsePairs(f.Body).GetValueOrDefault(1) == marker);
        Require(idx >= 0, "Missing ping marker mid=4 after login");
        return all.Skip(idx + 1).ToList();
    }

    private static List<(int Mid, byte[] Body)> LoginFrames(ServerRuntime runtime)
    {
        using var wire = new DuplexStream(EncodeClientSession(runtime.InitialSbox, (6, [0x08, 0xec, 0x07])));
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 122)").GetAwaiter().GetResult();
        return ReadFrames(wire.Output);
    }

    private static (ulong MsgId, ulong Result, ulong Param) ParseOp(byte[] body)
    {
        var p = Messages.ParsePairs(body);
        return (Messages.Number(p, 1), Messages.Number(p, 2), Messages.Number(p, 3));
    }

    private static byte[] BuildDevReq(long[] vehicles, long[] components, long firstNodeType = 0)
    {
        var parts = new List<byte[]>();
        if (vehicles.Length > 0) parts.Add(Wire.Ld(1, Wire.Pack(vehicles.Select(x => unchecked((ulong)x)))));
        if (components.Length > 0) parts.Add(Wire.Ld(2, Wire.Pack(components.Select(x => unchecked((ulong)x)))));
        if (firstNodeType != 0) parts.Add(Wire.Vi(3, unchecked((ulong)firstNodeType)));
        return Wire.Cat(parts);
    }

    private static byte[] BuildPaintReq(long vehicleId, long paintId) =>
        Wire.Cat(Wire.Vi(1, unchecked((ulong)vehicleId)), Wire.Vi(2, unchecked((ulong)paintId)));

    private static byte[] BuildUpgradeV1Req(long vehicleId, long[] types, long[] counts)
    {
        var parts = new List<byte[]>();
        if (vehicleId != 0) parts.Add(Wire.Vi(1, unchecked((ulong)vehicleId)));
        if (types.Length > 0) parts.Add(Wire.Ld(2, Wire.Pack(types.Select(x => unchecked((ulong)x)))));
        if (counts.Length > 0) parts.Add(Wire.Ld(3, Wire.Pack(counts.Select(x => unchecked((ulong)x)))));
        return Wire.Cat(parts);
    }

    private static List<PlayerState.VehicleInfoData> ParseMid13Vehicles(byte[] body)
    {
        var list = new List<PlayerState.VehicleInfoData>();
        foreach (var f in Wire.Walk(body))
            if (f.Number == 3 && f.Type == 2)
                list.Add(PlayerState.ParseVehicleInfo(f.Bytes));
        return list;
    }

    private static (Dictionary<long, long> Tasks, Dictionary<long, long> Counts) ParseMid16(byte[] body)
    {
        var tasks = new Dictionary<long, long>();
        var counts = new Dictionary<long, long>();
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 2 && f.Type == 2)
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
        return (tasks, counts);
    }

    private static (long Source, long SourceId, long[] Ids, long[] Counts) ParseMid23(byte[] body)
    {
        long src = 0, srcId = 0;
        var ids = new List<long>();
        var cnts = new List<long>();
        foreach (var f in Wire.Walk(body))
        {
            switch (f.Number)
            {
                case 1 when f.Type == 0: src = (long)f.NumberValue; break;
                case 2 when f.Type == 0: srcId = (long)f.NumberValue; break;
                case 3 when f.Type == 2: ids.AddRange(Wire.Unpack(f.Bytes).Select(x => (long)x)); break;
                case 4 when f.Type == 2: cnts.AddRange(Wire.Unpack(f.Bytes).Select(x => (long)x)); break;
            }
        }
        return (src, srcId, ids.ToArray(), cnts.ToArray());
    }

    private static void ConfigIntegrityAndRegistration()
    {
        Require(VehicleData.Vehicles.Count == 48, $"Expected 48 vehicles, got {VehicleData.Vehicles.Count}");
        Require(VehicleData.Components.Count == 278, $"Expected 278 components, got {VehicleData.Components.Count}");
        Require(VehicleData.Paints.Count == 93, $"Expected 93 paints, got {VehicleData.Paints.Count}");
        foreach (var v in VehicleData.Vehicles.Values)
        {
            Require(v.UnlockType is VehicleData.UNLOCK_EXP or VehicleData.UNLOCK_BUY, $"Unexpected unlockType on {v.Id}");
            Require(v.PrereqComponentId == 0 || VehicleData.Components.ContainsKey(v.PrereqComponentId), $"Missing prereq {v.PrereqComponentId} on {v.Id}");
        }
        foreach (var c in VehicleData.Components.Values)
            Require(c.PrereqComponentId == 0 || VehicleData.Components.ContainsKey(c.PrereqComponentId), $"Missing prereq {c.PrereqComponentId} on comp {c.ComponentId}");
        foreach (var p in VehicleData.Paints.Values)
            if (p.UnlockType != VehicleData.PAINT_UNLOCK_ACTIVITY)
                Require(p.PaintCost.Length > 0, $"Paint {p.PaintId} missing cost");

        Require(SessionHandler.ImplementedMids.Count == 18, "Oracle ImplementedMids must stay frozen at 18");
        foreach (var mid in new[] { 25, 68, 69, 70, 198 })
            Require(SessionHandler.ExtendedMids.Contains(mid), $"ExtendedMids missing mid={mid}");
    }

    private static void TechTreeResearchAndCreditBuy()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("v2", SeededVehicleState());
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1. 未解前置直接研发 300011 -> 500004
            var errPrereq = SendAfterLogin(rt, (68, BuildDevReq([300011], [], 1)));
            var opPrereq = ParseOp(errPrereq.Last(f => f.Mid == 10).Body);
            Require(opPrereq.MsgId == 68 && opPrereq.Result == Consts.OP_VEHICLE_DEV_CHECK_NOT_UNLOCK,
                $"Expected 500004 for locked prereq, got {opPrereq.Result}");

            // 2. 批量一键研发路径：[300056] + [3000000501] + [300011]，总计 480 + 40 + 3290 = 3810 的道具 12
            var batchFrames = SendAfterLogin(rt, (68, BuildDevReq([300056, 300011], [3000000501], 1)));
            var opBatch = ParseOp(batchFrames.Last(f => f.Mid == 10).Body);
            Require(opBatch is { MsgId: 68, Result: 0, Param: 1 }, $"Batch dev failed: {opBatch}");

            var push13 = batchFrames.FirstOrDefault(f => f.Mid == 13);
            Require(push13.Body is { Length: > 0 }, "Missing mid=13 push after VehicleDevelopment");
            var pushedVehs = ParseMid13Vehicles(push13.Body);
            Require(pushedVehs.Any(v => v.Id == 300056 && v.Components.SequenceEqual([3000000501L])),
                "mid=13 must carry 300056 with component 3000000501");
            Require(pushedVehs.Any(v => v.Id == 300011 && v.Components.Length == 0),
                "mid=13 must carry newly unlocked 300011");

            var push12 = batchFrames.FirstOrDefault(f => f.Mid == 12);
            Require(push12.Body is { Length: > 0 }, "Missing mid=12 after item deduction");
            var inv12 = Messages.ParseMid12(push12.Body).Map("items").List("12");
            Require(J.Int(inv12[0]) == 100000 - 3810, $"Expected item 12 = 96190, got {J.Int(inv12[0])}");

            // 3. 信用点直购金车 300031（UnlockType=2，消耗 item 11 * 280）
            var buyFrames = SendAfterLogin(rt, (68, BuildDevReq([300031], [], 1)));
            var opBuy = ParseOp(buyFrames.Last(f => f.Mid == 10).Body);
            Require(opBuy is { MsgId: 68, Result: 0 }, $"Credit buy 300031 failed: {opBuy}");
            var inv11 = Messages.ParseMid12(buyFrames.First(f => f.Mid == 12).Body).Map("items").List("11");
            Require(J.Int(inv11[0]) == 1000 - 280, $"Expected item 11 = 720, got {J.Int(inv11[0])}");

            // 4. 异常分支校验（空请求/重复拥有/未知载具/敌方载具/未知部件/信用点不足）
            var errEmpty = ParseOp(SendAfterLogin(rt, (68, BuildDevReq([], []))).Last(f => f.Mid == 10).Body);
            Require(errEmpty.Result == Consts.OP_VEHICLE_DEV_PARAM_ERROR, $"Empty dev expected 500003, got {errEmpty.Result}");
            var errDup = ParseOp(SendAfterLogin(rt, (68, BuildDevReq([300056], []))).Last(f => f.Mid == 10).Body);
            Require(errDup.Result == Consts.OP_VEHICLE_DEV_PARAM_ERROR, $"Dup vehicle expected 500003, got {errDup.Result}");
            var errUnknown = ParseOp(SendAfterLogin(rt, (68, BuildDevReq([400001], []))).Last(f => f.Mid == 10).Body);
            Require(errUnknown.Result == Consts.OP_VEHICLE_DEV_SCHEMA_NOT_EXIST, $"Enemy vehicle expected 500005, got {errUnknown.Result}");
            var errComp = ParseOp(SendAfterLogin(rt, (68, BuildDevReq([], [99999999]))).Last(f => f.Mid == 10).Body);
            Require(errComp.Result == Consts.OP_VEHICLE_DEV_COMPONENT_NOT_EXIST, $"Unknown comp expected 500006, got {errComp.Result}");
            var errPoor = ParseOp(SendAfterLogin(rt, (68, BuildDevReq([300038], []))).Last(f => f.Mid == 10).Body); // 需 1980 信用点，当前仅剩 720
            Require(errPoor.Result == Consts.OP_VEHICLE_DEV_ITEM_NOT_ENOUGH, $"Insufficient cost expected 520006, got {errPoor.Result}");

            // 5. 新开 Runtime 重登持久化检查
            var rt2 = CreateRuntime(BuildOptions(dir), clock);
            var relogin = LoginFrames(rt2);
            var login13 = ParseMid13Vehicles(relogin.First(f => f.Mid == 13).Body);
            Require(login13.Any(v => v.Id == 300056 && v.Components.SequenceEqual([3000000501L])), "Relogin missing 300056 component");
            Require(login13.Any(v => v.Id == 300011), "Relogin missing 300011");
            Require(login13.Any(v => v.Id == 300031), "Relogin missing 300031");
        }
        finally { Cleanup(dir); }
    }

    private static void PaintBuyAndMultiSlotEquip()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(8)));
        var state = SeededVehicleState();
        // 也解锁 300001 以便测试 UnlockType=4 限时活动涂装 1001
        PlayerState.AddVehicle(state, 300001L, out _);
        var dir = CreateArea("v3", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1. 未购买先装备 -> 500010
            var errNotOwned = ParseOp(SendAfterLogin(rt, (70, BuildPaintReq(300008, 2008))).Last(f => f.Mid == 10).Body);
            Require(errNotOwned.Result == Consts.OP_VEHICLE_PAINT_NOT_PAINT, $"Equip unowned expected 500010, got {errNotOwned.Result}");

            // 2. 限时活动涂装 (UnlockType=4) 不可购买 -> 500011
            var errAct = ParseOp(SendAfterLogin(rt, (69, BuildPaintReq(300001, 1001))).Last(f => f.Mid == 10).Body);
            Require(errAct.Result == Consts.OP_VEHICLE_PAINT_UNLOCK_TYPE_ERROR, $"Activity paint expected 500011, got {errAct.Result}");

            // 3. 未拥有载具 / 涂装与载具不匹配 / 未知涂装
            var errUnownedVeh = ParseOp(SendAfterLogin(rt, (69, BuildPaintReq(300009, 1009))).Last(f => f.Mid == 10).Body);
            Require(errUnownedVeh.Result == Consts.OP_VEHICLE_PAINT_VEHICLE_NOT_EXIST, $"Unowned vehicle expected 500009, got {errUnownedVeh.Result}");
            var errMismatch = ParseOp(SendAfterLogin(rt, (69, BuildPaintReq(300008, 1009))).Last(f => f.Mid == 10).Body);
            Require(errMismatch.Result == Consts.OP_VEHICLE_PAINT_PARAM_ERROR, $"Mismatched paint expected 500008, got {errMismatch.Result}");
            var errSchema = ParseOp(SendAfterLogin(rt, (69, BuildPaintReq(300008, 9999))).Last(f => f.Mid == 10).Body);
            Require(errSchema.Result == Consts.OP_VEHICLE_PAINT_SCHEMA_NOT_EXIST, $"Unknown paint expected 500007, got {errSchema.Result}");

            // 4. 依次购买 300008 的三槽涂装：2008(炮塔, item 67, 23*88)、3008(履带, item 91, 25*488)、1008(整体, item 43, 2*688)
            foreach (var (pid, itemId) in new[] { (2008L, 67L), (3008L, 91L), (1008L, 43L) })
            {
                var buy = SendAfterLogin(rt, (69, BuildPaintReq(300008, pid)));
                var op = ParseOp(buy.Last(f => f.Mid == 10).Body);
                Require(op is { MsgId: 69, Result: 0 }, $"Buy paint {pid} failed: {op}");
                var m23 = ParseMid23(buy.First(f => f.Mid == 23).Body);
                Require(m23.Source == Consts.SRC_VEHICLE_BUY_PAINT && m23.SourceId == pid && m23.Ids.SequenceEqual([itemId]) && m23.Counts.SequenceEqual([1L]),
                    $"Unexpected mid=23 for paint {pid}");
            }

            // 5. 重复购买 -> 500008；材料不足购买 -> 500012
            var errDup = ParseOp(SendAfterLogin(rt, (69, BuildPaintReq(300008, 2008))).Last(f => f.Mid == 10).Body);
            Require(errDup.Result == Consts.OP_VEHICLE_PAINT_PARAM_ERROR, $"Dup buy paint expected 500008, got {errDup.Result}");
            rt.State.Mutate(d =>
            {
                d.Map("items")["2"] = new List<object?> { 10L, Consts.DEFAULT_ITEM_EXPIRY };
                PlayerState.AddVehicle(d, 300004L, out _); // 涂装 1004 需 2*888
            }, save: true);
            var errPoor = ParseOp(SendAfterLogin(rt, (69, BuildPaintReq(300004, 1004))).Last(f => f.Mid == 10).Body);
            Require(errPoor.Result == Consts.OP_VEHICLE_PAINT_ITEM_NOT_ENOUGH, $"Poor buy paint expected 500012, got {errPoor.Result}");

            // 6. 依次装备 3 槽涂装，校验各槽位互不覆盖及重登保留
            SendAfterLogin(rt, (70, BuildPaintReq(300008, 2008)));
            SendAfterLogin(rt, (70, BuildPaintReq(300008, 3008)));
            var setLast = SendAfterLogin(rt, (70, BuildPaintReq(300008, 1008)));
            var opSet = ParseOp(setLast.Last(f => f.Mid == 10).Body);
            Require(opSet is { MsgId: 70, Result: 0 }, "Final set_paint failed");
            var vSet = ParseMid13Vehicles(setLast.First(f => f.Mid == 13).Body).Single(v => v.Id == 300008);
            Require(vSet.PaintSet.SequenceEqual([0L, 2008L, 3008L, 1008L]),
                $"Expected paint_set [0,2008,3008,1008], got [{string.Join(",", vSet.PaintSet)}]");

            var rt2 = CreateRuntime(BuildOptions(dir), clock);
            var reloginVeh = ParseMid13Vehicles(LoginFrames(rt2).First(f => f.Mid == 13).Body).Single(v => v.Id == 300008);
            Require(reloginVeh.PaintSet.SequenceEqual([0L, 2008L, 3008L, 1008L]), "Relogin paint_set mismatch");
        }
        finally { Cleanup(dir); }
    }

    private static void VehicleTaskProgressionAndClaim()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(8)));
        var state = SeededVehicleState();
        var dir = CreateArea("v4", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);
            // 显式激活任务与七日活动，与真实玩家流程一致（发 mid=146 解锁掩码 + mid=181 激活战令）
            SendAfterLogin(rt, (146, Wire.Vi(1, 255)), (181, []));

            // 研发 300056（等级1）+ 3000000501（前置部件）+ 300011（等级2）+ 300031（等级3直购）+ 300008 全部 5 个部件（满部件）
            var comps = new[] { 3000000501L, 3000080101L, 3000080201L, 3000080301L, 3000080401L, 3000080501L };
            var devFrames = SendAfterLogin(rt, (68, BuildDevReq([300056, 300011, 300031], comps, 1)));
            var opDev = ParseOp(devFrames.Last(f => f.Mid == 10).Body);
            Require(opDev is { MsgId: 68, Result: 0 }, $"Task loop dev failed: {opDev}");

            var m16Frame = devFrames.FirstOrDefault(f => f.Mid == 16);
            Require(m16Frame.Body is { Length: > 0 }, "Expected mid=16 task delta after VehicleDevelopment");
            var (tasks, counts) = ParseMid16(m16Frame.Body);

            Require(counts.GetValueOrDefault(30401) == 3, $"Expected CountID 30401=3 (EV=13), got {counts.GetValueOrDefault(30401)}");
            Require(counts.GetValueOrDefault(42233) == 3, $"Expected CountID 42233=3 (EV=13), got {counts.GetValueOrDefault(42233)}");
            Require(counts.GetValueOrDefault(402303) == 3, $"Expected CountID 402303=3 (EV=13), got {counts.GetValueOrDefault(402303)}");
            Require(counts.GetValueOrDefault(30402) == 6, $"Expected CountID 30402=6 (EV=25), got {counts.GetValueOrDefault(30402)}");
            Require(counts.GetValueOrDefault(402304) == 6, $"Expected CountID 402304=6 (EV=25), got {counts.GetValueOrDefault(402304)}");
            Require(TaskState.Status(rt.State.Snapshot(), 5034009) == 3,
                $"Expected task 5034009 (CK=18 lv1) claimable(3), got {TaskState.Status(rt.State.Snapshot(), 5034009)}");
            Require(tasks.GetValueOrDefault(5034019) == 3, $"Expected task 5034019 (CK=19 full component) claimable(3), got {tasks.GetValueOrDefault(5034019)}");

            // 沿 PreTaskID 链依次领取 CK=18 载具等级成就：5034009(lv1) -> 5034010(lv2) -> 5034011(lv3)
            var c9 = SendAfterLogin(rt, (40, Wire.Vi(1, 5034009)));
            Require(ParseOp(c9.Last(f => f.Mid == 10).Body).Result == 0, "Claim 5034009 failed");
            Require(TaskState.Status(rt.State.Snapshot(), 5034010) == 3, "5034010 (CK=18 lv2) should now be claimable(3)");
            var c10 = SendAfterLogin(rt, (40, Wire.Vi(1, 5034010)));
            Require(ParseOp(c10.Last(f => f.Mid == 10).Body).Result == 0, "Claim 5034010 failed");
            Require(TaskState.Status(rt.State.Snapshot(), 5034011) == 3, "5034011 (CK=18 lv3) should now be claimable(3)");

            // 领取满部件载具成就 5034019
            var claimFrames = SendAfterLogin(rt, (40, Wire.Vi(1, 5034019)));
            var opClaim = ParseOp(claimFrames.Last(f => f.Mid == 10).Body);
            Require(opClaim is { MsgId: 40, Result: 0 }, $"Claim 5034019 failed: {opClaim}");
            Require(claimFrames.Any(f => f.Mid == 23), "Missing reward popup mid=23 after claiming 5034019");
            Require(TaskState.Status(rt.State.Snapshot(), 5034019) == 2,
                $"Expected task 5034019 claimed(2) after mid=40, got {TaskState.Status(rt.State.Snapshot(), 5034019)}");
        }
        finally { Cleanup(dir); }
    }

    private static void AssistCardAndPvpSync()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("v5", SeededVehicleState());
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 为 300008 研发 2 个部件并购买+装备 2 个槽位涂装，同时新增 1 辆载具 300056（总计 2 辆）
            SendAfterLogin(rt,
                (68, BuildDevReq([300056], [3000080101L, 3000080201L], 1)),
                (69, BuildPaintReq(300008, 2008)),
                (69, BuildPaintReq(300008, 1008)),
                (70, BuildPaintReq(300008, 2008)),
                (70, BuildPaintReq(300008, 1008)),
                (198, Wire.Vi(1, 300008)));

            // 查询个人名片 mid=195 -> 核验 mid=196 f12 assist_vehicle 与 f17 collected_vehicle_count
            var cardFrames = SendAfterLogin(rt, (195, Wire.Vi(1, 17179171)));
            var cardBody = cardFrames.First(f => f.Mid == 196).Body;
            byte[]? assistBytes = null;
            ulong collectedVehicles = 0;
            foreach (var f in Wire.Walk(cardBody))
            {
                if (f.Number == 12 && f.Type == 2) assistBytes = f.Bytes;
                else if (f.Number == 17 && f.Type == 0) collectedVehicles = f.NumberValue;
            }
            Require(collectedVehicles == 2, $"Expected collected_vehicle_count(f17)=2, got {collectedVehicles}");
            Require(assistBytes is { Length: > 0 }, "Missing assist_vehicle(f12) on mid=196");
            var assistInfo = PlayerState.ParseVehicleInfo(assistBytes!);
            Require(assistInfo.Id == 300008, $"Expected assist id=300008, got {assistInfo.Id}");
            Require(assistInfo.Components.SequenceEqual([3000080101L, 3000080201L]), "Assist vehicle missing updated components");
            Require(assistInfo.PaintSet.SequenceEqual([0L, 2008L, 0L, 1008L]), "Assist vehicle missing updated paints");

            // 设置 PVP 防守编队（mid=46）带着 300008 -> mid=51 同步下发带部件+涂装的 MSG_VehicleInfo
            var teamData = Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Wire.Pack([100001UL, 300008UL])), Wire.Ld(3, Wire.Pack([1UL, 2UL])));
            var req46 = Wire.Cat(Wire.Vi(1, 100001), Wire.Ld(2, Wire.Pack([300008UL])), Wire.Ld(3, Wire.Pack([911UL])), Wire.Ld(4, teamData));
            var pvpFrames = SendAfterLogin(rt, (46, req46));
            var op46 = ParseOp(pvpFrames.Last(f => f.Mid == 10).Body);
            Require(op46 is { MsgId: 46, Result: 0 }, $"SetDefenceTeamForPvp failed: {op46}");
            var m51 = pvpFrames.First(f => f.Mid == 51).Body;
            byte[]? defVehRaw = null;
            foreach (var f in Wire.Walk(m51))
            {
                if (f.Number == 1 && f.Type == 2)
                {
                    foreach (var sub in Wire.Walk(f.Bytes))
                        if (sub.Number == 2 && sub.Type == 2) defVehRaw = sub.Bytes;
                }
            }
            Require(defVehRaw is { Length: > 0 }, "Missing f2 vehicle in mid=51 MSG_PvpDefenceData");
            var pvpVeh = PlayerState.ParseVehicleInfo(defVehRaw!);
            Require(pvpVeh.Id == 300008 && pvpVeh.Components.SequenceEqual([3000080101L, 3000080201L]) &&
                    pvpVeh.PaintSet.SequenceEqual([0L, 2008L, 0L, 1008L]),
                "PVP defence vehicle missing components/paints");
        }
        finally { Cleanup(dir); }
    }

    private static void LegacyUpgradeSaveZeroAndOracle()
    {
        // 1. 300008 默认编码必须保持与历史 oracle 完全一致（300008 = 0x493E8 -> varint e8 a7 12）
        var raw300008 = Convert.ToHexString(PlayerState.BuildVehicleInfo(300008)).ToLowerInvariant();
        Require(raw300008 == "08e8a7121a0400000000", $"BuildVehicleInfo(300008) oracle mismatch: {raw300008}");

        var clock = new FixedClock(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("v6", SeededVehicleState());
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 2. Legacy mid=25 精确校验
            var r1 = ParseOp(SendAfterLogin(rt, (25, BuildUpgradeV1Req(300099, [1], [1]))).Last(f => f.Mid == 10).Body);
            Require(r1.Result == Consts.OP_VEHICLE_NOT_EXIST, $"mid=25 unowned expected 20008, got {r1.Result}");
            var r2 = ParseOp(SendAfterLogin(rt, (25, BuildUpgradeV1Req(300008, [], []))).Last(f => f.Mid == 10).Body);
            Require(r2.Result == Consts.OP_VEHICLE_UPGRADE_PARAM_ERROR, $"mid=25 empty expected 20013, got {r2.Result}");
            var r3 = ParseOp(SendAfterLogin(rt, (25, BuildUpgradeV1Req(300008, [0], [1]))).Last(f => f.Mid == 10).Body);
            Require(r3.Result == Consts.OP_VEHICLE_UPGRADE_TYPE_ERROR, $"mid=25 bad type expected 20009, got {r3.Result}");
            var r4 = ParseOp(SendAfterLogin(rt, (25, BuildUpgradeV1Req(300008, [1], [1]))).Last(f => f.Mid == 10).Body);
            Require(r4.Result == Consts.OP_VEHICLE_UPGRADE_CFG_ERROR, $"mid=25 valid arrays expected 20010, got {r4.Result}");

            // 3. --save 0 模式只回 OpResult(mid, 0) 不改存档
            var beforeBytes = File.ReadAllBytes(Path.Combine(dir, "savestate.json"));
            var rtNoSave = CreateRuntime(BuildOptions(dir, "--save", "0"), clock);
            var noSaveFrames = SendAfterLogin(rtNoSave,
                (25, BuildUpgradeV1Req(300008, [1], [1])),
                (68, BuildDevReq([300056], [], 1)),
                (69, BuildPaintReq(300008, 2008)),
                (70, BuildPaintReq(300008, 2008)));
            var ops = noSaveFrames.Where(f => f.Mid == 10).Select(f => ParseOp(f.Body)).ToArray();
            Require(ops.Length == 4 && ops.All(o => o.Result == 0), "Expected all four mid=10 ack=0 in --save 0");
            Require(File.ReadAllBytes(Path.Combine(dir, "savestate.json")).AsSpan().SequenceEqual(beforeBytes),
                "--save 0 modified savestate.json");
        }
        finally { Cleanup(dir); }
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; } = now;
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
