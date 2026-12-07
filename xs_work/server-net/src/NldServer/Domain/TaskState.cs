using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 任务系统的惰性存档字段访问。
/// <para>
/// <see cref="PlayerState.Defaults"/> 被 <c>GoldenTests</c> 逐字节比对，因此任务状态
/// **不能**出现在默认存档里：所有新键只在第一次真正需要写入时才插入 <c>OrderedMap</c>。
/// 只读访问在键缺失时返回空集合/0，不会创建键。
/// </para>
/// </summary>
public static class TaskState
{
    internal const string KEY_DAY = "taskDay";           // 上次结算过的游戏日 yyyyMMdd
    internal const string KEY_WEEK = "taskWeek";         // 上次结算过的游戏周（周一）yyyyMMdd
    internal const string KEY_LOGIN_DAY = "taskLoginDay"; // 最近一次计入 EV_LOGIN 的游戏日 yyyyMMdd
    internal const string KEY_STATUS = "taskStatus";     // { taskId: 0/1/2/3 }
    internal const string KEY_COUNTS = "taskCounts";     // { countId: n }
    internal const string KEY_ACTIVITY = "taskActivity"; // { activityId: 1 } 已领活跃宝箱
    internal const string KEY_MEDAL_POS = "medalPos";    // { itemId: 1..20 }
    internal const string KEY_SEVENDAY = "sevenDayRewardIdx"; // 七日挑战已领档位序号
    internal const string KEY_BP_WEEK = "bpWeekExp";     // 本周已获战令经验（也可由 logic[14] 承接）

    /// <summary>任务状态：0=未激活 1=进行中 2=已领取 3=已完成可领（与客户端 <c>m_TaskStatus</c> 同义）。</summary>
    public const long TS_LOCKED = 0, TS_ACTIVE = 1, TS_CLAIMED = 2, TS_DONE = 3;

    public static OrderedMap StatusMap(OrderedMap data, bool create) =>
        Map(data, KEY_STATUS, create);

    public static OrderedMap CountsMap(OrderedMap data, bool create) =>
        Map(data, KEY_COUNTS, create);

    public static OrderedMap ActivityMap(OrderedMap data, bool create) =>
        Map(data, KEY_ACTIVITY, create);

    public static OrderedMap MedalPosMap(OrderedMap data, bool create) =>
        Map(data, KEY_MEDAL_POS, create);

    private static OrderedMap Map(OrderedMap data, string key, bool create)
    {
        if (data.Get(key) is OrderedMap existing) return existing;
        if (!create) return [];
        var map = new OrderedMap();
        data[key] = map;
        return map;
    }

    /// <summary>只读：某任务当前状态，缺省视为未激活。</summary>
    public static long Status(OrderedMap data, long taskId) =>
        data.Get(KEY_STATUS) is OrderedMap m ? m.Int(PlayerState.Key(taskId)) : 0;

    /// <summary>只读：某计数当前值。</summary>
    public static long Count(OrderedMap data, long countId) =>
        data.Get(KEY_COUNTS) is OrderedMap m ? m.Int(PlayerState.Key(countId)) : 0;

    /// <summary>只读：某活跃宝箱是否已领。</summary>
    public static bool ActivityClaimed(OrderedMap data, long activityId) =>
        data.Get(KEY_ACTIVITY) is OrderedMap m && J.Truth(m.Get(PlayerState.Key(activityId)));

    /// <summary>只读：游戏日键，缺失返回 0。</summary>
    public static int Day(OrderedMap data) => (int)data.Int(KEY_DAY);

    /// <summary>只读：游戏周键，缺失返回 0。</summary>
    public static int Week(OrderedMap data) => (int)data.Int(KEY_WEEK);

    /// <summary>只读：最近一次计入每日/每周登录计数的游戏日键，缺失返回 0。</summary>
    public static int LoginDay(OrderedMap data) => (int)data.Int(KEY_LOGIN_DAY);

    /// <summary>只读：七日挑战已领档位序号。</summary>
    public static int SevenDayIndex(OrderedMap data) => (int)data.Int(KEY_SEVENDAY);

    /// <summary>只读：勋章槽位；0 表示未装备。</summary>
    public static long MedalPos(OrderedMap data, long itemId) =>
        data.Get(KEY_MEDAL_POS) is OrderedMap m ? m.Int(PlayerState.Key(itemId)) : 0;

    /// <summary>取当前装备在某槽位的勋章道具 id；空槽返回 0。</summary>
    public static long MedalAt(OrderedMap data, long pos)
    {
        if (pos <= 0 || data.Get(KEY_MEDAL_POS) is not OrderedMap m) return 0;
        foreach (var (key, value) in m)
            if (J.Int(value) == pos && long.TryParse(key, out var itemId)) return itemId;
        return 0;
    }
}
