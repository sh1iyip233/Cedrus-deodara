using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 战令（<c>FunctionType=5</c>）周期、经验折算、直购解锁与领奖服务。
/// <para>
/// 客户端 <c>BattlePassManager</c> 通过 <c>Actor.Logic</c> 读取战令状态：
/// </para>
/// <list type="table">
/// <item><term>14</term><description>本周已获经验（仅日常 1220005 与周常 1220006 受 <c>WeekExpMax=1600</c> 限制）</description></item>
/// <item><term>15</term><description>当前战令赛季 id（默认 40004）</description></item>
/// <item><term>16</term><description>战令档位：0=普通 1=高级 2=豪华</description></item>
/// <item><term>17</term><description>当前等级（1..<c>MaxLevel</c>）</description></item>
/// <item><term>18</term><description>已领取的普通奖励等级</description></item>
/// <item><term>19</term><description>已领取的高级奖励等级</description></item>
/// <item><term>20</term><description>当前等级余数经验（满级强制 0）</description></item>
/// <item><term>210</term><description>本赛季是否已浏览</description></item>
/// </list>
/// </summary>
public static class BattlePassService
{
    public const long L_WEEK_EXP = 14, L_SEASON = 15, L_PREMIUM = 16, L_LEVEL = 17, L_BASIC_CLAIMED = 18,
        L_ADVANCED_CLAIMED = 19, L_LEVEL_EXP = 20, L_SEASON_VIEWED = 210;

    /// <summary>默认生效赛季（40004 为登录回放与官方配置中的当前赛季）。</summary>
    public const long CurrentSeason = 40004;

    /// <summary>战令补发邮件模板 ID（<c>DataBattlePass.MailID</c>）。</summary>
    public const long DefaultMailId = 3000005;

    /// <summary>升一级需要的经验（<c>GlobalConfig.BattlePassLevelUpRequirement</c>）。</summary>
    public const long ExpPerLevel = 100;

    /// <summary>购买一级的钻石数量（<c>GlobalConfig.BattlePassLevelPurchasePrice = [2, 100]</c>）。</summary>
    public const long DiamondPerLevel = 100;

    /// <summary>战令虚拟数值道具：直购/通用经验 1220001、解锁券 1220002..1220004、日/周/赛季经验 1220005..1220007。</summary>
    public const long ITEM_EXP_DIRECT = 1220001,
        ITEM_PASS_ADVANCED = 1220002,
        ITEM_PASS_DELUXE = 1220003,
        ITEM_PASS_UPGRADE = 1220004,
        ITEM_EXP_DAILY = 1220005,
        ITEM_EXP_WEEKLY = 1220006,
        ITEM_EXP_SEASON = 1220007;

    /// <summary>默认每周经验上限（<c>battlepasscfg_battlepassconfig.WeekExpMax</c>）。</summary>
    public static long WeekExpMax => WeekExpMaxFor(CurrentSeason);

    /// <summary>默认等级上限（<c>battlepasscfg_battlepassconfig.MaxLevel</c>）。</summary>
    public static long MaxLevel => MaxLevelFor(CurrentSeason);

    public static long WeekExpMaxFor(long seasonId) =>
        TaskCfg.BattlePasses.TryGetValue(seasonId, out var def) && def.WeekExpMax > 0 ? def.WeekExpMax : 1600;

    public static long MaxLevelFor(long seasonId) =>
        TaskCfg.BattlePasses.TryGetValue(seasonId, out var def) && def.MaxLevel > 0 ? def.MaxLevel : 70;

    public static bool IsExpItem(long itemId) =>
        itemId is ITEM_EXP_DIRECT or ITEM_EXP_DAILY or ITEM_EXP_WEEKLY or ITEM_EXP_SEASON;

    /// <summary>仅日常（1220005）与周常（1220006）受每周经验上限截断；赛季（1220007）与直购（1220001）突破周上限。</summary>
    public static bool IsWeekCappedExpItem(long itemId) =>
        itemId is ITEM_EXP_DAILY or ITEM_EXP_WEEKLY;

