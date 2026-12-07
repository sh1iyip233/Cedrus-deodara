using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 指挥官技能功能模块测试套件：
/// <list type="number">
/// <item>T1 线格式编解码往返（<c>mid=44 G_Clt_ActorPlayerSkill</c> / <c>mid=45 Clt_G_PlayerSkillUpgrade</c>）。</item>
/// <item>T2 登录全量 <c>mid=44</c> 动态下发与按指挥官等级自动解锁同步。</item>
/// <item>T3 <c>mid=45</c> 解锁、单级与跨级升级、层级门槛解锁、原子扣费、任务计数推进与重连持久化。</item>
/// <item>T4 全部 6 个 <c>OpResult(25000..25005)</c> 错误分支与损坏报文拒绝（零副作用）。</item>
/// <item>T5 指挥官等级提升（邮件/扫荡）自动解锁新技能并实时下发增量 <c>mid=44(clear=false)</c>。</item>
/// <item>T6 编队与未解锁/已解锁技能联动校验（<c>mid=27</c> 拦截未解锁技能，<c>mid=168</c> 训练关保持放行）。</item>
/// <item>T7 Oracle 隔离检查（未触发 <c>playerSkills</c> 且 <c>--tutorial-reward 0</c> 时逐字节复现静态 <c>2c000801</c>）。</item>
/// </list>
/// </summary>
internal static class PlayerSkillTests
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
            ("T1 PlayerSkill wire codec round-trip (mid=44 & mid=45)", WireCodecRoundTrip),
            ("T2 Login mid=44 dynamic sync & ActorLevel auto-unlock", LoginDynamicMid44AndActorLevelUnlock),
            ("T3 PlayerSkillUpgrade (mid=45) multi-layer unlock, cost & persistence", UpgradeMultiLayerAndPersistence),
            ("T4 PlayerSkillUpgrade OpResult 25000..25005 validation & atomicity", UpgradeErrorBranchesAndAtomicity),
            ("T5 ActorLevel gain pushes incremental mid=44 (clear=false)", ActorLevelUpPushesMid44Delta),
            ("T6 Team creation validates unlocked skills vs training level", TeamSkillUnlockValidation),
            ("T7 PlayerSkill oracle isolation preserves static mid=44 replay", OracleIsolationPreservesStaticMid44)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap? state = null, List<object?>? mails = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nld-pskill-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? PlayerState.Defaults(), 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        if (mails is not null)
            PyJson.WriteFile(Path.Combine(dir, "mails.json"), new OrderedMap { ["mails"] = mails }, 2);
        else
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
        "--rng-seed", "20261128",
        "--save", "1",
        "--tutorial-reward", "1",
        "--tutorial-team", "1",
        "--sweep-settle", "1",
        "--battle-mids", ""
    }.Concat(extra).ToArray());

    private static ServerRuntime CreateRuntime(Options options, IClock clock) =>
        new(options, clock, new Log(null, clock, TextWriter.Null));

    private static OrderedMap BaseState(int commanderLevel = 1, long gold = 100_000)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["8"] = (long)commanderLevel;
        state.Map("items")["1"] = new List<object?> { gold, 0L };
        state.Map("items")["4"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        state.Map("chars")["100002"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };
        TaskService.Activate(state, DateTimeOffset.Parse("2026-11-28T10:00:00+08:00"));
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

    private static (List<(int Mid, byte[] Body)> LoginFrames, List<(int Mid, byte[] Body)> ReplyFrames) SendSession(
        ServerRuntime runtime, params (int Mid, byte[] Body)[] packets)
    {
        const ulong marker = 987654321UL;
        using var wire = new DuplexStream(EncodeClientSession(runtime.InitialSbox,
            [(6, [0x08, 0xec, 0x07]), (3, Wire.Vi(1, marker)), .. packets]));
        new SessionHandler(runtime).RunAsync(wire, "('127.0.0.1', 4500)").GetAwaiter().GetResult();
        var all = ReadFrames(wire.Output);
        var idx = all.FindIndex(f => f.Mid == 4 && Messages.ParsePairs(f.Body).GetValueOrDefault(1) == marker);
        Require(idx >= 0, "Missing ping marker mid=4 after login");
        return (all.Take(idx).ToList(), all.Skip(idx + 1).ToList());
    }

    private static (ulong MsgId, ulong Result) ParseOp(byte[] body)
    {
        var p = Messages.ParsePairs(body);
        return (Messages.Number(p, 1), Messages.Number(p, 2));
    }

    private static byte[] UpgradeReq(long skillId, long targetLevel) =>
        Wire.Cat(skillId != 0 ? Wire.Vi(1, unchecked((ulong)skillId)) : [],
                 targetLevel != 0 ? Wire.Vi(2, unchecked((ulong)targetLevel)) : []);

    private static byte[] CreateTeamReq(long index, long[] skills) =>
        Wire.Cat(
            index != 0 ? Wire.Vi(1, unchecked((ulong)index)) : [],
            Wire.Ld(2, Utf8.Encode("测试队伍")),
            Wire.Vi(3, 510010),
            Wire.Vi(4, 100001),
            Wire.Ld(5, Wire.Pack([100002UL, 0UL, 0UL, 0UL, 0UL])),
            Wire.Ld(6, Wire.Pack(skills.Select(x => unchecked((ulong)x)))));

    // =====================================================================
    // T1: 线格式编解码往返
    // =====================================================================
    private static void WireCodecRoundTrip()
    {
        var emptyClear = Messages.BuildMid44ActorPlayerSkill(clear: true, []);
        Require(emptyClear.AsSpan().SequenceEqual(new byte[] { 0x08, 0x01 }), "Empty clear=true mid=44 must match official 0801");

        var full = Messages.BuildMid44ActorPlayerSkill(clear: true, [(911L, 3L), (915L, 2L)]);
        var parsedFull = Messages.ParseMid44ActorPlayerSkill(full);
        Require(parsedFull.Clear && parsedFull.Skills.SequenceEqual([(911L, 3L), (915L, 2L)]),
            "mid=44 full round-trip mismatch");

        var delta = Messages.BuildMid44ActorPlayerSkill(clear: false, [(917L, 1L)]);
        var parsedDelta = Messages.ParseMid44ActorPlayerSkill(delta);
        Require(!parsedDelta.Clear && parsedDelta.Skills.SequenceEqual([(917L, 1L)]),
            "mid=44 delta round-trip mismatch");

        var req = Messages.ParsePlayerSkillUpgrade(UpgradeReq(915, 4));
        Require(req.SkillId == 915 && req.Level == 4, "mid=45 ParsePlayerSkillUpgrade mismatch");
    }

    // =====================================================================
    // T2: 登录全量 mid=44 动态下发与等级自动解锁
    // =====================================================================
    private static void LoginDynamicMid44AndActorLevelUnlock()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-28T10:00:00+08:00"));

        // Lv 1: 仅解锁 911
        var dir1 = CreateArea("lv1", BaseState(commanderLevel: 1));
        try
        {
            var rt1 = CreateRuntime(BuildOptions(dir1), clock);
            var (login1, _) = SendSession(rt1);
            var m44 = login1.Where(f => f.Mid == 44).ToList();
            Require(m44.Count == 1, $"Expected exactly 1 mid=44 at login, got {m44.Count}");
            var parsed = Messages.ParseMid44ActorPlayerSkill(m44[0].Body);
            Require(parsed.Clear && parsed.Skills.SequenceEqual([(911L, 1L)]),
                "Lv 1 login mid=44 must contain [(911, 1)]");
        }
        finally { Cleanup(dir1); }

        // Lv 12: 解锁 911(0), 915(4), 917(9), 913(11), 916(12) 共 5 个技能
        var dir12 = CreateArea("lv12", BaseState(commanderLevel: 12));
        try
        {
            var rt12 = CreateRuntime(BuildOptions(dir12), clock);
            var (login12, _) = SendSession(rt12);
            var parsed = Messages.ParseMid44ActorPlayerSkill(login12.First(f => f.Mid == 44).Body);
            Require(parsed.Clear && parsed.Skills.SequenceEqual([
                (911L, 1L), (913L, 1L), (915L, 1L), (916L, 1L), (917L, 1L)
            ]), "Lv 12 login mid=44 skill list mismatch");
        }
        finally { Cleanup(dir12); }

        // Lv 30: 全部 9 个技能解锁
        var dir30 = CreateArea("lv30", BaseState(commanderLevel: 30));
        try
        {
            var rt30 = CreateRuntime(BuildOptions(dir30), clock);
            var (login30, _) = SendSession(rt30);
            var parsed = Messages.ParseMid44ActorPlayerSkill(login30.First(f => f.Mid == 44).Body);
            Require(parsed.Clear && parsed.Skills.Length == 9 && parsed.Skills.All(s => s.Level == 1),
                $"Lv 30 login mid=44 expected 9 skills at lv=1, got {parsed.Skills.Length}");
        }
        finally { Cleanup(dir30); }
    }

    // =====================================================================
    // T3: mid=45 解锁、单级/跨级升级、层级解锁、扣费与重连持久化
    // =====================================================================
    private static void UpgradeMultiLayerAndPersistence()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-28T10:30:00+08:00"));
        var dir = CreateArea("upgrade", BaseState(commanderLevel: 1, gold: 50_000));
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1) Lv 1 下通过 mid=45 主动解锁第 0 层技能 915 -> lv=1 (扣费 1000 金币)
            // 2) 将 911 从 1 -> 3 (跨级扣费 2000 + 3000 = 5000 金币)，此时 sumLevel = 1 + 3 = 4，达到第 1 层门槛！
            // 3) 解锁第 1 层技能 917 -> lv=1 (扣费 1000 金币)
            var (_, replies) = SendSession(rt,
                (45, UpgradeReq(915, 1)),
                (45, UpgradeReq(911, 3)),
                (45, UpgradeReq(917, 1)));

            var ops = replies.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 45)
                .Select(f => (int)ParseOp(f.Body).Result).ToArray();
            Require(ops.SequenceEqual([0, 0, 0]), $"Expected all 3 upgrades to succeed, got [{string.Join(",", ops)}]");

            var delta44s = replies.Where(f => f.Mid == 44)
                .Select(f => Messages.ParseMid44ActorPlayerSkill(f.Body))
                .ToList();
            Require(delta44s.Count == 3
                && !delta44s[0].Clear && delta44s[0].Skills.SequenceEqual([(915L, 1L)])
                && !delta44s[1].Clear && delta44s[1].Skills.SequenceEqual([(911L, 3L)])
                && !delta44s[2].Clear && delta44s[2].Skills.SequenceEqual([(917L, 1L)]),
                "mid=45 must emit incremental mid=44(clear=false) per upgrade");

            Require(replies.Count(f => f.Mid == 12) == 3, "Each upgrade with gold cost must emit mid=12 delta");
            Require(replies.Any(f => f.Mid == 16), "Gold deduction must trigger EV=2 task count mid=16");

            // 总扣费 1000 + 5000 + 1000 = 7000 -> 剩余 43000 金币
            var snap = rt.State.Snapshot();
            Require(ItemLedger.Count(snap, 1) == 43_000, $"Expected 43000 gold left, got {ItemLedger.Count(snap, 1)}");
            Require(PlayerSkillState.GetSumLevel(snap) == 5, $"Expected sumLevel=5, got {PlayerSkillState.GetSumLevel(snap)}");

            // 模拟重启/重连：从磁盘重新加载存档并登录，校验全量 mid=44 一致性
            var rtReloaded = CreateRuntime(BuildOptions(dir), clock);
            var (reloginFrames, _) = SendSession(rtReloaded);
            var relogin44 = Messages.ParseMid44ActorPlayerSkill(reloginFrames.First(f => f.Mid == 44).Body);
            Require(relogin44.Clear && relogin44.Skills.SequenceEqual([(911L, 3L), (915L, 1L), (917L, 1L)]),
                "Relogin mid=44 must reflect persisted skill levels");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T4: 全部 6 种 OpResult(25000..25005) 与零副作用
    // =====================================================================
    private static void UpgradeErrorBranchesAndAtomicity()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-28T11:00:00+08:00"));
        var state = BaseState(commanderLevel: 1, gold: 20_000);
        // 把 911 设为满级 5，确保当前 sumLevel = 5（可进第 1 层 4，但不足第 2 层 10）
        PlayerSkillState.SetLevel(state, 911, 5);
        var dir = CreateArea("errors", state);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            var (_, badReplies) = SendSession(rt,
                (45, UpgradeReq(999, 1)),                                   // 25000 不存在
                (45, UpgradeReq(911, 6)),                                   // 25001 已满级
                (45, UpgradeReq(916, 1)),                                   // 25002 第 2 层需要 sum>=10 (当前 5)
                (45, UpgradeReq(915, 0)),                                   // 25005 目标等级 0
                (45, UpgradeReq(915, 6)),                                   // 25005 目标等级 > MaxLevel
                (45, [0x08, 0x80]));                                        // 25005 损坏 varint

            var rcs = badReplies.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 45)
                .Select(f => (int)ParseOp(f.Body).Result).ToArray();
            var expected = new[]
            {
                Consts.OP_PLAYER_SKILL_NOT_EXIST,
                Consts.OP_PLAYER_SKILL_IS_FULL,
                Consts.OP_PLAYER_SKILL_LAYER_NOT_OPEN,
                Consts.OP_PLAYER_SKILL_PARAM_ERROR,
                Consts.OP_PLAYER_SKILL_PARAM_ERROR,
                Consts.OP_PLAYER_SKILL_PARAM_ERROR
            };
            Require(rcs.SequenceEqual(expected),
                $"OpResult error codes mismatch: got [{string.Join(",", rcs)}], expected [{string.Join(",", expected)}]");
            Require(!badReplies.Any(f => f.Mid is 44 or 12), "Rejected mid=45 must not emit mid=44 or mid=12");

            // 校验 25004 金币不足（原子不扣费）：升 915 到 5 级需要 1000+2000+3000+4000+5000 = 15000；把金币减到 14000 后测试 0->5 失败且保持 14000
            rt.State.Mutate(d => ItemLedger.ConsumeItem(d, 1, 6_000, track: false), save: true);
            var (_, costFail) = SendSession(rt, (45, UpgradeReq(915, 5)));
            Require(costFail.Count == 1 && ParseOp(costFail[0].Body) == (45UL, (ulong)Consts.OP_PLAYER_SKILL_COST_NOT_ENOUGH),
                "Insufficient gold must return OP_PLAYER_SKILL_COST_NOT_ENOUGH (25004)");
            var snap = rt.State.Snapshot();
            Require(ItemLedger.Count(snap, 1) == 14_000 && PlayerSkillState.GetStoredLevel(snap, 915) == 0,
                "Failed multi-level upgrade must be completely atomic (no gold consumed, skill still locked)");

            // 校验 25003 非法层配置分支
            var badLayerDef = new PlayerSkillData.SkillDef(911L, 100, 1, 0, 0, Layer: 99, MaxLevel: 5);
            var layerErr = rt.DefaultContext.PlayerSkills.UpgradeWithDef(badLayerDef, 2);
            Require(layerErr.OpResult == Consts.OP_PLAYER_SKILL_LAYER_CFG_ERROR,
                $"Invalid layer def must return {Consts.OP_PLAYER_SKILL_LAYER_CFG_ERROR}, got {layerErr.OpResult}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T5: 指挥官等级提升实时推送 mid=44 (clear=false)
    // =====================================================================
    private static void ActorLevelUpPushesMid44Delta()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-28T12:00:00+08:00"));
        const ulong mailId = 950001;
        var mails = new List<object?>
        {
            new OrderedMap
            {
                ["id"] = (long)mailId,
                ["title"] = "Commander Exp",
                ["body"] = "Level up to unlock 915",
                ["status"] = 0L,
                ["items"] = new List<object?> { new List<object?> { 1000L, 700L } } // Lv 1(0) + 700 -> Lv 4 (100+200+290=590, 解锁 Lv 4 的 915)
            }
        };
        var dir = CreateArea("lvup", BaseState(commanderLevel: 1), mails);
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);
            var (_, replies) = SendSession(rt, (38, Wire.Ld(1, Wire.Pack([mailId]))));
            var m44 = replies.FirstOrDefault(f => f.Mid == 44).Body;
            Require(m44 is not null, "Level up via mail claim must push incremental mid=44");
            var parsed = Messages.ParseMid44ActorPlayerSkill(m44!);
            Require(!parsed.Clear && parsed.Skills.SequenceEqual([(915L, 1L)]),
                "Incremental mid=44 on reaching Lv 5 must contain [(915, 1)]");
            Require(PlayerSkillState.GetStoredLevel(rt.State.Snapshot(), 915) == 1,
                "Newly unlocked skill 915 must persist in savestate");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T6: 编队技能解锁校验联动
    // =====================================================================
    private static void TeamSkillUnlockValidation()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-11-28T13:00:00+08:00"));
        var dir = CreateArea("team-unlock", BaseState(commanderLevel: 1, gold: 50_000));
        try
        {
            var rt = CreateRuntime(BuildOptions(dir), clock);

            // 1) Lv 1 未解锁 915 时编队保存被拒 (20121)；解锁 915 后放行 (0)
            // 2) 训练关 mid=168 使用合法但未个人解锁的 918 仍允许通过 (0)
            var (_, replies) = SendSession(rt,
                (27, CreateTeamReq(0, [911, 915, 0])),
                (45, UpgradeReq(915, 1)),
                (27, CreateTeamReq(0, [911, 915, 0])),
                (168, Wire.Cat(Wire.Vi(1, 716), Wire.Ld(2, Wire.Vi(2, 100004)), Wire.Ld(3, Wire.Pack([918UL])))));

            var op27s = replies.Where(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 27)
                .Select(f => (int)ParseOp(f.Body).Result).ToArray();
            Require(op27s.SequenceEqual([Consts.OP_TEAM_PLAYER_SKILL_INVALID, Consts.OP_OK]),
                $"Team skill unlock validation mismatch: got [{string.Join(",", op27s)}]");

            var op168 = replies.First(f => f.Mid == 10 && ParseOp(f.Body).MsgId == 168);
            Require(ParseOp(op168.Body).Result == Consts.OP_OK, "Training team should still allow valid skills");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // T7: Oracle 隔离检查
    // =====================================================================
    private static void OracleIsolationPreservesStaticMid44()
    {
        var clock = new MutableClock(DateTimeOffset.FromUnixTimeSeconds(1794400000));
        var dir = CreateArea("oracle");
        try
        {
            var opt = BuildOptions(dir, "--tutorial-reward", "0", "--tutorial-team", "0", "--sweep-settle", "0");
            var rt = CreateRuntime(opt, clock);
            var patched = rt.Patcher.Patch(rt.Replay.State, 300001);
            var replay44 = rt.Replay.State.First(f => ReplayFrames.Mid(f) == 44);
            var patched44 = patched.First(f => ReplayFrames.Mid(f) == 44);
            Require(patched44.AsSpan().SequenceEqual(replay44),
                "Oracle login frame mid=44 must stay byte-identical to replay");
            Require(!rt.State.Snapshot().ContainsKey(PlayerSkillState.KeyPlayerSkills),
                "Untouched oracle save must not create playerSkills key");
        }
        finally { Cleanup(dir); }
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
