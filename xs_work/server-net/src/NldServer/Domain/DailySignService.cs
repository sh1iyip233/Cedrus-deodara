using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 每日累计签到（<c>mid=135 Clt_G_Sign</c>）配置表、周期同步与状态推进服务。
/// <para>
/// 奖励、解锁条件、邮件模板与逻辑计数编码对齐客户端 <c>DataSign</c>、<c>DataFunctionLock</c>、
/// <c>DataMail(3000003)</c> 与 <c>SignObjAccumulate</c>（<c>05:00 UTC+8</c> 换日）。
/// </para>
/// </summary>
public static class DailySignService
{
    public const int CycleCount = 2;
    public const int CycleSize = 7;
    public const int CycleMultiplier = 10000;
    public const int UnlockActorLevel = 10;

    public const string OverflowMailTitle = "每日签到奖励";
    public const string OverflowMailBody = "准尉同志，这是您今日的登录奖励，请查收~";

    public sealed record SignReward(long Id, long Count);

    public sealed record SignCycleDef(
        int Id,
        IReadOnlyList<SignReward> Rewards,
        long CountId,
        long TimeId,
        long MailId);

    public sealed record SignResult(
        bool AlreadySigned,
        int CycleIndex,
        int DayIndex,
        SignReward? Reward,
        long NewSignCount,
        long NewSignTime,
        GachaEngine.Message[] Frames,
        string LogLine,
        int OpResult = Consts.OP_OK,
        bool DeliveredByMail = false);

    /// <summary>
    /// 官方客户端 <c>cfg.ActorCfg.DataSign</c> 两轮配置（<c>ID=1,2</c>，每轮 7 日，
    /// <c>CountID=7</c>、<c>TimeID=24</c>、<c>MailID=3000003</c>）。
    /// </summary>
    public static IReadOnlyList<SignReward> CycleRewards { get; } =
    [
        new(4L, 60L),
        new(1110001L, 1L),
        new(2L, 50L),
        new(4L, 60L),
        new(1110001L, 1L),
        new(2L, 50L),
        new(1220104L, 1L),
    ];

    public static IReadOnlyList<SignCycleDef> Cycles { get; } =
    [
        new(1, CycleRewards, Consts.LOGIC_SIGN_COUNT, Consts.L_SIGNTIME, Consts.MAIL_DAILY_SIGN),
        new(2, CycleRewards, Consts.LOGIC_SIGN_COUNT, Consts.L_SIGNTIME, Consts.MAIL_DAILY_SIGN),
    ];

    /// <summary>
    /// 计算客户端 <c>SignObjAccumulate._CheckIsTimeToday()</c> 对应的当前游戏日起始（当日 <c>05:00 UTC+8</c>）
    /// 与本次写入的签到时间锚点（同为当前游戏日 <c>05:00 UTC+8</c>）。
    /// 当日写入当前游戏日 <c>05:00</c> 可保证客户端与服务端同日均判为已签，且次日 <c>05:00</c> 换日后立即放行。
    /// </summary>
    public static (long GameDayStart, long SignAnchor) ComputeTimeWindow(DateTimeOffset utcNow)
    {
        var (start, _) = GameClock.DayWindowUnix(utcNow);
        return (start, start);
    }