    public static bool IsPassUnlockItem(long itemId) =>
        itemId is ITEM_PASS_ADVANCED or ITEM_PASS_DELUXE or ITEM_PASS_UPGRADE;

    public static long ResolveTargetSeason(Options? options = null)
    {
        var requested = options?.BpSeason ?? 0;
        return requested > 0 && TaskCfg.BattlePasses.ContainsKey(requested) ? requested : CurrentSeason;
    }

    /// <summary>只读解析当前存档激活的战令赛季（缺失时返回 <paramref name="fallbackSeason"/>，不修改存档）。</summary>
    public static long ActiveSeason(OrderedMap data, long fallbackSeason = CurrentSeason)
    {
        var stored = data.Map("logic").Int(PlayerState.Key(L_SEASON));
        return stored > 0 && TaskCfg.BattlePasses.ContainsKey(stored) ? stored : fallbackSeason;
    }

    public static long Level(OrderedMap data) => Math.Max(1, data.Map("logic").Int(PlayerState.Key(L_LEVEL), 1));

    public sealed record BattlePassResult(GachaEngine.Message[] Frames, string LogLine, int ResultCode);

    /// <summary>
    /// 在已持锁且处于业务交互/非 oracle 模式下初始化并检查赛季切换。
    /// 若赛季从有效旧赛季切换至 <paramref name="targetSeason"/>：将旧赛季未领取的普通/高级等级奖励
    /// 汇总通过邮件模板 <c>3000005</c> 补发，并清零旧赛季进度及战令任务状态。
    /// </summary>
    public static bool EnsureSeasonSynced(OrderedMap data, IMailSink? mail, long nowSec, long targetSeason = CurrentSeason)
    {
        if (!TaskCfg.BattlePasses.ContainsKey(targetSeason)) targetSeason = CurrentSeason;
        var logic = data.Map("logic");
        var keySeason = PlayerState.Key(L_SEASON);
        var stored = logic.Int(keySeason);
        if (stored == 0)
        {
            logic[keySeason] = targetSeason;
            return true;
        }
        if (stored == targetSeason) return false;

        // 仅当原值本身就是有效赛季配置时，执行旧赛季未领奖励结算与进度重置。
        if (TaskCfg.BattlePasses.TryGetValue(stored, out var oldDef))
        {
            var level = Level(data);
            var premium = logic.Int(PlayerState.Key(L_PREMIUM)) != 0;
            var basicDone = logic.Int(PlayerState.Key(L_BASIC_CLAIMED));
            var advDone = logic.Int(PlayerState.Key(L_ADVANCED_CLAIMED));
            var unclaimed = new List<(long Id, long Count)>();
            for (var lv = basicDone + 1; lv <= level; lv++)
                if (TaskCfg.BattlePassRewards.TryGetValue(stored * 1000 + lv, out var row))
                    unclaimed.AddRange(row.Basic);
            if (premium)
                for (var lv = advDone + 1; lv <= level; lv++)
                    if (TaskCfg.BattlePassRewards.TryGetValue(stored * 1000 + lv, out var row))
                        unclaimed.AddRange(row.Advanced);

            var merged = TaskService.Merge(unclaimed);
            if (mail is not null && merged.Count > 0)
            {
                var mailId = oldDef.MailId > 0 ? oldDef.MailId : DefaultMailId;
                mail.AddSystemMail(mailId, "未领取战令通行证奖励",
                    "准尉同志，这是您忘记领取的战斗通行证奖励，请查收~", merged, nowSec);
            }

            if (TaskService.IsActive(data))
            {
                var status = TaskState.StatusMap(data, create: false);
                var counts = TaskState.CountsMap(data, create: false);
                foreach (var oldTask in TaskCfg.OfBattlePassSeason(stored))
                {
                    status.Remove(PlayerState.Key(oldTask.Id));
                    if (oldTask.CountId != 0) counts.Remove(PlayerState.Key(oldTask.CountId));
                }
            }
        }

        logic[keySeason] = targetSeason;
        logic[PlayerState.Key(L_WEEK_EXP)] = 0L;
        logic[PlayerState.Key(L_PREMIUM)] = 0L;
        logic[PlayerState.Key(L_LEVEL)] = 1L;
        logic[PlayerState.Key(L_BASIC_CLAIMED)] = 0L;
        logic[PlayerState.Key(L_ADVANCED_CLAIMED)] = 0L;
        logic[PlayerState.Key(L_LEVEL_EXP)] = 0L;
        logic[PlayerState.Key(L_SEASON_VIEWED)] = 0L;
        return true;
    }

