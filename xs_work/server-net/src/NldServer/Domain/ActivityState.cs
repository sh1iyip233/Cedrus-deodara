using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 活动系统在 <c>savestate.json</c> 下的惰性持久化状态视图。
/// <para>
/// 所有状态收纳在顶层 <c>"activities"</c> 键下，且仅在真实写入时创建；
/// 只读查询绝不改动 <see cref="PlayerState.Defaults"/>，保证 <c>G0/G1/G2/G3</c> 逐字节等价。
/// </para>
/// </summary>
public static class ActivityState
{
    public const string KeyRoot = "activities";
    public const string KeyWindows = "windows";
    public const string KeySign = "sign";
    public const string KeyTask = "task";
    public const string KeyRank = "rank";

    public readonly record struct WindowRecord(long StartTime, long EndTime, long Status);
    public readonly record struct SignRecord(long SignDay, long LoginDay, int LastDayKey);

    public static bool IsActive(OrderedMap data) => data.Get(KeyRoot) is OrderedMap;

    private static OrderedMap Root(OrderedMap data, bool create)
    {
        if (data.Get(KeyRoot) is OrderedMap existing) return existing;
        if (!create) return [];
        var created = new OrderedMap();
        data[KeyRoot] = created;
        return created;
    }

    private static OrderedMap SubMap(OrderedMap data, string key, bool create)
    {
        var root = Root(data, create);
        if (root.Get(key) is OrderedMap existing) return existing;
        if (!create) return [];
        var created = new OrderedMap();
        root[key] = created;
        return created;
    }

    // ---- 活动时间窗 -------------------------------------------------------

    public static WindowRecord? GetWindow(OrderedMap data, long activityId)
    {
        var windows = SubMap(data, KeyWindows, create: false);
        if (windows.Get(PlayerState.Key(activityId)) is not List<object?> { Count: >= 3 } arr) return null;
        return new WindowRecord(J.Int(arr[0]), J.Int(arr[1]), J.Int(arr[2]));
    }

    public static IReadOnlyList<(long Id, WindowRecord Window)> AllWindows(OrderedMap data)
    {
        var windows = SubMap(data, KeyWindows, create: false);
        if (windows.Count == 0) return [];
        var list = new List<(long, WindowRecord)>(windows.Count);
        foreach (var (k, v) in windows)
        {
            if (long.TryParse(k, out var id) && v is List<object?> { Count: >= 3 } arr)
                list.Add((id, new WindowRecord(J.Int(arr[0]), J.Int(arr[1]), J.Int(arr[2]))));
        }
        return list;
    }

    public static void SetWindow(OrderedMap data, long activityId, long startTime, long endTime, long status)
    {
        var windows = SubMap(data, KeyWindows, create: true);
        windows[PlayerState.Key(activityId)] = new List<object?> { startTime, endTime, status };
        if (startTime > 0 && ShopState.IsActive(data))
            ShopState.SetActivityStartTime(data, activityId, startTime);
    }

    public static long GetStartTime(OrderedMap data, long activityId)
    {
        if (GetWindow(data, activityId) is { StartTime: > 0 } win)
            return win.StartTime;
        return ShopState.ActivityStartTime(data, activityId);
    }

    // ---- 签到活动进度 -----------------------------------------------------

    public static SignRecord GetSign(OrderedMap data, long activityId)
    {
        var signMap = SubMap(data, KeySign, create: false);
        if (signMap.Get(PlayerState.Key(activityId)) is not OrderedMap rec)
            return new SignRecord(0, 0, 0);
        return new SignRecord(
            rec.Int("signDay"),
            rec.Int("loginDay"),
            (int)rec.Int("lastDayKey"));
    }

    public static void SetSign(OrderedMap data, long activityId, long signDay, long loginDay, int lastDayKey)
    {
        var signMap = SubMap(data, KeySign, create: true);
        signMap[PlayerState.Key(activityId)] = new OrderedMap
        {
            ["signDay"] = signDay,
            ["loginDay"] = loginDay,
            ["lastDayKey"] = (long)lastDayKey,
        };
    }

    // ---- 活动任务里程碑进度 -----------------------------------------------

    public static int GetTaskRewardIndex(OrderedMap data, long activityId)
    {
        var taskMap = SubMap(data, KeyTask, create: false);
        var idx = taskMap.Get(PlayerState.Key(activityId)) is OrderedMap rec ? (int)rec.Int("rewardIndex") : 0;
        if (activityId == TaskProtocol.ACTIVITY_SEVEN_DAY)
            idx = Math.Max(idx, TaskState.SevenDayIndex(data));
        return idx;
    }

    public static void SetTaskRewardIndex(OrderedMap data, long activityId, int rewardIndex)
    {
        var taskMap = SubMap(data, KeyTask, create: true);
        taskMap[PlayerState.Key(activityId)] = new OrderedMap { ["rewardIndex"] = (long)rewardIndex };
        if (activityId == TaskProtocol.ACTIVITY_SEVEN_DAY)
            data[TaskState.KEY_SEVENDAY] = (long)rewardIndex;
    }

    // ---- 活动排行榜积分 ---------------------------------------------------

    public static long GetRankScore(OrderedMap data, long activityId)
    {
        var rankMap = SubMap(data, KeyRank, create: false);
        return rankMap.Int(PlayerState.Key(activityId));
    }

    public static long AddRankScore(OrderedMap data, long activityId, long delta)
    {
        if (activityId <= 0 || delta <= 0) return GetRankScore(data, activityId);
        var rankMap = SubMap(data, KeyRank, create: true);
        var key = PlayerState.Key(activityId);
        var next = checked(rankMap.Int(key) + delta);
        rankMap[key] = next;
        return next;
    }
}
