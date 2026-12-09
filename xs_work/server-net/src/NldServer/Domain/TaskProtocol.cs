using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 任务/战令/名片/功能锁的协议层：把 <c>mid=40/136/91/93/181/182/142/146/179/184/195/197</c>
/// 翻译成状态变更 + 应答帧序列。
/// <para>
/// 应答帧顺序遵循客户端 <c>MSG_G_Clt_OpResult.Execute</c> 的处理次序：
/// <c>mid=23</c>（奖励弹窗，source=9 表示任务来源）→ <c>mid=12</c>（背包刷新）
/// → <c>mid=15</c>（logic 增量）→ <c>mid=16</c>（任务增量）→ <c>mid=10</c>（OpResult）。
/// 顺序错了不会崩，但弹窗里的奖励会晚一帧出现，看起来像「点了没反应」。
/// </para>
/// </summary>
public sealed class TaskProtocol
{
    private readonly PlayerState _state;
    private readonly IMailSink _mail;
    private readonly IClock _clock;
    private readonly long _battlePassSeason;
    private readonly CultivationConfig? _cultivation;

    public Func<long, Messages.PlayerCardInfo?>? ExternalCardResolver { get; set; }

    public TaskProtocol(PlayerState state, IMailSink mail, IClock clock,
        long battlePassSeason = BattlePassService.CurrentSeason, CultivationConfig? cultivation = null,
        Func<long, Messages.PlayerCardInfo?>? externalCardResolver = null)
    {
        _state = state; _mail = mail; _clock = clock; _battlePassSeason = battlePassSeason;
        _cultivation = cultivation; ExternalCardResolver = externalCardResolver;
    }

    /// <summary>任务奖励的来源标识：<c>ItemSource.Task = 9</c>。</summary>
    public const long SRC_TASK = 9;

    /// <summary><c>7</c> = 七日挑战活动 id，<c>60002</c> 为个人剧情。</summary>
    public const long ACTIVITY_SEVEN_DAY = 10004;

    // =====================================================================
    // mid=40 / mid=136 领取
    // =====================================================================

    /// <summary><c>mid=40 Clt_G_TaskClaim</c>：领取单个任务。</summary>
    public GachaEngine.Message[] ClaimTask(long taskId, bool saveEnabled)
    {
        if (!saveEnabled) return Ack(40);
        var frames = StateAccess.Run(() =>
        {
            var data = _state.Data;
            var syncTracker = new TaskTracker();
            var sync = EnsureFresh(data, syncTracker);
            var outcome = TaskService.Claim(data, taskId, _clock.UtcNow, _battlePassSeason, _cultivation);
            if (outcome.ResultCode != 0)
                return BuildClaimRejectedFrames(data, sync, syncTracker, 40, outcome.ResultCode);

            MergeSyncTracker(data, syncTracker, outcome);
            _state.SaveUnderLock();
            return BuildClaimFrames(data, outcome, 40, sync.FullSyncNeeded);
        });
        return frames;
    }

    /// <summary>
    /// 判断 <c>mid=136 Clt_G_TaskClaimAll</c> 是否应路由到活动任务一键领取。
    /// <para>
    /// 客户端通过对象池复用同一个 <c>MSG_Clt_G_TaskClaimAll</c> 实例：
    /// <c>NetHelper.ClaimActivityTaskReward(taskType, activityId)</c> 写入 <c>f1=7/12</c>、<c>f2=activityId</c> 并清空 <c>f3</c>；
    /// <c>NetHelper.ClaimTaskRewards(taskType)</c> 只写 <c>f1=1/2/5/8..11</c> 并清空 <c>f3</c>，不会清零残留的 <c>f2</c>；
    /// <c>NetHelper.ClaimTaskRewrdsByMultipleType(list)</c> 只覆写非空 <c>f3</c>（如军旅成就 <c>[3,4]</c>），不会清零残留的 <c>f1</c> 与 <c>f2</c>。
    /// 因此仅当 <c>activityId != 0</c>、<c>taskTypes</c> 为空且 <c>taskType</c> 为活动类型（<c>0/7/12</c>）时才视为活动领奖。
    /// </para>
    /// </summary>
    public static bool IsActivityClaimRequest(long taskType, long activityId, IReadOnlyList<long> taskTypes) =>
        activityId != 0
        && taskTypes.Count == 0
        && taskType is 0 or TaskCfg.FT_ACTIVITY or TaskCfg.FT_STORY_ACTIVITY;

