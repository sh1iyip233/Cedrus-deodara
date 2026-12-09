using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 全局物品增减入口，并在同一次调用里把变动喂给任务计数器。
/// <para>
/// 之所以要单独一层：任务系统的 <c>EV=1 (ItemAdd)</c> / <c>EV=2 (ItemDel)</c>
/// 是按「拿到了什么 / 花掉了什么」计数的，散落在各业务里逐个手写计数一定会漏。
/// 所有发奖/扣费都改走这里，任务计数就不会和真实库存分叉。
/// </para>
/// <para>
/// 本类只操作已持锁的 <see cref="OrderedMap"/>；调用方必须已经在
/// <see cref="StateAccess.Run{T}"/> 之内，否则会与存档写入竞争。
/// </para>
/// </summary>
public static class ItemLedger
{
    /// <summary>
    /// 发放道具并记录 <c>EV=1</c>。<paramref name="track"/> 为 false 时只发不计数，
    /// 用于「任务奖励本身」这类会自激的场合（发每日积分不该再推进每日任务）。
    /// 返回实际发放的 <c>(itemId, count)</c>，供 <c>mid=23</c> 组装。
    /// </summary>
    public static List<(long Id, long Count)> AddItem(OrderedMap data, long itemId, long count,
        long expiry = Consts.DEFAULT_ITEM_EXPIRY, bool track = true, TaskTracker? tracker = null)
    {
        if (count <= 0) return [];
        PlayerState.AddItem(data, itemId, count, expiry);
        if (track) tracker?.OnItemAdded(data, itemId, count);
        return [(itemId, count)];
    }

    /// <summary>批量发放；同一批里相同 itemId 会被合并。</summary>
    public static List<(long Id, long Count)> AddItems(OrderedMap data, IEnumerable<(long Id, long Count)> items,
        long expiry = Consts.DEFAULT_ITEM_EXPIRY, bool track = true, TaskTracker? tracker = null)
    {
        var merged = new List<(long Id, long Count)>();
        var index = new Dictionary<long, int>();
        foreach (var (id, count) in items)
        {
            if (count <= 0) continue;
            if (index.TryGetValue(id, out var slot)) merged[slot] = (id, checked(merged[slot].Item2 + count));
            else { index[id] = merged.Count; merged.Add((id, count)); }
        }
        foreach (var (id, count) in merged)
        {
            PlayerState.AddItem(data, id, count, expiry);
            if (track) tracker?.OnItemAdded(data, id, count);
        }
        return merged;
    }

    /// <summary>扣除道具并记录 <c>EV=2</c>；库存不足返回 false 且不改动任何状态。</summary>
    public static bool ConsumeItem(OrderedMap data, long itemId, long count, bool track = true, TaskTracker? tracker = null)
    {
        if (count < 0) return false;
        if (count == 0) return true;
        if (!PlayerState.TryConsumeItem(data, itemId, count)) return false;
        if (track) tracker?.OnItemRemoved(data, itemId, count);
        return true;
    }

    /// <summary>
    /// 原子地扣除一组消耗：先整体校验够不够，再统一扣，避免扣到一半失败留下残局。
    /// </summary>
    public static bool TryConsumeAll(OrderedMap data, IReadOnlyList<(long Id, long Count)> costs,
        bool track = true, TaskTracker? tracker = null)
    {
        var totals = new Dictionary<long, long>();
        foreach (var (id, count) in costs)
        {
            if (count < 0) return false;
            if (count > 0) totals[id] = checked(totals.GetValueOrDefault(id) + count);
        }
        foreach (var (id, need) in totals)
            if (PlayerState.ItemCount(data, id) < need) return false;
        foreach (var (id, need) in totals)
        {
            PlayerState.TryConsumeItem(data, id, need);
            if (track) tracker?.OnItemRemoved(data, id, need);
        }
        return true;
    }

    /// <summary>当前库存。</summary>
    public static long Count(OrderedMap data, long itemId) => PlayerState.ItemCount(data, itemId);

    /// <summary>装备/卸下勋章：<paramref name="pos"/> 为 0 表示卸下。</summary>
    public static void SetMedalPos(OrderedMap data, long itemId, long pos)
    {
        if (itemId == 0) return;
        if (pos is < 0 or > 20) pos = 0;
        if (pos == 0)
        {
            if (data.Get(TaskState.KEY_MEDAL_POS) is OrderedMap existing) existing.Remove(PlayerState.Key(itemId));
            return;
        }
        var map = TaskState.MedalPosMap(data, create: true);
        // 一个槽位只能放一枚：先清掉原本占用该槽的其他勋章。
        foreach (var key in map.Keys.ToArray())
            if (J.Int(map[key]) == pos && key != PlayerState.Key(itemId)) map.Remove(key);
        map[PlayerState.Key(itemId)] = pos;
    }
}
