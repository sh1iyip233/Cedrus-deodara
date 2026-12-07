using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Tests;

internal static class FriendSystemTests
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
        evidenceRoot = Path.Combine(root, "evidence", "friend-system");
        return
        [
            ("F1 Friend login frames & oracle byte-isolation", LoginAndOracleIsolationFlow),
            ("F2 FriendSearch, FriendRecommend & multi-actor PlayerCard", SearchRecommendAndCardFlow),
            ("F3 Multi-account Apply/Operate/Withdraw/Delete & live push", MultiAccountLifecycleFlow),
            ("F4 Blacklist isolation, reject+blacklist & unblock", BlacklistFlow),
            ("F5 DoNotDisturb toggle & login persistence", DoNotDisturbFlow),
            ("F6 FriendGift, GiftAll, Item14/FriendShop, EV=32, PointLog & UTC+8 05:00 rollover", GiftAndRolloverFlow),
            ("F7 No-save isolation & 7-day request/log expiry", NoSaveAndExpiryFlow),
        ];
    }

    private sealed class FakeClock(DateTimeOffset utc) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = utc;
        public long UnixSeconds => UtcNow.ToUnixTimeSeconds();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(string name, OrderedMap? state = null)
    {
        var dir = Path.Combine(evidenceRoot, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        PyJson.WriteFile(Path.Combine(dir, "savestate.json"), state ?? PlayerState.Defaults(), 1);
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

    private static ServerRuntime CreateRuntime(string dir, IClock clock, bool tutorialReward = true, bool save = true)
    {
        var opts = Options.Parse([
            "--data-dir", dir,
            "--capture-dir", captureDir,
            "--save", save ? "1" : "0",
            "--tutorial-reward", tutorialReward ? "1" : "0",
        ]);
        return new ServerRuntime(opts, clock, new Log(null, clock));
    }

    private static long ItemCount(PlayerState state, long itemId)
    {
        var items = state.Snapshot().Map("items");
        var key = itemId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return items.Get(key) is List<object?> list && list.Count > 0 ? J.Int(list[0]) : 0L;
    }

    private static long TaskCount(PlayerState state, long countId) =>
        TaskState.CountsMap(state.Snapshot(), false).Int(countId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static AccountService.AccountRecord RegisterSecondAccount(ServerRuntime runtime, string key = "friend_user_b", string nick = "TesterB")
    {
        var loginReq = Messages.ParseLogin(Wire.Cat(
            Wire.Vi(1, (ulong)Consts.LOGIN_BILIBILI),
            Wire.Ld(2, Utf8.Encode(key))));
        var auth = runtime.Accounts.AuthenticateLogin(loginReq, "127.0.0.1");
        Require(auth.Ok && auth.Account is not null, $"register second account failed: {auth.LogReason}");
        var ctx = runtime.GetOrCreateContext(auth.Account!);
        ctx.State.Mutate(d => d.Map("sprops")["2"] = nick, save: true);
        return auth.Account!;
    }

    private static (long Result, long ListType, List<Messages.PlayerCardInfo> Cards, List<long> GiftSent, Dictionary<long, long> JoinTimes)
        DecodeMid200(byte[] body)
    {
        long result = 0, listType = 0;
        var cards = new List<Messages.PlayerCardInfo>();
        var giftSent = new List<long>();
        var joinTimes = new Dictionary<long, long>();
        foreach (var f in Wire.Walk(body))
        {
            switch (f.Number)
            {
                case 1 when f.Type == 0: result = unchecked((long)f.NumberValue); break;
                case 2 when f.Type == 0: listType = unchecked((long)f.NumberValue); break;
                case 3 when f.Type == 2: cards.Add(DecodeMid196(f.Bytes)); break;
                case 4 when f.Type == 2:
                    foreach (var v in Wire.Unpack(f.Bytes)) giftSent.Add(unchecked((long)v));
                    break;
                case 4 when f.Type == 0: giftSent.Add(unchecked((long)f.NumberValue)); break;
                case 5 when f.Type == 2:
                    var kv = Messages.ParsePairs(f.Bytes);
                    joinTimes[unchecked((long)Messages.Number(kv, 1))] = unchecked((long)Messages.Number(kv, 2));
                    break;
            }
        }
        return (result, listType, cards, giftSent, joinTimes);
    }

    private static (long Result, List<Messages.PlayerCardInfo> Cards) DecodeMid202Or204(byte[] body)
    {
        long result = 0;
        var cards = new List<Messages.PlayerCardInfo>();
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 0) result = unchecked((long)f.NumberValue);
            else if (f.Number == 2 && f.Type == 2) cards.Add(DecodeMid196(f.Bytes));
        }
        return (result, cards);
    }

    private static Messages.PlayerCardInfo DecodeMid196(byte[] body)
    {
        var p = Messages.ParsePairs(body);
        var nick = "";
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 3 && f.Type == 2) { nick = Utf8.DecodeReplace(f.Bytes); break; }
        }
        return new Messages.PlayerCardInfo(
            Result: unchecked((long)Messages.Number(p, 1)),
            ActorId: unchecked((long)Messages.Number(p, 2)),
            Nickname: nick,
            Level: unchecked((long)Messages.Number(p, 5)),
            HeadIcon: unchecked((long)Messages.Number(p, 4)),
            Avatar: unchecked((long)Messages.Number(p, 9)),
            IsOnline: Messages.Number(p, 10) != 0,
            BackgroundId: unchecked((long)Messages.Number(p, 11)),
            MaxMainLevelId: unchecked((long)Messages.Number(p, 13)),
            CollectedMedalCount: unchecked((long)Messages.Number(p, 18)),
            MedalWall: [],
            CollectedVehicleCount: unchecked((long)Messages.Number(p, 17)),
            CollectedCharacterCount: unchecked((long)Messages.Number(p, 15)),
            LastLogout: unchecked((long)Messages.Number(p, 20)));
    }

    private static (long MsgId, long Result) DecodeMid10(byte[] body)
    {
        var p = Messages.ParsePairs(body);
        return (unchecked((long)Messages.Number(p, 1)), unchecked((long)Messages.Number(p, 2)));
    }

    private static async Task RunDualSessionTestAsync(ServerRuntime runtime, Func<DuplexSession, DuplexSession, Task> body)
    {
        var handler = new SessionHandler(runtime);
        using var sA = new DuplexSession(runtime.InitialSbox);
        using var sB = new DuplexSession(runtime.InitialSbox);
        var tA = handler.RunAsync(sA.ServerStream, "'127.0.0.1':51001");
        var tB = handler.RunAsync(sB.ServerStream, "'127.0.0.1':51002");

        await sA.HandshakeAndLoginAsync(Consts.LOGIN_BILIBILI, "177181496", "");
        await sB.HandshakeAndLoginAsync(Consts.LOGIN_BILIBILI, "friend_user_b", "");

        await body(sA, sB);

        sA.ClientStream.Close();
        sB.ClientStream.Close();
        await Task.WhenAll(tA, tB);
    }

    private sealed class DuplexSession : IDisposable
    {
        private readonly Stream _serverStream;
        private readonly Stream _clientStream;
        private readonly Rc4 _txHandshake;
        private readonly Rc4 _txGame;
        private uint _seq = 1;

        public Stream ServerStream => _serverStream;
        public Stream ClientStream => _clientStream;

        public DuplexSession(byte[] initialSbox)
        {
            var (client, server) = DuplexStreamPair.Create();
            _clientStream = client;
            _serverStream = server;
            _txHandshake = new Rc4(initialSbox);
            _txGame = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        }

        public async Task HandshakeAndLoginAsync(int loginType, string accountId, string token)
        {
            var hsBody = Wire.Cat(Wire.Vi(1, 0), Wire.Ld(2, Utf8.Encode("device-test")));
            await SendClientFrameAsync(1, hsBody, handshake: true);
            var hsReply = await ReadUntilMidAsync(2);
            Require(hsReply.Count > 0, "expected handshake response mid=2");

            var loginBody = Wire.Cat(
                Wire.Vi(1, (ulong)loginType),
                Wire.Ld(2, Utf8.Encode(accountId)),
                token.Length > 0 ? Wire.Ld(3, Utf8.Encode(token)) : []);
            await SendClientFrameAsync(6, loginBody);
            // mid=6 会立即触发全量登录帧推送（末尾为动态注入的 mid=217），随后排空尾部即可
            _ = await ReadUntilMidAsync(217, 4000);
            await DrainAsync(40);
        }

        public Task SendEncryptedAsync(int mid, byte[] body) => SendClientFrameAsync(mid, body, handshake: false);

        private Task SendClientFrameAsync(int mid, byte[] body, bool handshake = false)
        {
            var plain = new byte[2 + 4 + body.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(0, 2), checked((ushort)mid));
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(2, 4), _seq++);
            body.CopyTo(plain, 6);
            var cipher = (handshake ? _txHandshake : _txGame).Xor(plain);
            var packet = FrameCodec.Encode(cipher);
            return _clientStream.WriteAsync(packet).AsTask();
        }

        public async Task<List<(int Mid, byte[] Body)>> ReadUntilMidAsync(int targetMid, int timeoutMs = 2000)
        {
            var list = new List<(int Mid, byte[] Body)>();
            using var cts = new CancellationTokenSource(timeoutMs);
            while (true)
            {
                var plain = await FrameCodec.ReadAsync(_clientStream, cts.Token)
                    ?? throw new EndOfStreamException($"EOF waiting for mid={targetMid}");
                var mid = BinaryPrimitives.ReadUInt16LittleEndian(plain);
                var body = plain[2..];
                list.Add((mid, body));
                if (mid == targetMid) return list;
            }
        }

        public async Task<List<(int Mid, byte[] Body)>> DrainAsync(int windowMs = 60)
        {
            var list = new List<(int Mid, byte[] Body)>();
            while (true)
            {
                using var cts = new CancellationTokenSource(windowMs);
                try
                {
                    var plain = await FrameCodec.ReadAsync(_clientStream, cts.Token);
                    if (plain is null) break;
                    list.Add((BinaryPrimitives.ReadUInt16LittleEndian(plain), plain[2..]));
                }
                catch (OperationCanceledException) { break; }
            }
            return list;
        }

        public void Dispose()
        {
            try { _clientStream.Dispose(); } catch { }
            try { _serverStream.Dispose(); } catch { }
        }
    }

    private sealed class DuplexStreamPair : Stream
    {
        private readonly Queue<byte> _rx = new();
        private readonly SemaphoreSlim _signal = new(0);
        private DuplexStreamPair? _peer;
        private bool _closed;

        public static (Stream A, Stream B) Create()
        {
            var a = new DuplexStreamPair();
            var b = new DuplexStreamPair();
            a._peer = b;
            b._peer = a;
            return (a, b);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                lock (_rx)
                {
                    if (_rx.Count > 0)
                    {
                        var n = Math.Min(buffer.Length, _rx.Count);
                        var span = buffer.Span;
                        for (var i = 0; i < n; i++) span[i] = _rx.Dequeue();
                        return n;
                    }
                    if (_closed) return 0;
                }
                await _signal.WaitAsync(cancellationToken);
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var peer = _peer ?? throw new ObjectDisposedException(nameof(DuplexStreamPair));
            lock (peer._rx)
            {
                if (peer._closed) throw new IOException("peer closed");
                foreach (var b in buffer.Span) peer._rx.Enqueue(b);
            }
            peer._signal.Release();
            return ValueTask.CompletedTask;
        }

        public override void Close()
        {
            var peer = _peer;
            if (peer is not null)
            {
                lock (peer._rx) { peer._closed = true; }
                peer._signal.Release();
            }
            base.Close();
        }
    }

    private static void LoginAndOracleIsolationFlow()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("f1");
        try
        {
            // 1. Oracle (--tutorial-reward 0, untouched state): mid=200 keeps exact `10 02` and zero mid=217 inserted
            var oracleRt = CreateRuntime(dir, clock, tutorialReward: false, save: true);
            var oraclePatched = oracleRt.Patcher.Patch(oracleRt.DefaultContext, oracleRt.Replay.State, oracleRt.Options.Node0);
            var oracle200 = oraclePatched.Where(f => ReplayFrames.Mid(f) == 200).ToArray();
            var oracle217 = oraclePatched.Where(f => ReplayFrames.Mid(f) == 217).ToArray();
            Require(oracle200.Length == 1 && Convert.ToHexString(oracle200[0][2..]) == "1002",
                $"oracle mid=200 altered: count={oracle200.Length}");
            Require(oracle217.Length == 0, "oracle must not insert mid=217");

            // 2. Active save (--tutorial-reward 1): login pushes mid=200 for all 4 list types + mid=217
            var rt = CreateRuntime(dir, clock, tutorialReward: true, save: true);
            var b = RegisterSecondAccount(rt);
            rt.Friends.Apply(rt.DefaultContext.State, 80000001L, true); // auto-accept odd preset
            rt.Friends.Apply(rt.DefaultContext.State, b.ActorId, true);   // pending outgoing apply
            rt.Friends.SetDoNotDisturb(rt.DefaultContext.State, true, true);

            var patched = rt.Patcher.Patch(rt.DefaultContext, rt.Replay.State, rt.Options.Node0, isEnhanced: true);
            var m200 = patched.Where(f => ReplayFrames.Mid(f) == 200).Select(f => DecodeMid200(f[2..])).ToArray();
            var m217 = patched.Where(f => ReplayFrames.Mid(f) == 217).ToArray();
            Require(m200.Length == 4, $"expected 4 login mid=200 frames, got {m200.Length}");
            var friendTab = m200.First(x => x.ListType == Consts.FRIEND_LIST_FRIEND);
            Require(friendTab.Cards.Any(c => c.ActorId == 80000001L) && friendTab.JoinTimes.ContainsKey(80000001L),
                "login Friend tab must include auto-accepted preset with join_time");
            var applyTab = m200.First(x => x.ListType == Consts.FRIEND_LIST_APPLY);
            Require(applyTab.Cards.Any(c => c.ActorId == b.ActorId && c.Nickname == "TesterB"),
                "login Apply tab must include real pending target");
            Require(m217.Length == 1 && Messages.Number(Messages.ParsePairs(m217[0][2..]), 2) == 1,
                "login mid=217 must reflect DND=true");
        }
        finally { CleanupArea(dir); }
    }

    private static void SearchRecommendAndCardFlow()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("f2");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var b = RegisterSecondAccount(rt, "user_b_search", "BorealFox");

            var rec = rt.Friends.Recommend(rt.DefaultContext.State);
            var recCards = DecodeMid202Or204(rec.SelfFrames[0].Body).Cards;
            Require(recCards.Count > 0 && recCards.Count <= Consts.FRIEND_RECOMMEND_MAX, $"recommend count={recCards.Count}");
            Require(recCards.All(c => c.ActorId != rt.PrimaryActorId), "recommend must exclude self");
            Require(recCards.Any(c => c.ActorId == b.ActorId && c.Nickname == "BorealFox"), "recommend must include real user B");

            // Search by exact UID & nickname substring
            var byUid = rt.Friends.Search(rt.DefaultContext.State, new Messages.FriendSearchReq(b.ActorId, ""));
            var uidCards = DecodeMid202Or204(byUid.SelfFrames[0].Body).Cards;
            Require(uidCards.Count == 1 && uidCards[0].ActorId == b.ActorId, "UID search failed");

            var byNick = rt.Friends.Search(rt.DefaultContext.State, new Messages.FriendSearchReq(0, "boreal"));
            var nickCards = DecodeMid202Or204(byNick.SelfFrames[0].Body).Cards;
            Require(nickCards.Any(c => c.ActorId == b.ActorId), "nickname search failed");

            // Non-self PlayerCard (mid=195 -> mid=196)
            var bCardFrame = rt.DefaultContext.Tasks.PlayerCard(b.ActorId);
            var bCard = DecodeMid196(bCardFrame[0].Body);
            Require(bCard.Result == 0 && bCard.ActorId == b.ActorId && bCard.Nickname == "BorealFox",
                $"PlayerCard for B failed: actor={bCard.ActorId} nick={bCard.Nickname}");

            var pCardFrame = rt.DefaultContext.Tasks.PlayerCard(80000001L);
            var pCard = DecodeMid196(pCardFrame[0].Body);
            Require(pCard.Result == 0 && pCard.ActorId == 80000001L, "PlayerCard for preset failed");
        }
        finally { CleanupArea(dir); }
    }

    private static void MultiAccountLifecycleFlow()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("f3");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var b = RegisterSecondAccount(rt, "friend_user_b", "CommanderB");

            RunDualSessionTestAsync(rt, async (sA, sB) =>
            {
                // Self apply fails
                await sA.SendEncryptedAsync(205, Wire.Vi(1, (ulong)rt.PrimaryActorId));
                var selfErr = DecodeMid10((await sA.ReadUntilMidAsync(10)).Last().Body);
                Require(selfErr.Result == Consts.OP_FRIEND_SELF, $"expected OP_FRIEND_SELF, got {selfErr.Result}");

                // A applies to B -> B receives live mid=218 + mid=200(Inbox)
                await sA.SendEncryptedAsync(205, Wire.Vi(1, (ulong)b.ActorId));
                var applyAck = DecodeMid10((await sA.ReadUntilMidAsync(10)).Last().Body);
                Require(applyAck.Result == 0, $"apply ack failed: {applyAck.Result}");

                var bPush = await sB.ReadUntilMidAsync(200);
                Require(bPush.Any(f => f.Mid == 218 && Messages.ParseFirstUInt(f.Body) == rt.PrimaryActorId),
                    "online target B must receive mid=218(A)");
                var bInbox = DecodeMid200(bPush.Last(f => f.Mid == 200).Body);
                Require(bInbox.ListType == Consts.FRIEND_LIST_INBOX && bInbox.Cards.Any(c => c.ActorId == rt.PrimaryActorId),
                    "online target B must receive Inbox mid=200");

                // Duplicate apply -> OP_FRIEND_ALREADY_APPLIED
                await sA.SendEncryptedAsync(205, Wire.Vi(1, (ulong)b.ActorId));
                var dupAck = DecodeMid10((await sA.ReadUntilMidAsync(10)).Last().Body);
                Require(dupAck.Result == Consts.OP_FRIEND_ALREADY_APPLIED, $"expected ALREADY_APPLIED, got {dupAck.Result}");

                // B accepts A -> both get Friend mid=200 live
                await sB.SendEncryptedAsync(206, Wire.Cat(Wire.Vi(1, (ulong)rt.PrimaryActorId), Wire.Vi(2, 1)));
                var opAck = DecodeMid10((await sB.ReadUntilMidAsync(10)).Last().Body);
                Require(opAck.Result == 0, $"operate accept failed: {opAck.Result}");

                var aPush = await sA.ReadUntilMidAsync(200);
                var aFriends = DecodeMid200(aPush.First(f => f.Mid == 200).Body);
                Require(aFriends.ListType == Consts.FRIEND_LIST_FRIEND && aFriends.Cards.Any(c => c.ActorId == b.ActorId),
                    "A must receive Friend list push on accept");

                // Even preset apply stays pending & can be withdrawn via 207
                await sA.SendEncryptedAsync(205, Wire.Vi(1, 80000002L));
                Require(DecodeMid10((await sA.ReadUntilMidAsync(10)).Last().Body).Result == 0, "even preset apply failed");
                await sA.SendEncryptedAsync(207, Wire.Vi(1, 80000002L));
                var wAck = DecodeMid10((await sA.ReadUntilMidAsync(10)).Last().Body);
                Require(wAck.Result == 0, $"withdraw failed: {wAck.Result}");

                // A deletes B -> bilateral deletion
                await sA.SendEncryptedAsync(208, Wire.Vi(1, (ulong)b.ActorId));
                Require(DecodeMid10((await sA.ReadUntilMidAsync(10)).Last().Body).Result == 0, "delete friend failed");
                var bDelPush = DecodeMid200((await sB.ReadUntilMidAsync(200)).Last().Body);
                Require(bDelPush.ListType == Consts.FRIEND_LIST_FRIEND && bDelPush.Cards.Count == 0,
                    "B friend list must be empty after deletion");
            }).GetAwaiter().GetResult();
        }
        finally { CleanupArea(dir); }
    }

    private static void BlacklistFlow()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("f4");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var b = RegisterSecondAccount(rt, "friend_b_blk", "BlockedTarget");
            var ctxA = rt.DefaultContext;
            var ctxB = rt.FindContextByActorId(b.ActorId)!;

            // Become friends first via odd mutual apply
            Require(rt.Friends.Apply(ctxA.State, b.ActorId, true).OpResult == 0, "apply failed");
            Require(rt.Friends.RequestOperate(ctxB.State, new(rt.PrimaryActorId, true, false), true).OpResult == 0, "accept failed");

            // A blacklists B -> removes friendship on both sides
            var blk = rt.Friends.BlacklistAdd(ctxA.State, b.ActorId, true);
            Require(blk.OpResult == 0, "blacklist add failed");
            var listA = DecodeMid200(rt.Friends.GetList(ctxA.State, Consts.FRIEND_LIST_FRIEND, true).SelfFrames[0].Body);
            var listB = DecodeMid200(rt.Friends.GetList(ctxB.State, Consts.FRIEND_LIST_FRIEND, true).SelfFrames[0].Body);
            var blkA = DecodeMid200(rt.Friends.GetList(ctxA.State, Consts.FRIEND_LIST_BLACKLIST, true).SelfFrames[0].Body);
            Require(listA.Cards.Count == 0 && listB.Cards.Count == 0, "friendship must be cleared on blacklist");
            Require(blkA.Cards.Any(c => c.ActorId == b.ActorId), "B must appear in blacklist");

            // B applying to A fails with OP_FRIEND_BLACKLISTED
            var blockedApply = rt.Friends.Apply(ctxB.State, rt.PrimaryActorId, true);
            Require(blockedApply.OpResult == Consts.OP_FRIEND_BLACKLISTED, $"expected BLACKLISTED, got {blockedApply.OpResult}");

            // Unblock then B applies and A rejects + blacklists
            Require(rt.Friends.BlacklistDelete(ctxA.State, b.ActorId, true).OpResult == 0, "unblock failed");
            Require(rt.Friends.Apply(ctxB.State, rt.PrimaryActorId, true).OpResult == 0, "re-apply after unblock failed");
            Require(rt.Friends.RequestOperate(ctxA.State, new(b.ActorId, false, true), true).OpResult == 0, "reject+blk failed");
            Require(rt.Friends.Apply(ctxB.State, rt.PrimaryActorId, true).OpResult == Consts.OP_FRIEND_BLACKLISTED,
                "reject+blacklist must block future applications");
        }
        finally { CleanupArea(dir); }
    }

    private static void DoNotDisturbFlow()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("f5");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var b = RegisterSecondAccount(rt, "friend_b_dnd", "QuietB");
            var ctxB = rt.FindContextByActorId(b.ActorId)!;

            Require(rt.Friends.SetDoNotDisturb(ctxB.State, true, true).OpResult == 0, "set DND failed");
            var status = rt.Friends.GetDoNotDisturbStatus(ctxB.State);
            Require(Messages.Number(Messages.ParsePairs(status.SelfFrames[0].Body), 2) == 1, "DND status must be true");

            var rejected = rt.Friends.Apply(rt.DefaultContext.State, b.ActorId, true);
            Require(rejected.OpResult == Consts.OP_FRIEND_DO_NOT_DISTURB, $"expected DND error, got {rejected.OpResult}");

            Require(rt.Friends.SetDoNotDisturb(ctxB.State, false, true).OpResult == 0, "clear DND failed");
            Require(rt.Friends.Apply(rt.DefaultContext.State, b.ActorId, true).OpResult == 0, "apply after DND off should succeed");
        }
        finally { CleanupArea(dir); }
    }

    private static void GiftAndRolloverFlow()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("f6");
        try
        {
            var rt = CreateRuntime(dir, clock);
            var b = RegisterSecondAccount(rt, "friend_b_gift", "GiftFriend");
            var ctxA = rt.DefaultContext;
            var ctxB = rt.FindContextByActorId(b.ActorId)!;

            // Activate tasks on A so EV_FRIEND_GIFT(32) updates count 20011
            ctxA.State.Mutate(d =>
                TaskService.EnsureSynced(d, ctxA.Mail, clock.UtcNow, clock.UnixSeconds, new TaskTracker(), BattlePassService.CurrentSeason),
                save: true);

            // Become friends with B and 2 odd presets (80000001, 80000003)
            Require(rt.Friends.Apply(ctxA.State, b.ActorId, true).OpResult == 0, "apply B");
            Require(rt.Friends.RequestOperate(ctxB.State, new(rt.PrimaryActorId, true, false), true).OpResult == 0, "accept A");
            Require(rt.Friends.Apply(ctxA.State, 80000001L, true).OpResult == 0, "add 80000001");
            Require(rt.Friends.Apply(ctxA.State, 80000003L, true).OpResult == 0, "add 80000003");

            // Single gift A -> B
            var gift1 = rt.Friends.Gift(ctxA.State, ctxA.Mail, b.ActorId, BattlePassService.CurrentSeason, true);
            Require(gift1.OpResult == 0, $"gift B failed: {gift1.OpResult}");
            Require(gift1.SelfFrames.Any(f => f.Mid == 12), "sender must receive mid=12 for item 14");
            Require(gift1.SelfFrames.Any(f => f.Mid == 16), "sender must receive mid=16 for EV_FRIEND_GIFT(32)");
            Require(gift1.RemotePushes.Length == 1 && gift1.RemotePushes[0].Frames.Any(f => f.Mid == 210),
                "receiver B push must contain mid=12 & mid=210");

            // Duplicate gift to B -> OP_FRIEND_GIFT_ALREADY_SENT
            var dup = rt.Friends.Gift(ctxA.State, ctxA.Mail, b.ActorId, BattlePassService.CurrentSeason, true);
            Require(dup.OpResult == Consts.OP_FRIEND_GIFT_ALREADY_SENT, $"expected ALREADY_SENT, got {dup.OpResult}");

            // GiftAll sends to remaining 2 preset friends
            var giftAll = rt.Friends.GiftAll(ctxA.State, ctxA.Mail, BattlePassService.CurrentSeason, true);
            Require(giftAll.OpResult == 0, $"giftAll failed: {giftAll.OpResult}");
            var f220 = giftAll.SelfFrames.First(f => f.Mid == 220).Body;
            var giftedIds = Wire.Walk(f220).Where(x => x.Number == 2 && x.Type == 2).SelectMany(x => Wire.Unpack(x.Bytes)).Select(x => unchecked((long)x)).ToArray();
            Require(giftedIds.Length == 2, $"expected 2 friends gifted in GiftAll, got {giftedIds.Length}");

            // Check Item 14 balance, EV_FRIEND_GIFT count 20011, and FriendPointLog
            Require(ItemCount(ctxA.State, Consts.ITEM_FRIEND_POINT) == 30,
                $"A item 14={ItemCount(ctxA.State, Consts.ITEM_FRIEND_POINT)}");
            Require(ItemCount(ctxB.State, Consts.ITEM_FRIEND_POINT) == 10,
                $"B item 14={ItemCount(ctxB.State, Consts.ITEM_FRIEND_POINT)}");
            Require(TaskCount(ctxA.State, 20011) == 3,
                $"EV_FRIEND_GIFT count 20011={TaskCount(ctxA.State, 20011)}");

            var logA = rt.Friends.PointLog(ctxA.State, Consts.FRIEND_POINT_LOG_GIFT, true);
            var logAEntries = FriendState.ReadPointLogs(ctxA.State.Snapshot(), Consts.FRIEND_POINT_LOG_GIFT);
            Require(logAEntries.Count == 3 && logAEntries[0].Source == "赠送好友", "A point log source mismatch");
            var logBEntries = FriendState.ReadPointLogs(ctxB.State.Snapshot(), Consts.FRIEND_POINT_LOG_GIFT);
            Require(logBEntries.Count == 1 && logBEntries[0].Source == "好友赠送", "B point log source mismatch");
            Require(logA.OpResult == 0 && Messages.Number(Messages.ParsePairs(logA.SelfFrames[0].Body), 3) == 30,
                "daily_friend_point in mid=215 mismatch");

            // Friend Shop (shopId 90801) integration check when shop.json present
            if (rt.ShopConfig.IsLoaded && rt.ShopConfig.GetShop(90801L) is not null)
            {
                var friendGoods = rt.ShopConfig.Goods.Values
                    .Where(g => g.ShopId == 90801L && g.PriceId == Consts.ITEM_FRIEND_POINT)
                    .OrderBy(g => g.Id)
                    .FirstOrDefault();
                if (friendGoods is not null)
                {
                    ctxA.State.Mutate(d =>
                    {
                        if (!ShopState.IsActive(d))
                            ShopService.Activate(d, rt.ShopConfig, clock.UtcNow);
                        d.Map("items")[Consts.ITEM_FRIEND_POINT.ToString()] = new List<object?> { friendGoods.PriceCount + 100L, Consts.DEFAULT_ITEM_EXPIRY };
                    }, save: true);
                    var buyReq = Messages.ParseShopPurchase(Wire.Cat(Wire.Vi(1, 90801), Wire.Vi(2, 0), Wire.Vi(3, 1), Wire.Vi(4, (ulong)friendGoods.Id)));
                    var buy = ctxA.Shop.Purchase(buyReq, saveEnabled: true);
                    Require(buy.OpResult == 0, $"friend shop 90801 purchase failed: {buy.OpResult}");
                    Require(ItemCount(ctxA.State, Consts.ITEM_FRIEND_POINT) == 100L, "friend shop 90801 should spend exact item 14 price");
                }
            }

            // Advance across UTC+8 05:00 -> rollover clears gift_sent_actor_ids and emits mid=200(Friend)
            clock.UtcNow = new DateTimeOffset(2026, 11, 28, 5, 1, 0, TimeSpan.FromHours(8));
            var rollover = rt.DayChange.RolloverPlayer(ctxA, clock.UtcNow);
            Require(rollover is not null && rollover.Any(f => f.Mid == 200), "daychange must push mid=200");
            var postRoll200 = DecodeMid200(rollover!.First(f => f.Mid == 200).Body);
            Require(postRoll200.GiftSent.Count == 0, "gift_sent_actor_ids must reset after 05:00 rollover");
        }
        finally { CleanupArea(dir); }
    }

    private static void NoSaveAndExpiryFlow()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8)));
        var dir = CreateArea("f7");
        try
        {
            var rtNoSave = CreateRuntime(dir, clock, tutorialReward: true, save: false);
            var applyDry = rtNoSave.Friends.Apply(rtNoSave.DefaultContext.State, 80000001L, saveEnabled: false);
            Require(applyDry.OpResult == 0, "dry-run apply ack failed");
            Require(!FriendState.IsActive(rtNoSave.DefaultContext.State.Snapshot()), "--save 0 must not create friend key");

            var rt = CreateRuntime(dir, clock, tutorialReward: true, save: true);
            rt.Friends.Apply(rt.DefaultContext.State, 80000002L, saveEnabled: true);
            clock.UtcNow = clock.UtcNow.AddDays(Consts.FRIEND_REQUEST_EXPIRE_DAYS + 1);
            var listAfterExpiry = DecodeMid200(rt.Friends.GetList(rt.DefaultContext.State, Consts.FRIEND_LIST_APPLY, true).SelfFrames[0].Body);
            Require(listAfterExpiry.Cards.Count == 0, "7-day expired apply request must be pruned");
        }
        finally { CleanupArea(dir); }
    }
}
