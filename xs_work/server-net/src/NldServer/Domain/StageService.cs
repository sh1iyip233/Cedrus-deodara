using System.Globalization;
using NldServer.Json;
using NldServer.Proto;
using NldServer.Random;

namespace NldServer.Domain;

/// <summary>
/// 主线 / 资源 / 训练关卡的核心领域服务：
/// <list type="bullet">
/// <item>关卡准入校验：前置解锁（<c>Unlocks</c>）、资源本/周本星期开放周期（<c>WeekDays</c>）、每日/章节次数上限、体力。</item>
/// <item>Luban 掉落表抽取：普通掉落、首通奖励、随机掉落与特权加成（按 <c>ItemSource</c> 分桶）。</item>
/// <item>训练关编队校验与持久化（<c>mid=168 Clt_G_CreateTrainingTeam</c>）。</item>
/// </list>
/// </summary>
public static class StageService
{
    public sealed record RewardBucket(long Source, long[] Ids, long[] Counts, long Index = 0);

    public sealed record StageDropPlan(List<RewardBucket> Buckets, string Note)
    {
        public bool HasAny => Buckets.Count > 0;
    }

    public sealed record TrainingTeamValidation(int ResultCode, long TrainingId, long LevelId);

    /// <summary>解析关卡 <c>Unlocks</c> 表达式（支持 <c>|</c> 与 <c>&amp;</c> 连接的与条件）。</summary>
    public static bool IsLevelUnlocked(OrderedMap data, string? unlocks, long nowSec)
    {
        if (string.IsNullOrWhiteSpace(unlocks)) return true;
        foreach (var raw in unlocks.Split(['|', '&'], StringSplitOptions.RemoveEmptyEntries))
        {
            var expr = raw.Trim();
            if (expr.Length == 0) continue;

            if (expr.StartsWith("LevelPass(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var inner = expr["LevelPass(".Length..^1].Trim();
                if (long.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var preLevelId)
                    && !TaskEvaluator.IsLevelPassed(data, preLevelId))
                    return false;
            }
            else if (expr.StartsWith("ActorLevel(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var inner = expr["ActorLevel(".Length..^1].Trim();
                if (long.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var needLv)
                    && TaskEvaluator.ActorLevel(data) < needLv)
                    return false;
            }
            else if (expr.StartsWith("ActivityDay(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var parts = expr["ActivityDay(".Length..^1].Split(',');
                if (parts.Length >= 2 &&
                    long.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var actId) &&
                    long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var needDay) &&
                    needDay > 0)
                {
                    var start = ActivityState.GetStartTime(data, actId);
                    if (start > 0 && nowSec < checked(start + (needDay - 1) * 86400L))
                        return false;
                }
            }
            else if (expr.StartsWith("GoodsPurchaseCount(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                if (!ShopService.IsGoodsUnlocked(data, expr, nowSec))
                    return false;
            }
        }
        return true;
    }

    /// <summary>校验章节当日是否开放（按 UTC+8 05:00 游戏日星期几比对 <c>DataChapter.WeekDays</c>）。</summary>
    public static bool IsChapterOpenToday(StageData.ChapterDef chapter, DateTimeOffset utcNow)
    {
        if (chapter.WeekDays.Length == 0) return true;
        var dow = (int)GameClock.GameDate(utcNow).DayOfWeek; // 0=Sunday .. 6=Saturday
        return chapter.WeekDays.Contains(dow);
    }

    /// <summary>校验特权（高级月卡/双倍增益 <c>logic[27]</c>）是否处于有效期内。</summary>
    public static bool IsPremiumActive(OrderedMap data, long nowSec) =>
        data.Map("logic").Int(PlayerState.Key(DispatchData.PREMIUM_LOGIC_ID)) > nowSec;

    /// <summary>
    /// 校验普通/资源/活动关卡进关（<c>mid=19</c>）准入规则。
    /// 调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static bool ValidateEnter(
        OrderedMap data,
        long levelId,
        DateTimeOffset utcNow,
        long nowSec,
        out int opResult,
        out bool periodChanged,
        ActivityService? activities = null)
    {
        periodChanged = StageState.EnsurePeriodSynced(data, utcNow);
        opResult = Consts.OP_OK;
        if (levelId == 0) return true;

        if (!StageData.TryGetLevel(levelId, out var lv))
        {
            opResult = Consts.OP_LEVEL_SCHEMA_NOT_EXIST;
            return false;
        }

        if (!IsLevelUnlocked(data, lv.Unlocks, nowSec) || !IsLevelUnlocked(data, lv.ActivityUnlocks, nowSec))
        {
            opResult = Consts.OP_LEVEL_NOT_OPEN;
            return false;
        }

        if (lv.ChapterId > 0 && StageData.TryGetChapter(lv.ChapterId, out var ch))
        {
            if (!IsChapterActivityOpen(data, lv, ch, nowSec, activities))
            {
                opResult = Consts.OP_LEVEL_NOT_OPEN;
                return false;
            }
            if (!IsChapterOpenToday(ch, utcNow))
            {
                opResult = Consts.OP_LEVEL_WEEKLY_CHAPTER_NOT_OPEN;
                return false;
            }
            if (ch.MaxCount > 0 && StageState.ChapterDayCount(data, ch.Id) + 1 > ch.MaxCount)
            {
                opResult = Consts.OP_LEVEL_CHAPTER_COUNT_ERROR;
                return false;
            }
        }

        if (lv.DailyLimit > 0 && StageState.LevelDayCount(data, levelId) + 1 > lv.DailyLimit)
        {
            opResult = Consts.OP_LEVEL_DAILY_COUNT_LIMIT;
            return false;
        }

        var cost = lv.StaminaCost > 0 ? lv.StaminaCost : ActorLevelTable.GetLevelStaminaCost(levelId);
        if (cost > 0 && PlayerState.ItemCount(data, ActorLevelTable.ItemStamina) < cost)
        {
            opResult = Consts.OP_LEVEL_ITEM_NOT_ENOUGH;
            return false;
        }

        return true;
    }

    /// <summary>
    /// 校验扫荡（<c>mid=63</c>）准入规则（已通关、3 星、单次上限、星期开放周期、单关/章节每日上限）。
    /// 体力扣除校验由 <see cref="Sessions.LevelSettler.SweepAsync"/> 在自然恢复结算后执行。
    /// </summary>
    public static bool ValidateSweepGate(
        OrderedMap data,
        long levelId,
        long count,
        DateTimeOffset utcNow,
        out int opResult,
        out bool periodChanged,
        ActivityService? activities = null)
    {
        periodChanged = StageState.EnsurePeriodSynced(data, utcNow);
        opResult = Consts.OP_OK;
        if (levelId == 0) return true;

        var rec = data.Map("levels").Get(PlayerState.Key(levelId)) as List<object?>;
        if (rec is null || !J.Truth(rec[0]))
        {
            opResult = Consts.OP_LEVEL_NOT_PASSED;
            return false;
        }
        if (((List<object?>)rec[1]!).Count(J.Truth) < 3)
        {
            opResult = Consts.OP_LEVEL_SWEEP_STAR_NOT_ENOUGH;
            return false;
        }
        if (!ActorLevelTable.TryValidateSweep(levelId, count, out opResult))
            return false;

        if (StageData.TryGetLevel(levelId, out var lv))
        {
            if (lv.ChapterId > 0 && StageData.TryGetChapter(lv.ChapterId, out var ch))
            {
                if (!IsChapterActivityOpen(data, lv, ch, utcNow.ToUnixTimeSeconds(), activities))
                {
                    opResult = Consts.OP_LEVEL_NOT_OPEN;
                    return false;
                }
                if (!IsChapterOpenToday(ch, utcNow))
                {
                    opResult = Consts.OP_LEVEL_WEEKLY_CHAPTER_NOT_OPEN;
                    return false;
                }
                if (ch.MaxCount > 0 && StageState.ChapterDayCount(data, ch.Id) + count > ch.MaxCount)
                {
                    opResult = Consts.OP_LEVEL_CHAPTER_COUNT_ERROR;
                    return false;
                }
            }
            if (lv.DailyLimit > 0 && StageState.LevelDayCount(data, levelId) + count > lv.DailyLimit)
            {
                opResult = Consts.OP_LEVEL_DAILY_COUNT_LIMIT;
                return false;
            }
        }

        return true;
    }

    private static bool IsChapterActivityOpen(OrderedMap data, StageData.LevelDef level, StageData.ChapterDef chapter,
        long nowSec, ActivityService? activities)
    {
        var ids = ActivityData.StageActivityIds(level.Id, chapter);
        if (ids.Count == 0) return true;
        foreach (var id in ids)
        {
            if (activities is not null && !activities.IsActivityRunning(data, id, nowSec)) continue;
            var start = activities?.GetActivityStartTime(data, id) ?? ActivityState.GetStartTime(data, id);
            if (level.TimeAfterActivity <= 0 || start <= 0 || nowSec - start >= level.TimeAfterActivity) return true;
        }
        return false;
    }

    /// <summary>校验训练关进关（<c>mid=159</c>）的关卡存在性、前置解锁及已保存训练编队合法性。</summary>
    public static bool ValidateTrainingEnter(OrderedMap data, long levelId, long nowSec, out int opResult)
    {
        opResult = Consts.OP_OK;
        if (levelId == 0) return true;
        if (!StageData.TryGetTrainingByLevel(levelId, out var cfg))
        {
            opResult = Consts.OP_LEVEL_TRAINING_SCHEMA_NOT_EXIST;
            return false;
        }
        if (StageData.TryGetLevel(levelId, out var lv) && !IsLevelUnlocked(data, lv.Unlocks, nowSec))
        {
            opResult = Consts.OP_LEVEL_NOT_OPEN;
            return false;
        }
        if (StageState.GetTrainingTeam(data, cfg.Id) is { } saved)
        {
            var teamErr = ValidateTrainingUnits(cfg, saved.Units, saved.Skills);
            if (teamErr != Consts.OP_OK)
            {
                opResult = teamErr;
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 校验并保存训练关编队（<c>mid=168 Clt_G_CreateTrainingTeam</c>）。
    /// </summary>
    public static TrainingTeamValidation CreateTrainingTeam(
        OrderedMap data,
        long trainingId,
        IReadOnlyList<(int Type, long UnitId)> rawUnits,
        IReadOnlyList<long> playerSkills,
        bool saveEnabled)
    {
        if (!StageData.TryGetTrainingById(trainingId, out var cfg)
            && !StageData.TryGetTrainingByLevel(trainingId, out cfg))
            return new(Consts.OP_LEVEL_TRAINING_SCHEMA_NOT_EXIST, trainingId, 0);

        var err = ValidateTrainingUnits(cfg, rawUnits, playerSkills, out var validUnits);
        if (err != Consts.OP_OK)
            return new(err, cfg.Id, cfg.LevelId);

        if (saveEnabled)
            StageState.SaveTrainingTeam(data, cfg.Id, cfg.LevelId, validUnits, playerSkills);

        return new(Consts.OP_OK, cfg.Id, cfg.LevelId);
    }

    private static int ValidateTrainingUnits(
        StageData.TrainingDef cfg,
        IReadOnlyList<(int Type, long UnitId)> rawUnits,
        IReadOnlyList<long> playerSkills) =>
        ValidateTrainingUnits(cfg, rawUnits, playerSkills, out _);

    private static int ValidateTrainingUnits(
        StageData.TrainingDef cfg,
        IReadOnlyList<(int Type, long UnitId)> rawUnits,
        IReadOnlyList<long> playerSkills,
        out List<(int Type, long UnitId)> units)
    {
        units = new List<(int Type, long UnitId)>(rawUnits.Count);

        var skillErr = TeamService.ValidatePlayerSkills(playerSkills, Consts.OP_LEVEL_TRAINING_SKILL_ERROR, Consts.OP_LEVEL_TRAINING_SKILL_ERROR);
        if (skillErr != Consts.OP_OK)
            return skillErr;

        var seenUnits = new HashSet<long>();
        var charIds = new List<long>();
        var vehicleIds = new List<long>();

        foreach (var (type, unitId) in rawUnits)
        {
            if (unitId < 0) return Consts.OP_TEAM_CHARACTER_ID_ERROR;
            if (unitId == 0) continue;
            if (!seenUnits.Add(unitId))
                return Consts.OP_LEVEL_UNIT_REPEAT;

            var isVehicle = type == 2 || TeamData.IsVehicleId(unitId);
            if (isVehicle)
            {
                if (!TeamData.IsKnownVehicle(unitId))
                    return Consts.OP_TEAM_VEHICLE_NOT_EXIST;
                vehicleIds.Add(unitId);
            }
            else
            {
                if (!StageData.TryGetCharacterJob(unitId, out _))
                    return Consts.OP_TEAM_CHARACTER_ID_ERROR;
                charIds.Add(unitId);
            }
            units.Add((type, unitId));
        }

        if (units.Count == 0)
            return Consts.OP_TEAM_MEMBER_EMPTY;
        if (charIds.Count > TeamData.TrainingMaxCharacters)
            return Consts.OP_TEAM_CHARACTER_COUNT_ERROR;
        if (vehicleIds.Count > TeamData.TrainingMaxVehicles)
            return Consts.OP_TEAM_VEHICLE_COUNT_ERROR;

        foreach (var ruleGroup in cfg.Restrictions)
        {
            var err = ValidateTrainingRestriction(ruleGroup, charIds, vehicleIds);
            if (err != Consts.OP_OK)
                return err;
        }

        return Consts.OP_OK;
    }

    private static int ValidateTrainingRestriction(string ruleGroup, List<long> charIds, List<long> vehicleIds)
    {
        if (string.IsNullOrWhiteSpace(ruleGroup)) return Consts.OP_OK;
        foreach (var raw in ruleGroup.Split(['|', '&'], StringSplitOptions.RemoveEmptyEntries))
        {
            var expr = raw.Trim();
            if (expr.Length == 0) continue;

            if (expr.StartsWith("TeamCharacterCount(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var p = ParseInts(expr["TeamCharacterCount(".Length..^1]);
                if (p.Length >= 2 && (charIds.Count < p[0] || charIds.Count > p[1]))
                    return Consts.OP_TEAM_CHARACTER_COUNT_ERROR;
            }
            else if (expr.StartsWith("TeamVehicleCount(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var p = ParseInts(expr["TeamVehicleCount(".Length..^1]);
                if (p.Length >= 2 && (vehicleIds.Count < p[0] || vehicleIds.Count > p[1]))
                    return Consts.OP_TEAM_VEHICLE_COUNT_ERROR;
            }
            else if (expr.StartsWith("TeamJobCount(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var p = ParseInts(expr["TeamJobCount(".Length..^1]);
                if (p.Length >= 3)
                {
                    var matched = 0;
                    foreach (var cid in charIds)
                        if (StageData.TryGetCharacterJob(cid, out var job) && job == p[0]) matched++;
                    if (matched < p[1] || matched > p[2])
                        return Consts.OP_TEAM_JOB_COUNT_ERROR;
                }
            }
            else if (expr.StartsWith("TeamFactionCount(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var p = ParseInts(expr["TeamFactionCount(".Length..^1]);
                if (p.Length >= 3)
                {
                    var matched = 0;
                    foreach (var cid in charIds)
                        if (DispatchData.GetUnitFaction(cid) == p[0]) matched++;
                    foreach (var vid in vehicleIds)
                        if (DispatchData.GetUnitFaction(vid) == p[0]) matched++;
                    if (matched < p[1] || matched > p[2])
                        return Consts.OP_TEAM_FACTION_COUNT_ERROR;
                }
            }
            else if (expr.StartsWith("TeamCharacterIDs(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var required = ParseLongs(expr["TeamCharacterIDs(".Length..^1]);
                foreach (var reqId in required)
                    if (!charIds.Contains(reqId))
                        return Consts.OP_TEAM_CHARACTER_IDS_ERROR;
            }
        }
        return Consts.OP_OK;
    }

    /// <summary>
    /// 按 Luban <c>DataRewards</c> 抽取一组奖励池（支持 <c>RewardType=0</c> 必掉与 <c>RewardType=1</c> 随机抽取）。
    /// </summary>
    public static List<(long Id, long Count)> RollRewardPools(IReadOnlyList<long> rewardIds, PythonRandom rng, long times = 1)
    {
        if (rewardIds.Count == 0 || times <= 0) return [];
        var totals = new Dictionary<long, long>();
        var order = new List<long>();

        void Add(long itemId, long count)
        {
            if (itemId <= 0 || count <= 0) return;
            if (!totals.ContainsKey(itemId)) order.Add(itemId);
            totals[itemId] = checked(totals.GetValueOrDefault(itemId) + count);
        }

        for (var t = 0L; t < times; t++)
        {
            foreach (var rid in rewardIds)
            {
                var pool = StageData.GetRewardPool(rid);
                if (pool is null || pool.Length == 0) continue;

                List<StageData.RewardEntry>? randomGroup = null;
                foreach (var entry in pool)
                {
                    if (entry.RewardType == 0)
                    {
                        var qty = RollCount(entry.MinCount, entry.MaxCount, rng);
                        Add(entry.ItemId, qty);
                    }
                    else
                    {
                        randomGroup ??= [];
                        randomGroup.Add(entry);
                    }
                }

                if (randomGroup is { Count: > 0 })
                {
                    var pickIdx = NextIndex(rng, randomGroup.Count);
                    var chosen = randomGroup[pickIdx];
                    var qty = RollCount(chosen.MinCount, chosen.MaxCount, rng);
                    Add(chosen.ItemId, qty);
                }
            }
        }

        return order.Select(id => (id, totals[id])).ToList();
    }

    /// <summary>
    /// 计算一次普通/主线/资源/活动关卡通关（<c>mid=20</c>）的完整掉落桶。
    /// <para>
    /// 新手教程 5 关（100001..100005）与 3 剧情节点（300002..300004）保留官服实测表数值，
    /// 但首通奖励（<c>source=1</c>）仅在首次通关时发放；其余 517 关全部走 Luban 掉落表。
    /// </para>
    /// </summary>
    public static StageDropPlan RollBattleRewards(
        OrderedMap data,
        long levelId,
        bool firstClear,
        long nowSec,
        PythonRandom rng,
        ActivityService? activities = null)
    {
        var buckets = new List<RewardBucket>();
        long nextIndex = 0;

        if (TutorialReward.For(levelId) is { } tut)
        {
            if (tut.DropIds.Length > 0)
                buckets.Add(new RewardBucket(Consts.SRC_LEVEL_NORMAL, tut.DropIds, tut.DropCounts, nextIndex++));
            if (firstClear && tut.ExpIds.Length > 0)
                buckets.Add(new RewardBucket(Consts.SRC_LEVEL_FIRST, tut.ExpIds, tut.ExpCounts, nextIndex++));
            if (IsPremiumActive(data, nowSec) && StageData.TryGetLevel(levelId, out var tutLv) && tutLv.PremiumRewardIds.Length > 0)
            {
                var prem = RollRewardPools(tutLv.PremiumRewardIds, rng);
                if (prem.Count > 0)
                    buckets.Add(new RewardBucket(Consts.SRC_LEVEL_PREMIUM, prem.Select(x => x.Id).ToArray(), prem.Select(x => x.Count).ToArray(), nextIndex++));
            }
            return new StageDropPlan(buckets, tut.Note);
        }

        if (StageData.TryGetLevel(levelId, out var lv))
        {
            var bonusMul = 1;
            var exclusions = System.Collections.Frozen.FrozenSet<long>.Empty;
            if (activities is not null && lv.ChapterId > 0 && TryGetChapter(lv.ChapterId, out var chForBonus))
                (bonusMul, exclusions) = activities.GetLevelDropBonus(data, chForBonus.Type, nowSec);

            var normal = RollRewardPools(lv.NormalRewardIds, rng);
            if (bonusMul > 1) normal = ApplyDropMultiplier(normal, bonusMul, exclusions);
            // 若官方经验表有配置但 NormalRewardIds 未含 1000，则兜底补齐指挥官经验（不参与 LevelBonus 翻倍）
            var tableExp = ActorLevelTable.GetLevelExp(levelId);
            if (tableExp > 0 && !normal.Any(x => x.Id == ActorLevelTable.ItemActorExp))
                normal.Add((ActorLevelTable.ItemActorExp, tableExp));
            if (normal.Count > 0)
                buckets.Add(new RewardBucket(Consts.SRC_LEVEL_NORMAL, normal.Select(x => x.Id).ToArray(), normal.Select(x => x.Count).ToArray(), nextIndex++));

            if (firstClear && (lv.FirstRewardIds.Length > 0 || lv.RoleTestRewardIds is { Length: > 0 }))
            {
                var firstPools = lv.FirstRewardIds.Length > 0 ? lv.FirstRewardIds : lv.RoleTestRewardIds!;
                var first = RollRewardPools(firstPools, rng);
                if (first.Count > 0)
                    buckets.Add(new RewardBucket(Consts.SRC_LEVEL_FIRST, first.Select(x => x.Id).ToArray(), first.Select(x => x.Count).ToArray(), nextIndex++));
            }

            if (lv.RandomRewardIds.Length > 0)
            {
                var rand = RollRewardPools(lv.RandomRewardIds, rng);
                if (bonusMul > 1) rand = ApplyDropMultiplier(rand, bonusMul, exclusions);
                if (rand.Count > 0)
                    buckets.Add(new RewardBucket(Consts.SRC_LEVEL_RANDOM, rand.Select(x => x.Id).ToArray(), rand.Select(x => x.Count).ToArray(), nextIndex++));
            }

            if (IsPremiumActive(data, nowSec) && lv.PremiumRewardIds.Length > 0)
            {
                var prem = RollRewardPools(lv.PremiumRewardIds, rng);
                if (prem.Count > 0)
                    buckets.Add(new RewardBucket(Consts.SRC_LEVEL_PREMIUM, prem.Select(x => x.Id).ToArray(), prem.Select(x => x.Count).ToArray(), nextIndex++));
            }

            return new StageDropPlan(buckets, bonusMul > 1 ? $"关卡 {levelId} (x{bonusMul})" : $"关卡 {levelId}");
        }

        // 表外未知关卡兜底
        var fallbackExp = ActorLevelTable.GetLevelExp(levelId);
        if (fallbackExp > 0)
            buckets.Add(new RewardBucket(Consts.SRC_LEVEL_NORMAL, [TutorialReward.ITEM_P, ActorLevelTable.ItemActorExp], [100L, fallbackExp], 0));
        else
            buckets.Add(new RewardBucket(Consts.SRC_LEVEL_NORMAL, [TutorialReward.ITEM_P], [100L], 0));
        return new StageDropPlan(buckets, $"未知关卡 {levelId}");
    }

    /// <summary>
    /// 计算扫荡（<c>mid=63</c>）<paramref name="count"/> 次的 Luban 掉落桶（绝不发放首通奖励）。
    /// </summary>
    public static StageDropPlan RollSweepRewards(
        OrderedMap data,
        long levelId,
        long count,
        long nowSec,
        PythonRandom rng,
        bool includeActorExp,
        ActivityService? activities = null)
    {
        var buckets = new List<RewardBucket>();
        long nextIndex = 0;

        if (levelId != 0 && StageData.TryGetLevel(levelId, out var lv)
            && (lv.NormalRewardIds.Length > 0 || lv.RandomRewardIds.Length > 0 || lv.PremiumRewardIds.Length > 0))
        {
            var bonusMul = 1;
            var exclusions = System.Collections.Frozen.FrozenSet<long>.Empty;
            if (activities is not null && lv.ChapterId > 0 && TryGetChapter(lv.ChapterId, out var chForBonus))
                (bonusMul, exclusions) = activities.GetLevelDropBonus(data, chForBonus.Type, nowSec);

            var normal = lv.NormalRewardIds.Length > 0 ? RollRewardPools(lv.NormalRewardIds, rng, count) : [];
            if (bonusMul > 1) normal = ApplyDropMultiplier(normal, bonusMul, exclusions);
            if (!includeActorExp)
                normal = normal.Where(x => x.Id != ActorLevelTable.ItemActorExp).ToList();
            else
            {
                var expectedExp = checked(ActorLevelTable.GetLevelExp(levelId) * count);
                if (expectedExp > 0 && !normal.Any(x => x.Id == ActorLevelTable.ItemActorExp))
                    normal.Add((ActorLevelTable.ItemActorExp, expectedExp));
            }
            if (normal.Count > 0)
                buckets.Add(new RewardBucket(Consts.SRC_LEVEL_NORMAL, normal.Select(x => x.Id).ToArray(), normal.Select(x => x.Count).ToArray(), nextIndex++));

            if (lv.RandomRewardIds.Length > 0)
            {
                var rand = RollRewardPools(lv.RandomRewardIds, rng, count);
                if (bonusMul > 1) rand = ApplyDropMultiplier(rand, bonusMul, exclusions);
                if (rand.Count > 0)
                    buckets.Add(new RewardBucket(Consts.SRC_LEVEL_RANDOM, rand.Select(x => x.Id).ToArray(), rand.Select(x => x.Count).ToArray(), nextIndex++));
            }

            if (IsPremiumActive(data, nowSec) && lv.PremiumRewardIds.Length > 0)
            {
                var prem = RollRewardPools(lv.PremiumRewardIds, rng, count);
                if (prem.Count > 0)
                    buckets.Add(new RewardBucket(Consts.SRC_LEVEL_PREMIUM, prem.Select(x => x.Id).ToArray(), prem.Select(x => x.Count).ToArray(), nextIndex++));
            }

            return new StageDropPlan(buckets, $"扫荡 {levelId} x{count}");
        }

        // 表外/level=0 兜底
        var pAmount = checked(100L * count);
        var expAmount = checked(100L * count);
        var matAmount = checked(2L * count);
        var actorExpAmount = includeActorExp ? checked(ActorLevelTable.GetLevelExp(levelId) * count) : 0L;
        long[] ids = actorExpAmount > 0 ? [1L, 3L, 104101L, ActorLevelTable.ItemActorExp] : [1L, 3L, 104101L];
        long[] counts = actorExpAmount > 0 ? [pAmount, expAmount, matAmount, actorExpAmount] : [pAmount, expAmount, matAmount];
        buckets.Add(new RewardBucket(Consts.SRC_LEVEL_NORMAL, ids, counts, 0));
        return new StageDropPlan(buckets, $"扫荡兜底 {levelId} x{count}");
    }

    /// <summary>计算训练关首次通关奖励（<c>FristRewardID</c>，使用 <c>ItemSource = 52 TrainingLevel</c>）。</summary>
    public static StageDropPlan RollTrainingFirstRewards(long levelId, PythonRandom rng)
    {
        var buckets = new List<RewardBucket>();
        if (StageData.TryGetLevel(levelId, out var lv) && lv.FirstRewardIds.Length > 0)
        {
            var first = RollRewardPools(lv.FirstRewardIds, rng);
            if (first.Count > 0)
                buckets.Add(new RewardBucket(Consts.SRC_TRAINING_LEVEL, first.Select(x => x.Id).ToArray(), first.Select(x => x.Count).ToArray(), 0));
        }
        return new StageDropPlan(buckets, $"训练关首通 {levelId}");
    }

    private static List<(long Id, long Count)> ApplyDropMultiplier(
        List<(long Id, long Count)> items,
        int multiplier,
        System.Collections.Frozen.FrozenSet<long> exclusions)
    {
        if (multiplier <= 1 || items.Count == 0) return items;
        var scaled = new List<(long Id, long Count)>(items.Count);
        foreach (var (id, cnt) in items)
            scaled.Add(exclusions.Contains(id) ? (id, cnt) : (id, checked(cnt * multiplier)));
        return scaled;
    }

    private static bool TryGetChapter(long chapterId, out StageData.ChapterDef ch) =>
        StageData.TryGetChapter(chapterId, out ch);

    private static long RollCount(long min, long max, PythonRandom rng)
    {
        if (max <= 0) return 0;
        if (min >= max) return min;
        var span = checked((ulong)(max - min + 1));
        return min + (long)(rng.Random() * span);
    }

    private static int NextIndex(PythonRandom rng, int count) =>
        count <= 1 ? 0 : Math.Clamp((int)(rng.Random() * count), 0, count - 1);

    private static int[] ParseInts(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.Parse(s.Trim(), CultureInfo.InvariantCulture))
            .ToArray();

    private static long[] ParseLongs(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => long.Parse(s.Trim(), CultureInfo.InvariantCulture))
            .ToArray();
}
