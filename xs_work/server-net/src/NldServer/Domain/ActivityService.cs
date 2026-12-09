using System.Collections.Frozen;
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 活动系统权威领域服务：统一承载全部 14 种 <see cref="ActivityType"/> 的生命周期管理、
/// <c>mid=147</c> 登录全量/增量同步、<c>mid=142</c> 活动领奖、<c>mid=136</c> 活动任务一键领取、
/// <c>mid=193/194</c> 活动排行榜，以及关卡双倍掉落/好感度加成/折扣抽卡的运行时查询。
/// </summary>
public sealed class ActivityService
{
    public const long DefaultWindowSpanSeconds = 30L * 86400;

    private readonly PlayerState _state;
    private readonly ActivityConfig _config;
    private readonly ShopConfig _shopConfig;
    private readonly CultivationConfig _cultivation;
    private readonly IMailSink _mail;
    private readonly IClock _clock;
    private readonly long _battlePassSeason;

    public ActivityService(
        PlayerState state,
        ActivityConfig config,
        ShopConfig shopConfig,
        CultivationConfig cultivation,
        IMailSink mail,
        IClock clock,
        long battlePassSeason = BattlePassService.CurrentSeason)
    {
        _state = state;
        _config = config;
        _shopConfig = shopConfig;
        _cultivation = cultivation;
        _mail = mail;
        _clock = clock;
        _battlePassSeason = battlePassSeason;
    }

    // =====================================================================
    // 登录生命周期同步 & mid=147 构建
    // =====================================================================

    /// <summary>
    /// 登录预处理：初始化/续期活动时间窗、同步每日签到登录天数（<c>05:00 UTC+8</c>）、
    /// 同步首充状态与商店关联起始时间。调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public bool PrepareLogin(OrderedMap data, DateTimeOffset utcNow, long nowSec, long battlePassSeason)
    {
        var changed = false;
        var dayKey = GameClock.DayKey(utcNow);
        var dayStart = GameClock.DayWindowUnix(utcNow).Start;

        foreach (var actId in _config.ResolveEnabledIds(battlePassSeason))
        {
            if (!ActivityData.Activities.TryGetValue(actId, out var def)) continue;

            var existing = ActivityState.GetWindow(data, actId);
            var (start, end, status) = ResolveWindow(data, def, existing, dayStart, nowSec);
            var renewedExpired = existing is { EndTime: > 0 } exWin
                && exWin.EndTime <= nowSec
                && def.BornDayCount == 0
                && !_config.WindowOverrides.ContainsKey(actId)
                && status == ActivityData.StatusRunning
                && (end == 0 || end > nowSec);

            if (def.Type == ActivityType.GoodsShow && ActivityData.GoodsShows.TryGetValue(def.ConfigId, out var gs))
            {
                var allDone = gs.PurchaseList.Length > 0 && gs.PurchaseList.All(id => ShopState.PurchasedCount(data, id) >= 1);
                status = allDone ? ActivityData.StatusDone : ActivityData.StatusRunning;
            }

            if (existing is null || existing.Value.StartTime != start || existing.Value.EndTime != end || existing.Value.Status != status)
            {
                ActivityState.SetWindow(data, actId, start, end, status);
                changed = true;
            }

            if (renewedExpired)
            {
                // 续期新轮次活动时重置签到/里程碑状态，避免上一轮满签导致新轮次永远报 520001
                if (def.Type == ActivityType.Sign)
                    ActivityState.SetSign(data, actId, 0, 1, dayKey);
                else if (def.Type == ActivityType.Task)
                    ActivityState.SetTaskRewardIndex(data, actId, 0);
                changed = true;
            }

            if (ShopState.IsActive(data) && start > 0 && ShopState.ActivityStartTime(data, actId) != start)
            {
                ShopState.SetActivityStartTime(data, actId, start);
                changed = true;
            }

            if (def.Type == ActivityType.Sign && status == ActivityData.StatusRunning && start <= nowSec && (end == 0 || end > nowSec))
            {
                var sign = ActivityState.GetSign(data, actId);
                var maxDays = ActivityData.Signs.TryGetValue(def.ConfigId, out var signDef) ? signDef.DayRewards.Count : 7;
                if (sign.LastDayKey != dayKey)
                {
                    var nextLoginDay = Math.Min(maxDays, Math.Max(1L, sign.LoginDay + 1));
                    ActivityState.SetSign(data, actId, sign.SignDay, nextLoginDay, dayKey);
                    changed = true;
                }
            }

            if (def.Type == ActivityType.Task)
            {
                var idx = ActivityState.GetTaskRewardIndex(data, actId);
                if (actId == TaskProtocol.ACTIVITY_SEVEN_DAY && idx > 0 && !ActivityState.IsActive(data))
                {
                    ActivityState.SetTaskRewardIndex(data, actId, idx);
                    changed = true;
                }
            }
        }

        return changed;
    }

