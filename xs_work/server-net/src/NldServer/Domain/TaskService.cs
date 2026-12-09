using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 每日 / 每周 / 军旅成就 / 成就里程碑 / 七日挑战的任务状态机。
/// <para>
/// 状态常量沿用客户端的 <c>m_TaskStatus</c>：0=未激活、1=进行中、2=已领取、3=已完成可领。
/// 服务端只负责把「达标」判成 3、把「领取」记成 2，具体判定在 <see cref="TaskEvaluator"/>。
/// </para>
/// <para>
/// 所有写操作都假定调用方已经持有 <see cref="StateAccess.Gate"/>，并且**只在存档开启时**执行；
/// 本类不自行 <c>StateAccess.Run</c>，避免与 <see cref="FramePatcher"/> 内部的锁形成自死锁。
/// </para>
/// </summary>
public static class TaskService
{
    /// <summary>跨日未领奖励的补发邮件模板。</summary>
    public const long MAIL_DAILY = 3000001;
    /// <summary>跨周未领奖励的补发邮件模板。</summary>
    public const long MAIL_WEEKLY = 3000002;

    /// <summary>一次领奖的结果：要下发的奖励、任务状态增量、计数增量、活跃宝箱增量。</summary>
    public sealed class ClaimOutcome
    {
        public List<(long Id, long Count)> Rewards { get; init; } = [];
        public List<long> AddedCharacters { get; init; } = [];
        public List<(long Id, long Status)> TaskDelta { get; init; } = [];
        public List<(long Id, long Count)> CountDelta { get; init; } = [];
        public List<(long Id, bool Done)> ActivityDelta { get; init; } = [];
        public long BattlePassExp { get; set; }
        public bool BattlePassUpdated { get; set; }
        public long SevenDayIndex { get; set; }
        public int ResultCode { get; set; } = RC_OK;
    }

    // 与客户端 DataErrorLogCfg / OpResult_* 对齐，避免 1..4 占位码触发「内容包含敏感词」等全局错误提示。
    private const int RC_OK = 0, RC_NOT_FOUND = 30001, RC_ALREADY = 30002,
        RC_NOT_MET = 30003, RC_PRE_TASK = 30003, RC_NOTHING_TO_CLAIM = 22014;

    // =====================================================================
    // 周期重置
    // =====================================================================

    /// <summary>
    /// 惰性跨日/跨周检查。返回本次是否发生重置，供调用方决定要不要下发 <c>mid=16</c>。
    /// <para>
    /// 跨日时把「已完成未领」的日常任务奖励、以及本轮本可解锁的活跃宝箱，
    /// 逐条塞进 <see cref="MailStore"/> 的补发邮件里；然后清零日常任务与日常计数。
    /// 跨周同理处理周常。
    /// </para>
    /// </summary>
    public static bool EnsureReset(OrderedMap data, IMailSink? mail, DateTimeOffset utcNow, long nowSec, long? battlePassSeason = null)
    {
        var dayKey = GameClock.DayKey(utcNow);
        var weekKey = GameClock.WeekKey(utcNow);
        var previousDay = TaskState.Day(data);
        var previousWeek = TaskState.Week(data);
        var bpSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
        var reset = false;

        // 首次运行（0）不补发，只记下当前周期，否则新档一登录就会收到一堆空邮件。
        var firstRun = previousDay == 0 && previousWeek == 0;

        if (previousDay != 0 && previousDay != dayKey)
        {
            var carried = CollectUnclaimed(data, TaskCfg.FT_DAILY, TaskCfg.ITEM_DAILY_POINT, 1);
            if (mail is not null && carried.Count > 0)
                mail.AddSystemMail(MAIL_DAILY, "每日任务奖励补发",
                    "亲爱的准将同志：\n您在上一个游戏日有未领取的每日任务奖励，已通过本邮件补发。",
                    carried, nowSec);
            ResetPeriod(data, TaskCfg.FT_DAILY, 1);
            ResetFunctionTasksOnly(data, TaskCfg.FT_FLARE_DAILY);
            ResetBattlePassPeriod(data, bpSeason, TaskCfg.RT_DAILY);
            reset = true;
        }

        if (previousWeek != 0 && previousWeek != weekKey)
        {
            var carried = CollectUnclaimed(data, TaskCfg.FT_WEEKLY, TaskCfg.ITEM_WEEKLY_POINT, 2);
            if (mail is not null && carried.Count > 0)
                mail.AddSystemMail(MAIL_WEEKLY, "每周任务奖励补发",
                    "亲爱的准将同志：\n您在上一个游戏周有未领取的每周任务奖励，已通过本邮件补发。",
                    carried, nowSec);
            ResetPeriod(data, TaskCfg.FT_WEEKLY, 2);
            ResetFunctionTasksOnly(data, TaskCfg.FT_FLARE_WEEKLY);
            ResetBattlePassPeriod(data, bpSeason, TaskCfg.RT_WEEKLY);
            BattlePassService.ResetWeekly(data);
            reset = true;
        }

        if (previousDay != dayKey) data[TaskState.KEY_DAY] = (long)dayKey;
        if (previousWeek != weekKey) data[TaskState.KEY_WEEK] = (long)weekKey;

        if (!firstRun && previousDay != 0 && previousDay != dayKey) reset = true;
        return reset;
    }

