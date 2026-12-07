using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 好友 / 黑名单 / 免打扰 / 友情点收支状态的惰性存取与跨天结算。
/// <para>
/// 所有数据惰性存储在玩家存档的 <c>data["friend"]</c> 下；未触发任何好友操作的老存档与
/// oracle G0~G4 测试存档不创建该键，保持零字节偏移。
/// </para>
/// </summary>
public static class FriendState
{
    public const string KeyRoot = "friend";
    public const string KeyFriends = "friends";
    public const string KeySentRequests = "sentRequests";
    public const string KeyInboxRequests = "inboxRequests";
    public const string KeyBlacklist = "blacklist";
    public const string KeyDnd = "dnd";
    public const string KeyGiftDay = "giftDay";
    public const string KeyGiftSent = "giftSent";
    public const string KeyDailyPointGift = "dailyPointGift";
    public const string KeyDailyPointSupport = "dailyPointSupport";
    public const string KeyPointLogs = "pointLogs";

    public static bool IsActive(OrderedMap data) => data.Get(KeyRoot) is OrderedMap;

    public static HashSet<long> CollectReferencedActorIds(OrderedMap data)
    {
        var ids = new HashSet<long>();
        var root = Root(data, false);
        if (root is null) return ids;
        foreach (var map in new[] { FriendsMap(root), SentMap(root), InboxMap(root), BlacklistMap(root) })
        {
            foreach (var k in map.Keys)
                if (long.TryParse(k, out var id) && id > 0) ids.Add(id);
        }
        return ids;
    }

    public static OrderedMap? Root(OrderedMap data, bool create)
    {
        if (data.Get(KeyRoot) is OrderedMap existing)
        {
            if (create) EnsureStructure(existing);
            return existing;
        }
        if (!create) return null;
        var created = new OrderedMap();
        EnsureStructure(created);
        data[KeyRoot] = created;
        return created;
    }

    private static void EnsureStructure(OrderedMap root)
    {
        if (root.Get(KeyFriends) is not OrderedMap) root[KeyFriends] = new OrderedMap();
        if (root.Get(KeySentRequests) is not OrderedMap) root[KeySentRequests] = new OrderedMap();
        if (root.Get(KeyInboxRequests) is not OrderedMap) root[KeyInboxRequests] = new OrderedMap();
        if (root.Get(KeyBlacklist) is not OrderedMap) root[KeyBlacklist] = new OrderedMap();
        if (root.Get(KeyGiftSent) is not List<object?>) root[KeyGiftSent] = new List<object?>();
        if (root.Get(KeyPointLogs) is not List<object?>) root[KeyPointLogs] = new List<object?>();
    }

    public static OrderedMap FriendsMap(OrderedMap root) =>
        root.Get(KeyFriends) is OrderedMap m ? m : CreateAndAssignMap(root, KeyFriends);

    public static OrderedMap SentMap(OrderedMap root) =>
        root.Get(KeySentRequests) is OrderedMap m ? m : CreateAndAssignMap(root, KeySentRequests);

    public static OrderedMap InboxMap(OrderedMap root) =>
        root.Get(KeyInboxRequests) is OrderedMap m ? m : CreateAndAssignMap(root, KeyInboxRequests);

    public static OrderedMap BlacklistMap(OrderedMap root) =>
        root.Get(KeyBlacklist) is OrderedMap m ? m : CreateAndAssignMap(root, KeyBlacklist);

    private static OrderedMap CreateAndAssignMap(OrderedMap root, string key)
    {
        var map = new OrderedMap();
        root[key] = map;
        return map;
    }

    public static bool IsDnd(OrderedMap data) =>
        Root(data, false) is { } r && r.Int(KeyDnd) != 0;

    public static void SetDnd(OrderedMap data, bool enabled)
    {
        var root = Root(data, true)!;
        root[KeyDnd] = enabled ? 1L : 0L;
    }

    public static List<long> GiftSentActorIds(OrderedMap data)
    {
        var root = Root(data, false);
        if (root?.Get(KeyGiftSent) is not List<object?> list) return [];
        return list.Select(J.Int).Where(x => x > 0).Distinct().ToList();
    }

    public static void AddGiftSent(OrderedMap root, long targetActorId)
    {
        if (root.Get(KeyGiftSent) is not List<object?> list)
        {
            list = new List<object?>();
            root[KeyGiftSent] = list;
        }
        if (!list.Any(x => J.Int(x) == targetActorId))
            list.Add(targetActorId);
    }

    public static long DailyPoint(OrderedMap root, int logType) => logType switch
    {
        Consts.FRIEND_POINT_LOG_GIFT => root.Int(KeyDailyPointGift),
        Consts.FRIEND_POINT_LOG_ABYSS => root.Int(KeyDailyPointSupport),
        _ => root.Int(KeyDailyPointGift) + root.Int(KeyDailyPointSupport),
    };