    private (long Start, long End, long Status) ResolveWindow(
        OrderedMap data,
        ActivityData.ActivityDef def,
        ActivityState.WindowRecord? existing,
        long dayStart,
        long nowSec)
    {
        if (_config.WindowOverrides.TryGetValue(def.Id, out var ov))
            return (ov.StartTime, ov.EndTime, ov.Status);

        if (def.BornDayCount > 0)
        {
            if (existing is { StartTime: > 0, EndTime: > 0 } ex)
            {
                var expired = ex.EndTime <= nowSec;
                return (ex.StartTime, ex.EndTime, expired ? ActivityData.StatusNone : (ex.Status == 0 ? ActivityData.StatusRunning : ex.Status));
            }
            var bornStart = data.Map("props").Int(PlayerState.Key(Consts.PROP_CREATETIME));
            if (bornStart <= 0 || bornStart > nowSec) bornStart = dayStart;
            var bornEnd = bornStart + def.BornDayCount * 86400L;
            return (bornStart, bornEnd, bornEnd > nowSec ? ActivityData.StatusRunning : ActivityData.StatusNone);
        }

        if (existing is { StartTime: > 0, EndTime: > 0 } cur)
        {
            if (cur.EndTime > nowSec)
                return (cur.StartTime, cur.EndTime, cur.Status == 0 ? ActivityData.StatusRunning : cur.Status);
            var span = Math.Max(DefaultWindowSpanSeconds, cur.EndTime - cur.StartTime);
            var newStart = dayStart;
            return (newStart, newStart + span, ActivityData.StatusRunning);
        }

        if (ActivityData.Schedules.TryGetValue(def.Id, out var sched))
        {
            if (sched.TimeType == ActivityTimeType.Permanent)
                return (0L, 0L, ActivityData.StatusRunning);
            if (sched.TimeType == ActivityTimeType.Schedule && sched.EndUnix > nowSec)
                return (sched.StartUnix, sched.EndUnix, ActivityData.StatusRunning);
            if (sched.TimeType == ActivityTimeType.Schedule && sched.EndUnix > 0)
            {
                var span = Math.Max(DefaultWindowSpanSeconds, sched.EndUnix - sched.StartUnix);
                return (dayStart, dayStart + span, ActivityData.StatusRunning);
            }
        }

        return (dayStart, dayStart + DefaultWindowSpanSeconds, ActivityData.StatusRunning);
    }

