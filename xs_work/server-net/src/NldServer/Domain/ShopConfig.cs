using System.Collections.Frozen;
using System.Globalization;
using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 商店、充值、月卡、高级账号、首充与活动商店配置（加载自 <c>shop.json</c>）。
/// <para>
/// 若目标 <c>dataDir</c> 下不存在 <c>shop.json</c>（如部分临时测试目录），会尝试回退到仓库
/// <c>server/shop.json</c>；若仍不存在则返回 <see cref="Empty"/>。
/// </para>
/// </summary>
public sealed class ShopConfig
{
    public sealed record GlobalDef(
        int DailyChangeHour,
        long EnergyId,
        long CandyId,
        long CreditId,
        long DiamondId,
        int EnergyDailyLimit,
        int EnergyRecoverSeconds,
        int MonthlyMaxDays,
        int MonthlyMailDays,
        long MonthlyMailId,
        long MonthlyRewardMailId,
        long MonthlyShopId,
        int PremiumMaxDays,
        int PremiumMailDays,
        long PremiumMailId);

    public sealed record MonthlyPassDef(
        long Id,
        long ProductId,
        IReadOnlyList<(long Id, long Count)> DirectRewards,
        IReadOnlyList<(long Id, long Count)> DailyRewards);

    public sealed record FirstRechargeDef(
        long ActivityId,
        IReadOnlyList<long> PurchaseList,
        long ShopId);

    public sealed record ShopDef(
        long Id,
        int ShopType,
        int RefreshType,
        int HandRefresh,
        long RefreshItemId,
        IReadOnlyList<long> RefreshCosts,
        int HideSoldOut,
        long ActivityId,
        IReadOnlyList<long> PriceIds,
        long MonthlyPassId,
        int PickCount);

    public sealed record ShopGoodsDef(
        long Id,
        long ShopId,
        int PurchaseType,
        long ItemId,
        long ItemCount,
        long PriceId,
        long PriceCount,
        int MaxPurchaseCount,
        long CurrencyShopId,
        int LimitType,
        int BornDays,
        int RefreshType,
        string Unlocks,
        int SellOutHidden);

    public sealed record CurrencyShopDef(
        long Id,
        int ProductType,
        long PriceRmb,
        IReadOnlyList<(long Id, long Count)> Items,
        bool IsFirstDouble,
        IReadOnlyList<(long Id, long Count)> ExtraItems,
        int MaxCount,
        string ProductId);

    public sealed record ItemDef(
        long Id,
        int Type,
        int StorageType,
        long Param1,
        long Param2,
        long Param3,
        bool ShowInStorage);

    public sealed record RewardEntry(
        int RewardType,
        long ItemId,
        long MinCount,
        long MaxCount);

    /// <summary>官方登录抓包中 <c>90201</c>（军需处）的初始 8 件商品顺序。</summary>
    public static readonly IReadOnlyList<long> InitialSupplyRoll =
        [9020103, 9020114, 9020107, 9020110, 9020120, 9020121, 9020111, 9020117];

    public string FilePath { get; }
    public bool IsLoaded { get; }
    public string IapMode { get; }
    public long ServerOpenTime { get; }
    public GlobalDef Global { get; }
    public IReadOnlyList<long> ShopList { get; }
    public IReadOnlyList<long> ShopDataOrder { get; }
    public MonthlyPassDef MonthlyPass { get; }
    public FirstRechargeDef FirstRecharge { get; }
    public FrozenDictionary<long, long[]> ActivityShops { get; }
    public FrozenDictionary<long, ShopDef> Shops { get; }
    public FrozenDictionary<long, ShopGoodsDef> Goods { get; }
    public FrozenDictionary<long, ShopGoodsDef[]> GoodsByShop { get; }
    public FrozenDictionary<long, CurrencyShopDef> CurrencyGoods { get; }
    public FrozenDictionary<string, CurrencyShopDef> CurrencyByProductId { get; }
    public FrozenDictionary<long, ItemDef> Items { get; }
    public FrozenDictionary<long, RewardEntry[]> Rewards { get; }