    private static long EnsureSeasonKey(OrderedMap data, long fallbackSeason = CurrentSeason)
    {
        var season = ActiveSeason(data, fallbackSeason);
        var logic = data.Map("logic");
        if (logic.Int(PlayerState.Key(L_SEASON)) != season)
            logic[PlayerState.Key(L_SEASON)] = season;
        return season;
    }

    /// <summary>
    /// 增加战令经验（1 单位经验道具 = 1 经验，升一级 100）。
    /// <paramref name="bypassWeekCap"/> 为 false 时受 <c>WeekExpMax</c>（1600）约束；
    /// 赛季任务（1220007）与直购经验（1220001）传 true 突破周上限。满级后强制余数经验归 0。
    /// </summary>
    public static (long Gained, long OldLevel, long NewLevel) AddExp(
        OrderedMap data, long exp, bool bypassWeekCap = false, long seasonId = 0)
    {
        var season = EnsureSeasonKey(data, seasonId > 0 ? seasonId : CurrentSeason);
        var maxLv = MaxLevelFor(season);
        var weekMax = WeekExpMaxFor(season);
        var logic = data.Map("logic");
        var oldLevel = Level(data);

        if (oldLevel >= maxLv)
        {
            logic[PlayerState.Key(L_LEVEL)] = maxLv;
            logic[PlayerState.Key(L_LEVEL_EXP)] = 0L;
            return (0, maxLv, maxLv);
        }
        if (exp <= 0) return (0, oldLevel, oldLevel);

        var curExp = logic.Int(PlayerState.Key(L_LEVEL_EXP));
        var toMax = Math.Max(0, (maxLv - oldLevel) * ExpPerLevel - curExp);
        if (toMax <= 0)
        {
            logic[PlayerState.Key(L_LEVEL)] = maxLv;
            logic[PlayerState.Key(L_LEVEL_EXP)] = 0L;
            return (0, maxLv, maxLv);
        }

        var weekExp = logic.Int(PlayerState.Key(L_WEEK_EXP));
        var allowed = bypassWeekCap ? exp : Math.Min(exp, Math.Max(0, weekMax - weekExp));
        var gained = Math.Min(allowed, toMax);
        if (gained <= 0) return (0, oldLevel, oldLevel);

        if (!bypassWeekCap) logic[PlayerState.Key(L_WEEK_EXP)] = weekExp + gained;

        var totalExp = curExp + gained;
        var newLevel = Math.Min(maxLv, oldLevel + totalExp / ExpPerLevel);
        var remExp = newLevel >= maxLv ? 0L : totalExp % ExpPerLevel;
        logic[PlayerState.Key(L_LEVEL)] = newLevel;
        logic[PlayerState.Key(L_LEVEL_EXP)] = remExp;
        return (gained, oldLevel, newLevel);
    }

    /// <summary>
    /// 折算一批战令经验道具（如任务奖励或补发）：先算受周上限限制的 1220005/1220006，
    /// 再算不受周上限限制的 1220001/1220007，均按 1:1 计入。
    /// </summary>
    public static (long Gained, long OldLevel, long NewLevel) ApplyExpRewards(
        OrderedMap data, IEnumerable<(long Id, long Count)> rewards, long seasonId = 0)
    {
        var season = seasonId > 0 ? seasonId : ActiveSeason(data);
        var oldLevel = Level(data);
        long capped = 0, uncapped = 0;
        foreach (var (id, count) in rewards)
        {
            if (count <= 0) continue;
            if (IsWeekCappedExpItem(id)) capped = checked(capped + count);
            else if (IsExpItem(id)) uncapped = checked(uncapped + count);
        }
        long gained = 0;
        if (capped > 0) gained += AddExp(data, capped, bypassWeekCap: false, season).Gained;
        if (uncapped > 0) gained += AddExp(data, uncapped, bypassWeekCap: true, season).Gained;
        return (gained, oldLevel, Level(data));
    }