    public static long AddDailyPoint(OrderedMap root, int logType, long delta)
    {
        if (delta <= 0) return DailyPoint(root, logType);
        var key = logType == Consts.FRIEND_POINT_LOG_ABYSS ? KeyDailyPointSupport : KeyDailyPointGift;
        var next = root.Int(key) + delta;
        root[key] = next;
        return next;
    }

    public static void AppendPointLog(OrderedMap root, int logType, string playerName, string source,
        long point, long acquiredAt, long relatedActorId, string relatedPlayerName)
    {
        if (root.Get(KeyPointLogs) is not List<object?> list)
        {
            list = new List<object?>();
            root[KeyPointLogs] = list;
        }
        list.Insert(0, new OrderedMap
        {
            ["type"] = (long)logType,
            ["playerName"] = playerName,
            ["source"] = source,
            ["point"] = point,
            ["time"] = acquiredAt,
            ["relatedActorId"] = relatedActorId,
            ["relatedName"] = relatedPlayerName,
        });
        while (list.Count > Consts.FRIEND_LOG_MAX)
            list.RemoveAt(list.Count - 1);
    }

    public static List<Proto.Messages.FriendPointLogEntry> ReadPointLogs(OrderedMap data, int logType)
    {
        var root = Root(data, false);
        if (root?.Get(KeyPointLogs) is not List<object?> list) return [];
        var result = new List<Proto.Messages.FriendPointLogEntry>();
        foreach (var item in list)
        {
            if (item is not OrderedMap m) continue;
            var t = (int)m.Int("type", Consts.FRIEND_POINT_LOG_GIFT);
            if (logType != Consts.FRIEND_POINT_LOG_NONE && t != logType) continue;
            result.Add(new Proto.Messages.FriendPointLogEntry(
                PlayerName: J.Str(m.Get("playerName", "")),
                Source: J.Str(m.Get("source", "")),
                FriendPoint: m.Int("point"),
                AcquiredAt: m.Int("time"),
                RelatedActorId: m.Int("relatedActorId"),
                RelatedPlayerName: J.Str(m.Get("relatedName", ""))));
        }
        return result;
    }

    /// <summary>
    /// 按 UTC+8 05:00 日切键重置每日好友赠礼记录与每日友情点累计，并清理过期申请与过期流水。
    /// 若玩家尚未初始化好友模块（<see cref="IsActive"/> 为 false），不主动创建节点，返回 false。
    /// </summary>
    public static bool EnsureDaySynced(OrderedMap data, DateTimeOffset utcNow)
    {
        var root = Root(data, false);
        if (root is null) return false;
        EnsureStructure(root);

        var changed = false;
        var todayKey = GameClock.DayKey(utcNow);
        if (root.Int(KeyGiftDay) != todayKey)
        {
            root[KeyGiftDay] = todayKey;
            root[KeyGiftSent] = new List<object?>();
            root[KeyDailyPointGift] = 0L;
            root[KeyDailyPointSupport] = 0L;
            changed = true;
        }

        if (PruneExpired(root, utcNow.ToUnixTimeSeconds()))
            changed = true;

        return changed;
    }

    public static bool PruneExpired(OrderedMap root, long nowSec)
    {
        var changed = false;
        var reqCutoff = nowSec - Consts.FRIEND_REQUEST_EXPIRE_DAYS * 86400L;
        changed |= PruneMapOlderThan(SentMap(root), reqCutoff);
        changed |= PruneMapOlderThan(InboxMap(root), reqCutoff);

        if (root.Get(KeyPointLogs) is List<object?> logs && logs.Count > 0)
        {
            var giftCut = nowSec - Consts.FRIEND_LOG_DAYS * 86400L;
            var supportCut = nowSec - Consts.FRIEND_SUPPORT_LOG_DAYS * 86400L;
            for (var i = logs.Count - 1; i >= 0; i--)
            {
                if (logs[i] is not OrderedMap entry)
                {
                    logs.RemoveAt(i);
                    changed = true;
                    continue;
                }
                var t = entry.Int("time");
                var logType = (int)entry.Int("type", Consts.FRIEND_POINT_LOG_GIFT);
                var cut = logType == Consts.FRIEND_POINT_LOG_ABYSS ? supportCut : giftCut;
                if (t > 0 && t < cut)
                {
                    logs.RemoveAt(i);
                    changed = true;
                }
            }
            while (logs.Count > Consts.FRIEND_LOG_MAX)
            {
                logs.RemoveAt(logs.Count - 1);
                changed = true;
            }
        }
        return changed;
    }

    private static bool PruneMapOlderThan(OrderedMap map, long cutoff)
    {
        if (map.Count == 0 || cutoff <= 0) return false;
        List<string>? toRemove = null;
        foreach (var k in map.Keys)
        {
            var ts = map.Int(k);
            if (ts > 0 && ts < cutoff)
            {
                toRemove ??= new List<string>();
                toRemove.Add(k);
            }
        }
        if (toRemove is null) return false;
        foreach (var k in toRemove) map.Remove(k);
        return true;
    }
}