    /// <summary>
    /// 基于存档内全部启用活动重建登录全量 <c>mid=147 G_Clt_ActorActivity</c>，
    /// 保留官方回放里的排序，修复 <c>f5 MSG_ActivitySign</c> 编码并补充未上榜的活动（如耀斑组、边防支援、个人剧情）。
    /// </summary>
    public byte[] BuildLoginMid147(OrderedMap data, byte[] replayBody, long nowSec, long battlePassSeason, Log? log = null)
    {
        var enabled = _config.ResolveEnabledIds(battlePassSeason);
        var order = new List<long>();
        foreach (var f in Wire.Walk(replayBody))
        {
            if (f.Number != 2 || f.Type != 2) continue;
            var pairs = Messages.ParsePairs(f.Bytes);
            var id = (long)Messages.Number(pairs, 1);
            if (id != 0 && !_config.DisabledIds.Contains(id) && !order.Contains(id))
                order.Add(id);
        }
        foreach (var id in enabled)
            if (!order.Contains(id))
                order.Add(id);

        var list = new List<Messages.ActorActivityInfo>(order.Count);
        var renewed = new List<string>();
        foreach (var id in order)
        {
            var win = ActivityState.GetWindow(data, id);
            if (win is null && !ActivityData.Activities.ContainsKey(id))
                continue;
            var start = win?.StartTime ?? 0L;
            var end = win?.EndTime ?? 0L;
            var status = win?.Status ?? ActivityData.StatusRunning;
            if (ActivityData.Activities.TryGetValue(id, out var d) && d.BornDayCount > 0 && !_config.WindowOverrides.ContainsKey(id)
                && (status != ActivityData.StatusRunning || (end > 0 && end <= nowSec)))
            {
                continue;
            }
            if (end != 0 && end <= nowSec && (d is null || (d.BornDayCount == 0 && !_config.WindowOverrides.ContainsKey(id))))
            {
                start = nowSec - 86400;
                end = start + DefaultWindowSpanSeconds;
                status = ActivityData.StatusRunning;
                ActivityState.SetWindow(data, id, start, end, status);
                renewed.Add($"{id}->{end}");
            }

            list.Add(BuildInfo(data, id, start, end, status));
        }

        if (renewed.Count > 0)
            log?.Write($"  [activity] renewed {renewed.Count} window(s): {string.Join(", ", renewed)}");

        return Messages.BuildMid147(true, list);
    }

    private static Messages.ActorActivityInfo BuildInfo(OrderedMap data, long activityId, long start, long end, long status)
    {
        if (!ActivityData.Activities.TryGetValue(activityId, out var def))
            return new(activityId, start, end, status, 0, 0);

        if (def.Type == ActivityType.Sign)
        {
            var sign = ActivityState.GetSign(data, activityId);
            return new(activityId, start, end, status, 0, 0,
                HasSign: true, SignDay: sign.SignDay, LoginDay: Math.Max(1, sign.LoginDay));
        }

        if (def.Type == ActivityType.Task)
        {
            var idx = ActivityState.GetTaskRewardIndex(data, activityId);
            return new(activityId, start, end, status, 0, idx, HasTask: true);
        }

        return new(activityId, start, end, status, 0, 0);
    }

    // =====================================================================
    // mid=142 Clt_G_ActivityRequest（签到 / 里程碑）
    // =====================================================================

