using NldServer.Net;

namespace NldServer.Proto;

public static partial class Messages
{
    /// <summary><c>MSG_ShopItem</c>（<c>mid=42/144</c> 的商品条目）。</summary>
    public sealed record ShopItemWire(
        long Id,
        long PurchasedCount = 0,
        long PriceId = 0,
        long PriceCount = 0,
        long MaxPurchaseCount = 0,
        long EndTime = 0,
        long Weight = 0,
        long StartTime = 0);

    /// <summary><c>mid=43 Clt_G_ShopPurchase</c> 请求。</summary>
    public sealed record ShopPurchaseRequest(long ShopId, long Index, long Count, long ItemId);

    /// <summary><c>mid=128 Clt_G_RefreshShop</c> 请求。</summary>
    public sealed record RefreshShopRequest(long ShopId, long Cost);

    /// <summary><c>mid=174 Clt_G_InAppPrePurchase</c> 请求。</summary>
    public sealed record InAppPrePurchaseRequest(
        string ProductId,
        long ProductCount,
        long ShopId,
        long GoodsId,
        long Index,
        long ItemId);

    /// <summary><c>mid=56 Clt_G_InAppPurchase</c> 请求。</summary>
    public sealed record InAppPurchaseRequest(
        long Platform,
        bool IsSandbox,
        string TransactionId,
        string ProductId);

    /// <summary>构建 <c>MSG_ShopItem</c> 子消息字节。</summary>
    public static byte[] BuildShopItem(ShopItemWire item)
    {
        var parts = new List<byte[]> { Vi(1, item.Id) };
        if (item.PurchasedCount != 0) parts.Add(Vi(2, item.PurchasedCount));
        if (item.PriceId != 0) parts.Add(Vi(3, item.PriceId));
        if (item.PriceCount != 0) parts.Add(Vi(4, item.PriceCount));
        if (item.MaxPurchaseCount != 0) parts.Add(Vi(5, item.MaxPurchaseCount));
        if (item.EndTime != 0) parts.Add(Vi(6, item.EndTime));
        if (item.Weight != 0) parts.Add(Vi(7, item.Weight));
        if (item.StartTime != 0) parts.Add(Vi(8, item.StartTime));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// <c>G_Clt_ShopDatas</c>（<c>mid=42</c>，以及 <c>mid=144</c> 的 <c>f2</c> 元素）。
    /// </summary>
    public static byte[] BuildMid42(
        long shopId,
        IEnumerable<ShopItemWire> items,
        long startTime,
        long endTime = 0,
        long handRefreshCount = 0,
        long weight = 1)
    {
        var parts = new List<byte[]> { Vi(1, shopId) };
        foreach (var item in items)
            parts.Add(Wire.Ld(2, BuildShopItem(item)));
        if (startTime != 0) parts.Add(Vi(3, startTime));
        if (endTime != 0) parts.Add(Vi(4, endTime));
        if (handRefreshCount != 0) parts.Add(Vi(5, handRefreshCount));
        if (weight != 0) parts.Add(Vi(6, weight));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// <c>G_Clt_GetShopList</c>（<c>mid=144</c>）：<c>f1</c> 为 packed <c>shop_id</c> 列表，
    /// <c>f2</c> 为每个商店的 <c>G_Clt_ShopDatas</c>。
    /// </summary>
    public static byte[] BuildMid144(IReadOnlyList<long> shopIds, IEnumerable<byte[]> shopDatas)
    {
        var parts = new List<byte[]>();
        if (shopIds.Count > 0)
            parts.Add(Wire.Ld(1, Wire.Pack(shopIds.Select(x => (ulong)x))));
        foreach (var data in shopDatas)
            parts.Add(Wire.Ld(2, data));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// <c>G_Clt_ActorPurchase</c>（<c>mid=57</c>）：<c>f1 uuid</c> + <c>f2 MSG_PurchaseData(id,count)</c>。
    /// </summary>
    public static byte[] BuildMid57(string uuid, IEnumerable<(long Id, long Count)> datas)
    {
        var parts = new List<byte[]>();
        if (uuid.Length > 0) parts.Add(Wire.Ld(1, Utf8.Encode(uuid)));
        foreach (var (id, count) in datas)
            parts.Add(Wire.Ld(2, Wire.Cat(Vi(1, id), Vi(2, count))));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// <c>G_Clt_ShopRedDot</c>（<c>mid=150</c>）：<c>f1 repeated uint32 shop_id</c>。
    /// </summary>
    public static byte[] BuildMid150(IReadOnlyList<long> shopIds) =>
        shopIds.Count == 0 ? [] : Wire.Ld(1, Wire.Pack(shopIds.Select(x => (ulong)x)));

    public static long ParseGetShopContent(byte[] body) => (long)Number(ParsePairs(body), 1);

    public static ShopPurchaseRequest ParseShopPurchase(byte[] body)
    {
        var f = ParsePairs(body);
        return new(
            ShopId: (long)Number(f, 1),
            Index: (long)Number(f, 2),
            Count: (long)Number(f, 3, 1),
            ItemId: (long)Number(f, 4));
    }

    public static RefreshShopRequest ParseRefreshShop(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (long)Number(f, 2));
    }

    public static InAppPrePurchaseRequest ParseInAppPrePurchase(byte[] body)
    {
        var productId = "";
        long productCount = 1, shopId = 0, goodsId = 0, index = 0, itemId = 0;
        foreach (var f in Wire.Walk(body))
            switch (f.Number)
            {
                case 1 when f.Type == 2: productId = Utf8.DecodeReplace(f.Bytes); break;
                case 2 when f.Type == 0: productCount = (long)f.NumberValue; break;
                case 3 when f.Type == 0: shopId = (long)f.NumberValue; break;
                case 4 when f.Type == 0: goodsId = (long)f.NumberValue; break;
                case 5 when f.Type == 0: index = (long)f.NumberValue; break;
                case 6 when f.Type == 0: itemId = (long)f.NumberValue; break;
            }
        return new(productId, productCount <= 0 ? 1 : productCount, shopId, goodsId, index, itemId);
    }

    public static InAppPurchaseRequest ParseInAppPurchase(byte[] body)
    {
        long platform = 0;
        var isSandbox = false;
        var transactionId = "";
        var productId = "";
        foreach (var f in Wire.Walk(body))
            switch (f.Number)
            {
                case 1 when f.Type == 0: platform = (long)f.NumberValue; break;
                case 2 when f.Type == 0: isSandbox = f.NumberValue != 0; break;
                case 3 when f.Type == 2: transactionId = Utf8.DecodeReplace(f.Bytes); break;
                case 4 when f.Type == 2: productId = Utf8.DecodeReplace(f.Bytes); break;
            }
        return new(platform, isSandbox, transactionId, productId);
    }

    public static long ParseInAppPurchaseTest(byte[] body) => (long)Number(ParsePairs(body), 1);

    public static long ParseClaimMonthlyPassReward(byte[] body) => (long)Number(ParsePairs(body), 1);
}
