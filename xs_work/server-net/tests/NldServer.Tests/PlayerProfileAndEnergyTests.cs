using System.Buffers.Binary;
using System.Globalization;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

internal static class PlayerProfileAndEnergyTests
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
        evidenceRoot = Path.Combine(root, "evidence", "profile-energy");
        return
        [
            ("Profile mid=60 SetHeadicon unlock validation and props[3] persistence", SetHeadiconFlow),
            ("Profile mid=65 SetActorBase partial/clear/validation & mid=196 alignment", SetActorBaseAndCardFlow),
            ("Profile dynamic mid=185/187 login frames and online headicon diff push", LoginAndOnlineAvatarFlow),
            ("Energy 240s natural recovery, remainder, cap stop, heartbeat push & legacy migration", NaturalEnergyRecoveryFlow),
            ("Profile mid=191/192 cloud storage & mid=175 CheckItem red-dot lifecycle", CloudStorageAndCheckItemFlow),
            ("Profile/Energy oracle isolation preserves untouched/no-save login bytes", OracleIsolationFlow),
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
        if (File.Exists(Path.Combine(serverDir, "cultivation.json")))
            File.Copy(Path.Combine(serverDir, "cultivation.json"), Path.Combine(dir, "cultivation.json"), true);
        if (File.Exists(Path.Combine(serverDir, "shop.json")))
            File.Copy(Path.Combine(serverDir, "shop.json"), Path.Combine(dir, "shop.json"), true);
        File.WriteAllText(Path.Combine(dir, "raffle_variant.txt"), "il=all,dupil=0");
        return dir;
    }

    private static void CleanupArea(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    private static OrderedMap ActiveSeededState()
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("props")["1"] = 17179171L;
        state.Map("props")["8"] = 5L;
        state.Map("props")["13"] = 100001L;
        state.Map("sprops")["2"] = "TestCommander";
        state.Map("items")["4"] = new List<object?> { 100L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["2"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 0L, 0L, 1L, 0L };
        TaskState.StatusMap(state, create: true)["5010001"] = 1L;
        return state;
    }

    private static long ItemCount(OrderedMap data, long id) =>
        data.Map("items").Get(id.ToString(CultureInfo.InvariantCulture)) is List<object?> { Count: > 0 } item ? J.Int(item[0]) : 0L;

    private static ServerRuntime CreateRuntime(string dataDir, IClock clock, bool save = true, bool tutorialReward = true)
    {
        var opts = Options.Parse(
        [
            "--data-dir", dataDir,
            "--capture-dir", captureDir,
            "--rng-seed", "20261111",
            "--save", save ? "1" : "0",
            "--tutorial-reward", tutorialReward ? "1" : "0",
            "--tutorial-team", "0",
            "--sweep-settle", "1",
            "--battle-mids", ""
        ]);
        return new(opts, clock, new Log(null, clock, TextWriter.Null));
    }

    private static byte[] EncodeClientFrame(int mid, byte[] body, Rc4 rc4)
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

    private static void SetHeadiconFlow()
    {
        var state = ActiveSeededState();
        state.Map("items")["10040603"] = new List<object?> { 1L, 0L }; // unlocks 10000603 via OR rule
        state.Map("items")["90000001"] = new List<object?> { 1L, 0L }; // opens 2026-11-07 05:00:00+08
        var dir = CreateArea("headicon", state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-06T20:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            Require(SessionHandler.ExtendedMids.Contains(60), "ExtendedMids must contain 60");

            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var reqBytes = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(60, Wire.Vi(1, 10000201UL), up), // locked char
                EncodeClientFrame(60, Wire.Vi(1, 90000001UL), up), // timed lock before open
                EncodeClientFrame(60, Wire.Vi(1, 10000603UL), up), // OR item rule
                EncodeClientFrame(60, Wire.Vi(1, 10000101UL), up)  // owned char 100001
            );
            using var stream = new DuplexStream(reqBytes);
            new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:test").GetAwaiter().GetResult();

            var frames = ReadServerFrames(stream.Output);
            var op60 = frames.Where(f => f.Mid == 10 && Messages.Number(Messages.ParsePairs(f.Body), 1) == 60)
                .Select(f => (long)Messages.Number(Messages.ParsePairs(f.Body), 2))
                .ToArray();
            Require(op60.SequenceEqual([1L, 1L, 0L, 0L]), $"expected mid=60 results [1,1,0,0], got [{string.Join(",", op60)}]");

            var reloaded = PlayerState.Load(dir).Snapshot();
            Require(reloaded.Map("props").Int("3") == 10000101L, $"props[3] expected 10000101, got {reloaded.Map("props").Int("3")}");

            // Advance past 2026-11-07 05:00+08 -> 90000001 should now succeed
            clock.UtcNow = DateTimeOffset.Parse("2026-11-07T06:00:00+08:00");
            var timedRes = runtime.Profile.SetHeadicon(90000001L, saveEnabled: true);
            Require(timedRes.Any(m => m.Mid == 10 && Messages.Number(Messages.ParsePairs(m.Body), 2) == 0),
                "timed headicon 90000001 should unlock after OpenTime");
        }
        finally { CleanupArea(dir); }
    }

    private static void SetActorBaseAndCardFlow()
    {
        var state = ActiveSeededState();
        state.Map("props")["3"] = 10000101L;
        state.Map("levels")["100005"] = new List<object?> { 1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
        var dir = CreateArea("actorbase", state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-06T20:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            Require(SessionHandler.ExtendedMids.Contains(65), "ExtendedMids must contain 65");

            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var reqBytes = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(65, Wire.Cat(Wire.Vi(1, 1106UL), Wire.Ld(2, Utf8.Encode("Hello Cedrus"))), up),
                EncodeClientFrame(65, Wire.Ld(2, Utf8.Encode("Only Desc")), up), // preserve birthday 1106
                EncodeClientFrame(65, Wire.Ld(2, []), up), // empty desc clears signature
                EncodeClientFrame(65, Wire.Ld(2, Utf8.Encode("bad\nline")), up), // control char rejected
                EncodeClientFrame(195, Wire.Vi(1, 17179171UL), up)
            );
            using var stream = new DuplexStream(reqBytes);
            new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:test").GetAwaiter().GetResult();

            var frames = ReadServerFrames(stream.Output);
            var op65 = frames.Where(f => f.Mid == 10 && Messages.Number(Messages.ParsePairs(f.Body), 1) == 65)
                .Select(f => (long)Messages.Number(Messages.ParsePairs(f.Body), 2))
                .ToArray();
            Require(op65.SequenceEqual([0L, 0L, 0L, Consts.OP_TXT_INVALID]),
                $"expected mid=65 results [0,0,0,2], got [{string.Join(",", op65)}]");

            var reloaded = PlayerState.Load(dir).Snapshot();
            Require(reloaded.Map("props").Int("11") == 1106L, $"props[11] birthday expected 1106, got {reloaded.Map("props").Int("11")}");
            Require(J.Str(reloaded.Map("sprops").Get("12", "x")) == "", $"sprops[12] expected cleared empty string");

            // Check aligned G_Clt_PlayerCard field numbers (f4=head_icon, f5=level, f9=avatar, f13=max_main_level_id)
            var m196 = frames.Last(f => f.Mid == 196).Body;
            var pairs196 = Messages.ParsePairs(m196);
            Require(Messages.Number(pairs196, 4) == 10000101UL, $"mid=196 f4 head_icon expected 10000101, got {Messages.Number(pairs196, 4)}");
            Require(Messages.Number(pairs196, 5) == 5UL, $"mid=196 f5 level expected 5, got {Messages.Number(pairs196, 5)}");
            Require(Messages.Number(pairs196, 9) == 100001UL, $"mid=196 f9 avatar expected 100001, got {Messages.Number(pairs196, 9)}");
            Require(Messages.Number(pairs196, 13) == 100005UL, $"mid=196 f13 max_main_level expected 100005, got {Messages.Number(pairs196, 13)}");
        }
        finally { CleanupArea(dir); }
    }

    private static void LoginAndOnlineAvatarFlow()
    {
        var state = ActiveSeededState();
        var dir = CreateArea("avatar-login", state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-06T20:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            var patched = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);

            var f185 = patched.First(f => ReplayFrames.Mid(f) == 185)[2..];
            var avatarIds = Wire.Walk(f185).Where(f => f.Number == 2 && f.Type == 2)
                .Select(f => (long)Messages.Number(Messages.ParsePairs(f.Bytes), 1)).ToHashSet();
            Require(avatarIds.Contains(10000000L) && avatarIds.Contains(10000101L) && !avatarIds.Contains(10000201L),
                $"mid=185 mismatch: count={avatarIds.Count}");

            var f187 = patched.First(f => ReplayFrames.Mid(f) == 187)[2..];
            var openIds = Wire.Unpack(Wire.Walk(f187).First(f => f.Number == 1).Bytes).Select(x => (long)x).ToHashSet();
            Require(openIds.Contains(10040601L) && !openIds.Contains(90000001L),
                $"mid=187 OpenTime filtering mismatch: count={openIds.Count}");

            // Send mid=38 claiming mail containing char 100086 -> should push incremental mid=185(is_all=false, id=10008601)
            runtime.Mail.AddSystemMail(3000201, "char-unlock-100086", "unlock 100086", [(100086L, 1L)], clock.UtcNow.ToUnixTimeSeconds());
            var addedMail = runtime.Mail.Load().Cast<OrderedMap>().First(m => J.Str(m.Get("title")) == "char-unlock-100086");
            var mailId = J.UInt(addedMail["id"]);
            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var req = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(38, Wire.Vi(1, mailId), up));
            using var stream = new DuplexStream(req);
            new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:test").GetAwaiter().GetResult();

            var frames = ReadServerFrames(stream.Output);
            var delta185 = frames.FirstOrDefault(f => f.Mid == 185);
            Require(delta185.Body is not null, "claiming character mail should push incremental mid=185");
            var deltaIds = Wire.Walk(delta185.Body!).Where(f => f.Number == 2 && f.Type == 2)
                .Select(f => (long)Messages.Number(Messages.ParsePairs(f.Bytes), 1)).ToList();
            Require(deltaIds.Contains(10008601L), $"incremental mid=185 expected 10008601, got [{string.Join(",", deltaIds)}]");
        }
        finally { CleanupArea(dir); }
    }

    private static void NaturalEnergyRecoveryFlow()
    {
        var state = ActiveSeededState();
        // Legacy sign count stuck in logic["4"] alongside logic["24"]
        state.Map("logic")["4"] = 3L;
        state.Map("logic")["24"] = 1795554000L;
        // Lv 5 max energy is 220; start below cap at 215
        state.Map("items")["4"] = new List<object?> { 215L, Consts.DEFAULT_ITEM_EXPIRY };
        var dir = CreateArea("energy", state);
        try
        {
            var t0 = DateTimeOffset.Parse("2026-11-26T10:00:00+08:00");
            var clock = new MutableClock(t0);
            var runtime = CreateRuntime(dir, clock);

            // First login initializes timer after migrating legacy sign count 3 -> logic["7"]
            _ = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);
            var snap0 = runtime.State.Snapshot();
            Require(snap0.Map("logic").Int("7") == 3L, "legacy sign count must migrate from logic[4] to logic[7]");
            Require(snap0.Map("logic").Int("4") == t0.ToUnixTimeSeconds(), $"timer anchor expected {t0.ToUnixTimeSeconds()}, got {snap0.Map("logic").Int("4")}");
            Require(ItemCount(snap0, 4) == 215L, "initial login stamina should remain 215");

            // Advance 500s -> 2 ticks (480s), +2 stamina = 217, remainder 20s preserved (anchor = t0 + 480)
            clock.UtcNow = t0.AddSeconds(500);
            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            using (var s1 = new DuplexStream(Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(3, Wire.Vi(1, 1000UL), up))))
            {
                new SessionHandler(runtime).RunAsync(s1, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames = ReadServerFrames(s1.Output);
                Require(frames.Any(f => f.Mid == 12), "mid=3 heartbeat across 480s must push mid=12");
                Require(frames.Any(f => f.Mid == 15), "mid=3 heartbeat across 480s must push mid=15");
            }
            var snap1 = runtime.State.Snapshot();
            Require(ItemCount(snap1, 4) == 217L, $"expected 217 after 500s, got {ItemCount(snap1, 4)}");
            Require(snap1.Map("logic").Int("4") == t0.ToUnixTimeSeconds() + 480, "20s remainder must be preserved in logic[4]");

            // Advance 1000s more -> fills to Lv5 cap (220) and stops timer at logic["4"]=0
            clock.UtcNow = t0.AddSeconds(1500);
            var up2 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            using (var s2 = new DuplexStream(Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(3, Wire.Vi(1, 1001UL), up2))))
            {
                new SessionHandler(runtime).RunAsync(s2, "127.0.0.1:test").GetAwaiter().GetResult();
            }
            var snap2 = runtime.State.Snapshot();
            Require(ItemCount(snap2, 4) == 220L, $"expected clamped cap 220, got {ItemCount(snap2, 4)}");
            Require(snap2.Map("logic").Int("4") == 0L, $"logic[4] must stop at 0 when full, got {snap2.Map("logic").Int("4")}");

            // Further time passes at cap -> stays 220
            clock.UtcNow = t0.AddHours(2);
            EnergyService.SettleResult settleFull = default;
            runtime.State.Mutate(d => { settleFull = EnergyService.Settle(d, clock.UtcNow.ToUnixTimeSeconds()); }, save: false);
            Require(settleFull.Gained == 0 && !settleFull.Changed && settleFull.CurrentEnergy == 220L, "at cap must not overflow");

            // Sweep drops stamina below cap -> restarts logic["4"] at current clock
            runtime.State.Mutate(d =>
            {
                d.Map("levels")["100001"] = new List<object?> { 1L, new List<object?> { 1L, 1L, 1L }, new List<object?> { 1L }, 0L, 0L, 0L };
            }, save: true);
            var swWriter = new SessionWriter(Stream.Null, runtime.Log);
            runtime.Settler.SweepAsync(swWriter, 100001L, 1L).GetAwaiter().GetResult();
            var snap3 = runtime.State.Snapshot();
            var nowSec3 = clock.UtcNow.ToUnixTimeSeconds();
            Require(ItemCount(snap3, 4) < 220L && snap3.Map("logic").Int("4") == nowSec3,
                $"sweep dropping below cap must start timer at {nowSec3}, got {snap3.Map("logic").Int("4")}");
        }
        finally { CleanupArea(dir); }
    }

    private static void CloudStorageAndCheckItemFlow()
    {
        var state = ActiveSeededState();
        state.Map("items")["104101"] = new List<object?> { 2L, 0L };
        var dir = CreateArea("storage-check", state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);
            Require(SessionHandler.ExtendedMids.Contains(175) && SessionHandler.ExtendedMids.Contains(191),
                "ExtendedMids must contain 175 and 191");

            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var setStorageBody = Wire.Cat(
                Wire.Ld(1, Wire.Cat(Wire.Ld(1, Utf8.Encode("red_dot_a")), Wire.Ld(2, Utf8.Encode("1")))),
                Wire.Ld(1, Wire.Cat(Wire.Ld(1, Utf8.Encode("guide_flag")), Wire.Ld(2, Utf8.Encode("ok")))));
            var reqBytes = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(191, setStorageBody, up),
                EncodeClientFrame(175, Wire.Vi(1, 104101UL), up));
            using var stream = new DuplexStream(reqBytes);
            new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:test").GetAwaiter().GetResult();

            var frames = ReadServerFrames(stream.Output);
            var f12 = frames.First(f => f.Mid == 12).Body;
            var item104101 = Wire.Walk(f12).Where(f => f.Number == 2 && f.Type == 2)
                .First(f => Messages.Number(Messages.ParsePairs(f.Bytes), 1) == 104101UL);
            Require(Messages.Number(Messages.ParsePairs(item104101.Bytes), 5) == 1UL,
                "mid=12 after mid=175 CheckItem must set f5 is_check=1");

            // Login replay includes mid=192 before mid=9 and mid=12 retains f5=1
            var patched = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);
            var idx192 = Array.FindIndex(patched, f => ReplayFrames.Mid(f) == 192);
            var idx9 = Array.FindIndex(patched, f => ReplayFrames.Mid(f) == 9);
            Require(idx192 >= 0 && (idx9 < 0 || idx192 < idx9), $"mid=192 expected before mid=9 (idx192={idx192}, idx9={idx9})");

            // Deplete item 104101 to 0 then re-add > 0 -> red dot clears (is_check resets to 0)
            runtime.State.Mutate(d =>
            {
                ItemLedger.ConsumeItem(d, 104101L, 2L, track: false);
                ItemLedger.AddItem(d, 104101L, 1L, track: false);
            }, save: true);
            Require(PlayerProfileState.IsItemChecked(runtime.State.Snapshot(), 104101L) == 0L,
                "re-acquiring depleted item must reset checked red-dot status");
        }
        finally { CleanupArea(dir); }
    }

    private static void OracleIsolationFlow()
    {
        var state = PlayerState.Defaults();
        var dir = CreateArea("oracle-iso", state);
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-26T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock, save: true, tutorialReward: false);
            var stateBefore = runtime.State.Snapshot();
            var patched = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);
            var stateAfter = runtime.State.Snapshot();
            foreach (var key in new[] { "props", "sprops", "items", "logic" })
                Require(PyJson.Dumps(stateBefore[key], 1) == PyJson.Dumps(stateAfter[key], 1),
                    $"oracle state {key} must not be mutated during login Patch");
            Require(!stateAfter.ContainsKey("clientStorage") && !stateAfter.ContainsKey("checkedItems"),
                "oracle state must not lazily materialize profile/check keys");
            Require(patched.All(f => ReplayFrames.Mid(f) != 192), "oracle login must not emit mid=192 when no storage exists");
        }
        finally { CleanupArea(dir); }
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
