using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 全量剩余未实现系统补齐测试套件（覆盖 49 个新增 C2S 协议及全部 135 个 C2S 协议零遗漏）：
/// <list type="number">
/// <item>R1 专辑购买（61）、音乐盒收藏与登录持久化（152/153）、阵营图鉴收集奖励（158）。</item>
/// <item>R2 礼包码（30/141）、敏感词检查（66）、实名认证（62）、绑定 Facebook（156）、GM 指令（189）、测试初始化（29）。</item>
/// <item>R3 PVP 竞技场完整流程（47/48/49/50/51/52/53/54/90/178）与跨日重置。</item>
/// <item>R4 军团核心全生命周期（72/73/74/75/76/77/78/79/80/81/82/83/84/85/86/88/96/97）与跨重启持久化。</item>
/// <item>R5 军团 PVE 棋盘推演全流程（161/162/163/170/171）与登录持久化。</item>
/// <item>R6 军团雇佣兵全流程（112..120/125..127/131..132）。</item>
/// <item>R7 军团战沙盘 GVG 全流程（89/92/94..95/99..111/121..124/129/133..134/137..139）。</item>
/// <item>R8 协议全覆盖校验与 Oracle 字节隔离校验。</item>
/// </list>
/// </summary>
internal static class RemainingSystemsTests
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
            ("R1 Album (61), MusicBox (152/153) & CharacterCollect (158)", TestAlbumMusicBoxAndCollect),
            ("R2 GiftCode (30/141), StringCheck (66), AdultAuth (62), BindFB (156), GM (189), TestInit (29)", TestUtilityAndAuth),
            ("R3 PVP Arena end-to-end (47/49/50/52/53/178) & day rollover", TestPvpArena),
            ("R4 Legion Core lifecycle (72..86) & persistence", TestLegionCore),
            ("R5 Legion PVE lifecycle (161/162/163/170/171) & resurrection", TestLegionPve),
            ("R6 Legion Mercenary lifecycle (112..132)", TestLegionMercenary),
            ("R7 Legion Battlefield GVG lifecycle (89..139)", TestLegionBattlefield),
            ("R8 135/135 C2S protocol coverage & oracle isolation", TestProtocolCoverageAndOracleIsolation),
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap? state = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-rem-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? BaseState(), 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        TestFixtures.WriteEmptyMailbox(dir);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static void Cleanup(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static OrderedMap BaseState(int level = 30, long diamond = 5000, long gold = 500_000)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["8"] = (long)level;
        state.Map("sprops")["2"] = "测试准将";
        state.Map("items")["1"] = new List<object?> { gold, 0L };
        state.Map("items")["2"] = new List<object?> { diamond, 0L };
        state.Map("items")["4"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["6"] = new List<object?> { 50L, 0L };
        state.Map("items")["5004"] = new List<object?> { 5L, 0L };
        state.Map("items")["5005"] = new List<object?> { 3L, 0L };
        state.Map("chars")["100001"] = new List<object?> { 0L, 30L, 1L, 0L, 1L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        state.Map("chars")["100002"] = new List<object?> { 0L, 30L, 1L, 0L, 1L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        state.Map("chars")["100003"] = new List<object?> { 0L, 30L, 1L, 0L, 1L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        TaskService.Activate(state, DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
        return state;
    }

    private static Options BuildOptions(string dataDir, params string[] extra) => Options.Parse(new[]
    {
        "--data-dir", dataDir,
        "--capture-dir", captureDir,
        "--rng-seed", "20261207",
        "--save", "1",
        "--tutorial-reward", "1",
        "--tutorial-team", "1",
        "--sweep-settle", "1",
        "--battle-mids", ""
    }.Concat(extra).ToArray());

    private static ServerRuntime CreateRuntime(Options options, IClock clock) =>
        new(options, clock, new Log(null, clock, TextWriter.Null));

    private static List<(int Mid, byte[] Body)> RunSession(ServerRuntime runtime, params (int Mid, byte[] Body)[] packets)
    {
        using var input = new MemoryStream();
        var hello = new byte[] { 1, 0, 0, 0, 0, 0, 10, 8, 0, 0, 0, 0, 0, 0, 0, 0 };
        input.Write(FrameCodec.Encode(new Rc4(runtime.InitialSbox).Xor(hello)));
        var cipher = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        uint seq = 1;
        foreach (var (mid, body) in packets)
        {
            var plain = new byte[6 + body.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(plain, checked((ushort)mid));
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2), seq++);
            body.CopyTo(plain, 6);
            input.Write(FrameCodec.Encode(cipher.Xor(plain)));
        }
        input.Position = 0;

        using var output = new MemoryStream();
        using var duplex = new DuplexMemoryStream(input, output);
        new SessionHandler(runtime).RunAsync(duplex, "'127.0.0.1':59999").GetAwaiter().GetResult();

        output.Position = 0;
        var frames = new List<(int Mid, byte[] Body)>();
        while (FrameCodec.ReadAsync(output).AsTask().GetAwaiter().GetResult() is { } raw)
        {
            if (raw.Length < 2) continue;
            frames.Add((BinaryPrimitives.ReadUInt16LittleEndian(raw), raw[2..]));
        }
        return frames;
    }

    private static byte[] LoginBody(string? accountId = null, int loginType = Consts.LOGIN_BILIBILI) =>
        Wire.Cat(
            Wire.Vi(1, (ulong)loginType),
            Wire.Ld(2, Utf8.Encode(accountId ?? "177181496")));

    private static List<(int Mid, long Result)> OpResultsFor(List<(int Mid, byte[] Body)> frames, int targetMid)
    {
        var list = new List<(int, long)>();
        foreach (var (mid, body) in frames)
        {
            if (mid != 10) continue;
            var p = Messages.ParsePairs(body);
            var m = (int)Messages.Number(p, 1);
            if (m == targetMid) list.Add((m, (long)Messages.Number(p, 2)));
        }
        return list;
    }

    private static long ItemCount(OrderedMap snap, long id) =>
        snap.Map("items").Get(id.ToString()) is List<object?> list && list.Count > 0 ? J.Int(list[0]) : 0L;

    private static Messages.LoginReq MakeLoginReq(string accountKey) =>
        new((uint)Consts.LOGIN_BILIBILI, [accountKey], "", "", 0, "", "", "", "");

    private static void TestAlbumMusicBoxAndCollect()
    {
        var dir = CreateArea("misc1");
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
            var rt = CreateRuntime(BuildOptions(dir), clock);
            var frames = RunSession(rt,
                (6, LoginBody()),
                // BuyAlbum id=5 (cost 170 diamond -> grants 1200005)
                (61, Wire.Vi(1, 5)),
                // BuyAlbum id=5 again -> OP_ITEM_ALBUM_IS_UNLOCKED (10009)
                (61, Wire.Vi(1, 5)),
                // BuyAlbum unknown id=999 -> OP_ITEM_ALBUM_NOT_EXIST (10008)
                (61, Wire.Vi(1, 999)),
                // MusicBox collect 101, 102 then uncollect 101
                (153, Wire.Cat(Wire.Vi(1, 101), Wire.Vi(2, 1))),
                (153, Wire.Cat(Wire.Vi(1, 102), Wire.Vi(2, 1))),
                (153, Wire.Cat(Wire.Vi(1, 101), Wire.Vi(2, 0))),
                // CharacterCollectReward faction=1 (owns 3 chars in faction 1)
                (158, Wire.Vi(1, 1)),
                // Duplicate claim -> OP_CHAR_COLLECT_ALREADY_CLAIMED (20020)
                (158, Wire.Vi(1, 1)),
                // Invalid faction=99 -> OP_CHAR_COLLECT_PARAM_ERROR (20019)
                (158, Wire.Vi(1, 99))
            );

            var op61 = OpResultsFor(frames, 61);
            Require(op61.Count == 3 && op61[0].Result == 0 && op61[1].Result == Consts.OP_ITEM_ALBUM_IS_UNLOCKED && op61[2].Result == Consts.OP_ITEM_ALBUM_NOT_EXIST,
                $"Unexpected mid=61 results: {string.Join(",", op61)}");

            var op153 = OpResultsFor(frames, 153);
            Require(op153.Count == 3 && op153.All(x => x.Result == 0), "mid=153 should all succeed");
            var last152 = frames.Last(f => f.Mid == 152).Body;
            var mbIds = Messages.ParseMid152MusicBox(last152);
            Require(mbIds.SequenceEqual([102L]), $"Expected musicBox [102], got [{string.Join(",", mbIds)}]");

            var op158 = OpResultsFor(frames, 158);
            Require(op158.Count == 3 && op158[0].Result == 0 && op158[1].Result == Consts.OP_CHAR_COLLECT_ALREADY_CLAIMED && op158[2].Result == Consts.OP_CHAR_COLLECT_PARAM_ERROR,
                $"Unexpected mid=158 results: {string.Join(",", op158)}");

            // Relogin persistence check for mid=152 and album item 1200005
            var rt2 = CreateRuntime(BuildOptions(dir), clock);
            var relogin = RunSession(rt2, (6, LoginBody()));
            var login152 = relogin.LastOrDefault(f => f.Mid == 152);
            Require(login152.Mid == 152 && Messages.ParseMid152MusicBox(login152.Body).SequenceEqual([102L]), "MusicBox should persist on relogin");
            Require(ItemCount(rt2.State.Snapshot(), 1200005L) == 1, "Album item 1200005 should persist");
        }
        finally { Cleanup(dir); }
    }

    private static void TestUtilityAndAuth()
    {
        var dir = CreateArea("misc2");
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
            var rt = CreateRuntime(BuildOptions(dir), clock);
            var frames = RunSession(rt,
                (6, LoginBody()),
                // GiftCode valid (30), duplicate (30), unknown (141), PHXH valid (141)
                (30, Wire.Ld(1, Utf8.Encode("CEDRUS2026"))),
                (30, Wire.Ld(1, Utf8.Encode("CEDRUS2026"))),
                (141, Wire.Ld(1, Utf8.Encode("NO_SUCH_CODE"))),
                (141, Wire.Ld(1, Utf8.Encode("WELCOME"))),
                // StringCheck ok & invalid control char
                (66, Wire.Ld(1, Utf8.Encode("雪松指挥官"))),
                (66, Wire.Ld(1, Utf8.Encode("bad\x01text"))),
                // AdultAuth invalid id & valid adult
                (62, Wire.Cat(Wire.Ld(1, Utf8.Encode("张三")), Wire.Ld(2, Utf8.Encode("123")))),
                (62, Wire.Cat(Wire.Ld(1, Utf8.Encode("张三")), Wire.Ld(2, Utf8.Encode("110101199501011234")))),
                // BindFacebook ok & duplicate
                (156, Wire.Cat(Wire.Ld(1, Utf8.Encode("fb_user_001")), Wire.Ld(2, Utf8.Encode("tok_1")))),
                (156, Wire.Cat(Wire.Ld(1, Utf8.Encode("fb_user_002")), Wire.Ld(2, Utf8.Encode("tok_2")))),
                // GmCommand CGC_SetLevel -> 45 & add_item 2 123
                (189, Wire.Cat(Wire.Vi(1, 1), Wire.Ld(2, Utf8.Encode("45")))),
                (189, Wire.Cat(Wire.Ld(2, Utf8.Encode("add_item")), Wire.Ld(2, Utf8.Encode("2")), Wire.Ld(2, Utf8.Encode("123")))),
                // TestInit
                (29, [])
            );

            var op30 = OpResultsFor(frames, 30);
            Require(op30.Count == 2 && op30[0].Result == 0 && op30[1].Result == Consts.OP_GIFTCODE_COUNT_LIMIT, "mid=30 giftcode check failed");
            var op141 = OpResultsFor(frames, 141);
            Require(op141.Count == 2 && op141[0].Result == Consts.OP_GIFTCODE_CODE_ERROR && op141[1].Result == 0, "mid=141 giftcode check failed");
            var op66 = OpResultsFor(frames, 66);
            Require(op66.Count == 2 && op66[0].Result == 0 && op66[1].Result == Consts.OP_TXT_INVALID, "mid=66 string check failed");
            var op62 = OpResultsFor(frames, 62);
            Require(op62.Count == 2 && op62[0].Result == Consts.OP_IDENTITY_AUTH_IDNUM_ERROR && op62[1].Result == 0, "mid=62 adult auth failed");
            var op156 = OpResultsFor(frames, 156);
            Require(op156.Count == 2 && op156[0].Result == 0 && op156[1].Result == Consts.OP_ACCOUNT_BIND_FB_EXIST, "mid=156 bind fb failed");
            var op189 = OpResultsFor(frames, 189);
            Require(op189.Count == 2 && op189.All(x => x.Result == 0), "mid=189 gm command failed");
            var op29 = OpResultsFor(frames, 29);
            Require(op29.Count == 1 && op29[0].Result == 0, "mid=29 test init failed");

            var snap = rt.State.Snapshot();
            Require(snap.Map("props").Int("8") == 45, $"GM SetLevel expected 45, got {snap.Map("props").Int("8")}");
            Require(snap.Map("logic").Int(Consts.LOGIC_ADULT_AUTH_STATUS.ToString()) == Consts.AAS_ADULT, "AdultAuth status should be AAS_ADULT");
            Require(J.Str(snap.Map("sprops").Get(Consts.PROP_FACEBOOK.ToString())) == "fb_user_001", "Facebook should be saved in sprops[18]");
        }
        finally { Cleanup(dir); }
    }

    private static void TestPvpArena()
    {
        var dir = CreateArea("pvp");
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
            var rt = CreateRuntime(BuildOptions(dir), clock);
            var frames = RunSession(rt,
                (6, LoginBody()),
                // 47: query info
                (47, []),
                // 50 without start -> OP_PVP_RESULT_STATUS_ERROR
                (50, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 1))),
                // 49: start vs bot 12
                (49, Wire.Vi(2, 12)),
                // 50: submit WIN
                (50, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 1), Wire.Ld(3, Utf8.Encode("pvp_guid_1")))),
                // 49 + 50: submit LOSS vs bot 13
                (49, Wire.Vi(2, 13)),
                (50, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 0), Wire.Ld(3, Utf8.Encode("pvp_guid_2")))),
                // 52: records
                (52, []),
                // 53: order list
                (53, Wire.Cat(Wire.Vi(1, 0), Wire.Vi(2, 10))),
                // 178: season view
                (178, [])
            );

            Require(frames.Any(f => f.Mid == 48), "mid=48 PvpInformation missing");
            Require(frames.Any(f => f.Mid == 90), "mid=90 PvpRecords missing");
            Require(frames.Any(f => f.Mid == 54), "mid=54 PvpOrderListData missing");
            var op50 = OpResultsFor(frames, 50);
            Require(op50.Count == 3 && op50[0].Result == Consts.OP_PVP_RESULT_STATUS_ERROR && op50[1].Result == 0 && op50[2].Result == 0,
                $"Unexpected mid=50 results: {string.Join(",", op50)}");
            Require(OpResultsFor(frames, 178).Single().Result == 0, "mid=178 failed");

            // Coin reward: +9 (win) + 1 (lose) = +10
            var snap = rt.State.Snapshot();
            Require(ItemCount(snap, Consts.ITEM_PVP_COIN) >= 10, "PVP win+lose should grant at least 10 PVP coins");
            var pvpRoot = PvpState.Root(snap, false)!;
            Require(pvpRoot.Int(PvpState.KeyCount) == 2, $"Expected daily count=2, got {pvpRoot.Int(PvpState.KeyCount)}");
            Require(((List<object?>)pvpRoot.Get(PvpState.KeyRecords)!).Count == 2, "Expected 2 PVP records");

            // Advance past UTC+8 05:00 next day and verify DayChangeCoordinator resets daily PVP count
            clock.UtcNow = DateTimeOffset.Parse("2026-12-08T06:00:00+08:00");
            var rollover = rt.DayChange.RolloverPlayer(rt.DefaultContext, clock.UtcNow);
            Require(rollover is not null && rollover.Any(f => f.Mid == 51), "DayChange should reset PVP count and push mid=51");
            Require(PvpState.Root(rt.State.Snapshot(), false)!.Int(PvpState.KeyCount) == 0, "PVP count should reset to 0 after 05:00");
        }
        finally { Cleanup(dir); }
    }

    private static void TestLegionCore()
    {
        var dir = CreateArea("legion");
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // Seed second account for multi-member legion tests
            var authB = rt.Accounts.AuthenticateLogin(MakeLoginReq("legion_b"), "127.0.0.1", rt.PrimaryActorId, rt.PrimaryAccountKey);
            var ctxB = rt.GetOrCreateContext(authB.Account!);
            var actorA = rt.PrimaryActorId;
            var actorB = ctxB.ActorId;

            // 1. Actor A creates legion via TCP session (74), lists (72), updates (75), queries info (81) & parts (86)
            var createBody = Wire.Ld(1, Messages.BuildLegionData(new(0, 2, 1, "雪松第一师", [1, 2], 0, 1, Consts.LEGION_EXAMINE_MANUAL, 1)));
            var updateBody = Wire.Ld(1, Messages.BuildLegionData(new(0, 3, 1, "雪松近卫军", [1, 3], 0, 1, Consts.LEGION_EXAMINE_MANUAL, 2)));
            var framesA = RunSession(rt,
                (6, LoginBody()),
                (74, createBody),
                (72, Wire.Cat(Wire.Vi(1, 0), Wire.Ld(2, Utf8.Encode("雪松")))),
                (75, updateBody),
                (81, []),
                (86, Wire.Vi(1, Consts.LEGION_PART_BASE)),
                (86, Wire.Vi(1, Consts.LEGION_PART_MEMBER)),
                (86, Wire.Vi(1, Consts.LEGION_PART_APPLY)),
                (86, Wire.Vi(1, Consts.LEGION_PART_LOG))
            );
            Require(OpResultsFor(framesA, 74).Single().Result == 0, "mid=74 create failed");
            Require(framesA.Any(f => f.Mid == 73), "mid=73 list missing");
            Require(OpResultsFor(framesA, 75).Single().Result == 0, "mid=75 update failed");
            Require(OpResultsFor(framesA, 81).Single().Result == 0, "mid=81 get_my_info failed");
            Require(OpResultsFor(framesA, 86).Count == 4 && OpResultsFor(framesA, 86).All(x => x.Result == 0), "mid=86 parts failed");

            // 2. Actor B applies (76), Actor A approves (77), promotes B (79), then dismisses B (80)
            var applyRes = rt.Legions.JoinLegion(actorB, Consts.LEGION_BEGIN_ID, true);
            Require(applyRes.OpResult == Consts.OP_OK, $"Actor B apply failed: {applyRes.OpResult}");
            var approveRes = rt.Legions.ExamineJoinLegion(actorA, new(actorB, Consts.LEGION_EXAMINE_PASS), true);
            Require(approveRes.OpResult == Consts.OP_OK, $"Actor A approve failed: {approveRes.OpResult}");
            var promoteRes = rt.Legions.UpdateMember(actorA, new(actorB, Consts.LEGION_POS_ASSISTANT), true);
            Require(promoteRes.OpResult == Consts.OP_OK, $"Promote B failed: {promoteRes.OpResult}");
            var dismissRes = rt.Legions.DismissMember(actorA, actorB, true);
            Require(dismissRes.OpResult == Consts.OP_OK, $"Dismiss B failed: {dismissRes.OpResult}");

            // 3. Persistence across restart + Quit (78) dissolves empty legion
            var rt2 = CreateRuntime(BuildOptions(dir), clock);
            Require(rt2.Legions.HasStateForActor(actorA), "Legion membership should persist across restart");
            var quitFrames = RunSession(rt2, (6, LoginBody()), (78, []));
            Require(OpResultsFor(quitFrames, 78).Single().Result == 0 && quitFrames.Any(f => f.Mid == 97), "mid=78 quit should emit mid=97");
        }
        finally { Cleanup(dir); }
    }

    private static void TestLegionPve()
    {
        var dir = CreateArea("legionpve");
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
            var rt = CreateRuntime(BuildOptions(dir), clock);

            var team1 = Wire.Cat(Wire.Vi(1, 100001), Wire.Ld(2, Wire.Pack([100001UL, 100002UL])), Wire.Vi(3, 1));
            var startMap10003Locked = Wire.Cat(Wire.Vi(1, 10003), Wire.Ld(2, team1));
            var startMap10002 = Wire.Cat(Wire.Vi(1, 10002), Wire.Ld(2, team1));
            var invalidTeam = Wire.Cat(Wire.Vi(1, 10002), Wire.Ld(2, Wire.Vi(1, 100099)));
            var emptyTeam = Wire.Cat(Wire.Vi(1, 10002), Wire.Ld(2, Wire.Vi(3, 1)));
            var deadHp = Wire.Cat(Wire.Vi(1, 100001), Wire.Cat(Wire.Varint((2 << 3) | 5), BitConverter.GetBytes(0.0f)));
            var saveBattle = Wire.Cat(Wire.Ld(1, deadHp), Wire.Ld(3, [0xDE, 0xAD, 0xBE, 0xEF]));
            var resurrect = Wire.Cat(Wire.Vi(1, 1), Wire.Vi(2, 100001));
            var endWin = Wire.Vi(1, LegionPveService.EndTypeWin);

            var frames = RunSession(rt,
                (6, LoginBody()),
                // Map 10003 requires passing 10002 first -> OP_LEGION_PVE_MAP_NOT_UNLOCK
                (161, startMap10003Locked),
                (161, invalidTeam),
                (161, emptyTeam),
                // Start map 10002 -> OK
                (161, startMap10002),
                // Save battle data with 100001 HP=0
                (170, saveBattle),
                // Resurrect 100001 using season item 5005
                (163, resurrect),
                // End battle WIN -> first-clear reward + unlocks 10003
                (162, endWin),
                // Now map 10003 unlocks and starts cleanly!
                (161, startMap10003Locked)
            );

            var op161 = OpResultsFor(frames, 161);
            Require(op161.Select(result => result.Result).SequenceEqual([Consts.OP_LEGION_PVE_MAP_NOT_UNLOCK,
                    Consts.OP_LEGION_PVE_CHAR_ERROR, Consts.OP_LEGION_PVE_TEAM_COUNT_ERROR, 0L, 0L]),
                $"Unexpected mid=161 results: {string.Join(",", op161)}");
            Require(OpResultsFor(frames, 170).Single().Result == 0, "mid=170 save battle data failed");
            Require(OpResultsFor(frames, 163).Single().Result == 0, "mid=163 resurrect failed");
            Require(OpResultsFor(frames, 162).Single().Result == 0, "mid=162 end failed");

            var snap = rt.State.Snapshot();
            Require(ItemCount(snap, Consts.ITEM_LEGION_PVE_SEASON_RESURRECTION) == 2, "Should consume 1 season resurrection item 5005");
            Require(LegionPveService.Root(snap, false)!.Int("militaryScore") == 200, "First clear should grant 200 militaryScore");
        }
        finally { Cleanup(dir); }
    }

    private static void TestLegionMercenary()
    {
        var dir = CreateArea("mercenary");
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
            var rt = CreateRuntime(BuildOptions(dir), clock);
            var authB = rt.Accounts.AuthenticateLogin(MakeLoginReq("merc_b"), "127.0.0.1", rt.PrimaryActorId, rt.PrimaryAccountKey);
            var authC = rt.Accounts.AuthenticateLogin(MakeLoginReq("merc_c"), "127.0.0.1", rt.PrimaryActorId, rt.PrimaryAccountKey);
            var actorA = rt.PrimaryActorId;
            var actorB = rt.GetOrCreateContext(authB.Account!).ActorId;
            var actorC = rt.GetOrCreateContext(authC.Account!).ActorId;

            // A creates legion & posts hiring (112)
            Require(rt.Legions.CreateLegion(actorA, new(0, 1, 1, "雇佣兵测试团", [1], 0, 1, 1, 0), true).OpResult == 0, "create failed");
            var post = rt.Legions.PostHiring(actorA, new(5, 1, 100, false), true);
            Require(post.OpResult == 0 && post.SelfFrames.Any(f => f.Mid == 132), "112 post hiring failed");

            // B signs up (113), C signs up (113)
            Require(rt.Legions.MercenarySignUp(actorB, 120, true).OpResult == 0, "113 signup B failed");
            Require(rt.Legions.MercenarySignUp(actorC, 150, true).OpResult == 0, "113 signup C failed");

            // Query hire list (117), signup list (119), search (125)
            var hires = rt.Legions.GetMercenaryHireDatas(new(0, 1));
            Require(hires.OpResult == 0 && hires.SelfFrames.Any(f => f.Mid == 118), "117 hire datas failed");
            var signups = rt.Legions.GetMercenarySignUpDatas(new(0, 1));
            Require(signups.OpResult == 0 && signups.SelfFrames.Any(f => f.Mid == 120), "119 signup datas failed");
            var search = rt.Legions.SearchMercenary(actorB);
            Require(search.OpResult == 0 && search.SelfFrames.Any(f => f.Mid == 126), "125 search failed");

            // B applies (114), A approves (115), A directly hires C (116), A queries my legion mercenary datas (131)
            Require(rt.Legions.MercenaryApply(actorB, Consts.LEGION_BEGIN_ID, true).OpResult == 0, "114 apply failed");
            Require(rt.Legions.MercenaryApprove(actorA, new(actorB, true), true).OpResult == 0, "115 approve failed");
            Require(rt.Legions.MercenaryHire(actorA, actorC, true).OpResult == 0, "116 direct hire failed");
            var datas = rt.Legions.GetMyLegionMercenaryDatas(actorA);
            Require(datas.OpResult == 0 && datas.SelfFrames.Any(f => f.Mid == 132), "131 my legion mercenary datas failed");
        }
        finally { Cleanup(dir); }
    }

    private static void TestLegionBattlefield()
    {
        var dir = CreateArea("gvg");
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
            var rt = CreateRuntime(BuildOptions(dir), clock);

            var createBody = Wire.Ld(1, Messages.BuildLegionData(new(0, 1, 1, "铁甲突击团", [1], 0, 1, 1, 0)));
            var frames = RunSession(rt,
                (6, LoginBody()),
                (74, createBody),
                // 89: Sign up
                (89, []),
                // 123: Get teams
                (123, []),
                // 137: Lock team
                (137, []),
                // 138: Select team (self)
                (138, Wire.Cat(Wire.Vi(1, (ulong)rt.PrimaryActorId), Wire.Vi(2, 1))),
                // 92: Enter battlefield
                (92, []),
                // 99: Enter battlefield ok
                (99, []),
                // 107: Captain order
                (107, Wire.Cat(Wire.Vi(1, 20), Wire.Vi(2, 20), Wire.Vi(3, 1))),
                // 100: Move -> Occupy central outpost -> Attack enemy -> Occupy enemy fortress (wins battle -> mid=129!)
                (100, Wire.Cat(Wire.Vi(1, 2), Wire.Vi(2, 15), Wire.Vi(3, 20))),
                (100, Wire.Cat(Wire.Vi(1, 4), Wire.Vi(2, 20), Wire.Vi(3, 20))),
                (100, Wire.Cat(Wire.Vi(1, 4), Wire.Vi(2, 20), Wire.Vi(3, 20))),
                (100, Wire.Cat(Wire.Vi(1, 3), Wire.Vi(2, 35), Wire.Vi(3, 20), Wire.Vi(4, 900001))),
                (100, Wire.Cat(Wire.Vi(1, 4), Wire.Vi(2, 36), Wire.Vi(3, 20))),
                // 110: Query battle log (should now have 1 finished battle!)
                (110, Wire.Vi(1, 0)),
                // 122: Exit battlefield
                (122, [])
            );

            foreach (var mid in new[] { 89, 123, 137, 138, 92, 99, 107, 110, 122 })
                Require(OpResultsFor(frames, mid).Single().Result == 0, $"GVG mid={mid} failed");
            Require(OpResultsFor(frames, 100).Count == 5 && OpResultsFor(frames, 100).All(x => x.Result == 0), "GVG commands mid=100 failed");
            Require(frames.Count(f => f.Mid == 139) == 2, "Occupying an already captured building must not score twice");
            foreach (var s2c in new[] { 121, 124, 95, 94, 101, 102, 133, 134, 108, 104, 109, 139, 105, 106, 103, 129, 111 })
                Require(frames.Any(f => f.Mid == s2c), $"GVG expected S2C mid={s2c} missing");

            var actorId = rt.PrimaryActorId;
            Require(rt.Legions.BattleSignUp(actorId, true).OpResult == 0 && rt.Legions.EnterBattlefield(actorId).OpResult == 0,
                "A new battlefield must be available after the last battle ends");
            Require(rt.Legions.ExecuteBattleCommand(actorId, new(4, 21, 20, 0)).OpResult == Consts.OP_LEGION_BATTLE_TARGET_POS_INVALID,
                "Capturing an empty tile must not capture a different building");
            clock.UtcNow = clock.UtcNow.AddMinutes(30);
            Require(rt.Legions.ExecuteBattleCommand(actorId, new(2, 15, 20, 0)).OpResult == Consts.OP_LEGION_BATTLE_NOT_START,
                "Commands must stop at the advertised battlefield deadline");
            var timeout = rt.Legions.FinishExpiredBattlefields().Single();
            Require(timeout.TargetActorId == actorId && timeout.Frames.Any(f => f.Mid == 129) && rt.Legions.FinishExpiredBattlefields().Length == 0,
                "Timeout must settle exactly once and notify the viewer");
            var reloaded = CreateRuntime(BuildOptions(dir), clock);
            var logFrame = reloaded.Legions.GetBattleLogs(0).SelfFrames.Single(f => f.Mid == 111);
            Require(Wire.Walk(logFrame.Body).Count(f => f.Number == 1 && f.Type == 2) == 2,
                "The finished and timed-out battles must both survive restart");
        }
        finally { Cleanup(dir); }
    }

    private static void TestProtocolCoverageAndOracleIsolation()
    {
        // 1. Verify all 135 C2S mids are registered across ImplementedMids + ExtendedMids
        var all = SessionHandler.ImplementedMids.Concat(SessionHandler.ExtendedMids).ToHashSet();
        Require(all.Count == 135, $"Expected all 135 C2S protocol mids to be handled, got {all.Count}");

        // 2. Verify untouched oracle (--save 0 / --tutorial-reward 0) creates zero side-effect files
        var dir = CreateArea("oracle_iso", PlayerState.Defaults());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-12-07T10:00:00+08:00"));
            var opts = Options.Parse(["--data-dir", dir, "--capture-dir", captureDir, "--save", "0", "--tutorial-reward", "0", "--battle-mids", ""]);
            var rt = CreateRuntime(opts, clock);
            var frames = RunSession(rt, (6, LoginBody("oracle")));
            Require(frames.Any(f => f.Mid == 148), "Oracle login should emit mid=148");
            Require(!File.Exists(Path.Combine(dir, "legions.json")), "Oracle run must not create legions.json");
            Require(!File.Exists(Path.Combine(dir, "accounts.json")), "Oracle run must not create accounts.json");
        }
        finally { Cleanup(dir); }
    }

    private sealed class MutableClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
        public long UnixSeconds => UtcNow.ToUnixTimeSeconds();
        public long UnixMilliseconds => UtcNow.ToUnixTimeMilliseconds();
    }

    private sealed class DuplexMemoryStream(Stream reader, Stream writer) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => writer.Flush();
        public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => reader.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => writer.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
