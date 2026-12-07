using System.Globalization;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Tests;

/// <summary>
/// 任务状态机的行为测试：日/周周期、领取、活跃宝箱、成就前置链、勋章槽位。
/// <para>
/// 全部断言都跑在**纯内存**的 <see cref="PlayerState.Defaults"/> 副本上，
/// 不碰真实存档，也不需要网关进程——状态机是纯函数，这样测试才跑得快且可重复。
/// </para>
/// </summary>
internal static class TaskStateTests
{
    public static IEnumerable<(string Name, Action Run)> Create(string[] args)
    {
        _ = args;
        return
        [
            ("S1 game day/week keys use 05:00 UTC+8", GameDayBoundary),
            ("S2 daily task activates, completes and claims once", DailyTaskLifecycle),
            ("S3 claim is idempotent and rejects unmet tasks", ClaimGuards),
            ("S4 claim-all chains 5010010 after three daily claims", ClaimAllChains),
            ("S5 activity chests unlock at 25/50/75/100", ActivityChests),
            ("S6 daily reset mails unclaimed rewards and zeroes state", DailyResetMails),
            ("S7 weekly reset is independent of the daily reset", WeeklyReset),
            ("S8 achievement chain unlocks successor after claim", AchievementChain),
            ("S9 medal equip uses slot and never consumes the item", MedalSlots),
            ("S10 defaults stay byte-stable until a task is touched", DefaultsUntouched),
            ("S11 activate credits login once and same-day relogin is idempotent", ActivateAndSameDayIdempotency),
            ("S12 three consecutive days complete 5020001 and Monday resets it", ThreeDayWeeklyAndMondayReset),
            ("S13 EnsureReset before PrepareLogin or EnsureSynced still credits login", ResetBeforeSyncStillLogsIn),
            ("S14 broken same-day save heals while healthy legacy save backfills login day", HealBrokenAndBackfillHealthySave),
            ("S15 vehicle checks evaluate CheckType 15/18/19 accurately", VehicleTaskChecks),
            ("S16 achievement claim emits count 30001 and unlocks/chains milestones", AchievementCounterAndMilestones),
            ("S17 claim error codes match client OpResult table", ClaimErrorCodes),
            ("S18 activity sign group matching and flare daily/weekly rollover", ActivitySignGroupAndFlareRollover),
            ("S19 kill monster by job advances 404306 and 5104306", KillMonsterByJobProgress),
            ("S20 O(1) tracker accumulation saturation and ItemLedger track flag", TrackerAccumulationAndItemTrackFlag)
        ];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static OrderedMap Fresh()
    {
        var data = PlayerState.Defaults();
        // 让测试不依赖真实账号：给足钻石与体力。
        data.Map("items")["2"] = new List<object?> { 100000L, Consts.DEFAULT_ITEM_EXPIRY };
        data.Map("items")["4"] = new List<object?> { 1000L, Consts.DEFAULT_ITEM_EXPIRY };
        data["taskDay"] = 20261120L;
        data["taskWeek"] = 20261116L;
        return data;
    }

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    private static long Count(OrderedMap data, long id) => TaskState.Count(data, id);
    private static long Status(OrderedMap data, long id) => TaskState.Status(data, id);

    /// <summary>UTC+8 05:00 换日；周一 05:00 换周。</summary>
    private static void GameDayBoundary()
    {
        // 04:59:59 仍算前一天。
        Require(GameClock.DayKey(At("2026-11-21T04:59:59+08:00")) == 20261120, "04:59:59 belongs to the previous day");
        Require(GameClock.DayKey(At("2026-11-21T05:00:00+08:00")) == 20261121, "05:00:00 starts the new day");
        // 2026-11-21 是周六，所在周一是 2026-11-16。
        Require(GameClock.WeekKey(At("2026-11-21T05:00:00+08:00")) == 20261116, "week key is the Monday");
        // 周一 04:59 仍属上一周（周一 2026-11-23 之前是 2026-11-16）。
        Require(GameClock.WeekKey(At("2026-11-23T04:59:59+08:00")) == 20261116, "Monday 04:59 still previous week");
        Require(GameClock.WeekKey(At("2026-11-23T05:00:00+08:00")) == 20261123, "Monday 05:00 rolls the week");
        // UTC 口径也要一致：UTC 2026-11-20T20:59:59Z = UTC+8 04:59:59。
        Require(GameClock.DayKey(At("2026-11-20T20:59:59Z")) == 20261120, "UTC 20:59 is still the old day");
        Require(GameClock.DayKey(At("2026-11-20T21:00:00Z")) == 20261121, "UTC 21:00 is the new day");
    }

    /// <summary>每日任务 5010001（登录 1 次）走完 未激活→进行中→可领→已领。</summary>
    private static void DailyTaskLifecycle()
    {
        var data = Fresh();
        var tracker = new TaskTracker();
        tracker.OnLogin(data);
        TaskService.EvaluateAll(data, tracker);

        Require(Status(data, 5010001) == TaskState.TS_DONE, $"5010001 status={Status(data, 5010001)}");
        Require(Count(data, 10001) == 1, $"count 10001={Count(data, 10001)}");

        var outcome = TaskService.Claim(data, 5010001, At("2026-11-21T10:00:00+08:00"));
        Require(outcome.ResultCode == 0, $"claim rc={outcome.ResultCode}");
        Require(Status(data, 5010001) == TaskState.TS_CLAIMED, "claimed status");
        Require(outcome.Rewards.Any(r => r.Id == 1 && r.Count == 3000), "3000 gold reward");
        Require(CountOwned(data, 1) >= 3000, "gold actually granted");
        Require(CountOwned(data, TaskCfg.ITEM_DAILY_POINT) == 10, "daily activity point granted");
    }

    private static void ClaimGuards()
    {
        var data = Fresh();
        var now = At("2026-11-21T10:00:00+08:00");

        // 未达标：5010002 需要消耗 150 精力。
        var unmet = TaskService.Claim(data, 5010002, now);
        Require(unmet.ResultCode != 0, "unmet task must be rejected");

        var tracker = new TaskTracker();
        tracker.OnLogin(data);
        TaskService.EvaluateAll(data, tracker);
        var first = TaskService.Claim(data, 5010001, now);
        Require(first.ResultCode == 0, "first claim ok");
        var goldAfterFirst = CountOwned(data, 1);

        var again = TaskService.Claim(data, 5010001, now);
        Require(again.ResultCode != 0, "second claim must be rejected");
        Require(CountOwned(data, 1) == goldAfterFirst, "rejected claim must not grant");
    }

    /// <summary>领 3 个日常后，5010010（「领取 3 次日常奖励」）应当自动就绪。</summary>
    private static void ClaimAllChains()
    {
        var data = Fresh();
        var now = At("2026-11-21T10:00:00+08:00");
        var tracker = new TaskTracker();
        tracker.OnLogin(data);
        tracker.OnInteraction(data, 0, 5);              // 5010007：互动 5 次
        tracker.OnItemRemoved(data, 4, 150);            // 5010002：消耗 150 精力
        tracker.OnStaminaRestored(data, 50);            // 5010003
        TaskService.EvaluateAll(data, tracker);

        Require(Status(data, 5010001) == TaskState.TS_DONE, "5010001 ready");
        Require(Status(data, 5010002) == TaskState.TS_DONE, "5010002 ready");
        Require(Status(data, 5010007) == TaskState.TS_DONE, "5010007 ready");
        Require(Status(data, 5010010) != TaskState.TS_DONE, "5010010 must not be ready before three claims");

        var outcome = TaskService.ClaimAll(data, [TaskCfg.FT_DAILY], now);
        Require(outcome.ResultCode == 0, $"claim all rc={outcome.ResultCode}");
        Require(Status(data, 5010010) == TaskState.TS_CLAIMED,
            $"5010010 should chain-claim in one pass, status={Status(data, 5010010)}");
        Require(Count(data, 10010) >= 3, $"EV=8 count 10010={Count(data, 10010)}");
    }

    /// <summary>活跃度到 25/50/75/100 时，对应宝箱随领奖一起发。</summary>
    private static void ActivityChests()
    {
        var data = Fresh();
        var now = At("2026-11-21T10:00:00+08:00");
        var tracker = new TaskTracker();
        tracker.OnLogin(data);
        // 5010002 给 20 分，5010001 给 10 分 → 先领 5010001 得到 10 分（不够 25）。
        TaskService.EvaluateAll(data, tracker);
        var first = TaskService.Claim(data, 5010001, now);
        Require(first.ResultCode == 0, "claim 5010001");
        Require(!TaskState.ActivityClaimed(data, 10001), "chest 10001 must stay locked at 10 points");

        // 再加上 5010002 的 20 分 → 30 分，跨过 25 档。
        tracker.OnItemRemoved(data, 4, 150);
        TaskService.EvaluateAll(data, tracker);
        var second = TaskService.Claim(data, 5010002, now);
        Require(second.ResultCode == 0, "claim 5010002");
        Require(TaskState.ActivityClaimed(data, 10001), "chest 10001 unlocks at 25 points");
        Require(second.Rewards.Any(r => r.Id == 1 && r.Count == 12000), "chest 10001 pays 12000 gold");
        Require(!TaskState.ActivityClaimed(data, 10002), "chest 10002 still locked at 30 points");
    }

    /// <summary>跨日：未领的日常奖励进邮件，状态与计数清零。</summary>
    private static void DailyResetMails()
    {
        var data = Fresh();
        var tracker = new TaskTracker();
        tracker.OnLogin(data);
        TaskService.EvaluateAll(data, tracker);
        Require(Status(data, 5010001) == TaskState.TS_DONE, "5010001 done before reset");

        var mail = new RecordingMail();
        var reset = TaskService.EnsureReset(data, mail, At("2026-11-22T05:00:00+08:00"), 1_800_000_000);
        Require(reset, "day change must report a reset");
        Require(mail.Added.Count == 1, $"expected one mail, got {mail.Added.Count}");
        Require(mail.Added[0].Template == TaskService.MAIL_DAILY, $"mail template={mail.Added[0].Template}");
        Require(mail.Added[0].Items.Any(i => i.Id == 1 && i.Count == 3000), "mail carries the 3000 gold");
        Require(!mail.Added[0].Items.Any(i => i.Id == TaskCfg.ITEM_DAILY_POINT), "activity points are not mailed");
        Require(Count(data, 10001) == 0, "daily counter reset");
        Require(TaskState.Day(data) == 20261122, "day key advanced");
        Require(CountOwned(data, TaskCfg.ITEM_DAILY_POINT) == 0, "daily points cleared");
    }

    /// <summary>跨周只清周常，日常不受影响。</summary>
    private static void WeeklyReset()
    {
        var data = Fresh();
        var tracker = new TaskTracker();
        tracker.OnLogin(data);
        tracker.OnItemRemoved(data, 4, 800);   // 5020002：每周消耗 750 精力
        TaskService.EvaluateAll(data, tracker);
        Require(Status(data, 5020002) == TaskState.TS_DONE, "5020002 done before weekly reset");

        var mail = new RecordingMail();
        // 2026-11-23 是周一，05:00 换周。
        var reset = TaskService.EnsureReset(data, mail, At("2026-11-23T05:00:00+08:00"), 1_800_000_000);
        Require(reset, "week change must report a reset");
        Require(mail.Added.Any(m => m.Template == TaskService.MAIL_WEEKLY), "weekly mail sent");
        Require(Count(data, 20002) == 0, "weekly counter reset");
        Require(TaskState.Week(data) == 20261123, "week key advanced");
    }

    /// <summary>
    /// 成就前置链：5032002..5032012 都是 <c>CheckType=2</c>（指挥官等级），逐级以 <c>PreTaskID</c> 串联。
    /// 未领前置时后继必须保持 0（未激活），领完前置后立即可评估。
    /// </summary>
    private static void AchievementChain()
    {
        var data = Fresh();
        data.Map("props")["8"] = 60L;   // 指挥官满级 → 整条链的 CheckType=2 都达标

        var tracker = new TaskTracker();
        TaskService.EvaluateAll(data, tracker);

        Require(Status(data, 5032001) == TaskState.TS_DONE, $"5032001 status={Status(data, 5032001)}");
        Require(Status(data, 5032002) == TaskState.TS_LOCKED,
            $"5032002 must stay locked while 5032001 is unclaimed, status={Status(data, 5032002)}");

        var first = TaskService.Claim(data, 5032001, At("2026-11-21T10:00:00+08:00"));
        Require(first.ResultCode == 0, $"claim 5032001 rc={first.ResultCode}");
        Require(Status(data, 5032002) == TaskState.TS_DONE,
            $"5032002 must become claimable after its parent is claimed, status={Status(data, 5032002)}");

        var second = TaskService.Claim(data, 5032002, At("2026-11-21T10:00:00+08:00"));
        Require(second.ResultCode == 0, $"claim 5032002 rc={second.ResultCode}");
    }

    /// <summary>勋章装到 3 号槽：占用槽位、替换原占用者、数量不减。</summary>
    private static void MedalSlots()
    {
        var data = Fresh();
        data.Map("items")["1240001"] = new List<object?> { 1L, Consts.DEFAULT_ITEM_EXPIRY };
        data.Map("items")["1240002"] = new List<object?> { 1L, Consts.DEFAULT_ITEM_EXPIRY };

        ItemLedger.SetMedalPos(data, 1240001, 3);
        Require(TaskState.MedalPos(data, 1240001) == 3, "1240001 in slot 3");
        Require(TaskState.MedalAt(data, 3) == 1240001, "slot 3 resolves to 1240001");

        // 换到 5 号槽：3 号槽空出来。
        ItemLedger.SetMedalPos(data, 1240001, 5);
        Require(TaskState.MedalAt(data, 3) == 0, "slot 3 released");
        Require(TaskState.MedalAt(data, 5) == 1240001, "slot 5 taken");

        // 1240002 抢占 5 号槽：1240001 被挤下来。
        ItemLedger.SetMedalPos(data, 1240002, 5);
        Require(TaskState.MedalAt(data, 5) == 1240002, "1240002 owns slot 5");
        Require(TaskState.MedalPos(data, 1240001) == 0, "1240001 evicted");

        // 卸下。
        ItemLedger.SetMedalPos(data, 1240002, 0);
        Require(TaskState.MedalAt(data, 5) == 0, "slot 5 cleared");

        Require(CountOwned(data, 1240001) == 1, "equipping must not consume the medal");
        Require(CountOwned(data, 1240002) == 1, "equipping must not consume the medal");
    }

    /// <summary>只读操作不得往存档里塞新键（<c>PlayerState.Defaults()</c> 被逐字节比对）。</summary>
    private static void DefaultsUntouched()
    {
        var defaults = PlayerState.Defaults();
        var before = PyJson.Dumps(defaults);
        var data = PlayerState.Defaults();

        // 纯只读查询。
        _ = TaskState.Status(data, 5010001);
        _ = TaskState.Count(data, 10001);
        _ = TaskState.MedalPos(data, 1240001);
        _ = TaskState.SevenDayIndex(data);
        _ = TaskEvaluator.IsMet(data, TaskCfg.Tasks[5010001]);
        var after = PyJson.Dumps(data);
        Require(before == after, "read-only task queries must not mutate Defaults()");

        // 首次写入才插入新键。
        TaskState.CountsMap(data, create: true)["10001"] = 1L;
        Require(data.Get("taskCounts") is OrderedMap, "taskCounts created on first write");
        Require(data.Get("taskStatus") is null, "taskStatus still absent");
    }

    /// <summary>S11：Activate 立即计入当日登录且同游戏日内 PrepareLogin 幂等。</summary>
    private static void ActivateAndSameDayIdempotency()
    {
        var data = PlayerState.Defaults();
        var day1 = At("2026-11-19T06:00:00+08:00");
        TaskService.Activate(data, day1);
        Require(TaskService.IsActive(data), "task system must be active");
        Require(TaskState.Day(data) == 20261119, $"taskDay={TaskState.Day(data)}");
        Require(TaskState.Week(data) == 20261116, $"taskWeek={TaskState.Week(data)}");
        Require(TaskState.LoginDay(data) == 20261119, $"taskLoginDay={TaskState.LoginDay(data)}");
        Require(Count(data, 10001) == 1, $"10001={Count(data, 10001)}");
        Require(Count(data, 20001) == 1, $"20001={Count(data, 20001)}");
        Require(Status(data, 5010001) == TaskState.TS_DONE, $"5010001={Status(data, 5010001)}");
        Require(Status(data, 5020001) == TaskState.TS_ACTIVE, $"5020001={Status(data, 5020001)}");

        var mail = new RecordingMail();
        var sameDayLate = At("2026-11-20T04:59:59+08:00");
        Require(!TaskService.PrepareLogin(data, mail, sameDayLate, sameDayLate.ToUnixTimeSeconds()),
            "same game day PrepareLogin must be a no-op");
        Require(Count(data, 10001) == 1 && Count(data, 20001) == 1, "same game day must not double count");
        Require(mail.Added.Count == 0, "same game day must not send reset mail");

        var claim = TaskService.Claim(data, 5010001, day1.AddHours(1));
        Require(claim.ResultCode == 0, $"claim 5010001 rc={claim.ResultCode}");
        Require(Status(data, 5010001) == TaskState.TS_CLAIMED, "5010001 claimed");
        Require(!TaskService.PrepareLogin(data, mail, sameDayLate, sameDayLate.ToUnixTimeSeconds()),
            "same game day relogin after claim must keep TS_CLAIMED and stay no-op");
        Require(Status(data, 5010001) == TaskState.TS_CLAIMED && Count(data, 20001) == 1,
            "relogin after claim on same game day must stay idempotent");
    }

    /// <summary>S12：跨 05:00 连续登录 3 天推进周常 5020001 至可领并领取，次周一 05:00 清零并计新周第 1 天。</summary>
    private static void ThreeDayWeeklyAndMondayReset()
    {
        var data = PlayerState.Defaults();
        var mail = new RecordingMail();

        var day1 = At("2026-11-19T10:00:00+08:00");
        TaskService.Activate(data, day1);
        Require(TaskService.Claim(data, 5010001, day1).ResultCode == 0, "day 1 claim 5010001");
        Require(Count(data, 20001) == 1 && Status(data, 5020001) == TaskState.TS_ACTIVE, "day 1 weekly 1/3");

        // 次日 05:00：未领的日常前一天已领过，不发日常补发邮件；当日 5010001 可领，20001 -> 2。
        var day2 = At("2026-11-20T05:00:00+08:00");
        Require(TaskService.PrepareLogin(data, mail, day2, day2.ToUnixTimeSeconds()), "day 2 login mutates");
        Require(mail.Added.Count == 0, "no unclaimed daily from day 1");
        Require(Count(data, 10001) == 1 && Status(data, 5010001) == TaskState.TS_DONE, "day 2 daily done");
        Require(Count(data, 20001) == 2 && Status(data, 5020001) == TaskState.TS_ACTIVE, "day 2 weekly 2/3");

        // 第三天 05:00：第二天未领的 5010001 进邮件，今日 10001=1，周常 20001=3 -> TS_DONE。
        var day3 = At("2026-11-21T05:00:00+08:00");
        Require(TaskService.PrepareLogin(data, mail, day3, day3.ToUnixTimeSeconds()), "day 3 login mutates");
        Require(mail.Added.Any(m => m.Template == TaskService.MAIL_DAILY), "day 2 unclaimed daily must be mailed");
        Require(Count(data, 10001) == 1 && Status(data, 5010001) == TaskState.TS_DONE, "day 3 daily done");
        Require(Count(data, 20001) == 3 && Status(data, 5020001) == TaskState.TS_DONE, $"day 3 5020001={Status(data, 5020001)}");

        var weeklyClaim = TaskService.Claim(data, 5020001, day3);
        Require(weeklyClaim.ResultCode == 0, $"claim 5020001 rc={weeklyClaim.ResultCode}");
        Require(Status(data, 5020001) == TaskState.TS_CLAIMED, "5020001 claimed");
        Require(weeklyClaim.Rewards.Any(r => r.Id == 8 && r.Count == 3), "5020001 grants item 8 x3");
        Require(weeklyClaim.Rewards.Any(r => r.Id == TaskCfg.ITEM_WEEKLY_POINT && r.Count == 40), "5020001 grants 40 weekly points");

        // 次周一 05:00：跨周重置把 20001 清零后再计入新周第 1 天。
        var nextMonday = At("2026-11-23T05:00:00+08:00");
        Require(TaskService.PrepareLogin(data, mail, nextMonday, nextMonday.ToUnixTimeSeconds()), "next Monday login mutates");
        Require(TaskState.Week(data) == 20261123, $"new week={TaskState.Week(data)}");
        Require(Count(data, 20001) == 1 && Status(data, 5020001) == TaskState.TS_ACTIVE, "new week starts 1/3");
    }

    /// <summary>S13：先调用 EnsureReset 清零周期后，同日再调 PrepareLogin 或 EnsureSynced 仍能补记当日登录。</summary>
    private static void ResetBeforeSyncStillLogsIn()
    {
        var day2 = At("2026-11-21T05:00:00+08:00");

        var d1 = Fresh();
        var mail1 = new RecordingMail();
        Require(TaskService.EnsureReset(d1, mail1, day2, day2.ToUnixTimeSeconds()), "EnsureReset resets d1");
        Require(TaskState.Day(d1) == 20261121 && TaskState.LoginDay(d1) == 0 && Count(d1, 10001) == 0,
            "EnsureReset alone leaves login pending");
        Require(TaskService.PrepareLogin(d1, mail1, day2.AddHours(1), day2.AddHours(1).ToUnixTimeSeconds()),
            "PrepareLogin after EnsureReset must credit login");
        Require(TaskState.LoginDay(d1) == 20261121 && Count(d1, 10001) == 1 && Count(d1, 20001) == 1
            && Status(d1, 5010001) == TaskState.TS_DONE, "d1 login credited once");

        var d2 = Fresh();
        var mail2 = new RecordingMail();
        Require(TaskService.EnsureReset(d2, mail2, day2, day2.ToUnixTimeSeconds()), "EnsureReset resets d2");
        var sync = TaskService.EnsureSynced(d2, mail2, day2.AddHours(1), day2.AddHours(1).ToUnixTimeSeconds());
        Require(sync.LoggedIn && TaskState.LoginDay(d2) == 20261121 && Count(d2, 10001) == 1
            && Count(d2, 20001) == 1 && Status(d2, 5010001) == TaskState.TS_DONE,
            "EnsureSynced after EnsureReset must credit login");
    }

    /// <summary>S14：损坏旧档（当日已激活但 10001=0、无 taskLoginDay）自动自愈；正常旧档只补写 taskLoginDay 不重复累加。</summary>
    private static void HealBrokenAndBackfillHealthySave()
    {
        var now = At("2026-11-21T14:00:00+08:00");
        var mail = new RecordingMail();

        var broken = Fresh();
        broken["taskDay"] = 20261121L;
        broken["taskWeek"] = 20261116L;
        TaskState.StatusMap(broken, create: true)["5010001"] = TaskState.TS_ACTIVE;
        TaskState.StatusMap(broken, create: true)["5020001"] = TaskState.TS_ACTIVE;
        Require(TaskService.PrepareLogin(broken, mail, now, now.ToUnixTimeSeconds()), "broken save must save healed state");
        Require(Count(broken, 10001) == 1 && Count(broken, 20001) == 1, "broken save counts healed to 1");
        Require(Status(broken, 5010001) == TaskState.TS_DONE, "broken 5010001 healed to TS_DONE");
        Require(TaskState.LoginDay(broken) == 20261121, "broken save sets taskLoginDay");
        Require(!TaskService.PrepareLogin(broken, mail, now.AddMinutes(5), now.AddMinutes(5).ToUnixTimeSeconds()),
            "second login on healed save must be no-op");
        Require(Count(broken, 10001) == 1 && Count(broken, 20001) == 1, "healed save stays at 1");

        var healthy = Fresh();
        healthy["taskDay"] = 20261121L;
        healthy["taskWeek"] = 20261116L;
        TaskState.CountsMap(healthy, create: true)["10001"] = 1L;
        TaskState.CountsMap(healthy, create: true)["20001"] = 1L;
        TaskState.StatusMap(healthy, create: true)["5010001"] = TaskState.TS_DONE;
        Require(TaskService.PrepareLogin(healthy, mail, now, now.ToUnixTimeSeconds()),
            "healthy legacy save saves backfilled taskLoginDay");
        Require(TaskState.LoginDay(healthy) == 20261121, "healthy save backfills taskLoginDay");
        Require(Count(healthy, 10001) == 1 && Count(healthy, 20001) == 1,
            "healthy legacy save must not double count 10001/20001");
        Require(!TaskService.PrepareLogin(healthy, mail, now.AddMinutes(5), now.AddMinutes(5).ToUnixTimeSeconds()),
            "repeat login after backfill stays no-op");
    }

    /// <summary>CheckType 15（载具总数）、18（严格按等级匹配）与 19（满部件）判定与客户端一致。</summary>
    private static void VehicleTaskChecks()
    {
        var data = Fresh();
        var tTotal = TaskCfg.Tasks[5102306];     // CheckType=15, P=8 (BP 40002)
        var tLv1 = TaskCfg.Tasks[5034009];       // CheckType=18, P=(1,1)
        var tLv2 = TaskCfg.Tasks[5034010];       // CheckType=18, P=(1,2)
        var tLv3 = TaskCfg.Tasks[5034011];       // CheckType=18, P=(1,3)
        var tFullComp = TaskCfg.Tasks[5034019];  // CheckType=19, P=1

        // 拥有等级 III 的 300009 时，只有等级 III 任务达标，等级 I 不应被错误计入（严格 == level）。
        PlayerState.AddVehicle(data, 300009, out _);
        Require(!TaskEvaluator.IsMet(data, tLv1), "level 3 vehicle must not satisfy level 1 task");
        Require(TaskEvaluator.IsMet(data, tLv3), "level 3 vehicle satisfies level 3 task");

        // 拥有 300008 (等级 I) 后，5034009 达标；但未装满 5 个部件时 5034019 仍未达标。
        PlayerState.AddVehicle(data, 300008, out _);
        Require(TaskEvaluator.IsMet(data, tLv1), "300008 satisfies 5034009");
        Require(!TaskEvaluator.IsMet(data, tLv2), "no level 2 vehicle owned");
        Require(!TaskEvaluator.IsMet(data, tFullComp), "300008 without components must not satisfy CheckType 19");

        // 装备 4 个部件不足 5 个（仍未达标）；补齐 5 个 packed f2 后达标。
        data["vehicles"] = Convert.ToHexString(Wire.Cat(
            Wire.Vi(1, 300008),
            Wire.Ld(2, Wire.Pack([3000080101UL, 3000080201UL, 3000080301UL, 3000080401UL])))).ToLowerInvariant();
        Require(!TaskEvaluator.IsMet(data, tFullComp), "4/5 components must not satisfy CheckType 19");

        data["vehicles"] = Convert.ToHexString(Wire.Cat(
            Wire.Vi(1, 300008),
            Wire.Ld(2, Wire.Pack([3000080101UL, 3000080201UL, 3000080301UL, 3000080401UL, 3000080501UL])))).ToLowerInvariant();
        Require(TaskEvaluator.IsMet(data, tFullComp), "5/5 packed components must satisfy CheckType 19");

        // extraVehicles 含重复 id 且带 unpacked varint f2 时不应虚增拥有载具数。
        data["extraVehicles"] = new List<object?>
        {
            Convert.ToHexString(Wire.Cat(Wire.Vi(1, 300009), Wire.Vi(2, 3000090101UL))).ToLowerInvariant()
        };
        foreach (var vid in new long[] { 300001, 300003, 300004, 300010, 300011 })
            PlayerState.AddVehicle(data, vid, out _);
        Require(!TaskEvaluator.IsMet(data, tTotal), "7 distinct vehicles (+1 dup) must not satisfy CheckType 15 P=8");
        PlayerState.AddVehicle(data, 300012, out _);
        Require(TaskEvaluator.IsMet(data, tTotal), "8 distinct vehicles must satisfy CheckType 15 P=8");
    }

    /// <summary>领取成就时 <c>CountDelta</c> 必须带回 30001，并在满 10 次后解锁且可单领/连锁领 <c>5030001</c>。</summary>
    private static void AchievementCounterAndMilestones()
    {
        var now = At("2026-11-21T10:00:00+08:00");
        var data = Fresh();
        PlayerState.AddVehicle(data, 300008, out _);
        data.Map("props")["8"] = 60L;

        TaskService.EvaluateAll(data, new TaskTracker());
        Require(Status(data, 5034009) == TaskState.TS_DONE, "5034009 must become TS_DONE for 300008");

        var c1 = TaskService.Claim(data, 5034009, now);
        Require(c1.ResultCode == 0, $"claim 5034009 rc={c1.ResultCode}");
        Require(Count(data, 30001) == 1, $"30001 stored={Count(data, 30001)}");
        Require(c1.CountDelta.Contains((30001L, 1L)), "Claim CountDelta must emit (30001, 1) in the same claim");

        TaskService.ClaimOutcome? c10 = null;
        for (long tid = 5032001; tid <= 5032009; tid++)
            c10 = TaskService.Claim(data, tid, now);

        Require(Count(data, 30001) == 10, $"after 10 claims count 30001={Count(data, 30001)}");
        Require(c10!.CountDelta.Contains((30001L, 10L)), "10th claim CountDelta must emit (30001, 10)");
        Require(c10.TaskDelta.Contains((5030001L, TaskState.TS_DONE)), "10th claim TaskDelta must promote 5030001");
        Require(Status(data, 5030001) == TaskState.TS_DONE, "5030001 must be TS_DONE at 10");

        var diamondBefore = CountOwned(data, 2);
        var milestone = TaskService.Claim(data, 5030001, now);
        Require(milestone.ResultCode == 0, $"claim milestone 5030001 rc={milestone.ResultCode}");
        Require(Status(data, 5030001) == TaskState.TS_CLAIMED, "5030001 claimed");
        Require(CountOwned(data, 2) > diamondBefore, "5030001 must grant rewards");
        Require(Count(data, 30001) == 10, "claiming FT=4 milestone must not increment 30001");
        Require(!milestone.CountDelta.Any(x => x.Id == 30001), "milestone claim must not touch 30001");

        var chainData = Fresh();
        chainData.Map("props")["8"] = 60L;
        TaskService.EvaluateAll(chainData, new TaskTracker());
        var all = TaskService.ClaimAll(chainData, [TaskCfg.FT_ACHIEVEMENT, TaskCfg.FT_ACHIEVEMENT_MILESTONE], now);
        var expected30001 = TaskCfg.OfFunction(TaskCfg.FT_ACHIEVEMENT)
            .Count(t => Status(chainData, t.Id) == TaskState.TS_CLAIMED);
        Require(all.ResultCode == 0, $"chain ClaimAll rc={all.ResultCode}");
        Require(expected30001 >= 12 && Count(chainData, 30001) == expected30001,
            $"chain count 30001={Count(chainData, 30001)}, claimed={expected30001}");
        Require(all.CountDelta.Contains((30001L, expected30001)), "chain ClaimAll CountDelta must hold final 30001 count");
        Require(Status(chainData, 5030001) == TaskState.TS_CLAIMED, "5030001 must chain-claim inside ClaimAll");
    }

    /// <summary>拒绝领奖时必须返回官方 OpResult 错误码（30001/30002/30003/22014），绝不返回 1..4 占位码。</summary>
    private static void ClaimErrorCodes()
    {
        var data = Fresh();
        var now = At("2026-11-21T10:00:00+08:00");
        PlayerState.AddVehicle(data, 300008, out _);
        TaskService.EvaluateAll(data, new TaskTracker());

        Require(TaskService.Claim(data, 99999999, now).ResultCode == 30001, "missing task -> 30001");
        Require(TaskService.Claim(data, 5010002, now).ResultCode == 30003, "unmet task -> 30003");
        Require(TaskService.Claim(data, 5032002, now).ResultCode == 30003, "locked pre-task -> 30003");
        Require(TaskService.Claim(data, 5034009, now).ResultCode == 0, "5034009 ok");
        Require(TaskService.Claim(data, 5034009, now).ResultCode == 30002, "already claimed -> 30002");
        Require(TaskService.ClaimAll(data, [TaskCfg.FT_ACHIEVEMENT, TaskCfg.FT_ACHIEVEMENT_MILESTONE], now).ResultCode == 22014,
            "empty ClaimAll -> 22014");
    }

    /// <summary>S18：EV=30 按活动组 200 匹配，且耀斑每日(FT=8)/每周(FT=9)跨周期重置、耀斑永久成就(FT=11)不重置。</summary>
    private static void ActivitySignGroupAndFlareRollover()
    {
        var data = Fresh();
        var tracker = new TaskTracker();
        // 普通签到组(0) 不得命中耀斑 200 计数；耀斑签到(20003, GroupId=200) 必须同时推进日/周/成就计数。
        tracker.OnActivitySign(data, 10001, groupId: 0);
        Require(Count(data, 501104) == 0 && Count(data, 501205) == 0 && Count(data, 501404) == 0,
            "non-flare activity sign must not advance flare group 200 counters");

        tracker.OnActivitySign(data, 20003, groupId: 200);
        tracker.OnEnterLevelType(data, 4, 1);
        TaskService.EvaluateAll(data, tracker);
        Require(Count(data, 501104) == 1 && Count(data, 501205) == 1 && Count(data, 501404) == 1,
            "flare sign (groupId=200) must advance 501104/501205/501404");
        Require(Count(data, 501105) == 1 && Count(data, 501204) == 1,
            "enter level type=4 must advance 501105/501204");
        Require(Status(data, 5301104) == TaskState.TS_DONE && Status(data, 5301105) == TaskState.TS_DONE,
            "5301104 and 5301105 must become TS_DONE");

        // 跨日（周六 2026-11-21）：只清 FT=8（501104/501105），保留 FT=9（501204/501205）与 FT=11（501404）。
        var mail = new RecordingMail();
        TaskService.EnsureReset(data, mail, At("2026-11-21T05:00:00+08:00"), 1_800_000_000);
        Require(Count(data, 501104) == 0 && Count(data, 501105) == 0, "daily flare counts must reset on day rollover");
        Require(Status(data, 5301104) == TaskState.TS_ACTIVE && Status(data, 5301105) == TaskState.TS_ACTIVE,
            "daily flare tasks must reset to TS_ACTIVE");
        Require(Count(data, 501204) == 1 && Count(data, 501205) == 1 && Count(data, 501404) == 1,
            "weekly and achievement flare counts must survive day rollover");

        // 跨周（下周一 2026-11-23）：清 FT=9（501204/501205），保留 FT=11（501404）。
        TaskService.EnsureReset(data, mail, At("2026-11-23T05:00:00+08:00"), 1_800_100_000);
        Require(Count(data, 501204) == 0 && Count(data, 501205) == 0, "weekly flare counts must reset on Monday");
        Require(Status(data, 5301207) == TaskState.TS_ACTIVE && Status(data, 5301208) == TaskState.TS_ACTIVE,
            "weekly flare tasks must reset to TS_ACTIVE");
        Require(Count(data, 501404) == 1, "achievement flare count 501404 must persist across week rollover");
    }

    /// <summary>S19：EV=31 按职业击杀（job=5 载具）推进 404306 与 5104306。</summary>
    private static void KillMonsterByJobProgress()
    {
        var data = Fresh();
        var tracker = new TaskTracker();
        tracker.OnKillMonsterByJob(data, 2, 50);
        tracker.OnKillMonsterByJob(data, 5, 119);
        TaskService.EvaluateAll(data, tracker, 40004);
        Require(Count(data, 404306) == 119 && Status(data, 5104306) == TaskState.TS_ACTIVE,
            $"404306={Count(data, 404306)}, 5104306={Status(data, 5104306)}");

        tracker.OnKillMonsterByJob(data, 5, 1);
        TaskService.EvaluateAll(data, tracker, 40004);
        Require(Count(data, 404306) == 120 && Status(data, 5104306) == TaskState.TS_DONE,
            "120 vehicle kills must mark 5104306 TS_DONE");
    }

    /// <summary>S20：O(1) 累加饱和保护与 ItemLedger.AddItem 的 track 开关。</summary>
    private static void TrackerAccumulationAndItemTrackFlag()
    {
        var data = Fresh();
        var tracker = new TaskTracker();
        ItemLedger.AddItem(data, 1, 5000, track: false, tracker: tracker);
        Require(Count(data, 30201) == 0 && !tracker.Changed, "AddItem(track:false) must not record EV=1");

        ItemLedger.AddItem(data, 1, 5_000_000_000L, track: true, tracker: tracker);
        Require(Count(data, 30201) == 5_000_000_000L, $"large O(1) add mismatch: {Count(data, 30201)}");

        tracker.OnItemAdded(data, 1, long.MaxValue - 100);
        Require(Count(data, 30201) == long.MaxValue, "saturated add must clamp to long.MaxValue");
    }

    private static long CountOwned(OrderedMap data, long id) =>
        data.Map("items").Get(id.ToString(CultureInfo.InvariantCulture)) is List<object?> { Count: > 0 } rec ? J.Int(rec[0]) : 0L;

    /// <summary>不落盘的邮件收集器：只记录 <c>AddSystemMail</c> 收到的内容。</summary>
    private sealed class RecordingMail : IMailSink
    {
        public sealed record Sent(long Template, string Title, List<(long Id, long Count)> Items);
        public List<Sent> Added { get; } = [];

        public void AddSystemMail(long mailTemplateId, string title, string body,
            IReadOnlyList<(long Id, long Count)> items, long nowSec, long lifetimeSeconds = 20 * 86400) =>
            Added.Add(new Sent(mailTemplateId, title, items.ToList()));
    }
}