    private static void ResetBattlePassPeriod(OrderedMap data, long seasonId, int refreshType) =>
        ResetTasksAndCounts(data, TaskCfg.OfBattlePassSeason(seasonId, refreshType));

    private static void ResetFunctionTasksOnly(OrderedMap data, int functionType) =>
        ResetTasksAndCounts(data, TaskCfg.OfFunction(functionType));

    private static void ResetTasksAndCounts(OrderedMap data, IEnumerable<TaskDef> tasks)
    {
        var status = TaskState.StatusMap(data, create: false);
        var counts = TaskState.CountsMap(data, create: false);
        var hasStatus = status.Count > 0 || data.ContainsKey(TaskState.KEY_STATUS);
        var hasCounts = counts.Count > 0 || data.ContainsKey(TaskState.KEY_COUNTS);
        var countIds = new HashSet<long>();
        foreach (var task in tasks)
        {
            if (hasStatus) status[PlayerState.Key(task.Id)] = TaskState.TS_ACTIVE;
            if (task.CountId != 0) countIds.Add(task.CountId);
        }
        if (!hasCounts) return;
        foreach (var id in countIds)
            counts[PlayerState.Key(id)] = 0L;
    }

    /// <summary>
    /// 收集某周期内「已达标未领」的任务奖励，外加本轮本来能解锁的活跃宝箱奖励。
    /// 活跃度积分道具（<c>1001/1002</c>）本身是虚拟货币，不随邮件补发。
    /// </summary>
    private static List<(long Id, long Count)> CollectUnclaimed(OrderedMap data, int functionType, long pointItem, int activityType)
    {
        var result = new List<(long, long)>();
        var totalPoints = PlayerState.ItemCount(data, pointItem);
        foreach (var task in TaskCfg.OfFunction(functionType))
        {
            var status = TaskState.Status(data, task.Id);
            if (status == TaskState.TS_CLAIMED) continue;
            if (status != TaskState.TS_DONE && !TaskEvaluator.IsMet(data, task)) continue;
            foreach (var (id, count) in task.Rewards)
                if (id != pointItem) result.Add((id, count));
            totalPoints += task.Rewards.Where(r => r.Id == pointItem).Sum(r => r.Count);
        }

        // 活跃宝箱：只要总分过线且没领过，就一并补发。
        foreach (var chest in TaskCfg.Chests(activityType))
        {
            if (chest.Score > totalPoints) continue;
            if (TaskState.ActivityClaimed(data, chest.Id)) continue;
            result.Add((chest.ItemId, chest.ItemCount));
        }
        return Merge(result);
    }

