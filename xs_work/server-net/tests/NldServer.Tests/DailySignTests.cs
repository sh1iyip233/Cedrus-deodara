using System.Buffers.Binary;
using System.Globalization;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

internal static class DailySignTests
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
        evidenceRoot = Path.Combine(root, "evidence", "daily-sign");
        return
        [
            ("DailySign 14-day two-cycle progression and wraparound", TwoCycleProgressionAndWrap),
            ("DailySign 05:00 game-day rollover prevents midnight double-sign and avoids lockout", GameDayRolloverAndIdempotency),
            ("DailySign ActorLevel(10) unlock gate returns OpResult(135, 10011) when Lv < 10", ActorLevelUnlockGate),
            ("DailySign item overflow falls back to MailID 3000003 without numeric overflow", OverflowMailFallback),
            ("DailySign login syncs logic[0/5/8/208] and online heartbeat across 05:00 pushes mid=15 + mid=155", LoginSyncAndOnlineDayChange),
            ("DailySign SessionHandler mid=135 emits mid=23(24) -> mid=12 -> mid=15 -> mid=16 -> mid=10 and rejects duplicate with 10013", SessionMid135Flow),
            ("DailySign oracle isolation preserves --save 0 and untouched G3 login bytes", OracleAndNoSaveIsolation),
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap state)
    {
        var dir = Path.Combine(evidenceRoot, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state, 1);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
        File.Copy(Path.Combine(serverDir, "mails.json"), Path.Combine(dir, "mails.json"), true);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static void CleanupArea(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static ServerRuntime CreateRuntime(string dataDir, IClock clock, bool save = true, bool tutorialReward = false)
    {
        var opts = Options.Parse(new[]
        {
            "--data-dir", dataDir,
            "--capture-dir", captureDir,
            "--rng-seed", "20261111",
            "--save", save ? "1" : "0",
            "--tutorial-reward", tutorialReward ? "1" : "0",
            "--tutorial-team", "0",
            "--sweep-settle", "0",
            "--battle-mids", ""
        });
        return new(opts, clock, new Log(null, clock, TextWriter.Null));
    }

    private static OrderedMap BaseSeededState(long level = 10)
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["8"] = level;
        state.Map("logic")["7"] = 0L;
        state.Map("logic")["24"] = 0L;
        state.Map("items")["4"] = new List<object?> { 100L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["2"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        return state;
    }

    private static long ItemCount(OrderedMap data, long id) =>
        data.Map("items").Get(id.ToString(CultureInfo.InvariantCulture)) is List<object?> { Count: > 0 } item ? J.Int(item[0]) : 0L;

    private static List<(int Mid, byte[] Body)> ReadServerFrames(MemoryStream stream)
    {
        stream.Position = 0;
        var list = new List<(int Mid, byte[] Body)>();
        while (FrameCodec.ReadAsync(stream).AsTask().GetAwaiter().GetResult() is { } raw)
        {
            if (raw.Length < 2) continue;
            list.Add((BinaryPrimitives.ReadUInt16LittleEndian(raw), raw[2..]));
        }
        return list;
    }

    private static byte[] EncodeClientFrame(int mid, byte[] body, Rc4 rc4, uint seq = 1)
    {
        var plain = new byte[6 + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(0, 2), (ushort)mid);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2, 4), seq);
        body.CopyTo(plain, 6);
        var cipher = rc4.Xor(plain);
        var framed = new byte[4 + cipher.Length];
        BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(0, 4), cipher.Length);
        cipher.CopyTo(framed, 4);
        return framed;
    }

    private static void TwoCycleProgressionAndWrap()
    {
        var dir = CreateArea("cycles", BaseSeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T14:45:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            Require(DailySignService.Cycles.Count == 2 && DailySignService.Cycles[0].MailId == Consts.MAIL_DAILY_SIGN,
                "DailySignService.Cycles must reflect 2 DataSign cycles with MailID 3000003");

            (long Id, long Count, long ExpectedNextCount)[] expected =
            [
                (4, 60, 1),
                (1110001, 1, 2),
                (2, 50, 3),
                (4, 60, 4),
                (1110001, 1, 5),
                (2, 50, 6),
                (1220104, 1, 10000),
                (4, 60, 10001),
                (1110001, 1, 10002),
                (2, 50, 10003),
                (4, 60, 10004),
                (1110001, 1, 10005),
                (2, 50, 10006),
                (1220104, 1, 0),
            ];

            for (var day = 0; day < expected.Length; day++)
            {
                var stepClock = clock.UtcNow.AddDays(day);
                var result = DailySignService.Sign(runtime.State, stepClock, saveEnabled: true, strictUnlock: true, mail: runtime.Mail);
                Require(!result.AlreadySigned && result.OpResult == Consts.OP_OK, $"day {day} should succeed");
                Require(result.Reward is not null, $"day {day} reward missing");
                Require(result.Reward!.Id == expected[day].Id && result.Reward.Count == expected[day].Count,
                    $"day {day} expected ({expected[day].Id}, {expected[day].Count}), got ({result.Reward.Id}, {result.Reward.Count})");
                Require(result.NewSignCount == expected[day].ExpectedNextCount,
                    $"day {day} expected logic[7]={expected[day].ExpectedNextCount}, got {result.NewSignCount}");

                // Client SignObjAccumulate._CheckIsTimeToday check (05:00 UTC+8 boundary):
                // same game-day: signTime == gameDayStart (05:00) -> today5am <= signTime < tomorrow5am -> already signed
                var (gameDayStart, nextGameDayStart) = GameClock.DayWindowUnix(stepClock);
                Require(result.NewSignTime == gameDayStart && result.NewSignTime < nextGameDayStart,
                    $"day {day} signTime {result.NewSignTime} expected {gameDayStart} (< {nextGameDayStart})");
            }

            var finalData = runtime.State.Snapshot();
            Require(ItemCount(finalData, 4) == 100 + 240, $"stamina expected 340, got {ItemCount(finalData, 4)}");
            Require(ItemCount(finalData, 1110001) == 4, $"tickets expected 4, got {ItemCount(finalData, 1110001)}");
            Require(ItemCount(finalData, 2) == 500 + 200, $"diamonds expected 700, got {ItemCount(finalData, 2)}");
            Require(ItemCount(finalData, 1220104) == 2, $"day7 item expected 2, got {ItemCount(finalData, 1220104)}");
            Require(finalData.Map("logic").Int("7") == 0L, "after 14 days logic[7] must wrap back to 0");
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private static void GameDayRolloverAndIdempotency()
    {
        var dir = CreateArea("rollover", BaseSeededState());
        try
        {
            var evening = DateTimeOffset.Parse("2026-11-21T18:00:00+08:00");
            var postMidnightBefore5 = DateTimeOffset.Parse("2026-11-22T01:00:00+08:00");
            var before5Edge = DateTimeOffset.Parse("2026-11-22T04:59:59+08:00");
            var at5Rollover = DateTimeOffset.Parse("2026-11-22T05:00:00+08:00");
            var day3EarlyMorning = DateTimeOffset.Parse("2026-11-23T02:30:00+08:00");
            var day3After5 = DateTimeOffset.Parse("2026-11-23T05:00:00+08:00");

            var clock = new MutableClock(evening);
            var runtime = CreateRuntime(dir, clock);

            // Game day 1 (2026-11-21 18:00)
            var first = DailySignService.Sign(runtime.State, evening, saveEnabled: true);
            Require(!first.AlreadySigned && first.OpResult == Consts.OP_OK && first.NewSignCount == 1, "first sign failed");

            // 2026-11-22 01:00 & 04:59:59 are still in 2026-11-21 game day -> MUST reject with SignDone (10013)
            foreach (var sameGameDay in new[] { postMidnightBefore5, before5Edge })
            {
                var dup = DailySignService.Sign(runtime.State, sameGameDay, saveEnabled: true);
                Require(dup.AlreadySigned && dup.OpResult == Consts.OP_SIGN_DONE && dup.NewSignCount == 1,
                    $"before 05:00 ({sameGameDay}) should reject with 10013, got op={dup.OpResult} count={dup.NewSignCount}");
                Require(dup.Frames.Length == 1 && dup.Frames[0].Mid == 10 &&
                        Messages.Number(Messages.ParsePairs(dup.Frames[0].Body), 2) == Consts.OP_SIGN_DONE,
                    "duplicate sign reply must be OpResult(135, 10013)");
            }
            Require(ItemCount(runtime.State.Snapshot(), 4) == 160, "duplicate same-game-day sign must not add extra stamina");

            // At 05:00:00+08 -> rolls over to 2026-11-22 game day -> day 2 allowed
            var day2 = DailySignService.Sign(runtime.State, at5Rollover, saveEnabled: true);
            Require(!day2.AlreadySigned && day2.OpResult == Consts.OP_OK && day2.NewSignCount == 2 && day2.Reward?.Id == 1110001,
                "05:00 rollover must advance to day 2");

            // Signing at 2026-11-23 02:30 (still 2026-11-22 game day -> already signed today!)
            var dupDay2 = DailySignService.Sign(runtime.State, day3EarlyMorning, saveEnabled: true);
            Require(dupDay2.AlreadySigned && dupDay2.OpResult == Consts.OP_SIGN_DONE, "2026-11-23 02:30 belongs to 2026-11-22 game day");

            // Wait until 2026-11-23 05:00 -> day 3 allowed (even if previous sign had been in early morning, no future-day lockout)
            var day3 = DailySignService.Sign(runtime.State, day3After5, saveEnabled: true);
            Require(!day3.AlreadySigned && day3.OpResult == Consts.OP_OK && day3.NewSignCount == 3 && day3.Reward?.Id == 2,
                "2026-11-23 05:00 must advance to day 3");
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private static void ActorLevelUnlockGate()
    {
        var dir = CreateArea("unlock", BaseSeededState(level: 9));
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T15:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock, save: true, tutorialReward: true);

            // Via SessionHandler with --tutorial-reward 1: Lv 9 rejected with 10011
            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var reqBytes = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(135, [], up, seq: 1));
            using (var s1 = new DuplexStream(reqBytes))
            {
                new SessionHandler(runtime).RunAsync(s1, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames = ReadServerFrames(s1.Output);
                Require(frames.Count == 2 && frames[1].Mid == 10, $"expected [2, 10] when Lv < 10, got [{string.Join(", ", frames.Select(f => f.Mid))}]");
                var op = Messages.ParsePairs(frames[1].Body);
                Require(Messages.Number(op, 1) == 135 && Messages.Number(op, 2) == Consts.OP_ACTOR_LEVEL_NOT_ENOUGH,
                    $"expected OpResult(135, 10011), got ({Messages.Number(op, 1)}, {Messages.Number(op, 2)})");
            }
            var snapLocked = runtime.State.Snapshot();
            Require(snapLocked.Map("logic").Int("7") == 0L && snapLocked.Map("logic").Int("24") == 0L, "locked sign must not advance logic");
            Require(ItemCount(snapLocked, 4) == 100L, "locked sign must not grant stamina");

            // Upgrade commander to Lv 10 -> mid=135 succeeds
            runtime.State.Mutate(d => d.Map("props")["8"] = 10L, save: true);
            var up2 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var reqBytes2 = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(135, [], up2, seq: 1));
            using (var s2 = new DuplexStream(reqBytes2))
            {
                new SessionHandler(runtime).RunAsync(s2, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames = ReadServerFrames(s2.Output);
                Require(frames.Any(f => f.Mid == 23) && frames.Last().Mid == 10, "Lv 10 sign must grant rewards");
                var op = Messages.ParsePairs(frames.Last().Body);
                Require(Messages.Number(op, 2) == Consts.OP_OK, "Lv 10 sign OpResult must be 0");
            }
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private static void OverflowMailFallback()
    {
        var state = BaseSeededState(level: 20);
        // Set item 4 (Day 1 reward = +60) near Item_Max_Default (2_000_000_000) so +60 overflows cap
        state.Map("items")["4"] = new List<object?> { Consts.ITEM_MAX_DEFAULT - 10L, Consts.DEFAULT_ITEM_EXPIRY };
        var dir = CreateArea("overflow", state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T15:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var mailsBefore = runtime.Mail.Load().Count;

            var res = DailySignService.Sign(runtime.State, clock.UtcNow, saveEnabled: true, strictUnlock: true, mail: runtime.Mail);
            Require(!res.AlreadySigned && res.OpResult == Consts.OP_OK && res.DeliveredByMail,
                "overflow sign reward must fall back to MailID 3000003");
            Require(res.Frames.Select(f => f.Mid).SequenceEqual([15, 10]),
                $"overflow sign should emit [15, 10] without mid=23/12, got [{string.Join(", ", res.Frames.Select(f => f.Mid))}]");
            Require(res.NewSignCount == 1, "overflow sign must still advance logic[7]");

            var snap = runtime.State.Snapshot();
            Require(ItemCount(snap, 4) == Consts.ITEM_MAX_DEFAULT - 10L, "item 4 must not overflow above cap");

            var mailsAfter = runtime.Mail.Load().Cast<OrderedMap>().ToList();
            Require(mailsAfter.Count == mailsBefore + 1, "must append 1 overflow mail");
            var signMail = mailsAfter[^1];
            Require(signMail.Int("mailId") == Consts.MAIL_DAILY_SIGN, $"expected mailId=3000003, got {signMail.Int("mailId")}");
            Require(J.Str(signMail["title"]) == DailySignService.OverflowMailTitle, "mail title mismatch");
            var mailItems = signMail.List("items").Cast<List<object?>>().ToList();
            Require(mailItems.Count == 1 && J.Int(mailItems[0][0]) == 4L && J.Int(mailItems[0][1]) == 60L,
                "overflow mail items must carry 4x60");
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private static void LoginSyncAndOnlineDayChange()
    {
        var state = BaseSeededState(level: 15);
        TaskState.StatusMap(state, create: true)["5010001"] = 1L;
        var dir = CreateArea("online-daychange", state);
        try
        {
            var day1 = DateTimeOffset.Parse("2026-11-21T20:00:00+08:00");
            var clock = new MutableClock(day1);
            var runtime = CreateRuntime(dir, clock, save: true, tutorialReward: true);

            // First login initializes logic[0/5/8/208]
            var login1 = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);
            var snap1 = runtime.State.Snapshot();
            var logic1 = snap1.Map("logic");
            var expectedDayEnd1 = GameClock.DayWindowUnix(day1).End;
            var expectedWeekEnd1 = GameClock.WeekWindowUnix(day1).End;
            var expectedMonthEnd1 = GameClock.MonthWindowUnix(day1).End;
            Require(logic1.Int("0") == expectedDayEnd1, $"logic[0] expected {expectedDayEnd1}, got {logic1.Int("0")}");
            Require(logic1.Int("5") == expectedWeekEnd1, $"logic[5] expected {expectedWeekEnd1}, got {logic1.Int("5")}");
            Require(logic1.Int("8") == expectedMonthEnd1, $"logic[8] expected {expectedMonthEnd1}, got {logic1.Int("8")}");
            Require(logic1.Int("208") == 1L, $"logic[208] TotalLoginDays expected 1, got {logic1.Int("208")}");

            var mid15Login = Messages.ParseMid15(login1.First(f => ReplayFrames.Mid(f) == 15)[2..]).Map("logic");
            Require(mid15Login.Int("0") == expectedDayEnd1 && mid15Login.Int("208") == 1L,
                "login mid=15 must include logic[0] and logic[208]");

            // Same-day relogin keeps TotalLoginDays = 1
            clock.UtcNow = DateTimeOffset.Parse("2026-11-22T03:00:00+08:00");
            _ = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);
            Require(runtime.State.Snapshot().Map("logic").Int("208") == 1L, "same-game-day relogin must keep logic[208]=1");

            // Sign on day 1 before rollover, then simulate online crossing 05:00 via mid=3 heartbeat
            var signDay1 = DailySignService.Sign(runtime.State, clock.UtcNow, saveEnabled: true, strictUnlock: true);
            Require(!signDay1.AlreadySigned && signDay1.NewSignCount == 1, "day 1 sign failed");

            // Same-day heartbeat before 05:00 does NOT push day change
            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            using (var sBefore = new DuplexStream(Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(3, Wire.Vi(1, 100UL), up, seq: 1))))
            {
                new SessionHandler(runtime).RunAsync(sBefore, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames = ReadServerFrames(sBefore.Output);
                Require(!frames.Any(f => f.Mid == 155), "before 05:00 heartbeat must not emit mid=155");
            }

            // Cross 2026-11-22 05:00:00+08 -> heartbeat pushes mid=15(logic[0,5,8,7,24,208]) + mid=155(G_Clt_DayChange)
            clock.UtcNow = DateTimeOffset.Parse("2026-11-22T05:00:01+08:00");
            var up2 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            using (var sAfter = new DuplexStream(Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(3, Wire.Vi(1, 101UL), up2, seq: 1),
                EncodeClientFrame(135, [], up2, seq: 2))))
            {
                new SessionHandler(runtime).RunAsync(sAfter, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames = ReadServerFrames(sAfter.Output);
                var idx155 = frames.FindIndex(f => f.Mid == 155);
                var idx15 = idx155 - 1;
                Require(idx155 > 0 && frames[idx15].Mid == 15,
                    $"crossing 05:00 heartbeat must emit mid=15 followed by mid=155, got [{string.Join(", ", frames.Select(f => f.Mid))}]");
                var deltaLogic = Messages.ParseMid15(frames[idx15].Body).Map("logic");
                var expectedDayEnd2 = GameClock.DayWindowUnix(clock.UtcNow).End;
                Require(deltaLogic.Int("0") == expectedDayEnd2 && deltaLogic.Int("208") == 2L && deltaLogic.Int("7") == 1L,
                    $"heartbeat mid=15 delta mismatch: 0={deltaLogic.Int("0")}, 208={deltaLogic.Int("208")}, 7={deltaLogic.Int("7")}");

                // Subsequent mid=135 in the same online session succeeds for Day 2
                var op135 = frames.Last(f => f.Mid == 10);
                Require(Messages.Number(Messages.ParsePairs(op135.Body), 1) == 135 &&
                        Messages.Number(Messages.ParsePairs(op135.Body), 2) == Consts.OP_OK,
                    "mid=135 after online 05:00 rollover must succeed");
                Require(runtime.State.Snapshot().Map("logic").Int("7") == 2L, "logic[7] must advance to 2 after online rollover sign");
            }
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private static void SessionMid135Flow()
    {
        var state = BaseSeededState(level: 10);
        TaskState.StatusMap(state, create: true)["5010001"] = 1L;
        var dir = CreateArea("session", state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T15:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock, save: true, tutorialReward: true);
            Require(SessionHandler.ExtendedMids.Contains(135), "ExtendedMids must contain 135");
            Require(!SessionHandler.ImplementedMids.Contains(135), "ImplementedMids must remain frozen 18 oracle mids");

            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var inputBytes = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(135, [], up, seq: 1),
                EncodeClientFrame(135, [], up, seq: 2));

            using var stream = new DuplexStream(inputBytes);
            new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:test").GetAwaiter().GetResult();

            var frames = ReadServerFrames(stream.Output);
            // Frame 0: mid=2 hello, Frames 1..4/5: mid=23, mid=12, mid=15, [mid=16], mid=10, Last: mid=10(135, 10013)
            Require(frames[0].Mid == 2, "frame 0 should be hello mid=2");
            var mids = frames.Skip(1).Select(f => f.Mid).ToArray();
            Require(mids.Length >= 5 && mids[0] == 23 && mids[1] == 12 && mids[2] == 15 && mids[^2] == 10 && mids[^1] == 10,
                $"expected sign reply sequence 23,12,15,[16],10,10, got [{string.Join(", ", mids)}]");

            var m23 = Messages.ParsePairs(frames[1].Body);
            Require(Messages.Number(m23, 1) == (ulong)Consts.SRC_SIGN, "mid=23 source must be 24 (ItemSource.Sign)");
            Require(Messages.Number(m23, 2) == 1UL, "mid=23 sourceId must be cycle 1");
            var m23Fields = Wire.Walk(frames[1].Body).ToList();
            var ids = Wire.Unpack(m23Fields.First(f => f.Number == 3 && f.Type == 2).Bytes);
            var counts = Wire.Unpack(m23Fields.First(f => f.Number == 4 && f.Type == 2).Bytes);
            Require(ids.SequenceEqual([4UL]) && counts.SequenceEqual([60UL]), "mid=23 day 1 reward must be 4x60");

            var m12 = Messages.ParseMid12(frames[2].Body).Map("items");
            Require(J.Int(m12.List("4")[0]) == 160, $"mid=12 stamina expected 160, got {J.Int(m12.List("4")[0])}");

            var m15Fields = Wire.Walk(frames[3].Body).ToList();
            Require(m15Fields.All(f => !(f.Number == 1 && f.Type == 0 && f.NumberValue != 0)), "mid=15 sign update must be incremental (isAll=0)");
            var m15 = Messages.ParseMid15(frames[3].Body);
            var logic = m15.Map("logic");
            var expectedAnchor = DailySignService.ComputeTimeWindow(clock.UtcNow).SignAnchor;
            Require(logic.Int("7") == 1 && logic.Int("24") == expectedAnchor,
                $"mid=15 logic mismatch: 7={logic.Int("7")}, 24={logic.Int("24")} vs {expectedAnchor}");

            var m10Ok = Messages.ParsePairs(frames[^2].Body);
            Require(Messages.Number(m10Ok, 1) == 135 && Messages.Number(m10Ok, 2) == Consts.OP_OK, "mid=10 OpResult(135, 0) expected");

            var m10Dup = Messages.ParsePairs(frames[^1].Body);
            Require(Messages.Number(m10Dup, 1) == 135 && Messages.Number(m10Dup, 2) == Consts.OP_SIGN_DONE,
                $"duplicate mid=135 expected OpResult(135, 10013), got ({Messages.Number(m10Dup, 1)}, {Messages.Number(m10Dup, 2)})");

            // Reload savestate.json to verify persistence
            var reloaded = PlayerState.Load(dir).Snapshot();
            Require(reloaded.Map("logic").Int("7") == 1 && reloaded.Map("logic").Int("24") == expectedAnchor,
                "savestate.json should persist logic[7]=1 and logic[24]=signAnchor");
            Require(ItemCount(reloaded, 4) == 160, "savestate.json should persist granted item 4=160");
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private static void OracleAndNoSaveIsolation()
    {
        var dir = CreateArea("oracle-iso", PlayerState.Defaults());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T15:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock, save: false, tutorialReward: false);

            var res = DailySignService.Sign(runtime.State, clock.UtcNow, saveEnabled: false, strictUnlock: true, mail: runtime.Mail);
            Require(res.Frames.Length == 1 && res.Frames[0].Mid == 10 &&
                    Messages.Number(Messages.ParsePairs(res.Frames[0].Body), 2) == 0,
                "--save 0 sign must emit bare OpResult(135, 0)");

            var patched = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);
            Require(patched.Length > 0, "oracle patch should succeed");
            var snap = runtime.State.Snapshot();
            Require(!snap.Map("logic").ContainsKey("0") && !snap.Map("logic").ContainsKey("208"),
                "oracle/no-save login must not add logic[0] or logic[208]");
            Require(DailySignService.PollDayChangeFrames(runtime.State, runtime.Options, clock.UtcNow.AddDays(1)) is null,
                "PollDayChangeFrames must return null when save is disabled or oracle save");
        }
        finally
        {
            CleanupArea(dir);
        }
    }

    private sealed class MutableClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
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
        protected override void Dispose(bool disposing)
        {
            if (disposing) { incoming.Dispose(); Output.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