    private ShopConfig(
        string filePath,
        bool isLoaded,
        string iapMode,
        long serverOpenTime,
        GlobalDef global,
        IReadOnlyList<long> shopList,
        IReadOnlyList<long> shopDataOrder,
        MonthlyPassDef monthlyPass,
        FirstRechargeDef firstRecharge,
        Dictionary<long, long[]> activityShops,
        Dictionary<long, ShopDef> shops,
        Dictionary<long, ShopGoodsDef> goods,
        Dictionary<long, CurrencyShopDef> currencyGoods,
        Dictionary<long, ItemDef> items,
        Dictionary<long, RewardEntry[]> rewards)
    {
        FilePath = filePath;
        IsLoaded = isLoaded;
        IapMode = iapMode;
        ServerOpenTime = serverOpenTime;
        Global = global;
        ShopList = shopList;
        ShopDataOrder = shopDataOrder;
        MonthlyPass = monthlyPass;
        FirstRecharge = firstRecharge;
        ActivityShops = activityShops.ToFrozenDictionary();
        Shops = shops.ToFrozenDictionary();
        Goods = goods.ToFrozenDictionary();
        GoodsByShop = goods.Values
            .GroupBy(g => g.ShopId)
            .ToFrozenDictionary(g => g.Key, g => g.OrderBy(x => x.Id).ToArray());
        CurrencyGoods = currencyGoods.ToFrozenDictionary();
        var byProd = new Dictionary<string, CurrencyShopDef>(StringComparer.OrdinalIgnoreCase);
        foreach (var cg in currencyGoods.Values)
        {
            if (cg.ProductId.Length > 0) byProd[cg.ProductId] = cg;
            byProd[cg.Id.ToString(CultureInfo.InvariantCulture)] = cg;
            byProd[$"PHXH_IOS_CurrencyShop_{cg.Id}"] = cg;
            byProd[$"PHXH_Harmony_CurrencyShop_{cg.Id}"] = cg;
        }
        CurrencyByProductId = byProd.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Items = items.ToFrozenDictionary();
        Rewards = rewards.ToFrozenDictionary();
    }

    public static ShopConfig Empty(string dataDir = ".") => new(
        Path.GetFullPath(Path.Combine(dataDir, "shop.json")),
        isLoaded: false,
        iapMode: "sim",
        serverOpenTime: 1781712300L,
        global: new(5, 4, 7, 11, 2, 5, 240, 180, 2, 3000007, 3000008, 90100, 360, 2, 3000006),
        shopList: [90802, 90201, 90202, 90204, 90302, 90801, 90602, 90203, 90205, 90300, 90301, 90303, 90401,
            90100, 90101, 90102, 90103, 90104, 90105, 90106, 90107, 90108, 90304, 90501, 90601],
        shopDataOrder: [90802, 90201, 90202, 90204, 90302, 90801, 90602, 90203, 90205, 90300, 90301, 90303, 90401],
        monthlyPass: new(101, 9010101, [(11, 300)], [(2, 80), (4, 60)]),
        firstRecharge: new(10008, [9030001, 9030002, 9030003], 90300),
        activityShops: new(),
        shops: new(),
        goods: new(),
        currencyGoods: new(),
        items: new(),
        rewards: new());