    /// <summary>把某周期任务与计数清零，并清掉该周期的活跃宝箱领取记录。</summary>
    private static void ResetPeriod(OrderedMap data, int functionType, int activityType)
    {
        var status = TaskState.StatusMap(data, create: false);
        var countIds = new HashSet<long>();
        foreach (var task in TaskCfg.OfFunction(functionType))
        {
            status[PlayerState.Key(task.Id)] = TaskState.TS_ACTIVE;
            if (task.CountId != 0) countIds.Add(task.CountId);
        }

        var counts = TaskState.CountsMap(data, create: false);
        foreach (var id in countIds) counts[PlayerState.Key(id)] = 0L;

        var activity = TaskState.ActivityMap(data, create: false);
        foreach (var chest in TaskCfg.Chests(activityType)) activity.Remove(PlayerState.Key(chest.Id));

        // 该周期的活跃度虚拟道具归零。
        var pointItem = activityType == 1 ? TaskCfg.ITEM_DAILY_POINT : TaskCfg.ITEM_WEEKLY_POINT;
        if (data.Map("items").ContainsKey(PlayerState.Key(pointItem)))
            data.Map("items")[PlayerState.Key(pointItem)] = new List<object?> { 0L, Consts.DEFAULT_ITEM_EXPIRY };

        // 每日购买精力次数（logic[13]）也是日周期状态。
        if (activityType == 1 && data.Map("logic").ContainsKey("13")) data.Map("logic")["13"] = 0L;
    }

    // =====================================================================
    // 事件推进
    // =====================================================================

    /// <summary>把一次事件记进计数并把受影响任务重新评估，返回本次发生变化的集合。</summary>
    public static void Apply(OrderedMap data, Action<TaskTracker> record, TaskTracker? tracker = null)
    {
        tracker ??= new TaskTracker();
        var before = tracker.Changed;
        record(tracker);
        if (tracker.TouchedCounts.Count == 0 && !before) return;
        EvaluateAll(data, tracker);
    }

    /// <summary>
    /// 重新评估全部任务：
    /// <list type="number">
    /// <item>前置未领的任务保持未激活；</item>
    /// <item>前置已领的任务激活到 1；</item>
    /// <item>已激活或已是 3 的任务按 <see cref="TaskEvaluator"/> 判达标后置 3。</item>
    /// </list>
    /// 已领（2）的任务永不回退。
    /// </summary>
    public static void EvaluateAll(OrderedMap data, TaskTracker? tracker = null, long? battlePassSeason = null)
    {
        var status = TaskState.StatusMap(data, create: true);
        var bpSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
        var progress = new HashSet<long>();
        if (tracker is not null) tracker.TouchedTasks.Clear();

        // 前置链可能有多级，反复扫到没有新变化为止（最多按链长收敛）。
        for (var pass = 0; pass < 6; pass++)
        {
            var changed = false;
            foreach (var task in TaskCfg.Tasks.Values)
            {
                if (task.FunctionType == TaskCfg.FT_BATTLEPASS && TaskCfg.BattlePassSeasonOfTask(task.Id) != bpSeason)
                    continue;
                var key = PlayerState.Key(task.Id);
                var current = status.Int(key);
                if (current == TaskState.TS_CLAIMED) continue;

                var activated = true;
                if (task.PreTaskId != 0)
                    activated = status.Int(PlayerState.Key(task.PreTaskId)) == TaskState.TS_CLAIMED;

                long next;
                if (!activated) next = TaskState.TS_LOCKED;
                else next = TaskEvaluator.IsMet(data, task) ? TaskState.TS_DONE : TaskState.TS_ACTIVE;

                if (next == current) continue;
                // 已完成的成就不会因为一次性条件消失而退回（例如角色被吃掉）。
                if (current == TaskState.TS_DONE && next != TaskState.TS_CLAIMED) continue;
                status[key] = next;
                progress.Add(task.Id);
                changed = true;
            }
            if (!changed) break;
        }

        if (tracker is not null)
            foreach (var id in progress) tracker.TouchedTasks.Add(id);
    }

    // =====================================================================
    // 领取
    // =====================================================================

