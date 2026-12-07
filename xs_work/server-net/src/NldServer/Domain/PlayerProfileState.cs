using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 玩家资料扩展状态（客户端云存储与物品红点已读标记）的惰性读写工具。
/// 所有键均为惰性创建，不触碰 <see cref="PlayerState.Defaults"/>，确保既有 oracle 回放零字节偏移。
/// </summary>
public static class PlayerProfileState
{
    internal const string KEY_CLIENT_STORAGE = "clientStorage";
    internal const string KEY_CHECKED_ITEMS = "checkedItems";

    public static bool HasStorage(OrderedMap data)
        => data.Get(KEY_CLIENT_STORAGE) is OrderedMap map && map.Count > 0;

    public static OrderedMap? StorageMap(OrderedMap data, bool create)
    {
        if (data.Get(KEY_CLIENT_STORAGE) is OrderedMap existing) return existing;
        if (!create) return null;
        var created = new OrderedMap();
        data[KEY_CLIENT_STORAGE] = created;
        return created;
    }

    public static OrderedMap? CheckedItemsMap(OrderedMap data, bool create)
    {
        if (data.Get(KEY_CHECKED_ITEMS) is OrderedMap existing) return existing;
        if (!create) return null;
        var created = new OrderedMap();
        data[KEY_CHECKED_ITEMS] = created;
        return created;
    }

    /// <summary>返回 <c>MSG_ItemInfo.f5 (is_check)</c>：0=未查看，1=已查看。</summary>
    public static long IsItemChecked(OrderedMap data, long itemId)
        => data.Get(KEY_CHECKED_ITEMS) is OrderedMap map && map.Int(PlayerState.Key(itemId)) > 0 ? 1L : 0L;

    public static bool MarkItemChecked(OrderedMap data, long itemId)
    {
        var map = CheckedItemsMap(data, create: true)!;
        var key = PlayerState.Key(itemId);
        if (map.Int(key) == 1L) return false;
        map[key] = 1L;
        return true;
    }

    /// <summary>
    /// 物品数量从 0 重新变为 &gt; 0 时清除已查看标记，使客户端重新提示新物品红点。
    /// 仅当 <c>checkedItems</c> 已存在时触发，不污染未使用该特性的存档。
    /// </summary>
    public static void ClearItemChecked(OrderedMap data, long itemId)
    {
        if (data.Get(KEY_CHECKED_ITEMS) is OrderedMap map)
            map.Remove(PlayerState.Key(itemId));
    }
}