    public static ShopConfig Load(string dataDir, bool allowRepoFallback = true)
    {
        var primaryPath = Path.GetFullPath(Path.Combine(dataDir, "shop.json"));
        var path = primaryPath;
        if (!File.Exists(path) && allowRepoFallback && TryFindRepoShopJson(out var fallbackPath))
            path = fallbackPath;
        if (!File.Exists(path)) return Empty(dataDir);

        OrderedMap? root;
        try { root = PyJson.ReadFile(path) as OrderedMap; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException)
        {
            return Empty(dataDir);
        }
        if (root is null) return Empty(dataDir);

        var iapMode = J.Str(root.Get("iapMode", "sim"));
        if (iapMode.Length == 0) iapMode = "sim";
        var serverOpenTime = root.Int("serverOpenTime", 1781712300L);

        var gMap = root.Get("global") as OrderedMap ?? new();
        var global = new GlobalDef(
            DailyChangeHour: (int)gMap.Int("dailyChangeHour", 5),
            EnergyId: gMap.Int("energyId", 4),
            CandyId: gMap.Int("candyId", 7),
            CreditId: gMap.Int("creditId", 11),
            DiamondId: gMap.Int("diamondId", 2),
            EnergyDailyLimit: (int)gMap.Int("energyDailyLimit", 5),
            EnergyRecoverSeconds: (int)gMap.Int("energyRecoverSeconds", 240),
            MonthlyMaxDays: (int)gMap.Int("monthlyMaxDays", 180),
            MonthlyMailDays: (int)gMap.Int("monthlyMailDays", 2),
            MonthlyMailId: gMap.Int("monthlyMailId", 3000007),
            MonthlyRewardMailId: gMap.Int("monthlyRewardMailId", 3000008),
            MonthlyShopId: gMap.Int("monthlyShopId", 90100),
            PremiumMaxDays: (int)gMap.Int("premiumMaxDays", 360),
            PremiumMailDays: (int)gMap.Int("premiumMailDays", 2),
            PremiumMailId: gMap.Int("premiumMailId", 3000006));

        var shopList = ParseLongList(root.Get("shopList"));
        if (shopList.Length == 0)
            shopList = [90802, 90201, 90202, 90204, 90302, 90801, 90602, 90203, 90205, 90300, 90301, 90303, 90401,
                90100, 90101, 90102, 90103, 90104, 90105, 90106, 90107, 90108, 90304, 90501, 90601];

        var shopDataOrder = ParseLongList(root.Get("shopDataOrder"));
        if (shopDataOrder.Length == 0)
            shopDataOrder = [90802, 90201, 90202, 90204, 90302, 90801, 90602, 90203, 90205, 90300, 90301, 90303, 90401];

        var mpMap = root.Get("monthly") as OrderedMap ?? new();
        var monthly = new MonthlyPassDef(
            Id: mpMap.Int("id", 101),
            ProductId: mpMap.Int("product", 9010101),
            DirectRewards: ParsePairs(mpMap.Get("direct"), [(11L, 300L)]),
            DailyRewards: ParsePairs(mpMap.Get("daily"), [(2L, 80L), (4L, 60L)]));

        var frMap = root.Get("firstRecharge") as OrderedMap ?? new();
        var frList = ParseLongList(frMap.Get("list"));
        var firstRecharge = new FirstRechargeDef(
            ActivityId: frMap.Int("id", 10008),
            PurchaseList: frList.Length > 0 ? frList : [9030001, 9030002, 9030003],
            ShopId: frMap.Int("shop", 90300));

        var activityShops = new Dictionary<long, long[]>();
        if (root.Get("activityShops") is OrderedMap actMap)
            foreach (var (k, v) in actMap)
                if (TryKey(k, out var aid)) activityShops[aid] = ParseLongList(v);

        var shops = new Dictionary<long, ShopDef>();
        if (root.Get("shops") is OrderedMap sMap)
            foreach (var (k, v) in sMap)
                if (TryKey(k, out var sid) && v is OrderedMap row)
                    shops[sid] = new(
                        Id: sid,
                        ShopType: (int)row.Int("type"),
                        RefreshType: (int)row.Int("refresh"),
                        HandRefresh: (int)row.Int("hand"),
                        RefreshItemId: row.Int("refreshItem"),
                        RefreshCosts: ParseLongList(row.Get("refreshCosts")),
                        HideSoldOut: (int)row.Int("hideSoldOut"),
                        ActivityId: row.Int("activity"),
                        PriceIds: ParseLongList(row.Get("priceIds")),
                        MonthlyPassId: row.Int("monthlyPass"),
                        PickCount: (int)row.Int("pick"));

        var goods = new Dictionary<long, ShopGoodsDef>();
        if (root.Get("goods") is OrderedMap gdMap)
            foreach (var (k, v) in gdMap)
                if (TryKey(k, out var gid) && v is List<object?> { Count: >= 13 } arr)
                    goods[gid] = new(
                        Id: gid,
                        ShopId: J.Int(arr[0]),
                        PurchaseType: (int)J.Int(arr[1]),
                        ItemId: J.Int(arr[2]),
                        ItemCount: J.Int(arr[3]),
                        PriceId: J.Int(arr[4]),
                        PriceCount: J.Int(arr[5]),
                        MaxPurchaseCount: (int)J.Int(arr[6]),
                        CurrencyShopId: J.Int(arr[7]),
                        LimitType: (int)J.Int(arr[8]),
                        BornDays: (int)J.Int(arr[9]),
                        RefreshType: (int)J.Int(arr[10]),
                        Unlocks: J.Str(arr[11]),
                        SellOutHidden: (int)J.Int(arr[12]));

        var currency = new Dictionary<long, CurrencyShopDef>();
        if (root.Get("currency") is OrderedMap curMap)
            foreach (var (k, v) in curMap)
                if (TryKey(k, out var cid) && v is List<object?> { Count: >= 7 } arr)
                    currency[cid] = new(
                        Id: cid,
                        ProductType: (int)J.Int(arr[0]),
                        PriceRmb: J.Int(arr[1]),
                        Items: ParsePairs(arr[2], []),
                        IsFirstDouble: J.Int(arr[3]) != 0,
                        ExtraItems: ParsePairs(arr[4], []),
                        MaxCount: (int)J.Int(arr[5]),
                        ProductId: J.Str(arr[6]));

        var items = new Dictionary<long, ItemDef>();
        if (root.Get("items") is OrderedMap itMap)
            foreach (var (k, v) in itMap)
                if (TryKey(k, out var iid) && v is List<object?> { Count: >= 5 } arr)
                    items[iid] = new(
                        Id: iid,
                        Type: (int)J.Int(arr[0]),
                        StorageType: (int)J.Int(arr[1]),
                        Param1: J.Int(arr[2]),
                        Param2: J.Int(arr[3]),
                        Param3: J.Int(arr[4]),
                        ShowInStorage: arr.Count < 6 || J.Int(arr[5]) != 0);

        var rewards = new Dictionary<long, RewardEntry[]>();
        if (root.Get("rewards") is OrderedMap rwMap)
            foreach (var (k, v) in rwMap)
                if (TryKey(k, out var rid) && v is List<object?> rows)
                {
                    var list = new List<RewardEntry>(rows.Count);
                    foreach (var r in rows)
                        if (r is List<object?> { Count: >= 4 } entry)
                            list.Add(new((int)J.Int(entry[0]), J.Int(entry[1]), J.Int(entry[2]), J.Int(entry[3])));
                    rewards[rid] = list.ToArray();
                }

        return new(primaryPath, true, iapMode, serverOpenTime, global, shopList, shopDataOrder,
            monthly, firstRecharge, activityShops, shops, goods, currency, items, rewards);
    }