    /// <summary>
    /// 领取单个任务（<c>mid=40</c>）。返回非 0 ResultCode 表示该任务不存在/未达标/已领/非本赛季。
    /// 成功后会把后继任务立刻激活并再评估一次，所以「领完最后一个日常」不需要再点一次
    /// 就能看到 <c>5010010</c> 变成可领，领战令周常也会推进 <c>5104310</c>。
    /// </summary>
    public static ClaimOutcome Claim(OrderedMap data, long taskId, DateTimeOffset utcNow, long? battlePassSeason = null,
        CultivationConfig? cultivation = null)
    {
        var outcome = Empty();
        if (!TaskCfg.Tasks.TryGetValue(taskId, out var task)) { outcome.ResultCode = RC_NOT_FOUND; return outcome; }
        var bpSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
        var taskSeason = task.FunctionType == TaskCfg.FT_BATTLEPASS ? TaskCfg.BattlePassSeasonOfTask(taskId) : 0L;
        if (taskSeason != 0 && taskSeason != bpSeason) { outcome.ResultCode = RC_NOT_FOUND; return outcome; }

        var status = TaskState.StatusMap(data, create: true);
        var key = PlayerState.Key(taskId);
        var current = status.Int(key);
        if (current == TaskState.TS_CLAIMED) { outcome.ResultCode = RC_ALREADY; return outcome; }
        if (task.PreTaskId != 0 && status.Int(PlayerState.Key(task.PreTaskId)) != TaskState.TS_CLAIMED)
        { outcome.ResultCode = RC_PRE_TASK; return outcome; }
        if (current != TaskState.TS_DONE && !TaskEvaluator.IsMet(data, task))
        { outcome.ResultCode = RC_NOT_MET; return outcome; }

        status[key] = TaskState.TS_CLAIMED;
        outcome.TaskDelta.Add((taskId, TaskState.TS_CLAIMED));

        var tracker = new TaskTracker();
        GrantTaskRewards(data, task, outcome, bpSeason, cultivation);

        // 推进 EV=8（如 30001 军旅成就数量 / 10010 / 5104310）并重算后继与里程碑，最后采集 CountDelta 进 mid=16。
        tracker.OnTaskClaimed(data, task.RefreshType, task.FunctionType, taskSeason);
        EvaluateAll(data, tracker, bpSeason);
        outcome.CountDelta.AddRange(ChangedCounts(data, tracker));
        foreach (var id in tracker.TouchedTasks)
            if (id != taskId) outcome.TaskDelta.Add((id, TaskState.Status(data, id)));

        outcome.ResultCode = RC_OK;
        return outcome;
    }

    /// <summary>
    /// 领取全部（<c>mid=136</c>）。按「先普通任务、再依赖它们的任务」的顺序反复扫描，
    /// 所以一次点击就能连锁领完 <c>5010010</c> 与 <c>5104310</c>；战令类型仅限当前赛季。
    /// </summary>
    public static ClaimOutcome ClaimAll(OrderedMap data, IReadOnlyCollection<int> functionTypes, DateTimeOffset utcNow,
        long? battlePassSeason = null, CultivationConfig? cultivation = null)
    {
        var outcome = Empty();
        var bpSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
        var wanted = functionTypes.Count > 0 ? functionTypes : [TaskCfg.FT_DAILY, TaskCfg.FT_WEEKLY, TaskCfg.FT_ACHIEVEMENT, TaskCfg.FT_ACHIEVEMENT_MILESTONE];
        var target = new HashSet<int>(wanted);
        var claimedAny = false;

        // 收敛循环：每轮至少领掉一个，最多 64 轮（远超任何真实依赖深度）。
        for (var pass = 0; pass < 64; pass++)
        {
            var progressed = false;
            foreach (var task in TaskCfg.Tasks.Values.OrderBy(t => t.Id))
            {
                if (!target.Contains(task.FunctionType)) continue;
                if (task.FunctionType == TaskCfg.FT_BATTLEPASS && TaskCfg.BattlePassSeasonOfTask(task.Id) != bpSeason)
                    continue;
                if (TaskState.Status(data, task.Id) != TaskState.TS_DONE) continue;
                var single = Claim(data, task.Id, utcNow, bpSeason, cultivation);
                if (single.ResultCode != RC_OK) continue;
                Merge(outcome, single);
                progressed = true; claimedAny = true;
            }
            if (!progressed) break;
        }

        outcome.ResultCode = claimedAny ? RC_OK : RC_NOTHING_TO_CLAIM;
        return outcome;
    }

