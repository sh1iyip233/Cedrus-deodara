using System.Collections.Frozen;
using System.Globalization;

namespace NldServer.Domain;

/// <summary>一条 <c>actorcfg_taskmain</c> 记录。</summary>
public sealed record TaskDef(
    long Id, int FunctionType, int RefreshType, int SubType, long CountId, long PreTaskId,
    int CheckType, long Param1, long Param2, long Param3, IReadOnlyList<(long Id, long Count)> Rewards);

/// <summary>一条 <c>actorcfg_taskcount</c> 记录：某个计数 id 由哪类事件、哪个参数驱动。</summary>
public sealed record CountDef(long Id, int EventType, long Param1, long Param2, long Param3);

/// <summary>一条 <c>actorcfg_taskactivity</c> 记录：活跃度宝箱档位。</summary>
public sealed record ActivityDef(long Id, int Type, long Score, long ItemId, long ItemCount);

/// <summary>一条 <c>battlepasscfg_battlepassrewards</c> 记录。</summary>
public sealed record BattlePassRewardDef(
    long SeasonId, long Level, IReadOnlyList<(long Id, long Count)> Basic, IReadOnlyList<(long Id, long Count)> Advanced);

/// <summary>一条 <c>battlepasscfg_battlepassconfig</c> 记录。</summary>
public sealed record BattlePassDef(
    long Id, long WeekExpMax, long MaxLevel, long PointItem, long SpecialItemLevel,
    long VehicleId, long MailId, long[] ExtraRewards, long[] MissionTasks);

/// <summary>一条 <c>actorcfg_energypointpurchase</c> 记录。</summary>
public sealed record EnergyPurchaseDef(long Count, long PurchaseItem, long Price, long EnergyPointGet);

/// <summary>
/// 解析后的全部任务系统配置。只在首次访问时构建一次，之后处处只读。
/// 任何一行格式不合法都会被跳过并计入 <see cref="Errors"/>，让测试能观察到配置缺行，
/// 而不是让网关在启动期抛异常。
/// </summary>
public static class TaskCfg
{
    /// <summary>FunctionType 常量：每日 / 每周 / 军旅成就 / 成就里程碑 / 战令 / 活动任务 / 耀斑每日 / 耀斑每周 / 耀斑关卡 / 耀斑成就 / 个人剧情活动。</summary>
    public const int FT_DAILY = 1, FT_WEEKLY = 2, FT_ACHIEVEMENT = 3, FT_ACHIEVEMENT_MILESTONE = 4,
        FT_BATTLEPASS = 5, FT_ACTIVITY = 7, FT_FLARE_DAILY = 8, FT_FLARE_WEEKLY = 9,
        FT_FLARE_LEVEL = 10, FT_FLARE_ACHIEVEMENT = 11, FT_STORY_ACTIVITY = 12;

    /// <summary>TaskRefreshType 常量：永久(成就) / 每日 / 每周。</summary>
    public const int RT_ACHIEVEMENT = 1, RT_DAILY = 2, RT_WEEKLY = 3;

    /// <summary>
    /// <c>CountEventType</c> 枚举，取自客户端 <c>cfg.ActorCfg.CountEventType</c> 的元数据顺序
    /// （Login=0 起逐个 +1）。任务表里的 <c>CountEventType</c> 就是这一组值。
    /// </summary>
    public const int EV_LOGIN = 0, EV_ITEM_ADD = 1, EV_ITEM_DEL = 2, EV_CHARACTER_TALK = 3,
        EV_FIXED_LEVEL_PASS = 4, EV_LEVEL_PASS = 5, EV_DIFF_LEVEL_PASS = 6, EV_RAFFLE = 7,
        EV_TASK_DONE = 8, EV_CHARACTER_LEVEL_UP = 9, EV_CHARACTER_BREAK = 10, EV_CHARACTER_AWAKEN = 11,
        EV_CHARACTER_SKILL_LEVEL_UP = 12, EV_VEHICLE_UPGRADE = 13, EV_PVP_WIN = 14, EV_LEVEL_WAR_PASS = 15,
        EV_ALL_LEVEL_PASS = 16, EV_PURCHASE_STAMINA = 17, EV_USE_MEDAL = 18, EV_CHANGE_ACTOR = 19,
        EV_DISPATCH_DONE = 20, EV_CHANGE_NICKNAME = 21, EV_SKILL_MONSTER = 22, EV_GIVE_GIFT = 23,
        EV_PVP_JOIN = 24, EV_VEHICLE_COMPONENT_RESEARCH = 25, EV_ACTIVITY_REWARD_CLAIM = 26,
        EV_ACTIVITY_ALL_REWARD_CLAIM = 27, EV_ENTER_LEVEL_TYPE = 28, EV_SHOP_BUY = 29,
        EV_ACTIVITY_SIGN = 30, EV_KILL_MONSTER_BY_JOB = 31, EV_FRIEND_GIFT = 32,
        EV_MAX = 32;

