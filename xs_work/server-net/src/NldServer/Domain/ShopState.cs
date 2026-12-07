using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 商店与充值系统在 <c>savestate.json</c> 里的懒加载状态视图。
/// <para>
/// 与 <see cref="TaskState"/> 同理：所有商店键收纳在顶层 <c>"shop"</c> 字典下，
/// 且不在 <see cref="PlayerState.Defaults"/> 中预建，只读查询绝不向 <c>data</c> 插入新键，
/// 确保 <c>G1/G2/G3</c> 的逐字节比对完全不受影响。
/// </para>
/// </summary>
public static class ShopState
{
    public const string KEY_SHOP = "shop";
    public const string KEY_DAY = "day";
    public const string KEY_WEEK = "week";
    public const string KEY_MONTH = "month";
    public const string KEY_PURCHASED = "purchased";
    public const string KEY_ROLLED = "rolled";
    public const string KEY_HAND_REFRESH = "handRefresh";
    public const string KEY_IAP_COUNTS = "iapCounts";
    public const string KEY_UUID = "uuid";
    public const string KEY_PENDING_PRODUCT = "pendingProduct";
    public const string KEY_PENDING_GOODS = "pendingGoods";
    public const string KEY_PENDING_SHOP = "pendingShop";
    public const string KEY_PREMIUM_MAIL_SENT = "premiumMailSent";
    public const string KEY_ACTIVITY_STARTS = "activityStarts";

    /// <summary>官方登录抓包中 <c>mid=57 G_Clt_ActorPurchase</c> 的默认 UUID。</summary>
    public const string DefaultPurchaseUuid = "6fbfc703-7fcf-42f2-bd1c-a4a4f1544aa5";

    /// <summary>该存档是否已启用商店持久化状态。</summary>
    public static bool IsActive(OrderedMap data) => data.Get(KEY_SHOP) is OrderedMap;

    /// <summary>获取顶层 <c>"shop"</c> 字典；<paramref name="create"/> 为 false 时不写存档。</summary>
    public static OrderedMap Root(OrderedMap data, bool create = false)
    {
        if (data.Get(KEY_SHOP) is OrderedMap existing) return existing;
        if (!create) return new OrderedMap();
        var created = new OrderedMap();
        data[KEY_SHOP] = created;
        return created;
    }

    public static int Day(OrderedMap data) => (int)Root(data).Int(KEY_DAY);
    public static int Week(OrderedMap data) => (int)Root(data).Int(KEY_WEEK);
    public static int Month(OrderedMap data) => (int)Root(data).Int(KEY_MONTH);

    public static void SetPeriods(OrderedMap data, int day, int week, int month)
    {
        var root = Root(data, create: true);
        root[KEY_DAY] = (long)day;
        root[KEY_WEEK] = (long)week;
        root[KEY_MONTH] = (long)month;
    }

    public static OrderedMap PurchasedMap(OrderedMap data, bool create = false) =>
        SubMap(data, KEY_PURCHASED, create);

    public static OrderedMap RolledMap(OrderedMap data, bool create = false) =>
        SubMap(data, KEY_ROLLED, create);

    public static OrderedMap HandRefreshMap(OrderedMap data, bool create = false) =>
        SubMap(data, KEY_HAND_REFRESH, create);

    public static OrderedMap IapCountsMap(OrderedMap data, bool create = false) =>
        SubMap(data, KEY_IAP_COUNTS, create);

    public static OrderedMap ActivityStartsMap(OrderedMap data, bool create = false) =>
        SubMap(data, KEY_ACTIVITY_STARTS, create);

    public static long ActivityStartTime(OrderedMap data, long activityId) =>
        ActivityStartsMap(data, create: false).Int(PlayerState.Key(activityId));

    public static void SetActivityStartTime(OrderedMap data, long activityId, long startTime)
    {
        if (activityId <= 0 || startTime <= 0) return;
        ActivityStartsMap(data, create: true)[PlayerState.Key(activityId)] = startTime;
    }

    public static long PurchasedCount(OrderedMap data, long goodsId) =>
        PurchasedMap(data, create: false).Int(PlayerState.Key(goodsId));