    /// <summary>按指定任务 ID 集合依次领取所有已达标任务（供各活动页签一键领奖使用）。</summary>
    public static ClaimOutcome ClaimByIds(OrderedMap data, IReadOnlyCollection<long> taskIds, DateTimeOffset utcNow,
        long? battlePassSeason = null, CultivationConfig? cultivation = null)
    {
        var outcome = Empty();
        if (taskIds.Count == 0) { outcome.ResultCode = RC_NOTHING_TO_CLAIM; return outcome; }
        var bpSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
        var ordered = taskIds.Order().ToArray();
        var claimedAny = false;

        for (var pass = 0; pass < 16; pass++)
        {
            var progressed = false;
            foreach (var tid in ordered)
            {
                if (TaskState.Status(data, tid) != TaskState.TS_DONE) continue;
                var single = Claim(data, tid, utcNow, bpSeason, cultivation);
                if (single.ResultCode != RC_OK) continue;
                Merge(outcome, single);
                progressed = true; claimedAny = true;
            }
            if (!progressed) break;
        }

        outcome.ResultCode = claimedAny ? RC_OK : RC_NOTHING_TO_CLAIM;
        return outcome;
    }

    /// <summary>把任务奖励发到背包，战令经验道具直接折算进战令进度不写背包，并把活跃度积分折算成宝箱。</summary>
    private static void GrantTaskRewards(OrderedMap data, TaskDef task, ClaimOutcome outcome, long bpSeason, CultivationConfig? cultivation = null)
    {
        var pointItem = task.FunctionType switch
        {
            TaskCfg.FT_DAILY => TaskCfg.ITEM_DAILY_POINT,
            TaskCfg.FT_WEEKLY => TaskCfg.ITEM_WEEKLY_POINT,
            _ => 0
        };

        var regular = new List<(long Id, long Count)>();
        var bpExp = new List<(long Id, long Count)>();
        foreach (var (id, count) in task.Rewards)
        {
            if (BattlePassService.IsExpItem(id))
            {
                outcome.Rewards.Add((id, count));
                bpExp.Add((id, count));
            }
            else if (cultivation is { Strict: true } && cultivation.HasCharacter(id))
            {
                var granted = cultivation.GrantCharacterCopies(
                    data,
                    id,
                    count,
                    grantDefaultSkin: true,
                    (dupId, dupQty) => regular.Add((dupId, dupQty)),
                    out var unlockedNew);
                if (unlockedNew && !outcome.AddedCharacters.Contains(id))
                    outcome.AddedCharacters.Add(id);
                outcome.Rewards.AddRange(granted);
            }
            else
            {
                outcome.Rewards.Add((id, count));
                regular.Add((id, count));
            }
        }

        // 任务奖励本身不能再触发 EV=1（否则「获得金币」类任务会自激）。
        if (regular.Count > 0) ItemLedger.AddItems(data, regular, track: false);

        if (bpExp.Count > 0)
        {
            var (gained, _, _) = BattlePassService.ApplyExpRewards(data, bpExp, bpSeason);
            if (gained > 0)
            {
                outcome.BattlePassExp += gained;
                outcome.BattlePassUpdated = true;
            }
        }

        if (pointItem == 0) return;

        var activityType = task.FunctionType == TaskCfg.FT_DAILY ? 1 : 2;
        var points = PlayerState.ItemCount(data, pointItem);
        var activity = TaskState.ActivityMap(data, create: true);
        foreach (var chest in TaskCfg.Chests(activityType))
        {
            if (chest.Score > points) continue;
            if (J.Truth(activity.Get(PlayerState.Key(chest.Id)))) continue;
            activity[PlayerState.Key(chest.Id)] = 1L;
            PlayerState.AddItem(data, chest.ItemId, chest.ItemCount);
            outcome.Rewards.Add((chest.ItemId, chest.ItemCount));
            outcome.ActivityDelta.Add((chest.Id, true));
        }
    }

    private static List<(long Id, long Count)> ChangedCounts(OrderedMap data, TaskTracker tracker) =>
        tracker.TouchedCounts.Order().Select(id => (id, TaskState.Count(data, id))).ToList();

    internal static ClaimOutcome Empty() => new();

