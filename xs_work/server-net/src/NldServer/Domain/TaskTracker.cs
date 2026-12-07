using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 玩法事件 → 任务计数（<c>actorcfg_taskcount</c>）的路由器。
/// <para>
/// 客户端只认 <c>mid=16</c> 里 <c>counts</c> 的绝对值，不认服务端算出的「进度」，
/// 所以每次事件都必须落成 <c>taskCounts[countId]</c> 的增量，再由
/// <see cref="TaskService.EvaluateAll"/> 把达标任务推到「可领取」。
/// </para>
/// <para>
/// 匹配规则由配置决定：<c>CountDef.EventType</c> 指明该计数由哪类事件驱动，
/// <c>CountParam1/2/3</c> 是一组**筛选项**，0 表示「该项不限」。例如
/// <c>EV=8</c> 的 <c>10010</c> 是 <c>(2,1,0)</c>，即「每日 + FunctionType=1 的任务被领取」；
/// <c>5103310</c> 的 <c>(3,5,40003)</c> 则是「每周 + 战令 40003」。因此同一事件要按下标
/// 逐个传入参数，而不是只比第一个。
/// </para>
/// </summary>
public sealed class TaskTracker
{
    /// <summary>受影响的计数 id（供调用方组装 <c>mid=16</c> 增量）。</summary>
    public HashSet<long> TouchedCounts { get; } = [];

    /// <summary>状态发生变化的任务 id。</summary>
    public HashSet<long> TouchedTasks { get; } = [];

    /// <summary>本批事件是否真的改动了任何计数。</summary>
    public bool Changed => TouchedCounts.Count > 0 || TouchedTasks.Count > 0;

    internal void Reset()
    {
        TouchedCounts.Clear();
        TouchedTasks.Clear();
    }

    /// <summary>单次 <c>mid=179 Clt_G_TaskEventCount</c> 上报允许的最大增量上限。</summary>
    public const long MaxClientEventCountPerReport = 100;

    /// <summary>
    /// 把一次事件按配置分发到所有匹配的计数 id。
    /// <paramref name="p1"/>/<paramref name="p2"/>/<paramref name="p3"/> 对应
    /// <c>CountParam1/2/3</c>；配置侧为 0 表示该项不限。
    /// </summary>
    internal void Record(OrderedMap data, int eventType, long p1, long p2, long p3) =>
        Record(data, eventType, p1, p2, p3, 1);

    /// <summary>按数量 O(1) 累加的版本（扫荡、十连、批量击杀、道具发放）。</summary>
    internal void Record(OrderedMap data, int eventType, long p1, long p2, long p3, long amount)
    {
        if (amount <= 0) return;
        if (!TaskCfg.CountsByEvent.TryGetValue(eventType, out var defs) || defs.Length == 0) return;
        OrderedMap? counts = null;
        foreach (var def in defs)
        {
            if (def.Param1 != 0 && def.Param1 != p1) continue;
            if (def.Param2 != 0 && def.Param2 != p2) continue;
            if (def.Param3 != 0 && def.Param3 != p3) continue;
            counts ??= TaskState.CountsMap(data, create: true);
            AddCount(counts, def.Id, amount);
        }
    }

    private void AddCount(OrderedMap counts, long countId, long amount)
    {
        if (amount <= 0) return;
        var key = PlayerState.Key(countId);
        var current = counts.Int(key);
        if (current < 0) current = 0;
        var next = current > long.MaxValue - amount ? long.MaxValue : current + amount;
        counts[key] = next;
        TouchedCounts.Add(countId);
    }

    /// <summary>只带第一维参数的便捷入口（大多数事件只按一个参数筛选）。</summary>
    private void Record1(OrderedMap data, int eventType, long p1) => Record(data, eventType, p1, 0, 0);

    // ---- 具体玩法钩子 ----------------------------------------------------

    /// <summary><c>EV=0</c>：新游戏日的第一件事，全部 Login 计数 +1。</summary>
    public void OnLogin(OrderedMap data) => Record1(data, TaskCfg.EV_LOGIN, 0);

    /// <summary><c>EV=1</c>：发放了道具（按道具 id 与数量）。</summary>
    public void OnItemAdded(OrderedMap data, long itemId, long count)
    {
        if (count <= 0) return;
        Record(data, TaskCfg.EV_ITEM_ADD, itemId, 0, 0, count);
    }

    /// <summary><c>EV=2</c>：消耗了道具（按道具 id 与数量）。</summary>
    public void OnItemRemoved(OrderedMap data, long itemId, long count)
    {
        if (count <= 0) return;
        Record(data, TaskCfg.EV_ITEM_DEL, itemId, 0, 0, count);
    }

    /// <summary><c>EV=3</c>：主界面/副官互动（场景 0 = 主界面看板）。</summary>
    public void OnInteraction(OrderedMap data, long scene, long count) =>
        Record(data, TaskCfg.EV_CHARACTER_TALK, scene, 0, 0, count);

