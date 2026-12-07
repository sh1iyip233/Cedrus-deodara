using System.Buffers.Binary;
using System.Globalization;
using NldServer;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;
using NldServer.Random;
using NldServer.Sessions;

namespace NldServer.Tests;

/// <summary>
/// 商店、离线模拟充值（IAP）、月卡、高级账号、首充三连、每日手动刷新与跨周期重置的端到端测试。
/// </summary>
internal static class ShopTests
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
            ("SH1 shop.json loads all tables and matches official login mid=144 byte-for-byte", ConfigAndLoginMid144Parity),
            ("SH2 mid=143 GetShopList and mid=41 GetShopContent return shop data and reject unknown shops", ShopListAndContentFlow),
            ("SH3 mid=43 ShopPurchase currency buys, limits, and ActorLevel unlock gates", ShopPurchaseAndUnlockFlow),
            ("SH4 mid=128 RefreshShop re-rolls 8 items, resets counts, follows cost ladder, and caps at 10", RefreshShopFlow),
            ("SH5 mid=174/56/67 Credit recharge first-double, repeat grant, and mid=58/28 Credit->Diamond 1:1", CreditRechargeAndExchangeFlow),
            ("SH6 Monthly Pass purchase (9010101), daily claim (mid=130), 180d cap, and catch-up mail 3000008", MonthlyPassFlow),
            ("SH7 Premium Account purchase (9060101..6), 360d cap, free daily items in 90602, and red-dot", PremiumAccountFlow),
            ("SH8 FirstRecharge chain (9030001..3), char 100006 unlock/dup, BattlePass IAP, and chest UseItem", FirstRechargeBattlePassChestFlow),
            ("SH9 Periodic resets (daily/weekly/monthly) and login FramePatcher mid=144/57 persistence", PeriodicResetAndLoginPatchFlow),
            ("SH10 Flare activity 20004 (90701/90702/90305), ActivityDay(20004, 7) gate, and 101407/10 certs", FlareShopAndActivityDayFlow)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string CreateArea(OrderedMap state)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nld-shop-" + Guid.NewGuid().ToString("N"));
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

    private static ServerRuntime CreateRuntime(string dataDir, IClock clock, bool save = true)
    {
        var opts = Options.Parse([
            "--data-dir", dataDir,
            "--capture-dir", captureDir,
            "--rng-seed", "20261111",
            "--save", save ? "1" : "0",
            "--tutorial-reward", "0",
            "--tutorial-team", "0",
            "--sweep-settle", "0",
            "--battle-mids", ""
        ]);
        return new(opts, clock, new Log(null, clock, TextWriter.Null));
    }

    private static OrderedMap SeededState()
    {
        var state = PlayerState.Defaults();
        state["seeded"] = 1L;
        state.Map("items")["1"] = new List<object?> { 100000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["2"] = new List<object?> { 50000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["4"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["9"] = new List<object?> { 10000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["14"] = new List<object?> { 20000L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["118"] = new List<object?> { 500L, Consts.DEFAULT_ITEM_EXPIRY };
        state.Map("items")["1004"] = new List<object?> { 20000L, Consts.DEFAULT_ITEM_EXPIRY };
        state["taskDay"] = 20261121L;
        state["taskWeek"] = 20261116L;
        return state;
    }

    private static long ItemCount(OrderedMap data, long id) =>
        data.Map("items").Get(id.ToString(CultureInfo.InvariantCulture)) is List<object?> { Count: > 0 } rec ? J.Int(rec[0]) : 0L;

    private static (ulong Mid, ulong Rc) ParseOp(byte[] body)
    {
        var f = Messages.ParsePairs(body);
        return (Messages.Number(f, 1), Messages.Number(f, 2));
    }

    private static List<(int Mid, byte[] Body)> Run(ServerRuntime runtime, params (int Mid, byte[] Body)[] requests)
    {
        var rc4 = new Rc4(Rc4.Ksa([1, 0, 0, 0, 0, 0, 0, 0]));
        var parts = new List<byte[]> { HandshakeFrame(runtime.InitialSbox) };
        foreach (var (mid, body) in requests) parts.Add(ClientFrame(mid, body, rc4));
        using var stream = new DuplexStream(Wire.Cat(parts));
        new SessionHandler(runtime).RunAsync(stream, "127.0.0.1:shop-test").GetAwaiter().GetResult();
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

    // =====================================================================
    // SH1: 配置完整性与官方抓包 mid=144 逐字节对齐
    // =====================================================================
    private static void ConfigAndLoginMid144Parity()
    {
        var cfg = ShopConfig.Load(serverDir);
        Require(cfg.IsLoaded, "shop.json must be loaded");
        Require(cfg.Shops.Count == 29, $"expected 29 shops, got {cfg.Shops.Count}");
        Require(cfg.Goods.Count == 177, $"expected 177 goods, got {cfg.Goods.Count}");
        Require(cfg.CurrencyGoods.Count == 69, $"expected 69 currency goods, got {cfg.CurrencyGoods.Count}");
        Require(cfg.Items.Count >= 140, $"expected >= 140 items, got {cfg.Items.Count}");
        Require(cfg.ShopList.Count == 25, $"expected 25 shopList entries, got {cfg.ShopList.Count}");
        Require(cfg.ShopDataOrder.Count == 13, $"expected 13 shopDataOrder entries, got {cfg.ShopDataOrder.Count}");

        // 验证未购买状态下生成的 mid=144 与官方登录抓包 #24 mid=144 完全逐字节相等
        var fresh = PlayerState.Defaults();
        fresh.Map("props")["4"] = 1793967095L;
        var built = ShopService.BuildGetShopListWire(fresh, cfg);

        var replayOpts = Options.Parse(["--capture-dir", captureDir]);
        var replay = new ReplayFrames(replayOpts);
        var officialMid144 = replay.State.First(f => ReplayFrames.Mid(f) == 144)[2..];
        Require(built.AsSpan().SequenceEqual(officialMid144),
            $"BuildGetShopListWire len={built.Length} differs from official mid=144 len={officialMid144.Length}");

        // 验证只读查询不往 Defaults() 写入 "shop" 键
        var defaults = PlayerState.Defaults();
        var before = PyJson.Dumps(defaults);
        _ = ShopState.IsActive(defaults);
        _ = ShopState.PurchasedCount(defaults, 9020103);
        _ = ShopState.AllIapPurchases(defaults);
        Require(PyJson.Dumps(defaults) == before, "read-only ShopState queries must not mutate Defaults()");
    }

    // =====================================================================
    // SH2: mid=143 GetShopList 与 mid=41 GetShopContent
    // =====================================================================
    private static void ShopListAndContentFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            var listFrames = Run(runtime, (143, [])).Skip(1).ToArray();
            Require(listFrames.Length == 2 && listFrames[0].Mid == 144 && listFrames[1].Mid == 10,
                $"mid=143 expected [144,10], got [{string.Join(",", listFrames.Select(f => f.Mid))}]");
            Require(ParseOp(listFrames[1].Body) == (143, 0), "mid=143 OpResult must be ok");

            var contentFrames = Run(runtime, (41, Wire.Vi(1, 90201))).Skip(1).ToArray();
            Require(contentFrames.Length == 2 && contentFrames[0].Mid == 42 && contentFrames[1].Mid == 10,
                $"mid=41 expected [42,10], got [{string.Join(",", contentFrames.Select(f => f.Mid))}]");
            var shopHeader = Messages.ParsePairs(contentFrames[0].Body);
            Require(Messages.Number(shopHeader, 1) == 90201, "mid=42 must report shop_id=90201");

            var badFrames = Run(runtime, (41, Wire.Vi(1, 999999))).Skip(1).ToArray();
            Require(badFrames.Length == 1 && badFrames[0].Mid == 10, "unknown shop must return single OpResult");
            Require(ParseOp(badFrames[0].Body) == (41, ShopService.OP_SHOP_NOT_EXIST), "unknown shop must return 31002");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // SH3: mid=43 商店购买、限购拦截与指挥官等级解锁礼包
    // =====================================================================
    private static void ShopPurchaseAndUnlockFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            var diamondBefore = ItemCount(runtime.State.Snapshot(), 2);
            // 购买 90201 的第 0 槽（9020103：淡海糖果 7x1，单价 50 钻，限购 2）
            var buy1 = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90201), Wire.Vi(2, 0), Wire.Vi(3, 1), Wire.Vi(4, 9020103)))).Skip(1).ToArray();
            var mids1 = buy1.Select(f => f.Mid).ToList();
            Require(mids1.Contains(23) && mids1.Contains(12) && mids1.Contains(42) && mids1[^1] == 10,
                $"buy1 frames=[{string.Join(",", mids1)}]");
            Require(mids1.IndexOf(23) > mids1.IndexOf(12) && mids1.IndexOf(23) > mids1.IndexOf(42),
                "buy1 mid=23 must follow mid=12 and mid=42");
            var buy1Mid23 = Messages.ParsePairs(buy1.First(f => f.Mid == 23).Body);
            Require(Messages.Number(buy1Mid23, 1) == ShopService.SRC_SHOP_PURCHASE && Messages.Number(buy1Mid23, 2) == 9020103,
                "normal exchange item must emit ItemSource=10 with goodsId=9020103");
            Require(ParseOp(buy1[^1].Body) == (43, 0), "buy1 must succeed");

            var snap1 = runtime.State.Snapshot();
            Require(ItemCount(snap1, 2) == diamondBefore - 50, "50 diamond deducted");
            Require(ItemCount(snap1, 7) == 1, "1 candy granted");
            Require(ShopState.PurchasedCount(snap1, 9020103) == 1, "purchased_count=1");

            // 再买 1 次达上限 2
            var buy2 = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90201), Wire.Vi(2, 0), Wire.Vi(3, 1)))).Skip(1).ToArray();
            Require(ParseOp(buy2[^1].Body) == (43, 0), "buy2 must succeed");
            Require(ShopState.PurchasedCount(runtime.State.Snapshot(), 9020103) == 2, "purchased_count=2");

            // 第 3 次购买超限 -> 31004
            var buy3 = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90201), Wire.Vi(2, 0), Wire.Vi(3, 1)))).Skip(1).ToArray();
            Require(ParseOp(buy3[^1].Body) == (43, ShopService.OP_SHOP_PURCHASE_COUNT_NOT_ENOUGH),
                $"expected 31004 on sold-out item, got {ParseOp(buy3[^1].Body).Rc}");

            // 信用点数购买周期自动拆包礼包 9030102（花费 11x200，自动拆包 40102 -> 1110001x2 + 3x6000）：
            // 必须以 ItemSource=14 (SRC_USE_ITEM_CHEST, sourceId=40102) 下发 mid=23，避免被客户端 PurchaseGift=true 忽略
            runtime.State.Mutate(d => d.Map("items")["11"] = new List<object?> { 2000L, Consts.DEFAULT_ITEM_EXPIRY }, save: true);
            var expBeforeGift = ItemCount(runtime.State.Snapshot(), 3);
            var creditGiftBuy = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90301), Wire.Vi(2, 1), Wire.Vi(3, 1), Wire.Vi(4, 9030102)))).Skip(1).ToArray();
            Require(ParseOp(creditGiftBuy[^1].Body) == (43, 0), "credit gift pack 9030102 must succeed");
            var cgMids = creditGiftBuy.Select(f => f.Mid).ToList();
            Require(cgMids.IndexOf(23) > cgMids.IndexOf(12) && cgMids.IndexOf(23) > cgMids.IndexOf(42),
                "credit gift pack mid=23 must follow mid=12 and mid=42");
            var cgMid23 = Messages.ParsePairs(creditGiftBuy.First(f => f.Mid == 23).Body);
            Require(Messages.Number(cgMid23, 1) == ShopService.SRC_USE_ITEM_CHEST && Messages.Number(cgMid23, 2) == 40102,
                $"auto-open credit gift pack must emit ItemSource=14 sourceId=40102, got src={Messages.Number(cgMid23, 1)} sid={Messages.Number(cgMid23, 2)}");
            var snapAfterCreditGift = runtime.State.Snapshot();
            Require(ItemCount(snapAfterCreditGift, 11) == 1800, "200 credit deducted");
            Require(ItemCount(snapAfterCreditGift, 1110001) == 2, "2 tickets granted from 40102");
            Require(ItemCount(snapAfterCreditGift, 3) == expBeforeGift + 6000, "6000 exp granted from 40102");

            // 信用点数购买时装 9040101（20000103，StorageType=6 非自动拆包礼包）：仍使用 ItemSource=10
            var clothBuy = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90401), Wire.Vi(2, 0), Wire.Vi(3, 1), Wire.Vi(4, 9040101)))).Skip(1).ToArray();
            Require(ParseOp(clothBuy[^1].Body) == (43, 0), "credit cloth 9040101 must succeed");
            var clothMid23 = Messages.ParsePairs(clothBuy.First(f => f.Mid == 23).Body);
            Require(Messages.Number(clothMid23, 1) == ShopService.SRC_SHOP_PURCHASE && Messages.Number(clothMid23, 2) == 9040101,
                "credit cloth purchase must keep ItemSource=10");
            Require(ItemCount(runtime.State.Snapshot(), 11) == 1120, "680 credit deducted for cloth");
            Require(ItemCount(runtime.State.Snapshot(), 20000103) == 1, "cloth 20000103 granted");

            // 成长礼包 9030302 需要 ActorLevel(10)：当前 1 级应被 31014 拦截
            var lockedBuy = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90303), Wire.Vi(2, 1), Wire.Vi(3, 1), Wire.Vi(4, 9030302)))).Skip(1).ToArray();
            Require(ParseOp(lockedBuy[^1].Body) == (43, ShopService.OP_SHOP_CHECK_NOT_UNLOCK),
                $"expected 31014 when level<10, got {ParseOp(lockedBuy[^1].Body).Rc}");

            // 升到 10 级后购买 9030302（花费 200 钻，自动拆包 40302 -> 1110001x3 + 104101x5，ItemSource=14）
            runtime.State.Mutate(d => d.Map("props")["8"] = 10L, save: true);
            var unlockedBuy = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90303), Wire.Vi(2, 1), Wire.Vi(3, 1), Wire.Vi(4, 9030302)))).Skip(1).ToArray();
            Require(ParseOp(unlockedBuy[^1].Body) == (43, 0), "unlocked growth pack must succeed");
            var growthMid23 = Messages.ParsePairs(unlockedBuy.First(f => f.Mid == 23).Body);
            Require(Messages.Number(growthMid23, 1) == ShopService.SRC_USE_ITEM_CHEST && Messages.Number(growthMid23, 2) == 40302,
                $"growth pack must emit ItemSource=14 sourceId=40302, got src={Messages.Number(growthMid23, 1)} sid={Messages.Number(growthMid23, 2)}");
            var snapAfterPack = runtime.State.Snapshot();
            Require(ItemCount(snapAfterPack, 1110001) == 5, $"expected 2+3=5 tickets after 40102+40302, got {ItemCount(snapAfterPack, 1110001)}");
            Require(ItemCount(snapAfterPack, 104101) == 5, $"expected 5 boxes from 40302, got {ItemCount(snapAfterPack, 104101)}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // SH4: mid=128 手动刷新阶梯价格、10 次上限与已购次数重置
    // =====================================================================
    private static void RefreshShopFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            // 非可刷商店 90202 -> 31009
            var badRef = Run(runtime, (128, Wire.Cat(Wire.Vi(1, 90202), Wire.Vi(2, 50)))).Skip(1).ToArray();
            Require(ParseOp(badRef[^1].Body) == (128, ShopService.OP_SHOP_CANNOT_HAND_REFRESH), "90202 cannot hand-refresh");

            var diamondStart = ItemCount(runtime.State.Snapshot(), 2);
            long totalSpent = 0;
            long[] expectedCosts = [50, 50, 50, 50, 50, 100, 100, 100, 100, 100];

            for (var i = 0; i < 10; i++)
            {
                var frames = Run(runtime, (128, Wire.Cat(Wire.Vi(1, 90201), Wire.Vi(2, (ulong)expectedCosts[i])))).Skip(1).ToArray();
                Require(ParseOp(frames[^1].Body) == (128, 0), $"refresh #{i + 1} failed");
                Require(frames.Any(f => f.Mid == 42), "refresh must return mid=42");
                totalSpent += expectedCosts[i];
                var snap = runtime.State.Snapshot();
                Require(ShopState.HandRefreshCount(snap, 90201) == i + 1, $"handRefreshCount={ShopState.HandRefreshCount(snap, 90201)}");
                var rolled = ShopState.GetRolledGoods(snap, 90201);
                Require(rolled is { Length: 8 } && rolled.Distinct().Count() == 8, "90201 must roll 8 distinct items");
            }

            Require(ItemCount(runtime.State.Snapshot(), 2) == diamondStart - totalSpent, $"expected -{totalSpent} diamond");

            // 第 11 次刷新超上限 -> 31010
            var overRef = Run(runtime, (128, Wire.Cat(Wire.Vi(1, 90201), Wire.Vi(2, 100)))).Skip(1).ToArray();
            Require(ParseOp(overRef[^1].Body) == (128, ShopService.OP_SHOP_REFRESH_COUNT_LIMIT), "11th refresh must return 31010");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // SH5: mid=174/56/67 信用点充值首充双倍、复购常态与 mid=58 1:1 兑钻
    // =====================================================================
    private static void CreditRechargeAndExchangeFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            // 1. 客户端点击 9050101 发送 mid=174：离线直充直接结算（6 元档 = 60 信用点，首充双倍 -> 120 信用点），
            //    且以 OpResult(43, 0) 收尾（绝不回 OpResult(174, 0) 以免触发客户端 Event 411 调起 B 站 SDK 支付页）
            var pay1 = Run(runtime, (174, Wire.Cat(
                Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_9050101")),
                Wire.Vi(2, 1),
                Wire.Vi(3, 90501)))).Skip(1).ToArray();
            Require(ParseOp(pay1[^1].Body) == (43, 0), "mid=174 direct settle must conclude with OpResult(43, 0)");
            Require(!pay1.Any(f => f.Mid == 10 && ParseOp(f.Body).Mid == 174), "mid=174 must not emit OpResult(174, 0)");
            Require(pay1.Any(f => f.Mid == 23) && pay1.Any(f => f.Mid == 57), "pay1 must emit mid=23 and mid=57");
            Require(ItemCount(runtime.State.Snapshot(), 11) == 120, $"first purchase must grant 120 credit (double), got {ItemCount(runtime.State.Snapshot(), 11)}");

            // 2. 第二次购买 9050101（通过 mid=56 或 mid=67 直充）：不再双倍，+60 -> 180 信用点
            var pay2 = Run(runtime, (56, Wire.Ld(4, Utf8.Encode("PHXH_CurrencyShop_9050101")))).Skip(1).ToArray();
            Require(ParseOp(pay2[^1].Body) == (56, 0), "second purchase 9050101 via mid=56 must succeed");
            var snap2 = runtime.State.Snapshot();
            Require(ItemCount(snap2, 11) == 180, $"second purchase must grant 60 credit, total={ItemCount(snap2, 11)}");
            Require(ShopState.IapPurchaseCount(snap2, 9050101) == 2, "iap purchase count must be 2");
            Require(snap2.Map("props").Int("22") == 12, "TotalPayAmounts must accumulate 6+6=12 RMB");

            // 3. mid=58 信用点(11) 1:1 兑换免费钻石(2)
            var diamondBefore = ItemCount(snap2, 2);
            var exch = Run(runtime, (58, Wire.Cat(Wire.Vi(1, 11), Wire.Vi(2, 100), Wire.Vi(3, 2)))).Skip(1).ToArray();
            Require(ParseOp(exch[^1].Body) == (58, 0), "credit->diamond 1:1 exchange must succeed");
            var snap3 = runtime.State.Snapshot();
            Require(ItemCount(snap3, 11) == 80, "100 credit consumed");
            Require(ItemCount(snap3, 2) == diamondBefore + 100, "100 diamond added");

            // 4. 客户端实际路径 mid=28 (Clt_G_UseItem) 信用点(11) 1:1 兑换打口磁带(2)：
            //    f1=11, f2=50, f4(isPushItemlist)=1, f5=138, f6=2
            var usePush = Run(runtime, (28, Wire.Cat(
                Wire.Vi(1, 11),
                Wire.Vi(2, 50),
                Wire.Vi(4, 1),
                Wire.Vi(5, 138),
                Wire.Vi(6, 2)))).Skip(1).ToArray();
            Require(usePush.Select(f => f.Mid).SequenceEqual([23, 12, 10]),
                $"mid=28 credit exchange (isPush=1) frames mismatch: [{string.Join(",", usePush.Select(f => f.Mid))}]");
            var m23Fields = Wire.Walk(usePush[0].Body).ToList();
            Require(Messages.Number(Messages.ParsePairs(usePush[0].Body), 1) == Consts.SRC_USE_ITEM,
                "mid=28 credit exchange mid=23 must use ItemSource.UseItem (13)");
            Require(Messages.Number(Messages.ParsePairs(usePush[0].Body), 2) == 11,
                "mid=28 credit exchange mid=23 sourceId must be 11");
            Require(Wire.Unpack(m23Fields.First(f => f.Number == 3 && f.Type == 2).Bytes).SequenceEqual([2UL]) &&
                    Wire.Unpack(m23Fields.First(f => f.Number == 4 && f.Type == 2).Bytes).SequenceEqual([50UL]),
                "mid=28 credit exchange mid=23 must grant 2 x 50");
            Require(ParseOp(usePush[^1].Body) == (28, 0), "mid=28 credit exchange must end with OpResult(28, 0)");

            // 5. mid=28 isPushItemlist=false 不发 mid=23，但仍扣费、发钻、落盘
            var useSilent = Run(runtime, (28, Wire.Cat(Wire.Vi(1, 11), Wire.Vi(2, 10)))).Skip(1).ToArray();
            Require(useSilent.Select(f => f.Mid).SequenceEqual([12, 10]),
                $"mid=28 credit exchange (isPush=0) frames mismatch: [{string.Join(",", useSilent.Select(f => f.Mid))}]");
            Require(ParseOp(useSilent[^1].Body) == (28, 0), "mid=28 silent credit exchange must end with OpResult(28, 0)");
            var snap4 = runtime.State.Snapshot();
            Require(ItemCount(snap4, 11) == 20, $"expected 20 credit left, got {ItemCount(snap4, 11)}");
            Require(ItemCount(snap4, 2) == diamondBefore + 160, $"expected +160 diamond total, got {ItemCount(snap4, 2) - diamondBefore}");

            // 6. mid=28 信用点不足 -> OP_ITEM_NOT_ENOUGH 且状态不改动
            var useLow = Run(runtime, (28, Wire.Cat(Wire.Vi(1, 11), Wire.Vi(2, 21), Wire.Vi(4, 1)))).Skip(1).ToArray();
            Require(useLow.Length == 1 && ParseOp(useLow[0].Body) == (28, Consts.OP_ITEM_NOT_ENOUGH),
                "mid=28 insufficient credit must return OP_ITEM_NOT_ENOUGH");
            Require(ItemCount(runtime.State.Snapshot(), 11) == 20 && ItemCount(runtime.State.Snapshot(), 2) == diamondBefore + 160,
                "failed mid=28 credit exchange must leave balances untouched");

            // 7. 重载持久化 + 军用单兵口粮(8) 仍走体力恢复链 + ShopConfig.Empty() 兜底 11->2
            var reloaded = CreateRuntime(dir, clock);
            var snapReloaded = reloaded.State.Snapshot();
            Require(ItemCount(snapReloaded, 11) == 20 && ItemCount(snapReloaded, 2) == diamondBefore + 160,
                "mid=28 credit exchange balances must persist across ServerRuntime reload");

            reloaded.State.Mutate(d => d.Map("items")["8"] = new List<object?> { 2L, Consts.DEFAULT_ITEM_EXPIRY }, true);
            var staminaBefore = ItemCount(reloaded.State.Snapshot(), 4);
            var useStamina = Run(reloaded, (28, Wire.Cat(Wire.Vi(1, 8), Wire.Vi(2, 1), Wire.Vi(4, 1)))).Skip(1).ToArray();
            Require(ParseOp(useStamina[^1].Body) == (28, 0), "stamina item 8 via mid=28 must succeed");
            Require(Messages.Number(Messages.ParsePairs(useStamina.First(f => f.Mid == 23).Body), 1) == Consts.SRC_SIGN,
                "item 8 must stay on stamina path (ItemSource=24)");
            Require(ItemCount(reloaded.State.Snapshot(), 4) == staminaBefore + 100, "item 8 must restore +100 stamina");

            var fallbackSvc = new CultivationService(CultivationConfig.Load(serverDir), clock, ShopConfig.Empty(dir));
            var fallbackReply = fallbackSvc.UseItem(reloaded.State, new Messages.UseItemRequest(11, 5, 0, true), saveEnabled: true);
            Require(fallbackReply.OpResult == 0 && ItemCount(reloaded.State.Snapshot(), 11) == 15 &&
                    ItemCount(reloaded.State.Snapshot(), 2) == diamondBefore + 165,
                "fallback ShopConfig.Empty must still allow credit(11)->diamond(2) 1:1 via mid=28");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // SH6: 月卡购买（9010101）、每日领取（mid=130）、180 天上限与跨日邮件补发（3000008）
    // =====================================================================
    private static void MonthlyPassFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            // 未买月卡时领奖 -> 510062
            var earlyClaim = Run(runtime, (130, Wire.Vi(1, 101))).Skip(1).ToArray();
            Require(ParseOp(earlyClaim[^1].Body) == (130, BillingService.OP_MONTHLY_PASS_NOT_QUALIFIED),
                "unowned monthly pass claim must return 510062");

            // 客户端点击购买月卡发送 mid=174 (PHXH_CurrencyShop_9010101, count=1, shop=90100)
            // -> 直得 300 信用点(11)，有效期 +30 天，且 mid=15 在 mid=23 之前下发，以 OpResult(43, 0) 结束
            var buyMp = Run(runtime, (174, Wire.Cat(
                Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_9010101")),
                Wire.Vi(2, 1),
                Wire.Vi(3, 90100)))).Skip(1).ToArray();
            Require(ParseOp(buyMp[^1].Body) == (43, 0), "buy monthly pass via mid=174 must conclude with OpResult(43, 0)");
            var idx15 = Array.FindIndex(buyMp, f => f.Mid == 15);
            var idx23 = Array.FindIndex(buyMp, f => f.Mid == 23);
            Require(idx15 >= 0 && idx23 > idx15, "mid=15 (ActorLogic) must precede mid=23 (ItemList) for MonthlyPass auto-claim");
            var snap1 = runtime.State.Snapshot();
            Require(ItemCount(snap1, 11) == 300, "monthly pass direct reward 300 credit");
            Require(snap1.Map("logic").Int("21") == 101, "logic[21]=101");
            Require(snap1.Map("logic").Int("22") == clock.UnixSeconds + 30L * 86400L, "logic[22]=now+30d");
            Require(snap1.Map("logic").Int("23") == 0, "logic[23]=0 (can claim today)");

            // 领取今日月卡奖励（80 钻 + 60 体力）
            var dBefore = ItemCount(snap1, 2);
            var sBefore = ItemCount(snap1, 4);
            var claim1 = Run(runtime, (130, Wire.Vi(1, 101))).Skip(1).ToArray();
            Require(ParseOp(claim1[^1].Body) == (130, 0), "monthly pass daily claim must succeed");
            var snap2 = runtime.State.Snapshot();
            Require(ItemCount(snap2, 2) == dBefore + 80 && ItemCount(snap2, 4) == sBefore + 60, "daily rewards 80 diamond + 60 stamina");
            Require(snap2.Map("logic").Int("23") == 1, "logic[23]=1 after claim");

            // 同日重复领取 -> 510064
            var dupClaim = Run(runtime, (130, Wire.Vi(1, 101))).Skip(1).ToArray();
            Require(ParseOp(dupClaim[^1].Body) == (130, BillingService.OP_MONTHLY_PASS_AWARD_CLAIMED), "same-day claim must return 510064");

            // 跨到第 2 天（重置 logic[23]=0，但不主动领），再跨到第 3 天 -> 触发昨日未领邮件补发 3000008
            clock.UtcNow = DateTimeOffset.Parse("2026-11-22T12:00:00+08:00");
            Run(runtime, (143, []));
            Require(runtime.State.Snapshot().Map("logic").Int("23") == 0, "day 2 resets logic[23]=0");

            var mailsBefore = runtime.Mail.Load().Count;
            clock.UtcNow = DateTimeOffset.Parse("2026-11-23T12:00:00+08:00");
            Run(runtime, (143, []));
            var mailsAfter = runtime.Mail.Load().Cast<OrderedMap>().ToList();
            Require(mailsAfter.Count == mailsBefore + 1, "unclaimed day 2 monthly pass reward must be mailed on day 3");
            Require(mailsAfter[^1].Int("mailId") == 3000008, $"expected mailId=3000008, got {mailsAfter[^1].Int("mailId")}");

            // 再连续买 5 张月卡（累计 >150d 但 <=180d 均可），第 7 张（超出 180 天上限）应被 510065 拦截
            for (var i = 0; i < 5; i++)
            {
                var okBuy = Run(runtime, (67, Wire.Vi(1, 9010101))).Skip(1).ToArray();
                Require(ParseOp(okBuy[^1].Body) == (67, 0), $"stack monthly pass #{i + 2} must succeed");
            }
            var overBuy = Run(runtime, (67, Wire.Vi(1, 9010101))).Skip(1).ToArray();
            Require(ParseOp(overBuy[^1].Body) == (67, BillingService.OP_MONTHLY_PASS_PURCHASE_MAX_TIME_ERROR),
                "exceeding 180d monthly pass cap must return 510065");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // SH7: 高级账号购买（9060101..6）、360 天上限、90602 免费商品与红点计算
    // =====================================================================
    private static void PremiumAccountFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            // 购买 180 天高级账号（9060106 -> 1230007，模拟客户端点击发送 mid=174）
            var buy1 = Run(runtime, (174, Wire.Cat(Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_9060106")), Wire.Vi(2, 1), Wire.Vi(3, 90601)))).Skip(1).ToArray();
            Require(ParseOp(buy1[^1].Body) == (43, 0), "buy 180d premium account via mid=174 must conclude with OpResult(43, 0)");
            var snap1 = runtime.State.Snapshot();
            Require(snap1.Map("logic").Int("27") == clock.UnixSeconds + 180L * 86400L, "logic[27]=now+180d");
            Require(snap1.Map("logic").Int("28") == 1, "logic[28]=1");

            // 此时 90602 有 5 件免费每日商品未领，红点应包含 90602
            var redDots = ShopService.ComputeRedDotShops(snap1, runtime.ShopConfig, clock.UnixSeconds);
            Require(redDots.SequenceEqual([90602L]), $"expected red dot on 90602, got [{string.Join(",", redDots)}]");

            // 依次领取 90602 的 5 件免费商品（9060201..9060205）
            for (var gid = 9060201L; gid <= 9060205L; gid++)
            {
                var freeBuy = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90602), Wire.Vi(3, 1), Wire.Vi(4, (ulong)gid)))).Skip(1).ToArray();
                Require(ParseOp(freeBuy[^1].Body) == (43, 0), $"claim free premium item {gid} must succeed");
            }
            var redDotsAfter = ShopService.ComputeRedDotShops(runtime.State.Snapshot(), runtime.ShopConfig, clock.UnixSeconds);
            Require(redDotsAfter.Length == 0, "red dot on 90602 must clear after all free daily items are claimed");

            // 再买 180 天达 360 天上限
            var buy2 = Run(runtime, (67, Wire.Vi(1, 9060106))).Skip(1).ToArray();
            Require(ParseOp(buy2[^1].Body) == (67, 0), "second 180d premium purchase must succeed (total 360d)");

            // 再买 1 天（9060101）超出 360 天上限 -> 560000
            var overBuy = Run(runtime, (67, Wire.Vi(1, 9060101))).Skip(1).ToArray();
            Require(ParseOp(overBuy[^1].Body) == (67, BillingService.OP_PREMIUM_PURCHASE_MAX_TIME_ERROR),
                "exceeding 360d premium cap must return 560000");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // SH8: 首充三连礼包（9030001..3）、角色 100006 解锁与重复转证书、豪华战令与固定宝箱开启
    // =====================================================================
    private static void FirstRechargeBattlePassChestFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            // 1. 未买 9030001 时买 9030002 -> 31014 拦截
            var premature = Run(runtime, (67, Wire.Vi(1, 9030002))).Skip(1).ToArray();
            Require(ParseOp(premature[^1].Body) == (67, ShopService.OP_SHOP_CHECK_NOT_UNLOCK),
                "buying 9030002 before 9030001 must return 31014");

            // 2. 客户端点击购买首充 9030001 (mid=174)（40001 -> 100 钻 + 角色 100006）
            var fr1 = Run(runtime, (174, Wire.Cat(
                Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_9030001")),
                Wire.Vi(2, 1),
                Wire.Vi(3, 90300),
                Wire.Vi(4, 9030001)))).Skip(1).ToArray();
            Require(ParseOp(fr1[^1].Body) == (43, 0), "buy 9030001 via mid=174 must conclude with OpResult(43, 0)");
            Require(fr1.Any(f => f.Mid == 13) && fr1.Any(f => f.Mid == 147) && fr1.Any(f => f.Mid == 42), "9030001 must unlock char 100006 (mid=13), emit mid=147 and mid=42");
            Require(runtime.State.Snapshot().Map("chars").ContainsKey("100006"), "char 100006 must be in chars");

            // 3. 买 9030002 与 9030003 完成首充链
            var fr2 = Run(runtime, (67, Wire.Vi(1, 9030002))).Skip(1).ToArray();
            Require(ParseOp(fr2[^1].Body) == (67, 0), "buy 9030002 must succeed after 9030001");
            var fr3 = Run(runtime, (67, Wire.Vi(1, 9030003))).Skip(1).ToArray();
            Require(ParseOp(fr3[^1].Body) == (67, 0), "buy 9030003 must succeed after 9030002");

            // 4. 先买进阶战令 8100101 (ItemSource=65)，拦截重复购买，再买差价升级包 8100103 (ItemSource=66) 升为豪华战令 -> logic[16]=2 且战令等级 +10 (1 -> 11)
            var diamondBeforeBp = ItemCount(runtime.State.Snapshot(), 2);
            var ticketBeforeBp = ItemCount(runtime.State.Snapshot(), 1110001);
            var bpAdv = Run(runtime, (174, Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_8100101")))).Skip(1).ToArray();
            Require(ParseOp(bpAdv[^1].Body) == (43, 0), "buy advanced battlepass 8100101 via mid=174 must succeed");
            Require(Messages.Number(Messages.ParsePairs(bpAdv.First(f => f.Mid == 23).Body), 1) == ShopService.SRC_BUY_BATTLE_PASS, "8100101 must use ItemSource=65");
            var snapAdv = runtime.State.Snapshot();
            Require(snapAdv.Map("logic").Int("15") == BattlePassService.CurrentSeason, "logic[15]=40004");
            Require(snapAdv.Map("logic").Int("16") == 1, "logic[16]=1 (Advanced BattlePass)");
            Require(ItemCount(snapAdv, 2) == diamondBeforeBp + 680, $"8100101 must grant +680 diamonds, got {ItemCount(snapAdv, 2) - diamondBeforeBp}");

            var bpAdvDup = Run(runtime, (174, Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_8100101")))).Skip(1).ToArray();
            Require(ParseOp(bpAdvDup[^1].Body) == (174, BillingService.OP_PURCHASE_MAX_COUNT_LIMIT),
                "duplicate buy of 8100101 must be rejected with OP_PURCHASE_MAX_COUNT_LIMIT");

            var bpBuy = Run(runtime, (174, Wire.Ld(1, Utf8.Encode("PHXH_CurrencyShop_8100103")))).Skip(1).ToArray();
            Require(ParseOp(bpBuy[^1].Body) == (43, 0), "upgrade battlepass 8100103 via mid=174 must succeed");
            Require(Messages.Number(Messages.ParsePairs(bpBuy.First(f => f.Mid == 23).Body), 1) == ShopService.SRC_BUY_UPGRADE_BATTLE_PASS, "8100103 must use ItemSource=66");
            var snapBp = runtime.State.Snapshot();
            Require(snapBp.Map("logic").Int("16") == 2, "logic[16]=2 (Deluxe BattlePass)");
            Require(snapBp.Map("logic").Int("17") == 11, $"expected battlepass level 11, got {snapBp.Map("logic").Int("17")}");
            Require(ItemCount(snapBp, 2) == diamondBeforeBp + 880, $"8100103 must grant +200 extra diamonds (+880 total), got {ItemCount(snapBp, 2) - diamondBeforeBp}");
            Require(ItemCount(snapBp, 1110001) == ticketBeforeBp + 5, $"8100103 must grant +5 tickets, got {ItemCount(snapBp, 1110001) - ticketBeforeBp}");

            // 5. 购买军籍牌商店的固定材料组合包 9020206（1220104 x1，ShowInStorage=true 进背包），再用 mid=28 打开
            var buyChest = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90202), Wire.Vi(3, 1), Wire.Vi(4, 9020206)))).Skip(1).ToArray();
            Require(ParseOp(buyChest[^1].Body) == (43, 0), "buy chest 9020206 must succeed");
            var buyChestMid23 = Messages.ParsePairs(buyChest.First(f => f.Mid == 23).Body);
            Require(Messages.Number(buyChestMid23, 1) == ShopService.SRC_SHOP_PURCHASE && Messages.Number(buyChestMid23, 2) == 9020206,
                "storable chest purchase must keep ItemSource=10");
            Require(ItemCount(runtime.State.Snapshot(), 1220104) == 1, "chest 1220104 must enter storage");

            var openChest = Run(runtime, (28, Wire.Cat(Wire.Vi(1, 1220104), Wire.Vi(2, 1), Wire.Vi(4, 1)))).Skip(1).ToArray();
            Require(ParseOp(openChest[^1].Body) == (28, 0), "open chest 1220104 via mid=28 must succeed");
            Require(openChest.Any(f => f.Mid == 23), "opening chest with isPushItemList=1 must emit mid=23");
            var openChestMid23 = Messages.ParsePairs(openChest.First(f => f.Mid == 23).Body);
            Require(Messages.Number(openChestMid23, 1) == ShopService.SRC_USE_ITEM_CHEST && Messages.Number(openChestMid23, 2) == 1220104,
                "opening storable chest via mid=28 must emit ItemSource=14");
            var snapOpen = runtime.State.Snapshot();
            Require(ItemCount(snapOpen, 1220104) == 0, "chest 1220104 consumed");
            for (var mat = 104001L; mat <= 104005L; mat++)
                Require(ItemCount(snapOpen, mat) == 2, $"expected 2 of {mat} from 930104, got {ItemCount(snapOpen, mat)}");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // SH9: 跨日/跨周/跨月独立重置与重登 FramePatcher (mid=144/57) 持久化覆写
    // =====================================================================
    private static void PeriodicResetAndLoginPatchFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            // 2026-11-21（周六）
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var runtime = CreateRuntime(dir, clock);

            // 分别买一件日刷(9020103)、一件周刷(9020301)、一件月刷(9020201)、一件永久(9080201)，并充一笔 9050101
            Run(runtime,
                (43, Wire.Cat(Wire.Vi(1, 90201), Wire.Vi(3, 1), Wire.Vi(4, 9020103))),
                (43, Wire.Cat(Wire.Vi(1, 90203), Wire.Vi(3, 1), Wire.Vi(4, 9020301))),
                (43, Wire.Cat(Wire.Vi(1, 90202), Wire.Vi(3, 1), Wire.Vi(4, 9020201))),
                (43, Wire.Cat(Wire.Vi(1, 90802), Wire.Vi(3, 1), Wire.Vi(4, 9080201))),
                (67, Wire.Vi(1, 9050101)));

            var snap0 = runtime.State.Snapshot();
            Require(ShopState.PurchasedCount(snap0, 9020103) == 1, "daily item purchased=1");
            Require(ShopState.PurchasedCount(snap0, 9020301) == 1, "weekly item purchased=1");
            Require(ShopState.PurchasedCount(snap0, 9020201) == 1, "monthly item purchased=1");
            Require(ShopState.PurchasedCount(snap0, 9080201) == 1, "permanent item purchased=1");

            // 1. 跨日到 2026-11-22（周日 06:00）：只清日刷，周刷/月刷/永久保持
            clock.UtcNow = DateTimeOffset.Parse("2026-11-22T06:00:00+08:00");
            Run(runtime, (143, []));
            var snapDay = runtime.State.Snapshot();
            Require(ShopState.PurchasedCount(snapDay, 9020103) == 0, "daily item reset on new day");
            Require(ShopState.PurchasedCount(snapDay, 9020301) == 1, "weekly item kept on Sunday");
            Require(ShopState.PurchasedCount(snapDay, 9020201) == 1, "monthly item kept on Sunday");
            Require(ShopState.PurchasedCount(snapDay, 9080201) == 1, "permanent item kept");

            // 2. 跨周到 2026-11-23（周一 06:00）：清周刷，月刷/永久保持
            clock.UtcNow = DateTimeOffset.Parse("2026-11-23T06:00:00+08:00");
            Run(runtime, (143, []));
            var snapWeek = runtime.State.Snapshot();
            Require(ShopState.PurchasedCount(snapWeek, 9020301) == 0, "weekly item reset on Monday");
            Require(ShopState.PurchasedCount(snapWeek, 9020201) == 1, "monthly item kept in same month");
            Require(ShopState.PurchasedCount(snapWeek, 9080201) == 1, "permanent item kept");

            // 3. 跨月到 2026-12-01（06:00）：清月刷，永久保持；并通过 mid=37 重登验证 FramePatcher 覆写 mid=144 与 mid=57
            clock.UtcNow = DateTimeOffset.Parse("2026-12-01T06:00:00+08:00");
            var loginFrames = Run(runtime, (37, []));
            var snapMonth = runtime.State.Snapshot();
            Require(ShopState.PurchasedCount(snapMonth, 9020201) == 0, "monthly item reset on 1st of month");
            Require(ShopState.PurchasedCount(snapMonth, 9080201) == 1, "permanent item still kept across month");

            var mid57 = loginFrames.First(f => f.Mid == 57).Body;
            Require(mid57.Length > 40, "patched login mid=57 must carry persisted IAP purchase records");
        }
        finally { Cleanup(dir); }
    }

    // =====================================================================
    // SH10: 耀斑活动 20004 (90701/90702/90305)、ActivityDay(20004,7) 解锁与结业证书购买
    // =====================================================================
    private static void FlareShopAndActivityDayFlow()
    {
        var dir = CreateArea(SeededState());
        try
        {
            var clock = new MutableClock(DateTimeOffset.Parse("2026-11-21T12:00:00+08:00"));
            var opts = Options.Parse([
                "--data-dir", dir,
                "--capture-dir", captureDir,
                "--rng-seed", "20261111",
                "--save", "1",
                "--tutorial-reward", "1",
                "--tutorial-team", "0",
                "--sweep-settle", "0",
                "--battle-mids", ""
            ]);
            var runtime = new ServerRuntime(opts, clock, new Log(null, clock, TextWriter.Null));

            // 1. 首次登录 mid=37（tutorialReward=1）自动锚定 20004 开启日并在 mid=147/144 下发 Flare 商店
            var day1Anchor = GameClock.DayWindowUnix(clock.UtcNow).Start;
            var loginFrames = Run(runtime, (37, []));
            var m147 = loginFrames.First(f => f.Mid == 147);
            var flareAct = Wire.Walk(m147.Body)
                .Where(f => f.Number == 2 && f.Type == 2)
                .Select(f => Messages.ParsePairs(f.Bytes))
                .FirstOrDefault(p => Messages.Number(p, 1) == 20004);
            Require(flareAct is not null
                && (long)Messages.Number(flareAct, 2) == day1Anchor
                && (long)Messages.Number(flareAct, 3) == day1Anchor + 30L * 86400
                && Messages.Number(flareAct, 4) == 1,
                "login mid=147 must expose active Flare activity 20004 anchored to Day1 05:00");

            var m144 = loginFrames.First(f => f.Mid == 144);
            var shopListIds = Wire.Unpack(Wire.Walk(m144.Body).First(f => f.Number == 1 && f.Type == 2).Bytes)
                .Select(x => (long)x).ToHashSet();
            var shopDataIds = Wire.Walk(m144.Body)
                .Where(f => f.Number == 2 && f.Type == 2)
                .Select(f => (long)Messages.Number(Messages.ParsePairs(f.Bytes), 1))
                .ToHashSet();
            foreach (var sid in new[] { 90701L, 90702L, 90305L })
                Require(shopListIds.Contains(sid) && shopDataIds.Contains(sid),
                    $"mid=144 must include active Flare shop {sid}");

            // 2. Day 1 购买 9070102 (101407) 与 9070103 (10 通用结业证书)，拦截 ActivityDay(20004,7) 商品 9070109
            var buyCert1 = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90701), Wire.Vi(3, 1), Wire.Vi(4, 9070102)))).Skip(1).ToArray();
            Require(ParseOp(buyCert1[^1].Body) == (43, 0), "9070102 (101407) purchase must succeed");
            var buyUniv = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90701), Wire.Vi(3, 1), Wire.Vi(4, 9070103)))).Skip(1).ToArray();
            Require(ParseOp(buyUniv[^1].Body) == (43, 0), "9070103 (universal cert 10) purchase must succeed");

            var snapDay1 = runtime.State.Snapshot();
            Require(ItemCount(snapDay1, 101407) == 1 && ItemCount(snapDay1, 10) == 1 && ItemCount(snapDay1, 1004) == 0,
                "Flare Day 1 purchases must deduct 20000 of 1004 and grant 101407 + 10");

            runtime.State.Mutate(d => d.Map("items")["1004"] = new List<object?> { 20000L, Consts.DEFAULT_ITEM_EXPIRY }, true);
            var lockedDay1 = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90701), Wire.Vi(3, 1), Wire.Vi(4, 9070109)))).Skip(1).ToArray();
            Require(ParseOp(lockedDay1[^1].Body) == (43, ShopService.OP_SHOP_CHECK_NOT_UNLOCK),
                "9070109 (ActivityDay(20004,7)) must be rejected with 31014 on Day 1");

            // 购买 9070201（日限购 2），随后跨界验证 Day 7 前 1 秒仍锁定、05:00 起解锁且 9070201 重置
            var buyDaily = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90702), Wire.Vi(3, 1), Wire.Vi(4, 9070201)))).Skip(1).ToArray();
            Require(ParseOp(buyDaily[^1].Body) == (43, 0), "9070201 daily Flare item must succeed");
            Require(ShopState.PurchasedCount(runtime.State.Snapshot(), 9070201) == 1, "9070201 count must be 1");

            clock.UtcNow = DateTimeOffset.Parse("2026-11-27T04:59:59+08:00");
            var lockedBeforeDawn = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90701), Wire.Vi(3, 1), Wire.Vi(4, 9070109)))).Skip(1).ToArray();
            Require(ParseOp(lockedBeforeDawn[^1].Body) == (43, ShopService.OP_SHOP_CHECK_NOT_UNLOCK),
                "9070109 must still be locked 1 second before Day 7 05:00 reset");

            clock.UtcNow = DateTimeOffset.Parse("2026-11-27T05:00:00+08:00");
            var buyCert2 = Run(runtime, (43, Wire.Cat(Wire.Vi(1, 90701), Wire.Vi(3, 1), Wire.Vi(4, 9070109)))).Skip(1).ToArray();
            Require(ParseOp(buyCert2[^1].Body) == (43, 0), "9070109 must unlock on Day 7 at 05:00 UTC+8");
            var snapDay7 = runtime.State.Snapshot();
            Require(ItemCount(snapDay7, 101407) == 2
                && ShopState.PurchasedCount(snapDay7, 9070201) == 0
                && ShopState.ActivityStartTime(snapDay7, 20004) == day1Anchor,
                "Day 7 state must have 2x 101407, reset 9070201, and preserved 20004 Day 1 anchor");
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