    /// <summary><c>TaskCheckType</c> 枚举，取自客户端元数据顺序（15=载具总数 <c>CountVehicle</c>，18=指定等级载具数 <c>CountLevelVehicle</c>，19=满部件载具数 <c>CountFullComponentVehicle</c>）。</summary>
    public const int CK_COUNT = 0, CK_CHAPTER_STAR = 1, CK_ACTOR_LEVEL = 2, CK_CHARACTER_MAX_LEVEL = 3,
        CK_COUNT_CHARACTER = 4, CK_COUNT_LEVEL_CHARACTER = 5, CK_COUNT_BREAK_CHARACTER = 6,
        CK_COUNT_STAR_CHARACTER = 7, CK_COUNT_LIKELY_CHARACTER = 8, CK_COUNT_SKILL_CHARACTER = 9,
        CK_CHARACTER_AWAKE = 10, CK_CHARACTER_BREAK = 11, CK_CHARACTER_LEVEL = 12,
        CK_CHARACTER_LIKABILITY = 13, CK_CHAPTER_ALL_PASS = 14, CK_VEHICLE_LEVEL = 15,
        CK_TRAINING_ALL_PASS = 16, CK_TRAINING_CLASS_PASS = 17, CK_VEHICLE_BREAK = 18,
        CK_VEHICLE_COMPONENT = 19, CK_COUNT_SQUAD_CHARACTER = 20, CK_CHAPTER_STAR_BY_TYPE = 21,
        CK_LEVEL_CLEAR = 22, CK_LEVEL_GROUP_CLEAR = 23, CK_CHAPTER_CLEAR = 24;

    public const long ITEM_ENERGY = 4;
    public const long ITEM_DAILY_POINT = 1001;
    public const long ITEM_WEEKLY_POINT = 1002;
    public const long ITEM_SEVEN_DAY_POINT = 1003;

    /// <summary>解析期被跳过的行数；非 0 说明生成表与解析器不一致。</summary>
    public static int Errors { get; private set; }