    /// <summary>
    /// 关卡通关：同时推进「按关卡 id」（<c>EV=4</c>）、「按章节类型」（<c>EV=5</c>）、
    /// 「任意关卡」（<c>EV=16</c>）与「主线困难」（<c>EV=6</c>）四类计数。
    /// </summary>
    public void OnLevelCleared(OrderedMap data, long levelId, long count = 1)
    {
        if (count <= 0) return;
        var chapterType = TaskCfg.ChapterTypeOf(levelId);
        var difficulty = TaskCfg.LevelDifficulty.GetValueOrDefault(levelId, 1);
        if (chapterType >= 0) Record(data, TaskCfg.EV_LEVEL_PASS, chapterType, 0, 0, count);
        Record(data, TaskCfg.EV_ALL_LEVEL_PASS, 0, 0, 0, count);
        if (levelId != 0) Record(data, TaskCfg.EV_FIXED_LEVEL_PASS, levelId, 0, 0, count);
        if (chapterType == 0 && difficulty == 2) Record(data, TaskCfg.EV_DIFF_LEVEL_PASS, difficulty, 0, 0, count);
    }

    /// <summary><c>EV=7</c>：动员（抽卡）次数。</summary>
    public void OnRaffle(OrderedMap data, long draws) => Record(data, TaskCfg.EV_RAFFLE, 0, 0, 0, draws);

    /// <summary>
    /// <c>EV=8</c>：领取任务奖励。三元组是
    /// <c>(TaskRefreshType, FunctionType, BattlePassId)</c>，配置里三列都可能参与筛选。
    /// </summary>
    public void OnTaskClaimed(OrderedMap data, int refreshType, int functionType, long battlePassId) =>
        Record(data, TaskCfg.EV_TASK_DONE, refreshType, functionType, battlePassId);

    /// <summary><c>EV=9</c>：角色升级（按提升的级数累计）。</summary>
    public void OnCharacterLevelUp(OrderedMap data, long levels) =>
        Record(data, TaskCfg.EV_CHARACTER_LEVEL_UP, 0, 0, 0, levels);

    /// <summary><c>EV=10</c>：角色突破。</summary>
    public void OnCharacterBreak(OrderedMap data, long count = 1) =>
        Record(data, TaskCfg.EV_CHARACTER_BREAK, 0, 0, 0, count);

    /// <summary><c>EV=11</c>：角色觉醒。</summary>
    public void OnCharacterAwaken(OrderedMap data, long count = 1) =>
        Record(data, TaskCfg.EV_CHARACTER_AWAKEN, 0, 0, 0, count);

        /// <summary><c>EV=12</c>：角色技能升级。</summary>
    public void OnCharacterSkillLevelUp(OrderedMap data, long count = 1) =>
        Record(data, TaskCfg.EV_CHARACTER_SKILL_LEVEL_UP, 0, 0, 0, count);

    /// <summary><c>EV=13</c>：研发载具（按本次新研发的载具数量累计）。</summary>
    public void OnVehicleUpgrade(OrderedMap data, long count = 1) =>
        Record(data, TaskCfg.EV_VEHICLE_UPGRADE, 0, 0, 0, count);

    /// <summary><c>EV=25</c>：研发载具部件（按本次新研发的部件数量累计）。</summary>
    public void OnVehicleComponentResearch(OrderedMap data, long count = 1) =>
        Record(data, TaskCfg.EV_VEHICLE_COMPONENT_RESEARCH, 0, 0, 0, count);

    /// <summary><c>EV=23</c>：送礼（好感礼物个数）。</summary>
    public void OnGift(OrderedMap data, long total) => Record(data, TaskCfg.EV_GIVE_GIFT, 0, 0, 0, total);

    /// <summary><c>EV=17</c>：用道具或钻石补回指挥点数（按恢复量累计）。</summary>
    public void OnStaminaRestored(OrderedMap data, long restored) =>
        Record(data, TaskCfg.EV_PURCHASE_STAMINA, 0, 0, 0, restored);

    /// <summary><c>EV=18</c>：装备勋章。</summary>
    public void OnMedalEquipped(OrderedMap data, long count = 1) =>
        Record(data, TaskCfg.EV_USE_MEDAL, 0, 0, 0, count);

    /// <summary><c>EV=19</c>：更换副官。</summary>
    public void OnPosterChanged(OrderedMap data, long count = 1) =>
        Record(data, TaskCfg.EV_CHANGE_ACTOR, 0, 0, 0, count);

    /// <summary><c>EV=21</c>：改名。</summary>
    public void OnNicknameChanged(OrderedMap data) => Record1(data, TaskCfg.EV_CHANGE_NICKNAME, 0);