    public static void AddPurchasedCount(OrderedMap data, long goodsId, long delta)
    {
        if (delta <= 0) return;
        var map = PurchasedMap(data, create: true);
        var key = PlayerState.Key(goodsId);
        map[key] = map.Int(key) + delta;
    }

    public static void ResetPurchasedCount(OrderedMap data, long goodsId)
    {
        if (data.Get(KEY_SHOP) is not OrderedMap root) return;
        if (root.Get(KEY_PURCHASED) is OrderedMap map)
            map.Remove(PlayerState.Key(goodsId));
    }

    public static long HandRefreshCount(OrderedMap data, long shopId) =>
        HandRefreshMap(data, create: false).Int(PlayerState.Key(shopId));

    public static void SetHandRefreshCount(OrderedMap data, long shopId, long count)
    {
        var map = HandRefreshMap(data, create: true);
        var key = PlayerState.Key(shopId);
        if (count <= 0) map.Remove(key);
        else map[key] = count;
    }

    public static void ClearAllHandRefresh(OrderedMap data)
    {
        if (data.Get(KEY_SHOP) is OrderedMap root && root.Get(KEY_HAND_REFRESH) is OrderedMap map)
            map.Clear();
    }

    public static long[]? GetRolledGoods(OrderedMap data, long shopId)
    {
        var map = RolledMap(data, create: false);
        return map.Get(PlayerState.Key(shopId)) is List<object?> { Count: > 0 } list
            ? list.Select(J.Int).ToArray()
            : null;
    }

    public static void SetRolledGoods(OrderedMap data, long shopId, IEnumerable<long> goodsIds)
    {
        var map = RolledMap(data, create: true);
        map[PlayerState.Key(shopId)] = goodsIds.Select(id => (object?)id).ToList();
    }

    public static long IapPurchaseCount(OrderedMap data, long currencyShopId) =>
        IapCountsMap(data, create: false).Int(PlayerState.Key(currencyShopId));

    public static long IncrementIapPurchaseCount(OrderedMap data, long currencyShopId, long delta = 1)
    {
        var map = IapCountsMap(data, create: true);
        var key = PlayerState.Key(currencyShopId);
        var next = map.Int(key) + delta;
        map[key] = next;
        return next;
    }

    public static IReadOnlyList<(long Id, long Count)> AllIapPurchases(OrderedMap data)
    {
        var map = IapCountsMap(data, create: false);
        return map.Select(kv => (Id: long.Parse(kv.Key), Count: J.Int(kv.Value)))
            .Where(x => x.Count > 0)
            .OrderBy(x => x.Id)
            .ToArray();
    }

    public static string PurchaseUuid(OrderedMap data)
    {
        var uuid = J.Str(Root(data, create: false).Get(KEY_UUID, DefaultPurchaseUuid));
        return uuid.Length > 0 ? uuid : DefaultPurchaseUuid;
    }

    public static void SetPendingPrePurchase(OrderedMap data, string productId, long shopId, long goodsId)
    {
        var root = Root(data, create: true);
        root[KEY_PENDING_PRODUCT] = productId;
        root[KEY_PENDING_SHOP] = shopId;
        root[KEY_PENDING_GOODS] = goodsId;
    }

    public static (string ProductId, long ShopId, long GoodsId) ConsumePendingPrePurchase(OrderedMap data)
    {
        if (data.Get(KEY_SHOP) is not OrderedMap root) return ("", 0, 0);
        var product = J.Str(root.Get(KEY_PENDING_PRODUCT, ""));
        var shopId = root.Int(KEY_PENDING_SHOP);
        var goodsId = root.Int(KEY_PENDING_GOODS);
        root.Remove(KEY_PENDING_PRODUCT);
        root.Remove(KEY_PENDING_SHOP);
        root.Remove(KEY_PENDING_GOODS);
        return (product, shopId, goodsId);
    }

    private static OrderedMap SubMap(OrderedMap data, string key, bool create)
    {
        var root = Root(data, create);
        if (root.Get(key) is OrderedMap existing) return existing;
        if (!create) return new OrderedMap();
        var created = new OrderedMap();
        root[key] = created;
        return created;
    }
}