    /// <summary>单个经验道具折算为战令进度（1:1；1220005/1220006 受周上限，1220001/1220007 突破周上限）。</summary>
    public static (long Gained, long OldLevel, long NewLevel) ConsumeExpItems(OrderedMap data, long expItemId, long count)
    {
        if (!IsExpItem(expItemId) || count <= 0) return (0, Level(data), Level(data));
        return AddExp(data, count, bypassWeekCap: !IsWeekCappedExpItem(expItemId));
    }

    /// <summary>每游戏周清零本周经验（由 <see cref="TaskService"/> 的跨周重置调用）。</summary>
    public static void ResetWeekly(OrderedMap data)
    {
        var logic = data.Map("logic");
        var key = PlayerState.Key(L_WEEK_EXP);
        if (logic.ContainsKey(key)) logic[key] = 0L;
    }

    /// <summary>
    /// <c>mid=91 Clt_G_BattlePassReward</c>：领取所有已达到且未领的普通 + 高级奖励。
    /// 高级奖励只有在 <c>logic[16] != 0</c> 时才开放；载具奖励写入 <c>extraVehicles</c> 并推送 <c>mid=13</c>。
    /// </summary>
    public static BattlePassResult ClaimAll(PlayerState state, bool saveEnabled, long targetSeason = CurrentSeason)
    {
        if (!saveEnabled) return new([new(10, Messages.BuildMid10(91))], "[battlepass] no-save ack", 0);
        return StateAccess.Run<BattlePassResult>(() =>
        {
            var data = state.Data;
            var season = EnsureSeasonKey(data, targetSeason);
            var logic = data.Map("logic");
            var level = Level(data);
            var premium = logic.Int(PlayerState.Key(L_PREMIUM)) != 0;
            var basicDone = logic.Int(PlayerState.Key(L_BASIC_CLAIMED));
            var advancedDone = logic.Int(PlayerState.Key(L_ADVANCED_CLAIMED));

            var rewards = new List<(long Id, long Count)>();
            var newBasic = basicDone;
            var newAdvanced = advancedDone;

            for (var lv = basicDone + 1; lv <= level; lv++)
            {
                if (!TaskCfg.BattlePassRewards.TryGetValue(season * 1000 + lv, out var row)) { newBasic = lv; continue; }
                rewards.AddRange(row.Basic);
                newBasic = lv;
            }
            if (premium)
                for (var lv = advancedDone + 1; lv <= level; lv++)
                {
                    if (!TaskCfg.BattlePassRewards.TryGetValue(season * 1000 + lv, out var row)) { newAdvanced = lv; continue; }
                    rewards.AddRange(row.Advanced);
                    newAdvanced = lv;
                }

            if (rewards.Count == 0)
                return new([new(10, Messages.BuildMid10(91))], $"[battlepass] claim none season={season} level={level} premium={(premium ? 1 : 0)}", 0);

            var merged = TaskService.Merge(rewards);
            var regular = new List<(long Id, long Count)>();
            var addedVehicles = new List<byte[]>();
            foreach (var (id, count) in merged)
            {
                if (TaskCfg.IsVehicleItem(id))
                {
                    if (PlayerState.AddVehicle(data, id, out var vRaw)) addedVehicles.Add(vRaw);
                }
                else
                {
                    regular.Add((id, count));
                }
            }
            if (regular.Count > 0) ItemLedger.AddItems(data, regular, track: false);

            logic[PlayerState.Key(L_BASIC_CLAIMED)] = newBasic;
            if (premium) logic[PlayerState.Key(L_ADVANCED_CLAIMED)] = newAdvanced;
            state.SaveUnderLock();

            var frames = new List<GachaEngine.Message>
            {
                new(12, Messages.BuildMid12ForState(data))
            };
            if (addedVehicles.Count > 0)
                frames.Add(new(13, Messages.BuildMid13(new OrderedMap(), addedVehicles, isAll: 0)));
            frames.Add(new(15, Messages.BuildMid15(new OrderedMap
            {
                [PlayerState.Key(L_SEASON)] = season,
                [PlayerState.Key(L_BASIC_CLAIMED)] = newBasic,
                [PlayerState.Key(L_ADVANCED_CLAIMED)] = premium ? newAdvanced : advancedDone
            }, isAll: 0)));
            // ItemSource=20 (BattlePass) 让客户端解除 DoNotRefresh 并刷新领奖状态。
            frames.Add(new(23, Messages.BuildMid23(Consts.SRC_BATTLEPASS, season,
                merged.Select(r => r.Id).ToArray(), merged.Select(r => r.Count).ToArray())));
            frames.Add(new(10, Messages.BuildMid10(91)));

            return new(frames.ToArray(),
                $"[battlepass] claim season={season} level={level} premium={(premium ? 1 : 0)} basic {basicDone}->{newBasic} adv {advancedDone}->{newAdvanced} items={merged.Count} vehicles={addedVehicles.Count}",
                0);
        });
    }

