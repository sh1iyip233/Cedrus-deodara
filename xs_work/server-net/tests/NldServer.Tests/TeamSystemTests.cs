using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 模块 #12（编队系统）功能补全测试套件：
/// <list type="number">
/// <item>T1 常规多队伍创建与服务端校验（mid=27 page=0 -> mid=26 f2）。</item>
/// <item>T2 进关链 EnterTeamBody 多队伍选择与服务端校验（mid=19 -> mid=26，含教程关隔离）。</item>
/// <item>T3 助战载具设置与名片/进关联动（mid=198 -> mid=11 &amp; mid=195/196 f12）。</item>
/// <item>T4 军团战专用编队（mid=27 page=1 -> mid=26 f3 lbTeams &amp; 登录持久化）。</item>
/// <item>T5 PVP 攻防专用编队（mid=46 / mid=190 -> mid=51 &amp; 登录持久化）。</item>
/// <item>T6 训练关编队校验补全（mid=168 空队/技能/载具/上限/阵营 + mid=159 复核）。</item>
/// <item>T7 Oracle 隔离检查（未触发新键时不污染登录字节与 G3 路径）。</item>
/// </list>
/// </summary>
internal static class TeamSystemTests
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
            ("T1 Normal team creation & validation (mid=27 page=0 -> mid=26 f2)", NormalTeamCreationAndValidation),
            ("T2 EnterLevel multi-team selection & validation (mid=19 -> mid=26)", EnterLevelMultiTeamAndValidation),
            ("T3 Assist vehicle setting & PlayerCard f12 sync (mid=198 -> mid=11 & mid=196)", AssistVehicleAndPlayerCard),
            ("T4 Legion battle dedicated teams (mid=27 page=1 -> mid=26 f3 lbTeams)", LegionBattleDedicatedTeams),
            ("T5 PVP attack & defence dedicated teams (mid=46/190 -> mid=51)", PvpDedicatedTeams),
            ("T6 Training team completion (mid=168 empty/skill/vehicle/faction & mid=159 gate)", TrainingTeamCompletion),
            ("T7 Team system oracle isolation preserves untouched login bytes", TeamOracleIsolation)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap? state = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-team-{name}-{Guid.NewGuid():N}");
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
        "--rng-seed", "20261126",
        "--save", "1",
        "--tutorial-reward", "1",
        "--tutorial-team", "1",
        "--sweep-settle", "1",
        "--battle-mids", ""
    }.Concat(extra).ToArray());

    private static ServerRuntime CreateRuntime(Options options, IClock clock) =>
        new(options, clock, new Log(null, clock, TextWriter.Null));

    private static OrderedMap RichState(int commanderLevel = 30)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["8"] = (long)commanderLevel;
        state.Map("items")["4"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };

        // 已通关教程关 100005，解锁主线 100101
        state.Map("levels")["100005"] = new List<object?>
        {
            1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L
        };

        // 解锁角色：指挥官 100001(Job=0), 100011(Job=0) + 战斗员 100002..100005, 100009, 100012, 100014
        foreach (var cid in new[] { 100001L, 100011L, 100002L, 100003L, 100004L, 100005L, 100009L, 100012L, 100014L })
            state.Map("chars")[cid.ToString()] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };

        // 解锁载具 300008 与 300009
        PlayerState.AddVehicle(state, 300008L, out _);
        PlayerState.AddVehicle(state, 300009L, out _);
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
        const ulong marker = 987654321UL;
        using var wire = new DuplexStream(EncodeClientSession(runtime.InitialSbox,
            [(6, [0x08, 0xec, 0x07]), (3, Wire.Vi(1, marker)), .. packets]));
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 120)").GetAwaiter().GetResult();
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

    private static byte[] BuildCreateTeamReq(long index, string name, long icon, long commander, long[] units, long[] skills, long page = 0)
    {
        var parts = new List<byte[]>();
        if (index != 0) parts.Add(Wire.Vi(1, unchecked((ulong)index)));
        if (name.Length > 0) parts.Add(Wire.Ld(2, Utf8.Encode(name)));
        if (icon != 0) parts.Add(Wire.Vi(3, unchecked((ulong)icon)));
        if (commander != 0) parts.Add(Wire.Vi(4, unchecked((ulong)commander)));
        parts.Add(Wire.Ld(5, Wire.Pack(units.Select(x => unchecked((ulong)x)))));
        parts.Add(Wire.Ld(6, Wire.Pack(skills.Select(x => unchecked((ulong)x)))));
        if (page != 0) parts.Add(Wire.Vi(7, unchecked((ulong)page)));
        return Wire.Cat(parts);
    }

    private static byte[] EnterReq(long levelId, long teamIdx = 0, long taskTotal = 2) =>
        Wire.Cat(Wire.Vi(1, (ulong)levelId), Wire.Vi(2, (ulong)teamIdx), Wire.Vi(3, (ulong)taskTotal));

    private static byte[] BuildPvpTeamData(long commanderCell, long[] unitIds, long[] unitCells) =>
        Wire.Cat(
            commanderCell != 0 ? Wire.Vi(1, unchecked((ulong)commanderCell)) : [],
            unitIds.Length > 0 ? Wire.Ld(2, Wire.Pack(unitIds.Select(x => unchecked((ulong)x)))) : [],
            unitCells.Length > 0 ? Wire.Ld(3, Wire.Pack(unitCells.Select(x => unchecked((ulong)x)))) : []);

    private static byte[] BuildSetPvpDefenceReq(long commander, long[] unitIds, long[] skills, byte[] teamData) =>
        Wire.Cat(
            commander != 0 ? Wire.Vi(1, unchecked((ulong)commander)) : [],
            unitIds.Length > 0 ? Wire.Ld(2, Wire.Pack(unitIds.Select(x => unchecked((ulong)x)))) : [],
            skills.Length > 0 ? Wire.Ld(3, Wire.Pack(skills.Select(x => unchecked((ulong)x)))) : [],
            teamData.Length > 0 ? Wire.Ld(4, teamData) : []);

    private static byte[] BuildSetPvpAtkReq(long commander, long[] unitIds, long[] skills, byte[] teamData) =>
        Wire.Ld(1, BuildSetPvpDefenceReq(commander, unitIds, skills, teamData));

    // =====================================================================
    // T1: 常规多队伍创建与服务端校验 (mid=27 page=0)
    // =====================================================================
    private static void NormalTeamCreationAndValidation()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T10:00:00+08:00"));
        var dir = CreateArea("normal", RichState());
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            var badReqs = new (byte[] Body, int ExpectedRc, string Desc)[]
            {
                (BuildCreateTeamReq(5, "越界队", 510010, 100001, [100002, 0, 0, 0, 0], [911]), Consts.OP_TEAM_CREATE_INDEX_ERROR, "index=5 out of range"),
                (BuildCreateTeamReq(0, "一二三四五六七八九", 510010, 100001, [100002, 0, 0, 0, 0], [911]), Consts.OP_TEAM_NAME_TOO_LONG, "name > 24 UTF-8 bytes"),
                (BuildCreateTeamReq(0, "非法队标", 599999, 100001, [100002, 0, 0, 0, 0], [911]), Consts.OP_TEAM_MARK_NOT_EXIST, "invalid team mark"),
                (BuildCreateTeamReq(0, "非法技能", 510010, 100001, [100002, 0, 0, 0, 0], [999]), Consts.OP_TEAM_PLAYER_SKILL_ID_ERROR, "invalid player skill"),
                (BuildCreateTeamReq(0, "重复技能", 510010, 100001, [100002, 0, 0, 0, 0], [911, 911]), Consts.OP_TEAM_PLAYER_SKILL_INVALID, "duplicate player skill"),
                (BuildCreateTeamReq(0, "非指挥官", 510010, 100002, [100003, 0, 0, 0, 0], [911]), Consts.OP_TEAM_CHARACTER_NOT_COMMANDER, "non-commander in commander slot"),
                (BuildCreateTeamReq(0, "指挥官入位", 510010, 100001, [100011, 0, 0, 0, 0], [911]), Consts.OP_TEAM_CHARACTER_JOB_ERROR, "commander in member slot"),
                (BuildCreateTeamReq(0, "未拥有角色", 510010, 100001, [100096, 0, 0, 0, 0], [911]), Consts.OP_TEAM_CHARACTER_NOT_EXIST, "unowned character"),
                (BuildCreateTeamReq(0, "未拥有载具", 510010, 100001, [100002, 0, 0, 0, 300001], [911]), Consts.OP_TEAM_VEHICLE_NOT_EXIST, "unowned vehicle"),
                (BuildCreateTeamReq(0, "重复单位", 510010, 100001, [100002, 100002, 0, 0, 0], [911]), Consts.OP_LEVEL_UNIT_REPEAT, "duplicate unit"),
                (BuildCreateTeamReq(0, "双载具", 510010, 100001, [100002, 300008, 300009, 0, 0], [911]), Consts.OP_TEAM_VEHICLE_COUNT_ERROR, "two vehicles"),
                (BuildCreateTeamReq(0, "空主队", 510010, 0, [0, 0, 0, 0, 0], [911]), Consts.OP_TEAM_MEMBER_EMPTY, "empty default team 0")
            };

            var invalidReply = SendAfterLogin(rt, badReqs.Select(x => (27, x.Body)).ToArray());
            Require(!invalidReply.Any(f => f.Mid == 26), "Rejected mid=27 requests must not emit mid=26");
            var actualRcs = invalidReply.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 27)
                .Select(f => (int)ParseOp(f.Body).Result).ToArray();
            var expectedRcs = badReqs.Select(x => x.ExpectedRc).ToArray();
            Require(actualRcs.SequenceEqual(expectedRcs),
                $"T1 validation mismatch: got [{string.Join(",", actualRcs)}], expected [{string.Join(",", expectedRcs)}]");

            // 合法保存 0 号队、1 号队、2 号队，然后清空 2 号队
            var okReply = SendAfterLogin(rt,
                (27, BuildCreateTeamReq(0, "主力一队", 510010, 100001, [100002, 100003, 0, 0, 300008], [911, 915, 0])),
                (27, BuildCreateTeamReq(1, "机动二队", 510003, 100011, [100004, 100005, 100009, 0, 300009], [912, 913, 0])),
                (27, BuildCreateTeamReq(2, "临时三队", 510010, 100001, [100012, 0, 0, 0, 0], [911])),
                (27, BuildCreateTeamReq(2, "临时三队", 510010, 0, [0, 0, 0, 0, 0], [])));

            var okOps = okReply.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 27)
                .Select(f => ParseOp(f.Body).Result).ToArray();
            Require(okOps.Length == 4 && okOps.All(rc => rc == 0), "Valid team saves must return OpResult(27, 0)");

            var lastMid26 = okReply.Last(f => f.Mid == 26).Body;
            var (infos, _) = Teams.LoadFromMid26All(lastMid26);
            Require(infos.Count == 3 && infos[0].Name == "主力一队" && infos[1].Name == "机动二队" && infos[2].Commander == 0,
                "Saved PVE teams mismatch in mid=26 reply");

            var reloaded = PlayerState.Load(dir);
            var persisted = Teams.Load(reloaded.Snapshot());
            Require(persisted.Count == 3 && persisted[1].Commander == 100011 && persisted[1].UnitIds.Contains(300009L),
                "PVE teams did not persist cleanly");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T2: 进关链 EnterTeamBody 多队伍选择与服务端校验 (mid=19 -> mid=26)
    // =====================================================================
    private static void EnterLevelMultiTeamAndValidation()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T11:00:00+08:00"));
        var dir = CreateArea("enter", RichState());
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 创建 0 号队与 1 号队，并把 2 号队设为空队
            SendAfterLogin(rt,
                (27, BuildCreateTeamReq(0, "主力一队", 510010, 100001, [100002, 100003, 0, 0, 300008], [911])),
                (27, BuildCreateTeamReq(1, "机动二队", 510003, 100011, [100004, 100005, 0, 0, 300009], [912, 915])),
                (27, BuildCreateTeamReq(2, "空队", 510010, 0, [0, 0, 0, 0, 0], [])));

            // 1) 未创建的队伍 index=3 -> 20118；越界 index=5 -> 20118；空队伍 index=2 -> 20119
            var badEnters = SendAfterLogin(rt,
                (19, EnterReq(100101, teamIdx: 3)),
                (19, EnterReq(100101, teamIdx: 5)),
                (19, EnterReq(100101, teamIdx: 2)));
            var badRcs = badEnters.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 19)
                .Select(f => (int)ParseOp(f.Body).Result).ToArray();
            Require(badRcs.SequenceEqual([Consts.OP_TEAM_NOT_EXIST, Consts.OP_TEAM_NOT_EXIST, Consts.OP_TEAM_MEMBER_EMPTY]),
                $"Bad team enter codes mismatch: got [{string.Join(",", badRcs)}]");
            Require(!badEnters.Any(f => f.Mid == 26), "Rejected mid=19 must not emit enter chain mid=26");

            // 2) 选择 team_index=1 进 100101：进关链 mid=26 仅包含所选的 1 号队，而非全量编队
            var enterTeam1 = SendAfterLogin(rt, (19, EnterReq(100101, teamIdx: 1)));
            var m26Team1 = enterTeam1.FirstOrDefault(f => f.Mid == 26).Body;
            Require(m26Team1 is not null, "EnterLevel team=1 must emit mid=26");
            var (infos1, _) = Teams.LoadFromMid26All(m26Team1!);
            Require(infos1.Count == 1 && infos1[0].Index == 1 && infos1[0].Commander == 100011 && infos1[0].UnitIds.Contains(300009L),
                $"EnterLevel team=1 expected single team index=1, got count={infos1.Count} idx={infos1.FirstOrDefault()?.Index}");

            // 3) 选择 team_index=0 进 100101：仅下发 0 号队
            var enterTeam0 = SendAfterLogin(rt, (19, EnterReq(100101, teamIdx: 0)));
            var (infos0, _) = Teams.LoadFromMid26All(enterTeam0.First(f => f.Mid == 26).Body);
            Require(infos0.Count == 1 && infos0[0].Index == 0 && infos0[0].Commander == 100001 && infos0[0].UnitIds.Contains(300008L),
                $"EnterLevel team=0 expected single team index=0, got count={infos0.Count} idx={infos0.FirstOrDefault()?.Index}");

            // 4) 教程关 0-5 (100005) 仍保持按关绑定（载具 300008 + 玩家技能 [915, 911, 0]）
            var enterTut5 = SendAfterLogin(rt, (19, EnterReq(100005, teamIdx: 0)));
            var (tutInfos, _) = Teams.LoadFromMid26All(enterTut5.First(f => f.Mid == 26).Body);
            Require(tutInfos.Count >= 1 && tutInfos[0].UnitIds.SequenceEqual([100004L, 100002L, 100003L, 100005L, 300008L])
                && tutInfos[0].PlayerSkills.SequenceEqual([915L, 911L, 0L]),
                "Tutorial level 100005 must preserve tutorial team & vehicle skills");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T3: 助战载具设置与名片 f12 同步 (mid=198 -> mid=11 & mid=195/196)
    // =====================================================================
    private static void AssistVehicleAndPlayerCard()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T12:00:00+08:00"));
        var dir = CreateArea("assist", RichState());
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1) 设置未拥有载具 -> 20008
            var badAssist = SendAfterLogin(rt, (198, Wire.Vi(1, 300001)));
            Require(badAssist.Count == 1 && badAssist[0].Mid == 10 && ParseOp(badAssist[0].Body) == (198, (ulong)Consts.OP_VEHICLE_NOT_EXIST),
                $"Unowned assist vehicle must return {Consts.OP_VEHICLE_NOT_EXIST}");

            // 2) 设置已拥有载具 300008 -> mid=11 delta(props[24]=300008) + OpResult(198, 0)
            var okAssist = SendAfterLogin(rt, (198, Wire.Vi(1, 300008)));
            Require(okAssist.Any(f => f.Mid == 11 && Messages.ParseMid11(f.Body).Map("props").Int("24") == 300008),
                "mid=198 must push mid=11 delta with props[24]=300008");
            Require(okAssist.Any(f => f.Mid == 10 && ParseOp(f.Body) == (198, 0)),
                "mid=198 must return OpResult(198, 0)");

            // 3) 名片 mid=195 -> mid=196 f12 assist_vehicle 解出 vehicleId == 300008
            var cardFrames = SendAfterLogin(rt, (195, Wire.Vi(1, 17179171)));
            var card196 = cardFrames.First(f => f.Mid == 196).Body;
            var assistField = Wire.Walk(card196).FirstOrDefault(f => f.Number == 12 && f.Type == 2);
            Require(assistField?.Bytes is { Length: > 0 } && PlayerState.ParseVehicleId(assistField.Bytes) == 300008,
                "PlayerCard mid=196 f12 assist_vehicle must encode vehicle 300008");

            // 4) 持久化检查 & 清除助战载具 (vehicle_id=0)
            var reloaded = PlayerState.Load(dir);
            Require(reloaded.Snapshot().Map("props").Int("24") == 300008, "Assist vehicle did not persist");

            var clearAssist = SendAfterLogin(rt, (198, []), (195, Wire.Vi(1, 17179171)));
            var cleared196 = clearAssist.First(f => f.Mid == 196).Body;
            Require(!Wire.Walk(cleared196).Any(f => f.Number == 12),
                "PlayerCard mid=196 f12 must be omitted after clearing assist vehicle");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T4: 军团战专用编队 (mid=27 page=1 -> mid=26 f3 lbTeams)
    // =====================================================================
    private static void LegionBattleDedicatedTeams()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T13:00:00+08:00"));
        var dir = CreateArea("legion", RichState());
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1) 保存常规队 0 + 军团战队 0/1；越界 index=3 -> 20117；军团战跨队重复单位 100002 -> 22024
            var replies = SendAfterLogin(rt,
                (27, BuildCreateTeamReq(0, "常规主队", 510010, 100001, [100002, 100003, 0, 0, 300008], [911], page: 0)),
                (27, BuildCreateTeamReq(0, "军团一队", 510010, 100001, [100002, 100003, 0, 0, 300008], [911], page: 1)),
                (27, BuildCreateTeamReq(1, "军团二队", 510003, 100011, [100004, 100005, 0, 0, 300009], [912], page: 1)),
                (27, BuildCreateTeamReq(3, "军团越界", 510010, 100001, [100009, 0, 0, 0, 0], [911], page: 1)),
                (27, BuildCreateTeamReq(2, "军团重复", 510010, 0, [100002, 0, 0, 0, 0], [911], page: 1)));

            var rcs = replies.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 27)
                .Select(f => (int)ParseOp(f.Body).Result).ToArray();
            Require(rcs.SequenceEqual([0, 0, 0, Consts.OP_TEAM_CREATE_INDEX_ERROR, Consts.OP_LEVEL_UNIT_REPEAT]),
                $"Legion team OpResults mismatch: got [{string.Join(",", rcs)}]");

            // 2) 登录全量 mid=26 应同时包含 f2 infos 与 f3 lbTeams
            var loginFrames = rt.Patcher.Patch(rt.Replay.State, 300001);
            var login26 = loginFrames.First(f => ReplayFrames.Mid(f) == 26)[2..];
            var (infos, lbTeams) = Teams.LoadFromMid26All(login26);
            Require(infos.Count == 1 && infos[0].Name == "常规主队", "Login mid=26 must keep PVE infos");
            Require(lbTeams.Count == 2 && lbTeams[0].Name == "军团一队" && lbTeams[1].Name == "军团二队",
                $"Login mid=26 must include 2 lbTeams, got {lbTeams.Count}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T5: PVP 攻防专用编队 (mid=46 / mid=190 -> mid=51)
    // =====================================================================
    private static void PvpDedicatedTeams()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T14:00:00+08:00"));
        // 先用 Lv=5 验证等级门槛 32021
        var lowState = RichState(commanderLevel: 5);
        var lowDir = CreateArea("pvp-low", lowState);
        try
        {
            var lowRt = CreateRuntime(BuildOptions(lowDir), clock);
            var td = BuildPvpTeamData(245, [100002, 300008], [246, 270]);
            var lowReply = SendAfterLogin(lowRt,
                (46, BuildSetPvpDefenceReq(100001, [100002, 300008], [911], td)),
                (190, BuildSetPvpAtkReq(100001, [100002, 300008], [911], td)));
            var lowRcs = lowReply.Where(f => f.Mid == 10).Select(f => (int)ParseOp(f.Body).Result).ToArray();
            Require(lowRcs.SequenceEqual([Consts.OP_PVP_LEVEL_ERROR, Consts.OP_PVP_LEVEL_ERROR]),
                $"PvP Lv<10 must fail {Consts.OP_PVP_LEVEL_ERROR}, got [{string.Join(",", lowRcs)}]");
        }
        finally { Cleanup(lowDir); }

        var dir = CreateArea("pvp-ok", RichState(commanderLevel: 30));
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);
            var goodTd = BuildPvpTeamData(245, [100002, 100003, 300008], [246, 270, 295]);
            var mismatchTd = BuildPvpTeamData(245, [100002, 100003], [246]);

            var badReplies = SendAfterLogin(rt,
                (46, BuildSetPvpDefenceReq(0, [], [911], [])),                                           // 32002
                (46, BuildSetPvpDefenceReq(100001, [100096], [911], [])),                                 // 32000 unowned char
                (46, BuildSetPvpDefenceReq(100001, [300001], [911], [])),                                 // 32001 unowned vehicle
                (46, BuildSetPvpDefenceReq(100001, [100002, 100002], [911], [])),                         // 32013 dup char
                (46, BuildSetPvpDefenceReq(100001, [300008, 300009], [911], [])),                         // 32017 >1 vehicle
                (190, BuildSetPvpAtkReq(100001, [100002, 100003], [911], mismatchTd)));                   // 32005 mismatch cells

            var badRcs = badReplies.Where(f => f.Mid == 10).Select(f => (int)ParseOp(f.Body).Result).ToArray();
            var expectedBad = new[]
            {
                Consts.OP_PVP_NEED_CHARACTER_OR_VEHICLE,
                Consts.OP_PVP_CHARACTER_NOT_EXIST,
                Consts.OP_PVP_VEHICLE_NOT_EXIST,
                Consts.OP_PVP_CHARACTER_DUPLICATE,
                Consts.OP_PVP_VEHICLE_COUNT_ERROR,
                Consts.OP_PVP_TEAM_DATA_NOT_EXIST
            };
            Require(badRcs.SequenceEqual(expectedBad),
                $"PvP invalid team codes mismatch: got [{string.Join(",", badRcs)}]");

            // 合法设置防守队(46) 与 进攻队(190)
            var atkTd = BuildPvpTeamData(245, [100004, 100005, 300009], [246, 270, 295]);
            var okReplies = SendAfterLogin(rt,
                (46, BuildSetPvpDefenceReq(100001, [100002, 100003, 300008], [911, 915], goodTd)),
                (190, BuildSetPvpAtkReq(100011, [100004, 100005, 300009], [912, 913], atkTd)));

            Require(okReplies.Any(f => f.Mid == 10 && ParseOp(f.Body) == (46, 0)), "mid=46 must return OpResult(46, 0)");
            Require(okReplies.Any(f => f.Mid == 10 && ParseOp(f.Body) == (190, 0)), "mid=190 must return OpResult(190, 0)");

            // 检查实时与登录帧 mid=51 中的 f1 datas (MSG_PvpDefenceData) 与 f15 atk_data (MSG_PvpAtkData)
            var login51 = rt.Patcher.Patch(rt.Replay.State, 300001).First(f => ReplayFrames.Mid(f) == 51)[2..];
            var fields51 = Wire.Walk(login51).ToList();
            var f1Def = fields51.FirstOrDefault(f => f.Number == 1 && f.Type == 2)?.Bytes ?? [];
            var f15Atk = fields51.FirstOrDefault(f => f.Number == 15 && f.Type == 2)?.Bytes ?? [];
            Require(f1Def.Length > 0 && f15Atk.Length > 0, "Login mid=51 must carry both f1 defence and f15 atk_data");
            Require(fields51.Any(f => f.Number == 2 && f.Type == 0 && f.NumberValue == 105), "Login mid=51 must preserve f2 season=105");

            var defFields = Wire.Walk(f1Def).ToList();
            Require(defFields.Count(f => f.Number == 1 && f.Type == 2) == 3, "MSG_PvpDefenceData must pack 3 character infos (100001,100002,100003)");
            Require(defFields.Count(f => f.Number == 2 && f.Type == 2) == 1, "MSG_PvpDefenceData must pack 1 vehicle info (300008)");
            Require(defFields.Any(f => f.Number == 4 && f.Type == 0 && f.NumberValue == 100001), "MSG_PvpDefenceData commander=100001");

            var atkParsed = Messages.ParseSetDefenceTeamForPvp(f15Atk);
            Require(atkParsed.Commander == 100011 && atkParsed.UnitIds.SequenceEqual([100004L, 100005L, 300009L])
                && atkParsed.PlayerSkills.SequenceEqual([912L, 913L]),
                "MSG_PvpAtkData payload mismatch");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T6: 训练关编队补全 (mid=168 / mid=159)
    // =====================================================================
    private static void TrainingTeamCompletion()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T15:00:00+08:00"));
        var dir = CreateArea("train-extra", RichState());
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            byte[] TrainReq(long id, (int Type, long UnitId)[] units, long[]? skills = null)
            {
                var parts = new List<byte[]> { Wire.Vi(1, (ulong)id) };
                foreach (var (t, u) in units)
                    parts.Add(Wire.Ld(2, Wire.Cat(t != 0 ? Wire.Vi(1, unchecked((ulong)t)) : [], Wire.Vi(2, (ulong)u))));
                if (skills is { Length: > 0 })
                    parts.Add(Wire.Ld(3, Wire.Pack(skills.Select(x => unchecked((ulong)x)))));
                return Wire.Cat(parts);
            }

            // 716 (330116) 无 Restrictions，可测试全局上限/空队/未知载具/技能校验
            var reply = SendAfterLogin(rt,
                (168, TrainReq(716, [])),                                                                             // 20119 空编队
                (168, TrainReq(716, [(0, 100004)], [999])),                                                           // 22023 非法玩家技能
                (168, TrainReq(716, [(0, 100004)], [911, 911])),                                                      // 22023 重复玩家技能
                (168, TrainReq(716, [(2, 399999)])),                                                                  // 20116 未知载具
                (168, TrainReq(716, [(0, 100002), (0, 100003), (0, 100004), (0, 100005), (0, 100009), (0, 100012), (0, 100014)])), // 20128 >6 角色
                (168, TrainReq(716, [(2, 300008), (2, 300009)])),                                                     // 20131 >1 载具
                (168, TrainReq(716, [(0, 100004), (2, 300008)], [911, 915])),                                         // 0 合法保存
                (159, Wire.Vi(1, 330116)));                                                                           // 0 进训练关放行

            var rcs = reply.Where(f => f.Mid == 10).Select(f => (int)ParseOp(f.Body).Result).ToArray();
            var expected = new[]
            {
                Consts.OP_TEAM_MEMBER_EMPTY,
                Consts.OP_LEVEL_TRAINING_SKILL_ERROR,
                Consts.OP_LEVEL_TRAINING_SKILL_ERROR,
                Consts.OP_TEAM_VEHICLE_NOT_EXIST,
                Consts.OP_TEAM_CHARACTER_COUNT_ERROR,
                Consts.OP_TEAM_VEHICLE_COUNT_ERROR,
                Consts.OP_OK,
                Consts.OP_OK
            };
            Require(rcs.SequenceEqual(expected),
                $"T6 training validation codes mismatch: got [{string.Join(",", rcs)}], expected [{string.Join(",", expected)}]");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T7: Oracle 隔离检查
    // =====================================================================
    private static void TeamOracleIsolation()
    {
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1794400000));
        var dirA = CreateArea("oracle-a");
        var dirB = CreateArea("oracle-b");
        try
        {
            var optA = Options.Parse(["--data-dir", dirA, "--capture-dir", captureDir, "--rng-seed", "20261111", "--tutorial-reward", "0", "--tutorial-team", "0", "--sweep-settle", "0"]);
            var optB = Options.Parse(["--data-dir", dirB, "--capture-dir", captureDir, "--rng-seed", "20261111", "--tutorial-reward", "0", "--tutorial-team", "0", "--sweep-settle", "0"]);
            var rtA = CreateRuntime(optA, clock);
            var rtB = CreateRuntime(optB, clock);

            var patchA = rtA.Patcher.Patch(rtA.Replay.State, 300001);
            var patchB = rtB.Patcher.Patch(rtB.Replay.State, 300001);
            Require(patchA.Length == patchB.Length, "Oracle login frame count changed");
            for (var i = 0; i < patchA.Length; i++)
                Require(patchA[i].AsSpan().SequenceEqual(patchB[i]), $"Oracle login frame {i} bytes drifted");

            var snap = rtA.State.Snapshot();
            Require(!snap.ContainsKey("legionTeams") && !snap.ContainsKey("pvpDefenceTeam") && !snap.ContainsKey("pvpAtkTeam"),
                "Untouched oracle save must not eagerly create team keys");
        }
        finally
        {
            Cleanup(dirA);
            Cleanup(dirB);
        }
    }

    private sealed class MutableClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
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