    public ShopDef? GetShop(long shopId) => Shops.GetValueOrDefault(shopId);
    public ShopGoodsDef? GetGoods(long goodsId) => Goods.GetValueOrDefault(goodsId);
    public IReadOnlyList<ShopGoodsDef> GetShopGoods(long shopId) =>
        GoodsByShop.TryGetValue(shopId, out var list) ? list : [];
    public CurrencyShopDef? GetCurrencyGoods(long id) => CurrencyGoods.GetValueOrDefault(id);
    public CurrencyShopDef? FindCurrencyByProduct(string productId) =>
        productId.Length > 0 && CurrencyByProductId.TryGetValue(productId.Trim(), out var def) ? def : null;
    public ItemDef? GetItem(long itemId) => Items.GetValueOrDefault(itemId);
    public IReadOnlyList<RewardEntry> GetRewards(long rewardId) =>
        Rewards.TryGetValue(rewardId, out var list) ? list : [];

    /// <summary>官方登录抓包中每个商店在 <c>mid=144</c> 里的默认 <c>start_time</c>。</summary>
    public long DefaultShopStartTime(long shopId) => shopId switch
    {
        90802 => 1793867186L,
        90801 => 1793867177L,
        90205 => 1793867209L,
        90300 => 1783137600L,
        _ => ServerOpenTime
    };

    private static bool TryFindRepoShopJson(out string path)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "server", "shop.json");
            if (File.Exists(candidate)) { path = candidate; return true; }
            var slnCandidate = Path.Combine(dir.FullName, "..", "server", "shop.json");
            if (File.Exists(slnCandidate)) { path = Path.GetFullPath(slnCandidate); return true; }
            dir = dir.Parent;
        }
        path = "";
        return false;
    }

    private static bool TryKey(string text, out long id) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out id);

    private static long[] ParseLongList(object? raw) =>
        raw is List<object?> list ? list.Select(J.Int).ToArray() : [];

    private static (long Id, long Count)[] ParsePairs(object? raw, (long Id, long Count)[] fallback)
    {
        if (raw is not List<object?> list) return fallback;
        var result = new List<(long, long)>(list.Count);
        foreach (var item in list)
            if (item is List<object?> { Count: >= 2 } pair)
                result.Add((J.Int(pair[0]), J.Int(pair[1])));
        return result.ToArray();
    }
}