    /// <summary>
    /// 登录预处理：迁移旧 <c>logic[4]</c> 签到计数至 <c>logic[7]</c>，并同步 <c>logic[0/5/8]</c>
    /// （日/周/月切日时间戳）与 <c>logic[208]</c>（<c>TotalLoginDays</c>，按 <c>05:00 UTC+8</c> 游戏日幂等递增）。
    /// 调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static bool PrepareLogin(OrderedMap data, DateTimeOffset utcNow)
    {
        var changed = EnergyService.MigrateLegacySignCountIfNeeded(data);
        var logic = data.Map("logic");

        var dayEnd = GameClock.DayWindowUnix(utcNow).End;
        var weekEnd = GameClock.WeekWindowUnix(utcNow).End;
        var monthEnd = GameClock.MonthWindowUnix(utcNow).End;

        var dayKey = PlayerState.Key(Consts.LOGIC_DAY_CHANGE_TIME);
        var weekKey = PlayerState.Key(Consts.LOGIC_WEEK_CHANGE_TIME);
        var monthKey = PlayerState.Key(Consts.LOGIC_MONTH_CHANGE_TIME);
        var totalDaysKey = PlayerState.Key(Consts.LOGIC_TOTAL_LOGIN_DAYS);

        var prevDayEnd = logic.ContainsKey(dayKey) ? logic.Int(dayKey) : 0L;
        var prevTotalDays = logic.ContainsKey(totalDaysKey) ? logic.Int(totalDaysKey) : 0L;

        if (prevDayEnd <= 0)
        {
            logic[dayKey] = dayEnd;
            var initDays = Math.Max(1L, prevTotalDays);
            if (!logic.ContainsKey(totalDaysKey) || prevTotalDays != initDays)
                logic[totalDaysKey] = initDays;
            changed = true;
        }
        else if (dayEnd > prevDayEnd)
        {
            logic[dayKey] = dayEnd;
            logic[totalDaysKey] = Math.Max(1L, prevTotalDays + 1L);
            changed = true;
        }
        else if (dayEnd < prevDayEnd)
        {
            logic[dayKey] = dayEnd;
            changed = true;
        }
        else if (!logic.ContainsKey(totalDaysKey) || prevTotalDays <= 0)
        {
            logic[totalDaysKey] = 1L;
            changed = true;
        }

        if (!logic.ContainsKey(weekKey) || logic.Int(weekKey) != weekEnd)
        {
            logic[weekKey] = weekEnd;
            changed = true;
        }

        if (!logic.ContainsKey(monthKey) || logic.Int(monthKey) != monthEnd)
        {
            logic[monthKey] = monthEnd;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// 在 <c>mid=3</c> 心跳包中检查在线会话是否跨越了 <c>logic[0]</c>（<c>05:00 UTC+8</c> 换日点）。
    /// 若已跨日则推进 <c>logic[0/5/8/208]</c> 落盘并下发增量 <c>mid=15</c> 与 <c>mid=155 (G_Clt_DayChange)</c>，
    /// 触发客户端 <c>SignUpManager.OnPartLogicRefresh</c> 自动刷新签到弹窗与红点。
    /// </summary>
    public static GachaEngine.Message[]? PollDayChangeFrames(PlayerState state, Options options, DateTimeOffset utcNow)
    {
        return StateAccess.Run<GachaEngine.Message[]?>(() =>
        {
            var data = state.Data;
            if (!EnergyService.IsEnabled(options, data)) return null;

            var logic = data.Map("logic");
            var dayKey = PlayerState.Key(Consts.LOGIC_DAY_CHANGE_TIME);
            var recordedDayEnd = logic.ContainsKey(dayKey) ? logic.Int(dayKey) : 0L;
            var currentDayEnd = GameClock.DayWindowUnix(utcNow).End;

            // 未曾初始化过 logic[0] 时先静默补齐，不在首次心跳误发跨天事件
            if (recordedDayEnd <= 0)
            {
                if (PrepareLogin(data, utcNow)) state.SaveUnderLock();
                return null;
            }

            if (utcNow.ToUnixTimeSeconds() < recordedDayEnd && recordedDayEnd == currentDayEnd)
                return null;

            if (!PrepareLogin(data, utcNow)) return null;
            state.SaveUnderLock();

            var signCountKey = PlayerState.Key(Consts.LOGIC_SIGN_COUNT);
            var signTimeKey = PlayerState.Key(Consts.L_SIGNTIME);
            var delta = new OrderedMap
            {
                [dayKey] = logic.Int(dayKey),
                [PlayerState.Key(Consts.LOGIC_WEEK_CHANGE_TIME)] = logic.Int(PlayerState.Key(Consts.LOGIC_WEEK_CHANGE_TIME)),
                [PlayerState.Key(Consts.LOGIC_MONTH_CHANGE_TIME)] = logic.Int(PlayerState.Key(Consts.LOGIC_MONTH_CHANGE_TIME)),
                [PlayerState.Key(Consts.LOGIC_TOTAL_LOGIN_DAYS)] = logic.Int(PlayerState.Key(Consts.LOGIC_TOTAL_LOGIN_DAYS)),
                [signCountKey] = logic.ContainsKey(signCountKey) ? logic.Int(signCountKey) : 0L,
                [signTimeKey] = logic.ContainsKey(signTimeKey) ? logic.Int(signTimeKey) : 0L,
            };

            return
            [
                new(15, Messages.BuildMid15(delta, isAll: 0)),
                new(155, []),
            ];
        });
    }

    /// <summary>保留 3 参数签名兼容现有调用方。</summary>
    public static SignResult Sign(PlayerState state, DateTimeOffset utcNow, bool saveEnabled) =>
        Sign(state, utcNow, saveEnabled, strictUnlock: false, mail: null, battlePassSeason: null);

    /// <summary>
    /// 执行每日签到请求（<c>mid=135</c>），并生成应答帧序列：
    /// 正常入包：<c>mid=23(ItemSource.Sign=24)</c> -> <c>mid=12</c> -> <c>mid=15</c> -> [<c>mid=16</c>] -> <c>mid=10(135, 0)</c>；
    /// 道具超 <c>Item_Max_Default</c> 时转邮件 <c>3000003</c> 补发：<c>mid=15</c> -> <c>mid=10(135, 0)</c>；
    /// 未解锁返回 <c>OpResult(135, 10011)</c>；配置错误返回 <c>OpResult(135, 10012)</c>；
    /// 同游戏日重复请求返回 <c>OpResult(135, 10013)</c>。
    /// </summary>
    public static SignResult Sign(
        PlayerState state,
        DateTimeOffset utcNow,
        bool saveEnabled,
        bool strictUnlock = false,
        IMailSink? mail = null,
        long? battlePassSeason = null)
    {
        if (!saveEnabled)
        {
            return new(
                false,
                0,
                0,
                null,
                0,
                0,
                [new(10, Messages.BuildMid10(135))],
                "[sign] no-save -> OpResult(135, 0)");
        }

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var migrated = EnergyService.MigrateLegacySignCountIfNeeded(data);
            var logic = data.Map("logic");

            if (strictUnlock)
            {
                var actorLevel = data.Map("props").Int(PlayerState.Key(Consts.P_LEVEL), ActorLevelTable.MinLevel);
                if (actorLevel < UnlockActorLevel)
                {
                    if (migrated) state.SaveUnderLock();
                    return new SignResult(
                        false,
                        0,
                        0,
                        null,
                        logic.Int(PlayerState.Key(Consts.LOGIC_SIGN_COUNT)),
                        logic.Int(PlayerState.Key(Consts.L_SIGNTIME)),
                        [new(10, Messages.BuildMid10(135, Consts.OP_ACTOR_LEVEL_NOT_ENOUGH))],
                        $"[sign] rejected level={actorLevel} < {UnlockActorLevel} -> OpResult(135, {Consts.OP_ACTOR_LEVEL_NOT_ENOUGH})",
                        OpResult: Consts.OP_ACTOR_LEVEL_NOT_ENOUGH);
                }
            }

            if (Cycles.Count == 0)
            {
                if (migrated) state.SaveUnderLock();
                return new SignResult(
                    false,
                    0,
                    0,
                    null,
                    0,
                    0,
                    [new(10, Messages.BuildMid10(135, Consts.OP_SIGN_SCHEMA_ERROR))],
                    $"[sign] schema error (empty cycles) -> OpResult(135, {Consts.OP_SIGN_SCHEMA_ERROR})",
                    OpResult: Consts.OP_SIGN_SCHEMA_ERROR);
            }

            var signCountKey = PlayerState.Key(Consts.LOGIC_SIGN_COUNT);
            var signTimeKey = PlayerState.Key(Consts.L_SIGNTIME);

            var currentCount = logic.ContainsKey(signCountKey) ? logic.Int(signCountKey) : 0L;
            var currentTime = logic.ContainsKey(signTimeKey) ? logic.Int(signTimeKey) : 0L;
            var (gameDayStart, signAnchor) = ComputeTimeWindow(utcNow);

            var safeCount = Math.Max(0L, currentCount);
            var signIndex = (int)((safeCount / CycleMultiplier) % Cycles.Count);
            var rawDay = safeCount % CycleMultiplier;
            var cycle = Cycles[signIndex];
            if (cycle.Rewards.Count == 0)
            {
                if (migrated) state.SaveUnderLock();
                return new SignResult(
                    false,
                    signIndex,
                    0,
                    null,
                    currentCount,
                    currentTime,
                    [new(10, Messages.BuildMid10(135, Consts.OP_SIGN_SCHEMA_ERROR))],
                    $"[sign] schema error (cycle {cycle.Id} empty rewards) -> OpResult(135, {Consts.OP_SIGN_SCHEMA_ERROR})",
                    OpResult: Consts.OP_SIGN_SCHEMA_ERROR);
            }

            if (currentTime >= gameDayStart)
            {
                if (migrated) state.SaveUnderLock();
                return new SignResult(
                    true,
                    signIndex,
                    (int)rawDay,
                    null,
                    currentCount,
                    currentTime,
                    [new(10, Messages.BuildMid10(135, Consts.OP_SIGN_DONE))],
                    $"[sign] already signed today count={currentCount} time={currentTime} (gameDayStart={gameDayStart}) -> OpResult(135, {Consts.OP_SIGN_DONE})",
                    OpResult: Consts.OP_SIGN_DONE);
            }

            var signDay = rawDay >= 0 && rawDay < cycle.Rewards.Count ? (int)rawDay : 0;
            var reward = cycle.Rewards[signDay];

            var nowSec = utcNow.ToUnixTimeSeconds();
            var taskActive = TaskService.IsActive(data);
            var resolvedSeason = battlePassSeason ?? BattlePassService.ActiveSeason(data);
            var tracker = new TaskTracker();
            var sync = taskActive
                ? TaskService.EnsureSynced(data, mail, utcNow, nowSec, tracker, resolvedSeason, evaluate: false)
                : default;

            var existingCount = PlayerState.ItemCount(data, reward.Id);
            var overflow = reward.Count > 0 && (existingCount > Consts.ITEM_MAX_DEFAULT - reward.Count);
            var deliveredByMail = overflow && mail is not null;

            var energyTimerSynced = false;
            if (deliveredByMail)
            {
                mail!.AddSystemMail(
                    cycle.MailId > 0 ? cycle.MailId : Consts.MAIL_DAILY_SIGN,
                    OverflowMailTitle,
                    OverflowMailBody,
                    [(reward.Id, reward.Count)],
                    nowSec);
            }
            else if (!overflow)
            {
                ItemLedger.AddItem(data, reward.Id, reward.Count, track: taskActive, tracker: tracker);
                energyTimerSynced = reward.Id == ActorLevelTable.ItemStamina &&
                                    EnergyService.SyncTimerAfterChange(data, nowSec);
            }
            else
            {
                // mail == null 且溢出的兜底：截断到 ITEM_MAX_DEFAULT，防止数值溢出
                var room = Math.Max(0L, Consts.ITEM_MAX_DEFAULT - existingCount);
                if (room > 0)
                    ItemLedger.AddItem(data, reward.Id, room, track: taskActive, tracker: tracker);
                energyTimerSynced = reward.Id == ActorLevelTable.ItemStamina &&
                                    EnergyService.SyncTimerAfterChange(data, nowSec);
            }

            var nextDay = signDay + 1;
            var nextIndex = signIndex;
            if (nextDay >= cycle.Rewards.Count)
            {
                nextDay = 0;
                nextIndex = (signIndex + 1) % Cycles.Count;
            }
            var nextCount = (long)nextIndex * CycleMultiplier + nextDay;

            logic[signCountKey] = nextCount;
            logic[signTimeKey] = signAnchor;

            if (taskActive)
                TaskService.EvaluateAll(data, tracker, resolvedSeason);

            state.SaveUnderLock();

            var logicDelta = new OrderedMap
            {
                [signCountKey] = nextCount,
                [signTimeKey] = signAnchor,
            };
            if (energyTimerSynced)
                logicDelta[PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME)] =
                    logic.Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME));

