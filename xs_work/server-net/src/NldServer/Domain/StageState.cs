using System.Globalization;
using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 关卡每日/每周次数与训练关编队的惰性存档访问器。
/// <para>
/// 所有键均为**惰性创建**（不进 <see cref="PlayerState.Defaults"/>），
/// 保证 G2/G3 黄金向量存档在未触发新玩法时逐字节不变。
/// </para>
/// </summary>
public static class StageState
{
    public const string KeyCountDay = "levelCountDay";
    public const string KeyCountWeek = "levelCountWeek";
    public const string KeyLevelDayCounts = "levelDayCounts";
    public const string KeyLevelSweepDayCounts = "levelSweepDayCounts";
    public const string KeyChapterDayCounts = "chapterDayCounts";
    public const string KeyChapterWeeklyCounts = "chapterWeeklyCounts";
    public const string KeyTrainingTeams = "trainingTeams";

    public sealed record ChapterCountSnapshot(long ChapterId, long DayCount, long WeeklyEnergyCount);

    public sealed record TrainingTeamRecord(long TrainingId, long LevelId, (int Type, long UnitId)[] Units, long[] Skills);

    /// <summary>
    /// 检查并执行关卡日/周计数跨期清零（按 UTC+8 05:00 游戏日 / 周一 05:00 游戏周口径）。
    /// 仅在存档已包含相关惰性键时触发，不污染空白/oracle 存档。
    /// </summary>
    public static bool EnsurePeriodSynced(OrderedMap data, DateTimeOffset utcNow)
    {
        var changed = false;
        var today = GameClock.DayKey(utcNow);
        var week = GameClock.WeekKey(utcNow);

        if (data.ContainsKey(KeyCountDay) && data.Int(KeyCountDay) != today)
        {
            data[KeyCountDay] = (long)today;
            if (data.Get(KeyLevelDayCounts) is OrderedMap ld && ld.Count > 0) ld.Clear();
            if (data.Get(KeyLevelSweepDayCounts) is OrderedMap lsd && lsd.Count > 0) lsd.Clear();
            if (data.Get(KeyChapterDayCounts) is OrderedMap cd && cd.Count > 0) cd.Clear();
            changed = true;
        }

        if (data.ContainsKey(KeyCountWeek) && data.Int(KeyCountWeek) != week)
        {
            data[KeyCountWeek] = (long)week;
            if (data.Get(KeyChapterWeeklyCounts) is OrderedMap cw && cw.Count > 0) cw.Clear();
            changed = true;
        }

        return changed;
    }

    public static long LevelDayCount(OrderedMap data, long levelId) =>
        data.Get(KeyLevelDayCounts) is OrderedMap map ? map.Int(PlayerState.Key(levelId)) : 0L;

    public static long LevelSweepDayCount(OrderedMap data, long levelId) =>
        data.Get(KeyLevelSweepDayCounts) is OrderedMap map ? map.Int(PlayerState.Key(levelId)) : 0L;

    public static long ChapterDayCount(OrderedMap data, long chapterId) =>
        data.Get(KeyChapterDayCounts) is OrderedMap map ? map.Int(PlayerState.Key(chapterId)) : 0L;

    public static long ChapterWeeklyCount(OrderedMap data, long chapterId) =>
        data.Get(KeyChapterWeeklyCounts) is OrderedMap map ? map.Int(PlayerState.Key(chapterId)) : 0L;