    /// <summary>
    /// <c>mid=93 Clt_G_BuyBattlePassLevel</c>：用钻石（Item 2，100/级）直接购买等级。
    /// 满级后余数经验归 0；若任务系统启用则记录 <c>EV=2</c> 消费计数。
    /// </summary>
    public static BattlePassResult BuyLevel(PlayerState state, long levels, long cost, bool saveEnabled, long targetSeason = CurrentSeason)
    {
        if (levels <= 0) return new([new(10, Messages.BuildMid10(93, Consts.OP_BATTLEPASS_CFG_ERROR))], $"[battlepass] buy rejected levels={levels}", Consts.OP_BATTLEPASS_CFG_ERROR);
        if (!saveEnabled) return new([new(10, Messages.BuildMid10(93))], "[battlepass] no-save ack", 0);
        return StateAccess.Run<BattlePassResult>(() =>
        {
            var data = state.Data;
            var season = EnsureSeasonKey(data, targetSeason);
            var maxLv = MaxLevelFor(season);
            var logic = data.Map("logic");
            var current = Level(data);
            if (current >= maxLv)
                return new([new(10, Messages.BuildMid10(93, Consts.OP_BATTLEPASS_BUY_LEVEL_LIMIT))], $"[battlepass] buy rejected level={current} max={maxLv}", Consts.OP_BATTLEPASS_BUY_LEVEL_LIMIT);

            var wanted = Math.Min(levels, maxLv - current);
            var price = checked(wanted * DiamondPerLevel);
            if (cost > 0 && wanted == levels && cost > price) price = cost;

            var trackTasks = TaskService.IsActive(data);
            var tracker = trackTasks ? new TaskTracker() : null;
            if (!ItemLedger.ConsumeItem(data, ActorLevelTable.ItemDiamond, price, track: trackTasks, tracker: tracker))
                return new([new(10, Messages.BuildMid10(93, Consts.OP_BATTLEPASS_BUY_LEVEL_COST_NOT_ENOUGH))], $"[battlepass] buy rejected diamond={price}", Consts.OP_BATTLEPASS_BUY_LEVEL_COST_NOT_ENOUGH);
            if (tracker is not null) TaskService.EvaluateAll(data, tracker, season);

            var next = Math.Min(maxLv, current + wanted);
            logic[PlayerState.Key(L_LEVEL)] = next;
            if (next >= maxLv) logic[PlayerState.Key(L_LEVEL_EXP)] = 0L;
            state.SaveUnderLock();

            var logicDelta = new OrderedMap
            {
                [PlayerState.Key(L_SEASON)] = season,
                [PlayerState.Key(L_LEVEL)] = next
            };
            if (next >= maxLv) logicDelta[PlayerState.Key(L_LEVEL_EXP)] = 0L;

            var frames = new List<GachaEngine.Message>
            {
                new(12, Messages.BuildMid12ForState(data)),
                new(15, Messages.BuildMid15(logicDelta, isAll: 0))
            };
            if (tracker is not null && (tracker.TouchedTasks.Count > 0 || tracker.TouchedCounts.Count > 0))
            {
                frames.Add(new(16, Messages.BuildMid16(false,
                    tracker.TouchedTasks.Order().Select(id => (id, TaskState.Status(data, id))),
                    tracker.TouchedCounts.Order().Select(id => (id, TaskState.Count(data, id))),
                    [])));
            }
            frames.Add(new(10, Messages.BuildMid10(93)));
            return new(frames.ToArray(), $"[battlepass] buy season={season} levels={wanted} diamond={price} {current}->{next}", 0);
        });
    }

