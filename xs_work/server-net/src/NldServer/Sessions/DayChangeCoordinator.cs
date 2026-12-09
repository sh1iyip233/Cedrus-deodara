using System.Globalization;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Sessions;

/// <summary>
/// 全系统跨日协调器（UTC+8 05:00）：
/// <list type="bullet">
/// <item>统一调度签到（<c>logic[0/5/8/208]</c>）、任务/战令（<c>mid=16</c> + 补发邮件）、商店/月卡（<c>mid=144</c> + 补发邮件）、
/// 活动登录天数（<c>mid=147</c>）、关卡日/周次数（<c>mid=18</c>）的跨日/跨周/跨月幂等重置；</item>
/// <item>在后台定时主动监测 UTC+8 05:00 跨日边界，向全部空闲/活跃在线连接主动推送增量帧与 <c>mid=155 (G_Clt_DayChange)</c>；</item>
/// <item>同时保留 <c>mid=3</c> 心跳与 <c>/admin/daychange</c> 触发入口，确保任意时机都不漏推、不重推。</item>
/// </list>
/// </summary>
public sealed class DayChangeCoordinator(ServerRuntime runtime)
{
    private sealed class TrackingMailSink(IMailSink inner) : IMailSink
    {
        public bool Added { get; private set; }
        public void AddSystemMail(long mailTemplateId, string title, string body,
            IReadOnlyList<(long Id, long Count)> items, long nowSec, long lifetimeSeconds = 20 * 86400)
        {
            Added = true;
            inner.AddSystemMail(mailTemplateId, title, body, items, nowSec, lifetimeSeconds);
        }
    }