    /// <summary>记录一次通关或扫荡次数（自动对齐日/周周期键）。</summary>
    public static void RecordClear(OrderedMap data, long levelId, long count, bool isSweep, DateTimeOffset utcNow)
    {
        if (levelId <= 0 || count <= 0) return;
        EnsurePeriodSynced(data, utcNow);

        var today = GameClock.DayKey(utcNow);
        var week = GameClock.WeekKey(utcNow);
        if (!data.ContainsKey(KeyCountDay)) data[KeyCountDay] = (long)today;
        if (!data.ContainsKey(KeyCountWeek)) data[KeyCountWeek] = (long)week;

        var key = PlayerState.Key(levelId);
        var dayMap = (OrderedMap)data.SetDefault(KeyLevelDayCounts, new OrderedMap())!;
        dayMap[key] = dayMap.Int(key) + count;

        if (isSweep)
        {
            var sweepMap = (OrderedMap)data.SetDefault(KeyLevelSweepDayCounts, new OrderedMap())!;
            sweepMap[key] = sweepMap.Int(key) + count;
        }

        if (StageData.TryGetChapterForLevel(levelId, out var ch))
        {
            var ckey = PlayerState.Key(ch.Id);
            if (ch.MaxCount > 0)
            {
                var cDayMap = (OrderedMap)data.SetDefault(KeyChapterDayCounts, new OrderedMap())!;
                cDayMap[ckey] = cDayMap.Int(ckey) + count;
            }
            if (ch.EnergyMaxCount > 0)
            {
                var cWeekMap = (OrderedMap)data.SetDefault(KeyChapterWeeklyCounts, new OrderedMap())!;
                cWeekMap[ckey] = Math.Min(ch.EnergyMaxCount, cWeekMap.Int(ckey) + count);
            }
        }
    }

    /// <summary>汇总当前非零的章节日/周计数，用于 <c>G_Clt_ActorLevel.chapter_counts (f6)</c>。</summary>
    public static List<ChapterCountSnapshot> GetChapterCounts(OrderedMap data)
    {
        var dayMap = data.Get(KeyChapterDayCounts) as OrderedMap;
        var weekMap = data.Get(KeyChapterWeeklyCounts) as OrderedMap;
        if (dayMap is null && weekMap is null) return [];

        var ids = new SortedSet<long>();
        if (dayMap is not null)
            foreach (var k in dayMap.Keys)
                if (long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
        if (weekMap is not null)
            foreach (var k in weekMap.Keys)
                if (long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) ids.Add(id);

        var result = new List<ChapterCountSnapshot>(ids.Count);
        foreach (var id in ids)
        {
            var k = PlayerState.Key(id);
            var dc = dayMap?.Int(k) ?? 0L;
            var wc = weekMap?.Int(k) ?? 0L;
            if (dc > 0 || wc > 0) result.Add(new ChapterCountSnapshot(id, dc, wc));
        }
        return result;
    }

    /// <summary>保存训练关编队（<c>mid=168</c>）。</summary>
    public static void SaveTrainingTeam(
        OrderedMap data,
        long trainingId,
        long levelId,
        IReadOnlyList<(int Type, long UnitId)> units,
        IReadOnlyList<long> skills)
    {
        var map = (OrderedMap)data.SetDefault(KeyTrainingTeams, new OrderedMap())!;
        map[PlayerState.Key(trainingId)] = new OrderedMap
        {
            ["levelId"] = levelId,
            ["units"] = units.Select(u => (object?)new List<object?> { (long)u.Type, u.UnitId }).ToList(),
            ["skills"] = skills.Select(s => (object?)s).ToList()
        };
    }

    /// <summary>按训练关表 id 读取已保存的训练编队。</summary>
    public static TrainingTeamRecord? GetTrainingTeam(OrderedMap data, long trainingId)
    {
        if (data.Get(KeyTrainingTeams) is not OrderedMap map) return null;
        if (map.Get(PlayerState.Key(trainingId)) is not OrderedMap rec) return null;
        var units = new List<(int, long)>();
        if (rec.Get("units") is List<object?> rawUnits)
        {
            foreach (var item in rawUnits)
            {
                if (item is List<object?> pair && pair.Count >= 2)
                    units.Add(((int)J.Int(pair[0]), J.Int(pair[1])));
            }
        }
        var skills = rec.Get("skills") is List<object?> rawSkills
            ? rawSkills.Select(J.Int).ToArray()
            : Array.Empty<long>();
        return new TrainingTeamRecord(trainingId, rec.Int("levelId"), units.ToArray(), skills);
    }
}
