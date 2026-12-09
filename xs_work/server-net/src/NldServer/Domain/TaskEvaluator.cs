using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 任务达标判定：把 <c>actorcfg_taskmain.CheckType</c> 的 25 种判定统一实现一遍。
/// <para>
/// 客户端 <c>PartTask.Check</c> 在 <c>m_TaskStatus[id] == 2</c>（已领）时直接返回 2，
/// 否则**自己**按 <see cref="TaskCfg"/> 里的 CheckType 本地判定要不要显示成「可领取」。
/// 所以服务端这条判定必须与客户端逐条一致，否则会出现「面板亮着但领不了」或反过来。
/// </para>
/// <para>
/// 所有判定都是纯函数：只读 <see cref="OrderedMap"/>，不写状态。
/// </para>
/// </summary>
public static class TaskEvaluator
{
    /// <summary>该任务当前是否已达标。</summary>
    public static bool IsMet(OrderedMap data, TaskDef task) => task.CheckType switch
    {
        TaskCfg.CK_COUNT => CountMet(data, task),
        TaskCfg.CK_CHAPTER_STAR => ChapterStar(data) >= task.Param1,
        TaskCfg.CK_ACTOR_LEVEL => ActorLevel(data) >= task.Param1,
        TaskCfg.CK_CHARACTER_MAX_LEVEL => MaxCharacterLevel(data) >= task.Param1,
        TaskCfg.CK_COUNT_CHARACTER => data.Map("chars").Count >= task.Param1,
        TaskCfg.CK_COUNT_LEVEL_CHARACTER => CountCharacters(data, c => Level(c) >= task.Param2) >= task.Param1,
        TaskCfg.CK_COUNT_BREAK_CHARACTER => CountCharacters(data, c => Break(c) >= task.Param2) >= task.Param1,
        TaskCfg.CK_COUNT_STAR_CHARACTER => CountCharacters(data, c => Star(c) >= task.Param2) >= task.Param1,
        TaskCfg.CK_COUNT_LIKELY_CHARACTER => CountCharacters(data, c => Likability(c) >= task.Param2) >= task.Param1,
        TaskCfg.CK_COUNT_SKILL_CHARACTER => CountCharacters(data, c => SkillSum(c) >= task.Param2) >= task.Param1,
        TaskCfg.CK_CHARACTER_AWAKE => CharacterField(data, task.Param1, 3) >= task.Param2,
        TaskCfg.CK_CHARACTER_BREAK => Break(Character(data, task.Param1)) >= task.Param2,
        TaskCfg.CK_CHARACTER_LEVEL => Level(Character(data, task.Param1)) >= task.Param2,
        TaskCfg.CK_CHARACTER_LIKABILITY => Likability(Character(data, task.Param1)) >= task.Param2,
        TaskCfg.CK_CHAPTER_ALL_PASS => ChapterAllPass(data, task.Param1),
        TaskCfg.CK_TRAINING_ALL_PASS => TaskCfg.TrainingLevels.All(id => IsLevelPassed(data, id)),
        TaskCfg.CK_TRAINING_CLASS_PASS => ClassAllPass(data, task.Param1),
        TaskCfg.CK_COUNT_SQUAD_CHARACTER => CountSquadCharacters(data, task.Param2) >= task.Param1,
        TaskCfg.CK_CHAPTER_STAR_BY_TYPE => ChapterStarByType(data, task.Param2) >= task.Param1,
        TaskCfg.CK_LEVEL_CLEAR => IsLevelPassed(data, task.Param1),
        TaskCfg.CK_LEVEL_GROUP_CLEAR => GroupAllPass(data, task.Param1),
        TaskCfg.CK_CHAPTER_CLEAR => ChapterAllPass(data, task.Param1),
        TaskCfg.CK_VEHICLE_LEVEL => OwnedVehicleCount(data) >= task.Param1,
        TaskCfg.CK_VEHICLE_BREAK => CountVehiclesByLevel(data, task.Param2) >= task.Param1,
        TaskCfg.CK_VEHICLE_COMPONENT => CountFullComponentVehicles(data) >= task.Param1,
        _ => false
    };

    /// <summary><c>CheckType=0</c>：事件计数达标。</summary>
    private static bool CountMet(OrderedMap data, TaskDef task) =>
        task.CountId != 0 && TaskState.Count(data, task.CountId) >= task.Param1;

    // ---- 账号级 ---------------------------------------------------------

    public static long ActorLevel(OrderedMap data) => data.Map("props").Int("8", ActorLevelTable.MinLevel);

    /// <summary>全关卡星数总和。</summary>
    public static long ChapterStar(OrderedMap data)
    {
        long total = 0;
        foreach (var key in data.Map("levels").Keys)
            total += Stars(data, long.Parse(key));
        return total;
    }

    /// <summary>指定章节类型的全部关卡星数之和。</summary>
    public static long ChapterStarByType(OrderedMap data, long chapterType)
    {
        long total = 0;
        foreach (var key in data.Map("levels").Keys)
        {
            var levelId = long.Parse(key);
            if (TaskCfg.ChapterTypeOf(levelId) == chapterType) total += Stars(data, levelId);
        }
        return total;
    }

    // ---- 关卡级 ---------------------------------------------------------

    public static bool IsLevelPassed(OrderedMap data, long levelId)
    {
        if (levelId == 0) return false;
        return data.Map("levels").Get(PlayerState.Key(levelId)) is List<object?> rec && J.Truth(rec[0]);
    }