    public static FrozenDictionary<long, TaskDef> Tasks { get; }
    public static FrozenDictionary<long, CountDef> Counts { get; }
    /// <summary>按事件类型索引的计数定义：用于把一次玩法事件分发到所有相关计数 id。</summary>
    public static FrozenDictionary<int, CountDef[]> CountsByEvent { get; }
    public static FrozenDictionary<long, ActivityDef> Activities { get; }
    public static FrozenDictionary<long, EnergyPurchaseDef> EnergyPurchases { get; }
    public static FrozenDictionary<long, long> MedalItemToTask { get; }
    public static FrozenSet<long> MedalItems { get; }
    public static FrozenDictionary<long, BattlePassDef> BattlePasses { get; }
    /// <summary>键为 <c>seasonId * 1000 + level</c>。</summary>
    public static FrozenDictionary<long, BattlePassRewardDef> BattlePassRewards { get; }
    /// <summary>战令任务 id → 所属赛季 id（如 5104203 → 40004）。</summary>
    public static FrozenDictionary<long, long> TaskToBattlePassSeason { get; }
    /// <summary>rewards 附加奖励组（如 21020101..21020103）。</summary>
    public static FrozenDictionary<long, (long Id, long Count)[]> RewardGroups { get; }
    /// <summary>全部载具解锁道具 id（<c>DataItem.Type=4 &amp;&amp; StorageType=8</c>）。</summary>
    public static FrozenSet<long> VehicleItems { get; }
    /// <summary>载具 id → 配置等级（<c>vehiclecfg_vehicle.VehicleLevel</c>）。</summary>
    public static FrozenDictionary<long, int> VehicleLevels { get; }
    /// <summary>载具 id → 满配所需部件数（<c>vehiclecfg_vehiclecomponent</c> 条目数）。</summary>
    public static FrozenDictionary<long, int> VehicleComponentCounts { get; }
    public static FrozenDictionary<long, long[]> LevelsByGroup { get; }
    /// <summary>关卡 id → 章节 id。</summary>
    public static FrozenDictionary<long, long> LevelChapter { get; }
    /// <summary>关卡 id → 难度（1=普通 2=困难），由所属 group 决定。</summary>
    public static FrozenDictionary<long, int> LevelDifficulty { get; }
    /// <summary>章节 id → 章节类型（0=主线 1=资源 4=耀斑 5=技能演练…）。</summary>
    public static FrozenDictionary<long, int> ChapterTypes { get; }
    /// <summary>角色 id → 阵营细分（<c>charactercfg_characterattri.FacDetail</c>）。</summary>
    public static FrozenDictionary<long, int> CharacterFacDetail { get; }
    /// <summary>全部训练关 id（<c>levelcfg_traininglevel.LevelID</c>）。</summary>
    public static long[] TrainingLevels { get; }
    /// <summary>训练关表自身的 id（701…）→ 真正的关卡 id（330101…）。</summary>
    public static FrozenDictionary<long, long> TrainingLevelIds { get; }
    /// <summary>每个训练职业要求的训练关集合（<c>levelcfg_traininglevelclass.TrainLevel</c>）。</summary>
    public static FrozenDictionary<long, long[]> TrainingClasses { get; }