    internal static void Merge(ClaimOutcome into, ClaimOutcome from)
    {
        into.Rewards.AddRange(from.Rewards);
        foreach (var cid in from.AddedCharacters)
            if (!into.AddedCharacters.Contains(cid)) into.AddedCharacters.Add(cid);
        foreach (var (id, st) in from.TaskDelta)
        {
            var index = into.TaskDelta.FindIndex(x => x.Id == id);
            if (index >= 0) into.TaskDelta[index] = (id, st); else into.TaskDelta.Add((id, st));
        }
        foreach (var (id, count) in from.CountDelta)
        {
            var index = into.CountDelta.FindIndex(x => x.Id == id);
            if (index >= 0) into.CountDelta[index] = (id, count); else into.CountDelta.Add((id, count));
        }
        foreach (var (id, done) in from.ActivityDelta)
            if (!into.ActivityDelta.Contains((id, done))) into.ActivityDelta.Add((id, done));
        into.BattlePassExp += from.BattlePassExp;
        into.BattlePassUpdated |= from.BattlePassUpdated;
        if (from.SevenDayIndex > into.SevenDayIndex) into.SevenDayIndex = from.SevenDayIndex;
    }

    /// <summary>把 <c>(id,count)</c> 列表按 id 合并，保持首次出现的顺序。</summary>
    internal static List<(long Id, long Count)> Merge(IEnumerable<(long Id, long Count)> items)
    {
        var result = new List<(long Id, long Count)>();
        var index = new Dictionary<long, int>();
        foreach (var (id, count) in items)
        {
            if (count == 0) continue;
            if (index.TryGetValue(id, out var slot)) result[slot] = (id, result[slot].Item2 + count);
            else { index[id] = result.Count; result.Add((id, count)); }
        }
        return result;
    }

    // =====================================================================
    // 登录初始化
    // =====================================================================

    /// <summary>一次周期/登录同步的结果，供协议层决定是否要下发全量或增量 <c>mid=16</c>。</summary>
    public readonly record struct SyncResult(bool Activated, bool Reset, bool LoggedIn)
    {
        public bool FullSyncNeeded => Activated || Reset;
        public bool Changed => Activated || Reset || LoggedIn;
    }

    /// <summary>
    /// 该存档是否已经启用任务系统。
    /// <para>
    /// <b>为什么要这个开关</b>：<c>tests/golden/g3</c> 的字节向量是 oracle 产生的存档，
    /// 不含任何任务键；只要登录就无条件写 <c>taskDay</c>，<c>patch state</c> 与
    /// <c>session saved</c> 的逐字节比对立刻失败。因此任务状态只在存档里已经带有
    /// 任务键（或客户端真的发来任务协议）时才启用——oracle 存档与 <c>--save 0</c>
    /// 完全不受影响，真实游戏从第一次任务交互起自动建键。
    /// </para>
    /// </summary>
    public static bool IsActive(OrderedMap data) => data.Get(TaskState.KEY_DAY) is not null;

    /// <summary>
    /// 显式启用任务系统（客户端第一次发任务协议时调用）。
    /// 初始化周期键的同时计入当日 <c>EV_LOGIN</c>，避免激活当日的每日/每周登录任务漏记。
    /// </summary>
    public static void Activate(OrderedMap data, DateTimeOffset utcNow, long? battlePassSeason = null,
        TaskTracker? tracker = null, bool evaluate = true)
    {
        if (IsActive(data)) return;
        var dayKey = GameClock.DayKey(utcNow);
        var bpSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
        data[TaskState.KEY_DAY] = (long)dayKey;
        data[TaskState.KEY_WEEK] = (long)GameClock.WeekKey(utcNow);
        tracker ??= new TaskTracker();
        RecordLoginIfNeeded(data, tracker, dayKey);
        if (evaluate) EvaluateAll(data, tracker, bpSeason);
    }

    /// <summary>
    /// 若当前游戏日尚未计入 <c>EV_LOGIN</c>，则推进全部登录计数并记录 <c>taskLoginDay</c>。
    /// 同日重复登录幂等；对历史缺失 <c>taskLoginDay</c> 的存档按当日计数/状态判断是否仅回填不双算。
    /// </summary>
    private static bool RecordLoginIfNeeded(OrderedMap data, TaskTracker tracker, int dayKey)
    {
        var recordedDay = TaskState.LoginDay(data);
        if (recordedDay == dayKey) return false;

        if (recordedDay == 0 && TaskState.Day(data) == dayKey)
        {
            var alreadyCreditedToday = TaskState.Count(data, 10001) > 0
                || TaskState.Status(data, 5010001) is TaskState.TS_DONE or TaskState.TS_CLAIMED;
            if (alreadyCreditedToday)
            {
                data[TaskState.KEY_LOGIN_DAY] = (long)dayKey;
                return false;
            }
        }

        tracker.OnLogin(data);
        data[TaskState.KEY_LOGIN_DAY] = (long)dayKey;
        return true;
    }