    /// <summary><c>mid=181 Clt_G_BattlePassSeasonView</c>：标记当前赛季界面已浏览并同步赛季 id。</summary>
    public static BattlePassResult MarkViewed(PlayerState state, bool saveEnabled, long targetSeason = CurrentSeason)
    {
        if (!saveEnabled) return new([new(10, Messages.BuildMid10(181))], "[battlepass] no-save ack", 0);
        return StateAccess.Run<BattlePassResult>(() =>
        {
            var data = state.Data;
            var season = EnsureSeasonKey(data, targetSeason);
            data.Map("logic")[PlayerState.Key(L_SEASON_VIEWED)] = 1L;
            state.SaveUnderLock();
            var frames = new GachaEngine.Message[]
            {
                new(15, Messages.BuildMid15(new OrderedMap
                {
                    [PlayerState.Key(L_SEASON)] = season,
                    [PlayerState.Key(L_SEASON_VIEWED)] = 1L
                }, isAll: 0)),
                new(10, Messages.BuildMid10(181))
            };
            return new(frames, $"[battlepass] season viewed season={season}", 0);
        });
    }

    /// <summary>
    /// <c>mid=182 Clt_Ml_ClaimBattlePassMailItems</c>：领取邮箱内待领的战令未领奖励补发邮件（模板 3000005）。
    /// 无待领时仅回 <c>mid=10(182)</c> 让客户端直接播新赛季首次进入提示；
    /// 有待领时先刷 <c>mid=12/13/33</c> 再发 <c>mid=23(source=70)</c> 与 <c>mid=10(182)</c>。
    /// </summary>
    public static BattlePassResult ClaimMailItems(PlayerState state, MailStore mailStore, bool saveEnabled, long targetSeason = CurrentSeason)
    {
        if (!saveEnabled) return new([new(10, Messages.BuildMid10(182))], "[battlepass] mail no-save ack", 0);

        var (season, mailId) = StateAccess.Run(() =>
        {
            var s = ActiveSeason(state.Data, targetSeason);
            var m = TaskCfg.BattlePasses.TryGetValue(s, out var def) && def.MailId > 0 ? def.MailId : DefaultMailId;
            return (s, m);
        });

        var claim = mailStore.ClaimByTemplate(state, mailId);
        if (claim.Granted.Length == 0)
            return new([new(10, Messages.BuildMid10(182))], "[battlepass] claim mail items (none pending)", 0);

        var merged = TaskService.Merge(claim.Granted);
        var frames = new List<GachaEngine.Message>();
        if (claim.Props is not null) frames.Add(new(11, claim.Props));
        if (claim.Characters is not null) frames.Add(new(13, claim.Characters));
        if (claim.Items is not null) frames.Add(new(12, claim.Items));
        if (claim.Vehicles is not null) frames.Add(new(13, claim.Vehicles));
        if (claim.Mails is not null) frames.Add(new(33, claim.Mails));
        frames.Add(new(23, Messages.BuildMid23(Consts.SRC_BATTLEPASS_MAIL, season,
            merged.Select(r => r.Id).ToArray(), merged.Select(r => r.Count).ToArray())));
        frames.Add(new(10, Messages.BuildMid10(182)));
        return new(frames.ToArray(),
            $"[battlepass] claim mail items count={merged.Count} template={mailId}", 0);
    }
}