    static TaskCfg()
    {
        var tasks = new Dictionary<long, TaskDef>();
        foreach (var row in TaskData.TaskRows)
        {
            var f = row.Split('|');
            if (f.Length < 11) { Errors++; continue; }
            try
            {
                var rewards = new List<(long, long)>();
                if (f[10].Length > 0)
                    foreach (var chunk in f[10].Split('+', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var mm = chunk.Split('*');
                        if (mm.Length != 2) { Errors++; continue; }
                        rewards.Add((L(mm[0]), L(mm[1])));
                    }
                var def = new TaskDef(L(f[0]), (int)L(f[1]), (int)L(f[2]), (int)L(f[3]), L(f[4]), L(f[5]),
                    (int)L(f[6]), L(f[7]), L(f[8]), L(f[9]), rewards);
                tasks[def.Id] = def;
            }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        Tasks = tasks.ToFrozenDictionary();

        var counts = new Dictionary<long, CountDef>();
        foreach (var row in TaskData.CountRows)
        {
            var f = row.Split('|');
            if (f.Length < 5) { Errors++; continue; }
            try
            {
                var def = new CountDef(L(f[0]), (int)L(f[1]), L(f[2]), L(f[3]), L(f[4]));
                counts[def.Id] = def;
            }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        Counts = counts.ToFrozenDictionary();
        CountsByEvent = counts.Values.GroupBy(c => c.EventType)
            .ToFrozenDictionary(g => g.Key, g => g.OrderBy(c => c.Id).ToArray());

        var activities = new Dictionary<long, ActivityDef>();
        foreach (var row in TaskData.ActivityRows)
        {
            var f = row.Split('|');
            if (f.Length < 4) { Errors++; continue; }
            try
            {
                var mm = f[3].Split('*');
                if (mm.Length != 2) { Errors++; continue; }
                activities[L(f[0])] = new ActivityDef(L(f[0]), (int)L(f[1]), L(f[2]), L(mm[0]), L(mm[1]));
            }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        Activities = activities.ToFrozenDictionary();

        var energy = new Dictionary<long, EnergyPurchaseDef>();
        foreach (var row in TaskData.EnergyPurchaseRows)
        {
            var f = row.Split('|');
            if (f.Length < 4) { Errors++; continue; }
            try
            {
                var def = new EnergyPurchaseDef(L(f[0]), L(f[1]), L(f[2]), L(f[3]));
                energy[def.Count] = def;
            }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        EnergyPurchases = energy.ToFrozenDictionary();

        var medals = new Dictionary<long, long>();
        foreach (var row in TaskData.MedalRows)
        {
            var f = row.Split('|');
            if (f.Length < 4) { Errors++; continue; }
            try { medals.TryAdd(L(f[1]), L(f[2])); }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        MedalItemToTask = medals.ToFrozenDictionary();
        MedalItems = medals.Keys.ToFrozenSet();

        var passes = new Dictionary<long, BattlePassDef>();
        var taskToSeason = new Dictionary<long, long>();
        foreach (var row in TaskData.BattlePassRows)
        {
            var f = row.Split('|');
            if (f.Length < 9) { Errors++; continue; }
            try
            {
                var extras = f[7].Length == 0 ? [] : f[7].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(L).ToArray();
                var missions = f[8].Length == 0 ? [] : f[8].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(L).ToArray();
                var def = new BattlePassDef(L(f[0]), L(f[1]), L(f[2]), L(f[3]), L(f[4]),
                    L(f[5]), L(f[6]), extras, missions);
                passes[def.Id] = def;
                foreach (var tid in missions) taskToSeason[tid] = def.Id;
            }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        BattlePasses = passes.ToFrozenDictionary();
        TaskToBattlePassSeason = taskToSeason.ToFrozenDictionary();

        var rewardGroups = new Dictionary<long, (long Id, long Count)[]>();
        foreach (var row in TaskData.RewardGroupRows)
        {
            var f = row.Split('|');
            if (f.Length < 2) { Errors++; continue; }
            try { rewardGroups[L(f[0])] = Items(f[1]).ToArray(); }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        RewardGroups = rewardGroups.ToFrozenDictionary();
        VehicleItems = TaskData.VehicleItemIds.ToFrozenSet();
        VehicleLevels = IntMap(TaskData.VehicleLevelRows);
        VehicleComponentCounts = IntMap(TaskData.VehicleComponentCountRows);

        var bpRewards = new Dictionary<long, BattlePassRewardDef>();
        foreach (var row in TaskData.BattlePassRewardRows)
        {
            var f = row.Split('|');
            if (f.Length < 4) { Errors++; continue; }
            try
            {
                var def = new BattlePassRewardDef(L(f[0]), L(f[1]), Items(f[2]), Items(f[3]));
                bpRewards[def.SeasonId * 1000 + def.Level] = def;
            }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        BattlePassRewards = bpRewards.ToFrozenDictionary();

        var chapterTypes = new Dictionary<long, int>();
        foreach (var row in TaskData.ChapterRows)
        {
            var f = row.Split('|');
            if (f.Length < 3) { Errors++; continue; }
            try { chapterTypes[L(f[0])] = (int)L(f[1]); }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        ChapterTypes = chapterTypes.ToFrozenDictionary();

        var chapterOfGroup = new Dictionary<long, long>();
        var difficultyOfGroup = new Dictionary<long, int>();
        foreach (var row in TaskData.LevelGroupRows)
        {
            var f = row.Split('|');
            if (f.Length < 3) { Errors++; continue; }
            try { chapterOfGroup[L(f[0])] = L(f[1]); difficultyOfGroup[L(f[0])] = (int)L(f[2]); }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }

        var members = new Dictionary<long, long[]>();
        foreach (var row in TaskData.LevelGroupMemberRows)
        {
            var f = row.Split('|');
            if (f.Length < 2) { Errors++; continue; }
            try { members[L(f[0])] = f[1].Length == 0 ? [] : f[1].Split(',').Select(L).Order().ToArray(); }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        LevelsByGroup = members.ToFrozenDictionary();

        var levelChapter = new Dictionary<long, long>();
        var levelDifficulty = new Dictionary<long, int>();
        foreach (var (gid, ids) in members)
            foreach (var id in ids)
            {
                if (chapterOfGroup.TryGetValue(gid, out var cid) && cid != 0) levelChapter[id] = cid;
                levelDifficulty[id] = difficultyOfGroup.GetValueOrDefault(gid, 1);
            }
        LevelChapter = levelChapter.ToFrozenDictionary();
        LevelDifficulty = levelDifficulty.ToFrozenDictionary();

        var fac = new Dictionary<long, int>();
        foreach (var row in TaskData.CharacterRows)
        {
            var f = row.Split('|');
            if (f.Length < 3) { Errors++; continue; }
            try { fac[L(f[0])] = (int)L(f[1]); }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        CharacterFacDetail = fac.ToFrozenDictionary();

        var training = new List<long>();
        var trainingIds = new Dictionary<long, long>();
        foreach (var row in TaskData.TrainingLevelRows)
        {
            var f = row.Split('|');
            if (f.Length < 2) { Errors++; continue; }
            try
            {
                var own = L(f[0]); var levelId = L(f[1]);
                training.Add(levelId);
                trainingIds[own] = levelId;
            }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        TrainingLevels = training.Distinct().Order().ToArray();
        TrainingLevelIds = trainingIds.ToFrozenDictionary();

        var classes = new Dictionary<long, long[]>();
        foreach (var row in TaskData.TrainingClassRows)
        {
            var f = row.Split('|');
            if (f.Length < 2) { Errors++; continue; }
            try { classes[L(f[0])] = f[1].Length == 0 ? [] : f[1].Split(',').Select(L).ToArray(); }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        TrainingClasses = classes.ToFrozenDictionary();
    }

    private static FrozenDictionary<long, int> IntMap(string[] rows)
    {
        var map = new Dictionary<long, int>();
        foreach (var row in rows)
        {
            var f = row.Split('|');
            if (f.Length < 2) { Errors++; continue; }
            try { map[L(f[0])] = (int)L(f[1]); }
            catch (FormatException) { Errors++; }
            catch (OverflowException) { Errors++; }
        }
        return map.ToFrozenDictionary();
    }

    private static long L(string text) => long.Parse(text, CultureInfo.InvariantCulture);

    private static List<(long Id, long Count)> Items(string text)
    {
        var result = new List<(long, long)>();
        if (text.Length == 0) return result;
        foreach (var chunk in text.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var mm = chunk.Split('*');
            if (mm.Length != 2) { Errors++; continue; }
            result.Add((L(mm[0]), L(mm[1])));
        }
        return result;
    }

    public static bool IsMedal(long itemId) => MedalItems.Contains(itemId);

    public static bool IsVehicleItem(long itemId) => VehicleItems.Contains(itemId);

    /// <summary>战令任务 id 所属赛季 id；非战令任务返回 0。</summary>
    public static long BattlePassSeasonOfTask(long taskId) =>
        TaskToBattlePassSeason.TryGetValue(taskId, out var seasonId) ? seasonId : 0;

    /// <summary>查询附加奖励组（如战令直购附加奖励 21020101..21020103）。</summary>
    public static IReadOnlyList<(long Id, long Count)> RewardGroup(long rewardId) =>
        RewardGroups.TryGetValue(rewardId, out var items) ? items : [];

    /// <summary>某个周期类型（<see cref="FT_DAILY"/> / <see cref="FT_WEEKLY"/>）下的全部任务。</summary>
    public static IEnumerable<TaskDef> OfFunction(int functionType) =>
        Tasks.Values.Where(t => t.FunctionType == functionType).OrderBy(t => t.Id);

    /// <summary>指定赛季下的战令任务（可按刷新周期过滤）。</summary>
    public static IEnumerable<TaskDef> OfBattlePassSeason(long seasonId, int? refreshType = null) =>
        Tasks.Values.Where(t =>
            t.FunctionType == FT_BATTLEPASS &&
            BattlePassSeasonOfTask(t.Id) == seasonId &&
            (refreshType is null || t.RefreshType == refreshType.Value))
            .OrderBy(t => t.Id);

    /// <summary>某活跃度类型（1=日 2=周）的宝箱档位，按分数升序。</summary>
    public static ActivityDef[] Chests(int type) =>
        Activities.Values.Where(a => a.Type == type).OrderBy(a => a.Score).ToArray();

    /// <summary>该关卡所属章节的类型；未知返回 -1。</summary>
    public static int ChapterTypeOf(long levelId) =>
        LevelChapter.TryGetValue(levelId, out var cid) && ChapterTypes.TryGetValue(cid, out var type) ? type : -1;

    /// <summary>训练关自己的 id（701…）→ 真正的关卡 id（330101…）；未知返回 0。</summary>
    public static long TrainingLevelId(long trainingId) =>
        TrainingLevelIds.TryGetValue(trainingId, out var levelId) ? levelId : 0;
}