    /// <summary><c>EV=22</c>：击杀怪物数。</summary>
    public void OnKillMonster(OrderedMap data, long kills) =>
        Record(data, TaskCfg.EV_SKILL_MONSTER, 0, 0, 0, kills);

    /// <summary><c>EV=31</c>：按职业击杀怪物数（来自 <c>Clt_G_ExitLevel.kill_count_by_job</c>）。</summary>
    public void OnKillMonsterByJob(OrderedMap data, long job, long kills)
    {
        if (kills <= 0) return;
        Record(data, TaskCfg.EV_KILL_MONSTER_BY_JOB, job, 0, 0, kills);
    }

    /// <summary><c>EV=26 / EV=27</c>：活动领奖（单档 / 全领）。</summary>
    public void OnActivityReward(OrderedMap data, long activityId, bool all)
    {
        if (all) Record(data, TaskCfg.EV_ACTIVITY_ALL_REWARD_CLAIM, 0, 0, 0);
        else Record(data, TaskCfg.EV_ACTIVITY_REWARD_CLAIM, activityId, 0, 0);
    }

    /// <summary><c>EV=30</c>：活动签到领奖（按活动 ID 或活动组 ID 匹配，如耀斑活动组 200）。</summary>
    public void OnActivitySign(OrderedMap data, long activityId, long groupId = 0, long count = 1)
    {
        if (count <= 0) return;
        if (!TaskCfg.CountsByEvent.TryGetValue(TaskCfg.EV_ACTIVITY_SIGN, out var defs) || defs.Length == 0) return;
        OrderedMap? counts = null;
        foreach (var def in defs)
        {
            var p1Match = def.Param1 == 0
                || (activityId > 0 && def.Param1 == activityId)
                || (groupId > 0 && def.Param1 == groupId);
            if (!p1Match || def.Param2 != 0 || def.Param3 != 0) continue;
            counts ??= TaskState.CountsMap(data, create: true);
            AddCount(counts, def.Id, count);
        }
    }

    /// <summary><c>EV=28</c>：进入/结算指定章节类型关卡。</summary>
    public void OnEnterLevelType(OrderedMap data, int chapterType, long count = 1)
    {
        if (chapterType < 0 || count <= 0) return;
        Record(data, TaskCfg.EV_ENTER_LEVEL_TYPE, chapterType, 0, 0, count);
    }

    /// <summary><c>EV=29</c>：商店购买（按商店关联活动 id 或商店 id 计次）。</summary>
    public void OnShopPurchase(OrderedMap data, long shopId, long activityId, long count = 1)
    {
        if (count <= 0) return;
        Record(data, TaskCfg.EV_SHOP_BUY, activityId != 0 ? activityId : shopId, 0, 0, count);
    }

    /// <summary><c>EV=20</c>：完成营地资源派遣领取。</summary>
    public void OnDispatchDone(OrderedMap data, long count = 1) =>
        Record(data, TaskCfg.EV_DISPATCH_DONE, 0, 0, 0, count);

    /// <summary><c>EV=32</c>：向好友赠送友情点。</summary>
    public void OnFriendGift(OrderedMap data, long count = 1)
    {
        if (count <= 0) return;
        Record(data, TaskCfg.EV_FRIEND_GIFT, 0, 0, 0, count);
    }

    /// <summary><c>EV=24 / EV=14</c>：参与 PVP 竞技场并在胜利时累计胜场。</summary>
    public void OnPvpBattle(OrderedMap data, bool isWin, long count = 1)
    {
        if (count <= 0) return;
        Record(data, TaskCfg.EV_PVP_JOIN, 0, 0, 0, count);
        if (isWin) Record(data, TaskCfg.EV_PVP_WIN, 0, 0, 0, count);
    }

    /// <summary>
    /// <c>mid=179 Clt_G_TaskEventCount</c> 受控路由：仅放行客户端可信的 UI/互动类无参事件白名单，
    /// 拦截服务端权威事件与越界 ID 以防刷计数或误入 <c>EV=3</c>。
    /// </summary>
    public bool OnClientEventCount(OrderedMap data, long eventId, long count)
    {
        var delta = Math.Clamp(count <= 0 ? 1 : count, 1, MaxClientEventCountPerReport);
        switch (eventId)
        {
            case TaskCfg.EV_CHARACTER_TALK:
                OnInteraction(data, 0, delta);
                return true;
            case TaskCfg.EV_USE_MEDAL:
                OnMedalEquipped(data, delta);
                return true;
            case TaskCfg.EV_CHANGE_ACTOR:
                OnPosterChanged(data, delta);
                return true;
            case TaskCfg.EV_CHANGE_NICKNAME:
                Record(data, TaskCfg.EV_CHANGE_NICKNAME, 0, 0, 0, delta);
                return true;
            default:
                return false;
        }
    }
}