    /// <summary>
    /// <c>mid=136 Clt_G_TaskClaimAll</c>：按类型一键领取。
    /// <paramref name="taskTypes"/> 为空时退化为 <paramref name="taskType"/>，
    /// 再为空则领全部四类任务。
    /// </summary>
    public GachaEngine.Message[] ClaimAll(long taskType, long activityId, IReadOnlyList<long> taskTypes, bool saveEnabled)
    {
        if (!saveEnabled) return Ack(136);
        var frames = StateAccess.Run(() =>
        {
            var data = _state.Data;
            var syncTracker = new TaskTracker();
            var sync = EnsureFresh(data, syncTracker);

            // 七日挑战（activity_id=10004）仅在确实是活动领奖请求时走活动领奖，避免客户端复用池化消息导致残留 activityId 误劫持普通任务。
            if (IsActivityClaimRequest(taskType, activityId, taskTypes) && activityId == ACTIVITY_SEVEN_DAY)
                return ClaimSevenDay(data, 136, sync, syncTracker);

            var wanted = taskTypes.Count > 0 ? taskTypes : taskType != 0 ? [taskType] : [];
            var types = wanted.Select(x => (int)x).ToArray();
            var outcome = TaskService.ClaimAll(data, types, _clock.UtcNow, _battlePassSeason, _cultivation);
            if (outcome.ResultCode != 0)
                return BuildClaimRejectedFrames(data, sync, syncTracker, 136, outcome.ResultCode);

            MergeSyncTracker(data, syncTracker, outcome);
            _state.SaveUnderLock();
            return BuildClaimFrames(data, outcome, 136, sync.FullSyncNeeded);
        });
        return frames;
    }

    private GachaEngine.Message[] BuildClaimRejectedFrames(
        OrderedMap data, TaskService.SyncResult sync, TaskTracker syncTracker, int mid, int resultCode)
    {
        var frames = new List<GachaEngine.Message>();
        if (sync.Changed || syncTracker.Changed)
        {
            _state.SaveUnderLock();
            if (TaskService.BuildMid16Frame(data, syncTracker, sync.FullSyncNeeded) is { } m16)
                frames.Add(new(16, m16));
        }
        frames.Add(new(10, Messages.BuildMid10(mid, resultCode)));
        return frames.ToArray();
    }

    private static void MergeSyncTracker(OrderedMap data, TaskTracker syncTracker, TaskService.ClaimOutcome outcome)
    {
        foreach (var id in syncTracker.TouchedTasks.Order())
            if (!outcome.TaskDelta.Any(x => x.Id == id))
                outcome.TaskDelta.Add((id, TaskState.Status(data, id)));
        foreach (var id in syncTracker.TouchedCounts.Order())
            if (!outcome.CountDelta.Any(x => x.Id == id))
                outcome.CountDelta.Add((id, TaskState.Count(data, id)));
    }

