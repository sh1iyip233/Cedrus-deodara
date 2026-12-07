using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Random;

namespace NldServer.Tests;

internal static class GoldenTests
{
    private static string root = "";
    private static string golden = "";
    private static string evidence = "";
    private static string baseline = "";
    public static IEnumerable<(string Name, Action Run)> Create(string[] args)
    {
        var directory = new DirectoryInfo(args.Length > 0 ? Path.GetFullPath(args[0]) : AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "NldServer.sln")))
            directory = directory.Parent ?? throw new InvalidOperationException("Cannot locate server-net root");
        root = directory.FullName; golden = Path.Combine(root, "tests/golden"); evidence = Path.Combine(root, "evidence/g1");
        baseline = Path.GetFullPath(Path.Combine(root, "..", (string)LoadMap("provenance.json")["baseline"]!));
        Directory.CreateDirectory(evidence);
        return
        [
            ("G1 golden manifest and frozen oracle hashes", Manifest),
            ("G1 Wire uint64/truncated/walk vectors", WireVectors),
            ("G1 RC4 KSA/chunks/cache/session/concurrency vectors", Rc4Vectors),
            ("G1 PyJson 4121 formatting/float/Unicode vectors", JsonVectors),
            ("G1 OrderedMap replacement/removal/append order", OrderedMaps),
            ("G1 savestate byte-identical PyJson save", StateBytes),
            ("G1 mails byte-identical indent=2 save", MailBytes),
            ("G1 UTF8 replace/ignore vectors", Utf8Vectors),
            ("G1 39 message-builder hex vectors", BuilderVectors),
            ("G1 MT19937 6000 random() bit-exact vectors", RandomVectors),
            ("G1 getrandbits/choice/weighted choices vectors", ChoiceVectors),
            ("G1 47 pools / 235 roll_with_pity vectors", GachaVectors),
            ("G1 group inheritance / legacy weighted and zero-weight vectors", GachaSharedVectors),
            ("G1 frame bytes / partial reads / guards / cancellation", FrameVectors),
            ("G1 clock full 64-bit milliseconds / log append / failed writers", ClockAndLog)
        ];
    }
    private static object? Load(string file) => PyJson.ReadFile(Path.Combine(golden, file));
    private static OrderedMap LoadMap(string file) => (OrderedMap)Load(file)!;
    private static List<object?> LoadList(string file) => (List<object?>)Load(file)!;
    private static IEnumerable<OrderedMap> Rows(string file) => LoadList(file).Cast<OrderedMap>();
    private static byte[] Hex(object? value) => Convert.FromHexString((string)value!);
    private static long[] Longs(object? value) => value is List<object?> items ? items.Select(J.Int).ToArray() : [];
    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static void Same(byte[] actual, byte[] expected, string name)
    {
        if (!actual.AsSpan().SequenceEqual(expected))
        {
            var offset = Enumerable.Range(0, Math.Min(actual.Length, expected.Length)).FirstOrDefault(i => actual[i] != expected[i], -1);
            throw new InvalidOperationException($"{name}: bytes differ at {offset}; actual={actual.Length}, expected={expected.Length}");
        }
    }
    private static void SameJson(object? actual, object? expected, string name) =>
        Require(PyJson.Dumps(actual) == PyJson.Dumps(expected), $"{name}: JSON value or key order differs");
    private static void Manifest()
    {
        foreach (var (file, hash) in LoadMap("manifest.json")) Require(Sha(Path.Combine(golden, file)) == (string)hash!, "golden hash: " + file);
        var provenance = LoadMap("provenance.json");
        foreach (var (file, hash) in provenance.Map("oracleSha256")) Require(Sha(Path.Combine(baseline, file)) == (string)hash!, "oracle hash: " + file);
        Require(provenance.Map("counts").Int("pools") == 47 && provenance.Map("counts").Int("gachaCases") == 235, "incomplete pool coverage");
    }
    private static void WireVectors()
    {
        var data = LoadMap("wire.json");
        foreach (var row in data.List("varints").Cast<OrderedMap>())
        {
            var bytes = Hex(row["hex"]); Same(Wire.Varint(J.UInt(row["value"])), bytes, "varint");
            var decoded = Wire.ReadVarint(bytes);
            Require(decoded.Value == J.UInt(row["value"]) && decoded.End == bytes.Length, "varint read");
        }
        foreach (var row in data.List("reads").Cast<OrderedMap>())
        {
            var result = Wire.ReadVarint(Hex(row["hex"])); var expected = row.List("result");
            Require(result.Value == (expected[0] is null ? null : J.UInt(expected[0])) && result.End == J.Int(expected[1]), "incomplete varint");
        }
        foreach (var row in data.List("walk").Cast<OrderedMap>())
        {
            var actual = Wire.Walk(Hex(row["hex"])).Select(f => new object?[] { f.Number, f.Type, f.Value is byte[] b ? Convert.ToHexString(b).ToLowerInvariant() : f.Value, f.Start, f.End }).ToArray();
            SameJson(actual, row["fields"], "walk " + row["hex"]);
        }
        foreach (var row in data.List("negative_mail").Cast<OrderedMap>()) Same(Wire.Varint(unchecked((ulong)row.Int("value"))), Hex(row["hex"]), "mail uint64 mask");
        Require(Wire.Unpack([0, 127, 128]).SequenceEqual(new ulong[] { 0, 127 }), "truncated packed varint");
        Expect<FormatException>(() => Wire.ReadVarint(Convert.FromHexString("ffffffffffffffffffff01")), "uint64 overflow");
    }
    private static void Rc4Vectors()
    {
        foreach (var row in Rows("rc4.json"))
        {
            var s = Longs(row["sbox"]).Select(x => (byte)x).ToArray();
            if (row["key"] is not null) Same(Rc4.Ksa(Hex(row["key"])), s, "KSA " + row["name"]);
            var cipher = new Rc4(s); var inputs = new List<byte[]>(); var outputs = new List<byte[]>();
            foreach (var chunk in row.List("chunks").Cast<OrderedMap>())
            {
                var input = Hex(chunk["input"]); var output = Hex(chunk["output"]);
                Same(cipher.Xor(input), output, "RC4 " + row["name"]); inputs.Add(input); outputs.Add(output);
            }
            var cached = cipher.CachedLength; var keys = Rc4.CachedKeyCount;
            var fresh = new Rc4(s); Require(fresh.Position == 0, "shared cursor");
            Same(fresh.Xor(Wire.Cat(inputs)), Wire.Cat(outputs), "RC4 fresh session");
            Require(fresh.CachedLength == cached && Rc4.CachedKeyCount == keys, "cache missed");
            Parallel.For(0, 12, _ => Same(new Rc4(s).Xor(Wire.Cat(inputs)), Wire.Cat(outputs), "RC4 concurrent sessions"));
        }
    }
    private static void JsonVectors()
    {
        var count = 0;
        foreach (var row in Rows("pyjson.json"))
        {
            var actual = PyJson.Dumps(PyJson.Loads((string)row["input"]!), (int)row.Int("indent"));
            Require(actual == (string)row["expected"]!, $"{row["name"]}: expected={row["expected"]}; actual={actual}; input={row["input"]}"); count++;
        }
        Require(count == 4121, "JSON fixture count changed");
        foreach (var invalid in new[] { "[1,]", "{\"x\":1,}", "01", "1.", "1e", "\"\u0001\"", "true x" }) Expect<FormatException>(() => PyJson.Loads(invalid), "invalid JSON " + invalid);
        Expect<EncoderFallbackException>(() => PyJson.Encode("\ud800"), "strict UTF8 encoding");
    }
    private static void OrderedMaps()
    {
        var map = (OrderedMap)PyJson.Loads("{\"z\":1,\"a\":2,\"z\":3}")!;
        map.SetDefault("a", 9L); map.SetDefault("new", 4L); map["z"] = 5L;
        Require(map.Keys.SequenceEqual(new[] { "z", "a", "new" }) && map.Int("a") == 2, "setdefault/replacement order");
        map.Remove("a"); map["a"] = 6L;
        Require(map.Keys.SequenceEqual(new[] { "z", "new", "a" }), "removed key did not append");
    }
    private static void StateBytes()
    {
        var path = Path.Combine(evidence, "cs-savestate.json");
        PyJson.WriteFile(path, PyJson.ReadFile(Path.Combine(baseline, "server/savestate.json")));
        Same(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(golden, "savestate.golden.json")), "savestate oracle save");
        Same(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(baseline, "server/savestate.json")), "savestate original snapshot");
    }
    private static void MailBytes()
    {
        var path = Path.Combine(evidence, "cs-mails.json"); PyJson.WriteFile(path, PyJson.ReadFile(Path.Combine(baseline, "server/mails.json")), 2);
        Same(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(golden, "mails.golden.json")), "mail oracle save");
    }
    private static void Utf8Vectors()
    {
        foreach (var row in Rows("utf8.json"))
        {
            Require(Utf8.DecodeReplace(Hex(row["hex"])) == (string)row["replace"]!, "UTF8 replace " + row["hex"]);
            Require(Utf8.DecodeIgnore(Hex(row["hex"])) == (string)row["ignore"]!, "UTF8 ignore " + row["hex"]);
        }
    }
    private static void BuilderVectors()
    {
        var count = 0;
        foreach (var row in Rows("builders.json"))
        {
            var a = row.Map("args"); var name = (string)row["builder"]!;
            var clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(a.Int("now", 1794400000)));
            var bytes = name switch
            {
                "char" => Messages.BuildCharMsg(a.Int("id"), a.List("record")),
                "mid11" => Messages.BuildMid11(a.Map("props"), a.Map("sprops"), (int)a.Int("isAll", 1)),
                "mid12" => Messages.BuildMid12(a.Map("items"), a.Get("prefix") is null ? null : Longs(a["prefix"])),
                "mid13" => Messages.BuildMid13(a.Map("chars"), Hex(a["vehicles"]), (int)a.Int("isAll", 1), a.Get("only") is null ? null : Longs(a["only"])),
                "mid15" => Messages.BuildMid15(a.Map("logic"), (int)a.Int("isAll"), a.Get("order") is null ? null : Longs(a["order"])),
                "mid18" => Messages.BuildMid18(a.Map("levels"), (int)a.Int("isAll", 1), a.Int("lastEnterId"), a.Int("lastEnterTime"), a.Int("f7", 19), a.Int("f8")),
                "mid21" => Messages.BuildMid21(Longs(a["pools"]), a.Map("counts"), Longs(a["start"]), Longs(a["end"]), a.Int("modifyId", 5)),
                "mid23" => Messages.BuildMid23(a.Int("source"), a.Int("sourceId"), Longs(a["ids"]), Longs(a["counts"]), a.Int("index")),
                "raffle_data" => Messages.BuildRaffleData(a.Int("itemId"), a.Int("time"), a.Int("no")),
                "raffle_log" => Messages.BuildMidRaffleLog(a.List("records")),
                "attach" => Messages.BuildAttach(a.List("items")),
                "mail" => Messages.BuildMail(a.Map("mail"), clock, (int)a.Int("seq")),
                "mid33" => Messages.BuildMid33(a.List("mails"), clock, J.Truth(a.Get("clean", true))),
                _ => throw new InvalidOperationException("Unrecognized golden builder: " + name)
            };
            Same(bytes, Hex(row["hex"]), $"builder {count} {name}"); count++;
        }
        Require(count == 39, "builder coverage changed");
    }
    private static void RandomVectors()
    {
        var count = 0;
        foreach (var row in Rows("rng.json"))
        {
            var rng = new PythonRandom(J.UInt(row["seed"]));
            for (var i = 0; i < row.List("bits").Count; i++)
            {
                var value = rng.Random(); var bytes = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(value));
                Same(bytes, Hex(row.List("bits")[i]), $"random seed={row["seed"]} index={i}"); count++;
            }
        }
        Require(count == 6000, "random count changed");
    }
    private static void ChoiceVectors()
    {
        foreach (var row in Rows("rng.json"))
        {
            var rng = new PythonRandom(J.UInt(row["seed"]));
            foreach (var bits in row.List("getrandbits").Cast<OrderedMap>()) Require(rng.GetRandBits((int)bits.Int("k")) == J.UInt(bits["value"]), "getrandbits");
            rng = new PythonRandom(J.UInt(row["seed"]));
            var items = Enumerable.Range(0, 17).ToArray();
            foreach (var expected in row.List("choice")) Require(rng.Choice(items) == J.Int(expected), "choice");
            rng = new PythonRandom(J.UInt(row["seed"]));
            Require(rng.Choices(new long[] { 10, 20, 30, 40, 50 }, new double[] { 0, 1, 2, 0, 7 }, 1000).SequenceEqual(Longs(row["choices"])), "weighted choices");
        }
    }
    private static void GachaVectors()
    {
        var cfg = (OrderedMap)PyJson.ReadFile(Path.Combine(baseline, "server/gacha.json"))!;
        var pools = new HashSet<long>(); var count = 0;
        foreach (var row in Rows("gacha.json"))
        {
            var gid = row.Int("gid"); pools.Add(gid);
            var save = (OrderedMap)PyJson.Loads(PyJson.Dumps(row["initial"]))!;
            var result = new GachaRoller(new PythonRandom(J.UInt(row["seed"]))).RollWithPity(cfg.Map("pools").Map(gid.ToString(CultureInfo.InvariantCulture)), gid, (int)row.Int("count"), save, cfg);
            Require(result.Ids.SequenceEqual(Longs(row["ids"])) && result.Stars.Select(x => (long)x).SequenceEqual(Longs(row["stars"])), $"gacha ids/rarity gid={gid} seed={row["seed"]}");
            SameJson(save, row["state"], "gacha state " + gid); count++;
        }
        Require(pools.Count == 47 && count == 235, "incomplete G1 gacha coverage");
    }
    private static void GachaSharedVectors()
    {
        var cfg = (OrderedMap)PyJson.ReadFile(Path.Combine(baseline, "server/gacha.json"))!;
        foreach (var row in Rows("gacha-shared.json"))
        {
            var save = new OrderedMap(); var roller = new GachaRoller(new PythonRandom(J.UInt(row["seed"])));
            if (row.Get("legacyPool") is OrderedMap legacy)
            {
                var result = roller.RollWithPity(legacy, 999, 100, save);
                Require(result.Ids.SequenceEqual(Longs(row["ids"])) && result.Stars.Select(x => (long)x).SequenceEqual(Longs(row["stars"])), "legacy random");
            }
            else foreach (var step in row.List("steps").Cast<OrderedMap>())
            {
                var gid = step.Int("gid");
                var result = roller.RollWithPity(cfg.Map("pools").Map(gid.ToString(CultureInfo.InvariantCulture)), gid, (int)step.Int("count"), save, cfg);
                Require(result.Ids.SequenceEqual(Longs(step["ids"])) && result.Stars.Select(x => (long)x).SequenceEqual(Longs(step["stars"])), "inherited random " + gid);
            }
            SameJson(save, row["state"], "shared/legacy state");
        }
    }
    private static void FrameVectors()
    {
        foreach (var row in Rows("frames.json"))
        {
            var frame = Hex(row["frame"]);
            Same(FrameCodec.EncodeServer((ushort)row.Int("mid"), Hex(row["body"])), frame, "frame encode");
            using var stream = new FragmentedStream(frame);
            Same(FrameCodec.ReadAsync(stream).AsTask().GetAwaiter().GetResult()!, frame[4..], "fragmented frame");
        }
        foreach (uint length in new uint[] { 0, 65536, uint.MaxValue })
        {
            var bytes = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(bytes, length);
            using var stream = new MemoryStream(bytes);
            Require(FrameCodec.ReadAsync(stream).AsTask().GetAwaiter().GetResult() is null, "invalid frame length");
        }
        foreach (var bytes in new byte[][] { [], [1, 0], [4, 0, 0, 0, 1, 2] })
        {
            using var stream = new FragmentedStream(bytes);
            Require(FrameCodec.ReadAsync(stream).AsTask().GetAwaiter().GetResult() is null, "truncated frame");
        }
        var max = Enumerable.Repeat((byte)42, 65535).ToArray();
        using var maximum = new MemoryStream(FrameCodec.Encode(max));
        Same(FrameCodec.ReadAsync(maximum).AsTask().GetAwaiter().GetResult()!, max, "maximum frame");
        using var cancelled = new MemoryStream([2, 0, 0, 0, 1, 2]);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Expect<OperationCanceledException>(() => FrameCodec.ReadAsync(cancelled, cts.Token).AsTask().GetAwaiter().GetResult(), "cancellation");
    }
    private static void ClockAndLog()
    {
        IClock clock = new FixedClock(DateTimeOffset.FromUnixTimeMilliseconds(1794400000123));
        Require(clock.UnixMilliseconds == 1794400000123 && clock.UnixSeconds == 1794400000, "timestamp truncated");
        var path = Path.Combine(evidence, "log-append.txt"); File.WriteAllBytes(path, []);
        var console = new StringWriter(CultureInfo.InvariantCulture);
        using (var log = new Log(path, clock, console, TimeZoneInfo.Utc)) { log.Write("hello 雪松"); log.Write("next"); }
        var expected = new[] { clock.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " hello 雪松", clock.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " next" };
        Require(File.ReadAllLines(path).SequenceEqual(expected), "log format/append");
        using (var log = new Log(path, clock, new FailingWriter(), TimeZoneInfo.Utc)) log.Write("console failure survived");
        Require(File.ReadAllLines(path).Length == 3, "console failure suppressed file output");
        using (var log = new Log(evidence, clock, console, TimeZoneInfo.Utc)) log.Write("file failure survived");
        using (var log = new Log(evidence, clock, new FailingWriter(), TimeZoneInfo.Utc)) log.Write("both failures survived");
    }
    private static void Expect<T>(Action action, string name) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected exception: " + name);
    }
    private sealed class FixedClock(DateTimeOffset now) : IClock { public DateTimeOffset UtcNow => now; }
    private sealed class FailingWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value) => throw new IOException("closed pipe");
        public override void Flush() => throw new IOException("closed pipe");
    }
    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);
    }
}