            var frames = new List<GachaEngine.Message>();
            if (!deliveredByMail)
            {
                frames.Add(new(23, Messages.BuildMid23(Consts.SRC_SIGN, cycle.Id, [reward.Id], [reward.Count])));
                frames.Add(new(12, Messages.BuildMid12ForState(data)));
            }
            else if (mail is MailStore ms)
            {
                var (_, _, m31, m33) = ms.BuildLoginMailFramesUnderLock();
                frames.Add(new(31, m31));
                frames.Add(new(33, m33));
            }
            frames.Add(new(15, Messages.BuildMid15(logicDelta, isAll: 0)));
            if (taskActive && TaskService.BuildMid16Frame(data, tracker, sync.FullSyncNeeded) is { } mid16Body)
                frames.Add(new(16, mid16Body));
            frames.Add(new(10, Messages.BuildMid10(135)));

            var totalAfter = PlayerState.ItemCount(data, reward.Id);
            var deliveryTag = deliveredByMail ? $"mailed({cycle.MailId})" : $"have={totalAfter}";
            return new SignResult(
                false,
                signIndex,
                signDay,
                reward,
                nextCount,
                signAnchor,
                frames.ToArray(),
                $"[sign] cycle={signIndex + 1} day={signDay + 1} granted {reward.Id}x{reward.Count} ({deliveryTag}) count {currentCount}->{nextCount} time={signAnchor}",
                OpResult: Consts.OP_OK,
                DeliveredByMail: deliveredByMail);
        });
    }
}