    private static long Stars(OrderedMap data, long levelId) =>
        data.Map("levels").Get(PlayerState.Key(levelId)) is List<object?> { Count: > 1 } rec && rec[1] is List<object?> stars
            ? stars.Count(J.Truth) : 0;

    /// <summary>章节内所有关卡均已通关。</summary>
    public static bool ChapterAllPass(OrderedMap data, long chapterId)
    {
        var any = false;
        foreach (var (gid, ids) in TaskCfg.LevelsByGroup)
        {
            if (!TaskCfg.LevelChapter.TryGetValue(ids.FirstOrDefault(), out var cid) || cid != chapterId) continue;
            foreach (var id in ids)
            {
                any = true;
                if (!IsLevelPassed(data, id)) return false;
            }
        }
        return any;
    }

    /// <summary>关卡组内所有关卡均已通关。</summary>
    public static bool GroupAllPass(OrderedMap data, long groupId)
    {
        if (!TaskCfg.LevelsByGroup.TryGetValue(groupId, out var ids) || ids.Length == 0) return false;
        return ids.All(id => IsLevelPassed(data, id));
    }

    private static bool ClassAllPass(OrderedMap data, long classId)
    {
        if (!TaskCfg.TrainingClasses.TryGetValue(classId, out var classLevels) || classLevels.Length == 0) return false;
        // class 表里存的是训练关自己的 id（701…），要映射成真正的 LevelID 再查通关。
        return classLevels.All(id => TrainingLevelPassed(data, id));
    }

    private static bool TrainingLevelPassed(OrderedMap data, long trainingId)
    {
        var levelId = TaskCfg.TrainingLevelId(trainingId);
        return levelId != 0 && IsLevelPassed(data, levelId);
    }

    // ---- 角色级 ---------------------------------------------------------

    private static List<object?> Character(OrderedMap data, long cid) =>
        data.Map("chars").Get(PlayerState.Key(cid)) is List<object?> rec ? rec : [];

    private static long Field(List<object?> rec, int index) =>
        rec.Count > index ? J.Int(rec[index]) : 0;

    public static long Level(List<object?> rec) => Field(rec, 1);
    public static long Break(List<object?> rec) => Field(rec, 2);
    public static long Star(List<object?> rec) => Field(rec, 3);
    public static long Likability(List<object?> rec) => Field(rec, 5);

    private static long SkillSum(List<object?> rec) =>
        rec.Count > 6 && rec[6] is List<object?> skills ? skills.Sum(J.Int) : 0;

    private static long CharacterField(OrderedMap data, long cid, int index) => Field(Character(data, cid), index);

    public static long MaxCharacterLevel(OrderedMap data)
    {
        long max = 0;
        foreach (var key in data.Map("chars").Keys)
            max = Math.Max(max, Level(data.Map("chars").List(key)));
        return max;
    }

    private static long CountCharacters(OrderedMap data, Func<List<object?>, bool> predicate)
    {
        long count = 0;
        foreach (var key in data.Map("chars").Keys)
            if (predicate(data.Map("chars").List(key))) count++;
        return count;
    }

    /// <summary><c>CheckType=20</c>：按 <c>FacDetail</c> 阵营细分的已拥有角色数。</summary>
    private static long CountSquadCharacters(OrderedMap data, long facDetail)
    {
        long count = 0;
        foreach (var key in data.Map("chars").Keys)
            if (TaskCfg.CharacterFacDetail.TryGetValue(long.Parse(key), out var fac) && fac == facDetail) count++;
        return count;
    }

    // ---- 载具级 ---------------------------------------------------------

    /// <summary>按载具 id 去重枚举玩家拥有的每条 <c>MSG_VehicleInfo</c>，与客户端 <c>VehicleCultivateDataManager</c> 字典语义一致。</summary>
    private static IEnumerable<(long Id, byte[] Raw)> DistinctVehicles(OrderedMap data)
    {
        var seen = new HashSet<long>();
        foreach (var raw in PlayerState.AllVehiclesRaw(data))
        {
            var id = PlayerState.ParseVehicleId(raw);
            if (id > 0 && seen.Add(id)) yield return (id, raw);
        }
    }

    /// <summary><c>CheckType=15</c>（<c>TaskCheck_CountVehicle</c>）：拥有载具总数。</summary>
    private static long OwnedVehicleCount(OrderedMap data) => DistinctVehicles(data).Count();

    /// <summary><c>CheckType=18</c>（<c>TaskCheck_CountLevelVehicle</c>）：配置等级严格等于 <paramref name="level"/> 的已拥有载具数。</summary>
    private static long CountVehiclesByLevel(OrderedMap data, long level)
    {
        if (level <= 0) return 0;
        long count = 0;
        foreach (var (id, _) in DistinctVehicles(data))
            if (TaskCfg.VehicleLevels.TryGetValue(id, out var cfgLevel) && cfgLevel == level) count++;
        return count;
    }

    /// <summary><c>CheckType=19</c>（<c>TaskCheck_CountFullComponentVehicle</c>）：部件栏全满的已拥有载具数。</summary>
    private static long CountFullComponentVehicles(OrderedMap data)
    {
        long count = 0;
        foreach (var (id, raw) in DistinctVehicles(data))
            if (TaskCfg.VehicleComponentCounts.TryGetValue(id, out var required)
                && required > 0 && PlayerState.ParseVehicleComponentCount(raw) >= required) count++;
        return count;
    }
}