    public GachaEngine.Message[] HandleActivityRequest(long activityId, long param, bool saveEnabled)
    {
        if (!saveEnabled) return [new(10, Messages.BuildMid10(142))];

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            var tracker = new TaskTracker();
            var sync = TaskService.EnsureSynced(data, _mail, _clock.UtcNow, _clock.UnixSeconds, tracker, _battlePassSeason, evaluate: false);

            if (!ActivityData.Activities.TryGetValue(activityId, out var def))
            {
                if (sync.Changed || tracker.Changed) _state.SaveUnderLock();
                return BuildRejectedFrames(data, sync, tracker, 142, Consts.OP_ACTIVITY_NOT_EXIST);
            }

            var nowSec = _clock.UnixSeconds;
            if (!IsActivityRunning(data, activityId, nowSec))
            {
                if (sync.Changed || tracker.Changed) _state.SaveUnderLock();
                return BuildRejectedFrames(data, sync, tracker, 142, Consts.OP_ACTIVITY_NOT_RUNNING);
            }

            if (def.Type == ActivityType.Sign)
                return HandleSignClaim(data, def, sync, tracker);

            if (def.Type == ActivityType.Task)
                return HandleTaskMilestoneClaim(data, def, 142, sync, tracker);

            return BuildRejectedFrames(data, sync, tracker, 142, Consts.OP_ACTIVITY_NO_REWARD);
        });
    }

    private GachaEngine.Message[] HandleSignClaim(
        OrderedMap data,
        ActivityData.ActivityDef def,
        TaskService.SyncResult sync,
        TaskTracker tracker)
    {
        if (!ActivityData.Signs.TryGetValue(def.ConfigId, out var signDef))
            return BuildRejectedFrames(data, sync, tracker, 142, Consts.OP_ACTIVITY_SCHEMA_ERROR);

        var dayKey = GameClock.DayKey(_clock.UtcNow);
        var sign = ActivityState.GetSign(data, def.Id);
        var loginDay = sign.LastDayKey != dayKey
            ? Math.Min(signDef.DayRewards.Count, sign.LoginDay + 1)
            : Math.Max(1L, sign.LoginDay);

        if (sign.SignDay >= signDef.DayRewards.Count)
            return BuildRejectedFrames(data, sync, tracker, 142, Consts.OP_ACTIVITY_SIGN_NO_MORE);
        if (sign.SignDay >= loginDay)
            return BuildRejectedFrames(data, sync, tracker, 142, Consts.OP_ACTIVITY_SIGN_NO_VALID);

        var dayIdx = (int)sign.SignDay;
        var dayRewards = signDef.DayRewards[dayIdx];
        if (dayRewards.Count == 0)
            return BuildRejectedFrames(data, sync, tracker, 142, Consts.OP_ACTIVITY_SCHEMA_ERROR);

        var (displayRewards, addedChars) = GrantActivityRewards(data, dayRewards, tracker);
        var nextSignDay = sign.SignDay + 1;
        ActivityState.SetSign(data, def.Id, nextSignDay, loginDay, dayKey);

        tracker.OnActivitySign(data, def.Id, def.GroupId);
        TaskService.EvaluateAll(data, tracker, _battlePassSeason);
        _state.SaveUnderLock();

        var win = ActivityState.GetWindow(data, def.Id);
        var actInfo = new Messages.ActorActivityInfo(
            def.Id, win?.StartTime ?? 0, win?.EndTime ?? 0, win?.Status ?? ActivityData.StatusRunning,
            0, 0, HasSign: true, SignDay: nextSignDay, LoginDay: loginDay);

        return BuildGrantFrames(data, 142, Consts.SRC_ACTIVITY, def.Id, displayRewards, addedChars, actInfo, sync, tracker);
    }

    private GachaEngine.Message[] HandleTaskMilestoneClaim(
        OrderedMap data,
        ActivityData.ActivityDef def,
        int mid,
        TaskService.SyncResult sync,
        TaskTracker tracker)
    {
        if (!ActivityData.Tasks.TryGetValue(def.ConfigId, out var taskDef)
            || taskDef.ScoreItem <= 0
            || taskDef.ScoreLevels.Length == 0)
        {
            return BuildRejectedFrames(data, sync, tracker, mid, Consts.OP_ACTIVITY_NO_REWARD);
        }

        var points = PlayerState.ItemCount(data, taskDef.ScoreItem);
        var claimed = ActivityState.GetTaskRewardIndex(data, def.Id);
        var toGrant = new List<(long Id, long Count)>();

        while (claimed < taskDef.ScoreLevels.Length && claimed < taskDef.ScoreRewards.Length && points >= taskDef.ScoreLevels[claimed])
        {
            toGrant.Add(taskDef.ScoreRewards[claimed]);
            claimed++;
        }

        if (toGrant.Count == 0)
            return BuildRejectedFrames(data, sync, tracker, mid, Consts.OP_ACTIVITY_NO_REWARD);

        ActivityState.SetTaskRewardIndex(data, def.Id, claimed);
        var (displayRewards, addedChars) = GrantActivityRewards(data, toGrant, tracker);
        tracker.OnActivityReward(data, def.Id, all: false);
        TaskService.EvaluateAll(data, tracker, _battlePassSeason);
        _state.SaveUnderLock();

        var win = ActivityState.GetWindow(data, def.Id);
        var actInfo = new Messages.ActorActivityInfo(
            def.Id, win?.StartTime ?? 0, win?.EndTime ?? 0, win?.Status ?? ActivityData.StatusRunning,
            0, claimed, HasTask: true);

        return BuildGrantFrames(data, mid, Consts.SRC_TASK, def.Id, displayRewards, addedChars, actInfo, sync, tracker);
    }

    // =====================================================================
    // mid=136 Clt_G_TaskClaimAll（带 activity_id 的活动任务一键领取）
    // =====================================================================

    public GachaEngine.Message[] ClaimActivityTasks(long activityId, bool saveEnabled)
    {
        if (!saveEnabled) return [new(10, Messages.BuildMid10(136))];

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            var tracker = new TaskTracker();
            var sync = TaskService.EnsureSynced(data, _mail, _clock.UtcNow, _clock.UnixSeconds, tracker, _battlePassSeason, evaluate: false);

            if (!ActivityData.Activities.TryGetValue(activityId, out var def))
                return BuildRejectedFrames(data, sync, tracker, 136, Consts.OP_ACTIVITY_NOT_EXIST);
            if (!IsActivityRunning(data, activityId, _clock.UnixSeconds))
                return BuildRejectedFrames(data, sync, tracker, 136, Consts.OP_ACTIVITY_NOT_RUNNING);

            if (!ActivityData.Tasks.TryGetValue(def.ConfigId, out var taskDef))
                return BuildRejectedFrames(data, sync, tracker, 136, Consts.OP_ACTIVITY_NO_REWARD);

            var outcome = TaskService.ClaimByIds(data, taskDef.TaskIds, _clock.UtcNow, _battlePassSeason, _cultivation);
            if (outcome.ResultCode == 0)
            {
                tracker.OnActivityReward(data, activityId, all: true);
                TaskService.EvaluateAll(data, tracker, _battlePassSeason);
                MergeSyncTracker(data, tracker, outcome);
                _state.SaveUnderLock();
                return BuildTaskClaimFrames(data, outcome, 136, sync.FullSyncNeeded);
            }

            // 兼容旧客户端用 mid=136(activity_id=10004) 领七日挑战里程碑宝箱的路径
            if (activityId == TaskProtocol.ACTIVITY_SEVEN_DAY && taskDef.ScoreItem > 0)
                return HandleTaskMilestoneClaim(data, def, 136, sync, tracker);

            return BuildRejectedFrames(data, sync, tracker, 136, Consts.OP_ACTIVITY_NO_REWARD);
        });
    }

    // =====================================================================
    // mid=193 Clt_Mg_ActivityRank -> mid=194 Mg_Clt_ActivityRankData
    // =====================================================================

    public GachaEngine.Message[] GetActivityRank(Messages.ActivityRankReq req, bool saveEnabled)
    {
        _ = saveEnabled;
        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            var actId = req.ActivityId;
            if (actId <= 0 || !ActivityData.Activities.ContainsKey(actId))
            {
                return new GachaEngine.Message[]
                {
                    new(194, Messages.BuildMid194ActivityRankData(actId, [], 0, 0, 0)),
                    new(10, Messages.BuildMid10(193, Consts.OP_ACTIVITY_NOT_EXIST))
                };
            }

            var props = data.Map("props");
            var sprops = data.Map("sprops");
            var actorId = props.Int(PlayerState.Key(Consts.PROP_ACTORID), 17179171);
            if (actorId <= 0) actorId = 17179171;
            var nickname = J.Str(sprops.Get(PlayerState.Key(Consts.PROP_NICKNAME), "指挥官"));
            if (nickname.Length == 0) nickname = "指挥官";
            var headIcon = props.Int(PlayerState.Key(Consts.PROP_HEADICON), 1004);
            var avatar = props.Int(PlayerState.Key(Consts.P_AVATAR), 100001);
            var level = Math.Max(1L, props.Int(PlayerState.Key(Consts.P_LEVEL), 1));
            var myScore = ActivityState.GetRankScore(data, actId);

            var all = new List<(long ActorId, string Nickname, long Score, long HeadIcon, long Avatar, long Level)>();
            if (_config.RankSeeds.TryGetValue(actId, out var seeds))
            {
                foreach (var s in seeds)
                    if (s.ActorId != actorId)
                        all.Add((s.ActorId, s.Nickname, s.Score, s.HeadIcon, s.Avatar, s.Level));
            }
            all.Add((actorId, nickname, myScore, headIcon, avatar, level));

            var sorted = all
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.ActorId)
                .ToList();

            var ranked = new List<Messages.ActivityRankEntry>(sorted.Count);
            long myRank = 0;
            for (var i = 0; i < sorted.Count; i++)
            {
                var row = sorted[i];
                var rank = i + 1L;
                if (row.ActorId == actorId) myRank = rank;
                ranked.Add(new Messages.ActivityRankEntry(row.ActorId, row.Nickname, row.Score, rank, row.HeadIcon, row.Avatar, row.Level));
            }

            var offset = (int)Math.Clamp(req.Offset, 0, ranked.Count);
            var limit = req.Count <= 0 ? 50 : (int)Math.Min(req.Count, 100);
            var page = ranked.Skip(offset).Take(limit).ToArray();

            return new GachaEngine.Message[]
            {
                new(194, Messages.BuildMid194ActivityRankData(actId, page, myScore, myRank, ranked.Count)),
                new(10, Messages.BuildMid10(193))
            };
        });
    }

    // =====================================================================
    // 运行时查询与玩法钩子（LevelBonus / LikelyBonus / GachaDiscount / 排行积分）
    // =====================================================================

    public bool IsActivityRunning(OrderedMap data, long activityId, long nowSec)
    {
        if (activityId <= 0 || _config.DisabledIds.Contains(activityId))
            return false;

        if (_config.WindowOverrides.TryGetValue(activityId, out var ov))
            return ov.Status == ActivityData.StatusRunning && (ov.StartTime == 0 || nowSec >= ov.StartTime) && (ov.EndTime == 0 || nowSec < ov.EndTime);

        if (ActivityState.GetWindow(data, activityId) is { } win)
            return win.Status == ActivityData.StatusRunning && (win.StartTime == 0 || nowSec >= win.StartTime) && (win.EndTime == 0 || nowSec < win.EndTime);

        if (!_config.ResolveEnabledIds(_battlePassSeason).Contains(activityId))
            return false;

        // 尚未经 PrepareLogin 建窗时（如离线脚本/单测直接发请求）：
        // ActorBorn 仍须严格校验建号时间 + BornDayCount；其余启用活动按运行中放行。
        if (ActivityData.Activities.TryGetValue(activityId, out var def) && def.BornDayCount > 0)
        {
            var bornStart = data.Map("props").Int(PlayerState.Key(Consts.PROP_CREATETIME));
            if (bornStart > 0 && bornStart <= nowSec && bornStart + def.BornDayCount * 86400L <= nowSec)
                return false;
        }
        return true;
    }

    public long GetActivityStartTime(OrderedMap data, long activityId) =>
        ActivityState.GetStartTime(data, activityId);

    /// <summary>
    /// 查询当前对指定章节类型生效的关卡掉落倍率加成（<see cref="ActivityType.LevelBonus"/>，如 10002 双倍掉落）。
    /// </summary>
    public (int Multiplier, FrozenSet<long> Exclusions) GetLevelDropBonus(OrderedMap data, int chapterType, long nowSec)
    {
        // 未经过登录初始化活动窗且未显式加载 activities.json 时，不被动干扰未触碰活动的基线扫荡/掉落
        if (!_config.IsLoadedFromFile && !ActivityState.IsActive(data))
            return (1, FrozenSet<long>.Empty);

        var bestMul = 1;
        HashSet<long>? exclusions = null;
        foreach (var (actId, bonusDef) in ActivityData.LevelBonuses)
        {
            if (!IsActivityRunning(data, actId, nowSec)) continue;
            if (bonusDef.LevelTypes.Length > 0 && !bonusDef.LevelTypes.Contains(chapterType)) continue;
            if (bonusDef.Bonus > bestMul) bestMul = bonusDef.Bonus;
            if (bonusDef.ExclusionItems.Count > 0)
            {
                exclusions ??= [];
                foreach (var ex in bonusDef.ExclusionItems) exclusions.Add(ex);
            }
        }
        return (bestMul, exclusions is null ? FrozenSet<long>.Empty : exclusions.ToFrozenSet());
    }

    /// <summary>
    /// 查询指定章节类型与出战角色当前生效的战斗好感度倍率（<see cref="ActivityType.LikelyBonus"/>）。
    /// </summary>
    public double GetLikelyBonusMultiplier(OrderedMap data, int chapterType, long roleId, long nowSec)
    {
        var best = 1.0;
        foreach (var (actId, bonusDef) in _config.LikelyBonuses)
        {
            if (!IsActivityRunning(data, actId, nowSec)) continue;
            if (bonusDef.LevelTypes.Length > 0 && !bonusDef.LevelTypes.Contains(chapterType)) continue;
            if (bonusDef.CharacterIds.Count > 0 && !bonusDef.CharacterIds.Contains(roleId)) continue;
            if (bonusDef.Bonus > best) best = bonusDef.Bonus;
        }
        return best;
    }

    /// <summary>
    /// 校验折扣抽卡（<see cref="ActivityType.GachaDiscount"/>）并解析折扣规则。
    /// </summary>
    public bool TryResolveGachaDiscount(
        OrderedMap data,
        long gachaId,
        long nowSec,
        out ActivityData.ActivityGachaDiscountDef? discount,
        out int errorCode)
    {
        if (!_config.GachaDiscountsByPool.TryGetValue(gachaId, out discount))
        {
            errorCode = Consts.OP_RAFFLE_NO_DISCOUNT;
            return false;
        }
        if (discount.CostItemId <= 0 || discount.CostItemCount <= 0)
        {
            errorCode = Consts.OP_RAFFLE_DISCOUNT_CFG_NOT_EXIST;
            return false;
        }
        if (!IsActivityRunning(data, discount.Id, nowSec))
        {
            errorCode = Consts.OP_RAFFLE_DISCOUNT_NOT_OPEN;
            return false;
        }
        errorCode = Consts.OP_OK;
        return true;
    }

    /// <summary>
    /// 通关或扫荡活动关卡时，向关联的活动（含其父级组总览活动）累计排行榜积分。
    /// </summary>
    public void RecordActivityProgressOnLevelClear(OrderedMap data, long levelId, int starsCount, long runCount = 1)
    {
        if (levelId <= 0 || runCount <= 0) return;

        long actId = 0;
        if (ActivityData.LevelToActivity.TryGetValue(levelId, out var byLv))
            actId = byLv;
        else if (StageData.TryGetChapterForLevel(levelId, out var ch))
        {
            if (ch.ActivityId > 0) actId = ch.ActivityId;
            else if (ActivityData.ChapterToActivity.TryGetValue(ch.Id, out var byCh)) actId = byCh;
        }
        if (actId <= 0) return;

        var delta = checked((100L + Math.Max(0, starsCount) * 50L) * runCount);
        ActivityState.AddRankScore(data, actId, delta);

        // 若子活动属于某个活动组（例如 20002 -> 组 200 -> 总览 20100），同步向组总览累计积分
        if (ActivityData.Activities.TryGetValue(actId, out var def) && def.GroupId > 0)
        {
            foreach (var overview in ActivityData.Activities.Values)
            {
                if (overview.Id != actId && overview.Type is ActivityType.FlareActivityOverview or ActivityType.ActivityOverview)
                {
                    if (def.GroupId == 200 && overview.Type == ActivityType.FlareActivityOverview)
                        ActivityState.AddRankScore(data, overview.Id, delta);
                    else if (def.GroupId == 600 && overview.Type == ActivityType.ActivityOverview)
                        ActivityState.AddRankScore(data, overview.Id, delta);
                }
            }
        }
    }

    // =====================================================================
    // 内部发奖与组帧辅助
    // =====================================================================

    private (List<(long Id, long Count)> DisplayRewards, List<long> AddedChars) GrantActivityRewards(
        OrderedMap data,
        IReadOnlyList<(long Id, long Count)> rawRewards,
        TaskTracker tracker)
    {
        var display = new List<(long Id, long Count)>();
        var addedChars = new List<long>();
        var regular = new List<(long Id, long Count)>();

        foreach (var (id, count) in rawRewards)
        {
            if (id <= 0 || count <= 0) continue;
            if (_cultivation.Strict && _cultivation.HasCharacter(id))
            {
                var granted = _cultivation.GrantCharacterCopies(
                    data,
                    id,
                    count,
                    grantDefaultSkin: true,
                    (dupId, dupQty) => regular.Add((dupId, dupQty)),
                    out var unlockedNew);
                if (unlockedNew && !addedChars.Contains(id))
                    addedChars.Add(id);
                display.AddRange(granted);
            }
            else
            {
                regular.Add((id, count));
                display.Add((id, count));
            }
        }

        if (regular.Count > 0)
            ItemLedger.AddItems(data, regular, track: true, tracker: tracker);

        return (display, addedChars);
    }

    private GachaEngine.Message[] BuildRejectedFrames(
        OrderedMap data,
        TaskService.SyncResult sync,
        TaskTracker tracker,
        int mid,
        int resultCode)
    {
        var frames = new List<GachaEngine.Message>();
        if (sync.Changed || tracker.Changed)
        {
            _state.SaveUnderLock();
            if (TaskService.BuildMid16Frame(data, tracker, sync.FullSyncNeeded) is { } m16)
                frames.Add(new(16, m16));
        }
        frames.Add(new(10, Messages.BuildMid10(mid, resultCode)));
        return frames.ToArray();
    }

    private static GachaEngine.Message[] BuildGrantFrames(
        OrderedMap data,
        int mid,
        long source,
        long sourceId,
        List<(long Id, long Count)> displayRewards,
        List<long> addedChars,
        Messages.ActorActivityInfo updatedInfo,
        TaskService.SyncResult sync,
        TaskTracker tracker)
    {
        var merged = TaskService.Merge(displayRewards);
        var frames = new List<GachaEngine.Message>();
        if (merged.Count > 0)
        {
            frames.Add(new(23, Messages.BuildMid23(
                source, sourceId,
                merged.Select(r => r.Id).ToArray(),
                merged.Select(r => r.Count).ToArray())));
        }
        if (data.Map("items").Count > 0)
            frames.Add(new(12, Messages.BuildMid12ForState(data)));
        if (addedChars.Count > 0)
        {
            frames.Add(new(13, Messages.BuildMid13(
                data.Map("chars"),
                PlayerState.AllVehiclesRaw(data),
                isAll: 0,
                only: addedChars.ToArray())));
        }
        frames.Add(new(147, Messages.BuildMid147(false, [updatedInfo])));
        if (TaskService.BuildMid16Frame(data, tracker, sync.FullSyncNeeded) is { } m16)
            frames.Add(new(16, m16));
        frames.Add(new(10, Messages.BuildMid10(mid)));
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

    private GachaEngine.Message[] BuildTaskClaimFrames(OrderedMap data, TaskService.ClaimOutcome outcome, int mid, bool fullSync)
    {
        var frames = new List<GachaEngine.Message>();
        if (outcome.Rewards.Count > 0)
        {
            var merged = TaskService.Merge(outcome.Rewards);
            frames.Add(new(23, Messages.BuildMid23(Consts.SRC_TASK, mid,
                merged.Select(r => r.Id).ToArray(), merged.Select(r => r.Count).ToArray())));
        }
        if (data.Map("items").Count > 0) frames.Add(new(12, Messages.BuildMid12ForState(data)));
        if (outcome.AddedCharacters.Count > 0)
            frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), PlayerState.AllVehiclesRaw(data), 0, outcome.AddedCharacters.ToArray())));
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
}
