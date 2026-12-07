using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

internal static class MailSystemTests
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
        evidenceRoot = Path.Combine(root, "evidence", "mail-system");
        return
        [
            ("Mail mid=39 single delete removes claimed mail & protects unclaimed attachments", SingleDeleteAndProtectionFlow),
            ("Mail mid=39 delete-all (empty/zero id) clears claimed mails & leaves empty inbox clean=1", DeleteAllAndEmptyInboxFlow),
            ("Mail attachmentless lifecycle: status=0 -> mid=34 promotes to status=2 -> mid=39 deletes", AttachmentlessLifecycleFlow),
            ("Mail FramePatcher dynamically rewrites mid=31 unread count & mid=33 mail list", LoginDynamicMid31AndMid33Flow),
            ("Mail oracle & --mail-mode 0 isolation preserves static replay mid=31/33 bytes", OracleAndMailModeIsolationFlow),
            ("Mail end-to-end session login -> claim -> delete -> relogin persistence", EndToEndSessionReconnectFlow),
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap state, List<object?> mails)
    {
        var dir = Path.Combine(evidenceRoot, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state, 1);
        PyJson.WriteFile(Path.Combine(dir, "mails.json"), new OrderedMap { ["mails"] = mails }, 2);
        File.Copy(Path.Combine(serverDir, "gacha.json"), Path.Combine(dir, "gacha.json"), true);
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
        state.Map("sprops")["2"] = "MailTester";
        state.Map("items")["1"] = new List<object?> { 1000L, 0L };
        state.Map("items")["4"] = new List<object?> { 100L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("chars")["100001"] = new List<object?> { 0L, 1L, 0L, 0L, 0L, 0L, 0L, 1L, 0L };
        TaskState.StatusMap(state, create: true)["5010001"] = 1L;
        return state;
    }

    private static OrderedMap MakeMail(long id, long status, params (long ItemId, long Count)[] items) => new()
    {
        ["id"] = id,
        ["mailId"] = 3000201L,
        ["sendTime"] = 1793967095L,
        ["expireTime"] = 1796559095L,
        ["title"] = $"mail-{id}",
        ["body"] = $"body-{id}",
        ["status"] = status,
        ["items"] = items.Select(i => (object?)new List<object?> { i.ItemId, i.Count }).ToList()
    };

    private static ServerRuntime CreateRuntime(string dataDir, IClock clock, bool save = true, bool tutorialReward = true, int mailMode = 1)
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
            "--mail-mode", mailMode.ToString(),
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

    private static (bool Clean, List<ulong> Ids) ParseMid33Ids(byte[] body)
    {
        var clean = false;
        var ids = new List<ulong>();
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 0) clean = f.NumberValue != 0;
            else if (f.Number == 2 && f.Type == 2)
                ids.Add(Messages.Number(Messages.ParsePairs(f.Bytes), 1));
        }
        return (clean, ids);
    }

    private static void SingleDeleteAndProtectionFlow()
    {
        var mails = new List<object?>
        {
            MakeMail(9001, 0, (1, 100)), // unread with items -> protected
            MakeMail(9002, 1, (1, 200)), // opened with items -> protected
            MakeMail(9003, 2, (1, 300)), // claimed -> deletable
            MakeMail(9004, 2, (1, 400)), // claimed -> keep for remaining check
        };
        var dir = CreateArea("single-del", ActiveSeededState(), mails);
        try
        {
            var clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(1794400000));
            var runtime = CreateRuntime(dir, clock);
            Require(SessionHandler.ExtendedMids.Contains(39), "ExtendedMids must contain 39");

            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var req = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(39, Wire.Vi(1, 9001UL), up), // protected unread
                EncodeClientFrame(39, Wire.Vi(1, 9002UL), up), // protected opened+items
                EncodeClientFrame(39, Wire.Vi(1, 9999UL), up), // nonexistent idempotent
                EncodeClientFrame(39, Wire.Vi(1, 9003UL), up)  // valid single delete
            );
            using var stream = new DuplexStream(req);
            new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:test").GetAwaiter().GetResult();

            var frames = ReadServerFrames(stream.Output);
            var op39 = frames.Where(f => f.Mid == 10 && Messages.Number(Messages.ParsePairs(f.Body), 1) == 39).ToList();
            Require(op39.Count == 4, $"expected 4 OpResult(39) replies, got {op39.Count}");
            Require(op39.All(f => Messages.Number(Messages.ParsePairs(f.Body), 2) == 0), "all OpResult(39) must be OK (0)");

            var last33 = frames.Last(f => f.Mid == 33).Body;
            var (clean, wireIds) = ParseMid33Ids(last33);
            Require(clean && wireIds.SequenceEqual([9001UL, 9002UL, 9004UL]),
                $"expected remaining [9001,9002,9004], got [{string.Join(",", wireIds)}]");

            var diskIds = new MailStore(dir, clock).Load().Cast<OrderedMap>().Select(m => m.Int("id")).ToArray();
            Require(diskIds.SequenceEqual([9001L, 9002L, 9004L]),
                $"mails.json on disk mismatch: [{string.Join(",", diskIds)}]");
        }
        finally { CleanupArea(dir); }
    }

    private static void DeleteAllAndEmptyInboxFlow()
    {
        var mails = new List<object?>
        {
            MakeMail(9101, 0, (1, 100)), // unread -> must survive delete-all
            MakeMail(9102, 1, (1, 200)), // opened with items -> must survive delete-all
            MakeMail(9103, 2, (1, 300)), // claimed -> deleted
            MakeMail(9104, 1),           // opened without items -> deleted
            MakeMail(9105, 2),           // claimed without items -> deleted
        };
        var dir = CreateArea("del-all", ActiveSeededState(), mails);
        try
        {
            var clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(1794400000));
            var runtime = CreateRuntime(dir, clock);
            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));

            // Delete-all via empty body (proto3 mail_id=0)
            var req1 = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(39, [], up));
            using (var s1 = new DuplexStream(req1))
            {
                new SessionHandler(runtime).RunAsync(s1, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames = ReadServerFrames(s1.Output);
                var (clean, wireIds) = ParseMid33Ids(frames.Last(f => f.Mid == 33).Body);
                Require(clean && wireIds.SequenceEqual([9101UL, 9102UL]),
                    $"delete-all must keep [9101,9102], got [{string.Join(",", wireIds)}]");
            }

            // Claim 9101 & 9102 then delete-all again -> completely empty inbox
            runtime.Mail.Claim(runtime.State, [9101UL, 9102UL]);
            var up2 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var req2 = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(39, [], up2),
                EncodeClientFrame(39, [], up2)); // second delete-all on empty inbox is idempotent
            using (var s2 = new DuplexStream(req2))
            {
                new SessionHandler(runtime).RunAsync(s2, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames = ReadServerFrames(s2.Output);
                var m33 = frames.Last(f => f.Mid == 33).Body;
                var (clean, wireIds) = ParseMid33Ids(m33);
                Require(clean && wireIds.Count == 0, "empty inbox mid=33 must have clean=1 and 0 mails");
                Require(m33.AsSpan().SequenceEqual([(byte)0x08, (byte)0x01]), $"empty mid=33 expected 0801, got {Convert.ToHexString(m33)}");
            }

            Require(new MailStore(dir, clock).Load().Count == 0, "mails.json must be empty after deleting all");
        }
        finally { CleanupArea(dir); }
    }

    private static void AttachmentlessLifecycleFlow()
    {
        var dir = CreateArea("no-attach", ActiveSeededState(), []);
        try
        {
            IClock clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(1794400000));
            var runtime = CreateRuntime(dir, clock);
            runtime.Mail.AddSystemMail(3000006, "NoAttachNotice", "Hello notice", [], clock.UnixSeconds);
            var added = runtime.Mail.Load().Cast<OrderedMap>().Single();
            var id = J.UInt(added["id"]);
            Require(added.Int("status") == 0L, "new attachmentless mail must start at status=0");
            Require(runtime.Mail.CountUnread() == 1, "unread count expected 1 before mid=34");

            var up = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var req = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(34, Wire.Vi(1, id), up),
                EncodeClientFrame(39, [], up));
            using var stream = new DuplexStream(req);
            new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:test").GetAwaiter().GetResult();

            var frames = ReadServerFrames(stream.Output);
            var (_, wireIds) = ParseMid33Ids(frames.Last(f => f.Mid == 33).Body);
            Require(wireIds.Count == 0, "attachmentless mail after mid=34 must be deletable via mid=39(0)");
            Require(runtime.Mail.CountUnread() == 0, "unread count must drop to 0");
            Require(runtime.Mail.Load().Count == 0, "mails.json must be empty");
        }
        finally { CleanupArea(dir); }
    }

    private static void LoginDynamicMid31AndMid33Flow()
    {
        var mails = new List<object?>
        {
            MakeMail(9201, 0, (1, 100)), // unread
            MakeMail(9202, 2, (1, 200)), // claimed
            MakeMail(9203, 0, (1, 300)), // unread
        };
        var dir = CreateArea("login-dyn", ActiveSeededState(), mails);
        try
        {
            var clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(1794400000));
            var runtime = CreateRuntime(dir, clock);

            // 1) Two unread mails -> mid=31 f1=2, mid=33 contains [9201, 9202, 9203]
            var patched1 = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);
            var m31a = patched1.First(f => ReplayFrames.Mid(f) == 31)[2..];
            var m33a = patched1.First(f => ReplayFrames.Mid(f) == 33)[2..];
            Require(Messages.Number(Messages.ParsePairs(m31a), 1) == 2UL,
                $"expected mid=31 count=2, got {Messages.Number(Messages.ParsePairs(m31a), 1)}");
            var (cleanA, idsA) = ParseMid33Ids(m33a);
            Require(cleanA && idsA.SequenceEqual([9201UL, 9202UL, 9203UL]),
                $"expected login mid=33 [9201,9202,9203], got [{string.Join(",", idsA)}]");

            // 2) Claim all and delete 9202 -> zero unread -> mid=31 is empty [] (0), mid=33 has [9201, 9203]
            runtime.Mail.Claim(runtime.State, [9201UL, 9203UL]);
            runtime.Mail.Delete(9202UL);

            var patched2 = runtime.Patcher.Patch(runtime.Replay.State, runtime.Options.Node0);
            var m31b = patched2.First(f => ReplayFrames.Mid(f) == 31)[2..];
            var m33b = patched2.First(f => ReplayFrames.Mid(f) == 33)[2..];
            Require(m31b.Length == 0, $"expected empty mid=31 when unread=0, got {Convert.ToHexString(m31b)}");
            var (cleanB, idsB) = ParseMid33Ids(m33b);
            Require(cleanB && idsB.SequenceEqual([9201UL, 9203UL]),
                $"expected login mid=33 [9201,9203], got [{string.Join(",", idsB)}]");

            // 3) Custom replay missing mid=31 and mid=33 should still emit both (31 before 9, 33 after 9)
            var stripped = runtime.Replay.State.Where(f => ReplayFrames.Mid(f) is not (31 or 33)).ToArray();
            var patched3 = runtime.Patcher.Patch(stripped, runtime.Options.Node0);
            var idx31 = Array.FindIndex(patched3, f => ReplayFrames.Mid(f) == 31);
            var idx9 = Array.FindIndex(patched3, f => ReplayFrames.Mid(f) == 9);
            var idx33 = Array.FindIndex(patched3, f => ReplayFrames.Mid(f) == 33);
            Require(idx31 >= 0 && idx9 >= 0 && idx31 < idx9 && idx33 > idx9,
                $"fallback placement invalid: idx31={idx31}, idx9={idx9}, idx33={idx33}");
        }
        finally { CleanupArea(dir); }
    }

    private static void OracleAndMailModeIsolationFlow()
    {
        var dir = CreateArea("mail-iso", PlayerState.Defaults(), [MakeMail(9301, 2, (1, 100))]);
        try
        {
            var clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(1794400000));

            // 1) Oracle mode (tutorial-reward=0, untouched state) keeps replay mid=31 & mid=33 byte-identical
            var rtOracle = CreateRuntime(dir, clock, save: true, tutorialReward: false, mailMode: 1);
            var replay31 = rtOracle.Replay.State.First(f => ReplayFrames.Mid(f) == 31);
            var replay33 = rtOracle.Replay.State.First(f => ReplayFrames.Mid(f) == 33);
            var patchedOracle = rtOracle.Patcher.Patch(rtOracle.Replay.State, rtOracle.Options.Node0);
            Require(patchedOracle.First(f => ReplayFrames.Mid(f) == 31).AsSpan().SequenceEqual(replay31),
                "oracle login mid=31 must stay byte-identical");
            Require(patchedOracle.First(f => ReplayFrames.Mid(f) == 33).AsSpan().SequenceEqual(replay33),
                "oracle login mid=33 must stay byte-identical");

            // 2) --mail-mode 0 with active state also preserves replay mid=31 & mid=33
            var dirActive = CreateArea("mail-mode0", ActiveSeededState(), [MakeMail(9302, 2, (1, 100))]);
            try
            {
                var rtMode0 = CreateRuntime(dirActive, clock, save: true, tutorialReward: true, mailMode: 0);
                var patchedMode0 = rtMode0.Patcher.Patch(rtMode0.Replay.State, rtMode0.Options.Node0);
                Require(patchedMode0.First(f => ReplayFrames.Mid(f) == 31).AsSpan().SequenceEqual(replay31),
                    "--mail-mode 0 login mid=31 must stay byte-identical");
                Require(patchedMode0.First(f => ReplayFrames.Mid(f) == 33).AsSpan().SequenceEqual(replay33),
                    "--mail-mode 0 login mid=33 must stay byte-identical");
            }
            finally { CleanupArea(dirActive); }
        }
        finally { CleanupArea(dir); }
    }

    private static void EndToEndSessionReconnectFlow()
    {
        var mails = new List<object?>
        {
            MakeMail(9401, 0, (1, 111)),
            MakeMail(9402, 0, (1, 222)),
        };
        var dir = CreateArea("e2e-relogin", ActiveSeededState(), mails);
        try
        {
            var clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(1794400000));
            var runtime = CreateRuntime(dir, clock);

            // Session 1: login (mid=6) -> claim 9401 (mid=38) -> delete 9401 (mid=39)
            var up1 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var req1 = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime.InitialSbox)),
                EncodeClientFrame(6, [], up1),
                EncodeClientFrame(38, Wire.Vi(1, 9401UL), up1),
                EncodeClientFrame(39, Wire.Vi(1, 9401UL), up1));
            using (var s1 = new DuplexStream(req1))
            {
                new SessionHandler(runtime).RunAsync(s1, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames1 = ReadServerFrames(s1.Output);
                var m31First = frames1.First(f => f.Mid == 31).Body;
                Require(Messages.Number(Messages.ParsePairs(m31First), 1) == 2UL, "initial login mid=31 should report 2 unread");
                var (_, idsAfterDel) = ParseMid33Ids(frames1.Last(f => f.Mid == 33).Body);
                Require(idsAfterDel.SequenceEqual([9402UL]),
                    $"after deleting 9401 only 9402 should remain, got [{string.Join(",", idsAfterDel)}]");
            }

            // Session 2 (new runtime simulating process restart): login (mid=6) -> mid=31 must report 1 unread, mid=33 must only have 9402
            var runtime2 = CreateRuntime(dir, clock);
            var up2 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
            var req2 = Wire.Cat(
                EncodeClientFrame(1, [0x08, 0x01], new Rc4(runtime2.InitialSbox)),
                EncodeClientFrame(6, [], up2));
            using (var s2 = new DuplexStream(req2))
            {
                new SessionHandler(runtime2).RunAsync(s2, "127.0.0.1:test").GetAwaiter().GetResult();
                var frames2 = ReadServerFrames(s2.Output);
                var m31Relogin = frames2.First(f => f.Mid == 31).Body;
                Require(Messages.Number(Messages.ParsePairs(m31Relogin), 1) == 1UL,
                    $"relogin mid=31 expected 1 unread, got {Messages.Number(Messages.ParsePairs(m31Relogin), 1)}");
                var (_, idsRelogin) = ParseMid33Ids(frames2.First(f => f.Mid == 33).Body);
                Require(idsRelogin.SequenceEqual([9402UL]),
                    $"relogin mid=33 expected [9402], got [{string.Join(",", idsRelogin)}]");
            }
        }
        finally { CleanupArea(dir); }
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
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