    /// <summary>
    /// 检查并执行单个账号的全系统跨日同步，返回需要下发的完整帧束（包含末尾 <c>mid=155</c>）。
    /// 若尚未跨过当前游戏日（或处于未初始化的 oracle 存档），返回 <c>null</c>。
    /// </summary>
    public GachaEngine.Message[]? RolloverPlayer(PlayerContext ctx, DateTimeOffset utcNow)
    {
        var preloadedFriendReal = runtime.Friends.PreloadReferencedRealStatesForContext(ctx.State);
        return StateAccess.Run<GachaEngine.Message[]?>(() =>
        {
            var o = runtime.Options;
            var data = ctx.State.Data;
            if (!EnergyService.IsEnabled(o, data)) return null;

            var logic = data.Map("logic");
            var dayKeyStr = PlayerState.Key(Consts.LOGIC_DAY_CHANGE_TIME);
            var recordedDayEnd = logic.ContainsKey(dayKeyStr) ? logic.Int(dayKeyStr) : 0L;
            var currentDayEnd = GameClock.DayWindowUnix(utcNow).End;
            var nowSec = utcNow.ToUnixTimeSeconds();

            // 若 logic[0] 从未初始化，先静默对齐到当前窗口（不向首次心跳误发 G_Clt_DayChange），
            // 除非任务/商店/关卡等其他已激活子系统记录的日期确实落后于当前游戏日。
            var todayKey = GameClock.DayKey(utcNow);
            var thisWeekKey = GameClock.WeekKey(utcNow);
            var thisMonthKey = GameClock.MonthKey(utcNow);
            var friendRoot = FriendState.Root(data, false);
            var pvpRoot = PvpState.Root(data, false);
            var subDayBehind =
                (TaskService.IsActive(data) && ((TaskState.Day(data) > 0 && TaskState.Day(data) != todayKey) || (TaskState.Week(data) > 0 && TaskState.Week(data) != thisWeekKey))) ||
                (ShopState.IsActive(data) && ((ShopState.Day(data) > 0 && ShopState.Day(data) != todayKey) || (ShopState.Week(data) > 0 && ShopState.Week(data) != thisWeekKey) || (ShopState.Month(data) > 0 && ShopState.Month(data) != thisMonthKey))) ||
                (data.ContainsKey(StageState.KeyCountDay) && data.Int(StageState.KeyCountDay) != todayKey) ||
                (data.ContainsKey(StageState.KeyCountWeek) && data.Int(StageState.KeyCountWeek) != thisWeekKey) ||
                (friendRoot is not null && friendRoot.Int(FriendState.KeyGiftDay) > 0 && friendRoot.Int(FriendState.KeyGiftDay) != todayKey) ||
                (pvpRoot is not null && pvpRoot.Int(PvpState.KeyDay) > 0 && pvpRoot.Int(PvpState.KeyDay) != todayKey);

            if (recordedDayEnd <= 0 && !subDayBehind)
            {
                if (DailySignService.PrepareLogin(data, utcNow))
                    ctx.State.SaveUnderLock();
                return null;
            }

            if (recordedDayEnd > 0 && nowSec < recordedDayEnd && recordedDayEnd == currentDayEnd && !subDayBehind)
                return null;

            var mailSink = new TrackingMailSink(ctx.Mail);
            var bpSeason = BattlePassService.ResolveTargetSeason(o);

            var signChanged = DailySignService.PrepareLogin(data, utcNow);
            var bpSync = (TaskService.IsActive(data) || o.TutorialReward != 0) &&
                         BattlePassService.EnsureSeasonSynced(data, mailSink, nowSec, bpSeason);
            var taskChanged = TaskService.PrepareLogin(data, mailSink, utcNow, nowSec, bpSeason);
            var shopChanged = ShopService.PrepareLogin(data, runtime.ShopConfig, mailSink, runtime.ShopRandom, utcNow, nowSec);
            var actChanged = (TaskService.IsActive(data) || o.TutorialReward != 0) &&
                             ctx.Activities.PrepareLogin(data, utcNow, nowSec, bpSeason);
            var stageChanged = o.TutorialReward != 0 && StageState.EnsurePeriodSynced(data, utcNow);
            var friendChanged = FriendState.IsActive(data) && FriendState.EnsureDaySynced(data, utcNow);
            var pvpChanged = PvpState.IsActive(data) && PvpState.EnsureDaySynced(data, utcNow);

            if (!signChanged && !bpSync && !taskChanged && !shopChanged && !actChanged && !stageChanged && !friendChanged && !pvpChanged && !mailSink.Added)
                return null;

            ctx.State.SaveUnderLock();

            var frames = new List<GachaEngine.Message>();

            // 1. mid=16 & mid=12：任务/战令跨日或跨周重置后的最新全量任务状态与清零后的活跃度道具
            if ((taskChanged || bpSync) && TaskService.IsActive(data))
            {
                frames.Add(new(16, TaskService.BuildFullMid16(data)));
                if (taskChanged)
                    frames.Add(new(12, Messages.BuildMid12ForState(data)));
            }

            // 2. mid=18：关卡/章节每日或每周次数清零后同步全量关卡状态
            if (stageChanged && o.Save != 0)
            {
                var starRewards = o.TutorialReward != 0;
                var chapterCounts = starRewards
                    ? StageState.GetChapterCounts(data).Select(c => (c.ChapterId, c.DayCount, c.WeeklyEnergyCount)).ToArray()
                    : null;
                frames.Add(new(18, Messages.BuildMid18(
                    data.Map("levels"), 1,
                    data.Int("lastEnterId"),
                    data.Int("lastEnterId") != 0 ? nowSec : 0,
                    collectState: starRewards ? id => LevelStarRewardService.CollectState(data, id) : null,
                    groups: starRewards ? LevelStarRewardService.ClaimedGroups(data) : null,
                    dayPassCount: starRewards ? id => StageState.LevelDayCount(data, id) : null,
                    sweepDayPassCount: starRewards ? id => StageState.LevelSweepDayCount(data, id) : null,
                    chapterCounts: chapterCounts is { Length: > 0 } ? chapterCounts : null)));
            }

            // 3. mid=144：商店日/周/月重置及补给商店刷新
            if (shopChanged && ShopState.IsActive(data) && runtime.ShopConfig.IsLoaded)
                frames.Add(new(144, ShopService.BuildGetShopListWire(data, runtime.ShopConfig)));

            // 4. mid=147：活动签到登录天数、限时窗口同步
            if (actChanged && (TaskService.IsActive(data) || o.TutorialReward != 0))
            {
                var replay147 = runtime.Replay.State.FirstOrDefault(f => ReplayFrames.Mid(f) == 147)?[2..] ?? [];
                frames.Add(new(147, ctx.Activities.BuildLoginMid147(data, replay147, nowSec, bpSeason, runtime.Log)));
            }

            // 5. mid=200：好友每日赠礼记录/过期申请清理后同步好友与申请列表
            if (friendChanged && o.Save != 0)
            {
                frames.Add(new(200, runtime.Friends.BuildFriendListBodyUnderLock(data, Consts.FRIEND_LIST_FRIEND, preloadedFriendReal)));
                frames.Add(new(200, runtime.Friends.BuildFriendListBodyUnderLock(data, Consts.FRIEND_LIST_APPLY, preloadedFriendReal)));
                frames.Add(new(200, runtime.Friends.BuildFriendListBodyUnderLock(data, Consts.FRIEND_LIST_INBOX, preloadedFriendReal)));
            }

            // 5b. mid=51：PVP 每日挑战次数清零后同步竞技场状态
            if (pvpChanged && o.Save != 0)
                frames.Add(new(51, PvpService.BuildLoginMid51(data, runtime.Replay.PvpBody)));

            // 5. mid=31 + mid=33：跨日补发了任务/月卡/到期提醒邮件时刷新邮箱红点与邮件列表
            if (mailSink.Added && o.MailMode != 0)
            {
                var (_, _, mid31, mid33) = ctx.Mail.BuildLoginMailFramesUnderLock();
                frames.Add(new(31, mid31));
                frames.Add(new(33, mid33));
            }

            // 6. mid=15：刷新日/周/月切换时间、累计登录天数、签到及月卡/高级账号逻辑位，紧接 mid=155 下发
            var logicDelta = new OrderedMap
            {
                [dayKeyStr] = logic.Int(dayKeyStr),
                [PlayerState.Key(Consts.LOGIC_WEEK_CHANGE_TIME)] = logic.Int(PlayerState.Key(Consts.LOGIC_WEEK_CHANGE_TIME)),
                [PlayerState.Key(Consts.LOGIC_MONTH_CHANGE_TIME)] = logic.Int(PlayerState.Key(Consts.LOGIC_MONTH_CHANGE_TIME)),
                [PlayerState.Key(Consts.LOGIC_TOTAL_LOGIN_DAYS)] = logic.Int(PlayerState.Key(Consts.LOGIC_TOTAL_LOGIN_DAYS)),
                [PlayerState.Key(Consts.LOGIC_SIGN_COUNT)] = logic.Int(PlayerState.Key(Consts.LOGIC_SIGN_COUNT)),
                [PlayerState.Key(Consts.L_SIGNTIME)] = logic.Int(PlayerState.Key(Consts.L_SIGNTIME)),
            };
            foreach (var extraId in new[]
            {
                Consts.LOGIC_FIX_VERSION,
                13L, // ExchangeItemCount
                BattlePassService.L_WEEK_EXP,
                BattlePassService.L_SEASON,
                BattlePassService.L_PREMIUM,
                BattlePassService.L_LEVEL,
                BattlePassService.L_BASIC_CLAIMED,
                BattlePassService.L_ADVANCED_CLAIMED,
                BattlePassService.L_LEVEL_EXP,
                BattlePassService.L_SEASON_VIEWED,
                21L, 22L, 23L, 27L, 28L, 30L
            })
            {
                var k = PlayerState.Key(extraId);
                if (logic.ContainsKey(k)) logicDelta[k] = logic.Int(k);
            }
            frames.Add(new(15, Messages.BuildMid15(logicDelta, isAll: 0)));

            // 7. mid=155：最后下发 G_Clt_DayChange 触发客户端各界面刷新跨日提示与红点
            frames.Add(new(155, Messages.BuildMid155DayChange()));
            return frames.ToArray();
        });
    }