    /// <summary>把一次领奖结果拼成帧序列；战令经验已在落盘前通过 <c>ApplyExpRewards</c> 计入，这里只同步 <c>mid=15</c>。</summary>
    private GachaEngine.Message[] BuildClaimFrames(OrderedMap data, TaskService.ClaimOutcome outcome, int mid, bool fullSync = false)
    {
        var frames = new List<GachaEngine.Message>();
        if (outcome.Rewards.Count > 0)
        {
            var merged = TaskService.Merge(outcome.Rewards);
            frames.Add(new(23, Messages.BuildMid23(SRC_TASK, mid,
                merged.Select(r => r.Id).ToArray(), merged.Select(r => r.Count).ToArray())));
        }
        if (data.Map("items").Count > 0) frames.Add(new(12, BuildItems(data)));
        if (outcome.AddedCharacters.Count > 0)
            frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), Convert.FromHexString((string)(data.Get("vehicles") ?? "")), 0, outcome.AddedCharacters.ToArray())));
        if (outcome.BattlePassUpdated)
        {
            var logic = data.Map("logic");
            frames.Add(new(15, Messages.BuildMid15(new OrderedMap
            {
                [PlayerState.Key(BattlePassService.L_WEEK_EXP)] = logic.Int(PlayerState.Key(BattlePassService.L_WEEK_EXP)),
                [PlayerState.Key(BattlePassService.L_SEASON)] = BattlePassService.ActiveSeason(data, _battlePassSeason),
                [PlayerState.Key(BattlePassService.L_LEVEL)] = BattlePassService.Level(data),
                [PlayerState.Key(BattlePassService.L_LEVEL_EXP)] = logic.Int(PlayerState.Key(BattlePassService.L_LEVEL_EXP))
            }, isAll: 0)));
        }
        if (fullSync)
            frames.Add(new(16, TaskService.BuildFullMid16(data)));
        else if (outcome.TaskDelta.Count > 0 || outcome.CountDelta.Count > 0 || outcome.ActivityDelta.Count > 0)
            frames.Add(new(16, Messages.BuildMid16(false, outcome.TaskDelta, outcome.CountDelta, outcome.ActivityDelta)));
        frames.Add(new(10, Messages.BuildMid10(mid)));
        return frames.ToArray();
    }

    // =====================================================================
    // mid=142 七日挑战
    // =====================================================================

    /// <summary>
    /// <c>mid=142 Clt_G_ActivityRequest</c>：领七日挑战的里程碑宝箱。
    /// 积分道具是 <c>1003</c>，档位阈值与奖励见 <c>actorcfg_activityltask</c>。
    /// </summary>
    private GachaEngine.Message[] ClaimSevenDay(OrderedMap data, int mid, TaskService.SyncResult sync, TaskTracker syncTracker)
    {
        var points = PlayerState.ItemCount(data, TaskCfg.ITEM_SEVEN_DAY_POINT);
        var index = TaskState.SevenDayIndex(data);
        var thresholds = SevenDayThresholds;
        var rewards = new List<(long Id, long Count)>();
        var claimed = index;
        while (claimed < thresholds.Length && points >= thresholds[claimed])
        {
            rewards.Add(SevenDayReward(claimed));
            claimed++;
        }
        if (rewards.Count == 0)
        {
            var idle = new List<GachaEngine.Message>();
            if (sync.Changed || syncTracker.Changed)
            {
                _state.SaveUnderLock();
                if (TaskService.BuildMid16Frame(data, syncTracker, sync.FullSyncNeeded) is { } m16)
                    idle.Add(new(16, m16));
            }
            idle.Add(new(10, Messages.BuildMid10(mid)));
            return idle.ToArray();
        }

        data[TaskState.KEY_SEVENDAY] = (long)claimed;
        ItemLedger.AddItems(data, rewards, track: true, tracker: syncTracker);
        TaskService.EvaluateAll(data, syncTracker, _battlePassSeason);
        _state.SaveUnderLock();

        var merged = TaskService.Merge(rewards);
        var frames = new List<GachaEngine.Message>
        {
            new(23, Messages.BuildMid23(SRC_TASK, ACTIVITY_SEVEN_DAY,
                merged.Select(r => r.Id).ToArray(), merged.Select(r => r.Count).ToArray())),
            new(12, BuildItems(data)),
            new(147, Messages.BuildMid147(false, [new Messages.ActorActivityInfo(ACTIVITY_SEVEN_DAY, 0, 0, 0, 0, claimed)])),
        };
        if (TaskService.BuildMid16Frame(data, syncTracker, sync.FullSyncNeeded) is { } delta16)
            frames.Add(new(16, delta16));
        frames.Add(new(10, Messages.BuildMid10(mid)));
        return frames.ToArray();
    }

    /// <summary>七日挑战档位阈值（<c>100..800</c>，与 <c>actorcfg_activityltask</c> 一致）。</summary>
    public static readonly long[] SevenDayThresholds = [100, 200, 300, 400, 500, 600, 700, 800];

    /// <summary>七日挑战各档奖励：金币 / 钻石 / 动员券交替，逐档递增。</summary>
    private static (long Id, long Count) SevenDayReward(int index) => index switch
    {
        0 => (ActorLevelTable.ItemGold, 20000),
        1 => (ActorLevelTable.ItemDiamond, 100),
        2 => (Consts.TICKET_ITEM, 5),
        3 => (ActorLevelTable.ItemHeroExp, 5000),
        4 => (ActorLevelTable.ItemStamina, 100),
        5 => (ActorLevelTable.ItemDiamond, 200),
        6 => (Consts.TICKET_ITEM, 10),
        _ => (ActorLevelTable.ItemGold, 50000)
    };

    // =====================================================================
    // mid=146 功能锁 / mid=179 换副官 / mid=184 互动
    // =====================================================================

    /// <summary><c>mid=146 Clt_G_SetLockStatus</c>：客户端的功能位掩码（<c>LogicID=26</c>）。</summary>
    public GachaEngine.Message[] SetLockStatus(long value, bool saveEnabled)
    {
        if (!saveEnabled) return Ack(146);
        var frames = StateAccess.Run(() =>
        {
            var data = _state.Data;
            var tracker = new TaskTracker();
            var sync = EnsureFresh(data, tracker);
            data.Map("logic")["26"] = value;
            _state.SaveUnderLock();
            var reply = new List<GachaEngine.Message>
            {
                new(15, Messages.BuildMid15(new OrderedMap { ["26"] = value }, isAll: 0))
            };
            if (TaskService.BuildMid16Frame(data, tracker, sync.FullSyncNeeded) is { } m16)
                reply.Add(new(16, m16));
            reply.Add(new(10, Messages.BuildMid10(146)));
            return reply.ToArray();
        });
        return frames;
    }

    /// <summary>
    /// <c>mid=179 Clt_G_TaskEventCount</c>：客户端上报的 UI/互动类事件计数。
    /// 仅放行客户端权威的无参互动事件白名单（3/18/19/21），防止未知或服务端权威事件污染计数。
    /// </summary>
    public GachaEngine.Message[] ReportEventCount(long eventId, long count, bool saveEnabled)
    {
        if (!saveEnabled) return Ack(179);
        var frames = StateAccess.Run(() =>
        {
            var data = _state.Data;
            var tracker = new TaskTracker();
            var sync = EnsureFresh(data, tracker, evaluate: false);
            var accepted = tracker.OnClientEventCount(data, eventId, count);
            if (accepted || sync.Changed)
            {
                TaskService.EvaluateAll(data, tracker, _battlePassSeason);
                _state.SaveUnderLock();
            }
            return BuildEventFrames(data, tracker, 179, sync.FullSyncNeeded);
        });
        return frames;
    }

    /// <summary><c>mid=184 Clt_G_Interaction</c>：主界面看板互动（<c>EV=3</c>）。</summary>
    public GachaEngine.Message[] Interaction(long scene, long count, bool saveEnabled)
    {
        if (!saveEnabled) return Ack(184);
        var frames = StateAccess.Run(() =>
        {
            var data = _state.Data;
            var tracker = new TaskTracker();
            var sync = EnsureFresh(data, tracker, evaluate: false);
            tracker.OnInteraction(data, scene, count <= 0 ? 1 : count);
            TaskService.EvaluateAll(data, tracker, _battlePassSeason);
            _state.SaveUnderLock();
            return BuildEventFrames(data, tracker, 184, sync.FullSyncNeeded);
        });
        return frames;
    }

    /// <summary>事件类请求的应答：只在真的有变化（或跨周期重置）时下发 <c>mid=16</c>。</summary>
    private static GachaEngine.Message[] BuildEventFrames(OrderedMap data, TaskTracker tracker, int mid, bool fullSync = false)
    {
        var frames = new List<GachaEngine.Message>();
        if (TaskService.BuildMid16Frame(data, tracker, fullSync) is { } m16)
            frames.Add(new(16, m16));
        frames.Add(new(10, Messages.BuildMid10(mid)));
        return frames.ToArray();
    }

    // =====================================================================
    // mid=195 / mid=197 名片
    // =====================================================================

    /// <summary>
    /// <c>mid=195 Clt_G_PlayerCard</c>：返回自己（或指定玩家）的名片与勋章墙。
    /// 这是纯读请求，不写存档，因此不受 <c>--save</c> 影响。
    /// </summary>
    public GachaEngine.Message[] PlayerCard(long actorId)
    {
        var ownCard = StateAccess.Run<Messages.PlayerCardInfo?>(() =>
        {
            var data = _state.Data;
            var own = actorId == 0 || actorId == data.Map("props").Int("1");
            if (!own && ExternalCardResolver is not null)
                return null;

            var props = data.Map("props");
            var sprops = data.Map("sprops");
            var wall = new List<long>();
            if (own)
                for (var slot = 1; slot <= 20; slot++)
                    wall.Add(TaskState.MedalAt(data, slot));
            var assistVehicleId = own ? props.Int(PlayerState.Key(Consts.PROP_ASSIST_VEHICLE_ID)) : 0L;
            var assistVehicleRaw = assistVehicleId > 0 ? PlayerState.FindVehicleRaw(data, assistVehicleId) : null;
            var collectedVehicleCount = own ? PlayerState.DistinctVehicleCount(data) : 0L;
            return new Messages.PlayerCardInfo(
                Result: 0,
                ActorId: props.Int("1"),
                Nickname: J.Str(sprops.Get("2", "")),
                Level: props.Int("8", ActorLevelTable.MinLevel),
                HeadIcon: props.Int(PlayerState.Key(Consts.PROP_HEADICON)),
                Avatar: props.Int("13"),
                IsOnline: true,
                BackgroundId: props.Int(PlayerState.Key(Consts.P_BACKGROUND)),
                MaxMainLevelId: MaxMainLevelId(data),
                CollectedMedalCount: own ? CountOwnedMedals(data) : 0,
                MedalWall: wall,
                AssistVehicle: assistVehicleRaw,
                CollectedVehicleCount: collectedVehicleCount,
                CollectedCharacterCount: own ? data.Map("chars").Count : 0);
        });
        if (ownCard is not null)
            return new GachaEngine.Message[] { new(196, Messages.BuildMid196(ownCard)) };

        var external = ExternalCardResolver?.Invoke(actorId);
        if (external is not null)
            return new GachaEngine.Message[] { new(196, Messages.BuildMid196(external)) };

        var errCard = new Messages.PlayerCardInfo(Consts.OP_FRIEND_PARAM_ERROR, actorId, "", 0, 0, 0, false, 0, 0, 0, []);
        return new GachaEngine.Message[] { new(196, Messages.BuildMid196(errCard)) };
    }

    /// <summary><c>mid=197 Clt_G_SetPlayerCard</c>：保存名片背景（<c>props["23"]</c>）。</summary>
    public GachaEngine.Message[] SetPlayerCard(long backgroundId, bool saveEnabled)
    {
        if (!saveEnabled) return Ack(197);
        var frames = StateAccess.Run(() =>
        {
            var data = _state.Data;
            data.Map("props")[PlayerState.Key(Consts.P_BACKGROUND)] = backgroundId;
            _state.SaveUnderLock();
            var props = new OrderedMap { [PlayerState.Key(Consts.P_BACKGROUND)] = backgroundId };
            var sprops = new OrderedMap();
            return new GachaEngine.Message[]
            {
                new(11, Messages.BuildMid11(props, sprops, isAll: 0)),
                new(10, Messages.BuildMid10(197))
            };
        });
        return frames;
    }

    internal static long CountOwnedMedals(OrderedMap data)
    {
        long count = 0;
        foreach (var medal in TaskCfg.MedalItems)
            if (PlayerState.ItemCount(data, medal) > 0) count++;
        return count;
    }

    internal static long MaxMainLevelId(OrderedMap data)
    {
        long max = 0;
        var levels = data.Map("levels");
        foreach (var key in levels.Keys)
        {
            if (!long.TryParse(key, out var id)) continue;
            if (levels.Get(key) is List<object?> rec && (rec.Count == 0 || !J.Truth(rec[0]))) continue;
            var chType = StageData.TryGetChapterForLevel(id, out var ch) ? ch.Type : TaskCfg.ChapterTypeOf(id);
            if (chType != 0) continue;
            if (max == 0 || id > max) max = id;
        }
        return max;
    }

    // =====================================================================
    // 公共工具
    // =====================================================================

    /// <summary>任务请求前先做一次惰性启用/跨日跨周重置/当日登录计次。</summary>
    private TaskService.SyncResult EnsureFresh(OrderedMap data, TaskTracker tracker, bool evaluate = true) =>
        TaskService.EnsureSynced(data, _mail, _clock.UtcNow, _clock.UnixSeconds, tracker, _battlePassSeason, evaluate);

    /// <summary>带勋章槽位与红点状态的背包帧。</summary>
    public byte[] BuildItems(OrderedMap data) =>
        Messages.BuildMid12ForState(data);

    private static GachaEngine.Message[] Ack(int mid) => [new(10, Messages.BuildMid10(mid))];
}