    /// <summary>
    /// 统一在业务交互前完成任务激活、跨日/跨周重置与当日 <c>EV_LOGIN</c> 计次。
    /// 当调用方随后还要记录玩法事件并自行调用 <see cref="EvaluateAll"/> 时，可传 <paramref name="evaluate"/>=false
    /// 以免前次评估的 <c>TouchedTasks</c> 被后续评估清空。
    /// </summary>
    public static SyncResult EnsureSynced(OrderedMap data, IMailSink? mail, DateTimeOffset utcNow, long nowSec,
        TaskTracker? tracker = null, long? battlePassSeason = null, bool evaluate = true)
    {
        var bpSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
        tracker ??= new TaskTracker();
        if (!IsActive(data))
        {
            Activate(data, utcNow, bpSeason, tracker, evaluate);
            return new(Activated: true, Reset: false, LoggedIn: true);
        }

        var dayKey = GameClock.DayKey(utcNow);
        var reset = EnsureReset(data, mail, utcNow, nowSec, bpSeason);
        var loggedIn = RecordLoginIfNeeded(data, tracker, dayKey);
        if (evaluate && (reset || loggedIn)) EvaluateAll(data, tracker, bpSeason);
        return new(Activated: false, Reset: reset, LoggedIn: loggedIn);
    }

    /// <summary>
    /// 登录预处理：先做惰性重置，再按 <c>taskLoginDay</c> 补记当日 <c>EV=0</c>，最后全量评估。
    /// 返回本次是否改写了任务状态/计数，供 <see cref="Sessions.FramePatcher"/> 决定是否落盘。
    /// </summary>
    public static bool PrepareLogin(OrderedMap data, IMailSink? mail, DateTimeOffset utcNow, long nowSec, long? battlePassSeason = null)
    {
        if (!IsActive(data)) return false;
        var bpSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
        var dayKey = GameClock.DayKey(utcNow);
        var hadDay = TaskState.Day(data) != 0;
        var hadLoginDay = TaskState.LoginDay(data) != 0;
        var reset = EnsureReset(data, mail, utcNow, nowSec, bpSeason);

        var tracker = new TaskTracker();
        var loggedIn = RecordLoginIfNeeded(data, tracker, dayKey);
        EvaluateAll(data, tracker, bpSeason);
        return reset || !hadDay || loggedIn || !hadLoginDay || tracker.Changed;
    }

    /// <summary>组装全量 <c>mid=16</c>（<c>isAll=1</c>）载荷，用于登录同步或首次激活/跨周期重置刷新。</summary>
    public static byte[] BuildFullMid16(OrderedMap data)
    {
        var status = TaskState.StatusMap(data, create: false);
        var infos = status.Select(kv => (Id: long.Parse(kv.Key), Status: J.Int(kv.Value)))
            .OrderBy(x => x.Id).ToArray();
        var counts = TaskState.CountsMap(data, create: false)
            .Select(kv => (Id: long.Parse(kv.Key), Count: J.Int(kv.Value)))
            .OrderBy(x => x.Id).ToArray();
        var activity = TaskState.ActivityMap(data, create: false)
            .Select(kv => (Id: long.Parse(kv.Key), Done: J.Truth(kv.Value)))
            .OrderBy(x => x.Id).ToArray();
        return Messages.BuildMid16(true, infos, counts, activity);
    }

    /// <summary>按需组装全量（<c>fullSync</c>）或增量 <c>mid=16</c> 载荷；无变更时返回 <c>null</c>。</summary>
    public static byte[]? BuildMid16Frame(OrderedMap data, TaskTracker tracker, bool fullSync)
    {
        if (fullSync) return BuildFullMid16(data);
        if (tracker.TouchedTasks.Count == 0 && tracker.TouchedCounts.Count == 0) return null;
        return Messages.BuildMid16(false,
            tracker.TouchedTasks.Order().Select(id => (Id: id, Status: TaskState.Status(data, id))),
            tracker.TouchedCounts.Order().Select(id => (Id: id, Count: TaskState.Count(data, id))),
            []);
    }
}