    /// <summary>在 <c>mid=3</c> 心跳处执行单会话跨日兜底检查。</summary>
    public async Task<bool> PollSessionAsync(PlayerContext ctx, SessionRegistry.ActiveSession session)
    {
        var target = session.Context ?? ctx;
        var frames = RolloverPlayer(target, runtime.Clock.UtcNow);
        if (frames is null || frames.Length == 0) return false;
        runtime.Log.Write($"  [daychange] heartbeat push actor={target.ActorId} frames={PyFormat.List(frames.Select(f => f.Mid).ToArray())}");
        return await session.Writer.TrySendManyAsync(frames);
    }

    /// <summary>主动向全部在线玩家检查并推送跨日通知（由后台 05:00 调度循环或管理员接口触发）。</summary>
    public async Task<int> CheckAndBroadcastAsync(CancellationToken cancellationToken = default)
    {
        var sessions = runtime.Sessions.SnapshotOnlineSessions();
        if (sessions.Count == 0) return 0;

        var now = runtime.Clock.UtcNow;
        var pushed = 0;
        foreach (var session in sessions)
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (session.Context is not { } ctx) continue;
            var frames = RolloverPlayer(ctx, now);
            if (frames is null || frames.Length == 0) continue;

            if (await session.Writer.TrySendManyAsync(frames, cancellationToken))
            {
                pushed++;
                runtime.Log.Write($"  [daychange] proactive push actor={ctx.ActorId} day={GameClock.DayKey(now).ToString(CultureInfo.InvariantCulture)} frames={PyFormat.List(frames.Select(f => f.Mid).ToArray())}");
            }
        }
        return pushed;
    }

    /// <summary>后台主动跨日调度循环：监测时钟越过 UTC+8 05:00 游戏日边界时立即全服广播。</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var lastDayKey = GameClock.DayKey(runtime.Clock.UtcNow);
        while (!cancellationToken.IsCancellationRequested)
        {
            var now = runtime.Clock.UtcNow;
            var currentDayKey = GameClock.DayKey(now);
            if (currentDayKey != lastDayKey)
            {
                lastDayKey = currentDayKey;
                await CheckAndBroadcastAsync(cancellationToken);
                continue;
            }

            // 按最多 2 秒切片等待，确保无论是自然跨越 05:00 还是测试/系统时钟跳变都能快速响应
            var nextResetSec = GameClock.DayWindowUnix(now).End;
            var remainMs = Math.Clamp((nextResetSec - now.ToUnixTimeSeconds()) * 1000L + 50L, 100L, 2000L);
            try { await Task.Delay((int)remainMs, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }
}
